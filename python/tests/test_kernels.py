"""加速路径与参考实现的对照：晶粒噪声网格插值 + splat vs 逐点精确；numba 核 vs 纯 NumPy；无 numba 回退。"""
import numpy as np
import pytest

from undt import _kernels as K
from undt.engine import Engine
from undt.forward import _splat_numpy, simulate_fmc
from undt.imaging import _das_numpy, tfm, tof
from undt.materials import REXOLITE, STEEL
from undt.physics import fermat, fermat_bounce
from undt.probe import WedgeArray

T = 19.05e-3


def _speckle_rms_db(a, b, tau, X, Z):
    ia, ib = (tfm(r, 25e6, tau).reshape(X.shape) for r in (a, b))
    return [20 * np.log10(np.sqrt((ia[m] ** 2).mean() / (ib[m] ** 2).mean()))
            for m in ((Z > z0 * 1e-3) & (Z < z1 * 1e-3) for z0, z1 in ((1, 6), (6, 12), (12, 18)))]


def test_fast_grain_noise_matches_pointwise_exact():
    # 同一批晶粒：快速版与逐点精确版在不同深度上的 TFM 散斑 RMS 偏差 < 0.4 dB；含 2.5D 非相干因子与底面视图。
    # 5000 晶粒的提速（≥ 10×）基准在 validation/bench_grains.py：精确版要 7 s，放不进 15 s 的测试预算
    # 精确版的 2.5D 非相干因子按每个频点积分，很慢：2.5D 那组用窄带探头、只算直射视图
    # 两边是同一批晶粒，差的只是插值误差，与晶粒数无关：500 颗实测各深度段散斑 RMS 差 ≤ 0.089 dB、波形差 2.1 %（1000 颗 0.109 dB、2.1 %），
    # 门限 0.4 dB / 10 %；逐点精确版少算一半
    rng = np.random.default_rng(3)
    pos = np.c_[rng.uniform(-35e-3, 0, 500), rng.uniform(0.3e-3, T - 0.3e-3, 500)]
    X, Z = np.meshgrid(np.arange(-30, 0, 0.4) * 1e-3, np.arange(0.5, T * 1e3, 0.4) * 1e-3)
    for probe, thick in ((WedgeArray(n_el=8, x_center=-30e-3), T),
                         (WedgeArray(n_el=8, x_center=-30e-3, elevation=10e-3, bw=0.3), None)):
        exact, fast = (simulate_fmc(probe, REXOLITE, STEEL, thick, [], "T", 25e6, 1024, grains=(pos, 2e-3), exact_grains=ex)
                       for ex in (True, False))
        tau = tof(probe, REXOLITE, STEEL, np.c_[X.ravel(), Z.ravel()])
        assert np.abs(_speckle_rms_db(fast, exact, tau, X, Z)).max() < 0.4
        assert np.sqrt(((fast - exact) ** 2).sum() / (exact**2).sum()) < 0.1      # 同一批晶粒，波形也基本一致
        assert np.allclose(fast, fast.swapaxes(0, 1), rtol=1e-10, atol=1e-12 * np.abs(fast).max())  # 互易


