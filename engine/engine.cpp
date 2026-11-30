// C ABI 与计算引擎：一个作业 → 图像 / A 扫 / FMC。流程与缓存规则同 Python undt.engine.Engine.compute（SPEC §5、§8）。
// API 边界吞下一切异常：UNDT_ERROR + UTF-8 中文原因，绝不让异常穿过 C ABI。
#include "undt_api.h"
#include "undt_core.h"

#include <algorithm>
#include <chrono>
#include <cstring>
#include <limits>
#include <random>

static_assert(sizeof(undt_material) == 64, "undt_material 64 字节");
static_assert(sizeof(undt_probe) == 88, "undt_probe 88 字节");
static_assert(sizeof(undt_flaw) == 112, "undt_flaw 112 字节");
static_assert(sizeof(undt_job) == 456 && offsetof(undt_job, view_mask) == 52 && offsetof(undt_job, want_views) == 440 &&
              offsetof(undt_job, t0) == 448, "undt_job 456 字节（ABI 3）");
static_assert(sizeof(undt_peak) == 48, "undt_peak 48 字节");
static_assert(sizeof(undt_result) == 856 && offsetof(undt_result, t0) == 832 && offsetof(undt_result, n_views) == 840 &&
              offsetof(undt_result, view_bits) == 844 && offsetof(undt_result, view_images) == 848, "undt_result 856 字节（ABI 3）");
static_assert(sizeof(undt_spectrum_desc_v4) == 48 && offsetof(undt_spectrum_desc_v4, flags) == 12 &&
              offsetof(undt_spectrum_desc_v4, f_hz) == 16 && offsetof(undt_spectrum_desc_v4, re) == 24 &&
              offsetof(undt_spectrum_desc_v4, im) == 32 && offsetof(undt_spectrum_desc_v4, interp_delay_s) == 40,
              "undt_spectrum_desc_v4 48 字节（ABI 4 增量）");
static_assert(sizeof(undt_tx_plan_v5) == 16 && offsetof(undt_tx_plan_v5, first) == 4 && offsetof(undt_tx_plan_v5, count) == 8 &&
              offsetof(undt_tx_plan_v5, step) == 12, "undt_tx_plan_v5 16 字节（ABI 5 增量）");

using namespace undt;

namespace {

const double NaN = std::numeric_limits<double>::quiet_NaN();
using Key = std::vector<double>;

struct TauTab {                      // Engine._tau：相对探头网格（步长 H，SPEC §10.4）上的走时表
    Key key;
    double lo[2], hi[2], H = 0;
    std::vector<double> gx, gz, tt;  // tt[i·(ngx·ngz) + ix·ngz + iz]
    uint64_t id = 0;                 // 每建一张新编号：GPU 后端按它找显存里的副本
};
std::atomic<uint64_t> tab_ids{0};
std::atomic<uint64_t> spec_ids{0};   // 标定复谱句柄编号：FMC 缓存键用它而不用指针（释放后新句柄可能落在同一地址）

}  // namespace

// 标定复谱 S_cal（SPEC §12）：创建时拷贝并去掉线性相位，之后只读，多个 ctx / 线程同时用同一个句柄是安全的
struct undt_spectrum_handle {
    uint64_t id = 0;
    double tau = 0;                  // interp_delay_s
    double late = 0;                 // 冲激响应晚端 τ + t̄ + 3σ，采集窗尾加长这么多（SPEC §12.6）
    std::vector<double> f;
    std::vector<cd> d;               // S_k·e^{−i2π f_k τ}
    // 同 Python CalibratedProbe.spectrum：实部、虚部按 np.interp（left = right = 0，f 等于末点取末点）插，再乘回 e^{+i2π f τ}。
    // 带外为 0，不外推、不退回高斯谱
    cd at(double x) const {
        if (!(x >= f.front() && x <= f.back())) return 0.0;
        size_t j = (size_t)(std::upper_bound(f.begin(), f.end(), x) - f.begin()) - 1;
        cd v = d[j];
        if (j + 1 < f.size() && f[j] != x) {
            double h = f[j + 1] - f[j], u = x - f[j];
            v = {(d[j + 1].real() - d[j].real()) / h * u + d[j].real(), (d[j + 1].imag() - d[j].imag()) / h * u + d[j].imag()};
        }
        return v * std::polar(1.0, 2 * PI * x * tau);
    }
};

struct undt_ctx {
    std::vector<TauTab> tabs;                                      // ≤ 12 张，插入顺序
    GrainCache grains;                                             // 晶粒表 + 底面回波共用上限（同 Python 的 _grains）
    std::vector<std::pair<Key, std::vector<cd>>> backwall;
    Key gkey;
    Grains sec;                                                    // 截面上的晶粒
    Key fkey;                                                      // 上一帧 FMC
    std::vector<double> rf;
    std::vector<cd> spec;
    std::vector<cf> bb, bbs;                                      // 基带迹、i ≤ j 合并迹
    bool have_bb = false;
    double fc = 0, fs = 0, peak = 0;
    int n_t = 0, N = 0;
    Key rkey, nkey;                                                // 混响、噪声的单位图样
    std::vector<double> reverb, noise;
    Key pkey;
    std::shared_ptr<Pulse> pulse;
    Key skey;                                                      // 扇扫几何（相对探头）
    std::vector<double> sDL, stt;
    std::vector<float> image, ascan_rf, ascan_env;
    std::vector<cd> X;                                             // 每帧的大缓冲常驻（Windows 上大块内存每次新分配都整块缺页）
    std::vector<V2> pts;
    std::vector<double> tau[12], env, disp, ad;                    // 走时：6 条声路 × 阵元 / CTFM 发射点
    std::vector<float> img, best, v, vimg;                         // vimg：want_views 的逐视图图像
    std::vector<cd> lines, grid;
    std::vector<int32_t> in_sec;
    std::vector<double> ray_t;
    GpuPtr gpu;                                                    // CUDA 后端（空 = CPU）
    std::string backend;                                           // undt_backend_info
    uint64_t bb_gen = 0;                                           // 基带迹第几代（GPU 据此决定要不要重新上传）
};

