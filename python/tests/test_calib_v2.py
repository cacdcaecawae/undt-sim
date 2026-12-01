"""契约 v2 的通用标定机制自检：合成的平底孔块组（examples/make_golden_calibration.py：参考块材料 A、目标件另一批材料 B）走
fit → validate → publish，核对三维圆盘平底孔、时间门与门内削波、声速 / 零点标定、system / material 解耦与复用、跨增益线性与延迟窗对时、
重耦合门限与先验 n。数据和拟合同一个正演模型：验证的是推导和代码通路，不说明模型与真机相符。"""
import copy
import json
from dataclasses import asdict, replace

import numpy as np
import pytest
from scipy.signal import hilbert

from examples.make_golden_calibration import DEPTHS, FS, G_HI, PROBE, SIGMA_IN, STEP, T_ZERO, TRUE, run
from undt import undtcal
from undt.data import FMCData
from undt.expcal import (_attenuated, _band_half, _bandpass, _bounce, _flaw_paths, _gate_slice, _peak_abs, _with_att, check_gain_linearity, check_window_timing,
                         estimate_rf_noise, fit_velocity, noise_at)
from undt.forward import simulate_fmc
from undt.materials import REXOLITE
from undt.probe import WedgeArray
from undt.scatter import FBH, DiscFBH


@pytest.fixture(scope="module")
def blocks(tmp_path_factory):
    d = tmp_path_factory.mktemp("blocks")
    man, snap, v, doc = run(d, "B")
    return dict(dir=d, man=man, snap=snap, v=v, doc=doc)


def test_two_material_calibration_closes_the_loop(blocks):
    snap, v, doc = blocks["snap"], blocks["v"], blocks["doc"]
    assert not undtcal.schema_errors(doc, undtcal.load_schema("undtcal")) and not undtcal.check_undtcal(doc)
    assert doc["identity"]["status"] == "validated" and doc["identity"]["schema_version"] == "undtcal/2"
    A, B, sysd = snap["materials"]["A"], snap["materials"]["B"], snap["system"]
    # ③ 声速、零点：孔和平面各一个零点；手册声速 5920 偏 0.34 %，标完在 0.3 % 里（6 点 20–60 mm 的 σ 约 0.2 %）
    assert A["velocity"]["status"] == B["velocity"]["status"] == "identified" and set(sysd["t_zero"]["value"]) == {"hole", "plane"}
    assert abs(A["velocity"]["c"] / TRUE["A"].cl - 1) < 3e-3 and abs(B["velocity"]["c"] / TRUE["B"].cl - 1) < 3e-3
    assert abs(A["velocity"]["c"] - TRUE["A"].cl) < 3 * A["velocity"]["sigma_c"] and B["velocity"]["sigma_c"] > 5   # 零点的 σ 传进了 σ_c
    # ④ 系统在参考块上标、材料各标各的：A 用三个深度的平底孔谱比法，B 用单次底波绝对法（重耦合 3 次平均）
    a, b = A["attenuation"][0], B["attenuation"][0]
    assert (a["method"], a["status"], b["method"], b["status"]) == ("spectral_ratio", "identified", "calibrated_single_echo", "identified")
    assert abs(a["alpha_db_per_mm"] / TRUE["A"].att_l - 1) < 0.1 and abs(b["alpha_db_per_mm"] / TRUE["B"].att_l - 1) < 0.1
    mat, cmp = doc["material"], doc["material"]["batch_comparison"]
    assert mat["material_id"] == "B" and mat["velocity"]["L"]["source"] == "fit" and mat["velocity"]["T"]["source"] == "handbook"
    assert cmp["verdict"] == "different" and cmp["delta_c_rel"] < -5e-3 and cmp["delta_alpha_rel"] > 0.5
    assert doc["system"]["amplitude_reference"]["material_id"] == "A" and doc["system"]["system_id"] == "16el-5MHz-contact@synthetic"
    # ① 平底孔按三维圆盘；参考孔自回放在 0 dB 附近，重耦合各次散在 ±0.3 dB；盲孔（另一批材料、另一深度、Φ2）远好于手册基线
    fit = {r["observation_id"]: r["error_db"] for r in snap["fit_results"]}
    assert abs(fit["o-ref"]) < 0.15 and all(abs(e) < 0.6 for e in fit.values())
    hold = v["rows"][0]
    assert v["passed"] and v["beats_baseline"] and abs(hold["error_db"]) < 0.4 and abs(hold["baseline_error_db"]) > 1.5
    w = hold["waveform"]
    env = [np.abs(hilbert(w[k])) for k in ("measured", "predicted")]
    # 包络对得上；射频相位对声速很敏感（B 的声速差 0.16 % 在 90 mm 声程上就是 25 ns = 45°），所以射频相关只要求同号
    assert np.corrcoef(*env)[0, 1] > 0.97 and np.corrcoef(w["measured"], w["predicted"])[0, 1] > 0.5
    assert "waveform" not in doc["scope_evidence"]["results"][0]
    # ⑥ 门限 = max(下限, k·重耦合散差)：参考孔 3 次 + 底波 3 次的散差约 0.3 dB，门限落在下限上
    acc = doc["scope_evidence"]["acceptance"]
    assert 0.1 < acc["remount_sd_db"] < 0.6 and acc["remount_dof"] == 4
    assert (acc["fit_tolerance_db"], acc["hole_amplitude_db"], hold["tolerance_db"]) == (2.0, 3.0, 3.0)
    se = doc["scope_evidence"]
    assert se["flaw_size_m"] == [2e-3, 3e-3] and se["flaw_types"] == ["backwall", "fbh"] and se["path_m"][0] == pytest.approx(0.04)
    # 验证域：fit 只看训练集（Φ3 孔），通过的 Φ2 盲孔由 validate 报、publish 并进去；不给盲测报告就不扩
    assert snap["scope"]["flaw_size_m"] == [3e-3, 3e-3] and v["scope"]["flaw_size_m"] == [2e-3, 2e-3]
    assert undtcal.publish(snap)["scope_evidence"]["flaw_size_m"] == [3e-3, 3e-3]
    # 通过盲测的发射方式：单阵元全矩阵的盲孔 → {1, 1}；没有盲测报告就没有
    assert se["tx_plans"] == [dict(count=1, step=1)] and undtcal.publish(snap)["scope_evidence"]["tx_plans"] == []
    # S_cal 用的参考材料衰减有独立观测（三个深度的平底孔谱比法），B 的单次底波绝对法照样 identified
    ra = doc["system"]["amplitude_reference"]["attenuation"]
    assert (ra["method"], ra["status"], ra["independent"]) == ("spectral_ratio", "identified", True) and ra["path_m"] == pytest.approx(0.04, rel=0.01)
    # ⑤ 各增益档噪底、增益线性、延迟窗对时
    # 噪底只用 gate_s 里的样点：−6 dB 档输入端噪声 0.075 LSB，门里（静区）的帧间差分全是 0，量化分辨不了，这档不进表、消息写原因
    # （以前整条记录都算，回波处的量化抖动被当成了随机噪声）
    nz = doc["system"]["noise"]["by_gain"]
    assert [r["gain_db"] for r in nz] == [G_HI] and abs(nz[0]["rms"] / (SIGMA_IN * 10 ** (G_HI / 20)) - 1) < 0.05
    assert any("o-noise-lo" in w and "不到 1 LSB" in w for w in snap["warnings"])
    lin, tim = doc["system"]["checks"]["gain_linearity"], doc["system"]["checks"]["window_timing"]
    assert lin["passed"] and all(abs(s["error_db"]) < 0.1 and abs(s["lag_samples"]) < 0.1 for s in lin["steps"])
    assert tim["passed"] and abs(tim["lag_samples"]) < 0.2 and tim["t_first_sample_s"][1] - tim["t_first_sample_s"][0] == pytest.approx(1e-6)
    # ② 门外（台阶面）削波不拒收：高增益文件里确实有满刻度样点；全部记录都是延迟开窗（首样本时刻 > 0）
    man = json.loads(blocks["man"].read_text(encoding="utf-8"))
    assert np.abs(np.load(blocks["dir"] / "A0-fbh_0.npy")).max() == 8191 and min(r["t_first_sample_s"] for r in man["records"]) > 3e-6


