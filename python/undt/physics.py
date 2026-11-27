"""声线追踪、界面系数与 2D 声束模型。

约定：x 沿工件表面，z 向下为正；工件上表面 z=0，楔块在 z<0，底面 z=T。
时谐因子 e^{-iωt}（与 Schmerr 教材一致），传播相位为 e^{+ikr}。
"展开"坐标：z∈(T, 2T] 表示经一次底面反射的镜像区（二次波），直线声线即可。
偏振约定（全库唯一）：传播方向 e=(e_x, e_z) 的平面波，P 波位移沿 d_L = e，SV 波位移沿 d_T = (−e_z, e_x)。
透射/反射系数都是这个约定下的位移（= 速度）幅值比。
"""
import numpy as np

from . import _kernels as _k


def fermat(src, pts, c1, c2, n_iter=40):
    """两层介质（界面 z=0）中 src→pts 的 Fermat 声线，src 与 pts 形状可广播。

    src 在 z<0（声速 c1），pts 在 z>0（声速 c2）。走时对界面交点 xi 是凸函数、导数单调，
    所以向量化二分即可：不需要初值，不会发散，40 次迭代精度 ~1e-13 m。
    """
    xs, zs, xt, zt = np.broadcast_arrays(src[..., 0], src[..., 1], pts[..., 0], pts[..., 1])
    if _k.fermat_xi is not None:
        xi = _k.fermat_xi(*(np.ascontiguousarray(a, float).ravel() for a in (xs, zs, xt, zt)),
                          float(c1), float(c2), n_iter).reshape(xs.shape)
    else:
        lo, hi = np.minimum(xs, xt), np.maximum(xs, xt)
        for _ in range(n_iter):
            xi = 0.5 * (lo + hi)
            g = (xi - xs) / (c1 * np.hypot(xi - xs, zs)) - (xt - xi) / (c2 * np.hypot(xt - xi, zt))
            lo, hi = np.where(g > 0, lo, xi), np.where(g > 0, xi, hi)
        xi = 0.5 * (lo + hi)
    r1, r2 = np.hypot(xi - xs, zs), np.hypot(xt - xi, zt)
    return {"t": r1 / c1 + r2 / c2, "r1": r1, "r2": r2,
            "sin1": (xi - xs) / r1, "cos1": -zs / r1, "sin2": (xt - xi) / r2, "cos2": zt / r2}


def fermat_bounce(src, pts, c1, ca, cb, T, n_iter=64):
    """经底面 z=T 反射一次（可转换波型）的 Fermat 声线，src 与 pts 形状可广播。

    src 在楔块里（z<0，声速 c1）或贴在工件表面（z=0，接触式，c1 取 ca）；工件内先以 a 波（ca）下行到底面，再以 b 波（cb）上行到 pts。
    界面全部平行，水平慢度 p 守恒（广义 Snell：sinθ1/c1 = sinθa/ca = sinθb/cb）；水平位移 X(p) = Σ h·tanθ 随 p 单调增、
    值域为全体实数（p → ±1/max c 时 tan → ∞），所以对 p 二分：不需初值、不会发散，64 次到浮点精度。
    sin 带水平传播方向的符号；xi 为入射点、xb 为底面反射点的 x。
    """
    xs, zs, xt, zt = np.broadcast_arrays(src[..., 0], src[..., 1], pts[..., 0], pts[..., 1])
    h1, hb, dx = -zs, T - zt, xt - xs
    # 只有长度 > 0 的段参与：目标恰在底面（hb = 0）时末段不限制 p，声线正好落到目标（接触式 h1 = 0 同理）
    on1, onb = h1 > 0, hb > 0
    if _k.bounce_p is not None:
        p = _k.bounce_p(*(np.ascontiguousarray(v, float).ravel() for v in (dx, h1, hb)),
                        float(c1), float(ca), float(cb), float(T), n_iter).reshape(dx.shape)
    else:
        pmax = 1 / np.maximum(np.maximum(np.where(on1, c1, 0.0), ca), np.where(onb, cb, 0.0))
        lo, hi = -pmax, pmax.copy()

        def tan(p, c):
            s = p * c
            return s / np.sqrt(np.maximum(1 - s * s, 1e-300))

        for _ in range(n_iter):
            p = 0.5 * (lo + hi)
            right = np.where(on1, h1 * tan(p, c1), 0.0) + T * tan(p, ca) + np.where(onb, hb * tan(p, cb), 0.0) > dx
            lo, hi = np.where(right, lo, p), np.where(right, p, hi)
        p = 0.5 * (lo + hi)
    s1, sa, sb = np.clip(p * c1, -1, 1), p * ca, np.clip(p * cb, -1, 1)
    k1, ka, kb = np.sqrt(1 - s1**2), np.sqrt(1 - sa**2), np.sqrt(1 - sb**2)
    r1, ra, rb = np.where(on1, h1 / np.where(on1, k1, 1.0), 0.0), T / ka, np.where(onb, hb / np.where(onb, kb, 1.0), 0.0)
    xi = xs + np.where(on1, h1 * s1 / np.where(on1, k1, 1.0), 0.0)
    return {"t": r1 / c1 + ra / ca + rb / cb, "r1": r1, "ra": ra, "rb": rb, "sin1": s1, "cos1": k1,
            "sina": sa, "cosa": ka, "sinb": sb, "cosb": kb, "xi": xi, "xb": xi + T * sa / ka}


