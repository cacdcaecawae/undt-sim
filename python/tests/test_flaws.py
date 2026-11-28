"""弹性 Kirchhoff、PTD 尖端衍射与缺陷几何库的自检：与 SDH 精确解互锁、与条带矩量法对比、全角度无奇异、FMC 互易；
点状缺陷（气孔、平底孔圆盘）的 3D 出平面因子、长裂纹自动分块。"""
import functools

import numpy as np
import pytest
from scipy.special import hankel1

from undt.forward import simulate_fmc, split_flaw
from undt.imaging import analytic, tfm, tof
from undt.materials import REXOLITE, STEEL, Material
from undt.probe import WedgeArray
from undt.scatter import (FBH, SDH, Crack, DiscFBH, Hole, Notch, PolygonFlaw, PolylineCrack, Pore, _ka_raw,
                          elastic_kirchhoff, kirchhoff, ptd_fringe)


def _unit(deg):
    r = np.deg2rad(deg)
    return np.array([[np.sin(r), np.cos(r)]])


def _band_specular(fun, a, f, ei, es, mi, mo):
    """去掉镜面点相位 e^{−ia|k_a e_i − k_b e_s|} 后在频带上平均：爬波、受照区边界等非镜面项相位推进不同，被平均掉。"""
    ki, ko = 2 * np.pi * f / STEEL.c(mi), 2 * np.pi * f / STEEL.c(mo)
    q = ki[:, None] * ei[0] - ko[:, None] * es[0]
    return (fun()[:, 0, 0] * np.exp(1j * a * np.hypot(q[:, 0], q[:, 1]))).mean()


def _ka_vs_sdh(mode, bis, kpa=30):
    """ka_p 圆孔（ka_s ≈ 1.83 ka_p）：入射 10°、双站角 bis 的频带平均复幅值 (精确级数, 弹性 Kirchhoff)。"""
    a, ei, es = 1e-3, _unit(10.0), -_unit(10.0 + bis)
    y, n, w = Hole((0, 0), a, n_pts=int(kpa * 60)).surface()
    f = np.linspace(0.85, 1.15, 61) * kpa / a * STEEL.cl / (2 * np.pi)
    ex = _band_specular(lambda: SDH((0, 0), a).amplitude(ei, es, f, part=STEEL, mode_in=mode[0], mode_out=mode[1]),
                        a, f, ei, es, *mode)
    ka = _band_specular(lambda: elastic_kirchhoff(y, n, w, ei, es, f, STEEL, *mode), a, f, ei, es, *mode)
    return ex, ka


def test_elastic_kirchhoff_interlocks_with_sdh_exact_series():
    # ka_p = 30：背散射 + 双站角 30°、60°，四个通道比复数幅值（含相位、极性、L↔T 换算），验收线 12%。
    # 实测 LL ≤ 0.15%、LT / TL ≤ 1.5%、TT 背散射 2.5%；转换通道的背散射对圆孔按对称性为 0（两边都 ~1e-17）
    ref = abs(_ka_vs_sdh("LL", 0)[0])
    for mode, angles in (("LL", (0, 30, 60)), ("LT", (0, 30, 60)), ("TL", (0, 30, 60)), ("TT", (0,))):
        for bis in angles:
            ex, ka = _ka_vs_sdh(mode, bis)
            if mode[0] != mode[1] and bis == 0:
                assert abs(ex) < 1e-12 * ref and abs(ka) < 1e-12 * ref
            else:
                assert abs(ka - ex) < 0.12 * abs(ex), (mode, bis, abs(ka - ex) / abs(ex))
    ex, ka = _ka_vs_sdh("TT", 30, kpa=120)                                   # TT 双站在高 ka 下收敛（实测 1.3%）
    assert abs(ka - ex) < 0.12 * abs(ex)


@pytest.mark.xfail(strict=True, reason="已知局限：弹性 Kirchhoff 的 TT 双站在曲面局部入射角接近 SV 临界角（钢 33°）时不收敛，"
                                       "ka_p = 30 实测误差 30° 35%、60° 454%；约 30°–70° 双站不支持定量读数（横通孔 / 气孔走精确级数不受影响）")
