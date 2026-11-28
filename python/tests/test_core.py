"""物理自检：每个核心模型都对照一个解析/精确解或守恒律。"""
import numpy as np
from scipy.special import h1vp, hankel1, jv, jvp

from undt.forward import simulate_fmc
from undt.imaging import tfm, tof
from undt.materials import REXOLITE, STEEL, WATER
from undt.physics import (beam_field, beam_pulse, contact_directivity, element_fields, elevation_factor, fermat,
                          focal_law, r_free, t_fluid_solid)
from undt.probe import WedgeArray
from undt.scatter import SDH, Hole


def test_fermat_obeys_snell():
    rng = np.random.default_rng(1)
    src = np.c_[rng.uniform(-0.05, 0, 200), rng.uniform(-0.03, -0.005, 200)]
    pts = np.c_[rng.uniform(-0.02, 0.05, 200), rng.uniform(0.001, 0.04, 200)]
    r = fermat(src, pts, 2330.0, 3230.0)
    assert np.allclose(r["sin1"] / 2330.0, r["sin2"] / 3230.0, rtol=0, atol=1e-12)


def test_wedge_to_steel_energy_conserved():
    # 第二临界角以下（P 波超临界后为倏逝波，法向能流为 0，用 Re(cos) 自动处理）
    m1, m2 = REXOLITE, STEEL
    s1 = np.linspace(0, 0.7, 50)
    tp, ts, r = t_fluid_solid(s1, m1, m2)
    p = s1 / m1.cl
    cos1 = np.sqrt(1 - s1**2)
    cosp, coss = np.sqrt(1 - (m2.cl * p) ** 2 + 0j), np.sqrt(1 - (m2.ct * p) ** 2 + 0j)
    e_in = m1.rho * m1.cl * cos1
    e_out = (e_in * np.abs(r) ** 2 + m2.rho * m2.cl * np.abs(tp) ** 2 * cosp.real
             + m2.rho * m2.ct * np.abs(ts) ** 2 * coss.real)
    assert np.allclose(e_out, e_in, rtol=1e-10)


def test_backwall_total_reflection_beyond_critical():
    s = np.linspace(0.6, 0.99, 20)  # 横波入射角超过临界角 asin(ct/cl)≈33°
    assert np.allclose(np.abs(r_free(s, STEEL, "T")), 1)


def test_contact_directivity_limits():
    # Miller-Pursey：法向为 1，掠射为 0，且在铝/钢的 κ 下单调减小
    d = contact_directivity(np.sin(np.deg2rad(np.arange(0, 91))), STEEL)
    assert np.isclose(d[0], 1) and np.isclose(d[-1], 0, atol=1e-12) and np.all(np.diff(d) <= 0)


def test_line_source_model_matches_exact_rayleigh_sommerfeld():
    # 同一种流体（界面"透明"）中，细分的 3 mm 阵元：射线线源模型 vs 精确 2D Rayleigh-Sommerfeld 积分
    probe = WedgeArray(n_el=1, width=3e-3, wedge_deg=0.0, height=5e-3, x_center=0.0, n_seg=12)
    f = np.array([2.25e6])
    k = 2 * np.pi * f[0] / WATER.cl
    ang = np.deg2rad(np.linspace(-20, 20, 9))
    pts = np.c_[40e-3 * np.sin(ang), -5e-3 + 40e-3 * np.cos(ang)]
    V, _ = element_fields(probe, WATER, WATER, pts, f, mode="L")
    n = 4000
    y = ((np.arange(n) + 0.5) / n - 0.5) * 3e-3
    d = np.hypot(pts[:, 0, None] - y, pts[:, 1, None] + 5e-3)
    exact = k / 2 * hankel1(0, k * d).sum(axis=1) * (3e-3 / n)  # p/(ρc v0) = (k/2)∫H0(kr)dy
    assert np.allclose(V[0, 0], exact, rtol=0.02, atol=0.02 * np.abs(exact).max())


def test_kirchhoff_hole_backscatter_matches_exact_series():
    # 软（Dirichlet）圆柱 ka=20 背散射：Kirchhoff vs 分离变量精确解（幅值和相位都比）；
    # 弹性空洞（SDH 精确解）在高频下与软圆柱一致、与刚性圆柱反号 —— 这决定了回波极性
    a, k = 1e-3, 20e3
    e = np.array([[0.0, 1.0]])
    A = Hole((0, 0), a, n_pts=2048).amplitude(e, -e, np.array([k]))[0, 0, 0]
    n = np.arange(80)
    pre = -np.sqrt(2 / (np.pi * k)) * np.exp(-1j * np.pi / 4) * np.where(n == 0, 1, 2) * (-1.0) ** n
    soft, rigid = np.sum(pre * jv(n, k * a) / hankel1(n, k * a)), np.sum(pre * jvp(n, k * a) / h1vp(n, k * a))
    assert abs(A - soft) < 0.1 * abs(soft)
    sdh = SDH((0, 0), a).amplitude(e, -e, np.array([k]))[0, 0, 0]
    assert abs(sdh - soft) < 0.05 * abs(soft) and abs(sdh + rigid) < 0.05 * abs(rigid)


