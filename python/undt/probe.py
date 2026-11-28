"""楔块上的线阵探头几何与系统频谱。坐标：x 沿工件表面，z 向下为正，工件上表面 z=0，楔块在 z<0。"""
from dataclasses import dataclass

import numpy as np


@dataclass
class WedgeArray:
    n_el: int = 16
    pitch: float = 0.75e-3
    width: float = 0.65e-3      # 阵元宽度（主动方向）
    f0: float = 2.25e6
    bw: float = 0.6             # -6 dB 相对带宽
    wedge_deg: float = 36.0     # 阵列面相对工件表面的倾角
    height: float = 15e-3       # 阵列中心到工件表面的高度
    x_center: float = -36e-3    # 阵列中心的 x 坐标（焊缝中心线为 0）
    n_seg: int = 1              # 每阵元子线源数；阵元宽度明显大于半波长时要增大
    elevation: float = 0.0      # 阵元长度（y 向）；>0 时正演做 2.5D 扩散修正，0 为纯 2D
    miller_pursey: bool = True  # 接触式（wedge=None）阵元的 P 波指向性；False = 均匀（只用于诊断对比）

    @property
    def normal(self):
        """阵元法向（指向工件）。"""
        a = np.deg2rad(self.wedge_deg)
        return np.array([np.sin(a), np.cos(a)])

    @property
    def axis(self):
        """沿阵列方向的单位矢量。"""
        a = np.deg2rad(self.wedge_deg)
        return np.array([np.cos(a), -np.sin(a)])

    def elements(self):
        """阵元中心 (n_el, 2)。"""
        s = (np.arange(self.n_el) - (self.n_el - 1) / 2) * self.pitch
        return np.array([self.x_center, -self.height]) + s[:, None] * self.axis

    def segments(self):
        """子线源中心 (n_el, n_seg, 2)。"""
        s = ((np.arange(self.n_seg) + 0.5) / self.n_seg - 0.5) * self.width
        return self.elements()[:, None, :] + s[None, :, None] * self.axis

    def spectrum(self, f):
        """高斯带通系统函数（激励 × 电声转换 × 电缆等的合效应），e^{-iωt} 约定。
        名义值；要锁定实验室真机，用 undt.calib.calibrate_system_spectrum 由参考反射体实测标定成 CalibratedProbe。"""
        sigma = self.bw * self.f0 / (2 * np.sqrt(2 * np.log(2)))
        return np.exp(-((np.asarray(f) - self.f0) ** 2) / (2 * sigma**2))


@dataclass(eq=False)
class CalibratedProbe(WedgeArray):
    """系统函数经实测参考回波标定过的探头（calibrate_system_spectrum 生成）。几何同 WedgeArray；s_cal 为 e^{-iωt} 约定。
    spectrum(f)（SPEC §12，C ABI 4 的复谱句柄同一公式）：去掉线性相位 e^{+i2πf·interp_delay} 后实部、虚部各自线性插值
    （np.interp，f 等于末点取末点），再乘回；f 在 [f_cal[0], f_cal[-1]] 外为 0，不外推、不退回高斯谱。
    interp_delay 只让插值走在慢变的残余相位上（粗网格上 e^{iωτ} 每格转好几圈时直接插实虚部会塌幅），不额外叠加延时。
    为 0 时不乘 e^0：乘 (1 − 0i) 会翻转零的符号（实负样点的 np.angle 由 π 变 −π），与旧版逐位相同要靠不乘。"""
    f_cal: np.ndarray = None
    s_cal: np.ndarray = None
    interp_delay: float = 0.0

    def spectrum(self, f):
        f, tau = np.asarray(f, float), self.interp_delay
        d = self.s_cal * np.exp(-2j * np.pi * self.f_cal * tau) if tau else self.s_cal
        s = np.interp(f, self.f_cal, d.real, 0, 0) + 1j * np.interp(f, self.f_cal, d.imag, 0, 0)
        return s * np.exp(2j * np.pi * f * tau) if tau else s
