"""FMC 正演：Thompson-Gray / Auld 互易型测量模型（2D），含衰减、色散与噪声。

  X_ij(ω) = S(ω) · Σ_缺陷 Σ_视图 (c_b/c_mode)^{3/2} · V_i^a(x_f) · V_j^b(x_f) · A_ab(e_i, −e_j; ω)

V_i^a：阵元 i 作发射时沿声路到达缺陷的入射场（末段波型 a），e_i 是它的到达方向；接收端用阵元 j 的“发射场”（Auld 互易）。
(c_b/c_mode)^{3/2}：散射幅值的弹性互易关系 c_b^{3/2} A_ab(e_i, e_s) = c_a^{3/2} A_ba(−e_s, −e_i) 要求接收波型带这个因子，
FMC 才严格对称 X_ij = X_ji。同型视图权重为 1，与旧版完全一致。
视图 = (发射声路, 接收声路)。声路 "L"/"T" 为直射，"LL"/"TT"/"LT"/"TL" 经一次底面反射（前、后字母为反射前、后波型）。
默认视图：发射、接收各自走直射或一次底面反射，四种组合；其中混合视图就是端角（corner trap）回波，
所以根部未焊透这类贴底面的缺陷不需要单独的端角反射模型。
shortcut: 互易关系里的频率相关常数并入 S(ω)；绝对幅值需用参考反射体（如 Φ2 SDH）标定。
"""
import hashlib
import math
from dataclasses import fields as _fields, is_dataclass, replace

import numpy as np
import scipy.fft as sfft

from . import _kernels as _k
from .physics import (contact_directivity, element_fields, elevation_factor, elevation_noise_factor, elevation_point,
                      fermat_bounce, oop_distance, r_free_matrix, t_fluid_solid, travel_time)
from .probe import tx_shots, tx_sources
from .scatter import Crack, PolylineCrack, _Piece


def cache_key(o):
    """缓存键：dataclass 逐字段、数组按 形状 + dtype + 完整字节的 sha1，其余原样（可哈希）。
    不用 repr：NumPy 数组的 repr 会截断（大于 1000 个元素时中间是 ...）、浮点只印 8 位，不同的几何会撞键。"""
    if isinstance(o, np.ndarray):
        return ("ndarray", o.shape, o.dtype.str, hashlib.sha1(np.ascontiguousarray(o).tobytes()).hexdigest())
    if is_dataclass(o) and not isinstance(o, type):
        return (type(o).__name__,) + tuple((f.name, cache_key(getattr(o, f.name))) for f in _fields(o))
    if isinstance(o, dict):
        return tuple(sorted((k, cache_key(v)) for k, v in o.items()))
    if isinstance(o, (list, tuple)):
        return tuple(cache_key(v) for v in o)
    return o.item() if isinstance(o, np.generic) else o


def split_flaw(fl, probe, k_max, m=None):
    """长裂纹自动分块（Crack、PolylineCrack）：每块按单个散射中心的远场近似算，块长 L_b 满足 k L_b² / r ≤ π/32，
    r = 阵元中心到缺陷中心的最近直线距离，k_max = 最高频点、最慢波型的波数。块数 m = min(64, K, max(1, ceil(L / L_max)))，
    L_max = sqrt(π r / (2 k_max)) / 4，K 为单面面元数。只按 Fresnel 判据 k L²/r ≤ π/2 分时（不除 4），相邻块线性化相位在边界上的
    斜率折角（Δφ' ≈ 2k L_b / r）在非镜面方向留下假指示：5 MHz 接触式 5 mm 斜裂纹的 TFM 中点 −24 dB（收敛值 −34 dB），
    16 阵元横波 10 mm 裂纹的 FMC 误差 0.21（与不分块相同）；除 4 后分别收敛、误差约 0.03。
    m = 1 原样返回；否则单面面元按弧长顺序 k 归入块 floor(k·m/K)，
    块中心取该块面元的弧长加权平均，两面面元与尖端（首端归第 0 块、末端归最后一块）都改成相对块中心，各块当独立缺陷相干相加。
    m 给定时按它分（收敛性对照用）。"""
    if not isinstance(fl, (Crack, PolylineCrack)):
        return [fl]
    y, n, w = fl.surface()
    K = len(w) // 2
    if m is None:
        if isinstance(fl, Crack):
            L = fl.length
        else:
            L = float(np.hypot(*np.diff(np.asarray(fl.vertices, float), axis=0).T).sum())
        r_min = np.hypot(*(probe.elements() - np.asarray(fl.center, float)).T).min()
        m = min(64, K, max(1, math.ceil(L / (math.sqrt(math.pi * r_min / (2 * k_max)) / 4))))
    if m == 1:
        return [fl]
    blk = np.arange(K) * m // K
    tips, out = fl.tips(), []
    for j in range(m):
        idx = np.flatnonzero(blk == j)
        c = (w[idx, None] * y[idx]).sum(0) / w[idx].sum()
        yr = y[idx] - c
        tp = ([tips[0]] if j == 0 else []) + ([tips[-1]] if j == m - 1 else [])
        out.append(_Piece(tuple(np.asarray(fl.center, float) + c), np.r_[yr, yr], np.r_[n[idx], n[K + idx]],
                          np.r_[w[idx], w[K + idx]], [(ye - c, t) for ye, t in tp], w.sum() / 2, fl.tip_diffraction))
    return out


