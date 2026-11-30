"""CTFM 分组发射（engine/SPEC.md §13）的自检：第 a 次发射从 first + a·step 号阵元起同时发 count 个（延时 0），每次收全部阵元。
模型是线性的，所以没有新的散射物理：每次发射的信号 = 组内各阵元单发的 FMC 行之和；电子噪声、楔块混响按每次发射加一次。
成像把每次发射当成孔径中心的点源（同 TPAC PwImager）：远场、散射体在每组的主瓣里时峰位与单阵元 TFM 一致；
组的旁瓣里有散射体时峰位偏（实测数字见各测试）。"""
import numpy as np
import pytest

from undt.engine import Engine, _tx_plan
from undt.forward import simulate_fmc, tx_sum
from undt.materials import MATERIALS
from undt.probe import CalibratedProbe, WedgeArray, tx_shots, tx_sources
from undt.scatter import SDH

STEEL, REX = MATERIALS["carbon_steel"], MATERIALS["rexolite"]
FS = 40e6
CONTACT = WedgeArray(n_el=16, pitch=0.6e-3, width=0.5e-3, f0=5e6, wedge_deg=0.0, height=0.0, x_center=0.0)
WEDGE = WedgeArray()                                   # 16 阵元 2.25 MHz、36°、高 15 mm、x_center −36 mm


def test_plan_rules_and_sources():
    """发射次数 (n_el − first − count) // step + 1（TPAC PwSetup.Shots）；范围不对报错；单阵元计划的发射点就是阵元（逐位），
    分组的发射点是组内阵元的中心（有楔块时在楔块里的阵元面上）。"""
    assert tx_shots(128, (0, 32, 1)) == 97 and tx_shots(16, (0, 4, 2)) == 7 and tx_shots(16, (1, 5, 3)) == 4 and tx_shots(16, (0, 16, 1)) == 1
    for bad in ((0, 65, 1), (0, 17, 1), (0, 4, 0), (-1, 4, 1), (13, 4, 1), (0, 4.0, 1), (0, True, 1)):
        with pytest.raises(ValueError):
            tx_shots(16 if bad[1] != 65 else 128, bad)
    for p in (CONTACT, WEDGE):
        assert np.array_equal(tx_sources(p, (0, 1, 1)).elements(), p.elements())
        for tx in ((1, 5, 3), (0, 4, 2), (2, 1, 3)):
            el, first, (_, count, step) = p.elements(), tx[0], tx
            ctr = np.array([el[s:s + count].mean(0) for s in range(first, first + tx_shots(p.n_el, tx) * step, step)])
            assert np.abs(tx_sources(p, tx).elements() - ctr).max() < 1e-15
    assert _tx_plan({}, 16, "sscan") is None and _tx_plan({"tx": dict(first=0, count=1, step=1)}, 16, "sscan") is None
    assert _tx_plan({"tx": dict(first=0, count=4, step=2)}, 16, "multiview_tfm") == (0, 4, 2)
    for tx, mode, msg in ((dict(first=0, count=4, step=2), "sscan", "只用于 tfm"), (dict(first=0, count=4), "tfm", "first, count, step"),
                          (dict(first=0, count=4, step=2, x=1), "tfm", "first, count, step")):
        with pytest.raises(ValueError, match=msg):
            _tx_plan({"tx": tx}, 16, mode)


def test_trivial_plan_is_bit_identical():
    """tx = (0, 1, 1) 与不给 tx 逐位相同（含楔块混响、电子噪声：发射点就是阵元，随机数顺序不变）。"""
    kw = dict(include_backwall=True, wedge_reverb_db=-30.0, noise_rms=1e-4, t0=0.0)
    flaw = [SDH((-0.02, 0.012), 1e-3)]
    a = simulate_fmc(WEDGE, REX, STEEL, 0.02, flaw, "T", 25e6, 1536, **kw)
    b = simulate_fmc(WEDGE, REX, STEEL, 0.02, flaw, "T", 25e6, 1536, tx=(0, 1, 1), **kw)
    assert np.array_equal(a, b)


