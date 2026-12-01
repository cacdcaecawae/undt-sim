"""实验标定（v3 冻结规范 docs/实验标定驱动的高保真超声相控阵仿真方法.md）：随机噪底（原地重复帧差分 + 对空辅助）、试块衰减
（多深度已知缺陷的逐频跨深度回归 / 低维联合反演；平底试块三种口径）、整链复数响应 S(f) 与分通道残差、等效晶粒散斑强度 η_eff，
以及把四步串起来的 calibrate_environment。数据契约与 fit / validate / publish 三步闭环在 undt.undtcal（python -m undt.expcal …）。

全部复用 undt 的正演和成像：用 α = 0 的同几何正演扣掉扩散、孔径衍射和界面透反射，用同一个成像算子读实测和模型。单位 SI，衰减输出 dB/mm。
每个结果带辨识状态 status：identified / fixed_prior / below_detection / clutter_contaminated / not_identified / apparent_only。
增益：采集增益 G（dB，FMCData.meta["gain_db"]）下的读数 = 输入端物理量 × 10^(G/20)，换到参考增益 ref_gain_db 要乘 10^((ref − G)/20)。
电子噪声按输入端噪声处理，随增益同比例变。shortcut: ADC 量化噪声（1/12 LSB²）不随增益变、跨模拟增益档未必线性（v3 第 3.1 节）；
定量的噪底用正式检测增益下的原地重复帧（estimate_random_noise），对空数据只作坏道、串扰和噪声谱诊断。
推导写在各函数说明里；合成污染数据的闭环测试和实测数字在 tests/test_exp_calib.py，PaStudio 文件的用法见 examples/calibrate_experiment.py。
"""
from dataclasses import dataclass, field, fields, replace

import numpy as np
import scipy.fft as sfft
from scipy.optimize import minimize_scalar
from scipy.special import stdtrit

from . import imaging as im
from .calib import _fit, _grid, calibrate_system_spectrum
from .data import FMCData
from .forward import _backwall, _band, cache_key, simulate_fmc
from .materials import DB_PER_NP, speckle_grains
from .physics import fermat, fermat_bounce, r_free
from .probe import CalibratedProbe, WedgeArray, tx_sources
from .scatter import SDH

NP_M_TO_DB_MM = DB_PER_NP / 1e3


def _gain(fmc, ref_gain_db, warns, what):
    """换到参考增益的幅值倍数 10^((ref − G)/20)；没有 gain_db 时当作就在参考增益（倍数 1）并警告。"""
    g = fmc.meta.get("gain_db") if isinstance(fmc, FMCData) else None
    if g is None:
        warns.append(f"{what}没有 meta['gain_db']，按参考增益 {ref_gain_db:g} dB 处理")
        return 1.0
    return 10 ** ((ref_gain_db - g) / 20)


def _to_gain(d, g, warns, what):
    """把 d 换到增益 g 的幅值倍数；g = None（参考增益也不知道）时不换。"""
    return 1.0 if g is None else _gain(d, g, warns, what)


def _gate_slice(n, fs, t0, gate):
    """时间门 gate = (t_a, t_b)（s，相对触发）→ 样点切片：留第 k 个样点当且仅当 t_a ≤ t0 + k/fs ≤ t_b（闭区间，两端的样点都算门内），
    只给浮点舍入留 1e-9 的相对余量（t0 + 27/fs 算出来可能比门端多 1 ulp）。C# GateStats、所有门内削波 / 门内统计同一约定。"""
    a, b = (gate[0] - t0) * fs, (gate[1] - t0) * fs
    k0 = max(0, int(np.ceil(a - 1e-9 * max(1.0, abs(a)))))
    k1 = min(n, int(np.floor(b + 1e-9 * max(1.0, abs(b)))) + 1)
    return slice(k0, max(k0, k1))


def _peak_abs(x):
    """|x| 的最大值；int16 原始帧上 abs(−32768) 会溢出，所以比 max 和 −min。"""
    return max(float(np.max(x)), -float(np.min(x))) if np.size(x) else 0.0


def _clipped(fmc, ta, tb, warns, what):
    """ta–tb（s，闭区间、再与帧上挂的门取交）里有没有到满刻度 98 % 的采样；load_pastudio 记了 full_scale 才查（只查参与标定的回波段，激励串扰削波不算）。"""
    fsc = fmc.meta.get("full_scale") if isinstance(fmc, FMCData) else None
    n = fmc.rf.shape[-1]
    s = _gate_slice(n, fmc.fs, fmc.t0, (ta, tb))
    g = fmc.meta.get("gate") if isinstance(fmc, FMCData) else None
    if g is not None:
        sg = _gate_slice(n, fmc.fs, fmc.t0, g)
        s = slice(max(s.start, sg.start), max(max(s.start, sg.start), min(s.stop, sg.stop)))
    if fsc and _peak_abs(fmc.rf[..., s]) >= 0.98 * fsc:
        warns.append(f"{what}达到满刻度的 98 %（削波），幅值比和频谱不可信")


def _covers(fmc, span, what):
    """采集窗 [t0, t0 + (n_t − 1)/fs] 要盖住成像要用的时段 span = (t_a, t_b)，否则报错：窗外的样点按 0 成像，背景、噪底都偏低，不能照算。"""
    end = fmc.t0 + (fmc.rf.shape[-1] - 1) / fmc.fs
    if span[0] < fmc.t0 - 1e-12 or span[1] > end + 1e-12:
        raise ValueError(f"{what}：成像要用 {span[0] * 1e6:.2f}–{span[1] * 1e6:.2f} µs 的样点，采集窗只有 {fmc.t0 * 1e6:.2f}–{end * 1e6:.2f} µs"
                         "（窗外按 0 成像，背景、噪底都会偏低）：按最远阵元收发的走时加长采集窗重采，或把框缩进窗里")


def _gated(rf, fs, t0, gate):
    """时间门 gate = (t_a, t_b)（s，相对触发，闭区间见 _gate_slice）之外的样点置 0；gate = None 原样返回。实测和模型用同一个门（观测算子的一部分）。
    门可以多一项 (N_tx, N_rx) 的布尔 keep：False 的收发对整条置 0（侧壁波进了门的对，undtcal._sidewall_keep）。"""
    if gate is None:
        return rf
    s = _gate_slice(rf.shape[-1], fs, t0, gate)
    out = np.zeros(rf.shape, np.result_type(rf, 0.0))
    out[..., s] = rf[..., s]
    if len(gate) > 2:
        out *= gate[2][..., None]
    return out


def _rf(d):
    """一帧 → float64 RF，帧上挂的门（meta["gate"]，undtcal._prep 挂的，不复制原始帧）外置 0。原始帧是 int16（.npy 是内存映射），
    只在用到的这一帧上转浮点：64 阵元 × 4095 点一帧 float64 是 134 MB，32 帧一起转就是 4.3 GB。"""
    x = np.array(d.rf, float)                  # 总是复制：下面就地置零
    g = d.meta.get("gate") if isinstance(d, FMCData) else None
    if g is not None:
        s = _gate_slice(x.shape[-1], d.fs, d.t0, g)
        x[..., :s.start] = 0.0
        x[..., s.stop:] = 0.0
        if len(g) > 2:                         # 门带的收发对 keep（同 _gated）
            x *= g[2][..., None]
    return x


def _span(tau, fs, pad=8e-6):
    """覆盖 tau 各收发组合走时的时间窗 (t0, n_t)，同 calib._window，但按实际采样率 fs。"""
    t0 = 2 * tau.min() - pad
    return t0, int(np.ceil((2 * tau.max() + pad - t0) * fs / 64)) * 64


def _with_att(part, mode, a_db, n):
    return replace(part, **{"att_l" if mode == "L" else "att_t": float(a_db), "att_n": float(n)})


def _frames(x):
    """FMCData，或同一位置原地连采的一组 FMCData → 列表。"""
    return [x] if isinstance(x, FMCData) else list(x)


def _dc(x):
    """就地去直流并返回 x：x 必须是自己的副本（_mean_rf 的和、_stack 交给 fn 的逐帧副本），省一帧 float64。"""
    x -= x.mean(-1, keepdims=True)
    return x


def _same(frames, what):
    d0 = frames[0]
    if any(d.fs != d0.fs or d.t0 != d0.t0 or d.rf.shape != d0.rf.shape for d in frames[1:]):
        raise ValueError(f"{what}：重复帧的采样率、时间窗或形状不一致")
    return d0


def _stack(frames, g, warns, what, fn=None):
    """同一位置的重复帧 → 换到增益 g 的 fn(rf) 叠成 (M, …)、fs、t0；各帧的采样率、时间窗、形状必须相同。
    逐帧转浮点、逐帧过 fn（裁门、成像）再叠：只叠 fn 的结果，不叠整帧（fn = None 才是整帧 (M, N, N, n_t)，只给小数据用）。"""
    d0 = _same(frames, what)
    out = []
    for d in frames:
        x = _rf(d)
        x *= _to_gain(d, g, warns, what)
        out.append(x if fn is None else fn(x))
    return np.stack(out), d0.fs, d0.t0


def _mean_rf(frames, g, warns, what):
    """重复帧换到增益 g（None = 不换）后的逐样点平均 (N, N, n_t)：一帧一帧累加，内存里只有一份和、一份当前帧。"""
    _same(frames, what)
    s = None
    for d in frames:
        x = _rf(d)
        x *= _to_gain(d, g, warns, what)
        if s is None:
            s = x
        else:
            s += x
    s /= len(frames)
    return s


def _mean_frame(x, warns, g=None):
    """重复帧的线性平均帧（RF 逐样点平均 = 复数图平均，不对包络平均），换到增益 g（默认第一帧的增益）。
    结果总是新的 float64 帧、门（meta["gate"]）已经加上：原始帧可能是 int16 内存映射。"""
    fr = _frames(x)
    g = fr[0].meta.get("gain_db") if g is None else g
    meta = {k: v for k, v in fr[0].meta.items() if k != "gate"}
    return replace(fr[0], rf=_mean_rf(fr, g, warns, "重复帧"), meta=dict(meta, gain_db=g, frames=len(fr)))


def _complex_tfm(rf, fs, t0, tau, fc):
    """imaging.tfm 取包络前的复数像素 Σ_ij v_ij。各帧用同一个 fc 做相位校正插值：算子逐位相同，帧间差分才是线性的。"""
    a = sfft.ifft(im._hilbert_spec(rf), axis=-1, workers=-1, overwrite_x=True)   # 谱是临时的：就地逆变换，少一份两帧大的 complex
    n = rf.shape[0]
    return im._das(a, fs, tau, tau, [(i, j) for i in range(n) for j in range(n)], t0, fc)[0]


# ---------------------------------------------------------------- ① 噪底：对空辅助诊断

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
    """探头对空气采集（无工件）的 FMCData → ElectronicNoise。v3 里它只作辅助：坏道 MAD 筛查、发射恢复拖尾、固定串扰和噪声谱诊断；
    正式检测工况的随机噪底用 estimate_random_noise（原地重复帧差分）。

    1) t_quiet=None 时自动找安静窗：每 seg 一段，段能量 E = 跨通道中位数(段内均方)（逐道先减中位数去零漂；
       中位数不受坏道、串扰道影响），噪底 E_min = 能量最低的 25 % 段的中位数，E ≤ (1 + tol)·E_min 的最长连续段（同长取靠后的）
       就是安静窗。tol = max(0.1, 4 × 段能量估计的相对起伏 1.25·sqrt(2/L)/sqrt(M))：前段的激励串扰、楔块–空气混响能量高，自然落在窗外。
    2) 安静窗内逐道去均值（ADC 零漂）、求 rms；exclude_diagonal 时不用 tx = rx 的道（发射恢复拖尾；单道数据不排除）；
       rms 偏离中位数超过 mad_k·1.4826·MAD 的算坏道 / 强串扰道。
    3) 有效通道功率平均 → 参考增益；Welch 功率谱；给了 probe 时按 |S(f)|² 加权折成带内等效白噪声 rms。"""
    from scipy.signal import welch                 # 用到才导入：scipy.signal 连带 scipy.stats，导入要 0.3 s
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


# ---------------------------------------------------------------- ① 噪底：原地重复帧差分（主方法）

@dataclass
class RandomNoise:
    """estimate_random_noise 的结果。功率都是图像域、按 regions 分（最后一维 R；批量输入时前面还有批量维）。"""
    frames: int
    n_pix: np.ndarray                 # (R,) 各区域像素数
    p_rand_img_single: np.ndarray     # 式 (5)：单帧图像随机噪声功率
    p_frames: np.ndarray              # 逐帧功率平均 (1/M) Σ_m ⟨|Z_m|²⟩
    p_mean_image: np.ndarray          # 复数平均图功率 ⟨|Z̄|²⟩
    p_stable: np.ndarray              # 式 (6)：稳定背景净功率 |g + d|²（晶粒 + 固定伪像），未截断（可为负）
    lag_power: dict                   # {Δm: ½⟨|Z_{m+Δm} − Z_m|²⟩}：帧间独立时都 ≈ p_rand_img_single
    independent: bool                 # Δm = 2、4 的差分功率没有比 Δm = 1 大出 lag_tol
    mean_image: np.ndarray = None     # Z̄（复数）
    ref_diff_fraction: float = None   # 强参考回波处：单帧差分功率 / 回波功率
    ref_excess: float = None          # 强参考回波处差分功率 / 区域噪底：≫ 1 是触发抖动或探头微滑
    noise_rms_rf_equiv: float = None  # 式 (7)：同一算子、同一区域下的等效白噪声 RF 输入
    diff_rf: np.ndarray = None        # 原始差分 RF (M, N, N, n_t)：换算子 h 时单帧噪底 = mean_m ⟨|h(diff_rf[m])|²⟩
    warnings: list = field(default_factory=list)


