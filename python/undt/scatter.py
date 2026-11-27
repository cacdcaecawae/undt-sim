"""缺陷散射：弹性 Kirchhoff（任意面元，L/T 四通道）+ PTD 尖端衍射修正 + 横通孔弹性精确解。

远场散射幅值 A 的定义：单位位移平面波入射时 u_s ≈ A · e^{ikr} / sqrt(r)，相位参考点为缺陷中心；
偏振 d_L = e、d_T = (−e_z, e_x)（与 physics 一致），e_i 为入射传播方向，e_s 为散射方向。
弹性 Kirchhoff（Betti 互易定理用在缺陷面和远场圆上，辅助场取沿 −e_s 传播的 β 波平面波）：
  A_ab(e_i, e_s) = sqrt(k_b/8π) e^{−iπ/4} ∫_受照面 U_a(e_i, n) · τ_b(n, e_s) e^{i(k_a e_i − k_b e_s)·y} dS
  U_a = 入射 + 局部自由面反射 P、S 的总位移（physics.r_free_matrix），n 为指向固体的外法向；
  τ_L = (1 − 2/κ²) n + (2/κ²) e_s (e_s·n)，τ_T = d_T(e_s)(e_s·n) + e_s (d_T(e_s)·n)。
  正入射 LL 背散射时退化为旧版标量 Dirichlet 形式 sqrt(k/2π) e^{−iπ/4} ∫ (e_i·n) e^{ik(e_i−e_s)·y} dS。
Kirchhoff 本身不严格互易（受照区、倾斜因子随入射方向变，偏差 O(1/ka)）：elastic_kirchhoff 把它写成严格满足
c_b^{3/2} A_ab(e_i,e_s) = c_a^{3/2} A_ba(−e_s,−e_i) 的形式（见该函数），驻相点处与原式一致；tests 另外核对了未对称化的原式
近似互易、并与 SDH 精确解吻合，所以这一步不会掩盖归一化错误。
旧签名 amplitude(e_i, e_s, k)（part=None）仍是 v0.1 的标量 Kirchhoff，结果不变。
"""
from dataclasses import dataclass

import numpy as np

from .physics import r_free_matrix


def kirchhoff(y, n, w, e_i, e_s, k):
    """标量 Dirichlet Kirchhoff（旧签名用）。y, n: (K,2) 表面点与外法向；w: (K,) 弧长权重；e_i: (A,2)；e_s: (B,2)；k: (F,) → (F, A, B)。"""
    cos_i = e_i @ n.T
    lit = (cos_i < 0) * w * cos_i                                      # (A,K) 只积分受照面，倾斜因子 e_i·n
    ei = np.exp(1j * k[:, None, None] * (e_i @ y.T)) * lit             # (F,A,K)
    es = np.exp(-1j * k[:, None, None] * (e_s @ y.T))                  # (F,B,K)
    pre = np.sqrt(k / (2 * np.pi)) * np.exp(-1j * np.pi / 4)
    return pre[:, None, None] * (ei @ es.transpose(0, 2, 1))


def _surface_displacement(e_i, n, part, mode):
    """单位位移 mode 波（方向 e_i (A,2)）照到外法向 n (K,2) 的自由面：入射 + 反射 P、S 的总位移 U (A,K,2)，背光面为 0。

    局部系：x' = t = (−n_z, n_x)，z' = −n（把面旋成 r_free_matrix 的“底面”朝向，旋转保持 d_T 约定）。
    P 入射：U' = (s_p, c_p) + R_PP (s_p, −c_p) + R_PS (c_s, s_s)；SV 入射：U' = (−c_s, s_s) + R_SS (c_s, s_s) + R_SP (s_p, −c_p)。
    """
    t = np.c_[-n[:, 1], n[:, 0]]
    s = e_i @ t.T
    Rpp, Rps, Rsp, Rss = r_free_matrix(s, part, mode)
    p = s / part.c(mode)
    sp, ss = p * part.cl, p * part.ct
    cp, cs = np.sqrt(1 - sp**2 + 0j), np.sqrt(1 - ss**2 + 0j)
    if mode == "L":
        ux, uz = sp * (1 + Rpp) + Rps * cs, cp * (1 - Rpp) + Rps * ss
    else:
        ux, uz = cs * (Rss - 1) + Rsp * sp, ss * (1 + Rss) - Rsp * cp
    lit = (e_i @ n.T < 0)[..., None]
    return (ux[..., None] * t - uz[..., None] * n) * lit


