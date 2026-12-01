"""实验标定的数据契约与三步闭环（契约 v2）：.undtset.json 清单 → fit（只读 split = fit / qc 的观测，产出冻结快照）
→ validate（只用冻结快照预测 split = holdout 的盲孔、盲背景，与公平基线同台对照，不回写任何参数）→ publish（组装自包含 .undtcal.json）。

  python -m undt.expcal fit      数据集.undtset.json -o 快照.json [--system 已有档案.undtcal.json] [--fix-n 2]
  python -m undt.expcal validate 快照.json 数据集.undtset.json -o 盲测.json
  python -m undt.expcal publish  快照.json [盲测.json] -o 档案.undtcal.json
  python -m undt.expcal sensitivity 数据集.undtset.json --fix-n 1 2 4 -o 对照.json

系统量（整链复谱 G0·S(f)、系统零点 t0、各增益档噪底）随探头和仪器走，材料量（声速、衰减、晶粒 η_eff）随工件走，档案里分成 system / material
两节、各带编号和 SHA-256。清单里每个采集组指向一种材料：参考试块的材料（setup.reference_material_id）上标系统，目标材料
（setup.target_material_id，缺省同参考材料 = 同批一步标定）不同时用冻结的系统单独标它的声速、衰减、η；--system 直接沿用已发布档案的
system 节（原样、哈希不变），只标材料。
通用机制（不为任何试块写特例）：gate_s 时间门同时加在实测和预测上（缺省由预测到时 + 脉宽自动生成；给了 sidewall_e_m 时自动门收在最早
侧壁波之前），削波只在门内判、门内削波硬拒收；孔幅值读数框按时间域自适应 max(k·脉宽, 到时不确定度)；验收门限 = max(下限, k·重耦合散差)。

Schema 在仓库根 contracts/calibration/（Python / C# / C++ 共用，黄金样例在 golden/）；JSON Schema 管结构（schema_errors 只认这两份 Schema
用到的关键字子集，不依赖 jsonschema 包），语义校验（频率单调、数组等长、状态与取值一致、留出隔离……）在 check_undtset / check_undtcal。
快照、档案各节的 SHA-256 都按规范化 JSON（键排序、紧凑分隔、UTF-8）算，与缩进、键序无关。单位 SI。
"""
import argparse
import hashlib
import json
import re
from dataclasses import asdict, fields, replace
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

from . import imaging as im
from .data import FMCData
from .engine import cal_late
from .expcal import (NP_M_TO_DB_MM, FlawShot, _bounce, _complex_tfm, _covers, _dc, _flaw_paths, _gate_slice, _gated, _grid, _mean_frame,
                     _mean_rf, _peak, _peak_abs, _span, _stack, _with_att, calibrate_environment, check_gain_linearity, check_window_timing, echo_delay,
                     estimate_rf_noise, fit_attenuation_backwall, fit_attenuation_flaws, fit_grain_noise, fit_velocity, noise_at, tfm_noise_power)
from .forward import simulate_fmc
from .materials import DB_PER_NP, Material
from .pastudio import load_pastudio
from .physics import fermat
from .probe import CalibratedProbe, WedgeArray, tx_shots, tx_sources
from .scatter import SDH, DiscFBH

CONTRACTS = Path(__file__).resolve().parents[2] / "contracts" / "calibration"
TOOL = "undt.expcal/3"
FILE = "undtcal/2"
MODEL_CONTRACT = "undt-tg-auld-2d/3"         # Thompson-Gray / Auld 互易测量模型、e^{-iωt}、irfft 出口唯一一次共轭（engine/SPEC.md）
# 接触耦合本身常有 1–2 dB 的重复性：门限下限按它定，再随实测的重耦合散差放宽（清单可覆写）
ACCEPTANCE = dict(fit_floor_db=2.0, holdout_floor_db=3.0, k_remount=2.0)
READING = dict(step_m=0.2e-3, k_pulse=3.0, velocity_rel_unc=0.01)   # 手册声速常偏约 1 %：没标声速时到时不确定度按它算
SEVERITY = ("clutter_contaminated", "apparent_only", "not_identified", "below_detection", "fixed_prior", "identified")
HOLES, PLANES = ("sdh", "fbh"), ("backwall", "plane")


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

_ECHOES = {"echo", "sdh", "fbh", "backwall", "plane"}
_KINDS = dict(air={"air"}, noise=_ECHOES | {"air", "roi"}, linearity=_ECHOES, timing=_ECHOES, velocity=set(HOLES + PLANES),
              attenuation={"sdh", "fbh", "backwall"}, reference=set(HOLES), hole=set(HOLES), background={"roi"})
_NEED = dict(sdh=("center_m", "radius_m"), fbh=("center_m", "diameter_m"), backwall=("thickness_m",), plane=("depth_m",),
             roi=("rois_m",))


def _boxes(fe):
    """特征在探头坐标里的空间范围 [(x0, x1, z0, z1)]：孔 = 中心 ± 半径 / 半直径，底面 / 平面 = 那个深度的整条线，背景 = 各框；echo、air 没有几何（None）。"""
    if fe["kind"] in HOLES:
        (x, z), a = fe["center_m"], fe.get("radius_m", fe.get("diameter_m", 0.0) / 2)
        return [(x - a, x + a, z - a, z + a)]
    if fe["kind"] in PLANES:
        d = fe.get("thickness_m", fe.get("depth_m"))
        return [(-np.inf, np.inf, d, d)]
    return [tuple(r) for r in fe["rois_m"]] if fe["kind"] == "roi" else None


def _overlap(a, b, ta=None, tb=None):
    """两条观测（同一份数据或同一位置上）是不是读了同一段声学数据：两边都有时段时比时段——ta、tb 是共用记录时实际读的时段
    （check_undtset 给），不给就看显式门（背景框的门只是框回波时段的包络，不算）；都有几何时比几何；哪一维相交都算重叠，
    哪一维都比不了也算（宁可误拦）。闭区间。"""
    ga, gb = (t or (o.get("gate_s") if o["feature"]["kind"] != "roi" else None) for t, o in ((ta, a), (tb, b)))
    ba, bb = _boxes(a["feature"]), _boxes(b["feature"])
    if ga and gb and ga[0] <= gb[1] and gb[0] <= ga[1]:
        return True
    if ba and bb and any(p[0] <= q[1] and q[0] <= p[1] and p[2] <= q[3] and q[2] <= p[3] for p in ba for q in bb):
        return True
    return not ((ga and gb) or (ba and bb))


def _tx_of(rec):
    """记录的发射方式：单阵元全矩阵 None；CTFM 分组发射 (tx_first, tx_count, step)（缺的项为 None，check_undtset 报错）。"""
    m = rec["tx_rx_map"]
    return None if m["kind"] == "ctfm_single_element" else tuple(m.get(k) for k in ("tx_first", "tx_count", "step"))


def _tx_text(p):
    return "单阵元全矩阵" if p is None else f"CTFM 从 {p[0]} 号起每次 {p[1]} 个、步进 {p[2]}"


def check_undtset(doc):
    """.undtset.json 的语义校验（结构由 Schema 管）：编号唯一、引用能解析（材料、采集组、记录）、观测的 role 与特征类型相符、
    拟合集至多一个参考孔特征且在参考材料上（多条 = 重耦合）、remount 观测确有另一次安装、线性度 / 对时观测成组、平底孔要阵元长度 > 0、
    留出隔离（同一个 feature_id 不能既在 fit / qc 又在 holdout；盲测和拟合 / 质控观测共用记录、文件内容相同或在同一试块同一位置时，
    门或几何不能相交；共用记录时没给门的孔 / 平面按预测到时 ± 读数框比时段——同一帧里互不重叠的独立 ROI 照样可以分开用，
    同一帧同一个门换个 feature_id 冒充盲孔、空间上分开但到时重叠的两个孔一个拟合一个盲测都不行）、采集配置的
    element_offset 与 setup.first_element 一致。"""
    errs, st = [], doc["setup"]
    for key, items in (("record_id", doc["records"]), ("group_id", doc["acquisition_groups"]),
                       ("observation_id", doc["observations"]), ("material_id", doc["materials"])):
        seen = [x[key] for x in items]
        dup = sorted({v for v in seen if seen.count(v) > 1})
        if dup:
            errs.append(f"{key} 重复：{dup}")
    mats = {m["material_id"] for m in doc["materials"]}
    for k in ("reference_material_id", "target_material_id"):
        if k in st and st[k] not in mats:
            errs.append(f"setup.{k} = {st[k]} 不在 materials 里")
    groups = {g["group_id"]: g for g in doc["acquisition_groups"]}
    for g in groups.values():
        if g["material_id"] is not None and g["material_id"] not in mats:
            errs.append(f"采集组 {g['group_id']}：材料 {g['material_id']} 不在 materials 里")
    recs = {r["record_id"]: r for r in doc["records"]}
    for r in doc["records"]:
        if r["group_id"] not in groups:
            errs.append(f"记录 {r['record_id']}：采集组 {r['group_id']} 不存在")
        if r["frames"][0] > r["frames"][1]:
            errs.append(f"记录 {r['record_id']}：有效帧范围 {r['frames']} 倒了")
    obs = doc["observations"]
    for r in doc["records"]:
        p = _tx_of(r)
        if p is None:
            continue
        try:
            tx_shots(st["probe"]["n_el"], p)
        except ValueError:
            errs.append(f"记录 {r['record_id']}：ctfm_group 要给整数 tx_first ≥ 0、1 ≤ tx_count ≤ min(64, probe.n_el = {st['probe']['n_el']})、"
                        f"step ≥ 1，且 tx_first + tx_count ≤ probe.n_el，现在 (tx_first, tx_count, step) = {p}")

    def first(o):                                      # 观测的第一条记录（增益、窗起点看它）
        ids = o.get("records") or [r["record_id"] for r in doc["records"] if r["group_id"] == o["group_id"]]
        return recs.get(ids[0]) if ids else None

    for o in obs:
        oid, fe = o["observation_id"], o["feature"]
        g = groups.get(o["group_id"])
        if g is None:
            errs.append(f"观测 {oid}：采集组 {o['group_id']} 不存在")
        if not any(r["group_id"] == o["group_id"] for r in doc["records"]):
            errs.append(f"观测 {oid}：采集组 {o['group_id']} 下没有文件")
        for rid in o.get("records", []):
            if rid not in recs or recs[rid]["group_id"] != o["group_id"]:
                errs.append(f"观测 {oid}：记录 {rid} 不在采集组 {o['group_id']} 里")
        if fe["kind"] not in _KINDS[o["role"]]:
            errs.append(f"观测 {oid}：role = {o['role']} 不能配特征 {fe['kind']}")
        errs += [f"观测 {oid}：{fe['kind']} 缺 {k}" for k in _NEED.get(fe["kind"], ()) if k not in fe]
        if fe["kind"] == "echo" and "gate_s" not in o:
            errs.append(f"观测 {oid}：echo 特征没有几何，要给 gate_s")
        if "gate_s" in o and not o["gate_s"][0] < o["gate_s"][1]:
            errs.append(f"观测 {oid}：gate_s 要 [起, 止] 且起 < 止")
        if fe["kind"] == "fbh" and not st["probe"].get("elevation", 0) > 0:
            errs.append(f"观测 {oid}：平底孔是三维圆盘，要求 setup.probe.elevation > 0")
        if o["split"] == "holdout" and o["role"] not in ("hole", "background"):
            errs.append(f"观测 {oid}：留出集只能是 hole / background")
        used = [recs[i] for i in (o.get("records") or [r["record_id"] for r in doc["records"] if r["group_id"] == o["group_id"]]) if i in recs]
        plans = {_tx_of(r) for r in used}
        if plans - {None} and (o["split"] != "holdout" or o["role"] != "hole"):
            # 拟合、质控的算法（S(f)、衰减、声速、噪底、晶粒）和盲背景的晶粒模型都按单阵元全矩阵建的；CTFM 只用来盲测孔的预测
            errs.append(f"观测 {oid}：记录 {[r['record_id'] for r in used if _tx_of(r)]} 是 CTFM 分组发射（tx_rx_map.kind = ctfm_group），"
                        f"只能用于留出盲孔（split = holdout、role = hole），现在 split = {o['split']}、role = {o['role']}")
        if len(plans) > 1:
            errs.append(f"观测 {oid}：各记录的发射方式不一样（{sorted(map(str, plans))}），一条观测的重复帧要同一种发法")
        if o["role"] == "reference" and g is not None and g["material_id"] != st["reference_material_id"]:
            errs.append(f"观测 {oid}：参考孔要在参考材料 {st['reference_material_id']} 上")
        if o["role"] not in ("air", "noise", "linearity", "timing") and g is not None and g["material_id"] is None:
            errs.append(f"观测 {oid}：采集组 {o['group_id']} 没有 material_id")
        if o.get("repeat") == "remount" and g is not None and not any(
                p is not o and p["feature_id"] == o["feature_id"] and p["role"] == o["role"] and p["split"] == o["split"]
                and groups.get(p["group_id"], {}).get("mount_id") != g["mount_id"] for p in obs):
            errs.append(f"观测 {oid}：标了 remount，却没有同一特征在另一次安装（mount_id）上的观测")
    both = {o["feature_id"] for o in obs if o["split"] != "holdout"} & {o["feature_id"] for o in obs if o["split"] == "holdout"}
    if both:
        errs.append(f"特征 {sorted(both)} 既用于拟合又用于盲测：留出单位是物理孔 / 位置")
    # 换个 feature_id 不算新孔：盲测和拟合 / 质控读的是同一份数据（记录或内容哈希相同）或同一试块同一位置，而且声学特征重叠，就是泄漏
    sha = {r["record_id"]: r["sha256"] for r in doc["records"]}

    def data(o):                                       # 悬空的记录、采集组上面已经报错，这里不算「同一份数据 / 同一位置」
        return {sha[i] for i in (o.get("records") or [r["record_id"] for r in doc["records"] if r["group_id"] == o["group_id"]])
                if i in sha}

    def place(o):
        g = groups.get(o["group_id"])
        return None if g is None else (g["specimen_id"], g["position_id"])

    nominal = {m["material_id"]: m["nominal"] for m in doc["materials"]}
    rd = dict(READING, **st.get("reading", {}))

    def window(o):
        """共用记录时这条观测实际读的时段：显式门；没给门的孔 / 平面按 _prep 的自动门（名义声速下的预测到时 ± 读数框半宽 + 3 个脉宽）。
        同一帧里 x = ±4 mm、z = 35 mm 的两个 Φ2 孔几何不相交，到时却重叠：参考孔的 S(f) 拟合段里混进另一个孔（审查实测到时都在
        11.88–12.04 µs、S(f) 差 8.8 %；本机没复现 S(f) 那一项）"""
        fe, mid = o["feature"], groups.get(o["group_id"], {}).get("material_id")
        if "gate_s" in o or fe["kind"] not in HOLES + PLANES or mid not in nominal or any(k not in fe for k in _NEED[fe["kind"]]):
            return None
        return _prep(o, [], WedgeArray(**st["probe"]), _material(st["wedge"]), Material(**nominal[mid]), st["mode"], rd, None, [],
                     reject=False)["window"]

    for h in (o for o in obs if o["split"] == "holdout"):
        for o in (o for o in obs if o["split"] != "holdout"):
            same = data(h) & data(o)
            if (same or place(h) is not None and place(h) == place(o)) and _overlap(o, h, *((window(o), window(h)) if same else ())):
                errs.append(f"盲测 {h['observation_id']} 和拟合 / 质控 {o['observation_id']} 读的是"
                            f"{'同一份数据' if same else '同一试块同一位置'}里重叠的声学特征（读的时段相交或几何相交——同一条记录里分不开的回波"
                            "不能一个拟合、一个盲测）：留出单位是物理特征")
    for r in doc["records"]:
        off = (r.get("config") or {}).get("element_offset")
        if off is not None and off != st.get("first_element", 0):
            errs.append(f"记录 {r['record_id']}：采集配置的起始阵元 element_offset = {off}，setup.first_element = {st.get('first_element', 0)}")
    refs = {o["feature_id"] for o in obs if o["role"] == "reference" and o["split"] == "fit"}
    if len(refs) > 1:
        errs.append(f"拟合集至多一个参考孔特征（同一特征的多条观测是重耦合），现在 {sorted(refs)}")
    for role, what, key in (("linearity", "增益", lambda r: r["gain_analog_db"]["value_db"] is not None and r["gain_digital_db"]["value_db"]
                             is not None and r["gain_analog_db"]["value_db"] + r["gain_digital_db"]["value_db"]),
                            ("timing", "采集窗起点", lambda r: r["t_first_sample_s"])):
        by = {}
        for o in obs:
            if o["role"] == role and first(o) is not None:
                by.setdefault(o["feature_id"], []).append(key(first(o)))
        for fid, v in by.items():
            if len(set(v)) < 2 or (role == "timing" and len(v) != 2):
                errs.append(f"{role} 特征 {fid}：要同一回波" + ("正好两条" if role == "timing" else "至少两条") + f"不同{what}的观测，现在 {v}")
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


