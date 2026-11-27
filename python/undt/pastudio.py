"""PaStudio（TPAC\\newsw 的 PwFile）单帧导出 → FMCData。只读；格式以 newsw/src/Core/Imaging/Pw.cs 的 PwFile 为准。

  .mat：MATLAB 5（level 5、不压缩）。sensor_data (采样, 发射, 接收) int16（射频）/ uint16；标量 fs、seq、is_fmc、bytes_per_sample、
        format_version；字符串 bit_size（Bits8/Bits12/Bits16/Log8）、hardware、scan_kind；结构体 sim_params{metal, wedge, probe, ctfm|pwi, sim}。
        sim.t0 = A 扫起点 + 时间零点（PwFile 存时已加在一起）。
  .npy / .bin + 同名 .txt：C 序 (接收, 发射, 采样)、小端；.txt 每行 key=value（# 开头是注释），t0 = t0_s + time_zero_s。
发射维度：CTFM 第 a 次发射从 tx_first + a·step 号阵元起、连发 tx_count 个；单阵元全矩阵要求 tx_count = 1、step = 1。
起始阵元 e0 > 0（发射次数少于接收道）时只留接收道 e0 … e0 + 发射次数 − 1，矩阵是方的、收发同一组阵元（互易），meta["elements"] 记下这一段。
单帧文件不记硬件增益：gain_db 由调用方给，存进 meta["gain_db"]（expcal 按它把各次采集换到同一参考增益）。
shortcut: 不读 .tpacrec 录播（文件头里有 GainAnalog + GainDigital）；要读时按 newsw Recording.cs 的 v2 头加一个 _read_rec。
"""
import os

import numpy as np

from .data import FMCData
from .materials import Material
from .probe import WedgeArray

_NOT_FMC = {"raw": "单道 A 扫", "sector": "扇扫", "linear": "线扫", "tofd": "TOFD", "pwi": "平面波"}
_BITS = {"Bits8": 8, "Bits12": 12, "Bits16": 16}