@pytest.mark.parametrize("bis", [30, 60])
def test_elastic_kirchhoff_tt_bistatic_near_the_sv_critical_angle(bis):
    ex, ka = _ka_vs_sdh("TT", bis)
    assert abs(ka - ex) < 0.12 * abs(ex)


def test_unsymmetrized_kirchhoff_is_nearly_reciprocal():
    # 未对称化的 Kirchhoff 原式本身近似互易（所以 elastic_kirchhoff 的互易化不会掩盖归一化错误）
    a, ei = 1e-3, _unit(10.0)
    y, n, w = Hole((0, 0), a, n_pts=7200).surface()
    f = np.linspace(0.9, 1.1, 21) * 120 / a * STEEL.cl / (2 * np.pi)
    es = -_unit(40.0)
    for mi, mo in ("LL", "TT", "LT"):
        fwd = _band_specular(lambda: _ka_raw(y, n, w, ei, es, f, STEEL, mi, mo), a, f, ei, es, mi, mo)
        rev = _band_specular(lambda: _ka_raw(y, n, w, -es, -ei, f, STEEL, mo, mi), a, f, ei, es, mi, mo)
        assert abs(fwd - (STEEL.c(mi) / STEEL.c(mo)) ** 1.5 * rev) < 0.05 * abs(fwd)


@functools.lru_cache(maxsize=None)
def _mom_matrix(L, k, N):
    # 阻抗矩阵只跟条带和频率有关、与入射方向无关：各入射角共用一份（50 万次 Hankel，每份约 0.27 s），结果逐位不变
    xe = -L / 2 * np.cos(np.pi * np.arange(N + 1) / N)
    m, h = (xe[1:] + xe[:-1]) / 2, np.diff(xe)
    g, gw = np.polynomial.legendre.leggauss(8)
    xq = m[None, :, None] + 0.5 * h[None, :, None] * g
    Z = (0.25j * hankel1(0, k * np.abs(m[:, None, None] - xq)) * gw * 0.5 * h[None, :, None]).sum(-1)
    Z[np.arange(N), np.arange(N)] = 0.25j * h * (1 + 2j / np.pi * (np.log(k * h / 4) + np.euler_gamma - 1))
    return m, h, Z


def _mom_soft_strip(L, k, e_i, e_s, N=250):  # N=250 与 N=1200 差 3e-4（相对最大值）
    """软（Dirichlet）条带 [−L/2, L/2]×{0} 的远场：单层位势 G=(i/4)H0，分片常数 + 中点配点，余弦加密边缘。独立参考解。"""
    m, h, Z = _mom_matrix(L, k, N)
    sig = np.linalg.solve(Z, -np.exp(1j * k * e_i[0] * m))
    return 0.25j * np.sqrt(2 / (np.pi * k)) * np.exp(-1j * np.pi / 4) * (np.exp(-1j * k * np.outer(e_s[:, 0], m)) @ (sig * h))


def test_ptd_tip_diffraction_matches_mom_for_soft_strip():
    k, L = 2 * np.pi / 1e-3, 6e-3
    ang = np.deg2rad(np.arange(0.5, 360, 1.0))
    e_s = np.c_[np.sin(ang), np.cos(ang)]
    for thi in (30.0, 60.0):
        e_i = _unit(thi)[0]
        ex = _mom_soft_strip(L, k, e_i, e_s)
        cr = Crack((0, 0), L, 0.0, n_pts=600, tip_diffraction=True)
        y, n, w = cr.surface()
        K = np.array([k])
        ka = 0.5 * (kirchhoff(y, n, w, e_i[None], e_s, K) + kirchhoff(y, n, w, -e_s, -e_i[None], K).transpose(0, 2, 1))[0, 0]
        ptd = ka + ptd_fringe(cr.tips(), e_i[None], e_s, K, L)[0, 0]
        spec = np.array([e_i[0], -e_i[1]])
        away = (np.abs(e_s @ spec) < np.cos(np.deg2rad(8))) & (np.abs(e_s @ e_i) < np.cos(np.deg2rad(8)))
        err = lambda A: np.sqrt(np.mean(np.abs(A - ex)[away] ** 2) / np.mean(np.abs(ex)[away] ** 2))
        assert err(ptd) < 0.05 and err(ptd) < 0.2 * err(ka)          # 实测：PTD 1.5–2.9%，纯 Kirchhoff 28–33%
        i = np.argmax(e_s @ spec)
        assert abs(ptd[i] - ex[i]) < 0.01 * np.abs(ex).max()
    # 因式分解后的 Δ 与 Sommerfeld 系数 − 对称化 Kirchhoff 端点项的直接相减一致（独立核对代数）
    rng = np.random.default_rng(0)
    phi, phi0 = rng.uniform(0.1, 6.2, 40), rng.uniform(0.1, 6.2, 40)
    pre = np.exp(1j * np.pi / 4) / (2 * np.sqrt(2 * np.pi * k))
    direct = (-pre * (1 / np.cos((phi - phi0) / 2) - 1 / np.cos((phi + phi0) / 2))
              - pre * (np.abs(np.sin(phi)) + np.abs(np.sin(phi0))) / (np.cos(phi) + np.cos(phi0)))
    fr = [ptd_fringe([(np.zeros(2), np.array([1.0, 0.0]))], -np.c_[np.cos(p0), np.sin(p0)], np.c_[np.cos(p), np.sin(p)],
                     np.array([k]), 1e9)[0, 0, 0] for p, p0 in zip(phi, phi0)]
    assert np.allclose(fr, direct, rtol=1e-9)