def _traction_weight(n, e_s, part, mode):
    """τ_mode(n, e_s) (B,K,2)：沿 −e_s 传播的单位 mode 波在法向 n 面上的牵引力 / (i k ρ c²)。"""
    cn = (e_s @ n.T)[..., None]                                        # (B,K,1)
    if mode == "L":
        g = 2 * (part.ct / part.cl) ** 2
        return (1 - g) * n[None] + g * e_s[:, None, :] * cn
    d = np.c_[-e_s[:, 1], e_s[:, 0]]
    return d[:, None, :] * cn + e_s[:, None, :] * (d @ n.T)[..., None]


def _phase(k, proj):
    """e^{i k_f proj}，(F, *proj.shape)。k 等间隔（正演的频点总是）时用递推 e^{ik_0 p}·(e^{iΔk p})^m：
    累乘比逐个 exp 快几倍，误差 ~F·1e-16。"""
    k = np.asarray(k, float)
    if len(k) < 3 or not np.allclose(np.diff(k), k[1] - k[0], rtol=1e-9, atol=0):
        return np.exp(1j * k.reshape(-1, *([1] * proj.ndim)) * proj)
    out = np.empty((len(k),) + proj.shape, complex)
    out[0] = np.exp(1j * k[0] * proj)
    out[1:] = np.exp(1j * (k[1] - k[0]) * proj)
    return np.cumprod(out, axis=0, out=out)


_KA_MEMO = {}


def _ka_raw(y, n, w, e_i, e_s, f, part, mode_in, mode_out):
    # 正演的各视图会反复要同一组 (e_i, e_s)：同型视图对称化用到自己的转置，T-TT 与 TT-T 共用同两张表。只读数组防止调用方原地改
    key = (y.tobytes(), n.tobytes(), w.tobytes(), e_i.tobytes(), e_s.tobytes(), np.asarray(f).tobytes(), part, mode_in, mode_out)
    if key in _KA_MEMO:
        return _KA_MEMO[key]
    lit = (e_i @ n.T < 0).any(0)                                       # 对所有入射方向都背光的面元 U = 0，不参与积分（裂纹背面、孔的背侧）
    y, n, w = y[lit], n[lit], w[lit]
    ka, kb = 2 * np.pi * f / part.c(mode_in), 2 * np.pi * f / part.c(mode_out)
    U = _surface_displacement(e_i, n, part, mode_in) * w[:, None]      # (A,K,2)
    tau = _traction_weight(n, e_s, part, mode_out)                     # (B,K,2)
    F, A, B, K = len(f), len(e_i), len(e_s), len(w)
    P1 = _phase(ka, e_i @ y.T)
    # 同型且 e_s = −e_i（正演合并视图后的同型组正是这样）时两个相位因子逐位相同：符号翻转在浮点里是精确的
    same = mode_in == mode_out and e_s.shape == e_i.shape and np.array_equal(e_s, -e_i)
    L1 = (P1[..., None] * U).reshape(F, A, 2 * K)
    L2 = ((P1 if same else _phase(-kb, e_s @ y.T))[..., None] * tau).reshape(F, B, 2 * K)
    out = (np.sqrt(kb / (8 * np.pi)) * np.exp(-1j * np.pi / 4))[:, None, None] * (L1 @ L2.transpose(0, 2, 1))
    out.setflags(write=False)
    _KA_MEMO[key] = out
    # 总量控制在 64 MB，最新一张无论多大都留着：正演按波型组合合并视图后，同型对称化和 TL ↔ LT 互易要的正是刚算的那张
    while len(_KA_MEMO) > 1 and sum(v.nbytes for v in _KA_MEMO.values()) > 64 << 20:
        _KA_MEMO.pop(next(iter(_KA_MEMO)))
    return out


