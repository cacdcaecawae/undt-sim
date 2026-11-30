"""实验标定（undt.expcal、undt.pastudio、undt.undtcal）的闭环自检：合成“污染实测” → 写成 PaStudio 文件 + .undtset.json →
fit（冻结快照）→ validate（留出盲测）→ publish（.undtcal.json）→ 和真值、Schema、语义规则比。

生成数据和拟合用同一个正演模型，所以这里验证的是算法、推导和代码通路（增益换算、扣除项、统计量），不说明模型与真机相符
（v3 第 8.1 节：软件回归自检；真机留出盲测见第 8.2 节）。
污染：未知增益（+18 / −6 / 0 / +6 dB）、幅度 ±30 % 起伏 + 相位失真的未知系统函数、ADC 零漂、坏道、强混响、int16 量化。
"""
import copy
import hashlib
import json
import struct
import tracemalloc
from dataclasses import asdict, fields, replace
from pathlib import Path

import numpy as np
import pytest

from undt import pastudio, undtcal
from undt.calib import (FlawShot, calibrate_system_spectrum, fit_attenuation_backwall, fit_attenuation_flaws,
                        fit_electronic_noise, fit_grain_noise, r_loaded, sscan_noise_power, tfm_noise_power)
from undt.data import FMCData, load_pastudio
from undt.expcal import (_attenuated, _calibrate_ref, _clipped, _complex_tfm, _flaw_paths, _gate_slice, _gated, _grid, _mean_frame, _rf, _span,
                         background_status, backwall_fmc, estimate_random_noise, estimate_rf_noise, fit_attenuation_joint,
                         spectrum_diagnostics)
from undt.forward import simulate_fmc
from undt.imaging import _fc, _hilbert_spec, analytic, exit_point, sscan, sscan_geometry, tfm, tof
from undt.materials import REXOLITE, Material, speckle_grains
from undt.physics import r_free
from undt.probe import CalibratedProbe, WedgeArray
from undt.scatter import SDH, Crack

FS = 25e6
F_CAL = np.linspace(0, FS / 2, 501)


def distorted(probe, ripple=0.3):
    """未知系统函数：名义高斯谱 × (1 + ripple·cos) 幅度起伏 × 相位失真。"""
    s = probe.spectrum(F_CAL) * (1 + ripple * np.cos(2 * np.pi * F_CAL * 0.35e-6)) * np.exp(0.8j * np.sin(2 * np.pi * F_CAL * 0.2e-6))
    return CalibratedProbe(**{k.name: getattr(probe, k.name) for k in fields(WedgeArray)}, f_cal=F_CAL, s_cal=s)


# ---------------------------------------------------------------- PaStudio 文件（照 newsw PwFile 写）

def _pad(b):
    return b + bytes(-len(b) % 8)


def _el(name, cls, dims, data, extra=b""):
    """PwFile.Element：一个 miMATRIX 元素（level 5、小端、不压缩）。"""
    nm = name.encode()
    body = (struct.pack("<4i", 6, 8, cls, 0) + _pad(struct.pack(f"<2i{len(dims)}i", 5, 4 * len(dims), *dims))
            + _pad(struct.pack("<2i", 1, len(nm)) + nm) + extra + data)
    return struct.pack("<iI", 14, len(body)) + body


def _mat_num(name, v, *dims):
    v = np.atleast_1d(np.asarray(v, float))
    return _el(name, 6, dims or (1, v.size), struct.pack("<2i", 9, 8 * v.size) + v.astype("<f8").tobytes())


def _mat_text(name, s):
    u = s.encode("utf-8")                                   # PwFile 用 miUTF8 存字符串
    return _el(name, 4, (1, len(s)), _pad(struct.pack("<2i", 16, len(u)) + u))


def _mat_struct(name, **f):
    names = b"".join(k.encode().ljust(32, b"\0") for k in f)
    extra = struct.pack("<2i", 5 | (4 << 16), 32) + _pad(struct.pack("<2i", 1, len(names)) + names)
    return _el(name, 2, (1, 1), b"", extra + b"".join(v for v in f.values()))


def write_pastudio_mat(path, counts, fs, t0, probe, wedge, part, T, scan_kind="wedge_ctfm", is_fmc=1, tx_first=0,
                       tx_count=1, step=1, hardware="OEMPAmax", bit_size="Bits16"):
    """counts (发射, 接收, 采样) int16 / uint16 → PaStudio .mat（PwFile.Mat 的字节布局）。阵元按 probe（0 号在低端）。"""
    shots, rx, ns = counts.shape
    el = probe.elements() if rx == probe.n_el else None
    cls, mi = (10, 3) if counts.dtype == np.int16 else (11, 4)
    data = np.ascontiguousarray(counts.transpose(1, 0, 2))  # PwFrame.Data：[接收][发射][采样] = MATLAB (采样, 发射, 接收)
    sd = _el("sensor_data", cls, (ns, shots, rx), _pad(struct.pack("<iI", mi, data.nbytes) + data.tobytes()))
    sp = _mat_struct(
        "sim_params",
        metal=_mat_struct("", c_L=_mat_num("", part.cl), c_T=_mat_num("", part.ct), height=_mat_num("", T),
                          length=_mat_num("", 0.3), density=_mat_num("", part.rho)),
        wedge=_mat_struct("", c_L=_mat_num("", wedge.cl), density=_mat_num("", wedge.rho)),
        probe=_mat_struct("", pitch=_mat_num("", probe.pitch), n_elements=_mat_num("", rx), angle=_mat_num("", probe.wedge_deg),
                          element_width=_mat_num("", probe.width), el_x=_mat_num("", el[:, 0]), el_z=_mat_num("", el[:, 1]),
                          tx_first=_mat_num("", tx_first), tx_count=_mat_num("", tx_count)),
        ctfm=_mat_struct("", tx_first=_mat_num("", tx_first + step * np.arange(shots)), tx_count=_mat_num("", tx_count),
                         step=_mat_num("", step), n_tx=_mat_num("", shots), with_wedge=_mat_num("", 1),
                         delay_table=_mat_num("", np.zeros(shots * rx), shots, rx)),
        sim=_mat_struct("", dt=_mat_num("", 1 / fs), t0=_mat_num("", t0), t_rx=_mat_num("", 0), center_freq=_mat_num("", probe.f0)),
        simulated=_mat_num("", 1))
    head = ("MATLAB 5.0 MAT-file, Platform: PCWIN64, Created on: Fri Nov 27 08:00:00 2026 by PaStudio").ljust(116).encode()
    with open(path, "wb") as f:
        f.write(head + bytes(8) + struct.pack("<h", 0x0100) + b"IM" + sd + _mat_num("fs", fs) + _mat_num("seq", 7)
                + _mat_num("is_fmc", is_fmc) + _mat_num("bytes_per_sample", 2) + _mat_text("bit_size", bit_size)
                + _mat_text("hardware", hardware) + _mat_num("format_version", 1) + _mat_text("scan_kind", scan_kind) + sp)


def write_pastudio_npy(path, counts, fs, t0, time_zero=0.0, probe=None, mode="ctfm", binary=False, tx=(0, 1, 1)):
    """counts (发射, 接收, 采样) int16 → PaStudio .npy（或 .bin，[接收][发射][采样]）+ 同名 .txt 文本头（PwFile.Header 的字段）；tx = CTFM 发射计划。"""
    shots, rx, ns = counts.shape
    data = np.ascontiguousarray(counts.transpose(1, 0, 2))
    data.tofile(path) if binary else np.save(path, data)
    lines = ["# 平面波数据，PaStudio 写。数组按 C 顺序 [接收阵元][角度][采样]，小端", "format_version=1",
             f"scan_kind={'wedge_ctfm' if mode == 'ctfm_wedge' else 'contact_ctfm'}", f"data={path.name}", "dtype=int16",
             f"rx={rx}", f"angles={shots}", f"samples={ns}", f"fs_hz={fs!r}", f"t0_s={t0!r}", f"dt_s={1 / fs!r}", "bit_size=Bits16",
             "fmc=1", "seq=3", "time=2026-11-27T08:00:00", "hardware=OEMPAmax", "serial=X", "simulated=1",
             f"wedge_angle_deg={probe.wedge_deg if probe else 0.0!r}", "wedge_c=2330.0", f"pitch_m={probe.pitch if probe else 1e-3!r}",
             f"tx_first={tx[0]}", f"tx_count={tx[1]}", f"time_zero_s={time_zero!r}", f"mode={mode}", f"tfm_step={tx[2]}", "c_l=5920.0"]
    path.with_suffix(".txt").write_text("\r\n".join(lines) + "\r\n", encoding="utf-8")