def _noise_elevation(H, R, k, n_grid=12):
    """elevation_noise_factor 在 R 的对数网格上插值到每个晶粒，(F, G)。逐个晶粒直接算太慢。"""
    grid = np.geomspace(R.min(), R.max() * 1.0001, n_grid)
    g = elevation_noise_factor(H, grid, k)
    x = np.interp(np.log(R), np.log(grid), np.arange(n_grid))
    i0 = np.minimum(x.astype(int), n_grid - 2)
    return g[:, i0] * (i0 + 1 - x) + g[:, i0 + 1] * (x - i0)


def _elevation_pairs(H, Ra, Rb, k):
    """elevation_factor(H, Ra[:, None] + Rb[None, :], k)，(F, len(Ra), len(Rb))。Ra 与 Rb 相同（同型组）时 D 对称：
    只算上三角再对称填，与整表逐位相同（加法交换律在浮点里精确），省一半 Fresnel 求值。"""
    if Ra.shape != Rb.shape or not np.array_equal(Ra, Rb):
        return elevation_factor(H, Ra[:, None] + Rb[None, :], k)
    i, j = np.triu_indices(len(Ra))
    g = elevation_factor(H, Ra[i] + Ra[j], k)
    G = np.empty((g.shape[0], len(Ra), len(Ra)), complex)
    G[:, i, j] = g
    G[:, j, i] = g
    return G


def _path(path, T):
    """声路 → element_fields 的 (mode, skip_T)。"""
    if len(path) == 1:
        return path, None
    if T is None:
        raise ValueError(f"声路 {path!r} 经底面反射，需要给板厚 T")
    return path, T


def _backwall(probe, wedge, part, T, f, mode, roughness=0.0, combos=None):
    """底面 z=T 的镜面直接回波 X_ij (F, N, N)：波型组合 a→b ∈ {LL, LT, TL, TT}（接触式只有 LL）。

    与缺陷同一个测量模型：底面当作无限大自由面，X_ij = ∫ V_i^a V_j^b a_ab dx（a_ab 为平面自由面的弹性 Kirchhoff 面密度，
    镜面方向 |a_ab| = |R_ab| cosθb sqrt(k_b/2π)，由反射能流守恒定出），再对反射点 x 驻相（φ'' = k1 cos²θ1 (1/D_i + 1/D_j)）：
      X_ij = g_i g_j · T^a(θ1) T^b(−θ1) · R_ab(θa) · (cosθb/cosθ1) sqrt(c1/c_b) · e^{iΦ}/sqrt(D) · w_b · e^{−σ²(k_a cosθa + k_b cosθb)²/2}
    g = sqrt(k1/2πi)·b·sinc(k1 b sinψ/2π)（阵元线源因子，同 _line_sources）；T 为楔块→工件透射，接收段按互易同样用流→固系数，
    方向相反所以取 −θ1（Ts 是 θ1 的奇函数）；接触式 T 换成 Miller-Pursey 指向性。
    D = r1 + (cos²θ1/c1)(c_a r_a/cos²θa + c_b r_b/cos²θb)（D_i + D_j），Φ 用 Material.wavenumber（衰减 + 色散）。
    w_b = (c_b/c_mode)^{3/2}（与缺陷转换视图同一权重）；最后一项是 Kirchhoff-Ament 粗糙度相干损耗（σ 均方根高度，同型即 exp(−2(kσcosθ)²)）。
    声线：整条路径水平慢度守恒，收、发两段楔块的倾角相同，所以把两段楔块高度合起来就是 fermat_bounce((x_i, z_i + z_j) → (x_j, 0))。
    阵元长度 > 0 时乘 2.5D 因子（底面沿 y 无限长，与线状缺陷同一公式），出平面距离 D_y = Σ c_m r_m / c_mode。
    tests 用沿底面密排的小平底孔逐片求和（不做驻相）核对这个闭式。
    """
    seg, bs = probe.segments(), probe.width / probe.n_seg
    c1 = part.cl if wedge is None else wedge.cl
    k1 = (2 * np.pi * f / c1)[:, None, None]
    combos = combos or (["LL"] if wedge is None else ["LL", "LT", "TL", "TT"])
    nx, nz = probe.normal
    X = 0
    for a, b in combos:
        ca, cb = part.c(a), part.c(b)
        for s in seg.transpose(1, 0, 2):
            for r in seg.transpose(1, 0, 2):
                ray = fermat_bounce(np.stack(np.broadcast_arrays(s[:, None, 0], s[:, None, 1] + r[None, :, 1]), -1),
                                    np.c_[r[:, 0], np.zeros(len(r))], c1, ca, cb, T)
                s1, cs1 = ray["sin1"], ray["cos1"]
                if wedge is None:
                    ta = tb = contact_directivity(ray["sina"], part) if probe.miller_pursey else 1.0
                else:
                    ta = t_fluid_solid(s1, wedge, part)[a == "T"]
                    tb = t_fluid_solid(-s1, wedge, part)[b == "T"]
                R = r_free_matrix(ray["sina"], part, a)[{"LL": 0, "LT": 1, "TL": 2, "TT": 3}[a + b]]
                D = ray["r1"] + cs1**2 / c1 * (ca * ray["ra"] / ray["cosa"] ** 2 + cb * ray["rb"] / ray["cosb"] ** 2)
                g = (k1 / (2j * np.pi) * bs**2 * np.sinc(k1 * bs * (s1 * nz - cs1 * nx) / (2 * np.pi))
                     * np.sinc(k1 * bs * (-s1 * nz - cs1 * nx) / (2 * np.pi)))
                ph = ((0 if wedge is None else wedge.wavenumber(f, "L")[:, None, None] * ray["r1"])
                      + part.wavenumber(f, a)[:, None, None] * ray["ra"] + part.wavenumber(f, b)[:, None, None] * ray["rb"])
                rough = np.exp(-0.5 * (roughness * 2 * np.pi * f[:, None, None]
                                       * (ray["cosa"] / ca + ray["cosb"] / cb)) ** 2)
                x = g * ta * tb * R * ray["cosb"] / cs1 * np.sqrt(c1 / cb) * np.exp(1j * ph) / np.sqrt(D) * rough
                if b != mode:
                    x = x * (cb / part.c(mode)) ** 1.5
                if probe.elevation:
                    Dy = (c1 * ray["r1"] + ca * ray["ra"] + cb * ray["rb"]) / part.c(mode)
                    x = x * elevation_factor(probe.elevation, Dy, 2 * np.pi * f / part.c(mode))
                X = X + x
    return X


