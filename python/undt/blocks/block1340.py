"""《试块参数测试规程》（1340×510×120 试块，Φ6 横通孔）的坐标表、读数方法和判据。通用拟合工具在 undt.calib。

规程各项测试和本模型的对应关系：
  测试 1  SNRref：只计算并判合格。要映射进仿真，需要先有楔块底面回波这个参照，本模型还没有楔块内部回波。
  测试 2  cL = 2d/(t2−t1)；cT 和楔块延时在仪器上迭代标定，直接用标定结果。
  测试 3  横波衰减 α_T（反射体多深度法）：用本模型算每个孔在各 α 下的 TFM 峰值（同一读法：孔中心 ±4 mm 框内最大值），
          实测 dB = 模型 dB(α) + C，拟合 α 和 C。C 吸收仪器增益、系统函数绝对值这些未知常数。
  测试 4  晶粒噪声强度 η：在相同位置、相同的两个框、相同读法下，用模型算“噪声/孔峰值”，反推 η。
          噪声和孔在同一深度，衰减在比值里基本抵消（Δα = 0.05 dB/mm 时，孔 50 处比值只变 0.1 dB，孔 440 处 2 dB），所以它核对不了 α。
          各深度 η 是否一致，核对的是模型里晶粒噪声相对孔回波的深度规律（声束扩散、2.5D）。
          规程的“噪声 κ 与衰减 κ 相差 ≤3 dB”需要把散射衰减和噪声强度挂钩（晶粒散射模型）；本模型 α、η 互相独立，没有对应项。
  测试 5  楔块回波：本模型没有楔块内部回波，不支持。
坐标：阵列中心不偏转声线的入射点为 x=0，探头在左、孔在右（右组探头朝右，左右镜像后结果相同），z 向下。单位 SI。
"""
import csv

import numpy as np
from scipy.interpolate import CubicSpline

from ..calib import FS, _db, _fit, _grid, _window, steel
from ..forward import simulate_fmc
from ..imaging import tfm, tof
from ..probe import WedgeArray
from ..scatter import SDH

HOLE_R = 3e-3
# 规程表 2-1：(孔深, 孔中心 x, 读孔前端线 x)，单位 mm。孔 490 不读。
BLOCK1340 = [(10, 40, 45), (30, 1300, 1295), (50, 90, 95), (80, 1250, 1215), (110, 140, 205), (150, 1200, 1095),
             (190, 190, 335), (240, 1150, 955), (290, 240, 485), (340, 1100, 805), (390, 290, 635), (440, 1050, 655)]
# 楔块前端到入射点 45 mm：由表 2-1 反推。每个孔都满足“孔到入射点的水平距 = |孔 x − 前端线 x| + 45”
# （孔 10、30 为 50，其余等于孔深，即 45°），并与规程写的孔 10 约 79°、孔 30 约 59° 吻合。
FRONT_TO_EXIT = 45.0
Z_TABLE = [8.5, 28.0, 48.0, 78.0, 108.0, 148.0, 188.0, 238.0, 288.0, 338.0, 388.0, 438.0]  # 表 5-1 图上峰值深度


def snr_ref(A1, G1, N, G2):
    """测试 1：楔块底面回波 A1%（增益 G1）与电子噪声峰值 N%（增益 G2）之比，单位 dB。合格 ≥ 85。"""
    return 20 * np.log10(A1 / N) + G2 - G1


def velocity_l(d_mm, t1_us, t2_us):
    """测试 2-2：cL = 2d/(t2−t1)，单位 m/s。合格范围 5700–6100。"""
    return 2 * d_mm / (t2_us - t1_us) * 1e3