def test_ctfm_holdout_is_predicted_from_grouped_single_element_model(blocks, tmp_path):
    """留出盲孔用 CTFM 分组发射采（16 阵元、每次 4 个、步进 2 → 7 次发射，engine/SPEC.md §13；桌面端向导的端到端用例）：
    文件是 TpacGrab 的排布 [接收 16][发射 7][采样]，记录 tx_rx_map = ctfm_group。拟合只用单阵元全矩阵，validate 用冻结参数正演单阵元模型、
    按组相加（不加噪声）再用 CTFM 的读法（发射腿按孔径中心的点源）读；误差和同一盲孔用单阵元采的差不到 0.1 dB，档案记下通过的发射方式。
    CTFM 记录不能进拟合 / 质控、不能当盲背景；清单写的发射方式和文件头对不上就拒收。"""
    man, snap, v, doc = run(tmp_path, "B", holdout_tx=(0, 4, 2))
    m = json.loads(man.read_text(encoding="utf-8"))
    rec = next(r for r in m["records"] if r["group_id"] == "B-hold")
    assert rec["tx_rx_map"] == dict(kind="ctfm_group", tx_first=0, tx_count=4, step=2) and np.load(tmp_path / rec["path"]).shape[:2] == (16, 7)
    hold, ref = v["rows"][0], blocks["v"]["rows"][0]
    assert doc["identity"]["status"] == "validated" and v["passed"] and v["beats_baseline"]
    assert abs(hold["error_db"]) < 0.4 and abs(hold["error_db"] - ref["error_db"]) < 0.1 and abs(hold["baseline_error_db"]) > 1.5
    env = [np.abs(hilbert(hold["waveform"][k])) for k in ("measured", "predicted")]
    assert np.corrcoef(*env)[0, 1] > 0.97
    assert doc["scope_evidence"]["tx_plans"] == [dict(count=4, step=2)] and v["scope_by_material"]["B"]["tx_plans"] == doc["scope_evidence"]["tx_plans"]
    assert not undtcal.schema_errors(doc, undtcal.load_schema("undtcal")) and not undtcal.check_undtcal(doc)

    def errs(fn):
        d = copy.deepcopy(m)
        fn(d)
        return undtcal.schema_errors(d, undtcal.load_schema("undtset")) + undtcal.check_undtset(d)

    assert not errs(lambda d: None)
    o = next(x for x in m["observations"] if x["group_id"] == "B-hold")
    assert any("只能用于留出盲孔" in e for e in errs(lambda d: d["observations"].append(dict(o, observation_id="o-fit", feature_id="f2", split="fit",
                                                                                          role="attenuation"))))
    assert any("只能用于留出盲孔" in e for e in errs(lambda d: d["observations"].append(
        dict(o, observation_id="o-bg", feature_id="f3", role="background", feature=dict(kind="roi", rois_m=[[-5e-3, 5e-3, 30e-3, 40e-3]])))))
    bad = lambda **kw: lambda d: next(r for r in d["records"] if r["group_id"] == "B-hold")["tx_rx_map"].update(kw)   # noqa: E731
    assert any("ctfm_group" in e for e in errs(bad(tx_count=17))) and any("ctfm_group" in e for e in errs(bad(tx_first=13)))
    assert any("发射方式不一样" in e for e in errs(bad(kind="ctfm_single_element")))      # 同一观测两帧一个单阵元、一个 CTFM
    with pytest.raises(ValueError, match="发射方式"):                                     # 清单说步进 3、文件是步进 2
        undtcal._load_record(dict(rec, tx_rx_map=dict(rec["tx_rx_map"], step=3)), tmp_path, {})