def load_pastudio(path, gain_db=None):
    """PaStudio 导出的一帧 FMC → FMCData (N_tx, N_rx, n_t)，采样为浮点 ADC 计数（有符号）。

    .mat 带 sim_params 时同时给出 probe（WedgeArray，bw 是名义值 0.6：PaStudio 不存带宽，用 calibrate_system_spectrum 标定）、
    wedge（流体近似）、part（衰减为 0，待标定）和 meta["T"]（板厚）；.npy/.bin 的 .txt 头不全（没有阵元高度、密度），
    probe/wedge/part 为 None，头里的 SI 参数在 meta["header"]。
    uint16 按位数居中：x − 2^(B−1)。注意 PaStudio 自己把 uint16 当检波（整流）数据、不成像：居中只对偏移二进制的射频才有意义，meta["warnings"] 会提示。
    meta["full_scale"] = 2^(B−1)（满刻度幅值），meta["saturated_fraction"] = |x| ≥ 98 % 满刻度的采样比例。
    """
    ext = os.path.splitext(path)[1].lower()
    if ext == ".mat":
        raw, info = _read_mat(path)
    elif ext in (".npy", ".bin"):
        raw, info = _read_raw(path, ext)
    else:
        raise ValueError(f"只认 PaStudio 的 .mat、.npy、.bin：{path}")
    name, warns = os.path.basename(path), []
    kind = info.get("scan_kind") or ""
    if kind in _NOT_FMC or info.get("pwi"):
        raise ValueError(f"{name} 是{_NOT_FMC.get(kind, '平面波')}数据（scan_kind = {kind or 'pwi'}），不是单阵元发射的 FMC")
    if not info["is_fmc"]:
        raise ValueError(f"{name}：is_fmc = 0，每次发射只存了一条合成 A 扫，不是 FMC")
    if info.get("tx_offset") is not None and np.any(np.asarray(info["tx_offset"]) != 0):
        raise ValueError(f"{name}：各次发射时刻不同（tx_offset_s ≠ 0），FMCData 只有一个 t0，不支持")
    bit_size = info.get("bit_size", "Bits16")
    if bit_size not in _BITS:
        raise ValueError(f"{name}：bit_size = {bit_size}（对数压缩 / 未知），不是线性射频")
    bits = min(8 * int(info.get("bytes", 2)), _BITS[bit_size])
    # 同 PwFrame.FullScale：mini / max 的 FMC 数据是 14 位，头里却报 16 位
    if info.get("hardware") in ("OEMPAmini", "OEMPAmax") and bits > 14:
        bits = 14
    rf = raw.astype(float)
    if raw.dtype == np.uint16:
        rf -= 2.0 ** (bits - 1)
        warns.append("uint16 数据已按位数居中；PaStudio 的 uint16 帧是检波数据，若不是偏移二进制射频，结果没有意义")
    elif raw.dtype != np.int16:
        raise ValueError(f"{name}：采样类型 {raw.dtype}，PaStudio 只存 int16 / uint16")

    n_shot, n_rx = rf.shape[:2]
    ctfm = info.get("ctfm")
    if ctfm is None:
        if n_shot != n_rx:
            raise ValueError(f"{name}：没有 CTFM 发射参数，{n_shot} 次发射 × {n_rx} 接收推不出发射阵元")
        e0 = 0
        warns.append("没有 CTFM 发射参数，按第 a 次发射 = 第 a 号阵元的全矩阵读")
    else:
        if int(ctfm["tx_count"]) != 1 or int(ctfm["step"]) != 1:
            raise ValueError(f"{name}：每次发射 {int(ctfm['tx_count'])} 个阵元、步进 {int(ctfm['step'])}，不是单阵元全矩阵"
                             "（需要 tx_count = 1、step = 1）")
        first = np.atleast_1d(np.asarray(ctfm["tx_first"], float)).astype(int)
        if len(first) == 1 and n_shot > 1:                                   # .txt 只记第一次
            first = first[0] + np.arange(n_shot)
        e0 = int(first[0])
        if len(first) != n_shot or np.any(first != e0 + np.arange(n_shot)) or e0 < 0 or e0 + n_shot > n_rx:
            raise ValueError(f"{name}：发射起始阵元 {first.tolist()} 与 {n_shot} 次发射、{n_rx} 个接收道对不上")
    if n_shot < n_rx:
        rf = rf[:, e0:e0 + n_shot]
        warns.append(f"子孔径：只用阵元 {e0}–{e0 + n_shot - 1}（发射 {n_shot} 次，接收道裁到同一段）")

    probe, wedge, part = _objects(info, e0, n_shot, warns)
    fs_ = 2.0 ** (bits - 1)
    meta = dict(gain_db=None if gain_db is None else float(gain_db), source=name, scan_kind=kind,
                hardware=info.get("hardware"), bit_size=bit_size, bits=bits, signed=raw.dtype == np.int16,
                full_scale=fs_, saturated_fraction=float(np.mean(np.abs(rf) >= 0.98 * fs_)),
                elements=(e0, e0 + n_shot), T=info.get("T"), seq=info.get("seq"), header=info.get("header", {}),
                warnings=warns)
    return FMCData(rf, info["fs"], info["t0"], probe, wedge, part, meta)


def _num(v):
    try:
        return float(v)
    except (TypeError, ValueError):
        return v


def _read_mat(path):
    import scipy.io as sio
    names = [n for n, _, _ in sio.whosmat(path)]
    if "sensor_data" not in names:
        raise ValueError(f"{os.path.basename(path)}：没有 sensor_data，不是 PaStudio 导出的 .mat")
    v = sio.loadmat(path, simplify_cells=True, variable_names=[n for n in names if n != "sensor_data"])
    raw = sio.loadmat(path, variable_names=["sensor_data"])["sensor_data"]   # 不压维：单接收道也是 3 维
    if raw.ndim != 3:
        raise ValueError(f"{os.path.basename(path)}：sensor_data 是 {raw.ndim} 维，应为 (采样, 发射, 接收)")
    sp = v.get("sim_params") or {}
    fs = float(v["fs"])
    sim = sp.get("sim", {})
    if "dt" in sim and abs(float(sim["dt"]) * fs - 1) > 1e-9:
        raise ValueError(f"{os.path.basename(path)}：sim.dt = {sim['dt']} 与 fs = {fs} 不一致")
    info = dict(fs=fs, t0=float(sim.get("t0", 0.0)), is_fmc=bool(v.get("is_fmc", 1)), bit_size=v.get("bit_size", "Bits16"),
                hardware=v.get("hardware", "OEMPAmini"), bytes=v.get("bytes_per_sample", 2), scan_kind=v.get("scan_kind"),
                seq=v.get("seq"), pwi="pwi" in sp, ctfm=sp.get("ctfm"),
                header={k: _num(x) for k, x in v.items() if not k.startswith("__") and k != "sim_params"})
    if sp.get("probe"):
        p, w, m = sp["probe"], sp.get("wedge", {}), sp.get("metal", {})
        info.update(el_x=np.atleast_1d(p["el_x"]), el_z=np.atleast_1d(p["el_z"]), pitch=float(p["pitch"]),
                    width=float(p["element_width"]), angle=float(p["angle"]), f0=float(sim["center_freq"]),
                    with_wedge=bool(sp.get("ctfm", {}).get("with_wedge", 1)), wedge_c=w.get("c_L"), wedge_rho=w.get("density"),
                    metal=m, T=float(m["height"]) if "height" in m else None)
    return raw.transpose(1, 2, 0), info


