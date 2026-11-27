"""实验标定（undt.expcal、undt.pastudio）的闭环自检：合成“污染实测” → 写成 PaStudio 文件 → 读回 → 标定 → 和真值比。

生成数据和拟合用同一个正演模型，所以这里验证的是算法、推导和代码通路（增益换算、扣除项、统计量），不说明模型与真机相符。
污染：未知增益（+18 / −6 / 0 / +6 dB）、幅度 ±30 % 起伏 + 相位失真的未知系统函数、ADC 零漂、坏道、强混响、int16 量化。
"""
import struct
from dataclasses import fields, replace

import numpy as np
import pytest

from undt.calib import (FlawShot, calibrate_environment, fit_attenuation_backwall, fit_attenuation_flaws,
                        fit_electronic_noise, fit_grain_noise, r_loaded, sscan_noise_power, tfm_noise_power)
from undt.data import FMCData, load_pastudio
from undt.expcal import _grid, _span, backwall_fmc
from undt.forward import simulate_fmc
from undt.imaging import _fc, _hilbert_spec, exit_point, sscan, sscan_geometry, tfm, tof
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


def write_pastudio_npy(path, counts, fs, t0, time_zero=0.0, probe=None, mode="ctfm", binary=False):
    """counts (发射, 接收, 采样) int16 → PaStudio .npy（或 .bin）+ 同名 .txt 文本头（PwFile.Header 的字段）。"""
    shots, rx, ns = counts.shape
    data = np.ascontiguousarray(counts.transpose(1, 0, 2))
    data.tofile(path) if binary else np.save(path, data)
    lines = ["# 平面波数据，PaStudio 写。数组按 C 顺序 [接收阵元][角度][采样]，小端", "format_version=1",
             f"scan_kind={'wedge_ctfm' if mode == 'ctfm_wedge' else 'contact_ctfm'}", f"data={path.name}", "dtype=int16",
             f"rx={rx}", f"angles={shots}", f"samples={ns}", f"fs_hz={fs!r}", f"t0_s={t0!r}", f"dt_s={1 / fs!r}", "bit_size=Bits16",
             "fmc=1", "seq=3", "time=2026-11-27T08:00:00", "hardware=OEMPAmax", "serial=X", "simulated=1",
             f"wedge_angle_deg={probe.wedge_deg if probe else 0.0!r}", "wedge_c=2330.0", f"pitch_m={probe.pitch if probe else 1e-3!r}",
             "tx_first=0", "tx_count=1", f"time_zero_s={time_zero!r}", f"mode={mode}", "tfm_step=1", "c_l=5920.0"]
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
    # 不是单阵元全矩阵的都报错
    for kw in (dict(is_fmc=0), dict(scan_kind="pwi"), dict(tx_count=2)):
        write_pastudio_mat(tmp_path / "x.mat", sig, FS, 0.0, probe, REXOLITE, part, 0.04, **kw)
        with pytest.raises(ValueError):
            load_pastudio(str(tmp_path / "x.mat"))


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
CRACK = Crack((10e-3, 10e-3), 3e-3, -45.0)       # 斜 45°、法向对着孔径：回波比参考孔高 8 dB，比框里的散斑高 30 dB
ROIS = [(-9e-3, 4e-3, 4e-3, 14e-3), (-9e-3, 4e-3, 15e-3, 26e-3)]   # 探头正下方：散斑单元小（一帧两框约 160 个）
GRAINS = (-22e-3, 20e-3), (1e-3, 29e-3)          # 盖住 ROI 外扩 10 mm（PSF 拖尾）和两个缺陷
ETA, ALPHA = 0.05, 0.02


def _counts(x, gain_db, k):
    return np.clip(np.round(x * 10 ** (gain_db / 20) * k), -32768, 32767).astype(np.int16)