def test_frozen_system_is_reused_verbatim_for_another_material_and_other_n_priors(blocks):
    d, doc = blocks["dir"], blocks["doc"]
    cal = d / "blocks.undtcal.json"
    cal.write_text(json.dumps(doc, ensure_ascii=False), encoding="utf-8")
    m = json.loads(blocks["man"].read_text(encoding="utf-8"))
    g = {x["group_id"] for x in m["acquisition_groups"] if x["material_id"] == "B"}
    for k, key in (("acquisition_groups", "group_id"), ("records", "group_id"), ("observations", "group_id")):
        m[k] = [x for x in m[k] if x[key] in g]
    m["materials"] = [x for x in m["materials"] if x["material_id"] == "B"]
    m["setup"].pop("target_material_id")
    m["setup"]["reference_material_id"] = "B"
    only = d / "only-B.undtset.json"
    only.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
    with pytest.raises(ValueError, match="没有参考孔"):
        undtcal.fit(only)
    snap, _ = undtcal.fit(only, system=cal)                     # 只有目标件的数据 + 已发布的 system
    v = undtcal.validate(snap, only)
    doc2 = undtcal.publish(snap, v)
    assert doc2["system"] == doc["system"] and doc2["identity"]["status"] == "validated"      # system 节原样、哈希不变
    for a, b in ((doc2["material"]["velocity"]["L"], doc["material"]["velocity"]["L"]),
                 (doc2["material"]["modes"]["L"]["alpha_ref_np_per_m"], doc["material"]["modes"]["L"]["alpha_ref_np_per_m"])):
        assert a["value_used"] == pytest.approx(b["value_used"], rel=1e-9)
    assert doc2["material"]["batch_comparison"] is None and v["rows"][0]["error_db"] == pytest.approx(blocks["v"]["rows"][0]["error_db"], abs=1e-6)
    # 换探头就是换 system：不把旧实测谱挪过去
    m["setup"]["probe"]["pitch"] = 0.7e-3
    bad = d / "other-probe.undtset.json"
    bad.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
    with pytest.raises(ValueError, match="另一套系统"):
        undtcal.fit(bad, system=cal)
    # 换仪器、换激励、换探头上的另一段阵元、换楔块材料，都是另一套系统
    st = json.loads(only.read_text(encoding="utf-8"))["setup"]
    for k, x in (("instrument", "box-2"), ("excitation", "pulser-2"), ("first_element", 16)):
        with pytest.raises(ValueError, match="另一套系统"):
            undtcal._import_system(doc, dict(st, **{k: x}), PROBE)
    # 同型号的另一只探头（几何一样，只换 probe_id / system_id）：旧版照收，把这一只的实测谱挪给那一只；清单没写编号时只比几何
    for k, x in (("probe_id", "16el-5MHz-contact#2"), ("system_id", "16el-5MHz-contact#2@synthetic")):
        with pytest.raises(ValueError, match=k):
            undtcal._import_system(doc, dict(st, **{k: x}), PROBE)
    assert undtcal._import_system(doc, {k: x for k, x in st.items() if k not in ("probe_id", "system_id")}, PROBE)["source"] == "imported"
    wd = copy.deepcopy(doc)                                     # 楔块式的同一套 system：楔块材料也要一样（名字不算）
    wd["system"]["acquisition"]["wedge"] = asdict(REXOLITE)
    wd["system"] = undtcal._seal(wd["system"])
    assert undtcal._import_system(wd, dict(st, wedge=asdict(replace(REXOLITE, name="另一个名字"))), PROBE)["source"] == "imported"
    with pytest.raises(ValueError, match="楔块材料"):
        undtcal._import_system(wd, dict(st, wedge=asdict(replace(REXOLITE, cl=2400.0))), PROBE)
    # 先验 n 不写死 2：n = 1 / 4 各拟合一遍，档案照样合契约（value_used 是先验值）；f_ref 处的 α0 随 n 变（频带重心不在 f_ref 上），对照表把它摆出来
    t = undtcal.sensitivity(only, (1.0, 4.0), system=cal)
    a1, a4 = (r["attenuation"][0]["alpha_db_per_mm"] for r in t["rows"])
    assert [r["fix_n"] for r in t["rows"]] == [1.0, 4.0] and all(r["passed"] for r in t["rows"]) and a1 != a4 and 0.3 < a1 / a4 < 3
    n4 = undtcal.publish(undtcal.fit(only, system=cal, fix_n=4.0)[0])["material"]["modes"]["L"]["n"]
    assert n4 == dict(estimate=None, value_used=4.0, source="fixed_prior", status="fixed_prior", sigma=None)


def test_absolute_backwall_of_another_batch_is_apparent_only_without_independent_reference_attenuation(blocks):
    # 反例：两种材料、只有一块参考块（A0），参考材料上没有 ≥ 3 个深度的孔谱比、也没有阶梯底波。S_cal 按手册衰减标出来，
    # 手册值的误差被它吃进去；换批次 B 的单次底波绝对法就只是表观值，不能 identified、不能入材料库
    m = json.loads(blocks["man"].read_text(encoding="utf-8"))
    keep = lambda x: not x["group_id"].startswith(("A1", "A2"))                    # noqa: E731
    for k in ("acquisition_groups", "records"):
        m[k] = [x for x in m[k] if keep(x)]
    m["observations"] = [o for o in m["observations"] if keep(o) and not (o["role"] == "attenuation" and o["group_id"].startswith("A"))]
    man = blocks["dir"] / "one-ref-block.undtset.json"
    man.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
    snap, _ = undtcal.fit(man)
    ra, b = snap["system"]["reference"]["attenuation"], snap["materials"]["B"]["attenuation"][0]
    assert (ra["method"], ra["status"], ra["independent"]) == ("handbook", "fixed_prior", False)
    assert (b["method"], b["status"]) == ("calibrated_single_echo", "apparent_only") and any("没有独立观测" in w for w in snap["warnings"])
    doc = undtcal.publish(snap)
    L = doc["material"]["modes"]["L"]
    assert L["alpha_ref_np_per_m"]["status"] == "apparent_only" and not L["reusable"] and doc["material"]["status"] == "apparent_only"
    assert doc["system"]["amplitude_reference"]["attenuation"]["independent"] is False


def test_holdout_isolation_catches_relabeled_copied_and_reacquired_features():
    g = json.loads((undtcal.CONTRACTS / "golden" / "minimal.undtset.json").read_text(encoding="utf-8"))
    assert not undtcal.check_undtset(g)

    def errs(*obs, records=(), groups=()):
        d = copy.deepcopy(g)
        d["observations"] += list(obs)
        d["records"] += list(records)
        d["acquisition_groups"] += list(groups)
        return undtcal.check_undtset(d)

    # 同一帧、同一个门，换个 feature_id 冒充盲孔
    ref = next(o for o in g["observations"] if o["observation_id"] == "o-ref")
    assert any("o-fake" in e and "o-ref" in e for e in errs(dict(ref, observation_id="o-fake", feature_id="blind", role="hole", split="holdout")))
    # 同一帧里互不重叠的独立背景框：一个拟合、一个留出照样可以；框一相交就不行
    bg = dict(observation_id="o-bg", feature_id="bg-a", role="background", split="fit", group_id="A1-fbh",
              feature=dict(kind="roi", rois_m=[[-5e-3, 5e-3, 5e-3, 15e-3]]))
    blind_bg = dict(bg, observation_id="o-bg-hold", feature_id="bg-b", split="holdout", feature=dict(kind="roi", rois_m=[[-5e-3, 5e-3, 20e-3, 28e-3]]))
    assert not errs(bg, blind_bg)
    assert any("o-bg-hold" in e for e in errs(bg, dict(blind_bg, feature=dict(kind="roi", rois_m=[[-5e-3, 5e-3, 12e-3, 18e-3]]))))
    # 同样内容的文件换个记录号、另起一组（内容哈希认得出），重新采的同一个孔（同一试块同一位置）
    rec = next(r for r in g["records"] if r["group_id"] == "A1-fbh")
    grp = dict(group_id="copy", specimen_id="X", material_id="A", mount_id="mx", position_id="px")
    blind = dict(observation_id="o-blind", feature_id="blind-x", role="hole", split="holdout", group_id="copy",
                 feature=dict(kind="fbh", center_m=[0.0, 35e-3], diameter_m=2e-3))
    assert any("同一份数据" in e for e in errs(blind, records=[dict(rec, record_id="copy_0", group_id="copy")], groups=[grp]))
    again = dict(grp, group_id="again", specimen_id="A1", position_id="center")
    assert any("同一试块同一位置" in e for e in errs(dict(blind, group_id="again"), groups=[again],
                                                       records=[dict(rec, record_id="again_0", group_id="again", sha256="0" * 64)]))
    assert not errs(dict(blind, group_id="again", feature=dict(blind["feature"], center_m=[0.0, 25e-3])), groups=[again],
                    records=[dict(rec, record_id="again_0", group_id="again", sha256="0" * 64)])     # 同一位置的另一个孔：可以
    # 采集配置里的起始阵元要和 setup.first_element 一致
    d = copy.deepcopy(g)
    d["records"][0]["config"] = dict(element_offset=16)
    assert any("element_offset" in e for e in undtcal.check_undtset(d))