def block1340_probe(pitch, width, elevation, f0=2e6, bw=0.6, n_el=64, wedge_deg=31.0, h_first=15e-3):
    """规程的 2 MHz 64 阵元探头 + Rexolite 31° 楔块（第一阵元高 15 mm，第一阵元在低端）。

    pitch、width、elevation（阵元长度）、bw 规程没有给，必须按探头资料填。
    它们决定孔幅值随深度怎么变：填错了，误差会直接算进 α，而且规程的判据查不出来。
    validation/calib_sensitivity.py（真值 α=0.025，v0.1 的 Kirchhoff 孔模型下算的；v0.2 孔改为 SDH 精确解后没重跑）：
    阵元长度 15→10/20 mm、带宽 0.6→0.4/0.8、间距 1.0→0.6 mm，α 偏 −0.0023 ~ +0.0035 dB/mm，判据全部照样合格。
    用同一套（错的）探头参数做仿真时，拟合出的 α 会把偏差补回来，孔幅值随深度仍和实测一致；换探头或换频率时偏差才会暴露。
    """
    a = np.deg2rad(wedge_deg)
    h = h_first + (n_el - 1) / 2 * pitch * np.sin(a)
    return WedgeArray(n_el=n_el, pitch=pitch, width=width, f0=f0, bw=bw, wedge_deg=wedge_deg, height=h,
                      x_center=-h * np.tan(a), elevation=elevation)


def hole_geometry(table=BLOCK1340):
    """[(孔深 m, 孔到入射点的水平距 m)]"""
    return [(d * 1e-3, (abs(x - xf) + FRONT_TO_EXIT) * 1e-3) for d, x, xf in table]


def hole_peaks(probe, wedge, part0, holes, alphas):
    """各孔在各 α 下的模型 TFM 峰值 M (n_hole, n_alpha)，单位 dB；以及 α=0 时峰值在图上的位置 (n_hole, 2)。

    读法同规程 3-3：T-T 视图、包络，孔中心 ±4 mm 框内的最大值。
    孔用横通孔弹性精确解 SDH（与 CIVA 的 Ying-Truell 同类；v0.1 用 Kirchhoff，2 MHz 横波下 Φ6 孔 ka_s ≈ 11.7，精确解更准，也更快）。
    """
    M, pos = np.empty((len(holes), len(alphas))), []
    for i, (z, h) in enumerate(holes):
        box = _grid(h - 4e-3, h + 4e-3, z - 4e-3, z + 4e-3, 0.2e-3)
        t0, n_t = _window(tof(probe, wedge, part0, box, "T"))

        def image(alpha, pts):
            part = steel(part0.cl, part0.ct, alpha, part0.att_n, part0.f_ref)
            rf = simulate_fmc(probe, wedge, part, None, [SDH((h, z), HOLE_R)], "T", FS, n_t, t0=t0)
            return tfm(rf, FS, tof(probe, wedge, part0, pts, "T"), t0=t0)

        p = box[image(0.0, box).argmax()]
        pos.append(p)
        near = _grid(p[0] - 0.6e-3, p[0] + 0.6e-3, p[1] - 0.6e-3, p[1] + 0.6e-3, 0.1e-3)  # α 只改峰值，几乎不改峰位
        M[i] = [20 * np.log10(image(a, near).max()) for a in alphas]
    return M, np.array(pos)


def noise_boxes(p):
    """规程 4-3 的两个读噪声框（探头在左）：框 1 靠探头一侧、比孔浅 2–10 mm；框 2 远离探头、比孔深 2–10 mm。横向都离孔 4–25 mm。"""
    x, z = p
    return np.vstack([_grid(x - 25e-3, x - 4e-3, z - 10e-3, z - 2e-3, 0.3e-3),
                      _grid(x + 4e-3, x + 25e-3, z + 2e-3, z + 10e-3, 0.3e-3)])


