"""数据契约 FMCData 与时间窗 t0 的自检。"""
import numpy as np

from undt.data import FMCData, load_h5, save_h5
from undt.forward import simulate_fmc
from undt.imaging import tfm, tof
from undt.materials import REXOLITE, STEEL
from undt.probe import WedgeArray
from undt.scatter import Hole


def test_fmcdata_h5_roundtrip(tmp_path):
    probe = WedgeArray(n_el=4, elevation=10e-3, miller_pursey=False)
    d = FMCData(np.random.default_rng(0).standard_normal((4, 4, 64)), 25e6, 3.2e-6, probe, REXOLITE, STEEL,
                meta={"工况": "孔 50", "n": 3})
    save_h5(tmp_path / "a.h5", d)
    e = load_h5(tmp_path / "a.h5")
    assert np.array_equal(e.rf, d.rf) and (e.fs, e.t0, e.meta) == (d.fs, d.t0, d.meta)
    assert (e.probe, e.wedge, e.part) == (probe, REXOLITE, STEEL)
    assert np.allclose(e.t[[0, -1]], [3.2e-6, 3.2e-6 + 63 / 25e6])


def test_tfm_on_cropped_window_matches_full_window():
    # 同一份 FMC：全窗 t0=0 vs 只留回波附近一段（t0>0）。成像只靠 t0 对齐，不补零
    probe, fs = WedgeArray(n_el=8), 25e6
    rf = simulate_fmc(probe, REXOLITE, STEEL, None, [Hole((-12e-3, 10e-3), 0.5e-3)], fs=fs, n_t=1024)
    X, Z = np.meshgrid(np.arange(-15, -9, 0.2) * 1e-3, np.arange(7, 13, 0.2) * 1e-3)
    tau = tof(probe, REXOLITE, STEEL, np.c_[X.ravel(), Z.ravel()])
    full = tfm(rf, fs, tau)
    i0 = 300
    crop = FMCData(rf[..., i0:i0 + 512], fs, i0 / fs)
    a, b = tfm(crop, None, tau), tfm(crop.rf, fs, tau, t0=crop.t0)
    assert np.array_equal(a, b)
    assert np.abs(a - full).max() < 1e-4 * full.max() and a.argmax() == full.argmax()