def test_echoes_overlapping_in_time_on_one_record_cannot_be_split_into_fit_and_holdout():
    # 同一条记录、都不加门：x = ±4 mm、z = 35 mm 的两个 Φ2 平底孔几何不相交，预测到时却重叠（各收发对 11.8–12.0 µs）——参考孔的
    # S(f) 拟合段里混进另一个孔（审查实测 S(f) 差 8.8 %，本机没复现），不能一个拟合一个盲测。旧版只比几何，零个错误
    g = json.loads((undtcal.CONTRACTS / "golden" / "minimal.undtset.json").read_text(encoding="utf-8"))
    hole = lambda fid, split, role, x, z: dict(observation_id=f"o-{fid}", feature_id=fid, role=role, split=split, group_id="A1-fbh",  # noqa: E731
                                               feature=dict(kind="fbh", center_m=[x, z], diameter_m=2e-3))
    d = copy.deepcopy(g)
    d["observations"] += [hole("x1", "fit", "velocity", -4e-3, 35e-3), hole("x2", "holdout", "hole", 4e-3, 35e-3)]
    assert any("o-x2" in e and "o-x1" in e for e in undtcal.check_undtset(d))
    # 同一条记录里到时分得开的回波照样可以（z = 8 mm：预测窗 1.0–4.8 µs，离 35 mm 的孔、45 mm 的台阶面都远）
    d = copy.deepcopy(g)
    d["observations"].append(hole("x3", "holdout", "hole", 0.0, 8e-3))
    assert not [e for e in undtcal.check_undtset(d) if "o-x3" in e]


def test_off_plane_disc_fbh_path_and_arrival_include_the_y_offset():
    # 离面平底孔：往返声程 2·√((L/2)² + dy²)，同 C# CalibrationProfile 判外推的写法；正上方 z = 25 mm、dy = 12 mm 是 55.4617 mm
    # （旧版写平面内的 50.00 mm，照原样回放 C# 判外推）。自动门的预测到时同样按三维距离（接触式正好是阵元到圆盘中心的直线）
    part, fe = TRUE["A"], dict(kind="fbh", center_m=[0.0, 25e-3], diameter_m=2e-3, y_center_m=12e-3)
    assert undtcal._extent(fe, PROBE, None, part, "L")[0][0] == pytest.approx(55.4617e-3, abs=1e-7)
    assert undtcal._extent(dict(fe, y_center_m=0.0), PROBE, None, part, "L")[0][0] == pytest.approx(50e-3, abs=1e-12)
    t, L, _ = undtcal._arrival(fe, PROBE, None, part, "L")
    r = np.sqrt(PROBE.elements()[:, 0] ** 2 + 25e-3 ** 2 + 12e-3 ** 2)
    assert np.allclose(t, (r[:, None] + r[None, :]) / part.cl, rtol=1e-12, atol=0) and L == pytest.approx(2 * r.mean(), rel=1e-12)
    win = lambda f: undtcal._prep(dict(observation_id="o", feature=f), [], PROBE, None, part, "L", dict(undtcal.READING), None, [],  # noqa: E731
                                  reject=False)["window"]
    flat = dict(fe, y_center_m=0.0)
    t0 = undtcal._arrival(flat, PROBE, None, part, "L")[0]
    (a, b), (a0, b0) = win(fe), win(flat)                # 自动门整段跟着离面到时挪（正上方晚 0.93 µs）
    assert a - a0 == pytest.approx(t.min() - t0.min(), rel=1e-9) and b - b0 == pytest.approx(t.max() - t0.max(), rel=1e-9) and a - a0 > 0.9e-6


def test_holdout_of_another_material_does_not_validate_the_target(blocks):
    snap, v, doc = blocks["snap"], blocks["v"], blocks["doc"]
    # 每条对照带它所在采集组的材料；验证域的扩展按材料分开
    assert [r["material_id"] for r in v["rows"]] == ["B"] and doc["scope_evidence"]["results"][0]["material_id"] == "B"
    assert {r["material_id"] for r in snap["fit_results"]} == {"A"} and set(v["scope_by_material"]) == {"B"}
    # 目标材料 B、唯一通过的盲孔在参考材料 A 上（旧版 publish 只看总 passed，B 的档案成了 validated；审查实测 A 上误差 0.647 dB，
    # 本机把 B-hold 组改记成材料 A 重跑 fit → validate → publish：误差 1.45 dB、通过，旧版 validated、验证域并进 Φ2）：
    # 只能 research_only，A 的盲孔也不并进 B 的验证域
    va = dict(v, rows=[dict(r, material_id="A") for r in v["rows"]], scope_by_material={"A": v["scope_by_material"]["B"]})
    da = undtcal.publish(snap, va)
    assert da["identity"]["status"] == "research_only" and da["scope_evidence"]["flaw_size_m"] == [3e-3, 3e-3]
    assert doc["identity"]["status"] == "validated" and doc["scope_evidence"]["flaw_size_m"] == [2e-3, 3e-3]
    # 语义校验同样拦：validated 的 B 档案里只有 A 的盲测
    bad = copy.deepcopy(doc)
    for r in bad["scope_evidence"]["results"]:
        r["material_id"] = "A"
    assert any("B 自己的盲测" in e for e in undtcal.check_undtcal(bad)) and not undtcal.check_undtcal(doc)


def test_gate_is_applied_to_both_sides_and_in_gate_clipping_is_rejected(blocks):
    m = json.loads(blocks["man"].read_text(encoding="utf-8"))
    t, man = 2 * DEPTHS[0] / 5920, blocks["dir"] / "gated.undtset.json"

    def gated(oid, gate):
        for o in m["observations"]:
            if o["observation_id"] == oid:
                o["gate_s"] = gate
        man.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
        return man

    # 把门拉到包住孔后的台阶面（那里削波了）：门内削波 → 硬拒收；同一份数据门收在台阶面之前就照常用
    with pytest.raises(ValueError, match="门内.*削波"):
        undtcal.fit(gated("o-A0-att", [t - 0.5e-6, t + 2 * STEP / 5920 + 1e-6]))
    # 参考孔观测本来就带显式门（只留孔的回波，侧壁波、台阶面在门外）：实测和模型同一个门，自回放、盲孔照样对得上（见上面的闭环）。
    # 门不能切进回波本身：真谱和名义谱的脉冲形状不同，截断后反卷积不再是一个公共 S(f)（门末端切在回波中心后 0.28 µs 时自回放差 1.1 dB）
    m = json.loads(blocks["man"].read_text(encoding="utf-8"))
    ref = next(o for o in m["observations"] if o["observation_id"] == "o-ref")
    fit = {r["observation_id"]: r["error_db"] for r in blocks["snap"]["fit_results"]}
    assert ref["gate_s"][1] - ref["gate_s"][0] == pytest.approx(1.4e-6) and abs(fit["o-ref"]) < 0.2
    # 体检不合格的档案不能是 validated（盲测通过也不行）；语义校验同样拦
    bad = dict(blocks["snap"], system=dict(blocks["snap"]["system"], checks=dict(
        blocks["snap"]["system"]["checks"], window_timing=dict(passed=False, lag_samples=3.0))))
    bad = undtcal._seal(bad)
    doc = undtcal.publish(bad, dict(blocks["v"], snapshot_sha256=bad["sha256"]))
    assert doc["identity"]["status"] == "research_only"
    doc["identity"]["status"] = doc["scope_evidence"]["status"] = "validated"
    assert any("体检" in e for e in undtcal.check_undtcal(doc))
    doc["system"]["chain_response"]["re"][3] += 1.0             # 改了 system 节：节哈希对不上
    assert any("system" in e and "SHA-256" in e for e in undtcal.check_undtcal(doc))
    # 清单语义：平底孔要阵元长度、remount 要有另一次安装、echo 要给门
    m["setup"]["probe"]["elevation"] = 0.0
    m["observations"][0]["repeat"] = "remount"
    assert sum(("elevation" in e) or ("remount" in e) for e in undtcal.check_undtset(m)) >= 2