namespace {

void fin(double v, const char* what) {
    if (!std::isfinite(v)) throw Error(std::string(what) + " 须为有限数值（NaN / Infinity 拒收）");
}

Material to_mat(const undt_material& m, const char* what, bool solid) {
    const double* f = &m.rho;
    for (int i = 0; i < 7; ++i) fin(f[i], what);
    if (!(m.rho > 0 && m.cl > 0 && m.ct >= 0 && m.att_l >= 0 && m.att_t >= 0 && m.f_ref > 0 && m.att_n >= 0))
        throw Error(std::string(what) + "：需 rho > 0、cl > 0、ct ≥ 0、衰减 ≥ 0、f_ref > 0、att_n ≥ 0");
    if (solid && !(m.ct > 0)) throw Error(std::string(what) + "：工件须为固体（ct > 0）");
    Material M;
    M.rho = m.rho;
    M.cl = m.cl;
    M.ct = m.ct;
    M.att_l = m.att_l;
    M.att_t = m.att_t;
    M.f_ref = m.f_ref;
    M.att_n = m.att_n;
    M.disp = m.dispersion != 0;
    return M;
}

void add(Key& k, const Material& m) {
    k.insert(k.end(), {m.rho, m.cl, m.ct, m.att_l, m.att_t, m.f_ref, m.att_n, (double)m.disp});
}
void add(Key& k, const Probe& p, bool with_xc) {
    k.insert(k.end(), {(double)p.n_el, (double)p.n_seg, (double)p.mp, p.pitch, p.width, p.f0, p.bw, p.wedge_deg, p.height,
                       with_xc ? p.xc : 0.0, p.elev});
}
void add(Key& k, const Setup& S, bool with_xc) {
    add(k, S.probe, with_xc);
    k.push_back((double)S.wedge_on);
    if (S.wedge_on) add(k, S.wedge);
    add(k, S.part);
    k.push_back(S.T);
}

const char* flaw_name(int t) {
    static const char* n[] = {"sdh", "pore", "crack", "polyline", "notch", "fbh", "hole", "polygon"};
    return t >= 0 && t < 8 ? n[t] : "?";
}

// 一个缺陷 → 2D 几何（scatter 各类的 surface() / tips()）；crack_step 为 CRACK n_pts = 0 时的面元间距
FlawGeom build_flaw(const undt_flaw& f, double crack_step, int idx) {
    std::string who = "缺陷 " + std::to_string(idx) + "（" + flaw_name(f.type) + "）";
    if (f.type < 0 || f.type > 7) throw Error("缺陷 " + std::to_string(idx) + "：未知类型 " + std::to_string(f.type));
    const double* d = &f.x;
    for (int i = 0; i < 11; ++i) fin(d[i], who.c_str());
    FlawGeom g;
    g.type = f.type;
    g.c = {f.x, f.z};
    double step = f.step == 0 ? 0.05e-3 : f.step;
    if (!(step > 0)) throw Error(who + "：step 须 > 0");
    auto verts = [&](int nmin) {
        if (f.n_vertices < nmin || !f.vertices) throw Error(who + "：至少需要 " + std::to_string(nmin) + " 个顶点");
        std::vector<V2> v(f.n_vertices);
        double sx = 0, sz = 0;
        for (int i = 0; i < f.n_vertices; ++i) {
            v[i] = {f.vertices[2 * i], f.vertices[2 * i + 1]};
            fin(v[i].x, who.c_str());
            fin(v[i].z, who.c_str());
            sx += v[i].x;
            sz += v[i].z;
        }
        g.c = {sx / f.n_vertices, sz / f.n_vertices};
        for (V2& p : v) p = {p.x - g.c.x, p.z - g.c.z};
        return v;
    };
    int run = 0;
    switch (f.type) {
    case UNDT_FLAW_SDH:
    case UNDT_FLAW_PORE:
        if (!(f.radius > 0)) throw Error(who + "：radius 须 > 0");
        g.radius = f.radius;
        g.point = f.type == UNDT_FLAW_PORE;
        g.yc = f.y0;
        break;
    case UNDT_FLAW_CRACK: {
        if (!(f.length > 0) || f.n_pts < 0) throw Error(who + "：length 须 > 0、n_pts ≥ 0");
        int n = f.n_pts > 0 ? f.n_pts : std::max(8, (int)std::ceil(f.length / crack_step));
        double a = f.angle_deg * (PI / 180.0);
        V2 t{std::cos(a), std::sin(a)}, nr{-t.z, t.x};
        for (int face = 0; face < 2; ++face)
            for (int k = 0; k < n; ++k) {
                double s = ((k + 0.5) / n - 0.5) * f.length;
                g.fac.push_back({{s * t.x, s * t.z}, face ? V2{-nr.x, -nr.z} : nr, f.length / n, face});
            }
        g.K1 = n;
        g.L = f.length;
        g.tip = f.tip_diffraction != 0;
        g.tips = {{{-f.length / 2 * t.x, -f.length / 2 * t.z}, t}, {{f.length / 2 * t.x, f.length / 2 * t.z}, {-t.x, -t.z}}};
        break;
    }
    case UNDT_FLAW_POLYLINE: {
        std::vector<V2> v = verts(2);
        for (size_t i = 0; i + 1 < v.size(); ++i) {
            double Lg = std::hypot(v[i + 1].x - v[i].x, v[i + 1].z - v[i].z);
            if (!(Lg > 0)) throw Error(who + "：相邻顶点不能重合");
            g.L += Lg;
        }
        segments(v, step, false, g.fac, run);
        size_t K = g.fac.size();
        for (size_t k = 0; k < K; ++k) {
            Facet b = g.fac[k];
            b.n = {-b.n.x, -b.n.z};
            b.run += run;
            g.fac.push_back(b);
        }
        g.K1 = (int)K;
        V2 u0{v[1].x - v[0].x, v[1].z - v[0].z}, u1{v[v.size() - 2].x - v.back().x, v[v.size() - 2].z - v.back().z};
        double n0 = std::hypot(u0.x, u0.z), n1 = std::hypot(u1.x, u1.z);
        g.tips = {{v[0], {u0.x / n0, u0.z / n0}}, {v.back(), {u1.x / n1, u1.z / n1}}};
        g.tip = f.tip_diffraction != 0;
        break;
    }
    case UNDT_FLAW_NOTCH: {
        if (!(f.width > 0) || f.z_tip == f.z_mouth) throw Error(who + "：width 须 > 0，z_tip ≠ z_mouth");
        g.c = {f.x, (f.z_mouth + f.z_tip) / 2};
        double h = f.width / 2, dd = (f.z_tip - f.z_mouth) / 2;
        std::vector<V2> v = dd > 0 ? std::vector<V2>{{-h, -dd}, {-h, dd}, {h, dd}, {h, -dd}}
                                   : std::vector<V2>{{h, -dd}, {h, dd}, {-h, dd}, {-h, -dd}};
        segments(v, step, false, g.fac, run);
        break;
    }
    case UNDT_FLAW_FBH: {
        if (!(f.length > 0)) throw Error(who + "：length（直径）须 > 0");
        double a = f.angle_deg * (PI / 180.0), r = f.length / 2;
        V2 t{std::cos(a), std::sin(a)};
        segments({{t.x * f.length / 2, t.z * f.length / 2}, {-t.x * f.length / 2, -t.z * f.length / 2}}, step, false, g.fac, run);
        for (size_t k = 0; k < g.fac.size(); ++k) {
            Facet& b = g.fac[k];
            double s = b.y.x * t.x + b.y.z * t.z;
            b.w = b.w * 2 * std::sqrt(std::max(r * r - s * s, 0.0));   // 弦长加权（圆盘沿 y 的宽度）
            b.run = (int)k;                                            // 权重不等：每个面元单独成段
        }
        g.point = true;
        g.yc = f.y0;
        break;
    }
    case UNDT_FLAW_HOLE: {
        if (!(f.radius > 0) || f.n_pts < 0) throw Error(who + "：radius 须 > 0、n_pts ≥ 0");
        int n = f.n_pts > 0 ? f.n_pts : 256;
        for (int k = 0; k < n; ++k) {
            double phi = 2 * PI * (k + 0.5) / n;
            V2 nr{std::cos(phi), std::sin(phi)};
            g.fac.push_back({{f.radius * nr.x, f.radius * nr.z}, nr, 2 * PI * f.radius / n, k});
        }
        break;
    }
    case UNDT_FLAW_POLYGON: {
        std::vector<V2> v = verts(3);
        double area = 0;
        for (size_t i = 0; i < v.size(); ++i) {
            const V2 &p = v[i], &q = v[(i + 1) % v.size()];
            area += p.x * q.z - q.x * p.z;
        }
        area *= 0.5;
        if (!(area < 0)) std::reverse(v.begin(), v.end());            // 有向面积 < 0 时左法向朝外
        segments(v, step, true, g.fac, run);
        break;
    }
    default:
        break;
    }
    return g;
}

struct Prepared {                    // 校验、换算后的作业
    Setup S;
    int mode, display, wave;
    bool all_modes, backwall;
    std::vector<GpuView> views;      // 要成像的视图。这里的 tx/rx 是路径编号；成像时压紧成当前表下标
    std::vector<int> vbit;           // 各视图的 view_mask 位号
    std::vector<char> vmain;         // 是否属于主 image（view_mask 所选；want_views 时其余视图只进 view_images）
    bool want_views = false;
    std::vector<double> xg, zg, angles;
    std::vector<FlawGeom> act;       // 参与正演的缺陷
    std::vector<int> act_idx;        // 它们在 job.flaws 中的下标
    std::vector<int32_t> in_sec;
};

Prepared prepare(const undt_job& j) {
    Prepared P;
    if (j.mode < 0 || j.mode > 3) throw Error("mode 须为 sscan / tfm / multiview / beam（0..3）");
    if (j.display < 0 || j.display > 1) throw Error("display 须为 envelope / rf（0、1）");
    if (j.display == UNDT_DISPLAY_RF && j.mode != UNDT_MODE_SSCAN) throw Error("display = rf 只支持 sscan（TFM 输出包络）");
    if (j.wave != UNDT_WAVE_L && j.wave != UNDT_WAVE_T) throw Error("wave 须为 L 或 T");
    P.mode = j.mode;
    P.display = j.display;
    P.wave = j.wave;
    P.all_modes = j.all_modes != 0;
    P.backwall = j.backwall != 0;
    const undt_probe& p = j.probe;
    if (p.n_el < 1 || p.n_el > 128) throw Error("probe.n_el 须在 1..128");
    if (p.n_seg < 1 || p.n_seg > 64) throw Error("probe.n_seg 须在 1..64");
    const double* pd = &p.pitch;
    for (int i = 0; i < 9; ++i) fin(pd[i], "probe");
    if (!(p.f0 > 0 && p.bw > 0 && p.width > 0 && p.elevation >= 0)) throw Error("probe：需 f0 > 0、bw > 0、width > 0、elevation ≥ 0");
    Setup& S = P.S;
    S.probe.n_el = p.n_el;
    S.probe.n_seg = p.n_seg;
    S.probe.mp = p.miller_pursey != 0;
    S.probe.pitch = p.pitch;
    S.probe.width = p.width;
    S.probe.f0 = p.f0;
    S.probe.bw = p.bw;
    S.probe.wedge_deg = p.wedge_deg;
    S.probe.height = p.height;
    S.probe.xc = p.x_center;
    S.probe.elev = p.elevation;
    S.wedge_on = j.has_wedge != 0;
    if (S.wedge_on) S.wedge = to_mat(j.wedge, "wedge", false);
    S.part = to_mat(j.part, "part", true);
    fin(j.T, "part.T");
    if (!(j.T > 0)) throw Error("part.T 须 > 0");
    S.T = j.T;
    if (!S.wedge_on && j.wave != UNDT_WAVE_L) throw Error("接触式（无楔块）只支持 wave = L");
    if (j.view_mask >> 21) throw Error("view_mask 只能使用 bit 0..20");
    if (j.view_mask && j.mode != UNDT_MODE_MULTIVIEW) throw Error("view_mask 只适用于多视图成像");
    if (j.mode == UNDT_MODE_MULTIVIEW) {
        int w = j.wave, ww = w == L ? 2 : 5;
        P.want_views = j.want_views != 0;
        for (int a = 0, bit = 0; a < 6; ++a)
            for (int b = a; b < 6; ++b, ++bit) {
                bool legacy = (a == w || a == ww) && (b == w || b == ww);
                bool main = j.view_mask ? (j.view_mask & (1u << bit)) != 0 : legacy;
                bool legal = S.wedge_on || ((a == 0 || a == 2) && (b == 0 || b == 2));   // 接触式只有 L、LL
                if (main && !legal) throw Error("接触式多视图只支持 L 和 LL 声路，所选视图含 T");
                if (!main && !(P.want_views && legal)) continue;
                // 非对称电子噪声使互易对的两幅像不同，沿用取两方向包络最大值的规则。
                P.views.push_back({a, b, a == b ? 1 : j.has_noise && j.noise_rms > 0 ? 2 : 0});
                P.vbit.push_back(bit);
                P.vmain.push_back(main);
            }
    }
    const double* sc = &j.roughness;
    const char* names[] = {"roughness", "speckle_eta", "reverb_db", "noise_rms", "fs", "grid_x0", "grid_x1", "grid_z0", "grid_z1",
                           "grid_step", "ang0", "ang1", "dang"};
    for (int i = 0; i < 13; ++i)
        if ((i != 2 || j.has_reverb) && (i != 3 || j.has_noise)) fin(sc[i], names[i]);
    if (!(j.roughness >= 0 && j.speckle_eta >= 0 && j.fs >= 0)) throw Error("roughness、speckle_eta、fs 须 ≥ 0");
    if (j.has_noise && !(j.noise_rms >= 0)) throw Error("noise_rms 须 ≥ 0");
    if (j.has_reverb && !S.wedge_on) throw Error("楔块混响杂波需要楔块");
    if (j.has_focus) {
        fin(j.focus_depth, "focus_depth");
        if (!(j.focus_depth > 0)) throw Error("focus_depth 须 > 0");
    }
    if (j.has_ascan) fin(j.ascan_angle, "ascan_angle");
    fin(j.t0, "t0");
    if (j.has_point) {
        fin(j.point_x, "point_x");
        fin(j.point_z, "point_z");
    }
    if (j.has_time) fin(j.time, "time");
    if (j.mode == UNDT_MODE_BEAM && !j.has_ascan) throw Error("beam 模式需要声束角（has_ascan = 1、ascan_angle）");
    double st = j.grid_step, x0 = j.grid_x0, x1 = j.grid_x1, z0 = j.grid_z0, z1 = j.grid_z1;
    if (!(st > 0 && x1 > x0 && z1 > z0 && z0 >= 0)) throw Error("grid 须满足 step > 0、x1 > x0、z1 > z0 ≥ 0（z 为展开坐标，工件内）");
    if ((x1 - x0) / st * (z1 - z0) / st > 4e6) throw Error("网格超过 400 万像素：请加大 step 或缩小范围");
    P.xg = np_arange(x0, x1 + st / 2, st);
    P.zg = np_arange(z0, z1 + st / 2, st);
    if (P.zg.size() < 2) throw Error("grid.z 至少要两行");
    if (!(j.ang1 > j.ang0 && j.dang > 0)) throw Error("扇扫角度须 [起始角, 终止角, 步长]，终止 > 起始、步长 > 0");
    P.angles = np_arange(j.ang0, j.ang1 + j.dang / 2, j.dang);
    if (!S.wedge_on && !(P.angles.front() > -90 && P.angles.back() < 90 && (!j.has_ascan || std::fabs(j.ascan_angle) < 90)))
        throw Error("接触式扇扫 / A 扫角度须在 (−90°, 90°) 内");
    if (S.wedge_on) {                                         // 同 Python：c_wedge / c_wave · sin(max|扇扫角, A 扫角|) ≥ 1
        double amax = 0;
        for (double a : P.angles) amax = std::max(amax, std::fabs(a));
        if (j.has_ascan) amax = std::max(amax, std::fabs(j.ascan_angle));
        if (S.wedge.cl / S.part.c(j.wave) * std::sin(amax * (PI / 180.0)) >= 1)
            throw Error(std::string("扇扫 / A 扫角度超过楔块内的临界角（") + (j.wave == L ? "L" : "T") + " 波，楔块 cL = " +
                        std::to_string(S.wedge.cl) + " m/s）");
    }
    if (j.mode == UNDT_MODE_SSCAN && P.angles.size() < 2) throw Error("扇扫至少需要两个角度");
    if (j.n_flaws < 0 || (j.n_flaws > 0 && !j.flaws)) throw Error("flaws 与 n_flaws 不一致");
    double crack_step = S.part.c(j.wave) / p.f0 / 16;
    bool point = false;
    fin(p.y, "probe.y");
    for (int i = 0; i < j.n_flaws; ++i) {                     // 截面筛选前先校验全部缺陷结构
        const undt_flaw& f = j.flaws[i];
        FlawGeom g = build_flaw(f, crack_step, i);
        double y = p.y;
        if (!g.point && !(f.y0 <= f.y1)) throw Error("缺陷 " + std::to_string(i) + "：沿焊缝范围须 y0 ≤ y1");
        bool use = g.point || (f.y0 <= y && y <= f.y1);       // 点状缺陷总参与正演（离面由出平面因子衰减）
        if (g.point) {
            point = true;
            double half = f.type == UNDT_FLAW_PORE ? f.radius : f.length / 2;
            if (std::fabs(y - f.y0) < half) P.in_sec.push_back(i);
        } else if (use) {
            P.in_sec.push_back(i);
        }
        if (use) {
            P.act.push_back(std::move(g));
            P.act_idx.push_back(i);
        }
    }
    if (point && !(p.elevation > 0)) throw Error("气孔 / 平底孔是点状缺陷，需要阵元长度 elevation > 0");
    return P;
}

// CTFM 发射计划（SPEC §13，同 Python probe.tx_shots / engine._tx_plan）：on = false 是单阵元全矩阵（NULL 或 {0, 1, 1}），与 v4 逐位相同
struct Tx {
    int first = 0, count = 1, step = 1, shots = 0;
    bool on = false;
};
Tx tx_plan(const undt_tx_plan_v5* t, int n_el, int mode) {
    Tx x;
    x.shots = n_el;
    if (!t) return x;
    if (t->struct_size != (int32_t)sizeof(undt_tx_plan_v5)) throw Error("tx.struct_size 须为 16（sizeof(undt_tx_plan_v5)）");
    if (!(t->first >= 0 && t->count >= 1 && t->count <= std::min(64, n_el) && t->step >= 1 && t->first <= n_el - t->count))
        throw Error("tx：要 first ≥ 0、1 ≤ count ≤ min(64, n_el = " + std::to_string(n_el) + ")、step ≥ 1、first + count ≤ n_el（至少发一次），"
                    "收到 first = " + std::to_string(t->first) + "、count = " + std::to_string(t->count) + "、step = " + std::to_string(t->step));
    if (t->first == 0 && t->count == 1 && t->step == 1) return x;
    if (mode != UNDT_MODE_TFM && mode != UNDT_MODE_MULTIVIEW)
        throw Error("CTFM 发射计划只用于 tfm / multiview_tfm（扇扫、声场按聚焦法则发射，没有分组发射）");
    x.first = t->first;
    x.count = t->count;
    x.step = t->step;
    x.shots = (n_el - x.first - x.count) / x.step + 1;
    x.on = true;
    return x;
}

// 每次发射当成孔径中心的点源，A 次发射排成等间距虚拟线阵（同 Python probe.tx_sources）：A 个、间距 step·pitch，中心沿阵列方向挪
// u·pitch，u = first + ((A − 1)·step + count − n_el)/2（半整数，精确）。发射腿的走时表照阵元算（tau_table 按几何进键，自动和阵元表分开）。
// shortcut: 点源近似只在远场准（tests/test_ctfm.py 量的近场偏差见 SPEC §13），同 TPAC PwImager 的发法；要近场准两边一起改成按组内阵元合成
Probe tx_probe(const Probe& p, const Tx& t) {
    Probe v = p;
    double d = (t.first + ((t.shots - 1) * t.step + t.count - p.n_el) / 2.0) * p.pitch;
    V2 ax = p.axis();
    v.n_el = t.shots;
    v.pitch = t.step * p.pitch;
    v.xc = p.xc + d * ax.x;
    v.height = p.height - d * ax.z;
    return v;
}

// A 扫那条声线上图像各行深度对应的 A 扫时刻 2·min_i(δ_i + τ_i)（与 sscan 逐点取样同法），只依赖几何
void ray_table(undt_ctx& C, const Setup& S, const std::vector<double>& zg, double ang, const std::vector<double>& dl, int wave,
               undt_result& R) {
    double xe = exit_point(S, ang, wave), tn = std::tan(ang * (PI / 180.0));
    C.ray_t.resize(zg.size());
    for (size_t iz = 0; iz < zg.size(); ++iz) {
        double m = HUGE_VAL;
        for (int i = 0; i < S.probe.n_el; ++i)
            m = std::min(m, dl[i] + travel_time(S, S.probe.element(i), {xe + zg[iz] * tn, zg[iz]}, path1(wave)));
        C.ray_t[iz] = 2 * m;
    }
    R.ray_exit_x = xe;
    R.ray_tan = tn;
    R.ray_t = C.ray_t.data();
    R.angle = ang;
}

// 本帧峰值内存的估算（字节，SPEC §10.7）：迹（rf、解析谱、基带、合并迹、混响 / 噪声）、频域 X 与底面缓存、走时表与像素走时、
// 逐视图图像、晶粒表与逐晶粒插值。在分配之前查，超过 2 GB 报错，免得分配失败或把桌面端拖进换页。
// shortcut: 按当前作业估，比实测 DLL 峰值低约 15%；不计 ctx 里别的缓存（走时表 ≤ 12 张、晶粒表见 grains_fmc 的 1 GB 上限）——
//           要算就得按键区分本帧会复用的表，否则接近上限的作业会把自己的缓存重复计入而反复失败或重建
// A：FMC 的发射行数（单阵元 N；CTFM 是发射次数，迹、基带都是 A·N 条，没有合并迹，另有 A 个发射点的走时表，非对角视图各成两幅）
void mem_guard(const Prepared& P, int N, int A, double n_t, double nF, bool extra_rf, double eta, double gx0, double gx1, double gz0,
               double gz1, double H, double hg) {
    bool ctfm = A != N;
    double NN = (double)N * N, AN = (double)A * N;
    double b = AN * n_t * (8 + 16 + 8) + (ctfm ? 0.0 : N * (N + 1) / 2.0 * n_t * 8) + 2 * NN * nF * 16;   // 频域 X 仍是 N × N
    if (extra_rf) b += 2 * AN * n_t * 8;
    double NP = (double)P.xg.size() * P.zg.size();
    if (P.mode == UNDT_MODE_TFM || P.mode == UNDT_MODE_MULTIVIEW) {
        bool used[6] = {};
        for (const GpuView& v : P.views) used[v.tx] = used[v.rx] = true;
        int np = P.mode == UNDT_MODE_TFM ? 1 : (int)std::count(used, used + 6, true);
        double Pg = ((P.xg.back() - P.xg.front() + 60e-3) / H + 2) * ((P.zg.back() - P.zg.front()) / H + 3);
        b += np * (N + (ctfm ? A : 0)) * (Pg + NP) * 8 + NP * 4 * (P.views.size() * (ctfm ? 2 : 1) + 4);
    }
    if (eta > 0) {
        const Setup& S = P.S;
        double lam = S.part.c(P.wave) / S.part.f_ref, rho3 = 4 / (lam * lam * 4e-3);
        double G = rho3 * (gx1 - gx0) * 4e-3 * (gz1 - gz0);
        double Pgg = ((gx1 - gx0 + 40e-3 + 2 * hg) / hg + 2) * ((gz1 - gz0 + 2e-3 + 2 * hg) / hg + 2);   // grains_fmc 的表范围
        b += Pgg * (N * (2 * 4 + 2 * 6 * 8) + 2 * 4) + N * G * (2 * 8 + 2 * 6 * 8) + 4 * G * 6 * 4;
    }
    if (b > 2.0 * (1 << 30))
        throw Error("预计峰值内存约 " + std::to_string((int)std::ceil(b / (1 << 20))) + " MB，超过 2 GB：请把 t0 设为自动（采集窗从最早回波起）、"
                    "缩小成像范围或增大网格步长、减少阵元数");
}

double ms_since(std::chrono::steady_clock::time_point t) {
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t).count();
}

