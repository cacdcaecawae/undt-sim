"""焊缝相控阵交互界面：左边 3D 场景，右边探头所在 Y 截面的仿真成像（布局参照视频截图）。是 undt.engine 的客户端，与 C# 桌面端用同一个作业格式。

右图：焊缝截面几何（深灰底 + 坡口 / 底面 / 镜像虚线），底面以下为展开的二次波区（z ∈ (T, 2T]），上面直接叠加成像结果：
  S 扫（包络，默认；只在扇形声束覆盖区着色）、S 扫 RF（双极性）、TFM（展开坐标，直射 + 二次波）、多视图融合 TFM（T-T、T-TT、TT-T、TT-TT，
  只在真实深度 z ≤ T 显示）、声场快照（可选，只有这个模式显示时间滑块）。场景含底面回波与晶粒散斑（档位可选）。
  幅值用固定增益：0 dB = 同一探头位置下 60° 声线 15 mm 深处 Φ2 横通孔在该模式下的峰值（像仪器只标定一次），移动探头时回波高低如实变化。
  底部条带是选中角度的 A 扫。注意：横波 35°–75° 扇扫看平板底面时镜面反射离开探头，扇扫里没有底面弧带（真机也是）；底面能量以探头下方
  近法向 LL 回波的形式在 TFM 里出现（深度约 T·cT/cL 的“鬼像”）。
3D 场景照桌面端 Scene3D 约定：内核坐标（x 沿截面、y 沿焊缝、z 朝下，mm）经正交变换 P 进绘图坐标；
左键拖动旋转、右键拖动平移、滚轮缩放；az = 0 从 +y 往回看（正视 = 扫查截面）、el = 90 俯视，复位视角 (−30°, 16°)；
左下角 XYZ 指示（X 红、Y 绿、Z 蓝）；截面贴当前成像结果（展开区折回真实深度取大）。
操作：
  截面上    单击 → 选折射角（A 扫和声线随之变）；按住楔块左右拖 → 探头前后移动
  键盘      ←/→ 沿焊缝移动 2 mm，↑/↓ 前后移动 1 mm（先点一下窗口让它拿到焦点；连按时停下 0.3 s 后才重算）
  右侧      成像模式、散斑档位、波型（全波型 = 纵波、横波和 L↔T 转换都算，和真机一样；纯单波型只算横波，没有纵波鬼像）
运行：.venv\\Scripts\\python.exe examples\\weld_ui.py
      .venv\\Scripts\\python.exe examples\\weld_ui.py --png outputs\\weld_ui.png    （不开窗口，只出图）
挤出型缺陷（裂纹、未熔合）按 2D 截面散射 × 2.5D 线状因子；球形气孔是点状缺陷（3D 出平面因子，探头阵元长度 10 mm），
沿焊缝离开气孔时回波按点目标 Fresnel 因子连续变弱。电子噪声取固定绝对 rms：参考孔 FMC 峰值 × 10^(−SNR_DB/20)。
"""
import sys
import time
from dataclasses import replace

import matplotlib

if "--png" in sys.argv:
    matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402
import numpy as np  # noqa: E402
from matplotlib.colors import LinearSegmentedColormap  # noqa: E402
from matplotlib.path import Path  # noqa: E402
from matplotlib.widgets import Button, RadioButtons, Slider  # noqa: E402
from mpl_toolkits.mplot3d.art3d import Poly3DCollection  # noqa: E402

from undt.engine import Engine  # noqa: E402
from undt.materials import REXOLITE, STEEL  # noqa: E402
from undt.physics import exit_point  # noqa: E402
from undt.probe import WedgeArray  # noqa: E402