def test_coarse_grain_table_keeps_speckle_rms_and_follows_the_grid_step():
    # 晶粒插值表步长 h = max(0.5 mm, min(网格步长, 1 mm))（大范围粗网格省内存）：40 mm 板深部 12–38 mm，
    # 1 mm 表的各深度段 TFM 散斑 RMS 对逐点精确 −0.05 / −0.07 / −0.17 dB（0.5 mm 表 −0.01 / −0.06 / −0.17 dB，深段差主要来自频率节点插值）
    T40, probe = 40e-3, WedgeArray(n_el=8, x_center=-30e-3)
    rng = np.random.default_rng(3)
    pos = np.c_[rng.uniform(-30e-3, 10e-3, 600), rng.uniform(10e-3, T40 - 0.3e-3, 600)]
    X, Z = np.meshgrid(np.arange(-25, 5, 0.5) * 1e-3, np.arange(12, 38, 0.5) * 1e-3)
    fmc = lambda **kw: simulate_fmc(probe, REXOLITE, STEEL, T40, [], "T", 25e6, 2048, grains=(pos, 2e-3), **kw)
    exact, fast = fmc(exact_grains=True), fmc(cache={}, grain_step=1e-3)
    ia, ib = (tfm(r, 25e6, tof(probe, REXOLITE, STEEL, np.c_[X.ravel(), Z.ravel()])).reshape(X.shape) for r in (fast, exact))
    for z0, z1 in ((12, 20), (20, 28), (28, 38)):
        m = (Z > z0 * 1e-3) & (Z < z1 * 1e-3)
        assert abs(10 * np.log10((ia[m] ** 2).mean() / (ib[m] ** 2).mean())) < 0.4
    # 引擎按网格步长给 h：≤ 0.5 mm 仍是 0.5 mm 表（与旧版逐位相同），2 mm 网格 1 mm 表；h 进表的缓存键，两张表并存
    e = Engine()
    job = dict(mode="tfm", probe=dict(n_el=4, x_center=-25e-3), part=dict(material="carbon_steel", T=T, speckle="medium"),
               backwall=False, all_modes=False, grid=dict(x=[-10e-3, 0.0], z=[2e-3, T]))
    for step in (0.4e-3, 2e-3):
        e.compute(dict(job, grid=dict(job["grid"], step=step)))
    assert sorted(round(v[2][1] - v[2][0], 9) for v in e._grains.values() if isinstance(v, tuple)) == [0.5e-3, 1e-3]


@pytest.mark.skipif(K.das is None, reason="没装 numba")
def test_numba_kernels_match_numpy_reference():
    rng = np.random.default_rng(0)
    data = rng.standard_normal((6, 6, 300)) + 1j * rng.standard_normal((6, 6, 300))
    t_tx, t_rx = rng.uniform(0, 12e-6, (6, 500)), rng.uniform(0, 12e-6, (6, 500))
    for pairs in ([(i, j) for i in range(6) for j in range(6)], [(i, i) for i in range(6)]):
        ref = _das_numpy(data, 25e6, t_tx, t_rx, pairs, 1e-6, 2.25e6)
        got = K.das(data, 25e6, t_tx, t_rx, np.array(pairs), 1e-6, 2 * np.pi * 2.25e6 / 25e6)
        for r, g in zip(ref[:3], got):
            assert np.allclose(g, r, rtol=1e-10, atol=1e-12)
    src = np.c_[rng.uniform(-0.05, 0, 400), rng.uniform(-0.03, -0.005, 400)]
    pts = np.c_[rng.uniform(-0.02, 0.05, 400), rng.uniform(0.001, 0.04, 400)]
    fk = fermat(src, pts, 2330.0, 3230.0)
    xs, zs, xt, zt = src[:, 0], src[:, 1], pts[:, 0], pts[:, 1]
    lo, hi = np.minimum(xs, xt), np.maximum(xs, xt)
    for _ in range(40):                                                            # 原 NumPy 二分
        xi = 0.5 * (lo + hi)
        g = (xi - xs) / (2330.0 * np.hypot(xi - xs, zs)) - (xt - xi) / (3230.0 * np.hypot(xt - xi, zt))
        lo, hi = np.where(g > 0, lo, xi), np.where(g > 0, xi, hi)
    assert np.allclose(fk["t"], (np.hypot(0.5 * (lo + hi) - xs, zs) / 2330.0 + np.hypot(xt - 0.5 * (lo + hi), zt) / 3230.0),
                       rtol=1e-12)
    ta, tb = rng.uniform(5e-6, 30e-6, (3, 200)), rng.uniform(5e-6, 30e-6, (4, 200))
    Ba = rng.standard_normal((2, 3, 200)) + 1j * rng.standard_normal((2, 3, 200))
    Bb = rng.standard_normal((2, 4, 200)) + 1j * rng.standard_normal((2, 4, 200))
    w = rng.standard_normal((2, 200))
    s1, s2 = (np.zeros((2, 3, 4, 512), complex) for _ in range(2))
    K.splat(ta, tb, Ba, Bb, w, 1 / 50e6, 2.1e6, s1)
    _splat_numpy(ta, tb, Ba, Bb, w, 1 / 50e6, 2.1e6, s2)
    assert np.allclose(s1, s2, rtol=1e-10, atol=1e-12 * np.abs(s2).max())