def _read_raw(path, ext):
    hdr = os.path.splitext(path)[0] + ".txt"
    if not os.path.exists(hdr):
        raise ValueError(f"{os.path.basename(path)} 旁边没有同名 .txt 文本头")
    h = {}
    with open(hdr, encoding="utf-8-sig") as f:
        for line in f:
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                k, x = line.split("=", 1)
                h[k.strip()] = x.strip()
    shape = (int(h["rx"]), int(h["angles"]), int(h["samples"]))
    dtype = {"int16": "<i2", "uint16": "<u2"}.get(h.get("dtype"))
    if dtype is None:
        raise ValueError(f"{os.path.basename(hdr)}：dtype = {h.get('dtype')}，只认 int16 / uint16")
    raw = np.load(path) if ext == ".npy" else np.fromfile(path, dtype)
    if ext == ".bin":
        if raw.size != np.prod(shape):
            raise ValueError(f"{os.path.basename(path)}：{raw.size} 个采样，和头里的 {shape} 对不上")
        raw = raw.reshape(shape)
    if raw.shape != shape or raw.dtype != np.dtype(dtype):
        raise ValueError(f"{os.path.basename(path)}：数组 {raw.shape} {raw.dtype}，头里是 {shape} {dtype}")
    mode = h.get("mode", "")
    ctfm = (dict(tx_first=int(h["tx_first"]), tx_count=int(h["tx_count"]), step=int(h["tfm_step"]))
            if mode.startswith("ctfm") else None)
    info = dict(fs=float(h["fs_hz"]), t0=float(h["t0_s"]) + float(h.get("time_zero_s", 0.0)), is_fmc=h.get("fmc", "1") == "1",
                bit_size=h.get("bit_size", "Bits16"), hardware=h.get("hardware"), scan_kind=h.get("scan_kind"),
                seq=_num(h.get("seq")), pwi="alpha_wedge_deg" in h, ctfm=ctfm, header={k: _num(x) for k, x in h.items()},
                tx_offset=[float(x) for x in h["tx_offset_s"].split(",")] if "tx_offset_s" in h else None)
    return raw.transpose(1, 0, 2), info


def _objects(info, e0, n, warns):
    """sim_params → (WedgeArray, 楔块 Material, 工件 Material)；没有阵元坐标（.txt 头）时三个都是 None。
    PaStudio 阵元 i：x = FirstElementX + i·pitch·cosθ，z = −(FirstElementHeight + i·pitch·sinθ)，0 号在低端，与 WedgeArray 同序。"""
    if "el_x" not in info:
        return None, None, None
    x, z = info["el_x"][e0:e0 + n], info["el_z"][e0:e0 + n]
    wedge_deg = info["angle"] if info["with_wedge"] else 0.0
    probe = WedgeArray(n_el=n, pitch=info["pitch"], width=info["width"], f0=info["f0"], wedge_deg=wedge_deg,
                       height=-float(np.mean(z)), x_center=float(np.mean(x)))
    err = np.abs(probe.elements() - np.c_[x, z]).max()
    if err > 1e-6:
        warns.append(f"阵元坐标与等间距线阵差 {err * 1e3:.3f} mm，probe 只是近似")
    wedge = Material("wedge", float(info["wedge_rho"]), float(info["wedge_c"])) if info["with_wedge"] else None
    m = info["metal"]
    part = Material("metal", float(m["density"]), float(m["c_L"]), float(m["c_T"]), f_ref=info["f0"]) if m else None
    return probe, wedge, part