def elastic_kirchhoff(y, n, w, e_i, e_s, f, part, mode_in="T", mode_out="T"):
    """弹性 Kirchhoff 面元积分，严格互易，→ (F, A, B)。y, n, w 同 kirchhoff；f: (F,) Hz。

    同型（LL、TT）：收发两个方向的 Kirchhoff 取平均。转换（LT、TL）：都用 P 波入射的 Kirchhoff，TL 由 LT 按互易给出
    A_TL(e_i, e_s) = (c_T/c_L)^{3/2} A_LT(−e_s, −e_i)。原因：SV 入射时曲面上局部入射角跨过临界角（钢 33°），R_SS 有平方根
    支点，Kirchhoff 面场在那里失真；P 入射没有临界角。ka_p = 30 圆孔对 SDH 精确解：LT 误差 1%，SV 入射直接算的 TL 为 29%。
    shortcut: TT 只能用 SV 入射，局部入射角接近临界角（双站角约 50°–70°）时 Kirchhoff 不收敛到几何声学（高估可达 5 倍）；
    这种几何下的横通孔请用 SDH 精确解，任意形状要准需 refined KA / BEM。
    """
    if mode_in == mode_out:
        return 0.5 * (_ka_raw(y, n, w, e_i, e_s, f, part, mode_in, mode_out)
                      + _ka_raw(y, n, w, -e_s, -e_i, f, part, mode_in, mode_out).transpose(0, 2, 1))
    if mode_in == "L":
        return _ka_raw(y, n, w, e_i, e_s, f, part, "L", "T")
    return (part.ct / part.cl) ** 1.5 * _ka_raw(y, n, w, -e_s, -e_i, f, part, "L", "T").transpose(0, 2, 1)


def ptd_fringe(tips, e_i, e_s, k, length):
    """尖端衍射的 PTD 修正（边缘波）：精确半平面衍射系数 − 对称化 Kirchhoff 的端点渐近项，(F, A, B)。

    tips: [(y_e, t_in)]，y_e 为尖端（相对缺陷中心），t_in 为从尖端指向裂纹面的单位矢量。按标量软边界（Dirichlet）半平面：
      Sommerfeld D = −e^{iπ/4}/(2√(2πk)) [sec((φ−φ0)/2) − sec((φ+φ0)/2)]，φ、φ0 为 e_s、−e_i 与 t_in 的夹角 ∈ [0, 2π)
      对称化 Kirchhoff 端点项 = e^{iπ/4}/(2√(2πk)) (|sinφ| + |sinφ0|)/(cosφ + cosφ0)
    相减后因式分解（镜面方向 φ = π−φ0、阴影边界 φ = π+φ0 两条奇异线的留数正好抵消）：
      Δ = −e^{iπ/4}/(2√(2πk)) · [s/(|c| + s0) + s0/(|c0| + s)]，s = sin(φ/2)，c = cos(φ/2)
    s、|c| 只依赖 e·t_in，与受照面朝哪边无关；对 (φ, φ0) 对称，即互易。只剩双重掠射（波沿裂纹面入射、又沿面出射）
    分母为 0：分母换成 sqrt(x² + 1/(k L))（Fresnel 区宽度量级的正则化），其他方向的改变 < 1/(2kL)。
    shortcut: 用标量软边界的衍射系数，同型通道（LL、TT）各用自己的波数；弹性裂纹尖端的精确 GTD 系数
    （Achenbach-Gautesen，含 L↔T 转换）没实现，尖端回波绝对幅值与 CIVA 会有 dB 级差别，转换通道只有 Kirchhoff 自身的端点波。
    """
    k = np.asarray(k, float)[:, None, None]
    pre = -np.exp(1j * np.pi / 4) / (2 * np.sqrt(2 * np.pi * k))
    d2 = 1 / (k * length)
    out = 0
    for y_e, t_in in tips:
        c0 = np.clip(-(e_i @ t_in), -1, 1)[None, :, None]               # cosφ0
        c1 = np.clip(e_s @ t_in, -1, 1)[None, None, :]                  # cosφ
        s0, a0, s1, a1 = np.sqrt((1 - c0) / 2), np.sqrt((1 + c0) / 2), np.sqrt((1 - c1) / 2), np.sqrt((1 + c1) / 2)
        D = s1 / np.sqrt((a1 + s0) ** 2 + d2) + s0 / np.sqrt((a0 + s1) ** 2 + d2)
        ph = np.exp(1j * k * ((e_i @ y_e)[None, :, None] - (e_s @ y_e)[None, None, :]))
        out = out + pre * D * ph
    return out


