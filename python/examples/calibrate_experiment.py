"""用 PaStudio 导出的实测文件跑通四步实验标定（undt.expcal.calibrate_environment），打印能直接喂正演的参数。

数据目录里要有（文件名、增益在 FILES 里改；.mat / .npy / .bin 都行，.npy、.bin 旁边要有同名 .txt 文本头）：
  air       探头对空气（无工件、无耦合剂），高增益，采集窗 ≥ 100 µs
  backwall  平底试块（厚 T），含第 1、2 次底面回波
  ref       试块上参考横通孔 REF 所在位置：标 S(f)、η 都用它
  bg1, bg2  同一试块挪开探头、无缺陷处（ROI 相对探头不变）：η 的背景统计，没有就删掉
单帧文件不记硬件增益：FILES 里每个文件的增益必须照仪器设置填，算法按它把各次采集换到参考增益 REF_GAIN_DB。
探头、楔块、材料：.mat 带 sim_params 时 load_pastudio 自动读（d.probe、d.wedge、d.part）；.npy/.txt 头不全，按下面的常量填。
下面的常量是 tests/test_exp_calib.py 合成实验室的配置（16 阵元 5 MHz 接触式纵波、30 mm 钢板），换成你的探头和试块。
运行：.venv\\Scripts\\python.exe examples\\calibrate_experiment.py 数据目录
这是快速试算。正式标定（v3：原地重复帧噪底、解盲前冻结、留出盲测、自包含档案）把采集写进 .undtset.json 清单，走三步 CLI：
  python -m undt.expcal fit 清单.undtset.json -o 快照.json；validate 快照.json 清单.undtset.json -o 盲测.json；
  publish 快照.json 盲测.json -o 档案.undtcal.json（清单格式见 contracts/calibration/undtset.schema.json 和 golden/ 样例）。
"""
import sys
from pathlib import Path

import numpy as np

from undt.calib import calibrate_environment
from undt.data import load_pastudio
from undt.materials import Material, speckle_grains  # noqa: F401  （输出示例里用）
from undt.probe import WedgeArray
from undt.scatter import SDH

FILES = dict(air=("air.npy", 18.0), backwall=("backwall.npy", -6.0), ref=("ref.npy", 0.0), bg1=("bg1.npy", 0.0),
             bg2=("bg2.npy", 0.0))                                   # 文件名、采集增益 dB
REF_GAIN_DB = 0.0
PROBE = WedgeArray(n_el=16, pitch=0.6e-3, width=0.5e-3, f0=5e6, bw=0.7, wedge_deg=0.0, height=0.0, x_center=0.0)
WEDGE = None                                                        # 接触式；带楔块时填楔块 Material（流体近似）
PART0 = Material("steel", 7850.0, 5920.0, 3240.0, f_ref=5e6, att_n=2.0)   # 声速已知（规程测试 2），衰减待标
MODE, T = "L", 30e-3
REF = SDH((9e-3, 18e-3), 1e-3)                                      # 参考孔：中心 (x, z)、半径，m
ROIS = [(-9e-3, 4e-3, 4e-3, 14e-3), (-9e-3, 4e-3, 15e-3, 26e-3)]    # 无缺陷母材框 (x0, x1, z0, z1)：离孔 3–4 个分辨宽度、离底面 > 2λ


def main(folder):
    d = {k: load_pastudio(str(folder / name), gain_db=g) for k, (name, g) in FILES.items() if (folder / name).exists()}
    for k, v in d.items():
        for w in v.meta["warnings"]:
            print(f"[{k}] {w}")
    probe = d["ref"].probe or PROBE
    wedge = d["ref"].wedge if d["ref"].probe is not None else WEDGE
    part, probe, noise_rms, eta, rep = calibrate_environment(
        probe, wedge, PART0, MODE, air=d.get("air"), ref_gain_db=REF_GAIN_DB,
        backwall=dict(fmc=d["backwall"], T=T) if "backwall" in d else None,
        ref=(d["ref"], REF),
        grain=dict(fmc=d["ref"], ref_flaw=REF, noise_roi=ROIS, T=T, background=[d[k] for k in ("bg1", "bg2") if k in d]))
    if rep.noise:
        n = rep.noise
        print(f"① 电子噪声 {n.noise_rms:.4g}（参考增益 {REF_GAIN_DB:g} dB 下）、带内等效 {n.inband_noise_rms:.4g}、"
              f"谱平坦度 {n.flatness:.2f}、安静窗 {n.t_quiet[0] * 1e6:.1f}–{n.t_quiet[1] * 1e6:.1f} us、有效 {n.good.sum()} 道")
    for a in rep.attenuation:
        print(f"② {a.mode} 波衰减 {a.alpha_db_per_mm:.4f} ± {a.sigma_alpha:.4f} dB/mm @ {a.f_ref / 1e6:g} MHz，n = {a.att_n:.2f}"
              + (f" ± {a.sigma_n:.2f}" if a.sigma_n else f"（{a.n_status}）") + f"，R² = {a.r2:.3f}，{a.method}：{a.status}")
    if rep.probe is not None:
        f = np.linspace(0.5, 1.5, 5) * probe.f0
        print("③ 标定后系统函数 |S(f)|：" + "、".join(f"{x / 1e6:.2f} MHz {abs(s):.3g}" for x, s in zip(f, probe.spectrum(f))))
    if rep.grain:
        g = rep.grain
        if g.status == "clutter_contaminated":
            print("④ 背景里是跟着探头走的固定伪像（clutter_contaminated）：不报晶粒强度也不报上界")
        else:
            print(f"④ η_eff = {g.eta:.4g} 1/m（{'近似单侧上界' if g.noise_dominated else '95 % 区间'} "
                  f"{g.eta_ci[0]:.4g}–{g.eta_ci[1]:.4g}，{g.status}），图像域晶粒 / 随机噪声 {g.snr_grain_vs_elec_db:+.1f} dB")
    for w in rep.warnings:
        print("警告：" + w)
    print("正演：simulate_fmc(probe, wedge, part, T, flaws, MODE, fs, n_t, noise_rms=noise_rms, "
          "grains=speckle_grains(part, x_range, z_range, eta, MODE)) 即参考增益下的读数")
    return part, probe, noise_rms, eta, rep


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    main(Path(sys.argv[1]))
