"""原生内核 undt.dll（仓库根 bin\\undt.dll，C++）与本库（黄金基准）的逐函数、逐像素对拍。

DLL 由仓库根 build.bat 从 engine\\ 构建，ABI 见 engine\\undt_api.h、两边共同的规则见 engine\\SPEC.md。找不到 DLL 时整个文件跳过
（环境变量 UNDT_DLL 可指定路径）。确定性输出要求相对误差 < 1e-4（以各自峰值归一），晶粒散斑只比各深度段统计 RMS（< 0.3 dB）。
DLL 有 CPU、CUDA 两个后端（建 ctx 时按环境变量 UNDT_BACKEND = cpu | gpu | auto 选）：整机对拍两个后端都和本库比；
有 NVIDIA 显卡时另比 GPU 与 CPU（16 / 64 阵元，同一组晶粒，散斑也能逐样点比）。没有显卡时 GPU 部分跳过。
ABI 3（SPEC §10）：want_views 逐视图分图、接触式全模式、采集窗起点 t0、走时表步长自适应、大厚度、内存守卫。
ABI 4 增量（SPEC §12）：标定复谱句柄 + undt_compute_v4 的线性幅值模式；LEGACY 模式与 undt_compute 逐位相同。
"""
import ctypes as C
import math
import os
import shutil
import subprocess
from itertools import combinations_with_replacement
from pathlib import Path

import numpy as np
import pytest

from undt.engine import Engine
from undt.forward import _band
from undt.materials import MATERIALS, SPECKLE, TYPICAL_SPECKLE, Material
from undt.physics import fermat_bounce, r_free_matrix, t_fluid_solid
from undt.probe import CalibratedProbe, WedgeArray, tx_shots

DLL = Path(os.environ.get("UNDT_DLL", Path(__file__).resolve().parents[2] / "bin" / "undt.dll"))
pytestmark = [pytest.mark.parity, pytest.mark.skipif(not DLL.exists(), reason=f"没有原生内核 {DLL}")]
TOL = 1e-4

D, I, P = C.c_double, C.c_int32, C.c_void_p


class Mat(C.Structure):
    _fields_ = [("rho", D), ("cl", D), ("ct", D), ("att_l", D), ("att_t", D), ("f_ref", D), ("att_n", D),
                ("dispersion", I), ("_pad", I)]


class Probe(C.Structure):
    _fields_ = [("n_el", I), ("n_seg", I), ("miller_pursey", I), ("_pad", I), ("pitch", D), ("width", D), ("f0", D), ("bw", D),
                ("wedge_deg", D), ("height", D), ("x_center", D), ("elevation", D), ("y", D)]


class Flaw(C.Structure):
    _fields_ = [("type", I), ("tip_diffraction", I), ("n_pts", I), ("n_vertices", I), ("vertices", C.POINTER(D)),
                ("x", D), ("z", D), ("radius", D), ("length", D), ("angle_deg", D), ("y0", D), ("y1", D),
                ("z_mouth", D), ("z_tip", D), ("width", D), ("step", D)]


class Job(C.Structure):
    _fields_ = [(n, I) for n in ("mode", "display", "wave", "all_modes", "backwall", "has_wedge", "has_reverb", "has_noise",
                                 "has_ascan", "has_point", "has_time", "has_focus", "n_flaws")] + [("view_mask", C.c_uint32),
        ("probe", Probe), ("wedge", Mat), ("part", Mat)] + [(n, D) for n in (
            "T", "roughness", "speckle_eta", "reverb_db", "noise_rms", "fs", "grid_x0", "grid_x1", "grid_z0", "grid_z1",
            "grid_step", "ang0", "ang1", "dang", "focus_depth", "ascan_angle", "point_x", "point_z", "time")] + [
        ("flaws", C.POINTER(Flaw)), ("cancel", C.POINTER(I)), ("want_views", I), ("_pad3", I), ("t0", D)]


class Peak(C.Structure):
    _fields_ = [("x", D), ("z", D), ("value", D), ("z_real", D), ("ix", I), ("iz", I), ("leg", I), ("_pad", I)]


class Result(C.Structure):
    _fields_ = [("status", I), ("kind", I), ("nx", I), ("nz", I), ("x0", D), ("z0", D), ("step", D),
                ("image", C.POINTER(C.c_float)), ("max_abs", D), ("envelope_peak", Peak), ("display_peak", Peak),
                ("n_in_section", I), ("n_ascan", I), ("in_section", C.POINTER(I)), ("ang0", D), ("ang1", D), ("dang", D),
                ("angle", D), ("ascan_rf", C.POINTER(C.c_float)), ("ascan_env", C.POINTER(C.c_float)),
                ("ascan_t0", D), ("ascan_dt", D), ("ray_exit_x", D), ("ray_tan", D), ("ray_t", C.POINTER(D)),
                ("point_value", D), ("point_ix", I), ("point_iz", I), ("fs", D), ("fmc_peak", D), ("fmc", C.POINTER(D)),
                ("n_t", I), ("n_el", I), ("fmc_ms", D), ("total_ms", D), ("error", C.c_char * 512),
                ("t0", D), ("n_views", I), ("view_bits", C.c_uint32), ("view_images", C.POINTER(C.c_float))]


class SpecDesc(C.Structure):
    _fields_ = [("struct_size", I), ("kind", I), ("count", I), ("flags", I), ("f_hz", C.POINTER(D)), ("re", C.POINTER(D)),
                ("im", C.POINTER(D)), ("interp_delay_s", D)]


class TxPlan(C.Structure):
    _fields_ = [("struct_size", I), ("first", I), ("count", I), ("step", I)]


V4 = ("undt_spectrum_create_v4", "undt_spectrum_release_v4", "undt_compute_v4")


def _load(path):
    L = C.CDLL(str(path))
    L.undt_create.restype = P
    L.undt_destroy.argtypes = [P]
    L.undt_backend_info.restype = C.c_char_p
    L.undt_backend_info.argtypes = [P]
    L.undt_compute.argtypes = [P, C.POINTER(Job), C.POINTER(Result)]
    pd = C.POINTER(D)
    L.undt_wavenumber.argtypes = [C.POINTER(Mat), I, I, pd, pd]
    L.undt_t_fluid_solid.argtypes = [I, pd, C.POINTER(Mat), C.POINTER(Mat), pd]
    L.undt_r_free_matrix.argtypes = [I, pd, C.POINTER(Mat), I, pd]
    L.undt_fermat_bounce.argtypes = [I, pd, pd, D, D, D, D, pd]
    L.undt_bessel_jy.argtypes = [I, D, pd, pd]
    L.undt_fresnel.argtypes = [I, pd, pd]
    L.undt_scatter.argtypes = [C.POINTER(Flaw), C.POINTER(Mat), I, I, D, I, pd, I, pd, I, pd, pd]
    L.undt_material_preset.argtypes = [C.c_char_p, C.POINTER(Mat), pd]
    assert L.undt_abi_version() == 3 and Job.view_mask.offset == 52 and (Job.want_views.offset, Job.t0.offset) == (440, 448)
    assert (Result.t0.offset, Result.n_views.offset, Result.view_bits.offset, Result.view_images.offset) == (832, 840, 844, 848)
    assert [C.sizeof(s) for s in (Mat, Probe, Flaw, Job, Peak, Result)] == [64, 88, 112, 456, 48, 856]
    # ABI 4 增量：版本号仍是 3，入口按名字运行时探测（C# 用 GetProcAddress，缺了不许进标定模式）
    assert all(hasattr(L, n) for n in V4), f"{path} 缺 ABI 4 增量入口"
    L.undt_spectrum_create_v4.argtypes = [C.POINTER(SpecDesc), C.POINTER(P)]
    L.undt_spectrum_release_v4.argtypes = [P]
    L.undt_spectrum_release_v4.restype = None
    L.undt_compute_v4.argtypes = [P, C.POINTER(Job), I, P, C.POINTER(Result)]
    assert C.sizeof(SpecDesc) == 48
    assert [getattr(SpecDesc, n).offset for n in ("flags", "f_hz", "re", "im", "interp_delay_s")] == [12, 16, 24, 32, 40]
    # ABI 5 增量（SPEC §13）：CTFM 发射计划，同样按名字探测
    assert hasattr(L, "undt_compute_v5"), f"{path} 缺 ABI 5 增量入口 undt_compute_v5"
    L.undt_compute_v5.argtypes = [P, C.POINTER(Job), I, P, C.POINTER(TxPlan), C.POINTER(Result)]
    assert C.sizeof(TxPlan) == 16 and [getattr(TxPlan, n).offset for n in ("first", "count", "step")] == [4, 8, 12]
    return L


@pytest.fixture(scope="module")
def lib():
    return _load(DLL)


def _ctx(lib, backend):
    """按后端建 ctx（UNDT_BACKEND 在 undt_create 时读进程环境），返回 (ctx, 后端说明)。"""
    old = os.environ.get("UNDT_BACKEND")
    os.environ["UNDT_BACKEND"] = backend
    try:
        c = lib.undt_create()
    finally:
        if old is None:
            os.environ.pop("UNDT_BACKEND")
        else:
            os.environ["UNDT_BACKEND"] = old
    return c, lib.undt_backend_info(c).decode("utf-8")


@pytest.fixture(scope="module")
def backends(lib):
    """要比的后端：总有 cpu；有可用 CUDA 显卡时加 gpu。"""
    c, info = _ctx(lib, "gpu")
    lib.undt_destroy(c)
    return ["cpu", "gpu"] if info.startswith("CUDA: ") else ["cpu"]


def test_backend_selection(lib):
    c, info = _ctx(lib, "cpu")
    lib.undt_destroy(c)
    assert info.startswith("CPU (") and "threads)" in info
    c, info = _ctx(lib, "gpu")                  # 没有显卡时也不崩：退回 CPU 并写明原因
    lib.undt_destroy(c)
    assert info.startswith("CUDA: ") or (info.startswith("CPU (") and "GPU 不可用" in info), info


def _p(a):
    return np.ascontiguousarray(a, float).ctypes.data_as(C.POINTER(D))


def _mat(m: Material):
    return Mat(m.rho, m.cl, m.ct, m.att_l, m.att_t, m.f_ref, m.att_n, int(m.dispersion), 0)


def _assert_reciprocal(rf, what):
    """AGENTS §4 第 2 条的 Auld 互易契约（没有电子噪声、混响时 FMC 收发对称）。GPU 横通孔全波型原先 1.2e-8（SPEC §11.5），现与 CPU 同为 ~1e-15。"""
    ok = np.allclose(rf, rf.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(rf).max())
    assert ok, f"{what}: 收发互易误差 {_relerr(rf, rf.swapaxes(0, 1)):.3g}"


def _relerr(a, b):
    a, b = np.asarray(a), np.asarray(b)
    both = np.isnan(a) & np.isnan(b)
    assert np.array_equal(np.isnan(a), np.isnan(b)), "NaN 位置不同"
    d = np.where(both, 0, a - b)
    return float(np.nanmax(np.abs(d)) / (np.nanmax(np.abs(b)) + 1e-300))


# ---------------- 逐函数 ----------------

