"""计算引擎（undt.engine）：截面取缺陷、平移不变缓存、扇扫重采样、采集窗、采样率、缓存键、散斑连续性；
以及 python -m undt 的接口契约（docs/引擎接口协议.md）。"""
import json
import subprocess
import sys
import time
from pathlib import Path

import numpy as np
import pytest

from undt.__main__ import main
from undt.engine import Engine, backwall_combos, cal_late, flaw_views, run, section_flaws
from undt.forward import _band, simulate_fmc, split_flaw
from undt.imaging import sscan, sscan_grid, tfm, tfm_views, tof, tof_path
from undt.physics import exit_point, focal_law
from undt.materials import REXOLITE, STEEL, speckle_grains
from undt.probe import CalibratedProbe, WedgeArray
from undt.scatter import SDH, Crack, DiscFBH, Pore

T = 19.05e-3


def test_all_modes_switch_is_reciprocal_removes_the_l_ghost_and_has_bounded_cost():
    probe = WedgeArray(n_el=8, x_center=-25e-3)
    # 裂纹先按固定块数分好：自动块数随视图里最慢的波型变，逐视图单算与合并算的块会不同（线性性核对要同一组散射体）
    fl = split_flaw(Crack((2e-3, 12e-3), 3e-3, 120.0, n_pts=40, tip_diffraction=True), probe, 1.0, m=2) + [SDH((-6e-3, 9e-3), 1e-3)]
    fmc = lambda am: simulate_fmc(probe, REXOLITE, STEEL, T, fl, "T", 25e6, 1536, views=flaw_views("T", am),
                                  include_backwall=backwall_combos("T", am))
    cost = {}
    for am in (True, False):
        fmc(am)
        tic = time.perf_counter()
        rf = fmc(am)
        cost[am] = time.perf_counter() - tic
        assert np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max())   # 两种模式都严格互易
    assert cost[True] < 8 * cost[False] + 0.2, cost                                # 全波型 36 视图合并成 3 次面元积分
    # 合并视图的正演是线性的：部分视图（含重复）一起算 = 逐个视图算再相加。核对按波型分组、块掩码、计次
    part = flaw_views("T", True)[::5] + [("LT", "T")]
    one = lambda v: simulate_fmc(probe, REXOLITE, STEEL, T, fl, "T", 25e6, 1536, views=[v])
    ref = sum(one(v) for v in part)
    got = simulate_fmc(probe, REXOLITE, STEEL, T, fl, "T", 25e6, 1536, views=part)
    assert np.allclose(got, ref, rtol=1e-9, atol=1e-11 * np.abs(ref).max())
    # 纯单波型去掉底面纵波鬼像：横波 TFM 里探头正下方深 T·cT/cL 处的亮点
    e, z_ghost = Engine(), T * STEEL.ct / STEEL.cl
    job = dict(mode="tfm", probe=dict(n_el=8, x_center=-25e-3), part=dict(material="carbon_steel", T=T, speckle="none"),
               grid=dict(x=[-30e-3, -20e-3], z=[z_ghost - 3e-3, z_ghost + 3e-3], step=0.5e-3))
    ghost, clean = (e.compute(dict(job, all_modes=am))["image"].max() for am in (True, False))
    assert 20 * np.log10(ghost / clean) > 20
    try:
        e.compute(dict(job, all_modes="yes"))
        raise AssertionError("all_modes 不是布尔值没有报错")
    except ValueError:
        pass


def test_section_flaws_validates_all_then_keeps_point_flaws_at_true_size():
    specs = [dict(id="a", type="pore", center=[0.0, 5e-3], y_center=0.1, radius=1e-3),
             dict(id="b", type="crack", center=[1e-3, 8e-3], length=2e-3, angle_deg=30.0, y=[0.05, 0.2]),
             dict(id="c", type="sdh", center=[2e-3, 9e-3], radius=1e-3, y=[0.3, 0.4]),
             dict(id="d", type="fbh", center=[0.0, 6e-3], diameter=2e-3, y_center=0.2)]
    fl, ids = section_flaws(specs, 0.1006, 1e-4)
    # 点状缺陷总是参与正演、用真实尺寸（不再切出退化的截面圆）；截面内列表按 |Δy| < 半径（fbh 为直径的一半）
    assert ids == ["a", "b"] and [type(f) for f in fl] == [Pore, Crack, DiscFBH]
    assert fl[0].radius == 1e-3 and fl[1].n_pts == 20
    assert section_flaws(specs, 0.35, 1e-4)[1] == ["c"] and section_flaws(specs, 0.2, 1e-4)[1] == ["b", "d"]
    for bad, word in ((dict(specs[2], radus=1e-3), "radus"),            # 截面外的缺陷也要先校验
                      (dict(specs[2], radius=0.0), "radius"), (dict(specs[0], y=[0, 1]), "未知字段"),
                      (dict(type="pore", center=[0.0, 5e-3], radius=1e-3), "y_center")):
        with pytest.raises(ValueError, match=word):
            section_flaws(specs + [bad], 0.1, 1e-4)
    # 球孔与截面恰好相切（球心 y = 10 mm、r = 1 mm、截面 y = 11 mm）：旧版截出 4e-11 m 的圆、SDH 全 NaN；现在按真实半径算，有限
    job = dict(mode="tfm", probe=dict(n_el=4, x_center=-20e-3, y=0.011, elevation=10e-3),
               part=dict(material="carbon_steel", T=10e-3, speckle="none"), backwall=False, all_modes=False,
               flaws=[dict(type="pore", center=[-5e-3, 5e-3], y_center=0.010, radius=1e-3)],
               grid=dict(x=[-8e-3, -2e-3], z=[3e-3, 7e-3], step=0.5e-3))
    r = Engine().compute(job)
    assert np.isfinite(r["image"]).all() and r["envelope_peak"]["value"] > 0
    with pytest.raises(ValueError, match="elevation"):                  # 纯 2D 没有出平面声场，点状缺陷算不了
        Engine().compute(dict(job, probe=dict(job["probe"], elevation=0.0)))


