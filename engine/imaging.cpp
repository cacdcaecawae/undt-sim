// 成像：解析信号、DAS（TFM / 多视图）、扇扫与直角网格重采样、A 扫、声场。对应 undt.imaging 与 physics.beam_field / beam_pulse。
#include "undt_core.h"

#include <algorithm>
#include <limits>

namespace undt {

static inline double fftfreq(int k, int n, double fs) {
    double val = 1.0 / (n * (1.0 / fs));
    int n1 = (n - 1) / 2 + 1;
    return (k < n1 ? k : k - n) * val;
}

// _hilbert_spec：spec = FFT(rf)·h，h = [1, 2, …, 2, (1), 0, …]。两路实信号拼成一次复 FFT
void hilbert_spec(const double* rf, int64_t C, int n, cd* spec, CancelFlag cancel) {
    std::vector<double> h(n, 0.0);
    h[0] = 1;
    for (int k = 1; k < (n + 1) / 2; ++k) h[k] = 2;
    if (n % 2 == 0) h[n / 2] = 1;
    parallel_for((C + 1) / 2, [&](int64_t p0, int64_t p1) {
        std::vector<cd> Z(n);
        for (int64_t p = p0; p < p1; ++p) {
            int64_t c1 = 2 * p, c2 = 2 * p + 1;
            for (int t = 0; t < n; ++t) Z[t] = cd(rf[c1 * n + t], c2 < C ? rf[c2 * n + t] : 0.0);
            fft(Z.data(), n, false);
            for (int k = 0; k < n; ++k) {
                if (h[k] == 0) {
                    spec[c1 * n + k] = 0;
                    if (c2 < C) spec[c2 * n + k] = 0;
                    continue;
                }
                cd zk = Z[k], zm = std::conj(Z[(n - k) % n]);
                spec[c1 * n + k] = 0.5 * (zk + zm) * h[k];
                if (c2 < C) spec[c2 * n + k] = cd(0, -0.5) * (zk - zm) * h[k];
            }
        }
    }, cancel);
}

double center_freq(const cd* spec, int64_t C, int n, double fs) {
    std::vector<double> p(n, 0.0);
    for (int64_t c = 0; c < C; ++c)
        for (int k = 0; k <= n / 2; ++k) p[k] += std::norm(spec[c * n + k]);
    double num = 0, den = 0;
    for (int k = 0; k < n; ++k) {
        num += p[k] * fftfreq(k, n, fs);
        den += p[k];
    }
    return num / (den + 1e-300);
}

void baseband(const cd* spec, int64_t C, int n, double th, cf* b, CancelFlag cancel) {
    std::vector<cd> E(n);
    for (int k = 0; k < n; ++k) E[k] = std::polar(1.0 / n, -th * k);
    parallel_for(C, [&](int64_t c0, int64_t c1) {
        std::vector<cd> Z(n);
        for (int64_t c = c0; c < c1; ++c) {
            std::copy(spec + c * n, spec + (c + 1) * n, Z.begin());
            fft(Z.data(), n, true);
            for (int k = 0; k < n; ++k) b[c * n + k] = cf(Z[k] * E[k]);
        }
    }, cancel);
}

// a(x) = e^{iθx}·[b_{i0}(1 − fr) + b_{i0+1} fr]，b_k = a_k e^{−iθk}：与 (a_{i0}(1−fr) + a_{i0+1} fr e^{−iθ}) e^{iθ fr} 相等，
// 而 e^{iθx} = e^{iθ fs τ_tx}·e^{iθ fs τ_rx} 可分离，逐像素只算 2N 次复指数
void pair_sum(const cf* b, int N, int n, std::vector<cf>& out, CancelFlag cancel) {
    out.resize((size_t)N * (N + 1) / 2 * n);
    parallel_for((int64_t)N * N, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            int i = (int)(q / N), j = (int)(q % N);
            if (j < i) continue;
            size_t t = (size_t)i * N - (size_t)i * (i - 1) / 2 + (j - i);
            const cf* p1 = b + ((size_t)i * N + j) * n;
            const cf* p2 = b + ((size_t)j * N + i) * n;
            cf* o = out.data() + t * n;
            for (int k = 0; k < n; ++k) o[k] = i == j ? p1[k] : p1[k] + p2[k];
        }
    }, cancel);
}

