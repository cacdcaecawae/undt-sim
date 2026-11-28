"""实验标定的数据契约与三步闭环（v3 第 8–10 节）：.undtset.json 清单 → fit（只读 split = fit / qc 的观测，产出冻结快照）
→ validate（只用冻结快照预测 split = holdout 的盲孔、盲背景，与公平基线同台对照，不回写任何参数）→ publish（组装自包含 .undtcal.json）。

  python -m undt.expcal fit      数据集.undtset.json -o 快照.json
  python -m undt.expcal validate 快照.json 数据集.undtset.json -o 盲测.json
  python -m undt.expcal publish  快照.json [盲测.json] -o 档案.undtcal.json

Schema 在仓库根 contracts/calibration/（Python / C# / C++ 共用，黄金样例在 golden/）；JSON Schema 管结构（schema_errors 只认这两份 Schema
用到的关键字子集，不依赖 jsonschema 包），语义校验（频率单调、数组等长、状态与取值一致、留出隔离……）在 check_undtset / check_undtcal。
快照、档案的 SHA-256 都按规范化 JSON（键排序、紧凑分隔、UTF-8）算，与缩进、键序无关。单位 SI。
"""
import argparse
import hashlib
import json
import re
from dataclasses import asdict, fields
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

from . import imaging as im
from .data import FMCData
from .expcal import FlawShot, _complex_tfm, _grid, _mean_frame, _peak, _span, _stack, calibrate_environment, tfm_noise_power
from .forward import simulate_fmc
from .materials import DB_PER_NP, Material
from .pastudio import load_pastudio
from .physics import fermat
from .probe import CalibratedProbe, WedgeArray
from .scatter import FBH, SDH

CONTRACTS = Path(__file__).resolve().parents[2] / "contracts" / "calibration"
TOOL = "undt.expcal/2"
MODEL_CONTRACT = "undt-tg-auld-2d/3"         # Thompson-Gray / Auld 互易测量模型、e^{-iωt}、irfft 出口唯一一次共轭（engine/SPEC.md）
ACCEPTANCE = dict(hole_amplitude_db=1.0, background_power_db=1.5)
SEVERITY = ("clutter_contaminated", "apparent_only", "not_identified", "below_detection", "fixed_prior", "identified")


# ---------------------------------------------------------------- JSON、哈希、Schema

def _jsonable(x):
    if isinstance(x, dict):
        return {str(k): _jsonable(v) for k, v in x.items()}
    if isinstance(x, (list, tuple)):
        return [_jsonable(v) for v in x]
    if isinstance(x, np.ndarray):
        return _jsonable(x.tolist())
    if isinstance(x, (bool, np.bool_)):
        return bool(x)
    if isinstance(x, np.integer):
        return int(x)
    if isinstance(x, (float, np.floating)):
        return float(x) if np.isfinite(x) else None      # JSON 没有 NaN / ∞
    return x


