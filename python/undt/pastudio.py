"""PaStudio（TPAC\\newsw 的 PwFile）单帧导出 → FMCData。只读；格式以 newsw/src/Core/Imaging/Pw.cs 的 PwFile 为准。

  .mat：MATLAB 5（level 5、不压缩）。sensor_data (采样, 发射, 接收) int16（射频）/ uint16；标量 fs、seq、is_fmc、bytes_per_sample、
        format_version；字符串 bit_size（Bits8/Bits12/Bits16/Log8）、hardware、scan_kind；结构体 sim_params{metal, wedge, probe, ctfm|pwi, sim}。
        sim.t0 = A 扫起点 + 时间零点（PwFile 存时已加在一起）。
  .npy / .bin + 同名 .txt：C 序 (接收, 发射, 采样)、小端；.txt 每行 key=value（# 开头是注释），t0 = t0_s + time_zero_s。
发射维度：CTFM 第 a 次发射从 tx_first + a·step 号阵元起、同时发 tx_count 个（延时 0）。单阵元全矩阵（tx_count = 1、step = 1）：
起始阵元 e0 > 0（发射次数少于接收道）时只留接收道 e0 … e0 + 发射次数 − 1，矩阵是方的、收发同一组阵元（互易），meta["elements"] 记下这一段，
meta["tx"] = None。分组发射（tx_count > 1 或 step > 1）：不裁接收道，数据 (发射次数, 接收道, 采样)，meta["tx"] = (tx_first, tx_count, step)
（阵元号相对接收道 0），只能当留出盲测用（undtcal.check_undtset）。
单帧文件不记硬件增益：gain_db 由调用方给，存进 meta["gain_db"]（expcal 按它把各次采集换到同一参考增益）。
  python -m undt.pastudio to-npy 文件… -o 目录 [--name 前缀]：转成 TpacGrab 的单帧 .npy + .txt（桌面端向导不解析 .mat，见 to_npy）。
shortcut: 不读 .tpacrec 录播（文件头里有 GainAnalog + GainDigital）；要读时按 newsw Recording.cs 的 v2 头加一个 _read_rec。
"""
import os

import numpy as np

from .data import FMCData
from .materials import Material
from .probe import WedgeArray

_NOT_FMC = {"raw": "单道 A 扫", "sector": "扇扫", "linear": "线扫", "tofd": "TOFD", "pwi": "平面波"}
_BITS = {"Bits8": 8, "Bits12": 12, "Bits16": 16}