void das(const cf* b, int A, int N, int n, double fs, double th, double s0, const double* ttx, const double* trx, int64_t P, float* out,
         int mode, CancelFlag cancel) {
    const int BS = 64;
    const double xmax = n - 1;
    const int n2 = n - 2;
    const bool same = mode == 1;
    parallel_for((P + BS - 1) / BS, [&](int64_t b0, int64_t b1) {
        // 块内按 [像素][发射点 / 阵元] 转置：内层沿接收阵元 j 走，累加器留在寄存器里
        std::vector<double> Tt((size_t)BS * A), Tr((size_t)BS * N), Et((size_t)BS * A * 2), Er((size_t)BS * N * 2);
        for (int64_t blk = b0; blk < b1; ++blk) {
            int64_t p0 = blk * BS;
            int m = (int)std::min<int64_t>(BS, P - p0);
            for (int i = 0; i < A; ++i)
                for (int q = 0; q < m; ++q) {
                    double t = ttx[(size_t)i * P + p0 + q] * fs;
                    size_t o = (size_t)q * A + i;
                    Tt[o] = t;
                    Et[2 * o] = std::cos(th * t);
                    Et[2 * o + 1] = std::sin(th * t);
                }
            for (int j = 0; j < N; ++j)
                for (int q = 0; q < m; ++q) {
                    double r = trx[(size_t)j * P + p0 + q] * fs;
                    size_t o = (size_t)q * N + j;
                    Tr[o] = r;
                    if (!same) {
                        Er[2 * o] = std::cos(th * r);
                        Er[2 * o + 1] = std::sin(th * r);
                    }
                }
            const double* ER = same ? Et.data() : Er.data();
            for (int q = 0; q < m; ++q) {
                const double* tq = Tt.data() + (size_t)q * A;
                const double* rq = Tr.data() + (size_t)q * N;
                const double* eq = Et.data() + (size_t)q * A * 2;
                const double* fq = ER + (size_t)q * N * 2;
                double sr = 0, si = 0, s2r = 0, s2i = 0;
                for (int i = 0; i < A; ++i) {
                    double ti = tq[i], ar = 0, ai = 0, br = 0, bi = 0;
                    int j0 = same ? i : 0;
                    // mode 1：b 为 i ≤ j 的合并迹，(i, j) 在 i·N − i(i−1)/2 + (j − i)；mode 0 / 2：b_ij 在 i·N + j
                    const float* u = reinterpret_cast<const float*>(
                        b + (same ? (size_t)i * N - (size_t)i * (i - 1) / 2 : (size_t)i * N) * n);
                    const float* u2 = reinterpret_cast<const float*>(b + (size_t)i * n);   // mode 2：b_ji 在 j·N + i
                    for (int j = j0; j < N; ++j) {
                        double x = ti + rq[j] - s0;
                        const float* uj = u + 2 * (size_t)(j - j0) * n;
                        if (!(x >= 0 && x <= xmax)) continue;
                        int i0 = (int)x;
                        if (i0 > n2) i0 = n2;
                        double fr = x - i0;
                        const float* v = uj + 2 * (size_t)i0;
                        double vr = v[0] + fr * (v[2] - v[0]), vi = v[1] + fr * (v[3] - v[1]);
                        double er = fq[2 * j], ei = fq[2 * j + 1];
                        ar += er * vr - ei * vi;
                        ai += er * vi + ei * vr;
                        if (mode == 2) {
                            const float* w = u2 + 2 * ((size_t)j * N * n + (size_t)i0);
                            double wr = w[0] + fr * (w[2] - w[0]), wi = w[1] + fr * (w[3] - w[1]);
                            br += er * wr - ei * wi;
                            bi += er * wi + ei * wr;
                        }
                    }
                    double ecr = eq[2 * i], eci = eq[2 * i + 1];
                    sr += ecr * ar - eci * ai;
                    si += ecr * ai + eci * ar;
                    s2r += ecr * br - eci * bi;
                    s2i += ecr * bi + eci * br;
                }
                double v = std::hypot(sr, si);
                if (mode == 2) v = std::max(v, std::hypot(s2r, s2i));
                out[p0 + q] = (float)v;
            }
        }
    }, cancel);
}

