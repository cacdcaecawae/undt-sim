"""契约 v2 的通用标定机制自检：合成的平底孔块组（examples/make_golden_calibration.py：参考块材料 A、目标件另一批材料 B）走
fit → validate → publish，核对三维圆盘平底孔、时间门与门内削波、声速 / 零点标定、system / material 解耦与复用、跨增益线性与延迟窗对时、
重耦合门限与先验 n。数据和拟合同一个正演模型：验证的是推导和代码通路，不说明模型与真机相符。"""
import json
from dataclasses import replace

import numpy as np
import pytest
from scipy.signal import hilbert

from examples.make_golden_calibration import DEPTHS, FS, G_HI, PROBE, SIGMA_IN, STEP, TRUE, run
from undt import undtcal
from undt.data import FMCData
from undt.expcal import (_attenuated, _flaw_paths, _with_att, check_gain_linearity, check_window_timing, estimate_rf_noise,
                         fit_velocity, noise_at)
from undt.forward import simulate_fmc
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
    # ⑤ 各增益档噪底、增益线性、延迟窗对时
    nz = doc["system"]["noise"]["by_gain"]
    assert [r["gain_db"] for r in nz] == [-6.0, G_HI] and abs(nz[1]["rms"] / (SIGMA_IN * 10 ** (G_HI / 20)) - 1) < 0.05
    lin, tim = doc["system"]["checks"]["gain_linearity"], doc["system"]["checks"]["window_timing"]
    assert lin["passed"] and all(abs(s["error_db"]) < 0.1 and abs(s["lag_samples"]) < 0.1 for s in lin["steps"])
    assert tim["passed"] and abs(tim["lag_samples"]) < 0.2 and tim["t_first_sample_s"][1] - tim["t_first_sample_s"][0] == pytest.approx(1e-6)
    # ② 门外（台阶面）削波不拒收：高增益文件里确实有满刻度样点；全部记录都是延迟开窗（首样本时刻 > 0）
    man = json.loads(blocks["man"].read_text(encoding="utf-8"))
    assert np.abs(np.load(blocks["dir"] / "A0-fbh_0.npy")).max() == 8191 and min(r["t_first_sample_s"] for r in man["records"]) > 3e-6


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
    # 先验 n 不写死 2：n = 1 / 4 各拟合一遍，档案照样合契约（value_used 是先验值）；f_ref 处的 α0 随 n 变（频带重心不在 f_ref 上），对照表把它摆出来
    t = undtcal.sensitivity(only, (1.0, 4.0), system=cal)
    a1, a4 = (r["attenuation"][0]["alpha_db_per_mm"] for r in t["rows"])
    assert [r["fix_n"] for r in t["rows"]] == [1.0, 4.0] and all(r["passed"] for r in t["rows"]) and a1 != a4 and 0.3 < a1 / a4 < 3
    n4 = undtcal.publish(undtcal.fit(only, system=cal, fix_n=4.0)[0])["material"]["modes"]["L"]["n"]
    assert n4 == dict(estimate=None, value_used=4.0, source="fixed_prior", status="fixed_prior", sigma=None)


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
    ok = check_gain_linearity([shot(0.0), shot(6.0), shot(12.0)], gate)
    assert ok["passed"] and all(abs(s["ratio_db"] - 6.0) < 0.1 for s in ok["steps"])
    assert not check_gain_linearity([shot(0.0), shot(6.0, 1.5)], gate)["passed"]
    assert not check_gain_linearity([shot(0.0), shot(6.0, lag=2)], gate)["passed"]
    clip = check_gain_linearity([shot(0.0), shot(30.0)], gate)
    assert clip["steps"][0]["clipped"] and not clip["passed"]
    # 延迟窗对时：窗起点晚 25 个采样、数据正好少 25 个点 → 绝对时间一致；记错 3 个采样被查出来
    a = FMCData(sig + np.zeros((4, 4, 1)), FS, 1e-5)
    b = FMCData(a.rf[..., 25:], FS, 1e-5 + 25 / FS)
    assert abs(check_window_timing(a, b, gate)["lag_samples"]) < 1e-6
    off = check_window_timing(a, replace(b, t0=b.t0 + 3 / FS), gate)
    assert not off["passed"] and off["lag_samples"] == pytest.approx(3.0, abs=0.05)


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