def test_disc_fbh_is_the_calibration_flaw_and_attenuates_exactly():
    fl = undtcal._flaw(dict(kind="fbh", center_m=[0.0, 0.03], diameter_m=3e-3))
    assert type(fl) is DiscFBH and fl.point and not isinstance(undtcal._flaw(dict(kind="sdh", center_m=[0, 0.03], radius_m=1e-3)), FBH)
    part0, n_t, t0 = replace(TRUE["A"], att_l=0.0), 256, 6e-6
    rf0 = simulate_fmc(PROBE, None, part0, None, [fl], "L", FS, n_t, t0=t0)
    disc = np.abs(rf0).max()
    strip = np.abs(simulate_fmc(PROBE, None, part0, None, [FBH((0.0, 0.03), 3e-3)], "L", FS, n_t, t0=t0)).max()
    assert abs(20 * np.log10(disc / strip)) > 6                 # 圆盘和二维条带差很多：错用条带会被 S(f)、α 吸收
    # 点状缺陷的衰减同样只进 e^{i k_c r}：解析改衰减 = 重跑正演
    _, r = _flaw_paths(PROBE, None, part0, "L", np.array([0.0, 0.03]))
    a = _attenuated(rf0, FS, part0, "L", 0.03, 2.0, r[:, None] + r[None, :])
    b = simulate_fmc(PROBE, None, _with_att(part0, "L", 0.03, 2.0), None, [fl], "L", FS, n_t, t0=t0)
    assert np.abs(a - b).max() < 1e-9 * np.abs(b).max()


def test_velocity_noise_table_linearity_and_timing_checks():
    # 声速 / 零点回归：两类反射体各一个零点；系统冻结后一个声程就够；同类声程挤在一起时分不开
    c0, c, L = 5920.0, 5850.0, np.array([0.04, 0.07, 0.10, 0.06, 0.09, 0.12])
    kinds, t0 = ["hole"] * 3 + ["plane"] * 3, dict(hole=2.2e-7, plane=1.9e-7)
    tau = np.array([t0[k] for k in kinds]) + L * (1 / c - 1 / c0)
    v = fit_velocity(tau, L, c0, kinds=kinds)
    assert v["status"] == "identified" and abs(v["c"] - c) < 1e-6 and abs(v["t_zero"]["plane"] - 1.9e-7) < 1e-15
    mixed = fit_velocity(tau, L, c0)                            # 不分类：零点差被算进声速
    assert abs(mixed["c"] - c) > 5
    one = fit_velocity([t0["plane"] + 0.8 * (1 / 5800.0 - 1 / c0)], [0.8], c0, t_zero=v["t_zero"], kinds=["plane"], sigma_t0=3e-8)
    assert abs(one["c"] - 5800.0) < 1e-6 and one["sigma_c"] == pytest.approx(5800.0 ** 2 * np.hypot(2e-8, 3e-8) / 0.8, rel=1e-6)
    assert fit_velocity(tau[:3] * 0 + 1e-7, [0.1, 0.101, 0.102], c0)["status"] == "not_identified"
    assert fit_velocity([1e-7], [0.1], c0, t_zero=dict(hole=0.0), kinds=["plane"])["status"] == "not_identified"
    # 噪底表：表内按 dB 插值，表外按输入端噪声 1 dB/dB
    tab = [dict(gain_db=0.0, rms=1.0), dict(gain_db=20.0, rms=5.0)]
    assert noise_at(tab, 10.0) == pytest.approx(np.sqrt(5.0)) and noise_at(tab, 26.0) == pytest.approx(5.0 * 10 ** 0.3)
    rng = np.random.default_rng(0)
    sig = np.sin(np.arange(400) * 0.9) * np.hanning(400) * 3000
    fr = [FMCData(sig + 2.0 * rng.standard_normal((4, 4, 400)), FS, 1e-5, meta=dict(gain_db=30.0, full_scale=8192.0)) for _ in range(8)]
    assert abs(estimate_rf_noise(fr)["rms"] / 2.0 - 1) < 0.05   # 回波在帧间差分里消掉
    with pytest.raises(ValueError, match="原地连采"):
        estimate_rf_noise(fr[:1])
    # 增益线性：6 dB 一档；多 1.5 dB、或群延时差 2 个采样、或门内削波都不合格
    shot = lambda g, err=0.0, lag=0: (FMCData(np.roll(sig, lag) * 10 ** ((g + err) / 20) / 8 + 0.5 * rng.standard_normal((4, 4, 400)),  # noqa: E731
                                              FS, 1e-5, meta=dict(gain_db=g, full_scale=8192.0)), g)
    gate = (1e-5 + 100 / FS, 1e-5 + 300 / FS)
    lin = lambda s: check_gain_linearity(s, np.zeros((4, 4)), PROBE, gate)    # noqa: E731  各道同时到：合成 A 扫不用挪
    ok = lin([shot(0.0), shot(6.0), shot(12.0)])
    assert ok["passed"] and all(abs(s["ratio_db"] - 6.0) < 0.1 for s in ok["steps"])
    assert not lin([shot(0.0), shot(6.0, 1.5)])["passed"]
    assert not lin([shot(0.0), shot(6.0, lag=2)])["passed"]
    clip = lin([shot(0.0), shot(30.0)])
    assert clip["steps"][0]["clipped"] and not clip["passed"]
    # 延迟窗对时：窗起点晚 25 个采样、数据正好少 25 个点 → 绝对时间一致；记错 3 个采样被查出来
    a = FMCData(sig + np.zeros((4, 4, 1)), FS, 1e-5)
    b = FMCData(a.rf[..., 25:], FS, 1e-5 + 25 / FS)
    assert abs(check_window_timing(a, b, gate)["lag_samples"]) < 1e-6
    off = check_window_timing(a, replace(b, t0=b.t0 + 3 / FS), gate)
    assert not off["passed"] and off["lag_samples"] == pytest.approx(3.0, abs=0.05)


REAL_PROBE = WedgeArray(n_el=128, pitch=0.8e-3, width=0.7e-3, f0=2.25e6, bw=0.6, wedge_deg=0.0, height=0.0, x_center=0.0, elevation=10e-3)