def _angle(e_i, e_s):
    """从 e_i (A,2) 转到 e_s (B,2) 的有符号角 (A,B)，+x 转向 +z 为正。"""
    return np.arctan2(e_i[:, None, 0] * e_s[None, :, 1] - e_i[:, None, 1] * e_s[None, :, 0], e_i @ e_s.T)


def _segments(verts, step, closed=False):
    """折线 verts (M,2) → 面元中点、左法向 (−t_z, t_x)、弧长权重；每段至少 1 个点，间距 ≤ step。"""
    v = np.asarray(verts, float)
    if closed:
        v = np.r_[v, v[:1]]
    y, nrm, w = [], [], []
    for p0, p1 in zip(v[:-1], v[1:]):
        L = np.hypot(*(p1 - p0))
        m = max(1, int(np.ceil(L / step)))
        u = (np.arange(m) + 0.5) / m
        t = (p1 - p0) / L
        y.append(p0 + u[:, None] * (p1 - p0))
        nrm.append(np.tile([-t[1], t[0]], (m, 1)))
        w.append(np.full(m, L / m))
    return np.vstack(y), np.vstack(nrm), np.concatenate(w)


class _Flaw:
    """面元型缺陷的公共接口。子类给 center、surface() → (y 相对中心, 外法向, 弧长权重)；有自由尖端的再给 tips()。"""
    tip_diffraction = False

    def tips(self):
        return []

    def amplitude(self, e_i, e_s, f_or_k, part=None, mode_in="T", mode_out="T"):
        """part=None 为旧签名：f_or_k 是波数，标量 Kirchhoff；否则 f_or_k 是频率 (F,) Hz，弹性 Kirchhoff 四通道。→ (F, A, B)"""
        y, n, w = self.surface()
        if part is None:
            k = np.asarray(f_or_k, float)
            A = kirchhoff(y, n, w, e_i, e_s, k)
        else:
            k = 2 * np.pi * np.asarray(f_or_k, float) / part.c(mode_in)
            A = elastic_kirchhoff(y, n, w, e_i, e_s, np.asarray(f_or_k, float), part, mode_in, mode_out)
        if self.tip_diffraction and (part is None or mode_in == mode_out):
            A = A + ptd_fringe(self.tips(), e_i, e_s, k, self._ptd_length(w))
        return A

    def _ptd_length(self, w):
        return w.sum() / 2