def test_functions(lib):
    from scipy.special import fresnel, jv, yv
    f = np.linspace(0, 20e6, 101)
    for m in (MATERIALS["rexolite"], MATERIALS["carbon_steel"], Material("n15", 7800, 5900, 3200, 0.02, 0.05, att_n=1.5)):
        for mode in (0, 1):
            if mode == 1 and m.ct == 0:
                continue
            out = np.empty(2 * len(f))
            lib.undt_wavenumber(C.byref(_mat(m)), mode, len(f), _p(f), _p(out))
            assert _relerr(out[0::2] + 1j * out[1::2], m.wavenumber(f, "LT"[mode])) < 1e-12
    w, s = MATERIALS["rexolite"], MATERIALS["carbon_steel"]
    c1 = [w.cl / s.cl, w.cl / s.ct]                                                  # 精确第一、第二临界角的入射正弦
    sin1 = np.r_[np.linspace(-1, 1, 401), c1, np.nextafter(c1, 0), np.nextafter(c1, 2)]
    out = np.empty(6 * len(sin1))
    lib.undt_t_fluid_solid(len(sin1), _p(sin1), C.byref(_mat(w)), C.byref(_mat(s)), _p(out))
    got = out.reshape(-1, 3, 2)
    ref = np.stack(t_fluid_solid(sin1, w, s), 1)
    assert np.isfinite(got).all() and _relerr(got[..., 0] + 1j * got[..., 1], ref) < 1e-12
    for mode in (0, 1):
        si = np.linspace(-1, 1, 201)
        out = np.empty(8 * len(si))
        lib.undt_r_free_matrix(len(si), _p(si), C.byref(_mat(s)), mode, _p(out))
        ref = np.stack(r_free_matrix(si, s, "LT"[mode]), 1)
        assert _relerr(out.reshape(-1, 4, 2)[..., 0] + 1j * out.reshape(-1, 4, 2)[..., 1], ref) < 1e-12
    rng = np.random.default_rng(1)
    src = np.c_[rng.uniform(-0.05, 0, 50), rng.uniform(-0.02, -0.001, 50)]
    pts = np.c_[rng.uniform(-0.02, 0.08, 50), rng.uniform(0, 0.019, 50)]
    pts[:5, 1] = 0.019                                                                 # 目标恰在底面（零长末段）
    for ca, cb in ((s.ct, s.cl), (s.cl, s.ct), (s.ct, s.ct)):
        out = np.empty(9 * 50)
        lib.undt_fermat_bounce(50, _p(src), _p(pts), w.cl, ca, cb, 0.019, _p(out))
        ray = fermat_bounce(src, pts, w.cl, ca, cb, 0.019)
        ref = np.stack([ray[k] for k in ("t", "r1", "ra", "rb", "sin1", "sina", "sinb", "xi", "xb")], 1)
        assert np.abs(out.reshape(-1, 9) - ref).max() < 1e-9
    for x in (1e-3, 0.5, 3.0, 30.0, 180.0):
        n = int(x) + 40
        j, y = np.empty(n + 1), np.empty(n + 1)
        lib.undt_bessel_jy(n, x, _p(j), _p(y))
        k = np.arange(n + 1)
        ok = np.isfinite(yv(k, x))
        assert np.allclose(j, jv(k, x), rtol=1e-10, atol=1e-300) and np.allclose(y[ok], yv(k, x)[ok], rtol=1e-10)
    x = np.linspace(-30, 30, 1201)
    out = np.empty(2 * len(x))
    lib.undt_fresnel(len(x), _p(x), _p(out))
    assert np.abs(out.reshape(-1, 2) - np.stack(fresnel(x), 1)).max() < 1e-12
    for name, m in MATERIALS.items():                                                  # 预设材料（含 pmma）与典型散斑档位
        got, eta = Mat(), D()
        assert lib.undt_material_preset(name.encode(), C.byref(got), C.byref(eta)) == 0, name
        assert bytes(got) == bytes(_mat(m)) and eta.value == SPECKLE[TYPICAL_SPECKLE.get(name, "none")], name


def test_scatter_each_flaw_type(lib):
    """各类缺陷的远场散射幅值（四个波型通道，含 PTD、球面适配、圆盘弦长加权）。"""
    from undt.scatter import SDH, Crack, DiscFBH, Hole, Notch, PolygonFlaw, PolylineCrack, Pore
    part = MATERIALS["carbon_steel"]
    f = np.linspace(0.5e6, 4.5e6, 9)
    ang = np.deg2rad([-150.0, -100.0, -60.0, 20.0, 75.0, 140.0])
    e = np.c_[np.cos(ang), np.sin(ang)]
    flaws = [
        (SDH((0.002, 0.01), 1e-3), dict(type="sdh", center=[0.002, 0.01], radius=1e-3)),
        (SDH((0.0, 0.03), 15e-3), dict(type="sdh", center=[0.0, 0.03], radius=15e-3)),
        (Pore((0.0, 0.01), 1e-3, 0.2), dict(type="pore", center=[0.0, 0.01], radius=1e-3, y_center=0.2)),
        (Crack((0.0, 0.01), 4e-3, 120.0, 45, True), dict(type="crack", center=[0.0, 0.01], length=4e-3, angle_deg=120.0, n_pts=45, tip_diffraction=True)),
        (PolylineCrack(np.array([[0.0, 0.006], [0.002, 0.01], [0.001, 0.015]]), 0.1e-3, True),
         dict(type="polyline", vertices=[[0.0, 0.006], [0.002, 0.01], [0.001, 0.015]], step=0.1e-3, tip_diffraction=True)),
        (Notch(0.0, 0.019, 0.016, 0.5e-3, 0.05e-3), dict(type="notch", x=0.0, z_mouth=0.019, z_tip=0.016, width=0.5e-3, step=0.05e-3)),
        (DiscFBH((0.0, 0.012), 2e-3, -30.0, 0.05e-3, 0.2), dict(type="fbh", center=[0.0, 0.012], diameter=2e-3, angle_deg=-30.0, y_center=0.2, step=0.05e-3)),
        (Hole((0.0, 0.01), 1e-3, 256), dict(type="hole", center=[0.0, 0.01], radius=1e-3, n_pts=256)),
        (PolygonFlaw(np.array([[0.0, 0.01], [0.002, 0.011], [0.001, 0.013]]), 0.05e-3),
         dict(type="polygon", vertices=[[0.0, 0.01], [0.002, 0.011], [0.001, 0.013]], step=0.05e-3)),
    ]
    for obj, spec in flaws:
        keep = []
        cf = _cjob(dict(BASE, flaws=[dict(spec, **({} if spec["type"] in ("pore", "fbh") else {"y": [0, 1]}))]), keep).flaws[0]
        for mi in "LT":
            for mo in "LT":
                out = np.empty(2 * len(f) * len(e) * len(e))
                st = lib.undt_scatter(C.byref(cf), C.byref(_mat(part)), int(mi == "T"), int(mo == "T"), 0.09e-3, len(f), _p(f),
                                      len(e), _p(e), len(e), _p(e), _p(out))
                assert st == 0
                ref = obj.amplitude(e, e, f, part=part, mode_in=mi, mode_out=mo)
                got = (out[0::2] + 1j * out[1::2]).reshape(ref.shape)
                assert _relerr(got, ref) < TOL, f"{spec['type']} {mi}{mo}: {_relerr(got, ref):.3g}"


# ---------------- 整机：作业 dict（Python 引擎格式，字段给全）→ C 结构体 ----------------

MODES = {"sscan": 0, "tfm": 1, "multiview_tfm": 2, "beam_field": 3}
KINDS = {"sdh": 0, "pore": 1, "crack": 2, "polyline": 3, "notch": 4, "fbh": 5, "hole": 6, "polygon": 7}


def _cjob(job, keep):
    pj, part = job["probe"], job["part"]
    wedge = job.get("wedge", "rexolite")
    probe = Probe(pj.get("n_el", 16), pj.get("n_seg", 1), int(pj.get("miller_pursey", True)), 0, pj.get("pitch", 0.75e-3),
                  pj.get("width", 0.65e-3), pj.get("f0", 2.25e6), pj.get("bw", 0.6), pj.get("wedge_deg", 36.0),
                  pj.get("height", 15e-3), pj["x_center"], pj.get("elevation", 0.0), pj.get("y", 0.0))
    flaws = (Flaw * max(1, len(job.get("flaws", []))))()
    for k, s in enumerate(job.get("flaws", [])):
        fl = flaws[k]
        fl.type = KINDS[s["type"]]
        fl.tip_diffraction = int(s.get("tip_diffraction", False))
        fl.n_pts = s.get("n_pts", 0)
        if "vertices" in s:
            v = np.ascontiguousarray(s["vertices"], float)
            keep.append(v)
            fl.vertices, fl.n_vertices = v.ctypes.data_as(C.POINTER(D)), len(v)
        if "center" in s:
            fl.x, fl.z = s["center"]
        fl.radius = s.get("radius", 0.0)
        fl.length = s.get("length", s.get("diameter", 0.0))
        fl.angle_deg = s.get("angle_deg", 0.0)
        fl.y0, fl.y1 = s["y"] if "y" in s else (s["y_center"], 0.0)
        if s["type"] == "notch":
            fl.x, fl.z_mouth, fl.z_tip, fl.width = s["x"], s["z_mouth"], s["z_tip"], s["width"]
        fl.step = s.get("step", 0.0)
    g, sc = job["grid"], job.get("sscan", {})
    a0, a1, da = sc.get("angles", (35.0, 75.0, 1.0))
    focus = sc.get("focus_depth", 15e-3)
    speckle = part.get("speckle", "none")
    eta = SPECKLE[speckle] if isinstance(speckle, str) else float(speckle)
    cj = Job(mode=MODES[job.get("mode", "sscan")], display=int(job.get("display", "envelope") == "rf"),
             wave=int(job.get("wave", "T") == "T"), all_modes=int(job.get("all_modes", True)), backwall=int(job.get("backwall", True)),
             has_wedge=int(wedge is not None), has_reverb=int(job.get("wedge_reverb_db") is not None),
             has_noise=int(job.get("noise_rms") is not None), has_ascan=int("ascan_angle" in job), has_point=int("point" in job),
             has_time=int("time" in job), has_focus=int(focus is not None), n_flaws=len(job.get("flaws", [])),
             probe=probe, wedge=_mat(MATERIALS[wedge]) if wedge else Mat(), part=_mat(MATERIALS[part["material"]]),
             T=part["T"], roughness=part.get("roughness", 0.0), speckle_eta=eta, reverb_db=job.get("wedge_reverb_db") or 0.0,
             noise_rms=job.get("noise_rms") or 0.0, fs=job.get("fs", 0.0), grid_x0=g["x"][0], grid_x1=g["x"][1],
             grid_z0=g["z"][0], grid_z1=g["z"][1], grid_step=g["step"], ang0=a0, ang1=a1, dang=da, focus_depth=focus or 0.0,
             ascan_angle=job.get("ascan_angle", 0.0), point_x=job.get("point", (0, 0))[0], point_z=job.get("point", (0, 0))[1],
             time=job.get("time", 0.0), flaws=flaws, cancel=None, t0=job.get("t0", 0.0))
    paths = ("L", "T", "LL", "LT", "TL", "TT")
    chosen = {frozenset(pair) for pair in job.get("views", [])}
    cj.view_mask = sum(1 << i for i, pair in enumerate(combinations_with_replacement(paths, 2)) if frozenset(pair) in chosen)
    keep.append(flaws)
    return cj