def estimate_random_noise(frames, image_fn=None, regions=None, ref=None, lags=(1, 2, 4), p_white=None, keep_diff=False,
                          lag_tol=0.25, n_white=8):
    """同一位置、同一耦合、同一增益原地连采的 M ≥ 2 帧 → 图像随机噪底与稳定背景功率（v3 第 4 节）。

    frames：FMCData 或 RF 数组 (N, N, n_t) 的列表，image_fn(rf) → 取包络前的复数像素 (P,)（同一个线性算子：TFM 要固定 fc，
            见 _complex_tfm）；image_fn=None 时 frames 已经是复数像素 (..., M, P)，前面的维度当批量（统计检验用）。
    regions：像素下标（数组或切片）的列表，各区域分开给功率；默认全部像素一个区域。
      P_rand⁽¹⁾ = Σ_m ⟨|Z_m − Z̄|²⟩ / (M − 1)                                   （式 (5)，M = 2 即 ½⟨|Z_1 − Z_2|²⟩）
      P_stable  = (1/M) Σ_m ⟨|Z_m|²⟩ − P_rand⁽¹⁾ = ⟨|Z̄|²⟩ − P_rand⁽¹⁾/M            （式 (6)，代数恒等式，tests 核对到机器精度）
    后一种写法说明了为什么不能拿单帧噪底去扣平均图（平均图里只剩 1/M 份噪声）。严禁对包络或 dB 图相减。
    帧间独立性：Δm ∈ lags 的差分功率 ½⟨|Z_{m+Δm} − Z_m|²⟩ 帧间独立时与 Δm 无关；硬件滑动平均（相邻帧共享噪声）或漂移时随 Δm 变大，
      超过 Δm = 1 的 (1 + lag_tol) 倍就 independent = False 并警告（不得直接套 1/M）。
    ref：强参考回波的像素下标：差分功率超过区域噪底 2 倍（ref_excess）时警告——加性噪声各处一样，触发抖动、探头微滑让强回波逐帧转相位。
    式 (7)：noise_rms_rf_equiv = sqrt(P_rand⁽¹⁾ / P_white⁽¹⁾)，P_white⁽¹⁾ 是单位白噪声 RF 经同一算子的图像功率：p_white 直接给
      （TFM 用 tfm_noise_power 的解析值），None 时用 n_white 组白噪声过 image_fn 估。它只对这个算子、这个区域成立——
      keep_diff=True 时另给原始差分 RF diff_rf = (r_m − r̄)·sqrt(M/(M−1))：换孔径、滤波器、视图时把它送进新算子 h，
      mean_m ⟨|h(diff_rf[m])|²⟩ 就是新算子的单帧噪底（与式 (5) 逐位等价）。"""
    warns = []
    if image_fn is None:
        Z, rfs = np.asarray(frames), None
    else:
        if len({f.meta.get("gain_db") for f in frames if isinstance(f, FMCData)}) > 1:
            raise ValueError("原地重复帧要同一增益（各帧 gain_db 不同）")
        rfs = np.stack([np.asarray(f.rf if isinstance(f, FMCData) else f, float) for f in frames])
        Z = np.stack([np.asarray(image_fn(r)) for r in rfs])
    M = Z.shape[-2]
    if M < 2:
        raise ValueError("原地重复帧差分至少要 2 帧")
    regions = [slice(None)] if regions is None else list(regions)
    idx = np.arange(Z.shape[-1])
    n_pix = np.array([idx[r].size for r in regions])

    def avg(x):
        return np.stack([x[..., r].mean(-1) for r in regions], -1)

    def pool(x):                                        # 像素加权、批量平均成一个数
        x = np.asarray(x, float)
        return float((x * n_pix).sum() / (n_pix.sum() * (x.size // len(n_pix))))

    zbar = Z.mean(-2)
    d2 = np.abs(Z - zbar[..., None, :]) ** 2
    p_rand = avg(d2.sum(-2)) / (M - 1)
    p_frames = avg((np.abs(Z) ** 2).mean(-2))
    p_mean = avg(np.abs(zbar) ** 2)
    lag = {k: avg(0.5 * (np.abs(Z[..., k:, :] - Z[..., :-k, :]) ** 2).mean(-2)) for k in sorted({1, *lags}) if k < M}
    short = [k for k in lags if k >= M]
    if short:
        warns.append(f"只有 {M} 帧：帧间隔 {short} 的独立性检验做不了")
    ratio = {k: pool(v) / max(pool(lag[1]), 1e-300) for k, v in lag.items() if k > 1}
    independent = all(r <= 1 + lag_tol for r in ratio.values())
    if not independent:
        warns.append("帧间差分功率随间隔变大（" + "、".join(f"Δm = {k}: ×{r:.2f}" for k, r in ratio.items())
                     + "）：硬件滑动平均、漂移或相关噪声，不能直接按 1/M 缩放，先查采集设置")
    frac = exc = None
    if ref is not None:
        pr = float(d2[..., ref].sum(-2).mean() / (M - 1))
        frac = pr / max(float((np.abs(Z[..., ref]) ** 2).mean()), 1e-300)
        exc = pr / max(pool(p_rand), 1e-300)
        if exc > 2:
            warns.append(f"强参考回波处帧间差分功率是噪底的 {exc:.1f} 倍（占回波功率 {10 * np.log10(max(frac, 1e-30)):.1f} dB）："
                         "触发抖动或探头微滑")
    if p_white is None and rfs is not None:
        rng = np.random.default_rng(0)
        p_white = np.mean([avg(np.abs(np.asarray(image_fn(rng.standard_normal(rfs.shape[1:])))) ** 2)
                           for _ in range(n_white)], 0)
    eq = None
    if p_white is not None:
        eq = float(np.sqrt(pool(p_rand) / pool(np.broadcast_to(np.asarray(p_white, float), p_rand.shape))))
    diff = (rfs - rfs.mean(0)) * np.sqrt(M / (M - 1)) if keep_diff and rfs is not None else None
    return RandomNoise(M, n_pix, p_rand, p_frames, p_mean, p_frames - p_rand, lag, independent, zbar, frac, exc, eq, diff, warns)


# ---------------------------------------------------------------- ② 衰减：公共部分

@dataclass
class AttenuationFit:
    """衰减拟合结果。α 都是 f_ref 处、dB/mm；part 是 part0 换上拟合衰减后的 Material，可直接喂正演（Material 的 att_n 两种波型共用）。
    status：identified（可入材料库）/ apparent_only（表观值，只能回放这块试块）/ not_identified（门宽敏感等，不可信）；
    n_status：identified / not_identified（估不出：n_estimate = None，正演用 n_used = 先验 2.0，n_source = fixed_prior）/ fixed_prior。"""
    alpha_db_per_mm: float
    att_n: float
    sigma_alpha: float
    sigma_n: float                    # 固定 n 时为 0
    r2: float
    mode: str
    f_ref: float
    part: object
    f: np.ndarray = None              # 频带内频点（谱比法、联合反演）
    alpha_f: np.ndarray = None        # 逐频点 α̂(f)，dB/mm
    alpha_fit: np.ndarray = None      # 幂律拟合曲线，dB/mm
    resid: np.ndarray = None          # 底面回波法：逐频点残差 dB/mm；缺陷法：逐缺陷残差 dB；联合反演：逐缺陷相对残差能量
    C: float = None                   # 缺陷法：参考增益下 实测 − 模型 的常数，dB
    warnings: list = field(default_factory=list)
    status: str = "identified"
    method: str = None                # stepped_first_echo / known_interface / single_plate_multi_echo / spectral_ratio / amplitude_approx / joint
    n_status: str = None
    n_estimate: float = None
    n_used: float = None
    n_source: str = None
    gate: dict = None                 # 门宽敏感性检验：窄门、宽门的 α0、是否敏感
    surface: dict = None              # 联合反演：目标曲面 J(α, n)、n 的剖面、χ² 尺度
    probe: object = None              # 联合反演：最优 H_f 折成的 CalibratedProbe（第 6 节直接复用）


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


def _spectral_result(f, a, w, part0, mode, fix_n, warns, n_prior=2.0, n_range=(0.5, 4.0)):
    """α̂(f) → 幂律。fix_n=None 时先自由拟合 n：n 落在搜索边界、相对带宽 < 0.35、或 n ± 1.96σ_n 出了 n_range（数据在物理范围内分不清 n），
    就判 n 辨识不了（低衰减时频带内的损耗变化比噪声和耦合起伏还小），按先验 n_prior 重拟 α0。"""
    A, n, sa, sn, r2, fit, bound = _powerlaw(f, a, w, part0.f_ref, fix_n, n_range)
    n_status, n_est, src = "fixed_prior", None, "fixed_prior"
    if fix_n is None:
        rel_bw = (f[-1] - f[0]) / (0.5 * (f[-1] + f[0]))
        if bound or rel_bw < 0.35 or n - 1.96 * sn <= n_range[0] or n + 1.96 * sn >= n_range[1]:
            warns.append(f"频带 {f[0] / 1e6:.2f}–{f[-1] / 1e6:.2f} MHz（相对带宽 {rel_bw:.2f}）、n = {n:.2f} ± {sn:.2f}"
                         + ("、落在搜索边界" if bound else "") + f"：n 辨识不了，按先验 n = {n_prior:g} 拟合 α0")
            A, n, sa, sn, r2, fit, _ = _powerlaw(f, a, w, part0.f_ref, n_prior)
            n_status = "not_identified"
        else:
            n_status, n_est, src = "identified", n, "fit"
    k = NP_M_TO_DB_MM
    return AttenuationFit(A * k, n, sa * k, sn, r2, mode, part0.f_ref, _with_att(part0, mode, A * k, n),
                          f, a * k, fit * k, (a - fit) * k, warnings=warns, n_status=n_status, n_estimate=n_est, n_used=n,
                          n_source=src)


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


# ---------------------------------------------------------------- ②A 平底试块底面回波（v3 第 5.2 节三种口径）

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


def backwall_fmc(probe, wedge, part, T, mode="L", fs=25e6, n_t=2048, t0=0.0, orders=(1, 2), top_load=None, interface=None):
    """平板第 n 次（n ∈ orders）同型底面回波的 FMC (N, N, n_t)，时间轴、FFT 约定同 simulate_fmc。

    平行界面间的同型多次反射可以展开：第 n 次回波 = 厚 nT 的板的一次底面回波（forward._backwall：阵元线源、楔块透射 /
    Miller-Pursey、扩散、2.5D 都按展开声路）× 多出的 n − 1 次底面反射 R_free(θ) 和 n − 1 次上表面反射 R_top(θ)，各次同一入射角 θ。
    上表面压着楔块（top_load 默认 = wedge；接触式默认自由面，探头面、耦合层可另给 Material）：R_top 是 r_loaded。
    钢 / Rexolite 正入射 R_top = −0.90：当成自由面（−1）的话，2T = 50 mm 上的 0.9 dB 全算进衰减。
    interface = (f_hz, |R_top·R_bot|)：独立表征的界面往返反射幅值（v3 第 5.2 节 B1b），给了就用它的 n − 1 次方代替理论值
    （各收发对同一个值，频率线性插值；相位不影响功率谱比）。
    波型转换的多次回波（LT、TL …）到达时刻不同，不在这里，标定时靠时间窗避开。
    shortcut: R 用阵元中心声线的入射角，n_seg > 1 时子线源之间的角度差忽略（近正入射时 R 随角度几乎不变）；
    实测的界面系数按正入射用在所有收发对上，大孔径离轴对要按角度表征时再升级。"""
    if wedge is None and mode != "L":
        raise ValueError("接触式底面回波只支持纵波（forward._backwall 用的是 Miller-Pursey P 波指向性）")
    f_all = np.fft.rfftfreq(n_t, 1 / fs)
    band = _band(probe, f_all)
    f = f_all[band]
    top = wedge if top_load is None else top_load
    X = 0
    for n in orders:
        if interface is None:
            sa = _bounce(probe, wedge, part, n * T, mode)[2]
            R = (r_free(sa, part, mode) * r_loaded(sa, part, top, mode)) ** (n - 1)
        else:
            R = (np.interp(f, *interface) ** (n - 1))[:, None, None]
        X = X + _backwall(probe, wedge, part, n * T, f, mode, combos=[mode * 2]) * R
    X = X * probe.spectrum(f)[:, None, None] * np.exp(-2j * np.pi * f * t0)[:, None, None]
    spec = np.zeros((len(f_all), probe.n_el, probe.n_el), complex)
    spec[band] = np.conj(X)  # e^{-iωt} → numpy FFT 的 e^{+iωt}，同 simulate_fmc
    return sfft.irfft(spec, n=n_t, axis=0, workers=-1).transpose(1, 2, 0)


def fit_attenuation_backwall(fmc, probe, wedge, part0, T, mode="L", orders=(1, 2), windows=None, fix_n=2.0,
                             band=None, band_db=-20.0, noise_rms=None, top_load=None, interface=None, ref_gain_db=0.0,
                             absolute=False):
    """平底试块底面回波 → mode 波衰减 α(f) = α0 (f/f_ref)^n（f_ref = part0.f_ref，part0 的这一波型衰减不用）。
    v3 第 5.2 节拆成三种口径，结果的 method / status：
      T 是一组厚度、fmc 是对应的一组采集：阶梯试块各取第一次底面回波，比值里没有探头压着的上表面那次内部反射
        → stepped_first_echo，identified（可入材料库）；各台阶分开耦合，台阶数 > 2 时耦合起伏由各次采集频带均值对声程的直线残差估，
        合进 σ_α（频带内的残差看不出不随频率变的耦合差）；
      单一厚度 + interface = (f_hz, |R_top·R_bot|)（独立表征的接触界面往返反射）→ known_interface，identified；
      单一厚度多次回波、界面未知（默认）→ single_plate_multi_echo，apparent_only：上表面按 r_loaded 的理论值，真实接触面（耦合层、
        探头面）没表征，T = 20 mm 时 1 dB 的界面误差就是 0.025 dB/mm，只能当表观衰减回放这块试块，不入材料库。
      absolute=True（probe 是标过的 CalibratedProbe，s_cal 在 ref_gain_db 下）：单一厚度的第一次底面回波、按绝对幅值解
        → calibrated_single_echo：z(f) = ½ ln(P^exp / P^sim(α = 0)) = −α(f)·L̄(f)，没有可消去的 c(f)，系统函数和这次耦合的误差直接进 α
        （1 dB 的耦合差在 2T = 800 mm 上是 0.00125 dB/mm）；用于「系统已冻结、换一批材料」：重耦合几次、各解一次再平均（undtcal.fit）。
    每个 fmc 可以是同一位置的重复帧（线性平均后用）。

    第 m 个回波窗内（矩形、闭区间，实测和模型取同一组样点，再补零到各窗里最长的那个长度）：实测 E_m,ij(f)，α = 0 的同几何正演 B_m,ij(f)
    （backwall_fmc，同一窗裁剪），收发对功率和
    P_m = Σ_ij |·|²。模型 E = G·S(f)·B·e^{−α(f) L_m,ij}，L 为该收发对在工件里的声程（离轴对的声程差不是常数 2T，逐对按实际声程）：
      z_m(f) = ½ ln(P_m^exp / P_m^sim) = c(f) − α(f) L̄_m(f)，L̄_m = Σ|B_m|² L_m / Σ|B_m|²
    （e^{−2αL} 的功率加权平均取一阶：16 阵元、T = 25 mm 时各对声程散布约 ±1 %，二阶项 < 1e-4 Np）。
    c(f) 吸收增益与真实系统函数，逐频点对各个回波加权回归（权 P_m^exp，白噪声下 ∝ 信噪比）消掉，得 α̂(f)；两个回波时就是
      α̂(f) = [z_1 − z_2] / (L̄_2 − L̄_1) ≈ ln|(B1^exp/B1^sim) / (B2^exp/B2^sim)| / 2T（近正入射）。
    然后在频带内对 α̂(f) 加权拟合幂律：fix_n 给定时一步线性；None 时 n ∈ [0.5, 4] 剖面寻优，辨识不了时按先验 2.0（n_status）。
    windows：[(t_a, t_b)]；None = 按阵元中心声线走时 ± 3/(bw·f0)（不超过到同一份数据里下一次回波间隔的一半）。
    band：(f_lo, f_hi)；None = 各个回波实测、模型功率都在各自峰值 band_db 以内的频点。
    noise_rms（这份数据的增益下、单帧；阶梯时可给一组）：给了就从 P_m^exp 扣掉噪声功率 N_tx·N_rx·n_w·σ²。
    阶梯的各次采集按各自 gain_db 换到 ref_gain_db 再比。"""
    warns = []
    stepped = np.ndim(T) > 0
    if stepped:
        if len(fmc) != len(T) or len(T) < 2:
            raise ValueError("阶梯试块要 ≥ 2 个台阶，fmc 与 T 一一对应")
        echoes = [(_frames(d), float(t), 1) for d, t in zip(fmc, T)]
        method, status = "stepped_first_echo", "identified"
    else:
        echoes = [(_frames(fmc), float(T), n) for n in (orders[:1] if absolute else orders)]
        method, status = ("calibrated_single_echo", "identified") if absolute else \
            ("known_interface", "identified") if interface is not None else ("single_plate_multi_echo", "apparent_only")
        if len(echoes) < 2 and not absolute:
            raise ValueError("单板只有一次底面回波：没有第二个声程可比，要么给多次回波 / 阶梯，要么用标定过的整链谱按绝对幅值解（absolute=True）")
    nz = list(noise_rms) if np.ndim(noise_rms) else [noise_rms] * len(echoes)
    data = [_mean_frame(fr, warns) for fr, _, _ in echoes] if stepped else [_mean_frame(echoes[0][0], warns)] * len(echoes)
    fs = data[0].fs
    if any(d.fs != fs for d in data):
        raise ValueError("各次底面回波采集的采样率不同")
    part_0 = _with_att(part0, mode, 0.0, part0.att_n)
    path = [_bounce(probe, wedge, part0, n * t, mode) for _, t, n in echoes]
    if windows is None:
        nxt = [_bounce(probe, wedge, part0, (n + 1) * t, mode)[0] for _, t, n in echoes]
        pad = min([3 / (probe.bw * probe.f0)] + [0.5 * (q.min() - p[0].max()) for p, q in zip(path, nxt)])
        windows = [(p[0].min() - pad, p[0].max() + pad) for p in path]
    cuts = []
    for (_, t, n), d, w in zip(echoes, data, windows):
        a, b = w[0], w[1]                      # 窗可以多一项收发对 keep（同 _gated：侧壁波进了门的对，实测已置 0，模型、噪声扣除也不算）
        c = _gate_slice(d.rf.shape[-1], fs, d.t0, (a, b))
        if (a - d.t0) * fs < -1e-6 or (b - d.t0) * fs > d.rf.shape[-1] - 1 + 1e-6 or c.stop - c.start < 2:
            raise ValueError(f"T = {t * 1e3:g} mm 第 {n} 次底面回波窗 {a * 1e6:.2f}–{b * 1e6:.2f} µs 超出采集时间窗")
        cuts.append(c)
    # 每个回波按它自己的窗（闭区间，同 _gate_slice）在实测和模型上取同一组样点，再都补零到同一 FFT 长度：各窗长短不同时，
    # 按最长的窗统一截会让短门那一路的模型多出门外的拖尾（实测在门外已置 0），两边就不是同一个观测算子
    n_w = max(c.stop - c.start for c in cuts)
    P_e, P_s, Lb = [], [], []
    for (fr, t, n), d, (_, L, _), w, c, s in zip(echoes, data, path, windows, cuts, nz):
        m_ = c.stop - c.start
        _clipped(fr[0], w[0], w[1], warns, f"T = {t * 1e3:g} mm 第 {n} 次底面回波")
        E = np.fft.rfft(np.asarray(d.rf, float)[..., c], n=n_w)
        # 模型只算这一次回波、只算窗前后各一个窗长（至少 4 个脉宽）：回波整个在算的这段里，不会绕回；频点少几倍
        pad = max(m_, int(np.ceil(4 * fs / (probe.bw * probe.f0))))
        m = backwall_fmc(probe, wedge, part_0, t, mode, fs, sfft.next_fast_len(m_ + 2 * pad), d.t0 + (c.start - pad) / fs, (n,),
                         top_load, interface)
        B = np.abs(np.fft.rfft(m[..., pad:pad + m_], n=n_w)) ** 2
        pairs = d.rf.shape[0] * d.rf.shape[1]
        if len(w) > 2:
            B *= w[2][..., None]
            pairs = int(w[2].sum())
        g2 = _gain(d, ref_gain_db, warns, f"T = {t * 1e3:g} mm 的采集") ** 2 if stepped or absolute else 1.0
        noise = 0 if s is None else pairs * m_ * s ** 2 / len(fr)   # 平均帧里噪声功率 1/M
        P_e.append(((np.abs(E) ** 2).sum((0, 1)) - noise) * g2)
        P_s.append(B.sum((0, 1)))
        Lb.append((B * L[..., None]).sum((0, 1)) / np.maximum(P_s[-1], 1e-300))
    f = np.fft.rfftfreq(n_w, 1 / fs)
    P_e, P_s, Lb = np.array(P_e), np.array(P_s), np.array(Lb)
    sel = _select_band(f, P_e, P_s, band, band_db)
    z = 0.5 * np.log(P_e[:, sel] / P_s[:, sel])
    a, w = (-z[0] / Lb[0, sel], P_e[0, sel] * Lb[0, sel] ** 2) if absolute else _alpha_f(z, Lb[:, sel], P_e[:, sel])
    out = _spectral_result(f[sel], a, w, part0, mode, fix_n, warns)
    out.status, out.method = status, method
    if stepped:
        zb, lm = z.mean(1), Lb[:, sel].mean(1)
        if len(zb) > 2:
            res = zb - np.polyval(np.polyfit(lm, zb, 1), lm)
            s_c = np.sqrt((res ** 2).sum() / (len(zb) - 2) / ((lm - lm.mean()) ** 2).sum())     # 频带平均 α 的耦合标准误，Np/m
            out.sigma_alpha = float(np.hypot(out.sigma_alpha, s_c / np.mean((f[sel] / part0.f_ref) ** out.att_n) * NP_M_TO_DB_MM))
        else:
            warns.append("每个台阶只有一次安装：交错重放的耦合起伏估计不了，σ_α 只含频带内起伏（v3 第 3.1 节：浅、深各重放 3–5 次）")
    return out


# ---------------------------------------------------------------- ②B 多深度已知缺陷（v3 第 5.1 节）

@dataclass
class FlawShot:
    """一次已知缺陷的采集。fmc 和 peak_db 二选一（peak_db：已读好的峰值 dB，在 gain_db 增益下）。
    fmc 可以是同一位置原地连采的一组帧：谱比法、幅值法用线性平均帧，联合反演用帧间差分定权重。
    gain_db=None 取 fmc.meta["gain_db"]；probe=None 取 fmc.probe，再没有就用公共探头（探头摆放不同的，在这里给各自的 WedgeArray）。
    T 给了时模型加底面视图（框内有底面相关回波时才需要）。"""
    flaw: object
    fmc: object = None
    peak_db: float = None
    gain_db: float = None
    probe: object = None
    T: float = None
    box: float = None        # 读数框半宽（m）；None 用函数的 box 参数
    gate: tuple = None       # 时间门 (t_a, t_b)：调用方已把实测帧门外置 0，这里把同一个门加在模型上


def _peak(rf, fs, t0, probe, wedge, part, mode, pts, tau, tx=None):
    """框 pts 内 TFM 包络最大值，峰附近 ±0.6 mm、0.1 mm 网格上细读（block1340 的读法）→ (峰值, 细读网格的走时表)。
    tx：CTFM 发射计划（rf 是 (发射次数, n_el, n_t)）：发射腿按孔径中心的点源（probe.tx_sources，同引擎，engine/SPEC.md §13），接收腿照旧。"""
    src = (lambda q, t: t) if tx is None else (lambda q, t: im.tof(tx_sources(probe, tx), wedge, part, q, mode))
    p = pts[im.tfm(rf, fs, src(pts, tau), t0=t0, tau_rx=tau).argmax()]
    g = _grid(p[0] - 0.6e-3, p[0] + 0.6e-3, p[1] - 0.6e-3, p[1] + 0.6e-3, 0.1e-3)
    tn = im.tof(probe, wedge, part, g, mode)
    return float(im.tfm(rf, fs, src(g, tn), t0=t0, tau_rx=tn).max()), tn


def _gate(rf, fs, t0, t_ij, n_w):
    """各收发对以 t_ij (N, N) 为中心、长 n_w 的矩形窗 → (..., N, N, n_w)（rf 前面可以有重复帧维）。"""
    k = np.rint((t_ij - t0) * fs).astype(int) - n_w // 2
    if k.min() < 0 or k.max() + n_w > rf.shape[-1]:
        raise ValueError("缺陷回波的时间窗超出采集时间窗")
    return np.take_along_axis(rf, np.broadcast_to(k[..., None] + np.arange(n_w), rf.shape[:-1] + (n_w,)), -1)


def _flaw_paths(pr, wedge, part0, mode, c):
    """各阵元到缺陷中心的走时 τ (N,) 和工件内声程 r (N,)（mode 波直射，同 physics._line_sources 的声线）。"""
    el = pr.elements()
    tau = im.tof(pr, wedge, part0, c[None], mode)[:, 0]
    return tau, (np.hypot(*(c - el).T) if wedge is None else fermat(el, c[None], wedge.cl, part0.c(mode))["r2"])


def _attenuated(rf0, fs, part0, mode, a_db, n, L):
    """α = 0 的直射模型 rf0 → 衰减 a_db（f_ref 处 dB/mm）、指数 n 下的 rf，不重跑正演。
    单路径、每阵元一个子线源时衰减只进 e^{i k_c r}（散射、扩散、2.5D 都按实波数），所以每对的谱正好乘 e^{iΔk_c(f)·L_ij}，
    Δk_c = k_c − ω/c（含 KK 色散），L_ij = r_i + r_j；rfft 是 e^{+iωt} 约定，取共轭。tests 核对与重跑 simulate_fmc 一致到 1e-10。"""
    n_t = rf0.shape[-1]
    f = np.fft.rfftfreq(n_t, 1 / fs)
    part = _with_att(part0, mode, a_db, n)
    dk = part.wavenumber(f, mode) - 2 * np.pi * f / part.c(mode)
    return sfft.irfft(sfft.rfft(rf0, workers=-1) * np.conj(np.exp(1j * dk * L[..., None])), n=n_t, workers=-1)


def fit_attenuation_flaws(shots, probe, wedge, part0, mode="T", fix_n=2.0, alphas=None, ref_gain_db=0.0, box=4e-3,
                          step=0.2e-3, band_db=-20.0, gates=(0.6, 1.5), gate_tol=0.05, n_prior=2.0):
    """多深度已知缺陷（SDH、FBH …，任意试块；斜楔块横波或接触式纵波）→ mode 波衰减。blocks/block1340 测试 3 的泛化。

    主方法（v3 式 (8)，method = spectral_ratio，要每个缺陷都是原始 FMC）：各收发对在缺陷回波时刻 τ_i + τ_j 附近等长加窗，
      功率谱和 P_k(f) 与 α = 0 模型比，z_k(f) = ½ ln(P_k^exp / P_k^sim) = c(f) − α(f) L̄_k(f)（L = 收发两段工件声程），
      逐频点跨深度回归得 α̂(f)（深孔频谱重心下移就是 α̂(f) 随 f 上升）再拟合幂律；c(f) 吸收真实系统函数和增益，所以不受 S(f) 影响。
      fix_n=None 时 n 一起拟合，辨识不了就按先验 n_prior（n_status = not_identified，n_estimate = None）。
      门宽敏感性检验（强制）：门宽乘 gates 的窄、宽两组门在同一 n 下各解一次 α0，相差超过 max(2·sqrt(σ_窄² + σ_宽²), gate_tol·|α0|)
      就 status = not_identified——门截掉了拖尾或混进了模型外的回波；宽门超出采集窗做不了检验时同样不报 identified。
    近似兼容（method = amplitude_approx，只有手抄峰值表时）：读数为缺陷中心 ±box 框内 TFM（mode 直射视图）包络最大值再在峰附近细读，
      R_k = 20 lg 峰值 + (ref − G_k)（或 peak_db + ref − G_k），模型 M_k(α) = 同几何正演在 alphas（dB/mm）上的同一读数，
      最小二乘 R_k = M_k(α) + C（calib._fit），固定 n。它没消掉宽带 S(f) 的二阶耦合：probe 只是名义谱时
      16 阵元 2.25 MHz 横波、4 孔 10–55 mm，|S| 带 ±30 % 起伏时 +9 %、中心频率低 5 % 时 −7 %（谱比法两种情况都是 −1.7 %）。
    有 FMC 时幅值法也算，给 C、逐缺陷残差；与谱比法差得多时警告（多半是 S(f) 没标定）。
    幅值法的 M_k(α) 用 _attenuated 解析改衰减（直射、每阵元一个子线源时与重跑正演一致），不满足时重跑。
    shortcut: 模型只算直射视图（shot.T 给了才加底面视图）；框里有别的强反射体（底面、相邻孔）要缩小 box。"""
    shots = list(shots)
    if len(shots) < 3:
        raise ValueError(f"只有 {len(shots)} 个缺陷：拟合 α、C 并估 σ 至少要 3 个")
    # 4 点（单段三次）：深孔在 f² 衰减下频谱下移，M(α) 略弯；3 点抛物线在 α = 0.03 处差约 1 %
    alphas = np.linspace(0.0, 0.1, 4) if alphas is None else np.asarray(alphas, float)
    raw = all(s.fmc is not None for s in shots)
    if fix_n is None and not raw:
        raise ValueError("联合拟合 n 要每个缺陷的原始 FMCData；只有峰值表时请固定 fix_n")
    warns, R, models = [], [], []
    means = [None if s.fmc is None else _mean_frame(s.fmc, warns) for s in shots]
    for k, (s, fm) in enumerate(zip(shots, means)):
        pr = s.probe or (fm.probe if fm is not None and fm.probe is not None else probe)
        fs = fm.fs if fm is not None else 25e6
        c, b = np.asarray(s.flaw.center, float), s.box or box
        bx = _grid(c[0] - b, c[0] + b, c[1] - b, c[1] + b, step)
        tb = im.tof(pr, wedge, part0, bx, mode)
        half = 3 / (pr.bw * pr.f0) + 2 * getattr(s.flaw, "radius", getattr(s.flaw, "diameter", 0) / 2) / part0.c(mode)
        pad = max(4 / (pr.bw * pr.f0), max(gates) * half + 2 / fs)   # 至少 4 个脉宽，且盖住门宽敏感性检验的宽门（同 _flaw_spectra 的半门宽）
        t0, n_t = _span(tb, fs, pad)
        if fm is not None:                                 # 模型窗起点落在实测的采样网格上：门控两边取同一组绝对时刻
            t0 = fm.t0 + np.round((t0 - fm.t0) * fs) / fs
        rf0 = _gated(simulate_fmc(pr, wedge, _with_att(part0, mode, 0.0, part0.att_n), s.T, [s.flaw], mode, fs, n_t, t0=t0),
                     fs, t0, s.gate)
        tau, r = _flaw_paths(pr, wedge, part0, mode, c)
        models.append(dict(probe=pr, fs=fs, t0=t0, n_t=n_t, rf0=rf0, tn=_peak(rf0, fs, t0, pr, wedge, part0, mode, bx, tb)[1],
                           tau=tau, L=r[:, None] + r[None, :], exact=s.T is None and pr.n_seg == 1))
        if s.gain_db is not None:
            g = s.gain_db
        else:
            g = fm.meta.get("gain_db") if fm is not None else None
            if g is None:
                warns.append(f"缺陷 {k} 没有采集增益，按参考增益处理")
                g = ref_gain_db
        if fm is not None:
            _clipped(_frames(s.fmc)[0], 2 * tb.min() - pad, 2 * tb.max() + pad, warns, f"缺陷 {k} 的回波")
            R.append(20 * np.log10(_peak(fm.rf, fm.fs, fm.t0, pr, wedge, part0, mode, bx, tb)[0]) + ref_gain_db - g)
        else:
            R.append(float(s.peak_db) + ref_gain_db - g)
        models[-1]["scale"] = 10 ** ((ref_gain_db - g) / 20)
    spec = gate = None
    if raw:
        spec = _flaw_spectra(shots, means, models, part0, mode, band_db, fix_n, 1.0, n_prior)
        n = spec.att_n
        try:
            (an, sn_), (aw, sw) = [(sp.alpha_db_per_mm, sp.sigma_alpha) for sp in
                                   (_flaw_spectra(shots, means, models, part0, mode, band_db, n, g_) for g_ in gates)]
            gate = dict(narrow=an, wide=aw, scales=tuple(gates),
                        sensitive=bool(abs(aw - an) > max(2 * np.hypot(sn_, sw), gate_tol * abs(spec.alpha_db_per_mm))))
        except ValueError as e:
            gate = dict(scales=tuple(gates), sensitive=True, error=str(e))
            warns.append(f"门宽敏感性检验做不了（{e}），不报 identified")
    else:
        n = float(fix_n)
    M = np.empty((len(shots), len(alphas)))
    for k, (s, m) in enumerate(zip(shots, models)):
        for j, a in enumerate(alphas):
            if a == 0:
                rf = m["rf0"]
            elif m["exact"]:
                rf = _attenuated(m["rf0"], m["fs"], part0, mode, a, n, m["L"])
            else:
                rf = _gated(simulate_fmc(m["probe"], wedge, _with_att(part0, mode, a, n), s.T, [s.flaw], mode, m["fs"], m["n_t"],
                                         t0=m["t0"]), m["fs"], m["t0"], s.gate)
            M[k, j] = 20 * np.log10(im.tfm(rf, m["fs"], m["tn"], t0=m["t0"]).max())
    R = np.array(R)
    fit = _fit(np.arange(len(shots)), R, M, alphas)
    if spec is not None:
        alpha, sigma = spec.alpha_db_per_mm, spec.sigma_alpha
        from scipy.interpolate import CubicSpline
        res = R - CubicSpline(alphas, M, axis=1)(alpha)
        C, resid = float(res.mean()), res - res.mean()
        warns += spec.warnings
        if abs(fit["alpha"] - alpha) > max(3 * np.hypot(fit["sigma"], sigma), 0.05 * abs(alpha), 1e-3):
            warns.append(f"幅值法 α = {fit['alpha']:.4f}、谱比法 {alpha:.4f} dB/mm 对不上：多半是探头系统函数没标定"
                         "（幅值法对 S(f) 的频带加权敏感，谱比法不受影响），结果取谱比法")
        if gate["sensitive"] and "error" not in gate:
            warns.append(f"门宽敏感：窄门 α0 = {gate['narrow']:.4f}、宽门 {gate['wide']:.4f} dB/mm（主门 {alpha:.4f}）："
                         "门截掉了拖尾或混进了模型外的回波，不报 identified；确实要短门时把门写进正演观测算子")
        method, status = "spectral_ratio", ("not_identified" if gate["sensitive"] else "identified")
        n_status, n_est, n_src = spec.n_status, spec.n_estimate, spec.n_source
    else:
        alpha, sigma, C, resid = float(fit["alpha"]), float(fit["sigma"]), float(fit["C"]), fit["resid"]
        if fit["at_bound"]:
            warns.append(f"α 落在 alphas 边界（{alphas[0]:g}–{alphas[-1]:g} dB/mm），扩大 alphas 重算")
        method, status, n_status, n_est, n_src = "amplitude_approx", "identified", "fixed_prior", None, "fixed_prior"
    r2 = 1 - (resid ** 2).sum() / max(((R - R.mean()) ** 2).sum(), 1e-300)
    out = AttenuationFit(alpha, n, sigma, spec.sigma_n if spec else 0.0, float(r2), mode, part0.f_ref,
                         _with_att(part0, mode, alpha, n), resid=resid, C=C, warnings=warns, status=status, method=method,
                         n_status=n_status, n_estimate=n_est, n_used=n, n_source=n_src, gate=gate)
    if spec is not None:
        out.f, out.alpha_f, out.alpha_fit = spec.f, spec.alpha_f, spec.alpha_fit
    return out


def _flaw_spectra(shots, means, models, part0, mode, band_db, fix_n, gate=1.0, n_prior=2.0):
    """fit_attenuation_flaws 的谱比法：各缺陷收发对加窗功率谱 vs α = 0 模型 → α̂(f) → 幂律 (α0, n)。门宽 = gate × 默认门宽。"""
    fs = {m["fs"] for m in models}
    if len(fs) != 1:
        raise ValueError(f"各缺陷采样率不同（{sorted(fs)}），谱比法要同一采样率")
    fs = fs.pop()
    halves = [3 / (m["probe"].bw * m["probe"].f0) + 2 * getattr(s.flaw, "radius", getattr(s.flaw, "diameter", 0) / 2)
              / part0.c(mode) for s, m in zip(shots, models)]
    n_w = int(np.ceil(2 * gate * max(halves) * fs))
    P_e, P_s, Lb = [], [], []
    for s, fm, m in zip(shots, means, models):
        t_ij = m["tau"][:, None] + m["tau"][None, :]
        E = np.abs(np.fft.rfft(_gate(np.asarray(fm.rf, float), fs, fm.t0, t_ij, n_w))) ** 2
        fr = _frames(s.fmc)
        if len(fr) >= 2:      # 重复帧：平均帧里还剩 1/M 份噪声功率，由帧间差分估出来扣掉（低信噪比的深孔不再被噪声抬高、α 不偏低）
            Am = np.fft.rfft(_stack(fr, fm.meta.get("gain_db"), [], "重复帧", lambda x: _gate(x, fs, fm.t0, t_ij, n_w))[0])
            E = E - (np.abs(Am - Am.mean(0)) ** 2).sum(0) / (len(fr) - 1) / len(fr)
        E = E * m["scale"] ** 2
        B = np.abs(np.fft.rfft(_gate(m["rf0"], fs, m["t0"], t_ij, n_w))) ** 2
        P_e.append(E.sum((0, 1)))
        P_s.append(B.sum((0, 1)))
        Lb.append((B * m["L"][..., None]).sum((0, 1)) / np.maximum(P_s[-1], 1e-300))
    f = np.fft.rfftfreq(n_w, 1 / fs)
    P_e, P_s, Lb = np.array(P_e), np.array(P_s), np.array(Lb)
    sel = _select_band(f, P_e, P_s, None, band_db)
    a, w = _alpha_f(0.5 * np.log(P_e[:, sel] / P_s[:, sel]), Lb[:, sel], P_e[:, sel])
    return _spectral_result(f[sel], a, w, part0, mode, fix_n, [], n_prior)


# ---------------------------------------------------------------- ②C 低维联合反演（v3 式 (9)）

def _joint_items(shots, probe, wedge, part0, mode, ref_gain_db, warns, widest=1.5):
    """联合反演各缺陷的重复帧（换到参考增益）、α = 0 模型、走时、声程、默认半门宽；换门宽重做 _joint_data 时不用重跑正演。"""
    items = []
    for k, s in enumerate(shots):
        fr = _frames(s.fmc)
        if len(fr) < 2:
            raise ValueError(f"缺陷 {k}：联合反演的权重、正则来自原地重复帧差分，至少要 2 帧")
        rfs, fs, t0 = _stack(fr, ref_gain_db, warns, f"缺陷 {k}")
        pr = s.probe or fr[0].probe or probe
        c = np.asarray(s.flaw.center, float)
        b = s.box or 4e-3
        tb = im.tof(pr, wedge, part0, _grid(c[0] - b, c[0] + b, c[1] - b, c[1] + b, 1e-3), mode)
        half = 3 / (pr.bw * pr.f0) + 2 * getattr(s.flaw, "radius", getattr(s.flaw, "diameter", 0) / 2) / part0.c(mode)
        tm0, n_t = _span(tb, fs, max(6 / (pr.bw * pr.f0), widest * half + 2 / fs))
        # 模型窗起点对齐到实测采样网格：两边的门落在同一组绝对时刻上，否则差半个采样 = 5 MHz 时 0.6 rad 的逐对相位误差
        tm0 = t0 + np.round((tm0 - t0) * fs) / fs
        rf0 = _gated(simulate_fmc(pr, wedge, _with_att(part0, mode, 0.0, part0.att_n), s.T, [s.flaw], mode, fs, n_t, t0=tm0),
                     fs, tm0, s.gate)
        tau, r = _flaw_paths(pr, wedge, part0, mode, c)
        items.append((rfs, fs, t0, rf0, tm0, tau, r, half))
    if any(it[1] != items[0][1] for it in items):
        raise ValueError("各缺陷采样率不同，联合反演要同一采样率")
    return items


def _joint_data(items, gate, band_snr):
    """式 (9) 的数据：各缺陷收发对门控谱的帧平均 Ā (K, N, N, F)、α = 0 模型谱 B⁰、声程 L (K, N, N)、权 w (K, F) = M / σ²
    （σ² 是单帧在这个门、这个频点的噪声功率，由帧间差分估、按收发对平均——不挪用图像域 P_rand）、正则 λ_f、频带
    （每个缺陷的单通道信噪比都 ≥ band_snr、模型谱不在零点附近：共同高信噪比频带）。门宽 = gate × 默认门宽。"""
    fs = items[0][1]
    n_w = int(np.ceil(2 * gate * max(it[-1] for it in items) * fs))
    f = np.fft.rfftfreq(n_w, 1 / fs)
    A, B0, L, w, snr, bp = [], [], [], [], [], []
    for rfs, _, t0, rf0, tm0, tau, r, _ in items:
        t_ij = tau[:, None] + tau[None, :]
        Am = sfft.rfft(_gate(rfs, fs, t0, t_ij, n_w), workers=-1)                  # (M, N, N, F)
        a = Am.mean(0)
        s2 = np.maximum((np.abs(Am - a) ** 2).sum(0).mean((0, 1)) / (len(Am) - 1), 1e-300)
        b = sfft.rfft(_gate(rf0, fs, tm0, t_ij, n_w), workers=-1)
        A.append(a)
        B0.append(b)
        L.append(r[:, None] + r[None, :])
        w.append(len(Am) / s2)
        snr.append((np.abs(a) ** 2).mean((0, 1)) * len(Am) / s2)
        bp.append((np.abs(b) ** 2).mean((0, 1)))
    snr, bp = np.array(snr), np.array(bp)
    band = (f > 0) & np.all(snr >= band_snr, 0) & np.all(bp >= 1e-3 * bp.max(1, keepdims=True), 0)
    if band.sum() < 4:
        raise ValueError(f"共同高信噪比频带只有 {band.sum()} 个频点（门宽 {gate:g} 倍）：信噪比太低或门太短")
    A, B0, w = (np.array(x)[..., band] for x in (A, B0, w))
    W = w[:, None, None, :]
    saa = (W * np.abs(A) ** 2).sum((0, 1, 2))
    # Wiener：λ_f = 1/|Ĥ_f|² 的插值初值 Σw|B⁰|² / Σw|Ā|²，信噪比 ≫ 1 时相对 Σw|B|² 可忽略，低信噪比频点把 H 拉向 0
    return dict(f=f[band], A=A, B0=B0, L=np.array(L), w=w, lam=(W * np.abs(B0) ** 2).sum((0, 1, 2)) / saa, saa=saa)


def _joint_J(d, part0, a_db, n):
    """式 (9) 内层对 H 解析最小化后的 J(α, n)：H_f = Σw B*A / (Σw|B|² + λ_f)，J = Σ_f [Σw|A|² − |Σw B*A|² / (Σw|B|² + λ_f)]。
    B(θ) = B⁰·conj(e^{iα_ref·u_n(f)·L})，u_n = x·g_n(x) + i·x^n（x = f/f_ref，g_n 为 Material._kk 的 KK 色散项）。a_db 可为数组。"""
    x = d["f"] / part0.f_ref
    u = x * replace(part0, att_n=float(n))._kk(x) + 1j * x ** float(n)
    a = np.atleast_1d(np.asarray(a_db, float)) * 1e3 / DB_PER_NP
    B = d["B0"] * np.conj(np.exp(1j * a[:, None, None, None, None] * u * d["L"][..., None]))
    W = d["w"][:, None, None, :]
    sba = (W * np.conj(B) * d["A"]).sum((1, 2, 3))
    sbb = (W * np.abs(B) ** 2).sum((1, 2, 3))
    return (d["saa"] - np.abs(sba) ** 2 / (sbb + d["lam"])).sum(-1), sba / (sbb + d["lam"]), B


def fit_attenuation_joint(shots, probe, wedge, part0, mode="T", alphas=None, ns=None, n_prior=2.0, ref_gain_db=0.0,
                          gates=(0.6, 1.5), gate_tol=0.05, band_snr=10.0, tol_db=1.0):
    """有限孔径 / 多路径 / 强频散、单路径因式分解不可靠时的低维联合反演（v3 式 (9)，method = joint）：
      J(θ) = min_H [Σ_{k,p,f} w_kpf |A_kp(f) − H_f B_kp(f; θ)|² + Σ_f λ_f |H_f|²]，θ = (α_ref, n)
    外层材料参数与内层跨深度公共系统谱 H_f 在同一个目标里（内层对 H 有闭式）。shots[k].fmc 是第 k 个缺陷原地连采的 M ≥ 2 帧：
    w_kpf = M/σ²_kf（σ² 来自这个门、这个频点的帧间差分），λ_f 的初值也由它定（见 _joint_data）——不挪用图像域 P_rand。
    J 是 −log 似然（复高斯噪声、E|e|² = σ²）：外层先在 alphas × ns 网格上画目标曲面 J(α, n)，再对每个 n 在网格谷点两侧 Brent 求
    min_α J 得 n 的剖面，从剖面最低的网格点起做二维 Newton（3 × 3 差分模板给梯度和 Hessian；J 在最优点附近近乎二次，两三步收敛）。
    χ² 尺度 s² = max(1, J_min/自由度)（模型外的耦合起伏把残差撑大时自动放宽）；95 % 剖面门限 ΔJ = 1.92·s²。
    n 的剖面在 ns 两端都高出门限、门限内只有一个极小、最优点 Hessian 正定时 n 才算辨识出；否则 n_status = not_identified，
    按先验 n_prior 在 J(α, n_prior) 上解 α。σ_α、σ_n 来自最优点的 Hessian（cov = s²·H⁻¹）。
    门宽敏感性（同 fit_attenuation_flaws）：窄、宽门在同一 n 下各解一次 α（正演只跑一次，换门只重新门控）。
    结果的 probe 是最优 H_f 折成的 CalibratedProbe（S_cal = S_probe·conj(H)，同 calibrate_system_spectrum 的约定），第 6 节可直接复用；
    逐收发对残差（复增益 dB）按发射、接收阵元查系统趋势。
    shortcut: B(θ) 用门控后的 α = 0 模型谱解析乘衰减因子（单路径、每阵元一个子线源时与重跑正演只差门截断）：门必须包住整个回波，
    多路径（shot.T 给了）时这一近似不成立，要改成对每个 θ 重跑正演再门控。"""
    warns = []
    shots = list(shots)
    if len(shots) < 3:
        raise ValueError(f"只有 {len(shots)} 个缺陷：联合反演 (α, n, H) 至少要 3 个深度")
    alphas = np.linspace(-0.01, 0.1, 12) if alphas is None else np.asarray(alphas, float)
    ns = np.arange(0.5, 4.01, 0.5) if ns is None else np.asarray(ns, float)
    items = _joint_items(shots, probe, wedge, part0, mode, ref_gain_db, warns, max(gates))
    d = _joint_data(items, 1.0, band_snr)
    ha, hn, one = 2e-3, 0.05, np.array([-1.0, 0.0, 1.0])   # 有限差分步长：α（dB/mm）、n

    def jf(dd, a, n):                                       # J(α, n)，α 可为数组
        return _joint_J(dd, part0, a, n)[0]

    def best_a(dd, n, row=None):                            # min_α J(α, n)：α 网格谷点两侧的括号里 Brent
        k = int(np.argmin(jf(dd, alphas, n) if row is None else row))
        r = minimize_scalar(lambda a: jf(dd, a, n)[0], bounds=(alphas[max(k - 1, 0)], alphas[min(k + 1, len(alphas) - 1)]),
                            method="bounded", options=dict(xatol=2e-6))
        return float(r.x), float(r.fun)

    def curv_a(dd, a, n):                                   # ∂²J/∂α²（三点）
        f = jf(dd, a + ha * one, n)
        return (f[0] - 2 * f[1] + f[2]) / ha ** 2

    def local(a, n):                                        # J、梯度、Hessian（3 × 3 差分模板，f[j, i] = J(a + i·ha, n + j·hn)）
        f = np.array([jf(d, a + ha * one, n + j * hn) for j in one])
        fan = (f[2, 2] - f[0, 2] - f[2, 0] + f[0, 0]) / (4 * ha * hn)
        return (f[1, 1], np.array([(f[1, 2] - f[1, 0]) / (2 * ha), (f[2, 1] - f[0, 1]) / (2 * hn)]),
                np.array([[(f[1, 2] - 2 * f[1, 1] + f[1, 0]) / ha ** 2, fan], [fan, (f[2, 1] - 2 * f[1, 1] + f[0, 1]) / hn ** 2]]))

    surf = np.array([jf(d, alphas, n) for n in ns])         # (n, α) 目标曲面
    best = [best_a(d, n, row) for n, row in zip(ns, surf)]
    prof = np.array([b[1] for b in best])                   # n 的剖面 min_α J
    k = int(np.argmin(prof))
    x = np.array([best[k][0], ns[k]])
    for _ in range(5):
        _, g, hes = local(*x)
        if not np.all(np.linalg.eigvalsh(hes) > 0):
            break
        step = np.clip(-np.linalg.solve(hes, g), [-0.01, -0.25], [0.01, 0.25])
        x = np.clip(x + step, [alphas[0], ns[0]], [alphas[-1], ns[-1]])
        if abs(step[0]) < 1e-6 and abs(step[1]) < 1e-4:
            break
    j_min, _, hes = local(*x)
    a_hat, n_hat, j_min = float(x[0]), float(x[1]), min(float(j_min), float(prof.min()))
    dof = d["A"].size - d["f"].size - 2
    s2 = max(1.0, j_min / dof)
    d95 = 1.92 * s2
    mins = [i for i in range(1, len(ns) - 1) if prof[i] < prof[i - 1] and prof[i] < prof[i + 1] and prof[i] - j_min < d95]
    if len(mins) > 1:
        warns.append(f"J(n) 剖面在门限内有 {len(mins)} 个极小（n = {', '.join(f'{ns[i]:g}' for i in mins)}）：多极小，n 不可信")
    if (0 < k < len(ns) - 1 and prof[0] - j_min > d95 and prof[-1] - j_min > d95 and len(mins) <= 1
            and np.all(np.linalg.eigvalsh(hes) > 0)):
        cov = s2 * np.linalg.inv(hes)
        sa, sn = float(np.sqrt(cov[0, 0])), float(np.sqrt(cov[1, 1]))
        n_used, n_status, n_est, n_src = n_hat, "identified", n_hat, "fit"
    else:
        warns.append(f"J(n) 剖面在 n ∈ [{ns[0]:g}, {ns[-1]:g}] 内没高出 95 % 门限 ΔJ = {d95:.1f}（平坦或极小在边界）："
                     f"n 辨识不了，按先验 n = {n_prior:g} 拟合 α0")
        n_used, n_status, n_est, n_src = n_prior, "not_identified", None, "fixed_prior"
        a_hat, j_min = best_a(d, n_prior)
        caa = curv_a(d, a_hat, n_prior)
        sa, sn = (float(np.sqrt(s2 / caa)) if caa > 0 else np.nan), 0.0

    def gate_alpha(g_):                                     # 同一 n 下换门宽重解 α0 和它的标准差
        dg = _joint_data(items, g_, band_snr)
        a = best_a(dg, n_used)[0]
        c = curv_a(dg, a, n_used)
        return a, (float(np.sqrt(s2 / c)) if c > 0 else np.inf)

    try:
        (an, s_n), (aw, s_w) = gate_alpha(gates[0]), gate_alpha(gates[1])
        gate = dict(narrow=an, wide=aw, scales=tuple(gates),
                    sensitive=bool(abs(aw - an) > max(2 * np.hypot(s_n, s_w), gate_tol * abs(a_hat))))
    except ValueError as e:
        gate = dict(scales=tuple(gates), sensitive=True, error=str(e))
        warns.append(f"门宽敏感性检验做不了（{e}），不报 identified")
    if gate["sensitive"] and "error" not in gate:
        warns.append(f"门宽敏感：窄门 α0 = {gate['narrow']:.4f}、宽门 {gate['wide']:.4f} dB/mm（主门 {a_hat:.4f}），不报 identified")
    _, H, B = _joint_J(d, part0, a_hat, n_used)
    HB, W = H[0] * B[0], d["w"][:, None, None, :]
    e2 = (W * np.abs(d["A"] - HB) ** 2).sum((1, 2, 3))
    g = (W * np.conj(HB) * d["A"]).sum((0, 3)) / np.maximum((W * np.abs(HB) ** 2).sum((0, 3)), 1e-300)
    _pair_report(20 * np.log10(np.maximum(np.abs(g), 1e-300)), None, tol_db, warns, "联合反演分通道残差")
    cal = CalibratedProbe(**{q.name: getattr(probe, q.name) for q in fields(WedgeArray)}, f_cal=d["f"],
                          s_cal=probe.spectrum(d["f"]) * np.conj(H[0]))
    x = d["f"] / part0.f_ref
    return AttenuationFit(a_hat, n_used, sa, sn, float(1 - j_min / d["saa"].sum()), mode, part0.f_ref,
                          _with_att(part0, mode, a_hat, n_used), f=d["f"], alpha_fit=a_hat * x ** n_used,
                          resid=e2 / (W * np.abs(d["A"]) ** 2).sum((1, 2, 3)), warnings=warns,
                          status="not_identified" if gate["sensitive"] else "identified", method="joint", n_status=n_status,
                          n_estimate=n_est, n_used=n_used, n_source=n_src, gate=gate, probe=cal,
                          surface=dict(alphas_db=alphas, ns=ns, J=surf, profile=prof, J_min=j_min, dof=dof, scale=s2, delta95=d95))


# ---------------------------------------------------------------- 图像域电子噪声功率（解析，单元测试与快速理论校验用）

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
    """imaging.tfm（weight=None）图像各像素处电子噪声的期望功率 E|I|² (P,)，不用蒙特卡洛（即 v3 的 P_e = h^H C_n h，C_n 对角）。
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


# ---------------------------------------------------------------- ③ S(f) 的分通道残差诊断（v3 第 6 节）

def _trend(x, y):
    """y 对 x 的直线回归 → (跨 x 全程的变化量, 斜率的 t 值)。"""
    x, y = np.ravel(x).astype(float), np.ravel(y).astype(float)
    sx = ((x - x.mean()) ** 2).sum()
    if len(x) < 3 or sx == 0:
        return 0.0, 0.0
    b = ((x - x.mean()) * (y - y.mean())).sum() / sx
    se = np.sqrt(((y - y.mean() - b * (x - x.mean())) ** 2).sum() / (len(x) - 2) / sx)
    return float(b * np.ptp(x)), float(abs(b) / se) if se > 0 else (np.inf if b else 0.0)


def _pair_report(db, angle, tol_db, warns, what, keep=None):
    """逐收发对复增益的 dB (N, N) → 按发射阵元、接收阵元、入射角（angle：各阵元的角度 (N,)，一对取平均，分 5 档）的分项，
    对阵元序号、入射角做直线回归，跨全程变化 > tol_db 且 t > 3 时告警（系统趋势不静默吸收）。keep：只算这些收发对（一对都没有的阵元写 NaN）。"""
    i, j = np.meshgrid(np.arange(db.shape[0]), np.arange(db.shape[1]), indexing="ij")
    k = np.ones(db.shape, bool) if keep is None else np.asarray(keep, bool)
    z = np.where(k, db, 0.0)
    mean = lambda ax: np.divide(z.sum(ax), k.sum(ax), out=np.full(db.shape[1 - ax], np.nan), where=k.sum(ax) > 0)   # noqa: E731
    out = dict(pair_db=np.where(k, db, np.nan), tx_db=mean(1), rx_db=mean(0), trends={})
    axes = dict(tx=(i, "发射阵元"), rx=(j, "接收阵元"))
    if angle is not None:
        a = (angle[:, None] + angle[None, :]) / 2
        edges = np.linspace(a.min(), a.max(), 6)
        b = np.clip(np.digitize(a, edges) - 1, 0, 4)
        out["angle_deg"] = 0.5 * (edges[:-1] + edges[1:])
        out["angle_db"] = np.array([db[(b == q) & k].mean() if ((b == q) & k).any() else np.nan for q in range(5)])
        axes["angle"] = (a, "入射角")
    for name, (x, label) in axes.items():
        span, t = _trend(x[k], db[k])
        out["trends"][name] = dict(span_db=span, t=t)
        if abs(span) > tol_db and t > 3:
            warns.append(f"{what}：随{label}有系统趋势，跨全程 {span:+.2f} dB（t = {t:.0f}）；公共 S(f) 只是平均，"
                         "查阵元灵敏度、指向性或楔块参数")
    return out


def spectrum_diagnostics(fmc, probe, wedge, part, T, flaws, mode="T", views=None, tol_db=1.0, band_db=-20.0, ref_gain_db=None, keep=None):
    """S(f) 标定后的分通道残差（v3 第 6 节）：用标定后的 probe（CalibratedProbe）正演同几何，在实测频带（总功率在峰值 band_db 以内）里
    逐对比较实测 A 与模型 B：复增益 g_ij = Σ_f B*A / Σ_f |B|²（理想 0 dB）、残差能量比 Σ|A − B|²/Σ|A|²；按发射阵元、接收阵元、
    入射角（阵元到第一个缺陷中心的声线在工件里的折射角）汇总，有系统趋势时告警——S(f) 是所有收发对共用的一条曲线，
    阵元灵敏度、指向性、楔块参数的系统偏差会被它平均吸收掉。fmc 可为重复帧（线性平均）；ref_gain_db 给了先把实测换到这个增益。
    keep：(N, N) 布尔，False 的收发对不算（标 S(f) 时去掉的侧壁对），逐对的量写 NaN。"""
    warns = []
    d = _mean_frame(fmc, warns, ref_gain_db)
    rf, fs = np.asarray(d.rf, float), d.fs
    n_t = rf.shape[-1]
    A = np.fft.rfft(rf)
    B = np.fft.rfft(simulate_fmc(probe, wedge, part, T, flaws, mode, fs, n_t, t0=d.t0, views=views))
    P = (np.abs(A) ** 2).sum((0, 1))
    band = (P >= 10 ** (band_db / 10) * P.max()) & (np.fft.rfftfreq(n_t, 1 / fs) > 0)
    A, B = A[..., band], B[..., band]
    g = (np.conj(B) * A).sum(-1) / np.maximum((np.abs(B) ** 2).sum(-1), 1e-300)
    c, el = np.asarray(flaws[0].center, float), probe.elements()
    if wedge is None:
        ang = np.degrees(np.arctan2(c[0] - el[:, 0], c[1] - el[:, 1]))
    else:
        ang = np.degrees(np.arcsin(np.clip(fermat(el, c[None], wedge.cl, part.c(mode))["sin2"], -1, 1)))
    out = _pair_report(20 * np.log10(np.maximum(np.abs(g), 1e-300)), ang, tol_db, warns, "S(f) 残差", keep)
    pa = np.maximum((np.abs(A) ** 2).sum(-1), 1e-300)
    res = (np.abs(A - B) ** 2).sum(-1) / pa if keep is None else np.divide((np.abs(A - B) ** 2).sum(-1), pa, out=np.full(pa.shape, np.nan), where=keep)
    out.update(residual=res, warnings=warns)
    return out


# ---------------------------------------------------------------- ④ 等效晶粒散斑强度 η_eff（v3 第 7 节）

class _Reader:
    """同一组像素、同一成像算子读「参考缺陷峰值」与「各 ROI 的复数像素 / mean|I|²」：实测、模型、噪声功率三方共用。sscan=None 为 TFM。"""

    def __init__(self, probe, wedge, part, mode, rois, center, box, step, sscan):
        self.a, self.ss = (probe, wedge, part, mode), sscan
        cx, cz = center
        if sscan is None:
            self.bx = _grid(cx - box, cx + box, cz - box, cz + box, step)
            self.tb = im.tof(probe, wedge, part, self.bx, mode)
            self.tau = [im.tof(probe, wedge, part, _grid(*r, step), mode) for r in rois]
            self.n = [t.shape[1] for t in self.tau]
            self.t_range = 2 * min(t.min() for t in self.tau + [self.tb]), 2 * max(t.max() for t in self.tau + [self.tb])
            self.t_roi = 2 * min(t.min() for t in self.tau), 2 * max(t.max() for t in self.tau)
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
            self.t_range = self.t_roi = 2 * self.t_tx.min(), 2 * self.t_tx.max()
        self.slices = np.split(np.arange(sum(self.n)), np.cumsum(self.n)[:-1])

    def _sscan(self, rf, fs, t0, envelope=True):
        kw = self.kw
        return im.sscan(rf, fs, *self.a[:3], kw["angles"], kw["mode"], kw["depth"], kw["z_max"], kw["n_s"], t0=t0,
                        envelope=envelope)[2]

    def rois(self, rf, fs, t0):
        if self.ss is None:
            img = im.tfm(rf, fs, np.hstack(self.tau), t0=t0)
            return np.array([np.mean(b ** 2) for b in np.split(img, np.cumsum(self.n)[:-1])])
        img = self._sscan(rf, fs, t0)
        return np.array([np.mean(img[m] ** 2) for m in self.masks])

    def complex_rois(self, rf, fs, t0, fc):
        """各 ROI 取包络前的复数像素，按 ROI 顺序拼成一个向量（self.slices 是各 ROI 的下标）。
        shortcut: 扇扫的相位校正频率由 imaging.sscan 按每帧数据算，帧间算子差在 1e-3 量级；要逐位相同再给 sscan 加 fc 参数。"""
        if self.ss is None:
            return _complex_tfm(rf, fs, t0, np.hstack(self.tau), fc)
        img = self._sscan(rf, fs, t0, envelope=False)
        return np.concatenate([img[m] for m in self.masks])

    def peak(self, rf, fs, t0):
        if self.ss is None:
            return _peak(rf, fs, t0, *self.a, self.bx, self.tb)[0]
        return float(self._sscan(rf, fs, t0)[self.mbox].max())

    def noise(self, n_t, fs, t0, fc, noise):
        if self.ss is None:
            return np.array([tfm_noise_power(t, n_t, fs, t0, fc, noise).mean() for t in self.tau])
        p = sscan_noise_power(self.t_tx, self.a[0].n_el ** 2, n_t, fs, t0, fc, noise)
        return np.array([p[m].mean() for m in self.masks])


def background_status(q, alpha=0.05, sys_se=0.0, model_rel=0.0, single_se=None, clutter=False):
    """L 个互不重叠母材位置的稳定净功率 q_l（已除以模型平均功率，η = η0·q·(A_sim/A_exp)²）→ 状态、区间与近似单侧上界（v3 式 (12)）。
    最后一维是位置，前面可以是批量（统计检验用）。
      标准误：L ≥ 2 取位置间样本标准差 / √L（每个位置的 P_stable,l 已经是总功率减噪底，样本方差自然含两者的协方差项），自由度 L − 1；
             L = 1 用 single_se（同一大区域按散斑独立单元数估的模型值），正态分位。
      sys_se：解析噪声功率的系统误差（同一份噪声模型扣在所有位置上，不随 L 降低），与统计部分按 Welch–Satterthwaite 合成有效自由度。
      q̄ > t_{ν,1−α}·SE → identified，区间 q̄ ± t_{ν,0.975}·sqrt(SE² + (q̄·model_rel)²)（model_rel：模型平均功率的相对标准误）；
      否则 below_detection，近似单侧上界 max(0, q̄) + t_{ν,1−α}·SE（L = 3–5 时不宣称严格 95 % 覆盖）；clutter 为真 → clutter_contaminated。"""
    q = np.asarray(q, float)
    L = q.shape[-1]
    mean = q.mean(-1)
    if L >= 2:
        se_s, nu_s = q.std(-1, ddof=1) / np.sqrt(L), L - 1.0
    else:
        se_s, nu_s = np.asarray(single_se, float), np.inf
    se = np.sqrt(se_s ** 2 + sys_se ** 2)
    with np.errstate(divide="ignore", invalid="ignore"):
        dof = lambda s: np.where(np.isfinite(nu_s) & (se_s > 0), s ** 4 / (se_s ** 4 / nu_s), np.inf)   # noqa: E731
        nu = dof(se)
        t1 = stdtrit(np.minimum(nu, 1e6), 1 - alpha)
        se_tot = np.sqrt(se ** 2 + (mean * model_rel) ** 2)
        t2 = stdtrit(np.minimum(dof(se_tot), 1e6), 0.975)
    status = np.where(clutter, "clutter_contaminated", np.where(mean > t1 * se, "identified", "below_detection"))
    out = dict(status=status, mean=mean, se=se, nu=nu, t=t1, upper=np.maximum(mean, 0) + t1 * se,
               lo=np.maximum(mean - t2 * se_tot, 0), hi=mean + t2 * se_tot)
    return {k: (v.item() if np.ndim(v) == 0 else v) for k, v in out.items()}


def coherent_background(images, rel_sd):
    """各母材位置的平均复数图 Z̄_l（同一组相对探头的像素）两两互功率的均值 → (跟着探头走的固定伪像功率估计, 无伪像时它的标准差)。
    晶粒固定在工件里，平移探头后各位置互不相关，互功率期望为 0；楔块混响、固定串扰这类伪像跟着探头走，每个位置都一样，互功率就是它的功率。
    无伪像时 Re⟨Z̄_a Z̄_b*⟩ 的标准差 ≤ rel_sd·sqrt(P_a P_b / 2)（rel_sd：单组散斑实现 ROI 均方的相对起伏 ≈ 1/sqrt(独立单元数)；
    两个独立场乘积的相关长度更短，所以是上界），两两之间不相关。"""
    z = [np.asarray(v) for v in images]
    pairs = [(a, b) for a in range(len(z)) for b in range(a + 1, len(z))]
    p = [float(np.mean(np.abs(v) ** 2)) for v in z]
    x = float(np.mean([np.real(np.vdot(z[b], z[a])) / z[a].size for a, b in pairs]))
    return x, float(rel_sd * np.sqrt(np.mean([p[a] * p[b] / 2 for a, b in pairs]) / len(pairs)))


@dataclass
class GrainFit:
    """晶粒散斑强度拟合结果。eta 为 part.f_ref 处、mode 波的 η_eff（1/m，同 materials.SPECKLE）。
    status = identified：eta 是功率比点估计、eta_ci 为区间；below_detection：eta = eta_upper（近似单侧上界）、eta_ci = (0, 上界)，
    noise_dominated 同它（旧字段）；clutter_contaminated：eta、eta_ci、eta_upper 都是 None——固定伪像不报成晶粒或其上界。"""
    eta: float
    eta_ci: tuple
    noise_dominated: bool
    snr_grain_vs_elec_db: float       # 图像域 晶粒 / 随机噪声 功率比
    a_flaw_exp: float
    a_flaw_sim: float
    rois: list                        # 每个 ROI（各位置平均）：eta、p_bg、p_elec、p_flaw、p_stable、p_grain、p_sim、rel_sd、noise_dominated
    model: dict                       # 模型统计；同一组输入换数据（或换电子噪声）再拟合时传回 model=，跳过正演
    warnings: list = field(default_factory=list)
    status: str = "identified"
    eta_upper: float = None
    q: np.ndarray = None              # 各位置 P_stable / P̄_sim（未截断，可为负；诊断用）
    q_mean: float = None
    se: float = None
    dof: float = None
    positions: list = None            # 每个位置：帧数、各 ROI 的 p_tot / p_noise / p_stable（未截断）、噪底来源、帧间独立性
    coherent: dict = None             # 固定伪像检验：位置间互功率、标准差、占稳定背景的比例
    noise_rms_rf_equiv: float = None  # 式 (7)：重复帧位置的随机噪底折成的等效白噪声 RF 输入（参考增益）
    p_rand_img: np.ndarray = None     # 各 ROI 的单帧图像随机噪声功率（重复帧位置平均）


def fit_grain_noise(fmc, probe, wedge, part, T, ref_flaw, noise_roi, electronic_noise=None, mode="T", eta0=1.0,
                    seeds=(0, 1, 2, 3), step=0.2e-3, box=4e-3, sscan=None, per_cell=2, model=None, background=(),
                    alpha=0.05, noise_rel_err=0.1, clutter=False, clutter_frac=0.1, clutter_z=3.0, ref_background=True,
                    absolute_gain_db=None):
    """标准试块（已知参考缺陷 ref_flaw）+ 代表母材的 L 个互不重叠位置 → 等效晶粒散斑强度 η_eff（v3 第 7 节，功率比解析估计）。

    fmc = None（系统已冻结、换一批材料，母材上没有参考孔）：probe 必须是标过的 CalibratedProbe，各背景位置换到 absolute_gain_db
      （s_cal 的参考增益）后按绝对幅值比，A_exp ≡ A_sim；ref_flaw 只用来定模型窗（None 时在第一个 ROI 中心放一个 λ 半径的孔）。
    位置：fmc（参考缺陷所在位置；ref_background=True 时它的 ROI 也算一个背景位置，扣掉参考缺陷旁瓣）+ background 里的各个位置；
      每个位置是一帧或原地连采的一组帧（FMCData 的列表），各自按 gain_db 换到 absolute_gain_db（给了 fmc 也一样：calibrate_environment
      传参考增益 ref_gain_db，噪底 noise_rms_rf_equiv、p_rand_img 就是参考增益下的；不给时按参考位置第一帧的增益）。ROI 是同一组相对探头的框。
      ROI（参考位置再加缺陷框）成像要用的走时超出某个位置的采集窗就报错：窗外按 0 成像，背景、噪底都偏低，拟合不能照算。
    1) 同一成像算子（TFM；sscan=dict(angles=…, depth=…) 为扇扫）取包络前的复数像素。参考缺陷峰值 A_exp 读在参考位置的复数平均帧上。
    2) 每个位置的稳定背景净功率 P_stable,l（式 (6)）：
         重复帧（M ≥ 2）：estimate_random_noise，P_stable = (1/M)Σ⟨|Z_m|²⟩ − P_rand⁽¹⁾，噪底来自数据本身；
         单帧：P_stable = ⟨|Z|²⟩ − P_elec，P_elec 由 electronic_noise（ElectronicNoise 按实测谱、或白噪声 rms）经 tfm_noise_power
               解析推到图像域；这份解析噪底在单帧数据里辨识不了（增益换算、噪声模型），按相对系统误差 noise_rel_err 计入标准误；
         参考位置再扣参考缺陷旁瓣 (A_exp/A_sim)²·P_flaw。全程保留未截断的净功率（可为负），先平均功率再开方。
    3) 散斑功率 ∝ η：单位强度 η0 下 len(seeds) 组晶粒（materials.speckle_grains，每 λ² per_cell 个）走快速正演，ROI 均方 P̄_sim、
       模型参考缺陷峰值 A_sim；各位置 q_l = Σ_r n_r P_stable,l,r / Σ_r n_r P̄_sim,r（Ω = 各 ROI 并起来、像素等权），
         η̂_eff = η0 · q̄ · (A_sim / A_exp)²                                                   （式 (11)）
       分母 A_exp 和模型平均功率都带随机误差，所以叫功率比解析估计、不叫无偏估计。
    4) 状态（background_status，数据驱动，没有固定比例门限）：q̄ 与零统计可区分 → identified（区间）；否则 below_detection，
       给近似单侧上界（式 (12)）；clutter_contaminated：调用方按门控 / 对空排查认定（clutter=True），或各位置平均图的互功率
       （coherent_background）显著（> clutter_z 倍标准差）且超过稳定背景的 clutter_frac——这时不报晶粒点估计、也不报上界。
    增益在比值里消掉，系统函数消不掉：散斑按 (f/f_ref)^{3/2} 加权、参考孔回波另有频率规律，两者对 S(f) 的频带加权不同。
    |S| 带 ±30 % 起伏时用名义谱算，η 偏 +34 %（真谱 −5 %）——probe 要用 calibrate_system_spectrum 标过的。
    独立晶粒样本只来自平移出的不同位置，原地连采只降噪底误差：一帧 16 阵元 5 MHz 接触式探头正下方 16 × 8 mm 的 ROI 约 110 个独立
    散斑单元（均方起伏 9.5 %），偏到孔径外或更深单元变大、起伏到 20 % 以上，所以 η 要到 ±15 % 得采 3–5 个位置。
    模型只算直射视图、T 只用于检查：ROI 要离底面一个分辨单元以上、离参考缺陷 3–4 个分辨宽度以上。
    shortcut: 参考缺陷峰值里混着的散斑（缺陷比散斑高 30 dB 时约 ±3 % 幅值）不扣、不计入区间；若参考孔来自另一次安装，
    跨安装的重新耦合幅值不确定度要另加（这里默认同一次安装）；位置挪得比 ROI 还小时各位置相关，区间会偏窄。"""
    warns = []
    rois = [tuple(float(v) for v in r) for r in noise_roi]
    lam = part.c(mode) / probe.f0
    if T is not None and any(r[3] > T - 2 * lam for r in rois):
        warns.append("有 ROI 离底面不到 2λ：底面回波 / 底面相关视图会混进背景")
    if ref_flaw is None:
        ref_flaw = SDH((0.5 * (rois[0][0] + rois[0][1]), 0.5 * (rois[0][2] + rois[0][3])), lam)
    reader = _Reader(probe, wedge, part, mode, rois, ref_flaw.center, box, step, sscan)
    ref_background = ref_background and fmc is not None
    groups = [_frames(b) for b in background]
    if fmc is None:
        if absolute_gain_db is None or not groups:
            raise ValueError("没有参考孔帧时要给 absolute_gain_db（标定谱的参考增益）和至少一个背景位置")
        ref, g0, a_exp = None, absolute_gain_db, None
        fs = groups[0][0].fs
        nz = _noise_here(electronic_noise, replace(groups[0][0], meta=dict(gain_db=g0)), warns)
    else:
        ref = _frames(fmc)
        # 换算基准：给了 absolute_gain_db（参考增益）就一次换到它——旧版按参考孔这次采集的增益算，噪底却标成参考增益下的，
        # 同一份数据清单 ref_gain_db 0 → 20 dB 时 S_cal ×10、噪底不变，盲背景误差 +0.54 → −1.77 dB
        g0 = ref[0].meta.get("gain_db") if absolute_gain_db is None else absolute_gain_db
        nz = _noise_here(electronic_noise, replace(ref[0], meta=dict(gain_db=g0)), warns)   # 基准增益下；各位置先换到它，噪声就都按它算
        groups = ([ref] if ref_background else []) + groups
        if not groups:
            raise ValueError("没有母材背景位置")
        fs = ref[0].fs
        _covers(ref[0], reader.t_range, "参考位置（ROI + 参考缺陷框）")
        m_ref = _dc(_mean_rf(ref, g0, warns, "参考位置"))   # 各帧去直流后的平均 = 平均帧去直流（线性）
        _clipped(ref[0], *reader.t_range, warns, "参考缺陷 / ROI 段")
        a_exp = reader.peak(m_ref, fs, ref[0].t0)
    n = np.array(reader.n, float)
    pos = []
    for l, frames in enumerate(groups):
        _covers(frames[0], reader.t_roi, f"背景位置 {l}（记录 {frames[0].meta.get('record_id')}）")
        # 一个位置一个位置、一帧一帧地流过：内存里只有平均帧、当前帧和各帧的 ROI 复数像素，不叠整组原始帧
        mean = m_ref if ref_background and l == 0 else _dc(_mean_rf(frames, g0, warns, f"背景位置 {l}"))
        fs_l, t0_l, n_t, M = frames[0].fs, frames[0].t0, mean.shape[-1], len(frames)
        fc = im._fc(im._hilbert_spec(mean), fs_l)
        Z = _stack(frames, g0, [], f"背景位置 {l}", lambda x: reader.complex_rois(_dc(x), fs_l, t0_l, fc))[0]
        if M >= 2:
            p_w = reader.noise(n_t, fs_l, t0_l, fc, 1.0)        # 单位白噪声经同一算子的图像功率：式 (7) 的分母
            rn = estimate_random_noise(Z, regions=reader.slices, p_white=p_w)
            warns += [f"背景位置 {l}：{w}" for w in rn.warnings]
            pos.append(dict(frames=M, p_tot=rn.p_frames, p_noise=rn.p_rand_img_single, p_white=p_w,
                            p_stable=rn.p_stable, noise_source="repeat_frames", independent=rn.independent, image=rn.mean_image))
        else:
            z2 = np.abs(Z[0]) ** 2
            p_tot = np.array([z2[s].mean() for s in reader.slices])
            p_el = reader.noise(n_t, fs_l, t0_l, fc, nz) if nz is not None else np.zeros(len(rois))
            pos.append(dict(frames=1, p_tot=p_tot, p_noise=p_el, p_white=None, p_stable=p_tot - p_el,
                            noise_source="analytic" if nz is not None else "none", independent=None, image=Z[0]))
    key = cache_key((probe, wedge, part, mode, rois, ref_flaw, eta0, tuple(seeds), step, box, sscan, per_cell, fs))
    if model is None or model.get("key") != key:
        model = _grain_model(reader, probe, wedge, part, mode, rois, ref_flaw, eta0, seeds, per_cell, fs, T, lam)
        model["key"] = key
    ps, a_sim = model["p_sim"], model["a_sim"]
    a_exp = a_sim if a_exp is None else a_exp
    psim = ps.mean(0)
    if len(seeds) < 2:
        warns.append("只有 1 组种子，估不了散斑起伏，置信区间不可信")
        rel = np.full(len(rois), np.nan)
    else:
        rel = ps.std(0, ddof=1) / psim
    p_fl = (a_exp / a_sim) ** 2 * model["p_flaw"]
    if ref_background:
        pos[0]["p_stable"] = pos[0]["p_stable"] - p_fl
    norm = (n * psim).sum()
    q = np.array([(n * p["p_stable"]).sum() / norm for p in pos])
    e = np.array([(n * p["p_noise"]).sum() / norm if p["noise_source"] == "analytic" else 0.0 for p in pos])
    rel_c = float(np.sqrt(((n * psim * np.nan_to_num(rel)) ** 2).sum()) / norm)     # 单组实现 Ω 均方的相对起伏
    single = rel_c * (n * pos[0]["p_tot"]).sum() / norm if len(pos) == 1 else None
    coh = None
    if len(pos) >= 2:
        x, sd = coherent_background([p["image"] for p in pos], rel_c)
        p_st = float(np.mean(q)) * norm / n.sum()
        coh = dict(power=x, sd=sd, fraction=x / p_st if p_st > 0 else None)
        if x > clutter_z * sd and x > clutter_frac * max(p_st, 0.0):
            clutter = True
            warns.append(f"各背景位置的平均图互相相关（互功率 {x / sd:.1f} 倍标准差，约占稳定背景 {x / max(p_st, 1e-300):.0%}）："
                         "跟着探头走的固定伪像（楔块混响、固定串扰、耦合后的结构回波），标 clutter_contaminated，不报晶粒强度或上界")
    st = background_status(q, alpha, noise_rel_err * e.mean(), rel_c / np.sqrt(len(seeds)), single, clutter)
    status, scale = st["status"], eta0 * (a_sim / a_exp) ** 2
    L = len(pos)
    p_tot, p_noise = np.mean([p["p_tot"] for p in pos], 0), np.mean([p["p_noise"] for p in pos], 0)
    p_stab = np.mean([p["p_stable"] for p in pos], 0)
    per = [dict(eta=float(eta0 * max(p_stab[r], 0.0) / a_exp ** 2 * a_sim ** 2 / psim[r]), p_bg=float(p_tot[r]),
                p_elec=float(p_noise[r]), p_flaw=float(p_fl[r] / L if ref_background else 0.0), p_stable=float(p_stab[r]),
                p_grain=float(max(p_stab[r], 0.0)), p_sim=float(psim[r]), rel_sd=float(rel[r]),
                noise_dominated=status != "identified") for r in range(len(rois))]
    with np.errstate(divide="ignore", invalid="ignore"):
        snr = 10 * np.log10(sum((n * np.maximum(p["p_stable"], 0)).sum() for p in pos)
                            / sum((n * p["p_noise"]).sum() for p in pos)) if any(p["p_noise"].any() for p in pos) else np.inf
    rep = [p for p in pos if p["noise_source"] == "repeat_frames"]
    eq = float(np.sqrt(sum((n * p["p_noise"]).sum() for p in rep) / sum((n * p["p_white"]).sum() for p in rep))) if rep else None
    summary = [{k: v for k, v in p.items() if k != "image"} for p in pos]
    kw = dict(status=status, q=q, q_mean=st["mean"], se=st["se"], dof=st["nu"], positions=summary, coherent=coh,
              noise_rms_rf_equiv=eq, p_rand_img=np.mean([p["p_noise"] for p in rep], 0) if rep else None)
    if status == "clutter_contaminated":
        return GrainFit(None, None, False, snr, a_exp, a_sim, per, model, warns, eta_upper=None, **kw)
    if status == "below_detection":
        up = float(st["upper"] * scale)
        warns.append(f"稳定背景与零统计不可区分（q̄ = {st['mean']:.3g} ± {st['se']:.2g}，{L} 个位置）：晶粒噪声低于检出限，"
                     f"只给近似单侧上界 η_eff ≤ {up:.3g} 1/m")
        return GrainFit(up, (0.0, up), True, snr, a_exp, a_sim, per, model, warns, eta_upper=up, **kw)
    eta = float(st["mean"] * scale)
    if np.pi * eta > part.alpha(part.f_ref, mode):
        warns.append(f"散射衰减 πη = {np.pi * eta:.3g} Np/m 超过总衰减 {part.alpha(part.f_ref, mode):.3g} Np/m："
                     "背景里可能混进了确定性回波（旁瓣、几何回波、底面）")
    return GrainFit(eta, (float(st["lo"] * scale), float(st["hi"] * scale)), False, snr, a_exp, a_sim, per, model, warns, **kw)


def _grain_model(reader, probe, wedge, part, mode, rois, ref_flaw, eta0, seeds, per_cell, fs, T, lam):
    """fit_grain_noise 的模型：参考缺陷单独正演（峰值、旁瓣进 ROI 的功率），η0 晶粒各种子的 ROI 均方（功率平均，不对幅值平均）。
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


