"""合成自洽的「平底孔块组」标定数据集（契约 v2）→ fit → validate → publish，写出 contracts/calibration/golden/ 的黄金样例。

  .venv\\Scripts\\python.exe examples\\make_golden_calibration.py [输出目录]

数据和拟合用同一个正演模型，所以黄金档案回放它自己的参考孔应落在 0 dB 附近（scope_evidence.fit_results），留出孔在门限里；
它验证的是契约、算法和代码通路，不说明模型与真机相符。数据文件（.npy + .txt）不随样例入库，清单里的 SHA-256 是这次生成的真实值。
build() 也给 tests/test_calib_v2.py 用（target="B"：参考块是材料 A、目标件是另一批材料 B）。

场景（通用机制，不对应任何具体试块）：16 阵元 5 MHz 接触式纵波、阵元长 10 mm、25 MHz 采样、未知整链谱（幅度起伏 + 相位失真）、
系统零点 0.12 µs、手册声速比真值高 0.34 %。全部采集都是延迟开窗（首样本时刻 > 0）。
  参考块 A0–A2：Φ3 平底孔深 20 / 35 / 50 mm，孔后 10 mm 有台阶面，声轴到侧壁 12 mm。每块两种采集：
    高增益 +30 dB 采平底孔（门外后方的台阶面削波——门内不削波就不拒收；最早侧壁波的延迟副本落在护栏线之后）、
    低增益 −6 dB 采台阶面（只用到时：和平底孔到时一起回归声速与系统零点）。A0 是参考孔，另重耦合 2 次（±0.3 dB）。
  系统体检：台阶面回波三档增益（−12 / −6 / 0 dB）查线性；同一回波两个采集窗起点（差 1 µs）查对时；原地重复帧求各档噪底。
  目标件：target="A"（同批一步标定，黄金样例）留出孔是又一块 A 上 Φ2 深 42 mm；
          target="B"（另一批材料：声速、衰减都不同）底波 T = 60 mm 重耦合 3 次（声速 + 单次底波绝对法衰减），留出孔 Φ2 深 45 mm。
"""
import hashlib
import json
import sys
from dataclasses import asdict, fields
from pathlib import Path

import numpy as np

from undt import undtcal
from undt.expcal import backwall_fmc
from undt.forward import simulate_fmc, tx_sum
from undt.materials import Material
from undt.probe import CalibratedProbe, WedgeArray
from undt.scatter import DiscFBH

FS, T_ZERO, FULL = 25e6, 0.12e-6, 8191            # mini / max 的 FMC 是 14 位
PROBE = WedgeArray(n_el=16, pitch=0.6e-3, width=0.5e-3, f0=5e6, bw=0.7, wedge_deg=0.0, height=0.0, x_center=0.0, elevation=10e-3)
HANDBOOK = Material("steel", 7850.0, 5920.0, 3240.0, att_l=0.01, f_ref=5e6, att_n=2.0)
TRUE = dict(A=Material("steel-A", 7850.0, 5900.0, 3230.0, att_l=0.02, f_ref=5e6, att_n=2.0),
            B=Material("steel-B", 7850.0, 5850.0, 3200.0, att_l=0.035, f_ref=5e6, att_n=2.0))
DEPTHS, STEP, SIDE, T_B = (20e-3, 35e-3, 50e-3), 10e-3, 12e-3, 60e-3
G_HI, G_LO, SIGMA_IN = 30.0, -6.0, 0.15           # 输入端噪声 0.15 计数 @ 0 dB


def true_probe():
    """真机的整链谱：名义高斯谱 × 幅度起伏 × 相位失真（拟合不知道它）。"""
    f = np.linspace(0, FS / 2, 501)
    s = PROBE.spectrum(f) * (1 + 0.3 * np.cos(2 * np.pi * f * 0.35e-6)) * np.exp(0.8j * np.sin(2 * np.pi * f * 0.2e-6))
    return CalibratedProbe(**{k.name: getattr(PROBE, k.name) for k in fields(WedgeArray)}, f_cal=f, s_cal=s)