def _native(lib, ctx, job, want_views=0, amp=None, spec=None, v5=False):
    """amp = None 走 undt_compute（ABI 3）；给了走 undt_compute_v4(amp, spec 句柄)；作业带 tx（CTFM 发射计划）或 v5 = True 走
    undt_compute_v5（没有 tx 时传 NULL），FMC 是 (发射次数, n_el, n_t)。"""
    backend = lib.undt_backend_info(ctx)
    keep = []
    res = Result()
    cj = _cjob(job, keep)
    cj.want_views = want_views                     # 只有 C ABI 有（Python 用 views = [[a, b]] 单看）
    tx = job.get("tx")
    if tx is not None or v5:
        plan = None if tx is None else C.byref(TxPlan(16, tx["first"], tx["count"], tx["step"]))
        st = lib.undt_compute_v5(ctx, C.byref(cj), amp or 0, spec, plan, C.byref(res))
    else:
        st = (lib.undt_compute(ctx, C.byref(cj), C.byref(res)) if amp is None else
              lib.undt_compute_v4(ctx, C.byref(cj), amp, spec, C.byref(res)))
    assert st == 0, res.error.decode("utf-8", "replace")
    assert lib.undt_backend_info(ctx) == backend, lib.undt_backend_info(ctx).decode("utf-8")
    img = np.ctypeslib.as_array(res.image, (res.nz, res.nx)).astype(float)
    out = dict(res=res, image=img)
    if res.fmc:
        rows = res.n_el if tx is None else tx_shots(res.n_el, (tx["first"], tx["count"], tx["step"]))
        out["fmc"] = np.ctypeslib.as_array(res.fmc, (rows, res.n_el, res.n_t)).copy()
    if res.n_ascan:
        out["ascan"] = np.ctypeslib.as_array(res.ascan_rf, (res.n_ascan,)) + 0.0
        out["ray_t"] = np.ctypeslib.as_array(res.ray_t, (res.nz,)).copy()
    if res.n_views:
        out["views"] = np.ctypeslib.as_array(res.view_images, (res.n_views, res.nz, res.nx)).copy()
    return out


def _python(eng, job):
    r = eng.compute(dict(job))
    return r, np.asarray(r["display_image"], float)


# 默认纯 2D（elevation = 0）：Python 参考里 2.5D 因子最贵；点状缺陷与 crack_ptd_rf 用 10 mm 阵元长度覆盖 2.5D
BASE = dict(probe=dict(n_el=16, x_center=-0.03, y=0.22, elevation=0.0), wedge="rexolite",
            part=dict(material="carbon_steel", T=19.05e-3, speckle="none"), wave="T", all_modes=False, backwall=False,
            grid=dict(x=[-0.06, 0.03], z=[0.25e-3, 38.1e-3], step=0.25e-3), sscan=dict(angles=[35.0, 75.0, 1.0], focus_depth=15e-3))


def _case(**kw):
    job = {k: (dict(v) if isinstance(v, dict) else v) for k, v in BASE.items()}
    for k, v in kw.items():
        if isinstance(v, dict) and isinstance(job.get(k), dict):
            job[k].update(v)
        else:
            job[k] = v
    return job


CASES = {
    "sdh_T_tfm": _case(mode="tfm", flaws=[dict(type="sdh", center=[0.005, 0.012], radius=1e-3, y=[0, 1])]),
    "sdh_L_sscan": _case(mode="sscan", wave="L", sscan=dict(angles=[0.0, 40.0, 1.0], focus_depth=12e-3),
                         flaws=[dict(type="sdh", center=[-0.02, 0.012], radius=1e-3, y=[0, 1])]),
    "sdh_all_multiview": _case(mode="multiview_tfm", all_modes=True, flaws=[dict(type="sdh", center=[0.0, 0.01], radius=1e-3, y=[0, 1])]),
    "converted_single": _case(mode="multiview_tfm", all_modes=True, views=[["T", "TL"]], probe=dict(n_el=6),
                             grid=dict(x=[-0.02, 0.008], z=[0.001, 0.021], step=0.5e-3),
                             flaws=[dict(type="sdh", center=[0.0, 0.01], radius=1e-3, y=[0, 1])]),
    "mixed_fusion": _case(mode="multiview_tfm", all_modes=True, views=[["T","TL"], ["LT","LL"], ["TT","L"], ["T","T"]],
                         probe=dict(n_el=6), grid=dict(x=[-0.02, 0.008], z=[0.001, 0.021], step=0.5e-3),
                         flaws=[dict(type="crack", center=[0.0, 0.01], length=4e-3, angle_deg=120., tip_diffraction=True, y=[0, 1])]),
    "big_hole_R15": _case(mode="tfm", part=dict(T=60e-3), grid=dict(x=[-0.06, 0.06], z=[1e-3, 60e-3], step=0.5e-3),
                          flaws=[dict(type="sdh", center=[0.02, 0.035], radius=15e-3, y=[0, 1])]),
    "crack_ptd_rf": _case(mode="sscan", display="rf", ascan_angle=55.0, all_modes=True, probe=dict(elevation=10e-3),
                          flaws=[dict(type="crack", center=[0.004, 0.012], length=4e-3, angle_deg=120.0, tip_diffraction=True, y=[0, 1])]),
    "long_crack_split": _case(mode="tfm", flaws=[dict(type="crack", center=[-0.01, 0.01], length=16e-3, angle_deg=100.0, y=[0, 1])]),
    "polyline": _case(mode="tfm", flaws=[dict(type="polyline", vertices=[[0.0, 0.006], [0.002, 0.01], [0.001, 0.015]],
                                              tip_diffraction=True, y=[0, 1])]),
    "notch_bottom_multiview": _case(mode="multiview_tfm", all_modes=True,
                                    flaws=[dict(type="notch", x=0.0, z_mouth=19.05e-3, z_tip=16.05e-3, width=0.5e-3, y=[0, 1])]),
    "backwall_rough_L": _case(mode="sscan", wave="L", backwall=True, all_modes=True, sscan=dict(angles=[0.0, 30.0, 1.0], focus_depth=None),
                              part=dict(roughness=50e-6), flaws=[dict(type="crack", center=[-0.02, 0.018], length=2e-3, angle_deg=90.0, y=[0, 1])]),
    "fbh_disc": _case(mode="tfm", probe=dict(elevation=10e-3), flaws=[dict(type="fbh", center=[0.0, 0.012], diameter=2e-3, angle_deg=-30.0, y_center=0.22)]),
    "beam_cw": _case(mode="beam_field", ascan_angle=60.0, grid=dict(x=[-0.06, 0.03], z=[0.5e-3, 38e-3], step=0.5e-3)),
    "beam_pulse": _case(mode="beam_field", ascan_angle=60.0, time=14e-6, grid=dict(x=[-0.06, 0.03], z=[0.5e-3, 38e-3], step=0.5e-3)),
    "contact_tfm": _case(mode="tfm", wedge=None, wave="L", probe=dict(n_el=16, x_center=0.0, wedge_deg=0.0, height=0.0, elevation=10e-3, y=0.22),
                         backwall=True, grid=dict(x=[-0.02, 0.02], z=[1e-3, 19e-3], step=0.25e-3),
                         flaws=[dict(type="sdh", center=[0.003, 0.01], radius=1e-3, y=[0, 1])]),
}
# 接触式全模式（SPEC §10.2）：入射点 = x_center，直线聚焦法则，角度可为负
CONTACT = {k: CASES["contact_tfm"][k] for k in ("wedge", "wave", "probe", "backwall", "grid", "flaws")}
CRACK60 = [dict(type="crack", center=[-0.004, 0.012], length=4e-3, angle_deg=60.0, tip_diffraction=True, y=[0, 1])]
_contact = lambda **kw: _case(**dict(CONTACT, **kw))
CASES.update({
    "contact_sscan": _contact(mode="sscan", sscan=dict(angles=[-45.0, 45.0, 1.0], focus_depth=12e-3), ascan_angle=0.0),
    "contact_sscan_rf": _contact(probe=dict(CONTACT["probe"], elevation=0.0), flaws=CRACK60, mode="sscan", display="rf",
                              all_modes=True, sscan=dict(angles=[-30.0, 40.0, 2.0], focus_depth=None), ascan_angle=-20.0),
    "contact_beam_cw": _contact(mode="beam_field", ascan_angle=15.0, grid=dict(x=[-0.02, 0.03], z=[0.5e-3, 38e-3], step=0.5e-3)),
    "contact_beam_pulse": _contact(mode="beam_field", ascan_angle=-15.0, time=6e-6, grid=dict(x=[-0.03, 0.02], z=[0.5e-3, 38e-3], step=0.5e-3)),
    "contact_multiview": _contact(mode="multiview_tfm", all_modes=True, ascan_angle=10.0),
    # 采集窗起点（SPEC §10.3）：自动与请求值（> 0 取 min(t0, t_safe)）
    "t0_auto_sscan": dict(CASES["sdh_L_sscan"], t0=-1.0, ascan_angle=20.0),
    "contact_t0_request": _contact(mode="tfm", part=dict(T=60e-3), grid=dict(x=[-0.02, 0.02], z=[30e-3, 60e-3], step=0.5e-3),
                                flaws=[dict(type="sdh", center=[0.003, 0.045], radius=1e-3, y=[0, 1])], t0=3e-6),
    # 脉冲声场展开坐标的端点（SPEC §11.3）：z = 20 mm 这一行正好是底面 T，属直射（旧版 C++ / Python 都按一次反射、正入射处反相）
    "contact_beam_pulse_T_row": _contact(mode="beam_field", ascan_angle=0.0, time=3.4e-6, part=dict(T=0.02),
                                         grid=dict(x=[-0.01, 0.01], z=[0.0, 0.04], step=0.5e-3)),
})


@pytest.mark.parametrize("name", sorted(CASES))
def test_engine_parity(lib, backends, name):
    job = CASES[name]
    engine = Engine()
    r, img = _python(engine, job)                 # 本库算一次，两个后端都和它比
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            nat = _native(lib, ctx, job)
            res = nat["res"]
            assert img.shape == nat["image"].shape
            if "fmc" in nat and job["mode"] != "beam_field":
                assert _relerr(nat["fmc"], engine._fmc[1]) < TOL
                _assert_reciprocal(nat["fmc"], f"{name} [{be}]")
                assert res.n_t == r["n_t"] and abs(res.fs - r["fs"]) < 1e-6
            assert abs(res.t0 - r["t0"]) < 1e-12, (res.t0, r["t0"])
            e = _relerr(nat["image"], img)
            assert e < TOL, f"{name} [{be}]: 图像相对误差 {e:.3g}"
            assert ("ascan" in nat) == ("ascan" in r)
            if "ascan" in nat:
                assert _relerr(nat["ascan"], r["ascan"].real) < TOL and _relerr(nat["ray_t"], r["ray"]["t"]) < 1e-9
                assert abs(res.ascan_t0 - r["ascan_t"][0]) < 1e-12 and res.ray_exit_x == pytest.approx(r["ray"]["exit_x"], abs=1e-12)
        finally:
            lib.undt_destroy(ctx)


