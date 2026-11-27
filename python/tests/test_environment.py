"""真实检测环境：底面直接回波、粗糙度、楔块混响杂波、材料散斑档位、成像取样精度。"""
import numpy as np

import undt.imaging as im
from undt.forward import _backwall, _wedge_reverb, simulate_fmc
from undt.materials import MATERIALS, REXOLITE, SPECKLE, STEEL, TYPICAL_SPECKLE, section_grains, speckle_grains
from undt.physics import element_fields, fermat_bounce
from undt.probe import WedgeArray
from undt.scatter import FBH, SDH


def test_backwall_closed_form_matches_kirchhoff_strip_sum():
    # 闭式（驻相）vs 沿底面密排小平底孔逐片求和（与缺陷同一测量模型，不做驻相，各片都在自己的远场）。
    # 厚板一发一收：四个波型组合的镜面点都离横波临界角尖点（θT = 33°）一个 Fresnel 区以上——射线理论的入射场在那里本身有尖点，
    # 逐片求和会多出一个非镜面的假回波（宽带时域里晚 ~3 μs 到达，已单独确认），镜面回波本身与闭式在时域里一致到 0.01 dB。
    # 条带取镜面点 ±24 mm（再宽会碰到尖点，再窄截断余量变大）：四个通道 ≤ 2.4%；符号错或少 c 比值因子会差 100% 以上
    T, probe, f = 60e-3, WedgeArray(n_el=2, pitch=50e-3, x_center=-30e-3), np.linspace(2.2e6, 3.0e6, 4)
    el, w = probe.elements(), 0.08e-3
    for c in ("LL", "LT", "TL", "TT"):
        xb = fermat_bounce(np.array([el[0, 0], el[0, 1] + el[1, 1]]), np.array([el[1, 0], 0.0]), REXOLITE.cl,
                           STEEL.c(c[0]), STEEL.c(c[1]), T)["xb"]
        xs = np.arange(xb - 24e-3, xb + 24e-3, w)
        tp = 0.5 - 0.5 * np.cos(np.pi * np.clip(np.minimum(xs - xs[0], xs[-1] - xs) / 12e-3, 0, 1))
        ctr = np.c_[xs, np.full(len(xs), T)]
        (Va, da), (Vb, db) = (element_fields(probe, REXOLITE, STEEL, ctr, f, m) for m in c)
        # 一批角度共用同一条带。取收发方向一一配对的对角线，保留原积分的每个采样点。
        strip = FBH((0.0, 0.0), w)
        batches = np.array_split(np.arange(len(xs)), (len(xs) + 15) // 16)
        A = np.concatenate([strip.amplitude(da[0, q], -db[1, q], f, part=STEEL, mode_in=c[0],
                                            mode_out=c[1]).diagonal(axis1=1, axis2=2) for q in batches], axis=1)
        ref = (Va[:, 0] * Vb[:, 1] * A * tp).sum(1) * ((STEEL.c(c[1]) / STEEL.ct) ** 1.5 if c[1] == "L" else 1)
        got = _backwall(probe, REXOLITE, STEEL, T, f, "T", combos=[c])[:, 0, 1]
        assert np.abs(got - ref).max() < 0.04 * np.abs(ref).max(), c


def test_backwall_fmc_is_reciprocal_and_roughness_is_kirchhoff_ament():
    probe, T = WedgeArray(n_el=8, x_center=-30e-3, elevation=10e-3), 19.05e-3
    rf = simulate_fmc(probe, REXOLITE, STEEL, T, [], "T", 25e6, 1024, include_backwall=True, roughness=20e-6)
    assert np.abs(rf).max() > 0
    assert np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max())
    f, sig = np.array([1.5e6, 2.25e6, 3e6]), 30e-6
    smooth, rough = (_backwall(probe, REXOLITE, STEEL, T, f, "T", s, ["LL"])[:, 0, 0] for s in (0.0, sig))
    k = 2 * np.pi * f / STEEL.cl                                   # 自发自收正入射：cosθ = 1
    assert np.allclose(rough / smooth, np.exp(-2 * (k * sig) ** 2), rtol=1e-9)


def test_wedge_reverb_is_reciprocal_starts_at_interface_echo_and_decays():
    probe, fs, n_t, decay = WedgeArray(n_el=6, x_center=-30e-3), 25e6, 4096, 20e-6
    f_all = np.fft.rfftfreq(n_t, 1 / fs)
    band = (probe.spectrum(f_all) > 1e-3) & (f_all > 0)
    w = _wedge_reverb(probe, REXOLITE, f_all, band, probe.spectrum(f_all[band]), fs, n_t, 0.0, decay,
                      np.random.default_rng(0))
    assert np.array_equal(w, w.swapaxes(0, 1))
    el = probe.elements()
    t_ij = np.hypot(el[0, 0] - el[3, 0], el[0, 1] + el[3, 1]) / REXOLITE.cl
    t = np.arange(n_t) / fs
    assert np.all(w[0, 3, t < t_ij] == 0) and np.abs(w[0, 3, t >= t_ij][:5]).max() > 0
    u = w[0, 3] * np.exp((t - t_ij) / decay)                        # 去掉包络后应是平稳的带限噪声
    early, late = (np.sqrt(np.mean(u[(t > t_ij + a) & (t < t_ij + a + 30e-6)] ** 2)) for a in (0.0, 70e-6))
    assert 0.75 < early / late < 1.33