// 走时表步长 H = max(0.25 mm, min(grid_step, 1 mm))（SPEC §10.4，粗网格的大厚度工件不必建 0.25 mm 的表）
double tab_step(double grid_step) { return std::max(0.25e-3, std::min(grid_step, 1.0e-3)); }

// Engine._tau 的表：相对探头的网格，越界时连同 ±30 mm 余量并集重建，最多 12 张。返回的引用到下一次调用前有效
const TauTab& tau_table(undt_ctx& C, const Setup& S, Path path, bool withT, const std::vector<V2>& pts, double H, CancelFlag cancel) {
    Setup base = S;
    base.probe.xc = 0;
    Key key;
    add(key, base.probe, false);
    key.push_back((double)S.wedge_on);
    if (S.wedge_on) add(key, S.wedge);
    key.insert(key.end(), {S.part.cl, S.part.ct, (double)path.n, (double)path.a, (double)path.b, withT ? S.T : -1.0, H});
    double lo[2] = {HUGE_VAL, HUGE_VAL}, hi[2] = {-HUGE_VAL, -HUGE_VAL};
    for (const V2& p : pts) {
        double rx = p.x - S.probe.xc;
        lo[0] = std::min(lo[0], rx);
        hi[0] = std::max(hi[0], rx);
        lo[1] = std::min(lo[1], p.z);
        hi[1] = std::max(hi[1], p.z);
    }
    TauTab* tab = nullptr;
    for (TauTab& t : C.tabs)
        if (t.key == key) tab = &t;
    if (!tab || lo[0] < tab->lo[0] || lo[1] < tab->lo[1] || hi[0] > tab->hi[0] || hi[1] > tab->hi[1]) {
        if (tab)
            for (int d = 0; d < 2; ++d) {
                lo[d] = std::min(lo[d], tab->lo[d]);
                hi[d] = std::max(hi[d], tab->hi[d]);
            }
        TauTab t;
        t.key = key;
        t.H = H;
        t.lo[0] = lo[0] - 30e-3;
        t.lo[1] = std::max(lo[1] - H, 0.0);
        t.hi[0] = hi[0] + 30e-3;
        t.hi[1] = hi[1] + H;
        t.gx = np_arange(t.lo[0], t.hi[0] + H, H);
        t.gz = np_arange(t.lo[1], t.hi[1] + H, H);
        size_t ngz = t.gz.size(), Pg = t.gx.size() * ngz;
        int N = S.probe.n_el;
        t.tt.resize((size_t)N * Pg);
        t.id = ++tab_ids;
        if (C.gpu && S.wedge_on) {
            std::vector<V2> el(N);
            for (int i = 0; i < N; ++i) el[i] = base.probe.element(i);
            gpu_tau_table(*C.gpu, t.id, el, t.gx, t.gz, S.wedge.cl, S.part.c(path.a), S.part.c(path.b), path, S.T, t.tt.data(), cancel);
        } else
            parallel_for((int64_t)Pg, [&](int64_t q0, int64_t q1) {
                for (int64_t q = q0; q < q1; ++q) {
                    V2 pt{t.gx[(size_t)q / ngz], t.gz[(size_t)q % ngz]};
                    for (int i = 0; i < N; ++i) t.tt[(size_t)i * Pg + q] = travel_time(base, base.probe.element(i), pt, path);
                }
            }, cancel);
        if (!tab && C.tabs.size() >= 12) C.tabs.erase(C.tabs.begin());
        if (tab) *tab = std::move(t);
        else {
            C.tabs.push_back(std::move(t));
            tab = &C.tabs.back();
        }
    }
    return *tab;
}