def _wedge_reverb(probe, wedge, f_all, band, spec, fs, n_t, t0, decay, rng, src=None):
    """楔块近表面残余混响杂波 (N, N, n_t)，起始 rms 为 1。一条带限（探头频谱）随机波形 r(t)，各收发对按楔块界面镜面回波的
    到达时刻 t_ij = |e_i − e_j*| / c_wedge 平移（e_j* 为阵元 j 关于 z=0 的镜像）：c_ij(t) = r(t − t_ij)·exp(−(t − t_ij)/decay)，t ≥ t_ij。
    所有收发对共用同一 r：杂波像真机的楔块多次反射一样在阵列上相干，成像后在近表面聚成随深度衰减的条带，而不会被叠加平均掉
    （各对独立的噪声成像后会低 ~20 dB）。t_ij 对称，所以严格互易。
    src：发射点 (A, 2)（CTFM 每次发射的孔径中心，probe.tx_sources），None = 阵元；结果 (A, N, n_t)，每次发射一份混响。
    shortcut: 经验杂波模型，不是楔块几何内多次反射的确定性计算；要和真机对上，按实测楔块回波调 level / decay。"""
    el = probe.elements()
    s = el if src is None else src
    t_ij = np.hypot(s[:, None, 0] - el[None, :, 0], s[:, None, 1] + el[None, :, 1]) / wedge.cl
    f = f_all[band]
    r = (rng.standard_normal(len(f)) + 1j * rng.standard_normal(len(f))) * np.abs(spec)
    Z = np.zeros((*t_ij.shape, len(f_all)), complex)
    Z[..., band] = r * np.exp(-2j * np.pi * f * (t_ij[..., None] - t0))   # numpy 的 e^{+iωt} 约定下延时 τ ↔ e^{−iωτ}
    w = sfft.irfft(Z, n=n_t, axis=-1)
    w /= w.std() + 1e-300
    t = t0 + np.arange(n_t) / fs
    dt = t - t_ij[..., None]
    return w * np.where(dt >= 0, np.exp(-np.maximum(dt, 0) / decay), 0.0)