def _canonical(obj):
    return json.dumps(obj, sort_keys=True, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode("utf-8")


def _seal(doc):
    body = {k: v for k, v in _jsonable(doc).items() if k != "sha256"}
    return dict(body, sha256=hashlib.sha256(_canonical(body)).hexdigest())


def _check_seal(doc, what="快照"):
    body = {k: v for k, v in doc.items() if k != "sha256"}
    if hashlib.sha256(_canonical(body)).hexdigest() != doc.get("sha256"):
        raise ValueError(f"{what}的 SHA-256 对不上：冻结之后被改过，不能用于盲测 / 发布")


def _load(x):
    return x if isinstance(x, dict) else json.loads(Path(x).read_text(encoding="utf-8"))


def _write(doc, out):
    if out is not None:
        Path(out).write_text(json.dumps(doc, ensure_ascii=False, indent=1, allow_nan=False), encoding="utf-8")


def _sha256_file(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def load_schema(name):
    """contracts/calibration/{name}.schema.json（name = undtset / undtcal）。"""
    path = CONTRACTS / f"{name}.schema.json"
    if not path.exists():
        raise FileNotFoundError(f"找不到契约 Schema {path}（undt 要在仓库里用，contracts/calibration/ 不随包安装）")
    return json.loads(path.read_text(encoding="utf-8"))


def _is(x, t):
    return {"object": isinstance(x, dict), "array": isinstance(x, list), "string": isinstance(x, str),
            "boolean": isinstance(x, bool), "null": x is None, "integer": isinstance(x, int) and not isinstance(x, bool),
            "number": isinstance(x, (int, float)) and not isinstance(x, bool)}[t]


def schema_errors(doc, schema, root=None, path="$"):
    """JSON Schema（2020-12）关键字子集的结构校验，返回错误列表：type、const、enum、minimum、exclusiveMinimum、minLength、pattern、
    items、minItems、maxItems、properties、required、additionalProperties（布尔或子 Schema）、$ref（仓内 #/$defs/…）。
    contracts/calibration 的 Schema 只用这些关键字，任何完整的校验器读出来结论相同。"""
    root = schema if root is None else root
    if "$ref" in schema:
        node = root
        for k in schema["$ref"].removeprefix("#/").split("/"):
            node = node[k]
        return schema_errors(doc, node, root, path)
    t = schema.get("type")
    if t is not None and not any(_is(doc, x) for x in ([t] if isinstance(t, str) else t)):
        return [f"{path}：应为 {t}，实际是 {type(doc).__name__}"]
    errs = []
    if "const" in schema and doc != schema["const"]:
        errs.append(f"{path}：应为 {schema['const']!r}，实际是 {doc!r}")
    if "enum" in schema and doc not in schema["enum"]:
        errs.append(f"{path}：{doc!r} 不在 {schema['enum']} 里")
    if _is(doc, "number"):
        if "minimum" in schema and doc < schema["minimum"]:
            errs.append(f"{path}：{doc} < {schema['minimum']}")
        if "exclusiveMinimum" in schema and doc <= schema["exclusiveMinimum"]:
            errs.append(f"{path}：{doc} ≤ {schema['exclusiveMinimum']}")
    if isinstance(doc, str):
        if len(doc) < schema.get("minLength", 0):
            errs.append(f"{path}：字符串太短")
        if "pattern" in schema and not re.search(schema["pattern"], doc):
            errs.append(f"{path}：{doc!r} 不符合 {schema['pattern']}")
    if isinstance(doc, list):
        if len(doc) < schema.get("minItems", 0) or len(doc) > schema.get("maxItems", len(doc)):
            errs.append(f"{path}：元素个数 {len(doc)} 不在 [{schema.get('minItems', 0)}, {schema.get('maxItems', '∞')}]")
        if "items" in schema:
            for i, x in enumerate(doc):
                errs += schema_errors(x, schema["items"], root, f"{path}[{i}]")
    if isinstance(doc, dict):
        errs += [f"{path}：缺字段 {k}" for k in schema.get("required", []) if k not in doc]
        props, extra = schema.get("properties", {}), schema.get("additionalProperties", True)
        for k, v in doc.items():
            if k in props:
                errs += schema_errors(v, props[k], root, f"{path}.{k}")
            elif extra is False:
                errs.append(f"{path}：多余字段 {k}")
            elif isinstance(extra, dict):
                errs += schema_errors(v, extra, root, f"{path}.{k}")
    return errs


# ---------------------------------------------------------------- .undtset.json

_KINDS = dict(air={"air"}, attenuation={"sdh", "fbh", "backwall"}, reference={"sdh", "fbh"}, hole={"sdh", "fbh"},
              background={"roi"})
_NEED = dict(sdh=("center_m", "radius_m"), fbh=("center_m", "diameter_m"), backwall=("thickness_m",), roi=("rois_m",))


def check_undtset(doc):
    """.undtset.json 的语义校验（结构由 Schema 管）：编号唯一、引用能解析、观测的 role 与特征类型相符、拟合集正好一个参考孔、
    留出隔离（同一个物理特征 feature_id 不能既在 fit / qc 又在 holdout；拟合用的背景框不能盖住同一采集组里的留出孔）。"""
    errs = []
    for key, items in (("record_id", doc["records"]), ("group_id", doc["acquisition_groups"]),
                       ("observation_id", doc["observations"])):
        seen = [x[key] for x in items]
        dup = sorted({v for v in seen if seen.count(v) > 1})
        if dup:
            errs.append(f"{key} 重复：{dup}")
    groups = {g["group_id"] for g in doc["acquisition_groups"]}
    recs = {r["record_id"]: r for r in doc["records"]}
    for r in doc["records"]:
        if r["group_id"] not in groups:
            errs.append(f"记录 {r['record_id']}：采集组 {r['group_id']} 不存在")
        if r["frames"][0] > r["frames"][1]:
            errs.append(f"记录 {r['record_id']}：有效帧范围 {r['frames']} 倒了")
    obs = doc["observations"]
    for o in obs:
        oid, fe = o["observation_id"], o["feature"]
        if o["group_id"] not in groups:
            errs.append(f"观测 {oid}：采集组 {o['group_id']} 不存在")
        if not any(r["group_id"] == o["group_id"] for r in doc["records"]):
            errs.append(f"观测 {oid}：采集组 {o['group_id']} 下没有文件")
        for rid in o.get("records", []):
            if rid not in recs or recs[rid]["group_id"] != o["group_id"]:
                errs.append(f"观测 {oid}：记录 {rid} 不在采集组 {o['group_id']} 里")
        if fe["kind"] not in _KINDS[o["role"]]:
            errs.append(f"观测 {oid}：role = {o['role']} 不能配特征 {fe['kind']}")
        errs += [f"观测 {oid}：{fe['kind']} 缺 {k}" for k in _NEED.get(fe["kind"], ()) if k not in fe]
    both = {o["feature_id"] for o in obs if o["split"] != "holdout"} & {o["feature_id"] for o in obs if o["split"] == "holdout"}
    if both:
        errs.append(f"特征 {sorted(both)} 既用于拟合又用于盲测：留出单位是物理孔 / 位置")
    for o in obs:
        if o["split"] == "holdout" or o["role"] != "background" or "rois_m" not in o["feature"]:
            continue
        for h in obs:
            c = h["feature"].get("center_m")
            if h["split"] == "holdout" and h["group_id"] == o["group_id"] and c is not None and any(
                    r[0] <= c[0] <= r[1] and r[2] <= c[1] <= r[3] for r in o["feature"]["rois_m"]):
                errs.append(f"拟合背景 {o['observation_id']} 的框盖住了同一采集组里的盲孔 {h['observation_id']}")
    refs = [o for o in obs if o["role"] == "reference" and o["split"] == "fit"]
    if len(refs) != 1:
        errs.append(f"拟合集要正好一个参考孔观测（role = reference），现在 {len(refs)} 个")
    return errs


def read_manifest(path):
    """读清单 → (dict, 清单所在目录, 清单文件 SHA-256)；结构或语义不合格时报错并列出全部问题。"""
    path = Path(path)
    doc = json.loads(path.read_text(encoding="utf-8"))
    errs = schema_errors(doc, load_schema("undtset"))
    errs += check_undtset(doc) if not errs else []
    if errs:
        raise ValueError(f"{path.name} 不合契约：\n  " + "\n  ".join(errs))
    return doc, path.parent, _sha256_file(path)


def _load_record(rec, base, cache):
    """一个记录 → FMCData（参考增益之前，gain_db = 模拟 + 数字）。文件 SHA-256、采样率、首样本时刻、编码与清单逐项核对，冲突报错不静默覆盖。"""
    if rec["record_id"] in cache:
        return cache[rec["record_id"]]
    path = base / rec["path"]
    if rec["format"] == "tpacrec":
        raise NotImplementedError(f"{rec['path']}：.tpacrec 录播解码还没做（v3 第 10.1 节：要先与 PaStudio 官方读回逐帧对拍）")
    if _sha256_file(path) != rec["sha256"]:
        raise ValueError(f"{rec['path']}：SHA-256 与清单不符")
    if rec["tcg_on_rf"]:
        raise ValueError(f"{rec['path']}：TCG / TVG 作用在原始 RF 上，不能用于标定（v3 第 3.1 节）")
    ga, gd = rec["gain_analog_db"], rec["gain_digital_db"]
    if "unknown" in (ga["source"], gd["source"]) or ga["value_db"] is None or gd["value_db"] is None:
        raise ValueError(f"{rec['path']}：增益未知，不默认按 0 dB（v3 第 10.1 节）")
    d = load_pastudio(str(path), gain_db=ga["value_db"] + gd["value_db"])
    enc, errs = rec["encoding"], []
    if abs(d.fs - rec["fs_hz"]) > 1e-9 * d.fs:
        errs.append(f"采样率 文件 {d.fs:g} / 清单 {rec['fs_hz']:g}")
    if abs(d.t0 - rec["t_first_sample_s"]) > 1e-12:
        errs.append(f"首样本时刻 文件 {d.t0:g} / 清单 {rec['t_first_sample_s']:g} s")
    if (enc["dtype"] == "int16") != d.meta["signed"]:
        errs.append(f"编码 文件 {'int16' if d.meta['signed'] else 'uint16'} / 清单 {enc['dtype']}")
    if enc["effective_bits"] != d.meta["bits"]:
        errs.append(f"有效位 文件 {d.meta['bits']} / 清单 {enc['effective_bits']}")
    if not d.meta["signed"] and not enc.get("offset_verified"):
        errs.append("uint16 要先用能区分 Tx/Rx 的已知样本核实偏移二进制（encoding.offset_verified），不默认减 2^(B−1)")
    if rec["frames"] != [0, 0]:
        errs.append(f"单帧导出的有效帧范围只能是 [0, 0]，清单是 {rec['frames']}")
    if errs:
        raise ValueError(f"{rec['path']}：文件头与清单冲突：" + "；".join(errs))
    d.meta.update(record_id=rec["record_id"], averaging=rec["averaging"])
    cache[rec["record_id"]] = d
    return d


def _frames_of(man, base, o, cache):
    """观测引用的帧（默认它所在采集组的全部记录，按清单顺序）：同一组 = 同一安装、同一位置的原地重复帧。"""
    ids = o.get("records") or [r["record_id"] for r in man["records"] if r["group_id"] == o["group_id"]]
    recs = {r["record_id"]: r for r in man["records"]}
    return [_load_record(recs[i], base, cache) for i in ids]


def _flaw(fe):
    if fe["kind"] == "sdh":
        return SDH(tuple(fe["center_m"]), fe["radius_m"])
    return FBH(tuple(fe["center_m"]), fe["diameter_m"], fe.get("angle_deg", 0.0))


def _geom(probe):
    return {k.name: getattr(probe, k.name) for k in fields(WedgeArray)}


def _material(d):
    return None if d is None else Material(**d)


def _read(fmc, probe, wedge, part, mode, flaw, rd):
    """同一读法：缺陷中心 ±box 框内 TFM 包络最大值，峰附近细读（expcal._peak）。"""
    c = np.asarray(flaw.center, float)
    bx = _grid(c[0] - rd["box_m"], c[0] + rd["box_m"], c[1] - rd["box_m"], c[1] + rd["box_m"], rd["step_m"])
    return _peak(np.asarray(fmc.rf, float), fmc.fs, fmc.t0, probe, wedge, part, mode, bx, im.tof(probe, wedge, part, bx, mode))[0]


def _predict(probe, wedge, part, mode, flaw, rd, fs):
    """probe / part 正演同一缺陷，按同一读法读幅值（参考增益下的线性单位）。"""
    c = np.asarray(flaw.center, float)
    bx = _grid(c[0] - rd["box_m"], c[0] + rd["box_m"], c[1] - rd["box_m"], c[1] + rd["box_m"], 1e-3)
    t0, n_t = _span(im.tof(probe, wedge, part, bx, mode), fs, 4 / (probe.bw * probe.f0))
    return _read(FMCData(simulate_fmc(probe, wedge, part, None, [flaw], mode, fs, n_t, t0=t0), fs, t0), probe, wedge, part,
                 mode, flaw, rd)


def _paths(probe, wedge, part, mode, pts):
    """阵列中心到各点的工件内往返声程和折射角（度）：验证域（scope）用。"""
    c = np.array([[probe.x_center, -probe.height]])
    if wedge is None:
        d = pts - [probe.x_center, 0.0]
        return 2 * np.hypot(*d.T), np.degrees(np.arctan2(d[:, 0], d[:, 1]))
    ray = fermat(c, pts, wedge.cl, part.c(mode))
    return 2 * ray["r2"], np.degrees(np.arcsin(np.clip(ray["sin2"], -1, 1)))


# ---------------------------------------------------------------- fit

def fit(manifest, out=None):
    """.undtset.json → (冻结快照 dict（带 sha256）, calibrate_environment 的 (part, probe, noise_rms, eta, report))。
    只读 split = fit / qc 的观测引用的文件（holdout 的文件一个都不打开）。观测 → calibrate_environment 的输入：
      air（qc）→ 对空诊断；attenuation：backwall 一个厚度 = 单板多次回波（有 interface 时 B1b）、多个厚度 = 阶梯首次回波，
      sdh / fbh 多深度孔 → fit_attenuation_flaws；reference（正好一个）→ S(f)；background（ROI 相同的各位置；与参考孔同一采集组的
      那个位置算参考位置）→ η_eff。采集组 = 同一安装、同一位置，组里的多条记录就是原地重复帧。
    快照里是 validate 预测要用的全部东西（标定后的复谱、材料、噪底、η、各 ROI 的晶粒模型功率、参考孔冻结幅值、读法），
    以及公平基线（手册名义材料 + 名义谱单点增益 + 训练区常数背景）和解盲前写定的验收门限——解盲后不许再动。"""
    man, base, man_sha = read_manifest(manifest)
    st = man["setup"]
    probe, wedge, nominal, mode = WedgeArray(**st["probe"]), _material(st["wedge"]), Material(**st["material"]), st["mode"]
    G = float(st["ref_gain_db"])
    rd = dict(dict(box_m=4e-3, step_m=0.2e-3), **st.get("reading", {}))
    gr = dict(dict(seeds=[0, 1, 2, 3], step_m=0.2e-3, per_cell=2, eta0_per_m=1.0), **st.get("grain", {}))
    use = [o for o in man["observations"] if o["split"] in ("fit", "qc")]
    cache, warns = {}, []

    def frames(o):
        return _frames_of(man, base, o, cache)

    def role(r):
        return [o for o in use if o["role"] == r]

    air = role("air")
    air = frames(air[0])[0] if air else None
    att = role("attenuation")
    bws = [o for o in att if o["feature"]["kind"] == "backwall"]
    backwall = None
    if len(bws) == 1:
        fe = bws[0]["feature"]
        backwall = dict(fmc=frames(bws[0]), T=fe["thickness_m"], orders=tuple(fe.get("orders", (1, 2))))
        if "interface" in fe:
            backwall["interface"] = (np.asarray(fe["interface"]["f_hz"], float), np.asarray(fe["interface"]["r_abs"], float))
    elif bws:
        backwall = dict(fmc=[frames(o) for o in bws], T=[o["feature"]["thickness_m"] for o in bws])
    flaws = [FlawShot(_flaw(o["feature"]), frames(o)) for o in att if o["feature"]["kind"] in ("sdh", "fbh")] or None
    ref_o = role("reference")[0]
    ref_flaw, ref_frames = _flaw(ref_o["feature"]), frames(ref_o)
    bgs = role("background")
    grain = None
    if bgs:
        rois = [tuple(r) for r in bgs[0]["feature"]["rois_m"]]
        if any([tuple(r) for r in o["feature"]["rois_m"]] != rois for o in bgs):
            raise ValueError("拟合集各背景位置的 ROI（相对探头）要相同：η 的跨位置统计按同一组框算")
        grain = dict(fmc=ref_frames, ref_flaw=ref_flaw, noise_roi=rois, T=st.get("thickness_m"),
                     background=[frames(o) for o in bgs if o["group_id"] != ref_o["group_id"]],
                     ref_background=any(o["group_id"] == ref_o["group_id"] for o in bgs), seeds=tuple(gr["seeds"]),
                     step=gr["step_m"], per_cell=gr["per_cell"], eta0=gr["eta0_per_m"])
    if any(d.meta["averaging"]["mode"] == "moving" for d in cache.values()):
        warns.append("有记录开着硬件滑动平均：重复帧不独立，按 1/M 缩放的噪底不可信（看 GrainFit.positions 的 independent）")
    env = calibrate_environment(probe, wedge, nominal, mode, air=air, backwall=backwall, flaws=flaws, ref=(ref_frames, ref_flaw),
                                grain=grain, fix_n=st.get("fix_n", 2.0), ref_gain_db=G)
    part, pc, noise_rms, eta, rep = env
    g = rep.grain
    ref_mean = _mean_frame(ref_frames, warns, G)
    a_ref = _read(ref_mean, probe, wedge, part, mode, ref_flaw, rd)
    gain0 = a_ref / _predict(probe, wedge, nominal, mode, ref_flaw, rd, ref_mean.fs)
    rec0 = next(r for r in man["records"] if r["record_id"] == ref_frames[0].meta["record_id"])
    pts = [np.asarray(_flaw(o["feature"]).center, float) for o in use if o["feature"]["kind"] in ("sdh", "fbh")]
    if g is not None:
        pts += [np.array([x, z]) for r in grain["noise_roi"] for x in r[:2] for z in r[2:]]
    path, ang = _paths(probe, wedge, part, mode, np.array(pts))
    n = np.array([len(_grid(*r, gr["step_m"])) for r in grain["noise_roi"]], float) if g is not None else None
    sp = rep.spectrum
    snap = dict(
        kind="undt_frozen_snapshot", version=1, tool_version=TOOL, created_utc=datetime.now(timezone.utc).isoformat(),
        manifest_sha256=man_sha, dataset_id=man["dataset_id"], profile_id=st.get("profile_id", man["dataset_id"]),
        fit_observations=[o["observation_id"] for o in use if o["split"] == "fit"],
        qc_observations=[o["observation_id"] for o in use if o["split"] == "qc"],
        setup=dict(mode=mode, ref_gain_db=G, probe=_geom(probe), probe_id=st.get("probe_id", "probe"), wedge=st["wedge"],
                   material_batch=st.get("material_batch", nominal.name), instrument=st.get("instrument", "unknown"),
                   excitation=st.get("excitation", "unknown"), reading=rd, grain=gr),
        acquisition=dict(fs_hz=rec0["fs_hz"], gain_analog_db=rec0["gain_analog_db"]["value_db"],
                         gain_digital_db=rec0["gain_digital_db"]["value_db"], filter=rec0["filter"], averaging=rec0["averaging"],
                         channel_mask=(rep.noise.good.astype(int) | np.eye(probe.n_el, dtype=int)) if rep.noise else
                         np.ones((probe.n_el, probe.n_el), int)),
        calibrated=dict(
            probe=dict(f_hz=pc.f_cal, re=pc.s_cal.real, im=pc.s_cal.imag, fs_hz=sp["fs"], n_t=sp["n_t"],
                       diagnostics=dict(tx_db=sp["tx_db"], rx_db=sp["rx_db"], trends=sp["trends"], warnings=sp["warnings"])),
            material=asdict(part),
            attenuation=[dict(mode=a.mode, method=a.method, status=a.status, alpha_db_per_mm=a.alpha_db_per_mm,
                              sigma_alpha=a.sigma_alpha, f_ref=a.f_ref, n_status=a.n_status, n_estimate=a.n_estimate,
                              n_used=a.n_used, n_source=a.n_source, gate=a.gate) for a in rep.attenuation],
            noise=dict(noise_rms_rf_equiv=noise_rms if g is not None and g.noise_rms_rf_equiv is not None else None,
                       noise_rms_air=rep.noise.noise_rms if rep.noise else None,
                       p_rand_img_single=None if g is None or g.p_rand_img is None else float((n * g.p_rand_img).sum() / n.sum()),
                       independent=None if g is None else all(p["independent"] is not False for p in g.positions)),
            grain=None if g is None else dict(
                status=g.status, eta=g.eta if g.status == "identified" else None, eta_ci=g.eta_ci if g.status == "identified" else None,
                eta_upper=g.eta_upper, eta0=gr["eta0_per_m"], q_mean=g.q_mean, se=g.se, dof=g.dof, q=g.q,
                rois=grain["noise_roi"], p_sim=[r["p_sim"] for r in g.rois], a_flaw_exp=g.a_flaw_exp, a_flaw_sim=g.a_flaw_sim,
                positions=len(g.positions), frames=[p["frames"] for p in g.positions], snr_grain_vs_rand_db=g.snr_grain_vs_elec_db),
            reference=dict(observation_id=ref_o["observation_id"], feature=ref_o["feature"], amplitude=a_ref)),
        baseline=dict(material=asdict(nominal), gain=gain0, background_power=None if g is None else float(np.mean(
            [(n * p["p_tot"]).sum() / n.sum() for p in g.positions]))),
        scope=dict(path_m=[path.min(), path.max()], angles_deg=[ang.min(), ang.max()],
                   flaw_types=sorted({o["feature"]["kind"] for o in use if o["feature"]["kind"] in ("sdh", "fbh", "backwall")})),
        acceptance=dict(ACCEPTANCE, **man.get("acceptance", {})),
        warnings=warns + rep.warnings)
    snap = _seal(snap)
    _write(snap, out)
    return snap, env


# ---------------------------------------------------------------- validate

def _row(o, quantity, meas, pred, base, k, tol):
    err, base_err = k * np.log10(pred / meas), k * np.log10(base / meas)
    return dict(observation_id=o["observation_id"], feature_id=o["feature_id"], quantity=quantity, measured=meas, predicted=pred,
                baseline=base, error_db=err, baseline_error_db=base_err, tolerance_db=tol, passed=bool(abs(err) <= tol))


def validate(snapshot, manifest, out=None):
    """冻结快照 + 清单 → 盲测对照表（v3 第 8.2 节）。只读 split = holdout 的观测；快照、清单的 SHA-256 先核对（清单在 fit 之后改过、
    快照被改过都拒绝），预测只用快照里的参数——不回写、不调门、不选带、不挑 ROI。
      盲孔：实测 A_meas（重复帧线性平均、换到参考增益）、本方案 A_pred（标定后的复谱 + 材料正演）、基线 A_base（手册名义材料 + 名义谱
            × 单点增益），同一读法，误差 20 lg(A_pred / A_meas)。
      盲背景：实测单帧背景功率 P_meas = (1/M) Σ_m ⟨|Z_m|²⟩（同一算子、同一 ROI），本方案 P_pred = (η_eff/η0)·P̄_sim + noise_rms²·P_white
            （晶粒模型功率按 ROI 取快照里的；随机噪底按式 (7) 的等效输入经同一算子），基线 = 训练区常数背景，误差 10 lg(P_pred / P_meas)。
      两者都有时另给合成 SNR 误差 = 孔误差 − 背景误差。passed：孔、背景每项都在解盲前写定的门限里。
    shortcut: 盲背景的 ROI 要与拟合背景同几何（相对探头），新几何需补算晶粒模型，这里直接报错。"""
    snap = _load(snapshot)
    _check_seal(snap)
    man, base, man_sha = read_manifest(manifest)
    if man_sha != snap["manifest_sha256"]:
        raise ValueError("清单在 fit 之后改过（SHA-256 不符）：盲测必须用冻结时的同一份清单")
    S, C, Bl, acc = snap["setup"], snap["calibrated"], snap["baseline"], snap["acceptance"]
    mode, G, rd = S["mode"], S["ref_gain_db"], S["reading"]
    nominal_probe, wedge = WedgeArray(**S["probe"]), _material(S["wedge"])
    cal = CalibratedProbe(**S["probe"], f_cal=np.asarray(C["probe"]["f_hz"]),
                          s_cal=np.asarray(C["probe"]["re"]) + 1j * np.asarray(C["probe"]["im"]))
    part, nominal = Material(**C["material"]), Material(**Bl["material"])
    hold = [o for o in man["observations"] if o["split"] == "holdout"]
    if not hold:
        raise ValueError("清单里没有 holdout 观测：没有盲测")
    cache, rows = {}, []
    for o in hold:
        fe, fr = o["feature"], _frames_of(man, base, o, cache)
        if fe["kind"] in ("sdh", "fbh"):
            fl, mean = _flaw(fe), _mean_frame(fr, [], G)
            rows.append(_row(o, "hole_amplitude", _read(mean, nominal_probe, wedge, part, mode, fl, rd),
                             _predict(cal, wedge, part, mode, fl, rd, mean.fs),
                             Bl["gain"] * _predict(nominal_probe, wedge, nominal, mode, fl, rd, mean.fs), 20, acc["hole_amplitude_db"]))
        elif fe["kind"] == "roi":
            gm = C["grain"]
            if gm is None:
                raise ValueError("快照里没有晶粒模型（拟合集没有背景观测），盲背景预测不了")
            known = [tuple(r) for r in gm["rois"]]
            rois = [tuple(r) for r in fe["rois_m"]]
            if any(r not in known for r in rois):
                raise ValueError(f"盲背景 {o['observation_id']} 的 ROI 不在拟合背景的几何里（shortcut：新几何要补算晶粒模型）")
            rfs, fs, t0 = _stack(fr, G, [], o["observation_id"])
            rfs = rfs - rfs.mean(-1, keepdims=True)
            n_t = rfs.shape[-1]
            fc = im._fc(im._hilbert_spec(rfs.mean(0)), fs)
            taus = [im.tof(nominal_probe, wedge, part, _grid(*r, S["grain"]["step_m"]), mode) for r in rois]
            n = np.array([t.shape[1] for t in taus], float)
            p_meas = np.array([np.mean([np.mean(np.abs(_complex_tfm(rf, fs, t0, t, fc)) ** 2) for rf in rfs]) for t in taus])
            eta = gm["eta"] if gm["status"] == "identified" else 0.0
            sig = C["noise"]["noise_rms_rf_equiv"] or C["noise"]["noise_rms_air"] or 0.0
            p_pred = np.array([eta / gm["eta0"] * gm["p_sim"][known.index(r)] + sig ** 2 * tfm_noise_power(t, n_t, fs, t0, fc).mean()
                               for r, t in zip(rois, taus)])
            rows.append(_row(o, "background_power", float((n * p_meas).sum() / n.sum()), float((n * p_pred).sum() / n.sum()),
                             Bl["background_power"], 10, acc["background_power_db"]))
    for h in [r for r in rows if r["quantity"] == "hole_amplitude"]:
        for b in [r for r in rows if r["quantity"] == "background_power"]:
            rows.append(dict(observation_id=f"{h['observation_id']}|{b['observation_id']}", feature_id=None, quantity="snr",
                             measured=None, predicted=None, baseline=None, error_db=h["error_db"] - b["error_db"],
                             baseline_error_db=h["baseline_error_db"] - b["baseline_error_db"], tolerance_db=None, passed=None))
    main = [r for r in rows if r["quantity"] != "snr"]
    report = _jsonable(dict(kind="undt_validation", tool_version=TOOL, snapshot_sha256=snap["sha256"], manifest_sha256=man_sha,
                            holdout_observations=[o["observation_id"] for o in hold], rows=rows,
                            passed=bool(main) and all(r["passed"] for r in main),
                            beats_baseline=bool(main) and all(abs(r["error_db"]) <= abs(r["baseline_error_db"]) for r in main)))
    _write(report, out)
    return report


# ---------------------------------------------------------------- publish

def _param(estimate, used, source, status, sigma=None, **extra):
    return dict(estimate=estimate, value_used=used, source=source, status=status, sigma=sigma, **extra)


def _worst(statuses):
    return min(statuses, key=SEVERITY.index)


def publish(snapshot, validation=None, out=None):
    """冻结快照（+ 盲测报告）→ 自包含 .undtcal.json（v3 第 10.2 节六个分组，各带 status），过 Schema 和语义校验后写出。
    盲测通过才是 validated，没盲测或没达标照样能存，但标 research_only。衰减只有 identified 的才 reusable（能入材料库）；
    n 辨识不了时 estimate = null、value_used = 2.0、source = fixed_prior；η_eff 绑定材料批次、波型、参考频率、频带、算子、模型版本；
    实测图像随机功率与仿真等效输入分开存。chain_response 是直接替换名义谱的最终相量 S_cal（不是待乘的修正量 H）。"""
    snap = _load(snapshot)
    _check_seal(snap)
    v = None if validation is None else _load(validation)
    if v is not None and v["snapshot_sha256"] != snap["sha256"]:
        raise ValueError("盲测报告不是这份快照的（snapshot_sha256 不符）")
    status = "validated" if v is not None and v["passed"] else "research_only"
    S, C, acq = snap["setup"], snap["calibrated"], snap["acquisition"]
    mode, part = S["mode"], Material(**C["material"])
    f = np.asarray(C["probe"]["f_hz"], float)
    s = np.asarray(C["probe"]["re"]) + 1j * np.asarray(C["probe"]["im"])
    on = np.abs(s) > 1e-3 * np.abs(s).max()
    w = np.abs(s[on]) ** 2
    tau = float(np.polyfit(f[on], np.unwrap(np.angle(s[on])), 1, w=np.sqrt(w))[0] / (2 * np.pi))   # e^{-iωt}：延时 τ ↔ 相位 +ωτ
    band = [float(f[on].min()), float(f[on].max())]
    op = dict(kind="tfm", view=f"{mode}-{mode}", envelope=True, roi_step_m=S["grain"]["step_m"], model_contract_id=MODEL_CONTRACT)
    modes = {}
    for mo in ("L", "T") if part.ct > 0 else ("L",):
        a = next((x for x in C["attenuation"] if x["mode"] == mo), None)
        db = part.att_l if mo == "L" else part.att_t
        np_m = db * 1e3 / DB_PER_NP
        if a is None:
            modes[mo] = dict(alpha_ref_np_per_m=_param(None, np_m, "handbook", "fixed_prior"), f_ref_hz=part.f_ref,
                             n=_param(None, part.att_n, "handbook", "fixed_prior"), method="handbook", reusable=False)
        else:
            nn = (_param(a["n_estimate"], a["n_used"], "fit", "identified") if a["n_status"] == "identified" else
                  _param(None, a["n_used"], "fixed_prior", a["n_status"]))
            modes[mo] = dict(alpha_ref_np_per_m=_param(np_m, np_m, "fit", a["status"], a["sigma_alpha"] * 1e3 / DB_PER_NP),
                             f_ref_hz=a["f_ref"], n=nn, method=a["method"], reusable=a["status"] == "identified")
    gm = C["grain"]
    bind = dict(material_batch=S["material_batch"], mode=mode, f_ref_hz=part.f_ref, band_hz=band, operator=op)
    if gm is None:
        eta = _param(None, None, "none", "not_identified", ci=None, upper=None, binding=bind)
    elif gm["status"] == "identified":
        eta = _param(gm["eta"], gm["eta"], "fit", "identified", gm["eta"] * gm["se"] / gm["q_mean"], ci=gm["eta_ci"], upper=None,
                     binding=bind)
    else:
        eta = _param(None, None, "fit", gm["status"], None, ci=None, upper=gm["eta_upper"], binding=bind)
    noise = C["noise"]
    roi = None if gm is None else gm["rois"]
    rand = dict(value=noise["p_rand_img_single"], unit="image_power_at_ref_gain", operator=op, roi_m=roi, frames="single",
                status="identified" if noise["p_rand_img_single"] is not None else "not_identified")
    equiv = dict(value=noise["noise_rms_rf_equiv"], unit="rf_count_at_ref_gain", operator=op, roi_m=roi,
                 injection="after_chain_response_before_imaging",
                 status="identified" if noise["noise_rms_rf_equiv"] is not None else "not_identified")
    mb_status = _worst([m["alpha_ref_np_per_m"]["status"] for m in modes.values() if m["method"] != "handbook"]
                       + [eta["status"], equiv["status"]])
    rows = [] if v is None else v["rows"]
    hold = [r for r in rows if r["quantity"] != "snr"]
    doc = dict(
        identity=dict(schema_version="undtcal/1", profile_id=snap["profile_id"], tool_version=TOOL, model_contract_id=MODEL_CONTRACT,
                      required_features=dict(file="undtcal/1", physics=MODEL_CONTRACT, abi=4),
                      created_utc=datetime.now(timezone.utc).isoformat(), status=status),
        acquisition=dict(instrument=S["instrument"], probe_id=S["probe_id"], probe=S["probe"], wedge=S["wedge"],
                         excitation=S["excitation"], filter=acq["filter"], fs_hz=acq["fs_hz"],
                         time_zero="t = 首样本相对触发时刻 + k/fs（PaStudio sim.t0 = A 扫起点 + 时间零点）",
                         gain_analog_db=acq["gain_analog_db"], gain_digital_db=acq["gain_digital_db"], ref_gain_db=S["ref_gain_db"],
                         tcg_on_rf=False, averaging=acq["averaging"], channel_mask=acq["channel_mask"], status="identified"),
        chain_response=dict(kind="full_two_way_chain", f_hz=f, re=s.real, im=s.imag, phasor_convention="exp(-i*omega*t)",
                            reference_time_s=0.0, fft_normalization="numpy.fft.rfft 未归一化；S_cal 直接替换名义谱，每收发对乘一次",
                            fs_hz=C["probe"]["fs_hz"], n_t=C["probe"]["n_t"], band_hz=band,
                            interpolation="去掉 interp_delay_s 的线性相位后实虚部线性插值，带外置零", interp_delay_s=tau,
                            status="identified"),
        material_background=dict(material_batch=S["material_batch"], modes=modes,
                                 dispersion="0 < n < 2 用局部 Kramers-Kronig 带内色散，n ≥ 2 无色散（v3 式 (4)）",
                                 eta_eff_per_m=eta, p_rand_img_single=rand, noise_rms_rf_equiv=equiv, status=mb_status),
        amplitude_reference=dict(unit="adc_count_at_ref_gain", reference_id=C["reference"]["observation_id"],
                                 amplitude=C["reference"]["amplitude"],
                                 reading=dict(operator="tfm_envelope_box_max", view=f"{mode}-{mode}", box_m=S["reading"]["box_m"],
                                              step_m=S["reading"]["step_m"], fine_read="峰附近 ±0.6 mm、0.1 mm 网格"),
                                 normalization="none", fsh_mapping=None, status="identified"),
        scope_evidence=dict(probe_id=S["probe_id"], mode=mode, band_hz=band, path_m=snap["scope"]["path_m"],
                            angles_deg=snap["scope"]["angles_deg"], flaw_types=snap["scope"]["flaw_types"], imaging=op,
                            fit_ids=snap["fit_observations"], holdout_ids=[] if v is None else v["holdout_observations"],
                            results=rows, baseline=snap["baseline"], acceptance=snap["acceptance"],
                            n_samples=dict(holdout=len(hold), positions=None if gm is None else gm["positions"],
                                           frames=None if gm is None else gm["frames"]),
                            interval_type="parameter_ci（参数置信区间，不是重新耦合后的预测区间）",
                            manifest_sha256=snap["manifest_sha256"], snapshot_sha256=snap["sha256"], status=status))
    doc = _jsonable(doc)
    errs = schema_errors(doc, load_schema("undtcal")) + check_undtcal(doc)
    if errs:
        raise ValueError("组装出的 .undtcal.json 不合契约：\n  " + "\n  ".join(errs))
    _write(doc, out)
    return doc


def check_undtcal(doc):
    """.undtcal.json 的语义校验（结构由 Schema 管）：复谱频点严格递增、有限、不过 Nyquist，f / re / im 等长，频带在频点范围里；
    n 的状态与取值一致（not_identified ⇒ estimate = null、value_used = 2.0、source = fixed_prior）；只有 identified 的衰减 reusable；
    η_eff：identified 要有点估计，below_detection 要有上界、没有点估计，clutter_contaminated 两者都没有；
    validated ⇔ 证据里有盲测结果且全部通过。"""
    errs = []
    ch = doc["chain_response"]
    f, re_, im_ = (np.asarray(ch[k], float) for k in ("f_hz", "re", "im"))
    if not len(f) == len(re_) == len(im_):
        errs.append("chain_response：f_hz、re、im 长度不等")
    elif not np.all(np.isfinite(np.r_[f, re_, im_])):
        errs.append("chain_response：有非有限值")
    elif np.any(np.diff(f) <= 0):
        errs.append("chain_response：f_hz 不严格递增")
    elif f[-1] > ch["fs_hz"] / 2 * (1 + 1e-12):
        errs.append("chain_response：频点超过 Nyquist")
    elif not f[0] <= ch["band_hz"][0] <= ch["band_hz"][1] <= f[-1]:
        errs.append("chain_response：band_hz 不在频点范围里")
    mb = doc["material_background"]
    for mo, p in mb["modes"].items():
        n, a = p["n"], p["alpha_ref_np_per_m"]
        if n["status"] == "not_identified" and not (n["estimate"] is None and n["value_used"] == 2.0 and n["source"] == "fixed_prior"):
            errs.append(f"{mo} 波 n：not_identified 要 estimate = null、value_used = 2.0、source = fixed_prior")
        if n["status"] == "identified" and (n["estimate"] is None or n["value_used"] != n["estimate"]):
            errs.append(f"{mo} 波 n：identified 要有 estimate 且 value_used = estimate")
        if p["reusable"] and a["status"] != "identified":
            errs.append(f"{mo} 波衰减：{a['status']} 不能 reusable（只有 identified 的能入材料库）")
        if a["value_used"] is None:
            errs.append(f"{mo} 波衰减：value_used 不能为空（正演要用）")
    e = mb["eta_eff_per_m"]
    if e["status"] == "identified" and e["estimate"] is None:
        errs.append("η_eff：identified 却没有点估计")
    if e["status"] == "below_detection" and (e["upper"] is None or e["estimate"] is not None):
        errs.append("η_eff：below_detection 要给上界、不给点估计")
    if e["status"] == "clutter_contaminated" and (e["estimate"] is not None or e["upper"] is not None):
        errs.append("η_eff：clutter_contaminated 不报晶粒点估计也不报上界")
    se, ident = doc["scope_evidence"], doc["identity"]["status"]
    if se["status"] != ident:
        errs.append("scope_evidence.status 与 identity.status 不一致")
    main = [r for r in se["results"] if r["quantity"] != "snr"]
    if ident == "validated" and not (main and all(r["passed"] for r in main)):
        errs.append("validated 要有盲测结果且全部在门限里")
    return errs


# ---------------------------------------------------------------- CLI

def main(argv=None):
    ap = argparse.ArgumentParser(prog="python -m undt.expcal", description="实验标定三步闭环：fit → validate → publish（v3 第 9 节）")
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("fit", help="只读拟合 / 质控集，写冻结快照")
    p.add_argument("manifest")
    p.add_argument("-o", "--out", required=True)
    p = sub.add_parser("validate", help="冻结快照对留出集盲测，写对照表")
    p.add_argument("snapshot")
    p.add_argument("manifest")
    p.add_argument("-o", "--out", required=True)
    p = sub.add_parser("publish", help="组装自包含 .undtcal.json")
    p.add_argument("snapshot")
    p.add_argument("validation", nargs="?")
    p.add_argument("-o", "--out", required=True)
    a = ap.parse_args(argv)
    if a.cmd == "fit":
        snap, _ = fit(a.manifest, a.out)
        print(f"snapshot {a.out} sha256 {snap['sha256']}")
    elif a.cmd == "validate":
        rep = validate(a.snapshot, a.manifest, a.out)
        print(f"validation {a.out} passed={rep['passed']} beats_baseline={rep['beats_baseline']}")
    else:
        doc = publish(a.snapshot, a.validation, a.out)
        print(f"undtcal {a.out} status={doc['identity']['status']}")
    return 0
