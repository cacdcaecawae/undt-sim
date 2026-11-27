// 材料（KK 色散）、探头几何、Fermat 声线、界面系数与 2D 线源声束模型。逐行对应 undt.materials / probe / physics。
// 偏振约定（全库唯一）：传播方向 e = (e_x, e_z) 的 P 波位移沿 e，SV 波沿 (−e_z, e_x)；系数都是位移幅值比。
#include "undt_core.h"

#include <algorithm>

namespace undt {

static const double DB_PER_NP = 20 / std::log(10.0);

double Material::alpha(double f, int m) const {
    double a = m == L ? att_l : att_t;
    return a * 1e3 / DB_PER_NP * std::pow(f / f_ref, att_n);
}

// 局部 KK 色散项 g = −(2/π)·ln x·exprel((n−1)ln x)·cos y / sinc(y/π)，y = (n−1)π/2；只在 0 < n < 2 时非零
static double kk(const Material& M, double x) {
    double n = M.att_n;
    if (!(M.disp && 0 < n && n < 2)) return 0;
    double y = (n - 1) * PI / 2, Lg = std::log(x);
    return -2 / PI * Lg * exprel((n - 1) * Lg) * std::cos(y) / np_sinc(y / PI);
}

cd Material::k(double f, int m) const {
    double x = f / f_ref;
    double aref = (m == L ? att_l : att_t) * 1e3 / DB_PER_NP;
    double dsp = x > 0 ? aref * x * kk(*this, x) : 0.0;
    return cd(2 * PI * f / c(m) + dsp, alpha(f, m));
}

// ---------------- 探头 ----------------
V2 Probe::normal() const {
    double a = wedge_deg * (PI / 180.0);
    return {std::sin(a), std::cos(a)};
}
V2 Probe::axis() const {
    double a = wedge_deg * (PI / 180.0);
    return {std::cos(a), -std::sin(a)};
}
V2 Probe::element(int i) const {
    double s = (i - (n_el - 1) / 2.0) * pitch;
    V2 ax = axis();
    return {xc + s * ax.x, -height + s * ax.z};
}
V2 Probe::segment(int i, int m) const {
    V2 e = element(i), ax = axis();
    double s = ((m + 0.5) / n_seg - 0.5) * width;
    return {e.x + s * ax.x, e.z + s * ax.z};
}
double Probe::spectrum(double f) const {
    double sg = sigma_f(), d = f - f0;
    return std::exp(-(d * d) / (2 * (sg * sg)));
}

// ---------------- 声线 ----------------
// 两层介质（界面 z = 0）的 Fermat 声线：走时对交点 xi 凸，二分 40 次
Ray1 fermat(double xs, double zs, double xt, double zt, double c1, double c2) {
    double lo = std::min(xs, xt), hi = std::max(xs, xt);
    for (int it = 0; it < 40; ++it) {
        double m = 0.5 * (lo + hi), a = m - xs, b = xt - m;
        double g = a / (c1 * std::sqrt(a * a + zs * zs)) - b / (c2 * std::sqrt(b * b + zt * zt));
        if (g > 0)
            hi = m;
        else
            lo = m;
    }
    double xi = 0.5 * (lo + hi), a = xi - xs, b = xt - xi;
    Ray1 r;
    r.r1 = std::sqrt(a * a + zs * zs);
    r.r2 = std::sqrt(b * b + zt * zt);
    r.t = r.r1 / c1 + r.r2 / c2;
    r.sin1 = a / r.r1;
    r.cos1 = -zs / r.r1;
    r.sin2 = b / r.r2;
    r.cos2 = zt / r.r2;
    return r;
}

// 经底面 z = T 反射一次（可转换波型）：水平慢度 p 守恒，对 p 二分 64 次。只有长度 > 0 的段参与（SPEC §1.2）
static inline double tanp(double p, double c) {
    double s = p * c;
    return s / std::sqrt(std::max(1 - s * s, 1e-300));
}
RayB fermat_bounce(double xs, double zs, double xt, double zt, double c1, double ca, double cb, double T) {
    double h1 = -zs, hb = T - zt, dx = xt - xs;
    bool on1 = h1 > 0, onb = hb > 0;
    double pmax = 1 / std::max(std::max(on1 ? c1 : 0.0, ca), onb ? cb : 0.0);
    double lo = -pmax, hi = pmax;
    for (int it = 0; it < 64; ++it) {
        double p = 0.5 * (lo + hi);
        double X = (on1 ? h1 * tanp(p, c1) : 0.0) + T * tanp(p, ca) + (onb ? hb * tanp(p, cb) : 0.0);
        if (X > dx)
            hi = p;
        else
            lo = p;
    }
    double p = 0.5 * (lo + hi);
    RayB r;
    r.s1 = std::min(std::max(p * c1, -1.0), 1.0);
    r.sa = p * ca;
    r.sb = std::min(std::max(p * cb, -1.0), 1.0);
    r.k1 = std::sqrt(1 - r.s1 * r.s1);
    r.ka = std::sqrt(1 - r.sa * r.sa);
    r.kb = std::sqrt(1 - r.sb * r.sb);
    r.r1 = on1 ? h1 / r.k1 : 0.0;
    r.ra = T / r.ka;
    r.rb = onb ? hb / r.kb : 0.0;
    r.xi = xs + (on1 ? h1 * r.s1 / r.k1 : 0.0);
    r.t = r.r1 / c1 + r.ra / ca + r.rb / cb;
    r.xb = r.xi + T * r.sa / r.ka;
    return r;
}

// 流体 m1 → 固体 m2 平面纵波透射：旧式阻抗 z = ρc/cos 的分子分母同乘 cos1·cosp 并消去 1/coss（与 Python 现行实现同式，
// 精确第一 / 第二临界角与掠射都有限；SPEC §1.1 的写法再多乘 coss，会在第二临界角 0/0）
void t_fluid_solid(double sin1, const Material& m1, const Material& m2, cd& tp, cd& ts, cd& r) {
    double p = sin1 / m1.cl, sp = m2.cl * p, sins = m2.ct * p;
    cd cos1 = std::sqrt(cd(1 - sin1 * sin1, 0.0));
    cd cosp = std::sqrt(cd(1 - sp * sp, 0.0));
    cd coss = std::sqrt(cd(1 - sins * sins, 0.0));
    double Z1 = m1.rho * m1.cl, Zp = m2.rho * m2.cl, Zs = m2.rho * m2.ct;
    double c2 = 1 - 2 * (sins * sins);
    cd a = Zp * cos1 * (c2 * c2) + 4 * Zs * cos1 * cosp * (sins * sins) * coss;
    cd d = a + Z1 * cosp;
    tp = 2 * Z1 * cos1 * c2 / d;
    ts = m2.ct > 0 ? 4 * Z1 * cos1 * cosp * sins / d : cd(0.0);
    r = (a - Z1 * cosp) / d;
}

// 固体自由面反射矩阵 (R_PP, R_PS, R_SP, R_SS)，p = sin_inc / c_mode
void r_free_matrix(double sin_inc, const Material& m, int mode, cd R[4]) {
    double p = sin_inc / m.c(mode), kap = m.cl / m.ct, sp = p * m.cl, ss = p * m.ct;
    cd cp = std::sqrt(cd(1 - sp * sp, 0.0)), cs = std::sqrt(cd(1 - ss * ss, 0.0));
    cd a = 4 * sp * ss * cp * cs;
    double c2 = 1 - 2 * (ss * ss), k2c = kap * kap * (c2 * c2);
    cd d = a + k2c, rpp = (a - k2c) / d;
    R[0] = rpp;
    R[1] = 4 * kap * sp * cp * c2 / d;
    R[2] = -4 * kap * ss * cs * c2 / d;
    R[3] = rpp;
}

double contact_directivity(double s, const Material& m) {
    double k2 = (m.cl / m.ct) * (m.cl / m.ct), s2 = s * s, c = std::sqrt(1 - s2), a = k2 - 2 * s2;
    return k2 * c * a / (a * a + 4 * s2 * c * std::sqrt(k2 - s2));
}

// _line_sources / _bounce_sources 的射线部分
LS line_source(const Setup& S, V2 src, V2 pt, Path p) {
    const Material& m2 = S.part;
    V2 nrm = S.probe.normal();
    LS s;
    if (p.conv()) {
        int a = p.a, b = p.b;
        double ca = m2.c(a), cb = m2.c(b), c1 = S.wedge_on ? S.wedge.cl : ca;
        RayB r = fermat_bounce(src.x, src.z, pt.x, pt.z, c1, ca, cb, S.T);
        cd amp;
        if (!S.wedge_on) {
            amp = S.probe.mp ? contact_directivity(r.sa, m2) : 1.0;
        } else {
            cd tp, ts, rr;
            t_fluid_solid(r.s1, S.wedge, m2, tp, ts, rr);
            amp = a == L ? tp : ts;
        }
        cd R[4];
        r_free_matrix(r.sa, m2, a, R);
        double q = r.k1 * r.k1 / c1;
        double tail = r.rb > 0 ? cb / (r.kb * r.kb) * r.rb : 0.0;   // 目标恰在底面：rb = 0 而 cosb 可为 0，按 0 计
        s.amp = amp * R[a == L ? 1 : 2] / std::sqrt(r.r1 + q * (ca / (r.ka * r.ka) * r.ra + tail));
        s.c1 = c1;
        s.sin_off = r.s1 * nrm.z - r.k1 * nrm.x;
        s.r1 = S.wedge_on ? r.r1 : 0.0;
        s.ra = r.ra;
        s.rb = r.rb;
        s.ma = a;
        s.mb = b;
        s.d = {r.sb, -r.kb};
        return s;
    }
    int mode = p.a;
    bool bounce = p.n == 2;
    double c2 = m2.c(mode), sin1, cos1, sin2, cos2, r1, r2, c1;
    V2 q = bounce ? V2{pt.x, 2 * S.T - pt.z} : pt;
    cd amp;
    if (!S.wedge_on) {
        c1 = c2;
        double dx = q.x - src.x, dz = q.z - src.z, r = std::sqrt(dx * dx + dz * dz);
        sin1 = dx / r;
        cos1 = dz / r;
        sin2 = sin1;
        cos2 = cos1;
        amp = (S.probe.mp ? contact_directivity(sin2, m2) : 1.0) / std::sqrt(r);
        r1 = 0;
        r2 = r;
    } else {
        c1 = S.wedge.cl;
        Ray1 r = fermat(src.x, src.z, q.x, q.z, c1, c2);
        cd tp, ts, rr;
        t_fluid_solid(r.sin1, S.wedge, m2, tp, ts, rr);
        amp = (mode == L ? tp : ts) / std::sqrt(r.r1 + c2 / c1 * (r.cos1 * r.cos1) / (r.cos2 * r.cos2) * r.r2);
        sin1 = r.sin1;
        cos1 = r.cos1;
        sin2 = r.sin2;
        cos2 = r.cos2;
        r1 = r.r1;
        r2 = r.r2;
    }
    if (bounce) {
        cd R[4];
        r_free_matrix(sin2, m2, mode, R);
        amp *= mode == L ? R[0] : R[3];
    }
    s.amp = amp;
    s.c1 = c1;
    s.sin_off = sin1 * nrm.z - cos1 * nrm.x;
    s.r1 = r1;
    s.ra = r2;
    s.rb = 0;
    s.ma = s.mb = mode;
    s.d = {sin2, bounce ? -cos2 : cos2};
    return s;
}

void Freq::set(const std::vector<double>& fv, const Setup& S) {
    f = fv;
    size_t n = f.size();
    kw.clear();
    if (S.wedge_on) {
        kw.resize(n);
        for (size_t i = 0; i < n; ++i) kw[i] = S.wedge.k(f[i], L);
    }
    kL.resize(n);
    kT.assign(n, cd(0));
    for (size_t i = 0; i < n; ++i) {
        kL[i] = S.part.k(f[i], L);
        if (S.part.ct > 0) kT[i] = S.part.k(f[i], T);
    }
    f0 = n ? f[0] : 0;
    df = n > 1 ? f[1] - f[0] : 0;
    uni = n >= 3;
    for (size_t i = 1; uni && i < n; ++i) uni = std::fabs((f[i] - f[i - 1]) - df) <= 1e-9 * std::fabs(df);
}

double travel_time(const Setup& S, V2 el, V2 pt, Path p) {
    if (p.conv()) {
        double ca = S.part.c(p.a), cb = S.part.c(p.b);
        return fermat_bounce(el.x, el.z, pt.x, pt.z, S.wedge_on ? S.wedge.cl : ca, ca, cb, S.T).t;
    }
    V2 q = p.n == 2 ? V2{pt.x, 2 * S.T - pt.z} : pt;
    double c2 = S.part.c(p.a);
    if (!S.wedge_on) return std::hypot(q.x - el.x, q.z - el.z) / c2;
    return fermat(el.x, el.z, q.x, q.z, S.wedge.cl, c2).t;
}

double oop_distance(const Setup& S, V2 el, V2 pt, Path p) {
    if (p.conv()) {
        double ca = S.part.c(p.a), cb = S.part.c(p.b);
        RayB r = fermat_bounce(el.x, el.z, pt.x, pt.z, S.wedge_on ? S.wedge.cl : ca, ca, cb, S.T);
        return ((S.wedge_on ? r.r1 * S.wedge.cl : 0.0) + r.ra * ca) / cb + r.rb;
    }
    V2 q = p.n == 2 ? V2{pt.x, 2 * S.T - pt.z} : pt;
    double c2 = S.part.c(p.a);
    if (!S.wedge_on) return std::hypot(q.x - el.x, q.z - el.z);
    Ray1 r = fermat(el.x, el.z, q.x, q.z, S.wedge.cl, c2);
    return r.r2 + S.wedge.cl / c2 * r.r1;
}

double exit_point(const Setup& S, double angle_deg, int mode) {
    if (!S.wedge_on) return S.probe.xc;                      // 接触式：入射点与角度无关（SPEC §10.2）
    double s1 = S.wedge.cl / S.part.c(mode) * std::sin(angle_deg * (PI / 180.0));
    return S.probe.xc + S.probe.height * s1 / std::sqrt(1 - s1 * s1);
}

// 接触式即 c1 = c2、height = 0 的极限：不聚焦 t_i = e_i·(sinθ, cosθ)/c；聚焦走直线 |x_f − e_i|/c，不调 Fermat
std::vector<double> focal_law(const Setup& S, double angle_deg, int mode, bool has_depth, double depth) {
    int N = S.probe.n_el;
    double c2 = S.part.c(mode), c1 = S.wedge_on ? S.wedge.cl : c2;
    std::vector<double> t(N);
    if (!has_depth) {
        double s1 = c1 / c2 * std::sin(angle_deg * (PI / 180.0)), cs = std::sqrt(1 - s1 * s1);
        for (int i = 0; i < N; ++i) {
            V2 e = S.probe.element(i);
            t[i] = (e.x * s1 + e.z * cs) / c1;
        }
        double mn = *std::min_element(t.begin(), t.end());
        for (double& v : t) v -= mn;
        return t;
    }
    double xf = exit_point(S, angle_deg, mode) + depth * std::tan(angle_deg * (PI / 180.0));
    for (int i = 0; i < N; ++i) {
        V2 e = S.probe.element(i);
        t[i] = S.wedge_on ? fermat(e.x, e.z, xf, depth, c1, c2).t : std::hypot(xf - e.x, depth - e.z) / c2;
    }
    double mx = *std::max_element(t.begin(), t.end());
    for (double& v : t) v = mx - v;
    return t;
}

}  // namespace undt