GpuTab gpu_tab(const TauTab& t, const Probe& p) {
    return {t.id, t.tt.data(), t.gx.size() * t.gz.size(), (int)t.gx.size(), (int)t.gz.size(), t.gx[0], t.gz[0], t.H, p.n_el, p.xc};
}

// Engine._tau：阵元 → pts 沿声路的走时 (N, P)，表上双线性插值（网格外按边上的格子线性外推）
void tau_lookup(undt_ctx& C, const Setup& S, Path path, bool withT, const std::vector<V2>& pts, double H, std::vector<double>& out,
                CancelFlag cancel) {
    const TauTab& t = tau_table(C, S, path, withT, pts, H, cancel);
    size_t P = pts.size(), ngx = t.gx.size(), ngz = t.gz.size(), Pg = ngx * ngz;
    int N = S.probe.n_el;
    out.resize((size_t)N * P);
    parallel_for((int64_t)P, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            double ux = (pts[(size_t)q].x - S.probe.xc - t.gx[0]) / H, uz = (pts[(size_t)q].z - t.gz[0]) / H;
            long long ix = std::min(std::max((long long)ux, 0LL), (long long)ngx - 2);
            long long iz = std::min(std::max((long long)uz, 0LL), (long long)ngz - 2);
            double fx = ux - ix, fz = uz - iz;
            size_t a = (size_t)(ix * ngz + iz), b = (size_t)((ix + 1) * ngz + iz);
            double w0 = (1 - fx) * (1 - fz), w1 = fx * (1 - fz), w2 = (1 - fx) * fz, w3 = fx * fz;
            for (int i = 0; i < N; ++i) {
                const double* tt = t.tt.data() + (size_t)i * Pg;
                out[(size_t)i * P + q] = tt[a] * w0 + tt[b] * w1 + tt[a + 1] * w2 + tt[b + 1] * w3;
            }
        }
    }, cancel);
}

void set_peak(undt_peak& pk, const std::vector<double>& env, const Prepared& P) {
    size_t nx = P.xg.size(), best = SIZE_MAX;
    double bv = -1;
    for (size_t k = 0; k < env.size(); ++k)
        if (env[k] > bv) {                                    // nanargmax：NaN 比较为假，取第一个最大
            bv = env[k];
            best = k;
        }
    if (best == SIZE_MAX) throw Error("网格与成像区域没有交集");
    pk.ix = (int32_t)(best % nx);
    pk.iz = (int32_t)(best / nx);
    pk.x = P.xg[(size_t)pk.ix];
    pk.z = P.zg[(size_t)pk.iz];
    pk.value = bv;
    pk.z_real = pk.z <= P.S.T ? pk.z : 2 * P.S.T - pk.z;
    pk.leg = pk.z <= P.S.T ? UNDT_LEG_DIRECT : UNDT_LEG_SKIP;
}

// 带内频点（SPEC §11.4、§12）：rfftfreq 格点上 f > 0 且 |S(f)| > 1e-3·max_{f>0}|S|，返回首个带内下标 k0。首、末带内频点之间
// 低于门限的缺口也进表、谱值置 0：Python 的布尔掩码在那里本来就是 0（代数等价），to_time 照旧按连续下标写。名义高斯谱单峰，没有缺口
template <class T, class F>
int band(F&& spectrum, int n_t, double fs, std::vector<double>& fb, std::vector<T>& spv) {
    double val = 1.0 / (n_t * (1.0 / fs)), smax = 0;
    std::vector<T> s((size_t)n_t / 2 + 1);
    for (int k = 1; k <= n_t / 2; ++k) smax = std::max(smax, std::abs(s[k] = spectrum(k * val)));
    int k0 = 0, k1 = -1;
    for (int k = 1; k <= n_t / 2; ++k)
        if (std::abs(s[k]) > 1e-3 * smax) {
            if (!k0) k0 = k;
            k1 = k;
        }
    for (int k = k0; k <= k1; ++k) {
        fb.push_back(k * val);
        spv.push_back(std::abs(s[k]) > 1e-3 * smax ? s[k] : T(0));
    }
    return k0;
}

void init_result(undt_result* o) {
    std::memset(o, 0, sizeof(*o));
    undt_peak np{NaN, NaN, NaN, NaN, -1, -1, 0, 0};
    o->x0 = o->z0 = o->step = o->max_abs = NaN;
    o->envelope_peak = o->display_peak = np;
    o->ang0 = o->ang1 = o->dang = o->angle = NaN;
    o->ascan_t0 = o->ascan_dt = o->ray_exit_x = o->ray_tan = NaN;
    o->point_value = NaN;
    o->point_ix = o->point_iz = -1;
    o->fs = o->fmc_peak = NaN;
}