def test_gain_linearity_reads_the_aligned_sum_not_diluted_raw_channels():
    """增益线性在合成 A 扫上量（同向导、TpacGrab 的 ascan_sum）。旧版在原始各道上做门内最小二乘：低档里的噪声撑大 ⟨x_lo, x_lo⟩（回归稀释），
    单道信噪比越低偏得越多。真机 2026-11-30：128 阵元、Φ160 × 420 底波单道只有噪声约 3 倍，旧法报 5.60 / 5.17 dB，向导按合成 A 扫 5.8 / 5.9 dB。
    这里取真机探头的 64 个阵元（2.25 MHz、0.8 mm）、深 420 mm 的平面回波、准 6 dB 一档、噪声随增益同比例变（输入端噪声）、4 µs 门。"""
    pr, fs = replace(REAL_PROBE, n_el=64), 50e6
    # 带通核同 SumSpec.Band：f0 处增益 1、直流去掉
    t = np.arange(2000) / fs
    y = _bandpass(np.cos(2 * np.pi * pr.f0 * t) + 1.0, fs, pr.f0, pr.bw)
    assert np.abs(y[200:-200] - np.cos(2 * np.pi * pr.f0 * t[200:-200])).max() < 2e-3
    t_ij = _bounce(pr, None, TRUE["A"], 0.42, "L")[0]
    t0, gate = t_ij.min() - 4e-6, (t_ij.min() - 2e-6, t_ij.min() + 2e-6)
    st = 2.355 / (2 * np.pi * pr.bw * pr.f0)
    tt = t0 + np.arange(512) / fs - t_ij[..., None]
    echo = np.exp(-tt ** 2 / (2 * st ** 2)) * np.cos(2 * np.pi * pr.f0 * tt)
    s = _gate_slice(512, fs, t0, gate)
    old, new = {}, {}
    for snr in (10, 3):                                         # 单道峰值 / 噪声
        rng = np.random.default_rng(1)
        shots = [(FMCData(10 ** (g / 20) * (echo + rng.standard_normal(echo.shape) / snr), fs, t0, meta=dict(gain_db=g)), g) for g in (35.0, 41.0, 47.0)]
        old[snr] = [20 * np.log10(abs((lo * hi).sum()) / (lo * lo).sum()) - 6               # 旧写法：原始各道门内最小二乘
                    for lo, hi in ((shots[k][0].rf[..., s], shots[k + 1][0].rf[..., s]) for k in (0, 1))]
        new[snr] = check_gain_linearity(shots, t_ij, pr, gate)
    # 旧法偏低、信噪比越低偏得越多（实测 10 倍 −1.3 dB、3 倍 −9.0 dB），两档都判不合格；两档偏得一样多（噪声随增益同比例变）
    assert all(e < -1.0 for e in old[10]) and all(e < -8.0 for e in old[3]) and abs(old[3][0] - old[3][1]) < 0.2
    # 合成 A 扫：都在 ±0.1 dB 里（实测 ≤ 0.03 dB）、群延时差 0，合格
    for r in new.values():
        assert r["passed"] and all(abs(x["error_db"]) < 0.1 and abs(x["lag_samples"]) < 0.05 for x in r["steps"])


def test_gain_linearity_checks_clipping_on_the_samples_the_sum_uses():
    """合成 A 扫把每一对往前挪再相加，门里用到的是每一对「门 + 它挪的采样数」那一段原始样点。以前只查原始门内削波：浅平面配宽孔径时
    外侧收发对晚到原始门外，削波了也没人查（GPT 审查 2026-11-30：64 阵元、25 mm，原始门内峰 0、门外 342 个样点 8191，照样合格）。"""
    pr, fs = replace(REAL_PROBE, n_el=64), 50e6
    t_ij = _bounce(pr, None, TRUE["A"], 25e-3, "L")[0]
    t0, gate = t_ij.min() - 2e-6, (t_ij.min() - 1e-6, t_ij.min() + 1e-6)
    st = 2.355 / (2 * np.pi * pr.bw * pr.f0)
    tt = t0 + np.arange(800) / fs - t_ij[..., None]
    echo = np.exp(-tt ** 2 / (2 * st ** 2)) * np.cos(2 * np.pi * pr.f0 * tt)
    far = (t_ij - t_ij.min() > 2e-6)[..., None]                  # 晚到原始门外的那几对（8 % 的对；最外的一对晚 3.6 µs）
    assert far.mean() > 0.05 and t_ij.max() - t_ij.min() > 3e-6

    def shot(g, amp_far):
        rf = np.clip(np.where(far, amp_far, 1000.0) * 10 ** ((g - 35) / 20) * echo, -8191, 8191)
        return FMCData(rf, fs, t0, meta=dict(gain_db=g, full_scale=8192.0)), g
    lo, hi = shot(35.0, 1000.0), shot(41.0, 1000.0)
    ok = check_gain_linearity([lo, hi], t_ij, pr, gate)
    assert ok["passed"] and not ok["steps"][0]["clipped"]
    lo, hi = shot(35.0, 8000.0), shot(41.0, 8000.0)            # 41 dB 时外侧的对削波（16000 → 8191），原始门里没有
    assert _peak_abs(hi[0].rf[..., _gate_slice(800, fs, t0, gate)]) < 0.98 * 8192
    bad = check_gain_linearity([lo, hi], t_ij, pr, gate)
    assert bad["steps"][0]["clipped"] and not bad["passed"]


def test_gain_linearity_clip_check_covers_the_bandpass_kernel():
    """合成 A 扫要带通：门里的滤波输出用到门两边各 _band_half 个原始样点（2.25 MHz、60 %、50 MHz 是 49 个）。只查门（加上挪的段）会漏掉紧挨着门外的削波
    （GPT 审查 2026-11-30：门 100–120 点、只有第 99 点削到 8191，照样合格）；滤波核够不着的地方削波照旧不算。"""
    pr, fs, t0 = replace(REAL_PROBE, n_el=4), 50e6, 1e-5
    gate = (t0 + 100 / fs, t0 + 120 / fs)
    tt = np.arange(400) / fs - 110 / fs
    st = 2.355 / (2 * np.pi * pr.bw * pr.f0)
    echo = np.exp(-tt ** 2 / (2 * st ** 2)) * np.cos(2 * np.pi * pr.f0 * tt) * np.ones((4, 4, 1))

    def shot(g, at=None):
        rf = 500 * 10 ** ((g - 35) / 20) * echo
        if at is not None:
            rf[..., at] = 8191.0
        return FMCData(rf, fs, t0, meta=dict(gain_db=g, full_scale=8192.0)), g
    lin = lambda hi: check_gain_linearity([shot(35.0), hi], np.zeros((4, 4)), pr, gate)   # noqa: E731  各道同时到：不用挪
    assert _band_half(fs, pr.f0, pr.bw) == 49
    ok, near, far = lin(shot(41.0)), lin(shot(41.0, 99)), lin(shot(41.0, 300))
    assert ok["passed"] and not ok["steps"][0]["clipped"]
    assert near["steps"][0]["clipped"] and not near["passed"]                   # 门外 1 个样点：滤波核用得到
    assert not far["steps"][0]["clipped"]                                       # 门外 180 个样点：够不着