@dataclass
class Crack(_Flaw):
    """平面型缺陷：裂纹 / 未熔合 / 未焊透（2D 条带，两个面都是自由面）。tip_diffraction=True 加两端的 PTD 尖端衍射。"""
    center: tuple
    length: float
    angle_deg: float     # 条带方向与 +x 轴的夹角（z 向下为正）
    n_pts: int = 200
    tip_diffraction: bool = False

    def _t(self):
        a = np.deg2rad(self.angle_deg)
        return np.array([np.cos(a), np.sin(a)])

    def surface(self):
        t = self._t()
        nrm = np.array([-t[1], t[0]])
        s = ((np.arange(self.n_pts) + 0.5) / self.n_pts - 0.5) * self.length
        y = s[:, None] * t
        w = np.full(self.n_pts, self.length / self.n_pts)
        return np.r_[y, y], np.r_[np.tile(nrm, (self.n_pts, 1)), np.tile(-nrm, (self.n_pts, 1))], np.r_[w, w]

    def tips(self):
        t = self._t()
        return [(-self.length / 2 * t, t), (self.length / 2 * t, -t)]


@dataclass
class PolylineCrack(_Flaw):
    """折线 / 弯曲裂纹：顶点序列 (M,2)（绝对坐标）连成的两面自由的条带。center 取顶点均值；两个端点是自由尖端。"""
    vertices: np.ndarray
    step: float = 0.05e-3
    tip_diffraction: bool = False

    @property
    def center(self):
        return tuple(np.asarray(self.vertices, float).mean(0))

    def surface(self):
        y, n, w = _segments(np.asarray(self.vertices, float) - self.center, self.step)
        return np.r_[y, y], np.r_[n, -n], np.r_[w, w]

    def tips(self):
        v = np.asarray(self.vertices, float) - self.center
        u0, u1 = v[1] - v[0], v[-2] - v[-1]
        return [(v[0], u0 / np.hypot(*u0)), (v[-1], u1 / np.hypot(*u1))]


@dataclass
class Notch(_Flaw):
    """开口矩形刻槽：槽口在 z = z_mouth（0 为上表面，T 为底面），槽底在 z = z_tip，宽 width。

    面元 = 两侧壁 + 槽底（空腔，单面，法向指向固体）；槽口那一面是工件表面本身，不建面元。
    底面刻槽配合底面视图（如 ("T", "TT")）自然形成端角回波。shortcut: 槽底两个直角不加 PTD 尖端衍射。
    """
    x: float
    z_mouth: float
    z_tip: float
    width: float
    step: float = 0.05e-3

    @property
    def center(self):
        return (self.x, (self.z_mouth + self.z_tip) / 2)

    def surface(self):
        h, d = self.width / 2, (self.z_tip - self.z_mouth) / 2
        # 逆着空腔内部绕一圈（左法向朝外）：左壁 → 槽底 → 右壁；方向随槽口在上 / 在下自动翻转
        sg = np.sign(d)
        verts = np.array([[-h, -d], [-h, d], [h, d], [h, -d]]) if sg > 0 else np.array([[h, -d], [h, d], [-h, d], [-h, -d]])
        return _segments(verts, self.step)


@dataclass
class FBH(_Flaw):
    """平底孔的反射面模型：直径 diameter 的单面平面条带，外法向与 −z 夹角 angle_deg（默认朝上对着探头）。"""
    center: tuple
    diameter: float
    angle_deg: float = 0.0
    step: float = 0.05e-3

    def surface(self):
        a = np.deg2rad(self.angle_deg)
        t = np.array([np.cos(a), np.sin(a)])
        return _segments(np.array([t, -t]) * self.diameter / 2, self.step)  # 沿 −t 走，左法向 = (sin a, −cos a)


@dataclass
class DiscFBH(FBH):
    """平底孔圆盘（3D 点状缺陷，引擎的 "fbh"）：截面内沿直径的面元同 FBH，弧长权重再乘该处弦长 2√(r² − s²)
    （s 为面元相对中心的有符号位置）——把圆盘沿 y 的宽度积进 2D 幅值。出平面的点目标因子由 forward 按 y_center 加。不加 PTD。"""
    y_center: float = 0.0
    point = True

    def surface(self):
        y, n, w = super().surface()
        a, r = np.deg2rad(self.angle_deg), self.diameter / 2
        s = y @ np.array([np.cos(a), np.sin(a)])
        return y, n, w * 2 * np.sqrt(np.maximum(r * r - s * s, 0))