def _load_record(rec, base, cache, first_element=0):
    """一个记录 → FMCData（参考增益之前，gain_db = 模拟 + 数字；rf 是原始 int16，.npy / .bin 是内存映射）。文件 SHA-256、采样率、
    首样本时刻、编码、探头上的起始阵元（文件头 element_offset + 子孔径起点 = setup.first_element）与清单逐项核对，冲突报错不静默覆盖。
    cache 只记「这个记录核对过了」：不缓存原始帧（现场 64 阵元 × 4095 点 × 32 帧 × 8 个位置 int16 就有 8 GiB），每次用到重新映射，
    用完随这一组的计算一起释放。shortcut: .mat 不能内存映射，一帧 int16 整个读进内存；大数据集先用 python -m undt.pastudio to-npy 转。"""
    path = base / rec["path"]
    if rec["format"] == "tpacrec":
        raise NotImplementedError(f"{rec['path']}：.tpacrec 录播解码还没做（要先与 PaStudio 官方读回逐帧对拍）")
    if rec["record_id"] not in cache and _sha256_file(path) != rec["sha256"]:
        raise ValueError(f"{rec['path']}：SHA-256 与清单不符")
    if rec["tcg_on_rf"]:
        raise ValueError(f"{rec['path']}：TCG / TVG 作用在原始 RF 上，不能用于标定")
    if rec["averaging"]["count"] > 1:                 # 硬件平均把随机噪底压低 √count、帧间也不再独立：噪底、晶粒统计都不对
        raise ValueError(f"{rec['path']}：硬件平均 {rec['averaging']['count']} 次，不能用于标定（关掉平均重采，原地多采几帧）")
    ga, gd = rec["gain_analog_db"], rec["gain_digital_db"]
    if "unknown" in (ga["source"], gd["source"]) or ga["value_db"] is None or gd["value_db"] is None:
        raise ValueError(f"{rec['path']}：增益未知，不默认按 0 dB")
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
    e0 = int(d.meta["header"].get("element_offset", 0)) + d.meta["elements"][0]
    if e0 != first_element:
        errs.append(f"起始阵元 文件 {e0} / 清单 setup.first_element {first_element}（探头上的另一段阵元，几何对不上）")
    if d.meta["tx"] != _tx_of(rec):
        errs.append(f"发射方式 文件 {_tx_text(d.meta['tx'])} / 清单 tx_rx_map {_tx_text(_tx_of(rec))}")
    if errs:
        raise ValueError(f"{rec['path']}：文件头与清单冲突：" + "；".join(errs))
    d.meta.update(record_id=rec["record_id"], averaging=rec["averaging"])
    cache[rec["record_id"]] = True
    return d


def _frames_of(man, base, o, cache):
    """观测引用的帧（默认它所在采集组的全部记录，按清单顺序）：同一组 = 同一安装、同一位置的原地重复帧。"""
    ids = o.get("records") or [r["record_id"] for r in man["records"] if r["group_id"] == o["group_id"]]
    recs = {r["record_id"]: r for r in man["records"]}
    return [_load_record(recs[i], base, cache, man["setup"].get("first_element", 0)) for i in ids]


def _flaw(fe):
    if fe["kind"] == "sdh":
        return SDH(tuple(fe["center_m"]), fe["radius_m"])
    # 平底孔 = 引擎的三维圆盘（UNDT_FLAW_FBH）。二维条带 FBH 的扩散规律不同，差值会被 S(f)、α 吸收，而且随深度变
    return DiscFBH(tuple(fe["center_m"]), fe["diameter_m"], fe.get("angle_deg", 0.0), y_center=fe.get("y_center_m", 0.0))


def _dy(fe):
    """点状反射体（平底孔圆盘）中心相对探头的出平面距离（探头在 y = 0）；横通孔沿 y 无限长，没有离面。"""
    return fe.get("y_center_m", 0.0) if fe["kind"] == "fbh" else 0.0


def _geom(probe):
    return {k.name: getattr(probe, k.name) for k in fields(WedgeArray)}


def _material(d):
    return None if d is None else Material(**d)


def _arrival(fe, probe, wedge, part, mode):
    """孔 / 平面特征的各收发对预测到时 t_ij (N, N)、工件内往返声程（收发对平均）、反射面深度。"""
    if fe["kind"] in HOLES:
        c = np.asarray(fe["center_m"], float)
        tau, r = _flaw_paths(probe, wedge, part, mode, c)
        a = fe.get("radius_m", 0.0)                    # 横通孔的回波来自近侧孔壁：单程少一个半径
        tau, r = tau - a / part.c(mode), r - a
        dy = _dy(fe)
        if dy:                                         # 离面的点状反射体：工件里那段单程声程 √(r² + dy²)（同 _extent）
            tau, r = tau + (np.hypot(r, dy) - r) / part.c(mode), np.hypot(r, dy)
        return tau[:, None] + tau[None, :], float((r[:, None] + r[None, :]).mean()), c[1] - a
    d = fe["thickness_m"] if fe["kind"] == "backwall" else fe["depth_m"]
    t, L, _ = _bounce(probe, wedge, part, d, mode)
    return t, float(np.mean(L)), d


def _half_t(probe, rd, vel, L, c):
    """读数框 / 自动门的时间半宽：max(k·脉宽, 到时不确定度)。声速、零点标过的按它们的 σ 传播，没标的按手册声速的相对不确定度。"""
    u = (np.hypot(vel["sigma_t0"], L * vel["sigma_c"] / c ** 2) if vel and vel["status"] == "identified"
         else rd["velocity_rel_unc"] * L / c)
    return max(rd["k_pulse"] / (probe.bw * probe.f0), float(u))


def _lead(probe):
    """回波前沿比到时（峰）早多少：半个脉宽，至少 0.3 µs——同向导 GateEnd 的护栏线余量，两边判「侧壁波进没进门」用同一个数。"""
    return max(0.3e-6, 0.5 / (probe.bw * probe.f0))


def _sidewall_keep(fe, probe, part, mode, t, e, end, frames, half):
    """显式门越过护栏线时逐收发对查（门是按原始时间套在每一道上的）：第 (i, j) 对最早的侧壁波 = 直达 t_ij + 两腿里绕侧壁多走的较短那一截
    （孔：一腿按侧壁镜像的缺陷，√((2X − x_f − x_k)² + z²) − √((x_f − x_k)² + z²)；底面 / 台阶面：经侧壁、平面的角反射
    √((2X − x_i − x_j)² + 4z²) − √((x_i − x_j)² + 4z²)；X = ±e 是侧壁）。实测比几何晚 echo_delay 那么多（零点 + 声速误差）。
    侧壁波前沿（提前 _lead）落在门尾 end 之前的对、阵元在侧壁上或侧壁外的对是脏的；有脏的就连同自己的回波被门截断的对（峰在门尾前 _lead 之后）一起去掉，
    实测和模型同一组对（门的第三项，expcal._gated / _rf）——用全孔径采、只用干净的对标 S(f) 和参考幅值，档案照样是全孔径的。
    td-test-2（2026-11-30）：128 阵元 0.8 mm 放在 F13-5-380-2（Φ125）上，门收在峰后 0.95 µs（向导 GateEnd）时剩约 82 % 的对（几何推算）；以前按一条护栏线判整条观测混了侧壁波。
    返回 (keep, 去掉的对数)：keep = None 是没有脏的（照旧）；全是脏的返回全 False。CTFM（帧上 meta["tx"]）：组里任何一个阵元那一对脏，这次发射对这个接收阵元就脏。
    shortcut: 接触式、侧壁在探头中心 ±e（探头放在端面正中）、只算阵列平面里的侧壁（阵元长度方向的侧壁波晚得多）；CTFM 不估实测延迟、不查截断，
    用到楔块 + 侧壁或 CTFM 门很紧时再按 Fermat 声线、分组的到时算。"""
    c, pulse, lead = part.c(mode), 1 / (probe.bw * probe.f0), _lead(probe)
    x = probe.elements()[:, 0] - probe.x_center
    if fe["kind"] in HOLES:
        xf, z = fe["center_m"][0] - probe.x_center, fe["center_m"][1]
        d = np.min([np.hypot(2 * w - xf - x, z) for w in (e, -e)], 0) - np.hypot(xf - x, z)
        extra = np.minimum(d[:, None], d[None, :])
    else:
        z, s = fe["thickness_m"] if fe["kind"] == "backwall" else fe["depth_m"], x[:, None] + x[None, :]
        extra = np.min([np.hypot(2 * w - s, 2 * z) for w in (e, -e)], 0) - np.hypot(x[:, None] - x[None, :], 2 * z)
    off = np.abs(x) >= e
    tx = frames[0].meta.get("tx") if frames else None
    shift = 0.0
    if tx is None and frames:
        dt, edge = echo_delay(frames, t, half + pulse)
        shift = 0.0 if edge else dt
    dirty = (t + shift + extra / c - lead < end) | off[:, None] | off[None, :]
    if not dirty.any():
        return None, 0
    if tx is None:
        dirty |= t + shift > end - lead
    else:
        first, count, step = tx
        dirty = np.array([dirty[first + a * step:first + a * step + count].any(0) for a in range(tx_shots(probe.n_el, tx))])
    return ~dirty, int(dirty.sum())