def t_fluid_solid(sin1, m1, m2):
    """流体 m1（楔块近似）→ 固体 m2 的平面纵波透射。

    返回速度透射系数 (Tp, Ts) 和应力反射系数 R。应力型系数取 Brekhovskikh 形式，
    速度 = 应力 / (ρc)；超临界角时 cos 取正虚部（e^{-iωt} 下为倏逝波）。
    Ts 的偏振为 d_T(e) = (−e_z, e_x)（模块头的约定；v0.2 之前差一个负号，只影响 L/T 混合视图）。
    阻抗 z = ρc/cos 的旧式分子分母同乘 cos1·cosp，且 z_s·sin²2θs = 4 Z_s sin²θs cosθs（消去 1/coss）：
      D = Zp cos1 c2² + 4 Zs cos1 cosp sins² coss + Z1 cosp，Tp = 2 Z1 cos1 c2 / D，Ts = 4 Z1 cos1 cosp sins / D，
      R = (Zp cos1 c2² + 4 Zs cos1 cosp sins² coss − Z1 cosp) / D（Z = ρc，c2 = 1 − 2 sins²）。
    非临界处与旧式相同到舍入；精确的第一、第二临界角与掠射（Tp = Ts = 0、R = −1）都有限，旧式在那里是 0·∞。
    """
    p = sin1 / m1.cl
    cos1 = np.sqrt(1 - sin1**2 + 0j)
    cosp = np.sqrt(1 - (m2.cl * p) ** 2 + 0j)
    sins = m2.ct * p
    coss = np.sqrt(1 - sins**2 + 0j)
    Z1, Zp, Zs = m1.rho * m1.cl, m2.rho * m2.cl, m2.rho * m2.ct
    c2 = 1 - 2 * sins**2
    a = Zp * cos1 * c2**2 + 4 * Zs * cos1 * cosp * sins**2 * coss
    d = a + Z1 * cosp
    tp = 2 * Z1 * cos1 * c2 / d
    ts = 4 * Z1 * cos1 * cosp * sins / d if m2.ct > 0 else 0 * tp
    return tp, ts, (a - Z1 * cosp) / d