def test_translation_invariant_caches_match_direct_computation():
    # 平板：探头平移 = 散射体反向平移。相对探头的走时表插值 vs 直接 Fermat；晶粒缓存表（在别的探头位置建）vs 不缓存
    probe, e = WedgeArray(x_center=-31.37e-3), Engine()
    rng = np.random.default_rng(0)
    pts = np.c_[rng.uniform(-50e-3, 30e-3, 2000), rng.uniform(0.2e-3, T, 2000)]
    for path, TT in (("T", None), ("TT", T)):
        assert np.abs(e._tau(probe, REXOLITE, STEEL, path, TT, pts) - tof_path(probe, REXOLITE, STEEL, pts, path, TT)).max() < 1e-9
    g = speckle_grains(STEEL, (-40e-3, -5e-3), (0.0, T), "medium", seed=3)
    cache = {}
    simulate_fmc(WedgeArray(x_center=-20e-3), REXOLITE, STEEL, T, [], "T", 25e6, 1024, grains=g, cache=cache)
    a = simulate_fmc(probe, REXOLITE, STEEL, T, [], "T", 25e6, 1024, grains=g)
    b = simulate_fmc(probe, REXOLITE, STEEL, T, [], "T", 25e6, 1024, grains=g, cache=cache)
    assert np.linalg.norm(a - b) < 0.12 * np.linalg.norm(a)                 # 两种网格插值的差（偏移符号错会到 ~140%）
    assert abs(10 * np.log10(np.sum(b ** 2) / np.sum(a ** 2))) < 0.2


def test_sscan_grid_puts_the_hole_where_it_is_and_masks_outside_the_sector():
    probe, fs = WedgeArray(x_center=-30e-3), 25e6
    rf = simulate_fmc(probe, REXOLITE, STEEL, None, [SDH((-2e-3, 12e-3), 1e-3)], "T", fs, 1024, t0=8e-6)
    angles = np.arange(40, 71, 1.0)
    _, Zs, s = sscan(rf, fs, probe, REXOLITE, STEEL, angles, "T", 15e-3, 2 * T, 400, t0=8e-6)
    xg, zg = np.arange(-40e-3, 20e-3, 0.2e-3), np.arange(0.2e-3, 2 * T, 0.2e-3)
    img = sscan_grid(s, angles, Zs[0], probe, REXOLITE, STEEL, xg, zg)
    iz, ix = np.unravel_index(np.nanargmax(img), img.shape)
    assert np.hypot(xg[ix] + 2e-3, zg[iz] - 11e-3) < 1e-3                  # 孔的近侧表面（中心上方约一个半径）
    assert np.isnan(img[0, 0]) and np.isnan(img[0, -1]) and np.isfinite(img[iz, ix])   # 近表面两侧都在扇区外
    assert 0.89 < np.nanmax(img) / s.max() <= 1.0     # 1° 角度间隔的双线性重采样在峰顶损失 < 1 dB（此例 0.55 dB），不会放大
    pts = np.c_[np.linspace(-6e-3, 2e-3, 50), np.full(50, 12e-3)]
    ta, tb = tof_path(probe, REXOLITE, STEEL, pts, "T"), tof_path(probe, REXOLITE, STEEL, pts, "TT", T)
    got = tfm_views(rf, fs, [(ta, ta), (ta, tb)], t0=8e-6)                 # 多视图共用一次解析信号，结果与逐个 tfm 相同
    assert np.allclose(got[0], tfm(rf, fs, ta, t0=8e-6)) and np.allclose(got[1], tfm(rf, fs, ta, t0=8e-6, tau_rx=tb))


JOB = dict(id="契约-1", mode="sscan", display="rf", probe=dict(n_el=8, x_center=-30e-3, y=0.1),
           part=dict(material="carbon_steel", T=T, speckle="low"),
           flaws=[dict(id="孔", type="sdh", center=[-5e-3, 10e-3], radius=1e-3, y=[0.0, 0.2]),
                  dict(id="别的截面", type="sdh", center=[0.0, 5e-3], radius=1e-3, y=[0.3, 0.4])],
           grid=dict(x=[-35e-3, 5e-3], z=[0.5e-3, 2 * T], step=0.5e-3), sscan=dict(angles=[40, 70, 2], focus_depth=12e-3),
           ascan_angle=60.0, point=[-5e-3, 10e-3])