def _prep(o, fr, probe, wedge, part, mode, rd, vel, warns, reject=True, step=None):
    """一条观测 → 时间门、读数框、缺陷对象、预测到时。gate：要同时加在实测和模型上的门（显式 gate_s，或被侧壁护栏线收紧了的自动门；
    None = 不加，各算法按预测到时 + 脉宽自己开窗；显式门越过侧壁护栏线时多一项 (N_tx, N_rx) 的布尔 keep，去掉的收发对两边都置 0，_sidewall_keep）；
    window：削波检查用的时段（显式门、自动门、背景框成像要用的时段）。
    背景框成像要用的时段 = 框的成像网格（步长 step，缺省 rd["step_m"]）上每个点、每个收发对的走时 t_i + t_j 的范围 ± 一个名义脉宽
    1/(bw·f0)：显式门或任何一帧的采集窗盖不住就报错（窗外按 0 成像，晶粒和噪底都会偏低）。
    reject：window 里任何一帧削波（≥ 98 % 满刻度）就拒收——只查门内（闭区间，expcal._gate_slice），门外后方的台阶面 / 底波削波是正常的。
    要加门的把门挂在各帧的 meta["gate"] 上（expcal._rf 转浮点时门外置 0），不复制原始帧。"""
    fe, oid, c = o["feature"], o["observation_id"], part.c(mode)
    p = dict(o=o, fe=fe, flaw=None, box=None, t_ij=None, path=None, half=None, sidewall_mixed=False)
    gate = tuple(o["gate_s"]) if "gate_s" in o else None
    win = gate
    if fe["kind"] in HOLES + PLANES:
        t, L, z = _arrival(fe, probe, wedge, part, mode)
        half, pad = _half_t(probe, rd, vel, L, c), 3 / (probe.bw * probe.f0)
        auto = [t.min() - half - pad, t.max() + half + pad]
        e = fe.get("sidewall_e_m")
        if e:
            # 最早侧壁波（只算到时，不建模）：一腿直达反射体 (x_f, z)，另一腿经 x = ±e 的侧壁（接收点按侧壁镜像）。门加在原始各道、原始时间上，
            # 所以按全孔径里最早的那一对算：经侧壁那腿最短的是离侧壁最近的最外端阵元（a = 子孔径半宽），直达那腿最短的是 t.min() 那一对的一腿：
            # guard = t.min() + (√((2e − a − |x_f|)² + z²) − √(max(|x_f| − a, 0)² + z²))/c；a = 0、x_f = 0 就是旧版按声轴的 (√(z² + 4e²) − z)/c。
            # F13-5-380-2（z = 380 mm、e = 62.5 mm）128 阵元 0.8 mm：按声轴 3.39 µs，按最外端阵元 1.22 µs。a ≥ e：阵列伸到侧壁上，没有干净的时段，护栏线 = 最早直达。
            # 向导在合成 A 扫上画的护栏线 (√((2e − a)² + z²) − √(a² + z²))/c 是每一对按自己的直达对齐之后最早的侧壁波，不晚于这里（√(a² + z²) ≥ z）。
            # shortcut: 接触式几何；楔块探头的阵元投影、楔块里的走时不算，用到楔块 + 侧壁时再按 Fermat 声线算镜像接收点
            a = (probe.n_el - 1) * probe.pitch / 2
            plane = fe["kind"] in PLANES
            xf = abs(fe["center_m"][0] - probe.x_center) if not plane else 0.0
            # 底面 / 台阶面是一整个平面，不是声轴上一个点：最外的阵元经侧壁、平面两次反射回来（两平面镜像，自发自收那一对最早），
            # 原始轴、合成轴一样晚 2·(√((e − a)² + z²) − z)/c。按点算晚得多：F13 Φ50 × 45 配 64 阵元 0.6 mm 0.14 µs（按点 1.00 µs），
            # Φ160 × 420 配 128 阵元 0.8 mm 0.34 µs（按点 1.85 µs），GPT 审查 2026-11-30
            guard = (t.min() if a >= e else t.min() + 2 * (np.hypot(e - a, z) - z) / c if plane
                     else t.min() + (np.hypot(2 * e - a - xf, z) - np.hypot(max(xf - a, 0.0), z)) / c)
            into = guard < t.max() + 1 / (probe.bw * probe.f0)    # 护栏线落在外侧收发对的直达回波里
            if gate is None and plane and into:
                # 平面：收门就切进回波（真谱、名义谱脉冲形状不同，截断后不再是一个公共 S(f)），侧壁波又躲不开：门不收，告警幅值混着侧壁波
                p["sidewall_mixed"] = True
                warns.append(f"观测 {oid}：侧壁波和平面回波分不开（最外的阵元经侧壁、平面两次反射，只晚 {(guard - t.min()) * 1e6:.2f} µs，"
                             f"落在回波里）：自动门不收，回波幅值混着模型外的侧壁波；少用几个阵元或换更宽的试块")
            elif gate is None and auto[1] > guard:
                auto[1] = guard
                gate = tuple(auto)
                if into:    # 外侧收发对的直达回波还没过完侧壁波就到了：自动门切进了回波
                    warns.append(f"观测 {oid}：最早侧壁波 {guard * 1e6:.2f} µs（护栏线，按离侧壁最近的最外端阵元算）落在外侧收发对的直达回波里"
                                 f"（到 {(t.max() + 1 / (probe.bw * probe.f0)) * 1e6:.2f} µs），自动门切掉了一部分回波：少用几个阵元或离侧壁远一点")
            elif gate is not None and gate[1] > guard - _lead(probe):   # 侧壁波前沿比护栏线（按到时）早 _lead，同 _sidewall_keep
                keep, n = _sidewall_keep(fe, probe, part, mode, t, e, gate[1], fr, half) if wedge is None else (np.zeros(1, bool), -1)
                if keep is not None and keep.any():
                    gate = (gate[0], gate[1], keep)
                    warns.append(f"观测 {oid}：{n} / {keep.size} 对收发的侧壁波进了门（或回波被门截断、阵元在侧壁外），实测和模型都去掉这几对，"
                                 f"只用剩下的 {int(keep.sum())} 对")
                elif keep is not None:
                    p["sidewall_mixed"] = True
                    warns.append(f"观测 {oid}：门的末端 {gate[1] * 1e6:.2f} µs 越过最早侧壁波 {guard * 1e6:.2f} µs（护栏线，按离侧壁最近的最外端阵元算），"
                                 "门里可能混进模型外的回波" + ("" if n < 0 else "，而且每一对收发都混着：收紧门或少用几个阵元"))
        win = gate or tuple(auto)
        p.update(t_ij=t, path=L, half=half, box=rd["box_m"] if "box_m" in rd else 0.5 * c * half,
                 flaw=_flaw(fe) if fe["kind"] in HOLES else None)
    elif fe["kind"] == "roi":
        # 按成像实际用的网格和收发对算（含最远阵元），再放宽一个脉宽：回波中心落在框边上时包络也要整段在窗里（解析信号按整条记录 FFT 算，
        # 截断的包络 Hilbert 部分不对）。旧版只核对门、不核对采集窗：64 阵元、0.6 mm 间距、框深 10–20 mm、5900 m/s 时按声轴开的门止于 6.78 µs，
        # 窗止于 10.78 µs，成像却要到 14.50 µs，缺的样点按 0 成像，晶粒拟合照算
        tr = 2 * im.tof(probe, wedge, part, np.vstack([_grid(*r, step or rd["step_m"]) for r in fe["rois_m"]]), mode)
        m = 1 / (probe.bw * probe.f0)
        win = (float(tr.min()) - m, float(tr.max()) + m)
        if gate is not None and (gate[0] > win[0] or gate[1] < win[1]):
            raise ValueError(f"观测 {oid}：门 {gate[0] * 1e6:.2f}–{gate[1] * 1e6:.2f} µs 没盖住背景框成像要用的时段 {win[0] * 1e6:.2f}–{win[1] * 1e6:.2f} µs"
                             "（框里各点到各阵元、含最远阵元的收发走时 ± 一个脉宽）：按全孔径的走时开门，或把框缩进门里")
        for d in fr:
            _covers(d, win, f"观测 {oid}（背景框，记录 {d.meta.get('record_id')}）")
        gate = None
    if reject and win is not None:
        for d in fr:
            fsc = d.meta.get("full_scale")
            x = d.rf[..., _gate_slice(d.rf.shape[-1], d.fs, d.t0, win)]
            if fsc and _peak_abs(x if len(win) < 3 else x[win[2]]) >= 0.98 * fsc:   # 去掉的收发对（_sidewall_keep）不用，削不削波不管
                raise ValueError(f"观测 {oid}：门内（{win[0] * 1e6:.1f}–{win[1] * 1e6:.1f} µs）削波（≥ 98 % 满刻度），幅值和频谱不可信，"
                                 f"降增益重采（记录 {d.meta.get('record_id')}）")
    if gate is not None:                               # 门只挂在帧上（expcal._rf 用到时才置 0），不复制原始帧
        fr = [replace(d, meta=dict(d.meta, gate=gate)) for d in fr]
    p.update(frames=fr, gate=gate, window=win)
    return p


def _read(fmc, probe, wedge, part, mode, flaw, box, step, tx=None):
    """同一读法：缺陷中心 ±box 框内 TFM 包络最大值，峰附近细读（expcal._peak）。tx：CTFM 发射计划（fmc 是每次发射的数据）。"""
    c = np.asarray(flaw.center, float)
    bx = _grid(c[0] - box, c[0] + box, c[1] - box, c[1] + box, step)
    return _peak(np.asarray(fmc.rf, float), fmc.fs, fmc.t0, probe, wedge, part, mode, bx, im.tof(probe, wedge, part, bx, mode), tx)[0]


def _model(probe, wedge, part, mode, flaw, box, fs, gate=None, tx=None):
    """probe / part 正演同一缺陷（参考增益下的线性单位），加同一个门 → FMCData。窗：框的几何走时 ± 4 个脉宽，窗尾按引擎的规矩再加
    cal_late（标定谱自带的整链延时 + 冲激响应拖尾，SPEC §12.6），并盖住门。旧窗只按几何定：13.96 µs 整链延时、深 25 mm 的横通孔，
    窗从 6.46 µs 起、回波却在 22.1 µs，按 20–25 µs 的门裁完模型全是 0（本机复现；审查实测窗 6.46–11.54 µs、长窗峰 22.16 µs）。
    名义探头、门在窗里时窗不变。tx：CTFM 发射计划——模型 = 单阵元模型行的分组和（simulate_fmc(tx=…)，不加噪声），窗不变
    （单阵元全部收发对的走时已经盖住分组后的到时）。"""
    c = np.asarray(flaw.center, float)
    bx = _grid(c[0] - box, c[0] + box, c[1] - box, c[1] + box, 1e-3)
    t0, n_t = _span(im.tof(probe, wedge, part, bx, mode), fs, 4 / (probe.bw * probe.f0))
    t1 = t0 + n_t / fs
    lo, hi = (t0, t1 + cal_late(probe)) if gate is None else (min(t0, gate[0]), max(t1 + cal_late(probe), gate[1]))
    if (lo, hi) != (t0, t1):                           # 名义探头、门在窗里时窗逐位不变
        t0, n_t = lo, int(np.ceil((hi - lo) * fs / 64)) * 64
    return FMCData(_gated(simulate_fmc(probe, wedge, part, None, [flaw], mode, fs, n_t, t0=t0, tx=tx), fs, t0, gate), fs, t0)


def _predict(probe, wedge, part, mode, flaw, box, step, fs, gate=None, tx=None):
    return _read(_model(probe, wedge, part, mode, flaw, box, fs, gate, tx), probe, wedge, part, mode, flaw, box, step, tx)


def _focus(rf, fs, t0, t_ij, half):
    """各收发对按预测到时 t_ij 对齐后相加的实信号 y(τ)，τ ∈ [−half, half]（采样网格）：体检单上「预测 vs 实测」叠画用。"""
    tau, k = np.arange(-half, half + 0.5 / fs, 1 / fs), np.arange(rf.shape[-1])
    return sum(np.interp((t_ij[i, j] + tau - t0) * fs, k, rf[i, j], 0, 0) for i, j in np.ndindex(t_ij.shape))


def _paths(probe, wedge, part, mode, pts):
    """阵列中心到各点的工件内往返声程和折射角（度）：验证域（scope）用。"""
    c = np.array([[probe.x_center, -probe.height]])
    if wedge is None:
        d = pts - [probe.x_center, 0.0]
        return 2 * np.hypot(*d.T), np.degrees(np.arctan2(d[:, 0], d[:, 1]))
    ray = fermat(c, pts, wedge.cl, part.c(mode))
    return 2 * ray["r2"], np.degrees(np.arcsin(np.clip(ray["sin2"], -1, 1)))


def _extent(fe, probe, wedge, part, mode):
    """一个特征 → (往返声程, 折射角, 类型, 孔径)：验证域用。孔给中心的声程、角度和类型；底面 / 平面只给声程（底面另记类型）；背景框给四角。
    离面的点状反射体（平底孔，出平面距离 dy）往返声程 2·√((L/2)² + dy²)，L 是平面内的往返声程——同 C# CalibrationProfile 判外推的写法
    （正上方 z = 25 mm、dy = 12 mm 是 55.4617 mm；旧版写 50.00 mm，照原样回放也判外推）。"""
    if fe["kind"] in HOLES:
        pa = _paths(probe, wedge, part, mode, np.array([fe["center_m"]], float))
        return [2 * float(np.hypot(pa[0][0] / 2, _dy(fe)))], [pa[1][0]], fe["kind"], fe.get("diameter_m", 2 * fe.get("radius_m", 0))
    if fe["kind"] in PLANES:
        return [_arrival(fe, probe, wedge, part, mode)[1]], [], "backwall" if fe["kind"] == "backwall" else None, None
    if fe["kind"] == "roi":
        pa = _paths(probe, wedge, part, mode, np.array([[x, z] for q in fe["rois_m"] for x in q[:2] for z in q[2:]]))
        return list(pa[0]), list(pa[1]), None, None
    return [], [], None, None