def _weld(N, mode, speckle="medium", flaws=True, backwall=True, step=0.25e-3):
    """默认焊缝场景（全波型、未熔合 + 气孔 + 横通孔、底面），N 阵元（64 阵元阵列长 48 mm，最低端阵元仍在楔块里）。"""
    fl = [dict(type="crack", center=[0.0026, 0.0126], length=4e-3, angle_deg=120.0, y=[0.18, 0.26]),
          dict(type="pore", center=[-0.002, 0.010], radius=1e-3, y_center=0.22),
          dict(type="sdh", center=[0.01, 0.015], radius=1e-3, y=[0.0, 1.0])] if flaws else []
    return _case(mode=mode, all_modes=True, backwall=backwall, probe=dict(n_el=N, x_center=-0.04, elevation=10e-3),
                 part=dict(speckle=speckle), flaws=fl, grid=dict(x=[-0.08, 0.05], z=[0.25e-3, 38.1e-3], step=step), ascan_angle=60.0)


@pytest.mark.parametrize("N", [16, 64])
def test_gpu_matches_cpu(lib, backends, N):
    """GPU（融合缺陷散射、Fermat 走时表、DAS、晶粒 splat）与 CPU 对同一组作业：图像与 FMC 逐样点相对误差 < 1e-4；
    晶粒一样（种子只由工件瓦片决定），所以散斑也逐样点比，另比只有散斑时各时间段的 RMS（< 0.1 dB）。"""
    if "gpu" not in backends:
        pytest.skip("没有可用的 CUDA 显卡")
    step = 0.25e-3 if N <= 16 else 0.5e-3                   # 64 阵元用粗网格：CPU 参考的冷帧（走时表、FMC）省一半时间
    ctx = {be: _ctx(lib, be)[0] for be in ("cpu", "gpu")}
    try:
        for mode in ("sscan", "tfm", "multiview_tfm"):
            out = {be: _native(lib, ctx[be], _weld(N, mode, step=step)) for be in ctx}
            e = _relerr(out["gpu"]["image"], out["cpu"]["image"])
            assert e < TOL, f"{N} 阵元 {mode}：GPU 与 CPU 图像相对误差 {e:.3g}"
            assert _relerr(out["gpu"]["ascan"], out["cpu"]["ascan"]) < TOL
        assert _relerr(out["gpu"]["fmc"], out["cpu"]["fmc"]) < TOL          # GPU 融合散射与散斑均逐样点对照
        for be in ctx:
            _assert_reciprocal(out[be]["fmc"], f"{N} 阵元焊缝 [{be}]")
        sp = {be: _native(lib, ctx[be], _weld(N, "tfm", flaws=False, backwall=False, step=step))["fmc"] for be in ctx}
        env = np.sqrt(np.mean(sp["cpu"] ** 2, (0, 1)))
        live = np.arange(*np.flatnonzero(env > 0.1 * env.max())[[0, -1]] + [0, 1])
        for seg in np.array_split(live, 6):
            r = [np.sqrt(np.mean(sp[be][..., seg] ** 2)) for be in ("gpu", "cpu")]
            assert abs(20 * np.log10(r[0] / r[1])) < 0.1
    finally:
        for c in ctx.values():
            lib.undt_destroy(c)


def test_all_reciprocal_views_share_fmc(lib, backends):
    paths = ("L", "T", "LL", "LT", "TL", "TT")
    pairs = list(combinations_with_replacement(paths, 2))
    # 电子噪声打破收发互易，缺省输出也须保留两方向最大值。每一位直接用同一 FMC 的 Python DAS 独立核对。
    from undt.imaging import tfm_views
    job = dict(CASES["converted_single"], noise_rms=2e-6)
    job.pop("views")
    engine = Engine()
    probe = WedgeArray(n_el=6, x_center=-0.03)
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            default = _native(lib, ctx, job)
            res = default["res"]
            xx, zz = np.meshgrid(res.x0 + res.step*np.arange(res.nx), res.z0 + res.step*np.arange(res.nz))
            real = zz <= job["part"]["T"]
            pts = np.c_[xx[real], zz[real]]
            legs = {p: engine._tau(probe, MATERIALS["rexolite"], MATERIALS["carbon_steel"], p, job["part"]["T"], pts) for p in paths}
            singles = {}
            for a, b in pairs:
                one = _native(lib, ctx, dict(job, views=[[a,b]]))
                assert one["res"].fmc_ms == 0 and np.array_equal(one["fmc"], default["fmc"])
                directions = [(legs[a], legs[b])] if a == b else [(legs[a], legs[b]), (legs[b], legs[a])]
                reference = np.maximum.reduce(tfm_views(default["fmc"], res.fs, directions))
                assert _relerr(one["image"][real], reference) < TOL, (be, a, b)
                singles[a, b] = one["image"]
            assert np.array_equal(default["image"], np.maximum.reduce([singles["T","T"], singles["T","TT"], singles["TT","TT"]]), equal_nan=True)
            all_views = _native(lib, ctx, dict(job, views=pairs))
            assert all_views["res"].fmc_ms == 0
            assert np.array_equal(all_views["image"], np.maximum.reduce(list(singles.values())), equal_nan=True)
        finally:
            lib.undt_destroy(ctx)


def test_view_validation(lib):
    job = dict(CASES["contact_tfm"], mode="multiview_tfm", views=[["T","TL"]])
    with pytest.raises(ValueError, match="接触式.*含 T"):
        Engine().compute(job)
    for bad in ([], [["T"]], [["T","TTT"]]):
        with pytest.raises(ValueError, match="views"):
            Engine().compute(dict(job, views=bad))
    ctx = lib.undt_create()
    try:
        keep, res = [], Result()
        q = _cjob(job, keep)
        for mask, why in ((q.view_mask, "接触式"), (1 << 21, "bit 0..20")):
            q.view_mask = mask
            assert lib.undt_compute(ctx, C.byref(q), C.byref(res)) == -1
            assert why in res.error.decode("utf-8")
    finally:
        lib.undt_destroy(ctx)


def test_fresnel_block_outside_gpu_table(lib, backends):
    if "gpu" not in backends:
        pytest.skip("没有可用的 CUDA 显卡")
    # 很长的阵元令线缺陷超出 GTab。CPU 精确支路只接手这个块，点状气孔仍使用同一 CUDA 上下文。
    job = _weld(6, "tfm", speckle="none", backwall=False, step=1e-3)
    job["probe"]["elevation"] = 0.5
    outputs = []
    for be in ("cpu", "gpu"):
        ctx, _ = _ctx(lib, be)
        try:
            outputs.append(_native(lib, ctx, job)["fmc"])
        finally:
            lib.undt_destroy(ctx)
    assert _relerr(*outputs) < TOL


def test_gpu_fault_falls_back_to_cpu(lib, backends, tmp_path, monkeypatch):
    """计算中途显卡出错（UNDT_GPU_FAULT 模拟）：这一帧照常算成（整帧改用 CPU），后端说明写明原因，之后一直用 CPU。"""
    binary = DLL.read_bytes()
    assert all("UNDT_GPU_FAULT".encode(codec) not in binary for codec in ("ascii", "utf-16le"))
    if "gpu" not in backends:
        pytest.skip("没有可用的 CUDA 显卡")
    # 单独的 CMake 缓存、输出目录和进程环境；发布 DLL 在同一环境下必须继续使用 GPU。
    source = Path(__file__).resolve().parents[2] / "engine"
    cmake = os.environ.get("UNDT_CMAKE") or shutil.which("cmake")   # build.bat 会把找到的 VS 自带 cmake 写进 UNDT_CMAKE
    if not cmake:
        pytest.skip("没有 cmake，建不了带测试钩子的 DLL")
    subprocess.run([cmake, "-S", str(source), "-B", str(tmp_path), "-A", "x64", "-DUNDT_TEST_HOOKS=ON"], check=True)
    subprocess.run([cmake, "--build", str(tmp_path), "--config", "Release"], check=True)
    hooked = _load(tmp_path / "Release" / "undt.dll")
    job = dict(_weld(8, "multiview_tfm"), views=[["T", "TL"]])
    prod, _ = _ctx(lib, "gpu")
    g, info = _ctx(hooked, "gpu")
    c, _ = _ctx(hooked, "cpu")
    try:
        assert info.startswith("CUDA: ")
        monkeypatch.setenv("UNDT_GPU_FAULT", "1")
        _native(lib, prod, job)
        keep, res = [], Result()
        assert hooked.undt_compute(g, C.byref(_cjob(job, keep)), C.byref(res)) == 0, res.error
        got = np.ctypeslib.as_array(res.image, (res.nz, res.nx)).copy()
        info = hooked.undt_backend_info(g).decode("utf-8")
        assert info.startswith("CPU (") and "UNDT_GPU_FAULT" in info, info
        reference = _native(hooked, c, job)
        assert np.array_equal(got, reference["image"], equal_nan=True)
        rf = np.ctypeslib.as_array(res.fmc, (res.n_el, res.n_el, res.n_t))
        assert np.array_equal(rf, reference["fmc"])
        assert _native(hooked, g, job)["res"].fmc_ms == 0
    finally:
        lib.undt_destroy(prod)
        hooked.undt_destroy(g)
        hooked.undt_destroy(c)


def test_64_elements_match_python(lib, backends):
    """64 阵元对本库（单波型、纯 2D、横通孔，小网格：本库在大阵元下慢），两个后端都比。"""
    job = _case(mode="tfm", probe=dict(n_el=64, x_center=-0.04, elevation=0.0), backwall=True,
                grid=dict(x=[-0.03, 0.03], z=[1e-3, 25e-3], step=0.5e-3), flaws=[dict(type="sdh", center=[0.005, 0.012], radius=1e-3, y=[0, 1])])
    r, img = _python(Engine(), job)
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            e = _relerr(_native(lib, ctx, job)["image"], img)
            assert e < TOL, f"64 阵元 [{be}]：图像相对误差 {e:.3g}"
        finally:
            lib.undt_destroy(ctx)


def test_pore_y_scan_dac(lib):
    """球孔沿焊缝扫查与深度 DAC：DLL 与 Python 每个位置的峰值一致。"""
    ctx = lib.undt_create()
    eng = Engine()
    try:
        for yc_off in (0.0, 1e-3, 3e-3, 6e-3):
            for z in (6e-3, 12e-3, 30e-3):
                job = _case(mode="tfm", part=dict(T=40e-3), grid=dict(x=[-0.06, 0.06], z=[1e-3, 40e-3], step=0.5e-3),
                            probe=dict(elevation=10e-3),
                            flaws=[dict(type="pore", center=[0.01, z], radius=1e-3, y_center=0.22 + yc_off)])
                nat, (_, img) = _native(lib, ctx, job), _python(eng, job)
                assert _relerr(nat["image"], img) < TOL
    finally:
        lib.undt_destroy(ctx)


