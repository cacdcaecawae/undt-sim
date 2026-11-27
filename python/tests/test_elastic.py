"""弹性界面系数与横通孔全波型精确解的自检：边界条件（有限差分独立核对）、能流守恒、互易、高频极限、FMC 互易。"""
import numpy as np
from scipy.special import hankel1, jv

from undt.forward import simulate_fmc
from undt.materials import REXOLITE, STEEL, WATER
from undt.physics import r_free_matrix, t_fluid_solid
from undt.probe import WedgeArray
from undt.scatter import SDH

W = 2 * np.pi * 2.25e6
LAM, MU = STEEL.rho * (STEEL.cl**2 - 2 * STEEL.ct**2), STEEL.rho * STEEL.ct**2


def _dT(e):
    return np.array([-e[1], e[0]])


def _plane(c, e, d, amp):
    """位移平面波 amp·d·e^{i(ω/c) e·x}，e 可为复数（倏逝波）。"""
    return lambda x, z: amp * d * np.exp(1j * W / c * (e[0] * x + e[1] * z))


def _stress(u, h=1e-9):
    """z=0 面上的 (σ_zz, σ_xz)，位移场 u(x,z) 的中心差分（不用平面波应力公式）。"""
    ux, uz = (lambda x, z: u(x, z)[0]), (lambda x, z: u(x, z)[1])
    exx, ezz = (ux(h, 0) - ux(-h, 0)) / (2 * h), (uz(0, h) - uz(0, -h)) / (2 * h)
    exz = (ux(0, h) - ux(0, -h) + uz(h, 0) - uz(-h, 0)) / (4 * h)
    return LAM * (exx + ezz) + 2 * MU * ezz, 2 * MU * exz


def test_fluid_solid_transmission_bc_and_energy_in_all_three_regions():
    # Rexolite→钢：第一临界 sin=0.395，第二临界 0.721；Ts 的偏振按 d_T = (−e_z, e_x)
    m1, m2 = REXOLITE, STEEL
    for s1 in (0.2, 0.55, 0.85):
        tp, ts, R = t_fluid_solid(np.array(s1), m1, m2)
        p, c1 = s1 / m1.cl, np.sqrt(1 - s1**2)
        sp, ss = m2.cl * p, m2.ct * p
        cp, cs = np.sqrt(1 - sp**2 + 0j), np.sqrt(1 - ss**2 + 0j)
        eP, eS = np.array([sp, cp]), np.array([ss, cs])
        u = lambda x, z: (_plane(m2.cl, eP, eP, tp)(x, z) + _plane(m2.ct, eS, _dT(eS), ts)(x, z)) / (-1j * W)
        szz, sxz = _stress(u)
        pres = m1.rho * m1.cl * (1 + R)                    # 流体侧 z=0 处声压（入射 + 反射）
        uz_fluid = c1 * (1 - R) / (-1j * W)
        scale = m1.rho * m1.cl
        assert abs(szz + pres) < 1e-7 * scale and abs(sxz) < 1e-7 * scale
        assert abs(u(0, 0)[1] - uz_fluid) < 1e-12 / W
        e_out = (c1 * m1.rho * m1.cl * abs(R) ** 2 + m2.rho * m2.cl * abs(tp) ** 2 * cp.real
                 + m2.rho * m2.ct * abs(ts) ** 2 * cs.real)
        assert abs(e_out - m1.rho * m1.cl * c1) < 1e-10 * m1.rho * m1.cl