def test_backwall_mixed_with_sidewall_echo_gives_apparent_attenuation(blocks):
    """宽孔径放在细试块上，底面和最外的阵元经侧壁、底面两次反射的侧壁波分不开（_prep 标 sidewall_mixed）：衰减只靠这些底波时照样拟合、照样回放，
    但只是表观值、不入材料库（GPT 审查 2026-11-30：目标材料三次底波加了侧壁波，档案照样 identified、reusable）。"""
    assert blocks["snap"]["materials"]["B"]["attenuation"][0]["status"] == "identified"      # 同一组数据不带侧壁：identified
    m = json.loads(blocks["man"].read_text(encoding="utf-8"))
    for o in m["observations"]:
        if o["group_id"].startswith("B-bw"):
            o["feature"]["sidewall_e_m"] = 8e-3                                 # 16 阵元、60 mm 深：两平面镜像只晚零点几 µs，落在底波里
    man = blocks["dir"] / "b-sidewall.undtset.json"
    man.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
    snap, _ = undtcal.fit(man)
    b = snap["materials"]["B"]["attenuation"][0]
    assert (b["method"], b["status"]) == ("calibrated_single_echo", "apparent_only")
    assert any("混着侧壁波" in w and "表观值" in w for w in snap["warnings"])
    L = undtcal.publish(snap)["material"]["modes"]["L"]
    assert L["alpha_ref_np_per_m"]["status"] == "apparent_only" and not L["reusable"]


def test_sidewall_guard_for_a_plane_is_the_corner_echo():
    """底面 / 台阶面是一整个平面，不是声轴上一个点：最外的阵元经侧壁、平面两次反射回来（两平面镜像），只比直接回波晚 2·(√((e − a)² + z²) − z)/c。
    F13 Φ50 × 45（e = 25 mm）配 64 阵元 0.6 mm：0.14 µs（按点算 1.00 µs）。护栏线落在回波里时自动门不收（收了切进回波），告警分不开；
    窄孔径时晚得多，自动门照旧收在它前面、不告警（GPT 审查 2026-11-30）。"""
    part = TRUE["A"]

    def prep(n_el, **o):
        pr, fe, w = replace(REAL_PROBE, n_el=n_el, pitch=0.6e-3), dict(kind="backwall", thickness_m=45e-3, sidewall_e_m=25e-3), []
        p = undtcal._prep(dict(observation_id="o", feature=fe, **o), [], pr, None, part, "L", dict(undtcal.READING), None, w, reject=False)
        return p["gate"], undtcal._arrival(fe, pr, None, part, "L")[0], w

    gate, t, w = prep(64)
    assert gate is None and len(w) == 1 and "分不开" in w[0] and "只晚 0.14 µs" in w[0]
    # 显式门越线：逐对查（_sidewall_keep），去掉角反射进门的对（离侧壁近的两头），中间的对照用，不再整条记成混了侧壁波
    gate, t, w = prep(64, gate_s=[t.min() - 1e-6, t.min() + 0.7e-6])
    keep = gate[2]
    assert len(w) == 1 and f"只用剩下的 {int(keep.sum())} 对" in w[0] and 0 < keep.sum() < keep.size
    assert not keep[0, 0] and not keep[63, 63] and keep[31, 32]
    gate, t, w = prep(8)
    a = 7 * 0.6e-3 / 2
    assert gate[1] - t.min() == pytest.approx(2 * (np.hypot(25e-3 - a, 45e-3) - 45e-3) / part.cl, rel=1e-9) and not w


def test_wizard_echo_linearity_is_aligned_as_a_plane_at_the_gate_centre(blocks):
    # 向导写的增益线性观测是 kind = echo + 门（门画在合成 A 扫上，清单里没有深度）：按门中心到时的平面回波对齐，结果同 plane 特征
    m = json.loads(blocks["man"].read_text(encoding="utf-8"))
    t = 2 * (DEPTHS[0] + STEP) / TRUE["A"].cl + T_ZERO                      # 台阶面的真到时
    for o in m["observations"]:
        if o["role"] == "linearity":
            o["feature"], o["gate_s"] = dict(kind="echo"), [t - 1e-6, t + 1e-6]
    man = blocks["dir"] / "echo-lin.undtset.json"
    man.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
    lin, ref = (s["system"]["checks"]["gain_linearity"] for s in (undtcal.fit(man)[0], blocks["snap"]))
    assert lin["passed"] and all(abs(a["error_db"] - b["error_db"]) < 0.01 for a, b in zip(lin["steps"], ref["steps"]))


def test_sidewall_guard_accounts_for_the_outermost_element():
    """侧壁护栏线按全孔径里最早的那一对算（门加在原始各道上）：经侧壁那腿最短的是离侧壁最近的最外端阵元。旧版按声轴 (√(z² + 4e²) − z)/c，
    宽孔径时晚很多：F13-5-380-2（Φ2 平底孔深 380 mm、声轴到侧壁 62.5 mm）128 阵元 0.8 mm、5900 m/s，按声轴 3.39 µs，按最外端阵元 1.22 µs。"""
    part = TRUE["A"]                                            # 5900 m/s

    def prep(n_el, z, e, **o):
        pr, fe, w = replace(REAL_PROBE, n_el=n_el), dict(kind="fbh", center_m=[0.0, z], diameter_m=2e-3, sidewall_e_m=e), []
        p = undtcal._prep(dict(observation_id="o", feature=fe, **o), [], pr, None, part, "L", dict(undtcal.READING), None, w, reject=False)
        return p["gate"], undtcal._arrival(fe, pr, None, part, "L")[0], w

    # a = 0（一个阵元）就是旧式：自动门收在 t.min + (√(z² + 4e²) − z)/c，没切进回波不告警
    gate, t, w = prep(1, 20e-3, 8e-3)
    assert gate[1] - t.min() == pytest.approx((np.hypot(20e-3, 16e-3) - 20e-3) / part.cl, rel=1e-9) and not w
    # 128 阵元、380 mm：1.22 µs（旧式 3.39 µs）；外侧收发对的直达回波还没过完（最外一对晚 1.15 µs），告警自动门切进了回波
    gate, t, w = prep(128, 0.38, 62.5e-3)
    assert gate[1] - t.min() == pytest.approx(1.216e-6, abs=1e-9) and (np.hypot(0.38, 0.125) - 0.38) / part.cl == pytest.approx(3.395e-6, abs=1e-9)
    assert len(w) == 1 and "最外端阵元" in w[0] and "切掉了一部分回波" in w[0]
    # 显式门越线：逐对去掉侧壁波进门的对，中心的对照用（中心一腿绕侧壁要多走 3.39 µs）
    gate, _, w = prep(128, 0.38, 62.5e-3, gate_s=[t.min() - 1e-6, t.min() + 2e-6])
    assert len(w) == 1 and "只用剩下的" in w[0] and gate[2][63, 64] and not gate[2][0, 0] and not gate[2][127, 127]
    # a ≥ e：阵列伸到侧壁上，护栏线 = 最早直达
    gate, t, w = prep(128, 0.38, 50e-3)
    assert gate[1] == t.min() and len(w) == 1