def _scope(items, *bases):
    """[_extent(…)]，并上已有的验证域 bases → path_m、angles_deg、flaw_types、flaw_size_m（各取最小到最大）。"""
    path = [x for e in items for x in e[0]] + [x for b in bases for x in b["path_m"]]
    ang = [x for e in items for x in e[1]] + [x for b in bases for x in b["angles_deg"]]
    sizes = [e[3] for e in items if e[3] is not None] + [x for b in bases for x in b["flaw_size_m"] or []]
    return dict(path_m=[min(path), max(path)] if path else [0.0, 0.0], angles_deg=[min(ang), max(ang)] if ang else [0.0, 0.0],
                flaw_types=sorted({e[2] for e in items if e[2]} | {k for b in bases for k in b["flaw_types"]}),
                flaw_size_m=[min(sizes), max(sizes)] if sizes else None)


# 不依赖 S_cal 的衰减口径：跨深度谱比、阶梯首次底波、独立表征界面的多次底波（c(f) 吸收系统函数）
_INDEPENDENT = ("spectral_ratio", "stepped_first_echo", "known_interface")


def _ref_attenuation(rep, part, mode, path):
    """标 S_cal 时参考材料用的 mode 波衰减从哪来、多准：method / status / α、σ（Np/m）、参考孔往返声程 path_m、independent
    （有不靠 S_cal 的独立观测且 identified）。没有衰减观测时是手册值：S_cal 会把手册值的误差吃进去，换批次的单次底波绝对法就只是表观值。"""
    a = next((x for x in reversed(rep.attenuation) if x.mode == mode), None)
    return dict(method=a.method if a else "handbook", status=a.status if a else "fixed_prior",
                alpha_np_per_m=(part.att_l if mode == "L" else part.att_t) / NP_M_TO_DB_MM,
                sigma_np_per_m=a.sigma_alpha / NP_M_TO_DB_MM if a else None, path_m=float(path),
                independent=bool(a is not None and a.status == "identified" and a.method in _INDEPENDENT))


def _noise_table(obs, frames, strict, warns):
    """各增益档的单帧 RF 噪底表 [{gain_db, rms, frames, n_samples}]（estimate_rf_noise）。strict：role = noise 的观测，必须是原地重复帧；
    否则（清单里没有 noise 观测）退而用拟合集里所有原地连采 ≥ 2 帧的采集组——强回波处的触发抖动会把它抬高，所以只是兜底。
    观测带显式门 gate_s 时只累加门里的样点（门外的激励串扰、台阶面、别的回波不进噪底）。门里帧间差分全是 0 的（噪声不到 1 LSB，
    量化分辨不了）这档估不了，不进表、消息里写原因——0 进了表，查表外推（对数）就坏了。"""
    by, seen = {}, set()
    for o in obs:
        if o["group_id"] in seen:
            continue
        seen.add(o["group_id"])
        try:
            e = estimate_rf_noise(frames(o), o.get("gate_s"))
        except ValueError as err:
            if strict:
                raise ValueError(f"观测 {o['observation_id']}（role = noise）：{err}") from None
            continue
        if not e["rms"] > 0:
            warns.append(f"观测 {o['observation_id']}：{e['gain_db']:g} dB 档门里的帧间差分全是 0（噪声不到 1 LSB），这档噪底估不了，"
                         "不进噪底表；要这档的噪底就加增益重采，或把门放到有回波、能抖动量化的地方")
            continue
        by.setdefault(e["gain_db"], []).append(e)
    return [dict(gain_db=g, rms=float(np.sqrt(sum(e["rms"] ** 2 * e["n_samples"] for e in v) / sum(e["n_samples"] for e in v))),
                 frames=min(e["frames"] for e in v), n_samples=sum(e["n_samples"] for e in v)) for g, v in sorted(by.items())]


def _noise_equiv(nz, gain_db):
    """参考增益下的等效白噪声输入：noise_rms_rf_equiv，再按噪底表把「估它的那档增益」换到这次采集的增益（输入端折算的比值；
    跨增益档完全线性时是 1，量化噪声占比大的低增益档 > 1）。没有表或不知道增益时不换。"""
    sig = nz.get("noise_rms_rf_equiv") or nz.get("noise_rms_air") or 0.0
    t, ge = nz.get("by_gain") or [], nz.get("equiv_gain_db")
    if sig and t and ge is not None and gain_db is not None:
        sig *= noise_at(t, gain_db) * 10 ** (-gain_db / 20) / (noise_at(t, ge) * 10 ** (-ge / 20))
    return sig


def _velocity(preps, probe, part, mode, t_zero, sigma_t0, warns):
    """role = velocity 的观测（已知声程的反射体）→ 声速与零点（expcal.fit_velocity；孔和平面各自一个零点）；没有观测或分不开时沿用手册声速。
    t_zero：系统已冻结时的 {类别: 零点}（None = 一起回归）。"""
    c0, tau, L, kinds = part.c(mode), [], [], []
    out = dict(c=c0, t_zero=t_zero, sigma_c=None, sigma_t0=sigma_t0, n=0, status="fixed_prior")
    for p in preps:
        d, edge = echo_delay(p["frames"], p["t_ij"], p["half"] + 1 / (probe.bw * probe.f0))
        if edge:
            warns.append(f"观测 {p['o']['observation_id']}：回波不在预测到时附近（±{p['half'] * 1e6:.2f} µs 里没找到峰），不参与声速回归")
            continue
        tau.append(d)
        L.append(p["path"])
        kinds.append("hole" if p["flaw"] is not None else "plane")
    if not tau:
        return out
    v = fit_velocity(tau, L, c0, t_zero, kinds, sigma_t0 or 0.0)
    if v["status"] != "identified":
        warns.append(f"{len(tau)} 个到时：" + ("同类反射体的声程散布不到 10 %，声速和零点分不开" if t_zero is None else
                                             f"系统里没有这类反射体（{'、'.join(sorted(set(kinds)))}）的零点") + f"，沿用手册声速 {c0:g} m/s")
        return dict(out, n=len(tau), status="not_identified")
    return {k: v[k] for k in ("c", "t_zero", "sigma_c", "sigma_t0", "n", "status")}


def _sidewall_downgrade(a, preps):
    """这条衰减用到的观测里有混着侧壁波的（_prep 标 sidewall_mixed：平面和侧壁波分不开、或显式门越过护栏线）：照样拟合、照样回放这批材料，
    但只是表观值、不入材料库（reusable 跟着 identified）。GPT 审查 2026-11-30：目标材料三次底波加了侧壁波，衰减 0.03346 → 0.03191 dB/mm
    （真值 0.035），快照有 3 条侧壁告警，档案照样 identified、reusable。返回加上的告警（没加返回 None）。"""
    bad = [p["o"]["observation_id"] for p in preps if p.get("sidewall_mixed")]
    if not bad:
        return None
    a.status = _worst([a.status, "apparent_only"])
    w = f"{a.method} 衰减用到的 {'、'.join(bad)} 混着侧壁波（门切不开或越过护栏线）：衰减只是表观值，不入材料库；少用几个阵元或换更宽的试块"
    a.warnings.append(w)
    return w


def _combine(fits, warns):
    """同一特征各次重耦合的衰减拟合 → 一个：α 取平均，σ 取 max(各次 σ 的平均, 次间标准差 / √n)。按绝对幅值解的单次回波只有一次耦合时
    估不了耦合不确定度，标 apparent_only；α < 0（系统函数或耦合偏差比损耗还大）置 0、标 not_identified。"""
    a = np.array([f.alpha_db_per_mm for f in fits])
    f0 = fits[0]
    out = replace(f0, alpha_db_per_mm=float(a.mean()), warnings=[w for f in fits for w in f.warnings],
                  sigma_alpha=float(max(np.mean([f.sigma_alpha for f in fits]), a.std(ddof=1) / np.sqrt(len(a)) if len(a) > 1 else 0.0)))
    if len(a) == 1 and out.method == "calibrated_single_echo":
        out.status = "apparent_only"
        out.warnings.append("单次底面回波按绝对幅值解、只耦合了一次：耦合不确定度估不了，衰减只是表观值（重耦合 3 次再平均）")
    if out.alpha_db_per_mm < 0:
        out.warnings.append(f"拟合出的衰减为负（{out.alpha_db_per_mm:.4f} dB/mm）：系统函数或耦合的偏差比损耗大，按 0 用、标 not_identified")
        out.alpha_db_per_mm, out.status = 0.0, "not_identified"
    out.part = _with_att(f0.part, out.mode, out.alpha_db_per_mm, out.att_n)
    return out


def _to_full(amp, p, probe, wedge, part, mode, step):
    """孔的读数在去掉了受侧壁影响的收发对（门的第三项，_sidewall_keep）时只来自剩下的对：按模型（同一个门、不去掉）补回全孔径——
    引擎、公平基线按全孔径算，各次耦合去掉的对也不一定一样。S(f) 是所有收发对共用的一条，补回的比例只靠几何和指向性；
    外侧的对和中间的对一样灵敏是假设，盲测考它。没去掉的照旧。"""
    g = p["gate"]
    if g is None or len(g) < 3:
        return amp
    f = lambda gg: _predict(probe, wedge, part, mode, p["flaw"], p["box"], step, p["frames"][0].fs, gg)   # noqa: E731
    return amp * f(g[:2]) / f(g)


def _level_db(p, probe, wedge, part, mode, rd, G):
    """一条观测在参考增益下的电平（dB）：孔 = 读数框里的 TFM 峰值（去掉了侧壁对的补回全孔径）；平面 = 门内 RF 能量。重耦合散差用它。"""
    mean = _mean_frame(p["frames"], [], G)
    if p["flaw"] is not None:
        return 20 * np.log10(_to_full(_read(mean, probe, wedge, part, mode, p["flaw"], p["box"], rd["step_m"]), p, probe, wedge, part, mode, rd["step_m"]))
    return 10 * np.log10((_gated(np.asarray(mean.rf, float), mean.fs, mean.t0, p["window"]) ** 2).sum())


def _import_system(path, st, probe):
    """已发布档案的 system 节 → 快照里的系统（原样带着，publish 时一字不改地写回去，哈希不变）。探头（几何 + 探头上的起始阵元段
    first_element）、楔块（有无和材料）、仪器、激励、参考增益必须和清单一致：换任何一样就是换 system，要重新标，不把旧实测谱挪过去。
    清单明写了 probe_id、system_id 时也要和档案的一致：同型号的另一只探头几何参数完全一样，只看几何会把这一只的实测谱挪给那一只。"""
    doc = _load(path)
    errs = schema_errors(doc, load_schema("undtcal")) + check_undtcal(doc)
    if errs:
        raise ValueError("--system 的档案不合契约：\n  " + "\n  ".join(errs))
    s = doc["system"]
    a, ch, ar, nz = s["acquisition"], s["chain_response"], s["amplitude_reference"], s["noise"]
    diff = [k for k in ("n_el", "pitch", "width", "f0", "bw", "wedge_deg", "height", "elevation")
            if abs(a["probe"].get(k, 0) - getattr(probe, k)) > 1e-9 * max(1.0, abs(getattr(probe, k)))]
    wa, wb = _material(a["wedge"]), _material(st["wedge"])
    if (wa is None) != (wb is None) or (wa is not None and replace(wa, name="") != replace(wb, name="")):
        diff.append("楔块材料")
    diff += [what for what, x, y in (("起始阵元 first_element", a.get("first_element", 0), st.get("first_element", 0)),
                                     ("仪器 instrument", a["instrument"], st.get("instrument", "unknown")),
                                     ("激励 excitation", a["excitation"], st.get("excitation", "unknown")),
                                     ("参考增益 ref_gain_db", a["ref_gain_db"], st["ref_gain_db"]),
                                     ("探头编号 probe_id", a["probe_id"], st.get("probe_id", a["probe_id"])),
                                     ("系统编号 system_id", s["system_id"], st.get("system_id", s["system_id"]))) if x != y]
    if diff:
        raise ValueError(f"清单和档案的 system 不一致（{'、'.join(diff)}）：这是另一套系统，要重新标")
    return dict(source="imported", system_id=s["system_id"], published=s,
                probe=dict(f_hz=ch["f_hz"], re=ch["re"], im=ch["im"], interp_delay=ch["interp_delay_s"], fs_hz=ch["fs_hz"], n_t=ch["n_t"]),
                t_zero=dict(value=a["t_zero_s"].get("by_kind"), sigma=a["t_zero_s"]["sigma"], status=a["t_zero_s"]["status"]),
                reference=dict(observation_id=ar["reference_id"], feature=ar.get("feature"), amplitude=ar["amplitude"],
                               material_id=ar.get("material_id"), box_m=ar["reading"]["box_m"], attenuation=ar.get("attenuation")),
                acquisition={k: a[k] for k in ("fs_hz", "gain_analog_db", "gain_digital_db", "filter", "averaging", "channel_mask")},
                noise=dict(by_gain=nz["by_gain"], equiv_gain_db=nz.get("equiv_gain_db"), noise_rms_rf_equiv=nz["noise_rms_rf_equiv"]["value"],
                           noise_rms_air=None, p_rand_img_single=nz["p_rand_img_single"]["value"], rois=nz["noise_rms_rf_equiv"]["roi_m"]),
                checks=s["checks"])


# ---------------------------------------------------------------- fit