@pytest.mark.parametrize("calibrated", [False, True])
def test_ctfm_is_sum_of_single_rows(calibrated):
    """不加噪声时 CTFM 数据 = 单阵元 FMC 的发射行分组相加（频域先求和、时域后求和只差舍入）；标定复谱仍是每个收发对乘一次（求和之前）。"""
    probe = WEDGE
    if calibrated:
        f = np.arange(0.5e6, 12.5e6 + 1, 0.25e6)
        s = np.exp(-((f - 2.4e6) / 1.2e6) ** 2) * np.exp(1j * (0.6 * np.sin(f / 1.1e6) + 2 * np.pi * f * 0.4e-6))
        probe = CalibratedProbe(**{k: getattr(WEDGE, k) for k in WEDGE.__dataclass_fields__}, f_cal=f, s_cal=s, interp_delay=0.4e-6)
    args = (probe, REX, STEEL, 0.02, [SDH((-0.02, 0.012), 1e-3)], "T", 25e6, 1536)
    single = simulate_fmc(*args, include_backwall=True)
    for tx in ((1, 5, 3), (0, 16, 1), (0, 4, 2)):
        got = simulate_fmc(*args, include_backwall=True, tx=tx)
        assert got.shape == (tx_shots(16, tx), 16, 1536)
        assert np.abs(got - tx_sum(single, tx)).max() < 1e-12 * np.abs(got).max(), tx


def test_noise_and_reverb_once_per_shot():
    """电子噪声每次发射加一次：(加噪 − 不加噪) 的 rms = noise_rms，与 count 无关（组内 count 行各带一份噪声相加会是 √count 倍）。
    楔块混响也是每次发射一份：发射点取孔径中心，第 a 次发射、第 j 个阵元的混响从 |c_a − e_j*| / c_楔块 起（c_a 孔径中心，e_j* 阵元关于
    界面的镜像），之前为 0；起始电平按这次数据的 fmc_peak 定。"""
    flaw = [SDH((-0.02, 0.012), 1e-3)]
    args = (WEDGE, REX, STEEL, None, flaw, "T", 25e6, 1536)
    sig = 1e-3
    for tx in (None, (0, 4, 1), (0, 8, 2), (0, 16, 1)):
        clean = simulate_fmc(*args, tx=tx)
        noise = simulate_fmc(*args, tx=tx, noise_rms=sig) - clean
        rms = np.sqrt((noise ** 2).mean(-1))                                    # 每次发射、每个接收道
        assert abs(noise.std() / sig - 1) < 0.02 and abs(rms.mean() / sig - 1) < 0.02, tx
    tx = (0, 8, 2)
    clean = simulate_fmc(*args, tx=tx)
    rev = simulate_fmc(*args, tx=tx, wedge_reverb_db=-20.0) - clean
    src, el = tx_sources(WEDGE, tx).elements(), WEDGE.elements()
    t_aj = np.hypot(src[:, None, 0] - el[None, :, 0], src[:, None, 1] + el[None, :, 1]) / REX.cl
    k = np.arange(1536) / 25e6
    assert np.all(rev[k[None, None, :] < t_aj[..., None] - 1e-12] == 0)
    first = np.ceil(t_aj * 25e6 + 1e-9).astype(int)
    assert np.all(np.abs(np.take_along_axis(rev, first[..., None] + np.arange(8), -1)).max(-1) > 0)
    assert 0.5 < np.abs(rev).max() / (0.1 * np.abs(clean).max()) < 20      # 电平跟着本次（分组后）的峰值走


def _peaks(job, tx):
    """同一作业单阵元 TFM 与 CTFM 的包络峰位 (x, z)。"""
    eng, out = Engine(), []
    for t in ({}, {"tx": tx}):
        p = eng.compute(dict(job, **t))["envelope_peak"]
        out.append(np.array([p["x"], p["z"]]))
    return out


