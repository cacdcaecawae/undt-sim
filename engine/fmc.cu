// 只在修改核函数时重新生成 fmc.ptx，构建与运行均使用内嵌 PTX（见 SPEC §9）。
#include "gpu_args.h"
using namespace device;

constexpr double pi = 3.14159265358979323846;
using C = float2;
__device__ C add(C a, C b) { return {a.x + b.x, a.y + b.y}; }
__device__ C scale(C a, float b) { return {a.x * b, a.y * b}; }
__device__ C mul(C a, C b) { return {a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x}; }
__device__ C load(Z a) { return {(float)a.x, (float)a.y}; }
__device__ double dot(Z a, Z b) { return a.x * b.x + a.y * b.y; }
// 乘倒数而不除：消费级卡 FP64 只有 1/64 速率，div.rn.f64 是一长串软件序列（64 阵元全波型 Kirchhoff 约省 1/4）；
// 只在半整数处 rint 可能差一，约简结果差 2π，单精度 sincos 值不变。
__device__ float angle(double t) { return (float)(t - rint(t * (0.5 / pi)) * (2 * pi)); }
__device__ C phase(double t) {
    float a = angle(t);
    C z;
    __sincosf(a, &z.y, &z.x);
    return z;
}

__device__ C elevation(const Scatter& s, int a, int b, int ia, int jb, int k) {
    if (!s.line) {
        if (s.Ea)
            return mul(load(s.Ea[(size_t)ia * s.nf + k]), load(s.Eb[(size_t)jb * s.nf + k]));
        return {1, 0};
    }
    double u = s.sk[k] * rsqrt(s.R[a] + s.R[b]) * s.npu;
    int q = (int)u;
    float t = (float)(u - q), v = 1 - t;
    C left = add(scale(load(s.G[q]), 1 + 2 * t), scale(load(s.dG[q]), t / s.npu));
    C right = add(scale(load(s.G[q + 1]), 3 - 2 * t), scale(load(s.dG[q + 1]), -v / s.npu));
    return add(scale(left, v * v), scale(right, t * t));
}

__device__ float sinc(double x) {
    // 显卡 sin.approx 的绝对误差在小角除以 x 后会放大；这里按相对误差求 sinc(0)=1。
    if (fabs(x) < 0.1) {
        float x2 = (float)(x * x);
        return 1.f + x2 * (-1.f / 6 + x2 / 120);
    }
    return __sinf(angle(x)) / (float)x;
}
__device__ float dirichlet(int m, double h) {
    // h = chi*f/2，先约简到最近的 nπ；sin(mh)/sin(h) 在这些点有可去奇点。
    double n = rint(h * (1 / pi)), r = h - n * pi;
    float d = m * sinc(m * r) / sinc(r);
    return (m % 2 == 0 && ((long long)n & 1)) ? -d : d;
}
__device__ C raw(const Kirch& p, int pair, double f) {
    C sum = {};
    for (int r = 0; r < p.runs; ++r) {
        size_t q = (size_t)pair * p.runs + r;
        C m = load(p.M[q]);
        if (m.x == 0 && m.y == 0)
            continue;
        C z = mul(m, phase(p.psi[q] * f));
        if (p.m[r] > 1)
            z = scale(z, dirichlet(p.m[r], 0.5 * p.chi[q] * f));
        sum = add(sum, z);
    }
    return sum;
}
__device__ C amplitude(const Kirch& p, const Scatter& s, int ia, int jb, int k) {
    double f = s.f[k];
    int B = s.nb * s.N;
    C a = {};
#pragma unroll 1
    for (int side = 0; side <= s.same; ++side)
        a = add(a, raw(p, side ? jb * B + ia : ia * B + jb, f));
    if (s.same)
        a = scale(a, 0.5f);
    a = mul(load(p.pre[k]), a);
    for (int t = 0; t < p.ntip; ++t) {
        Z y = p.tips[2 * t], tangent = p.tips[2 * t + 1], ei = s.ei[ia], es = s.es[jb];
        double c0 = fmax(-1., fmin(1., -dot(ei, tangent))), c1 = fmax(-1., fmin(1., dot(es, tangent)));
        double s0 = sqrt((1 - c0) * 0.5), s1 = sqrt((1 - c1) * 0.5);
        double u = sqrt((1 + c1) * 0.5) + s0, v = sqrt((1 + c0) * 0.5) + s1;
        double D = s1 * rsqrt(u * u + p.d2[k]) + s0 * rsqrt(v * v + p.d2[k]);
        C z = phase(p.tip_phase * (dot(ei, y) - dot(es, y)) * f);
        a = add(a, scale(mul(load(p.ptd[k]), z), (float)D));
    }
    return a;
}
__device__ C amplitude(const Series& p, const Scatter& s, int ia, int jb, int k) {
    Z e = s.ei[ia], o = s.es[jb];
    double x = dot(e, o), y = e.x * o.y - e.y * o.x;
    double norm = rsqrt(x * x + y * y);
    // 方向极限 (0,0) 对应 CPU 的 atan2(0,0) = 0。
    x = isfinite(norm) ? x * norm : 1.;
    y = isfinite(norm) ? y * norm : 0.;
    C z = {1, 0}, dz = {(float)x, (float)y}, sum = {};
    for (int n = 0; n < p.orders[k]; ++n) {
        sum = add(sum, scale(load(p.coeff[(size_t)n * s.nf + k]), s.same ? z.x : z.y));
        z = mul(z, dz);
    }
    return mul(load(p.fac[k]), sum);
}

