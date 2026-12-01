"""通用标定工具：实测参考回波 → 系统函数 S(f)；读数 = 模型(α) + 常数 的最小二乘、时间窗、网格。

具体试块与规程条款（1340 试块坐标表、读数方法、判据）在 undt/blocks/block1340.py；
旧代码 `from undt.calib import BLOCK1340, fit_attenuation, ...` 通过本模块的 __getattr__ 照常可用。
实验标定（对空电子噪声、底面回波 / 多深度缺陷衰减、晶粒 η、calibrate_environment）在 undt/expcal.py，同样经 __getattr__ 重导出。
单位 SI。
"""
from dataclasses import fields

import numpy as np

from .forward import simulate_fmc
from .materials import Material
from .probe import CalibratedProbe, WedgeArray

FS = 25e6


def calibrate_system_spectrum(fmc, probe, wedge, part, T, flaws, mode="T", views=None, eps=1e-4, keep=None):
    """用一个已知参考反射体（如标准深度的 SDH）的实测 FMCData 标定复数系统函数 S(f)，返回 CalibratedProbe。

    同几何、同时间窗用名义探头仿真 B，实测为 A，对全部收发对做最小二乘频域反卷积（Tikhonov 正则）：
      H(f) = Σ_ij conj(B_ij) A_ij / (Σ_ij |B_ij|² + eps · max_f Σ|B|²)
    numpy rfft 是 e^{+iωt} 约定、模型是 e^{−iωt}：A = conj(S_true X)、B = conj(S_nom X)，所以 S_cal = S_nom · conj(H)。
    S_cal 吸收激励、电声转换、电缆和测量模型里的频率相关常数：之后用 CalibratedProbe 仿真别的反射体，
    绝对幅值和波形直接对应实测。前提：参考体的几何、材料声速和衰减已知（衰减标定见 blocks/），时间窗包住参考回波。
    eps 按实测信噪比取（≈ 噪声功率 / 参考回波频带功率）：无噪声闭环里 eps = 1e-3/1e-4/1e-5 时预测幅值偏差 0.21/0.06/0.015 dB。
    keep：(N, N) 布尔，只用这些收发对（实测里去掉的对已置 0，模型这边同样去掉，不然分母多算了它们，S 偏低）。
    """
    n_t = fmc.rf.shape[-1]
    B = np.fft.rfft(simulate_fmc(probe, wedge, part, T, flaws, mode, fmc.fs, n_t, t0=fmc.t0, views=views))
    if keep is not None:
        B *= keep[..., None]
    A = np.fft.rfft(fmc.rf)
    den = (np.abs(B) ** 2).sum((0, 1))
    H = (np.conj(B) * A).sum((0, 1)) / (den + eps * den.max())
    f = np.fft.rfftfreq(n_t, 1 / fmc.fs)
    geom = {k.name: getattr(probe, k.name) for k in fields(WedgeArray)}
    return CalibratedProbe(**geom, f_cal=f, s_cal=probe.spectrum(f) * np.conj(H))


def steel(cL, cT, alpha_t=0.0, n=2.0, f_ref=2e6):
    """试块母材。alpha_t 为 f_ref 处的横波衰减（dB/mm），n 为频率指数：规程测不了，用模型值。
    真值 n=2 时：按 n=1 拟合，α 偏 −0.0034 且判据查不出；按 n=4 拟合，α 偏 +0.024，判据能查出（残差、σ 超差）。"""
    return Material("steel", 7850.0, cL, cT, att_t=alpha_t, f_ref=f_ref, att_n=n)


def _grid(x0, x1, z0, z1, step):
    X, Z = np.meshgrid(np.arange(x0, x1 + step / 2, step), np.arange(z0, z1 + step / 2, step))
    return np.c_[X.ravel(), Z.ravel()]


def _window(tau, pad=8e-6):
    """覆盖 tau (N,P) 所有收发组合走时的时间窗 → (t0, n_t)。深孔回波在几百 µs，只算这一段，频点能少几十倍。"""
    t0 = 2 * tau.min() - pad
    return t0, int(np.ceil((2 * tau.max() + pad - t0) * FS / 64)) * 64


def _db(amp, gain):
    return 20 * np.log10(float(amp)) - float(gain)


def _fit(idx, R, M, alphas):
    """实测 R = 模型 M[idx](α) + C，最小二乘。σ_α 用拟合点处的线性化估计。"""
    from scipy.interpolate import CubicSpline      # 用到才导入（0.2 s）
    sp = CubicSpline(alphas, M[idx], axis=1)
    fine = np.linspace(alphas[0], alphas[-1], 4001)
    res = R[:, None] - sp(fine)
    res -= res.mean(0)
    k = int(np.argmin((res**2).sum(0)))
    g = sp(fine[k], 1)
    sigma = np.sqrt((res[:, k] ** 2).sum() / (len(R) - 2) / ((g - g.mean()) ** 2).sum())
    return dict(alpha=fine[k], sigma=sigma, C=float(np.mean(R - sp(fine[k]))), resid=res[:, k],
                at_bound=k in (0, len(fine) - 1))


def __getattr__(name):
    # 兼容重导出：用到时才导入 expcal、blocks（它们依赖本模块，延迟导入避免循环）
    from . import expcal
    from .blocks import block1340
    for mod in (expcal, block1340):
        if hasattr(mod, name) and not name.startswith("_"):
            return getattr(mod, name)
    raise AttributeError(f"module 'undt.calib' has no attribute {name!r}")
