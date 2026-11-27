"""实验标定：对空电子噪声、试块衰减（平底多次底面回波 / 多深度已知缺陷）、晶粒散斑强度 η，以及把四步串起来的 calibrate_environment。

全部复用 undt 的正演和成像：用 α = 0 的同几何正演扣掉扩散、孔径衍射和界面透反射，用同一个成像算子读实测和模型。单位 SI，衰减输出 dB/mm。
增益：采集增益 G（dB，FMCData.meta["gain_db"]）下的读数 = 输入端物理量 × 10^(G/20)，换到参考增益 ref_gain_db 要乘 10^((ref − G)/20)。
电子噪声按输入端噪声处理，随增益同比例变。shortcut: ADC 量化噪声（1/12 LSB²）不随增益变；低增益、噪声只有一两个 LSB 时，
这样换算会把噪声估低，要定量就在采噪声的那档增益下用。
推导写在各函数说明里；合成污染数据的闭环测试和实测数字在 tests/test_exp_calib.py，PaStudio 文件的用法见 examples/calibrate_experiment.py。
"""
from dataclasses import dataclass, field, replace

import numpy as np
import scipy.fft as sfft
from scipy.interpolate import CubicSpline
from scipy.optimize import minimize_scalar
from scipy.signal import welch

from . import imaging as im
from .calib import _fit, _grid, calibrate_system_spectrum
from .data import FMCData
from .forward import _backwall, _band, cache_key, simulate_fmc
from .materials import DB_PER_NP, speckle_grains
from .physics import fermat, fermat_bounce, r_free

NP_M_TO_DB_MM = DB_PER_NP / 1e3


def _gain(fmc, ref_gain_db, warns, what):
    """换到参考增益的幅值倍数 10^((ref − G)/20)；没有 gain_db 时当作就在参考增益（倍数 1）并警告。"""
    g = fmc.meta.get("gain_db") if isinstance(fmc, FMCData) else None
    if g is None:
        warns.append(f"{what}没有 meta['gain_db']，按参考增益 {ref_gain_db:g} dB 处理")
        return 1.0
    return 10 ** ((ref_gain_db - g) / 20)


def _clipped(fmc, ta, tb, warns, what):
    """ta–tb（s）这段里有没有到满刻度 98 % 的采样；load_pastudio 记了 full_scale 才查（只查参与标定的回波段，激励串扰削波不算）。"""
    fsc = fmc.meta.get("full_scale") if isinstance(fmc, FMCData) else None
    k0, k1 = (min(fmc.rf.shape[-1], max(0, int(round((t - fmc.t0) * fmc.fs)))) for t in (ta, tb))
    if fsc and k1 > k0 and np.abs(fmc.rf[..., k0:k1]).max() >= 0.98 * fsc:
        warns.append(f"{what}达到满刻度的 98 %（削波），幅值比和频谱不可信")


def _span(tau, fs, pad=8e-6):
    """覆盖 tau 各收发组合走时的时间窗 (t0, n_t)，同 calib._window，但按实际采样率 fs。"""
    t0 = 2 * tau.min() - pad
    return t0, int(np.ceil((2 * tau.max() + pad - t0) * fs / 64)) * 64


def _with_att(part, mode, a_db, n):
    return replace(part, **{"att_l" if mode == "L" else "att_t": float(a_db), "att_n": float(n)})


# ---------------------------------------------------------------- ① 电子噪声

@dataclass
class ElectronicNoise:
    """fit_electronic_noise 的结果；幅值、功率谱都已换到 ref_gain_db。"""
    noise_rms: float                  # 有效通道的功率平均 rms
    channel_rms: np.ndarray           # (N_tx, N_rx) 各道安静窗内的 rms
    good: np.ndarray                  # (N_tx, N_rx) 参与估计的通道（去掉了对角道、坏道）
    t_quiet: tuple                    # 安静窗 (起, 止)，s
    psd_f: np.ndarray
    psd: np.ndarray                   # 单边功率谱密度（rf 单位²/Hz），∫psd df ≈ noise_rms²
    flatness: float                   # 谱平坦度 = 几何均值 / 算术均值：白噪声 ≈ 1，接收机带通的有色噪声明显 < 1
    inband_noise_rms: float = None    # 探头频带内的等效白噪声 rms = sqrt(fs/2 · Σ|S|²psd / Σ|S|²)
    ref_gain_db: float = 0.0
    warnings: list = field(default_factory=list)

    def rms_at(self, gain_db):
        """采集增益 gain_db 下的噪声 rms。"""
        return self.noise_rms * 10 ** ((gain_db - self.ref_gain_db) / 20)