def test_free_surface_matrix_bc_energy_and_reciprocity():
    m = STEEL
    for mode, sins in (("L", (0.0, 0.3, 0.7, 0.95)), ("T", (0.0, 0.3, 0.5, 0.6, 0.9))):  # SV 临界角 sin=0.547
        for s in sins:
            Rpp, Rps, Rsp, Rss = r_free_matrix(np.array(s), m, mode)
            p = s / m.c(mode)
            sp, ss = p * m.cl, p * m.ct
            cp, cs = np.sqrt(1 - sp**2 + 0j), np.sqrt(1 - ss**2 + 0j)
            eP, eS = np.array([sp, -cp]), np.array([ss, -cs])           # 反射波向上（固体在 z<0）
            if mode == "L":
                ei = np.array([sp, cp])
                waves = [_plane(m.cl, ei, ei, 1), _plane(m.cl, eP, eP, Rpp), _plane(m.ct, eS, _dT(eS), Rps)]
                flux = m.cl * cp.real * (1 - abs(Rpp) ** 2) - m.ct * cs.real * abs(Rps) ** 2
            else:
                ei = np.array([ss, cs])
                waves = [_plane(m.ct, ei, _dT(ei), 1), _plane(m.ct, eS, _dT(eS), Rss), _plane(m.cl, eP, eP, Rsp)]
                flux = m.ct * cs.real * (1 - abs(Rss) ** 2) - m.cl * cp.real * abs(Rsp) ** 2
            szz, sxz = _stress(lambda x, z: sum(w(x, z) for w in waves))
            scale = W / m.c(mode) * (LAM + 2 * MU)
            assert abs(szz) < 1e-9 * scale and abs(sxz) < 1e-9 * scale
            assert abs(flux) < 1e-10 * m.c(mode)                          # 法向能流守恒（含倏逝区）
    R0 = r_free_matrix(np.array(0.0), m, "L")                              # 正入射：无波型转换，位移反射 −1
    assert R0[1] == 0 and R0[2] == 0 and np.isclose(R0[0], -1)
    Rg = r_free_matrix(np.array(1.0), m, "L")                              # P 掠射：有限，R_PP → −1，转换 → 0
    assert np.isclose(Rg[0], -1) and abs(Rg[1]) < 1e-12 and np.isfinite(Rg).all()
    tp, ts, R = t_fluid_solid(np.linspace(0, 0.9, 10), WATER, WATER)        # 同种介质界面：全透射、无反射
    assert np.allclose(tp, 1) and np.allclose(R, 0) and not np.any(ts)
    s = np.linspace(0.01, 0.99, 50)                                        # 转换波互易：能流归一化后等大反号
    _, Rps, Rsp, _ = r_free_matrix(s, m, "L")
    ss = s * m.ct / m.cl
    assert np.allclose(Rps * m.ct * np.sqrt(1 - ss**2), -Rsp * m.cl * np.sqrt(1 - s**2), rtol=1e-12)


def _wall_traction(mode, d):
    """级数势函数 → 中心差分求位移、应变、应力（不用推导里的应力公式），孔壁牵引力 / 入射波应力量级。"""
    h = SDH((0, 0), 0.5e-3)
    f = np.array([3e6])
    kp, ks = 2 * np.pi * f[0] / STEEL.cl, 2 * np.pi * f[0] / STEEL.ct
    lam = (STEEL.cl / STEEL.ct) ** 2 - 2          # μ = 1
    from undt.scatter import _sdh_series
    same, conv = (c[0] for c in _sdh_series(h.radius, [kp], [ks], mode))
    n = np.arange(len(same))
    eps = np.where(n == 0, 1, 2) * 1j**n

    def pot(x, y):
        r, t = np.hypot(x, y)[..., None], np.arctan2(y, x)[..., None]
        if mode == "L":
            return ((eps * (jv(n, kp * r) + same * hankel1(n, kp * r)) * np.cos(n * t)).sum(-1),
                    (eps * conv * hankel1(n, ks * r) * np.sin(n * t)).sum(-1))
        return ((eps * conv * hankel1(n, kp * r) * np.sin(n * t)).sum(-1),
                (eps * (jv(n, ks * r) + same * hankel1(n, ks * r)) * np.cos(n * t)).sum(-1))

    def u(x, y):  # u = ∇φ + (∂ψ/∂y, −∂ψ/∂x)
        (px, sx), (mx, tx), (py, sy), (my, ty) = pot(x + d, y), pot(x - d, y), pot(x, y + d), pot(x, y - d)
        return (px - mx + sy - ty) / (2 * d), (py - my - sx + tx) / (2 * d)

    th = np.linspace(0, 2 * np.pi, 13)[:-1]
    x, y = h.radius * np.cos(th), h.radius * np.sin(th)
    (a1, b1), (a2, b2), (a3, b3), (a4, b4) = u(x + d, y), u(x - d, y), u(x, y + d), u(x, y - d)
    exx, eyy, exy = (a1 - a2) / (2 * d), (b3 - b4) / (2 * d), (a3 - a4 + b1 - b2) / (4 * d)
    sxx, syy, sxy = lam * (exx + eyy) + 2 * exx, lam * (exx + eyy) + 2 * eyy, 2 * exy
    trac = np.hypot(np.abs(sxx * np.cos(th) + sxy * np.sin(th)), np.abs(sxy * np.cos(th) + syy * np.sin(th)))
    return trac.max() / ((lam + 2) * kp**2 if mode == "L" else ks**2)


def test_sdh_wall_is_traction_free_for_p_and_sv_incidence():
    for mode in "LT":
        r = [_wall_traction(mode, d) for d in (8e-7, 4e-7, 2e-7)]
        assert r[-1] < 1e-4                              # 残差严格 ∝ d²：纯差分截断误差，级数本身满足零牵引力
        assert all(3.9 < r[i] / r[i + 1] < 4.1 for i in range(2))


