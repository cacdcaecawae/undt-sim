// undt_core.h — undt 原生内核的内部声明（不导出）。数学定义以 Python 黄金基准 undt 与 SPEC.md 为准。
// 约定同 Python：SI 单位、e^{-iωt} 时谐因子（传播相位 e^{+ikr}）、x 向右 z 向下、上表面 z = 0、底面 z = T。
#pragma once
#include <atomic>
#include <cmath>
#include <complex>
#include <cstdint>
#include <functional>
#include <memory>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

namespace undt {

using cd = std::complex<double>;
using cf = std::complex<float>;
constexpr double PI = 3.141592653589793238462643383279502884;
constexpr double SQRT1_2 = 0.707106781186547524400844362104849039;
enum { L = 0, T = 1 };

// 作业 / 参数错误：what() 是 UTF-8 中文原因，API 边界转成 UNDT_ERROR
struct Error : std::runtime_error { using std::runtime_error::runtime_error; };
struct Cancelled {};

// ---------------- 线程池（pool.cpp） ----------------
typedef const volatile int32_t* CancelFlag;
inline bool cancelled(CancelFlag c) { return c && *c; }
inline void check(CancelFlag c) { if (cancelled(c)) throw Cancelled{}; }
int n_threads();
// [0, n) 切成若干块并行执行 fn(begin, end)，调用线程也参与。块内抛的异常在调用线程重抛；cancel 置位后跳过剩余块并抛 Cancelled。
void parallel_for(int64_t n, const std::function<void(int64_t, int64_t)>& fn, CancelFlag cancel = nullptr, int64_t min_chunk = 1);

// ---------------- 数学（mathx.cpp） ----------------
void fresnel(double x, double& S, double& C);             // scipy.special.fresnel 约定（cephes fresnl）
void bessel_jy(int nmax, double x, double* J, double* Y);  // J_n, Y_n，n = 0..nmax，x > 0
double exprel(double x);                                   // (e^x − 1)/x（scipy 约定）
inline double np_sinc(double x) { double y = PI * (x == 0 ? 1.0e-20 : x); return std::sin(y) / y; }
struct GTab {
    static constexpr int NPU = 512;
    static constexpr double XMAX = 32.0;
    std::vector<cd> g, d;
    GTab();
};
const GTab& gtab();
cd elev_G(double x);                                       // 2.5D 因子 elevation_factor 的普适函数，x = H·sqrt(k/(πD))
inline cd elevation_factor(double H, double D, double k) { return elev_G(H * std::sqrt(k / (PI * D))); }
cd elevation_point(double H, double dy, double R, double k);   // 点目标单程因子 E(Δy; R, k)（SPEC §3）
void fft(cd* x, int n, bool inverse);                      // 原位复 FFT，未归一化；inverse 为 e^{+i} 号
int next_fast_len(int n);                                  // ≥ n 的最小 2^a 3^b 5^c
std::vector<double> np_arange(double start, double stop, double step);   // 与 numpy.arange 同长度、同取值
std::vector<double> np_linspace(double a, double b, int n);
double round_half_even(double x);

// ---------------- 材料、探头、声线（physics.cpp） ----------------
struct V2 { double x, z; };

struct Material {
    double rho = 0, cl = 0, ct = 0, att_l = 0, att_t = 0, f_ref = 2.25e6, att_n = 1.0;
    bool disp = true;
    double c(int m) const { return m == L ? cl : ct; }
    double alpha(double f, int m) const;
    cd k(double f, int m) const;                           // 复波数 ω/c(ω) + iα（含 KK 色散）
};

struct Probe {
    int n_el = 16, n_seg = 1;
    bool mp = true;
    double pitch = 0, width = 0, f0 = 0, bw = 0, wedge_deg = 0, height = 0, xc = 0, elev = 0;
    V2 normal() const;
    V2 axis() const;
    V2 element(int i) const;
    V2 segment(int i, int m) const;
    double spectrum(double f) const;
    double sigma_f() const { return bw * f0 / (2 * std::sqrt(2 * std::log(2.0))); }
};

// 声路："L"/"T" 直射（n = 1），"LL"/"TT"/"LT"/"TL" 经底面反射一次（n = 2，前、后字母为反射前、后波型）
struct Path {
    int n, a, b;
    int last() const { return n == 1 ? a : b; }
    bool conv() const { return n == 2 && a != b; }
};
inline Path path1(int a) { return {1, a, a}; }
inline Path path2(int a, int b) { return {2, a, b}; }

struct Setup {                 // 一个场景：探头、楔块（可无）、工件、板厚
    Probe probe;
    bool wedge_on = true;
    Material wedge, part;
    double T = 0;
    double c1(int a) const { return wedge_on ? wedge.cl : part.c(a); }
};

struct Ray1 { double t, r1, r2, sin1, cos1, sin2, cos2; };
Ray1 fermat(double xs, double zs, double xt, double zt, double c1, double c2);
struct RayB { double t, r1, ra, rb, s1, k1, sa, ka, sb, kb, xi, xb; };
RayB fermat_bounce(double xs, double zs, double xt, double zt, double c1, double ca, double cb, double T);
void t_fluid_solid(double sin1, const Material& m1, const Material& m2, cd& tp, cd& ts, cd& r);
void r_free_matrix(double sin_inc, const Material& m, int mode, cd R[4]);
double contact_directivity(double s, const Material& m);

// 一个子线源到一个点沿声路的射线量（与频率无关）。场 v(f) = sqrt(k1/2πi)·b·sinc(k1 b sinψ/2π)·amp·e^{i(k_w r1 + k_a ra + k_b rb)}
struct LS {
    cd amp;
    double c1, sin_off, r1, ra, rb;
    int ma, mb;
    V2 d;                      // 到达方向
};
LS line_source(const Setup& S, V2 src, V2 pt, Path p);

struct Freq {                  // 一组频点与各材料复波数
    std::vector<double> f;
    std::vector<cd> kw, kL, kT;
    bool uni = false;          // 等间隔（可用相位递推）
    double f0 = 0, df = 0;
    void set(const std::vector<double>& fv, const Setup& S);
    cd kp(int m, size_t i) const { return m == L ? kL[i] : kT[i]; }
    size_t size() const { return f.size(); }
};
inline cd ls_field(const LS& s, double bs, double f, cd kw, cd ka, cd kb) {
    double k1 = 2 * PI * f / s.c1;
    double q = std::sqrt(k1 / (2 * PI));
    cd ph = kw * s.r1 + ka * s.ra + kb * s.rb;
    double sn = np_sinc(k1 * bs * s.sin_off / (2 * PI));
    return cd(q * SQRT1_2, -q * SQRT1_2) * bs * sn * s.amp * std::exp(cd(-ph.imag(), ph.real()));
}
inline cd ls_field(const LS& s, double bs, const Freq& F, size_t i) {
    return ls_field(s, bs, F.f[i], F.kw.empty() ? cd(0) : F.kw[i], F.kp(s.ma, i), F.kp(s.mb, i));
}

double travel_time(const Setup& S, V2 el, V2 pt, Path p);   // 阵元中心 → pt（经底面声路为真实坐标，直射为展开坐标）
double oop_distance(const Setup& S, V2 el, V2 pt, Path p);  // 出平面等效距离 Σ r c / c_末段
double exit_point(const Setup& S, double angle_deg, int mode);
std::vector<double> focal_law(const Setup& S, double angle_deg, int mode, bool has_depth, double depth);

// ---------------- 散射（scatter.cpp） ----------------
struct Facet { V2 y, n; double w; int run; };              // 面元：相对中心的位置、外法向、弧长权重、所属等距段号
struct Run { V2 y0, dy, n; double w; int m; };             // m 个等距同法向同权重的面元：y0 + k·dy
struct Surface {
    std::vector<Run> runs;
    std::vector<std::pair<V2, V2>> tips;                   // (尖端位置, 指向裂纹面的单位矢量)
    bool tip = false;                                      // PTD 尖端衍射
    double ptd_len = 0;                                    // PTD 正则化长度 w.sum()/2（分块后仍用整条裂纹的）
};
Surface make_surface(const std::vector<Facet>& fac);

struct FlawGeom {              // 一个缺陷的 2D 几何（job.flaws 的一项）
    int type = 0;
    V2 c{0, 0};
    double radius = 0, yc = 0;
    bool point = false, tip = false;
    std::vector<Facet> fac;
    std::vector<std::pair<V2, V2>> tips;
    int K1 = 0;                // 裂纹类的单面面元数（分块用）
    double L = 0;              // 裂纹类总长
};
struct Block {                 // 一个散射中心（整个缺陷或长裂纹的一块）
    int type = 0;
    V2 c{0, 0};
    double radius = 0, yc = 0;
    bool point = false;
    Surface surf;
    double ext = 0;            // 面元到中心的最大距离（采集窗用）
};
Block whole_block(const FlawGeom& g);

// 弹性 Kirchhoff 原式 _ka_raw 的逐元素核：ka_pre 预算与频率无关的部分，ka_one(a, b) 给出一个 (e_i, e_s) 对全部频点的值
struct KaPre {
    int A = 0, B = 0, R = 0;
    const Surface* s = nullptr;
    std::vector<cd> M;             // [(a·B + b)·R + r] = w·U_a·τ_b（背光为 0）
    std::vector<double> psi, chi;  // 同下标：段中心、段间距的相位系数（每 Hz）
    std::vector<cd> pre;           // sqrt(k_b/8π) e^{−iπ/4}，逐频点
};
KaPre ka_pre(const Surface& s, const V2* ei, int A, const V2* es, int B, const Freq& F, const Material& part, int min, int mout);
void ka_one(const KaPre& P, int a, int b, const Freq& F, cd* out);
struct PtdPre { std::vector<cd> pre; std::vector<double> d2; double c_in = 0; };
PtdPre ptd_pre(const Surface& s, const Freq& F, double c_in);
void ptd_one(const Surface& s, const PtdPre& P, V2 ei, V2 es, const Freq& F, cd* out);   // out[f] += PTD
// 弹性 Kirchhoff 原式 _ka_raw：out[(a·B + b)·F + f]
void ka_raw(const Surface& s, const V2* ei, int A, const V2* es, int B, const Freq& F, const Material& part, int min, int mout,
            cd* out, CancelFlag c = nullptr);
// PTD 边缘波修正（累加到 out），k = 2πf/c(mode_in)
// sym：A = B 且 e_s = −e_i（正演的同型组），只算上三角再镜像（PTD 对 (a, b) 对称）
void ptd_add(const Surface& s, const V2* ei, int A, const V2* es, int B, const Freq& F, double c_in, cd* out, CancelFlag c = nullptr,
             bool sym = false);
// 横通孔级数系数（已乘 ε_n），逐频点截断
struct SdhSeries { int Nmax = 0; std::vector<int> Nf; std::vector<cd> same, conv; };
SdhSeries sdh_series(double a, const Freq& F, const Material& part, int mode_in);
std::vector<cd> sdh_factors(const Freq& F, const Material& part, int min, int mout, const cd* mul);
void sdh_one(V2 e, V2 o, bool same, const cd* co, int Nm, const int* orders, const std::vector<cd>& fac, double* trig, cd* op);
// mul：逐频点乘子（PORE 的 L_y），可空；sym 同 ptd_add（同型时 θ_ba = −θ_ab，cos 偶）
void sdh_amp(const SdhSeries& s, const Freq& F, const Material& part, int min, int mout, const V2* ei, int A, const V2* es, int B,
             cd* out, CancelFlag c = nullptr, const cd* mul = nullptr, bool sym = false);
// 单个缺陷的远场幅值（不含出平面因子），out[(a·B + b)·F + f]
void amplitude(const Block& b, const Material& part, int min, int mout, const V2* ei, int A, const V2* es, int B, const Freq& F,
               cd* out, CancelFlag c = nullptr);
void segments(const std::vector<V2>& verts, double step, bool closed, std::vector<Facet>& out, int& run);

// ---------------- 正演（forward.cpp）。FMC 频域数组布局 X[(i·N + j)·F + f] ----------------
struct Fields {
    std::vector<cd> V;
    std::vector<V2> D;
    std::vector<double> R;
};

struct Grp {
    int a = 0, b = 0, nA = 0, nB = 0;
    std::vector<int> Pa, Pb;
    std::vector<V2> ei, es;
};

struct Gpu;
std::vector<Path> flaw_legs(int wave, bool all_modes, bool contact);
std::vector<Block> split_flaw(const FlawGeom& g, const Setup& S, double k_max);
// 一个缺陷（split_flaw 分出的全部块）的 FMC 贡献，累加到 X
void flaw_fmc(const Setup& S, const std::vector<Block>& blocks, const std::vector<Path>& legs, int wave, const Freq& F, double y,
              double rough, cd* X, CancelFlag c, Gpu* gpu);
void backwall_fmc(const Setup& S, const Freq& F, int wave, double rough, const std::vector<std::pair<int, int>>& combos, cd* X,
                  CancelFlag c);
// ---------------- CUDA 后端（gpu.cpp）：nvcuda.dll 动态加载 + 内嵌 PTX。任何 CUDA 错误抛 GpuError，引擎把该 ctx 切回 CPU 整帧重算 ----------------
struct GpuError : std::runtime_error { using std::runtime_error::runtime_error; };
// 每个缺陷只往返一次频域 X，组间在显存按序累加。CPU 的场与每频点散射系数在此上传。
void gpu_begin_flaw(Gpu& g, const cd* X, size_t n);
void gpu_end_flaw(Gpu& g, cd* X, size_t n);
void gpu_fields(Gpu& g, const Fields& fl, const Freq& f, const std::vector<double>& sk);
void gpu_kirch_fmc(Gpu& g, const Grp& group, int N, double weight, bool line, const std::vector<cd>& Ea, const std::vector<cd>& Eb,
                   const KaPre& ka, const PtdPre& ptd, CancelFlag c);
void gpu_series_fmc(Gpu& g, const Grp& group, int N, double weight, bool line, const std::vector<cd>& Ea, const std::vector<cd>& Eb,
                    const SdhSeries& series, const std::vector<cd>& fac, CancelFlag c);
struct GpuDel { void operator()(Gpu* g) const noexcept; };
using GpuPtr = std::unique_ptr<Gpu, GpuDel>;
// 按环境变量 UNDT_BACKEND（auto | gpu | cpu，默认 auto）选后端：返回空 = CPU。info：undt_backend_info 的说明
GpuPtr gpu_open(std::string& info);
// 楔块走时表：同型二分、转换用有界 Newton 解水平慢度，结果按 id 保留显存副本。
void gpu_tau_table(Gpu& g, uint64_t id, const std::vector<V2>& el, const std::vector<double>& gx, const std::vector<double>& gz, double c1,
                   double ca, double cb, Path path, double T, double* tt, CancelFlag c);
// n：表里几个发射点（阵元数，CTFM 发射腿的表是虚拟线阵的点源数）；xc：这张表所属阵列的 x_center（表是相对它的）
struct GpuTab { uint64_t id; const double* tt; size_t Pg; int ngx, ngz; double gx0, gz0, H; int n; double xc; };
void gpu_keep_tab(Gpu& g, const GpuTab& t);                 // 表不在显存里就传上去（拿到表后立刻调：主机上的表可能被后建的挤掉）
struct GpuView { int tx, rx, mode; };                      // 发射表、接收表的下标（最多 12 张），das 的 mode
// 基带迹 bb（A·N·n，A 行发射 × N 个接收；非 CTFM 时 A = N）每代（gen）上传一次；表插值到像素 pts、逐视图 DAS → out[v·P + p] = |Σ|
// （同 imaging.cpp das，s0 同）。mode 1、2 要 A = N
void gpu_das(Gpu& g, const cf* bb, uint64_t gen, int A, int N, int n, double fs, double th, double s0, const GpuTab* tabs, int ntab,
             const std::vector<V2>& pts, const GpuView* views, int nv, float* out, CancelFlag c);
// 晶粒基带 splat + 取带内频点，累加到 X；返回 false（M 太大）时调用方走 CPU
bool gpu_splat(Gpu& g, int N, size_t G, int K, int M, const std::vector<std::vector<double>>& ta, const std::vector<std::vector<cf>>& Bp,
               const std::vector<std::vector<float>>& W, const std::vector<int>& bins, const std::vector<double>& wk, cd* X, CancelFlag c);

struct Grains { std::vector<V2> pos; std::vector<double> amp; };
// 真实深度 [z_lo, z_hi] 内的晶粒（SPEC §10.5 三维瓦片）
Grains section_grains(const Setup& S, int wave, double eta, double gx0, double gx1, double y, double z_lo, double z_hi);
struct GrainTab;                                           // 相对探头网格上的晶粒入射场表
struct GrainCache {
    std::vector<std::pair<std::vector<double>, std::shared_ptr<GrainTab>>> tabs;
    std::vector<std::vector<double>> ta;                   // 每帧的晶粒插值结果（常驻，免得大块内存每帧重新缺页）
    std::vector<std::vector<cf>> Bp;
    std::vector<std::vector<float>> W;
};
// h：晶粒表步长 h_g = max(0.5 mm, min(grid_step, 1 mm))（SPEC §10.8），进表的缓存键
void grains_fmc(const Setup& S, int wave, const Grains& G, const Freq& F, double fs, int n_t, double h, GrainCache& cache, cd* X,
                CancelFlag c, Gpu* gpu = nullptr);
double grain_cache_bytes(const GrainCache& cache);         // 缓存里各晶粒表的字节数（内存守卫用）
// 楔块混响杂波（起始 rms = 1）：rf[(i·N + j)·n_t + t]，第 t 个样点的绝对时刻 t0 + t/fs。tx：发射点的阵列（i 走它的 n_el 个点；
// 单阵元 FMC 就是 S.probe，CTFM 是孔径中心的虚拟线阵 tx_probe，SPEC §13）
std::vector<double> wedge_reverb(const Setup& S, const Probe& tx, const std::vector<double>& fband, double fs, int n_t, uint64_t seed,
                                 double t0);
// 频域 X（带内）→ 实信号：rf[c·n_t + t] = irfft(conj(X·S(f)))，c < C 条迹（FMC C = N·N，CTFM C = n_shots·N），k0 为带内首个 rfft 频点下标。
// S = double：名义高斯谱（与 ABI 3 逐位相同）；S = cd：标定复谱 S_cal（SPEC §12）。forward.cpp 显式实例化这两种
template <class S>
void to_time(const cd* X, int64_t C, const std::vector<S>& spec, int k0, int n_t, double* rf, cd* analytic_spec, CancelFlag c);

// ---------------- 成像（imaging.cpp），对应 undt.imaging ----------------
void hilbert_spec(const double* rf, int64_t C, int n, cd* spec, CancelFlag c);   // _hilbert_spec：FFT(rf)·h
double center_freq(const cd* spec, int64_t C, int n, double fs);                 // _fc：功率加权中心频率
void baseband(const cd* spec, int64_t C, int n, double th, cf* b, CancelFlag c);  // b_k = ifft(spec)_k·e^{−iθk}
// _das（相位校正线性插值，SPEC §1.3）→ |Σ|：b 为 A 行发射 × N 个接收的迹 b[(i·N + j)·n]，ttx 为 (A, P)、trx 为 (N, P) 行优先走时表。mode：
//   0 一般（CTFM 的 A < N 只用这个）；1 ttx == trx，b 为 pair_sum 的合并迹（x_ij = x_ji，Σ_ij = Σ_{i≤j} (a_ij + a_ji)，与逐对求和代数相等）；
//   2 交叉视图对：out = max(|Σ a_ij(ttx_i + trx_j)|, |Σ a_ij(trx_i + ttx_j)|)，即视图 (a, b) 与 (b, a) 的较大者。1、2 要 A = N
// s0 = t0·fs：采集窗起点的样点数，取样位置 (τ_tx + τ_rx)·fs − s0（e^{−iθ s0} 是公共相位，|Σ| 里省掉）
void das(const cf* b, int A, int N, int n, double fs, double th, double s0, const double* ttx, const double* trx, int64_t P, float* out,
         int mode, CancelFlag c);
void pair_sum(const cf* b, int N, int n, std::vector<cf>& out, CancelFlag c);   // 上三角 i ≤ j：b_ij + b_ji（i = j 为 b_ii）
// sscan 的几何（与 FMC 无关，相对探头平移不变）：聚焦法则 DL[a·N + i] 与各取样点的发射到达时刻 tt[a·n_s + s] = min_i(δ_i + τ_i)
void sscan_geom(const Setup& S, const std::vector<double>& angles, int wave, bool has_depth, double depth, const std::vector<double>& zs,
                std::vector<double>& DL, std::vector<double>& tt, CancelFlag c);
// sscan：各角度收发同一聚焦法则，沿主声线取样 → img[a·n_s + s]（复解析信号），取样位置 2·tt·fs − s0
void sscan_lines(const cd* spec, int N, int n, double fs, double th, double s0, int nA, const std::vector<double>& DL,
                 const std::vector<double>& tt, int ns, std::vector<cd>& img, CancelFlag c);
// sscan_grid（SPEC §1.4）：扇扫重采样到直角网格，扇区外 NaN；out[iz·nx + ix]
void sscan_grid(const std::vector<cd>& img, const std::vector<double>& angles, const std::vector<double>& zs, const Setup& S,
                const std::vector<double>& xg, const std::vector<double>& zg, int wave, std::vector<cd>& out, CancelFlag c);
void ascan(const cd* spec, int N, int n, double fs, const std::vector<double>& dl, std::vector<cd>& out);
// beam_field（f0 连续波，z > T 经底面同型反射）→ |v|
void beam_cw(const Setup& S, const std::vector<double>& xg, const std::vector<double>& zg, int wave, const std::vector<double>& dl,
             std::vector<double>& img, CancelFlag c);
struct Pulse;                                              // beam_pulse 的预计算
std::shared_ptr<Pulse> beam_pulse(const Setup& S, const std::vector<double>& xg, const std::vector<double>& zg, int wave,
                                  const std::vector<double>& dl, CancelFlag c);
void pulse_snapshot(const Pulse& P, double t, std::vector<cd>& out, CancelFlag c);

}  // namespace undt
