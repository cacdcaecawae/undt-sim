"""计算引擎：一个作业（JSON 可表示的 dict：探头、楔块、工件、缺陷、成像模式）→ 图像 / A 扫数组。

C# 桌面端经 `python -m undt run|serve` 调用（协议见 docs/引擎接口协议.md），examples/weld_ui.py 也是它的客户端。
Engine 实例缓存走时表和上一次的 FMC：同一截面只换成像模式时不重算 FMC，只沿焊缝移动（y 变、x 不变）时不重算走时表。
全部 SI 单位；展开坐标 z ∈ (T, 2T] 为经一次底面反射的镜像区（二次波）。
"""
import json
import math
import os
import shutil
import tempfile
import time
from dataclasses import fields
from pathlib import Path

import numpy as np

from .forward import _bilinear, _clutter, cache_key, simulate_fmc, split_flaw
from .imaging import ascan, sscan, sscan_grid, tfm, tfm_views, tof, tof_path
from .materials import MATERIALS, SPECKLE, TYPICAL_SPECKLE, Material, section_grains
from .physics import beam_field, beam_pulse, exit_point, fermat_bounce, focal_law, oop_distance, travel_time
from .probe import CalibratedProbe, WedgeArray, tx_shots, tx_sources
from .scatter import SDH, Crack, DiscFBH, Hole, Notch, PolygonFlaw, PolylineCrack, Pore

EXTRUDED = {"sdh": SDH, "hole": Hole, "crack": Crack, "polyline": PolylineCrack, "notch": Notch, "polygon": PolygonFlaw}
POINT = {"pore": (Pore, ("center", "y_center", "radius")), "fbh": (DiscFBH, ("center", "diameter", "y_center"))}
MODES = ("sscan", "tfm", "multiview_tfm", "beam_field")
PATHS = ("L", "T", "LL", "LT", "TL", "TT")
VIEWS = (("T", "T"), ("T", "TT"), ("TT", "T"), ("TT", "TT"))


def imaging_views(job, wave, contact):
    """每项选择一个互易类。电子噪声存在时两方向可能不同，融合时保留较强者。"""
    if "views" not in job:
        return [(a.replace("T", wave), b.replace("T", wave)) for a, b in VIEWS]
    pairs = job["views"]
    if not isinstance(pairs, (list, tuple)) or not pairs:
        raise ValueError("views 须为非空的声路对列表")
    views = {}
    for pair in pairs:
        if not isinstance(pair, (list, tuple)) or len(pair) != 2 or any(p not in PATHS for p in pair):
            raise ValueError(f"views 中每项须是两条声路，取值为 {PATHS}")
        a, b = pair
        if contact and ("T" in a or "T" in b):
            raise ValueError("接触式多视图只支持 L 和 LL 声路，所选视图含 T")
        views[a, b] = views[b, a] = None
    return list(views)


def flaw_views(wave, all_modes, contact=False):
    """缺陷正演的视图（发射声路, 接收声路），发射、接收取同一组声路的全部配对，所以集合对称、FMC 严格互易。
    all_modes：直射 L、T 和经底面的 LL、LT、TL、TT 六条声路（36 个视图）——工件里纵波、横波同时存在，和真机一样；
    否则只有 wave 波的直射与同型底面反射（4 个视图）。接触式只能发 L，声路为 L、LL、LT。"""
    if not all_modes:
        legs = (wave, wave * 2)
    else:
        legs = ("L", "LL", "LT") if contact else ("L", "T", "LL", "LT", "TL", "TT")
    return [(a, b) for a in legs for b in legs]


def backwall_combos(wave, all_modes):
    """底面直接回波的波型组合（下行 + 上行），与 flaw_views 同一取舍：全波型为全部组合，否则只有 wave 波同型反射。"""
    return True if all_modes else [wave * 2]


def _material(spec, what):
    if spec is None:
        return None
    if isinstance(spec, str):
        if spec not in MATERIALS:
            raise ValueError(f"{what}: 未知材料 {spec!r}，可选 {sorted(MATERIALS)}")
        return MATERIALS[spec]
    return Material(**{"name": "custom", **spec})


JOB_KEYS = {"id", "mode", "display", "probe", "wedge", "part", "wave", "all_modes", "backwall", "wedge_reverb_db", "noise_rms",
            "fs", "t0", "flaws", "grid", "sscan", "ascan_angle", "point", "time", "out_dir", "views", "amplitude_mode", "spectrum", "tx"}
AMPLITUDE_MODES = ("legacy_virtual_ref", "calibrated_linear_rf")   # C ABI 4 的 UNDT_AMP_*（SPEC §12）
SUB_KEYS = {"part": {"material", "T", "roughness", "speckle", "weld"}, "grid": {"x", "z", "step"},
            "sscan": {"angles", "focus_depth"}}


def _check_keys(job):
    """作业顶层和 part / grid / sscan 的字段名检查：拼错的字段报错，不静默忽略。"""
    bad = set(job) - JOB_KEYS
    if bad:
        raise ValueError(f"作业: 未知字段 {sorted(bad)}，可用 {sorted(JOB_KEYS)}")
    for k, allowed in SUB_KEYS.items():
        bad = set(job.get(k, {})) - allowed
        if bad:
            raise ValueError(f"{k}: 未知字段 {sorted(bad)}，可用 {sorted(allowed)}")


