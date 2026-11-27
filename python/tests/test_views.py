"""多模式声路（底面转换反射）、多视图 TFM 与系统函数标定闭环的自检。"""
import numpy as np

from undt.calib import calibrate_system_spectrum
from undt.data import FMCData, load_h5, save_h5
from undt.forward import simulate_fmc
from undt.imaging import analytic, tfm, tof_path
from undt.materials import REXOLITE, STEEL
from undt.physics import fermat, fermat_bounce
from undt.probe import CalibratedProbe, WedgeArray
from undt.scatter import SDH, Crack

T = 20e-3


def test_converted_backwall_ray_obeys_generalized_snell():
    rng = np.random.default_rng(1)
    src = np.c_[rng.uniform(-0.05, 0, 300), rng.uniform(-0.03, -0.005, 300)]
    pts = np.c_[rng.uniform(-0.03, 0.05, 300), rng.uniform(0.001, T - 0.001, 300)]
    for ca, cb in ((STEEL.cl, STEEL.ct), (STEEL.ct, STEEL.cl)):
        r = fermat_bounce(src, pts, REXOLITE.cl, ca, cb, T)
        # 由返回的入射点、底面反射点按几何重新算三段的入射角，核对 sinθ1/c1 = sinθa/ca = sinθb/cb
        s1 = (r["xi"] - src[:, 0]) / np.hypot(r["xi"] - src[:, 0], src[:, 1])
        sa = (r["xb"] - r["xi"]) / np.hypot(r["xb"] - r["xi"], T)
        sb = (pts[:, 0] - r["xb"]) / np.hypot(pts[:, 0] - r["xb"], T - pts[:, 1])
        assert np.abs(s1 / REXOLITE.cl - sa / ca).max() * ca < 1e-11
        assert np.abs(sa / ca - sb / cb).max() * cb < 1e-11
    # 同型时与镜像展开 + 两层 Fermat（独立的另一套解法）一致
    same = fermat_bounce(src, pts, REXOLITE.cl, STEEL.ct, STEEL.ct, T)["t"]
    mirror = fermat(src, np.c_[pts[:, 0], 2 * T - pts[:, 1]], REXOLITE.cl, STEEL.ct)["t"]
    assert np.allclose(same, mirror, rtol=1e-13)


def test_mode_converted_backwall_views_are_reciprocal():
    views = [("T", "TL"), ("TL", "T"), ("L", "LT"), ("LT", "L"), ("TT", "LT"), ("LT", "TT"), ("TL", "LL"), ("LL", "TL")]
    rf = simulate_fmc(WedgeArray(n_el=8, elevation=8e-3), REXOLITE, STEEL, T, [SDH((-20e-3, 9e-3), 1e-3)],
                      fs=25e6, n_t=2048, views=views)
    assert np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max())
    contact = WedgeArray(n_el=8, pitch=0.6e-3, width=0.5e-3, f0=5e6, wedge_deg=0.0, height=0.0, x_center=0.0)
    rf = simulate_fmc(contact, None, STEEL, T, [SDH((3e-3, 9e-3), 1e-3)], "L", 50e6, 2048,
                      views=[("L", "LT"), ("LT", "L"), ("LL", "LT"), ("LT", "LL")])
    assert np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max())


def test_multiview_tfm_focuses_only_in_the_matching_view():
    probe, fl = WedgeArray(n_el=16), SDH((-18e-3, 8e-3), 0.3e-3)
    X, Z = np.meshgrid(np.arange(-24, -12, 0.1) * 1e-3, np.arange(2, 14, 0.1) * 1e-3)
    P = np.c_[X.ravel(), Z.ravel()]
    tT, tTL = (tof_path(probe, REXOLITE, STEEL, P, p, T) for p in ("T", "TL"))
    rf = simulate_fmc(probe, REXOLITE, STEEL, T, [fl], fs=25e6, n_t=2048, views=[("T", "TL"), ("TL", "T")])
    imgs = {"T-TL": tfm(rf, 25e6, tT, tau_rx=tTL), "T-T": tfm(rf, 25e6, tT)}
    at = np.argmin(np.hypot(*(P - fl.center).T))
    i = imgs["T-TL"].argmax()
    assert np.hypot(*(P[i] - fl.center)) < 0.5e-3                     # < λ_T/3
    assert imgs["T-T"][at] < 0.05 * imgs["T-TL"].max()                 # 视图不匹配：缺陷处不聚焦
    fused = np.max([im / im.max() for im in imgs.values()], axis=0)    # 多视图融合
    assert fused[at] > 0.8