static inline cd interp1(const cd* a, int n, double x, cd back, double th) {
    if (!(x >= 0 && x <= n - 1)) return 0;
    int i0 = std::min((int)std::floor(x), n - 2);
    double fr = x - i0;
    return (a[i0] * (1 - fr) + a[i0 + 1] * fr * back) * std::polar(1.0, th * fr);
}

void sscan_geom(const Setup& S, const std::vector<double>& angles, int wave, bool has_depth, double depth, const std::vector<double>& zs,
                std::vector<double>& DL, std::vector<double>& tt, CancelFlag cancel) {
    int nA = (int)angles.size(), ns = (int)zs.size(), N = S.probe.n_el;
    DL.resize((size_t)nA * N);
    tt.resize((size_t)nA * ns);
    for (int a = 0; a < nA; ++a) {
        std::vector<double> d = focal_law(S, angles[a], wave, has_depth, depth);
        std::copy(d.begin(), d.end(), DL.begin() + (size_t)a * N);
    }
    parallel_for((int64_t)nA * ns, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            int a = (int)(q / ns), s = (int)(q % ns);
            double ex = exit_point(S, angles[a], wave), tn = std::tan(angles[a] * (PI / 180.0));
            double X = ex + zs[s] * tn, tmin = HUGE_VAL;
            for (int i = 0; i < N; ++i)   // 有楔块即 fermat(e, X, wedge.cl, c)；接触式直线走时（SPEC §10.2）
                tmin = std::min(tmin, DL[(size_t)a * N + i] + travel_time(S, S.probe.element(i), {X, zs[s]}, path1(wave)));
            tt[(size_t)q] = tmin;
        }
    }, cancel);
}

void sscan_lines(const cd* spec, int N, int n, double fs, double th, double s0, int nA, const std::vector<double>& DL,
                 const std::vector<double>& tt, int ns, std::vector<cd>& img, CancelFlag cancel) {
    int64_t C = (int64_t)N * N;
    std::vector<double> p(n, 0.0);
    for (int64_t c = 0; c < C; ++c)
        for (int k = 0; k <= n / 2; ++k) p[k] += std::norm(spec[c * n + k]);
    double pmax = *std::max_element(p.begin(), p.end());
    std::vector<int> bins;
    for (int k = 0; k < n; ++k)
        if (p[k] > 1e-14 * pmax) bins.push_back(k);      // 只在有能量的频点上合成
    int nb = (int)bins.size();
    thread_local std::vector<cd> tlph, tlY;                     // 常驻（几 MB，每帧新分配会整块缺页）；lambda 经引用拿这一份
    std::vector<cd>& ph = tlph;
    std::vector<cd>& Y = tlY;
    ph.resize((size_t)nA * N * nb);
    Y.assign((size_t)nA * nb, cd(0));
    parallel_for((int64_t)nA * N, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q)
            for (int k = 0; k < nb; ++k) ph[(size_t)q * nb + k] = std::polar(1.0, -2 * PI * DL[(size_t)q] * fftfreq(bins[k], n, fs));
    }, cancel);
    const int KB = 16;
    parallel_for((nb + KB - 1) / KB, [&](int64_t c0, int64_t c1) {
        std::vector<cd> Q((size_t)nA * KB);
        for (int64_t cb = c0; cb < c1; ++cb) {
            int k0 = (int)cb * KB, m = std::min(KB, nb - k0);
            for (int i = 0; i < N; ++i) {
                std::fill(Q.begin(), Q.end(), cd(0));
                for (int j = 0; j < N; ++j) {
                    const cd* sp = spec + ((size_t)i * N + j) * n;
                    for (int a = 0; a < nA; ++a) {
                        const cd* pj = ph.data() + ((size_t)a * N + j) * nb + k0;
                        cd* qa = Q.data() + (size_t)a * KB;
                        for (int k = 0; k < m; ++k) qa[k] += sp[bins[k0 + k]] * pj[k];
                    }
                }
                for (int a = 0; a < nA; ++a) {
                    const cd* pi = ph.data() + ((size_t)a * N + i) * nb + k0;
                    for (int k = 0; k < m; ++k) Y[(size_t)a * nb + k0 + k] += pi[k] * Q[(size_t)a * KB + k];
                }
            }
        }
    }, cancel);
    img.assign((size_t)nA * ns, cd(0));
    cd back = std::polar(1.0, -th);
    parallel_for(nA, [&](int64_t a0, int64_t a1) {
        std::vector<cd> asc(n);
        for (int64_t a = a0; a < a1; ++a) {
            std::fill(asc.begin(), asc.end(), cd(0));
            for (int k = 0; k < nb; ++k) asc[bins[k]] = Y[(size_t)a * nb + k];
            fft(asc.data(), n, true);
            for (cd& v : asc) v /= n;
            for (int s = 0; s < ns; ++s) img[(size_t)a * ns + s] = interp1(asc.data(), n, 2 * tt[(size_t)a * ns + s] * fs - s0, back, th);
        }
    }, cancel);
}