def test_speckle_statistics(lib):
    """散斑随机数两边不同，只比统计：12 个独立截面（相距 10 mm，大于 y 向相关半宽 2 mm），FMC 全部收发对的散斑能量。
    全时段合计 RMS 偏差 < 0.3 dB；6 个时间段（对应深度段）各自的偏差 < max(0.3 dB, 3 倍截面间标准误)。
    32 个截面实测各段 −0.22 ~ +0.29 dB，都在 2 倍标准误（±0.15 ~ 0.34 dB）内；单段要稳定压到 0.3 dB 以内需要上百个截面，
    TFM 图像的独立散斑格更少（4 个截面时同一深度段起伏可达 1.4 dB），所以比 FMC。两边种子固定，结果每次相同。"""
    ctx = lib.undt_create()
    eng = Engine()
    acc = {"n": [], "p": []}
    try:
        for y in 0.1 + 0.01 * np.arange(12):
            job = _case(mode="tfm", part=dict(speckle="medium"), probe=dict(y=float(y)), grid=dict(x=[-0.04, 0.02], step=0.5e-3))
            acc["n"].append(np.mean(_native(lib, ctx, job)["fmc"] ** 2, (0, 1)))
            _python(eng, job)
            acc["p"].append(np.mean(eng._fmc[1] ** 2, (0, 1)))
    finally:
        lib.undt_destroy(ctx)
    n, p = np.array(acc["n"]), np.array(acc["p"])                    # (截面, n_t)：各截面各时刻的平均功率
    env = np.sqrt(p.mean(0))
    live = np.arange(*np.flatnonzero(env > 0.1 * env.max())[[0, -1]] + [0, 1])   # 有散斑回波的时间段
    db = lambda a, b: 10 * np.log10(a.sum() / b.sum())
    assert abs(db(n[:, live], p[:, live])) < 0.3
    for seg in np.array_split(live, 6):
        en, ep = n[:, seg].sum(1), p[:, seg].sum(1)
        se = 10 / np.log(10) * np.sqrt(len(en)) * np.hypot(en.std() / en.sum(), ep.std() / ep.sum())
        assert abs(db(en, ep)) < max(0.3, 3 * se), f"t[{seg[0]}:{seg[-1]}] 偏差 {db(en, ep):+.2f} dB，标准误 {se:.2f} dB"


# ---------------- ABI 3（SPEC §10） ----------------

@pytest.mark.parametrize("name", ["converted_single", "contact_multiview"])
def test_want_views(lib, backends, name):
    """want_views = 1（只有 C ABI）：一次 DAS 返回全部合法单视图（有楔块 21 张、接触式 L-L / L-LL / LL-LL 3 张，按位号升序），
    每张与同一 DLL 单看（view_mask = 1<<位）逐位相同、与本库 views = [[a, b]] 相对误差 < 1e-4；主 image 与 want_views = 0 逐位相同，
    切 want_views 不重算 FMC。加电子噪声（两边随机数不同）时只比 DLL 自身：非对角视图仍取两个方向的最大。"""
    job = {k: v for k, v in CASES[name].items() if k != "views"}
    pairs = list(combinations_with_replacement(("L", "T", "LL", "LT", "TL", "TT"), 2))
    eng, ref = Engine(), {}
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            for jb in (job, dict(job, noise_rms=2e-6)):
                base = _native(lib, ctx, jb)
                allv = _native(lib, ctx, jb, want_views=1)
                res = allv["res"]
                bits = [b for b in range(21) if res.view_bits >> b & 1]
                assert res.fmc_ms == 0 and res.n_views == len(bits) == (21 if jb["wedge"] else 3)
                assert bits == (list(range(21)) if jb["wedge"] else [0, 2, 11])
                assert np.array_equal(allv["image"], base["image"], equal_nan=True)
                for img, b in zip(allv["views"], bits):
                    one = _native(lib, ctx, dict(jb, views=[list(pairs[b])]))
                    assert one["res"].fmc_ms == 0 and one["res"].n_views == 0
                    assert np.array_equal(img, one["image"], equal_nan=True), (be, pairs[b])
                    if "noise_rms" not in jb:
                        if b not in ref:
                            ref[b] = _python(eng, dict(jb, views=[list(pairs[b])]))[1]
                        assert _relerr(img, ref[b]) < TOL, (be, pairs[b], _relerr(img, ref[b]))
            assert _native(lib, ctx, dict(job, mode="tfm"), want_views=1)["res"].n_views == 0   # 其他模式忽略
        finally:
            lib.undt_destroy(ctx)


def test_t0_window(lib, backends):
    """采集窗起点：自动（t0 < 0）的图像与 t0 = 0 一致（< 1e-4）且 n_t 不变长；t0 > 0 取 min(t0, t_safe) 再落到采样格。"""
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            for name in ("sdh_T_tfm", "sdh_all_multiview", "sdh_L_sscan", "contact_t0_request"):
                job = {k: v for k, v in CASES[name].items() if k != "t0"}
                zero, auto = _native(lib, ctx, job), _native(lib, ctx, dict(job, t0=-1.0))
                safe = auto["res"].t0
                assert zero["res"].t0 == 0 and safe > 0 and auto["res"].n_t <= zero["res"].n_t, name
                assert _relerr(auto["image"], zero["image"]) < TOL, name
                for want in (0.5 * safe, 2 * safe):
                    got = _native(lib, ctx, dict(job, t0=want))["res"]
                    assert got.t0 == math.floor(min(want, safe) * got.fs) / got.fs, (name, want)
        finally:
            lib.undt_destroy(ctx)


def _peak_t(rf, t0, fs):
    return t0 + np.abs(rf).max((0, 1)).argmax() / fs


def test_offplane_point_flaw_window(lib, backends):
    """#3（SPEC §11.1）：600 mm 板、接触式 5 MHz 纵波、气孔深 597 mm、离面 200 mm。窗尾含出平面延时后 n_t 512 → 1024，
    Python / CPU / GPU 的 t0、n_t 相同、FMC 对本库 < 1e-4，回波峰都在 214.69 μs（旧窗折返到 201.56 μs）。"""
    job = _case(mode="tfm", wedge=None, wave="L", backwall=False, t0=-1.0,
                probe=dict(n_el=16, x_center=0.0, wedge_deg=0.0, height=0.0, elevation=10e-3, y=0.22, f0=5e6),
                part=dict(T=0.6), grid=dict(x=[-0.03, 0.03], z=[0.59, 0.6], step=1e-3),
                flaws=[dict(type="pore", center=[0.0, 0.597], radius=1e-3, y_center=0.42)])
    # 图像比到回波聚焦处（展开坐标 633 mm）：只看 590–600 mm 时整片是旁瓣，|Σ| 比各项和小几个量级，GPU DAS 内层单精度（SPEC §9）
    # 的舍入被放大（实测 GPU 对 CPU 2e-4，2.25 MHz 时 2%）；含聚焦回波时 2.6e-7
    wide = dict(job, grid=dict(job["grid"], z=[0.59, 0.65]))
    eng = Engine()
    img_wide = _python(eng, wide)[1]
    r, _ = _python(eng, job)
    t_py = _peak_t(eng._fmc[1], r["t0"], r["fs"])
    assert r["n_t"] == 1024 and abs(t_py - 214.69e-6) < 0.05e-6
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            nat = _native(lib, ctx, job)
            res = nat["res"]
            assert res.n_t == r["n_t"] and abs(res.t0 - r["t0"]) < 1e-12, be
            assert _relerr(nat["fmc"], eng._fmc[1]) < TOL, be
            assert abs(_peak_t(nat["fmc"], res.t0, res.fs) - t_py) < 0.5 / res.fs, be
            assert _relerr(_native(lib, ctx, wide)["image"], img_wide) < TOL, be
        finally:
            lib.undt_destroy(ctx)


def test_auto_t0_keeps_wedge_reverb(lib, backends):
    """#5（SPEC §11.2）：100 mm 板、15 mm 楔块、开楔块混响（+20 dB）。自动 t0 在最早的楔块界面回波 t_ij 之前（旧版 40.24 μs，混响整段在窗外）、
    与本库相同；同一后端的自动窗 FMC 与 t0 = 0 的重叠样点相同（混响按绝对时刻生成、n_t 不变），混响主峰的时刻不变。"""
    job = _case(mode="tfm", backwall=True, wedge_reverb_db=20.0, part=dict(T=0.1), probe=dict(x_center=-0.03),
                grid=dict(x=[-0.04, 0.03], z=[1e-3, 0.1], step=1e-3))   # 网格到底面：两个窗 n_t 同为 2560，频率格与混响随机谱相同
    r, _ = _python(Engine(), dict(job, t0=-1.0))
    el = WedgeArray(n_el=16, x_center=-0.03).elements()
    t_ij = np.hypot(el[:, None, 0] - el[None, :, 0], el[:, None, 1] + el[None, :, 1]) / MATERIALS["rexolite"].cl
    assert 0 < r["t0"] < t_ij.min() - 2e-6
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            zero, auto = _native(lib, ctx, job), _native(lib, ctx, dict(job, t0=-1.0))
            res = auto["res"]
            assert res.n_t == zero["res"].n_t == r["n_t"] and abs(res.t0 - r["t0"]) < 1e-12, be
            k, n = round(res.t0 * res.fs), res.n_t - round(res.t0 * res.fs)
            assert np.abs(auto["fmc"][..., :n] - zero["fmc"][..., k:]).max() < 1e-9 * np.abs(zero["fmc"]).max(), be
            t_pk = _peak_t(zero["fmc"], 0.0, res.fs)
            assert t_ij.min() <= t_pk < t_ij.max() + 10e-6 and abs(_peak_t(auto["fmc"], res.t0, res.fs) - t_pk) < 0.5 / res.fs, be
        finally:
            lib.undt_destroy(ctx)


def _deep(**kw):
    """Ø400 × 400 mm 锻件端面式的大厚度：T = 400 mm、接触式纵波 16 阵元、1 mm 网格 z 0..400 mm（走时表 H = 1 mm）、t0 自动。"""
    return _case(**dict(dict(mode="tfm", wedge=None, wave="L", backwall=True, t0=-1.0,
                             probe=dict(n_el=16, x_center=0.0, wedge_deg=0.0, height=0.0, elevation=10e-3, y=0.22),
                             part=dict(T=0.4), grid=dict(x=[-0.03, 0.03], z=[0.0, 0.4], step=1e-3),
                             flaws=[dict(type="sdh", center=[0.01, 0.30], radius=1e-3, y=[0, 1]),
                                    dict(type="fbh", center=[-0.01, 0.35], diameter=3e-3, angle_deg=0.0, y_center=0.22)]), **kw))