MM = 1e3
T, STEP = 19.05e-3, 0.2e-3
BEVEL, GAP, LAND = np.deg2rad(30), 2e-3, 1.5e-3                   # 单 V 坡口：半角 30°、根部间隙、钝边
X_TOE = GAP / 2 + (T - LAND) * np.tan(BEVEL)                       # 坡口上沿（焊趾）离焊缝中心
WELD = np.array([[-X_TOE, 0], [-GAP / 2, T - LAND], [-GAP / 2, T], [GAP / 2, T], [GAP / 2, T - LAND], [X_TOE, 0]])
PLATE_W, PLATE_L = 200e-3, 400e-3
BOX = (200, 400, 70)                                               # 3D 盒子比例（板厚方向放大约 1.3 倍）
Z_LOF = 12.6e-3
# 引擎作业里的缺陷表（与 C# 同一格式，见 docs/引擎接口协议.md）；挤出型缺陷给沿焊缝范围 y，气孔是球
FLAWS = [
    dict(id="#1 未熔合 LOF", type="crack", center=[GAP / 2 + (T - LAND - Z_LOF) * np.tan(BEVEL), Z_LOF], length=4e-3,
         angle_deg=120.0, y=[180e-3, 260e-3]),
    dict(id="#2 未焊透 IP", type="crack", center=[-GAP / 2, T - 1e-3], length=2e-3, angle_deg=90.0, y=[60e-3, 150e-3]),
    dict(id="#3 焊趾裂纹", type="crack", center=[-X_TOE - 0.3e-3, 1.5e-3], length=3e-3, angle_deg=80.0,
         tip_diffraction=True, y=[290e-3, 340e-3]),
    dict(id="#4 气孔", type="pore", center=[-2e-3, 10e-3], y_center=220e-3, radius=1.0e-3),
]
XS = np.arange(-60e-3, 40e-3 + STEP / 2, STEP)
ZS = np.arange(STEP, 2 * T + STEP / 2, STEP)
ANGLES = (35.0, 75.0, 1.0)
SNR_DB = 30.0                                                      # 电子噪声 rms 比参考孔单个 A 扫的峰值低 30 dB
MODES = {"S 扫（包络）": "sscan", "S 扫（RF）": "sscan_rf", "TFM": "tfm", "多视图 TFM": "multiview_tfm", "声场快照": "beam"}
SPECKLE = {"无": "none", "低": "low", "中": "medium", "高": "high"}
WAVES = {"全波型": True, "纯单波型": False}                      # 作业的 all_modes：全波型含纵波和 L↔T 转换（对齐真机），纯单波型只有横波
PAL = np.array([[20, 40, 200], [0, 150, 255], [0, 200, 110], [255, 215, 0], [230, 30, 20]]) / 255  # 桌面端色表
CMAP = LinearSegmentedColormap.from_list("undt", PAL).with_extremes(bad=(0, 0, 0, 0))
RF_CMAP = LinearSegmentedColormap.from_list("rf", ["#5ac8ff", "#123a66", "#050505", "#661a12", "#ff6a3a"]).with_extremes(
    bad=(0, 0, 0, 0))
FIELD_CMAP = LinearSegmentedColormap.from_list("field", ["#3a7bff", "#0a0a0a", "#ff4a2a"]).with_extremes(bad=(0, 0, 0, 0))
DB_RANGE = (-34.0, 6.0)                                            # 0 dB = Φ2 横通孔参考，上面留 6 dB
AXIS_COLORS = ("#E03E36", "#2FA84F", "#1F5FD6")                   # X 红、Y 绿、Z 蓝
BG = "#1b1b1b"


def P(x, y, z):
    """内核坐标 (x, y, z 朝下) → 绘图坐标 (x, −y, −z)：绕 x 转 180°，是正交变换（直接用 (x, y, −z) 会成镜像）。"""
    return x, -np.asarray(y), -np.asarray(z)


def unfold(z, n):
    """真实深度 z → 第 n 段声程（0 直射、1 二次波）的展开坐标。"""
    return (z, 2 * T - z)[n]


def rgba(db, low=-34.0, high=6.0):
    """桌面端的结果贴图规则：dB 映射到 [low, high] → 色表，低于 low 或 NaN 透明，刚过 low 的 15% 渐显。"""
    v = np.nan_to_num(np.clip((db - low) / (high - low), 0, 1), nan=0.0)
    k = np.minimum((v * 4).astype(int), 3)
    f = (v * 4 - k)[..., None]
    alpha = np.where(v > 0, np.minimum(1, v / 0.15) * 0.92, 0)
    return np.concatenate([PAL[k] * (1 - f) + PAL[k + 1] * f, alpha[..., None]], -1)