def load_pastudio(path, gain_db=None, strict=True):
    """PaStudio 导出的一帧 FMC → FMCData (N_tx, N_rx, n_t)，采样是原始有符号 ADC 计数：int16 原样不转浮点（.npy / .bin 是只读内存映射，
    用到才读盘；64 阵元 × 4095 点一帧 int16 33 MB、float64 134 MB），算的时候逐帧 np.asarray(rf, float)。
    文件头（.txt 的键、.mat 的变量）明写 tcg_on_rf ≠ 0 或 averaging_count > 1 时拒收（TCG 改了原始幅值，硬件平均压低噪底、帧间不独立）；
    strict=False 只给 to_npy 用：照样读出来，标志原样转存，由导入方拒收。明写的 effective_bits 优先（1 到采样类型位数的整数，否则报错），
    满刻度 2^(bits−1)，同 grab/src/Core.cs 的 FullScale；没写时按 bit_size 和硬件推（mini / max 的 FMC 14 位）。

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
    h = info.get("header", {})
    if "effective_bits" in h:                          # 明写的优先：旧版不认，12 位的数据按 14 位满刻度判削波、转存时也写成 14
        e, top = h["effective_bits"], 8 * raw.dtype.itemsize
        if not (isinstance(e, float) and e.is_integer() and 1 <= e <= top):
            raise ValueError(f"{name}：文件头 effective_bits = {e!r}，要 1–{top} 的整数（不超过采样类型的位数）")
        bits = int(e)
    if strict and h.get("tcg_on_rf") not in (None, 0.0):
        raise ValueError(f"{name}：文件头 tcg_on_rf = {h['tcg_on_rf']!r}（TCG / TVG 作用在原始 RF 上），不能用于标定")
    if strict and h.get("averaging_count") not in (None, 1.0):
        raise ValueError(f"{name}：文件头 averaging_count = {h['averaging_count']!r}（硬件平均），不能用于标定：关掉平均重采，原地多采几帧")
    rf = raw
    if raw.dtype == np.uint16:
        rf = raw.astype(np.int32) - 2 ** (bits - 1)
        warns.append("uint16 数据已按位数居中；PaStudio 的 uint16 帧是检波数据，若不是偏移二进制射频，结果没有意义")
    elif raw.dtype != np.int16:
        raise ValueError(f"{name}：采样类型 {raw.dtype}，PaStudio 只存 int16 / uint16")

    n_shot, n_rx = rf.shape[:2]
    ctfm, tx = info.get("ctfm"), None
    if ctfm is None:
        if n_shot != n_rx:
            raise ValueError(f"{name}：没有 CTFM 发射参数，{n_shot} 次发射 × {n_rx} 接收推不出发射阵元")
        e0 = 0
        warns.append("没有 CTFM 发射参数，按第 a 次发射 = 第 a 号阵元的全矩阵读")
    else:
        count, step = int(ctfm["tx_count"]), int(ctfm["step"])
        first = np.atleast_1d(np.asarray(ctfm["tx_first"], float)).astype(int)
        if len(first) == 1 and n_shot > 1:                                   # .txt 只记第一次
            first = first[0] + step * np.arange(n_shot)
        e0 = int(first[0])
        if count == 1 and step == 1:
            if len(first) != n_shot or np.any(first != e0 + np.arange(n_shot)) or e0 < 0 or e0 + n_shot > n_rx:
                raise ValueError(f"{name}：发射起始阵元 {first.tolist()} 与 {n_shot} 次发射、{n_rx} 个接收道对不上")
        else:
            # CTFM 分组发射（engine/SPEC.md §13）：第 a 次从 e0 + a·step 号起同时发 count 个、每次收全部 n_rx 个，孔径出探头就停
            # （TPAC PwSetup.Shots）。不裁接收道：发射计划的阵元号相对这 n_rx 个接收道，计划放进 meta["tx"]
            ok = count >= 1 and step >= 1 and 0 <= e0 and e0 + count <= n_rx and (n_rx - e0 - count) // step + 1 == n_shot
            if not ok or len(first) != n_shot or np.any(first != e0 + step * np.arange(n_shot)):
                raise ValueError(f"{name}：CTFM 每次发 {count} 个、步进 {step}、起始阵元 {first.tolist()}，与 {n_shot} 次发射、{n_rx} 个接收道对不上"
                                 f"（要 (接收道 − 起始 − count) // 步进 + 1 = 发射次数）")
            tx, e0 = (e0, count, step), 0
    if n_shot < n_rx and tx is None:
        rf = rf[:, e0:e0 + n_shot]
        warns.append(f"子孔径：只用阵元 {e0}–{e0 + n_shot - 1}（发射 {n_shot} 次，接收道裁到同一段）")
    n_el = n_rx if tx is not None else n_shot

    probe, wedge, part = _objects(info, e0, n_el, warns)
    fs_ = 2.0 ** (bits - 1)
    meta = dict(gain_db=None if gain_db is None else float(gain_db), source=name, scan_kind=kind,
                hardware=info.get("hardware"), bit_size=bit_size, bits=bits, signed=raw.dtype == np.int16,
                full_scale=fs_, saturated_fraction=float(np.mean((rf >= 0.98 * fs_) | (rf <= -0.98 * fs_))),   # 不用 abs：int16 的 −32768 会溢出
                elements=(e0, e0 + n_el), tx=tx, T=info.get("T"), seq=info.get("seq"), simulated=info.get("simulated"),
                ctfm_with_wedge=(ctfm or {}).get("with_wedge"), header=info.get("header", {}), warnings=warns)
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
                seq=v.get("seq"), pwi="pwi" in sp, ctfm=sp.get("ctfm"), simulated=sp.get("simulated"),
                header={k: _num(x) for k, x in v.items() if not k.startswith("__") and k != "sim_params"})
    if sp.get("probe"):
        p, w, m = sp["probe"], sp.get("wedge", {}), sp.get("metal", {})
        info.update(el_x=np.atleast_1d(p["el_x"]), el_z=np.atleast_1d(p["el_z"]), pitch=float(p["pitch"]),
                    width=float(p["element_width"]), angle=float(p["angle"]), f0=float(sim["center_freq"]),
                    with_wedge=bool(sp.get("ctfm", {}).get("with_wedge", 1)), wedge_c=w.get("c_L"), wedge_rho=w.get("density"),
                    metal=m, T=float(m["height"]) if "height" in m else None)
    return raw.transpose(1, 2, 0), info


def _txt_header(path):
    """数据文件旁边同名 .txt 的 key=value（原样字符串）。"""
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
    return h


def _read_raw(path, ext):
    hdr = os.path.splitext(path)[0] + ".txt"
    h = _txt_header(path)
    shape = (int(h["rx"]), int(h["angles"]), int(h["samples"]))
    dtype = {"int16": "<i2", "uint16": "<u2"}.get(h.get("dtype"))
    if dtype is None:
        raise ValueError(f"{os.path.basename(hdr)}：dtype = {h.get('dtype')}，只认 int16 / uint16")
    raw = np.load(path, mmap_mode="r") if ext == ".npy" else np.memmap(path, dtype, mode="r")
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
                seq=_num(h.get("seq")), pwi="alpha_wedge_deg" in h, ctfm=ctfm, simulated=_num(h.get("simulated")),
                header={k: _num(x) for k, x in h.items()},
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


# ---------------------------------------------------------------- 转成 TpacGrab 单帧格式（桌面端向导不解析 .mat，调这个）

def _fmt(v):
    if isinstance(v, (float, np.floating)):
        return str(int(v)) if float(v).is_integer() else repr(float(v))
    return "" if v is None else str(v)


def to_npy(files, out_dir, name=None):
    """PaStudio .mat / .npy / .bin 单帧 FMC → TpacGrab 的单帧格式，返回各 .npy 的绝对路径：<out_dir>/<name>_NNN.npy（int16 '<i2'、
    C 序 (接收, 发射, 采样)、NumPy 1.0 头）+ 同名 .txt，键同 grab/src/Core.cs 的 GrabFile.Save（另加 effective_bits、source_file、source_sha256）。
    读法同 load_pastudio：单阵元的子孔径裁成方阵，文件里阵元从 0 编号（tx_first = 0），探头上的起始阵元记在 element_offset；
    CTFM 分组发射不裁，tx_first / tx_count / tfm_step 原样照抄（rx = 接收道数，angles = 发射次数）。
    规矩：mode 不改写（.txt 里的原样；.mat 没有 mode，按 scan_kind / ctfm.with_wedge 定 ctfm_wedge / ctfm）；模拟、数字增益、tcg_on_rf、
    averaging_count 源文件明写了才原样照抄，没写就不写、不编（PaStudio .mat 不记 TCG 和平均）——导入方按未知处理，不默认 0 dB / 关；
    TCG 开着、硬件平均的帧照样转，标志抄过去由导入方拒收；effective_bits 写源文件明写的值，没写按 bit_size / 硬件推（同 load_pastudio）；
    uint16（PaStudio 当检波数据存，偏移没核实）不转。"""
    import hashlib
    from pathlib import Path
    out = Path(out_dir)
    out.mkdir(parents=True, exist_ok=True)
    name = name or Path(files[0]).stem
    paths = []
    for i, src in enumerate(files):
        src = Path(src)
        d = load_pastudio(str(src), strict=False)
        if not d.meta["signed"]:
            raise ValueError(f"{src.name}：uint16（PaStudio 当检波数据存，偏移二进制没核实），不转成射频")
        mat = src.suffix.lower() == ".mat"
        h = {k: _fmt(v) for k, v in d.meta["header"].items()} if mat else _txt_header(str(src))
        kind = d.meta["scan_kind"]
        mode = h.get("mode") or ("ctfm_wedge" if kind == "wedge_ctfm" or (kind != "contact_ctfm" and d.meta["ctfm_with_wedge"])
                                 else "ctfm")
        n_tx, n_rx, ns = d.rf.shape
        npy = out / f"{name}_{i:03d}.npy"
        if npy.resolve() == src.resolve():
            raise ValueError(f"{npy} 就是源文件：换个输出目录或 --name")
        with open(npy, "wb") as f:
            np.lib.format.write_array(f, np.ascontiguousarray(np.transpose(d.rf, (1, 0, 2)), "<i2"), version=(1, 0))
        pitch = h.get("pitch_m") or (repr(d.probe.pitch) if d.probe is not None else "0")
        first, count, step = d.meta["tx"] or (0, 1, 1)                  # CTFM 分组发射原样照抄；单阵元的子孔径已裁成从 0 起
        kv = [("data", npy.name), ("dtype", "int16"), ("rx", n_rx), ("angles", n_tx), ("samples", ns), ("fs_hz", repr(float(d.fs))),
              ("t0_s", repr(float(d.t0))), ("dt_s", repr(1 / float(d.fs))), ("bit_size", d.meta["bit_size"]), ("fmc", 1),
              ("seq", h.get("seq") or "0"), ("hardware", d.meta["hardware"] or ""), ("serial", h.get("serial", "")),
              ("simulated", _fmt(d.meta["simulated"]) or "0"), ("pitch_m", pitch), ("tx_first", first), ("tx_count", count), ("time_zero_s", 0),
              ("mode", mode), ("tfm_step", step)]
        # 旧版丢了 TCG、平均（tcg_on_rf=1、averaging_count=8 的帧转出来像是干净数据），有效位一律写推出来的 14
        kv += [(k, h[k]) for k in ("gain_analog_db", "gain_digital_db", "tcg_on_rf", "averaging_count") if k in h]
        kv += [("element_offset", int(float(h.get("element_offset", 0))) + d.meta["elements"][0]), ("effective_bits", d.meta["bits"]),
               ("source_file", src.name), ("source_sha256", hashlib.sha256(src.read_bytes()).hexdigest())]
        lines = [f"# FMC 数据，undt.pastudio to-npy 从 {src.name} 转（格式同 TpacGrab / PaStudio PwFile）。数组按 C 顺序 [接收阵元][发射][采样]，小端"]
        npy.with_suffix(".txt").write_bytes(("\r\n".join(lines + [f"{k}={v}" for k, v in kv]) + "\r\n").encode("utf-8"))
        paths.append(str(npy.resolve()))
    return paths


def main(argv=None):
    import argparse
    import json
    ap = argparse.ArgumentParser(prog="python -m undt.pastudio", description="PaStudio 单帧 FMC 文件工具")
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("to-npy", help="PaStudio .mat / .npy / .bin → TpacGrab 单帧 .npy + .txt；输出一行 JSON {\"files\": [...]}")
    p.add_argument("files", nargs="+")
    p.add_argument("-o", "--out", required=True)
    p.add_argument("--name", help="输出文件名前缀（默认第一个源文件的文件名）")
    a = ap.parse_args(argv)
    print(json.dumps(dict(files=to_npy(a.files, a.out, a.name)), ensure_ascii=True))   # 中文路径转义成 \uXXXX：不管控制台编码，调用方都解得对
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