def test_sdh_four_channels_obey_elastic_reciprocity():
    h, f = SDH((0, 0), 1e-3), np.array([1e6, 2.25e6, 5e6])
    ang = np.deg2rad([0, 17, 63, 120, 181, 250])
    E = np.c_[np.cos(ang), np.sin(ang)]
    for a in "LT":
        for b in "LT":
            ab = h.amplitude(E, E, f, part=STEEL, mode_in=a, mode_out=b)
            ba = h.amplitude(-E, -E, f, part=STEEL, mode_in=b, mode_out=a).transpose(0, 2, 1)
            assert np.allclose(STEEL.c(b) ** 1.5 * ab, STEEL.c(a) ** 1.5 * ba, rtol=1e-12, atol=0)


def test_sdh_backscatter_tends_to_geometric_limit_for_p_and_sv():
    # 镜面回波 → −sqrt(a/2) e^{−2ika}；在一段 ka 上平均，把爬波（SV 下衰减慢）的振荡平均掉。
    # 剩下的是几何声学的 O(1/ka) 修正：ka 翻倍，偏差约减半
    a, e = 1e-3, np.array([[0.0, 1.0]])
    for mode in "LT":
        err = []
        for lo in (40, 80):
            k = np.linspace(lo, 1.5 * lo, 100) / a
            A = SDH((0, 0), a).amplitude(e, -e, k * STEEL.c(mode) / (2 * np.pi), part=STEEL, mode_in=mode, mode_out=mode)
            err.append(abs((A[:, 0, 0] * np.exp(2j * k * a) / np.sqrt(a / 2)).mean() + 1))
        assert err[0] < 0.03 and err[1] < 0.65 * err[0]


def test_fmc_reciprocity_with_mode_converted_views():
    # 楔块斜探头同时透射 L、T；偏轴 SDH；含 L→T、T→L 与底面同型跳的配对视图，并开 2.5D
    probe = WedgeArray(n_el=8, elevation=8e-3)
    views = [("L", "T"), ("T", "L"), ("L", "L"), ("T", "T"), ("T", "TT"), ("TT", "T"), ("LL", "T"), ("T", "LL")]
    rf = simulate_fmc(probe, REXOLITE, STEEL, 19e-3, [SDH((-20e-3, 9e-3), 1e-3)], fs=25e6, n_t=2048, views=views)
    assert np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max())
    one = simulate_fmc(probe, REXOLITE, STEEL, None, [SDH((-20e-3, 9e-3), 1e-3)], fs=25e6, n_t=2048, views=[("L", "T")])
    assert not np.allclose(one, one.swapaxes(0, 1), rtol=1e-3, atol=1e-3 * np.abs(one).max())  # 单个转换视图本身不对称


def _sdh_series_scipy(a, kp, ks, mode):
    """_sdh_series 改用导数递推之前的原式（导数用 scipy jvp / h1vp），只作对照。"""
    from scipy.special import h1vp, hankel1, jv, jvp
    F, N = len(ks), int(ks.max() * a) + 20
    fi, n = np.nonzero(np.arange(N) < np.floor(ks * a)[:, None] + 20)
    kp, ks = kp[fi], ks[fi]
    Hp, dHp, Hs, dHs = hankel1(n, kp * a), kp * h1vp(n, kp * a), hankel1(n, ks * a), ks * h1vp(n, ks * a)
    c = -ks**2 + 2 * n**2 / a**2
    m11, m12, m21, m22 = c * Hp - 2 / a * dHp, 2 * n * (dHs / a - Hs / a**2), -2 * n * (dHp / a - Hp / a**2), -c * Hs + 2 / a * dHs
    k = kp if mode == "L" else ks
    J, dJ = jv(n, k * a), k * jvp(n, k * a)
    if mode == "L":
        r1, r2 = -(c * J - 2 / a * dJ), 2 * n * (dJ / a - J / a**2)
        same, conv = (r1 * m22 - m12 * r2), (m11 * r2 - r1 * m21)
    else:
        r1, r2 = 2 * n * (dJ / a - J / a**2), c * J - 2 / a * dJ
        same, conv = (m11 * r2 + m21 * r1), (r1 * m22 + m12 * r2)
    out = np.zeros((2, F, N), complex)
    out[0][fi, n], out[1][fi, n] = same / (m11 * m22 - m12 * m21), conv / (m11 * m22 - m12 * m21)
    return out


