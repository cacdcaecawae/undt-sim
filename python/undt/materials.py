"""材料参数、幂律衰减与 Kramers-Kronig 因果色散。全部使用 SI 单位（m, s, Hz, kg/m^3），衰减输入为 dB/mm 便于对照手册。"""
from dataclasses import dataclass

import numpy as np
from scipy.special import exprel

DB_PER_NP = 20 / np.log(10)  # 8.686 dB/Np


@dataclass(frozen=True)
class Material:
    name: str
    rho: float           # 密度 kg/m^3
    cl: float            # 纵波声速 m/s（f_ref 处的相速度）
    ct: float = 0.0      # 横波声速 m/s；0 表示按流体处理（楔块的常用近似：只传纵波）
    att_l: float = 0.0   # 纵波衰减 dB/mm @ f_ref
    att_t: float = 0.0   # 横波衰减 dB/mm @ f_ref
    f_ref: float = 2.25e6
    att_n: float = 1.0   # alpha ∝ f^n：聚合物吸收≈1，晶粒散射 Rayleigh 区≈4
    dispersion: bool = True  # 按局部 Kramers-Kronig 关系给出与衰减配套的色散（0 < n < 2 时才非零）

    def c(self, mode):
        return self.cl if mode == "L" else self.ct

    def alpha(self, f, mode="L"):
        """幂律衰减系数，Np/m。"""
        a = self.att_l if mode == "L" else self.att_t
        return a * 1e3 / DB_PER_NP * (np.asarray(f) / self.f_ref) ** self.att_n

    def _kk(self, x):
        """局部 KK 色散项 g = tan(nπ/2)·(x^{n−1} − 1)，x = f/f_ref > 0（Szabo 1994 / Waters 2005）。

        tan(nπ/2) = −cot(y)，y = (n−1)π/2，改写成 g = −(2/π)·ln x·exprel((n−1)ln x)·cos y / sinc(y/π)：
        两个修正因子在 n = 1 处都正好为 1（对数极限 −(2/π)ln x），n 跨过 1 连续、无 0/0。
        n = 2 时 cos y = 0；n > 2 时局部公式会给出反常色散且在 n = 3 发散，所以不加色散。
        """
        n = self.att_n
        if not (self.dispersion and 0 < n < 2):
            return np.zeros_like(x)
        y, L = (n - 1) * np.pi / 2, np.log(x)
        return -2 / np.pi * L * exprel((n - 1) * L) * np.cos(y) / np.sinc(y / np.pi)

    def wavenumber(self, f, mode="L"):
        """复波数 k_c(f) = ω/c(ω) + iα(ω)，e^{-iωt} 约定下 e^{i k_c r} 随距离衰减。f=0 处为 0（DC 不传播）。

        直接算 Re k = ω/c_ref + α_ref·x·g(x)，不经 1/c：n∈(1,2) 时 1/c 在极高频会过零，相速度无界，波数仍有限。
        """
        f = np.asarray(f, float)
        x = f / self.f_ref
        a_ref = (self.att_l if mode == "L" else self.att_t) * 1e3 / DB_PER_NP
        disp = np.where(x > 0, a_ref * x * self._kk(np.where(x > 0, x, 1.0)), 0.0)
        return 2 * np.pi * f / self.c(mode) + disp + 1j * self.alpha(f, mode)

    def phase_velocity(self, f, mode="L"):
        """相速度 c(f)，c(f_ref) = 名义声速；随频率单调不减（因果）。f=0 返回名义声速（DC 已在正演里屏蔽）。"""
        f = np.asarray(f, float)
        k = self.wavenumber(np.where(f > 0, f, self.f_ref), mode).real
        return np.where(f > 0, 2 * np.pi * np.where(f > 0, f, self.f_ref) / k, self.c(mode))


# 衰减为 2.25 MHz 处的手册经验量级（Krautkrämer 的低 / 中 / 高衰减分档），实际项目用试块实测标定（undt.blocks）
REXOLITE = Material("Rexolite", 1050.0, 2330.0, att_l=0.1, att_n=1.0)
WATER = Material("Water", 1000.0, 1480.0)
STEEL_FINE = Material("Fine-grain steel", 7850.0, 5920.0, 3250.0, att_l=0.003, att_t=0.006, att_n=2.0)
STEEL = Material("Carbon steel", 7850.0, 5900.0, 3230.0, att_l=0.01, att_t=0.03, att_n=2.0)
STEEL_COARSE = Material("Coarse-grain steel", 7850.0, 5850.0, 3200.0, att_l=0.04, att_t=0.08, att_n=2.0)
ALUMINIUM = Material("Aluminium alloy", 2700.0, 6320.0, 3130.0, att_l=0.002, att_t=0.004, att_n=2.0)
PMMA = Material("PMMA", 1180.0, 2730.0, att_l=0.2, att_n=1.0)  # 有机玻璃楔块（按流体）：经验上损耗比 Rexolite 大
MATERIALS = {"rexolite": REXOLITE, "pmma": PMMA, "water": WATER, "fine_steel": STEEL_FINE, "carbon_steel": STEEL,
             "coarse_steel": STEEL_COARSE, "aluminium": ALUMINIUM}