def test_elevation_factor_matches_direct_integral():
    # 闭式 G/H vs 直接对两个阵元的 Fresnel 衍射因子乘积沿 y 数值积分（R_t ≠ R_r，近场到远场过渡区）
    from scipy.special import fresnel
    H, k, Rt, Rr = 10e-3, 2 * np.pi / 2.8e-3, 12e-3, 30e-3
    # 5 µm 步长：±0.3 m 处 Fresnel 振荡一周仍有约 45 个点；实测与闭式相对差 1.139e-7（1 µm 步长 1.154e-7，门限 2e-3），快 5 倍
    y = np.linspace(-0.3, 0.3, 120001)

    def E(R):  # 阵元的出平面衍射因子，深近场 → 1
        s = np.sqrt(k / (np.pi * R))
        S1, C1 = fresnel((H / 2 - y) * s)
        S2, C2 = fresnel((-H / 2 - y) * s)
        return np.exp(-1j * np.pi / 4) / np.sqrt(2) * ((C1 - C2) + 1j * (S1 - S2))

    direct = np.trapezoid(E(Rt) * E(Rr), y) / H
    closed = elevation_factor(H, np.array(Rt + Rr), np.array([k]))[0]
    assert abs(direct - closed) < 2e-3 * abs(closed)
    assert np.isclose(elevation_factor(H, np.array(1e-6), np.array([k]))[0], 1, atol=1e-2)  # 深近场 → 纯 2D


def test_beam_pulse_matches_frequency_sum_including_skip():
    # 快速时域合成 vs 逐频点求和（beam_field；底面以下用 skip_T 的镜像法，独立于展开坐标的写法）
    probe, T = WedgeArray(n_el=8, x_center=-30e-3), 19.05e-3
    f = np.arange(0.1e6, 4.6e6, 20e3)
    spec = probe.spectrum(f)
    f, spec = f[spec > 1e-3], spec[spec > 1e-3]
    delays = focal_law(probe, REXOLITE, STEEL, 60.0, "T")
    # 逐点对照，网格疏密不改判据：x 步长 1 mm 与 0.5 mm 实测相对误差同为 1.17 / 1.36 / 1.53 %（门限 5 %）、峰位都对，参考解少算一半
    X, Z = np.meshgrid(np.arange(-25, 30, 1.0) * 1e-3, np.arange(0.25, 2 * T * 1e3, 1.0) * 1e-3)
    pts = np.c_[X.ravel(), Z.ravel()]
    up = pts[:, 1] <= T
    ref = np.zeros((len(f), len(pts)), complex)
    ref[:, up] = beam_field(probe, REXOLITE, STEEL, pts[up], f, delays)
    ref[:, ~up] = beam_field(probe, REXOLITE, STEEL, np.c_[pts[~up, 0], 2 * T - pts[~up, 1]], f, delays, skip_T=T)
    snap = beam_pulse(probe, REXOLITE, STEEL, pts, f, spec, delays, "T", T)
    for t in (14e-6, 20e-6, 26e-6):                     # 直射区、跨底面、跳跃区
        exact = np.exp(-2j * np.pi * f * t) @ (spec[:, None] * ref)
        got = snap(t)
        assert np.linalg.norm(got - exact) < 0.05 * np.linalg.norm(exact)
        assert np.argmax(np.abs(got)) == np.argmax(np.abs(exact))


def test_beam_pulse_backwall_row_is_direct_and_reflection_starts_past_t():
    # 展开坐标的端点约定 [0, T] 直射、(T, 2T] 经一次底面反射。旧版 floor(z/T) 把 z = T 这一行算成一次反射：接触式纵波近正入射
    # r_free ≈ −1，底面那一行提前反相。现在 z = T 与 T − 10 nm 连续，T + 10 nm 与 T + 20 nm 连续，跨过 T 才乘 r_free（反相、幅值相当）
    probe, T = WedgeArray(n_el=8, x_center=0.0, wedge_deg=0.0, height=0.0), 20e-3
    f = np.arange(0.1e6, 4.6e6, 20e3)
    spec = probe.spectrum(f)
    f, spec = f[spec > 1e-3], spec[spec > 1e-3]
    pts = np.array([[0.0, T - 1e-8], [0.0, T], [0.0, T + 1e-8], [0.0, T + 2e-8]])
    v = beam_pulse(probe, None, STEEL, pts, f, spec, np.zeros(8), "L", T)(T / STEEL.cl)
    assert abs(v[1] - v[0]) < 1e-3 * abs(v[1]) and abs(v[3] - v[2]) < 1e-3 * abs(v[2])
    assert (v[2] / v[1]).real < -0.9 and abs(abs(v[2] / v[1]) - 1) < 0.1


def test_wide_band_probe_gives_finite_fmc():
    # 相对带宽 1.0 时高斯谱在 f=0 处约 0.06，DC 会进带；k=0 曾让 2.5D 因子除零 → 整个 FMC 变 NaN
    probe = WedgeArray(n_el=4, f0=1e6, bw=1.0, elevation=10e-3)
    rf = simulate_fmc(probe, REXOLITE, STEEL, None, [Hole((-30e-3, 10e-3), 1e-3)], n_t=1024)
    assert np.isfinite(rf).all() and np.abs(rf).max() > 0


def test_tfm_locates_side_drilled_hole():
    probe, T, fs = WedgeArray(), 19.05e-3, 25e6
    hole = Hole((-12e-3, 10e-3), 0.5e-3)
    rf = simulate_fmc(probe, REXOLITE, STEEL, T, [hole], fs=fs, n_t=2048)
    X, Z = np.meshgrid(np.arange(-17, -7, 0.1) * 1e-3, np.arange(5, 15, 0.1) * 1e-3)
    pts = np.c_[X.ravel(), Z.ravel()]
    peak = pts[np.argmax(tfm(rf, fs, tof(probe, REXOLITE, STEEL, pts)))]
    assert np.hypot(*(peak - hole.center)) < 0.72e-3  # 半个横波波长