@dataclass
class PolygonFlaw(_Flaw):
    """任意闭合多边形空腔：顶点 (M,2) 绝对坐标，顺逆时针都行（按有向面积定外法向）。center 取顶点均值。"""
    vertices: np.ndarray
    step: float = 0.05e-3

    @property
    def center(self):
        return tuple(np.asarray(self.vertices, float).mean(0))

    def surface(self):
        v = np.asarray(self.vertices, float) - self.center
        area = 0.5 * np.sum(v[:, 0] * np.roll(v[:, 1], -1) - np.roll(v[:, 0], -1) * v[:, 1])
        y, n, w = _segments(v if area < 0 else v[::-1], self.step, closed=True)  # 有向面积 < 0 时左法向朝外
        return y, n, w

    @classmethod
    def from_mask(cls, mask, x_grid, z_grid, step=0.05e-3):
        """二值轮廓 mask (Nz, Nx)（True = 空腔）→ PolygonFlaw。marching squares（contourpy，matplotlib 自带依赖）。
        先做 σ = 1 格的高斯平滑再取 0.5 等值线：直接对 0/1 取等值线是 0°/45° 锯齿，周长偏长约 6%，局部法向也错。
        shortcut: 只取最长的一条闭合轮廓；多个缺陷请分别建。"""
        import contourpy
        from scipy.ndimage import gaussian_filter
        smooth = gaussian_filter(np.asarray(mask, float), 1.0)
        lines = contourpy.contour_generator(x_grid, z_grid, smooth).lines(0.5)
        v = max(lines, key=len)
        if np.allclose(v[0], v[-1]):
            v = v[:-1]
        return cls(v, step)


_SDH_MEMO = {}


def _dbessel(f, n, x):
    """Bessel / Hankel 导数 f_n'(x) = f_{n−1}(x) − (n/x)·f_n(x)（n = 0：−f_1），用已算好的同一组阶数（同 C++ sdh_series）。
    f、n、x 是 _sdh_series 摊平的 (频点, 阶数) 序列：每个频点的阶数从 0 起连续且 ≥ 20 项，所以前一项就是 f_{n−1}、后一项是 f_1。
    jvp / h1vp 按 (f_{n−1} − f_{n+1})/2 每项再算两次 Bessel（默认测试集里占 2.5 s），还要多取截断外的 n + 1 阶。"""
    return np.where(n == 0, -np.roll(f, -1), np.roll(f, 1) - n / x * f)