def r_free_matrix(sin_inc, m, mode="L"):
    """固体自由表面的完整反射矩阵 (R_PP, R_PS, R_SP, R_SS)，位移幅值比；R_ab = a 波入射、b 波反射。

    四个系数共用同一水平慢度 p = sin_inc / c_mode（sin_inc 是 mode 波的入射角正弦，可为负）。
    几何按底面写：固体在 z < T，入射波向下 e=(sinθ, cosθ)，反射波向上 (sinθ', −cosθ')；偏振 d_L = e、d_T = (−e_z, e_x)。
    由 σ_zz = σ_xz = 0 推得，D = 4 s_p s_s c_p c_s + κ²(1 − 2s_s²)²：
      R_PP = R_SS = (4 s_p s_s c_p c_s − κ²(1 − 2s_s²)²) / D
      R_PS = 4κ s_p c_p (1 − 2s_s²) / D，  R_SP = −4κ s_s c_s (1 − 2s_s²) / D
    s_p = p c_L，s_s = p c_T；SV 入射超过临界角时 c_p 取正虚部（反射 P 为倏逝波），|R_SS| = 1。
    其他朝向的自由面（裂纹面、孔壁）：把局部法向旋到 (0, −1) 即可套用（旋转不改变 d_T 约定）。
    """
    p = np.asarray(sin_inc) / m.c(mode)
    kap, sp, ss = m.cl / m.ct, p * m.cl, p * m.ct
    cp, cs = np.sqrt(1 - sp**2 + 0j), np.sqrt(1 - ss**2 + 0j)
    a, c2 = 4 * sp * ss * cp * cs, 1 - 2 * ss**2
    d = a + kap**2 * c2**2
    rpp = (a - kap**2 * c2**2) / d
    return rpp, 4 * kap * sp * cp * c2 / d, -4 * kap * ss * cs * c2 / d, rpp


def r_free(sin_inc, m, mode):
    """固体自由表面（底面）同型反射系数 R_PP 或 R_SS（同型时位移比 = 势函数比）。横波超临界时 |R|=1。"""
    R = r_free_matrix(sin_inc, m, mode)
    return R[0] if mode == "L" else R[3]


def contact_directivity(sin_t, m):
    """接触式法向应力线源在固体中的 P 波远场指向性（Miller-Pursey），θ=0 时为 1，掠射时为 0。"""
    k2, s2 = (m.cl / m.ct) ** 2, sin_t**2
    c, a = np.sqrt(1 - s2), k2 - 2 * s2
    return k2 * c * a / (a**2 + 4 * s2 * c * np.sqrt(k2 - s2))