# ---------------------------------------------------------------- 系统体检：RF 噪底表、声速与零点、增益线性、延迟窗对时

def estimate_rf_noise(frames, gate=None):
    """同一位置、同一增益原地连采的 M ≥ 2 帧 → 这档增益下的单帧 RF 随机噪声 rms（ADC 计数，不换增益）。
    帧间差分把回波、晶粒、固定串扰全部消掉，整条记录都能用：σ² = Σ_m ⟨(r_m − r̄)²⟩ / (M − 1)；任何一帧削波（≥ 98 % 满刻度）的样点不算
    （削波处噪声被压掉）。输入端噪声随增益同比例变、ADC 量化噪声不变，所以按增益档分开存，用 noise_at 查表，不按一个值外推。
    gate = (t_a, t_b)：只用门里（闭区间，_gate_slice）的样点——门外的激励串扰、台阶面、别的回波不进噪底。
    两遍流式（先和、再离差平方和，求和顺序同整组叠起来算），内存里只有一份均值、一份离差和、当前一帧，原始帧保持 int16。"""
    fr = _frames(frames)
    if len(fr) < 2 or len({f.meta.get("gain_db") for f in fr}) > 1:
        raise ValueError("RF 噪底要同一增益下原地连采的 ≥ 2 帧")
    d0 = _same(fr, "RF 噪底")
    s = slice(None) if gate is None else _gate_slice(d0.rf.shape[-1], d0.fs, d0.t0, gate)
    fsc = fr[0].meta.get("full_scale")
    mean, ok = 0.0, True
    for f in fr:
        x = np.asarray(f.rf[..., s], float)
        mean = mean + x
        if fsc:
            ok = ok & (np.abs(x) < 0.98 * fsc)
    mean = mean / len(fr)
    ok = np.broadcast_to(ok, mean.shape)
    if not ok.any():
        raise ValueError(f"RF 噪底：门 {gate} 里没有可用样点（门不在采集窗里，或全部削波）")
    d2 = 0.0
    for f in fr:
        d2 = d2 + (np.asarray(f.rf[..., s], float) - mean) ** 2
    d2 = d2 / (len(fr) - 1)
    return dict(gain_db=fr[0].meta.get("gain_db"), rms=float(np.sqrt(d2[ok].mean())), frames=len(fr), n_samples=int(ok.sum()))