void sscan_grid(const std::vector<cd>& img, const std::vector<double>& angles, const std::vector<double>& zs, const Setup& S,
                const std::vector<double>& xg, const std::vector<double>& zg, int wave, std::vector<cd>& out, CancelFlag cancel) {
    int nA = (int)angles.size(), ns = (int)zs.size(), nx = (int)xg.size(), nz = (int)zg.size();
    double kap = S.wedge_on ? S.wedge.cl / S.part.c(wave) : 0.0, h = S.probe.height, xc = S.probe.xc;   // 接触式 κ = 0、h = 0
    double ta = angles[0] * (PI / 180.0), tb = angles[nA - 1] * (PI / 180.0);
    if (kap * std::max(std::fabs(std::sin(ta)), std::fabs(std::sin(tb))) >= 1)   // 同 Python sscan_grid：扇区两端都查
        throw Error("扇扫角度 " + std::to_string(angles[0]) + "°–" + std::to_string(angles[nA - 1]) + "° 超过楔块内的临界角");
    double da = angles[1] - angles[0], dz = zs[1] - zs[0];
    const double nan = std::numeric_limits<double>::quiet_NaN();
    out.assign((size_t)nx * nz, cd(nan, nan));
    auto g = [&](double t, double X, double Z) {
        double s = kap * std::sin(t);
        return xc + h * s / std::sqrt(1 - s * s) + Z * std::tan(t) - X;
    };
    parallel_for(nz, [&](int64_t r0, int64_t r1) {
        for (int64_t iz = r0; iz < r1; ++iz) {
            double Z = zg[(size_t)iz], v = (Z - zs[0]) / dz;
            if (!(v >= 0 && v <= ns - 1)) continue;
            int j = std::min((int)std::floor(v), ns - 2);
            double fv = v - j;
            for (int ix = 0; ix < nx; ++ix) {
                double X = xg[ix];
                if (!(g(ta, X, Z) <= 0 && g(tb, X, Z) >= 0)) continue;   // 扇区外
                // g 在 [θa, θb] 内单调增：有界牛顿 + 二分，收敛到浮点精度（与 60 次二分的中点相同到 ~1e-16 rad）
                double lo = ta, hi = tb, t = 0.5 * (ta + tb);
                for (int it = 0; it < 100; ++it) {
                    double s = kap * std::sin(t), c2 = 1 - s * s, gv = g(t, X, Z);
                    if (gv > 0) hi = t;
                    else lo = t;
                    double dg = h * kap * std::cos(t) / (c2 * std::sqrt(c2)) + Z / (std::cos(t) * std::cos(t));
                    double tn = t - gv / dg;
                    if (!(tn > lo && tn < hi)) tn = 0.5 * (lo + hi);
                    if (std::fabs(tn - t) <= 1e-16 * std::max(1.0, std::fabs(t)) || hi - lo <= 1e-16) {
                        t = tn;
                        break;
                    }
                    t = tn;
                }
                double u = (t * (180.0 / PI) - angles[0]) / da;
                int i = std::max(0, std::min((int)std::floor(u), nA - 2));
                double fu = u - i;
                const cd* r0p = img.data() + (size_t)i * ns;
                const cd* r1p = img.data() + (size_t)(i + 1) * ns;
                out[(size_t)iz * nx + ix] = (r0p[j] * (1 - fu) + r1p[j] * fu) * (1 - fv) + (r0p[j + 1] * (1 - fu) + r1p[j + 1] * fu) * fv;
            }
        }
    }, cancel);
}