def _nonfinite(o, path="作业"):
    """第一个非有限数值（NaN、±Infinity）的字段路径，没有则为 None。JSON 里的 NaN / Infinity 和 dict 输入一样逐值查。"""
    if isinstance(o, float):
        return None if math.isfinite(o) else path
    if isinstance(o, np.ndarray):
        return None if o.dtype.kind not in "fc" or np.isfinite(o).all() else path
    items = o.items() if isinstance(o, dict) else enumerate(o) if isinstance(o, (list, tuple)) else ()
    for k, v in items:
        bad = _nonfinite(v, f"{path}.{k}")
        if bad:
            return bad
    return None


def _cal_spectrum(spec):
    """作业的 spectrum（发布的标定复谱 S_cal）→ (f, s, τ)。规则同 C ABI 4 的 undt_spectrum_create_v4（SPEC §12）；有限值由 _nonfinite 先查过。"""
    if not isinstance(spec, dict) or set(spec) != {"f_hz", "re", "im", "interp_delay_s"}:
        raise ValueError("spectrum 须为 {f_hz, re, im, interp_delay_s}")
    f, re, im = (np.asarray(spec[k], float) for k in ("f_hz", "re", "im"))
    if f.ndim != 1 or not 2 <= len(f) <= 1_000_000 or re.shape != f.shape or im.shape != f.shape:
        raise ValueError("spectrum：f_hz、re、im 须为等长一维数组，2..1000000 个频点")
    if not (f[0] >= 0 and np.all(np.diff(f) > 0)):
        raise ValueError("spectrum.f_hz 须 ≥ 0 且严格递增")
    return f, re + 1j * im, float(spec["interp_delay_s"])


def _tx_plan(job, n_el, mode):
    """作业的 CTFM 发射计划 tx = {first, count, step} → (first, count, step)（规则同 C ABI 的 undt_compute_v5，SPEC §13）。
    不给或 {0, 1, 1}（单阵元全矩阵）→ None，与不带 tx 逐位相同；别的计划只用于 tfm / multiview_tfm，不静默退回。"""
    if "tx" not in job:
        return None
    t = job["tx"]
    if not isinstance(t, dict) or set(t) != {"first", "count", "step"}:
        raise ValueError("tx 须为 {first, count, step}")
    plan = (t["first"], t["count"], t["step"])
    tx_shots(n_el, plan)
    if plan == (0, 1, 1):
        return None
    if mode not in ("tfm", "multiview_tfm"):
        raise ValueError("CTFM 发射计划只用于 tfm / multiview_tfm（扇扫、声场按聚焦法则发射，没有分组发射）")
    return plan


def _kw(cls, spec, what, drop=()):
    """dict → dataclass，未知字段报错（拼写错误不能被静默忽略）。"""
    names = {f.name for f in fields(cls)}
    bad = set(spec) - names - set(drop)
    if bad:
        raise ValueError(f"{what}: 未知字段 {sorted(bad)}，可用 {sorted(names)}")
    return {k: v for k, v in spec.items() if k in names}


def _flaw(spec, k, step):
    """一项缺陷 dict → (id, 缺陷对象, 沿焊缝范围 (y0, y1) 或 None)。结构与尺寸全部在这里校验（截面筛选之前）。"""
    s = dict(spec)
    typ, fid = s.pop("type", None), str(s.pop("id", k))
    what = f"缺陷 {fid}"
    if typ in POINT:
        cls, need = POINT[typ]
        kw, yr = _kw(cls, s, what), None
        if not set(need) <= set(kw):
            raise ValueError(f"{what}: {typ} 需要字段 {list(need)}（点状缺陷，不给沿焊缝范围 y）")
    elif typ in EXTRUDED:
        cls = EXTRUDED[typ]
        if "y" not in s:
            raise ValueError(f"{what}: 缺少沿焊缝范围 y: [y0, y1]")
        yr = s.pop("y")
        if len(yr) != 2 or not yr[0] <= yr[1]:
            raise ValueError(f"{what}: y 须为 [y0, y1]，y0 ≤ y1")
        kw = _kw(cls, s, what)
        if typ == "crack":
            kw.setdefault("n_pts", max(8, math.ceil(kw.get("length", 0) / step)))
    else:
        raise ValueError(f"{what}: 未知类型 {typ!r}，可选 {sorted(EXTRUDED) + sorted(POINT)}")
    for key in ("radius", "length", "diameter", "width", "step", "n_pts"):
        if key in kw and not kw[key] > 0:
            raise ValueError(f"{what}: {key} 须 > 0")
    if "center" in kw:
        kw["center"] = tuple(kw["center"])
        if len(kw["center"]) != 2:
            raise ValueError(f"{what}: center 须为 [x, z]")
    if "vertices" in kw:
        kw["vertices"] = np.asarray(kw["vertices"], float)
        m = 3 if typ == "polygon" else 2
        if kw["vertices"].ndim != 2 or kw["vertices"].shape[1] != 2 or len(kw["vertices"]) < m:
            raise ValueError(f"{what}: vertices 须为至少 {m} 个 [x, z]")
    try:
        return fid, cls(**kw), yr
    except TypeError as e:
        raise ValueError(f"{what}: {e}") from None


def section_flaws(specs, y, step):
    """缺陷表 → 参与正演的缺陷对象与截面内缺陷的 id。全部缺陷先校验，再按截面取。
    挤出型（sdh / crack / ...）给 "y": [y0, y1]，y0 ≤ y ≤ y1 时在截面内并参与正演；点状（"pore" 球形气孔、"fbh" 平底孔圆盘）
    总是参与正演（离面由出平面点目标因子衰减），|y − y_center| < 半径（fbh 为直径的一半）时列为截面内。step：裂纹面元间距的默认值。"""
    out, ids = [], []
    for fid, fl, yr in [_flaw(s, k, step) for k, s in enumerate(specs)]:
        if yr is None:
            out.append(fl)
            if abs(y - fl.y_center) < (fl.radius if isinstance(fl, Pore) else fl.diameter / 2):
                ids.append(fid)
        elif yr[0] <= y <= yr[1]:
            out.append(fl)
            ids.append(fid)
    return out, ids