def noise_at(table, gain_db):
    """噪底表 [{gain_db, rms}] → gain_db 这档增益下的 RF 噪声 rms：表内按 dB 线性插值，表外按输入端噪声（1 dB/dB）从最近一档外推。"""
    t = sorted(table, key=lambda r: r["gain_db"])
    g, y = np.array([r["gain_db"] for r in t], float), 20 * np.log10([r["rms"] for r in t])
    k = 0 if gain_db < g[0] else -1
    v = np.interp(gain_db, g, y) if g[0] <= gain_db <= g[-1] else y[k] + (gain_db - g[k])
    return float(10 ** (v / 20))


def _lag(x, y):
    """y 相对 x 的延时（采样，亚采样）：各道互相关之和的峰，抛物线细化。x、y 形状相同，最后一维是时间。"""
    c = sfft.irfft(np.conj(sfft.rfft(x)) * sfft.rfft(y), n=x.shape[-1]).reshape(-1, x.shape[-1]).sum(0)
    m = int(np.argmax(c))
    a, b, d = c[m - 1], c[m], c[(m + 1) % len(c)]
    frac = 0.5 * (a - d) / (a - 2 * b + d) if a - 2 * b + d != 0 else 0.0
    return (m if m <= len(c) // 2 else m - len(c)) + float(frac)


def echo_delay(fmc, t_ij, half):
    """实测回波相对预测到时 t_ij (N, N)（s，名义声速下的各收发对到时）的剩余延时 τ̂（s）：各对的解析信号按预测到时对齐后相干叠加
    B(τ) = Σ_ij a_ij(t_ij + τ)，取 |B| 在 |τ| ≤ half 里的峰（1/8 采样网格 + 抛物线细化）。τ̂ 含系统零点和脉冲包络的群延时。
    返回 (τ̂, 峰是否落在搜索范围边上)：落在边上说明回波不在预测位置附近（门错了或声速差太多）。"""
    d = _mean_frame(fmc, [])
    a = sfft.ifft(im._hilbert_spec(np.asarray(d.rf, float) - np.asarray(d.rf, float).mean(-1, keepdims=True)), axis=-1)
    tau = np.arange(-half, half + 0.5 / (8 * d.fs), 1 / (8 * d.fs))
    k, B = np.arange(a.shape[-1]), 0
    for i, j in np.ndindex(t_ij.shape):
        x = (t_ij[i, j] + tau - d.t0) * d.fs
        B = B + np.interp(x, k, a[i, j].real, 0, 0) + 1j * np.interp(x, k, a[i, j].imag, 0, 0)
    e = np.abs(B)
    m = int(np.argmax(e))
    if m in (0, len(e) - 1):
        return float(tau[m]), True
    den = e[m - 1] - 2 * e[m] + e[m + 1]
    return float(tau[m] + (0.5 * (e[m - 1] - e[m + 1]) / den if den else 0.0) * (tau[1] - tau[0])), False


def fit_velocity(delays, paths, c0, t_zero=None, kinds=None, sigma_t0=0.0, u0=2e-8):
    """已知声程的反射体到时 → 声速 c 和系统零点 t0：τ̂_k = t0[kind_k] + L_k (1/c − 1/c0)，τ̂_k 是 echo_delay 的剩余延时，L_k 是名义几何下
    工件内的往返声程（收发对平均）。正入射就是 t = t0 + 2d/c。
    kinds：各点的反射体类别（如 "hole" / "plane"；None = 同一类）。零点含脉冲包络的群延时，它随反射体的频率加权变（小孔 ∝ f、镜面 ∝ √f，
      整链相位非线性时差几十 ns），所以每类各一个截距、共用一个斜率；混在一起回归会把这个差算进声速（6 点、20–60 mm 实测偏 0.18 %）。
      t_zero = None：回归。斜率只靠同一类内部的声程差定：类内声程的均方散布不到平均声程的 10 % 时 t0 和 c 分不开，报 not_identified、退回 c0；
      t_zero 给定（系统已冻结，换一批材料；数或 {类别: 零点}）：一个声程就够，1/c = 1/c0 + (τ̂ − t0)/L，零点的不确定度 sigma_t0 传进 σ_c。
    单点到时不确定度取残差和 u0（默认 20 ns，半个 25 MHz 采样）里大的那个。返回的 t_zero 是 {类别: 零点}。
    shortcut: 频变衰减让深处回波的包络峰略微后移（频谱下移），这里不修正；长声程、强衰减下 c 偏低 1e-4 量级。"""
    tau, L = np.asarray(delays, float), np.asarray(paths, float)
    kinds = ["echo"] * len(L) if kinds is None else list(kinds)
    names = sorted(set(kinds))
    K = np.array([[k == q for q in names] for k in kinds], float)          # (点, 类别) 指示矩阵
    bad = dict(c=c0, t_zero=None, sigma_c=None, sigma_t0=None, resid=None, n=len(L), status="not_identified")
    if t_zero is None:
        Lc = L - K @ ((K * L[:, None]).sum(0) / K.sum(0))                   # 类内去均值的声程：斜率只靠它
        if len(L) < len(names) + 1 or np.sqrt((Lc ** 2).mean()) < 0.1 * L.mean():
            return bad
        X = np.c_[K, L]
        b = np.linalg.lstsq(X, tau, rcond=None)[0]
        res = tau - X @ b
        u = max(u0, np.sqrt((res ** 2).sum() / (len(L) - X.shape[1]))) if len(L) > X.shape[1] else u0
        cov = u ** 2 * np.linalg.inv(X.T @ X)
        t0, sl, s_t0, s_sl = dict(zip(names, b[:-1].tolist())), b[-1], float(np.sqrt(np.diag(cov)[:-1].max())), np.sqrt(cov[-1, -1])
    else:
        t0 = dict(t_zero) if isinstance(t_zero, dict) else {q: float(t_zero) for q in names}
        if any(q not in t0 for q in names):
            return bad                                                       # 这类反射体的零点系统里没标过
        d = tau - np.array([t0[k] for k in kinds])
        sl = float((d * L).sum() / (L ** 2).sum())
        res = d - sl * L
        u = max(u0, np.sqrt((res ** 2).sum() / (len(L) - 1))) if len(L) > 1 else u0
        s_t0, s_sl = float(sigma_t0 or 0.0), np.hypot(u / np.sqrt((L ** 2).sum()), (sigma_t0 or 0.0) * L.sum() / (L ** 2).sum())
    c = 1 / (1 / c0 + sl)
    return dict(c=float(c), t_zero=t0, sigma_c=float(c * c * s_sl), sigma_t0=s_t0, resid=res, n=len(L), status="identified")


def _band_half(fs, f0, bw):
    """_bandpass 核的半宽（采样）：±3.5σ，σ = 2.355/(2π·bw·f0)。门里的滤波输出用到门两边各这么多个样点（2.25 MHz、70 %、50 MHz 是 42 个，0.83 µs）。"""
    return int(np.ceil(3.5 * 2.355 / (2 * np.pi * bw * f0) * fs))


def _bandpass(x, fs, f0, bw):
    """按探头频带零相位带通，同 TpacGrab 的 SumSpec.Band（grab/src/Core.cs）：高斯包络的余弦核（时域 σ = 2.355/(2π·bw·f0)，截在 ±3.5σ），
    频域是以 ±f0 为中心、半高全宽 bw·f0 的高斯，f0 处增益 1；窗两头按 0 补。"""
    st = 2.355 / (2 * np.pi * bw * f0)
    h = _band_half(fs, f0, bw)
    t = np.arange(-h, h + 1) / fs
    k = np.exp(-t ** 2 / (2 * st ** 2)) * np.cos(2 * np.pi * f0 * t)
    return np.convolve(x, k)[h:h + len(x)] / (k * np.cos(2 * np.pi * f0 * t)).sum()


def _ascan_sum(frames, t_ij, probe):
    """合成 A 扫，同 TpacGrab 的 ascan_sum（grab/src/Core.cs GateStats.AscanSum）：各收发对往前挪 round((t_ij − min t_ij)·fs) 个采样再全部相加，
    重复帧取平均，按探头频带带通。时间轴 = 最早那一对的到时（接触式平面 = 正下方来回），门按这条时间轴取（向导就在合成 A 扫上拖门）；
    所以帧上挂的门（meta["gate"]）这里不加。按挪的采样数分组直接读原始帧（int16 内存映射），不转整帧浮点。"""
    fr = _frames(frames)
    d0 = _same(fr, "合成 A 扫")
    n = d0.rf.shape[-1]
    sh = np.rint((np.asarray(t_ij) - np.min(t_ij)) * d0.fs).astype(int)
    y = np.zeros(n)
    for d in fr:
        for s in np.unique(sh[sh < n]):
            y[:n - s] += d.rf[sh == s][:, s:].sum(0, dtype=float)
    return _bandpass(y / len(fr), d0.fs, probe.f0, probe.bw)


def _clipped_in_sum(frames, t_ij, gate, lim, half=0):
    """合成 A 扫门内实际用到的原始样点有没有削波：每一对往前挪了 round((t_ij − min t_ij)·fs) 个采样（同 _ascan_sum），门里用的是它「门 + 挪的数」那一段，
    带通核两边再各多用 half 个（_band_half）；原始门内照旧查（门的约定，求解按原始门）。以前只查原始门：浅平面配宽孔径时外侧收发对晚到原始门外，
    削波了也没人查（GPT 审查 2026-11-30：64 阵元、25 mm，原始门内峰 0、门外 342 个样点 8191，照样报 5.976 dB 合格）；又漏了滤波核用到的门边样点
    （门 100–120 点、只有第 99 点削波，照样合格；F13 的沉孔底只比底面门早 0.2 µs）。"""
    fr = _frames(frames)
    n, fs, t0 = fr[0].rf.shape[-1], fr[0].fs, fr[0].t0
    g = _gate_slice(n, fs, t0, gate) if gate is not None else slice(0, n)
    sh = np.rint((np.asarray(t_ij) - np.min(t_ij)) * fs).astype(int)
    for d in fr:
        if g.stop > g.start and _peak_abs(d.rf[..., g]) >= lim:
            return True
        for s in np.unique(sh):
            a, b = max(0, min(n, g.start + s - half)), min(n, g.stop + s + half)
            if a < b and _peak_abs(d.rf[sh == s][:, a:b]) >= lim:
                return True
    return False


def check_gain_linearity(shots, t_ij, probe, gate=None, tol_db=0.5, max_lag=1.0):
    """同一回波、探头不动、几档增益（如三档各差 6 dB）→ 跨增益线性度。shots：[(帧或重复帧, 增益 dB)]，各档同一采集窗（单阵元全矩阵）。
    t_ij (N, N)：这个回波各收发对的名义预测到时，只用来对齐；probe：带通用它的 f0、bw。各档先做合成 A 扫（_ascan_sum，同向导看的那条），
    相邻两档：幅值比 = 合成 A 扫门内低档对高档的最小二乘增益 ⟨y_lo, y_hi⟩ / ⟨y_lo, y_lo⟩，应等于增益差，偏差 ≤ tol_db；
    群延时差 = 合成 A 扫互相关峰的偏移，≤ max_lag 个采样。合成 A 扫门内用到的原始样点或原始门内削波的档直接判不合格（_clipped_in_sum）。
    为什么不在原始各道上回归（旧版）：低档里的噪声把 ⟨x_lo, x_lo⟩ 撑大（回归稀释），比值偏低 20·log10(1 + 门内噪声能量 / 回波能量)，
    单道信噪比低时偏得多：合成数据 64 阵元 2.25 MHz、准 6 dB 一档、4 µs 门，单道峰值 / 噪声 30 / 10 / 3 倍时旧法偏 −0.16 / −1.3 / −9.0 dB，
    合成 A 扫上都在 ±0.03 dB 里（tests/test_calib_v2.py）。真机 2026-11-30（128 阵元，Φ160 × 420 底波单道只有噪声约 3 倍）旧法报 5.60 / 5.17 dB，
    向导按合成 A 扫是 5.8 / 5.9 dB；噪声随增益同比例变时稀释让两档偏得一样多，真机两档差 −0.40 / −0.83 dB 不一样，稀释可能不是全部原因（推测，没拿原始帧复核）。
    为什么用最小二乘不用峰值：用整个回波而不是一个样点，合成 A 扫上门内噪声能量只占回波的万分之几，稀释可以忽略；峰值在低信噪比时偏高（|回波 + 噪声| 的最大值）。"""
    shots = sorted(shots, key=lambda q: q[1])
    seg, clip = [], []
    for fr, _ in shots:
        d = _frames(fr)[0]
        seg.append(_gated(_ascan_sum(fr, t_ij, probe), d.fs, d.t0, gate))
        fsc = d.meta.get("full_scale")
        clip.append(bool(fsc and _clipped_in_sum(fr, t_ij, gate, 0.98 * fsc, _band_half(d.fs, probe.f0, probe.bw))))
    steps = []
    for k in range(len(shots) - 1):
        lo, hi, dg = seg[k], seg[k + 1], shots[k + 1][1] - shots[k][1]
        ratio = 20 * np.log10(abs((lo * hi).sum()) / (lo * lo).sum())
        lag = _lag(lo, hi)
        steps.append(dict(gain_db=[shots[k][1], shots[k + 1][1]], ratio_db=float(ratio), error_db=float(ratio - dg), lag_samples=lag,
                          clipped=clip[k] or clip[k + 1],
                          passed=bool(abs(ratio - dg) <= tol_db and abs(lag) <= max_lag and not (clip[k] or clip[k + 1]))))
    return dict(passed=bool(steps) and all(s["passed"] for s in steps), steps=steps, tolerance_db=tol_db, max_lag_samples=max_lag)


def check_window_timing(a, b, gate, max_lag=1.0):
    """延迟开窗对时：同一回波分别用两个采集窗起点（如 Start = 0 与 Start = 10 µs）采，换算成绝对时间后应落在同一位置。
    门 gate = (t_a, t_b) 里各取同样长的一段，互相关给出 b 相对 a 的偏移，再加上两段起点的绝对时间差 → 绝对时间偏差（采样），≤ max_lag 合格。
    声速、零点的回归全靠绝对时间，这一项不过，后面都不可信。"""
    a, b = _mean_frame(a, []), _mean_frame(b, [])
    if a.fs != b.fs:
        raise ValueError("对时校验的两次采集采样率不同")
    n = int(round((gate[1] - gate[0]) * a.fs))
    ka, kb = (int(round((gate[0] - d.t0) * a.fs)) for d in (a, b))
    if min(ka, kb) < 0 or ka + n > a.rf.shape[-1] or kb + n > b.rf.shape[-1]:
        raise ValueError("对时校验的门超出了某一次采集的时间窗")
    xa, xb = (np.asarray(d.rf, float)[..., k:k + n] for d, k in ((a, ka), (b, kb)))
    lag = _lag(xa - xa.mean(-1, keepdims=True), xb - xb.mean(-1, keepdims=True)) + ((b.t0 + kb / b.fs) - (a.t0 + ka / a.fs)) * a.fs
    return dict(passed=bool(abs(lag) <= max_lag), lag_samples=float(lag), t_first_sample_s=[a.t0, b.t0], max_lag_samples=max_lag)


# ---------------------------------------------------------------- 串联

@dataclass
class EnvironmentReport:
    noise: ElectronicNoise = None
    attenuation: list = field(default_factory=list)   # 各次 AttenuationFit
    probe: object = None                               # 标定后的 CalibratedProbe（s_cal 已换到参考增益）
    grain: GrainFit = None
    warnings: list = field(default_factory=list)
    spectrum: dict = None                              # S(f) 的分通道残差诊断（spectrum_diagnostics），含标定 fs、n_t


def calibrate_environment(probe, wedge, part0, mode="T", *, air=None, backwall=None, flaws=None, ref=None, grain=None,
                          fix_n=2.0, ref_gain_db=0.0, box=4e-3):
    """① 噪底 → ② 试块衰减 → ③ 参考反射体标定 S(f) → ④ 已知缺陷 + 母材位置标定 η_eff，得到能直接喂正演的
    (part, probe, noise_rms, speckle_eta, report)：
        simulate_fmc(probe, wedge, part, T, flaws, mode, …, noise_rms=noise_rms,
                     grains=materials.speckle_grains(part, x_range, z_range, speckle_eta, mode))
    就是参考增益 ref_gain_db 下的读数（probe.s_cal 和 noise_rms 都换到了参考增益）。每步都能省，省掉的沿用输入。
      air：对空 FMCData（坏道、噪声谱诊断；没有重复帧时也给 noise_rms）。
      backwall：fit_attenuation_backwall 的关键字 dict（至少 fmc、T；mode 默认 "L"；阶梯试块 T、fmc 给成一组；probe / wedge
                默认同公共探头——底面回波常用另一只直探头，在这里给）。单板多次回波的结果是 apparent_only，照样写进 part 用于回放，report 里警告。
      flaws：[FlawShot]（mode 波）。
      box：读数框半宽（m；FlawShot.box 可逐缺陷另给）。undtcal 按时间域自适应的 max(k·脉宽, 到时不确定度) 给，这里的默认值只是直接调用时的兜底。
      ref：(FMCData 或同一位置的重复帧, 缺陷[, 时间门])：按缺陷框走时自动裁出回波段做 calibrate_system_spectrum，再做分通道残差诊断；
           重复帧时 ε 由帧间差分的噪声功率定，否则 ε = 对空噪声功率 / 参考回波峰值频带功率（下限 1e-5；都没有时用默认值）。
           和 flaws 一起给时 ②③ 交替一次：只有峰值表时幅值法的 α 对系统函数敏感。
      grain：fit_grain_noise 的关键字 dict（fmc、ref_flaw、noise_roi，可带 T、sscan、seeds、background …）；各位置是重复帧时噪底用数据本身，
             单帧位置用 ① 的结果。
    noise_rms：有重复帧位置时取式 (7) 的等效白噪声输入 noise_rms_rf_equiv（v3 主方法），否则取对空的 noise_rms。
    speckle_eta：GrainFit.eta（below_detection 时是上界，clutter_contaminated 时是 None），状态看 report.grain.status。
    衰减两种都给时各自写进 att_l / att_t；Material 只有一个 att_n，取后拟合的 mode 波那次（两次的 n 不同时警告）。"""
    rep, part = EnvironmentReport(), part0
    if air is not None:
        rep.noise = fit_electronic_noise(air, ref_gain_db=ref_gain_db, probe=probe)
        rep.warnings += rep.noise.warnings
    if backwall is not None:
        kw = dict(dict(probe=probe, wedge=wedge, part0=part0, mode="L", ref_gain_db=ref_gain_db), **backwall)
        if rep.noise is not None and "noise_rms" not in kw:   # ① 喂给 ②：B2 弱，不扣噪声功率 α 偏低（30 mm 钢、B2 单道信噪比约 25 dB 时 −5 %）
            gs = [_frames(x)[0].meta.get("gain_db") for x in (kw["fmc"] if np.ndim(kw["T"]) else [kw["fmc"]])]
            if all(g is not None for g in gs):
                kw["noise_rms"] = [rep.noise.rms_at(g) for g in gs] if np.ndim(kw["T"]) else rep.noise.rms_at(gs[0])
        rep.attenuation.append(fit_attenuation_backwall(**kw))
        bw = rep.attenuation[0]
        part = _with_att(part, bw.mode, bw.alpha_db_per_mm, bw.att_n)
        if bw.status == "apparent_only":
            rep.warnings.append("平底单板多次回波：接触界面没有独立表征，衰减只是表观值（apparent_only），可用于这块试块回放，不入材料库")
    pc, fl, diag = probe, None, None
    for _ in range(2 if flaws and ref is not None else 1):
        if flaws:
            fl = fit_attenuation_flaws(flaws, pc, wedge, part, mode, fix_n, ref_gain_db=ref_gain_db, box=box)
            part = _with_att(part, mode, fl.alpha_db_per_mm, fl.att_n)
        if ref is not None:
            pc, diag = _calibrate_ref(ref, probe, wedge, part, mode, rep, ref_gain_db, box)
    if fl is not None:
        if rep.attenuation and abs(rep.attenuation[0].att_n - fl.att_n) > 1e-9:
            rep.warnings.append(f"底面回波法 n = {rep.attenuation[0].att_n:.2f} 与缺陷法 n = {fl.att_n:.2f} 不同，"
                                f"Material 只有一个 att_n，用 {fl.att_n:.2f}")
        rep.attenuation.append(fl)
    rep.warnings += [w for a in rep.attenuation for w in a.warnings]
    if ref is not None:
        rep.probe, rep.spectrum = pc, diag
        rep.warnings += diag["warnings"]
    if grain is not None:                                  # 晶粒、噪底都换到参考增益（absolute_gain_db），和 s_cal 同一个基准
        rep.grain = fit_grain_noise(**dict(dict(probe=pc, wedge=wedge, part=part, T=None, mode=mode, box=box,
                                                electronic_noise=rep.noise, absolute_gain_db=ref_gain_db), **grain))
        rep.warnings += rep.grain.warnings
    noise_rms = rep.grain.noise_rms_rf_equiv if rep.grain is not None and rep.grain.noise_rms_rf_equiv is not None else \
        (rep.noise.noise_rms if rep.noise else None)
    return (part, pc, noise_rms, rep.grain.eta if rep.grain else None, rep)


def _calibrate_ref(ref, probe, wedge, part, mode, rep, ref_gain_db, box=4e-3):
    """③：参考反射体回波段 → CalibratedProbe（s_cal 换到参考增益）和分通道残差诊断。"""
    x, flaw, gate = (tuple(ref) + (None,))[:3]
    fr = _frames(x)
    g = fr[0].meta.get("gain_db")
    d0 = _same(fr, "参考反射体")
    fs, t0 = d0.fs, d0.t0
    cx, cz = flaw.center
    tb = im.tof(probe, wedge, part, _grid(cx - box, cx + box, cz - box, cz + box, 1e-3), mode)
    pad = 5 / (probe.bw * probe.f0)
    ta, tb_ = 2 * tb.min() - pad, 2 * tb.max() + pad
    if gate is not None and (gate[0] > tb_ or gate[1] < ta):
        # 模型只在名义回波窗里有回波，门和它不相交时门里只有实测、没有模型，S(f) 解不出来（旧版切出空段，numpy 报 FFT 点数为 0）
        raise ValueError(f"参考反射体（记录 {d0.meta.get('record_id')}，中心 x = {cx * 1e3:.2f} mm、z = {cz * 1e3:.2f} mm）：门 "
                         f"{gate[0] * 1e6:.2f}–{gate[1] * 1e6:.2f} µs 和名义回波窗 {ta * 1e6:.2f}–{tb_ * 1e6:.2f} µs 不相交——整链延时太长"
                         "（首样本时刻没扣系统延时）或门开错了；改正首样本时刻 / 门再标")
    if gate is not None:
        ta, tb_ = max(gate[0], ta), min(gate[1], tb_)
    s = _gate_slice(d0.rf.shape[-1], fs, t0, (ta, tb_))   # 模型只算这一段：门（闭区间）就是这段的两端，实测和模型同一个
    k0, k1 = s.start, s.stop
    seg = _stack(fr, g, rep.warnings, "参考反射体", lambda x: x[..., s])[0]     # 逐帧只留门里这一段
    keep = gate[2] if gate is not None and len(gate) > 2 else None              # 去掉的收发对（侧壁波进了门）：实测、模型、诊断都不算它们
    if keep is not None:
        seg *= keep[..., None]
    crop = FMCData(seg.mean(0), fs, t0 + k0 / fs, meta=dict(gain_db=g))
    kw = {}
    A = (np.abs(np.fft.rfft(crop.rf)) ** 2).sum((0, 1))
    # Wiener：Ĥ = Σ B*A / (Σ|B|² + σ_N²/|H|²)，σ_N² = 平均帧每对每个频点的噪声功率（不乘对数：噪声和信号都随对数累加），
    # |H|²·max Σ|B|² ≈ max Σ|A|²。乘了对数 N² 的话，16 阵元时 ε 大 256 倍，频带两边被压掉，η 偏 −7 %（实测）
    if len(fr) >= 2:
        Am = np.fft.rfft(seg)
        kw["eps"] = max(1e-5, float(np.median((np.abs(Am - Am.mean(0)) ** 2).sum(0).mean((0, 1)))) / (len(fr) - 1) / len(fr) / A.max())
    elif rep.noise is not None and g is not None:
        kw["eps"] = max(1e-5, (k1 - k0) * rep.noise.rms_at(g) ** 2 / A.max())
    pc = calibrate_system_spectrum(crop, probe, wedge, part, None, [flaw], mode, keep=keep, **kw)
    if g is None:
        rep.warnings.append("参考反射体采集没有 gain_db，标定的 S(f) 按参考增益算")
        g = ref_gain_db
    # 插值延时：S_cal 自带实测相对模型的整体延时（系统零点 + 脉冲群延时）。回波段短（门窄）时频点稀，每格的线性相位到 1 rad 量级，
    # 直接插实虚部会塌幅（35 点的段、0.2 µs 延时实测自回放差 0.6 dB）；去掉这段线性相位再插（CalibratedProbe.interp_delay，SPEC §12.2）
    on = np.abs(pc.s_cal) > 1e-3 * np.abs(pc.s_cal).max()
    tau = float(np.polyfit(pc.f_cal[on], np.unwrap(np.angle(pc.s_cal[on])), 1, w=np.abs(pc.s_cal[on]))[0] / (2 * np.pi))
    pc = replace(pc, s_cal=pc.s_cal * 10 ** ((ref_gain_db - g) / 20), interp_delay=tau)   # e^{-iωt}：延时 τ ↔ 相位 +ωτ
    diag = spectrum_diagnostics(crop, pc, wedge, part, None, [flaw], mode, ref_gain_db=ref_gain_db, keep=keep)
    diag.update(fs=fs, n_t=k1 - k0)
    return pc, diag


if __name__ == "__main__":
    from .undtcal import main
    raise SystemExit(main())
