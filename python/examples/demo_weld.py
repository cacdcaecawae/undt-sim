"""焊缝相控阵检测 2D 演示（参照视频设置：36° 楔块、16 阵元 2.25 MHz、板厚 19.05 mm、横波）。

运行：.venv\\Scripts\\python.exe examples\\demo_weld.py
输出：outputs/beam.png（声场）、outputs/imaging.png（六种成像对比），终端打印耗时与信噪比。
"""
import time
from pathlib import Path

import matplotlib
import numpy as np

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402

from undt.forward import simulate_fmc  # noqa: E402
from undt.imaging import pwi, sscan, tfm, tof  # noqa: E402
from undt.materials import REXOLITE, STEEL  # noqa: E402
from undt.physics import beam_field, focal_law  # noqa: E402
from undt.probe import WedgeArray  # noqa: E402
from undt.scatter import Crack, Hole  # noqa: E402

OUT = Path(__file__).resolve().parents[1] / "outputs"
T, MODE, FS, NT = 19.05e-3, "T", 25e6, 2560
BEVEL, GAP, LAND = np.deg2rad(30), 2e-3, 1.5e-3      # 单 V 坡口：半角 30°、根部间隙、钝边
probe, wedge, part = WedgeArray(x_center=-30e-3), REXOLITE, STEEL

# 远侧坡口面未熔合：60° 一次波恰好垂直入射。（近侧坡口面与一次波近乎平行，需用二次波检出）
Z_LOF = 12.6e-3
FLAWS = {
    "#1 LOF": Crack((GAP / 2 + (T - LAND - Z_LOF) * np.tan(BEVEL), Z_LOF), 4e-3, 120.0),
    "#2 IP": Crack((-GAP / 2, T - 1e-3), 2e-3, 90.0),   # 根部未焊透：靠混合视图形成端角回波
    "#4 pore": Hole((-2e-3, 10e-3), 0.75e-3),            # 气孔
}
x_px, z_px = np.arange(-30, 25, 0.2) * 1e-3, np.arange(0.2, 2 * T * 1e3, 0.2) * 1e-3
GX, GZ = np.meshgrid(x_px, z_px)
PTS = np.c_[GX.ravel(), GZ.ravel()]


def overlay(ax):
    xr, xt = GAP / 2, GAP / 2 + (T - LAND) * np.tan(BEVEL)
    weld = [([-xt, -xr, -xr], [0, T - LAND, T]), ([xt, xr, xr], [0, T - LAND, T])]
    for xs, zs in weld:
        ax.plot(np.array(xs) * 1e3, np.array(zs) * 1e3, "w-", lw=0.8)
        ax.plot(np.array(xs) * 1e3, (2 * T - np.array(zs)) * 1e3, "w--", lw=0.6)  # 二次波镜像区
    ax.axhline(T * 1e3, color="w", lw=0.8, ls=":")
    for name, fl in FLAWS.items():
        x, z = np.array(fl.center) * 1e3
        ax.plot([x, x], [z, 2 * T * 1e3 - z], "wo", mfc="none", ms=9, mew=0.8)
        ax.annotate(name, (x, z), (x + 2, z - 1.5), color="w", fontsize=7)
    ax.set_xlim(x_px[0] * 1e3, x_px[-1] * 1e3)
    ax.set_ylim(2 * T * 1e3, 0)
    ax.set_aspect("equal")
    ax.set_xlabel("x (mm, 0 = weld centre)")
    ax.set_ylabel("z (mm, unfolded below backwall)")


def show(ax, img, X, Z, title, rng=40):
    db = 20 * np.log10(img / img.max() + 1e-12)
    m = ax.pcolormesh(X * 1e3, Z * 1e3, db, vmin=-rng, vmax=0, cmap="jet", shading="gouraud")
    overlay(ax)
    ax.set_title(title, fontsize=9)
    return m


def unfolded_field(pts, f, delays):
    """展开坐标下的声场：底面以上直射，以下用一次底面反射（含反射系数）。"""
    out = np.zeros((len(f), len(pts)), complex)
    up = pts[:, 1] <= T
    out[:, up] = beam_field(probe, wedge, part, pts[up], f, delays, MODE)
    real = np.c_[pts[~up, 0], 2 * T - pts[~up, 1]]
    out[:, ~up] = beam_field(probe, wedge, part, real, f, delays, MODE, skip_T=T)
    return out


def snr_db(img, X, Z, target):
    """目标 3 mm 内峰值 / 直射区内远离所有缺陷(>4 mm)像素的 RMS —— 只作方法间相对比较。"""
    centres = [np.array(f.center) for f in FLAWS.values()]
    centres += [np.array([c[0], 2 * T - c[1]]) for c in centres]
    near = np.hypot(X - target[0], Z - target[1]) < 3e-3
    far = (Z > 2e-3) & (Z < T - 1e-3) & (X > -25e-3) & (X < 5e-3)
    for c in centres:
        far &= np.hypot(X - c[0], Z - c[1]) > 4e-3
    return 20 * np.log10(img[near].max() / np.sqrt(np.mean(img[far] ** 2)))