def test_pastudio_mat_npy_bin_roundtrip_and_rejects_non_fmc(tmp_path):
    rng = np.random.default_rng(0)
    probe = WedgeArray(n_el=8, pitch=0.6e-3, width=0.5e-3, f0=5e6, wedge_deg=36.0, height=12e-3, x_center=-20e-3)
    part = Material("metal", 7800.0, 5900.0, 3230.0)
    sig = rng.integers(-30000, 30000, (8, 8, 96)).astype(np.int16)
    write_pastudio_mat(tmp_path / "a.mat", sig, FS, 4.2e-6, probe, REXOLITE, part, 0.04)
    d = load_pastudio(str(tmp_path / "a.mat"), gain_db=32.5)
    assert d.rf.shape == (8, 8, 96) and np.array_equal(d.rf, sig.astype(float))          # 有符号原样、发射 × 接收 × 采样
    assert (d.fs, d.t0, d.meta["gain_db"], d.meta["T"], d.meta["scan_kind"]) == (FS, 4.2e-6, 32.5, 0.04, "wedge_ctfm")
    assert d.meta["bits"] == 14 and d.meta["full_scale"] == 2 ** 13                       # OEMPAmax 的 FMC 是 14 位
    assert np.allclose(d.probe.elements(), probe.elements(), atol=1e-12) and d.probe.f0 == 5e6 and d.probe.width == 0.5e-3
    assert (d.wedge.cl, d.wedge.rho, d.part.cl, d.part.ct, d.part.rho) == (REXOLITE.cl, REXOLITE.rho, 5900.0, 3230.0, 7800.0)
    # uint16（偏移二进制）按 bit_size 居中；12 位
    u = (sig.astype(int) // 16 + 2048).astype(np.uint16)
    write_pastudio_mat(tmp_path / "u.mat", u, FS, 0.0, probe, REXOLITE, part, 0.04, hardware="OEMPA", bit_size="Bits12")
    du = load_pastudio(str(tmp_path / "u.mat"))
    assert np.array_equal(du.rf, sig.astype(int) // 16) and du.meta["warnings"]
    # 子孔径：从 2 号阵元起发 6 次 → 接收裁到同一段，方阵
    write_pastudio_mat(tmp_path / "s.mat", sig[:6], FS, 0.0, probe, REXOLITE, part, 0.04, tx_first=2)
    ds = load_pastudio(str(tmp_path / "s.mat"))
    assert np.array_equal(ds.rf, sig[:6, 2:8]) and ds.meta["elements"] == (2, 8) and ds.probe.n_el == 6
    assert np.allclose(ds.probe.elements(), probe.elements()[2:], atol=1e-12)
    # .npy / .bin + .txt：t0 = t0_s + time_zero_s
    for name, binary in (("b.npy", False), ("c.bin", True)):
        write_pastudio_npy(tmp_path / name, sig, FS, 3e-6, -0.5e-6, probe, "ctfm_wedge", binary)
        e = load_pastudio(str(tmp_path / name), gain_db=-6)
        assert np.array_equal(e.rf, sig.astype(float)) and (e.fs, e.t0, e.meta["gain_db"]) == (FS, 2.5e-6, -6.0)
        assert e.probe is None and e.meta["header"]["pitch_m"] == 0.6e-3 and e.meta["header"]["wedge_angle_deg"] == 36.0
    # 不是 FMC 的、CTFM 发射次数对不上的都报错（8 个接收道、每次发 2 个、步进 1 只能发 7 次）
    for kw in (dict(is_fmc=0), dict(scan_kind="pwi"), dict(tx_count=2)):
        write_pastudio_mat(tmp_path / "x.mat", sig, FS, 0.0, probe, REXOLITE, part, 0.04, **kw)
        with pytest.raises(ValueError):
            load_pastudio(str(tmp_path / "x.mat"))
    # CTFM 分组发射（engine/SPEC.md §13）：不裁接收道，计划放进 meta["tx"]（阵元号相对接收道 0），探头是全部接收阵元
    write_pastudio_mat(tmp_path / "g.mat", sig[:7], FS, 0.0, probe, REXOLITE, part, 0.04, tx_count=2)
    dg = load_pastudio(str(tmp_path / "g.mat"))
    assert np.array_equal(dg.rf, sig[:7]) and dg.meta["tx"] == (0, 2, 1) and dg.meta["elements"] == (0, 8) and dg.probe.n_el == 8
    assert ds.meta["tx"] is None and d.meta["tx"] is None
    # TpacGrab 的 CTFM .npy：磁盘上 [接收 16][发射 7][采样]（同单阵元的 PaStudio 排布），头里 angles = 发射次数、tx_first / tx_count / tfm_step
    g16 = np.random.default_rng(5).integers(-3000, 3000, (7, 16, 40)).astype(np.int16)
    write_pastudio_npy(tmp_path / "g.npy", g16, FS, 3e-6, tx=(0, 4, 2))
    assert np.load(tmp_path / "g.npy").shape == (16, 7, 40)
    dn = load_pastudio(str(tmp_path / "g.npy"))
    assert np.array_equal(dn.rf, g16) and dn.meta["tx"] == (0, 4, 2) and dn.meta["elements"] == (0, 16)
    for bad in ((1, 4, 2), (0, 4, 3), (0, 6, 2)):                  # 起始、步进、count 推不出 7 次发射（6、5、6 次）
        write_pastudio_npy(tmp_path / f"b{bad[0]}{bad[1]}{bad[2]}.npy", g16, FS, 3e-6, tx=bad)
        with pytest.raises(ValueError, match="CTFM"):
            load_pastudio(str(tmp_path / f"b{bad[0]}{bad[1]}{bad[2]}.npy"))


GRAB_KEYS = {"data", "dtype", "rx", "angles", "samples", "fs_hz", "t0_s", "dt_s", "bit_size", "fmc", "seq", "hardware", "serial",
             "simulated", "pitch_m", "tx_first", "tx_count", "time_zero_s", "mode", "tfm_step", "element_offset"}   # GrabFile.Save


def test_pastudio_to_npy_writes_the_tpacgrab_frame_and_keeps_mode_gain_and_element_segment(tmp_path, capsys):
    probe = WedgeArray(n_el=8, pitch=0.6e-3, width=0.5e-3, f0=5e6, wedge_deg=36.0, height=12e-3, x_center=-20e-3)
    sig = np.random.default_rng(2).integers(-8000, 8000, (8, 8, 64)).astype(np.int16)
    a, b, out = tmp_path / "a.mat", tmp_path / "b.npy", tmp_path / "out"
    write_pastudio_mat(a, sig[:6], FS, 4.2e-6, probe, REXOLITE, Material("m", 7800.0, 5900.0, 3230.0), 0.04, tx_first=2)  # 阵元 2–7
    write_pastudio_npy(b, sig, FS, 3e-6, -0.5e-6, probe, "ctfm_wedge")
    with open(b.with_suffix(".txt"), "a", encoding="utf-8") as f:                 # TpacGrab 写的头：带增益和探头上的起始阵元
        f.write("gain_analog_db=12.5\r\ngain_digital_db=3\r\nelement_offset=16\r\n")
    assert pastudio.main(["to-npy", str(a), str(b), "-o", str(out), "--name", "frame"]) == 0
    files = json.loads(capsys.readouterr().out)["files"]
    assert [Path(f).name for f in files] == ["frame_000.npy", "frame_001.npy"] and all(Path(f).is_absolute() for f in files)
    for f, src in zip(files, (a, b)):
        x, y = load_pastudio(f), load_pastudio(str(src))
        assert x.rf.dtype == np.int16 and np.array_equal(x.rf, y.rf) and (x.fs, x.t0) == (y.fs, y.t0)
        raw = Path(f).read_bytes()
        assert raw[6:8] == b"\x01\x00" and (10 + struct.unpack("<H", raw[8:10])[0]) % 64 == 0 and b"'<i2'" in raw[:64]
    hdr = [dict(ln.split("=", 1) for ln in Path(f).with_suffix(".txt").read_bytes().decode("utf-8").split("\r\n")    # CRLF，同 GrabFile
                if "=" in ln and not ln.startswith("#")) for f in files]
    for h in hdr:      # TpacGrab import 的要求：int16 方阵、mode = ctfm*、单阵元发射
        assert GRAB_KEYS <= set(h) and (h["dtype"], h["rx"], h["tx_first"], h["tx_count"], h["tfm_step"], h["fmc"]) == ("int16", h["angles"], "0", "1", "1", "1")
    # .mat：不记增益就不写（导入时要操作员给），子孔径从 2 号阵元起、裁成 6 × 6；mini / max 的 FMC 有效位 14
    assert "gain_analog_db" not in hdr[0] and (hdr[0]["mode"], hdr[0]["element_offset"], hdr[0]["rx"], hdr[0]["effective_bits"]) == ("ctfm_wedge", "2", "6", "14")
    assert (hdr[1]["mode"], hdr[1]["gain_analog_db"], hdr[1]["gain_digital_db"], hdr[1]["element_offset"]) == ("ctfm_wedge", "12.5", "3", "16")
    assert hdr[0]["source_file"] == "a.mat" and hdr[0]["source_sha256"] == hashlib.sha256(a.read_bytes()).hexdigest()
    # 清单里的起始阵元要和文件对上：文件是探头上 2–7 号阵元，setup.first_element = 0 就是另一段阵元
    p = Path(files[0])
    rec = dict(record_id="r", path=p.name, format="pastudio_npy", sha256=hashlib.sha256(p.read_bytes()).hexdigest(), tcg_on_rf=False,
               gain_analog_db=dict(value_db=20.0, source="operator_log"), gain_digital_db=dict(value_db=0.0, source="operator_log"),
               fs_hz=FS, t_first_sample_s=4.2e-6, encoding=dict(dtype="int16", effective_bits=14), frames=[0, 0], averaging=dict(count=1, mode="none"),
               tx_rx_map=dict(kind="ctfm_single_element", tx_first=0))
    assert undtcal._load_record(rec, out, {}, first_element=2).meta["elements"] == (0, 6)
    with pytest.raises(ValueError, match="起始阵元"):
        undtcal._load_record(rec, out, {}, first_element=0)
    # CTFM 分组发射：tx_first / tx_count / tfm_step 原样照抄，不裁接收道（rx = 16、angles = 7）；清单的 tx_rx_map 要和文件头一致
    g = tmp_path / "g.npy"
    write_pastudio_npy(g, np.random.default_rng(3).integers(-3000, 3000, (7, 16, 64)).astype(np.int16), FS, 3e-6, tx=(0, 4, 2))
    f = pastudio.to_npy([str(g)], out, "ctfm")[0]
    h = dict(ln.split("=", 1) for ln in Path(f).with_suffix(".txt").read_text(encoding="utf-8").splitlines() if "=" in ln and not ln.startswith("#"))
    assert (h["rx"], h["angles"], h["tx_first"], h["tx_count"], h["tfm_step"], h["mode"]) == ("16", "7", "0", "4", "2", "ctfm")
    x, y = load_pastudio(f), load_pastudio(str(g))
    assert np.array_equal(x.rf, y.rf) and x.meta["tx"] == y.meta["tx"] == (0, 4, 2)
    rg = dict(rec, record_id="g", path=Path(f).name, sha256=hashlib.sha256(Path(f).read_bytes()).hexdigest(), t_first_sample_s=3e-6,
              tx_rx_map=dict(kind="ctfm_group", tx_first=0, tx_count=4, step=2))
    assert undtcal._load_record(rg, out, {}).meta["tx"] == (0, 4, 2)
    for m in (dict(kind="ctfm_single_element", tx_first=0), dict(kind="ctfm_group", tx_first=0, tx_count=4, step=3)):
        with pytest.raises(ValueError, match="发射方式"):
            undtcal._load_record(dict(rg, tx_rx_map=m), out, {})
    assert not {"tcg_on_rf", "averaging_count"} & set(hdr[0])                   # .mat 不记 TCG、平均：不写，不编


def test_to_npy_copies_tcg_averaging_and_effective_bits_and_loaders_reject_them(tmp_path):
    # 旧版 to-npy 把 tcg_on_rf=1、averaging_count=8 丢掉、effective_bits=12 写成 14：转出来像干净的 14 位数据
    sig = np.random.default_rng(4).integers(-2000, 2000, (4, 4, 64)).astype(np.int16)
    n = iter(range(100))

    def head(extra):                                    # 同一份数据、换文件头里的这几个键；每次新文件（读过的 .npy 是内存映射，Windows 上不能覆盖）
        p = tmp_path / f"src{next(n)}.npy"
        write_pastudio_npy(p, sig, FS, 3e-6)
        with open(p.with_suffix(".txt"), "a", encoding="utf-8") as f:
            f.write("".join(f"{k}={v}\r\n" for k, v in extra.items()))
        return str(p)

    src = head(dict(tcg_on_rf=1, averaging_count=8, effective_bits=12))
    out = pastudio.to_npy([src], tmp_path / "out")[0]
    h = dict(ln.split("=", 1) for ln in Path(out).with_suffix(".txt").read_text(encoding="utf-8").splitlines() if "=" in ln and not ln.startswith("#"))
    assert (h["tcg_on_rf"], h["averaging_count"], h["effective_bits"]) == ("1", "8", "12")
    for p in (src, out):                                # 自己的读法照样拒收 TCG
        with pytest.raises(ValueError, match="tcg_on_rf"):
            load_pastudio(str(p))
    with pytest.raises(ValueError, match="averaging_count"):
        load_pastudio(head(dict(tcg_on_rf=0, averaging_count=8)))
    d = load_pastudio(head(dict(tcg_on_rf=0, averaging_count=1, effective_bits=12)))  # 明写的有效位：满刻度 2^11
    assert (d.meta["bits"], d.meta["full_scale"]) == (12, 2048.0)
    for e in ("0", "17", "12.5", "x"):                  # 1 到采样类型位数的整数，否则报错不猜
        with pytest.raises(ValueError, match="effective_bits"):
            load_pastudio(head(dict(effective_bits=e)))
    # 清单里写了硬件平均的记录同样拒收（文件头里没写的时候靠它）
    rec = dict(record_id="r", path="src0.npy", format="pastudio_npy", sha256="0" * 64, tcg_on_rf=False, averaging=dict(count=8, mode="block"),
               gain_analog_db=dict(value_db=0.0, source="operator_log"), gain_digital_db=dict(value_db=0.0, source="operator_log"))
    with pytest.raises(ValueError, match="硬件平均"):
        undtcal._load_record(rec, tmp_path, {"r": True})


def test_gate_is_a_closed_interval_and_clipping_just_outside_is_not_in_gate():
    # 窗起点 0.15 µs、25 MHz：门 [1.2, 2.8] µs 的两端落在第 26.25、66.25 个采样上，门内是第 27–66 个样点；26、67 号（1.19、2.83 µs）削波
    fs, t0, gate = 25e6, 0.15e-6, (1.2e-6, 2.8e-6)
    rf = np.zeros((2, 2, 100), np.int16)
    rf[..., 26], rf[..., 67] = 8191, -32768
    rf[..., 27] = rf[..., 66] = 100
    d = FMCData(rf, fs, t0, meta=dict(full_scale=8192.0))
    warns = []
    _clipped(d, *gate, warns, "门")                     # 旧写法按 round 取下标，会把 1.19 µs 的削波算进门里
    assert not warns and _gate_slice(100, fs, t0, gate) == slice(27, 67)
    g = _gated(rf, fs, t0, gate)
    assert not g[..., 26].any() and not g[..., 67].any() and (g[..., 27] == 100).all() and (g[..., 66] == 100).all()
    dg = replace(d, meta=dict(d.meta, gate=gate))       # 门挂在帧上：转浮点时门外置 0，削波检查也只看门里
    assert np.array_equal(_rf(dg), g)
    _clipped(dg, 0.0, 4e-6, warns, "门")
    assert not warns
    _clipped(d, 2.8e-6, 4e-6, warns, "门")              # 门里只有 −32768：照样认出来（int16 的 abs(−32768) 会溢出成负数）
    assert len(warns) == 1
    # 门端正好落在样点上：t0 = 0.12 µs 时 t0 + k/fs 换回下标常差 1 ulp，单样点门 [t_k, t_k] 对每个 k 都要正好留下第 k 个
    t = 0.12e-6 + np.arange(400) / fs
    assert all(_gate_slice(400, fs, 0.12e-6, (t[k], t[k])) == slice(k, k + 1) for k in range(400))


def test_noise_floor_uses_only_samples_inside_the_gate():
    rng = np.random.default_rng(5)
    gate, sig = (1e-6 + 100 / FS, 1e-6 + 299 / FS), 2.0
    clean = [np.round(sig * rng.standard_normal((4, 4, 400))) for _ in range(3)]
    dirty = [x.copy() for x in clean]
    for x in dirty:                                     # 门外各帧不同的 ±100 计数垃圾（激励串扰、别的回波）
        x[..., :100] += rng.integers(-100, 101, x[..., :100].shape)
        x[..., 300:] += rng.integers(-100, 101, x[..., 300:].shape)
    frames = lambda xs: [FMCData(x.astype(np.int16), FS, 1e-6, meta=dict(gain_db=20.0, full_scale=8192.0)) for x in xs]   # noqa: E731
    o = [dict(observation_id="o-noise", group_id="g", gate_s=list(gate))]
    got = undtcal._noise_table(o, lambda _: frames(dirty), True, [])
    assert got == undtcal._noise_table(o, lambda _: frames(clean), True, [])     # 门外的垃圾一点都不进噪底
    assert got[0]["n_samples"] == 16 * 200 and abs(got[0]["rms"] / sig - 1) < 0.05
    assert estimate_rf_noise(frames(dirty))["rms"] > 10 * sig                        # 整条记录都算就被垃圾抬高


def test_frames_stay_int16_memmaps_and_stream_to_the_batch_result(tmp_path):
    # 8 帧 (8, 8, 2000) int16：整组叠成 float64 是 8 MB，一帧 1 MB。流式的均值、帧间方差与整组叠起来算的一致，峰值内存只有几帧
    # （旧写法整组叠两次，16 帧实测峰值 49 MB）
    rng = np.random.default_rng(3)
    echo = 3000 * np.sin(np.arange(2000) * 0.3) * np.hanning(2000)
    fr = []
    for i in range(8):
        write_pastudio_npy(tmp_path / f"f{i}.npy", np.round(echo + 4 * rng.standard_normal((8, 8, 2000))).astype(np.int16), FS, 1e-6)
        fr.append(load_pastudio(str(tmp_path / f"f{i}.npy"), gain_db=6.0))
    assert isinstance(fr[0].rf, np.memmap) and fr[0].rf.dtype == np.int16       # 原始帧不转浮点、不读进内存
    gate = (1e-6 + 500 / FS, 1e-6 + 1499 / FS)
    x = np.stack([np.asarray(f.rf, float) for f in fr])                          # 旧的整组算法，作对照
    s = slice(500, 1500)
    ok = np.all(np.abs(x[..., s]) < 0.98 * 8192, 0)
    rms = np.sqrt((((x[..., s] - x[..., s].mean(0)) ** 2).sum(0) / (len(fr) - 1))[ok].mean())
    tracemalloc.start()
    e = estimate_rf_noise(fr, gate)
    m = _mean_frame(fr, [])
    mg = _mean_frame([replace(f, meta=dict(f.meta, gate=gate)) for f in fr], [])
    peak = tracemalloc.get_traced_memory()[1]
    tracemalloc.stop()
    assert e["rms"] == pytest.approx(rms, rel=1e-12) and e["n_samples"] == ok.sum()
    assert np.allclose(m.rf, x.mean(0), rtol=1e-13, atol=0) and np.allclose(mg.rf, _gated(x.mean(0), FS, 1e-6, gate), rtol=1e-13, atol=0)
    assert peak < 5 * x[0].nbytes, peak                                          # 叠整组就是 8 帧


# ---------------------------------------------------------------- ① 电子噪声

def air_shot(probe, sig, n_t, rng, bad=(3, 9)):
    """对空采集（输入端单位）：白噪声 sig + 前 40 µs 强混响（30 σ 起、6 µs 衰减）+ 对角道发射恢复拖尾 + 零漂 + 坏道。"""
    N, t = probe.n_el, np.arange(n_t) / FS
    x = sig * rng.standard_normal((N, N, n_t))
    ring = np.convolve(rng.standard_normal(n_t + 64), np.hanning(9), "same")[:n_t]
    x += 30 * sig * np.exp(-t / 6e-6) * (t < 40e-6) * np.roll(ring, 1) * rng.uniform(0.5, 1.5, (N, N, 1))
    x[np.arange(N), np.arange(N)] += 60 * sig * np.exp(-t / 15e-6)
    x += rng.normal(0, 20 * sig, (N, N, 1))                                     # 各道 ADC 零漂
    x[:, bad[0]] *= 4.0                                                          # 坏道：串扰 / 噪声大
    x[:, bad[1]] *= 0.05                                                         # 坏道：近乎没信号
    return x


def test_electronic_noise_skips_reverb_dc_and_bad_channels():
    probe, sig, rng = WedgeArray(n_el=16), 2.0, np.random.default_rng(1)
    air = FMCData(np.round(air_shot(probe, sig, 2500, rng) * 10 ** (12 / 20)), FS, 0.0, meta=dict(gain_db=12.0))  # 100 µs，整数量化
    n = fit_electronic_noise(air, ref_gain_db=0.0, probe=probe)
    assert abs(n.noise_rms / sig - 1) < 0.03 and n.t_quiet[0] > 30e-6
    assert not n.good[:, 3].any() and not n.good[:, 9].any() and not n.good[np.diag_indices(16)].any()
    assert n.good.sum() >= 0.9 * 14 * 15 and abs(n.inband_noise_rms / sig - 1) < 0.05 and n.flatness > 0.9
    assert abs(np.trapezoid(n.psd, n.psd_f) / n.noise_rms ** 2 - 1) < 0.05
    naive = fit_electronic_noise(air, t_quiet=0.0, ref_gain_db=0.0)                # 整段都算：混响进来了
    assert naive.noise_rms > 1.5 * sig and abs(n.rms_at(12.0) / (sig * 10 ** 0.6) - 1) < 0.03


# ---------------------------------------------------------------- ② 衰减

def test_fluid_loaded_reflection_conserves_energy_and_matches_closed_forms():
    steel = Material("s", 7850.0, 5920.0, 3240.0)
    s = np.linspace(0, 0.999, 41)                       # 钢→Rexolite：P 入射在流体里一直是亚临界
    rp, rs, tf = r_loaded(s, steel, REXOLITE, "L", full=True)
    cp, ss = np.sqrt(1 - s ** 2 + 0j), s * steel.ct / steel.cl
    cs, cf = np.sqrt(1 - ss ** 2 + 0j), np.sqrt(1 - (s * REXOLITE.cl / steel.cl) ** 2 + 0j)
    flux = (steel.cl * np.abs(rp) ** 2 * cp.real + steel.ct * np.abs(rs) ** 2 * cs.real) * steel.rho \
        + REXOLITE.rho * REXOLITE.cl * np.abs(tf) ** 2 * cf.real
    assert np.abs(flux / (steel.rho * steel.cl * cp.real) - 1).max() < 1e-10
    Zp, Zs, Zf = steel.rho * steel.cl / cp, steel.rho * steel.ct / cs, REXOLITE.rho * REXOLITE.cl / cf
    brek = -(Zp * (1 - 2 * ss ** 2) ** 2 - Zs * (2 * ss * cs) ** 2 - Zf) / (Zp * (1 - 2 * ss ** 2) ** 2 + Zs * (2 * ss * cs) ** 2 + Zf)
    assert np.abs(brek - rp).max() < 1e-12                                       # Brekhovskikh 固→流闭式
    assert np.abs(r_loaded(s, steel, replace(REXOLITE, rho=1e-9), "L") - r_free(s, steel, "L")).max() < 1e-9
    # SV 入射跨两个临界角（P、流体）：三区能流都守恒
    st = np.linspace(0, 0.999, 41)
    a, b, c = r_loaded(st, steel, REXOLITE, "T", full=True)
    sp, sf = st * steel.cl / steel.ct, st * REXOLITE.cl / steel.ct
    cs_, cp_, cf_ = (np.sqrt(1 - v ** 2 + 0j) for v in (st, sp, sf))
    flux = steel.rho * (steel.cl * np.abs(a) ** 2 * cp_.real + steel.ct * np.abs(b) ** 2 * cs_.real) \
        + REXOLITE.rho * REXOLITE.cl * np.abs(c) ** 2 * cf_.real
    assert np.abs(flux / (steel.rho * steel.ct * cs_.real) - 1).max() < 1e-10


CONTACT = WedgeArray(n_el=16, pitch=0.6e-3, width=0.5e-3, f0=5e6, bw=0.7, wedge_deg=0.0, height=0.0, x_center=0.0)
NOM = Material("steel", 7850.0, 5920.0, 3240.0, f_ref=5e6, att_n=2.0)


def _backwall_shot(probe, wedge, truth, T, n_t, t0, seed, snr_db=40.0):
    rf = backwall_fmc(distorted(probe), wedge, truth, T, "L", FS, n_t, t0, (1, 2)) * 1e3     # 未知增益
    return FMCData(rf + np.random.default_rng(seed).standard_normal(rf.shape) * np.abs(rf).max() * 10 ** (-snr_db / 20), FS, t0)


def test_backwall_attenuation_contact_wedge_and_zero():
    T = 25e-3
    d = _backwall_shot(CONTACT, None, replace(NOM, att_l=0.02), T, 512, 0.0, 1)
    fixed = fit_attenuation_backwall(d, CONTACT, None, NOM, T)
    assert abs(fixed.alpha_db_per_mm / 0.02 - 1) < 0.05 and fixed.sigma_alpha < 0.001
    joint = fit_attenuation_backwall(d, CONTACT, None, NOM, T, fix_n=None)       # 2–8 MHz 频带够宽，n 解得开
    assert abs(joint.att_n - 2) < 0.2 and abs(joint.alpha_db_per_mm / 0.02 - 1) < 0.05 and not joint.warnings
    zero = fit_attenuation_backwall(_backwall_shot(CONTACT, None, NOM, T, 512, 0.0, 2), CONTACT, None, NOM, T)
    assert abs(zero.alpha_db_per_mm) < 0.001                                     # 衍射修正没有残留偏置
    # 不做 α = 0 正演修正、直接拿 B1/B2 功率比除 2T：2D 扩散差（功率 2 倍）全算成衰减，约 +0.06 dB/mm
    f, P = np.fft.rfftfreq(100, 1 / FS), []
    for n in (1, 2):
        a = int(round((2 * n * T / NOM.cl - 1.5e-6) * FS))
        P.append((np.abs(np.fft.rfft(d.rf[..., a:a + 100])) ** 2).sum((0, 1))[(f > 3e6) & (f < 7e6)])
    assert np.mean(0.5 * np.log(P[0] / P[1])) / (2 * T) * 8.686e-3 > 0.04
    # 0° 延迟块（Rexolite 10 mm）纵波：上表面是钢 / Rexolite，R = −0.90；当成自由面会把 2T 上的 0.9 dB 算进衰减
    pw = replace(CONTACT, height=10e-3)
    dw = _backwall_shot(pw, REXOLITE, replace(NOM, att_l=0.02), T, 352, 14e-6, 3)
    w = fit_attenuation_backwall(dw, pw, REXOLITE, NOM, T)
    free = fit_attenuation_backwall(dw, pw, REXOLITE, NOM, T, top_load=replace(REXOLITE, rho=1e-9))
    assert abs(w.alpha_db_per_mm / 0.02 - 1) < 0.05 and free.alpha_db_per_mm > 0.03
    # 多次回波 FMC 严格互易；拟合里模型只算回波窗前后各一个窗长：与整段算的差 1.9e-5（探头频带 1e-3 截断落在不同频点上）
    full = backwall_fmc(pw, REXOLITE, NOM, T, "L", FS, 1024, 0.0, (2,))
    assert np.allclose(full, full.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(full).max())
    k, n_w = int(round(24.6e-6 * FS)), 64
    short = backwall_fmc(pw, REXOLITE, NOM, T, "L", FS, 3 * n_w, (k - n_w) / FS, (2,))[..., n_w:2 * n_w]
    assert np.abs(short - full[..., k:k + n_w]).max() < 1e-4 * np.abs(full).max()


def test_stepped_backwall_cuts_the_same_gate_samples_from_measured_and_model():
    # 两个台阶、门长不同（第一个门截在回波拖尾上，第二个门宽）：实测在门外已置 0（同 undtcal._prep），模型按同一个门取同一组样点，
    # 两边再都补零到同一 FFT 长度。数据就是 α = 0 的模型本身，所以 α̂ 应该是 0；旧写法按最长的门统一截，短门那一路的模型多出门外拖尾
    part0 = replace(NOM, att_l=0.0)
    T = [20e-3, 30e-3]
    gates = [(2 * T[0] / NOM.cl - 0.9e-6, 2 * T[0] / NOM.cl + 0.25e-6), (2 * T[1] / NOM.cl - 0.9e-6, 2 * T[1] / NOM.cl + 1.2e-6)]
    fr = [FMCData(_gated(backwall_fmc(CONTACT, None, part0, t, "L", FS, 512, 2e-6, (1,)), FS, 2e-6, g), FS, 2e-6, meta=dict(gain_db=0.0))
          for t, g in zip(T, gates)]
    a = fit_attenuation_backwall(fr, CONTACT, None, part0, T, "L", windows=gates, fix_n=2.0)
    assert abs(a.alpha_db_per_mm) < 5e-6, a.alpha_db_per_mm     # 实测 4.4e-7（模型另起 FFT 长度合成的舍入）；旧写法 −6.3e-4 dB/mm


def test_sdh_attenuation_from_shots_at_different_gains():
    # 斜楔块横波，4 个深度的 Φ2 横通孔，采集增益 −6 … +12 dB；系统函数只有相位失真（|S| 已知：幅值法对 |S| 敏感，见 fit_attenuation_flaws）
    probe, truth = WedgeArray(), replace(NOM, att_t=0.03, f_ref=2.25e6)
    true_probe = distorted(probe, 0.0)
    x_e, rng, shots = exit_point(probe, REXOLITE, NOM, 55.0, "T"), np.random.default_rng(5), []
    clean = []
    for z in (10e-3, 25e-3, 40e-3, 55e-3):
        hole = SDH((x_e + z * np.tan(np.deg2rad(55)), z), 1e-3)
        t0, n_t = _span(tof(probe, REXOLITE, NOM, np.array([hole.center]), "T"), FS, 5e-6)
        clean.append((hole, simulate_fmc(true_probe, REXOLITE, truth, None, [hole], "T", FS, n_t, t0=t0), t0))
    sig = 0.05 * min(np.abs(rf).max() for _, rf, _ in clean)
    for (hole, rf, t0), g in zip(clean, (-6.0, 0.0, 6.0, 12.0)):
        shots.append(FlawShot(hole, FMCData((rf + sig * rng.standard_normal(rf.shape)) * 10 ** (g / 20) * 1e4, FS, t0,
                                            meta=dict(gain_db=g))))
    nom = replace(NOM, f_ref=2.25e6)
    # 两个孔给原始 FMC，两个孔只给仪器上读好的峰值（dB，各自增益下）：两种输入混着也能拟合
    near = lambda c: _grid(c[0] - 1e-3, c[0] + 1e-3, c[1] - 1e-3, c[1] + 1e-3, 0.1e-3)
    mixed = shots[:2] + [FlawShot(s.flaw, peak_db=20 * np.log10(tfm(s.fmc, None, tof(probe, REXOLITE, nom, near(s.flaw.center),
                                                                               "T")).max()), gain_db=s.fmc.meta["gain_db"])
                         for s in shots[2:]]
    r = fit_attenuation_flaws(mixed, probe, REXOLITE, nom, "T")
    assert abs(r.alpha_db_per_mm / 0.03 - 1) < 0.05 and np.abs(r.resid).max() < 0.2 and not r.warnings
    j = fit_attenuation_flaws(shots, probe, REXOLITE, nom, "T", fix_n=None)    # 全是 FMC：谱比法联合拟合 (α0, n)
    assert abs(j.att_n - 2) < 0.2 and abs(j.alpha_db_per_mm / 0.03 - 1) < 0.05 and np.abs(j.resid).max() < 0.2


# ---------------------------------------------------------------- 图像域电子噪声

def test_tfm_noise_power_formula_matches_monte_carlo():
    from scipy.signal import butter, sosfiltfilt, welch
    probe = replace(CONTACT, n_el=8, pitch=1.2e-3)
    tau = tof(probe, None, NOM, _grid(-6e-3, 6e-3, 6e-3, 14e-3, 0.2e-3), "L")
    rng, n_t, t0 = np.random.default_rng(0), 256, 0.4e-6
    sos = butter(4, [3e6, 7e6], "bandpass", fs=FS, output="sos")
    fw, pw = welch(sosfiltfilt(sos, rng.standard_normal((32, 8192))), FS, nperseg=256)
    for name, make, noise in (("白", lambda: rng.standard_normal((8, 8, n_t)), 1.0),
                              ("带通", lambda: sosfiltfilt(sos, rng.standard_normal((8, 8, n_t + 256)))[..., 128:-128],
                               (fw, pw.mean(0)))):
        mc, fc = [], []
        for _ in range(20):                             # 每组 2500 像素：20 组的蒙特卡洛标准误约 0.6 %
            x = make()
            fc.append(_fc(_hilbert_spec(x - x.mean(-1, keepdims=True)), FS))
            mc.append(np.mean(tfm(x - x.mean(-1, keepdims=True), FS, tau, t0=t0) ** 2))
        an = tfm_noise_power(tau, n_t, FS, t0, np.mean(fc), noise).mean()
        assert abs(np.mean(mc) / an - 1) < 0.03, name
    white_rms = np.sqrt(np.trapezoid(pw.mean(0), fw))                            # 同 rms 当白噪声算：差 > 10 %
    assert tfm_noise_power(tau, n_t, FS, t0, np.mean(fc), white_rms).mean() < 0.9 * an
    # 扇扫：同一推导，每条声线 N² 对
    ang, kw = np.arange(-30.0, 31.0, 3.0), dict(mode="L", depth=None, z_max=14e-3, n_s=70)
    mc, fc = [], []
    for _ in range(20):
        x = rng.standard_normal((8, 8, n_t))
        x -= x.mean(-1, keepdims=True)
        fc.append(_fc(_hilbert_spec(x), FS))
        mc.append(np.mean(sscan(x, FS, probe, None, NOM, ang, t0=t0, **kw)[2] ** 2))
    an = sscan_noise_power(sscan_geometry(probe, None, NOM, ang, **kw)[3], 64, n_t, FS, t0, np.mean(fc)).mean()
    assert abs(np.mean(mc) / an - 1) < 0.03


# ---------------------------------------------------------------- ③④ 晶粒 η 与全流程（一个合成实验室，模块内共用）

T_LAB, N_T = 30e-3, 384
REF = SDH((9e-3, 18e-3), 1e-3)
HOLD = SDH((12e-3, 24e-3), 1e-3)                 # 留出盲孔：另一深度、另一角度，fit 时它的文件挪开了
CRACK = Crack((10e-3, 10e-3), 3e-3, -45.0)       # 斜 45°、法向对着孔径：回波比参考孔高 8 dB，比框里的散斑高 30 dB
ROIS = [(-9e-3, 4e-3, 4e-3, 14e-3), (-9e-3, 4e-3, 15e-3, 26e-3)]   # 探头正下方：散斑单元小（一帧两框约 160 个）
GRAINS = (-22e-3, 20e-3), (1e-3, 29e-3)          # 盖住 ROI 外扩 10 mm（PSF 拖尾）和缺陷
ETA, ALPHA, M_REP = 0.05, 0.02, 2                # 每个位置原地连采 2 帧
HANDBOOK = replace(NOM, att_l=0.01)              # 手册名义值（公平基线的材料）：真值的一半


def _counts(x, gain_db, k):
    return np.clip(np.round(x * 10 ** (gain_db / 20) * k), -32768, 32767).astype(np.int16)


def make_lab(d, seed=11, grain_seeds=(101, 102, 103, 104)):
    """真值实验室：16 阵元 5 MHz 接触式纵波、钢 α_L = 0.02 dB/mm（n = 2）、η = 0.05、未知系统函数。
    各次采集写成 PaStudio .npy + .txt（int16，满刻度内）+ .undtset.json 清单：对空 +18 dB（qc）；平底 −6 dB（单板双底波）；
    η 试块 0 dB 三个位置 p0–p2、各原地 2 帧（p0 有参考孔）；留出位置 p3 +6 dB 2 帧（盲孔 + 盲背景）；另有验证帧 +6 dB（新的斜裂纹，
    不进清单）。电子噪声定在图像域约为晶粒散斑的一半（显著但没淹没）。留出文件挪开后跑 fit：fit 一个都不读。"""
    rng, st, truth = np.random.default_rng(seed), distorted(CONTACT), replace(NOM, att_l=ALPHA)
    gr = lambda s, fl=(): simulate_fmc(st, None, truth, None, list(fl), "L", FS, N_T,                  # noqa: E731
                                       grains=speckle_grains(truth, *GRAINS, ETA, "L", seed=s, per_cell=2))
    pos = [gr(grain_seeds[0], [REF]), gr(grain_seeds[1]), gr(grain_seeds[2])]
    g4 = gr(grain_seeds[3])
    crack = simulate_fmc(st, None, truth, None, [CRACK], "L", FS, N_T)
    tau = np.hstack([tof(CONTACT, None, NOM, _grid(*r, 0.25e-3), "L") for r in ROIS])
    p_g = np.mean(tfm(pos[1], FS, tau) ** 2)
    sig = np.sqrt(0.5 * p_g / tfm_noise_power(tau, N_T, FS, 0.0, _fc(_hilbert_spec(pos[0]), FS)).mean())
    k = 4.0 / sig                                                                # 0 dB 下噪声约 4 LSB
    records, groups, files = [], [], {}

    def acq(name, x, gain, n=1, noisy=True):
        groups.append(dict(group_id=name, specimen_id="block", material_id=None if name == "air" else "lab-steel", mount_id=f"m-{name}",
                           position_id=name))
        files[name] = []
        for i in range(n):
            c = _counts(x + (sig * rng.standard_normal(x.shape) if noisy else 0), gain, k)
            assert np.abs(c).max() < 32000                                       # 没削波
            p = d / f"{name}_{i}.npy"
            write_pastudio_npy(p, c, FS, 0.0)
            files[name].append((p, gain))
            records.append(dict(record_id=p.stem, group_id=name, path=p.name, sha256=hashlib.sha256(p.read_bytes()).hexdigest(),
                                format="pastudio_npy", format_version=1, frames=[0, 0], encoding=dict(dtype="int16", effective_bits=14),
                                axis_order="pastudio", tx_rx_map=dict(kind="ctfm_single_element", tx_first=0), fs_hz=FS,
                                t_first_sample_s=0.0, gain_analog_db=dict(value_db=gain, source="operator_log"),
                                gain_digital_db=dict(value_db=0.0, source="operator_log"), filter="none", tcg_on_rf=False,
                                averaging=dict(count=1, mode="none")))

    acq("air", air_shot(CONTACT, sig, 2500, rng), 18.0, noisy=False)
    acq("bw", backwall_fmc(st, None, truth, T_LAB, "L", FS, 640, 0.0, (1, 2)), -6.0)
    for i, x in enumerate(pos):
        acq(f"p{i}", x, 0.0, M_REP)
    acq("p3", simulate_fmc(st, None, truth, None, [HOLD], "L", FS, N_T) + g4, 6.0, M_REP)
    acq("val", crack + g4, 6.0)
    groups.pop(), records.pop()                                                   # 验证帧只给旧测试用，不进清单
    roi = [list(r) for r in ROIS]
    hole = lambda fl: dict(kind="sdh", center_m=list(fl.center), radius_m=fl.radius)   # noqa: E731
    obs = [dict(observation_id="o-air", feature_id="air", role="air", split="qc", group_id="air", feature=dict(kind="air")),
           dict(observation_id="o-bw", feature_id="plate-bw", role="attenuation", split="fit", group_id="bw",
                feature=dict(kind="backwall", thickness_m=T_LAB, orders=[1, 2])),
           dict(observation_id="o-ref", feature_id="sdh-ref", role="reference", split="fit", group_id="p0", feature=hole(REF))]
    obs += [dict(observation_id=f"o-bg{i}", feature_id=f"roi-p{i}", role="background", split="fit", group_id=f"p{i}",
                 feature=dict(kind="roi", rois_m=roi)) for i in range(3)]
    obs += [dict(observation_id="o-hold-hole", feature_id="sdh-hold", role="hole", split="holdout", group_id="p3", feature=hole(HOLD)),
            dict(observation_id="o-hold-bg", feature_id="roi-p3", role="background", split="holdout", group_id="p3",
                 feature=dict(kind="roi", rois_m=roi[1:]))]
    setup = dict(profile_id="lab-L", probe_id="16el-5MHz-contact", probe=asdict(CONTACT), wedge=None, mode="L", ref_gain_db=0.0,
                 reference_material_id="lab-steel", thickness_m=T_LAB, reading=dict(step_m=0.2e-3),
                 grain=dict(seeds=[0, 1, 2, 3], step_m=0.25e-3, per_cell=2, eta0_per_m=1.0))
    man = d / "lab.undtset.json"
    man.write_text(json.dumps(dict(schema_version="undtset/2", dataset_id="lab", setup=setup,
                                   materials=[dict(material_id="lab-steel", batch="lab-steel", nominal=asdict(HANDBOOK))],
                                   acceptance=dict(hole_amplitude_db=1.0, background_power_db=1.5), records=records,
                                   acquisition_groups=groups, observations=obs), ensure_ascii=False, indent=1), encoding="utf-8")
    for p, _ in files["p3"]:
        p.rename(p.with_suffix(".hide"))
    snap, env = undtcal.fit(man)                                                  # 留出文件不在：读了就会报错
    for p, _ in files["p3"]:
        p.with_suffix(".hide").rename(p)
    one = lambda name, i=0: load_pastudio(str(files[name][i][0]), gain_db=files[name][i][1])   # noqa: E731
    return dict(air=one("air"), backwall=one("bw"), ref=one("p0"), bg1=one("p1"), bg2=one("p2"), val=one("val"),
                frames={f"p{i}": [one(f"p{i}", j) for j in range(M_REP)] for i in range(3)}, sig=sig * k, k=k, crack=crack * k,
                env=env, truth=truth, st=st, manifest=man, snapshot=snap, box=snap["system"]["reference"]["box_m"])


@pytest.fixture(scope="module")
def lab(tmp_path_factory):
    return make_lab(tmp_path_factory.mktemp("pastudio"))


def test_grain_eta_with_electronic_noise_subtracted_and_noise_dominated(lab):
    part, probe, noise_rms, eta, rep = lab["env"]
    g = rep.grain
    assert abs(eta / ETA - 1) < 0.15 and g.eta_ci[0] < ETA < g.eta_ci[1] and not g.noise_dominated
    assert 1 < g.snr_grain_vs_elec_db < 6                                       # 电子噪声显著：图像域约为散斑的一半
    kw = dict(probe=probe, wedge=None, part=part, T=T_LAB, ref_flaw=REF, noise_roi=ROIS, mode="L", seeds=(0, 1, 2, 3),
              step=0.25e-3, model=g.model, background=[lab["bg1"], lab["bg2"]], box=lab["box"])   # 同一读数框：晶粒模型不重算
    raw = fit_grain_noise(lab["ref"], electronic_noise=None, **kw)               # 不扣电子噪声：明显高估
    assert raw.eta > 1.3 * ETA
    # 电子噪声 ×6（功率约为散斑的 18 倍）：判淹没，只给上界
    loud = [replace(lab[n], rf=lab[n].rf + 6 * lab["sig"] * np.random.default_rng(i).standard_normal(lab[n].rf.shape))
            for i, n in enumerate(("ref", "bg1", "bg2"))]
    hi = fit_grain_noise(loud[0], electronic_noise=lab["sig"] * np.sqrt(37), **dict(kw, background=loud[1:]))
    assert hi.noise_dominated and ETA < hi.eta < 5 * ETA and hi.eta_ci[0] == 0


def test_end_to_end_calibration_predicts_a_new_flaw(lab):
    part, probe, noise_rms, eta, rep = lab["env"]
    assert abs(noise_rms / lab["sig"] - 1) < 0.03                                # 参考增益 0 dB 下的计数
    assert abs(part.att_l / ALPHA - 1) < 0.05 and part.att_n == 2.0
    val = lab["val"]
    t0 = val.t0
    model = simulate_fmc(probe, None, part, None, [CRACK], "L", FS, N_T, t0=t0)  # 标定后的参数正演：参考增益下的计数
    truth = lab["crack"]
    assert np.sum(model * truth) / np.sqrt(np.sum(model ** 2) * np.sum(truth ** 2)) > 0.99
    box = _grid(CRACK.center[0] - 4e-3, CRACK.center[0] + 4e-3, CRACK.center[1] - 4e-3, CRACK.center[1] + 4e-3, 0.2e-3)
    tb = tof(probe, None, part, box, "L")
    meas = val.rf * 10 ** (-val.meta["gain_db"] / 20)
    assert abs(20 * np.log10(tfm(meas, FS, tb, t0=t0).max() / tfm(model, FS, tb, t0=t0).max())) < 0.5
    # 背景噪底：标定出的 η、noise_rms 预测的 ROI 均方（散斑期望 + 电子噪声 + 裂纹旁瓣）vs 这一帧实测。
    # 单帧散斑本身起伏 ±0.4 dB（1σ）：v3 流程（fit、重复帧噪底）换 10 组真值种子实测 η 误差 −2.3 % ± 5.2 %（最大 12 %）、
    # 区间覆盖 10/10、背景差最大 0.89 dB、波形相关 ≥ 0.997、幅值差 ≤ 0.17 dB、α ≤ 2.8 %、噪声 ≤ 1.7 %；这里种子 0 的背景差 −0.32 dB
    taus = [tof(probe, None, part, _grid(*r, 0.25e-3), "L") for r in ROIS]
    n = np.array([t.shape[1] for t in taus])
    fc = _fc(_hilbert_spec(meas - meas.mean(-1, keepdims=True)), FS)
    pred = (eta * rep.grain.model["p_sim"].mean(0)
            + np.array([tfm_noise_power(t, N_T, FS, t0, fc, noise_rms).mean() + np.mean(tfm(model, FS, t, t0=t0) ** 2) for t in taus]))
    got = np.array([np.mean(tfm(meas - meas.mean(-1, keepdims=True), FS, t, t0=t0) ** 2) for t in taus])
    assert abs(10 * np.log10((n * got).sum() / (n * pred).sum())) < 1.5


# ---------------------------------------------------------------- v3：原地重复帧噪底（第 4 节）

def _cn(rng, *shape):
    """单位功率复高斯。"""
    return (rng.standard_normal(shape) + 1j * rng.standard_normal(shape)) / np.sqrt(2)


def test_repeated_frame_identity_lag_independence_jitter_and_diff_rf():
    rng = np.random.default_rng(0)
    M, P = 8, 400
    s, noise = np.sqrt(2.0) * _cn(rng, P), _cn(rng, M, P)
    est = estimate_random_noise(s + noise, regions=[slice(0, 150), slice(150, None)])
    # 式 (6)：逐帧功率减整份噪底 = 复数平均图功率减 1/M 份噪底，机器精度相等
    assert np.allclose(est.p_frames - est.p_rand_img_single, est.p_mean_image - est.p_rand_img_single / M, rtol=1e-12, atol=0)
    assert np.array_equal(est.p_stable, est.p_frames - est.p_rand_img_single)
    assert np.allclose(est.p_rand_img_single, 1, rtol=0.15) and est.independent and not est.warnings
    two = (s + noise)[:2]                                                         # M = 2 退化为 ½⟨|Z1 − Z2|²⟩
    assert np.isclose(estimate_random_noise(two).p_rand_img_single[0], 0.5 * np.mean(np.abs(two[0] - two[1]) ** 2), rtol=1e-12)
    # 硬件滑动平均（相邻两帧共享一半噪声）：Δm = 1 的差分功率只有 Δm = 2、4 的一半 → 检出，不许直接套 1/M
    w = _cn(rng, M + 1, P)
    ma = estimate_random_noise(s + (w[1:] + w[:-1]) / np.sqrt(2))
    assert not ma.independent and ma.lag_power[2][0] > 1.6 * ma.lag_power[1][0] and ma.lag_power[4][0] > 1.6 * ma.lag_power[1][0]
    # 强参考回波逐帧转相位（触发抖动 / 探头微滑）：参考像素的差分功率远高于噪底
    echo = np.r_[np.full(10, 100.0), np.zeros(P - 10)]
    jit = estimate_random_noise(s + echo * np.exp(1j * rng.normal(0, 0.05, (M, 1))) + noise, regions=[slice(10, None)],
                                ref=slice(0, 10))
    assert jit.ref_excess > 2 and est.ref_excess is None and any("抖动" in x for x in jit.warnings)
    # 原始差分 RF：送进另一个线性算子 h，mean_m ⟨|h(diff_rf[m])|²⟩ 就是 h 的单帧噪底（与直接按式 (5) 算逐位等价）；
    # 式 (7) 由白噪声过同一算子还原输入噪声 rms
    H1, H2 = _cn(rng, 60, 128), _cn(rng, 40, 128)
    base = rng.standard_normal((2, 2, 32))
    frames = [base + 0.3 * rng.standard_normal((2, 2, 32)) for _ in range(6)]
    e1 = estimate_random_noise(frames, lambda rf: H1 @ rf.ravel(), keep_diff=True)
    e2 = estimate_random_noise(frames, lambda rf: H2 @ rf.ravel())
    assert np.isclose(np.mean([np.mean(np.abs(H2 @ x.ravel()) ** 2) for x in e1.diff_rf]), e2.p_rand_img_single[0], rtol=1e-12)
    assert abs(e1.noise_rms_rf_equiv / 0.3 - 1) < 0.15


def test_background_status_false_alarm_rate_and_upper_bound_coverage():
    # 只测统计量（不跑正演）：L = 5 个互不重叠位置 × M = 4 帧 × 100 个独立像素，噪声功率 1，200 次实验。
    # 真值为零时 identified 的比例就是误报率（≈ α = 5 %，不要求每次都不报）；弱真值（约 2 个标准误）时单侧上界的实际覆盖率 ≈ 95 %。
    # 200 次实验的比例标准误约 1.5 %，门限离期望值 3 倍以上
    rng = np.random.default_rng(3)
    noise = _cn(rng, 200, 5, 4, 100)
    zero = background_status(estimate_random_noise(noise).p_stable[..., 0])
    assert np.mean(zero["status"] == "identified") < 0.1
    weak = background_status(estimate_random_noise(np.sqrt(0.03) * _cn(rng, 200, 5, 1, 100) + noise).p_stable[..., 0])
    assert np.mean(weak["upper"] >= 0.03) > 0.9 and 0.2 < np.mean(weak["status"] == "identified") < 0.8


def test_grain_clutter_from_probe_fixed_artifact_reports_neither_eta_nor_upper(lab):
    # 跟着探头走的固定伪像（这里是每个位置、每一帧都一样的一段冻结噪声 RF，图像功率约为散斑的一半）：原地差分扣不掉，
    # 但各位置平均图互相相关（晶粒平移后不相关）→ clutter_contaminated，不报晶粒强度也不报上界
    part, probe, noise_rms, eta, rep = lab["env"]
    art = 1.2 * lab["sig"] * np.random.default_rng(77).standard_normal(lab["ref"].rf.shape)
    pos = {k: [replace(d, rf=d.rf + art) for d in v] for k, v in lab["frames"].items()}
    kw = dict(mode="L", seeds=(0, 1, 2, 3), step=0.25e-3, model=rep.grain.model, box=lab["box"])
    g = fit_grain_noise(pos["p0"], probe, None, part, T_LAB, REF, ROIS, background=[pos["p1"], pos["p2"]], **kw)
    assert g.status == "clutter_contaminated" and g.eta is None and g.eta_upper is None and g.eta_ci is None
    assert g.coherent["power"] > 3 * g.coherent["sd"] and rep.grain.coherent["power"] < 3 * rep.grain.coherent["sd"]
    assert g.q_mean is not None and all(p["noise_source"] == "repeat_frames" for p in g.positions)   # 未截断净功率留着诊断
    # 系统已冻结、母材上没有参考孔（另一批材料）：背景位置换到参考增益后按绝对幅值比（A_exp ≡ A_sim），两个位置给出同一个 η
    ab = fit_grain_noise(None, probe, None, part, T_LAB, REF, ROIS, background=[lab["frames"]["p1"], lab["frames"]["p2"]],
                         absolute_gain_db=0.0, **kw)
    assert ab.status == "identified" and abs(ab.eta / ETA - 1) < 0.3 and ab.a_flaw_exp == ab.a_flaw_sim
    assert abs(ab.noise_rms_rf_equiv / lab["sig"] - 1) < 0.05


def test_background_roi_needs_the_far_element_span_in_the_record_and_gate(lab):
    # 64 阵元、0.6 mm 间距、框 ±18.9 mm × 10–20 mm、5900 m/s：按声轴开的门止于 6.78 µs、采集窗止于 10.78 µs，成像却要用到 14.50 µs
    # （最远阵元收发到对角，再放宽一个脉宽 1/(bw·f0) 到 14.83 µs）。旧版不核对采集窗，缺的样点按 0 成像、晶粒拟合照算
    probe = WedgeArray(n_el=64, pitch=0.6e-3, width=0.5e-3, f0=5e6, bw=0.6, wedge_deg=0.0, height=0.0, x_center=0.0)
    part = Material("steel", 7850.0, 5900.0, 3230.0)
    o = dict(observation_id="o-bg", feature_id="bg", role="background", split="fit", group_id="g",
             feature=dict(kind="roi", rois_m=[[-18.9e-3, 18.9e-3, 10e-3, 20e-3]]))
    fr = lambda t1: [FMCData(np.zeros((64, 64, int(round(t1 * FS)) + 1), np.int16), FS, 0.0, meta=dict(record_id="r-bg"))]   # noqa: E731
    with pytest.raises(ValueError, match="o-bg.*r-bg.*14.83"):
        undtcal._prep(o, fr(10.78e-6), probe, None, part, "L", dict(undtcal.READING), None, [])
    w = undtcal._prep(o, fr(15e-6), probe, None, part, "L", dict(undtcal.READING), None, [])["window"]
    assert w[1] == pytest.approx(2 * np.hypot(37.8e-3, 20e-3) / 5900 + 1 / 3e6, abs=1e-9) and w[0] == pytest.approx(2 * 10e-3 / 5900 - 1 / 3e6)
    with pytest.raises(ValueError, match="o-bg.*门"):   # 按声轴开的门同样盖不住
        undtcal._prep(dict(o, gate_s=[3e-6, 6.78e-6]), fr(15e-6), probe, None, part, "L", dict(undtcal.READING), None, [])
    # 成像本身（fit_grain_noise）也不再只是警告：背景位置的窗比 ROI 的最远走时短就报错
    part, probe, _, _, rep = lab["env"]
    short = [replace(d, rf=d.rf[..., :200]) for d in lab["frames"]["p1"]]
    with pytest.raises(ValueError, match="背景位置 0.*采集窗"):
        fit_grain_noise(None, probe, None, part, T_LAB, REF, ROIS, mode="L", seeds=(0, 1, 2, 3), step=0.25e-3, model=rep.grain.model,
                        box=lab["box"], background=[short], absolute_gain_db=0.0)


def test_noise_floor_is_converted_once_to_the_manifest_reference_gain(lab):
    # 同一份数据，只把清单 ref_gain_db 0 → 20 dB：S_cal ×10，噪底也要 ×10（旧版按参考孔这次采集的增益算、却标成参考增益下的，
    # 两次都是 4.00 计数，盲背景误差 +0.54 → −1.77 dB）。η、盲测误差不变；噪底的来源增益照记采集增益（0 dB）
    m = json.loads(lab["manifest"].read_text(encoding="utf-8"))
    m["setup"]["ref_gain_db"] = 20.0
    man = lab["manifest"].with_name("lab-20dB.undtset.json")
    man.write_text(json.dumps(m, ensure_ascii=False), encoding="utf-8")
    s0, s20 = lab["snapshot"], undtcal.fit(man)[0]
    n0, n20 = s0["system"]["noise"], s20["system"]["noise"]
    assert n20["noise_rms_rf_equiv"] == pytest.approx(10 * n0["noise_rms_rf_equiv"], rel=1e-6)
    assert n20["p_rand_img_single"] == pytest.approx(100 * n0["p_rand_img_single"], rel=1e-6) and n20["equiv_gain_db"] == n0["equiv_gain_db"] == 0.0
    assert np.abs(s20["system"]["probe"]["re"]).max() == pytest.approx(10 * np.abs(s0["system"]["probe"]["re"]).max(), rel=1e-6)
    assert s20["materials"]["lab-steel"]["grain"]["eta"] == pytest.approx(s0["materials"]["lab-steel"]["grain"]["eta"], rel=1e-6)
    v0, v20 = undtcal.validate(s0, lab["manifest"]), undtcal.validate(s20, man)
    assert [r["error_db"] for r in v20["rows"]] == pytest.approx([r["error_db"] for r in v0["rows"]], abs=1e-6)


# ---------------------------------------------------------------- v3：S(f) 回放与分通道残差（第 6 节）

def test_spectrum_calibration_replays_positive_delay_amplitude_and_nongaussian_shape():
    probe, hole = replace(CONTACT, n_el=8, pitch=1.2e-3), SDH((0.0, 12e-3), 1e-3)
    f = np.linspace(0, FS / 2, 4001)
    mk = lambda s: CalibratedProbe(**{k.name: getattr(probe, k.name) for k in fields(WedgeArray)}, f_cal=f, s_cal=s)  # noqa: E731
    shape = probe.spectrum(f) * (1 + 0.5 * (f - probe.f0) / probe.f0) * np.exp(0.7j * np.sin(2 * np.pi * f * 0.25e-6))   # 斜坡 × 非线性相位
    K, lag = 3.7, 10                                                         # 幅值倍率、正延时 10 个采样（+0.4 µs）
    t0, n_t = 2 * 12e-3 / NOM.cl - 3e-6, 256
    sim = lambda p: simulate_fmc(p, None, NOM, None, [hole], "L", FS, n_t, t0=t0)                                   # noqa: E731
    meas = sim(mk(K * shape * np.exp(2j * np.pi * f * lag / FS)))           # e^{-iωt}：延时 τ ↔ 相量乘 e^{+iωτ}
    cal = calibrate_system_spectrum(FMCData(meas, FS, t0), probe, None, NOM, None, [hole], "L", eps=1e-6)
    rep, ref, unit = sim(cal), sim(mk(K * shape)), sim(mk(shape))
    peak = np.abs(meas).max()
    assert np.abs(rep - meas).max() < 1e-3 * peak                           # 标定 → 正演回放逐样点吻合（实测 2.9e-4）
    assert np.abs(rep[..., lag:] - ref[..., :-lag]).max() < 1e-3 * peak     # 正好是同一复谱不带延时的波形晚 +Δτ（不是提前）
    assert np.abs(analytic(rep[3, 3])).argmax() - np.abs(analytic(ref[3, 3])).argmax() == lag
    assert abs(np.abs(rep).max() / np.abs(unit).max() / K - 1) < 1e-3     # 幅值倍率
    clean = spectrum_diagnostics(FMCData(meas, FS, t0), cal, None, NOM, None, [hole], "L")
    assert not clean["warnings"] and np.abs(clean["pair_db"]).max() < 0.01
    # 噪底、盲测用的复数成像（取包络前、固定 fc）就是 imaging.tfm 那个算子：取模后逐位相同
    tau = tof(probe, None, NOM, _grid(-2e-3, 2e-3, 10e-3, 14e-3, 0.5e-3), "L")
    assert np.allclose(np.abs(_complex_tfm(rep, FS, t0, tau, _fc(_hilbert_spec(rep), FS))), tfm(rep, FS, tau, t0=t0), rtol=1e-12)
    # 阵元灵敏度 ±1.5 dB 线性倾斜：公共 S(f) 只能平均掉，按 Tx、Rx 的分项残差报 3 dB 系统趋势
    a = 10 ** (np.linspace(-1.5, 1.5, 8) / 20)
    tilt = FMCData(meas * a[:, None, None] * a[None, :, None], FS, t0)
    d = spectrum_diagnostics(tilt, calibrate_system_spectrum(tilt, probe, None, NOM, None, [hole], "L", eps=1e-6), None, NOM, None,
                             [hole], "L")
    assert abs(d["trends"]["tx"]["span_db"] - 3) < 0.1 and abs(d["trends"]["rx"]["span_db"] - 3) < 0.1
    assert any("发射阵元" in x for x in d["warnings"]) and any("接收阵元" in x for x in d["warnings"])


def test_validation_model_window_follows_the_chain_delay_and_reference_gate_must_meet_the_echo():
    # 同引擎回归 test_calibrated_delay_extends_the_window：S_cal 自带 13.96 µs 整体延时、深 25 mm 的横通孔。盲测正演的旧窗只按几何定
    # （6.4–11.6 µs），回波在 22.1 µs，按 20–25 µs 的门裁完模型全是 0；窗尾按引擎加 cal_late 并盖住门以后回波在门里
    tau, hole, gate = 13.96e-6, SDH((0.0, 25e-3), 1e-3), (20e-6, 25e-6)
    geo = {k.name: getattr(CONTACT, k.name) for k in fields(WedgeArray)}
    cal = CalibratedProbe(**geo, f_cal=F_CAL, s_cal=CONTACT.spectrum(F_CAL) * np.exp(2j * np.pi * F_CAL * tau), interp_delay=tau)
    m = undtcal._model(cal, None, NOM, "L", hole, 2.5e-3, FS, gate)
    t_peak = m.t0 + np.abs(m.rf).max((0, 1)).argmax() / FS
    assert np.abs(m.rf).max() > 0 and abs(t_peak - (2 * 24e-3 / NOM.cl + tau)) < 0.3e-6
    # 名义探头、门在窗里：窗逐位不变（公平基线、拟合集自回放不受影响）
    a, b = undtcal._model(CONTACT, None, NOM, "L", hole, 2.5e-3, FS), undtcal._model(CONTACT, None, NOM, "L", hole, 2.5e-3, FS, (8e-6, 9e-6))
    assert (a.t0, a.rf.shape) == (b.t0, b.rf.shape)
    # 参考孔标定：显式门和名义回波窗不相交（整链延时太长、门开错了）→ 说清楚哪条记录、哪个孔，不再切出空段让 numpy 报 FFT 点数为 0
    fr = FMCData(np.zeros((16, 16, 700), np.int16), FS, 0.0, meta=dict(record_id="r-ref", gain_db=0.0))
    with pytest.raises(ValueError, match="r-ref.*门 20.00–25.00 µs.*不相交"):
        _calibrate_ref((fr, hole, gate), CONTACT, None, NOM, "L", None, 0.0, 2.5e-3)


# ---------------------------------------------------------------- v3：衰减三种口径、门宽敏感性、n 可辨识性、联合反演（第 5 节）

PROBE8 = replace(CONTACT, n_el=8, pitch=1.2e-3)
DEPTHS, GAINS = (8e-3, 16e-3, 24e-3), (-6.0, 0.0, 6.0)


def test_backwall_apparent_only_vs_stepped_first_echo_and_known_interface():
    rng, st, truth = np.random.default_rng(4), distorted(PROBE8), replace(NOM, att_l=0.03)

    def shot(T, orders, g, interface=None):
        rf = backwall_fmc(st, None, truth, T, "L", FS, 512, 0.0, orders, interface=interface)
        return FMCData((rf + rng.standard_normal(rf.shape) * np.abs(rf).max() * 1e-3) * 1e3 * 10 ** (g / 20), FS, 0.0,
                       meta=dict(gain_db=g))

    plate = fit_attenuation_backwall(shot(20e-3, (1, 2), 0.0), PROBE8, None, NOM, 20e-3)
    assert plate.status == "apparent_only" and plate.method == "single_plate_multi_echo"
    steps = fit_attenuation_backwall([shot(12e-3, (1,), -6.0), shot(24e-3, (1,), 6.0)], PROBE8, None, NOM, [12e-3, 24e-3])
    assert steps.status == "identified" and steps.method == "stepped_first_echo" and abs(steps.alpha_db_per_mm / 0.03 - 1) < 0.05
    # 接触界面实际往返反射 0.8（耦合层；理论自由面是 1）：按理论值算的单板表观衰减偏一倍多，给了独立表征的界面就回到真值
    face = (np.array([0.0, FS / 2]), np.array([0.8, 0.8]))
    d = shot(20e-3, (1, 2), 0.0, interface=face)
    known = fit_attenuation_backwall(d, PROBE8, None, NOM, 20e-3, interface=face)
    naive = fit_attenuation_backwall(d, PROBE8, None, NOM, 20e-3)
    assert known.status == "identified" and known.method == "known_interface" and abs(known.alpha_db_per_mm / 0.03 - 1) < 0.05
    assert naive.status == "apparent_only" and naive.alpha_db_per_mm > 0.06     # ln 0.8 / 40 mm = +0.048 dB/mm（实测 0.067）


def _sdh_shots(truth, rng, extra=None, M=1, rel=1 / 300):
    """接触式纵波 3 个深度的 Φ2 横通孔（未知系统函数、各自增益 −6 / 0 / +6 dB），绝对噪声 = 最强回波 × rel；
    extra = (序号, 缺陷)：在那一次采集里加一个模型外的反射体；M > 1 时每个孔原地连采 M 帧。"""
    st, clean = distorted(PROBE8), []
    for k, z in enumerate(DEPTHS):
        hole = SDH((0.0, z), 1e-3)
        t0, n_t = _span(tof(PROBE8, None, NOM, np.array([hole.center]), "L"), FS, 6e-6)
        fl = [hole] + ([extra[1]] if extra is not None and extra[0] == k else [])
        clean.append((hole, simulate_fmc(st, None, truth, None, fl, "L", FS, n_t, t0=t0), t0))
    sig = rel * max(np.abs(rf).max() for _, rf, _ in clean)
    out = []
    for (hole, rf, t0), g in zip(clean, GAINS):
        fr = [FMCData((rf + sig * rng.standard_normal(rf.shape)) * 10 ** (g / 20), FS, t0, meta=dict(gain_db=g)) for _ in range(M)]
        out.append(FlawShot(hole, fr if M > 1 else fr[0]))
    return out


def test_flaw_spectral_attenuation_gate_sensitivity_and_unidentified_n():
    truth = replace(NOM, att_l=0.03)
    ok = fit_attenuation_flaws(_sdh_shots(truth, np.random.default_rng(6)), PROBE8, None, NOM, "L", fix_n=None)
    assert ok.method == "spectral_ratio" and ok.status == "identified" and not ok.gate["sensitive"]
    assert ok.n_status == "identified" and abs(ok.att_n - 2) < 0.3 and abs(ok.alpha_db_per_mm / 0.03 - 1) < 0.05
    # 最深孔下方 3.9 mm 一个模型外的小孔：落在宽门里、窄门外，α 随门宽大变（实测窄门 0.0296、宽门 −0.0098）→ 不报 identified
    bad = fit_attenuation_flaws(_sdh_shots(truth, np.random.default_rng(6), extra=(2, SDH((0.0, 27.9e-3), 0.5e-3))), PROBE8, None,
                                NOM, "L")
    assert bad.gate["sensitive"] and bad.status == "not_identified"
    # 低衰减：频带内损耗变化比噪声还小，n 辨识不了 → estimate = None、按先验 2.0、source = fixed_prior；
    # 重复 2 帧时平均帧里的噪声功率由帧间差分扣掉，α 不再被噪声压低（单帧 −0.0017、2 帧 0.0014，真值 0.001）
    low = fit_attenuation_flaws(_sdh_shots(replace(NOM, att_l=0.001), np.random.default_rng(6), M=2, rel=1 / 50), PROBE8, None, NOM,
                                "L", fix_n=None)
    assert (low.n_status, low.n_estimate, low.n_used, low.n_source) == ("not_identified", None, 2.0, "fixed_prior")
    assert abs(low.alpha_db_per_mm - 0.001) < 3 * low.sigma_alpha
    # 幅值法改衰减不重跑正演：单路径、每阵元一个子线源时与重跑 simulate_fmc 一致（实测 4e-16；n = 1.3 带 KK 色散 3e-14）
    hole = SDH((0.0, 16e-3), 1e-3)
    t0, n_t = _span(tof(PROBE8, None, NOM, np.array([hole.center]), "L"), FS, 4e-6)
    r = _flaw_paths(PROBE8, None, NOM, "L", np.asarray(hole.center))[1]
    for a, n in ((0.03, 2.0), (0.05, 1.3)):
        full = simulate_fmc(PROBE8, None, replace(NOM, att_l=a, att_n=n), None, [hole], "L", FS, n_t, t0=t0)
        fast = _attenuated(simulate_fmc(PROBE8, None, NOM, None, [hole], "L", FS, n_t, t0=t0), FS, NOM, "L", a, n, r[:, None] + r[None, :])
        assert np.abs(fast - full).max() < 1e-10 * np.abs(full).max()


def test_joint_inversion_weights_from_repeated_frames_and_flat_n_profile():
    # 式 (9)：权重、正则来自各孔 RF 门内的帧间差分；权重对了 J_min / 自由度 ≈ 1（实测 0.99）
    shots = _sdh_shots(replace(NOM, att_l=0.03), np.random.default_rng(8), M=3)
    j = fit_attenuation_joint(shots, PROBE8, None, NOM, "L")
    assert j.method == "joint" and j.status == "identified" and j.n_status == "identified" and not j.gate["sensitive"]
    assert abs(j.alpha_db_per_mm / 0.03 - 1) < 0.05 and abs(j.att_n - 2) < 0.2 and 0.8 < j.surface["J_min"] / j.surface["dof"] < 1.2
    assert j.surface["J"].shape == (len(j.surface["ns"]), len(j.surface["alphas_db"]))
    # 最优 H_f 就是第 6 节的系统响应：用它回放中间那个孔，与实测（帧平均）差 < 0.3 dB（实测 0.04 dB）
    mid = shots[1]
    t0, n_t = mid.fmc[0].t0, mid.fmc[0].rf.shape[-1]
    tb = tof(PROBE8, None, NOM, _grid(-1e-3, 1e-3, 15e-3, 17e-3, 0.1e-3), "L")
    pred = simulate_fmc(j.probe, None, j.part, None, [mid.flaw], "L", FS, n_t, t0=t0)
    meas = np.mean([d.rf for d in mid.fmc], 0)
    assert abs(20 * np.log10(tfm(pred, FS, tb, t0=t0).max() / tfm(meas, FS, tb, t0=t0).max())) < 0.3
    # 低衰减：n 的剖面在 [0.5, 4] 内高不出 95 % 门限 → n not_identified、按先验 2.0，α 仍在误差内
    low = fit_attenuation_joint(_sdh_shots(replace(NOM, att_l=0.0005), np.random.default_rng(8), M=3, rel=1 / 50), PROBE8, None, NOM,
                                "L")
    assert (low.n_status, low.n_estimate, low.n_used) == ("not_identified", None, 2.0)
    assert abs(low.alpha_db_per_mm - 0.0005) < 3 * low.sigma_alpha


# ---------------------------------------------------------------- v3：契约与 fit → 冻结 → validate → publish（第 8–10 节）

def test_fit_validate_publish_roundtrip_schema_tamper_and_golden(lab, tmp_path):
    snap = lab["snapshot"]                                                       # make_lab 里 fit 时留出文件挪开了：fit 不读盲测数据
    mat = snap["materials"]["lab-steel"]
    att, grain = mat["attenuation"][0], mat["grain"]
    assert (att["status"], att["method"], grain["status"]) == ("apparent_only", "single_plate_multi_echo", "identified")
    assert snap["fit_observations"] and not set(snap["fit_observations"]) & {"o-hold-hole", "o-hold-bg"}
    sp, vp, cp = tmp_path / "snap.json", tmp_path / "val.json", tmp_path / "lab.undtcal.json"
    sp.write_text(json.dumps(snap, ensure_ascii=False, indent=1), encoding="utf-8")   # 缩进、键序都不影响哈希
    assert undtcal.main(["validate", str(sp), str(lab["manifest"]), "-o", str(vp)]) == 0
    v = json.loads(vp.read_text(encoding="utf-8"))
    rows = {r["quantity"]: r for r in v["rows"]}
    assert v["passed"] and set(rows) == {"hole_amplitude", "background_power", "snr"}
    # 10 组种子实测：盲孔 |误差| ≤ 0.38 dB、盲背景 ≤ 1.08 dB（门限 1.0 / 1.5 dB）；基线误差照样报出来同台比
    assert abs(rows["hole_amplitude"]["error_db"]) < 1.0 and abs(rows["background_power"]["error_db"]) < 1.5
    assert all(np.isfinite(r["baseline_error_db"]) for r in v["rows"])
    assert undtcal.main(["publish", str(sp), str(vp), "-o", str(cp)]) == 0
    doc = json.loads(cp.read_text(encoding="utf-8"))
    assert not undtcal.schema_errors(doc, undtcal.load_schema("undtcal")) and not undtcal.check_undtcal(doc)
    mb, nz = doc["material"], doc["system"]["noise"]
    assert doc["identity"]["status"] == doc["scope_evidence"]["status"] == "validated"
    assert mb["velocity"]["L"] == dict(estimate=None, value_used=5920.0, source="handbook", status="fixed_prior", sigma=None)   # 没有声速观测：手册值
    assert doc["system"]["acquisition"]["t_zero_s"]["status"] == "not_identified" and doc["system"]["checks"] == dict(gain_linearity=None, window_timing=None)
    assert mb["modes"]["L"]["alpha_ref_np_per_m"]["status"] == "apparent_only" and not mb["modes"]["L"]["reusable"]
    assert mb["modes"]["L"]["n"] == dict(estimate=None, value_used=2.0, source="fixed_prior", status="fixed_prior", sigma=None)
    assert mb["eta_eff_per_m"]["status"] == "identified" and abs(mb["eta_eff_per_m"]["estimate"] / ETA - 1) < 0.15
    assert nz["p_rand_img_single"]["value"] > 0 and abs(nz["noise_rms_rf_equiv"]["value"] / lab["sig"] - 1) < 0.03
    # 没有 noise 观测时噪底表取拟合集的原地重复帧组（0 dB 一档）；图像域折回来的等效输入与它一致
    assert [r["gain_db"] for r in nz["by_gain"]] == [0.0] and abs(nz["by_gain"][0]["rms"] / lab["sig"] - 1) < 0.05 and nz["equiv_gain_db"] == 0.0
    ch = doc["system"]["chain_response"]
    assert len(ch["f_hz"]) == len(ch["re"]) == len(ch["im"])
    # 冻结后改一个数：哈希对不上，盲测、发布都拒绝；不给盲测报告也能存档，但只是 research_only
    bad = dict(snap, baseline=dict(snap["baseline"], gain=1.0))
    for call in (lambda: undtcal.validate(bad, lab["manifest"]), lambda: undtcal.publish(bad, v)):
        with pytest.raises(ValueError, match="SHA-256"):
            call()
    assert undtcal.publish(snap)["identity"]["status"] == "research_only"
    doc["material"]["modes"]["L"]["reusable"] = True                             # apparent_only 的衰减想入材料库（节哈希也跟着不符）
    assert len(undtcal.check_undtcal(doc)) == 2


def test_grain_eta_of_another_batch_is_apparent_only_unless_s_cal_and_its_attenuation_are_independent(lab):
    # 另一批材料 B：p1、p2 两个母材位置改记成 B，同一块平板的底波另记成 B 的重耦合（单次底波绝对法）；系统在 lab-steel 的参考孔上标。
    # B 上没有参考孔，η = η0·P_stable / P̄_sim（A_exp ≡ A_sim），P̄_sim 按 S_cal 的绝对幅值和 B 自己的衰减正演：
    # lab-steel 的衰减只有单板多次回波（表观值）时 S_cal 吃进了它的误差，η 只能是表观值（旧版照样 identified）；
    # 给 lab-steel 的底波一个独立表征的界面，S_cal 和 B 的衰减都独立，η 照旧 identified；B 只耦合一次（衰减是表观值）时 η 也是表观值
    m = json.loads(lab["manifest"].read_text(encoding="utf-8"))
    m["setup"]["target_material_id"] = "B"
    m["materials"].append(dict(m["materials"][0], material_id="B", batch="heat-B"))
    for g in m["acquisition_groups"]:
        g["material_id"] = "B" if g["group_id"] in ("p1", "p2") else g["material_id"]
    m["observations"] = [o for o in m["observations"] if o["observation_id"] != "o-bg0"]       # 参考材料不标 η：省一次晶粒正演
    bw = next(r for r in m["records"] if r["group_id"] == "bw")
    for k in range(2):
        m["acquisition_groups"].append(dict(group_id=f"bwB{k}", specimen_id="plate-B", material_id="B", mount_id=f"m-bwB{k}", position_id="bw"))
        m["records"].append(dict(bw, record_id=f"bwB{k}_0", group_id=f"bwB{k}"))
        m["observations"].append(dict(observation_id=f"o-bwB{k}", feature_id="plate-B-bw", role="attenuation", split="fit", group_id=f"bwB{k}",
                                      feature=dict(kind="backwall", thickness_m=T_LAB, orders=[1]), **(dict(repeat="remount") if k else {})))

    def run(name, interface=False, couplings=2):
        d = copy.deepcopy(m)
        if interface:
            next(o for o in d["observations"] if o["observation_id"] == "o-bw")["feature"]["interface"] = dict(f_hz=[0.0, FS / 2], r_abs=[1.0, 1.0])
        d["observations"] = [o for o in d["observations"] if o["observation_id"] not in [f"o-bwB{k}" for k in range(couplings, 2)]]
        man = lab["manifest"].with_name(name)
        man.write_text(json.dumps(d, ensure_ascii=False), encoding="utf-8")
        snap = undtcal.fit(man)[0]
        doc = undtcal.publish(snap)
        assert not undtcal.schema_errors(doc, undtcal.load_schema("undtcal")) and not undtcal.check_undtcal(doc)
        B = snap["materials"]["B"]
        return snap["system"]["reference"]["attenuation"]["independent"], B["attenuation"][0]["status"], B["grain"], doc["material"]

    ind, att, g, mb = run("two-batch.undtset.json")
    assert (ind, att, g["status"]) == (False, "apparent_only", "apparent_only") and g["eta"] > 0 and g["eta_ci"] is not None
    e = mb["eta_eff_per_m"]                                     # 照样按这个值回放这批材料，只是不当可复用的材料参数
    assert (e["status"], e["source"]) == ("apparent_only", "fit") and e["estimate"] == e["value_used"] == g["eta"] and mb["status"] == "apparent_only"
    ind, att, g, mb = run("two-batch-interface.undtset.json", interface=True)
    assert (ind, att, g["status"], mb["eta_eff_per_m"]["status"]) == (True, "identified", "identified", "identified")
    ind, att, g, mb = run("two-batch-one-coupling.undtset.json", interface=True, couplings=1)
    assert (ind, att, g["status"], mb["eta_eff_per_m"]["status"]) == (True, "apparent_only", "apparent_only", "apparent_only")