def _line_sources(src, normal, bs, pts, f, m1, m2, mode, skip_T, mp=True):
    """子线源 src (S,2) 在工件内 pts (P,2) 处的速度场 (F,S,P) 与真实空间中的声线到达方向 (S,P,2)。

    远场线源 + 射线理论（与 Schmerr ls_2Dint 同类的 2D 模型）：
      v/v0 = sqrt(k1/(2πi)) · b · D(θ) · T(θ1) · e^{i(k_c1 r1 + k_c2 r2)}
             / sqrt(r1 + (c2/c1)(cos²θ1/cos²θ2) r2)
    k_c = Material.wavenumber：衰减 + KK 色散；声线几何与扩散按名义声速（f_ref 处）算。
    m1=None 为接触式：阵元直接贴在工件上，直线声线，T(θ1) 换成 Miller-Pursey 指向性。
    skip_T 不为 None：pts 是真实点，经底面 z=skip_T 反射一次。mode 为一个字母（或 "LL"/"TT"）时同型反射，用底面镜像展开；
    mode = "LT"/"TL" 时为转换反射，见 _bounce_sources。
    """
    if len(mode) == 2:
        if mode[0] != mode[1]:
            return _bounce_sources(src, normal, bs, pts, f, m1, m2, mode, skip_T, mp)
        mode = mode[0]
    c2 = m2.c(mode)
    p = pts if skip_T is None else np.c_[pts[:, 0], 2 * skip_T - pts[:, 1]]
    if m1 is None:
        # shortcut: 接触式只做了 L 波（法向应力源）；横波直探头需要 SV 指向性
        assert mode == "L", "接触式目前只支持 L 波"
        c1, dv = c2, p[None] - src[:, None]
        r = np.hypot(dv[..., 0], dv[..., 1])
        ray = {"t": r / c2, "r2": r, "sin1": dv[..., 0] / r, "cos1": dv[..., 1] / r}
        ray["sin2"], ray["cos2"] = ray["sin1"], ray["cos1"]
        amp, ph1 = (contact_directivity(ray["sin2"], m2) if mp else 1.0) / np.sqrt(r), 0
    else:
        c1 = m1.cl
        ray = fermat(src[:, None, :], p[None], c1, c2)
        tp, ts, _ = t_fluid_solid(ray["sin1"], m1, m2)
        amp = (tp if mode == "L" else ts) / np.sqrt(
            ray["r1"] + c2 / c1 * ray["cos1"] ** 2 / ray["cos2"] ** 2 * ray["r2"])
        ph1 = m1.wavenumber(f, "L")[:, None, None] * ray["r1"]
    if skip_T is not None:
        amp = amp * r_free(ray["sin2"], m2, mode)
    sin_off = ray["sin1"] * normal[1] - ray["cos1"] * normal[0]  # 声线偏离阵元法向的角度正弦
    w = 2 * np.pi * f[:, None, None]
    k1 = w / c1
    v = (np.sqrt(k1 / (2j * np.pi)) * bs * np.sinc(k1 * bs * sin_off / (2 * np.pi)) * amp
         * np.exp(1j * (ph1 + m2.wavenumber(f, mode)[:, None, None] * ray["r2"])))
    d = np.stack([ray["sin2"], ray["cos2"] if skip_T is None else -ray["cos2"]], axis=-1)
    return v, d


def _bounce_sources(src, normal, bs, pts, f, m1, m2, mode, T, mp):
    """底面转换反射声路 mode = "LT"/"TL"（a 波下行、底面转成 b 波上行）的 _line_sources。

    射线管宽度逐段累加（每过一个界面乘位移系数，段内按管宽比扩散）：
      v ∝ T_a(θ1) · R_ab(θa) / sqrt(r1 + (ca/c1)(cos²θ1/cos²θa) ra + (cb/c1)(cos²θ1/cos²θb) rb)
    同型时就是镜像展开的那个公式。R_ab 取 r_free_matrix（底面朝向正好是它的约定）。接触式没有楔块段，首段即 a 波。
    """
    a, b = mode
    ca, cb = m2.c(a), m2.c(b)
    if m1 is None:
        assert a == "L", "接触式目前只支持 L 波发射"
        c1 = ca
        ray = fermat_bounce(src[:, None, :], pts[None], c1, ca, cb, T)
        amp, ph1 = contact_directivity(ray["sina"], m2) if mp else 1.0, 0
    else:
        c1 = m1.cl
        ray = fermat_bounce(src[:, None, :], pts[None], c1, ca, cb, T)
        tp, ts, _ = t_fluid_solid(ray["sin1"], m1, m2)
        amp, ph1 = (tp if a == "L" else ts), m1.wavenumber(f, "L")[:, None, None] * ray["r1"]
    R = r_free_matrix(ray["sina"], m2, a)[1 if a == "L" else 2]
    q = ray["cos1"] ** 2 / c1
    # 目标恰在底面时末段 rb = 0 而 cosb 可为 0（fermat_bounce 的退化），这一项按 0 计，不让 0·∞ 出 NaN
    tail = np.where(ray["rb"] > 0, cb / np.where(ray["rb"] > 0, ray["cosb"], 1.0) ** 2 * ray["rb"], 0.0)
    amp = amp * R / np.sqrt(ray["r1"] + q * (ca / ray["cosa"] ** 2 * ray["ra"] + tail))
    sin_off = ray["sin1"] * normal[1] - ray["cos1"] * normal[0]
    k1 = 2 * np.pi * f[:, None, None] / c1
    ph = ph1 + m2.wavenumber(f, a)[:, None, None] * ray["ra"] + m2.wavenumber(f, b)[:, None, None] * ray["rb"]
    v = np.sqrt(k1 / (2j * np.pi)) * bs * np.sinc(k1 * bs * sin_off / (2 * np.pi)) * amp * np.exp(1j * ph)
    return v, np.stack([ray["sinb"], -ray["cosb"]], axis=-1)