def test_one_reference_hole_calibrates_absolute_amplitude_and_waveform(tmp_path):
    # “真机”= 名义探头 × 任意幅频/相频失真 × 未知增益；只用一个参考 SDH 标定，再预测别的孔和斜裂纹
    nominal, fs, n_t, t0 = WedgeArray(n_el=8), 25e6, 1024, 8e-6
    f = np.fft.rfftfreq(n_t, 1 / fs)
    distort = 0.37 * (1 + 0.3 * np.cos(2 * np.pi * f / 0.7e6)) * np.exp(
        1j * (2 * np.pi * f * 0.35e-6 + 0.6 * np.sin(2 * np.pi * f / 1.1e6)))
    machine = CalibratedProbe(n_el=8, f_cal=f, s_cal=nominal.spectrum(f) * distort)
    run = lambda probe, fl: simulate_fmc(probe, REXOLITE, STEEL, None, [fl], fs=fs, n_t=n_t, t0=t0)
    ref = SDH((-15e-3, 10e-3), 1e-3)
    save_h5(tmp_path / "ref.h5", FMCData(run(machine, ref), fs, t0, machine, REXOLITE, STEEL))
    meas = load_h5(tmp_path / "ref.h5")
    assert np.array_equal(meas.probe.s_cal, machine.s_cal)
    cal = calibrate_system_spectrum(meas, nominal, REXOLITE, STEEL, None, [ref])
    for fl in (SDH((-10e-3, 15e-3), 1.5e-3), SDH((-22e-3, 6e-3), 0.5e-3), Crack((-14e-3, 12e-3), 3e-3, 60.0, tip_diffraction=True)):
        a, b = run(machine, fl), run(cal, fl)
        cc = (a * b).sum(-1) / np.sqrt((a * a).sum(-1) * (b * b).sum(-1))
        ea, eb = np.abs(analytic(a)).max(-1), np.abs(analytic(b)).max(-1)
        assert cc.min() > 0.99 and np.abs(20 * np.log10(eb / ea)).max() < 0.2, type(fl).__name__


def test_weak_reference_calibration_keeps_the_band_and_absolute_gain():
    # 实测参考回波只有名义仿真的 0.001×（低增益采集）：标定后 |S_cal| 的峰值 0.99985e-3。旧版正演按绝对门限 |S| > 1e-3 取频带，
    # 一个频点都不剩（报“频带内没有频点”）；按谱峰的相对门限频带不变，预测 = 1e-3 × 满幅参考的标定（实测 3e-16），
    # 对 0.001 × 名义的峰值差 −0.025 dB（Tikhonov 正则 eps = 1e-4 的偏差，满幅参考一样）
    nominal, fs, n_t, t0 = WedgeArray(n_el=8), 25e6, 1024, 8e-6
    run = lambda probe, fl: simulate_fmc(probe, REXOLITE, STEEL, None, [fl], fs=fs, n_t=n_t, t0=t0)
    ref, tgt = SDH((-15e-3, 10e-3), 1e-3), SDH((-10e-3, 15e-3), 1.5e-3)
    cal = {g: calibrate_system_spectrum(FMCData(g * run(nominal, ref), fs, t0), nominal, REXOLITE, STEEL, None, [ref]) for g in (1.0, 1e-3)}
    assert not (np.abs(cal[1e-3].spectrum(np.fft.rfftfreq(n_t, 1 / fs))) > 1e-3).any()
    weak, strong, a = run(cal[1e-3], tgt), run(cal[1.0], tgt), 1e-3 * run(nominal, tgt)
    assert np.abs(weak - 1e-3 * strong).max() < 1e-12 * np.abs(weak).max()
    assert abs(20 * np.log10(np.abs(weak).max() / np.abs(a).max())) < 0.05


def test_converted_ray_lands_on_a_target_exactly_on_the_backwall():
    # 19 mm 板、源高 15 mm、横向 50 mm 的 TL 声路，目标恰在底面（末段长度 0）：旧版末段仍限制水平慢度 p < 1/cL，
    # 横波段到不了 50 mm，声线错过目标 31 mm。零长段不参与二分后正好落到目标；末段长度、走时都有限
    r = fermat_bounce(np.array([0.0, -15e-3]), np.array([50e-3, 19e-3]), REXOLITE.cl, STEEL.ct, STEEL.cl, 19e-3)
    assert abs(r["xb"] - 50e-3) < 1e-9 and r["rb"] == 0 and np.isfinite(r["t"])
    assert np.isclose(r["t"], r["r1"] / REXOLITE.cl + r["ra"] / STEEL.ct, rtol=1e-15)
    # 接触式（源在表面，首段长度 0）与一般情形照常有限
    src, pts = np.array([[0.0, 0.0], [0.0, -15e-3]]), np.array([[20e-3, 5e-3], [30e-3, 12e-3]])
    for c1 in (STEEL.cl, REXOLITE.cl):
        assert np.isfinite(fermat_bounce(src, pts, c1, STEEL.cl, STEEL.ct, T)["t"]).all()