def grain_noise(probe, wedge, part, p, eta, seeds):
    """晶粒噪声强度 η（= 散射体面密度 × 单个散射幅值方差，part.f_ref 处）下，两个框内最大值（取较大者）的模型 dB，每个 seed 一个值。"""
    lam = part.ct / probe.f0
    w = lam * (np.hypot(*p) + probe.height) / (probe.n_el * probe.pitch) + lam  # 横向分辨率量级
    m = 5e-3 + 1.5 * w  # 框外这一圈的晶粒也会通过点扩散函数进框
    x0, x1, z0, z1 = p[0] - 25e-3 - m, p[0] + 25e-3 + m, max(p[1] - 10e-3 - m, 0.5e-3), p[1] + 10e-3 + m
    rho = 8 / (1.5e-3 * w)  # 每个分辨单元约 8 个散射体，散斑才是充分发展的
    pts = noise_boxes(p)
    tau = tof(probe, wedge, part, pts, "T")
    t0, n_t = _window(tof(probe, wedge, part, _grid(x0, x1, z0, z1, 1e-3), "T"))
    out = []
    for s in seeds:
        rng = np.random.default_rng(s)
        G = rng.poisson(rho * (x1 - x0) * (z1 - z0))
        pos = np.c_[rng.uniform(x0, x1, G), rng.uniform(z0, z1, G)]
        rf = simulate_fmc(probe, wedge, part, None, [], "T", FS, n_t, grains=(pos, np.sqrt(eta / rho)),
                          seed=[s, 1], t0=t0)
        out.append(20 * np.log10(tfm(rf, FS, tau, t0=t0).max()))
    return np.array(out)


def read_record(path):
    """规程 D-2 记录表（UTF-8 CSV）：每孔 3 行，对应位置线 1–3。
    列：depth_mm,line,amp,gain_dB,noise,noise_gain_dB,z_image_mm,file
    noise 列的 3 行依次是平移 400/420/440 mm 的读数；不读噪声的孔（孔 10）留空。"""
    with open(path, encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))


def fit_attenuation(rows, depths, M, alphas, z_model):
    """测试 3 和第 8 节判据（纯计算）。depths: M 每一行对应的孔深 mm；z_model: 模型图上峰值深度 m。"""
    d = np.array([float(r["depth_mm"]) for r in rows])
    line = np.array([int(r["line"]) for r in rows])
    R = np.array([_db(r["amp"], r["gain_dB"]) for r in rows])
    idx = np.array([list(depths).index(v) for v in d])
    checks = []
    dz = np.abs(np.array([float(r["z_image_mm"]) for r in rows]) - z_model[idx] * 1e3)
    checks.append(("3-3 图上峰值深度与模型相差 ≤ 1.5 mm", dz.max() <= 1.5, f"最大 {dz.max():.2f} mm（孔 {d[dz.argmax()]:.0f}）"))
    spread = {v: np.ptp(R[d == v]) for v in np.unique(d)}
    bad = [int(v) for v, s in spread.items() if s > 3]
    checks.append(("3-4 同一孔 3 个读数相差 ≤ 3 dB", not bad, f"超差孔 {bad}" if bad else f"最大 {max(spread.values()):.1f} dB"))
    deep = d.max()
    side = R[(d == deep) & (line != 2)] - R[(d == deep) & (line == 2)].mean()
    ok = bool(np.all(np.abs(side) <= 2))
    use = np.ones(len(R), bool) if ok else line == 2
    checks.append((f"3-5 孔 {deep:.0f} 位置线 1、3 与 2 相差 ≤ 2 dB", ok,
                   "、".join(f"{v:+.1f}" for v in side) + " dB" + ("" if ok else "；改为只用位置线 2 的读数")))

    def run(use):
        fit = _fit(idx[use], R[use], M, alphas)
        return fit, {int(v): fit["resid"][d[use] == v].mean() for v in np.unique(d[use])}

    fit, hole_res = run(use)
    bad = [v for v, r in hole_res.items() if abs(r) > 1.5]
    if bad and set(bad) <= {10, 30}:  # 规程 8-1：只有孔 10、30（声束最斜）超差时，删去重算
        dropped = bad
        fit, hole_res = run(use & ~np.isin(d, bad))
        bad = [v for v, r in hole_res.items() if abs(r) > 1.5]
    else:
        dropped = []
    checks.append(("8-1 各孔残差 ≤ 1.5 dB", not bad,
                   (f"超差孔 {bad}" if bad else f"最大 {max(abs(r) for r in hole_res.values()):.2f} dB")
                   + (f"；已删去孔 {dropped} 重算" if dropped else "")))
    checks.append(("8-1 αT 标准差 ≤ 0.0032 dB/mm", fit["sigma"] <= 0.0032 and not fit["at_bound"],
                   f"σ = {fit['sigma']:.4f}" + ("；α 落在搜索边界上，扩大 alphas 重算" if fit["at_bound"] else "")))
    return dict(alpha=fit["alpha"], sigma=fit["sigma"], C=fit["C"], hole_resid=hole_res, dropped=dropped, checks=checks)