def main():
    OUT.mkdir(exist_ok=True)
    tic = time.perf_counter()

    # ---------- 1. 声场：60° 平面波偏转，连续波 + 两个时刻的瞬态快照 ----------
    dl = focal_law(probe, wedge, part, 60.0, MODE)
    bx, bz = np.meshgrid(np.arange(-30, 25, 0.25) * 1e-3, np.arange(0.25, 2 * T * 1e3, 0.25) * 1e-3)
    bpts = np.c_[bx.ravel(), bz.ravel()]
    cw = np.abs(unfolded_field(bpts, np.array([probe.f0]), dl)[0])
    f = np.arange(0.2e6, 4.4e6, 20e3)          # Δf=20 kHz → 时间周期 50 μs，大于最长传播时间，无时域混叠
    f = f[probe.spectrum(f) > 1e-2]
    field = unfolded_field(bpts, f, dl) * probe.spectrum(f)[:, None]
    lof = np.array(FLAWS["#1 LOF"].center)
    t1 = (dl[:, None] + tof(probe, wedge, part, lof[None])).min()
    snaps = [(t, np.real(np.exp(-2j * np.pi * f * t) @ field)) for t in (t1, t1 + 9e-6)]
    print(f"beam field: {time.perf_counter() - tic:.1f} s")

    fig, axs = plt.subplots(1, 3, figsize=(15, 4.6), constrained_layout=True)
    show(axs[0], cw.reshape(bx.shape), bx, bz, "CW |v| at f0, 60° SV steering (dB)")
    for ax, (t, s) in zip(axs[1:], snaps):
        s = s.reshape(bx.shape)
        ax.pcolormesh(bx * 1e3, bz * 1e3, s / np.abs(s).max(), cmap="seismic", vmin=-1, vmax=1, shading="auto")
        overlay(ax)
        ax.set_title(f"transient snapshot t = {t * 1e6:.1f} μs", fontsize=9)
    fig.savefig(OUT / "beam.png", dpi=130)

    # ---------- 2. FMC 正演：缺陷 + 晶粒噪声 + 电子噪声 + 衰减 ----------
    tic = time.perf_counter()
    rng = np.random.default_rng(0)
    G = 2500
    grains = (np.c_[rng.uniform(-45e-3, 25e-3, G), rng.uniform(0.3e-3, T - 0.3e-3, G)], 2e-3)
    rf = simulate_fmc(probe, wedge, part, T, list(FLAWS.values()), MODE, FS, NT, grains=grains, snr_db=35)
    print(f"FMC forward ({probe.n_el}x{probe.n_el}x{NT}, {G} grains): {time.perf_counter() - tic:.1f} s")

    # ---------- 3. 多种成像算法 ----------
    tic = time.perf_counter()
    tau = tof(probe, wedge, part, PTS, MODE)
    print(f"Fermat TOF table ({tau.size / 1e6:.1f} M rays): {time.perf_counter() - tic:.1f} s")
    angles = np.arange(40, 71, 1.0)
    results = {}
    tic = time.perf_counter()
    SX, SZ, simg = sscan(rf, FS, probe, wedge, part, angles, MODE, depth=15e-3, z_max=2 * T)
    results["S-scan 40-70°, focus 15 mm"] = (simg, SX, SZ, time.perf_counter() - tic)
    jobs = {
        "SAFT": lambda: tfm(rf, FS, tau, saft=True),
        "TFM": lambda: tfm(rf, FS, tau),
        "TFM × CF": lambda: tfm(rf, FS, tau, weight="cf"),
        "TFM × SCF": lambda: tfm(rf, FS, tau, weight="scf"),
        "PWI 11 angles": lambda: pwi(rf, FS, tau, np.array(
            [focal_law(probe, wedge, part, a, MODE) for a in np.linspace(40, 70, 11)])),
    }
    for name, job in jobs.items():
        tic = time.perf_counter()
        img = job().reshape(GX.shape)
        results[name] = (img, GX, GZ, time.perf_counter() - tic)

    fig, axs = plt.subplots(2, 3, figsize=(15, 9), constrained_layout=True)
    print(f"\n{'method':28s} {'time/s':>7s} {'SNR(LOF)/dB':>12s} {'SNR(pore)/dB':>13s}")
    for ax, (name, (img, X, Z, dt)) in zip(axs.ravel(), results.items()):
        m = show(ax, img, X, Z, name)
        print(f"{name:28s} {dt:7.2f} {snr_db(img, X, Z, lof):12.1f} "
              f"{snr_db(img, X, Z, np.array(FLAWS['#4 pore'].center)):13.1f}")
    fig.colorbar(m, ax=axs, shrink=0.6, label="dB")
    fig.savefig(OUT / "imaging.png", dpi=130)
    print(f"\nfigures -> {OUT}")


if __name__ == "__main__":
    main()