def test_sdh_series_derivative_recurrence_matches_scipy_derivatives():
    # 导数按 f_n' = f_{n−1} − (n/x) f_n 用已算的阶数（同 C++），对原来的 jvp / h1vp 逐项，系数相对各频点最大项。
    # 实测：0.2 / 1 mm 5e-13 / 7e-15；20 mm 横波在 n 略大于 k_s·a（199 对 182）处 6.4e-11，散射幅值 8e-12。两种导数对 mpmath 精确值
    # 同为 J' 1.6e-12、H' 1e-13，差别是 2×2 边界方程在转折区把 1e-13 级的导数误差放大，不是哪一个错
    from undt.scatter import _sdh_series
    f = np.linspace(0.3e6, 6e6, 40)
    for a in (0.2e-3, 1e-3, 20e-3):
        for mode in "LT":
            kp, ks = 2 * np.pi * f / STEEL.cl, 2 * np.pi * f / STEEL.ct
            new, old = np.array(_sdh_series(a, kp, ks, mode)), _sdh_series_scipy(a, kp, ks, mode)
            err = (np.abs(new - old) / np.abs(old).max(-1, keepdims=True)).max()
            assert np.isfinite(new).all() and err < (2e-10 if a > 10e-3 else 1e-12), (a, mode, err)


def test_large_sdh_series_is_finite_over_the_whole_band_and_matches_single_frequencies():
    # 2.25 MHz、bw 0.6、25 MHz、2048 点（349 个带内频点）：整批共用最高频阶数时半径 10 / 20 mm 有 7 / 57 个频点 NaN。
    # 逐频点截断后全频带有限，且与逐频点单算逐位相同（20 mm 隔 8 个取一个频点，保留最低与最高频：溢出条件不变、测试省时）
    f = np.fft.rfftfreq(2048, 1 / 25e6)
    f = f[(WedgeArray().spectrum(f) > 1e-3) & (f > 0)]
    e = np.array([[0.0, 1.0], [0.6, 0.8]])
    for a, ff in ((10e-3, f), (20e-3, np.r_[f[:-1:8], f[-1]])):
        for mi, mo in ("LL", "TT", "LT", "TL"):
            A = SDH((0, 0), a).amplitude(e, -e, ff, part=STEEL, mode_in=mi, mode_out=mo)
            assert np.isfinite(A).all(), (a, mi + mo)
            for k in (0, len(ff) // 3, len(ff) - 1):
                one = SDH((0, 0), a).amplitude(e, -e, ff[k:k + 1], part=STEEL, mode_in=mi, mode_out=mo)
                assert np.allclose(A[k], one[0], rtol=1e-12, atol=0)


def test_fluid_solid_coefficients_are_finite_and_continuous_at_exact_critical_angles():
    # REXOLITE → 钢：精确第一、第二临界角（sin = c1/cL、c1/cT）与掠射处旧式是 0·∞ = NaN；±1e-9 邻域内连续（平方根支点，变化 ~1e-4）
    for s in (REXOLITE.cl / STEEL.cl, REXOLITE.cl / STEEL.ct, 1.0):
        at = np.array(t_fluid_solid(np.array(s), REXOLITE, STEEL))
        assert np.isfinite(at).all(), s
        for d in (-1e-9, 1e-9):
            if s + d <= 1:
                assert np.abs(np.array(t_fluid_solid(np.array(s + d), REXOLITE, STEEL)) - at).max() < 1e-3, (s, d)
    tp, ts, R = t_fluid_solid(np.array(1.0), REXOLITE, STEEL)               # 掠射：不透射、全反射
    assert tp == 0 and ts == 0 and np.isclose(R, -1)
    s = np.linspace(0.05, 0.95, 37)                                        # 非临界处与旧式（阻抗 ρc/cos 的 Brekhovskikh 形式）一致
    p = s / REXOLITE.cl
    cos1, cosp, coss = (np.sqrt(1 - x**2 + 0j) for x in (s, STEEL.cl * p, STEEL.ct * p))
    z1, zp, zs = REXOLITE.rho * REXOLITE.cl / cos1, STEEL.rho * STEEL.cl / cosp, STEEL.rho * STEEL.ct / coss
    s2, c2 = 2 * STEEL.ct * p * coss, 1 - 2 * (STEEL.ct * p) ** 2
    d = zp * c2**2 + zs * s2**2 + z1
    old = (2 * zp * c2 / d * REXOLITE.rho * REXOLITE.cl / (STEEL.rho * STEEL.cl),
           2 * zs * s2 / d * REXOLITE.rho * REXOLITE.cl / (STEEL.rho * STEEL.ct), (zp * c2**2 + zs * s2**2 - z1) / d)
    assert np.allclose(t_fluid_solid(s, REXOLITE, STEEL), old, rtol=1e-12, atol=1e-15)