def test_run_writes_result_json_and_little_endian_float32_bins(tmp_path):
    e = Engine()                                                            # 同一引擎：后两次只换取点 / 显示方式，FMC 命中缓存
    r = run(JOB, tmp_path, e)
    assert json.loads((tmp_path / "result.json").read_text(encoding="utf-8")) == json.loads(json.dumps(r))
    assert r["ok"] and r["id"] == "契约-1" and r["kind"] == "rf" and r["flaws_in_section"] == ["孔"]
    im = r["image"]
    assert (im["dtype"], im["byte_order"], im["order"]) == ("float32", "little", "row-major")
    raw = Path(im["file"]).read_bytes()
    assert len(raw) == 4 * np.prod(im["shape"])
    img = np.frombuffer(raw, "<f4").reshape(im["shape"])                    # C#：Buffer.BlockCopy 到 float[]，按行（z）读
    nz, nx = im["shape"]
    assert (im["x"]["n"], im["z"]["n"]) == (nx, nz) and np.isclose(im["x"]["start"], -35e-3) and np.isclose(im["z"]["step"], 0.5e-3)
    assert im["has_nan"] and np.isnan(img[0, 0]) and np.isclose(np.nanmax(np.abs(img)), im["max_abs"], rtol=1e-6)
    p = r["point"]
    assert np.isclose(img[p["iz"], p["ix"]], p["value"], rtol=1e-6)
    out = run(dict(JOB, point=[-30e-3, 2e-3]), tmp_path, e)["point"]           # 扇区外：value = null，像素是 NaN
    assert out["value"] is None and np.isnan(img[out["iz"], out["ix"]])
    assert r["protocol"] == 3 and r["t0"] == 0.0 and r["fs"] == 25e6 and r["n_t"] % 512 == 0 and r["fmc_peak"] > 0
    # 两个峰都能用导出的数组复核：display_peak 来自本帧 RF 的 |实部|，envelope_peak 来自同一场景包络显示导出的数组
    dp, ep = r["display_peak"], r["envelope_peak"]
    iz, ix = np.unravel_index(np.nanargmax(np.abs(img)), img.shape)
    assert (dp["iz"], dp["ix"]) == (iz, ix) and np.isclose(dp["value"], abs(img[iz, ix]), rtol=1e-6)
    assert np.isclose(dp["x"], im["x"]["start"] + ix * im["x"]["step"]) and np.isclose(dp["value"], im["max_abs"], rtol=1e-6)
    env = run(dict(JOB, display="envelope"), tmp_path / "env", e)
    e_img = np.fromfile(env["image"]["file"], "<f4").reshape(env["image"]["shape"])
    iz, ix = np.unravel_index(np.nanargmax(e_img), e_img.shape)
    assert (ep["iz"], ep["ix"]) == (iz, ix) and np.isclose(ep["value"], e_img[iz, ix], rtol=1e-6) and env["envelope_peak"] == ep
    assert ep["leg"] in ("direct", "skip") and 0 < ep["z_real"] <= T and ep["value"] >= dp["value"]
    a = np.fromfile(r["ascan"]["file"], "<f4").reshape(r["ascan"]["shape"])
    assert r["ascan"]["rows"] == ["rf", "envelope"] and np.all(a[1] >= np.abs(a[0]) - 1e-6 * a[1].max())
    ray, zs = r["ascan"]["ray"], r["image"]["z"]["start"] + np.arange(r["image"]["z"]["n"]) * r["image"]["z"]["step"]
    pr = WedgeArray(n_el=8, x_center=-30e-3)
    assert np.isclose(ray["exit_x"], exit_point(pr, REXOLITE, STEEL, 60.0, "T")) and np.isclose(ray["tan"], np.tan(np.pi / 3))
    assert len(ray["t"]) == len(zs) and np.all(np.diff(ray["t"]) > 0)              # 沿声线越深越晚
    dl = focal_law(pr, REXOLITE, STEEL, 60.0, "T", 12e-3)                             # 与 sscan 逐点取样同一公式 2·min_i(δ_i + τ_i)
    for k in (5, len(zs) // 2, len(zs) - 1):
        p = np.array([[ray["exit_x"] + zs[k] * ray["tan"], zs[k]]])
        assert np.isclose(ray["t"][k], 2 * (dl[:, None] + tof_path(pr, REXOLITE, STEEL, p, "T")).min(), rtol=1e-9)
    assert r["angles"] == dict(start=40.0, stop=70.0, step=2.0) and r["timing_ms"]["total"] > 0


def test_cli_run_reports_bad_jobs_in_result_json(tmp_path):
    bad = dict(JOB, probe=dict(JOB["probe"], n_elements=8))                 # 拼错的字段必须报出来，不能静默忽略
    (tmp_path / "job.json").write_text(json.dumps(bad), encoding="utf-8")
    assert main(["run", str(tmp_path / "job.json"), "-o", str(tmp_path / "out")]) == 1
    r = json.loads((tmp_path / "out" / "result.json").read_text(encoding="utf-8"))
    assert r["ok"] is False and "n_elements" in r["error"] and r["id"] == "契约-1"
    for typo in (dict(JOB, part=dict(JOB["part"], rougness=1e-5)), dict(JOB, gird=JOB["grid"]), dict(JOB, snr_db=40)):
        try:
            Engine().compute(typo)
            raise AssertionError("拼错的字段没有报错")
        except ValueError as e:
            assert "rougness" in str(e) or "gird" in str(e) or "snr_db" in str(e)   # 协议 2：snr_db 换成 noise_rms
    # JSON 的 NaN / Infinity 拒收，失败结果仍带本次 id；dict 输入同样逐值检查
    (tmp_path / "nan.json").write_text(json.dumps(JOB)[:-1] + ', "fs": NaN}', encoding="utf-8")
    assert main(["run", str(tmp_path / "nan.json"), "-o", str(tmp_path / "out")]) == 1
    r = json.loads((tmp_path / "out" / "result.json").read_text(encoding="utf-8"))
    assert r["ok"] is False and r["id"] == "契约-1" and "fs" in r["error"] and "NaN" in r["error"]
    with pytest.raises(ValueError, match=r"probe\.y"):
        Engine().compute(dict(JOB, probe=dict(JOB["probe"], y=float("inf"))))


def test_serve_answers_line_by_line_and_survives_bad_requests(tmp_path):
    p = subprocess.Popen([sys.executable, "-m", "undt", "serve", "-o", str(tmp_path), "--no-warmup"],
                         cwd=Path(__file__).resolve().parents[1], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         stderr=subprocess.DEVNULL)
    job = dict(JOB, mode="multiview_tfm", display="envelope", id=7, grid=dict(JOB["grid"], step=1e-3))
    fixed = tmp_path / "固定目录"
    out, _ = p.communicate(("\ufeff" + json.dumps(job, ensure_ascii=False) + "\n\nnot json\n"   # 行首 BOM（.NET Framework 的 StandardInput 会写）要忽略
                            + json.dumps(dict(job, mode="bscan", id=8)) + "\n"
                            + json.dumps(dict(job, id=9, out_dir=str(fixed))) + "\n"
                            + json.dumps(dict(job, id=10, out_dir=str(fixed)))[:-1] + ', "fs": Infinity}\n'
                            + '{"cmd": "quit"}\n').encode("utf-8"), timeout=60)
    assert p.returncode == 0
    lines = out.decode("ascii").splitlines()                                # stdout 只有协议行，且全是 ASCII
    ready, ok, bad_json, bad_mode, ok9, bad_inf = (json.loads(s) for s in lines)
    assert ready["ready"] and ready["protocol"] == 3
    session = Path(ready["out_dir"])                                        # 本进程独占的会话子目录，退出时删除
    assert session.parent == tmp_path.resolve() and not session.exists()
    assert ok["ok"] and ok["id"] == 7 and ok["kind"] == "envelope" and Path(ok["image"]["file"]).parent == session
    assert ok["image"]["has_nan"]                                            # 多视图只在真实深度 z ≤ T 有值
    assert bad_json["ok"] is False and "JSONDecodeError" in bad_json["error"]
    assert bad_mode["ok"] is False and bad_mode["id"] == 8 and "bscan" in bad_mode["error"]
    assert ok9["ok"] and bad_inf["ok"] is False and bad_inf["id"] == 10 and "Infinity" in bad_inf["error"]
    assert json.loads((fixed / "result.json").read_text(encoding="utf-8")) == bad_inf   # 失败也落盘，不留上一帧的 ok = true


def test_acquisition_window_keeps_deep_backwall_out_of_the_shallow_image():
    # 64 mm 无缺陷钢板、接触式纵波、开底面回波、只看浅层（x ±2 mm、z 1–6 mm）：旧版按网格估窗只取 512 点（20.48 μs），
    # 21.7 μs 的底面回波在频域合成里折返到 ~3.5 mm 深，成了假缺陷。窗按全部启用声路定后与超长窗参考逐像素一致
    job = dict(mode="tfm", wedge=None, wave="L", probe=dict(n_el=8, wedge_deg=0.0, height=0.0, x_center=0.0),
               part=dict(material="carbon_steel", T=64e-3, speckle="none"), grid=dict(x=[-2e-3, 2e-3], z=[1e-3, 6e-3], step=0.25e-3))
    r = Engine().compute(job)
    probe = WedgeArray(n_el=8, wedge_deg=0.0, height=0.0, x_center=0.0)
    X, Z = np.meshgrid(r["x"], r["z"])
    tau = tof(probe, None, STEEL, np.c_[X.ravel(), Z.ravel()], "L")
    img = lambda n_t: tfm(simulate_fmc(probe, None, STEEL, 64e-3, [], "L", 25e6, n_t, include_backwall=True), 25e6, tau).reshape(X.shape)
    wrapped, ref = img(512), img(8192)
    assert r["n_t"] * 40e-9 > 2 * 64e-3 / STEEL.cl and r["n_t"] % 512 == 0
    assert r["image"].max() < 1e-4 * wrapped.max() and np.abs(r["image"] - ref).max() < 1e-4 * wrapped.max()   # 实测 9e-6、3.5e-6


def test_offplane_point_flaw_echo_stays_inside_the_window():
    # 600 mm 板、接触式 5 MHz 纵波、气孔深 597 mm、离面 200 mm：点目标因子的出平面 Fresnel 延时两程约 11 μs。旧窗尾只按面内走时
    # （自动 t0 199.28 μs、512 点 = 13.1 μs），214.69 μs 的回波折返到 201.56 μs；加上 (|Δy| + H/2)²/(2Σrc) 后 1024 点，与 4 倍长窗同峰
    pj = dict(n_el=16, x_center=0.0, wedge_deg=0.0, height=0.0, elevation=10e-3, f0=5e6)
    job = dict(mode="tfm", wedge=None, wave="L", all_modes=False, backwall=False, t0=-1, probe=dict(pj, y=0.22),
               part=dict(material="carbon_steel", T=0.6, speckle="none"), grid=dict(x=[-0.03, 0.03], z=[0.59, 0.6], step=1e-3),
               flaws=[dict(type="pore", center=[0.0, 0.597], radius=1e-3, y_center=0.42)])
    e = Engine()
    r = e.compute(job)
    long = simulate_fmc(WedgeArray(**pj), None, STEEL, 0.6, [Pore((0.0, 0.597), 1e-3, 0.42)], "L", r["fs"], 4 * r["n_t"],
                        t0=r["t0"], views=flaw_views("L", False, True), y=0.22)
    peak = lambda rf: r["t0"] + np.abs(rf).max((0, 1)).argmax() / r["fs"]
    assert r["n_t"] == 1024 and abs(peak(e._fmc[1]) - 214.69e-6) < 0.05e-6 and peak(e._fmc[1]) == peak(long)
    assert np.abs(e._fmc[1] - long[..., :r["n_t"]]).max() < 1e-3 * np.abs(long).max()


def test_auto_t0_keeps_the_wedge_reverb():
    # 100 mm 板、15 mm 楔块、开楔块混响、无缺陷：旧版自动 t0 只按底面（40.24 μs），混响（各收发对从楔块界面回波 t_ij 起、5 μs 衰减）
    # 整段在窗外。z_first 计入界面 0 后 t0 = 2·h_min/c_楔块 − 前沿（6.36 μs），最早的 t_ij 也在窗内，+20 dB 的混响主峰照常是 FMC 峰
    job = dict(mode="tfm", probe=dict(n_el=16, x_center=-0.03), part=dict(material="carbon_steel", T=0.1, speckle="none"),
               all_modes=False, wedge_reverb_db=20.0, t0=-1, grid=dict(x=[-0.04, -0.02], z=[1e-3, 10e-3], step=0.5e-3))
    e = Engine()
    r = e.compute(job)
    el = WedgeArray(n_el=16, x_center=-0.03).elements()
    t_ij = np.hypot(el[:, None, 0] - el[None, :, 0], el[:, None, 1] + el[None, :, 1]) / REXOLITE.cl
    peak = r["t0"] + np.abs(e._fmc[1]).max((0, 1)).argmax() / r["fs"]
    assert 0 < r["t0"] < t_ij.min() - 2e-6 and t_ij.min() <= peak < t_ij.max() + 10e-6


def test_sample_rate_follows_the_probe_band():
    # 20 MHz、带宽 0.1 的探头：作业不给 fs 时按带上限自动取（93 MHz），谱峰在 20 MHz；给了不够的 fs 报出需要的最低值
    lossless = dict(rho=7850.0, cl=5900.0, ct=3230.0)
    job = dict(mode="tfm", wedge=None, wave="L", probe=dict(n_el=2, f0=20e6, bw=0.1, wedge_deg=0.0, height=0.0, x_center=0.0),
               part=dict(material=lossless, T=10e-3), backwall=False, all_modes=False, grid=dict(x=[-1e-3, 1e-3], z=[3e-3, 6e-3], step=0.25e-3),
               flaws=[dict(type="sdh", center=[0.0, 5e-3], radius=0.5e-3, y=[-1, 1])])
    e = Engine()
    r = e.compute(job)
    rf = e._fmc[1]
    f = np.fft.rfftfreq(rf.shape[-1], 1 / r["fs"])[np.abs(np.fft.rfft(rf, axis=-1)).sum((0, 1)).argmax()]
    assert r["fs"] == 93e6 and abs(f - 20e6) < 0.5e6
    with pytest.raises(ValueError, match="46.3"):                       # 2·f_hi = 46.32 MHz
        e.compute(dict(job, fs=25e6))
    assert Engine().compute(dict(job, probe=dict(job["probe"], f0=2.25e6, bw=0.6)))["fs"] == 25e6   # 常规探头仍是 25 MHz


def test_caches_key_on_full_material_and_full_geometry():
    # 声场快照只改横波衰减（声速不变）；FMC 改 510 顶点折线中间 220 个点（NumPy repr 截断后不变）：暖缓存 == 新引擎冷算
    soft = dict(rho=7850.0, cl=5900.0, ct=3230.0, att_l=0.01, att_t=0.03, att_n=2.0)
    beam = dict(mode="beam_field", probe=dict(n_el=4, x_center=-20e-3), part=dict(material=soft, T=10e-3), ascan_angle=55.0,
                time=12e-6, grid=dict(x=[-20e-3, 0.0], z=[1e-3, 10e-3], step=1e-3))
    e = Engine()
    e.compute(beam)
    lossy = dict(beam, part=dict(material=dict(soft, att_t=1.0), T=10e-3))
    assert np.array_equal(e.compute(lossy)["image"], Engine().compute(lossy)["image"])
    xs = np.linspace(-9e-3, -1e-3, 510)
    v = np.c_[xs, 6e-3 + 0.4e-3 * np.sin(xs * 900)]
    w = v.copy()
    w[145:365, 1] += 0.3e-3
    job = dict(mode="tfm", probe=dict(n_el=4, x_center=-25e-3), part=dict(material="carbon_steel", T=10e-3, speckle="none"),
               backwall=False, all_modes=False, grid=dict(x=[-12e-3, 2e-3], z=[3e-3, 9e-3], step=0.5e-3),
               flaws=[dict(type="polyline", vertices=v.tolist(), y=[-1, 1])])
    e.compute(job)
    moved = dict(job, flaws=[dict(job["flaws"][0], vertices=w.tolist())])
    assert np.array_equal(e.compute(moved)["image"], Engine().compute(moved)["image"])


def test_speckle_is_fixed_in_the_part_and_continuous_across_tiles():
    # 网格跟着探头走，晶粒区左端 (x0 − 5 mm) 恰在 10 mm 瓦片边界两侧 0.5 nm；截面 y 跨 4 mm 瓦片（y − 2 mm）两侧 0.5 nm。
    # 旧版：条带集合突变（相关 0.91）、y 按 0.1 mm 取整换种子（相关 0.13）；现在晶粒固定在三维工件里、边缘 sin²/cos² 收放（实测 1 − 3e-11）
    job = lambda xc, y: dict(mode="tfm", probe=dict(n_el=8, x_center=xc - 30e-3, y=y),
                             part=dict(material="carbon_steel", T=T, speckle="medium"), backwall=False, all_modes=False,
                             grid=dict(x=[xc, xc + 20e-3], z=[1e-3, T], step=0.5e-3))
    e, x0, y0 = Engine(), 5e-3 - 0.5e-9, 6e-3 - 0.5e-9
    fmc = []
    for xc, y in ((x0, y0), (x0 + 1e-9, y0), (x0, y0 + 1e-9)):
        e.compute(job(xc, y))
        fmc.append(e._fmc[1])
    for other in fmc[1:]:
        assert np.corrcoef(fmc[0].ravel(), other.ravel())[0, 1] > 0.999


def test_fixed_noise_rms_and_fmc_peak():
    # 电子噪声是固定的绝对 rms：开底面（FMC 峰值大增）前后噪底不变；引擎结果给确定性 FMC 的峰值 fmc_peak
    probe, fl = WedgeArray(n_el=4, x_center=-25e-3), [SDH((-5e-3, 8e-3), 1e-3)]
    fmc = lambda bw, nr: simulate_fmc(probe, REXOLITE, STEEL, T, fl, "T", 25e6, 1024, include_backwall=bw, noise_rms=nr, seed=3)
    noise = [fmc(bw, 1e-9) - fmc(bw, None) for bw in (False, True)]
    assert np.allclose(noise[0], noise[1], rtol=0, atol=1e-15) and abs(noise[0].std() / 1e-9 - 1) < 0.05
    job = dict(mode="tfm", probe=dict(n_el=4, x_center=-25e-3), part=dict(material="carbon_steel", T=T, speckle="none"),
               all_modes=False, flaws=[dict(type="sdh", center=[-5e-3, 8e-3], radius=1e-3, y=[-1, 1])],
               grid=dict(x=[-8e-3, -2e-3], z=[5e-3, 11e-3], step=0.5e-3))
    e = Engine()
    clean = e.compute(job)
    clean_rf = e._fmc[1]
    noisy = e.compute(dict(job, noise_rms=1e-9))
    assert noisy["fmc_peak"] == clean["fmc_peak"] == np.abs(clean_rf).max()
    assert abs((e._fmc[1] - clean_rf).std() / 1e-9 - 1) < 0.05


def test_sscan_grid_solves_the_ray_angle_inside_the_sector():
    # 扇区内有界二分：浅层 z = 1 mm 的 50° 声线往返仍是 50°（旧版牛顿迭代在限幅后振荡），扇区上限 89° 时 87° 声线有值
    # （旧版把角度夹在 ±85° 返回 NaN）。图像填角度本身，双线性重采样后读出的就是解出的折射角
    probe = WedgeArray(x_center=-30e-3)
    zs = np.linspace(0.1e-3, 20e-3, 200)
    for angles, th, z in ((np.arange(35, 76, 1.0), 50.0, 1e-3), (np.arange(35, 90, 1.0), 87.0, 3e-3)):
        x = exit_point(probe, REXOLITE, STEEL, th, "T") + z * np.tan(np.deg2rad(th))
        img = np.repeat(angles[:, None], len(zs), 1)
        got = sscan_grid(img, angles, zs, probe, REXOLITE, STEEL, np.array([x, probe.x_center - 50e-3]), np.array([z]))[0]
        assert abs(got[0] - th) < 1e-9 and np.isnan(got[1])                       # 扇区外（声线到不了）为 NaN


def test_contact_sscan_ascan_and_beam_are_mirror_symmetric_and_find_the_hole():
    # 接触式纵波扇扫 −40°..40°（入射点恒为 x_center、直线走时聚焦法则）：孔在 +x 与镜像到 −x 的两个场景，扇扫图左右镜像、
    # ±θ 的 A 扫相同（实测 3e-14、2e-16）；包络峰在孔面离阵列最近处（实测差 0.12 mm），A 扫峰按 ray.t 换算的深度也在那里（差 0.1 mm）
    job = lambda x: dict(mode="sscan", wedge=None, wave="L", probe=dict(n_el=16, wedge_deg=0.0, height=0.0, x_center=0.0),
                         part=dict(material="carbon_steel", T=25e-3, speckle="none"), backwall=False, all_modes=False,
                         flaws=[dict(type="sdh", center=[x, 12e-3], radius=1e-3, y=[-1, 1])],
                         grid=dict(x=[-15e-3, 15e-3], z=[1e-3, 20e-3], step=0.5e-3), sscan=dict(angles=[-40, 40, 2]),
                         ascan_angle=float(np.rad2deg(np.arctan2(x, 12e-3))))
    a, b = Engine().compute(job(6e-3)), Engine().compute(job(-6e-3))
    A, B = np.abs(a["image"]), np.abs(b["image"])[:, ::-1]
    assert np.array_equal(np.isnan(A), np.isnan(B)) and np.nanmax(np.abs(A - B)) < 1e-9 * np.nanmax(A)
    assert np.abs(a["ascan"] - b["ascan"]).max() < 1e-9 * np.abs(a["ascan"]).max() and a["ray"]["exit_x"] == 0.0
    r = 12e-3 * np.hypot(0.5, 1)
    near = np.array([6e-3, 12e-3]) * (r - 1e-3) / r
    assert np.hypot(a["envelope_peak"]["x"] - near[0], a["envelope_peak"]["z"] - near[1]) < 0.5e-3
    t_pk = a["ascan_t"][np.abs(a["ascan"]).argmax()]
    assert abs(np.interp(t_pk, a["ray"]["t"], a["z"]) - near[1]) < 0.3e-3
    # 声场：连续波的峰在 26.6° 声束方向上，脉冲快照有限
    cw = Engine().compute(dict(job(6e-3), mode="beam_field"))["envelope_peak"]
    assert abs(np.rad2deg(np.arctan2(cw["x"], cw["z"])) - 26.57) < 5
    assert np.isfinite(Engine().compute(dict(job(6e-3), mode="beam_field", time=4e-6))["image"]).all()
    with pytest.raises(ValueError, match="90"):
        Engine().compute(dict(job(6e-3), sscan=dict(angles=[-40, 90, 2])))


def test_auto_t0_crops_the_window_and_keeps_the_images():
    # t0 < 0（自动）：窗口从全部回波最早到达的下界 t_first = 2(h_min/c_楔块 + z_first/c_L) 减脉冲前沿起，落在采样格上。
    # 25 mm 板此例 n_t 1536 → 1024：两个窗口频率格不同（|S| > 1e-3 的带边落点不同），图像相对差实测 3e-6、FMC 重叠样点与 A 扫 1e-5；
    # n_t 不变时就是精确的循环平移（1e-14）
    job = dict(mode="tfm", probe=dict(n_el=8, x_center=-25e-3), part=dict(material="carbon_steel", T=25e-3, speckle="none"),
               all_modes=False, flaws=[dict(type="sdh", center=[-5e-3, 15e-3], radius=1e-3, y=[-1, 1])],
               grid=dict(x=[-10e-3, 0.0], z=[11e-3, 19e-3], step=0.5e-3), sscan=dict(angles=[40, 70, 2]), ascan_angle=55.0)
    e0, e1 = Engine(), Engine()
    r0, r1 = e0.compute(job), e1.compute(dict(job, t0=-1))
    fs, k = r0["fs"], round(r1["t0"] * r0["fs"])
    probe = WedgeArray(n_el=8, x_center=-25e-3)
    sig = probe.bw * probe.f0 / (2 * np.sqrt(2 * np.log(2)))
    t_first = 2 * (np.maximum(0.0, -probe.segments()[..., 1]).min() / REXOLITE.cl + 14e-3 / STEEL.cl)   # 孔顶 14 mm 比底面浅
    assert r0["t0"] == 0.0 and k == np.floor((t_first - 2e-6 - 6 / (2 * np.pi * sig)) * fs) and abs(r1["t0"] * fs - k) < 1e-9
    assert r1["n_t"] < r0["n_t"]
    rf0, rf1 = e0._fmc[1], e1._fmc[1]
    n = min(rf1.shape[-1], rf0.shape[-1] - k)
    assert np.abs(rf1[..., :n] - rf0[..., k:k + n]).max() < 5e-5 * np.abs(rf0).max()
    assert np.abs(r1["image"] - r0["image"]).max() < 2e-5 * r0["image"].max()
    s0, s1 = e0.compute(dict(job, mode="sscan")), e1.compute(dict(job, mode="sscan", t0=-1))
    assert s1["timing"]["fmc"] == 0 and np.nanmax(np.abs(s1["image"] - s0["image"])) < 2e-5 * np.nanmax(np.abs(s0["image"]))
    assert np.isclose(s1["ascan_t"][0], s0["ascan_t"][k]) and np.array_equal(s1["ray"]["t"], s0["ray"]["t"])   # ray.t 仍是绝对时刻
    assert np.abs(s1["ascan"][:n] - s0["ascan"][k:k + n]).max() < 5e-5 * np.abs(s0["ascan"]).max()
    # t0 > 0：取 min(t0, t_safe) 再向下落到采样格；超过 t_safe 的请求等于自动（FMC 命中缓存）
    big = e1.compute(dict(job, t0=1.0))
    assert big["t0"] == r1["t0"] and big["timing"]["fmc"] == 0
    assert round(e1.compute(dict(job, t0=1e-6 + 0.3 / fs))["t0"] * fs, 9) == 25


def test_tau_table_step_follows_the_grid_step():
    # 走时表步长 H = max(0.25 mm, min(step, 1 mm))，进缓存键：0.2 mm 网格仍是 0.25 mm 表（同旧版），0.5 mm 网格 0.5 mm 表，2 mm 网格 1 mm 表。
    # 探头移到不在表格点上的位置后，1 mm 表的 TFM 对逐点 Fermat 走时的相对差实测 4e-3（0.25 mm 表 2e-4）
    job = lambda xc, step: dict(mode="tfm", probe=dict(n_el=8, x_center=xc), part=dict(material="carbon_steel", T=T, speckle="none"),
                                backwall=False, all_modes=False, flaws=[dict(type="sdh", center=[-5e-3, 12e-3], radius=1e-3, y=[-1, 1])],
                                grid=dict(x=[-12e-3, 2e-3], z=[2e-3, 2 * T], step=step))
    e = Engine()
    for step in (0.2e-3, 0.5e-3, 2e-3):
        e.compute(job(-25e-3, step))
    assert sorted(round(t[2][1] - t[2][0], 9) for t in e._tabs.values()) == [0.25e-3, 0.5e-3, 1e-3]
    r = e.compute(job(-25.37e-3, 1e-3))                                   # 复用 2 mm 网格建的 1 mm 表
    X, Z = np.meshgrid(r["x"], r["z"])
    ref = tfm(e._fmc[1], r["fs"], tof(WedgeArray(n_el=8, x_center=-25.37e-3), REXOLITE, STEEL, np.c_[X.ravel(), Z.ravel()])).reshape(X.shape)
    assert len(e._tabs) == 3 and np.abs(r["image"] - ref).max() < 1e-2 * ref.max()


# ---------------- 标定复谱与线性幅值模式（SPEC §12，C ABI 4 的对拍在 test_native_parity.py） ----------------

def _s_cal(tau, fs=25e6):
    """非高斯复谱：双峰幅度 + 非线性相位 + 线性相位 e^{+i2πfτ}，0.25 MHz 粗网格从 0.5 MHz 一直到 fs/2（末点虚部非零）。"""
    f = np.arange(0.5e6, fs / 2 + 1, 0.25e6)
    return f, (np.exp(-((f - 4e6) / 2.5e6) ** 2) + 0.4 * np.exp(-((f - 8.5e6) / 2e6) ** 2) + 0.05) \
        * np.exp(1j * (0.8 * np.sin(f / 1.7e6) + 2 * np.pi * f * tau))


def _cal(f, s, tau):
    return dict(amplitude_mode="calibrated_linear_rf", spectrum=dict(f_hz=f, re=s.real, im=s.imag, interp_delay_s=tau))


CAL_JOB = dict(mode="tfm", wedge=None, wave="L", fs=25e6, probe=dict(n_el=8, f0=5e6, wedge_deg=0.0, height=0.0, x_center=0.0),
               part=dict(material="carbon_steel", T=T, speckle="none"), backwall=False, all_modes=False,
               flaws=[dict(type="sdh", center=[2e-3, 10e-3], radius=1e-3, y=[-1, 1])], grid=dict(x=[-5e-3, 8e-3], z=[5e-3, 15e-3], step=0.5e-3))


def test_calibrated_spectrum_interpolates_without_the_linear_phase():
    # interp_delay = 0 与旧版逐位相同。给了 τ：先去线性相位再插实虚部、再乘回，纯延时谱 2·e^{+i2πfτ}（τ = 3 μs，0.25 MHz 网格每格转 4.7 rad）
    # 插出来仍是精确的 2·e^{+i2πxτ}（不去相位直接插，格中间幅值塌到 0.71·2）；带外为 0，f 等于首末点取首末点
    f, s = _s_cal(0.3e-6)
    x = np.r_[np.linspace(0, 13e6, 2001), f[0], f[-1]]
    old = np.interp(x, f, s.real, 0, 0) + 1j * np.interp(x, f, s.imag, 0, 0)
    assert CalibratedProbe(f_cal=f, s_cal=s).spectrum(x).tobytes() == old.tobytes()
    tau, inside = 3e-6, (x >= f[0]) & (x <= f[-1])
    pure = 2 * np.exp(2j * np.pi * f * tau)
    got = CalibratedProbe(f_cal=f, s_cal=pure, interp_delay=tau).spectrum(x)
    assert np.abs(got[inside] - 2 * np.exp(2j * np.pi * x[inside] * tau)).max() < 1e-12 and not got[~inside].any()
    assert np.abs(CalibratedProbe(f_cal=f, s_cal=pure).spectrum(x[inside])).min() < 0.72 * 2


def test_calibrated_mode_is_linear_in_the_spectrum_and_keeps_the_noise_absolute():
    # S_cal 替换名义谱、每收发对乘一次：S1 = 3.7·S0·e^{+i2πf·10/fs}（interp_delay 跟着加 10/fs）→ FMC1 = 3.7·roll(FMC0, 10)（循环合成，
    # 实测 7e-16），主峰正好晚 10 个样点。Nyquist 频点在带内（DC / Nyquist 只取实部也满足平移）。电子噪声仍是 noise_rms 绝对值、
    # 整链响应之后注入一次，不按 fmc_peak 缩放：(加噪 − 不加噪) 与有没有缺陷无关
    fs, tau = 25e6, 0.3e-6
    f, s0 = _s_cal(tau)
    e = Engine()
    r0 = e.compute(dict(CAL_JOB, **_cal(f, s0, tau)))
    fmc0 = e._fmc[1]
    assert _band(CalibratedProbe(f_cal=f, s_cal=s0, interp_delay=tau), np.fft.rfftfreq(r0["n_t"], 1 / fs))[-1]
    r1 = e.compute(dict(CAL_JOB, **_cal(f, 3.7 * s0 * np.exp(2j * np.pi * f * 10 / fs), tau + 10 / fs)))
    ref = 3.7 * np.roll(fmc0, 10, axis=-1)
    assert r1["timing"]["fmc"] > 0 and np.abs(e._fmc[1] - ref).max() < 1e-12 * np.abs(ref).max()
    assert np.abs(e._fmc[1]).max((0, 1)).argmax() == (np.abs(fmc0).max((0, 1)).argmax() + 10) % r0["n_t"]
    assert r1["fmc_peak"] == pytest.approx(3.7 * r0["fmc_peak"], rel=1e-12)
    nr, d = 1e-2 * r0["fmc_peak"], []
    for flaws in (CAL_JOB["flaws"], []):
        job = dict(CAL_JOB, flaws=flaws, **_cal(f, s0, tau))
        e.compute(job)
        clean = e._fmc[1]
        e.compute(dict(job, noise_rms=nr))
        d.append(e._fmc[1] - clean)
    assert np.abs(d[0] - d[1]).max() < 1e-12 * nr and abs(d[1].std() / nr - 1) < 0.03


def test_calibrated_delay_extends_the_window():
    # #11（SPEC §12.6）：S_cal 自带 13.96 μs（349 个样点）整体延时、深 25 mm 的横通孔。旧窗只按几何定 n_t = 512（20.48 μs），
    # 22.72 μs 的回波折返到 2.24 μs；窗尾加 cal_late 后 n_t = 1024，回波正好比 τ = 0 晚 349 点，整段 FMC 与平移后的 τ = 0 一致
    # （两个窗的频率格不同，只差带边跳变的泄漏，实测 1.3e-4）。cal_late 的闭式矩：纯延时谱正好是 τ、名义探头 0；
    # 与细网格（20001 点）上插值谱的数值微分独立算的 t̄ + 3σ 一致（实测 1.6e-5）
    f, s = _s_cal(0.0)
    x = np.linspace(f[0], f[-1], 20001)
    d = CalibratedProbe(f_cal=f, s_cal=s).spectrum(x)
    g = np.gradient(d, x[1] - x[0])
    m1, m2 = (d.conj() * g).imag.sum() / (2 * np.pi * (np.abs(d) ** 2).sum()), (np.abs(g) ** 2).sum() / (4 * np.pi ** 2 * (np.abs(d) ** 2).sum())
    assert cal_late(CalibratedProbe(f_cal=f, s_cal=s)) == pytest.approx(m1 + 3 * np.sqrt(m2 - m1 ** 2), rel=1e-4)
    assert cal_late(CalibratedProbe(f_cal=f, s_cal=2 * np.exp(2j * np.pi * f * 13.96e-6), interp_delay=13.96e-6)) == 13.96e-6
    assert cal_late(WedgeArray()) == 0.0
    job = dict(CAL_JOB, probe=dict(CAL_JOB["probe"], n_el=4), part=dict(CAL_JOB["part"], T=26e-3),
               flaws=[dict(type="sdh", center=[0.0, 25e-3], radius=1e-3, y=[-1, 1])], grid=dict(x=[-1e-3, 1e-3], z=[24e-3, 26e-3], step=1e-3))
    out = []
    for tau in (0.0, 13.96e-6):
        e = Engine()
        out.append((e.compute(dict(job, **_cal(*_s_cal(tau), tau))), e._fmc[1]))
    (r0, a), (r1, b) = out
    assert (r0["n_t"], r1["n_t"], r0["t0"], r1["t0"]) == (512, 1024, 0.0, 0.0)
    assert np.abs(b).max((0, 1)).argmax() == np.abs(a).max((0, 1)).argmax() + 349
    assert np.abs(b[..., 349:349 + 512] - a).max() < 1e-3 * np.abs(a).max()


def test_calibrated_mode_rejections():
    # 同 C ABI 4 的 undt_compute_v4 与 undt_spectrum_create_v4（SPEC §12）
    f, s = _s_cal(0.3e-6)
    good = dict(CAL_JOB, **_cal(f, s, 0.3e-6))
    sp, e = good["spectrum"], Engine()
    for bad, why in ((dict(good, mode="beam_field", ascan_angle=0.0), "声场"), (dict(good, wedge_reverb_db=-30.0), "混响"),
                     ({k: v for k, v in good.items() if k != "fs"}, "采样率 fs"), (dict(good, fs=0), "采样率 fs"),
                     ({k: v for k, v in good.items() if k != "spectrum"}, "复谱 spectrum"), (dict(CAL_JOB, spectrum=sp), "LEGACY"),
                     (dict(good, amplitude_mode="calibrated"), "amplitude_mode"),
                     (dict(good, spectrum=dict(sp, f_hz=f[::-1])), "严格递增"), (dict(good, spectrum=dict(sp, f_hz=f - 1e6)), "≥ 0"),
                     (dict(good, spectrum=dict(sp, re=s.real[:-1])), "等长"),
                     (dict(good, spectrum=dict(f_hz=f[:1], re=s.real[:1], im=s.imag[:1], interp_delay_s=0.0)), "1000000"),
                     (dict(good, spectrum={k: v for k, v in sp.items() if k != "interp_delay_s"}), "interp_delay_s"),
                     (dict(good, spectrum=dict(sp, interp_delay_s=float("nan"))), "有限")):
        with pytest.raises(ValueError, match=why):
            e.compute(bad)
