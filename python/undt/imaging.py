"""成像算法：S 扫（扇扫）、SAFT、TFM、PWI，以及相干加权 CF / SCF。

像素用"展开"坐标：z∈(T, 2T] 是经一次底面反射的镜像区，直线走时即对应二次波。
所有算法共用 _das() 这一个延时叠加核，它就是以后移植到 C++/Rust/CUDA 的热点。
rf 可以是裸数组 (N, N, n_t)（配 fs、t0）或 FMCData；第 k 个采样的时刻为 t0 + k/fs。
"""
import numpy as np
import scipy.fft as sfft

from . import _kernels as _k
from .data import unpack
from .physics import exit_point, focal_law, travel_time


def _hilbert_spec(rf):
    n = rf.shape[-1]
    h = np.zeros(n)
    h[0] = 1
    h[1:(n + 1) // 2] = 2
    if n % 2 == 0:
        h[n // 2] = 1
    return sfft.fft(rf, axis=-1, workers=-1) * h


def analytic(rf):
    """FFT 实现的解析信号（Hilbert），最后一维为时间。"""
    return sfft.ifft(_hilbert_spec(rf), axis=-1, workers=-1)


def tof(probe, wedge, part, pts, mode="T"):
    """阵元→像素的 Fermat 走时表 (N, P)。wedge=None 为接触式（直线声线）。"""
    return travel_time(probe, wedge, part, pts, mode)


def tof_path(probe, wedge, part, pts, path, T=None):
    """阵元→像素 pts（真实坐标）沿声路的走时 (N, P)。path："L"/"T" 直射；"LL"/"TT"/"LT"/"TL" 经底面 z=T 反射一次。
    多视图 TFM：tfm(rf, fs, tof_path(..., "T"), tau_rx=tof_path(..., "TL", T)) 即 T-TL 视图。"""
    return travel_time(probe, wedge, part, pts, path, T if len(path) == 2 else None)


def _fc(spec, fs):
    """解析信号频谱 spec (..., n)（_hilbert_spec 的输出）的功率加权中心频率，Hz。"""
    p = (np.abs(spec) ** 2).reshape(-1, spec.shape[-1]).sum(0)
    return float(p @ np.fft.fftfreq(spec.shape[-1], 1 / fs) / (p.sum() + 1e-300))


def _interp(a, x, th=0.0):
    """一维解析信号 a 在小数采样位置 x 处的相位校正线性插值，窗外为 0；th = 2π fc/fs。
    a_k ≈ b_k e^{iθk}（b 为慢变的基带包络）：对 b 线性插值再乘回 e^{iθx}，即
      a(x) = e^{iθ fr}·[a_{i0}(1 − fr) + a_{i0+1} fr e^{−iθ}]，fr = x − i0。
    直接对 a 线性插值时 fr = 0.5 处幅值损失 cos(θ/2)（2.25 MHz、25 MHz 采样为 0.35 dB）；th = 0 即普通线性插值。
    窗为闭区间 [0, n − 1]：i0 = min(floor(x), n − 2)，恰好落在末样点 x = n − 1 时 fr = 1，取到 a[n − 1]（NaN 位置为 0）。"""
    n = a.shape[-1]
    ok = (x >= 0) & (x <= n - 1)
    i0 = np.where(ok, np.minimum(np.floor(np.where(ok, x, 0)), n - 2), 0).astype(int)
    fr = x - i0
    return np.where(ok, (a[i0] * (1 - fr) + a[i0 + 1] * fr * np.exp(-1j * th)) * np.exp(1j * th * fr), 0)


def _das(data, fs, t_tx, t_rx, pairs, t0=0.0, fc=0.0):
    """延时叠加：data (A, B, n_t) 解析信号，t_tx (A,P)，t_rx (B,P)，取样位置 (t_tx + t_rx − t0)·fs，
    按中心频率 fc 做相位校正线性插值（_interp；fc = 0 为普通线性插值）。
    同时累计 Σ|a|² 与 Σsign(Re a)，供 CF / SCF 使用。装了 numba 时走逐像素并行核（_kernels.das），否则 _das_numpy。"""
    if _k.das is not None:
        s, s2, sg = _k.das(np.ascontiguousarray(data, complex), float(fs), np.ascontiguousarray(t_tx, float),
                           np.ascontiguousarray(t_rx, float), np.asarray(pairs, np.int64).reshape(-1, 2), float(t0),
                           2 * np.pi * fc / fs)
        return s, s2, sg, len(pairs)
    return _das_numpy(data, fs, t_tx, t_rx, pairs, t0, fc)


def _das_numpy(data, fs, t_tx, t_rx, pairs, t0=0.0, fc=0.0):
    """_das 的纯 NumPy 参考实现：逐收发对循环、像素向量化。"""
    s = s2 = sg = 0
    for i, j in pairs:
        a = _interp(data[i, j], (t_tx[i] + t_rx[j] - t0) * fs, 2 * np.pi * fc / fs)
        s, s2, sg = s + a, s2 + np.abs(a) ** 2, sg + np.sign(a.real)
    return s, s2, sg, len(pairs)


def _finish(s, s2, sg, n, weight):
    """weight: None | "cf"（Mallart-Fink 相干因子）| "scf"（Camacho 符号相干因子，p=1）。"""
    img = np.abs(s)
    if weight == "cf":
        img = img * np.abs(s) ** 2 / (n * s2 + 1e-300)
    elif weight == "scf":
        img = img * np.abs(1 - np.sqrt(np.clip(1 - (sg / n) ** 2, 0, None)))
    return img


def tfm(rf, fs, tau, weight=None, saft=False, t0=0.0, tau_rx=None):
    """全聚焦 TFM；saft=True 只用自发自收 (i=i)，即 SAFT。tau: 发射走时表 (N_tx, P)；tau_rx: 接收走时表 (N_rx, P)，默认同 tau。
    发射、接收声路不同（如 T-TL）时就是多视图 TFM 的一个视图；各视图归一化后取最大即多视图融合。
    CTFM 的数据 (A, N, n_t) 不是方阵：tau 是 A 个发射点（probe.tx_sources）的走时、tau_rx 是 N 个阵元的。"""
    rf, fs, t0 = unpack(rf, fs, t0)
    spec = _hilbert_spec(rf)
    a = sfft.ifft(spec, axis=-1, workers=-1)
    n, m = a.shape[:2]
    pairs = [(i, i) for i in range(n)] if saft else [(i, j) for i in range(n) for j in range(m)]
    return _finish(*_das(a, fs, tau, tau if tau_rx is None else tau_rx, pairs, t0, _fc(spec, fs)), weight)


def tfm_views(rf, fs, views, weight=None, t0=0.0):
    """多个视图的 TFM，views = [(tau_tx, tau_rx), ...]，返回各视图图像的列表。解析信号只算一次（多视图 TFM 用）。数据可以不是方阵（同 tfm）。"""
    rf, fs, t0 = unpack(rf, fs, t0)
    spec = _hilbert_spec(rf)
    a, fc, (n, m) = sfft.ifft(spec, axis=-1, workers=-1), _fc(spec, fs), rf.shape[:2]
    pairs = [(i, j) for i in range(n) for j in range(m)]
    return [_finish(*_das(a, fs, tx, rx, pairs, t0, fc), weight) for tx, rx in views]


def pwi(rf, fs, tau, delays, weight=None, t0=0.0):
    """平面波成像：由 FMC 合成各角度的平面波发射 delays (K, N)，接收端逐像素聚焦。
    发射到达时间取 min_i(δ_ki + τ_i)（惠更斯包络），在声场覆盖区内成立。"""
    rf, fs, t0 = unpack(rf, fs, t0)
    f = np.fft.fftfreq(rf.shape[-1], 1 / fs)
    spec = _hilbert_spec(rf)
    ph = np.exp(-2j * np.pi * delays[:, :, None] * f)                          # (K,N,T)
    d = np.fft.ifft(np.einsum("kif,ijf->kjf", ph, spec), axis=-1)               # (K,N,T)
    t_tx = (delays[:, :, None] + tau[None]).min(axis=1)                         # (K,P)
    pairs = [(k, j) for k in range(len(delays)) for j in range(rf.shape[0])]
    return _finish(*_das(d, fs, t_tx, tau, pairs, t0, _fc(spec, fs)), weight)


def _beamform(spec, f, dl):
    """收发都用延时 dl (N,) 合成的解析 A 扫（扇扫一条声线），spec 为 _hilbert_spec(rf)。"""
    ph = np.exp(-2j * np.pi * np.outer(dl, f))
    return np.fft.ifft(np.einsum("if,ijf,jf->f", ph, spec, ph, optimize=True))


def ascan(rf, fs, probe, wedge, part, angle, mode="T", depth=None, t0=0.0):
    """单个角度的相控阵 A 扫（收发同一聚焦法则，同 sscan 的一条声线）：返回时间轴 t 与复解析信号（实部 RF、模为包络）。"""
    rf, fs, t0 = unpack(rf, fs, t0)
    f = np.fft.fftfreq(rf.shape[-1], 1 / fs)
    return t0 + np.arange(rf.shape[-1]) / fs, _beamform(_hilbert_spec(rf), f, focal_law(probe, wedge, part, angle, mode, depth))


def sscan_grid(img, angles, z, probe, wedge, part, xg, zg, mode="T"):
    """扇扫结果 img (n_ang, n_s)（sscan 返回的，实或复）重采样到直角网格 xg × zg（展开坐标），→ (len(zg), len(xg))，扇区外为 NaN。
    每个像素解出过它的声线折射角 θ：g(θ) = 入射点(θ) + z·tanθ − x 在扇区 [θa, θb] 内单调增，g(θa) > 0 或 g(θb) < 0 即扇区外；
    否则在扇区内二分 60 次（有界，浅层、大角度都不会跑飞或选错根），再在（角度, 深度）上双线性插值。angles、z 须等间隔。
    wedge=None（接触式）：κ = 0，入射点恒为 x_center，没有临界角。"""
    X, Z = np.meshgrid(xg, zg)
    kap, h = (0.0 if wedge is None else wedge.cl / part.c(mode)), probe.height
    ta, tb = np.deg2rad(angles[0]), np.deg2rad(angles[-1])
    if kap * max(abs(np.sin(ta)), abs(np.sin(tb))) >= 1:
        raise ValueError(f"扇扫角度 {angles[0]}°–{angles[-1]}° 超过楔块内的临界角（{mode} 波）")

    def g(th):
        s = kap * np.sin(th)
        return probe.x_center + h * s / np.sqrt(1 - s * s) + Z * np.tan(th) - X

    lo, hi = np.full(X.shape, ta), np.full(X.shape, tb)
    ok = (g(lo) <= 0) & (g(hi) >= 0)
    for _ in range(60):
        th = 0.5 * (lo + hi)
        right = g(th) > 0
        lo, hi = np.where(right, lo, th), np.where(right, th, hi)
    u = (np.rad2deg(0.5 * (lo + hi)) - angles[0]) / (angles[1] - angles[0])
    v = (Z - z[0]) / (z[1] - z[0])
    inside = ok & (v >= 0) & (v <= len(z) - 1)
    i = np.where(inside, np.minimum(np.floor(np.where(inside, u, 0)), len(angles) - 2), 0).astype(int)
    j = np.where(inside, np.minimum(np.floor(np.where(inside, v, 0)), len(z) - 2), 0).astype(int)
    fu, fv = u - i, v - j
    out = ((img[i, j] * (1 - fu) + img[i + 1, j] * fu) * (1 - fv) + (img[i, j + 1] * (1 - fu) + img[i + 1, j + 1] * fu) * fv)
    return np.where(inside, out, np.nan)


def sscan_geometry(probe, wedge, part, angles, mode="T", depth=None, z_max=40e-3, n_s=400):
    """扇扫各声线的延时法则 DL (n_ang, N)、取样点 X, Z (n_ang, n_s) 和发射到达时刻 t_tx (n_ang, n_s)：回波在 2·t_tx 处取样。
    sscan 和 expcal 的图像域噪声功率共用它，取样位置逐位相同。"""
    DL = np.array([focal_law(probe, wedge, part, a, mode, depth) for a in angles])   # (A, N)
    z = np.linspace(z_max / n_s, z_max, n_s)
    tan = np.tan(np.deg2rad(np.asarray(angles, float)))
    X = exit_point(probe, wedge, part, np.asarray(angles, float), mode)[:, None] + z * tan[:, None]
    Z = np.broadcast_to(z, X.shape).copy()
    t = tof(probe, wedge, part, np.stack([X, Z], -1).reshape(-1, 2), mode).reshape(-1, *X.shape)  # (N, A, n_s)
    return DL, X, Z, (DL.T[:, :, None] + t).min(axis=0)


def sscan(rf, fs, probe, wedge, part, angles, mode="T", depth=None, z_max=40e-3, n_s=400, t0=0.0, envelope=True):
    """扇扫：每个角度发射、接收用同一聚焦法则（与常规相控阵仪器一致），沿主声线取样。
    返回 X, Z (n_ang, n_s) 与包络图像；envelope=False 时返回复解析信号（实部即 RF，模即包络）。直角网格显示用 sscan_grid。"""
    rf, fs, t0 = unpack(rf, fs, t0)
    spec = _hilbert_spec(rf)
    n = rf.shape[-1]
    f = np.fft.fftfreq(n, 1 / fs)
    th = 2 * np.pi * _fc(spec, fs) / fs
    p = (np.abs(spec) ** 2).reshape(-1, n).sum(0)
    bins = np.flatnonzero(p > 1e-14 * p.max())                                  # 只在有能量的频点上合成（带外贡献 < 1e-7）
    DL, X, Z, t_tx = sscan_geometry(probe, wedge, part, angles, mode, depth, z_max, n_s)
    ph = np.exp(-2j * np.pi * DL[:, :, None] * f[bins])                         # (A, N, F)
    Y = np.einsum("ain,nia->an", ph, spec[..., bins].transpose(2, 0, 1) @ ph.transpose(2, 1, 0))   # Σ_ij ph_ai S_ij ph_aj
    asc = np.zeros((len(angles), n), complex)
    asc[:, bins] = Y
    asc = np.fft.ifft(asc, axis=-1)
    img = np.array([_interp(asc[a], (2 * t_tx[a] - t0) * fs, th) for a in range(len(angles))])
    return X, Z, (np.abs(img) if envelope else img)