template <class Physics> __device__ C contract(const Scatter& s, const Physics& p, int i, int j, int k) {
    C sum = {};
    for (int al = 0; al < s.na; ++al)
        for (int be = 0; be < s.nb; ++be) {
            int ia = al * s.N + i, jb = be * s.N + j, a = s.pa[al] * s.N + i, b = s.pb[be] * s.N + j;
            C amp = mul(amplitude(p, s, ia, jb, k), elevation(s, a, b, ia, jb, k));
            sum = add(sum, mul(mul(load(s.V[(size_t)a * s.nf + k]), amp), load(s.V[(size_t)b * s.nf + k])));
        }
    return sum;
}
template <class Physics, bool reciprocal_conversion> __device__ void accumulate(const Scatter& s, const Physics& p, int first) {
    int q = first + blockIdx.y, i = q / s.N, j = q % s.N, k = blockIdx.x * blockDim.x + threadIdx.x;
    if (k >= s.nf || ((s.same || reciprocal_conversion) && j < i))
        return;
    // Kirchhoff 的逆转换按 Auld 归一化等于正转换的转置；SDH 的两组各自用精确系数。
    C v = {};
    int passes = reciprocal_conversion && !s.same ? 2 : 1;
#pragma unroll 1
    for (int side = 0; side < passes; ++side)
        v = add(v, contract(s, p, side ? j : i, side ? i : j, k));
    Z z = {v.x * s.weight, v.y * s.weight};
    Z& out = s.X[(size_t)q * s.nf + k];
    out.x += z.x;
    out.y += z.y;
    if ((s.same || reciprocal_conversion) && i != j) {
        Z& other = s.X[((size_t)j * s.N + i) * s.nf + k];
        other.x += z.x;
        other.y += z.y;
    }
}
extern "C" __global__ void gpu_kirch_fmc(Scatter s, Kirch p, int first) { accumulate<Kirch, true>(s, p, first); }
extern "C" __global__ void gpu_series_fmc(Scatter s, Series p, int first) { accumulate<Series, false>(s, p, first); }

// 转换底反射的水平慢度 p 在三段相同。用有界 Newton 解单调的水平位移方程，边界处零厚度的段不参与。
extern "C" __global__ void undt_bounce_tab(double* tt, const double* ex, const double* ez, const double* gx, const double* gz,
                                           unsigned first, unsigned end, unsigned pg, unsigned nz, double c1, double ca, double cb,
                                           double T) {
    unsigned q = first + blockIdx.x * blockDim.x + threadIdx.x;
    if (q >= end)
        return;
    unsigned i = q / pg, pt = q % pg;
    double dx = fabs(gx[pt / nz] - ex[i]), h1 = fmax(0., -ez[i]), hb = fmax(0., T - gz[pt % nz]);
    double lo = 0, hi = 1. / fmax(ca, fmax(h1 > 0 ? c1 : 0., hb > 0 ? cb : 0.)), p = 0;
    for (int n = 0; n < 64; ++n) {
        double a = p * ca, b = p * cb, w = p * c1;
        double ra = rsqrt(fmax(1. - a * a, 1e-300)), rb = hb > 0 ? rsqrt(fmax(1. - b * b, 1e-300)) : 0;
        double rw = h1 > 0 ? rsqrt(fmax(1. - w * w, 1e-300)) : 0;
        double err = h1 * w * rw + T * a * ra + hb * b * rb - dx;
        if (fabs(err) < 1e-14 || n == 63) {
            tt[q] = h1 * rw / c1 + T * ra / ca + hb * rb / cb;
            return;
        }
        if (err > 0)
            hi = p;
        else
            lo = p;
        double deriv = h1 * c1 * rw * rw * rw + T * ca * ra * ra * ra + hb * cb * rb * rb * rb;
        double next = p - err / deriv;
        p = next > lo && next < hi ? next : (lo + hi) * 0.5;
    }
}