def _sdh_series(a, kp, ks, mode):
    """圆柱空腔分离变量系数 (同型, 转换)，形状 (F, N)。mode="L"：(A_n, B_n)；mode="T"：(C_n, D_n)。见 SDH 的说明。

    孔壁应力（μ=1，κ²k_p² = k_s²），F = φ 的径向函数，G = ψ 的径向函数，c = −k_s² + 2n²/a²：
      P 入射 (φ∝cos, ψ∝sin)：σ_rr = cF − 2F'/a + 2n(G'/a − G/a²)，σ_rθ = −2n(F'/a − F/a²) − cG + 2G'/a
      SV 入射 (ψ∝cos, φ∝sin)：同一矩阵，m12、m21 反号（相当于 n → −n）。
    逐频点截断：频点 f 只算 n < N_f = floor(k_s a) + 20 项，其余为 0。整批共用最高频的阶数时，低频的高阶 Hankel 函数
    溢出，行列式成 inf − inf（大孔宽带下整频点 NaN）；只在保留的 (f, n) 上求值，结果与逐频点单算逐位相同，也省掉无用的高阶项。
    """
    from scipy.special import hankel1, jv
    kp, ks = np.asarray(kp, float), np.asarray(ks, float)
    F, N = len(ks), int(ks.max() * a) + 20
    fi, n = np.nonzero(np.arange(N) < np.floor(ks * a)[:, None] + 20)   # 保留项的 (频点, 阶数)，每个频点阶数 0.. 连续
    kp, ks = kp[fi], ks[fi]
    Hp, Hs = hankel1(n, kp * a), hankel1(n, ks * a)
    dHp, dHs = kp * _dbessel(Hp, n, kp * a), ks * _dbessel(Hs, n, ks * a)
    c = -ks**2 + 2 * n**2 / a**2
    m11, m12 = c * Hp - 2 / a * dHp, 2 * n * (dHs / a - Hs / a**2)
    m21, m22 = -2 * n * (dHp / a - Hp / a**2), -c * Hs + 2 / a * dHs
    det = m11 * m22 - m12 * m21
    if mode == "L":
        J = jv(n, kp * a)
        dJ = kp * _dbessel(J, n, kp * a)
        r1, r2 = -(c * J - 2 / a * dJ), 2 * n * (dJ / a - J / a**2)
        same, conv = (r1 * m22 - m12 * r2) / det, (m11 * r2 - r1 * m21) / det
    else:
        J = jv(n, ks * a)
        dJ = ks * _dbessel(J, n, ks * a)
        r1, r2 = 2 * n * (dJ / a - J / a**2), c * J - 2 / a * dJ
        same, conv = (m11 * r2 + m21 * r1) / det, (r1 * m22 + m12 * r2) / det
    out = np.zeros((2, F, N), complex)
    out[0, fi, n], out[1, fi, n] = same, conv
    return out[0], out[1]


@dataclass
class SDH:
    """横通孔（2D 圆柱空腔）弹性精确解：分离变量级数（Pao & Mow），对应 CIVA 的 Ying-Truell 模型，LL / LT / TL / TT 四个通道。

    u = ∇φ + (∂ψ/∂z, −∂ψ/∂x)，θ 为从入射方向转到散射方向的有符号角（+x 转向 +z 为正），孔壁 σ_rr = σ_rθ = 0：
      P 入射 φ_i = e^{ik_p x}：φ_s = Σ ε_n iⁿ A_n H_n(k_p r) cos nθ，ψ_s = Σ ε_n iⁿ B_n H_n(k_s r) sin nθ
      SV 入射 ψ_i = e^{ik_s x}：ψ_s = Σ ε_n iⁿ C_n H_n(k_s r) cos nθ，φ_s = Σ ε_n iⁿ D_n H_n(k_p r) sin nθ
    单位入射位移（偏振 d_L = e、d_T = (−e_z, e_x)）下远场 u_s ≈ A e^{ikr}/√r，A 的偏振同样取 d_L(e_s)、d_T(e_s)：
      A_LL = g_p Σ ε_n A_n cos nθ，   A_LT = −(k_s/k_p) g_s Σ ε_n B_n sin nθ
      A_TT = g_s Σ ε_n C_n cos nθ，   A_TL = −(k_p/k_s) g_p Σ ε_n D_n sin nθ，   g = sqrt(2/(πk)) e^{−iπ/4}
    互易：c_b^{3/2} A_ab(e_i, e_s) = c_a^{3/2} A_ba(−e_s, −e_i)（Betti 定理在远场圆上的驻相结果，tests 核对）。
    """
    center: tuple
    radius: float
    kappa: float = 6320.0 / 3230.0   # 只给旧签名 amplitude(e_i, e_s, k) / coeffs(k) 用：基体 cL/cT

    def coeffs(self, k, mode="L"):
        """k: (F,) P 波数（基体 κ = self.kappa）→ (同型, 转换) 系数，形状 (F, N)。"""
        return _sdh_series(self.radius, k, np.asarray(k, float) * self.kappa, mode)

    def amplitude(self, e_i, e_s, f_or_k, part=None, mode_in="T", mode_out="T"):
        """part=None 为旧签名：f_or_k 是 P 波数，只算 LL（κ = self.kappa）；否则 f_or_k 是频率 (F,) Hz。→ (F, A, B)"""
        if part is None:
            kp = np.asarray(f_or_k, float)
            ks, mode_in, mode_out = kp * self.kappa, "L", "L"
        else:
            w = 2 * np.pi * np.asarray(f_or_k, float)
            kp, ks = w / part.cl, w / part.ct
        key = (self.radius, mode_in, kp.tobytes(), ks.tobytes())     # 系数只与频率有关：同一次正演的各视图共用
        if key not in _SDH_MEMO:
            if len(_SDH_MEMO) >= 32:
                _SDH_MEMO.pop(next(iter(_SDH_MEMO)))
            _SDH_MEMO[key] = _sdh_series(self.radius, kp, ks, mode_in)
        same, conv = _SDH_MEMO[key]
        n = np.arange(same.shape[1])
        th = _angle(e_i, e_s)[..., None] * n                                 # (A,B,N)
        k_in, k_out = (kp if mode_in == "L" else ks), (kp if mode_out == "L" else ks)
        g = (np.sqrt(2 / (np.pi * k_out)) * np.exp(-1j * np.pi / 4))[:, None, None]
        eps = np.where(n == 0, 1, 2)
        shape = (len(kp), len(e_i), len(e_s))
        if mode_in == mode_out:                                              # Σ_n 用矩阵乘（BLAS），(F,N) @ (N, A·B)
            return g * ((same * eps) @ np.cos(th).reshape(-1, len(n)).T).reshape(shape)
        return -(k_out / k_in)[:, None, None] * g * ((conv * eps) @ np.sin(th).reshape(-1, len(n)).T).reshape(shape)