@pytest.fixture(scope="module")
def lab(tmp_path_factory):
    """真值实验室：16 阵元 5 MHz 接触式纵波、钢 α_L = 0.02 dB/mm（n = 2）、η = 0.05、未知系统函数。
    各次采集写成 PaStudio .npy + .txt（int16，满刻度内）再读回：对空 +18 dB；平底 −6 dB；η 试块 0 dB 三个位置（一个有参考孔）；
    验证位置 +6 dB（新的斜裂纹）。电子噪声定在图像域约为晶粒散斑的一半（显著但没淹没）。"""
    d = tmp_path_factory.mktemp("pastudio")
    rng, st, truth = np.random.default_rng(11), distorted(CONTACT), replace(NOM, att_l=ALPHA)
    gr = lambda s: speckle_grains(truth, *GRAINS, ETA, "L", seed=s, per_cell=2)
    frames = [simulate_fmc(st, None, truth, None, [REF], "L", FS, N_T, grains=gr(101))] + \
             [simulate_fmc(st, None, truth, None, [], "L", FS, N_T, grains=gr(s)) for s in (102, 103)]
    crack = simulate_fmc(st, None, truth, None, [CRACK], "L", FS, N_T)
    val = crack + simulate_fmc(st, None, truth, None, [], "L", FS, N_T, grains=gr(104))
    tau = np.hstack([tof(CONTACT, None, NOM, _grid(*r, 0.25e-3), "L") for r in ROIS])
    p_g = np.mean(tfm(frames[1], FS, tau) ** 2)
    sig = np.sqrt(0.5 * p_g / tfm_noise_power(tau, N_T, FS, 0.0, _fc(_hilbert_spec(frames[0]), FS)).mean())
    k = 4.0 / sig                                                                # 0 dB 下噪声约 4 LSB
    shots = dict(air=(air_shot(CONTACT, sig, 2500, rng), 18.0),
                 backwall=(backwall_fmc(st, None, truth, T_LAB, "L", FS, 640, 0.0, (1, 2)), -6.0),
                 ref=(frames[0], 0.0), bg1=(frames[1], 0.0), bg2=(frames[2], 0.0), val=(val, 6.0))
    out = {}
    for name, (x, g) in shots.items():
        c = _counts(x + (0 if name == "air" else sig * rng.standard_normal(x.shape)), g, k)
        assert np.abs(c).max() < 32000                                           # 没削波
        write_pastudio_npy(d / f"{name}.npy", c, FS, 0.0)
        out[name] = load_pastudio(str(d / f"{name}.npy"), gain_db=g)
    env = calibrate_environment(CONTACT, None, NOM, "L", air=out["air"], backwall=dict(fmc=out["backwall"], T=T_LAB),
                                ref=(out["ref"], REF), grain=dict(fmc=out["ref"], ref_flaw=REF, noise_roi=ROIS, T=T_LAB,
                                                                   background=[out["bg1"], out["bg2"]], seeds=(0, 1, 2, 3),
                                                                   step=0.25e-3))
    return dict(out, sig=sig * k, k=k, crack=crack * k, env=env, truth=truth, st=st)


def test_grain_eta_with_electronic_noise_subtracted_and_noise_dominated(lab):
    part, probe, noise_rms, eta, rep = lab["env"]
    g = rep.grain
    assert abs(eta / ETA - 1) < 0.15 and g.eta_ci[0] < ETA < g.eta_ci[1] and not g.noise_dominated
    assert 1 < g.snr_grain_vs_elec_db < 6                                       # 电子噪声显著：图像域约为散斑的一半
    kw = dict(probe=probe, wedge=None, part=part, T=T_LAB, ref_flaw=REF, noise_roi=ROIS, mode="L", seeds=(0, 1, 2, 3),
              step=0.25e-3, model=g.model, background=[lab["bg1"], lab["bg2"]])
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
    # 单帧散斑本身起伏 ±0.5 dB（1σ）：换 10 组真值种子实测 η 误差 −2.4 % ± 5.0 %（最大 12 %）、背景差最大 1.03 dB、
    # 波形相关 ≥ 0.9966、幅值差 ≤ 0.17 dB、α ≤ 2.8 %、噪声 ≤ 0.4 %；这里种子 0 的背景差 −0.13 dB
    taus = [tof(probe, None, part, _grid(*r, 0.25e-3), "L") for r in ROIS]
    n = np.array([t.shape[1] for t in taus])
    fc = _fc(_hilbert_spec(meas - meas.mean(-1, keepdims=True)), FS)
    pred = (eta * rep.grain.model["p_sim"].mean(0)
            + np.array([tfm_noise_power(t, N_T, FS, t0, fc, noise_rms).mean() + np.mean(tfm(model, FS, t, t0=t0) ** 2) for t in taus]))
    got = np.array([np.mean(tfm(meas - meas.mean(-1, keepdims=True), FS, t, t0=t0) ** 2) for t in taus])
    assert abs(10 * np.log10((n * got).sum() / (n * pred).sum())) < 1.5