// cal：标定复谱（amp = CALIBRATED_LINEAR_RF），NULL = 名义高斯谱（ABI 3 的流程，逐位不变）；txp：CTFM 发射计划（SPEC §13），NULL = 单阵元全矩阵
int32_t run(undt_ctx& C, const undt_job& job, int32_t amp, const undt_spectrum_handle* cal, const undt_tx_plan_v5* txp, undt_result& R) {
    auto tic = std::chrono::steady_clock::now();
    if (amp == UNDT_AMP_LEGACY_VIRTUAL_REF) {
        if (cal) throw Error("LEGACY 模式不带复谱句柄");
    } else if (amp != UNDT_AMP_CALIBRATED_LINEAR_RF) {
        throw Error("amplitude_mode 须为 LEGACY_VIRTUAL_REF（0）或 CALIBRATED_LINEAR_RF（1）");
    } else if (!cal) {
        throw Error("标定模式要给复谱句柄（undt_spectrum_create_v4）");
    } else if (job.mode == UNDT_MODE_BEAM) {
        throw Error("标定模式不支持声场：S_cal 是双程整链响应，没有单程发射谱");
    } else if (job.has_reverb) {
        throw Error("标定模式不加楔块混响：混响电平按 fmc_peak 的相对量定，会随缺陷变，档案也没有标定混响");
    } else if (!(job.fs > 0)) {
        throw Error("标定模式要给标定采样率 fs（不按名义频带自动选）");
    }
    CancelFlag cancel = job.cancel;
    Prepared P = prepare(job);
    Setup& S = P.S;
    const Probe& pr = S.probe;
    int N = pr.n_el, wave = P.wave, nx = (int)P.xg.size(), nz = (int)P.zg.size();
    const Tx tx = tx_plan(txp, N, P.mode);
    const int rows = tx.shots;                                 // FMC 的发射行数：单阵元 N，CTFM 发射次数
    Setup Sv = S;                                              // 发射点的阵列：单阵元就是探头，CTFM 是孔径中心的虚拟线阵
    if (tx.on) Sv.probe = tx_probe(pr, tx);
    double y = job.probe.y;
    bool has_depth = job.has_focus != 0;
    double depth = job.focus_depth;
    C.in_sec = P.in_sec;
    R.nx = nx;
    R.nz = nz;
    R.x0 = P.xg[0];
    R.z0 = P.zg[0];
    R.step = job.grid_step;
    R.n_el = N;
    R.n_in_section = (int32_t)C.in_sec.size();
    R.in_section = C.in_sec.empty() ? nullptr : C.in_sec.data();
    // 采样率（SPEC §5）
    double sg = pr.sigma_f(), f_hi = pr.f0 + sg * std::sqrt(2 * std::log(1000.0));
    double fs = job.fs;
    if (fs == 0) fs = std::max(25e6, 1e6 * std::ceil(4 * f_hi / 1e6));
    else if (f_hi >= fs / 2)
        throw Error("采样率 " + std::to_string(fs / 1e6) + " MHz 不足：探头频带上限 " + std::to_string(f_hi / 1e6) +
                    " MHz，需要 fs > " + std::to_string(2 * f_hi / 1e6) + " MHz");
    R.fs = fs;
    std::vector<double>& env = C.env;                         // 包络与实际输出（double，求峰用）
    std::vector<double>& disp = C.disp;
    env.clear();
    disp.clear();
    int kind = UNDT_KIND_ENVELOPE;

    if (P.mode == UNDT_MODE_BEAM) {
        double ang = job.ascan_angle;
        std::vector<double> dl = focal_law(S, ang, wave, has_depth, depth);
        if (job.has_time) {
            Key key;
            add(key, S, true);
            key.insert(key.end(), {(double)wave, ang, has_depth ? depth : -1.0, P.xg.front(), P.xg.back(), P.zg.front(), P.zg.back(),
                                   (double)nx, (double)nz});
            if (!C.pulse || C.pkey != key) {
                C.pulse.reset();
                C.pulse = beam_pulse(S, P.xg, P.zg, wave, dl, cancel);
                C.pkey = key;
            }
            std::vector<cd> v;
            pulse_snapshot(*C.pulse, job.time, v, cancel);
            env.resize(v.size());
            disp.resize(v.size());
            for (size_t k = 0; k < v.size(); ++k) {             // 脉冲声场的“值”是实部快照：两个峰都按 |实部|（同 Python）
                disp[k] = v[k].real();
                env[k] = std::fabs(disp[k]);
            }
            kind = UNDT_KIND_FIELD_RF;
        } else {
            beam_cw(S, P.xg, P.zg, wave, dl, env, cancel);
            disp = env;
            kind = UNDT_KIND_FIELD_CW;
        }
        ray_table(C, S, P.zg, ang, dl, wave, R);              // 声场模式没有 FMC，A 扫为空，深度 ↔ 时刻表照给
        R.n_t = 0;
        R.fmc_peak = 0;
    } else {
        // ---------- 声路、分块、采集窗（SPEC §4、§5） ----------
        bool contact = !S.wedge_on;
        std::vector<Path> legs = flaw_legs(wave, P.all_modes, contact);
        double c_min = HUGE_VAL;
        for (const Path& p : legs) c_min = std::min({c_min, S.part.c(p.a), S.part.c(p.b)});
        std::vector<std::pair<int, int>> combos;
        if (P.backwall) {
            if (P.all_modes && !contact) combos = {{L, L}, {L, T}, {T, L}, {T, T}};
            else combos = {{wave, wave}};
        }
        double eta = job.speckle_eta;
        double gx0 = P.xg.front() - 5e-3, gx1 = P.xg.back() + 5e-3;
        // 晶粒区深度范围（SPEC §10.5）：网格各行的真实深度夹到 [0, T]，最小、最大各外扩 5 mm 再夹到 [0, T]
        double zr_lo = HUGE_VAL, zr_hi = -HUGE_VAL;
        for (double z : P.zg) {
            double zr = std::min(std::max(z <= S.T ? z : 2 * S.T - z, 0.0), S.T);
            zr_lo = std::min(zr_lo, zr);
            zr_hi = std::max(zr_hi, zr);
        }
        double gz0 = std::max(zr_lo - 5e-3, 0.0), gz1 = std::min(zr_hi + 5e-3, S.T);
        auto tt_max = [&](V2 pt, Path p) {
            double m = 0;
            for (int i = 0; i < N; ++i) m = std::max(m, travel_time(S, pr.element(i), pt, p));
            return m;
        };
        double tmax = 0;
        for (V2 c : {V2{P.xg.front(), P.zg.back()}, V2{P.xg.back(), P.zg.back()}, V2{P.xg.front(), 0.0}, V2{P.xg.back(), 0.0}})
            tmax = std::max(tmax, 2 * tt_max(c, path1(wave)));
        double kmax_w = 2 * PI * f_hi / c_min;                 // 采集窗按频带上限分块（真实 f[-1] 依赖 n_t）
        double z_first = HUGE_VAL;                             // 全部回波最早到达的竖直深度下界（SPEC §10.3）
        for (const FlawGeom& g : P.act)
            for (const Block& b : split_flaw(g, S, kmax_w)) {
                z_first = std::min(z_first, std::max(0.0, b.c.z - b.ext));
                // 点状缺陷：每个阵元的走时加出平面 Fresnel 延时 (|Δy| + H/2)² / (2 Σ r c)（SPEC §5 第 2 项，同 Python）
                double dy = std::fabs(y - b.yc) + pr.elev / 2, off = b.point && pr.elev > 0 ? dy * dy : 0.0;
                for (const Path& p : legs) {
                    double m = 0;
                    for (int i = 0; i < N; ++i) {
                        V2 el = pr.element(i);
                        double t = travel_time(S, el, b.c, p);
                        if (off > 0) t += off / (2 * oop_distance(S, el, b.c, p) * S.part.c(p.last()));
                        m = std::max(m, t);
                    }
                    tmax = std::max(tmax, 2 * m + 2 * b.ext / c_min);
                }
            }
        if (P.backwall) z_first = std::min(z_first, S.T);
        if (eta > 0) z_first = std::min(z_first, gz0);
        if (job.has_reverb) z_first = 0;                       // 楔块混响从楔块–工件界面首波起（SPEC §10.3）
        double c1 = S.wedge_on ? S.wedge.cl : S.part.cl;
        for (auto cb : combos)                                 // 底面回波：各收发对（阵元中心）按 _backwall 的声线
            for (int i = 0; i < N; ++i)
                for (int jj = 0; jj < N; ++jj) {
                    V2 s = pr.element(i), r = pr.element(jj);
                    tmax = std::max(tmax, fermat_bounce(s.x, s.z + r.z, r.x, 0.0, c1, S.part.c(cb.first), S.part.c(cb.second), S.T).t);
                }
        if (eta > 0)
            for (V2 c : {V2{gx0, gz0}, V2{gx1, gz0}, V2{gx0, gz1}, V2{gx1, gz1}})
                tmax = std::max({tmax, 2 * tt_max(c, path1(wave)), 2 * tt_max(c, path2(wave, wave))});
        double dmax = 0;                                       // 接触式也按扇扫与 A 扫角的聚焦延时（SPEC §10.2）
        std::vector<double> angs = P.angles;
        if (job.has_ascan) angs.push_back(job.ascan_angle);
        for (double a : angs)
            for (double d : focal_law(S, a, wave, has_depth, depth)) dmax = std::max(dmax, d);
        double lead = 2e-6 + 6 / (2 * PI * sg), t_max = tmax + 2 * dmax + 2e-6 + 6 / (2 * PI * sg);   // 同 Python 的加法顺序
        if (cal) t_max += cal->late;                           // 标定复谱的整体延时与拖尾（SPEC §12.6），名义谱不碰
        // 采集窗起点 t0（SPEC §10.3）：竖直距离是楔块段、工件段长度的下界，part.cl 是工件里最快的声速
        double t_safe = 0;
        if (z_first < HUGE_VAL) {
            double h_min = 0;
            if (S.wedge_on) {
                h_min = HUGE_VAL;
                for (int i = 0; i < N; ++i)
                    for (int m = 0; m < pr.n_seg; ++m) h_min = std::min(h_min, std::max(0.0, -pr.segment(i, m).z));
            }
            t_safe = std::max(0.0, 2 * ((S.wedge_on ? h_min / S.wedge.cl : 0.0) + z_first / S.part.cl) - lead);
        }
        double t0 = job.t0 == 0 ? 0.0 : job.t0 < 0 ? t_safe : std::min(job.t0, t_safe);
        double s0 = std::floor(t0 * fs);                       // 落到采样格上：窗口第 k 个样点的时刻 (s0 + k)/fs
        t0 = s0 / fs;
        R.t0 = t0;
        if (!((t_max - t0) * fs < 2e8)) throw Error("采集窗过长（" + std::to_string((t_max - t0) * 1e3) + " ms）：请减小板厚或成像范围");
        int n_t = 512 * (int)std::ceil((t_max - t0) * fs / 512);
        double hg = std::max(0.5e-3, std::min(job.grid_step, 1.0e-3));   // 晶粒表步长（SPEC §10.8）
        mem_guard(P, N, rows, n_t, n_t * (f_hi / fs), job.has_reverb || (job.has_noise && job.noise_rms > 0), eta, gx0, gx1, gz0, gz1,
                  tab_step(job.grid_step), hg);
        std::vector<double> fb, spv;                           // 带内频点与名义谱
        std::vector<cd> spc;                                   // 或标定复谱
        int k0 = cal ? band([&](double f) { return cal->at(f); }, n_t, fs, fb, spc)
                     : band([&](double f) { return pr.spectrum(f); }, n_t, fs, fb, spv);
        if (fb.empty()) throw Error("采样率与采集窗下探头频带内没有频点");
        R.n_t = n_t;
        // ---------- FMC（同一场景只算一次） ----------
        Key fk;
        add(fk, S, true);
        fk.insert(fk.end(), {(double)wave, fs, (double)n_t, eta, (double)P.backwall, (double)P.all_modes, job.roughness,
                             (double)job.has_reverb, job.has_reverb ? job.reverb_db : 0.0, (double)job.has_noise,
                             job.has_noise ? job.noise_rms : 0.0, y, P.xg.front(), P.xg.back(), P.zg.back(), t0,
                             eta > 0 ? gz0 : 0.0, eta > 0 ? gz1 : 0.0, eta > 0 ? hg : 0.0,   // 晶粒深度范围与表步长只在有散斑时进键
                             (double)amp, cal ? (double)cal->id : 0.0,     // 幅值模式与复谱编号放在定长段（缺陷段变长，放末尾可能撞键）
                             (double)tx.first, (double)tx.count, (double)tx.step});   // 发射计划同样在定长段（单阵元 0, 1, 1）
        for (int idx : P.act_idx) {                           // 参与正演的缺陷（截面内挤出型 + 全部点状）
            const undt_flaw& f = job.flaws[idx];
            fk.insert(fk.end(), {(double)idx, (double)f.type, (double)f.tip_diffraction, (double)f.n_pts, f.x, f.z, f.radius, f.length,
                                 f.angle_deg, f.y0, f.y1, f.z_mouth, f.z_tip, f.width, f.step});
            for (int v = 0; v < 2 * f.n_vertices && f.vertices; ++v) fk.push_back(f.vertices[v]);
        }
        auto t_fmc = std::chrono::steady_clock::now();
        R.fmc_ms = 0;
        if (C.fkey != fk || C.rf.empty()) {
            C.fkey.clear();
            C.have_bb = false;
            Freq F;
            F.set(fb, S);
            size_t nF = fb.size();
            std::vector<cd>& X = C.X;
            X.assign((size_t)N * N * nF, cd(0));
            double k_max = 2 * PI * fb.back() / c_min;
            for (const FlawGeom& g : P.act) {
                check(cancel);
                flaw_fmc(S, split_flaw(g, S, k_max), legs, wave, F, y, job.roughness, X.data(), cancel, C.gpu.get());
            }
            if (C.grains.tabs.size() + C.backwall.size() > 8) {   // 同 Python：_grains 超过 8 项整体清空
                C.grains.tabs.clear();
                C.backwall.clear();
            }
            if (eta > 0) {
                Key gk = {y, gx0, gx1, gz0, gz1, S.T, S.part.c(wave), S.part.f_ref, eta};
                if (C.gkey != gk) {
                    C.sec = section_grains(S, wave, eta, gx0, gx1, y, gz0, gz1);
                    C.gkey = gk;
                }
                check(cancel);
                grains_fmc(S, wave, C.sec, F, fs, n_t, hg, C.grains, X.data(), cancel, C.gpu.get());
            }
            if (!combos.empty()) {
                Key bk;
                add(bk, S, false);
                bk.insert(bk.end(), {(double)wave, job.roughness, (double)n_t, fs, (double)nF});
                bk.insert(bk.end(), fb.begin(), fb.end());
                for (auto c : combos) bk.insert(bk.end(), {(double)c.first, (double)c.second});
                const std::vector<cd>* bw = nullptr;
                for (auto& e : C.backwall)
                    if (e.first == bk) bw = &e.second;
                if (!bw) {
                    std::vector<cd> B((size_t)N * N * nF, cd(0));
                    backwall_fmc(S, F, wave, job.roughness, combos, B.data(), cancel);
                    C.backwall.push_back({bk, std::move(B)});
                    bw = &C.backwall.back().second;
                }
                for (size_t q = 0; q < X.size(); ++q) X[q] += (*bw)[q];
            }
            if (t0 != 0) {                                    // 窗口从 t0 起：频域乘 e^{−iω t0}（同 Python simulate_fmc）
                std::vector<cd> ph(nF);
                for (size_t k = 0; k < nF; ++k) ph[k] = std::polar(1.0, -2 * PI * fb[k] * t0);
                parallel_for((int64_t)N * N, [&](int64_t q0, int64_t q1) {
                    for (int64_t q = q0; q < q1; ++q)
                        for (size_t k = 0; k < nF; ++k) X[(size_t)q * nF + k] *= ph[k];
                }, cancel);
            }
            if (tx.on) {
                // CTFM（SPEC §13）：第 a 次发射 = 组内 count 个阵元单发的行之和。谱 S(f)、e^{−iω t0} 都逐收发对线性，所以在 to_time 之前对频域行
                // 求和与 Python 乘谱之后求和代数等价，to_time 只做 A·N 条迹。原地写：第 a 行只用到 ≥ first + a·step ≥ a 的行（之后的发射不再读第 a 行），
                // 按列分块并行，每块先在临时数组里加完再写回
                size_t row = (size_t)N * nF;
                parallel_for((int64_t)row, [&](int64_t q0, int64_t q1) {
                    std::vector<cd> acc((size_t)(q1 - q0));
                    for (int a = 0; a < rows; ++a) {
                        const cd* src = X.data() + (size_t)(tx.first + a * tx.step) * row;
                        std::copy(src + q0, src + q1, acc.begin());
                        for (int m = 1; m < tx.count; ++m)
                            for (int64_t q = q0; q < q1; ++q) acc[(size_t)(q - q0)] += src[(size_t)m * row + (size_t)q];
                        std::copy(acc.begin(), acc.end(), X.data() + (size_t)a * row + (size_t)q0);
                    }
                }, cancel);
            }
            C.rf.assign((size_t)rows * N * n_t, 0.0);
            bool added_signal = job.has_reverb || (job.has_noise && job.noise_rms > 0);
            C.spec.resize(C.rf.size());
            if (cal) to_time(X.data(), (int64_t)rows * N, spc, k0, n_t, C.rf.data(), added_signal ? nullptr : C.spec.data(), cancel);
            else to_time(X.data(), (int64_t)rows * N, spv, k0, n_t, C.rf.data(), added_signal ? nullptr : C.spec.data(), cancel);
            double pk = 0;
            for (double v : C.rf) pk = std::max(pk, std::fabs(v));
            C.peak = pk;
            uint64_t seed = (uint64_t)((long long)round_half_even(y * 1e4) & 0x7FFFFFFF);
            if (job.has_reverb) {                             // CTFM：发射点是孔径中心，每次发射一份（不是组内 count 份相加）
                Key rk;
                add(rk, S, false);
                rk.insert(rk.end(), {fs, (double)n_t, (double)seed, t0, (double)tx.first, (double)tx.count, (double)tx.step});
                if (C.rkey != rk) {
                    C.reverb = wedge_reverb(S, Sv.probe, fb, fs, n_t, seed, t0);
                    C.rkey = rk;
                }
                double a = pk * std::pow(10.0, job.reverb_db / 20);
                for (size_t q = 0; q < C.rf.size(); ++q) C.rf[q] += C.reverb[q] * a;
            }
            if (job.has_noise && job.noise_rms > 0) {         // 每个样点一份 N(0, 1)·noise_rms：CTFM 每次发射的噪底与 count 无关
                Key nk = {(double)seed, (double)N, (double)n_t, (double)rows};
                if (C.nkey != nk) {
                    std::mt19937_64 rng(seed ^ 0x6e6f697365ull);
                    std::normal_distribution<double> Nn(0.0, 1.0);
                    C.noise.resize(C.rf.size());
                    for (double& v : C.noise) v = Nn(rng);
                    C.nkey = nk;
                }
                for (size_t q = 0; q < C.rf.size(); ++q) C.rf[q] += C.noise[q] * job.noise_rms;
            }
            if (added_signal) hilbert_spec(C.rf.data(), (int64_t)rows * N, n_t, C.spec.data(), cancel);
            C.fc = center_freq(C.spec.data(), (int64_t)rows * N, n_t, fs);
            C.fs = fs;
            C.n_t = n_t;
            C.N = N;
            C.fkey = fk;
            R.fmc_ms = ms_since(t_fmc);
        }
        R.fmc_peak = C.peak;
        R.fmc = C.rf.data();
        double th = 2 * PI * C.fc / fs, H = tab_step(job.grid_step);
        // ---------- 成像 ----------
        size_t NP = (size_t)nx * nz;
        if (P.mode == UNDT_MODE_SSCAN) {
            double zmax = P.zg.back();
            int n_s = std::max(100, (int)std::ceil(zmax / (0.5 * (P.zg[1] - P.zg[0]))));
            std::vector<double> zs = np_linspace(zmax / n_s, zmax, n_s);
            std::vector<cd>& lines = C.lines;
            std::vector<cd>& grid = C.grid;
            Setup base = S;                                   // 聚焦法则与取样点走时只依赖相对探头的几何：按 x_center = 0 缓存
            base.probe.xc = 0;
            Key sk;
            add(sk, base, false);
            sk.insert(sk.end(), {(double)wave, has_depth ? depth : -1.0, zmax, (double)n_s});
            sk.insert(sk.end(), P.angles.begin(), P.angles.end());
            if (C.skey != sk) {
                C.skey.clear();
                sscan_geom(base, P.angles, wave, has_depth, depth, zs, C.sDL, C.stt, cancel);
                C.skey = sk;
            }
            sscan_lines(C.spec.data(), N, n_t, fs, th, s0, (int)P.angles.size(), C.sDL, C.stt, n_s, lines, cancel);
            sscan_grid(lines, P.angles, zs, S, P.xg, P.zg, wave, grid, cancel);
            env.resize(NP);
            disp.resize(NP);
            for (size_t k = 0; k < NP; ++k) {
                env[k] = std::abs(grid[k]);
                disp[k] = P.display == UNDT_DISPLAY_RF ? grid[k].real() : env[k];
            }
            kind = P.display == UNDT_DISPLAY_RF ? UNDT_KIND_RF : UNDT_KIND_ENVELOPE;
            size_t na = P.angles.size();
            R.ang0 = P.angles.front();
            R.ang1 = P.angles.back();
            R.dang = na > 1 ? P.angles[1] - P.angles[0] : 0.0;
        } else {
            if (!C.have_bb) {
                C.bb.resize(C.spec.size());
                baseband(C.spec.data(), (int64_t)rows * N, n_t, th, C.bb.data(), cancel);
                if (C.gpu) ++C.bb_gen;                        // GPU 的 DAS 在核函数里现加 b_ij + b_ji，不要合并迹
                else if (!tx.on) pair_sum(C.bb.data(), N, n_t, C.bbs, cancel);   // CTFM 不是方阵，没有互易合并
                C.have_bb = true;
            }
            std::vector<float>& img = C.img;
            img.resize(NP);
            std::vector<V2>& pts = C.pts;
            std::vector<double>& tau = C.tau[0];
            if (P.mode == UNDT_MODE_TFM) {                    // 展开坐标上的直线走时：z ≤ T 直射，z > T 即经底面的二次波
                pts.resize(NP);
                for (size_t k = 0; k < NP; ++k) pts[k] = {P.xg[k % nx], P.zg[k / nx]};
                // CTFM（SPEC §13）：发射腿查虚拟线阵（孔径中心点源）的表，接收腿查阵元的表，一般 DAS（mode 0）
                if (C.gpu) {
                    GpuTab tb[2]{};
                    tb[0] = gpu_tab(tau_table(C, S, path1(wave), false, pts, H, cancel), S.probe);
                    gpu_keep_tab(*C.gpu, tb[0]);
                    GpuView vw{0, 0, 1};
                    if (tx.on) {
                        tb[1] = gpu_tab(tau_table(C, Sv, path1(wave), false, pts, H, cancel), Sv.probe);
                        gpu_keep_tab(*C.gpu, tb[1]);
                        vw = {1, 0, 0};
                    }
                    gpu_das(*C.gpu, C.bb.data(), C.bb_gen, rows, N, n_t, fs, th, s0, tb, tx.on ? 2 : 1, pts, &vw, 1, img.data(), cancel);
                } else {
                    tau_lookup(C, S, path1(wave), false, pts, H, tau, cancel);
                    if (tx.on) {
                        tau_lookup(C, Sv, path1(wave), false, pts, H, C.tau[1], cancel);
                        das(C.bb.data(), rows, N, n_t, fs, th, s0, C.tau[1].data(), tau.data(), (int64_t)NP, img.data(), 0, cancel);
                    } else
                        das(C.bbs.data(), N, N, n_t, fs, th, s0, tau.data(), tau.data(), (int64_t)NP, img.data(), 1, cancel);
                }
                env.assign(img.begin(), img.end());
            } else {
                pts.clear();
                std::vector<size_t> where;
                for (size_t k = 0; k < NP; ++k)
                    if (P.zg[k / nx] <= S.T) {
                        pts.push_back({P.xg[k % nx], P.zg[k / nx]});
                        where.push_back(k);
                    }
                if (pts.empty()) throw Error("multiview 只在真实深度 z ≤ T 成像，grid.z 与之没有交集");
                const Path paths[] = {path1(L), path1(T), path2(L,L), path2(L,T), path2(T,L), path2(T,T)};
                std::vector<GpuView>& views = P.views;
                int slot[12] = {-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1}, ntabs = 0;   // 声路 id（+ 6 = CTFM 发射点的表）→ 表下标
                GpuTab tabs[12]{};
                auto load_path = [&](int id, bool src) {
                    int k = id + (src ? 6 : 0);
                    if (slot[k] >= 0) return slot[k];
                    int t = slot[k] = ntabs++;
                    const Setup& SS = src ? Sv : S;
                    if (C.gpu) {
                        tabs[t] = gpu_tab(tau_table(C, SS, paths[id], true, pts, H, cancel), SS.probe);
                        gpu_keep_tab(*C.gpu, tabs[t]);
                    } else tau_lookup(C, SS, paths[id], true, pts, H, C.tau[t], cancel);
                    return t;
                };
                // 实际的 DAS 遍（压紧成表下标）：单阵元每个视图一遍（mode 照旧）；CTFM（SPEC §13）发射腿是点源，(a, b) 与 (b, a) 的像不同，
                // 非对角视图两个方向各一遍（mode 0）、逐像素取大，对角视图一遍
                std::vector<GpuView> runs;
                std::vector<size_t> run0(views.size() + 1);
                for (size_t i = 0; i < views.size(); ++i) {
                    const GpuView& vw = views[i];
                    run0[i] = runs.size();
                    if (!tx.on) runs.push_back({load_path(vw.tx, false), load_path(vw.rx, false), vw.mode});
                    else {
                        runs.push_back({load_path(vw.tx, true), load_path(vw.rx, false), 0});
                        if (vw.tx != vw.rx) runs.push_back({load_path(vw.rx, true), load_path(vw.tx, false), 0});
                    }
                }
                run0[views.size()] = runs.size();
                auto& v = C.v;
                auto& best = C.best;
                best.assign(pts.size(), -1.0f);
                if (P.want_views) {                           // 全部合法视图一次算完（SPEC §10.1）：主 image 取 vmain 那几张的逐像素最大
                    C.vimg.assign(views.size() * NP, std::numeric_limits<float>::quiet_NaN());
                    R.n_views = (int32_t)views.size();
                    for (int b : P.vbit) R.view_bits |= 1u << b;
                }
                if (C.gpu) {
                    v.resize(runs.size() * pts.size());
                    gpu_das(*C.gpu, C.bb.data(), C.bb_gen, rows, N, n_t, fs, th, s0, tabs, ntabs, pts, runs.data(), (int)runs.size(),
                            v.data(), cancel);
                } else v.resize(pts.size() * (tx.on ? 2 : 1));
                for (size_t i = 0; i < views.size(); ++i) {
                    float* w = v.data() + (C.gpu ? run0[i] * pts.size() : 0);
                    for (size_t r = run0[i]; r < run0[i + 1]; ++r) {
                        const GpuView& rw = runs[r];
                        if (!C.gpu)
                            das(rw.mode == 1 ? C.bbs.data() : C.bb.data(), rows, N, n_t, fs, th, s0, C.tau[rw.tx].data(),
                                C.tau[rw.rx].data(), (int64_t)pts.size(), w + (r - run0[i]) * pts.size(), rw.mode, cancel);
                    }
                    if (run0[i + 1] - run0[i] == 2)
                        for (size_t k = 0; k < pts.size(); ++k) w[k] = std::max(w[k], w[pts.size() + k]);
                    const float* values = w;
                    if (P.vmain[i])
                        for (size_t k = 0; k < pts.size(); ++k) best[k] = std::max(best[k], values[k]);
                    if (P.want_views) {
                        float* o = C.vimg.data() + i * NP;
                        for (size_t k = 0; k < where.size(); ++k) o[where[k]] = values[k];
                    }
                }
                if (P.want_views) R.view_images = C.vimg.data();
                env.assign(NP, NaN);
                for (size_t k = 0; k < where.size(); ++k) env[where[k]] = best[k];
            }
            disp = env;
        }
        // A 扫与声线深度 ↔ 时刻表（接触式也有，SPEC §10.2）。CTFM 没有 A 扫（发射不能按聚焦法则合成，SPEC §13）：has_ascan 照收，不报错
        if (job.has_ascan && !tx.on) {
            double ang = job.ascan_angle;
            std::vector<double> dl = focal_law(S, ang, wave, has_depth, depth);
            std::vector<cd> a;
            ascan(C.spec.data(), N, n_t, fs, dl, a);
            C.ascan_rf.resize(n_t);
            C.ascan_env.resize(n_t);
            for (int k = 0; k < n_t; ++k) {
                C.ascan_rf[k] = (float)a[k].real();
                C.ascan_env[k] = (float)std::abs(a[k]);
            }
            ray_table(C, S, P.zg, ang, dl, wave, R);
            R.n_ascan = n_t;
            R.ascan_rf = C.ascan_rf.data();
            R.ascan_env = C.ascan_env.data();
            R.ascan_t0 = t0;
            R.ascan_dt = 1.0 / fs;
        }
    }
    // ---------- 输出 ----------
    size_t NP = (size_t)nx * nz;
    C.image.resize(NP);
    double mx = -1;
    for (size_t k = 0; k < NP; ++k) {
        C.image[k] = (float)disp[k];
        if (std::fabs(disp[k]) > mx) mx = std::fabs(disp[k]);
    }
    std::vector<double>& ad = C.ad;
    ad.resize(NP);
    for (size_t k = 0; k < NP; ++k) ad[k] = std::fabs(disp[k]);
    set_peak(R.envelope_peak, env, P);
    set_peak(R.display_peak, ad, P);
    R.max_abs = mx;
    R.image = C.image.data();
    R.kind = kind;
    if (job.has_point) {
        double ix = round_half_even((job.point_x - P.xg[0]) / job.grid_step), iz = round_half_even((job.point_z - P.zg[0]) / job.grid_step);
        R.point_ix = (int32_t)std::max(-2147483647.0, std::min(2147483647.0, ix));
        R.point_iz = (int32_t)std::max(-2147483647.0, std::min(2147483647.0, iz));
        bool inside = ix >= 0 && ix < nx && iz >= 0 && iz < nz;
        R.point_value = inside ? (double)C.image[(size_t)iz * nx + (size_t)ix] : NaN;
    }
    R.total_ms = ms_since(tic);
    return UNDT_OK;
}