CONTACT_JOB = dict(mode="tfm", wedge=None, wave="L", backwall=False, all_modes=False, fs=FS,
                   probe=dict(n_el=16, pitch=0.6e-3, width=0.5e-3, f0=5e6, wedge_deg=0.0, height=0.0, x_center=0.0),
                   part=dict(material="carbon_steel", T=60e-3, speckle="none"))
WEDGE_JOB = dict(mode="multiview_tfm", views=[["T", "T"]], wave="T", backwall=False, all_modes=False, fs=FS, probe=dict(n_el=16),
                 part=dict(material="carbon_steel", T=60e-3, speckle="none"))


def _at(job, c, a):
    return dict(job, flaws=[dict(type="sdh", center=list(c), radius=a, y=[-1, 1])],
                grid=dict(x=[c[0] - 2e-3, c[0] + 2e-3], z=[c[1] - 2e-3, c[1] + 2e-3], step=0.05e-3))


@pytest.mark.parametrize("case", ["contact_axis", "contact_off_axis", "wedge_near", "wedge_far"])
def test_far_field_point_images_at_true_position(case):
    """远场、散射体在每一组的主瓣里（|sin θ| < λ / 组孔径）时，点源近似的 CTFM 峰位与单阵元 TFM 的峰位差不到一个网格步长（0.05 mm）。
    接触式 16 阵元、count 8（组孔径 4.8 mm，a²/4λ = 4.9 mm）；楔块横波 T-T 视图、count 4（组孔径 3 mm）。
    Φ0.2 / Φ0.4 横通孔：单阵元 TFM 的峰本身就偏离孔心（近侧孔壁），所以对照单阵元的峰，另查离孔心不到半个波长。"""
    job, c, a, tx, lam = {
        "contact_axis": (CONTACT_JOB, (0.0, 0.02), 0.1e-3, dict(first=0, count=8, step=1), STEEL.cl / 5e6),
        "contact_off_axis": (CONTACT_JOB, (0.004, 0.04), 0.1e-3, dict(first=0, count=8, step=1), STEEL.cl / 5e6),
        "wedge_near": (WEDGE_JOB, (-0.02, 0.01), 0.2e-3, dict(first=0, count=4, step=1), STEEL.ct / 2.25e6),
        "wedge_far": (WEDGE_JOB, (0.0, 0.03), 0.2e-3, dict(first=0, count=4, step=1), STEEL.ct / 2.25e6)}[case]
    fmc, ctfm = _peaks(_at(job, c, a), tx)
    assert np.hypot(*(ctfm - fmc)) <= 0.05e-3 + 1e-9, (case, fmc - c, ctfm - c)
    assert np.hypot(*(ctfm - c)) < lam / 2, (case, ctfm - c)


def test_side_lobe_offset_is_pinned():
    """已知局限（点源近似，SPEC §13）：有的组看散射体在第一个零点之外（组的旁瓣，相位翻转）时峰位横向偏。实测（0.05 mm 网格）：
    接触式 16 阵元 count 8、散射体 (4, 20) mm，CTFM 峰比单阵元 TFM 偏 0.45 mm（λ = 1.18 mm）；同一位置深到 40 mm（各组都在主瓣里）0。
    楔块 T-T、count 8、散射体 (−20, 10) mm 偏 0.65 mm（λ_T = 1.44 mm）。改了发射模型这两个数要重新量，不要悄悄放宽。"""
    fmc, ctfm = _peaks(_at(CONTACT_JOB, (0.004, 0.02), 0.1e-3), dict(first=0, count=8, step=1))
    assert 0.3e-3 < np.hypot(*(ctfm - fmc)) < 0.5e-3, ctfm - fmc
    fmc, ctfm = _peaks(_at(WEDGE_JOB, (-0.02, 0.01), 0.2e-3), dict(first=0, count=8, step=1))
    assert 0.5e-3 < np.hypot(*(ctfm - fmc)) < 0.7e-3, ctfm - fmc