# 晶粒散斑强度 η 档位（1/m，f_ref、横波）。η = 散射体面密度 × 单个散射幅值方差；散斑功率只取决于 η（散射体足够密时与密度无关）。
# 档位按可观测量定：默认 16 阵元 2.25 MHz 36° 楔块横波、纯 2D 下，TFM 散斑 RMS 比同深度 Φ2 横通孔峰值低 45 / 35 / 25 dB
# （η = 1 时该比值实测 −21.6 dB，散射体每 λ² 4/8/16 个之间差 < 0.3 dB；tests/test_environment.py 核对 medium）。
# 换探头时 η 不变、比值随分辨单元面积变，这正是材料参数该有的性质。
# 能量自洽：2D 各向同性散射的散射衰减 α_s = πη（Np/m），各预设材料的典型档位 α_s 只占其横波总衰减的 2–16%（tests 核对 ≤ 100%）。
SPECKLE = {"none": 0.0, "low": 0.0046, "medium": 0.046, "high": 0.46}
TYPICAL_SPECKLE = {"fine_steel": "low", "carbon_steel": "medium", "coarse_steel": "high", "aluminium": "low"}


def _eta(level):
    if isinstance(level, str) and level not in SPECKLE:
        raise ValueError(f"散斑档位须为 {list(SPECKLE)} 之一或 η 数值，收到 {level!r}")
    return SPECKLE[level] if isinstance(level, str) else float(level)


TILE_X, TILE_Y, TILE_Z, L_Y, RAMP = 10e-3, 4e-3, 10e-3, 2e-3, 5e-3


def section_grains(part, T, level, mode, y, x_range, z_range=None):
    """固定在工件三维空间里的晶粒，取探头截面 y 上的一组 → simulate_fmc(grains=(位置 (G,2), 幅值 (G,)))；无散斑返回 None。

    晶粒在 10 mm × 4 mm × 10 mm（x × y × z）的瓦片 (kx, ky, kz) 里生成，种子只由 (kx, ky, kz) 决定，与探头、网格无关；
    只保留深度 z ∈ z_range = [z_lo, z_hi]（默认 [0, T]，z 向不渐变）的，厚板只看一段深度时不必生成整个厚度。
    密度 ρ3 = 4 / (λ²·2L_y)（λ = c(mode)/f_ref，L_y = 2 mm：截面 ±L_y 内平均每 λ² 4 个），
    基础幅值 s ~ N(0, η / (ρ3·0.75 L_y))。截面上幅值 a = w_y·w_x·s：w_y = cos²(π(y_g − y)/(2L_y))（|y_g − y| < L_y），
    ∫w_y² dy = 0.75 L_y，所以 Σa² 的面密度 = η（与旧版 2D 同档位同功率）；x_range = [x0, x1] 两端各 5 mm 内 w_x 按 sin² 从 0 升到 1。
    探头、网格、截面连续移动时散斑连续变化，不会跨瓦片突变。"""
    eta = _eta(level)
    if eta <= 0:
        return None
    rho3 = 4 / ((part.c(mode) / part.f_ref) ** 2 * 2 * L_Y)
    sig = np.sqrt(eta / (rho3 * 0.75 * L_Y))
    (x0, x1), (z0, z1), mask = x_range, z_range or (0.0, T), 0x7FFFFFFF
    pos, amp = [], []
    for kx in range(int(np.floor(x0 / TILE_X)), int(np.floor(x1 / TILE_X)) + 1):
        for ky in range(int(np.floor((y - L_Y) / TILE_Y)), int(np.floor((y + L_Y) / TILE_Y)) + 1):
            for kz in range(int(np.floor(z0 / TILE_Z)), int(np.floor(z1 / TILE_Z)) + 1):
                rng = np.random.default_rng([kx & mask, ky & mask, kz & mask])
                G = rng.poisson(rho3 * TILE_X * TILE_Y * TILE_Z)
                pos.append(rng.uniform([kx * TILE_X, ky * TILE_Y, kz * TILE_Z],
                                       [(kx + 1) * TILE_X, (ky + 1) * TILE_Y, (kz + 1) * TILE_Z], (G, 3)))
                amp.append(sig * rng.standard_normal(G))
    p, s = np.vstack(pos), np.concatenate(amp)
    d = p[:, 1] - y
    wy = np.where(np.abs(d) < L_Y, np.cos(np.pi * d / (2 * L_Y)) ** 2, 0.0)
    ramp = np.clip(np.minimum(p[:, 0] - x0, x1 - p[:, 0]) / RAMP, 0, 1)
    a = wy * np.sin(np.pi / 2 * ramp) ** 2 * s
    keep = (a != 0) & (p[:, 2] >= z0) & (p[:, 2] <= z1)
    return p[keep][:, [0, 2]], a[keep]


def speckle_grains(part, x_range, z_range, level="medium", mode="T", seed=0, per_cell=8):
    """区域 x_range × z_range（m）内的一组晶粒 → simulate_fmc(grains=(位置 (G,2), 幅值 (G,)))；level 为 SPECKLE 档位名或 η（1/m）。
    无散斑（"none" 或 η ≤ 0）返回 None。散射体密度取每 λ² 约 per_cell 个（λ 为 f_ref 处 mode 波长），散斑充分发展；
    幅值 ~ N(0, η / 密度)。位置和幅值都由 seed 决定：同一 seed、同一区域就是同一块材料，探头移动时散斑固定在工件里。"""
    eta = _eta(level)
    if eta <= 0:
        return None
    rho = per_cell / (part.c(mode) / part.f_ref) ** 2
    rng = np.random.default_rng(seed)
    (x0, x1), (z0, z1) = x_range, z_range
    G = rng.poisson(rho * (x1 - x0) * (z1 - z0))
    return np.c_[rng.uniform(x0, x1, G), rng.uniform(z0, z1, G)], np.sqrt(eta / rho) * rng.standard_normal(G)