void ascan(const cd* spec, int N, int n, double fs, const std::vector<double>& dl, std::vector<cd>& out) {
    out.assign(n, cd(0));
    parallel_for(n / 2 + 1, [&](int64_t k0, int64_t k1) {
        std::vector<cd> ph(N);
        for (int64_t k = k0; k < k1; ++k) {
            double f = fftfreq((int)k, n, fs);
            for (int i = 0; i < N; ++i) ph[i] = std::polar(1.0, -2 * PI * dl[i] * f);
            cd y = 0;
            for (int i = 0; i < N; ++i) {
                cd q = 0;
                for (int j = 0; j < N; ++j) q += spec[((size_t)i * N + j) * n + k] * ph[j];
                y += ph[i] * q;
            }
            out[(size_t)k] = y;
        }
    });
    fft(out.data(), n, true);
    for (cd& v : out) v /= n;
}

void beam_cw(const Setup& S, const std::vector<double>& xg, const std::vector<double>& zg, int wave, const std::vector<double>& dl,
             std::vector<double>& img, CancelFlag cancel) {
    const Probe& pr = S.probe;
    int N = pr.n_el, nx = (int)xg.size();
    double bs = pr.width / pr.n_seg, f0 = pr.f0;
    cd kw = S.wedge_on ? S.wedge.k(f0, L) : cd(0), kp = S.part.k(f0, wave);   // 接触式 r1 = 0，楔块波数不参与
    std::vector<cd> rot(N);
    for (int i = 0; i < N; ++i) rot[i] = std::polar(1.0, 2 * PI * f0 * dl[i]);
    img.assign((size_t)nx * zg.size(), 0.0);
    parallel_for((int64_t)nx * zg.size(), [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            double X = xg[(size_t)q % nx], Z = zg[(size_t)q / nx];
            bool up = Z <= S.T;
            V2 pt = up ? V2{X, Z} : V2{X, 2 * S.T - Z};
            Path p = up ? path1(wave) : path2(wave, wave);
            cd v = 0;
            for (int i = 0; i < N; ++i) {
                cd e = 0;
                for (int m = 0; m < pr.n_seg; ++m) e += ls_field(line_source(S, pr.segment(i, m), pt, p), bs, f0, kw, kp, kp);
                v += e * rot[i];
            }
            img[(size_t)q] = std::abs(v);
        }
    }, cancel);
}

// beam_pulse：阵元场 V_i = B_i e^{iωτ_i}，光滑的 B_i 只在 6 个频率节点上算，snapshot(t) = Σ_k B_ik g_k(t − τ_i − δ_i)
struct Pulse {
    int K = 6, N = 0, nS = 0;
    size_t P = 0;
    std::vector<cf> B;                     // [(k·N + i)·P + p]
    std::vector<double> tau;               // [i·P + p]（已加延时）
    std::vector<cd> g;                     // [k·nS + s]
    double s0 = 0, ds = 1;
};