def write_npy(path, counts, t_first, tx=(0, 1, 1)):
    """counts (发射, 接收, 采样) int16 → PaStudio / TpacGrab 的 .npy（[接收][发射][采样]）+ 同名 .txt 文本头；tx = CTFM 发射计划。"""
    shots, rx, ns = counts.shape
    np.save(path, np.ascontiguousarray(counts.transpose(1, 0, 2)))
    lines = ["# 合成数据（examples/make_golden_calibration.py）", "format_version=1", "scan_kind=contact_ctfm", f"data={path.name}",
             "dtype=int16", f"rx={rx}", f"angles={shots}", f"samples={ns}", f"fs_hz={FS!r}", f"t0_s={t_first!r}", f"dt_s={1 / FS!r}",
             "bit_size=Bits16", "fmc=1", "seq=0", "hardware=OEMPAmax", "serial=SYNTH", "simulated=1", f"pitch_m={PROBE.pitch!r}",
             f"tx_first={tx[0]}", f"tx_count={tx[1]}", "time_zero_s=0.0", "mode=ctfm", f"tfm_step={tx[2]}"]
    path.with_suffix(".txt").write_text("\r\n".join(lines) + "\r\n", encoding="utf-8")


def build(d, target="A", seed=7, holdout_tx=None):
    """在目录 d 里写数据文件和清单，返回清单路径。holdout_tx = (first, count, step)：留出孔改用 CTFM 分组发射采（engine/SPEC.md §13：
    每次发射 = 组内单阵元行之和，电子噪声每次发射一份），记录的 tx_rx_map = ctfm_group；它是最后一组采集，前面的数据逐位不变。"""
    d = Path(d)
    rng, st = np.random.default_rng(seed), true_probe()
    records, groups, obs = [], [], []

    def window(t_a, t_b):                              # 采样格上的采集窗 (t0, n_t)
        t0 = float(np.floor(t_a * FS) / FS)
        return t0, int(np.ceil((t_b - t0) * FS / 64)) * 64

    def block(mat, z, dia, t0, n_t, step=True):        # 一块平底孔试块的确定性回波：孔 + 最早侧壁波的副本 + 台阶面
        part = TRUE[mat]
        x = simulate_fmc(st, None, part, None, [DiscFBH((0.0, z), dia)], "L", FS, n_t, t0=t0)
        k = int(round((np.hypot(z, 2 * SIDE) - z) / part.cl * FS))
        x[..., k:] += 0.3 * x[..., :n_t - k].copy()    # 侧壁波只在护栏线之后；引擎不建模，这里造一个模型外的到达波
        return x + (backwall_fmc(st, None, part, z + STEP, "L", FS, n_t, t0, (1,)) if step else 0)

    ref = block("A", DEPTHS[0], 3e-3, *window(2 * DEPTHS[0] / 5900 - 3e-6, 2 * (DEPTHS[0] + STEP) / 5900 + 3e-6))
    k_count = 4000 / (np.abs(ref[..., :110]).max() * 10 ** (G_HI / 20))   # 最浅的孔在 +30 dB 下约 4000 计数，孔后的台阶面削波

    def acq(name, x, t0, gain, mat, specimen, mount="m0", frames=1, couple=0.0, tx=None):
        groups.append(dict(group_id=name, specimen_id=specimen, material_id=mat, mount_id=mount, position_id="center"))
        g = 10 ** ((gain + couple) / 20)
        if tx is not None:
            x = tx_sum(x, tx)                          # 线性模型：同时发 = 组内单发之和；噪声在下面按每次发射加一份
        for i in range(frames):
            c = np.clip(np.round((x * k_count + SIGMA_IN * rng.standard_normal(x.shape)) * g), -FULL, FULL).astype(np.int16)
            p = d / f"{name}_{i}.npy"
            write_npy(p, c, t0 + T_ZERO, tx or (0, 1, 1))
            records.append(dict(record_id=p.stem, group_id=name, path=p.name, sha256=hashlib.sha256(p.read_bytes()).hexdigest(),
                                format="pastudio_npy", format_version=1, frames=[0, 0], encoding=dict(dtype="int16", effective_bits=14),
                                axis_order="pastudio",
                                tx_rx_map=dict(kind="ctfm_single_element", tx_first=0) if tx is None else
                                dict(kind="ctfm_group", tx_first=tx[0], tx_count=tx[1], step=tx[2]), fs_hz=FS,
                                t_first_sample_s=t0 + T_ZERO, gain_analog_db=dict(value_db=gain, source="file_header"),
                                gain_digital_db=dict(value_db=0.0, source="file_header"), filter="none", tcg_on_rf=False,
                                averaging=dict(count=1, mode="none")))

    def ob(oid, fid, role, split, gid, feature, **kw):
        obs.append(dict(observation_id=oid, feature_id=fid, role=role, split=split, group_id=gid, feature=feature, **kw))

    def fbh(z, dia):
        return dict(kind="fbh", center_m=[0.0, z], diameter_m=dia, sidewall_e_m=SIDE)

    for k, z in enumerate(DEPTHS):                      # 参考块 A0–A2
        t0, n_t = window(2 * z / 5900 - 3e-6, 2 * (z + STEP) / 5900 + 3e-6)
        x = block("A", z, 3e-3, t0, n_t)
        acq(f"A{k}-fbh", x, t0, G_HI, "A", f"A{k}", frames=2)
        acq(f"A{k}-step", x, t0, G_LO, "A", f"A{k}", frames=2 if k == 0 else 1)
        ob(f"o-A{k}-att", f"A{k}-fbh", "attenuation", "fit", f"A{k}-fbh", fbh(z, 3e-3))
        ob(f"o-A{k}-vf", f"A{k}-fbh-t", "velocity", "fit", f"A{k}-fbh", fbh(z, 3e-3))
        ob(f"o-A{k}-vs", f"A{k}-step-t", "velocity", "fit", f"A{k}-step", dict(kind="plane", depth_m=z + STEP))
        if k == 0:
            # 参考孔带显式门：只留孔的回波（门不切进回波本身），后面的侧壁波、台阶面都在门外；别的孔用自动门
            ob("o-ref", "A0-ref", "reference", "fit", "A0-fbh", fbh(z, 3e-3), gate_s=[2 * z / HANDBOOK.cl - 0.5e-6, 2 * z / HANDBOOK.cl + 0.9e-6])
            for m in (1, 2):                            # 参考孔重耦合
                acq(f"A0-fbh-m{m}", x, t0, G_HI, "A", "A0", f"m{m}", couple=rng.normal(0, 0.3))
                ob(f"o-ref-m{m}", "A0-ref", "reference", "fit", f"A0-fbh-m{m}", fbh(z, 3e-3), repeat="remount")
            # 系统体检：噪底（两档增益的原地重复帧）、增益线性（台阶面回波三档）、延迟窗对时（窗起点差 1 µs）
            ob("o-noise-hi", "noise-hi", "noise", "qc", "A0-fbh", dict(kind="echo"), gate_s=[t0 + T_ZERO, t0 + T_ZERO + 2e-6])
            ob("o-noise-lo", "noise-lo", "noise", "qc", "A0-step", dict(kind="echo"), gate_s=[t0 + T_ZERO, t0 + T_ZERO + 2e-6])
            step = dict(kind="plane", depth_m=z + STEP)
            for g in (-12.0, 0.0):
                acq(f"lin{g:+.0f}", x, t0, g, "A", "A0")
                ob(f"o-lin{g:+.0f}", "lin", "linearity", "qc", f"lin{g:+.0f}", step)
            ob("o-lin-6", "lin", "linearity", "qc", "A0-step", step, records=["A0-step_0"])
            acq("tim", block("A", z, 3e-3, t0 + 1e-6, n_t), t0 + 1e-6, G_LO, "A", "A0")
            ob("o-tim-a", "tim", "timing", "qc", "A0-step", step, records=["A0-step_0"])
            ob("o-tim-b", "tim", "timing", "qc", "tim", step)
    mats = [dict(material_id="A", batch="heat-A", nominal=asdict(HANDBOOK))]
    setup = dict(profile_id=f"golden-blocks-{target}", system_id="16el-5MHz-contact@synthetic", probe_id="16el-5MHz-contact",
                 instrument="synthetic", excitation="synthetic", probe=asdict(PROBE), wedge=None, mode="L", ref_gain_db=G_HI,
                 reference_material_id="A", fix_n=2.0, reading=dict(step_m=0.2e-3))
    if target == "A":                                   # 同批：留出孔在又一块 A 上
        z = 42e-3
        t0, n_t = window(2 * z / 5900 - 3e-6, 2 * z / 5900 + 3e-6)
        acq("A3-fbh", block("A", z, 2e-3, t0, n_t, step=False), t0, G_HI + 6, "A", "A3", frames=2, tx=holdout_tx)
        ob("o-hold", "A3-fbh", "hole", "holdout", "A3-fbh", fbh(z, 2e-3))
    else:                                               # 另一批材料：底波重耦合 3 次（声速 + 单次底波绝对法），留出孔
        mats.append(dict(material_id="B", batch="heat-B", nominal=asdict(HANDBOOK)))
        setup["target_material_id"] = "B"
        t0, n_t = window(2 * T_B / 5900 - 3e-6, 2 * T_B / 5900 + 3e-6)
        bw = backwall_fmc(st, None, TRUE["B"], T_B, "L", FS, n_t, t0, (1,))
        for m in range(3):
            acq(f"B-bw-m{m}", bw, t0, G_LO, "B", "B", f"m{m}", couple=rng.normal(0, 0.3))
            kw = dict(repeat="remount") if m else {}
            ob(f"o-B-bw-m{m}", "B-bw", "attenuation", "fit", f"B-bw-m{m}", dict(kind="backwall", thickness_m=T_B, orders=[1]), **kw)
            ob(f"o-B-v-m{m}", "B-bw-t", "velocity", "fit", f"B-bw-m{m}", dict(kind="backwall", thickness_m=T_B), **kw)
        z = 45e-3
        t0, n_t = window(2 * z / 5900 - 3e-6, 2 * z / 5900 + 3e-6)
        acq("B-hold", block("B", z, 2e-3, t0, n_t, step=False), t0, G_HI + 6, "B", "B", "m9", frames=2, tx=holdout_tx)
        ob("o-hold", "B-fbh", "hole", "holdout", "B-hold", fbh(z, 2e-3))
    man = d / "blocks.undtset.json"
    man.write_text(json.dumps(dict(schema_version="undtset/2", dataset_id=f"golden-blocks-{target}",
                                   description="合成自洽的平底孔块组（examples/make_golden_calibration.py）；数据文件不随样例入库。",
                                   setup=setup, materials=mats, records=records, acquisition_groups=groups, observations=obs),
                              ensure_ascii=False, indent=1), encoding="utf-8")
    return man


def run(d, target="A", **kw):
    """build → fit → validate → publish，返回 (清单路径, 快照, 盲测报告, 档案)。"""
    man = build(d, target, **kw)
    snap, _ = undtcal.fit(man)
    v = undtcal.validate(snap, man)
    return man, snap, v, undtcal.publish(snap, v)


if __name__ == "__main__":
    import tempfile
    out = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(tempfile.mkdtemp(prefix="undt_golden_"))
    out.mkdir(parents=True, exist_ok=True)
    man, snap, v, doc = run(out)
    gold = undtcal.CONTRACTS / "golden"
    (gold / "minimal.undtset.json").write_text(man.read_text(encoding="utf-8"), encoding="utf-8")
    (gold / "minimal.undtcal.json").write_text(json.dumps(doc, ensure_ascii=False, indent=1), encoding="utf-8")
    ref = next(r for r in doc["scope_evidence"]["fit_results"] if r["observation_id"] == "o-ref")
    print(f"数据在 {out}；黄金样例写到 {gold}：status = {doc['identity']['status']}，参考孔自回放 {ref['error_db']:+.3f} dB，"
          f"留出孔 {v['rows'][0]['error_db']:+.3f} dB（门限 {v['rows'][0]['tolerance_db']:.2f} dB）")