def test_deep_part(lib, backends):
    """大厚度：300 / 350 mm 处的横通孔与平底孔 + 底面，两个后端对本库（FMC、图像、t0、n_t），t0 自动与 t0 = 0 一致；
    只有低档散斑时，4 个截面（相距 10 mm）FMC 各深度段的 RMS 对本库 < max(0.3 dB, 3 倍截面间标准误)。"""
    job, eng = _deep(), Engine()
    r, img = _python(eng, job)
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            nat = _native(lib, ctx, job)
            res = nat["res"]
            assert res.n_t == r["n_t"] and abs(res.t0 - r["t0"]) < 1e-12 and res.t0 > 90e-6   # 横通孔顶 299 mm 的往返 − 前沿
            assert _relerr(nat["fmc"], eng._fmc[1]) < TOL and _relerr(nat["image"], img) < TOL
            assert _relerr(_native(lib, ctx, dict(job, t0=0.0))["image"], nat["image"]) < TOL
        finally:
            lib.undt_destroy(ctx)
    sp = _deep(flaws=[], backwall=False, t0=0.0, part=dict(T=0.4, speckle="low"))
    ctx, _ = _ctx(lib, backends[-1])
    acc = {"n": [], "p": []}
    try:
        for y in 0.1 + 0.01 * np.arange(4):
            job = dict(sp, probe=dict(sp["probe"], y=float(y)))
            acc["n"].append(np.mean(_native(lib, ctx, job)["fmc"] ** 2, (0, 1)))
            _python(eng, job)
            acc["p"].append(np.mean(eng._fmc[1] ** 2, (0, 1)))
    finally:
        lib.undt_destroy(ctx)
    n, p = np.array(acc["n"]), np.array(acc["p"])
    fs = 25e6                                                                      # 自动采样率（2.25 MHz 探头）
    for seg in np.array_split(np.arange(int(2 * 0.01 / 5900 * fs), int(2 * 0.39 / 5900 * fs)), 6):   # 深度 10..390 mm 的直射段
        en, ep = n[:, seg].sum(1), p[:, seg].sum(1)
        se = 10 / np.log(10) * np.sqrt(len(en)) * np.hypot(en.std() / en.sum(), ep.std() / ep.sum())
        db = 10 * np.log10(en.sum() / ep.sum())
        assert abs(db) < max(0.3, 3 * se), f"t[{seg[0]}:{seg[-1]}] 偏差 {db:+.2f} dB，标准误 {se:.2f} dB"


def test_memory_guard(lib):
    """大作业在分配前按估算的峰值内存拒收（> 2 GB，SPEC §10.7）：返回 UNDT_ERROR 和中文原因，不崩溃，同一 ctx 之后照常可用。"""
    big = _case(mode="multiview_tfm", wedge=None, wave="L", all_modes=True, backwall=True, flaws=[],
                probe=dict(n_el=128, x_center=0.0, wedge_deg=0.0, height=0.0, elevation=0.0), part=dict(T=0.6),
                grid=dict(x=[-0.3, 0.3], z=[0.0, 0.6], step=0.5e-3))
    ctx = lib.undt_create()
    try:
        keep, res = [], Result()
        assert lib.undt_compute(ctx, C.byref(_cjob(big, keep)), C.byref(res)) == -1
        assert "2 GB" in res.error.decode("utf-8") and "t0" in res.error.decode("utf-8")
        assert _native(lib, ctx, CASES["sdh_T_tfm"])["res"].status == 0
    finally:
        lib.undt_destroy(ctx)


def test_grain_table_step(lib, backends):
    """晶粒表步长 h_g = max(0.5 mm, min(grid_step, 1 mm))（SPEC §10.8）：同一组晶粒（网格范围相同），1 mm 网格换 0.5 mm 网格
    必须重算 FMC（h_g 进缓存键），10..390 mm 各深度段散斑 RMS 差 < 0.1 dB（实测 ≤ 0.003 dB；最浅几毫米近场插值差约 0.6 dB）。"""
    sp = _deep(flaws=[], backwall=False, t0=0.0, part=dict(T=0.4, speckle="low"))
    seg = np.array_split(np.arange(int(2 * 0.01 / 5900 * 25e6), int(2 * 0.39 / 5900 * 25e6)), 6)
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            a = _native(lib, ctx, dict(sp, grid=dict(sp["grid"], step=1e-3)))
            b = _native(lib, ctx, dict(sp, grid=dict(sp["grid"], step=0.5e-3)))
        finally:
            lib.undt_destroy(ctx)
        assert b["res"].fmc_ms > 0 and a["fmc"].shape == b["fmc"].shape
        pa, pb = (np.mean(x["fmc"] ** 2, (0, 1)) for x in (a, b))
        for s in seg:
            assert abs(10 * np.log10(pa[s].sum() / pb[s].sum())) < 0.1, (be, s[0])


# ---------------- ABI 4 增量（SPEC §12）：标定复谱句柄与线性幅值模式 ----------------

FS = 25e6


def _s_cal(tau):
    """非高斯复谱：双峰幅度 + 非线性相位 + 线性相位 e^{+i2πfτ}，0.25 MHz 粗网格从 0.5 MHz 一直到 fs/2（末点虚部非零，Nyquist 频点在带内），
    6.0、6.25 MHz 两点置零（带内缺口：C++ 缺口频点进表、谱值置 0，Python 是布尔掩码）。"""
    f = np.arange(0.5e6, FS / 2 + 1, 0.25e6)
    s = (np.exp(-((f - 4e6) / 2.5e6) ** 2) + 0.4 * np.exp(-((f - 8.5e6) / 2e6) ** 2) + 0.05) \
        * np.exp(1j * (0.8 * np.sin(f / 1.7e6) + 2 * np.pi * f * tau))
    s[(f >= 6e6) & (f <= 6.25e6)] = 0
    return f, s


def _cal(f, s, tau):
    """Python 作业里的标定字段（DLL 作业由 _cjob 组装，不看这两项）。"""
    return dict(amplitude_mode="calibrated_linear_rf", spectrum=dict(f_hz=f, re=s.real, im=s.imag, interp_delay_s=tau))


def _handle(lib, f, s, tau, **desc):
    """标定复谱 → (状态, 句柄)；desc 改描述符字段（校验用）。create 返回前已拷贝数组，这里的 numpy 数组用完即可释放。"""
    arr = [np.ascontiguousarray(a, float) for a in (f, s.real, s.imag)]
    d = SpecDesc(48, 1, len(f), 0, *(a.ctypes.data_as(C.POINTER(D)) for a in arr), tau)
    for k, v in desc.items():
        setattr(d, k, v)
    h = P(1)                                      # 非空初值：失败时 create 必须写回 NULL
    return lib.undt_spectrum_create_v4(C.byref(d), C.byref(h)), h


# 名义 5 MHz / 2.25 MHz 探头（采样率检查、窗尾长仍按名义 f0 / bw），fs 给定 25 MHz；标定谱一直到 12.5 MHz
CAL = {
    "contact": _contact(mode="tfm", fs=FS, all_modes=True, ascan_angle=10.0, probe=dict(CONTACT["probe"], n_el=8, f0=5e6, elevation=0.0),
                        grid=dict(x=[-0.01, 0.015], z=[1e-3, 19e-3], step=0.25e-3)),
    "wedge": _case(mode="tfm", fs=FS, ascan_angle=55.0, probe=dict(n_el=8), grid=dict(x=[-0.04, 0.01], z=[1e-3, 25e-3], step=0.25e-3),
                   flaws=[dict(type="sdh", center=[-0.01, 0.012], radius=1e-3, y=[0, 1])]),
}
ONE_VIEW = {"contact": [["L", "L"]], "wedge": [["T", "T"]]}


def test_v4_legacy_is_bit_identical_to_v3(lib, backends):
    """undt_compute_v4(LEGACY, NULL) 与 undt_compute 逐位相同：各自新建 ctx（不靠缓存），图像、FMC、A 扫、逐视图图都比。"""
    for be in backends:
        for name in ("sdh_T_tfm", "crack_ptd_rf", "backwall_rough_L", "fbh_disc", "contact_multiview"):
            out = []
            for amp in (None, 0):
                ctx, _ = _ctx(lib, be)
                try:
                    out.append(_native(lib, ctx, CASES[name], want_views=int(name == "contact_multiview"), amp=amp))
                finally:
                    lib.undt_destroy(ctx)
            for k in ("image", "fmc", "ascan", "views"):
                assert (k in out[0]) == (k in out[1]), (be, name, k)
                assert k not in out[0] or np.array_equal(out[0][k], out[1][k], equal_nan=True), (be, name, k)


@pytest.mark.parametrize("name", sorted(CAL))
def test_calibrated_spectrum_matches_python(lib, backends, name):
    """标定模式（S_cal 非高斯、带线性相位、支撑到 fs/2 且末点虚部非零、带内有缺口）：DLL 的 FMC、A 扫、TFM、单视图多视图
    对本库（CalibratedProbe）相对误差 < 1e-4，FMC 收发互易。"""
    tau = 0.3e-6
    f, s = _s_cal(tau)
    job = dict(CAL[name], **_cal(f, s, tau))
    jobs = {"tfm": job, "multiview_tfm": dict(job, mode="multiview_tfm", views=ONE_VIEW[name])}
    eng = Engine()
    ref = {m: _python(eng, jb) for m, jb in jobs.items()}
    fmc = eng._fmc[1]                                                      # 两个模式同一 FMC（缓存命中）
    band = _band(CalibratedProbe(f_cal=f, s_cal=s, interp_delay=tau), np.fft.rfftfreq(fmc.shape[-1], 1 / FS))
    on = np.flatnonzero(band)
    assert band[-1] and len(on) < on[-1] - on[0] + 1                       # 这一例确实走到 Nyquist 只取实部与带内缺口
    st, h = _handle(lib, f, s, tau)
    assert st == 0 and h.value
    try:
        for be in backends:
            ctx, _ = _ctx(lib, be)
            try:
                for m, jb in jobs.items():
                    r, img = ref[m]
                    nat = _native(lib, ctx, jb, amp=1, spec=h)
                    res = nat["res"]
                    assert res.n_t == r["n_t"] and res.fs == FS and abs(res.t0 - r["t0"]) < 1e-12, (name, be, m)
                    assert _relerr(nat["fmc"], fmc) < TOL, (name, be, m, _relerr(nat["fmc"], fmc))
                    assert _relerr(nat["image"], img) < TOL, (name, be, m, _relerr(nat["image"], img))
                    assert _relerr(nat["ascan"], r["ascan"].real) < TOL, (name, be, m, _relerr(nat["ascan"], r["ascan"].real))
                _assert_reciprocal(nat["fmc"], f"标定复谱 {name} [{be}]")
            finally:
                lib.undt_destroy(ctx)
    finally:
        lib.undt_spectrum_release_v4(h)


def test_calibrated_delay_and_scale_are_exact(lib, backends):
    """同一 ctx、两个句柄：S1 = 3.7·S0·e^{+i2πf·10/fs}，interp_delay 跟着加 10/fs → FMC1 = 3.7·roll(FMC0, 10)（循环合成），
    主峰晚 10 个样点、fmc_peak 比 3.7；A 扫同样平移（输出是 float32，比到 1e-6）。"""
    tau0 = 0.3e-6
    f, s0 = _s_cal(tau0)
    (st0, h0), (st1, h1) = _handle(lib, f, s0, tau0), _handle(lib, f, 3.7 * s0 * np.exp(2j * np.pi * f * 10 / FS), tau0 + 10 / FS)
    assert st0 == st1 == 0
    try:
        for be in backends:
            ctx, _ = _ctx(lib, be)
            try:
                a, b = (_native(lib, ctx, CAL["contact"], amp=1, spec=h) for h in (h0, h1))
                ref = 3.7 * np.roll(a["fmc"], 10, axis=-1)
                assert np.abs(b["fmc"] - ref).max() < 1e-12 * np.abs(ref).max(), (be, _relerr(b["fmc"], ref))
                k0, k1 = (np.abs(x["fmc"]).max((0, 1)).argmax() for x in (a, b))
                assert k1 == (k0 + 10) % a["res"].n_t and abs(b["res"].fmc_peak / a["res"].fmc_peak - 3.7) < 1e-12, be
                assert _relerr(b["ascan"], 3.7 * np.roll(a["ascan"], 10)) < 1e-6, be
            finally:
                lib.undt_destroy(ctx)
    finally:
        for h in (h0, h1):
            lib.undt_spectrum_release_v4(h)