class WeldUI:
    def __init__(self):
        self.engine = Engine()
        self.probe = WedgeArray(x_center=-30e-3, elevation=10e-3)   # 阵元长度 10 mm：气孔（点状缺陷）的出平面因子要它
        self.y, self.angle, self.zoom = 220e-3, 60.0, 1.0
        self.mode, self.speckle, self.all_modes = "sscan", "medium", True
        self.front = self.wedge_poly()[:, 0].max() / MM - self.probe.x_center  # 楔块前端离阵列中心
        self.drag = self.click = self.tex = self.res = None
        self.dyn, self.dyn3, self.ref, self.noise_rms = [], [], {}, None
        self._build()
        self.timer = self.fig.canvas.new_timer(interval=300)
        self.timer.single_shot = True
        self.timer.add_callback(self.refresh)
        for m in ("sscan", "tfm", "multiview_tfm"):     # 固定增益参考先算好（与探头 x 无关），不会挤掉场景 FMC 的缓存
            self.reference(m)
        self.noise_rms = self.ref_fmc * 10 ** (-SNR_DB / 20)          # 噪底跟参考孔走，开底面、放强缺陷时不变
        self.refresh()

    # ---------- 引擎作业 ----------
    def job(self, mode, **kw):
        return dict(mode=mode, probe=dict(x_center=self.probe.x_center, y=self.y, elevation=self.probe.elevation),
                    wedge="rexolite", part=dict(material="carbon_steel", T=T, speckle=self.speckle), all_modes=self.all_modes,
                    flaws=FLAWS, grid=dict(x=[XS[0], XS[-1]], z=[ZS[0], ZS[-1]], step=STEP), noise_rms=self.noise_rms,
                    sscan=dict(angles=list(ANGLES), focus_depth=15e-3), ascan_angle=self.angle, **kw)

    def reference(self, mode):
        """固定增益参考：60° 声线 15 mm 深处 Φ2 横通孔、无散斑无底面、纯单波型时该模式的图像峰值。
        孔跟着探头放，平板上与探头 x 无关，算一次即可；切换波型不改 0 dB。"""
        if mode not in self.ref:
            xe = exit_point(self.probe, REXOLITE, STEEL, 60.0, "T") + 15e-3 * np.tan(np.deg2rad(60))
            j = self.job(mode, backwall=False)
            j["part"]["speckle"], j["all_modes"], j["noise_rms"] = "none", False, None
            j["flaws"] = [dict(type="sdh", center=[xe, 15e-3], radius=1e-3, y=[0, 1])]
            j["probe"]["y"] = 0.5
            r = self.engine.compute(j)
            self.ref[mode], self.ref_fmc = r["envelope_peak"]["value"], r["fmc_peak"]
        return self.ref[mode]

    # ---------- 布局 ----------
    def _build(self):
        plt.style.use("dark_background")
        plt.rcParams.update({"font.sans-serif": ["Microsoft YaHei", "SimHei", "DejaVu Sans"], "axes.unicode_minus": False})
        for k in ("keymap.back", "keymap.forward"):                    # ←/→ 留给沿焊缝移动
            plt.rcParams[k] = [v for v in plt.rcParams[k] if v not in ("left", "right")]
        fig = self.fig = plt.figure(figsize=(17, 7.8))
        self._build_3d()
        ax = self.ax = fig.add_axes([0.47, 0.2, 0.39, 0.73], facecolor=BG)
        self.im = ax.imshow(np.full((len(ZS), len(XS)), np.nan), cmap=CMAP, vmin=DB_RANGE[0], vmax=DB_RANGE[1],
                            interpolation="bilinear", extent=(XS[0] * MM, XS[-1] * MM, ZS[-1] * MM, ZS[0] * MM), zorder=1)
        self.cb = fig.colorbar(self.im, cax=fig.add_axes([0.868, 0.2, 0.007, 0.36]))
        ax.set_xlim(XS[0] * MM, XS[-1] * MM)
        ax.set_ylim(2 * T * MM + 1, -28)
        ax.set_xlabel("x（mm，0 = 焊缝中心线）")
        ax.set_ylabel("z（mm，底面以下为展开的二次波区）")
        ax.fill_between([XS[0] * MM, XS[-1] * MM], 0, 2 * T * MM, color="#262626", zorder=0)
        for n in range(2):
            ax.plot(WELD[:, 0] * MM, unfold(WELD[:, 1], n) * MM, color="0.85" if n == 0 else "0.6",
                    ls="-" if n == 0 else "--", lw=0.9 if n == 0 else 0.7, zorder=3)
        ax.axhline(0, color="0.9", lw=1, zorder=3)
        ax.axhline(T * MM, color="0.9", lw=1.2, zorder=3)
        ax.axhline(2 * T * MM, color="0.6", lw=0.7, ls="--", zorder=3)
        ax.text(XS[0] * MM + 1, T * MM + 2.2, f"底面 T = {T * MM:.2f} mm；其下为展开的二次波区（镜像位置）",
                fontsize=8, color="0.85", zorder=4)
        self.axa = fig.add_axes([0.47, 0.06, 0.39, 0.075], facecolor=BG)
        self.slider = Slider(fig.add_axes([0.52, 0.085, 0.30, 0.025]), "时间 (μs)", 10, 50, valinit=25)
        self.slider.on_changed(lambda _: self.draw_image())
        self.slider.ax.set_visible(False)
        self.radio = RadioButtons(fig.add_axes([0.905, 0.62, 0.09, 0.25], facecolor="0.12"), list(MODES), active=0)
        self.radio.on_clicked(self.on_mode)
        self.radio_s = RadioButtons(fig.add_axes([0.905, 0.36, 0.09, 0.19], facecolor="0.12"), list(SPECKLE), active=2)
        self.radio_s.on_clicked(self.on_speckle)
        self.radio_w = RadioButtons(fig.add_axes([0.905, 0.2, 0.09, 0.1], facecolor="0.12"), list(WAVES), active=0)
        self.radio_w.on_clicked(self.on_wave)
        fig.text(0.905, 0.88, "成像模式", fontsize=9)
        fig.text(0.905, 0.56, "晶粒散斑（碳钢典型 = 中）", fontsize=8)
        fig.text(0.905, 0.31, "波型（纯单波型无纵波鬼像）", fontsize=8)
        self.buttons = []
        for i, (name, fn) in enumerate({"等轴": self.home, "俯视": lambda: self.view(0, 90),
                                        "沿焊缝看": lambda: self.view(0, 0)}.items()):
            b = Button(fig.add_axes([0.01 + 0.06 * i, 0.9, 0.055, 0.035]), name, color="0.25", hovercolor="0.4")
            b.on_clicked(lambda _, fn=fn: fn())
            self.buttons.append(b)
        fig.text(0.01, 0.955, "3D 场景（左键拖动旋转，右键拖动平移，滚轮缩放；←/→ 沿焊缝移动 2 mm，↑/↓ 前后移动 1 mm）", fontsize=9)
        fig.text(0.47, 0.155, "截面上：单击选择折射角（A 扫见下方）；按住楔块左右拖动 = 探头前后移动", fontsize=8.5)
        self.status = fig.text(0.01, 0.012, "", fontsize=9, va="bottom")
        for ev, fn in (("button_press_event", self.on_press), ("motion_notify_event", self.on_motion),
                       ("button_release_event", self.on_release), ("key_press_event", self.on_key),
                       ("scroll_event", self.on_scroll)):
            fig.canvas.mpl_connect(ev, fn)

    def _build_3d(self):
        """静态图层（板、坡口）只建一次；探头、缺陷、截面这些动态图层在 draw_3d 里换，相机不动。"""
        ax = self.ax3 = self.fig.add_axes([0.0, 0.06, 0.45, 0.84], projection="3d")
        ax.mouse_init(rotate_btn=1, pan_btn=3, zoom_btn=[])
        ax.set_axis_off()
        w, L, t = PLATE_W / 2 * MM, PLATE_L * MM, T * MM
        for z in (0, t):
            ax.plot(*P(np.array([-w, w, w, -w, -w]), np.array([0, 0, L, L, 0]), np.full(5, z)), color="0.65", lw=0.8)
        for x in (-w, w):
            for y in (0, L):
                ax.plot(*P(np.array([x, x]), np.array([y, y]), np.array([0, t])), color="0.65", lw=0.8)
        wx, wz = WELD[:, 0] * MM, WELD[:, 1] * MM
        for y in (0, L):
            ax.plot(*P(wx, np.full(len(wx), y), wz), color="orange", lw=1)
        walls = [[P(wx[i], 0, wz[i]), P(wx[i + 1], 0, wz[i + 1]), P(wx[i + 1], L, wz[i + 1]), P(wx[i], L, wz[i])]
                 for i in range(len(wx) - 1)]
        ax.add_collection3d(Poly3DCollection(walls, fc="orange", ec="orange", alpha=0.12, lw=0.4))
        self.axt = self.fig.add_axes([0.012, 0.07, 0.07, 0.13])
        self.axt.set_axis_off()
        self.axt.set_xlim(-1.7, 1.7)
        self.axt.set_ylim(-1.7, 1.7)
        self.axt.set_aspect("equal")
        self.triad = [(self.axt.plot([0, 0], [0, 0], color=c, lw=2, solid_capstyle="round")[0],
                       self.axt.text(0, 0, n, color=c, fontsize=10, ha="center", va="center", weight="bold"))
                      for n, c in zip("XYZ", AXIS_COLORS)]
        self.home()

    # ---------- 相机（照 Scene3D） ----------
    def view(self, az, el):
        """az = 0 从 +y 往回看（正视，就是扫查截面），el = 90 俯视。绘图坐标里 y 反号，所以 mpl 的 azim = az − 90。"""
        self.ax3.view_init(el, az - 90)
        self.draw_triad()
        self.fig.canvas.draw_idle()

    def home(self):
        self.zoom = 1.2
        self.ax3.set_box_aspect(BOX, zoom=self.zoom)
        w, L = PLATE_W / 2 * MM, PLATE_L * MM
        self.ax3.set_xlim(-w, w)
        self.ax3.set_ylim(-L, 0)
        self.ax3.set_zlim(-T * MM - 5, 30)
        self.view(-30, 16)

    def draw_triad(self):
        """左下角 XYZ：内核三个轴投影到屏幕（相机的右、上方向）。"""
        a, e = np.radians(self.ax3.azim), np.radians(self.ax3.elev)
        right = np.array([-np.sin(a), np.cos(a), 0])
        up = np.array([-np.sin(e) * np.cos(a), -np.sin(e) * np.sin(a), np.cos(e)])
        for (line, label), d in zip(self.triad, np.array(P(np.eye(3)[0], np.eye(3)[1], np.eye(3)[2])).T):
            sx, sy = d @ right, d @ up
            line.set_data([0, sx], [0, sy])
            label.set_position((1.35 * sx, 1.35 * sy))

    # ---------- 状态 → 画面 ----------
    def refresh(self):
        """按当前探头位置、截面、模式算一帧（引擎缓存 FMC 与走时表：只换模式不重算 FMC）。"""
        if self.mode == "beam":
            self.beam_job = self.job("beam_field")
            self.beam_job["grid"] = dict(x=[XS[0], XS[-1]], z=[0.5e-3, 2 * T], step=0.5e-3)   # 快照每帧按网格算，用粗网格
            self.draw_image()
        else:
            self.res = self.engine.compute(self.job("multiview_tfm" if self.mode == "multiview_tfm" else
                                                    "sscan" if self.mode.startswith("sscan") else self.mode))
            self.draw_image()
            self.draw_ascan()
        self.draw_overlays()
        self.draw_3d()
        self.fig.canvas.draw_idle()

    def draw_image(self):
        if self.mode == "beam":
            r = self.engine.compute(dict(self.beam_job, time=self.slider.val * 1e-6))
            u = r["image"]
            self.im.set(data=u / (np.abs(u).max() + 1e-300), cmap=FIELD_CMAP, clim=(-1, 1),
                        extent=(r["x"][0] * MM, r["x"][-1] * MM, r["z"][-1] * MM, r["z"][0] * MM))
            self.cb.set_label("瞬时声场（每帧归一化）")
            self.draw_texture(20 * np.log10(np.abs(u) / (np.abs(u).max() + 1e-300) + 1e-12), r["z"], -40.0, 0.0)
            self.fig.canvas.draw_idle()
            return
        img, ref = self.res["image"], self.reference(self.res["mode"])
        extent = (XS[0] * MM, XS[-1] * MM, ZS[-1] * MM, ZS[0] * MM)
        db = 20 * np.log10(np.abs(img) / ref + 1e-12)
        if self.mode == "sscan_rf":
            self.im.set(data=img.real / ref, cmap=RF_CMAP, clim=(-2, 2), extent=extent)
            self.cb.set_label("RF（Φ2 横通孔 = ±1）")
        else:
            self.im.set(data=db, cmap=CMAP, clim=DB_RANGE, extent=extent)
            self.cb.set_label("dB（Φ2 横通孔 = 0，固定增益）")
        self.draw_texture(db, ZS, *DB_RANGE)

    def draw_texture(self, db, zs, low, high):
        """3D 截面贴图：展开区（二次波）折回真实深度后与直射区取大，1 mm 网格，NaN 与低于 low 的透明。"""
        if self.tex is not None:
            self.tex.remove()
        k = max(1, int(round(1e-3 / (zs[1] - zs[0]))))
        zr = zs[zs <= T][::k]
        rows = lambda zq: db[np.clip(np.round((zq - zs[0]) / (zs[1] - zs[0])).astype(int), 0, len(zs) - 1)]
        d = np.fmax(rows(zr), rows(2 * T - zr))[:, ::k]
        xs = np.linspace(XS[0], XS[-1], db.shape[1])[::k]
        X, Z = np.meshgrid(xs * MM, zr * MM)
        self.tex = self.ax3.plot_surface(*P(X, np.full_like(X, self.y * MM), Z), facecolors=rgba(d, low, high),
                                         shade=False, rstride=1, cstride=1, linewidth=0, antialiased=False)

    def draw_ascan(self):
        a = self.axa
        a.clear()
        a.set_facecolor(BG)
        a.tick_params(labelsize=7)
        if "ascan" not in self.res:
            return
        t, s, ref = self.res["ascan_t"] * 1e6, self.res["ascan"], self.reference("sscan")   # 与扇扫图像同一归一化
        a.plot(t, s.real / ref, color="#7fd3f0", lw=0.6)
        a.plot(t, np.abs(s) / ref, color="#ffd75e", lw=0.9)
        a.set_xlim(t[0], t[-1])
        m = max(2.0, 1.1 * np.abs(s).max() / ref)                      # 固定增益，纵轴随信号放大以免削顶看不到波形
        a.set_ylim(-m, m)
        a.set_ylabel(f"{self.angle:.0f}° A 扫", fontsize=8)
        a.set_xlabel("t (μs)；黄 = 包络，蓝 = RF；±1 = Φ2 横通孔参考", fontsize=7.5)

    def draw_overlays(self):
        for art in self.dyn:
            art.remove()
        ax, p = self.ax, self.wedge_poly()
        self.wedge = ax.fill(p[:, 0], p[:, 1], fc="#7fd3f0", ec="#2a7fa0", alpha=0.85, zorder=5)[0]
        el = self.probe.elements() * MM
        self.dots = ax.plot(el[:, 0], el[:, 1], "o", ms=2.5, color="k", zorder=6)[0]
        xe, tn = exit_point(self.probe, REXOLITE, STEEL, self.angle, "T"), np.tan(np.deg2rad(self.angle))
        ray = ax.plot(np.array([self.probe.x_center, xe, xe + 2 * T * tn]) * MM,
                      np.array([-self.probe.height, 0, 2 * T]) * MM, color="w", ls=":", lw=0.9, zorder=6)[0]
        label = ax.text(p[:, 0].min(), p[:, 1].min() - 2, self.probe_label(), color="#7fd3f0", fontsize=8, zorder=6)
        self.dyn = [self.wedge, self.dots, ray, label]
        names = self.in_section()
        for fl in names:
            fl = next(f for f in FLAWS if f["id"] == fl)
            x, z = np.array(fl["center"])
            for n in range(2):
                if fl["type"] == "pore":
                    r = np.sqrt(max(fl["radius"] ** 2 - (self.y - fl["y_center"]) ** 2, 0))
                    art = ax.add_patch(plt.Circle((x * MM, unfold(z, n) * MM), r * MM, fill=False, ec="w", lw=0.7, zorder=4))
                else:
                    v = np.array([np.cos(np.deg2rad(fl["angle_deg"])), np.sin(np.deg2rad(fl["angle_deg"]))]) * fl["length"] / 2
                    art = ax.plot(np.array([x - v[0], x + v[0]]) * MM, unfold(np.array([z - v[1], z + v[1]]), n) * MM,
                                  color="w", lw=1.0, alpha=0.7, zorder=4)[0]
                self.dyn.append(art)
            self.dyn.append(ax.annotate(fl["id"], (x * MM, z * MM), (x * MM + 3, z * MM - 3), color="w", fontsize=8,
                                        zorder=6))
        ids = "、".join(n.split()[0] for n in names) or "无"
        title = {"sscan": "S 扫（包络）", "sscan_rf": "S 扫（RF）", "tfm": "TFM", "multiview_tfm": "多视图融合 TFM（真实深度）",
                 "beam": "声场快照"}[self.mode]
        ax.set_title(f"{title}：Y = {self.y * MM:.1f} mm 截面（截面内缺陷 {ids}）", fontsize=10)
        pk = "" if self.mode == "beam" or self.res is None else (
            f"\n包络峰值 {20 * np.log10(self.res['envelope_peak']['value'] / self.reference(self.res['mode'])):+.1f} dB "
            f"@ ({self.res['envelope_peak']['x'] * MM:.1f}, {self.res['envelope_peak']['z'] * MM:.1f}) mm，计算 "
            f"{self.res['timing']['total']:.2f} s")
        self.status.set_text(f"探头 Y = {self.y * MM:.1f} mm，阵列中心 x = {self.probe.x_center * MM:.1f} mm，"
                             f"入射点 x = {xe * MM:.1f} mm，折射角 {self.angle:.1f}°（横波）{pk}")

    def in_section(self):
        out = []
        for f in FLAWS:
            if f["type"] == "pore":
                if abs(self.y - f["y_center"]) < f["radius"]:
                    out.append(f["id"])
            elif f["y"][0] <= self.y <= f["y"][1]:
                out.append(f["id"])
        return out

    def draw_3d(self):
        """动态图层：缺陷（在截面内的标红）、截面框、楔块棱柱 + 阵元、声束中线（直射 + 二次波）。"""
        for art in self.dyn3:
            art.remove()
        ax, y, t, d = self.ax3, self.y * MM, T * MM, []
        names = self.in_section()
        for fl in FLAWS:
            c = "red" if fl["id"] in names else "orange"
            x, z = np.array(fl["center"]) * MM
            if fl["type"] == "pore":
                yy = fl["y_center"] * MM
                d.append(ax.scatter(*P([x], [yy], [z]), color=c, s=25))
            else:
                yy = fl["y"][1] * MM
                v = np.array([np.cos(np.deg2rad(fl["angle_deg"])), np.sin(np.deg2rad(fl["angle_deg"]))]) * fl["length"] / 2 * MM
                y0, y1 = fl["y"][0] * MM, fl["y"][1] * MM
                d.append(ax.add_collection3d(Poly3DCollection(
                    [[P(x - v[0], y0, z - v[1]), P(x + v[0], y0, z + v[1]), P(x + v[0], y1, z + v[1]),
                      P(x - v[0], y1, z - v[1])]], fc=c, alpha=0.85)))
            d.append(ax.text(*P(x + 4, yy, z - 6), fl["id"], color=c, fontsize=7))
        xs = np.array([XS[0], XS[-1], XS[-1], XS[0], XS[0]]) * MM
        d.append(ax.plot(*P(xs, np.full(5, y), np.array([0, 0, t, t, 0])), color="#4da3ff", lw=0.8)[0])
        p, h = self.wedge_poly(), 12
        ring = list(zip(range(len(p)), np.roll(np.arange(len(p)), -1)))
        faces = [[P(px, yy, pz) for px, pz in p] for yy in (y - h, y + h)]
        faces += [[P(p[i, 0], y - h, p[i, 1]), P(p[j, 0], y - h, p[j, 1]), P(p[j, 0], y + h, p[j, 1]),
                   P(p[i, 0], y + h, p[i, 1])] for i, j in ring]
        d.append(ax.add_collection3d(Poly3DCollection(faces, fc="#7fd3f0", ec="#2a7fa0", alpha=0.45, lw=0.5)))
        for ex, ez in self.probe.elements() * MM:
            d.append(ax.plot(*P(np.array([ex, ex]), np.array([y - h + 2, y + h - 2]), np.array([ez, ez])),
                             color="k", lw=1)[0])
        d.append(ax.text(*P(p[:, 0].min(), y, p[:, 1].min() - 8), self.probe_label(), color="#7fd3f0", fontsize=8))
        xe, tn = exit_point(self.probe, REXOLITE, STEEL, self.angle, "T"), np.tan(np.deg2rad(self.angle))
        d.append(ax.plot(*P((xe + np.array([0, T, 2 * T]) * tn) * MM, np.full(3, y), np.array([0, t, 0])),
                         color="w", lw=1, ls="--")[0])
        self.dyn3 = d
        self.draw_triad()

    # ---------- 几何小工具 ----------
    def probe_label(self):
        return f"{self.probe.n_el} 阵元 {self.probe.f0 / 1e6:.2f} MHz · {self.probe.wedge_deg:.0f}° 楔块"

    def wedge_poly(self, xc=None):
        """楔块截面轮廓 (M, 2)，mm：后端 → 阵列面 → 平顶 → 前端（前端放到最大角入射点外 3 mm）。"""
        p = self.probe if xc is None else replace(self.probe, x_center=xc)
        a, el = p.axis, p.elements()
        p0, p1 = el[0] - a * (p.pitch / 2 + 1e-3), el[-1] + a * (p.pitch / 2 + 1e-3)
        xb, xf = p0[0] - 3e-3, exit_point(p, REXOLITE, STEEL, ANGLES[1], "T") + 3e-3
        return np.array([(xb, 0), (xb, p0[1]), p0, p1, (xf, p1[1]), (xf, 0)]) * MM

    def clamp_x(self, xc):
        """楔块不能压到焊缝上：前端 ≤ 焊趾。"""
        return float(np.clip(xc, -90e-3, -X_TOE - self.front))

    def angle_to(self, x, z):
        """展开坐标 (x, z)（m）→ 过入射点打到它的折射角：g(θ) = 入射点(θ) + z·tanθ − x 在扇区内单调增，在 [A0, A1] 内二分
        （与引擎 sscan_grid 同一判据），点在扇区外取最近的端点。"""
        g = lambda th: exit_point(self.probe, REXOLITE, STEEL, th, "T") + z * np.tan(np.deg2rad(th)) - x
        lo, hi = ANGLES[0], ANGLES[1]
        if g(lo) > 0 or g(hi) < 0:
            return lo if g(lo) > 0 else hi
        for _ in range(60):
            mid = 0.5 * (lo + hi)
            lo, hi = (lo, mid) if g(mid) > 0 else (mid, hi)
        return round(0.5 * (lo + hi), 1)

    # ---------- 交互 ----------
    def on_mode(self, label):
        self.mode = MODES[label]
        self.slider.ax.set_visible(self.mode == "beam")
        self.axa.set_visible(self.mode != "beam")
        self.refresh()

    def on_speckle(self, label):
        self.speckle = SPECKLE[label]
        self.refresh()

    def on_wave(self, label):
        self.all_modes = WAVES[label]
        self.refresh()

    def on_press(self, e):
        if e.inaxes is not self.ax or e.button != 1 or getattr(getattr(self.fig.canvas, "toolbar", None), "mode", "") != "":
            return
        if Path(self.wedge_poly()).contains_point((e.xdata, e.ydata)):
            self.drag, self.drag_x = (e.xdata, self.probe.x_center), self.probe.x_center
        else:
            self.click = (e.xdata, e.ydata)

    def on_motion(self, e):
        if e.inaxes is self.ax3 and e.button is not None:   # 3D 视图在转：Axes3D 已先改好视角，这里跟着转坐标轴指示
            self.draw_triad()
        if self.drag is None or e.xdata is None or e.inaxes is not self.ax:
            return
        self.drag_x = self.clamp_x(self.drag[1] + (e.xdata - self.drag[0]) / MM)
        self.wedge.set_xy(self.wedge_poly(self.drag_x))
        el = replace(self.probe, x_center=self.drag_x).elements() * MM
        self.dots.set_data(el[:, 0], el[:, 1])
        self.fig.canvas.draw_idle()

    def on_release(self, e):
        if self.drag is not None:
            self.drag = None
            if self.drag_x != self.probe.x_center:
                self.probe = replace(self.probe, x_center=self.drag_x)
                self.refresh()
        elif self.click is not None:
            (x, z), self.click = self.click, None
            if z > 0.5:
                self.angle = self.angle_to(x / MM, z / MM)
                self.refresh()

    def on_scroll(self, e):
        if e.inaxes is self.ax3:                                    # 和 Scene3D 一样每格 0.88 倍
            self.zoom = float(np.clip(self.zoom / 0.88 ** e.step, 0.3, 10))
            self.ax3.set_box_aspect(BOX, zoom=self.zoom)
            self.fig.canvas.draw_idle()

    def on_key(self, e):
        dy, dx = {"left": (-2e-3, 0), "right": (2e-3, 0), "up": (0, 1e-3), "down": (0, -1e-3)}.get(e.key, (0, 0))
        if not (dx or dy):
            return
        self.y = float(np.clip(self.y + dy, 0, PLATE_L))
        if dx:
            self.probe = replace(self.probe, x_center=self.clamp_x(self.probe.x_center + dx))
        self.status.set_text(f"探头 Y = {self.y * MM:.1f} mm，阵列中心 x = {self.probe.x_center * MM:.1f} mm（计算中…）")
        self.fig.canvas.draw_idle()
        self.timer.stop()
        self.timer.start()


def main():
    tic = time.perf_counter()
    ui = WeldUI()
    print(f"启动 {time.perf_counter() - tic:.1f} s（含 numba 预热与固定增益参考）")
    if "--png" in sys.argv:
        out = sys.argv[sys.argv.index("--png") + 1]
        ui.fig.savefig(out, dpi=110)
        print(f"figure -> {out}")
    else:
        plt.show()


if __name__ == "__main__":
    main()