void set_error(undt_result* o, const char* msg) {
    o->status = UNDT_ERROR;
    size_t n = std::strlen(msg);
    if (n > sizeof(o->error) - 1) {
        n = sizeof(o->error) - 1;
        while (n > 0 && ((unsigned char)msg[n] & 0xC0) == 0x80) --n;   // 不截断在 UTF-8 多字节字符中间
    }
    std::memcpy(o->error, msg, n);
    o->error[n] = 0;
}

template <class F>
int32_t guarded(F&& fn) {
    try {
        return fn();
    } catch (...) {
        return UNDT_ERROR;
    }
}

bool get_mat(const undt_material* m, Material& M, bool solid) {
    if (!m) return false;
    M = to_mat(*m, "material", solid);
    return true;
}

// undt_compute、undt_compute_v4、undt_compute_v5 共用：空指针、调用时已取消、GPU 出错整帧改用 CPU、异常一律转成 UNDT_ERROR
int32_t compute(undt_ctx* ctx, const undt_job* job, int32_t amp, const undt_spectrum_handle* cal, const undt_tx_plan_v5* tx,
                undt_result* out) {
    if (!out) return UNDT_ERROR;
    init_result(out);
    if (!ctx || !job) {
        set_error(out, "ctx / job 为空指针");
        return out->status;
    }
    if (cancelled(job->cancel)) {                             // 调用时已请求中止：不做任何计算
        out->status = UNDT_CANCELLED;
        return out->status;
    }
    try {
        try {
            out->status = run(*ctx, *job, amp, cal, tx, *out);
        } catch (const GpuError& e) {
            if (!ctx->gpu) throw;
            // 显卡出错（显存不够、驱动重置等）：这个 ctx 永久改用 CPU，清掉 FMC 缓存整帧重算；结果照常返回
            ctx->gpu.reset();
            ctx->tabs.clear();              // 转换路径的显卡走时表也按 CPU 算法重建
            ctx->backend = "CPU (" + std::to_string(n_threads()) + " threads) · GPU 出错已改用 CPU：" + e.what();
            ctx->fkey.clear();
            ctx->have_bb = false;
            init_result(out);
            out->status = run(*ctx, *job, amp, cal, tx, *out);
        }
    } catch (const Cancelled&) {
        // 缺陷正演开始前已清键，完整 FMC 才提交键。取消成像仍可复用已经完成的 FMC。
        int32_t keep = out->n_el;
        init_result(out);
        out->n_el = keep;
        out->status = UNDT_CANCELLED;
    } catch (const std::bad_alloc&) {
        init_result(out);
        set_error(out, "内存不足（网格、阵元数或采集窗过大）");
        ctx->fkey.clear();
    } catch (const std::exception& e) {
        init_result(out);
        set_error(out, e.what());
        ctx->fkey.clear();
    } catch (...) {
        init_result(out);
        set_error(out, "未知错误");
        ctx->fkey.clear();
    }
    return out->status;
}

}  // namespace