def sample_rate(probe, fs=None):
    """采样率：高斯谱带上限 f_hi = f0 + σ_f·sqrt(2 ln 1000)（|S| = 1e-3 处，σ_f = bw·f0 / (2 sqrt(2 ln 2))）。
    fs 不给（None / 0）时取 max(25 MHz, 4 f_hi 向上取整到 MHz)；给了但 f_hi ≥ fs/2 报错。返回 (fs, σ_f, f_hi)。"""
    sig = probe.bw * probe.f0 / (2 * math.sqrt(2 * math.log(2)))
    f_hi = probe.f0 + sig * math.sqrt(2 * math.log(1000))
    if not fs:
        return max(25e6, 1e6 * math.ceil(4 * f_hi / 1e6)), sig, f_hi
    fs = float(fs)
    if f_hi >= fs / 2:
        raise ValueError(f"采样率 fs = {fs / 1e6:g} MHz 不够：探头 {probe.f0 / 1e6:g} MHz、带宽 {probe.bw:g} 的频带上限 "
                         f"{f_hi / 1e6:.3f} MHz，fs 至少要 {2 * f_hi / 1e6:.3f} MHz 以上（不给 fs 则自动取 {4 * f_hi / 1e6:.0f} MHz 量级）")
    return fs, sig, f_hi


def cal_late(probe):
    """标定复谱 S_cal 冲激响应的晚端 τ + t̄ + 3σ（SPEC §12.6），名义探头为 0。t̄、σ 是去线性相位的残余 d 分段线性插值后
    |h(t)|² 的质心与均方根宽度，按格点闭式求和（不 unwrap）：∫|d|² = Σ Δf(|a|² + Re a*b + |b|²)/3、t̄ = Σ Im(a*b) / (2π∫|d|²)、
    t̄² + σ² = Σ |b − a|²/Δf / ((2π)²∫|d|²)（带边的跳变不计）。回波比几何走时晚这么多，窗不加长就从窗尾折返到窗头。"""
    if not isinstance(probe, CalibratedProbe):
        return 0.0
    f, tau = probe.f_cal, probe.interp_delay
    d = probe.s_cal * np.exp(-2j * np.pi * f * tau)
    a, b, w = d[:-1], d[1:], np.diff(f)
    ab = a.conj() * b
    e = (w * (np.abs(a) ** 2 + ab.real + np.abs(b) ** 2)).sum() / 3
    if not e > 0:
        return max(0.0, tau)
    m1, m2 = ab.imag.sum() / (2 * np.pi * e), (np.abs(b - a) ** 2 / w).sum() / ((2 * np.pi) ** 2 * e)
    return max(0.0, tau + m1 + 3 * math.sqrt(max(0.0, m2 - m1 * m1)))