def fit(manifest, out=None, system=None, fix_n="manifest"):
    """.undtset.json → (冻结快照 dict（带 sha256）, 目标材料的 (part, probe, noise_rms, eta, report))。
    只读 split = fit / qc 的观测引用的文件（holdout 的文件一个都不打开）。
      ① 系统体检（与材料无关）：noise → 各增益档 RF 噪底表；linearity → 增益线性；timing → 延迟窗对时；air → 对空诊断。
      ② 标系统（system = None）：参考材料上先由 velocity 观测回归声速和系统零点，再按 calibrate_environment：attenuation（backwall
         一个厚度 = 单板多次回波、多个厚度 = 阶梯首次回波；≥ 3 个深度的孔 → 谱比法）、reference（一个特征；多条 = 重耦合，参考幅值取平均）
         → S(f)、background → η_eff。system 给了已发布的 .undtcal.json：沿用它的 system 节，跳过这一步。
      ③ 目标材料与参考材料不同（或 system 是沿用的）：系统冻结，只标材料——velocity（零点已知，一个声程就够）、attenuation
         （≥ 3 个深度的孔 → 谱比法；底面多次回波 / 阶梯 → 相对法；单次底面回波 → 标定谱下的绝对法，各次重耦合平均）、
         background（没有参考孔，按绝对幅值）→ η_eff。
    快照里是 validate 预测要用的全部东西（标定后的复谱、各材料参数、噪底、各 ROI 的晶粒模型功率、参考孔冻结幅值、读法），
    以及公平基线（手册名义材料 + 名义谱单点增益 + 训练区常数背景）、拟合集自回放和解盲前定下的验收门限——解盲后不许再动。
    fix_n：衰减频率指数先验，默认用清单 setup.fix_n（没写是 2.0）；给数就覆盖（敏感性评估用），None = 一起拟合。"""
    man, base, man_sha = read_manifest(manifest)
    st = man["setup"]
    probe, wedge, mode = WedgeArray(**st["probe"]), _material(st["wedge"]), st["mode"]
    G = float(st["ref_gain_db"])
    rd = dict(READING, **st.get("reading", {}))
    gr = dict(dict(seeds=[0, 1, 2, 3], step_m=0.2e-3, per_cell=2, eta0_per_m=1.0), **st.get("grain", {}))
    fix_n = st.get("fix_n", 2.0) if isinstance(fix_n, str) else fix_n
    mats = {m["material_id"]: m for m in man["materials"]}
    ref_id = st["reference_material_id"]
    tgt_id = st.get("target_material_id", ref_id)
    groups = {g["group_id"]: g for g in man["acquisition_groups"]}
    use = [o for o in man["observations"] if o["split"] in ("fit", "qc")]
    cache, warns, ck = {}, [], "cl" if mode == "L" else "ct"

    def mat_of(o):
        return groups[o["group_id"]]["material_id"]

    def frames(o):
        return _frames_of(man, base, o, cache)

    def sel(role, mid=None):
        return [o for o in use if o["role"] == role and (mid is None or mat_of(o) == mid)]

    def nominal(mid):
        return Material(**mats[mid]["nominal"])

    def prep(o, part, vel, reject=True):
        return _prep(o, frames(o), probe, wedge, part, mode, rd, vel, warns, reject, gr["step_m"])

    # ---- ① 系统体检
    table = _noise_table(sel("noise") or [o for o in use if o["role"] != "air"], frames, bool(sel("noise")), warns)
    checks = dict(gain_linearity=None, window_timing=None)
    for role in ("linearity", "timing"):
        obs = [o for o in sel(role) if o["feature_id"] == sel(role)[0]["feature_id"]] if sel(role) else []
        if not obs:
            continue
        ps = [prep(o, nominal(mat_of(o) or ref_id), None, reject=False) for o in obs]
        if role == "linearity":
            t_ij = ps[0]["t_ij"]
            if t_ij is None:
                # 向导写的 kind = echo 只有门（门画在合成 A 扫上）：体检看的是样件底面，当成门中心到时的平面回波，按名义声速反推深度。
                # shortcut: 深度不计楔块里的走时，只对接触式准；对不准只损失合成的信噪比，各档同一个算子，比值不偏
                nom = nominal(mat_of(obs[0]) or ref_id)
                t_ij = _bounce(probe, wedge, nom, nom.c(mode) * sum(ps[0]["window"]) / 4, mode)[0]
            c = check_gain_linearity([(p["frames"], p["frames"][0].meta["gain_db"]) for p in ps], t_ij, probe, ps[0]["window"])
            bad = "；".join(f"{s['gain_db'][0]:g}→{s['gain_db'][1]:g} dB 差 {s['error_db']:+.2f} dB、延时 {s['lag_samples']:+.2f} 采样"
                           + ("、削波" if s["clipped"] else "") for s in c["steps"] if not s["passed"])
            what = f"增益线性不合格（{bad}）：跨增益档的幅值不能直接比"
            checks["gain_linearity"] = dict(c, feature_id=obs[0]["feature_id"])
        else:
            c = check_window_timing(ps[0]["frames"], ps[1]["frames"], ps[0]["window"])
            what = f"延迟开窗对时不合格（两个窗起点换成绝对时间差 {c['lag_samples']:+.2f} 采样）：到时、声速、零点都不可信"
            checks["window_timing"] = dict(c, feature_id=obs[0]["feature_id"])
        if not c["passed"]:
            warns.append(what)
    air = sel("air")
    air = frames(air[0])[0] if air else None
    gkw = dict(T=st.get("thickness_m"), seeds=tuple(gr["seeds"]), step=gr["step_m"], per_cell=gr["per_cell"], eta0=gr["eta0_per_m"])

    def fit_material(mid, cal, tz, ref_att=None):
        """一种材料。cal = None：同时标系统（这种材料上有参考孔）；否则系统已冻结（cal 是标过的探头，tz 是系统零点，ref_att 是系统里记的
        参考材料衰减的辨识来源），只标材料。"""
        nom = nominal(mid)
        vel = _velocity([prep(o, nom, None) for o in sel("velocity", mid)], probe, nom, mode,
                        None if tz is None else tz["value"], None if tz is None else tz["sigma"], warns)
        part0 = replace(nom, **{ck: vel["c"]})
        att = [prep(o, part0, vel) for o in sel("attenuation", mid)]
        bws = [p for p in att if p["fe"]["kind"] == "backwall"]
        holes = [p for p in att if p["flaw"] is not None]
        shots = [FlawShot(p["flaw"], p["frames"], box=p["box"], gate=p["gate"]) for p in holes]
        if shots and len({round(p["path"], 4) for p in holes}) < 3:     # 同一深度的几次重耦合只算一个深度：跨深度回归要 ≥ 3 个声程
            warns.append(f"材料 {mid}：孔只有 {len({round(p['path'], 4) for p in holes})} 种深度，谱比法至少要 3 种，这些孔不参与衰减拟合")
            shots = []
        bgs = [prep(o, part0, vel) for o in sel("background", mid)]
        rois = [tuple(r) for r in bgs[0]["fe"]["rois_m"]] if bgs else None
        if bgs and any([tuple(r) for r in p["fe"]["rois_m"]] != rois for p in bgs):
            raise ValueError("拟合集同一材料各背景位置的 ROI（相对探头）要相同：η 的跨位置统计按同一组框算")
        Ts = sorted({p["fe"]["thickness_m"] for p in bws})
        one = [next(p for p in bws if p["fe"]["thickness_m"] == t) for t in Ts]          # 每个厚度的第一次耦合
        refs, sysd = [], None
        if cal is None:
            refs = [prep(o, part0, vel) for o in sel("reference", mid)]
            r0, raw = refs[0], frames(refs[0]["o"])     # 门交给 _calibrate_ref 加在两边；晶粒 ROI 用没加门的原始帧
            backwall = None
            if len(Ts) == 1:
                fe = one[0]["fe"]
                if one[0]["gate"] is not None:
                    raise ValueError(f"观测 {one[0]['o']['observation_id']}：多次底面回波不能只给一个门；标系统时请去掉 gate_s，或改用阶梯 / 孔")
                if len(bws) > 1:
                    warns.append(f"材料 {mid}：同一厚度的 {len(bws)} 次重耦合底面回波只用第一次（相对法里耦合在两次回波的比值中消掉）")
                backwall = dict(fmc=one[0]["frames"], T=Ts[0], orders=tuple(fe.get("orders", (1, 2))))
                if "interface" in fe:
                    backwall["interface"] = (np.asarray(fe["interface"]["f_hz"], float), np.asarray(fe["interface"]["r_abs"], float))
            elif Ts:
                backwall = dict(fmc=[p["frames"] for p in one], T=Ts)
                if any(p["gate"] is not None for p in one):
                    backwall["windows"] = [p["window"] for p in one]
            grain = None
            if bgs:
                gid = r0["o"]["group_id"]
                grain = dict(gkw, fmc=raw, ref_flaw=r0["flaw"], noise_roi=rois, ref_background=any(p["o"]["group_id"] == gid for p in bgs),
                             background=[p["frames"] for p in bgs if p["o"]["group_id"] != gid])
            part, cal, noise_rms, _, rep = calibrate_environment(
                probe, wedge, part0, mode, air=air, backwall=backwall, flaws=shots or None, ref=(raw, r0["flaw"], r0["gate"]),
                grain=grain, fix_n=fix_n, ref_gain_db=G, box=r0["box"])
            for x in rep.attenuation:                   # 在 _ref_attenuation 之前降：参考衰减不独立，换批次的绝对法跟着降
                w = _sidewall_downgrade(x, (holes if shots else []) if x.method in ("spectral_ratio", "amplitude_approx")
                                        else (holes if shots else []) + one if x.method == "joint" else one)
                if w:
                    rep.warnings.append(w)
            amps = [_to_full(_read(_mean_frame(r["frames"], warns, G), probe, wedge, part, mode, r["flaw"], r["box"], rd["step_m"]),
                             r, cal, wedge, part, mode, rd["step_m"]) for r in refs]
            a_ref = float(np.mean(amps))                # 重耦合各次的平均：S_cal 的幅值跟着它，不绑在某一次耦合上
            cal = replace(cal, s_cal=cal.s_cal * a_ref / amps[0])
            sp = rep.spectrum
            rec0 = next(r for r in man["records"] if r["record_id"] == raw[0].meta["record_id"])
            sysd = dict(source="fit", system_id=st.get("system_id", f"{st.get('probe_id', 'probe')}@{st.get('instrument', 'unknown')}"),
                        probe=dict(f_hz=cal.f_cal, re=cal.s_cal.real, im=cal.s_cal.imag, interp_delay=cal.interp_delay, fs_hz=sp["fs"],
                                   n_t=sp["n_t"], diagnostics=dict(tx_db=sp["tx_db"], rx_db=sp["rx_db"], trends=sp["trends"], warnings=sp["warnings"])),
                        t_zero=dict(value=vel["t_zero"], sigma=vel["sigma_t0"], status=vel["status"] if vel["t_zero"] is not None
                                    else "not_identified"),
                        reference=dict(observation_id=r0["o"]["observation_id"], feature=r0["fe"], amplitude=a_ref, material_id=mid,
                                       box_m=r0["box"], remounts=len(refs), attenuation=_ref_attenuation(rep, part, mode, r0["path"])),
                        acquisition=dict(fs_hz=rec0["fs_hz"], gain_analog_db=rec0["gain_analog_db"]["value_db"],
                                         gain_digital_db=rec0["gain_digital_db"]["value_db"], filter=rec0["filter"],
                                         averaging=rec0["averaging"],
                                         channel_mask=(rep.noise.good.astype(int) | np.eye(probe.n_el, dtype=int)) if rep.noise else
                                         np.ones((probe.n_el, probe.n_el), int)),
                        noise_rms_air=rep.noise.noise_rms if rep.noise else None, checks=checks)
        else:
            from .expcal import EnvironmentReport
            rep, part, a = EnvironmentReport(), part0, None
            if shots:
                a = fit_attenuation_flaws(shots, cal, wedge, part0, mode, fix_n, ref_gain_db=G)
            elif len(Ts) > 1:                          # 有门的台阶：实测已在门外置 0，模型按同一个门裁（不加 windows 就是按预测到时另开窗）
                a = fit_attenuation_backwall([p["frames"] for p in one], cal, wedge, part0, Ts, mode, fix_n=fix_n, ref_gain_db=G,
                                             windows=[p["window"] for p in one] if any(p["gate"] is not None for p in one) else None)
            elif bws and len(bws[0]["fe"].get("orders", (1,))) > 1:
                if one[0]["gate"] is not None:
                    raise ValueError(f"观测 {one[0]['o']['observation_id']}：多次底面回波不能只给一个门；去掉 gate_s，或改用阶梯 / 孔")
                a = fit_attenuation_backwall(one[0]["frames"], cal, wedge, part0, Ts[0], mode, tuple(one[0]["fe"]["orders"]),
                                             fix_n=fix_n, ref_gain_db=G)
            elif bws:
                a = _combine([fit_attenuation_backwall(p["frames"], cal, wedge, part0, Ts[0], mode, (1,), fix_n=fix_n, ref_gain_db=G,
                                                       windows=[p["window"]] if p["gate"] is not None else None, absolute=True)
                              for p in bws], warns)
                # 绝对法靠 S_cal：参考孔标 S_cal 时用的参考材料衰减若有误差 δα_ref，S_cal 就带着参考孔声程 L_ref 上的 δα_ref·L_ref，
                # 换到这里的底波声程 L_t 上是 δα_ref·L_ref / L_t。参考材料的衰减没有独立观测时这个误差没有界，只能算表观值
                ra = ref_att or {}
                if not ra.get("independent"):
                    a.status = _worst([a.status, "apparent_only"])
                    a.warnings.append(f"参考材料的衰减没有独立观测（{ra.get('method', '档案里没记')}；要 ≥ 3 个深度的孔谱比、≥ 2 个厚度的阶梯底波或"
                                      "独立表征的界面）：S_cal 吸收了参考材料衰减的误差，单次底波绝对法只是表观值，不入材料库")
                elif ra.get("sigma_np_per_m") is not None:
                    a.sigma_alpha = float(np.hypot(a.sigma_alpha, ra["sigma_np_per_m"] * NP_M_TO_DB_MM * ra["path_m"]
                                                   / np.mean([p["path"] for p in bws])))
            if a is not None:
                _sidewall_downgrade(a, holes if shots else one if len(Ts) > 1 or (bws and len(bws[0]["fe"].get("orders", (1,))) > 1) else bws)
                part = _with_att(part, mode, a.alpha_db_per_mm, a.att_n)
                rep.attenuation.append(a)
                rep.warnings += a.warnings
            if bgs:
                rep.grain = fit_grain_noise(None, cal, wedge, part, ref_flaw=None, noise_roi=rois, mode=mode,
                                            background=[p["frames"] for p in bgs], absolute_gain_db=G, **gkw)
                # 这里没有参考孔可比（A_exp ≡ A_sim）：η = η0·P_stable / P̄_sim，P̄_sim 按 S_cal 的绝对幅值和这批材料的衰减正演。
                # ① S_cal 是参考孔在参考材料上标的：参考材料衰减误差 δα_ref 让 |S_cal|² 带 e^{2δα_ref·L_ref}，η 带它的倒数；
                # ② ROI 深度的衰减补偿用这批材料的 α：误差 δα 让 η 带 e^{2δα·L_roi}（L 都是往返声程；α 是单次底波绝对法时
                #    δα = δα_ref·L_ref / L_t，两项只部分抵消）。两样有一样不是独立辨识的，η 只是表观值：照样回放这批材料，不入材料库
                # shortcut: below_detection 的上界同样靠这两样，不降级（状态只有一个词，降成 apparent_only 就丢了「只有上界」）
                why = [w for w, bad in (("参考材料的衰减没有独立观测（S_cal 吃进了它的误差）", not (ref_att or {}).get("independent")),
                                        (f"这批材料的衰减是 {a.status if a else '手册值'}", a is None or a.status != "identified")) if bad]
                if why and rep.grain.status == "identified":
                    rep.grain.status = "apparent_only"
                    rep.grain.warnings.append(f"材料 {mid}：η_eff 按 S_cal 的绝对幅值和这批材料的衰减解，{'；'.join(why)}："
                                              "η_eff 只是表观值，可用于回放这批材料，不入材料库")
                rep.warnings += rep.grain.warnings
            noise_rms = rep.grain.noise_rms_rf_equiv if rep.grain is not None else None
        g = rep.grain
        pt = g is not None and g.status in ("identified", "apparent_only")     # 有点估计（apparent_only 只来自上面的换批次降级）
        n = np.array([len(_grid(*r, gr["step_m"])) for r in rois], float) if g is not None else None
        entry = dict(
            material_id=mid, batch=mats[mid].get("batch", ""), nominal=asdict(nom), material=asdict(part), velocity=dict(vel, mode=mode),
            attenuation=[dict(mode=x.mode, method=x.method, status=x.status, alpha_db_per_mm=x.alpha_db_per_mm,
                              sigma_alpha=x.sigma_alpha, f_ref=x.f_ref, n_status=x.n_status, n_estimate=x.n_estimate,
                              n_used=x.n_used, n_source=x.n_source, gate=x.gate) for x in rep.attenuation],
            grain=None if g is None else dict(
                status=g.status, eta=g.eta if pt else None, eta_ci=g.eta_ci if pt else None,
                eta_upper=g.eta_upper, eta0=gr["eta0_per_m"], q_mean=g.q_mean, se=g.se, dof=g.dof, q=g.q,
                rois=rois, p_sim=[r["p_sim"] for r in g.rois], a_flaw_exp=g.a_flaw_exp, a_flaw_sim=g.a_flaw_sim,
                positions=len(g.positions), frames=[p["frames"] for p in g.positions], snr_grain_vs_rand_db=g.snr_grain_vs_elec_db,
                noise_rms_rf_equiv=g.noise_rms_rf_equiv, gain_db=bgs[0]["frames"][0].meta["gain_db"],
                p_rand_img_single=None if g.p_rand_img is None else float((n * g.p_rand_img).sum() / n.sum()),
                independent=all(p["independent"] is not False for p in g.positions)),
            background_power=None if g is None else float(np.mean([(n * p["p_tot"]).sum() / n.sum() for p in g.positions])))
        return dict(entry=entry, part=part, cal=cal, rep=rep, noise_rms=noise_rms, sysd=sysd, level=refs + holes + bws, holes=refs + holes,
                    rois=rois, vel=vel)

    # ---- ② 系统（标出来，或沿用已发布档案的）
    res = {}
    if system is None:
        if not sel("reference", ref_id):
            raise ValueError("拟合集里没有参考孔观测（role = reference）：在参考材料上给一个，或用 --system 沿用已发布档案的系统")
        res[ref_id] = fit_material(ref_id, None, None)
        sysd = res[ref_id]["sysd"]
    else:
        sysd = _import_system(system, st, probe)
        sysd["checks"] = {k: checks[k] if checks[k] is not None else sysd["checks"].get(k) for k in checks}
    cal = CalibratedProbe(**_geom(probe), f_cal=np.asarray(sysd["probe"]["f_hz"], float), interp_delay=sysd["probe"]["interp_delay"],
                          s_cal=np.asarray(sysd["probe"]["re"]) + 1j * np.asarray(sysd["probe"]["im"]))
    # ---- ③ 目标材料
    if tgt_id not in res:
        res[tgt_id] = fit_material(tgt_id, cal, sysd["t_zero"] if sysd["t_zero"]["status"] == "identified" else None,
                                   sysd["reference"].get("attenuation"))
    tgt = res[tgt_id]
    if sysd["source"] == "fit":
        src = next((r for r in res.values() if r["entry"]["grain"] and r["entry"]["grain"]["noise_rms_rf_equiv"] is not None), None)
        gm = src["entry"]["grain"] if src else None
        equiv, ge = (gm["noise_rms_rf_equiv"], gm["gain_db"]) if gm else (None, None)
        if equiv is None and table:                     # 没有图像域的等效噪底：退而用最高增益档（小信号档）的 RF 噪底，按白噪声当等效输入
            ge = table[-1]["gain_db"]
            equiv = table[-1]["rms"] * 10 ** ((G - ge) / 20)
            warns.append(f"没有母材重复帧位置：等效噪底取 {ge:g} dB 档的 RF 噪底（按白噪声），接收机带通明显时偏高")
        sysd["noise"] = dict(by_gain=table, equiv_gain_db=ge, noise_rms_rf_equiv=equiv, noise_rms_air=sysd.pop("noise_rms_air"),
                             p_rand_img_single=gm["p_rand_img_single"] if gm else None, rois=src["rois"] if src else None)
    # ---- 重耦合散差 → 验收门限（解盲前定死）
    lv, dev, dof = {}, [], 0
    for r in res.values():
        for p in r["level"]:
            lv.setdefault((p["o"]["feature_id"], p["o"]["role"]), {}).setdefault(
                groups[p["o"]["group_id"]]["mount_id"], _level_db(p, probe, wedge, r["part"], mode, rd, G))
    for v in lv.values():
        if len(v) >= 2:
            x = np.array(list(v.values()))
            dev += list(x - x.mean())
            dof += len(x) - 1
    s_rem = float(np.sqrt(np.sum(np.square(dev)) / dof)) if dof else None
    acc = dict(ACCEPTANCE, **man.get("acceptance", {}))
    tol = lambda floor: max(floor, acc["k_remount"] * (s_rem or 0.0))   # noqa: E731
    acc = dict(acc, remount_sd_db=s_rem, remount_dof=dof, fit_tolerance_db=tol(acc["fit_floor_db"]),
               hole_amplitude_db=acc.get("hole_amplitude_db", tol(acc["holdout_floor_db"])),
               background_power_db=acc.get("background_power_db", tol(acc["holdout_floor_db"])))
    # ---- 拟合集自回放：冻结参数预测拟合集里的孔（参考孔应在 0 dB 附近）
    fit_rows = []
    for r in res.values():
        for p in r["holes"]:
            mean = _mean_frame(p["frames"], [], G)
            fit_rows.append(_row(p["o"], r["entry"]["material_id"], "hole_amplitude",
                                 _read(mean, probe, wedge, r["part"], mode, p["flaw"], p["box"], rd["step_m"]),
                                 _predict(cal, wedge, r["part"], mode, p["flaw"], p["box"], rd["step_m"], mean.fs, p["gate"]),
                                 None, 20, acc["fit_tolerance_db"]))
    # ---- 公平基线、验证域
    rf_, nomt = sysd["reference"], nominal(tgt_id)
    gain0 = None
    if rf_.get("feature"):
        gain0 = rf_["amplitude"] / _predict(probe, wedge, nominal(rf_["material_id"]) if rf_.get("material_id") in mats else nomt, mode,
                                            _flaw(rf_["feature"]), rf_["box_m"], rd["step_m"], sysd["acquisition"]["fs_hz"])
    # 验证域只由训练集（split = fit）定：盲测通过后的扩展由 validate 算、publish 合并，fit 不看留出集
    scope = _scope([_extent(o["feature"], probe, wedge, res[mat_of(o)]["part"], mode) for o in use
                    if o["split"] == "fit" and mat_of(o) in res])
    snap = dict(
        kind="undt_frozen_snapshot", version=2, tool_version=TOOL, created_utc=datetime.now(timezone.utc).isoformat(),
        manifest_sha256=man_sha, dataset_id=man["dataset_id"], profile_id=st.get("profile_id", man["dataset_id"]),
        fit_observations=[o["observation_id"] for o in use if o["split"] == "fit"],
        qc_observations=[o["observation_id"] for o in use if o["split"] == "qc"],
        setup=dict(mode=mode, ref_gain_db=G, probe=_geom(probe), probe_id=st.get("probe_id", "probe"), wedge=st["wedge"],
                   instrument=st.get("instrument", "unknown"), excitation=st.get("excitation", "unknown"), reading=rd, grain=gr,
                   fix_n=fix_n, first_element=st.get("first_element", 0)),
        system=sysd, materials={mid: r["entry"] for mid, r in res.items()}, reference_material_id=ref_id, target_material_id=tgt_id,
        baseline=dict(material=asdict(nomt), gain=gain0, background_power=tgt["entry"]["background_power"]),
        scope=scope, acceptance=acc, fit_results=fit_rows, warnings=warns + [w for r in res.values() for w in r["rep"].warnings])
    snap = _seal(snap)
    _write(snap, out)
    return snap, (tgt["part"], tgt["cal"], tgt["noise_rms"] if tgt["noise_rms"] is not None else sysd["noise"]["noise_rms_rf_equiv"],
                  tgt["rep"].grain.eta if tgt["rep"].grain else None, tgt["rep"])


