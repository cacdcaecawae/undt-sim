"""规程第一步（材料参数标定）端到端演示：1340 试块，测试 3（横波衰减）+ 测试 4（晶粒噪声）。

RECORD = None 时：还没有实测数据，先用本模型按已知真值生成一份记录表，再走一遍标定，看能否把真值反推回来。
  这只验证算法和代码通路，不说明模型和实际相符（生成数据和拟合用的是同一个模型）。
拿到实测数据后：把 RECORD 改成实测记录表路径（格式见 examples/block1340_template.csv），PROBE 改成实际探头参数，
  CL、CT 改成测试 2 的结果。
运行：.venv\\Scripts\\python.exe examples\\calib_block1340.py   （约 15 分钟，大部分时间在算晶粒噪声）
输出：outputs/calib_block1340.png、outputs/block1340_synthetic.csv（合成记录表）
"""
import csv
from pathlib import Path

import matplotlib
import numpy as np
from scipy.interpolate import CubicSpline

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402

from undt.calib import (BLOCK1340, Z_TABLE, block1340_probe, calibrate_block1340, grain_noise,  # noqa: E402
                        hole_geometry, hole_peaks, read_record, steel)
from undt.materials import REXOLITE  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "outputs"
RECORD = None                                                    # 实测记录表路径；None = 合成数据
PROBE = dict(pitch=1.0e-3, width=0.9e-3, elevation=15e-3)        # 规程没给，占位值，必须按探头资料改
CL, CT, N_EXP = 5900.0, 3230.0, 2.0                              # 测试 2 结果；衰减频率指数（规程测不了，用模型值）
TRUE_ALPHA, TRUE_NOISE_DB, C_INSTR = 0.025, -30.0, 100.0         # 合成数据的真值：α、孔 50 处噪声比孔低多少、仪器常数
COLS = ["depth_mm", "line", "amp", "gain_dB", "noise", "noise_gain_dB", "z_image_mm", "file"]


def write_csv(path, rows):
    with open(path, "w", encoding="utf-8", newline="") as f:
        w = csv.DictWriter(f, COLS)
        w.writeheader()
        w.writerows(rows)


def synthetic(probe, wedge):
    """用模型按真值生成记录表：孔读数加 0.5 dB 读数离散，噪声用和拟合不同的随机种子。"""
    rng = np.random.default_rng(7)
    alphas = np.arange(0, 0.1001, 0.005)
    M, pos = hole_peaks(probe, wedge, steel(CL, CT, 0.0, N_EXP), hole_geometry(), alphas)
    Ma = CubicSpline(alphas, M, axis=1)(TRUE_ALPHA)
    part = steel(CL, CT, TRUE_ALPHA, N_EXP)
    noise = {d: grain_noise(probe, wedge, part, pos[i], 1.0, (10, 11, 12)) - Ma[i]
             for i, (d, _, _) in enumerate(BLOCK1340) if d != 10}   # 噪声相对孔峰值，η=1
    eta_db = TRUE_NOISE_DB - noise[50].mean()                         # 让孔 50 处噪声比孔低 30 dB（规程表 5-1 约加 31 dB 读噪声）
    rows = []
    for i, (d, _, _) in enumerate(BLOCK1340):
        for line in (1, 2, 3):
            r = Ma[i] + C_INSTR + rng.normal(0, 0.5)
            g = np.ceil(20 * np.log10(65) - r)
            row = dict(depth_mm=d, line=line, amp=f"{10 ** ((r + g) / 20):.2f}", gain_dB=g, noise="", noise_gain_dB="",
                       z_image_mm=f"{pos[i, 1] * 1e3 + rng.normal(0, 0.3):.1f}", file="synthetic")
            if d != 10:
                n_abs = Ma[i] + C_INSTR + noise[d][line - 1] + eta_db
                gn = np.ceil(20 * np.log10(35) - n_abs)
                row.update(noise=f"{10 ** ((n_abs + gn) / 20):.2f}", noise_gain_dB=gn)
            rows.append(row)
    return rows, 10 ** (eta_db / 10)


def main():
    OUT.mkdir(exist_ok=True)
    write_csv(ROOT / "examples" / "block1340_template.csv",
              [dict(depth_mm=d, line=line) for d, _, _ in BLOCK1340 for line in (1, 2, 3)])
    probe, wedge = block1340_probe(**PROBE), REXOLITE
    eta_true = None
    if RECORD is None:
        rows, eta_true = synthetic(probe, wedge)
        write_csv(OUT / "block1340_synthetic.csv", rows)
        rows = read_record(OUT / "block1340_synthetic.csv")
    else:
        rows = read_record(RECORD)
    res = calibrate_block1340(rows, CL, CT, probe, wedge, n=N_EXP)

    print("\n—— 模型峰值深度 vs 规程表 5-1（几何核对）——")
    print("  ".join(f"{d}:{z * 1e3:.1f}/{zt}" for (d, _, _), z, zt in zip(BLOCK1340, res["pos"][:, 1], Z_TABLE)))
    print("\n—— 判据 ——")
    for name, ok, msg in res["checks"]:
        print(f"[{'合格' if ok else '不合格'}] {name}：{msg}")
    print("\n—— 仿真用参数 ——")
    print(f"cL = {CL:.0f} m/s, cT = {CT:.0f} m/s")
    print(f"αT = {res['alpha_t']:.4f} ± {res['sigma']:.4f} dB/mm @ 2 MHz（频率指数 n = {N_EXP} 为假设值）"
          + (f"   真值 {TRUE_ALPHA}" if eta_true else ""))
    print(f"η  = {10 * np.log10(res['eta']):.2f} dB（2D 晶粒散射强度，2 MHz）"
          + (f"   真值 {10 * np.log10(eta_true):.2f} dB" if eta_true else ""))
    print("用法：steel(cL, cT, αT, n) 作工件；晶粒取任意面密度 ρ，强度 sqrt(η/ρ) 传给 simulate_fmc(grains=...)")

    d = np.array([float(r["depth_mm"]) for r in rows])
    R = np.array([20 * np.log10(float(r["amp"])) - float(r["gain_dB"]) for r in rows])
    sp = CubicSpline(res["alphas"], res["M"], axis=1)
    fig, (a1, a2) = plt.subplots(1, 2, figsize=(13, 4.5), constrained_layout=True)
    a1.plot(d, R - res["att"]["C"], "ko", ms=3, label="readings − C")
    a1.plot(res["depths"], sp(res["alpha_t"]), "b-", label=f"model, αT = {res['alpha_t']:.4f} dB/mm")
    a1.plot(res["depths"], sp(0.0), "b--", lw=0.8, label="model, αT = 0")
    a1.set_xlabel("hole depth (mm)")
    a1.set_ylabel("TFM peak (dB)")
    a1.legend()
    ed = res["noise"]["eta_db"]
    med = 10 * np.log10(res["eta"])
    a2.plot(list(ed), list(ed.values()), "rs")
    a2.axhline(med, color="k")
    a2.axhspan(med - 3, med + 3, color="0.9")
    a2.set_xlabel("hole depth (mm)")
    a2.set_ylabel("η from noise (dB)")
    a2.set_title("flat = model's noise-vs-depth law is right (insensitive to αT)", fontsize=9)
    fig.savefig(OUT / "calib_block1340.png", dpi=120)
    print(f"\nfigure -> {OUT / 'calib_block1340.png'}")


if __name__ == "__main__":
    main()