def window_points(probe, wedge, part, T, wave, fs, sig, f_hi, xg, zg, flaws, views, combos, grain_z, angles, depth, t0=0.0,
                  y=0.0, reverb=False):
    """采集窗 [t0_eff, t0_eff + n_t/fs)，返回 (t0_eff, n_t)，n_t = 512·ceil((t_max − t0_eff)·fs / 512)。
    t_max 为下列各项的最大值 + 2·δ_max + 脉冲尾长：
    成像网格四角（展开坐标）的直线双程走时；每个缺陷（长裂纹按分块后的每块）中心沿缺陷各声路的 2·max 走时 + 2·半径 / c_min；
    点状缺陷（气孔、平底孔，阵元长度 H > 0）的每个阵元走时再加出平面延时 (|y − y_c| + H/2)² / (2·Σ r_m c_m)：forward 的点目标因子
    E(Δy) 是阵元长度上 e^{ik(y' − Δy)²/(2R)} = e^{iω(y' − Δy)²/(2Σ r_m c_m)} 的积分，这是其中最晚的一份（600 mm 板、离面 200 mm 约 11 μs）；
    底面回波各波型组合、各收发对的 Fermat 走时；散斑区四角（grain_z = 晶粒区真实深度 (z_lo, z_hi)，无散斑为 None）的直射与经底面同型双程走时。
    δ_max 为扇扫全部角度与 A 扫角度的聚焦法则最大延时（与成像模式无关，换模式时 FMC 缓存仍有效），尾长 2 μs + 6/(2πσ_f)，标定探头再加 cal_late。
    窗太短时深处的回波（如厚板底面）在频域合成里循环折返到浅层，成为不存在的缺陷指示。
    分块用 f_hi 代替正演频带的最高频点（二者差不到一个频率格；这里只需上界，避免 n_t ↔ 频带的循环依赖）。
    起点 t0：0 → 0；< 0 → t_safe；> 0 → min(t0, t_safe)，再向下落到采样格。t_safe = max(0, t_first − 尾长)，
    t_first = 2·(h_min / c_楔块 + z_first / c_L) 是全部回波最早到达的严格下界（竖直距离是各段长度的下界，c_L 是工件里最快的声速）：
    h_min 为子线源离工件表面的最小高度（接触式 0），z_first 为各缺陷块 max(0, z − ext)、底面 T、晶粒区 z_lo、楔块混响开启时 0
    （楔块–工件界面首波，reverb = True）的最小值，一项都没有时 t_safe = 0。y 为探头沿焊缝位置。"""
    tt = lambda pts, path=wave: travel_time(probe, wedge, part, np.asarray(pts, float), path, T if len(path) == 2 else None)
    t = [2 * tt([[xg[0], zg[-1]], [xg[-1], zg[-1]], [xg[0], 0.0], [xg[-1], 0.0]]).max()]
    paths = list(dict.fromkeys(p for v in views for p in v))
    c_min = min(part.c(ch) for p in paths for ch in p)
    z_first = []
    for fl in flaws:
        for b in split_flaw(fl, probe, 2 * np.pi * f_hi / c_min):
            ext = np.hypot(*b.surface()[0].T).max() if hasattr(b, "surface") else b.radius
            c = np.array([b.center], float)
            off = (abs(y - b.y_center) + probe.elevation / 2) ** 2 if getattr(b, "point", False) and probe.elevation else 0.0
            late = [tt(c, p)[:, 0] + (off / (2 * oop_distance(probe, wedge, part, c, p, T if len(p) == 2 else None)[:, 0] * part.c(p[-1]))
                                      if off else 0.0) for p in paths]
            t.append(2 * max(v.max() for v in late) + 2 * ext / c_min)
            z_first.append(max(0.0, b.center[1] - ext))
    if reverb:
        z_first.append(0.0)
    if combos:
        el = probe.elements()
        src = np.stack(np.broadcast_arrays(el[:, None, 0], el[:, None, 1] + el[None, :, 1]), -1)
        dst = np.c_[el[:, 0], np.zeros(len(el))]
        for a, b in (["LL"] if wedge is None else ["LL", "LT", "TL", "TT"]) if combos is True else combos:
            t.append(fermat_bounce(src, dst, part.cl if wedge is None else wedge.cl, part.c(a), part.c(b), T)["t"].max())
        z_first.append(T)
    if grain_z:
        (z_lo, z_hi), x_lo, x_hi = grain_z, xg[0] - 5e-3, xg[-1] + 5e-3
        g = [[x_lo, z_lo], [x_hi, z_lo], [x_lo, z_hi], [x_hi, z_hi]]
        t.append(2 * max(tt(g).max(), tt(g, wave * 2).max()))
        z_first.append(z_lo)
    dmax = max(focal_law(probe, wedge, part, a, wave, depth).max() for a in angles)
    t_max = max(t) + 2 * dmax + 2e-6 + 6 / (2 * np.pi * sig) + cal_late(probe)   # 名义探头加 0.0，逐位不变
    if t0:
        h = 0.0 if wedge is None else np.maximum(0.0, -probe.segments()[..., 1]).min() / wedge.cl
        lead = 2e-6 + 6 / (2 * np.pi * sig)
        t_safe = max(0.0, 2 * (h + min(z_first) / part.cl) - lead) if z_first else 0.0
        t0 = math.floor((t_safe if t0 < 0 else min(t0, t_safe)) * fs) / fs
    return t0, 512 * int(math.ceil((t_max - t0) * fs / 512))


def _axis(lo, hi, step):
    return np.arange(lo, hi + step / 2, step)


def _peak(a, res):
    """|a| 最大处：展开坐标 (x, z)、值、真实深度、直射 / 二次波区、像素下标。"""
    iz, ix = np.unravel_index(np.nanargmax(a), a.shape)
    z, T = float(res["z"][iz]), res["T"]
    return dict(x=float(res["x"][ix]), z=z, value=float(a[iz, ix]), z_real=z if z <= T else 2 * T - z,
                leg="direct" if z <= T else "skip", ix=int(ix), iz=int(iz))