def test_calibrated_delay_extends_the_window(lib, backends, monkeypatch):
    """#11（SPEC §12.6）：S_cal 带 13.96 μs（349 个样点）整体延时、深 25 mm 横通孔、fs = 25 MHz。只按几何定窗是 n_t = 512，
    22.72 μs 的回波折返到 2.24 μs；Python / CPU / GPU 都按 cal_late 加长到 1024：t0、n_t 相同，FMC 对本库 < 1e-4、GPU 对 CPU < 1e-4，
    回波峰正好比 τ = 0 晚 349 点；本库同一调用强制 4096 点长窗，前 1024 点与自动窗一致（只差带边跳变的泄漏）。"""
    import undt.engine as E
    seen, real = {}, E.simulate_fmc
    monkeypatch.setattr(E, "simulate_fmc", lambda *a, **k: seen.update(a=a, k=k) or real(*a, **k))
    tau = 13.96e-6
    job = _contact(mode="tfm", fs=FS, backwall=False, all_modes=False, probe=dict(CONTACT["probe"], n_el=8, f0=5e6, elevation=0.0),
                   part=dict(T=26e-3), grid=dict(x=[-1e-3, 1e-3], z=[24e-3, 26e-3], step=1e-3),
                   flaws=[dict(type="sdh", center=[0.0, 25e-3], radius=1e-3, y=[0, 1])])
    peak = lambda rf: int(np.abs(rf).max((0, 1)).argmax())
    eng = Engine()
    r0 = eng.compute(dict(job, **_cal(*_s_cal(0.0), 0.0)))
    k0 = peak(eng._fmc[1])
    r1 = eng.compute(dict(job, **_cal(*_s_cal(tau), tau)))
    fmc = eng._fmc[1]
    a = list(seen["a"])
    a[7] = 4096
    long = real(*a, **seen["k"])
    assert (r0["n_t"], r1["n_t"], r1["t0"]) == (512, 1024, 0.0) and peak(fmc) == k0 + 349
    assert _relerr(long[..., :1024], fmc) < 1e-3, _relerr(long[..., :1024], fmc)
    st, h = _handle(lib, *_s_cal(tau), tau)
    assert st == 0
    got = {}
    try:
        for be in backends:
            ctx, _ = _ctx(lib, be)
            try:
                nat = _native(lib, ctx, job, amp=1, spec=h)
                res = nat["res"]
                assert (res.n_t, res.t0) == (1024, 0.0) and peak(nat["fmc"]) == k0 + 349, be
                assert _relerr(nat["fmc"], fmc) < TOL, (be, _relerr(nat["fmc"], fmc))
                got[be] = nat["fmc"]
            finally:
                lib.undt_destroy(ctx)
    finally:
        lib.undt_spectrum_release_v4(h)
    if "gpu" in got:
        assert _relerr(got["gpu"], got["cpu"]) < TOL, _relerr(got["gpu"], got["cpu"])


def test_calibrated_noise_is_absolute(lib, backends):
    """标定模式的电子噪声：job.noise_rms 的绝对值，整链响应之后注入一次，不按 fmc_peak 缩放。(加噪 − 不加噪) 换一组缺陷、没有缺陷
    都相同（差在舍入级），rms = noise_rms（±3 %）。"""
    tau = 0.3e-6
    f, s = _s_cal(tau)
    st, h = _handle(lib, f, s, tau)
    job = CAL["contact"]
    try:
        for be in backends:
            ctx, _ = _ctx(lib, be)
            try:
                nr, d = 1e-2 * _native(lib, ctx, job, amp=1, spec=h)["res"].fmc_peak, []
                for flaws in (job["flaws"], [dict(type="sdh", center=[-0.004, 0.006], radius=0.5e-3, y=[0, 1])], []):
                    clean, noisy = (_native(lib, ctx, dict(job, flaws=flaws, **kw), amp=1, spec=h) for kw in ({}, {"noise_rms": nr}))
                    assert noisy["res"].fmc_peak == clean["res"].fmc_peak and noisy["res"].n_t == clean["res"].n_t
                    d.append(noisy["fmc"] - clean["fmc"])
                for x in d[1:]:
                    assert x.shape == d[0].shape and np.abs(x - d[0]).max() < 1e-12 * nr, be
                assert abs(d[-1].std() / nr - 1) < 0.03, be
            finally:
                lib.undt_destroy(ctx)
    finally:
        lib.undt_spectrum_release_v4(h)


def test_calibrated_reference_halving_is_minus_6_dB(lib, backends):
    """线性幅值、不做峰值归一：参考谱减半，TFM 包络峰 20·log10 比 = −6.0206 dB（误差 < 1e-6 dB）。"""
    tau = 0.3e-6
    f, s = _s_cal(tau)
    (st0, h0), (st1, h1) = _handle(lib, f, s, tau), _handle(lib, f, 0.5 * s, tau)
    assert st0 == st1 == 0
    try:
        for be in backends:
            ctx, _ = _ctx(lib, be)
            try:
                a, b = (_native(lib, ctx, CAL["wedge"], amp=1, spec=h)["res"].envelope_peak.value for h in (h0, h1))
                assert abs(20 * np.log10(b / a) - 20 * np.log10(0.5)) < 1e-6, be
            finally:
                lib.undt_destroy(ctx)
    finally:
        for h in (h0, h1):
            lib.undt_spectrum_release_v4(h)


def test_calibrated_rejections_and_handle_validation(lib):
    """create：描述符每一项不合法都返回 UNDT_ERROR 且 *out = NULL；compute_v4：LEGACY 带句柄、标定缺句柄、未知模式、声场、楔块混响、
    自动采样率都拒收并写原因，之后同一 ctx 照常可用。"""
    tau = 0.3e-6
    f, s = _s_cal(tau)
    for kw in (dict(struct_size=40), dict(kind=0), dict(kind=2), dict(count=1), dict(count=1000001), dict(flags=1), dict(f_hz=None),
               dict(re=None), dict(im=None), dict(interp_delay_s=float("nan")), dict(interp_delay_s=float("inf"))):
        st, h = _handle(lib, f, s, tau, **kw)
        assert st == -1 and h.value is None, kw
    k = np.arange(len(f)) == 7
    nan_re, inf_im = s.copy(), s.copy()
    nan_re.real[7], inf_im.imag[7] = np.nan, np.inf
    for ff, ss in ((np.where(k, f[6], f), s), (f[::-1], s), (f - 1e6, s), (np.where(k, np.inf, f), s), (f, nan_re), (f, inf_im)):
        st, h = _handle(lib, ff, ss, tau)
        assert st == -1 and h.value is None
    st, h = _handle(lib, f, s, tau)
    assert st == 0 and h.value
    re, im = np.ascontiguousarray(s.real), np.ascontiguousarray(s.imag)    # 结构体里的指针不替 numpy 数组保活
    d = SpecDesc(48, 1, len(f), 0, _p(f), _p(re), _p(im), tau)
    assert lib.undt_spectrum_create_v4(None, C.byref(P(1))) == -1 and lib.undt_spectrum_create_v4(C.byref(d), None) == -1
    lib.undt_spectrum_release_v4(None)                                     # 空操作
    ctx = lib.undt_create()
    job = CAL["contact"]
    try:
        for jb, amp, spec, why in ((job, 0, h, "LEGACY"), (job, 1, None, "复谱句柄"), (job, 2, h, "amplitude_mode"),
                                   (dict(job, mode="beam_field"), 1, h, "声场"), (dict(job, wedge_reverb_db=-30.0), 1, h, "混响"),
                                   (dict(job, fs=0.0), 1, h, "采样率 fs")):
            keep, res = [], Result()
            assert lib.undt_compute_v4(ctx, C.byref(_cjob(jb, keep)), amp, spec, C.byref(res)) == -1
            assert why in res.error.decode("utf-8"), (why, res.error.decode("utf-8"))
        assert _native(lib, ctx, job, amp=1, spec=h)["res"].status == 0
    finally:
        lib.undt_destroy(ctx)
        lib.undt_spectrum_release_v4(h)


def test_calibrated_fmc_cache_keys_on_handle_id(lib, backends):
    """同一句柄再算 → fmc_ms = 0、FMC 逐位相同；释放后新建另一句柄（地址可能复用，键用的是进程内编号）→ 重算、FMC 不同；
    句柄全部释放后同一 ctx 切回 LEGACY → 重算（幅值模式进键）。"""
    tau = 0.3e-6
    f, s0 = _s_cal(tau)
    job = CAL["contact"]
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            st, h = _handle(lib, f, s0, tau)
            a, b = (_native(lib, ctx, job, amp=1, spec=h) for _ in range(2))
            assert a["res"].fmc_ms > 0 and b["res"].fmc_ms == 0 and np.array_equal(a["fmc"], b["fmc"]), be
            lib.undt_spectrum_release_v4(h)
            st, h = _handle(lib, f, 3.7 * s0 * np.exp(2j * np.pi * f * 10 / FS), tau + 10 / FS)
            c = _native(lib, ctx, job, amp=1, spec=h)
            lib.undt_spectrum_release_v4(h)
            assert c["res"].fmc_ms > 0 and not np.array_equal(c["fmc"], a["fmc"]), be
            assert _native(lib, ctx, job)["res"].fmc_ms > 0, be
        finally:
            lib.undt_destroy(ctx)


def test_calibration_disc_fbh_matches_native(lib, backends, monkeypatch):
    """标定内核的平底孔（undtcal._flaw：三维圆盘 DiscFBH）与 undt.dll 的 UNDT_FLAW_FBH 是同一个模型：拟合用的正演 = 引擎回放。
    接触式纵波、声轴上 Φ3 深 30 mm。引擎给了板厚会多算经底面的跳跃声路（约 20 µs 才到），所以只比 15 µs 之前的直达回波。"""
    import undt.engine as E
    from undt import undtcal
    from undt.forward import simulate_fmc
    seen, real = {}, E.simulate_fmc
    monkeypatch.setattr(E, "simulate_fmc", lambda *a, **k: seen.update(a=a, k=k) or real(*a, **k))
    job = _contact(mode="tfm", backwall=False, part=dict(T=60e-3), grid=dict(x=[-0.01, 0.01], z=[25e-3, 35e-3], step=0.5e-3),
                   flaws=[dict(type="fbh", center=[0.0, 0.03], diameter=3e-3, angle_deg=0.0, y_center=CONTACT["probe"]["y"])])
    r, img = _python(Engine(), job)
    probe, wedge, part, _, flaws, wave, fs, n_t = seen["a"][:8]
    fl = undtcal._flaw(dict(kind="fbh", center_m=[0.0, 0.03], diameter_m=3e-3))
    assert wedge is None and wave == "L" and type(flaws[0]) is type(fl) and (flaws[0].center, flaws[0].diameter) == (fl.center, fl.diameter)
    t0 = seen["k"].get("t0", 0.0)
    cal = simulate_fmc(probe, None, part, None, [fl], "L", fs, n_t, t0=t0)       # 标定内核的调用方式：没有板厚、y = y_center = 0
    k = int((15e-6 - t0) * fs)
    assert np.abs(cal[..., :k]).max() > 0.5 * np.abs(cal).max()
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            nat = _native(lib, ctx, job)
            assert _relerr(nat["fmc"][..., :k], cal[..., :k]) < TOL and _relerr(nat["image"], img) < TOL
        finally:
            lib.undt_destroy(ctx)