# ---------------------------------------------------------------- validate

def _row(o, mid, quantity, meas, pred, base, k, tol):
    """一条对照：material_id 是这条观测所在采集组的材料——publish 只认目标材料自己的盲测。"""
    err = k * np.log10(pred / meas)
    return dict(observation_id=o["observation_id"], feature_id=o["feature_id"], material_id=mid, quantity=quantity, measured=meas, predicted=pred,
                baseline=base, error_db=err, baseline_error_db=None if base is None else k * np.log10(base / meas), tolerance_db=tol,
                passed=bool(abs(err) <= tol))


def validate(snapshot, manifest, out=None):
    """冻结快照 + 清单 → 盲测对照表。只读 split = holdout 的观测；快照、清单的 SHA-256 先核对（清单在 fit 之后改过、快照被改过都拒绝），
    预测只用快照里的参数——不回写、不调门、不选带、不挑 ROI。每条盲测观测按它所在采集组的材料取快照里那种材料的参数；门、读数框
    和拟合时同一套规则（显式 gate_s、侧壁护栏线、自适应读数框），门内削波同样拒收。
      盲孔：实测 A_meas（重复帧线性平均、换到参考增益）、本方案 A_pred（标定后的复谱 + 材料正演）、基线 A_base（手册名义材料 + 名义谱
            × 单点增益），同一读法，误差 20 lg(A_pred / A_meas)；另给各收发对按预测到时对齐相加的波形（实测、预测），体检单叠画用。
      盲背景：实测单帧背景功率 P_meas = (1/M) Σ_m ⟨|Z_m|²⟩（同一算子、同一 ROI），本方案 P_pred = (η_eff/η0)·P̄_sim + σ²·P_white
            （σ：参考增益下的等效噪底，按噪底表换到这次采集的增益档），基线 = 训练区常数背景，误差 10 lg(P_pred / P_meas)。
      同一材料的孔、背景都有时另给合成 SNR 误差 = 孔误差 − 背景误差。passed：孔、背景每项都在解盲前定下的门限里。
      每行带 material_id（观测所在采集组的材料）：publish 只认目标材料自己的盲测。
      scope：通过了的那些盲测的声程、折射角、类型、孔径（各材料并在一起，只供查看；一条都没通过为 None）；scope_by_material：
      同样的东西按材料分开，另带 tx_plans（通过了的发射方式 [{count, step}]）。fit 冻结的验证域只由训练集定，publish 只把
      scope_by_material 里目标材料那一项并进去。
      CTFM 分组发射的盲孔（记录的 tx_rx_map = ctfm_group，engine/SPEC.md §13）：预测 = 冻结参数下单阵元模型行的分组和（不加噪声），
      门、读数框照单阵元的规则（单阵元全部收发对的到时盖住分组后的到时），读法的发射腿按孔径中心的点源，与引擎的 CTFM 成像同一算子。
    shortcut: 盲背景的 ROI 要与拟合背景同几何（相对探头），新几何需补算晶粒模型，这里直接报错。"""
    snap = _load(snapshot)
    _check_seal(snap)
    man, base, man_sha = read_manifest(manifest)
    if man_sha != snap["manifest_sha256"]:
        raise ValueError("清单在 fit 之后改过（SHA-256 不符）：盲测必须用冻结时的同一份清单")
    S, Y, Bl, acc = snap["setup"], snap["system"], snap["baseline"], snap["acceptance"]
    mode, G, rd = S["mode"], S["ref_gain_db"], S["reading"]
    nominal_probe, wedge = WedgeArray(**S["probe"]), _material(S["wedge"])
    cal = CalibratedProbe(**S["probe"], f_cal=np.asarray(Y["probe"]["f_hz"], float), interp_delay=Y["probe"]["interp_delay"],
                          s_cal=np.asarray(Y["probe"]["re"]) + 1j * np.asarray(Y["probe"]["im"]))
    groups = {g["group_id"]: g for g in man["acquisition_groups"]}
    hold = [o for o in man["observations"] if o["split"] == "holdout"]
    if not hold:
        raise ValueError("清单里没有 holdout 观测：没有盲测")
    cache, rows, warns, ext, plans = {}, [], [], {}, {}
    for o in hold:
        mid = groups[o["group_id"]]["material_id"]
        M = snap["materials"].get(mid)
        if M is None:
            raise ValueError(f"盲测观测 {o['observation_id']} 的材料 {mid} 没有标定（快照里只有 {sorted(snap['materials'])}）")
        part = Material(**M["material"])
        p = _prep(o, _frames_of(man, base, o, cache), nominal_probe, wedge, part, mode, rd, M["velocity"], warns, step=S["grain"]["step_m"])
        fe, fr = o["feature"], p["frames"]
        tx = fr[0].meta["tx"]                          # CTFM 分组发射（只会是盲孔，check_undtset 管）；None = 单阵元全矩阵
        if tx is not None and fr[0].rf.shape[1] != nominal_probe.n_el:
            raise ValueError(f"盲测 {o['observation_id']}：CTFM 记录收 {fr[0].rf.shape[1]} 道，清单探头 {nominal_probe.n_el} 个阵元")
        if p["flaw"] is not None:
            # CTFM：实测、预测、基线同一读法（发射腿按孔径中心的点源，同引擎）；预测 = 单阵元模型行的分组和，不加噪声。
            # 去掉了受侧壁影响的收发对时（门的第三项）基线也只用剩下的对，和实测同一组
            fl, mean = p["flaw"], _mean_frame(fr, [], G)
            model = _model(cal, wedge, part, mode, fl, p["box"], mean.fs, p["gate"], tx)
            row = _row(o, mid, "hole_amplitude", _read(mean, nominal_probe, wedge, part, mode, fl, p["box"], rd["step_m"], tx),
                       _read(model, cal, wedge, part, mode, fl, p["box"], rd["step_m"], tx),
                       None if Bl["gain"] is None else Bl["gain"] * _predict(nominal_probe, wedge, Material(**M["nominal"]), mode, fl,
                                                                            p["box"], rd["step_m"], mean.fs, p["gate"] if p["gate"] is not None and len(p["gate"]) > 2 else None,
                                                                            tx=tx), 20, acc["hole_amplitude_db"])
            half, t_ij = p["half"] + 4 / (cal.bw * cal.f0), p["t_ij"]
            if tx is not None:                         # 叠画按每次发射的点源到时（τ_src,a + τ_el,j）对齐：_arrival 的对角线是 2τ
                t_ij = (np.diag(_arrival(fe, tx_sources(nominal_probe, tx), wedge, part, mode)[0])[:, None] + np.diag(t_ij)[None, :]) / 2
            row["waveform"] = dict(t_first_s=float(t_ij.min() - half), dt_s=1 / mean.fs,
                                   measured=_focus(np.asarray(mean.rf, float), mean.fs, mean.t0, t_ij, half),
                                   predicted=_focus(model.rf, model.fs, model.t0, t_ij, half))
            rows.append(row)
        elif fe["kind"] == "roi":
            gm = M["grain"]
            if gm is None:
                raise ValueError(f"材料 {mid} 没有晶粒模型（拟合集没有它的背景观测），盲背景预测不了")
            known = [tuple(r) for r in gm["rois"]]
            rois = [tuple(r) for r in fe["rois_m"]]
            if any(r not in known for r in rois):
                raise ValueError(f"盲背景 {o['observation_id']} 的 ROI 不在拟合背景的几何里（shortcut：新几何要补算晶粒模型）")
            fs, t0 = fr[0].fs, fr[0].t0
            mean = _dc(_mean_rf(fr, G, [], o["observation_id"]))          # 一帧一帧流过：不叠整组原始帧
            n_t = mean.shape[-1]
            fc = im._fc(im._hilbert_spec(mean), fs)
            taus = [im.tof(nominal_probe, wedge, part, _grid(*r, S["grain"]["step_m"]), mode) for r in rois]
            n = np.array([t.shape[1] for t in taus], float)
            # 各 ROI 拼成一组像素、每帧只算一次解析信号（_dc 就地，一帧只能调一次）
            tau_all, cut = np.hstack(taus), np.cumsum([t.shape[1] for t in taus])[:-1]
            p_meas = _stack(fr, G, [], o["observation_id"], lambda x: [b.mean() for b in np.split(
                np.abs(_complex_tfm(_dc(x), fs, t0, tau_all, fc)) ** 2, cut)])[0].mean(0)
            eta = gm["eta"] if gm["status"] in ("identified", "apparent_only") else 0.0   # 表观值照样回放这批材料
            sig = _noise_equiv(Y["noise"], fr[0].meta.get("gain_db"))
            p_pred = np.array([eta / gm["eta0"] * gm["p_sim"][known.index(r)] + sig ** 2 * tfm_noise_power(t, n_t, fs, t0, fc).mean()
                               for r, t in zip(rois, taus)])
            rows.append(_row(o, mid, "background_power", float((n * p_meas).sum() / n.sum()), float((n * p_pred).sum() / n.sum()),
                             M["background_power"], 10, acc["background_power_db"]))
        if rows and rows[-1]["observation_id"] == o["observation_id"] and rows[-1]["passed"]:
            ext.setdefault(mid, []).append(_extent(fe, nominal_probe, wedge, part, mode))   # 通过的盲测才把这种材料的验证域往外扩（publish 合并）
            plans.setdefault(mid, set()).add((1, 1) if tx is None else tx[1:])            # 和发射方式（count, step）
    for h in [r for r in rows if r["quantity"] == "hole_amplitude"]:
        for b in [r for r in rows if r["quantity"] == "background_power" and r["material_id"] == h["material_id"]]:
            rows.append(dict(observation_id=f"{h['observation_id']}|{b['observation_id']}", feature_id=None, material_id=h["material_id"], quantity="snr",
                             measured=None, predicted=None, baseline=None, error_db=h["error_db"] - b["error_db"],
                             baseline_error_db=None if None in (h["baseline_error_db"], b["baseline_error_db"]) else
                             h["baseline_error_db"] - b["baseline_error_db"], tolerance_db=None, passed=None))
    main = [r for r in rows if r["quantity"] != "snr"]
    base_ok = [r for r in main if r["baseline_error_db"] is not None]
    report = _jsonable(dict(kind="undt_validation", tool_version=TOOL, snapshot_sha256=snap["sha256"], manifest_sha256=man_sha,
                            holdout_observations=[o["observation_id"] for o in hold], rows=rows, warnings=warns,
                            scope=_scope([x for e in ext.values() for x in e]) if ext else None,
                            scope_by_material={m: dict(_scope(e), tx_plans=[dict(count=c, step=s) for c, s in sorted(plans[m])])
                                               for m, e in ext.items()},
                            passed=bool(main) and all(r["passed"] for r in main),
                            beats_baseline=bool(base_ok) and all(abs(r["error_db"]) <= abs(r["baseline_error_db"]) for r in base_ok)))
    _write(report, out)
    return report