class Engine:
    def __init__(self):
        self._tabs, self._grains, self._fmc, self._pulse, self._fmc_peak = {}, {}, (None, None), (None, None), 0.0

    def _tau(self, probe, wedge, part, path, T, pts, H=0.25e-3):
        """阵元 → pts 沿声路 path 的走时 (N, P)。平板：探头平移 Δx 等于像素平移 −Δx，所以走时表在相对探头的网格（步长 H）上
        算一次缓存，之后各探头位置双线性插值（走时光滑，插值误差 < 1 ns，采样间隔是 40 ns）。表不够大时连同 ±30 mm 余量重算。"""
        base = WedgeArray(**{f.name: getattr(probe, f.name) for f in fields(WedgeArray)} | {"x_center": 0.0})   # 只按几何进键（同 C++）
        key = cache_key((base, wedge, part.cl, part.ct, path, T, H))
        rel = pts - [probe.x_center, 0.0]
        lo, hi = rel.min(0), rel.max(0)
        tab = self._tabs.get(key)
        if tab is None or np.any(lo < tab[0]) or np.any(hi > tab[1]):
            if tab is not None:
                lo, hi = np.minimum(lo, tab[0]), np.maximum(hi, tab[1])
            lo, hi = np.array([lo[0] - 30e-3, max(lo[1] - H, 0.0)]), hi + [30e-3, H]
            gx, gz = np.arange(lo[0], hi[0] + H, H), np.arange(lo[1], hi[1] + H, H)
            G = np.stack(np.meshgrid(gx, gz, indexing="ij"), -1).reshape(-1, 2)
            if tab is None and len(self._tabs) >= 12:
                self._tabs.pop(next(iter(self._tabs)))
            tab = self._tabs[key] = (lo, hi, gx, gz, tof_path(base, wedge, part, G, path, T).reshape(-1, len(gx), len(gz)))
        gx, gz, tt = tab[2], tab[3], tab[4]
        return _bilinear(rel, gx, gz, H)(tt.reshape(len(tt), -1))

    def compute(self, job):
        """作业 dict → 结果 dict（numpy 数组 + 元数据），字段见 docs/引擎接口协议.md。"""
        tic = time.perf_counter()
        job = dict(job)
        _check_keys(job)
        bad = _nonfinite(job)
        if bad:
            raise ValueError(f"{bad} 不是有限数值（NaN / Infinity 拒收）")
        mode, display = job.get("mode", "sscan"), job.get("display", "envelope")
        if mode not in MODES:
            raise ValueError(f"mode 须为 {MODES} 之一，收到 {mode!r}")
        if display not in ("envelope", "rf"):
            raise ValueError(f"display 须为 'envelope' 或 'rf'，收到 {display!r}")
        if display == "rf" and mode != "sscan":
            raise ValueError("display = 'rf' 只支持 sscan（TFM 输出包络）")
        amp, cal = job.get("amplitude_mode", AMPLITUDE_MODES[0]), None
        if amp not in AMPLITUDE_MODES:
            raise ValueError(f"amplitude_mode 须为 {AMPLITUDE_MODES} 之一，收到 {amp!r}")
        if amp == AMPLITUDE_MODES[0]:
            if "spectrum" in job:
                raise ValueError("LEGACY 模式不带复谱：spectrum 只用于 amplitude_mode = calibrated_linear_rf")
        else:                                     # 拒收规则与报错同 C ABI 4 的 undt_compute_v4（SPEC §12）
            if "spectrum" not in job:
                raise ValueError("标定模式要给复谱 spectrum（发布的 S_cal）")
            if mode == "beam_field":
                raise ValueError("标定模式不支持声场：S_cal 是双程整链响应，没有单程发射谱")
            if job.get("wedge_reverb_db") is not None:
                raise ValueError("标定模式不加楔块混响：混响电平按 fmc_peak 的相对量定，会随缺陷变，档案也没有标定混响")
            if not (job.get("fs") or 0) > 0:
                raise ValueError("标定模式要给标定采样率 fs（不按名义频带自动选）")
            cal = _cal_spectrum(job["spectrum"])
        pj = dict(job["probe"])
        y = float(pj.pop("y", 0.0))
        kw = _kw(WedgeArray, pj, "probe")         # 标定探头的 f0 / bw 仍是名义值：只定采样率检查、采集窗尾长与裂纹面元间距
        probe = WedgeArray(**kw) if cal is None else CalibratedProbe(**kw, f_cal=cal[0], s_cal=cal[1], interp_delay=cal[2])
        wedge = _material(job.get("wedge", "rexolite"), "wedge")
        partj = dict(job["part"])
        part = _material(partj.get("material", "carbon_steel"), "part.material")
        T = float(partj["T"])
        if not (T > 0 and 1 <= probe.n_el <= 128 and probe.f0 > 0 and probe.bw > 0):
            raise ValueError("part.T 须 > 0，probe.n_el 须在 1..128，probe.f0、probe.bw 须 > 0")
        tx = _tx_plan(job, probe.n_el, mode)
        wave = job.get("wave", "T")
        if wave not in ("L", "T") or (wedge is None and wave != "L"):
            raise ValueError("wave 须为 'L' 或 'T'（接触式只支持 'L'）")
        if "views" in job and mode != "multiview_tfm":
            raise ValueError("views 只适用于 multiview_tfm")
        selected = imaging_views(job, wave, wedge is None) if mode == "multiview_tfm" else []
        fs, sig, f_hi = sample_rate(probe, job.get("fs"))
        g = job.get("grid", {})
        step = float(g.get("step", 0.25e-3))
        (x0, x1), (z0, z1) = g.get("x", (probe.x_center - 20e-3, probe.x_center + 100e-3)), g.get("z", (step, 2 * T))
        if not (step > 0 and x1 > x0 and z1 > z0 >= 0):
            raise ValueError("grid 须满足 step > 0、x1 > x0、z1 > z0 ≥ 0（z 为展开坐标，工件内）")
        if (x1 - x0) / step * (z1 - z0) / step > 4e6:
            raise ValueError("网格超过 400 万像素：请加大 step 或缩小范围")
        xg, zg = _axis(x0, x1, step), _axis(z0, z1, step)
        sc = job.get("sscan", {})
        a = sc.get("angles", (35.0, 75.0, 1.0))
        if len(a) != 3 or not (a[1] > a[0] and a[2] > 0):
            raise ValueError("sscan.angles 须为 [起始角, 终止角, 步长]（度），终止 > 起始、步长 > 0")
        angles = _axis(*a)
        depth = sc.get("focus_depth", 15e-3)
        law_angles = list(angles) + ([float(job["ascan_angle"])] if "ascan_angle" in job else [])
        if wedge is None and np.max(np.abs(law_angles)) >= 90:
            raise ValueError("接触式扇扫 / A 扫角度须在 (−90°, 90°) 内")
        if wedge is not None and wedge.cl / part.c(wave) * np.sin(np.deg2rad(np.max(np.abs(law_angles)))) >= 1:
            raise ValueError(f"扇扫 / A 扫角度超过楔块内的临界角（{wave} 波，楔块 cL = {wedge.cl:g} m/s）")
        flaws, ids = section_flaws(job.get("flaws", []), y, part.c(wave) / probe.f0 / 16)
        if not probe.elevation and any(getattr(fl, "point", False) for fl in flaws):
            raise ValueError("气孔 / 平底孔是点状缺陷，需要阵元长度 elevation > 0")
        res = dict(mode=mode, y=y, T=T, flaws_in_section=ids, x=xg, z=zg, step=step, fs=fs, n_t=0, t0=0.0, fmc_peak=0.0)
        geo = (probe, wedge, part, wave)

        if mode == "beam_field":
            ang = float(job.get("ascan_angle", 60.0))
            dl = focal_law(probe, wedge, part, ang, wave, depth)
            X, Z = np.meshgrid(xg, zg)
            pts = np.c_[X.ravel(), Z.ravel()]
            if "time" in job:                     # 脉冲声场快照（实部），否则 f0 处连续波幅值
                key = cache_key((geo, ang, depth, xg[0], xg[-1], zg[0], zg[-1], len(xg), len(zg), T))
                if self._pulse[0] != key:
                    f = np.arange(0.1e6, 2 * probe.f0, 20e3)
                    s = probe.spectrum(f)
                    keep = np.abs(s) > 1e-3
                    self._pulse = (key, beam_pulse(probe, wedge, part, pts, f[keep], s[keep], dl, wave, T))
                img = self._pulse[1](float(job["time"])).real
            else:
                up = pts[:, 1] <= T
                v = np.empty(len(pts), complex)
                f0 = np.array([probe.f0])
                v[up] = beam_field(probe, wedge, part, pts[up], f0, dl, wave)[0]
                v[~up] = beam_field(probe, wedge, part, np.c_[pts[~up, 0], 2 * T - pts[~up, 1]], f0, dl, wave, T)[0]
                img = np.abs(v)
            res.update(image=img.reshape(X.shape), kind="field_rf" if "time" in job else "field_cw", angle=ang)
            return self._finish(res, tic, {}, display)

        # ---------- FMC（同一场景只算一次） ----------
        level = partj.get("speckle", "typical")
        if level == "typical":
            name = partj.get("material", "carbon_steel")
            level = TYPICAL_SPECKLE.get(name, "none") if isinstance(name, str) else "none"
        if isinstance(level, str) and level not in SPECKLE:
            raise ValueError(f"part.speckle 须为 {list(SPECKLE) + ['typical']} 之一或 η 数值，收到 {level!r}")
        eta = SPECKLE[level] if isinstance(level, str) else float(level)
        backwall, rough = bool(job.get("backwall", True)), float(partj.get("roughness", 0.0))
        reverb, noise = job.get("wedge_reverb_db"), job.get("noise_rms")
        if noise is not None and not noise >= 0:
            raise ValueError("noise_rms 须 ≥ 0（电子噪声的绝对 rms，与 fmc_peak 同单位）")
        all_modes = job.get("all_modes", True)
        if not isinstance(all_modes, bool):
            raise ValueError("all_modes 须为 true / false")
        views = flaw_views(wave, all_modes, wedge is None)
        combos = backwall and backwall_combos(wave, all_modes)
        zr = np.clip(np.where(zg <= T, zg, 2 * T - zg), 0.0, T)          # 网格各行的真实深度
        grain_z = (float(max(zr.min() - 5e-3, 0.0)), float(min(zr.max() + 5e-3, T))) if eta > 0 else None
        t0, n_t = window_points(probe, wedge, part, T, wave, fs, sig, f_hi, xg, zg, flaws, views, combos, grain_z,
                                law_angles, depth, float(job.get("t0", 0.0)), y, reverb is not None)
        g_step = max(0.5e-3, min(step, 1e-3))                  # 晶粒插值表步长：粗网格的大范围成像放大到 1 mm，表的内存为 1/4
        fkey = cache_key((geo, T, fs, t0, n_t, flaws, eta, grain_z, g_step, all_modes, combos, rough, reverb, noise, y, xg[0], xg[-1], tx))
        t_fmc = 0.0
        if self._fmc[0] != fkey:
            start_fmc = time.perf_counter()
            # 散斑固定在工件三维空间的瓦片里（materials.section_grains）：探头、网格、截面连续移动时散斑连续变化
            grains = section_grains(part, T, eta, wave, y, (xg[0] - 5e-3, xg[-1] + 5e-3), grain_z)
            if len(self._grains) > 8:
                self._grains.clear()
            rf = simulate_fmc(probe, wedge, part, T, flaws, wave, fs, n_t, grains=grains, t0=t0, views=views,
                              include_backwall=combos, roughness=rough, cache=self._grains, y=y, grain_step=g_step, tx=tx)
            self._fmc_peak = float(np.abs(rf).max())              # 确定性 FMC（缺陷 + 底面 + 散斑；CTFM 是分组求和后的）的峰值，混响按它定起始电平
            rf = _clutter(rf, probe, wedge, fs, t0, np.random.default_rng(int(round(y * 1e4)) & 0x7FFFFFFF), reverb,
                          noise_rms=noise, tx=tx)
            self._fmc = (fkey, rf)
            t_fmc = time.perf_counter() - start_fmc
        rf = self._fmc[1]
        res.update(n_t=n_t, t0=t0, fmc_peak=self._fmc_peak)

        # ---------- 成像 ----------
        X, Z = np.meshgrid(xg, zg)
        H = max(0.25e-3, min(step, 1e-3))                     # 走时表步长：细网格 0.25 mm，粗网格跟着放大（≤ 1 mm）
        if mode == "sscan":
            n_s = max(100, int(math.ceil(zg[-1] / (0.5 * (zg[1] - zg[0])))))
            _, Zs, s = sscan(rf, fs, probe, wedge, part, angles, wave, depth, zg[-1], n_s, t0=t0, envelope=False)
            img = sscan_grid(s, angles, Zs[0], probe, wedge, part, xg, zg, wave)
            res["angles"] = angles
        elif mode == "tfm":                                   # 展开坐标上的直线走时：z ≤ T 直射，z > T 即经底面的二次波
            pts = np.c_[X.ravel(), Z.ravel()]
            tau = self._tau(probe, wedge, part, wave, None, pts, H)
            if tx is None:
                img = tfm(rf, fs, tau, t0=t0).reshape(X.shape)
            else:                                             # CTFM：发射腿从孔径中心的点源算（SPEC §13），接收腿照旧
                img = tfm(rf, fs, self._tau(tx_sources(probe, tx), wedge, part, wave, None, pts, H), t0=t0, tau_rx=tau).reshape(X.shape)
        else:
            real = Z <= T
            if not real.any():
                raise ValueError("multiview_tfm 只在真实深度 z ≤ T 成像，grid.z 与之没有交集")
            pts = np.c_[X[real], Z[real]]
            used = list(dict.fromkeys(p for v in selected for p in v))
            legs = {p: self._tau(probe, wedge, part, p, T, pts, H) for p in used}
            src = legs if tx is None else {p: self._tau(tx_sources(probe, tx), wedge, part, p, T, pts, H) for p in used}
            img = np.full(X.shape, np.nan)
            # selected 里互易对 (a, b)、(b, a) 都在：CTFM 两个方向的像不同（发射腿是点源），逐像素取大，同电子噪声下的规则（SPEC §8）
            img[real] = np.maximum.reduce(tfm_views(rf, fs, [(src[a], legs[b]) for a, b in selected], t0=t0))
        res.update(image=img, kind="envelope")
        if "ascan_angle" in job and tx is None:              # CTFM 没有 A 扫：发射不能按聚焦法则合成（SPEC §13）
            ang = float(job["ascan_angle"])
            t, a = ascan(rf, fs, probe, wedge, part, ang, wave, depth, t0)
            # 这条声线上各深度（图像的 z 轴，展开坐标）对应的 A 扫时刻，取法和 sscan 逐点取样相同：2·min_i(δ_i + τ_i)。
            # 客户端拿它把截面上的光标深度和 A 扫的时间光标互相换算，不用自己算 Fermat 和聚焦法则
            xe = exit_point(probe, wedge, part, ang, wave)
            dl = focal_law(probe, wedge, part, ang, wave, depth)
            ray_t = 2 * (dl[:, None] + tof(probe, wedge, part, np.c_[xe + zg * np.tan(np.deg2rad(ang)), zg], wave)).min(0)
            res.update(ascan_t=t, ascan=a, angle=ang, ray=dict(exit_x=float(xe), tan=float(np.tan(np.deg2rad(ang))), t=ray_t))
        return self._finish(res, tic, {"fmc": t_fmc}, display)

    @staticmethod
    def _finish(res, tic, timing, display):
        """两个峰：envelope_peak = |image|（扇扫为 |解析信号|，声场为 |值|）最大处；display_peak = 实际输出数组
        display_image（扇扫 RF 显示为实部）的 |值| 最大处。max_abs 同 display。"""
        img = res["image"]
        env = np.abs(img)
        if np.all(np.isnan(env)):
            raise ValueError("网格与成像区域没有交集")
        if np.iscomplexobj(img):
            disp, res["kind"] = (img.real, "rf") if display == "rf" else (env, "envelope")
        else:
            disp = img
        res.update(display_image=disp, envelope_peak=_peak(env, res), display_peak=_peak(np.abs(disp), res),
                   max_abs=float(np.nanmax(np.abs(disp))))
        res["timing"] = dict(timing, total=time.perf_counter() - tic)
        return res