def test_imaging_peak_is_stable_under_subsample_shift():
    # 25 MHz 采样下对解析信号直接线性插值，峰值随亚采样偏移起伏 0.30 dB（S 扫）；相位校正插值后 < 0.05 dB
    fs, probe, T = 25e6, WedgeArray(x_center=-30e-3), 19.05e-3
    fl = [SDH((-5e-3, 12e-3), 1e-3)]
    X, Z = np.meshgrid(np.arange(-8, -2, 0.1) * 1e-3, np.arange(9, 15, 0.1) * 1e-3)
    tau = im.tof(probe, REXOLITE, STEEL, np.c_[X.ravel(), Z.ravel()], "T")
    pk = []
    for k in range(4):
        t0 = 8e-6 + k / (4 * fs)
        rf = simulate_fmc(probe, REXOLITE, STEEL, None, fl, "T", fs, 512, t0=t0)
        pk.append([im.sscan(rf, fs, probe, REXOLITE, STEEL, np.arange(45, 56.0), "T", 15e-3, 2 * T, t0=t0)[2].max(),
                   im.tfm(rf, fs, tau, saft=True, t0=t0).max()])
    ripple = 20 * np.log10(np.max(pk, 0) / np.min(pk, 0))
    assert np.all(ripple < 0.05), ripple


def test_speckle_levels_follow_their_definition_and_conserve_energy():
    # medium 的定义：默认探头横波 TFM 下，散斑 RMS 比同深度 Φ2 横通孔峰值低 35 dB
    fs, probe = 25e6, WedgeArray(x_center=-30e-3)
    X, Z = np.meshgrid(np.arange(-14, 4, 0.25) * 1e-3, np.arange(8, 16, 0.25) * 1e-3)
    tau = im.tof(probe, REXOLITE, STEEL, np.c_[X.ravel(), Z.ravel()], "T")
    run = lambda fl, g, s: im.tfm(simulate_fmc(probe, REXOLITE, STEEL, None, fl, "T", fs, 1024, grains=g, t0=8e-6, seed=s),
                                  fs, tau, t0=8e-6)
    sdh = run([SDH((-5e-3, 12e-3), 1e-3)], None, 0).max()
    noise = np.mean([np.mean(run([], speckle_grains(STEEL, (-22e-3, 12e-3), (4e-3, 20e-3), "medium", seed=s), s) ** 2)
                     for s in range(2)])
    assert abs(10 * np.log10(noise) - 20 * np.log10(sdh) + 35) < 1.5
    assert speckle_grains(STEEL, (0, 1e-3), (0, 1e-3), "none") is None
    for name, level in TYPICAL_SPECKLE.items():                    # 2D 各向同性散射衰减 πη 不能超过总衰减
        assert np.pi * SPECKLE[level] < MATERIALS[name].alpha(MATERIALS[name].f_ref, "T")


def test_roughness_also_damps_flaw_paths_via_the_backwall():
    # 单阵元、视图 T 发 / LT 收：只有接收段经底面，频域比值正好是这条声线的 Kirchhoff-Ament 因子（与 _backwall 同一表达式）
    probe, T, sig = WedgeArray(n_el=1, x_center=-25e-3), 19.05e-3, 40e-6
    fl = [SDH((-2e-3, 10e-3), 1e-3)]
    spec = lambda s: np.fft.rfft(simulate_fmc(probe, REXOLITE, STEEL, T, fl, "T", 25e6, 1024, views=[("T", "LT")], roughness=s)[0, 0])
    a, b = spec(0.0), spec(sig)
    f = np.fft.rfftfreq(1024, 1 / 25e6)
    ray = fermat_bounce(probe.elements(), np.array([fl[0].center]), REXOLITE.cl, STEEL.cl, STEEL.ct, T)
    loss = np.exp(-0.5 * (sig * 2 * np.pi * f * (ray["cosa"] / STEEL.cl + ray["cosb"] / STEEL.ct)) ** 2)
    band = np.abs(a) > 1e-6 * np.abs(a).max()
    assert np.allclose(b[band] / a[band], loss[band], rtol=1e-8) and loss[band].min() < 0.9   # 损耗确实起作用


def test_fixed_3d_speckle_has_the_same_rms_as_the_2d_level_definition():
    # 三维瓦片里的晶粒（截面 ±2 mm、cos² 权重）与旧版 2D 同档位散斑功率一致：Σ 幅值² 的面密度都是 η。
    # 4 组实现平均；12 组实测 FMC +0.08 dB、TFM +0.24 dB（单组起伏 ±0.5 / ±1 dB）
    T, probe, gx = 19.05e-3, WedgeArray(n_el=8, x_center=-25e-3), (-25e-3, 10e-3)
    rms = lambda g: np.mean(simulate_fmc(probe, REXOLITE, STEEL, None, [], "T", 25e6, 1024, grains=g) ** 2)
    new = np.mean([rms(section_grains(STEEL, T, "medium", "T", 0.05 + 0.0071 * s, gx)) for s in range(4)])
    old = np.mean([rms(speckle_grains(STEEL, gx, (0, T), "medium", "T", seed=100 + s, per_cell=4)) for s in range(4)])
    assert abs(10 * np.log10(new / old)) < 1.0
    # 10 mm 的 z 向瓦片 + 深度范围：只看 6–13 mm 时，生成的正是全厚度那组里这段深度的晶粒（逐个相同，同深度散斑不变），范围外一个都没有
    full = section_grains(STEEL, T, "medium", "T", 0.05, gx)
    sub = section_grains(STEEL, T, "medium", "T", 0.05, gx, (6e-3, 13e-3))
    inside = (full[0][:, 1] >= 6e-3) & (full[0][:, 1] <= 13e-3)
    assert 0 < inside.sum() < len(inside) and np.array_equal(sub[0], full[0][inside]) and np.array_equal(sub[1], full[1][inside])
