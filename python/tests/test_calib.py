"""规程标定算法的自检：只测纯计算部分和新加的物理因子，不跑整套仿真（那个在 examples/calib_block1340.py）。"""
import numpy as np

from undt.calib import BLOCK1340, fit_attenuation, fit_noise
from undt.physics import elevation_noise_factor


def test_noise_elevation_factor_limits():
    H, k = 10e-3, np.array([2 * np.pi / 1.6e-3])
    near, f1, f2 = elevation_noise_factor(H, np.array([1e-5, 2.0, 8.0]), k)[0]
    assert abs(near - 1) < 0.02                 # 深近场 → 纯 2D
    assert abs(f1 / f2 - 2) < 0.04              # 远场 ∝ R^{-1/2}


def _rows(R, z, noise=None):
    rows = []
    for (d, _, _), r3 in zip(BLOCK1340, R):
        for line, r in enumerate(r3, 1):
            g = np.ceil(20 * np.log10(65) - r)  # 增益调到约 65% 满屏，和规程一样
            n = "" if noise is None or d == 10 else f"{10 ** ((noise[d] + g + 20) / 20):.3f}"  # 读噪声时再加 20 dB
            rows.append(dict(depth_mm=str(d), line=str(line), amp=f"{10 ** ((r + g) / 20):.3f}", gain_dB=str(g),
                             noise=n, noise_gain_dB=str(g + 20), z_image_mm=str(z[d]), file=""))
    return rows


def test_attenuation_fit_recovers_alpha_and_drops_only_holes_10_30():
    depths = [b[0] for b in BLOCK1340]
    L = np.array([np.hypot(d, max(d, 50)) for d in depths])     # 单程钢中声程 mm
    alphas = np.arange(0, 0.1001, 0.005)
    M = -20 * np.log10(L)[:, None] - 2 * L[:, None] * alphas    # 扩散 + 衰减，模型 dB
    a_true, rng = 0.023, np.random.default_rng(3)
    R = M[:, [0]] - 2 * L[:, None] * a_true - 40 + rng.normal(0, 0.3, (len(depths), 3))
    R[0] += 2.5                                                  # 孔 10（声束最斜）整体偏高
    z = {d: d - 2.0 for d in depths}
    out = fit_attenuation(_rows(R, z), depths, M, alphas, np.array([d - 2.0 for d in depths]) * 1e-3)
    assert out["dropped"] == [10]
    assert abs(out["alpha"] - a_true) < 3 * out["sigma"] and out["sigma"] < 0.0032
    assert all(ok for _, ok, _ in out["checks"])


def test_noise_fit_returns_eta_and_flags_depth_drift():
    depths = [b[0] for b in BLOCK1340]
    M_a = np.zeros(len(depths))
    model = {float(d): np.array([-30.0, -31.0, -29.0]) for d in depths[1:]}
    z = {d: d - 2.0 for d in depths}
    R = np.zeros((len(depths), 3))
    flat = fit_noise(_rows(R, z, {d: -26.0 for d in depths}), depths, M_a, model, 1.0)
    assert abs(10 * np.log10(flat["eta"]) - 4) < 0.2 and all(ok for _, ok, _ in flat["checks"])
    drift = fit_noise(_rows(R, z, {d: -26.0 + d / 50 for d in depths}), depths, M_a, model, 1.0)  # 模型的噪声深度规律不对
    assert not drift["checks"][1][1] and drift["slope_db_per_100mm"] > 1.5