extern "C" {

UNDT_API int32_t UNDT_CALL undt_abi_version(void) { return UNDT_ABI_VERSION; }

UNDT_API undt_ctx* UNDT_CALL undt_create(void) {
    try {
        std::unique_ptr<undt_ctx> c(new undt_ctx());
        c->gpu = gpu_open(c->backend);
        return c.release();
    } catch (...) {
        return nullptr;
    }
}

UNDT_API const char* UNDT_CALL undt_backend_info(const undt_ctx* ctx) { return ctx ? ctx->backend.c_str() : ""; }

UNDT_API void UNDT_CALL undt_destroy(undt_ctx* ctx) { delete ctx; }

UNDT_API int32_t UNDT_CALL undt_compute(undt_ctx* ctx, const undt_job* job, undt_result* out) {
    return compute(ctx, job, UNDT_AMP_LEGACY_VIRTUAL_REF, nullptr, nullptr, out);
}

UNDT_API int32_t UNDT_CALL undt_compute_v4(undt_ctx* ctx, const undt_job* job, int32_t amplitude_mode,
                                           const undt_spectrum_handle* spectrum, undt_result* out) {
    return compute(ctx, job, amplitude_mode, spectrum, nullptr, out);
}

UNDT_API int32_t UNDT_CALL undt_compute_v5(undt_ctx* ctx, const undt_job* job, int32_t amplitude_mode,
                                           const undt_spectrum_handle* spectrum, const undt_tx_plan_v5* tx, undt_result* out) {
    return compute(ctx, job, amplitude_mode, spectrum, tx, out);
}

UNDT_API int32_t UNDT_CALL undt_spectrum_create_v4(const undt_spectrum_desc_v4* desc, undt_spectrum_handle** out) {
    if (out) *out = nullptr;
    return guarded([&] {
        const undt_spectrum_desc_v4* d = desc;
        // count 先于数组查：越界的 count 不能拿去读调用方的数组
        if (!d || !out || d->struct_size != (int32_t)sizeof(undt_spectrum_desc_v4) || d->kind != UNDT_SPECTRUM_FULL_TWO_WAY_CHAIN ||
            d->flags != 0 || d->count < 2 || d->count > 1000000 || !d->f_hz || !d->re || !d->im || !std::isfinite(d->interp_delay_s))
            return UNDT_ERROR;
        for (int32_t k = 0; k < d->count; ++k)
            if (!std::isfinite(d->f_hz[k]) || !std::isfinite(d->re[k]) || !std::isfinite(d->im[k]) ||
                !(k ? d->f_hz[k] > d->f_hz[k - 1] : d->f_hz[0] >= 0))
                return UNDT_ERROR;
        std::unique_ptr<undt_spectrum_handle> h(new undt_spectrum_handle());
        h->tau = d->interp_delay_s;
        h->f.assign(d->f_hz, d->f_hz + d->count);
        h->d.resize(h->f.size());
        for (size_t k = 0; k < h->f.size(); ++k) h->d[k] = cd(d->re[k], d->im[k]) * std::polar(1.0, -2 * PI * h->f[k] * h->tau);
        // 同 Python cal_late：d 分段线性插值后 |h(t)|² 的质心 t̄ 与均方根宽度 σ，按格点闭式求和（带边跳变不计）
        double e = 0, m1 = 0, m2 = 0;
        for (size_t k = 0; k + 1 < h->f.size(); ++k) {
            cd a = h->d[k], b = h->d[k + 1], ab = std::conj(a) * b;
            double w = h->f[k + 1] - h->f[k];
            e += w * (std::norm(a) + ab.real() + std::norm(b));
            m1 += ab.imag();
            m2 += std::norm(b - a) / w;
        }
        e /= 3;
        if (e > 0) {
            m1 /= 2 * PI * e;
            m2 /= (2 * PI) * (2 * PI) * e;
            h->late = std::max(0.0, h->tau + m1 + 3 * std::sqrt(std::max(0.0, m2 - m1 * m1)));
        } else {
            h->late = std::max(0.0, h->tau);
        }
        h->id = ++spec_ids;
        *out = h.release();
        return UNDT_OK;
    });
}

UNDT_API void UNDT_CALL undt_spectrum_release_v4(undt_spectrum_handle* h) { delete h; }

UNDT_API int32_t UNDT_CALL undt_material_preset(const char* name, undt_material* out, double* typical_eta) {
    if (!name || !out) return -1;
    struct P { const char* n; double rho, cl, ct, al, at, an, eta; };
    static const P tab[] = {
        {"rexolite", 1050.0, 2330.0, 0.0, 0.1, 0.0, 1.0, 0.0},
        {"pmma", 1180.0, 2730.0, 0.0, 0.2, 0.0, 1.0, 0.0},
        {"water", 1000.0, 1480.0, 0.0, 0.0, 0.0, 1.0, 0.0},
        {"fine_steel", 7850.0, 5920.0, 3250.0, 0.003, 0.006, 2.0, 0.0046},
        {"carbon_steel", 7850.0, 5900.0, 3230.0, 0.01, 0.03, 2.0, 0.046},
        {"coarse_steel", 7850.0, 5850.0, 3200.0, 0.04, 0.08, 2.0, 0.46},
        {"aluminium", 2700.0, 6320.0, 3130.0, 0.002, 0.004, 2.0, 0.0046},
    };
    for (const P& p : tab)
        if (std::strcmp(p.n, name) == 0) {
            *out = undt_material{p.rho, p.cl, p.ct, p.al, p.at, 2.25e6, p.an, 1, 0};
            if (typical_eta) *typical_eta = p.eta;
            return 0;
        }
    return -1;
}

UNDT_API double UNDT_CALL undt_speckle_eta(const char* level) {
    if (!level) return -1;
    if (!std::strcmp(level, "none")) return 0.0;
    if (!std::strcmp(level, "low")) return 0.0046;
    if (!std::strcmp(level, "medium")) return 0.046;
    if (!std::strcmp(level, "high")) return 0.46;
    return -1;
}

UNDT_API int32_t UNDT_CALL undt_wavenumber(const undt_material* m, int32_t mode, int32_t n, const double* f, double* out) {
    return guarded([&] {
        Material M;
        if (!get_mat(m, M, false) || n < 0 || (n && (!f || !out)) || (mode != L && mode != T) || (mode == T && !(M.ct > 0)))
            return UNDT_ERROR;
        for (int i = 0; i < n; ++i) {
            cd k = M.k(f[i], mode);
            out[2 * i] = k.real();
            out[2 * i + 1] = k.imag();
        }
        return UNDT_OK;
    });
}

UNDT_API int32_t UNDT_CALL undt_t_fluid_solid(int32_t n, const double* sin1, const undt_material* m1, const undt_material* m2,
                                              double* out) {
    return guarded([&] {
        Material A, B;
        if (!get_mat(m1, A, false) || !get_mat(m2, B, false) || n < 0 || (n && (!sin1 || !out))) return UNDT_ERROR;
        for (int i = 0; i < n; ++i) {
            cd tp, ts, r;
            t_fluid_solid(sin1[i], A, B, tp, ts, r);
            double* o = out + 6 * i;
            o[0] = tp.real(); o[1] = tp.imag(); o[2] = ts.real(); o[3] = ts.imag(); o[4] = r.real(); o[5] = r.imag();
        }
        return UNDT_OK;
    });
}

UNDT_API int32_t UNDT_CALL undt_r_free_matrix(int32_t n, const double* sin_inc, const undt_material* m, int32_t mode, double* out) {
    return guarded([&] {
        Material M;
        if (!get_mat(m, M, true) || n < 0 || (n && (!sin_inc || !out)) || (mode != L && mode != T)) return UNDT_ERROR;
        for (int i = 0; i < n; ++i) {
            cd R[4];
            r_free_matrix(sin_inc[i], M, mode, R);
            for (int k = 0; k < 4; ++k) {
                out[8 * i + 2 * k] = R[k].real();
                out[8 * i + 2 * k + 1] = R[k].imag();
            }
        }
        return UNDT_OK;
    });
}

UNDT_API int32_t UNDT_CALL undt_fermat_bounce(int32_t n, const double* src, const double* pts, double c1, double ca, double cb,
                                              double T, double* out) {
    return guarded([&] {
        if (n < 0 || (n && (!src || !pts || !out)) || !(c1 > 0 && ca > 0 && cb > 0 && T > 0)) return UNDT_ERROR;
        for (int i = 0; i < n; ++i) {
            RayB r = fermat_bounce(src[2 * i], src[2 * i + 1], pts[2 * i], pts[2 * i + 1], c1, ca, cb, T);
            double v[9] = {r.t, r.r1, r.ra, r.rb, r.s1, r.sa, r.sb, r.xi, r.xb};
            std::memcpy(out + 9 * i, v, sizeof v);
        }
        return UNDT_OK;
    });
}

UNDT_API int32_t UNDT_CALL undt_bessel_jy(int32_t nmax, double x, double* j, double* y) {
    return guarded([&] {
        if (nmax < 0 || nmax > 100000 || !(x > 0) || !std::isfinite(x) || !j || !y) return UNDT_ERROR;
        std::vector<double> J(nmax + 2), Y(nmax + 2);
        bessel_jy(std::max(nmax, 1), x, J.data(), Y.data());
        std::copy(J.begin(), J.begin() + nmax + 1, j);
        std::copy(Y.begin(), Y.begin() + nmax + 1, y);
        return UNDT_OK;
    });
}

UNDT_API int32_t UNDT_CALL undt_fresnel(int32_t n, const double* x, double* out) {
    return guarded([&] {
        if (n < 0 || (n && (!x || !out))) return UNDT_ERROR;
        for (int i = 0; i < n; ++i) fresnel(x[i], out[2 * i], out[2 * i + 1]);
        return UNDT_OK;
    });
}

UNDT_API int32_t UNDT_CALL undt_scatter(const undt_flaw* flaw, const undt_material* part, int32_t mode_in, int32_t mode_out,
                                        double crack_step, int32_t nf, const double* f, int32_t na, const double* e_i, int32_t nb,
                                        const double* e_s, double* out) {
    return guarded([&] {
        Material M;
        if (!flaw || !get_mat(part, M, true) || (mode_in != L && mode_in != T) || (mode_out != L && mode_out != T) || nf < 0 ||
            na < 0 || nb < 0 || (nf && !f) || (na && !e_i) || (nb && !e_s) || !out)
            return UNDT_ERROR;
        if (flaw->type == UNDT_FLAW_CRACK && flaw->n_pts == 0 && !(crack_step > 0)) return UNDT_ERROR;
        for (int k = 0; k < nf; ++k)
            if (!(f[k] > 0)) return UNDT_ERROR;
        Block b = whole_block(build_flaw(*flaw, crack_step, 0));
        Setup S;
        S.wedge_on = false;
        S.part = M;
        Freq F;
        F.set(std::vector<double>(f, f + nf), S);
        std::vector<V2> ei(na), es(nb);
        for (int a = 0; a < na; ++a) ei[a] = {e_i[2 * a], e_i[2 * a + 1]};
        for (int q = 0; q < nb; ++q) es[q] = {e_s[2 * q], e_s[2 * q + 1]};
        std::vector<cd> A((size_t)na * nb * nf);
        amplitude(b, M, mode_in, mode_out, ei.data(), na, es.data(), nb, F, A.data());
        for (int k = 0; k < nf; ++k)
            for (int a = 0; a < na; ++a)
                for (int q = 0; q < nb; ++q) {
                    cd v = A[((size_t)a * nb + q) * nf + k];
                    size_t o = (((size_t)k * na + a) * nb + q) * 2;
                    out[o] = v.real();
                    out[o + 1] = v.imag();
                }
        return UNDT_OK;
    });
}

}  // extern "C"