# ---------------------------------------------------------------- publish

def _tz(by_kind):
    """各类反射体的零点 {类别: s} → 档案里的一个代表值：平面类（台阶面、底面）优先，没有就取孔类。"""
    return by_kind.get("plane", next(iter(by_kind.values())))


def _param(estimate, used, source, status, sigma=None, **extra):
    return dict(estimate=estimate, value_used=used, source=source, status=status, sigma=sigma, **extra)


def _worst(statuses):
    return min(statuses, key=SEVERITY.index)


def _compare(ref, tgt, mode):
    """目标材料对参考试块材料：声速、衰减的相对差与结论。差超过 3σ 且声速差 > 0.3 % 或衰减差 > 30 % 判 different；
    两项都比不了（没标或没有 σ）是 undetermined；否则 consistent。"""
    out = dict(reference_material_id=ref["material_id"], delta_c_rel=None, delta_alpha_rel=None, eta_ratio=None, verdict="undetermined")
    a, b, diff = ref["velocity"], tgt["velocity"], []
    if a["status"] == b["status"] == "identified":
        out["delta_c_rel"] = b["c"] / a["c"] - 1
        diff.append(abs(b["c"] - a["c"]) > max(3 * np.hypot(a["sigma_c"], b["sigma_c"]), 3e-3 * a["c"]))
    xa, xb = (next((x for x in m["attenuation"] if x["mode"] == mode), None) for m in (ref, tgt))
    if xa and xb and xa["alpha_db_per_mm"] > 0:
        out["delta_alpha_rel"] = xb["alpha_db_per_mm"] / xa["alpha_db_per_mm"] - 1
        diff.append(abs(xb["alpha_db_per_mm"] - xa["alpha_db_per_mm"])
                    > max(3 * np.hypot(xa["sigma_alpha"], xb["sigma_alpha"]), 0.3 * xa["alpha_db_per_mm"]))
    ga, gb = ref["grain"], tgt["grain"]
    if ga and gb and ga["eta"] and gb["eta"]:
        out["eta_ratio"] = gb["eta"] / ga["eta"]
    if diff:
        out["verdict"] = "different" if any(diff) else "consistent"
    return out


