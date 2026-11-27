// 数学基础：Fresnel 积分（cephes，与 scipy 同式）、整数阶 Bessel（Miller + Neumann）、2.5D 因子、FFT（混合基 + Bluestein）、numpy 网格。
#include "undt_core.h"

#include <algorithm>
#include <climits>
#include <map>
#include <mutex>

namespace undt {

// ---------------- Fresnel 积分：cephes fresnl.c（scipy.special.fresnel 用的就是它） ----------------
namespace {
const double sn[6] = {-2.99181919401019853726E3, 7.08840045257738576863E5, -6.29741486205862506537E7,
                      2.54890880573376359104E9, -4.42979518059697779103E10, 3.18016297876567817986E11};
const double sd[6] = {2.81376268889994315696E2, 4.55847810806532581675E4, 5.17343888770096400730E6,
                      4.19320245898111231129E8, 2.24411795645340920940E10, 6.07366389490084639049E11};
const double cn[6] = {-4.98843114573573548651E-8, 9.50428062829859605134E-6, -6.45191435683965050962E-4,
                      1.88843319396703850064E-2, -2.05525900955013891793E-1, 9.99999999999999998822E-1};
const double cd_[7] = {3.99982968972495980367E-12, 9.15439215774657478799E-10, 1.25001862479598821474E-7,
                       1.22262789024179030997E-5, 8.68029542941784300606E-4, 4.12142090722199792936E-2,
                       1.00000000000000000118E0};
const double fn[10] = {4.21543555043677546506E-1, 1.43407919780758885261E-1, 1.15220955073585758835E-2,
                       3.45017939782574027900E-4, 4.63613749287867322088E-6, 3.05568983790257605827E-8,
                       1.02304514164907233465E-10, 1.72010743268161828879E-13, 1.34283276233062758925E-16,
                       3.76329711269987889006E-20};
const double fd[10] = {7.51586398353378947175E-1, 1.16888925859191382142E-1, 6.44051526508858611005E-3,
                       1.55934409164153020873E-4, 1.84627567348930545870E-6, 1.12699224763999035261E-8,
                       3.60140029589371370404E-11, 5.88754533621578410010E-14, 4.52001434074129701496E-17,
                       1.25443237090011264384E-20};
const double gn[11] = {5.04442073643383265887E-1, 1.97102833525523411709E-1, 1.87648584092575249293E-2,
                       6.84079380915393090172E-4, 1.15138826111884280931E-5, 9.82852443688422223854E-8,
                       4.45344415861750144738E-10, 1.08268041139020870318E-12, 1.37555460633261799868E-15,
                       8.36354435630677421531E-19, 1.86958710162783235106E-22};
const double gd[11] = {1.47495759925128324529E0, 3.37748989120019970451E-1, 2.53603741420338795122E-2,
                       8.14679107184306179049E-4, 1.27545075667729118702E-5, 1.04314589657571990585E-7,
                       4.60680728146520428211E-10, 1.10273215066240270757E-12, 1.38796531259578871258E-15,
                       8.39158816283118707363E-19, 1.86958710162783236342E-22};
inline double polevl(double x, const double* c, int n) {
    double a = c[0];
    for (int i = 1; i <= n; ++i) a = a * x + c[i];
    return a;
}
inline double p1evl(double x, const double* c, int n) {
    double a = x + c[0];
    for (int i = 1; i < n; ++i) a = a * x + c[i];
    return a;
}
}  // namespace

void fresnel(double xxa, double& S, double& C) {
    double x = std::fabs(xxa), x2 = x * x, cc, ss;
    if (x2 < 2.5625) {
        double t = x2 * x2;
        ss = x * x2 * polevl(t, sn, 5) / p1evl(t, sd, 6);
        cc = x * polevl(t, cn, 5) / polevl(t, cd_, 6);
    } else if (x > 36974.0) {
        cc = 0.5 + 1 / (PI * x) * std::sin(PI * x * x / 2);
        ss = 0.5 - 1 / (PI * x) * std::cos(PI * x * x / 2);
    } else {
        double t = PI * x2, u = 1.0 / (t * t);
        t = 1.0 / t;
        double f = 1.0 - u * polevl(u, fn, 9) / p1evl(u, fd, 10);
        double g = t * polevl(u, gn, 10) / p1evl(u, gd, 11);
        t = PI / 2 * x2;
        double c = std::cos(t), s = std::sin(t);
        t = PI * x;
        cc = 0.5 + (f * s - g * c) / t;
        ss = 0.5 - (f * c + g * s) / t;
    }
    if (xxa < 0.0) {
        cc = -cc;
        ss = -ss;
    }
    C = cc;
    S = ss;
}

double exprel(double x) {
    if (std::fabs(x) < 1e-16) return 1.0;
    if (x > 717) return HUGE_VAL;
    return std::expm1(x) / x;
}

double round_half_even(double x) { return std::nearbyint(x); }

// ---------------- 整数阶 Bessel：J 用 Miller 向下递推（J0 + 2ΣJ_2k = 1 归一），Y0、Y1 用 Neumann 级数，Y_n 向上递推 ----------------
void bessel_jy(int nmax, double x, double* J, double* Y) {
    double big = std::max((double)nmax, x);
    int M = (int)(big + 30 + 8 * std::cbrt(big));
    M += M & 1;                                        // 偶数起点
    std::vector<double> j(M + 2, 0.0);
    j[M + 1] = 0;
    j[M] = 1e-30;
    for (int k = M; k >= 1; --k) {
        j[k - 1] = 2.0 * k / x * j[k] - j[k + 1];
        if (std::fabs(j[k - 1]) > 1e250)
            for (int q = k - 1; q <= M; ++q) j[q] *= 1e-250;
    }
    double norm = j[0];
    for (int k = 2; k <= M; k += 2) norm += 2 * j[k];
    for (int k = 0; k <= M; ++k) j[k] /= norm;
    for (int n = 0; n <= nmax; ++n) J[n] = j[n];
    const double gam = 0.57721566490153286060651209;
    double lg = std::log(x / 2) + gam, s0 = 0, s1 = 0;
    for (int k = 1; 2 * k <= M; ++k) {
        double sg = (k & 1) ? -1.0 : 1.0;
        s0 += sg * j[2 * k] / k;
        if (2 * k + 1 <= M) s1 += sg * (2.0 * k + 1) / (k * (k + 1.0)) * j[2 * k + 1];
    }
    double y0 = 2 / PI * lg * j[0] - 4 / PI * s0;
    double y1 = 2 / PI * (-j[0] / x + (lg - 1) * j[1] - s1);
    Y[0] = y0;
    if (nmax >= 1) Y[1] = y1;
    for (int n = 1; n < nmax; ++n) Y[n + 1] = 2.0 * n / x * Y[n] - Y[n - 1];
}

// ---------------- 2.5D 因子：elevation_factor(H, D, k) 只依赖 x = H sqrt(k/(πD)) ----------------
// G(x) = √2 e^{−iπ/4}[F(x) − (e^{iπx²/2} − 1)/(iπx)]，F = C + iS；G'(x) = −√2 e^{−iπ/4}·i(e^{iπx²/2} − 1)/(πx²)。
// 与 physics.elevation_factor 的闭式逐项相等（β = k/2D 代入化简）。x < 32 用 1/512 步长的三次 Hermite 表（误差 < 1e-8），以上直接算。
namespace {
const cd PRE(1.0, -1.0);   // √2 e^{−iπ/4}
cd G_direct(double x, cd* dG) {
    if (x == 0) {
        if (dG) *dG = PRE * 0.5;
        return 0;
    }
    double S, C;
    fresnel(x, S, C);
    double th = PI * x * x / 2, h = std::sin(th / 2);
    cd em1(-2 * h * h, std::sin(th));                      // e^{iθ} − 1，无相消
    if (dG) *dG = -PRE * cd(0, 1) * em1 / (PI * x * x);
    return PRE * (cd(C, S) - em1 / cd(0, PI * x));
}
}  // namespace

GTab::GTab() {
    int n = (int)(XMAX * NPU) + 1;
    g.resize(n);
    d.resize(n);
    for (int k = 0; k < n; ++k) g[k] = G_direct((double)k / NPU, &d[k]);
}
const GTab& gtab() {
    static GTab t;
    return t;
}

cd elev_G(double x) {
    const GTab& t = gtab();
    if (!(x < GTab::XMAX)) return G_direct(x, nullptr);
    double u = x * GTab::NPU;
    int k = (int)u;
    double s = u - k, h = 1.0 / GTab::NPU, s1 = 1 - s;
    double h00 = (1 + 2 * s) * s1 * s1, h10 = s * s1 * s1, h01 = s * s * (3 - 2 * s), h11 = s * s * (s - 1);
    return t.g[k] * h00 + t.d[k] * (h10 * h) + t.g[k + 1] * h01 + t.d[k + 1] * (h11 * h);
}

cd elevation_point(double H, double dy, double R, double k) {
    double s = std::sqrt(k / (PI * R)), S1, C1, S2, C2;
    fresnel((H / 2 - dy) * s, S1, C1);
    fresnel((-H / 2 - dy) * s, S2, C2);
    return cd(C1 - C2, S1 - S2) / cd(1, 1);
}

// ---------------- FFT：Stockham 自排序混合基（4、2、3 与 ≤ 13 的小素数），其余长度 Bluestein ----------------
namespace {
struct Plan {
    int n = 0;
    bool blue = false;
    std::vector<int> rad;
    std::vector<std::vector<cd>> tw;   // 第 s 级：tw[(u−1)·m + k] = e^{−2πi u k / n_s}
    std::vector<std::vector<cd>> om;   // 通用基的 ω_p^j
    int m = 0;                         // Bluestein
    std::vector<cd> w, bf;
};
std::shared_ptr<Plan> get_plan(int n);

std::shared_ptr<Plan> make_plan(int n) {
    auto P = std::make_shared<Plan>();
    P->n = n;
    int r = n;
    std::vector<int> rad;
    while (r % 4 == 0) { rad.push_back(4); r /= 4; }
    while (r % 2 == 0) { rad.push_back(2); r /= 2; }
    for (int p = 3; p <= 13 && r > 1; p += 2)
        while (r % p == 0) { rad.push_back(p); r /= p; }
    if (r != 1) {                                       // Bluestein：卷积长度取 5-smooth
        P->blue = true;
        P->m = next_fast_len(2 * n - 1);
        P->w.resize(n);
        for (int k = 0; k < n; ++k) {
            long long q = ((long long)k * k) % (2LL * n);
            double a = PI * (double)q / n;
            P->w[k] = cd(std::cos(a), -std::sin(a));
        }
        P->bf.assign(P->m, 0.0);
        P->bf[0] = std::conj(P->w[0]);
        for (int k = 1; k < n; ++k) P->bf[k] = P->bf[P->m - k] = std::conj(P->w[k]);
        fft(P->bf.data(), P->m, false);
        return P;
    }
    P->rad = rad;
    int ns = n;
    for (int p : rad) {
        int m = ns / p;
        std::vector<cd> tw((size_t)(p - 1) * m);
        for (int u = 1; u < p; ++u)
            for (int k = 0; k < m; ++k) {
                double a = 2 * PI * (double)(((long long)u * k) % ns) / ns;
                tw[(size_t)(u - 1) * m + k] = cd(std::cos(a), -std::sin(a));
            }
        P->tw.push_back(std::move(tw));
        std::vector<cd> om(p);
        for (int q = 0; q < p; ++q) om[q] = cd(std::cos(2 * PI * q / p), -std::sin(2 * PI * q / p));
        P->om.push_back(std::move(om));
        ns = m;
    }
    return P;
}

std::shared_ptr<Plan> get_plan(int n) {
    static std::mutex mu;
    static std::map<int, std::shared_ptr<Plan>> cache;
    {
        std::lock_guard<std::mutex> g(mu);
        auto it = cache.find(n);
        if (it != cache.end()) return it->second;
    }
    auto P = make_plan(n);                              // 锁外构造：Bluestein 子 FFT 会递归 get_plan
    std::lock_guard<std::mutex> g(mu);
    return cache.emplace(n, P).first->second;
}

void stockham(const Plan& P, cd* x, cd* y) {
    int n = P.n, ns = n, s = 1;
    cd *a = x, *b = y;
    for (size_t st = 0; st < P.rad.size(); ++st) {
        int p = P.rad[st], m = ns / p;
        const cd* tw = P.tw[st].data();
        if (p == 4) {
            for (int k = 0; k < m; ++k) {
                cd w1 = tw[k], w2 = tw[m + k], w3 = tw[2 * m + k];
                for (int q = 0; q < s; ++q) {
                    cd a0 = a[q + s * k], a1 = a[q + s * (k + m)], a2 = a[q + s * (k + 2 * m)], a3 = a[q + s * (k + 3 * m)];
                    cd t0 = a0 + a2, t1 = a0 - a2, t2 = a1 + a3, d = a1 - a3, t3(d.imag(), -d.real());
                    cd* o = b + q + s * (4 * k);
                    o[0] = t0 + t2;
                    o[s] = (t1 + t3) * w1;
                    o[2 * s] = (t0 - t2) * w2;
                    o[3 * s] = (t1 - t3) * w3;
                }
            }
        } else if (p == 2) {
            for (int k = 0; k < m; ++k) {
                cd w1 = tw[k];
                for (int q = 0; q < s; ++q) {
                    cd a0 = a[q + s * k], a1 = a[q + s * (k + m)];
                    b[q + s * (2 * k)] = a0 + a1;
                    b[q + s * (2 * k + 1)] = (a0 - a1) * w1;
                }
            }
        } else if (p == 3) {
            const double sn3 = -0.866025403784438646763723170752936183;
            for (int k = 0; k < m; ++k) {
                cd w1 = tw[k], w2 = tw[m + k];
                for (int q = 0; q < s; ++q) {
                    cd a0 = a[q + s * k], a1 = a[q + s * (k + m)], a2 = a[q + s * (k + 2 * m)];
                    cd t1 = a1 + a2, t2 = a0 - 0.5 * t1, e = a1 - a2, d(-sn3 * e.imag(), sn3 * e.real());
                    cd* o = b + q + s * (3 * k);
                    o[0] = a0 + t1;
                    o[s] = (t2 + d) * w1;
                    o[2 * s] = (t2 - d) * w2;
                }
            }
        } else {
            const cd* om = P.om[st].data();
            cd buf[16];
            for (int k = 0; k < m; ++k)
                for (int q = 0; q < s; ++q) {
                    for (int r = 0; r < p; ++r) buf[r] = a[q + s * (k + r * m)];
                    for (int u = 0; u < p; ++u) {
                        cd acc = buf[0];
                        for (int r = 1; r < p; ++r) acc += buf[r] * om[(r * u) % p];
                        b[q + s * (p * k + u)] = u ? acc * tw[(size_t)(u - 1) * m + k] : acc;
                    }
                }
        }
        std::swap(a, b);
        s *= p;
        ns = m;
    }
    if (a != x) std::copy(a, a + n, x);
}
}  // namespace

int next_fast_len(int n) {
    if (n <= 1) return 1;
    long long best = LLONG_MAX;
    for (long long p5 = 1; p5 < 2LL * n; p5 *= 5)
        for (long long p3 = p5; p3 < 2LL * n; p3 *= 3) {
            long long v = p3;
            while (v < n) v *= 2;
            best = std::min(best, v);
        }
    return (int)best;
}

void fft(cd* x, int n, bool inverse) {
    if (n <= 1) return;
    auto P = get_plan(n);
    thread_local std::vector<cd> work;
    if (inverse)
        for (int i = 0; i < n; ++i) x[i] = std::conj(x[i]);
    if (P->blue) {
        std::vector<cd> a((size_t)P->m, 0.0);          // 子 FFT 也用 work，这里单独分配
        for (int k = 0; k < n; ++k) a[k] = x[k] * P->w[k];
        fft(a.data(), P->m, false);
        for (int k = 0; k < P->m; ++k) a[k] *= P->bf[k];
        fft(a.data(), P->m, true);
        double sc = 1.0 / P->m;
        for (int k = 0; k < n; ++k) x[k] = P->w[k] * a[k] * sc;
    } else {
        if ((int)work.size() < n) work.resize(n);
        stockham(*P, x, work.data());
    }
    if (inverse)
        for (int i = 0; i < n; ++i) x[i] = std::conj(x[i]);
}

// ---------------- numpy 网格 ----------------
std::vector<double> np_arange(double start, double stop, double step) {
    double len = std::ceil((stop - start) / step);
    int64_t n = len > 0 ? (int64_t)len : 0;
    std::vector<double> v((size_t)n);
    if (n > 0) v[0] = start;
    if (n > 1) {
        v[1] = start + step;
        double d = v[1] - v[0];                          // numpy 的 fill：start + i·(buf[1] − buf[0])
        for (int64_t i = 2; i < n; ++i) v[(size_t)i] = start + (double)i * d;
    }
    return v;
}

std::vector<double> np_linspace(double a, double b, int n) {
    std::vector<double> v((size_t)n);
    if (n == 1) {
        v[0] = a;
        return v;
    }
    double step = (b - a) / (n - 1);
    for (int i = 0; i < n; ++i) v[i] = i * step + a;
    v[n - 1] = b;
    return v;
}

}  // namespace undt