def fit_noise(rows, depths, M_alpha, noise_model, eta0):
    """测试 4（纯计算）。M_alpha: 各孔在拟合 α 下的模型峰值 dB（与 depths 对应）；noise_model: {孔深: 各 seed 的模型噪声 dB}（强度 η0）。

    实测和模型都取“噪声 − 同位置孔峰值（位置线 2）”的 dB，差值换算成 η：η ∝ 噪声功率。
    """
    per = {}
    for v, nm in noise_model.items():
        rr = [r for r in rows if float(r["depth_mm"]) == v]
        noise = np.array([_db(r["noise"], r["noise_gain_dB"]) for r in rr if r["noise"].strip()])
        ref = [_db(r["amp"], r["gain_dB"]) for r in rr if int(r["line"]) == 2][0]
        model = np.mean(nm) - M_alpha[list(depths).index(v)]
        per[v] = dict(spread=np.ptp(noise), eta_db=10 * np.log10(eta0) + noise.mean() - ref - model)
    dv = np.array(list(per))
    eta_db = np.array([p["eta_db"] for p in per.values()])
    med = np.median(eta_db)
    slope = np.polyfit(dv, eta_db, 1)[0] * 100
    wide = [int(v) for v, p in per.items() if p["spread"] > 6]
    dev = np.abs(eta_db - med)
    span = slope / 100 * np.ptp(dv)  # 判趋势而不是单点：散斑使单个深度的 η 估计有 1–2 dB 起伏
    return dict(eta=10 ** (med / 10), eta_db=dict(zip(dv.astype(int), eta_db)), slope_db_per_100mm=slope, checks=[
        ("4-4 同一孔 3 个噪声读数相差 ≤ 6 dB", not wide, f"超差孔 {wide}" if wide else "通过"),
        ("4 噪声反推的 η 随深度的总变化 ≤ 3 dB（核对晶粒噪声的深度规律，与 α 基本无关）", abs(span) <= 3,
         f"{dv.min():.0f}→{dv.max():.0f} mm 变化 {span:+.1f} dB；单个深度最大偏离中位数 {dev.max():.1f} dB（孔 {dv[dev.argmax()]:.0f}）"),
    ])


def calibrate_block1340(rows, cL, cT, probe, wedge, n=2.0, alphas=np.arange(0, 0.1001, 0.005), seeds=(0, 1, 2),
                        eta0=1.0, log=print):
    """测试 3、4 全流程（含仿真）。返回 dict：α_T、σ、η、模型表、判据。"""
    holes, depths = hole_geometry(), [b[0] for b in BLOCK1340]
    log("算各孔模型峰值 …")
    M, pos = hole_peaks(probe, wedge, steel(cL, cT, 0.0, n), holes, alphas)
    att = fit_attenuation(rows, depths, M, alphas, pos[:, 1])
    part = steel(cL, cT, att["alpha"], n)
    M_a = CubicSpline(alphas, M, axis=1)(att["alpha"])
    nd = sorted({float(r["depth_mm"]) for r in rows if r["noise"].strip()})
    noise_model = {}
    for v in nd:
        log(f"算孔 {v:.0f} 处的模型晶粒噪声 …")
        noise_model[v] = grain_noise(probe, wedge, part, pos[depths.index(v)], eta0, seeds)
    noi = fit_noise(rows, depths, M_a, noise_model, eta0)
    return dict(cL=cL, cT=cT, alpha_t=att["alpha"], sigma=att["sigma"], n=n, eta=noi["eta"], att=att, noise=noi,
                M=M, pos=pos, alphas=alphas, depths=depths, checks=att["checks"] + noi["checks"])