def fit_electronic_noise(air, t_quiet=None, exclude_diagonal=True, ref_gain_db=0.0, probe=None, seg=2e-6, mad_k=3.5):
    """探头对空气采集（无工件）的 FMCData → ElectronicNoise。

    1) t_quiet=None 时自动找安静窗：每 seg 一段，段能量 E = 跨通道中位数(段内均方)（逐道先减中位数去零漂；
       中位数不受坏道、串扰道影响），噪底 E_min = 能量最低的 25 % 段的中位数，E ≤ (1 + tol)·E_min 的最长连续段（同长取靠后的）
       就是安静窗。tol = max(0.1, 4 × 段能量估计的相对起伏 1.25·sqrt(2/L)/sqrt(M))：前段的激励串扰、楔块–空气混响能量高，自然落在窗外。
    2) 安静窗内逐道去均值（ADC 零漂）、求 rms；exclude_diagonal 时不用 tx = rx 的道（发射恢复拖尾；单道数据不排除）；
       rms 偏离中位数超过 mad_k·1.4826·MAD 的算坏道 / 强串扰道。
    3) 有效通道功率平均 → 参考增益；Welch 功率谱；给了 probe 时按 |S(f)|² 加权折成带内等效白噪声 rms。"""
    rf = np.asarray(air.rf, float)
    n_tx, n_rx, n_t = rf.shape
    fs, warns = air.fs, []
    use = np.ones((n_tx, n_rx), bool)
    if exclude_diagonal and n_tx * n_rx > 1:
        use &= ~np.eye(n_tx, n_rx, dtype=bool)
    if t_quiet is None:
        L = max(32, int(round(seg * fs)))
        n_seg = n_t // L
        if n_seg < 4:
            raise ValueError(f"对空数据只有 {n_t} 个采样，自动找安静窗至少要 4 段 × {L} 个")
        x = rf[use][:, :n_seg * L]
        x = x - np.median(x, -1, keepdims=True)
        E = np.median((x.reshape(len(x), n_seg, L) ** 2).mean(-1), 0)
        e_min = np.median(np.sort(E)[:max(1, n_seg // 4)])
        ok = E <= (1 + max(0.1, 4 * 1.2533 * np.sqrt(2 / L / len(x)))) * e_min
        best, run = (0, 0), 0
        for s in range(n_seg):
            run = run + 1 if ok[s] else 0
            if run and run >= best[1] - best[0]:
                best = (s - run + 1, s + 1)
        k0, k1 = best[0] * L, (best[1] * L if best[1] < n_seg else n_t)
    else:
        k0, k1 = max(0, int(np.ceil((t_quiet - air.t0) * fs))), n_t
    if k1 - k0 < 256:
        warns.append(f"安静窗只有 {k1 - k0} 个采样（< 256），噪声和功率谱估计不稳，加长采集窗")
    q = rf[..., k0:k1]
    q = q - q.mean(-1, keepdims=True)
    scale = _gain(air, ref_gain_db, warns, "对空数据")
    rms = np.sqrt((q ** 2).mean(-1))
    med = np.median(rms[use])
    mad = 1.4826 * np.median(np.abs(rms[use] - med))
    good = use & (np.abs(rms - med) <= mad_k * max(mad, 1e-3 * med))
    if good.sum() < 0.75 * use.sum():
        warns.append(f"{use.sum() - good.sum()} / {use.sum()} 道被当成坏道剔除，检查通道或串扰")
    f, p = welch(q[good], fs, nperseg=min(256, k1 - k0), axis=-1)
    psd = p.mean(0) * scale ** 2
    pos = f > 0
    flat = float(np.exp(np.mean(np.log(np.maximum(psd[pos], 1e-300)))) / psd[pos].mean())
    if flat < 0.7:
        warns.append(f"噪声谱平坦度 {flat:.2f}：有色噪声（接收机带通），图像域噪声功率请传 ElectronicNoise（按实测谱算），不要只传 rms")
    inband = None
    if probe is not None:
        w = np.abs(probe.spectrum(f)) ** 2 * pos
        inband = float(np.sqrt(fs / 2 * (w * psd).sum() / w.sum()))
    t = air.t0 + np.array([k0, k1]) / fs
    return ElectronicNoise(float(np.sqrt((rms[good] ** 2).mean()) * scale), rms * scale, good, tuple(t), f, psd, flat,
                           inband, ref_gain_db, warns)


# ---------------------------------------------------------------- ② 衰减：公共部分

@dataclass
class AttenuationFit:
    """衰减拟合结果。α 都是 f_ref 处、dB/mm；part 是 part0 换上拟合衰减后的 Material，可直接喂正演（Material 的 att_n 两种波型共用）。"""
    alpha_db_per_mm: float
    att_n: float
    sigma_alpha: float
    sigma_n: float                    # 固定 n 时为 0
    r2: float
    mode: str
    f_ref: float
    part: object
    f: np.ndarray = None              # 频带内频点（谱比法）
    alpha_f: np.ndarray = None        # 逐频点 α̂(f)，dB/mm
    alpha_fit: np.ndarray = None      # 幂律拟合曲线，dB/mm
    resid: np.ndarray = None          # 底面回波法：逐频点残差 dB/mm；缺陷法：逐缺陷残差 dB
    C: float = None                   # 缺陷法：参考增益下 实测 − 模型 的常数，dB
    warnings: list = field(default_factory=list)


def _alpha_f(z, L, u):
    """逐频点加权回归 z_m(f) = c(f) − α(f)·L_m(f)（m 为各次回波 / 各缺陷，权 u_m ∝ 信噪比）→ α̂(f) 和它的权 Σu(L − L̄)²（∝ 1/var α̂）。"""
    Lm, zm = (u * L).sum(0) / u.sum(0), (u * z).sum(0) / u.sum(0)
    w = (u * (L - Lm) ** 2).sum(0)
    return -(u * (L - Lm) * (z - zm)).sum(0) / w, w


def _powerlaw(f, a, w, f_ref, fix_n, n_range=(0.5, 4.0)):
    """加权最小二乘 a(f) ≈ α0 (f/f_ref)^n → (α0, n, σ_α0, σ_n, R², 拟合曲线, n 在搜索边界上)。w 只定相对大小，绝对尺度取残差。
    fix_n=None：给定 n 时 α0 有闭式，对 n 做有界一维剖面寻优（0.01 步长网格找谷 + Brent 细化）。"""
    x0 = f / f_ref

    def ssr(n):
        x = x0 ** n
        return (w * (a - (w * x * a).sum() / (w * x * x).sum() * x) ** 2).sum()

    bound = False
    if fix_n is None:
        ns = np.arange(n_range[0], n_range[1] + 1e-9, 0.01)
        k = int(np.argmin([ssr(n) for n in ns]))
        bound = k in (0, len(ns) - 1)
        lo, hi = ns[max(k - 1, 0)], ns[min(k + 1, len(ns) - 1)]
        n = float(minimize_scalar(ssr, bounds=(lo, hi), method="bounded", options=dict(xatol=1e-6)).x)
    else:
        n = float(fix_n)
    x = x0 ** n
    A = (w * x * a).sum() / (w * x * x).sum()
    J = np.c_[x] if fix_n is not None else np.c_[x, A * x * np.log(x0)]
    cov = ssr(n) / max(len(f) - J.shape[1], 1) * np.linalg.inv(J.T @ (w[:, None] * J))
    aw = (w * a).sum() / w.sum()
    r2 = 1 - ssr(n) / max((w * (a - aw) ** 2).sum(), 1e-300)
    return A, n, float(np.sqrt(cov[0, 0])), float(np.sqrt(cov[1, 1])) if fix_n is None else 0.0, float(r2), A * x, bound


def _spectral_result(f, a, w, part0, mode, fix_n, warns):
    A, n, sa, sn, r2, fit, bound = _powerlaw(f, a, w, part0.f_ref, fix_n)
    if fix_n is None:
        rel_bw = (f[-1] - f[0]) / (0.5 * (f[-1] + f[0]))
        if rel_bw < 0.35 or sn > 0.3 or bound:
            warns.append(f"频带 {f[0] / 1e6:.2f}–{f[-1] / 1e6:.2f} MHz（相对带宽 {rel_bw:.2f}）、σ_n = {sn:.2f}"
                         + ("、n 落在搜索边界" if bound else "") + "：n 与 α0 解耦不了，建议固定 fix_n")
    k = NP_M_TO_DB_MM
    return AttenuationFit(A * k, n, sa * k, sn, r2, mode, part0.f_ref, _with_att(part0, mode, A * k, n),
                          f, a * k, fit * k, (a - fit) * k, warnings=warns)


def _select_band(f, P_e, P_s, band, band_db):
    if band is not None:
        sel = (f >= band[0]) & (f <= band[1])
    else:
        lvl = 10 ** (band_db / 10)
        sel = (np.all(P_e >= lvl * P_e.max(1, keepdims=True), 0) & np.all(P_s >= lvl * P_s.max(1, keepdims=True), 0))
    sel &= (f > 0) & np.all(P_e > 0, 0) & np.all(P_s > 0, 0)
    if sel.sum() < 3:
        raise ValueError(f"有效频带内只有 {sel.sum()} 个频点：信噪比太低或时间窗太短")
    return sel


# ---------------------------------------------------------------- ②A 平底试块多次底面回波

def r_loaded(sin_inc, part, load=None, mode="L", full=False):
    """工件表面压着流体半空间 load（楔块、耦合层，流体近似；None = 自由面）时的同型反射系数 R_PP（mode="L"）或 R_SS，
    位移幅值比、偏振约定同 physics.r_free_matrix，sin_inc 为工件里 mode 波的入射角正弦。

    逐角度解界面上 u_z 连续、σ_zz 连续（流体 σ_zz = −p）、σ_xz = 0 的 3×3 线性方程，未知数为反射 P、反射 S、透射流体 P 的位移幅值
    （公因子 iω 约去；超临界 cos 取虚部 ≥ 0，同全库）。同型系数对 z 镜像不变，上表面、底面同一个值。
    正入射 R = (Z_f − Z_s)/(Z_f + Z_s)；load = None 即 r_free。tests 核对 Brekhovskikh 闭式与三区法向能流守恒。
    full=True 返回 (R_P, R_S, T_f) 三个幅值（能流核对用）。"""
    if load is None and not full:
        return r_free(sin_inc, part, mode)
    zf, cf_ = (0.0, 1.0) if load is None else (load.rho * load.cl, load.cl)
    p = np.asarray(sin_inc, float) / part.c(mode)
    sp, ss, sf = p * part.cl, p * part.ct, p * cf_
    cp, cs, cf = (np.sqrt(1 - s ** 2 + 0j) for s in (sp, ss, sf))
    zl, zt, one = part.rho * part.cl, part.rho * part.ct, np.ones_like(cp)
    c2 = (1 - 2 * ss ** 2) * one
    A = np.stack([np.stack([-cp, ss * one, -cf], -1),                    # u_z
                  np.stack([zl * c2, -2 * zt * ss * cs, -zf * one], -1),  # σ_zz
                  np.stack([-2 * zt * ss * cp, -zt * c2, 0 * one], -1)],  # σ_xz
                 -2)
    b = (np.stack([cp, zl * c2, 2 * zt * ss * cp], -1) if mode == "L" else np.stack([ss * one, 2 * zt * cs * ss, -zt * c2], -1))
    if load is None:                                                       # 自由面：u_z 不约束，丢掉透射未知数
        A, b = A[..., 1:, :2], b[..., 1:]
    x = np.linalg.solve(A, -b[..., None])[..., 0]
    if full:
        return (x[..., 0], x[..., 1], x[..., 2] if load is not None else 0 * x[..., 0])
    return x[..., 0] if mode == "L" else x[..., 1]


def _bounce(probe, wedge, part, depth, mode):
    """阵元中心收发对经平行面同型反射、展开深度 depth 的声线 (N, N)：走时、工件内声程、工件内入射角正弦（同 forward._backwall 的声线）。"""
    el, c = probe.elements(), part.c(mode)
    ray = fermat_bounce(np.stack(np.broadcast_arrays(el[:, None, 0], el[:, None, 1] + el[None, :, 1]), -1),
                        np.c_[el[:, 0], np.zeros(len(el))], c if wedge is None else wedge.cl, c, c, depth)
    return ray["t"], ray["ra"] + ray["rb"], ray["sina"]


def backwall_fmc(probe, wedge, part, T, mode="L", fs=25e6, n_t=2048, t0=0.0, orders=(1, 2), top_load=None):
    """平板第 n 次（n ∈ orders）同型底面回波的 FMC (N, N, n_t)，时间轴、FFT 约定同 simulate_fmc。

    平行界面间的同型多次反射可以展开：第 n 次回波 = 厚 nT 的板的一次底面回波（forward._backwall：阵元线源、楔块透射 /
    Miller-Pursey、扩散、2.5D 都按展开声路）× 多出的 n − 1 次底面反射 R_free(θ) 和 n − 1 次上表面反射 R_top(θ)，各次同一入射角 θ。
    上表面压着楔块（top_load 默认 = wedge；接触式默认自由面，探头面、耦合层可另给 Material）：R_top 是 r_loaded。
    钢 / Rexolite 正入射 R_top = −0.90：当成自由面（−1）的话，2T = 50 mm 上的 0.9 dB 全算进衰减。
    波型转换的多次回波（LT、TL …）到达时刻不同，不在这里，标定时靠时间窗避开。
    shortcut: R 用阵元中心声线的入射角，n_seg > 1 时子线源之间的角度差忽略（近正入射时 R 随角度几乎不变）。"""
    if wedge is None and mode != "L":
        raise ValueError("接触式底面回波只支持纵波（forward._backwall 用的是 Miller-Pursey P 波指向性）")
    f_all = np.fft.rfftfreq(n_t, 1 / fs)
    band = _band(probe, f_all)
    f = f_all[band]
    top = wedge if top_load is None else top_load
    X = 0
    for n in orders:
        sa = _bounce(probe, wedge, part, n * T, mode)[2]
        R = (r_free(sa, part, mode) * r_loaded(sa, part, top, mode)) ** (n - 1)
        X = X + _backwall(probe, wedge, part, n * T, f, mode, combos=[mode * 2]) * R
    X = X * probe.spectrum(f)[:, None, None] * np.exp(-2j * np.pi * f * t0)[:, None, None]
    spec = np.zeros((len(f_all), probe.n_el, probe.n_el), complex)
    spec[band] = np.conj(X)  # e^{-iωt} → numpy FFT 的 e^{+iωt}，同 simulate_fmc
    return sfft.irfft(spec, n=n_t, axis=0, workers=-1).transpose(1, 2, 0)


def fit_attenuation_backwall(fmc, probe, wedge, part0, T, mode="L", orders=(1, 2), windows=None, fix_n=2.0,
                             band=None, band_db=-20.0, noise_rms=None, top_load=None):
    """平底试块多次底面回波 → mode 波衰减 α(f) = α0 (f/f_ref)^n（f_ref = part0.f_ref，part0 的这一波型衰减不用）。

    第 m 次回波窗内（各窗等长 n_w、矩形）：实测 E_m,ij(f)，α = 0 的同几何正演 B_m,ij(f)（backwall_fmc，同一窗裁剪），收发对功率和
    P_m = Σ_ij |·|²。模型 E = G·S(f)·B·e^{−α(f) L_m,ij}，L 为该收发对在工件里的声程，G·S(f) 对各次回波相同：
      z_m(f) = ½ ln(P_m^exp / P_m^sim) = c(f) − α(f) L̄_m(f)，L̄_m = Σ|B_m|² L_m / Σ|B_m|²
    （e^{−2αL} 的功率加权平均取一阶：16 阵元、T = 25 mm 时各对声程散布约 ±1 %，二阶项 < 1e-4 Np）。
    c(f) 吸收增益与真实系统函数，逐频点对各次回波加权回归（权 P_m^exp，白噪声下 ∝ 信噪比）消掉，得 α̂(f)；两次回波时就是
      α̂(f) = [z_1 − z_2] / (L̄_2 − L̄_1) ≈ ln|(B1^exp/B1^sim) / (B2^exp/B2^sim)| / 2T（近正入射）。
    然后在频带内对 α̂(f) 加权拟合幂律：fix_n 给定时一步线性；None 时 n ∈ [0.5, 4] 剖面寻优，带宽不够解耦时警告。
    windows：[(t_a, t_b)]；None = 按阵元中心声线走时 ± 3/(bw·f0)（相邻回波之间不超过间隔的一半）。
    band：(f_lo, f_hi)；None = 各次回波实测、模型功率都在各自峰值 band_db 以内的频点。
    noise_rms（这份数据的增益下）：给了就从 P_m^exp 扣掉噪声功率 N_tx·N_rx·n_w·σ²。"""
    warns = []
    rf, fs, t0 = np.asarray(fmc.rf, float), fmc.fs, fmc.t0
    n_t = rf.shape[-1]
    part_0 = _with_att(part0, mode, 0.0, part0.att_n)
    path = [_bounce(probe, wedge, part0, n * T, mode) for n in orders]
    if windows is None:
        gaps = [q[0].min() - p[0].max() for p, q in zip(path, path[1:])]
        pad = min([3 / (probe.bw * probe.f0)] + [0.5 * g for g in gaps])
        windows = [(t.min() - pad, t.max() + pad) for t, _, _ in path]
    n_w = max(int(round((b - a) * fs)) for a, b in windows)
    P_e, P_s, Lb = [], [], []
    for (_, L, _), n, (a, _) in zip(path, orders, windows):
        k = int(round((a - t0) * fs))
        if k < 0 or k + n_w > n_t:
            raise ValueError(f"第 {n} 次底面回波窗 {a * 1e6:.2f} µs 起、{n_w} 点超出采集时间窗")
        _clipped(fmc, a, a + n_w / fs, warns, f"第 {n} 次底面回波")
        E = np.fft.rfft(rf[..., k:k + n_w])
        # 模型只算这一次回波、只算窗前后各一个窗长：回波整个在窗里，不会绕回；频点少几倍
        m = backwall_fmc(probe, wedge, part_0, T, mode, fs, sfft.next_fast_len(3 * n_w), t0 + (k - n_w) / fs, (n,), top_load)
        B = np.abs(np.fft.rfft(m[..., n_w:2 * n_w])) ** 2
        P_e.append((np.abs(E) ** 2).sum((0, 1)) - (0 if noise_rms is None else rf.shape[0] * rf.shape[1] * n_w * noise_rms ** 2))
        P_s.append(B.sum((0, 1)))
        Lb.append((B * L[..., None]).sum((0, 1)) / np.maximum(P_s[-1], 1e-300))
    f = np.fft.rfftfreq(n_w, 1 / fs)
    P_e, P_s, Lb = np.array(P_e), np.array(P_s), np.array(Lb)
    sel = _select_band(f, P_e, P_s, band, band_db)
    a, w = _alpha_f(0.5 * np.log(P_e[:, sel] / P_s[:, sel]), Lb[:, sel], P_e[:, sel])
    return _spectral_result(f[sel], a, w, part0, mode, fix_n, warns)


# ---------------------------------------------------------------- ②B 多深度已知缺陷

@dataclass
class FlawShot:
    """一次已知缺陷的采集。fmc 和 peak_db 二选一（peak_db：已读好的峰值 dB，在 gain_db 增益下）。
    gain_db=None 取 fmc.meta["gain_db"]；probe=None 取 fmc.probe，再没有就用公共探头（探头摆放不同的，在这里给各自的 WedgeArray）。
    T 给了时模型加底面视图（框内有底面相关回波时才需要）。"""
    flaw: object
    fmc: FMCData = None
    peak_db: float = None
    gain_db: float = None
    probe: object = None
    T: float = None


def _peak(rf, fs, t0, probe, wedge, part, mode, pts, tau):
    """框 pts 内 TFM 包络最大值，峰附近 ±0.6 mm、0.1 mm 网格上细读（block1340 的读法）→ (峰值, 细读网格的走时表)。"""
    p = pts[im.tfm(rf, fs, tau, t0=t0).argmax()]
    tn = im.tof(probe, wedge, part, _grid(p[0] - 0.6e-3, p[0] + 0.6e-3, p[1] - 0.6e-3, p[1] + 0.6e-3, 0.1e-3), mode)
    return float(im.tfm(rf, fs, tn, t0=t0).max()), tn


def _gate(rf, fs, t0, t_ij, n_w):
    """各收发对以 t_ij (N, N) 为中心、长 n_w 的矩形窗 → (N, N, n_w)。"""
    k = np.rint((t_ij - t0) * fs).astype(int) - n_w // 2
    if k.min() < 0 or k.max() + n_w > rf.shape[-1]:
        raise ValueError("缺陷回波的时间窗超出采集时间窗")
    return np.take_along_axis(rf, k[..., None] + np.arange(n_w), -1)


def fit_attenuation_flaws(shots, probe, wedge, part0, mode="T", fix_n=2.0, alphas=None, ref_gain_db=0.0, box=4e-3,
                          step=0.2e-3, band_db=-20.0):
    """多深度已知缺陷（SDH、FBH …，任意试块；斜楔块横波或接触式纵波）→ mode 波衰减。blocks/block1340 测试 3 的泛化。

    读数：缺陷中心 ±box 框内 TFM（mode 直射视图）包络最大值，再在峰附近细读（_peak）；实测、模型同一读法。
    实测 R_k = 20 lg 峰值 + (ref − G_k)（或 peak_db + ref − G_k），模型 M_k(α) = 同几何正演在 alphas（dB/mm）上的峰值 dB，
    最小二乘 R_k = M_k(α) + C（calib._fit：样条插值 α，C 吸收增益和系统函数绝对值，σ_α 线性化，K ≥ 3）。
    全是 FMCData 时同时做谱比法：各收发对在缺陷回波时刻 τ_i + τ_j 附近等长加窗，功率谱和 P_k(f) 与 α = 0 模型比，
      z_k(f) = ½ ln(P_k^exp / P_k^sim) = c(f) − α(f) L̄_k(f)（同底面回波法，L = 收发两段工件声程），逐频点回归得 α̂(f) 再拟合幂律
      （深孔频谱重心下移就是 α̂(f) 随 f 上升）。c(f) 吸收真实系统函数，所以谱比法不受 S(f) 影响。
    fix_n=None（要 FMCData）：α0、n、σ 取谱比法，C 和逐缺陷残差取幅值法在这组 (α0, n) 处的值。
    fix_n 给定：α 取幅值法；与谱比法差得多时警告。幅值法的 M_k 按 probe 的系统函数给频率加权，
      probe 只是名义谱时会偏：16 阵元 2.25 MHz 横波、4 孔 10–55 mm，|S| 带 ±30 % 起伏时 +9 %、中心频率低 5 % 时 −7 %
      （谱比法两种情况都是 −1.7 %）。要定量先标 S(f)：calibrate_environment 同时给了参考反射体时把 ②③ 交替一次，实测回到 < 2 %。
    shortcut: 模型只算直射视图（shot.T 给了才加底面视图）；框里有别的强反射体（底面、相邻孔）要缩小 box。"""
    shots = list(shots)
    if len(shots) < 3:
        raise ValueError(f"只有 {len(shots)} 个缺陷：拟合 α、C 并估 σ 至少要 3 个")
    # 4 点（单段三次）：深孔在 f² 衰减下频谱下移，M(α) 略弯；3 点抛物线在 α = 0.03 处差约 1 %
    alphas = np.linspace(0.0, 0.1, 4) if alphas is None else np.asarray(alphas, float)
    if fix_n is None and any(s.fmc is None for s in shots):
        raise ValueError("联合拟合 n 要每个缺陷的原始 FMCData；只有峰值表时请固定 fix_n")
    warns, R, models = [], [], []
    for k, s in enumerate(shots):
        pr = s.probe or (s.fmc.probe if s.fmc is not None and s.fmc.probe is not None else probe)
        fs = s.fmc.fs if s.fmc is not None else 25e6
        cx, cz = s.flaw.center
        bx = _grid(cx - box, cx + box, cz - box, cz + box, step)
        tb = im.tof(pr, wedge, part0, bx, mode)
        pad = 4 / (pr.bw * pr.f0)
        t0, n_t = _span(tb, fs, pad)                       # 框 ±4 mm 的走时范围已含回波，外加 4 个脉宽
        rf0 = simulate_fmc(pr, wedge, _with_att(part0, mode, 0.0, part0.att_n), s.T, [s.flaw], mode, fs, n_t, t0=t0)
        models.append(dict(probe=pr, fs=fs, t0=t0, n_t=n_t, rf0=rf0, tn=_peak(rf0, fs, t0, pr, wedge, part0, mode, bx, tb)[1]))
        if s.gain_db is not None:
            g = s.gain_db
        else:
            g = s.fmc.meta.get("gain_db") if s.fmc is not None else None
            if g is None:
                warns.append(f"缺陷 {k} 没有采集增益，按参考增益处理")
                g = ref_gain_db
        if s.fmc is not None:
            _clipped(s.fmc, 2 * tb.min() - pad, 2 * tb.max() + pad, warns, f"缺陷 {k} 的回波")
            R.append(20 * np.log10(_peak(s.fmc.rf, s.fmc.fs, s.fmc.t0, pr, wedge, part0, mode, bx, tb)[0]) + ref_gain_db - g)
        else:
            R.append(float(s.peak_db) + ref_gain_db - g)
        models[-1]["scale"] = 10 ** ((ref_gain_db - g) / 20)
    spec = _flaw_spectra(shots, models, wedge, part0, mode, band_db, fix_n) if all(s.fmc is not None for s in shots) else None
    n = spec.att_n if fix_n is None else float(fix_n)
    M = np.empty((len(shots), len(alphas)))
    for k, (s, m) in enumerate(zip(shots, models)):
        for j, a in enumerate(alphas):
            rf = m["rf0"] if a == 0 else simulate_fmc(m["probe"], wedge, _with_att(part0, mode, a, n), s.T, [s.flaw], mode,
                                                       m["fs"], m["n_t"], t0=m["t0"])
            M[k, j] = 20 * np.log10(im.tfm(rf, m["fs"], m["tn"], t0=m["t0"]).max())
    R = np.array(R)
    if fix_n is None:                       # 联合拟合：α0、n 取谱比法（不受 S(f) 影响），幅值只给 C 和残差
        alpha, sigma = spec.alpha_db_per_mm, spec.sigma_alpha
        res = R - CubicSpline(alphas, M, axis=1)(alpha)
        C, resid = float(res.mean()), res - res.mean()
        warns += spec.warnings
    else:
        fit = _fit(np.arange(len(shots)), R, M, alphas)
        alpha, sigma, C, resid = float(fit["alpha"]), float(fit["sigma"]), float(fit["C"]), fit["resid"]
        if fit["at_bound"]:
            warns.append(f"α 落在 alphas 边界（{alphas[0]:g}–{alphas[-1]:g} dB/mm），扩大 alphas 重算")
        if spec is not None and abs(alpha - spec.alpha_db_per_mm) > max(3 * np.hypot(sigma, spec.sigma_alpha),
                                                                     0.05 * abs(spec.alpha_db_per_mm), 1e-3):
            warns.append(f"幅值法 α = {alpha:.4f}、谱比法 {spec.alpha_db_per_mm:.4f} dB/mm 对不上：多半是探头系统函数没标定"
                         "（幅值法对 S(f) 的频带加权敏感，谱比法不受影响），先标 S(f) 再拟合")
    r2 = 1 - (resid ** 2).sum() / max(((R - R.mean()) ** 2).sum(), 1e-300)
    out = AttenuationFit(alpha, n, sigma, spec.sigma_n if spec else 0.0, float(r2), mode, part0.f_ref,
                         _with_att(part0, mode, alpha, n), resid=resid, C=C, warnings=warns)
    if spec is not None:
        out.f, out.alpha_f, out.alpha_fit = spec.f, spec.alpha_f, spec.alpha_fit
    return out


def _flaw_spectra(shots, models, wedge, part0, mode, band_db, fix_n):
    """fit_attenuation_flaws 的谱比法：各缺陷收发对加窗功率谱 vs α = 0 模型 → α̂(f) → 幂律 (α0, n)。"""
    fs = {m["fs"] for m in models}
    if len(fs) != 1:
        raise ValueError(f"各缺陷采样率不同（{sorted(fs)}），谱比法要同一采样率")
    fs = fs.pop()
    halves = [3 / (m["probe"].bw * m["probe"].f0) + 2 * getattr(s.flaw, "radius", getattr(s.flaw, "diameter", 0) / 2)
              / part0.c(mode) for s, m in zip(shots, models)]
    n_w = int(np.ceil(2 * max(halves) * fs))
    P_e, P_s, Lb = [], [], []
    for s, m in zip(shots, models):
        pr, c = m["probe"], np.asarray(s.flaw.center, float)
        tau = im.tof(pr, wedge, part0, c[None], mode)[:, 0]
        t_ij = tau[:, None] + tau[None, :]
        el = pr.elements()
        r = np.hypot(*(c - el).T) if wedge is None else fermat(el, c[None], wedge.cl, part0.c(mode))["r2"]
        E = np.abs(np.fft.rfft(_gate(np.asarray(s.fmc.rf, float), fs, s.fmc.t0, t_ij, n_w))) ** 2 * m["scale"] ** 2
        B = np.abs(np.fft.rfft(_gate(m["rf0"], fs, m["t0"], t_ij, n_w))) ** 2
        P_e.append(E.sum((0, 1)))
        P_s.append(B.sum((0, 1)))
        Lb.append((B * (r[:, None] + r[None, :])[..., None]).sum((0, 1)) / np.maximum(P_s[-1], 1e-300))
    f = np.fft.rfftfreq(n_w, 1 / fs)
    P_e, P_s, Lb = np.array(P_e), np.array(P_s), np.array(Lb)
    sel = _select_band(f, P_e, P_s, None, band_db)
    a, w = _alpha_f(0.5 * np.log(P_e[:, sel] / P_s[:, sel]), Lb[:, sel], P_e[:, sel])
    return _spectral_result(f[sel], a, w, part0, mode, fix_n, [])


# ---------------------------------------------------------------- 图像域电子噪声功率

def _interp_noise(n_t, fs, fc, noise):
    """imaging._interp（相位校正线性插值）取到的解析信号噪声的二阶矩 E|v|² = a0 − 2·fr(1 − fr)·a1，返回 (a0, a1)。

    各道噪声平稳、相互独立，双边谱 S_k（白噪声 S_k = σ²）。解析信号 a = ifft(h·fft(x))（h 同 imaging._hilbert_spec），
    取样 v = (1 − fr)·a[i0] + fr·e^{−iθ}·a[i0+1]（再乘单位模的 e^{iθ·fr}），θ = 2π fc/fs。代入 E[X_k X_l*] = n_t S_k δ_kl：
      E|v|² = (1/n_t) Σ_k |h_k|² S_k |(1 − fr) + fr e^{i(2πk/n_t − θ)}|²
            = (1/n_t) Σ_k |h_k|² S_k [1 − 2 fr(1 − fr)(1 − cos(2πk/n_t − θ))]
    白噪声 a0 = 2σ²(1 − 1/n_t)。fr = 0、1 落在样点上就是解析信号方差；fr = ½ 时的损失看噪声谱离 fc 多远：宽带白噪声约 −40 %，
    窄带噪声几乎没有——所以不能用 (1 − u)² + u² 的均值 2/3 这类常数（相邻解析样点是相关的）。
    noise：白噪声 rms，或 (f, psd) 单边功率谱（rf 单位²/Hz，S_k = psd·fs/2）；DC 项置 0（成像前各道去了均值）。"""
    k = np.arange(n_t // 2 + 1)
    h2 = np.full(len(k), 4.0)
    h2[0] = 1.0
    if n_t % 2 == 0:
        h2[-1] = 1.0
    S = np.interp(k * fs / n_t, *noise) * fs / 2 if isinstance(noise, tuple) else np.full(len(k), float(noise) ** 2)
    S[0] = 0.0
    g = h2 * S / n_t
    return g.sum(), (g * (1 - np.cos(2 * np.pi * k / n_t - 2 * np.pi * fc / fs))).sum()


def _pix_noise(x, n_t, a0, a1):
    """小数采样位置 x 处的 E|v|²；窗外（imaging._interp 取 0）为 0。"""
    ok = (x >= 0) & (x <= n_t - 1)
    fr = x - np.minimum(np.floor(np.where(ok, x, 0.0)), n_t - 2)
    return np.where(ok, a0 - 2 * fr * (1 - fr) * a1, 0.0)


def tfm_noise_power(tau, n_t, fs, t0, fc, noise=1.0, tau_rx=None):
    """imaging.tfm（weight=None）图像各像素处电子噪声的期望功率 E|I|² (P,)，不用蒙特卡洛。
    I = Σ_ij v_ij，各收发对噪声独立，所以 E|I|² = Σ_ij E|v_ij|²，逐对按 _interp_noise 在各自的小数采样位置 (τ_i + τ_j − t0)·fs 上累加。
    fc 必须是成像那份数据的中心频率 imaging._fc（tfm 用它做相位校正）。tau_rx 同 tfm。"""
    a0, a1 = _interp_noise(n_t, fs, fc, noise)
    tr = tau if tau_rx is None else tau_rx
    return sum(_pix_noise((t + tr - t0) * fs, n_t, a0, a1).sum(0) for t in tau)


def sscan_noise_power(t_tx, n_pairs, n_t, fs, t0, fc, noise=1.0):
    """imaging.sscan（包络）各取样点电子噪声的期望功率 E|I|²，形状同 t_tx（imaging.sscan_geometry 的输出）。
    一条声线是 N² 个收发对的解析谱乘延时相移后相加，相移是单位模：E|Y_k|² = N²·|h_k|²·n_t·S_k，再在 2·t_tx 处同样插值取样。"""
    a0, a1 = _interp_noise(n_t, fs, fc, noise)
    return n_pairs * _pix_noise((2 * t_tx - t0) * fs, n_t, a0, a1)


def _noise_here(noise, fmc, warns):
    """electronic_noise → 这份数据增益下的白噪声 rms 或 (f, psd)。"""
    if noise is None or not isinstance(noise, ElectronicNoise):
        return noise
    g = fmc.meta.get("gain_db")
    if g is None:
        warns.append("数据没有 meta['gain_db']，电子噪声按它就在参考增益下扣")
        g = noise.ref_gain_db
    return noise.psd_f, noise.psd * 10 ** ((g - noise.ref_gain_db) / 10)


# ---------------------------------------------------------------- ④ 晶粒散斑强度 η

class _Reader:
    """同一组像素、同一成像算子读「参考缺陷峰值」与「各 ROI 的 mean|I|²」：实测、模型、噪声功率三方共用。sscan=None 为 TFM。"""

    def __init__(self, probe, wedge, part, mode, rois, center, box, step, sscan):
        self.a, self.ss = (probe, wedge, part, mode), sscan
        cx, cz = center
        if sscan is None:
            self.bx = _grid(cx - box, cx + box, cz - box, cz + box, step)
            self.tb = im.tof(probe, wedge, part, self.bx, mode)
            self.tau = [im.tof(probe, wedge, part, _grid(*r, step), mode) for r in rois]
            self.n = [t.shape[1] for t in self.tau]
            self.t_range = 2 * min(t.min() for t in self.tau + [self.tb]), 2 * max(t.max() for t in self.tau + [self.tb])
        else:
            z_max = max(max(r[3] for r in rois), cz + box)
            self.kw = dict(angles=np.asarray(sscan["angles"], float), mode=mode, depth=sscan.get("depth"), z_max=z_max,
                           n_s=int(np.ceil(z_max / step)))
            _, X, Z, self.t_tx = im.sscan_geometry(probe, wedge, part, **self.kw)
            self.masks = [(X >= r[0]) & (X <= r[1]) & (Z >= r[2]) & (Z <= r[3]) for r in rois]
            self.mbox = (np.abs(X - cx) <= box) & (np.abs(Z - cz) <= box)
            if not all(m.any() for m in self.masks + [self.mbox]):
                raise ValueError("有 ROI 或缺陷框不在扇扫扇区里")
            self.n = [int(m.sum()) for m in self.masks]
            self.t_range = 2 * self.t_tx.min(), 2 * self.t_tx.max()

    def _sscan(self, rf, fs, t0):
        kw = self.kw
        return im.sscan(rf, fs, *self.a[:3], kw["angles"], kw["mode"], kw["depth"], kw["z_max"], kw["n_s"], t0=t0)[2]

    def rois(self, rf, fs, t0):
        if self.ss is None:
            img = im.tfm(rf, fs, np.hstack(self.tau), t0=t0)
            return np.array([np.mean(b ** 2) for b in np.split(img, np.cumsum(self.n)[:-1])])
        img = self._sscan(rf, fs, t0)
        return np.array([np.mean(img[m] ** 2) for m in self.masks])

    def peak(self, rf, fs, t0):
        if self.ss is None:
            return _peak(rf, fs, t0, *self.a, self.bx, self.tb)[0]
        return float(self._sscan(rf, fs, t0)[self.mbox].max())

    def noise(self, n_t, fs, t0, fc, noise):
        if self.ss is None:
            return np.array([tfm_noise_power(t, n_t, fs, t0, fc, noise).mean() for t in self.tau])
        p = sscan_noise_power(self.t_tx, self.a[0].n_el ** 2, n_t, fs, t0, fc, noise)
        return np.array([p[m].mean() for m in self.masks])


@dataclass
class GrainFit:
    """晶粒散斑强度拟合结果。eta 为 part.f_ref 处、mode 波的 η（1/m，同 materials.SPECKLE）；noise_dominated 时 eta 是上界。"""
    eta: float
    eta_ci: tuple                     # 95 % 区间（散斑自然起伏 + 模型种子数 + 噪声扣除放大）
    noise_dominated: bool
    snr_grain_vs_elec_db: float       # 图像域 晶粒 / 电子噪声 功率比
    a_flaw_exp: float
    a_flaw_sim: float
    rois: list                        # 每个 ROI 一个 dict：eta、p_bg、p_elec、p_flaw、p_grain、p_sim、rel_sd、noise_dominated
    model: dict                       # 模型统计；同一组输入换数据（或换电子噪声）再拟合时传回 model=，跳过正演
    warnings: list = field(default_factory=list)


def fit_grain_noise(fmc, probe, wedge, part, T, ref_flaw, noise_roi, electronic_noise=None, mode="T", eta0=1.0,
                    seeds=(0, 1, 2, 3), step=0.2e-3, box=4e-3, sscan=None, per_cell=2, model=None, background=()):
    """标准试块（已知参考缺陷 ref_flaw + 无缺陷母材 ROI）→ 晶粒散斑强度 η。

    1) 同一成像算子（TFM；sscan=dict(angles=…, depth=…) 为扇扫）读实测参考缺陷峰值 A_exp 与各 ROI 背景均方 P_bg = mean|I|²
       （均方而不是最大值：瑞利散斑的框内极值起伏 ±3–4 dB，均方只有 1/sqrt(独立分辨单元数)）。成像前各道去均值。
       background：探头挪到别处（无缺陷、同一组相对探头的 ROI）再采的几帧，背景均方按各自增益换到 fmc 的增益后一起平均。
       一帧的统计量有限：16 阵元 5 MHz 接触式，探头正下方 16 × 8 mm 的 ROI 约 110 个独立散斑单元（均方相对起伏 9.5 %），
       偏到孔径外、或更深，单元变大、起伏到 20 % 以上；所以要 η 到 ±15 %，像 1340 规程读噪声那样多采两三个位置。
    2) 扣电子噪声：electronic_noise（ElectronicNoise 自动换到 fmc 的增益并按实测谱算；或 fmc 增益下的白噪声 rms）
       用 tfm_noise_power 的解析式推到图像域得 P_elec；参考缺陷的旁瓣进 ROI 的功率 P_flaw = (A_exp/A_sim)²·模型缺陷像在 ROI 的均方
       （只在 fmc 这一帧里）；P_grain = max(0, P_bg − P_elec − P_flaw)。P_bg − P_flaw ≤ 1.15·P_elec 的 ROI 算被电子噪声淹没，不拟合假晶粒噪声。
    3) 散斑功率 ∝ η：单位强度 η0 下 len(seeds) 组晶粒（materials.speckle_grains，每 λ² per_cell 个；功率只看 η，与密度无关）
       走快速正演（_grains_fast），ROI 均方 P_sim 与模型参考缺陷峰值 A_sim 之比，解析反演
         η_r = η0 · (P_grain / A_exp²) / (P̄_sim / A_sim²)
       各 ROI 在对数域按 1/var 加权：var = rel_sd²·[(P_grain² + P_elec²)/(K·P_grain²) + 1/n_seed]，K 为帧数，rel_sd 是单组实现
       ROI 均方的相对起伏（由种子间离散估）。全部 ROI 都被淹没时 noise_dominated = True，eta 给上界
         η_up = η0·Σ n_r max(0.15 P_elec, P_bg − P_elec − P_flaw + 2 rel_sd P_bg/√K) / (A_exp² Σ n_r P̄_sim / A_sim²)。
    增益在比值里消掉，系统函数消不掉：散斑按 (f/f_ref)^{3/2} 加权、参考孔回波另有频率规律，两者对 S(f) 的频带加权不同。
    |S| 带 ±30 % 起伏时用名义谱算，η 偏 +34 %（真谱 −5 %）——probe 要用 calibrate_system_spectrum 标过的。
    模型只算直射视图、T 只用于检查：ROI 要离底面一个分辨单元以上（底面相关视图的散斑只落在展开深度 ≈ T 附近），离参考缺陷
    3–4 个分辨宽度以上。shortcut: 参考缺陷峰值里混着的散斑（缺陷比散斑高 30 dB 时约 ±3 % 幅值）不扣、不计入区间；
    background 各帧当作独立实现，探头挪得比 ROI 还小时各帧相关，区间会偏窄。"""
    warns = []
    rois = [tuple(float(v) for v in r) for r in noise_roi]
    lam = part.c(mode) / probe.f0
    if T is not None and any(r[3] > T - 2 * lam for r in rois):
        warns.append("有 ROI 离底面不到 2λ：底面回波 / 底面相关视图会混进背景")
    reader = _Reader(probe, wedge, part, mode, rois, ref_flaw.center, box, step, sscan)
    nz = _noise_here(electronic_noise, fmc, warns)          # fmc 增益下；各帧先换到这个增益，噪声就都按它算
    g0, frames, p_bg, p_el = fmc.meta.get("gain_db"), [fmc, *background], 0.0, 0.0
    for k, d in enumerate(frames):
        rf = np.asarray(d.rf, float)
        rf = rf - rf.mean(-1, keepdims=True)
        if k and g0 is not None:                            # 换到 fmc 的增益
            rf = rf * _gain(d, g0, warns, f"第 {k} 帧")
        fs, t0, n_t = d.fs, d.t0, rf.shape[-1]
        if reader.t_range[0] < t0 or reader.t_range[1] > t0 + (n_t - 1) / fs:
            warns.append(f"第 {k} 帧：ROI / 缺陷框的回波时刻超出时间窗，窗外按 0 成像，背景会偏低")
        if k == 0:
            _clipped(d, *reader.t_range, warns, "参考缺陷 / ROI 段")
            a_exp = reader.peak(rf, fs, t0)
        p_bg = p_bg + reader.rois(rf, fs, t0) / len(frames)
        if nz is not None:
            p_el = p_el + reader.noise(n_t, fs, t0, im._fc(im._hilbert_spec(rf), fs), nz) / len(frames)
    p_el = p_el + np.zeros(len(rois))
    fs = fmc.fs
    key = cache_key((probe, wedge, part, mode, rois, ref_flaw, eta0, tuple(seeds), step, box, sscan, per_cell, fs))
    if model is None or model.get("key") != key:
        model = _grain_model(reader, probe, wedge, part, mode, rois, ref_flaw, eta0, seeds, per_cell, fs, T, lam)
        model["key"] = key
    ps, a_sim = model["p_sim"], model["a_sim"]
    psim = ps.mean(0)
    if len(seeds) < 2:
        warns.append("只有 1 组种子，估不了散斑起伏，置信区间不可信")
        rel = np.full(len(rois), np.nan)
    else:
        rel = ps.std(0, ddof=1) / psim
    K = len(frames)
    p_fl = (a_exp / a_sim) ** 2 * model["p_flaw"] / K
    p_g = np.maximum(0.0, p_bg - p_el - p_fl)
    dom = p_bg - p_fl <= 1.15 * p_el
    ratio = psim / a_sim ** 2
    eta_r = eta0 * p_g / a_exp ** 2 / ratio
    var = rel ** 2 * ((p_g ** 2 + p_el ** 2) / np.maximum(p_g, 1e-300) ** 2 / K + 1 / len(seeds))
    up_r = np.maximum(0.15 * p_el, p_bg - p_el - p_fl + 2 * np.nan_to_num(rel) * p_bg / np.sqrt(K))
    n = np.array(reader.n, float)
    per = [dict(eta=float(eta_r[r]), p_bg=float(p_bg[r]), p_elec=float(p_el[r]), p_flaw=float(p_fl[r]), p_grain=float(p_g[r]),
                p_sim=float(psim[r]), rel_sd=float(rel[r]), noise_dominated=bool(dom[r])) for r in range(len(rois))]
    with np.errstate(divide="ignore"):
        snr = 10 * np.log10((n * p_g).sum() / (n * p_el).sum()) if p_el.any() else np.inf
    if dom.all():
        eta = float(eta0 * (n * up_r).sum() / a_exp ** 2 / (n * ratio).sum())
        warns.append(f"所有 ROI 的背景都在电子噪声 15 % 以内：晶粒噪声低于电子噪底，只给上界 η ≤ {eta:.3g} 1/m")
        return GrainFit(eta, (0.0, eta), True, snr, a_exp, a_sim, per, model, warns)
    if dom.any():
        warns.append(f"ROI {np.flatnonzero(dom).tolist()} 被电子噪声淹没，没有参与 η 的加权")
    use = ~dom
    wgt = 1 / var[use] if np.all(np.isfinite(var[use])) else np.ones(use.sum())
    ln = (wgt * np.log(eta_r[use])).sum() / wgt.sum()
    s = np.sqrt(1 / wgt.sum()) if np.all(np.isfinite(var[use])) else np.nan
    eta = float(np.exp(ln))
    if np.pi * eta > part.alpha(part.f_ref, mode):
        warns.append(f"散射衰减 πη = {np.pi * eta:.3g} Np/m 超过总衰减 {part.alpha(part.f_ref, mode):.3g} Np/m："
                     "背景里可能混进了确定性回波（旁瓣、几何回波、底面）")
    return GrainFit(eta, (eta * np.exp(-1.96 * s), eta * np.exp(1.96 * s)), False, snr, a_exp, a_sim, per, model, warns)


def _grain_model(reader, probe, wedge, part, mode, rois, ref_flaw, eta0, seeds, per_cell, fs, T, lam):
    """fit_grain_noise 的模型：参考缺陷单独正演（峰值、旁瓣进 ROI 的功率），η0 晶粒各种子的 ROI 均方。
    晶粒区域 = ROI 外包框外扩一圈 3 mm + 1.5 个横向分辨宽度（同 block1340.grain_noise）：框外的晶粒也经点扩散函数进框。"""
    r = np.array(rois)
    far = max(np.hypot(x - probe.x_center, z) for x in r[:, :2].ravel() for z in r[:, 3]) + probe.height
    m = 3e-3 + 1.5 * (lam * far / (probe.n_el * probe.pitch) + lam)
    x0, x1 = r[:, 0].min() - m, r[:, 1].max() + m
    z0, z1 = max(r[:, 2].min() - m, 0.5e-3), r[:, 3].max() + m
    if T is not None:
        z1 = min(z1, T)
    cx, cz = ref_flaw.center
    pts = np.vstack([_grid(x0, x1, z0, z1, 1e-3), [[cx, cz]]])
    t0, n_t = _span(im.tof(probe, wedge, part, pts, mode), fs, 4e-6 + 4 / (probe.bw * probe.f0))
    rf = simulate_fmc(probe, wedge, part, None, [ref_flaw], mode, fs, n_t, t0=t0)
    p_sim = [reader.rois(simulate_fmc(probe, wedge, part, None, [], mode, fs, n_t, t0=t0, seed=s, grains=speckle_grains(
        part, (x0, x1), (z0, z1), eta0, mode, seed=s, per_cell=per_cell)), fs, t0) for s in seeds]
    return dict(a_sim=reader.peak(rf, fs, t0), p_flaw=reader.rois(rf, fs, t0), p_sim=np.array(p_sim),
                grain_box=(x0, x1, z0, z1), window=(t0, n_t))


# ---------------------------------------------------------------- 串联

@dataclass
class EnvironmentReport:
    noise: ElectronicNoise = None
    attenuation: list = field(default_factory=list)   # 各次 AttenuationFit
    probe: object = None                               # 标定后的 CalibratedProbe（s_cal 已换到参考增益）
    grain: GrainFit = None
    warnings: list = field(default_factory=list)


def calibrate_environment(probe, wedge, part0, mode="T", *, air=None, backwall=None, flaws=None, ref=None, grain=None,
                          fix_n=2.0, ref_gain_db=0.0):
    """① 对空电子噪声 → ② 试块衰减 → ③ 参考反射体标定 S(f) → ④ 已知缺陷 + 母材 ROI 标定 η，得到能直接喂正演的
    (part, probe, noise_rms, speckle_eta, report)：
        simulate_fmc(probe, wedge, part, T, flaws, mode, …, noise_rms=noise_rms,
                     grains=materials.speckle_grains(part, x_range, z_range, speckle_eta, mode))
    就是参考增益 ref_gain_db 下的读数（probe.s_cal 和 noise_rms 都换到了参考增益）。每步都能省，省掉的沿用输入。
      air：对空 FMCData。
      backwall：fit_attenuation_backwall 的关键字 dict（至少 fmc、T；mode 默认 "L"；probe / wedge 默认同公共探头——
                底面回波常用另一只直探头，在这里给）。
      flaws：[FlawShot]（mode 波）。
      ref：(FMCData, 缺陷)：按缺陷框走时自动裁出回波段做 calibrate_system_spectrum；ε = 电子噪声功率 / 参考回波峰值频带功率
           （下限 1e-5；没有 ① 时用 calibrate_system_spectrum 的默认值）。和 flaws 一起给时 ②③ 交替一次：幅值法的 α 对系统函数敏感。
      grain：fit_grain_noise 的关键字 dict（fmc、ref_flaw、noise_roi，可带 T、sscan、seeds …），电子噪声用 ① 的结果。
    衰减两种都给时各自写进 att_l / att_t；Material 只有一个 att_n，取后拟合的 mode 波那次（两次的 n 不同时警告）。"""
    rep, part = EnvironmentReport(), part0
    if air is not None:
        rep.noise = fit_electronic_noise(air, ref_gain_db=ref_gain_db, probe=probe)
        rep.warnings += rep.noise.warnings
    if backwall is not None:
        kw = dict(dict(probe=probe, wedge=wedge, part0=part0, mode="L"), **backwall)
        g = kw["fmc"].meta.get("gain_db")
        if rep.noise is not None and g is not None:      # ① 喂给 ②：B2 弱，不扣噪声功率 α 偏低（30 mm 钢、B2 单道信噪比约 25 dB 时 −5 %）
            kw.setdefault("noise_rms", rep.noise.rms_at(g))
        rep.attenuation.append(fit_attenuation_backwall(**kw))
        part = _with_att(part, rep.attenuation[0].mode, rep.attenuation[0].alpha_db_per_mm, rep.attenuation[0].att_n)
    pc, fl = probe, None
    for _ in range(2 if flaws and ref is not None else 1):
        if flaws:
            fl = fit_attenuation_flaws(flaws, pc, wedge, part, mode, fix_n, ref_gain_db=ref_gain_db)
            part = _with_att(part, mode, fl.alpha_db_per_mm, fl.att_n)
        if ref is not None:
            pc = _calibrate_ref(ref, probe, wedge, part, mode, rep, ref_gain_db)
    if fl is not None:
        if rep.attenuation and abs(rep.attenuation[0].att_n - fl.att_n) > 1e-9:
            rep.warnings.append(f"底面回波法 n = {rep.attenuation[0].att_n:.2f} 与缺陷法 n = {fl.att_n:.2f} 不同，"
                                f"Material 只有一个 att_n，用 {fl.att_n:.2f}")
        rep.attenuation.append(fl)
    rep.warnings += [w for a in rep.attenuation for w in a.warnings]
    if ref is not None:
        rep.probe = pc
    if grain is not None:
        rep.grain = fit_grain_noise(**dict(dict(probe=pc, wedge=wedge, part=part, T=None, mode=mode,
                                                electronic_noise=rep.noise), **grain))
        rep.warnings += rep.grain.warnings
    return (part, pc, rep.noise.noise_rms if rep.noise else None, rep.grain.eta if rep.grain else None, rep)


def _calibrate_ref(ref, probe, wedge, part, mode, rep, ref_gain_db, box=4e-3):
    fmc, flaw = ref
    cx, cz = flaw.center
    tb = im.tof(probe, wedge, part, _grid(cx - box, cx + box, cz - box, cz + box, 1e-3), mode)
    pad = 5 / (probe.bw * probe.f0)
    k0 = max(0, int(np.floor((2 * tb.min() - pad - fmc.t0) * fmc.fs)))
    k1 = min(fmc.rf.shape[-1], int(np.ceil((2 * tb.max() + pad - fmc.t0) * fmc.fs)))
    crop = FMCData(np.asarray(fmc.rf[..., k0:k1], float), fmc.fs, fmc.t0 + k0 / fmc.fs)
    kw = {}
    g = fmc.meta.get("gain_db")
    if rep.noise is not None and g is not None:
        # Wiener：Ĥ = Σ B*A / (Σ|B|² + σ_N²/|H|²)，σ_N² = 每对每个频点的噪声功率 n_w·σ²（不乘对数：噪声和信号都随对数累加），
        # |H|²·max Σ|B|² ≈ max Σ|A|²。乘了对数 N² 的话，16 阵元时 ε 大 256 倍，频带两边被压掉，η 偏 −7 %（实测）
        A = (np.abs(np.fft.rfft(crop.rf)) ** 2).sum((0, 1))
        kw["eps"] = max(1e-5, (k1 - k0) * rep.noise.rms_at(g) ** 2 / A.max())
    pc = calibrate_system_spectrum(crop, probe, wedge, part, None, [flaw], mode, **kw)
    if g is None:
        rep.warnings.append("参考反射体采集没有 gain_db，标定的 S(f) 按参考增益算")
        g = ref_gain_db
    return replace(pc, s_cal=pc.s_cal * 10 ** ((ref_gain_db - g) / 20))