@dataclass
class Pore:
    """球形气孔（3D 点状缺陷）：面内用真实半径的 SDH 弹性精确级数，乘球面的出平面驻相适配
    L_y = sqrt(2πa/(k_a + k_b))·e^{iπ/4}（各 y 切片的镜面点后退 (k_a + k_b)y²/(2a)，对 y 的相位积分），A = A_SDH(a)·L_y。
    出平面的点目标 Fresnel 因子由 forward 按 y_center 加（point = True）。L_y 对 (a, b) 对称，所以与 SDH 一样严格互易。
    shortcut: 几何声学级的适配（ka ≳ 3 时成立）；小孔的 Rayleigh 区要球的 3D 精确级数。"""
    center: tuple
    radius: float
    y_center: float = 0.0
    point = True

    def amplitude(self, e_i, e_s, f, part, mode_in="T", mode_out="T"):
        w = 2 * np.pi * np.asarray(f, float)
        Ly = np.sqrt(2 * np.pi * self.radius / (w / part.c(mode_in) + w / part.c(mode_out))) * np.exp(1j * np.pi / 4)
        A = SDH(self.center, self.radius).amplitude(e_i, e_s, f, part=part, mode_in=mode_in, mode_out=mode_out)
        return A * Ly[:, None, None]


@dataclass
class _Piece(_Flaw):
    """长裂纹分块后的一块（forward.split_flaw 生成）：面元、尖端都相对块中心，PTD 正则化长度沿用整条裂纹的 w.sum()/2。"""
    center: tuple
    y: np.ndarray
    n: np.ndarray
    w: np.ndarray
    tip_list: list
    ptd_len: float
    tip_diffraction: bool = False

    def surface(self):
        return self.y, self.n, self.w

    def tips(self):
        return self.tip_list

    def _ptd_length(self, w):
        return self.ptd_len


@dataclass
class Hole(_Flaw):
    """圆形空腔（Kirchhoff）：横通孔 SDH，或 2D 下的气孔。精确解见 SDH。"""
    center: tuple
    radius: float
    n_pts: int = 256

    def surface(self):
        phi = 2 * np.pi * (np.arange(self.n_pts) + 0.5) / self.n_pts
        n = np.c_[np.cos(phi), np.sin(phi)]
        return self.radius * n, n, np.full(self.n_pts, 2 * np.pi * self.radius / self.n_pts)