std::shared_ptr<Pulse> beam_pulse(const Setup& S, const std::vector<double>& xg, const std::vector<double>& zg, int wave,
                                  const std::vector<double>& dl, CancelFlag cancel) {
    const Probe& pr = S.probe;
    auto P = std::make_shared<Pulse>();
    std::vector<double> fa = np_arange(0.1e6, 2 * pr.f0, 20e3), f, sp;
    for (double v : fa) {
        double s = pr.spectrum(v);
        if (std::fabs(s) > 1e-3) {
            f.push_back(v);
            sp.push_back(s);
        }
    }
    if (f.size() < 2) throw Error("声场脉冲：探头频带内频点不足");
    int K = P->K, N = pr.n_el, nx = (int)xg.size();
    std::vector<double> fk = np_linspace(f.front(), f.back(), K);
    Freq Fk;
    Fk.set(fk, S);
    P->N = N;
    P->P = (size_t)nx * zg.size();
    P->B.resize((size_t)K * N * P->P);
    P->tau.resize((size_t)N * P->P);
    double bs = pr.width / pr.n_seg;
    parallel_for((int64_t)P->P, [&](int64_t q0, int64_t q1) {
        cd acc[8];
        for (int64_t q = q0; q < q1; ++q) {
            V2 pt{xg[(size_t)q % nx], zg[(size_t)q / nx]};
            int nref = (int)std::max(0.0, std::ceil(pt.z / S.T) - 1);   // [0, T] 直射、(T, 2T] 一次：z = T 属直射（同 Python）
            for (int i = 0; i < N; ++i) {
                for (int k = 0; k < K; ++k) acc[k] = 0;
                LS ls{};
                for (int m = 0; m < pr.n_seg; ++m) {
                    ls = line_source(S, pr.segment(i, m), pt, path1(wave));
                    for (int k = 0; k < K; ++k) acc[k] += ls_field(ls, bs, Fk, k);
                }
                double t = travel_time(S, pr.element(i), pt, path1(wave));
                cd rf = 1.0;
                if (nref > 0) {                                  // r_free(d_x)^n：经 n 次同型反射
                    cd Rm[4];
                    r_free_matrix(ls.d.x, S.part, wave, Rm);
                    cd r1 = wave == L ? Rm[0] : Rm[3];
                    for (int r = 0; r < nref; ++r) rf *= r1;
                }
                for (int k = 0; k < K; ++k)
                    P->B[((size_t)k * N + i) * P->P + q] = cf(acc[k] * std::polar(1.0, -2 * PI * fk[k] * t) * rf);
                P->tau[(size_t)i * P->P + q] = t + dl[i];
            }
        }
    }, cancel);
    std::vector<double> s = np_arange(-20e-6, 20e-6, 1 / (20 * f.back()));
    P->nS = (int)s.size();
    P->s0 = s[0];
    P->ds = s[1] - s[0];
    P->g.assign((size_t)K * P->nS, cd(0));
    double hk = fk[1] - fk[0];
    parallel_for((int64_t)K * P->nS, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            int k = (int)(q / P->nS);
            double t = s[(size_t)(q % P->nS)];
            cd acc = 0;
            for (size_t m = 0; m < f.size(); ++m) {
                double hv = std::max(0.0, 1 - std::fabs(f[m] - fk[k]) / hk);
                if (hv > 0) acc += sp[m] * hv * std::polar(1.0, -2 * PI * f[m] * t);
            }
            P->g[(size_t)q] = acc;
        }
    }, cancel);
    return P;
}

void pulse_snapshot(const Pulse& P, double t, std::vector<cd>& out, CancelFlag cancel) {
    out.assign(P.P, cd(0));
    parallel_for((int64_t)P.P, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            cd acc = 0;
            for (int i = 0; i < P.N; ++i) {
                double x = (t - P.tau[(size_t)i * P.P + q] - P.s0) / P.ds;
                if (!(x >= 0 && x < P.nS - 1)) continue;
                int i0 = std::min(std::max((int)x, 0), P.nS - 2);
                double fr = x - i0;
                for (int k = 0; k < P.K; ++k) {
                    const cd* g = P.g.data() + (size_t)k * P.nS;
                    acc += cd(P.B[((size_t)k * P.N + i) * P.P + q]) * (g[i0] * (1 - fr) + g[i0 + 1] * fr);
                }
            }
            out[(size_t)q] = acc;
        }
    }, cancel);
}

}  // namespace undt