def _grain_weights(probe, wedge, part, mode, gviews, pos, amp, f):
    """各视图组合 [a][b] 的晶粒权重 (len(f), G)：随机幅值 × 2D Rayleigh 散射律 (f/f_ref)^{3/2} × 非相干 2.5D 因子。
    晶粒是点散射体、沿 y 随机分布：出平面方向按非相干 2.5D 修正（缺陷用的是相干版 elevation_factor）。
    shortcut: 收发两段出平面距离取平均、所有阵元共用一个值；阵元长度 ≫ 阵列孔径时要逐阵元算。"""
    w = (f / part.f_ref)[:, None] ** 1.5 * amp
    n_v = len(gviews)
    if not probe.elevation:
        return [[w] * n_v for _ in range(n_v)]
    k = 2 * np.pi * f / part.c(mode)
    Rg = [oop_distance(probe, wedge, part, pos, mode, v).mean(0) for v in gviews]
    return [[w * _noise_elevation(probe.elevation, (Rg[a] + Rg[b]) / 2, k) for b in range(n_v)] for a in range(n_v)]


def _grains_exact(probe, wedge, part, mode, gviews, pos, amp, f, fs, n_t):
    """逐个晶粒、逐个频点精确算入射场，X = Σ_views V_a W V_b^T，(F, N, N)。代价 O(F·N·G) 的场 + O(F·N²·G) 的累加。"""
    W = _grain_weights(probe, wedge, part, mode, gviews, pos, amp, f)
    X = 0
    for idx in np.array_split(np.arange(len(pos)), max(1, len(pos) // 500)):
        gf = [element_fields(probe, wedge, part, pos[idx], f, mode, v)[0] for v in gviews]
        for a, Vt in enumerate(gf):
            for b, Vr in enumerate(gf):
                X = X + (Vt * W[a][b][:, None, idx]) @ Vr.transpose(0, 2, 1)
    return X


def _grains_fast(probe, wedge, part, mode, gviews, pos, amp, f, fs, n_t, n_nodes=6, h=0.5e-3, over=6, cache=None):
    """晶粒噪声快速正演，与 _grains_exact 同一定义，(F, N, N)。

    1) 粗网格（间距 h）上算各阵元的走时 τ_i(x) 和去掉载波的光滑幅值 B_i(f_k, x) = V_i(f_k, x)·e^{−iω_k τ_i(x)}，
       只在 K = n_nodes 个频率节点上算；
    2) 双线性插值到每个晶粒。只插光滑的 τ 和 B，相位 e^{iωτ} 用插值得到的走时精确重建——直接插复数场 V 会在
       波长尺度上相消、幅值严重失真；
    3) X_ij(f) = Σ_k h_k(f) Σ_g c_ijk(g) e^{iω(τ_i + τ_j)}，c_ijk = W·B_i·B_j 取节点值，h_k 为频率帽函数（分段线性插值）；
       Σ_g 用基带 splat：Σ c e^{2πi f T} = Σ (c e^{2πi f_c T}) e^{2πi δ T}，δ = f − f_c，于是只需对小的 δ
       （f_c 取在频点上）在间隔 dt = P/M 的时间网格上线性 splat
       （P = n_t/fs 为 FMC 周期，取模后与频域正演的循环混叠完全一致；M ≈ over × 频带半宽 × P，只需覆盖频带），
       FFT 后除以帽核频响 sinc²((f − f_c)·dt)。代价 O(N²·K·G) + O(K·N²·M log M)，不再乘频点数 F。
    晶粒比网格点还少时直接在晶粒上算 τ、B（没有插值误差）。
    cache（dict，可选）：平板 + 均匀材料下探头平移 Δx 等于所有散射体平移 −Δx，所以把网格取在相对探头的坐标里，τ、B 表算一次存进 cache，
    之后各探头位置只做插值（交互拖动探头用；频率节点 fk 变了才重算）。
    演示配置（16 阵元、2560 点、直射+底面、5000 晶粒）对逐点精确版：K=4/6/8 时各深度段 TFM 散斑 RMS 偏差
    ≤ 0.24/0.06/0.03 dB（K=6 实测 ≤ 0.07 dB）；numba 核提速 28×，纯 NumPy 回退约 3×（瓶颈是 (N, N, G) 临时数组的内存带宽）。
    基准：validation/bench_grains.py。
    """
    fk = np.linspace(f[0], f[-1], n_nodes)
    W = _grain_weights(probe, wedge, part, mode, gviews, pos, amp, fk)

    def tables(base, grid):
        tau, B = [], []
        for v in gviews:
            t = travel_time(base, wedge, part, grid, mode, v)                       # (N, Pg)
            V = element_fields(base, wedge, part, grid, fk, mode, v)[0]             # (K, N, Pg)
            tau.append(t)
            B.append(V * np.exp(-2j * np.pi * fk[:, None, None] * t))
        return tau, B

    bilinear = lambda p, gx, gz: _bilinear(p, gx, gz, h)

    def grid_of(lo, hi):
        gx, gz = np.arange(lo[0], hi[0] + h, h), np.arange(lo[1], hi[1] + h, h)
        return gx, gz, np.stack(np.meshgrid(gx, gz, indexing="ij"), -1).reshape(-1, 2)

    if cache is not None:
        rel = pos - [probe.x_center, 0.0]
        base = replace(probe, x_center=0.0)
        key = cache_key((base, wedge, part, mode, gviews, fk, h))
        lo, hi = rel.min(0) - h, rel.max(0) + h
        tab = cache.get(key)
        if tab is None or np.any(lo < tab[0]) or np.any(hi > tab[1]):
            if tab is not None:
                lo, hi = np.minimum(lo, tab[0]), np.maximum(hi, tab[1])
            lo, hi = lo - [20e-3, 1e-3], hi + [20e-3, 1e-3]     # 横向多留 20 mm、纵向 1 mm：拖探头、换截面（新一组晶粒）时不必重算
            gx, gz, grid = grid_of(lo, hi)
            tab = cache[key] = (lo, hi, gx, gz, *tables(base, grid))
        interp = bilinear(rel, tab[2], tab[3])
        tau, B = [interp(t) for t in tab[4]], [interp(b) for b in tab[5]]
    else:
        lo, hi = pos.min(0) - h, pos.max(0) + h
        gx, gz, grid = grid_of(lo, hi)
        if gx.size * gz.size >= len(pos):  # 晶粒比网格点还稀（大区域、深部宽声束）：直接在晶粒上算，更快且没有插值误差
            tau, B = tables(probe, pos)
        else:
            interp = bilinear(pos, gx, gz)
            tau, B = tables(probe, grid)
            tau, B = [interp(t) for t in tau], [interp(b) for b in B]
    N, P = probe.n_el, n_t / fs
    kc = int(round(f.mean() * P))
    fc = kc / P
    M = sfft.next_fast_len(int(np.ceil(over * max(f[-1] - fc, fc - f[0]) * P)) + 2)
    dtu = P / M
    bins = (np.rint(f * P).astype(int) - kc) % M
    wk = np.clip(1 - np.abs(f[:, None] - fk) / (fk[1] - fk[0]), 0, None) / np.sinc((f - fc) * dtu)[:, None] ** 2
    X = np.empty((len(f), N, N), complex)
    nb = max(1, int(16e6 // (n_nodes * N * M)))                                    # 每块发射阵元数：控制内存
    for r0 in range(0, N, nb):
        rows = slice(r0, min(N, r0 + nb))
        s = np.zeros((n_nodes, rows.stop - r0, N, M), complex)
        for a in range(len(gviews)):
            for b in range(len(gviews)):
                args = (np.ascontiguousarray(tau[a][rows]), tau[b], np.ascontiguousarray(B[a][:, rows]), B[b],
                        np.ascontiguousarray(W[a][b]), dtu, fc, s)
                (_k.splat or _splat_numpy)(*args)
        S = M * sfft.ifft(s, axis=-1, workers=-1)[..., bins]                      # Σ_g c e^{+iωT}；多线程 FFT
        X[:, rows] = np.einsum("fk,krnf->frn", wk, S)
    return X


def _bilinear(p, gx, gz, h):
    """网格 gx × gz（步长 h，meshgrid indexing="ij" 展平，下标 ix·nz + iz）上的双线性插值器：interp(A (..., Pg)) → (..., len(p))。
    装了 numba 走 _kernels.gather4，否则 NumPy 四角点加权。网格外按边上的格子线性外推。"""
    ux, uz = (p[:, 0] - gx[0]) / h, (p[:, 1] - gz[0]) / h
    ix, iz = np.clip(ux.astype(int), 0, len(gx) - 2), np.clip(uz.astype(int), 0, len(gz) - 2)
    fx, fz, nz = ux - ix, uz - iz, len(gz)
    idx = np.stack([ix * nz + iz, (ix + 1) * nz + iz, ix * nz + iz + 1, (ix + 1) * nz + iz + 1], 1).astype(np.int64)
    w = np.stack([(1 - fx) * (1 - fz), fx * (1 - fz), (1 - fx) * fz, fx * fz], 1)

    def interp(A):
        if _k.gather4 is not None:
            flat = np.ascontiguousarray(A.reshape(-1, A.shape[-1]))
            return _k.gather4(flat, idx, w).reshape(*A.shape[:-1], len(p))
        return sum(A[..., idx[:, c]] * w[:, c] for c in range(4))
    return interp


def _splat_numpy(ta, tb, Ba, Bb, w, dtu, fc, s):
    """_kernels.splat 的纯 NumPy 版（np.bincount）：s[q,i,j,m] += w·Ba_i·Bb_j·e^{+2πi fc T}·帽核(T − m·dtu)，
    T = ta_i + tb_j，模 M。"""
    K, R, N, M = s.shape
    flat = s.reshape(K, -1)
    base = (np.arange(R * N) * M).reshape(R, N, 1)
    gc = max(1, int(2e6 // (R * N)))                                               # 晶粒分块：控制临时数组大小
    for g0 in range(0, ta.shape[1], gc):
        gs = slice(g0, g0 + gc)
        T = ta[:, None, gs] + tb[None, :, gs]
        x = (T / dtu) % M
        m0 = np.minimum(x.astype(np.int64), M - 1)
        fr = x - m0
        ph = np.exp(2j * np.pi * fc * T)
        idx = np.concatenate([(base + m0).ravel(), (base + (m0 + 1) % M).ravel()])
        for q in range(K):
            c = w[q, gs] * Ba[q, :, None, gs] * Bb[q, None, :, gs] * ph
            wt = np.concatenate([(c * (1 - fr)).ravel(), (c * fr).ravel()])
            flat[q] += np.bincount(idx, wt.real, R * N * M) + 1j * np.bincount(idx, wt.imag, R * N * M)


def _band(probe, f_all):
    """带内频点：f > 0 且 |S(f)| > 1e-3·max_{f>0}|S|。门限相对谱峰：标定成弱参考回波（如 0.001×）的系统函数绝对幅值本身就在 1e-3 量级，
    绝对门限会把整个频带滤掉；名义高斯谱峰值 ≈ 1，两种门限只在恰好落在 [1e-3·max, 1e-3] 的格点上不同。全零谱 → 空频带（调用方报错）。"""
    a = np.abs(probe.spectrum(f_all)) * (f_all > 0)
    return a > 1e-3 * a.max()


def simulate_fmc(probe, wedge, part, T, flaws, mode="T", fs=25e6, n_t=2560,
                 grains=None, snr_db=None, seed=0, t0=0.0, views=None, exact_grains=False,
                 include_backwall=False, roughness=0.0, wedge_reverb_db=None, reverb_decay=5e-6, cache=None,
                 noise_rms=None, y=0.0, grain_step=0.5e-3, tx=None):
    """返回实信号 FMC，形状 (N_tx, N_rx, n_t)，第 k 个采样的时刻为 t0 + k/fs。

    T=None：只算直射视图（不含底面反射）。
    flaws：缺陷对象表。挤出型（SDH、裂纹等）乘线状 2.5D 因子 elevation_factor；点状（scatter.Pore、DiscFBH，point = True）
           乘收发两个点目标因子 E(Δy; R_tx)·E(Δy; R_rx) / H，Δy = y − 缺陷的 y_center（y 为探头沿焊缝位置），要求阵元长度 > 0。
           长裂纹（Crack、PolylineCrack）按 split_flaw 自动分块。
    t0：时间窗起点。所有回波（含底面回波）必须落在 [t0, t0 + n_t/fs) 内，否则会循环混叠进窗口。
    views：[(发射声路, 接收声路), ...]；None = 上面的默认视图（mode 波）。mode 同时是晶粒噪声的波型和 2.5D、权重的参考波型。
    grains: (位置 (G,2), 强度) —— 晶粒噪声的随机点散射体，强度为 part.f_ref 处散射幅值的标准差（单位 m^0.5），按 seed 抽样；
            强度给 (G,) 数组时直接作为各散射体的幅值（materials.speckle_grains 按材料档位生成的就是这种）。
    exact_grains: True 为逐点精确算晶粒（对照用）；默认 False 走网格插值 + 时域 splat 的快速版（_grains_fast）。
    include_backwall: 加底面 z=T 的镜面直接回波（_backwall）：True = 全部波型组合（LL/LT/TL/TT），或给组合列表（如 ["TT"]）；
                      roughness 为底面均方根粗糙度（m），同时作用于缺陷经底面的单程声路（LL、TT、LT、TL；晶粒不加）。
    wedge_reverb_db: 楔块近表面残余混响杂波（_wedge_reverb），起始 rms 相对 FMC 峰值的 dB；reverb_decay 为衰减时间常数（s）。
    snr_db: 电子噪声，高斯白噪声，相对 FMC 峰值（含上面各项之后）。noise_rms：电子噪声的绝对 rms（与 rf 同单位，不随峰值变）。
    cache: 可选 dict，跨调用缓存晶粒快速版的相对探头网格表（交互拖动探头时用，见 _grains_fast）。
    grain_step: 晶粒快速版插值表的网格间距（_grains_fast 的 h，进表的缓存键）；大范围粗网格成像时放大到 1 mm 省内存。
    tx: CTFM 发射计划 (first, count, step)（probe.tx_shots），None = 单阵元全矩阵。模型是线性的：第 a 次发射的信号 = 组内各阵元单发的
        FMC 行之和（谱 S(f) 仍按每个收发对乘一次，求和在共轭出口之前），返回 (A, N_rx, n_t)；混响、电子噪声在求和之后按每次发射加一次。
    """
    rng = np.random.default_rng(seed)
    f_all = np.fft.rfftfreq(n_t, 1 / fs)
    # 允许复数系统函数（实测/外部给定的波形）；去掉 DC：宽带探头的谱在 f=0 处可能仍超过门限，而 k=0 时 2.5D 因子和 SDH 级数奇异
    band = _band(probe, f_all)
    f = f_all[band]
    if not len(f):
        raise ValueError(f"采样率 {fs / 1e6:g} MHz、{n_t} 点下探头频带内没有频点（中心频率 {probe.f0 / 1e6:g} MHz）")
    k = 2 * np.pi * f / part.c(mode)
    if views is None:
        legs = (mode,) if T is None else (mode, mode * 2)  # 直射 / 一次底面反射
        views = [(a, b) for a in legs for b in legs]
    X = 0
    if flaws:
        paths = list(dict.fromkeys(p for v in views for p in v))
        k_max = 2 * np.pi * f[-1] / min(part.c(ch) for p in paths for ch in p)
        flaws = [b for fl in flaws for b in split_flaw(fl, probe, k_max)]
        if not probe.elevation and any(getattr(fl, "point", False) for fl in flaws):
            raise ValueError("气孔 / 平底孔是点状缺陷，需要阵元长度 elevation > 0")
        ctr = np.array([fl.center for fl in flaws], float)
        fields = {p: element_fields(probe, wedge, part, ctr, f, *_path(p, T)) for p in paths}
        if roughness:                                  # 经底面的单程声路乘 Kirchhoff-Ament 相干损耗，与 _backwall 同一表达式
            for p in paths:
                if len(p) == 2:
                    ca, cb = part.c(p[0]), part.c(p[1])
                    ray = fermat_bounce(probe.elements()[:, None], ctr[None], ca if wedge is None else wedge.cl, ca, cb, T)
                    loss = np.exp(-0.5 * (roughness * 2 * np.pi * f[:, None, None] * (ray["cosa"] / ca + ray["cosb"] / cb)) ** 2)
                    fields[p] = (fields[p][0] * loss, fields[p][1])
        # 两段的出平面曲率合成 1/q = R_a/k_a + R_b/k_b，折成参考波数下的等效距离 D = (c_a R_a + c_b R_b)/c_mode
        R = {p: oop_distance(probe, wedge, part, ctr, *_path(p, T)) * (part.c(p[-1]) / part.c(mode))
             for p in paths} if probe.elevation else None
        # 同一 (入射波型, 散射波型) 的视图合并成一次散射计算：发射声路的到达方向拼成一组 e_i、接收声路的拼成一组 e_s，
        # 散射幅值逐对 (e_i, e_s) 独立，所以和逐个视图算完全相同；全波型 36 个视图只要 LL、TT、LT 三次面元积分（TL 由互易给出）
        N = probe.n_el
        for q, fl in enumerate(flaws):
            Gs = {}                                        # 本缺陷算过的 2.5D 因子表：(b, a) 组的 D 正是 (a, b) 组的转置
            for a, b in dict.fromkeys((pa[-1], pb[-1]) for pa, pb in views):
                grp = [v for v in views if v[0][-1] == a and v[1][-1] == b]
                Pa = [p for p in paths if any(v[0] == p for v in grp)]
                Pb = [p for p in paths if any(v[1] == p for v in grp)]
                A = fl.amplitude(np.concatenate([fields[p][1][:, q] for p in Pa]),
                                 -np.concatenate([fields[p][1][:, q] for p in Pb]), f, part=part, mode_in=a, mode_out=b)
                if R:
                    Ra, Rb = (np.concatenate([R[p][:, q] for p in P]) for P in (Pa, Pb))
                    H = probe.elevation
                    if getattr(fl, "point", False):            # 点目标：收发各自的 Fresnel 因子，远场 E·E ∝ 1/R，与 2D 合成 r⁻²
                        dy = y - fl.y_center
                        A = A * (elevation_point(H, dy, Ra, k)[:, :, None] * elevation_point(H, dy, Rb, k)[:, None, :] / H)
                    else:
                        rev = (Rb.tobytes(), Ra.tobytes())
                        if rev in Gs:
                            G = Gs.pop(rev).transpose(0, 2, 1)
                        else:
                            G = _elevation_pairs(H, Ra, Rb, k)
                            if rev[0] != rev[1]:
                                Gs[rev[::-1]] = G
                        A = A * G
                cnt = np.array([[grp.count((pa, pb)) for pb in Pb] for pa in Pa], float)
                if np.any(cnt != 1):                    # 只累加真的在 views 里的配对（块掩码，重复的视图按次数计）
                    A = A * np.kron(cnt, np.ones((N, N)))
                VA = np.stack([fields[p][0][:, :, q] for p in Pa], 1)                    # (F, nA, N)
                VB = np.stack([fields[p][0][:, :, q] for p in Pb], 1)
                x = np.einsum("fai,faibj,fbj->fij", VA, A.reshape(len(f), len(Pa), N, len(Pb), N), VB)  # 单趟，无临时数组
                X = X + (x * (part.c(b) / part.c(mode)) ** 1.5 if b != mode else x)
    if grains is not None:
        # shortcut: 晶粒按 mode 波同型点散射，只走默认的直射/底面同型视图，不随 views 变
        pos, strength = grains
        amp = strength * rng.standard_normal(len(pos)) if np.ndim(strength) == 0 else np.asarray(strength, float)
        gviews = (None,) if T is None else (None, T)
        if exact_grains:
            X = X + _grains_exact(probe, wedge, part, mode, gviews, pos, amp, f, fs, n_t)
        else:
            X = X + _grains_fast(probe, wedge, part, mode, gviews, pos, amp, f, fs, n_t, h=grain_step, cache=cache)
    if include_backwall:
        if T is None:
            raise ValueError("底面回波需要给板厚 T")
        combos = None if include_backwall is True else list(include_backwall)
        if cache is None:
            X = X + _backwall(probe, wedge, part, T, f, mode, roughness, combos)
        else:                                          # 平板底面回波与探头位置无关：按阵列几何缓存
            key = cache_key((replace(probe, x_center=0.0), wedge, part, T, mode, roughness, f, combos, "backwall"))
            if key not in cache:
                cache[key] = _backwall(probe, wedge, part, T, f, mode, roughness, combos)
            X = X + cache[key]
    X = X * probe.spectrum(f)[:, None, None] * np.exp(-2j * np.pi * f * t0)[:, None, None]
    n = probe.n_el
    if tx is not None:                                 # 没有任何回波时 X 是 (F, 1, 1)，先铺成方阵再分组
        X = tx_sum(np.broadcast_to(X, (len(f), n, n)), tx, 1)
    spec = np.zeros((len(f_all), n if tx is None else X.shape[1], n), complex)
    spec[band] = np.conj(X)  # e^{-iωt} 约定 → numpy FFT 的 e^{+iωt} 约定
    rf = sfft.irfft(spec, n=n_t, axis=0, workers=-1).transpose(1, 2, 0)
    return _clutter(rf, probe, wedge, fs, t0, rng, wedge_reverb_db, reverb_decay, snr_db, noise_rms, tx)


def tx_sum(x, tx, axis=0):
    """CTFM：沿发射轴 axis 把第 a 组（first + a·step 起 count 个阵元）的单发行加起来 → 发射轴长 A（probe.tx_shots）。线性模型下这就是
    count 个阵元同时发（延时 0）的信号。噪声、混响不能这样加（32 行各带一份噪声加起来噪底高 √32 倍），由 _clutter 按每次发射加一次。"""
    first, count, step = tx
    A = tx_shots(x.shape[axis], tx)
    x = np.moveaxis(x, axis, 0)
    return np.moveaxis(np.stack([x[s:s + count].sum(0) for s in range(first, first + A * step, step)]), 0, axis)


def _clutter(rf, probe, wedge, fs, t0, rng, reverb_db=None, decay=5e-6, snr_db=None, noise_rms=None, tx=None):
    """确定性 FMC rf 上加楔块混响（起始 rms = rf 峰值 × 10^(reverb_db/20)）与电子噪声：snr_db 相对加混响后的峰值，
    noise_rms 为固定的绝对 rms（开底面、放强缺陷时噪底不变）。引擎先取确定性 FMC 的峰值（fmc_peak）再调它。
    tx：CTFM 发射计划（rf 已是 (A, N, n_t) 的每次发射数据）：混响的发射点取孔径中心（probe.tx_sources），噪声逐样点照加——都是每次发射一份。"""
    n_t = rf.shape[-1]
    if reverb_db is not None:
        if wedge is None:
            raise ValueError("楔块混响杂波需要楔块")
        f_all = np.fft.rfftfreq(n_t, 1 / fs)
        band = _band(probe, f_all)
        src = None if tx is None else tx_sources(probe, tx).elements()
        rf = rf + _wedge_reverb(probe, wedge, f_all, band, probe.spectrum(f_all[band]), fs, n_t, t0, decay, rng, src) \
            * np.abs(rf).max() * 10 ** (reverb_db / 20)
    if snr_db is not None:
        rf = rf + rng.standard_normal(rf.shape) * np.abs(rf).max() * 10 ** (-snr_db / 20)
    if noise_rms:
        rf = rf + rng.standard_normal(rf.shape) * noise_rms
    return rf