def travel_time(probe, m1, m2, pts, mode="T", skip_T=None):
    """阵元中心→pts 的走时 (N, P)，声路约定同 _line_sources（skip_T = 底面 z 坐标；mode 可为 "LT"/"TL" 转换反射）。"""
    el = probe.elements()[:, None, :]
    if len(mode) == 2 and mode[0] != mode[1]:
        ca, cb = m2.c(mode[0]), m2.c(mode[1])
        return fermat_bounce(el, pts[None], ca if m1 is None else m1.cl, ca, cb, skip_T)["t"]
    mode = mode[0]
    p = pts if skip_T is None else np.c_[pts[:, 0], 2 * skip_T - pts[:, 1]]
    if m1 is None:
        d = p[None] - el
        return np.hypot(d[..., 0], d[..., 1]) / m2.c(mode)
    return fermat(el, p[None], m1.cl, m2.c(mode))["t"]


def oop_distance(probe, m1, m2, pts, mode="T", skip_T=None):
    """阵元→pts 的出平面（y 向）等效传播距离，按末段波型声速折算：Σ r_m c_m / c_末段，形状 (N, P)。"""
    el = probe.elements()
    if len(mode) == 2 and mode[0] != mode[1]:
        ca, cb = m2.c(mode[0]), m2.c(mode[1])
        ray = fermat_bounce(el[:, None], pts[None], ca if m1 is None else m1.cl, ca, cb, skip_T)
        return ((0 if m1 is None else ray["r1"] * m1.cl) + ray["ra"] * ca) / cb + ray["rb"]
    mode = mode[0]
    p = pts if skip_T is None else np.c_[pts[:, 0], 2 * skip_T - pts[:, 1]]
    if m1 is None:
        d = p[None] - el[:, None]
        return np.hypot(d[..., 0], d[..., 1])
    ray = fermat(el[:, None], p[None], m1.cl, m2.c(mode))
    return ray["r2"] + m1.cl / m2.c(mode) * ray["r1"]


def elevation_factor(H, D, k):
    """2.5D 修正因子 G/H：阵元长 H（y 向），缺陷沿 y 无限长，D = 收、发两段出平面距离之和，k: (F,) → (F, *D.shape)。

    3D 场 = 2D 场 × 阵元的 Fresnel 衍射因子 E(y)；测量信号沿缺陷积分 ∫E_t E_r dy，两个二次相位合并后化为
      G = sqrt(k/(2πiD)) ∫∫_阵元 e^{ik(y'-y'')²/(2D)} dy'dy''
        = sqrt(k/(2πiD)) · 2[H sqrt(π/2β) F(H sqrt(2β/π)) − (e^{iβH²}−1)/(2iβ)]，β = k/(2D)，F = C + iS
    近场 → 1（纯 2D），远场 → H sqrt(k/(2πiD)) ∝ D^{-1/2}。傍轴近似，阵元长度方向不偏转。
    上式只依赖 u = H sqrt(2β/π) = H sqrt(k/(πD))：G = (1 − i)[F(u) − (e^{iπu²/2} − 1)/(iπu)]，按实部、虚部全用实数运算
    （1 − cos x 写成 2 sin²(x/2) 免得小 u 处相消），与上式逐点差 ~1e-15，快约 3 倍（长裂纹分块后它是正演的大头）。
    """
    from scipy.special import fresnel
    k = np.asarray(k, float).reshape(-1, *([1] * np.ndim(D)))
    u = H * np.sqrt(k / (np.pi * D))
    S, C = fresnel(u)
    x, pu = np.pi / 2 * u * u, np.pi * u
    a, b = C - np.sin(x) / pu, S - 2 * np.sin(x / 2) ** 2 / pu
    return (a + b) + 1j * (b - a)