def test_crack_with_tip_diffraction_is_finite_and_smooth_over_all_angles():
    # 入射、散射各 0–360° 每 1°，含镜面、阴影边界和双重掠射；修正项有限、平滑、量级受控
    ang = np.deg2rad(np.arange(0, 360, 1.0))
    E = np.c_[np.sin(ang), np.cos(ang)]
    f = np.array([2.25e6])
    for mode in "LT":
        on = Crack((0, 0), 5e-3, 30.0, tip_diffraction=True).amplitude(E, E, f, part=STEEL, mode_in=mode, mode_out=mode)[0]
        off = Crack((0, 0), 5e-3, 30.0).amplitude(E, E, f, part=STEEL, mode_in=mode, mode_out=mode)[0]
        fr = on - off
        assert np.isfinite(on).all()
        assert np.abs(fr).max() < 0.3 * np.abs(off).max()
        jump = max(np.abs(np.diff(fr, axis=0)).max(), np.abs(np.diff(fr, axis=1)).max())
        assert jump < 0.3 * np.abs(fr).max()


def test_tfm_separates_upper_and_lower_crack_tips():
    # 接触式 5 MHz 阵列，40° 斜裂纹：孔径内所有收发方向都不在镜面方向上，像里只剩两个尖端
    probe = WedgeArray(n_el=32, pitch=0.5e-3, width=0.45e-3, f0=5e6, wedge_deg=0.0, height=0.0, x_center=0.0)
    cr = Crack((0, 15e-3), 5e-3, 40.0, n_pts=300, tip_diffraction=True)
    X, Z = np.meshgrid(np.arange(-5, 5, 0.1) * 1e-3, np.arange(10, 20, 0.1) * 1e-3)
    rf = simulate_fmc(probe, None, STEEL, None, [cr], "L", 50e6, 1024)
    img = tfm(rf, 50e6, tof(probe, None, STEEL, np.c_[X.ravel(), Z.ravel()], "L")).reshape(X.shape)
    img /= img.max()
    peaks = []
    for y_e, _ in cr.tips():
        tp = np.array(cr.center) + y_e
        i = np.argmax(np.where(np.hypot(X - tp[0], Z - tp[1]) < 1e-3, img, 0))
        assert np.hypot(X.flat[i] - tp[0], Z.flat[i] - tp[1]) < 0.4e-3   # < λ_L/3
        peaks.append(img.flat[i])
    mid = img[np.hypot(X, Z - 15e-3) < 0.3e-3].max()
    # 实测（自动分块 m = 14）：远端尖端 −18.6 dB，中点 −33.7 dB，即收敛值（逐面元 −18.4 / −33.7）。不分块的旧版远端尖端偏高约 6 dB；
    # 只按 Fresnel 判据分块（m = 4）时块边界的相位折角在中点留下 −24 dB 的假指示——这条断言就是为它设的
    assert min(peaks) > 0.1 and mid < 0.2 * min(peaks)