def publish(snapshot, validation=None, out=None):
    """冻结快照（+ 盲测报告）→ 自包含 .undtcal.json（identity / system / material / scope_evidence），过 Schema 和语义校验后写出。
    system 节：采集配置、整链复谱（直接替换名义谱的最终相量 S_cal，不是待乘的修正量 H）、系统零点、各增益档噪底、参考幅值、体检；
    沿用已发布档案的系统时原样写回（哈希不变）。material 节：目标材料的声速、衰减、η_eff 和与参考材料的批次对比。
    盲测全部通过、其中有目标材料自己的盲测（行的 material_id）且体检没有不合格项才是 validated，否则照样能存，但标 research_only；
    验证域只并目标材料那一项盲测的扩展。（旧版只看报告总的 passed：目标材料 B、唯一的盲孔在参考材料 A 上时 B 的档案也成了 validated。）
    scope_evidence.tx_plans：目标材料通过了盲测的发射方式 [{count, step}]（单阵元全矩阵 {1, 1}，CTFM 分组发射见 engine/SPEC.md §13），
    没有盲测报告为空。
    衰减只有 identified 的才 reusable（能入材料库）；η_eff 没有 reusable 字段，只有 identified 的能入材料库，换批次的 η 靠 S_cal 和
    这批材料的衰减，有一样不是独立辨识的就是 apparent_only（有点估计、照样回放这批材料）；
    n 辨识不了时 estimate = null、value_used = 先验值、source = fixed_prior；η_eff 绑定材料批次、波型、参考频率、频带、算子、模型版本。"""
    snap = _load(snapshot)
    _check_seal(snap)
    v = None if validation is None else _load(validation)
    if v is not None and v["snapshot_sha256"] != snap["sha256"]:
        raise ValueError("盲测报告不是这份快照的（snapshot_sha256 不符）")
    S, Y, tgt = snap["setup"], snap["system"], snap["target_material_id"]
    mode, M = S["mode"], snap["materials"][tgt]
    part = Material(**M["material"])
    failed = [k for k, c in Y["checks"].items() if c is not None and not c["passed"]]
    own = v is not None and any(r["quantity"] != "snr" and r.get("material_id") == tgt for r in v["rows"])
    status = "validated" if v is not None and v["passed"] and own and not failed else "research_only"
    op = dict(kind="tfm", view=f"{mode}-{mode}", envelope=True, roi_step_m=S["grain"]["step_m"], model_contract_id=MODEL_CONTRACT)
    if Y["source"] == "imported":
        system = Y["published"]
    else:
        f = np.asarray(Y["probe"]["f_hz"], float)
        s = np.asarray(Y["probe"]["re"]) + 1j * np.asarray(Y["probe"]["im"])
        on = np.abs(s) > 1e-3 * np.abs(s).max()
        acq, nz, tz, rf_ = Y["acquisition"], Y["noise"], Y["t_zero"], Y["reference"]
        roi = nz["rois"]
        rand = dict(value=nz["p_rand_img_single"], unit="image_power_at_ref_gain", operator=op, roi_m=roi, frames="single",
                    status="identified" if nz["p_rand_img_single"] is not None else "not_identified")
        equiv = dict(value=nz["noise_rms_rf_equiv"], unit="rf_count_at_ref_gain", operator=op, roi_m=roi,
                     injection="after_chain_response_before_imaging",
                     status="identified" if nz["noise_rms_rf_equiv"] is not None else "not_identified")
        system = _seal(dict(
            system_id=Y["system_id"],
            acquisition=dict(instrument=S["instrument"], probe_id=S["probe_id"], probe=S["probe"], wedge=S["wedge"],
                             first_element=S.get("first_element", 0), excitation=S["excitation"], filter=acq["filter"], fs_hz=acq["fs_hz"],
                             time_zero="t = 首样本相对触发时刻 + k/fs（首样本时刻 = A 扫起点 Start + 时间零点）",
                             t_zero_s=_param(_tz(tz["value"]), _tz(tz["value"]), "fit", "identified", tz["sigma"], by_kind=tz["value"])
                             if tz["status"] == "identified" else _param(None, None, "none", "not_identified", by_kind=None),
                             gain_analog_db=acq["gain_analog_db"], gain_digital_db=acq["gain_digital_db"], ref_gain_db=S["ref_gain_db"],
                             tcg_on_rf=False, averaging=acq["averaging"], channel_mask=acq["channel_mask"], status="identified"),
            chain_response=dict(kind="full_two_way_chain", f_hz=f, re=s.real, im=s.imag, phasor_convention="exp(-i*omega*t)",
                                reference_time_s=0.0, fft_normalization="numpy.fft.rfft 未归一化；S_cal 直接替换名义谱，每收发对乘一次",
                                fs_hz=Y["probe"]["fs_hz"], n_t=Y["probe"]["n_t"], band_hz=[float(f[on].min()), float(f[on].max())],
                                interpolation="去掉 interp_delay_s 的线性相位后实虚部线性插值，带外置零", interp_delay_s=Y["probe"]["interp_delay"],
                                status="identified"),
            noise=dict(by_gain=nz["by_gain"], equiv_gain_db=nz["equiv_gain_db"], noise_rms_rf_equiv=equiv, p_rand_img_single=rand),
            amplitude_reference=dict(unit="adc_count_at_ref_gain", reference_id=rf_["observation_id"], material_id=rf_["material_id"],
                                     feature=rf_["feature"], amplitude=rf_["amplitude"],
                                     reading=dict(operator="tfm_envelope_box_max", view=f"{mode}-{mode}", box_m=rf_["box_m"],
                                                  step_m=S["reading"]["step_m"], fine_read="峰附近 ±0.6 mm、0.1 mm 网格"),
                                     attenuation=rf_.get("attenuation"), normalization="none", fsh_mapping=None, status="identified"),
            checks=Y["checks"], status=_worst(["identified", equiv["status"]])))
    band = system["chain_response"]["band_hz"]
    vel = M["velocity"]
    velocity = {mo: _param(None, part.c(mo), "handbook", "fixed_prior") for mo in (("L", "T") if part.ct > 0 else ("L",))}
    if vel["status"] == "identified":
        velocity[mode] = _param(vel["c"], vel["c"], "fit", "identified", vel["sigma_c"])
    modes = {}
    for mo in ("L", "T") if part.ct > 0 else ("L",):
        a = next((x for x in M["attenuation"] if x["mode"] == mo), None)
        np_m = (part.att_l if mo == "L" else part.att_t) * 1e3 / DB_PER_NP
        if a is None:
            modes[mo] = dict(alpha_ref_np_per_m=_param(None, np_m, "handbook", "fixed_prior"), f_ref_hz=part.f_ref,
                             n=_param(None, part.att_n, "handbook", "fixed_prior"), method="handbook", reusable=False)
        else:
            nn = (_param(a["n_estimate"], a["n_used"], "fit", "identified") if a["n_status"] == "identified" else
                  _param(None, a["n_used"], "fixed_prior", a["n_status"]))
            modes[mo] = dict(alpha_ref_np_per_m=_param(np_m, np_m, "fit", a["status"], a["sigma_alpha"] * 1e3 / DB_PER_NP),
                             f_ref_hz=a["f_ref"], n=nn, method=a["method"], reusable=a["status"] == "identified")
    gm = M["grain"]
    batch = M["batch"] or M["material_id"]
    bind = dict(material_batch=batch, mode=mode, f_ref_hz=part.f_ref, band_hz=band, operator=op)
    if gm is None:
        eta = _param(None, None, "none", "not_identified", ci=None, upper=None, binding=bind)
    elif gm["status"] in ("identified", "apparent_only"):
        eta = _param(gm["eta"], gm["eta"], "fit", gm["status"], gm["eta"] * gm["se"] / gm["q_mean"], ci=gm["eta_ci"], upper=None,
                     binding=bind)
    else:
        eta = _param(None, None, "fit", gm["status"], None, ci=None, upper=gm["eta_upper"], binding=bind)
    ref = snap["materials"].get(snap["reference_material_id"])
    material = _seal(dict(
        material_id=M["material_id"], name=part.name, material_batch=batch, rho=part.rho, velocity=velocity, modes=modes,
        dispersion="0 < n < 2 用局部 Kramers-Kronig 带内色散，n ≥ 2 无色散",
        eta_eff_per_m=eta, batch_comparison=_compare(ref, M, mode) if ref is not None and ref is not M else None,
        status=_worst([m["alpha_ref_np_per_m"]["status"] for m in modes.values() if m["method"] != "handbook"]
                      + [eta["status"], velocity[mode]["status"]])))
    rows = [] if v is None else [{k: x for k, x in r.items() if k != "waveform"} for r in v["rows"]]
    hold = [r for r in rows if r["quantity"] != "snr"]
    vs = (v or {}).get("scope_by_material") or {}
    sc = _scope([], snap["scope"], vs[tgt]) if tgt in vs else snap["scope"]   # 训练集 ∪ 目标材料通过的盲测
    doc = dict(
        identity=dict(schema_version=FILE, profile_id=snap["profile_id"], tool_version=TOOL, model_contract_id=MODEL_CONTRACT,
                      required_features=dict(file=FILE, physics=MODEL_CONTRACT, abi=4),
                      created_utc=datetime.now(timezone.utc).isoformat(), status=status),
        system=system, material=material,
        scope_evidence=dict(probe_id=S["probe_id"], mode=mode, band_hz=band, path_m=sc["path_m"], angles_deg=sc["angles_deg"],
                            flaw_types=sc["flaw_types"], flaw_size_m=sc["flaw_size_m"],
                            tx_plans=vs[tgt].get("tx_plans", []) if tgt in vs else [], imaging=op,
                            fit_ids=snap["fit_observations"], holdout_ids=[] if v is None else v["holdout_observations"],
                            results=rows, fit_results=snap["fit_results"], baseline=snap["baseline"], acceptance=snap["acceptance"],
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
    """.undtcal.json 的语义校验（结构由 Schema 管）：system、material 两节的 SHA-256 与内容相符；复谱频点严格递增、有限、不过 Nyquist，
    f / re / im 等长，频带在频点范围里；n 的状态与取值一致（not_identified ⇒ estimate = null、source = fixed_prior、value_used 是 (0, 4]
    里的先验值）；只有 identified 的衰减 reusable；η_eff：identified 要有点估计，below_detection 要有上界、没有点估计，
    clutter_contaminated 两者都没有；validated ⇔ 证据里有盲测结果且全部通过、其中有这种材料自己的盲测（material_id）、系统体检没有不合格项。"""
    errs = []
    for k in ("system", "material"):
        try:
            _check_seal(doc[k], f"{k} 节")
        except ValueError as e:
            errs.append(str(e))
    ch = doc["system"]["chain_response"]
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
    mb = doc["material"]
    for mo, p in mb["modes"].items():
        n, a = p["n"], p["alpha_ref_np_per_m"]
        if n["status"] == "not_identified" and not (n["estimate"] is None and n["source"] == "fixed_prior"
                                                    and n["value_used"] is not None and 0 < n["value_used"] <= 4):
            errs.append(f"{mo} 波 n：not_identified 要 estimate = null、source = fixed_prior、value_used 为 (0, 4] 里的先验值")
        if n["status"] == "identified" and (n["estimate"] is None or n["value_used"] != n["estimate"]):
            errs.append(f"{mo} 波 n：identified 要有 estimate 且 value_used = estimate")
        if p["reusable"] and a["status"] != "identified":
            errs.append(f"{mo} 波衰减：{a['status']} 不能 reusable（只有 identified 的能入材料库）")
        if a["value_used"] is None:
            errs.append(f"{mo} 波衰减：value_used 不能为空（正演要用）")
    for mo, p in mb["velocity"].items():
        if p["value_used"] is None or not p["value_used"] > 0:
            errs.append(f"{mo} 波声速：value_used 要 > 0（正演要用）")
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
    # 旧版写的结果行没有 material_id，只能当它是这种材料的（旧版多材料时会把别的材料的盲测算进来，查不出来）
    elif ident == "validated" and not any(r.get("material_id", mb["material_id"]) == mb["material_id"] for r in main):
        errs.append(f"validated 要有材料 {mb['material_id']} 自己的盲测：现在的盲测都在别的材料上"
                    f"（{sorted({r.get('material_id') for r in main})}）")
    if ident == "validated" and any(c is not None and not c["passed"] for c in doc["system"]["checks"].values()):
        errs.append("validated 的档案系统体检不能有不合格项")
    return errs


# ---------------------------------------------------------------- 敏感性：衰减频率指数先验

def sensitivity(manifest, fix_n=(1.0, 2.0, 4.0), out=None, system=None):
    """不同先验 n（如 1 / 2 / 4）各跑一遍 fit（+ 有留出集时 validate）→ 对照表：目标材料的 α0、η_eff、盲测误差随 n 怎么变。
    n 辨识不了时结论对它不敏感才可信；盲测误差随 n 明显变说明要补不同频带或更大的深度范围来辨识 n。只是对照，不写档案。"""
    rows = []
    for n in fix_n:
        snap, _ = fit(manifest, system=system, fix_n=n)
        M = snap["materials"][snap["target_material_id"]]
        try:
            v = validate(snap, manifest)
        except ValueError as e:
            if "没有 holdout" not in str(e):
                raise
            v = None
        rows.append(dict(fix_n=n, attenuation=[dict(mode=a["mode"], alpha_db_per_mm=a["alpha_db_per_mm"], sigma_alpha=a["sigma_alpha"])
                                               for a in M["attenuation"]],
                         eta=None if M["grain"] is None else M["grain"]["eta"],
                         holdout=None if v is None else [dict(observation_id=r["observation_id"], quantity=r["quantity"],
                                                              error_db=r["error_db"], passed=r["passed"]) for r in v["rows"]],
                         passed=None if v is None else v["passed"]))
    doc = _jsonable(dict(kind="undt_fix_n_sensitivity", tool_version=TOOL, rows=rows))
    _write(doc, out)
    return doc


# ---------------------------------------------------------------- CLI

def main(argv=None):
    ap = argparse.ArgumentParser(prog="python -m undt.expcal", description="实验标定三步闭环：fit → validate → publish")
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("fit", help="只读拟合 / 质控集，写冻结快照")
    p.add_argument("manifest")
    p.add_argument("-o", "--out", required=True)
    p.add_argument("--system", help="沿用这份已发布 .undtcal.json 的 system 节，只标材料")
    p.add_argument("--fix-n", type=float, help="衰减频率指数先验（覆盖清单的 setup.fix_n）")
    p = sub.add_parser("validate", help="冻结快照对留出集盲测，写对照表")
    p.add_argument("snapshot")
    p.add_argument("manifest")
    p.add_argument("-o", "--out", required=True)
    p = sub.add_parser("publish", help="组装自包含 .undtcal.json")
    p.add_argument("snapshot")
    p.add_argument("validation", nargs="?")
    p.add_argument("-o", "--out", required=True)
    p = sub.add_parser("sensitivity", help="不同先验 n 各拟合一遍的对照表")
    p.add_argument("manifest")
    p.add_argument("--fix-n", type=float, nargs="+", default=[1.0, 2.0, 4.0])
    p.add_argument("--system", help="沿用这份已发布 .undtcal.json 的 system 节")
    p.add_argument("-o", "--out", required=True)
    a = ap.parse_args(argv)
    if a.cmd == "fit":
        snap, _ = fit(a.manifest, a.out, a.system, "manifest" if a.fix_n is None else a.fix_n)
        print(f"snapshot {a.out} sha256 {snap['sha256']}")
    elif a.cmd == "validate":
        rep = validate(a.snapshot, a.manifest, a.out)
        print(f"validation {a.out} passed={rep['passed']} beats_baseline={rep['beats_baseline']}")
    elif a.cmd == "publish":
        doc = publish(a.snapshot, a.validation, a.out)
        print(f"undtcal {a.out} status={doc['identity']['status']}")
    else:
        doc = sensitivity(a.manifest, a.fix_n, a.out, a.system)
        print(f"sensitivity {a.out} " + " ".join(f"n={r['fix_n']:g}:{r['passed']}" for r in doc["rows"]))
    return 0