def test_pure_numpy_fallback_gives_same_results(monkeypatch):
    probe = WedgeArray(n_el=6)
    rng = np.random.default_rng(1)
    pos = np.c_[rng.uniform(-30e-3, -5e-3, 300), rng.uniform(1e-3, 15e-3, 300)]
    pts = np.c_[rng.uniform(-25e-3, -5e-3, 400), rng.uniform(2e-3, 15e-3, 400)]

    def run():
        rf = simulate_fmc(probe, REXOLITE, STEEL, T, [], "T", 25e6, 1024, grains=(pos, 2e-3), cache={})  # 缓存路径总走插值（gather4）
        return rf, tfm(rf, 25e6, tof(probe, REXOLITE, STEEL, pts), weight="scf")

    ref = run()
    for name in ("das", "fermat_xi", "splat", "gather4"):
        monkeypatch.setattr(K, name, None)
    got = run()
    for r, g in zip(ref, got):
        assert np.allclose(g, r, rtol=1e-8, atol=1e-10 * np.abs(r).max())


def test_delay_interpolation_includes_the_last_sample():
    # [1, 2, 3]：首点、恰在末样点 x = 2、末点左侧 2 − 1e-8 取到样值，右侧 2 + 1e-8 与负位置为 0（NumPy 与 numba 两条路径都查）
    from undt.imaging import _interp
    a = np.array([1.0, 2.0, 3.0]) + 0j
    x = np.array([0.0, 2.0, 2 - 1e-8, 2 + 1e-8, -1e-8, 1.5, np.nan])
    want = np.array([1.0, 3.0, 3 - 1e-8, 0.0, 0.0, 2.5, 0.0])
    assert np.allclose(_interp(a, x, 0.0), want, rtol=0, atol=1e-7)
    on = np.arange(len(x)) != 5                                                   # 相位校正插值（θ ≠ 0）在样点上同样取到样值
    assert np.allclose(_interp(a, x, 0.7)[on], want[on], rtol=0, atol=1e-7)
    assert _interp(a, np.array([2.0]), 0.0)[0] == 3.0
    t = x[None, :-1] / 2                                                          # das：取样位置 (t_tx + t_rx)·fs
    ref = _das_numpy(a.reshape(1, 1, 3), 1.0, t, t, [(0, 0)])[0]
    assert np.allclose(ref, want[:-1], atol=1e-7)
    if K.das is not None:
        got = K.das(a.reshape(1, 1, 3), 1.0, t, t, np.array([[0, 0]]), 0.0, 0.0)[0]
        assert np.allclose(got, ref, rtol=0, atol=1e-15)

@pytest.mark.skipif(K.bounce_p is None, reason="未安装 numba")
def test_converted_table_matches_numpy_bisection(monkeypatch):
    src = np.array([[0., 0.], [-0.025, -0.015]])[:, None]
    z = np.array([0., T/2, T, T + 0.25e-3])
    pts = np.stack(np.broadcast_arrays(np.linspace(-0.09, 0.12, 25)[:, None], z), -1).reshape(1, -1, 2)
    speeds = [(REXOLITE.cl, STEEL.cl, STEEL.ct), (REXOLITE.cl, STEEL.ct, STEEL.cl)]
    fast = [fermat_bounce(src, pts, *c, T) for c in speeds]
    monkeypatch.setattr(K, "bounce_p", None)
    for got, c in zip(fast, speeds):
        ref = fermat_bounce(src, pts, *c, T)
        for key in ref:
            np.testing.assert_allclose(got[key], ref[key], rtol=1e-12, atol=1e-15)