def _flaws(T):
    mm = 1e-3
    return [Crack((-15 * mm, 10 * mm), 3 * mm, 60.0, tip_diffraction=True),
            PolylineCrack(np.array([[-18, 8], [-16, 10], [-17, 12.5]]) * mm, tip_diffraction=True),
            Notch(-14 * mm, T, T - 2 * mm, 0.3 * mm),
            FBH((-15 * mm, 12 * mm), 2 * mm, 20.0),
            PolygonFlaw(np.array([[-16, 9], [-14, 9.5], [-13.5, 11], [-15, 12], [-16.5, 10.5]]) * mm)]


def test_every_flaw_type_gives_reciprocal_fmc_with_mixed_mode_views():
    T = 20e-3
    probe = WedgeArray(n_el=6, elevation=8e-3)
    views = [("L", "T"), ("T", "L"), ("T", "T"), ("T", "TT"), ("TT", "T"), ("LL", "L"), ("L", "LL")]
    for fl in _flaws(T):
        rf = simulate_fmc(probe, REXOLITE, STEEL, T, [fl], fs=25e6, n_t=1024, views=views)
        assert np.abs(rf).max() > 0, type(fl).__name__
        assert np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max()), type(fl).__name__


def test_flaw_geometry_normals_point_into_the_solid():
    T = 20e-3
    for fl in _flaws(T)[2:] + [Notch(0.0, 0.0, 1.5e-3, 0.5e-3)]:
        y, n, w = fl.surface()
        if isinstance(fl, FBH):
            assert np.allclose(n, [np.sin(np.deg2rad(20)), -np.cos(np.deg2rad(20))])
        else:
            assert np.all(np.sum(y * n, 1) > 0), type(fl).__name__       # 凸空腔：外法向背离中心
    # 二值轮廓 → 多边形：圆形 mask 的周长、中心、法向，以及与 Hole 的散射幅值一致
    x = np.arange(-3, 3, 0.02) * 1e-3
    Xg, Zg = np.meshgrid(x, x + 10e-3)
    pf = PolygonFlaw.from_mask(np.hypot(Xg, Zg - 10e-3) < 1.5e-3, x, x + 10e-3)
    y, n, w = pf.surface()
    assert abs(w.sum() / (2 * np.pi * 1.5e-3) - 1) < 0.01 and np.hypot(pf.center[0], pf.center[1] - 10e-3) < 2e-5
    assert np.all(np.sum(y * n, 1) > 0)
    e, f = np.array([[0.0, 1.0]]), np.array([2.25e6])
    A_poly = pf.amplitude(e, -e, f, part=STEEL, mode_in="L", mode_out="L")
    A_hole = Hole((0, 10e-3), 1.5e-3, n_pts=512).amplitude(e, -e, f, part=STEEL, mode_in="L", mode_out="L")
    assert abs(A_poly - A_hole).max() < 0.05 * abs(A_hole).max()


def test_point_flaws_follow_r_minus_2_and_a_symmetric_y_scan():
    # 接触式单阵元、无衰减、只算直射：远场 2D 声束 V² ∝ 1/r，点目标出平面因子 E_tx E_rx ∝ 1/R，合成 DAC ∝ r⁻²（实测 −2.000 / −2.002）；
    # 沿焊缝扫查 Δy 的包络对称、峰在 Δy = 0
    lossless = Material("lossless", 7850.0, 5900.0, 3230.0)
    probe = WedgeArray(n_el=1, width=0.6e-3, wedge_deg=0.0, height=0.0, x_center=0.0, elevation=2e-3)
    peak = lambda fl, y=0.0: np.abs(analytic(simulate_fmc(probe, None, lossless, None, [fl], "L", 25e6, 2048,
                                                          views=[("L", "L")], y=y))).max()
    for make in (lambda d: Pore((0.0, d), 1e-3, y_center=0.0), lambda d: DiscFBH((0.0, d), 2e-3, y_center=0.0)):
        slope = np.log(peak(make(80e-3)) / peak(make(40e-3))) / np.log(2)
        assert abs(slope + 2) < 0.02, slope
    dy = np.linspace(-6e-3, 6e-3, 13)
    env = np.array([peak(Pore((0.0, 30e-3), 1e-3, y_center=0.0), y) for y in dy])
    assert np.argmax(env) == 6 and np.allclose(env, env[::-1], rtol=1e-12) and np.all(np.diff(env[6:]) < 0)