# ---------------- 对外协议：result.json + 小端 float32 行优先 .bin（字段见 docs/引擎接口协议.md） ----------------
PROTOCOL = 3


def _axis_info(a, step):
    """网格轴 = start + k·step（k = 0..n−1，与 numpy.arange 生成方式一致）。"""
    return dict(start=float(a[0]), step=step, n=int(len(a)))


def write_result(out_dir, result):
    """result.json 原子写（同目录临时文件 + os.replace）：读方要么看到旧的完整文件，要么看到新的，不会读到半个。"""
    out = Path(out_dir)
    out.mkdir(parents=True, exist_ok=True)
    tmp = out / f"result.json.{os.getpid()}.tmp"
    tmp.write_text(json.dumps(result, ensure_ascii=True, indent=1, allow_nan=False), encoding="utf-8")
    os.replace(tmp, out / "result.json")


def run(job, out_dir, engine=None):
    """作业 → out_dir/result.json + image.bin（+ ascan.bin），返回 result（即 result.json 的内容，可直接 json.dumps）。"""
    tic = time.perf_counter()
    res = (engine or Engine()).compute(job)
    t_w = time.perf_counter()
    out = Path(out_dir).resolve()
    out.mkdir(parents=True, exist_ok=True)
    img = np.ascontiguousarray(res["display_image"], "<f4")
    img.tofile(out / "image.bin")
    result = dict(
        ok=True, protocol=PROTOCOL, id=job.get("id"), mode=res["mode"], kind=res["kind"], y=res["y"], T=res["T"],
        flaws_in_section=res["flaws_in_section"], fs=res["fs"], n_t=res["n_t"], t0=res["t0"], fmc_peak=res["fmc_peak"],
        image=dict(file=str(out / "image.bin"), dtype="float32", byte_order="little", order="row-major",
                   shape=list(img.shape), x=_axis_info(res["x"], res["step"]), z=_axis_info(res["z"], res["step"]),
                   has_nan=bool(np.isnan(img).any()), max_abs=res["max_abs"]),
        envelope_peak=res["envelope_peak"], display_peak=res["display_peak"])
    if "angles" in res:
        a = res["angles"]
        result["angles"] = dict(start=float(a[0]), stop=float(a[-1]), step=float(a[1] - a[0]) if len(a) > 1 else 0.0)
    if "angle" in res:
        result["angle"] = res["angle"]
    if "point" in job:
        x, z = map(float, job["point"])
        ix, iz = int(round((x - res["x"][0]) / res["step"])), int(round((z - res["z"][0]) / res["step"]))
        inside = 0 <= ix < img.shape[1] and 0 <= iz < img.shape[0]
        v = float(img[iz, ix]) if inside else float("nan")
        result["point"] = dict(x=x, z=z, ix=ix, iz=iz, value=None if math.isnan(v) else v)
    if "ascan" in res:
        a = np.ascontiguousarray(np.stack([res["ascan"].real, np.abs(res["ascan"])]), "<f4")
        a.tofile(out / "ascan.bin")
        t = res["ascan_t"]
        result["ascan"] = dict(file=str(out / "ascan.bin"), dtype="float32", byte_order="little", order="row-major",
                               shape=list(a.shape), rows=["rf", "envelope"], t0=float(t[0]), dt=float(t[1] - t[0]))
        r = res["ray"]
        result["ascan"]["ray"] = dict(exit_x=r["exit_x"], tan=r["tan"], t=[round(float(v), 12) for v in r["t"]])
    tm = res["timing"]
    result["timing_ms"] = dict({k: round(v * 1e3, 1) for k, v in tm.items() if k != "total"},
                               compute=round(tm["total"] * 1e3, 1), write=round((time.perf_counter() - t_w) * 1e3, 1),
                               total=round((time.perf_counter() - tic) * 1e3, 1))
    write_result(out, result)
    return result


