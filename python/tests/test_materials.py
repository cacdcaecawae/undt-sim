"""幂律衰减 + 局部 Kramers-Kronig 色散的自检：奇点、n→1 连续、退化极限、因果性。"""
import warnings
from dataclasses import replace

import numpy as np

from undt.imaging import analytic
from undt.materials import MATERIALS, REXOLITE, Material

M = Material("test", 1000.0, 2000.0, att_l=0.5, f_ref=2.25e6, att_n=1.0)


def test_pmma_wedge_preset():
    # 有机玻璃楔块按流体（ct = 0），f_ref 同 Rexolite，损耗比 Rexolite 大
    m = MATERIALS["pmma"]
    assert (m.rho, m.cl, m.ct, m.att_l, m.att_n, m.f_ref) == (1180.0, 2730.0, 0.0, 0.2, 1.0, REXOLITE.f_ref)
    assert m.alpha(m.f_ref) > REXOLITE.alpha(REXOLITE.f_ref)


def test_kk_rewrite_matches_tan_formula_and_is_continuous_at_n1():
    x = np.geomspace(0.02, 20, 400)
    for n in (0.5, 0.9, 1.5, 1.9):  # 改写式 vs 原始 tan(nπ/2)(x^{n−1}−1)，独立核对代数
        d = np.tan(n * np.pi / 2) * (x ** (n - 1) - 1)
        assert np.allclose(replace(M, att_n=n)._kk(x), d, rtol=1e-12, atol=1e-14)
    g1 = M._kk(x)
    assert np.allclose(g1, -2 / np.pi * np.log(x), rtol=1e-14)            # n=1 对数分支
    for n in (0.9999, 1.0001):                                              # 左右极限连续，偏差 ∝ |n−1|
        assert np.abs(replace(M, att_n=n)._kk(x) - g1).max() < 1e-3
    assert not replace(M, att_n=2.0)._kk(x).any()                          # n=2 局部色散项为 0


def test_phase_velocity_causal_and_finite_for_all_exponents():
    f = np.linspace(0, 30e6, 3001)
    with warnings.catch_warnings():
        warnings.simplefilter("error")
        for n in (0.5, 1.0, 1.5, 2.0, 3.0, 4.0):
            m = replace(M, att_n=n)
            k, c = m.wavenumber(f), m.phase_velocity(f)
            assert np.isfinite(k).all() and np.isfinite(c).all() and k[0] == 0
            assert np.isclose(m.phase_velocity(m.f_ref), m.cl, rtol=1e-14)
            assert np.all(np.diff(c[1:]) >= -1e-9 * m.cl)                      # 高频相速度不减：因果符号
            if n >= 2:                                                          # n ≥ 2：只衰减、不色散
                assert np.allclose(k.real, 2 * np.pi * f / m.cl, rtol=1e-15)


def test_degenerate_limits_are_exact():
    f = np.linspace(0, 10e6, 101)
    lossless = replace(M, att_l=0.0)
    assert np.array_equal(lossless.wavenumber(f), 2 * np.pi * f / M.cl + 0j)    # α=0 精确退回无衰减
    off = replace(M, dispersion=False)
    assert np.array_equal(off.wavenumber(f), 2 * np.pi * f / M.cl + 1j * off.alpha(f))  # 关色散 = 旧版 e^{iωt−αr}


def test_broadband_pulse_through_strong_attenuation_is_causal():
    # 0.5 dB/mm、40 mm（f_ref 处 20 dB）：零相位衰减 → 对称脉冲；加 KK 色散 → 前沿陡、拖尾长，峰值只降不升
    fs, n_t, r, tc = 100e6, 8192, 40e-3, 40e-6
    f = np.fft.rfftfreq(n_t, 1 / fs)
    S = np.exp(-(((f - 2.25e6) / 1.2e6) ** 2))
    t = np.arange(n_t) / fs

    def pulse(m):
        X = S * np.exp(1j * (m.wavenumber(f) - 2 * np.pi * f / m.cl) * r + 2j * np.pi * f * tc)
        s = np.fft.irfft(np.conj(X), n_t)  # e^{-iωt} → numpy 约定
        w = np.abs(analytic(s)) ** 2
        w /= w.sum()
        mu = (t * w).sum()
        sd = np.sqrt(((t - mu) ** 2 * w).sum())
        return np.abs(s).max(), (((t - mu) / sd) ** 3 * w).sum()

    peak0, skew0 = pulse(replace(M, dispersion=False))
    peak1, skew1 = pulse(M)
    assert abs(skew0) < 0.05 and skew1 > 1.0
    assert 0.5 * peak0 < peak1 <= peak0