def elevation_point(H, dy, R, k):
    """点状缺陷（气孔、平底孔）的单程出平面因子 E(Δy; R, k) = (F(u₊) − F(u₋))/(1 + i)，F = C + iS，
    u± = (±H/2 − Δy)·sqrt(k/(πR))；Δy = 截面 y − 缺陷中心 y，k: (F,) → (F, *R.shape)。
    近场且 |Δy| < H/2 → 1，远场 ∝ R^{-1/2}；∫E_tx E_rx dy / H 就是线状缺陷的 elevation_factor（同一傍轴近似）。"""
    from scipy.special import fresnel
    k = np.asarray(k, float).reshape(-1, *([1] * np.ndim(R)))
    s = np.sqrt(k / (np.pi * R))
    S1, C1 = fresnel((H / 2 - dy) * s)
    S2, C2 = fresnel((-H / 2 - dy) * s)
    return ((C1 - C2) + 1j * (S1 - S2)) / (1 + 1j)


def elevation_noise_factor(H, R, k, n_y=2001):
    """非相干 2.5D 修正：沿 y 随机分布的点散射体（晶粒），总功率 ∝ ∫|E(y;R)|⁴ dy。返回 sqrt(∫|E|⁴dy / H)，(F, M)。

    E 是阵元长度方向的 Fresnel 衍射因子（与 elevation_factor 同一个傍轴近似）。近场 → 1（纯 2D），远场 ∝ R^{-1/2}。
    """
    from scipy.special import fresnel
    k = np.asarray(k, float)[:, None]
    out = np.empty((k.shape[0], np.size(R)))
    for m, r in enumerate(np.atleast_1d(R)):
        half = H / 2 + 4 * np.pi * r / (k.min() * H) + 4 * np.sqrt(np.pi * r / k.min())  # 远场主瓣 + Fresnel 波纹之外
        y = np.linspace(-half, half, n_y)
        s = np.sqrt(k / (np.pi * r))
        S1, C1 = fresnel((H / 2 - y) * s)
        S2, C2 = fresnel((-H / 2 - y) * s)
        e2 = ((C1 - C2) ** 2 + (S1 - S2) ** 2) / 2
        out[:, m] = np.sqrt(np.trapezoid(e2**2, y, axis=1) / H)
    return out


def element_fields(probe, m1, m2, pts, f, mode="T", skip_T=None):
    """各阵元在 pts 处的入射场 V (F, N, P) 与到达方向 (N, P, 2)。"""
    seg, bs = probe.segments(), probe.width / probe.n_seg
    V = 0
    for m in range(probe.n_seg):
        v, d = _line_sources(seg[:, m], probe.normal, bs, pts, f, m1, m2, mode, skip_T, probe.miller_pursey)
        V = V + v
    return V, d  # 方向取最后一个子源：同一阵元内子源间方向差可忽略


def beam_field(probe, m1, m2, pts, f, delays, mode="T", skip_T=None):
    """按发射延时 delays (N,) 合成的阵列声场 (F, P)。逐阵元累加以控制内存。"""
    out, bs = 0, probe.width / probe.n_seg
    for i, seg in enumerate(probe.segments()):
        v, _ = _line_sources(seg, probe.normal, bs, pts, f, m1, m2, mode, skip_T, probe.miller_pursey)
        out = out + v.sum(axis=1) * np.exp(2j * np.pi * f * delays[i])[:, None]
    return out