def error_result(job, exc):
    """失败时的 result（ok = false，带本次作业的 id），同样写进 result.json / 返回给 serve 的调用方。"""
    jid = job.get("id") if isinstance(job, dict) else None
    return dict(ok=False, protocol=PROTOCOL, id=None if _nonfinite(jid) else jid, error=f"{type(exc).__name__}: {exc}")


WARMUP_JOB = dict(mode="sscan", probe=dict(n_el=4, y=0.0), part=dict(material="carbon_steel", T=10e-3, speckle="low"),
                  flaws=[dict(type="sdh", center=[0.0, 5e-3], radius=1e-3, y=[-1, 1])],
                  grid=dict(x=[-10e-3, 5e-3], z=[0.5e-3, 20e-3], step=0.5e-3), ascan_angle=60.0)


def serve(inp, outp, out_dir, warm=True):
    """常驻模式：从 inp（二进制流）按行读 JSON 作业，每个作业写一行 JSON 结果到 outp（二进制流，ASCII，以 \\n 结尾）。
    启动先在 out_dir 下建本进程独占的会话子目录（退出时删掉），回一行 {"ready": true, "out_dir": 会话目录, ...}；
    空行跳过；一行 {"cmd": "quit"} 或输入结束则退出。单个作业出错只回 ok = false（也写进 result.json），不退出。
    作业可带 "out_dir" 覆盖输出目录（由调用方负责独占与清理）；同一目录的 .bin 每次覆盖，调用方读完再发下一个。"""
    base = Path(out_dir).resolve()
    base.mkdir(parents=True, exist_ok=True)
    session = Path(tempfile.mkdtemp(prefix=f"session-{os.getpid()}-", dir=base))
    try:
        eng = Engine()
        tic = time.perf_counter()
        if warm:                                           # numba 核首次调用要编译 / 读缓存，放在 ready 之前
            for m in ("sscan", "tfm", "multiview_tfm"):
                eng.compute(dict(WARMUP_JOB, mode=m))

        def send(obj):
            outp.write(json.dumps(obj, ensure_ascii=True, allow_nan=False).encode("ascii") + b"\n")
            outp.flush()

        send(dict(ready=True, protocol=PROTOCOL, out_dir=str(session), warmup_ms=round((time.perf_counter() - tic) * 1e3, 1)))
        for raw in inp:
            job = None
            try:
                # utf-8-sig：.NET Framework 的 Process.StandardInput 在控制台代码页为 UTF-8 时会先写一个 BOM（C# 端避不开），行首的 BOM 忽略
                line = (raw.decode("utf-8-sig") if isinstance(raw, bytes) else raw.lstrip("﻿")).strip()
                if not line:
                    continue
                job = json.loads(line)                     # NaN / Infinity 照常解析，由 compute 的有限值检查拒收（结果里带得到 id）
                if not isinstance(job, dict):
                    raise ValueError("每行须是一个 JSON 对象")
                if job.get("cmd") == "quit":
                    break
                send(run(job, job.get("out_dir", session), eng))
            except Exception as exc:                        # 坏作业只回错误，服务不退出
                err = error_result(job, exc)
                try:                                       # 目录里不能留着上一帧的 ok = true
                    write_result(job["out_dir"] if isinstance(job, dict) and isinstance(job.get("out_dir"), str) else session,
                                 err)
                except Exception:
                    pass
                send(err)
    finally:
        shutil.rmtree(session, ignore_errors=True)