# ---------------- ABI 5 增量（SPEC §13）：CTFM 分组发射 ----------------

CTFM = {
    "contact_tfm": dict(CASES["contact_tfm"], tx=dict(first=1, count=5, step=3)),              # 16 阵元：4 次发射
    "contact_multiview": dict(CASES["contact_multiview"], tx=dict(first=0, count=4, step=2)),  # 7 次；带 ascan_angle，CTFM 没有 A 扫
    "wedge_tfm": dict(CASES["sdh_T_tfm"], tx=dict(first=2, count=8, step=3)),                  # 3 次
    "wedge_mixed_views": dict(CASES["mixed_fusion"], tx=dict(first=0, count=3, step=1)),       # 6 阵元：4 次；非对角视图两个方向取大
}


def _rows_sum(fmc, tx):
    """单阵元 FMC 的发射行按 CTFM 计划分组相加（forward.tx_sum）。"""
    from undt.forward import tx_sum
    return tx_sum(fmc, (tx["first"], tx["count"], tx["step"]))


@pytest.mark.parametrize("name", sorted(CTFM))
def test_ctfm_matches_python(lib, backends, name):
    """CTFM：DLL（CPU / GPU）的每次发射数据 (A, N, n_t)、fmc_peak、TFM / 多视图图像对本库 < 1e-4；没有 A 扫（n_ascan = 0、angle = NaN）。
    DLL 的 CTFM 数据 = 同一 DLL 单阵元 FMC 的发射行分组相加（线性模型，频域先求和与时域求和只差舍入）。"""
    job = CTFM[name]
    eng = Engine()
    r, img = _python(eng, job)
    assert "ascan" not in r
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            nat = _native(lib, ctx, job)
            res = nat["res"]
            assert nat["fmc"].shape == eng._fmc[1].shape and res.n_el == job["probe"]["n_el"]
            assert _relerr(nat["fmc"], eng._fmc[1]) < TOL, (name, be, _relerr(nat["fmc"], eng._fmc[1]))
            assert res.n_t == r["n_t"] and abs(res.fmc_peak / r["fmc_peak"] - 1) < TOL
            e = _relerr(nat["image"], img)
            assert e < TOL, f"{name} [{be}]: 图像相对误差 {e:.3g}"
            assert res.n_ascan == 0 and not res.ascan_rf and not res.ray_t and math.isnan(res.angle)
            single = _native(lib, ctx, {k: v for k, v in job.items() if k != "tx"})["fmc"]
            assert np.abs(nat["fmc"] - _rows_sum(single, job["tx"])).max() < 1e-12 * np.abs(nat["fmc"]).max(), (name, be)
        finally:
            lib.undt_destroy(ctx)


def test_ctfm_calibrated_matches_python(lib, backends):
    """标定模式 + CTFM：S_cal 每个收发对乘一次（求和之前），DLL 的数据与图像对本库 < 1e-4，且 = 同一句柄单阵元 FMC 的分组和。"""
    tau = 0.3e-6
    f, s = _s_cal(tau)
    st, h = _handle(lib, f, s, tau)
    assert st == 0
    try:
        for name in sorted(CAL):
            tx = dict(first=0, count=3, step=2)                                      # 8 阵元：3 次
            job = dict(CAL[name], **_cal(f, s, tau), tx=tx)
            jobs = {"tfm": job, "multiview_tfm": dict(job, mode="multiview_tfm", views=ONE_VIEW[name])}
            eng = Engine()
            ref = {m: _python(eng, jb) for m, jb in jobs.items()}
            fmc = eng._fmc[1]
            for be in backends:
                ctx, _ = _ctx(lib, be)
                try:
                    for m, jb in jobs.items():
                        nat = _native(lib, ctx, jb, amp=1, spec=h)
                        assert _relerr(nat["fmc"], fmc) < TOL, (name, be, m, _relerr(nat["fmc"], fmc))
                        assert _relerr(nat["image"], ref[m][1]) < TOL, (name, be, m, _relerr(nat["image"], ref[m][1]))
                    single = _native(lib, ctx, CAL[name], amp=1, spec=h)["fmc"]
                    assert np.abs(nat["fmc"] - _rows_sum(single, tx)).max() < 1e-12 * np.abs(nat["fmc"]).max(), (name, be)
                finally:
                    lib.undt_destroy(ctx)
    finally:
        lib.undt_spectrum_release_v4(h)


def test_ctfm_trivial_plan_is_bit_identical(lib, backends):
    """undt_compute_v5 的 tx = NULL、{0, 1, 1} 与 undt_compute_v4(LEGACY, NULL)、undt_compute 逐位相同（各自新建 ctx）：
    图像、FMC、A 扫、逐视图图、fmc_peak、n_t 都比，扇扫、声场也照常（单阵元计划不算 CTFM，不拒收）。"""
    for be in backends:
        for name in ("sdh_T_tfm", "contact_multiview", "sdh_L_sscan", "beam_cw"):
            want = int(name == "contact_multiview")
            out = []
            for kw in (dict(), dict(amp=0), dict(v5=True), dict(tx=dict(first=0, count=1, step=1))):
                ctx, _ = _ctx(lib, be)
                try:
                    job = dict(CASES[name], **({"tx": kw.pop("tx")} if "tx" in kw else {}))
                    out.append(_native(lib, ctx, job, want_views=want, **kw))
                finally:
                    lib.undt_destroy(ctx)
            for o in out[1:]:
                assert (o["res"].fmc_peak, o["res"].n_t) == (out[0]["res"].fmc_peak, out[0]["res"].n_t) or name == "beam_cw"
                for k in ("image", "fmc", "ascan", "views"):
                    assert (k in out[0]) == (k in o), (be, name, k)
                    assert k not in o or np.array_equal(out[0][k], o[k], equal_nan=True), (be, name, k)


def test_ctfm_rejections(lib):
    """非单阵元计划只给 TFM / 多视图（扇扫、声场报错，不静默退回）；范围不对、struct_size 不对都报错。本库同一套规则、同一句话。"""
    ctx, _ = _ctx(lib, "cpu")
    good = dict(first=0, count=4, step=2)
    bad = [("sdh_L_sscan", good, "只用于 tfm"), ("beam_cw", good, "只用于 tfm"), ("sdh_T_tfm", dict(first=0, count=17, step=1), "count"),
           ("sdh_T_tfm", dict(first=0, count=4, step=0), "step"), ("sdh_T_tfm", dict(first=-1, count=4, step=1), "first"),
           ("sdh_T_tfm", dict(first=13, count=4, step=1), "first + count"),
           ("sdh_T_tfm", dict(first=0, count=65, step=1, n_el=128), "min(64")]
    try:
        for name, tx, msg in bad:
            tx = dict(tx)
            n_el = tx.pop("n_el", None)
            job = dict(CASES[name], tx=tx, **({"probe": dict(CASES[name]["probe"], n_el=n_el)} if n_el else {}))
            keep, res = [], Result()
            st = lib.undt_compute_v5(ctx, C.byref(_cjob(job, keep)), 0, None, C.byref(TxPlan(16, tx["first"], tx["count"], tx["step"])),
                                     C.byref(res))
            err = res.error.decode("utf-8")
            assert st == -1 and msg in err, (name, tx, err)
            with pytest.raises(ValueError) as e:
                Engine().compute(job)
            assert str(e.value) == err, (str(e.value), err)
        keep, res = [], Result()
        assert lib.undt_compute_v5(ctx, C.byref(_cjob(CASES["sdh_T_tfm"], keep)), 0, None, C.byref(TxPlan(12, 0, 4, 2)), C.byref(res)) == -1
        assert "struct_size" in res.error.decode("utf-8")
    finally:
        lib.undt_destroy(ctx)


def test_ctfm_noise_reverb_once_per_shot_and_cache(lib, backends):
    """电子噪声、楔块混响按每次发射加一次：(加噪 − 不加噪) 的 rms = noise_rms，与 count 无关（组内 8 行各带一份噪声相加会是 √8 倍）；
    混响相对 fmc_peak 的电平与单阵元 FMC 同量级（组内各行的混响相加是 ~count 倍）。同一计划再算 fmc_ms = 0，换计划重算。"""
    base = CASES["sdh_T_tfm"]
    for be in backends:
        ctx, _ = _ctx(lib, be)
        try:
            lv = {}
            for tx in (None, dict(first=0, count=8, step=2)):
                job = dict(base, **({} if tx is None else {"tx": tx}))
                clean = _native(lib, ctx, job)
                sig = 1e-3 * clean["res"].fmc_peak
                noisy = _native(lib, ctx, dict(job, noise_rms=sig))
                assert abs((noisy["fmc"] - clean["fmc"]).std() / sig - 1) < 0.03, (be, tx)
                rv = _native(lib, ctx, dict(job, wedge_reverb_db=-20.0))
                lv[tx is None] = np.sqrt(np.mean((rv["fmc"] - clean["fmc"]) ** 2)) / (clean["res"].fmc_peak * 0.1)
            assert 0.5 < lv[False] / lv[True] < 2, (be, lv)
            job = dict(base, tx=dict(first=0, count=8, step=2))
            assert _native(lib, ctx, job)["res"].fmc_ms > 0 and _native(lib, ctx, job)["res"].fmc_ms == 0
            assert _native(lib, ctx, dict(job, tx=dict(first=0, count=8, step=4)))["res"].fmc_ms > 0
        finally:
            lib.undt_destroy(ctx)


@pytest.mark.parametrize("N", [16, 64])
def test_ctfm_gpu_matches_cpu(lib, backends, N):
    """CTFM 的 GPU（走时表、发射行数 A ≠ N 的 DAS、want_views 时 6 条声路 × 发射点 / 阵元 12 张表）与 CPU：同一焊缝场景（含散斑，
    晶粒一样，逐样点比），FMC、TFM、多视图主图与 21 张单视图 < 1e-4。"""
    if "gpu" not in backends:
        pytest.skip("没有可用的 CUDA 显卡")
    step, tx = (0.25e-3, dict(first=0, count=4, step=1)) if N <= 16 else (0.5e-3, dict(first=0, count=16, step=4))   # 13 次发射
    ctx = {be: _ctx(lib, be)[0] for be in ("cpu", "gpu")}
    try:
        for mode in ("tfm", "multiview_tfm"):
            out = {be: _native(lib, ctx[be], dict(_weld(N, mode, step=step), tx=tx), want_views=int(mode != "tfm")) for be in ctx}
            for k in ("image", "fmc") + (("views",) if mode != "tfm" else ()):
                e = _relerr(out["gpu"][k], out["cpu"][k])
                assert e < TOL, f"{N} 阵元 {mode} {k}：GPU 与 CPU 相对误差 {e:.3g}"
    finally:
        for c in ctx.values():
            lib.undt_destroy(c)