def beam_pulse(probe, m1, m2, pts, f, spec, delays, mode="T", T=None, n_nodes=6, span=20e-6):
    """相控阵脉冲声场的快速时域合成（交互显示用），返回 snapshot(t) → 解析信号 (P,)；
    实部 = np.real(Σ_f spec·beam_field·e^{−iωt})，即 t 时刻的瞬时声场。

    f, spec：频点 (F,) 与系统频谱（e^{−iωt} 约定）。T 不为 None 时 pts 为展开坐标：z ∈ (nT, (n+1)T]（n ≥ 1；[0, T] 为 n = 0）是经 n 次同型反射
    （底面、上表面交替）后的镜像位置，展开后声线是直线，振幅乘 r_free^n（n = 1 与 beam_field(skip_T=T) 一致）。
    做法同 forward._grains_fast：阵元场 V_i = B_i e^{iωτ_i}，光滑的 B_i 只在 n_nodes 个频率节点上算、频率上帽函数插值，
      Σ_f spec·V_i e^{iω(δ_i − t)} = Σ_k B_ik g_k(t − τ_i − δ_i)，g_k(s) = Σ_f spec·h_k(f) e^{−iωs}（|s| < span）预先算好。
    预计算和每帧都是 O(K·N·P)，与频点数无关，可以拖着滑块看。
    shortcut: 上表面在楔块下方其实不是自由面，按自由面算；n_seg > 1 时 τ 仍按阵元中心算、B 不再光滑，要改成按子源算。
    """
    fk = np.linspace(f[0], f[-1], n_nodes)
    V, d = element_fields(probe, m1, m2, pts, fk, mode)                          # (K, N, P), (N, P, 2)
    tau = travel_time(probe, m1, m2, pts, mode)
    B = V * np.exp(-2j * np.pi * fk[:, None, None] * tau)
    if T is not None:
        B = B * r_free(d[..., 0], m2, mode) ** np.maximum(0, np.ceil(pts[:, 1] / T) - 1)   # [0, T] 直射、(T, 2T] 一次（z = T 属直射）
    tau = tau + np.asarray(delays)[:, None]
    s = np.arange(-span, span, 1 / (20 * f[-1]))
    h = np.clip(1 - np.abs(f[:, None] - fk) / (fk[1] - fk[0]), 0, None)          # (F, K) 帽函数
    g = (spec[:, None] * h).T @ np.exp(-2j * np.pi * np.outer(f, s))               # (K, S)

    def snapshot(t):
        x = (t - tau - s[0]) / (s[1] - s[0])
        i0 = np.clip(x.astype(int), 0, len(s) - 2)
        fr = x - i0
        ok = (x >= 0) & (x < len(s) - 1)
        return (B * (g[:, i0] * (1 - fr) + g[:, i0 + 1] * fr) * ok).sum((0, 1))

    return snapshot


def exit_point(probe, m1, m2, angle_deg, mode="T"):
    """阵列中心发出、在工件中折射角为 angle 的主声线的入射点 x。m1=None（接触式）为 x_center，与角度无关。"""
    if m1 is None:
        return probe.x_center + np.zeros(np.shape(angle_deg))
    s1 = m1.cl / m2.c(mode) * np.sin(np.deg2rad(angle_deg))
    return probe.x_center + probe.height * s1 / np.sqrt(1 - s1**2)


def focal_law(probe, m1, m2, angle_deg, mode="T", depth=None):
    """折射角 angle 的延时法则 (N,)，非负。depth=None 为平面波偏转，否则聚焦在主声线上该深度处。
    m1=None（接触式）：c1 = c2、直线走时，即有楔块公式在同种介质、height = 0 时的极限。"""
    c2 = m2.c(mode)
    c1 = c2 if m1 is None else m1.cl
    if depth is None:
        s1 = c1 / c2 * np.sin(np.deg2rad(angle_deg))
        t = probe.elements() @ np.array([s1, np.sqrt(1 - s1**2)]) / c1
        return t - t.min()
    xf = exit_point(probe, m1, m2, angle_deg, mode) + depth * np.tan(np.deg2rad(angle_deg))
    t = travel_time(probe, m1, m2, np.array([[xf, depth]]), mode)[:, 0]
    return t.max() - t