def test_point_flaws_and_split_cracks_keep_auld_reciprocity():
    # 气孔、平底孔圆盘、自动分块的长裂纹（含尖端衍射），混合波型 + 底面视图、2.5D / 点目标因子
    T, probe = 20e-3, WedgeArray(n_el=6, elevation=8e-3)
    views = [("L", "T"), ("T", "L"), ("T", "T"), ("T", "TL"), ("TL", "T"), ("LT", "TT"), ("TT", "LT")]
    long_crack = Crack((-15e-3, 10e-3), 8e-3, 60.0, n_pts=160, tip_diffraction=True)
    assert len(split_flaw(long_crack, probe, 2 * np.pi * 4.4e6 / STEEL.ct)) > 1
    for fl in (Pore((-16e-3, 9e-3), 1e-3, y_center=1e-3), DiscFBH((-15e-3, 12e-3), 3e-3, 20.0, y_center=-0.5e-3), long_crack):
        rf = simulate_fmc(probe, REXOLITE, STEEL, T, [fl], fs=25e6, n_t=1024, views=views, roughness=30e-6)
        assert np.abs(rf).max() > 0
        assert np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max()), type(fl).__name__
    # 球面适配 L_y 对 (入射, 散射) 波型对称：气孔与 SDH 一样满足 c_b^{3/2} A_ab(e_i, e_s) = c_a^{3/2} A_ba(−e_s, −e_i)
    E, f = np.c_[np.cos([0.1, 1.3, 2.9]), np.sin([0.1, 1.3, 2.9])], np.array([1e6, 3e6])
    p = Pore((0, 0), 1e-3)
    ab, ba = p.amplitude(E, E, f, STEEL, "L", "T"), p.amplitude(-E, -E, f, STEEL, "T", "L").transpose(0, 2, 1)
    assert np.allclose(STEEL.ct ** 1.5 * ab, STEEL.cl ** 1.5 * ba, rtol=1e-12, atol=0)


def test_long_crack_blocks_converge_and_one_block_is_the_original():
    probe = WedgeArray(n_el=16, x_center=-30e-3)
    short = Crack((-8e-3, 8e-3), 0.4e-3, 60.0, n_pts=8)
    assert split_flaw(short, probe, 2 * np.pi * 4.4e6 / STEEL.ct)[0] is short   # m = 1：原对象，结果与不分块逐位相同
    cr = Crack((-8e-3, 8e-3), 10e-3, 60.0, n_pts=256, tip_diffraction=True)
    k_max = 2 * np.pi * 4.38e6 / STEEL.ct
    m = len(split_flaw(cr, probe, k_max))
    r_min = np.hypot(*(probe.elements() - cr.center).T).min()
    assert m == int(np.ceil(10e-3 / (np.sqrt(np.pi * r_min / (2 * k_max)) / 4)))           # 每块 k L_b² / r ≤ π/32
    blocks = split_flaw(cr, probe, k_max, m)
    y, n, w = cr.surface()
    pos = np.vstack([np.array(b.center) + b.surface()[0] for b in blocks])     # 面元只是重新归块，绝对位置、法向、权重不变
    assert np.allclose(np.sort(pos, 0), np.sort(np.array(cr.center) + y, 0), atol=1e-15)
    assert np.isclose(sum(b.surface()[2].sum() for b in blocks), w.sum()) and sum(len(b.tips()) for b in blocks) == 2
    # 对逐 2 个面元一块（m = 128，近似逐面元精确）的 FMC 相对误差：自动块数 m = 17 为 0.045、2m 为 0.012；
    # 只按 Fresnel 判据（m/4 = 4 块）为 0.26，不分块为 0.21——块边界线性化相位的斜率折角
    fmc = {k: simulate_fmc(probe, REXOLITE, STEEL, None, split_flaw(cr, probe, k_max, k), "T", 25e6, 1024) for k in (m // 4, m, 2 * m, 128)}
    err = [np.linalg.norm(fmc[k] - fmc[128]) / np.linalg.norm(fmc[128]) for k in (m // 4, m, 2 * m)]
    assert err[0] > 4 * err[1] and err[1] > err[2] and err[1] < 0.06, err