def test_sidewall_pairs_are_dropped_from_the_reference_fit():
    """全孔径采、只用干净的收发对标 S(f)：离侧壁近的那几对，侧壁波进了门（这里拿延时 0.2 µs、0.8 倍的回波副本当侧壁波），
    门带上 keep（_sidewall_keep）后实测、模型同一组对，S(f) 和没有侧壁波时一样；不去掉的话 S(f) 被带偏。用户 2026-11-30：
    128 阵元放在 F13-380（Φ125）上采，仿真要用全部阵元——以前只能整条记成混了侧壁波，或者少用阵元、档案就不是 128 阵元的。"""
    from undt.expcal import EnvironmentReport, _calibrate_ref
    part, z, e = TRUE["A"], 20e-3, 10e-3
    fe = dict(kind="fbh", center_m=[0.0, z], diameter_m=3e-3, sidewall_e_m=e)
    t = undtcal._arrival(fe, PROBE, None, part, "L")[0]
    keep, n = undtcal._sidewall_keep(fe, PROBE, part, "L", t, e, t.min() + 0.6e-6, [], 1e-6)
    # 最早的是一头靠墙（绕墙那腿短）、一头在中间（直达那腿最短）的对：门尾早时只去掉它们，两头都靠墙的、都在中间的照用
    assert n == 8 and not keep[0, 7] and not keep[15, 8] and keep[0, 0] and keep[15, 15] and keep[7, 8]
    gate = (t.min() - 0.5e-6, t.min() + 0.7e-6)
    keep, n = undtcal._sidewall_keep(fe, PROBE, part, "L", t, e, gate[1], [], 1e-6)
    assert n == 100 and keep.sum() == 156 and keep[7, 8]
    flaw, t0 = undtcal._flaw(fe), t.min() - 3e-6
    clean = simulate_fmc(PROBE, None, part, None, [flaw], "L", FS, 512, t0=t0)
    dirty = clean.copy()
    dirty[~keep] += 0.8 * np.roll(clean[~keep], int(round(0.2e-6 * FS)), axis=-1)

    def s_db(rf, g):
        pc =_calibrate_ref((FMCData(rf, FS, t0, meta=dict(gain_db=0.0)), flaw, g), PROBE, None, part, "L", EnvironmentReport(), 0.0)[0]
        s_nom = PROBE.spectrum(pc.f_cal)
        band = np.abs(s_nom) > 0.5 * np.abs(s_nom).max()
        return float(np.mean(20 * np.log10(np.abs(pc.s_cal[band] / s_nom[band]))))
    ref, kept, mixed = s_db(clean, gate), s_db(dirty, gate + (keep,)), s_db(dirty, gate)
    assert abs(ref) < 0.1 and abs(kept - ref) < 0.01 and abs(mixed - ref) > 0.2


def test_dropped_sidewall_pairs_keep_the_full_aperture_reference(blocks):
    """参考孔去掉了受侧壁影响的收发对：S(f) 只用剩下的对标，参考幅值按标定后的模型补回全孔径（引擎、公平基线都按全孔径算）——
    合成数据本来没有侧壁波，去不去掉，参考幅值、自回放都该一样。"""
    m = json.loads(blocks["man"].read_text(encoding="utf-8"))
    o = next(o for o in m["observations"] if o["observation_id"] == "o-ref")
    z = o["feature"]["center_m"][1]
    o["feature"]["sidewall_e_m"] = 10e-3
    o["gate_s"] = [o["gate_s"][0], 2 * z / TRUE["A"].cl + 0.9e-6]       # 实测比几何晚约 0.21 µs（零点 + 平底孔的群延时）：门尾在实测峰后约 0.7 µs
    man = blocks["dir"] / "ref-sidewall.undtset.json"
    man.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
    snap, _ = undtcal.fit(man)
    assert any("o-ref" in w and "只用剩下的" in w for w in snap["warnings"])
    a, a0 = (s["system"]["reference"]["amplitude"] for s in (snap, blocks["snap"]))
    fit = {r["observation_id"]: r["error_db"] for r in snap["fit_results"]}
    assert abs(20 * np.log10(a / a0)) < 0.2 and abs(fit["o-ref"]) < 0.2


def test_golden_examples_are_real_and_self_consistent():
    gold = undtcal.CONTRACTS / "golden"
    for name, check in (("undtset", undtcal.check_undtset), ("undtcal", undtcal.check_undtcal)):
        g = json.loads((gold / f"minimal.{name}.json").read_text(encoding="utf-8"))
        assert not undtcal.schema_errors(g, undtcal.load_schema(name)) and not check(g)
    se = g["scope_evidence"]
    ref = next(r for r in se["fit_results"] if r["observation_id"] == g["system"]["amplitude_reference"]["reference_id"])
    assert g["identity"]["status"] == "validated" and abs(ref["error_db"]) < 0.2 and abs(se["results"][0]["error_db"]) < 0.5
    assert g["system"]["acquisition"]["probe"]["n_el"] == 16 and g["material"]["batch_comparison"] is None
    g["system"]["chain_response"]["f_hz"][2] = 1.0                              # 频点不单调（节哈希也跟着不符）
    g["material"]["modes"]["L"]["reusable"] = g["material"]["modes"]["L"]["alpha_ref_np_per_m"]["status"] != "identified"
    g["material"]["eta_eff_per_m"].update(status="clutter_contaminated", upper=1.0)   # 固定伪像却还报着晶粒上界
    errs = undtcal.check_undtcal(g)
    assert sum("SHA-256" in e for e in errs) == 2 and any("严格递增" in e for e in errs) and any("clutter" in e for e in errs)
    assert undtcal.schema_errors(dict(g, identity=dict(g["identity"], status="ok")), undtcal.load_schema("undtcal"))


@pytest.mark.parity
def test_golden_regenerates_within_tolerance(tmp_path):
    """黄金样例是 make_golden_calibration.py 的真实输出：重新生成一遍，关键量与入库的一致（浮点、线程数不同留 1 % 余量）。"""
    _, _, _, doc = run(tmp_path, "A")
    g = json.loads((undtcal.CONTRACTS / "golden" / "minimal.undtcal.json").read_text(encoding="utf-8"))
    for a, b in ((doc["system"]["amplitude_reference"]["amplitude"], g["system"]["amplitude_reference"]["amplitude"]),
                 (doc["material"]["velocity"]["L"]["value_used"], g["material"]["velocity"]["L"]["value_used"]),
                 (doc["material"]["modes"]["L"]["alpha_ref_np_per_m"]["value_used"], g["material"]["modes"]["L"]["alpha_ref_np_per_m"]["value_used"])):
        assert a == pytest.approx(b, rel=1e-2)
