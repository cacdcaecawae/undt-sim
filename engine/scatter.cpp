// 缺陷散射：弹性 Kirchhoff（等距面元段闭式求和）+ PTD 尖端衍射 + 横通孔弹性精确级数。对应 undt.scatter。
// 远场幅值 A：单位位移平面波入射时 u_s ≈ A e^{ikr}/√r，相位参考点为缺陷（块）中心；out 下标 [(a·B + b)·F + f]。
#include "undt_core.h"

#include <algorithm>

namespace undt {

// _segments：折线 → 面元中点、左法向 (−t_z, t_x)、弧长权重；每段至少 1 个点，间距 ≤ step。每段一个 run 号
void segments(const std::vector<V2>& verts, double step, bool closed, std::vector<Facet>& out, int& run) {
    std::vector<V2> v = verts;
    if (closed) v.push_back(v[0]);
    for (size_t s = 0; s + 1 < v.size(); ++s) {
        V2 p0 = v[s], p1 = v[s + 1], d{p1.x - p0.x, p1.z - p0.z};
        double Lg = std::hypot(d.x, d.z);
        int m = std::max(1, (int)std::ceil(Lg / step));
        V2 t{d.x / Lg, d.z / Lg};
        for (int k = 0; k < m; ++k) {
            double u = (k + 0.5) / m;
            out.push_back({{p0.x + u * d.x, p0.z + u * d.z}, {-t.z, t.x}, Lg / m, run});
        }
        ++run;
    }
}

Surface make_surface(const std::vector<Facet>& fac) {
    Surface s;
    for (size_t i = 0; i < fac.size();) {
        size_t j = i + 1;
        while (j < fac.size() && fac[j].run == fac[i].run) ++j;
        int m = (int)(j - i);
        Run r;
        r.y0 = fac[i].y;
        r.n = fac[i].n;
        r.w = fac[i].w;
        r.m = m;
        r.dy = m > 1 ? V2{(fac[j - 1].y.x - fac[i].y.x) / (m - 1), (fac[j - 1].y.z - fac[i].y.z) / (m - 1)} : V2{0, 0};
        s.runs.push_back(r);
        i = j;
    }
    return s;
}

Block whole_block(const FlawGeom& g) {
    Block b;
    b.type = g.type;
    b.c = g.c;
    b.radius = g.radius;
    b.yc = g.yc;
    b.point = g.point;
    if (!g.fac.empty()) {
        b.surf = make_surface(g.fac);
        b.surf.tips = g.tips;
        b.surf.tip = g.tip;
        double ws = 0;
        for (const Facet& f : g.fac) {
            ws += f.w;
            b.ext = std::max(b.ext, std::hypot(f.y.x, f.y.z));
        }
        b.surf.ptd_len = ws / 2;
    } else {
        b.ext = g.radius;
    }
    return b;
}

// Σ_{k<m} e^{ikφ} 的模部分 sin(mφ/2)/sin(φ/2)（等距段的 Dirichlet 核），φ → 0 时 → m
static inline double dirichlet(int m, double phi) {
    double s1 = std::sin(0.5 * phi);
    if (s1 == 0) return m * std::cos(0.5 * m * phi) / std::cos(0.5 * phi);
    return std::sin(0.5 * m * phi) / s1;
}

// acc[f] += M·e^{iψf}·D_m(χf)：一个等距段对所有频点的贡献。等间隔频点用相位递推（误差 ~F·1e-16，同 Python 的 _phase）
static void run_sum(cd* acc, cd M, double psi, double chi, int m, const Freq& F) {
    size_t n = F.size();
    if (F.uni) {
        cd z = std::polar(1.0, psi * F.f0), dz = std::polar(1.0, psi * F.df);
        if (m == 1) {
            for (size_t k = 0; k < n; ++k) {
                acc[k] += M * z;
                z *= dz;
            }
            return;
        }
        cd h = std::polar(1.0, 0.5 * chi * F.f0), dh = std::polar(1.0, 0.5 * chi * F.df);
        cd hm = std::polar(1.0, 0.5 * m * chi * F.f0), dhm = std::polar(1.0, 0.5 * m * chi * F.df);
        for (size_t k = 0; k < n; ++k) {
            double s1 = h.imag();
            double D = std::fabs(s1) < 1e-6 ? dirichlet(m, chi * F.f[k]) : hm.imag() / s1;
            acc[k] += M * z * D;
            z *= dz;
            h *= dh;
            hm *= dhm;
        }
        return;
    }
    for (size_t k = 0; k < n; ++k) {
        double f = F.f[k];
        acc[k] += M * std::polar(1.0, psi * f) * (m == 1 ? 1.0 : dirichlet(m, chi * f));
    }
}

// _ka_raw 与频率无关的部分：M[(a·B + b)·R + r] = w·U_a(e_i, n_r)·τ_b(n_r, e_s)（背光为 0），以及该段的相位系数（每 Hz）。
// A_ab(f) = sqrt(k_b/8π) e^{−iπ/4} Σ_r M·e^{iψf}·D_m(χf)：同一等距段内 U、τ、w 不变，相位是等比数列，
// Σ = e^{iq·y_中}·sin(mq·Δ/2)/sin(q·Δ/2)，与逐面元求和代数相等。
KaPre ka_pre(const Surface& s, const V2* ei, int A, const V2* es, int B, const Freq& F, const Material& part, int min, int mout) {
    KaPre P;
    int R = (int)s.runs.size();
    P.A = A;
    P.B = B;
    P.R = R;
    P.s = &s;
    double ca = part.c(min), cb = part.c(mout), cl = part.cl, ct = part.ct;
    std::vector<cd> Ux((size_t)A * R), Uz((size_t)A * R);
    std::vector<char> lit((size_t)A * R);
    for (int a = 0; a < A; ++a)
        for (int r = 0; r < R; ++r) {
            const Run& ru = s.runs[r];
            V2 n = ru.n, t{-n.z, n.x};
            size_t q = (size_t)a * R + r;
            lit[q] = ei[a].x * n.x + ei[a].z * n.z < 0;
            if (!lit[q]) continue;
            double sv = ei[a].x * t.x + ei[a].z * t.z;
            cd Rm[4];
            r_free_matrix(sv, part, min, Rm);
            double p = sv / ca, sp = p * cl, ss = p * ct;
            cd cp = std::sqrt(cd(1 - sp * sp, 0.0)), cs = std::sqrt(cd(1 - ss * ss, 0.0)), ux, uz;
            if (min == L) {
                ux = sp * (1.0 + Rm[0]) + Rm[1] * cs;
                uz = cp * (1.0 - Rm[0]) + Rm[1] * ss;
            } else {
                ux = cs * (Rm[3] - 1.0) + Rm[2] * sp;
                uz = ss * (1.0 + Rm[3]) - Rm[2] * cp;
            }
            Ux[q] = ux * t.x - uz * n.x;
            Uz[q] = ux * t.z - uz * n.z;
        }
    std::vector<double> tx((size_t)B * R), tz((size_t)B * R);
    for (int b = 0; b < B; ++b)
        for (int r = 0; r < R; ++r) {
            V2 n = s.runs[r].n, e = es[b];
            double cn = e.x * n.x + e.z * n.z;
            size_t q = (size_t)b * R + r;
            if (mout == L) {
                double g = 2 * (ct / cl) * (ct / cl);
                tx[q] = (1 - g) * n.x + g * e.x * cn;
                tz[q] = (1 - g) * n.z + g * e.z * cn;
            } else {
                V2 d{-e.z, e.x};
                double dn = d.x * n.x + d.z * n.z;
                tx[q] = d.x * cn + e.x * dn;
                tz[q] = d.z * cn + e.z * dn;
            }
        }
    size_t ABR = (size_t)A * B * R;
    P.M.assign(ABR, cd(0));
    P.psi.assign(ABR, 0.0);
    P.chi.assign(ABR, 0.0);
    for (int a = 0; a < A; ++a)
        for (int b = 0; b < B; ++b) {
            double qx = 2 * PI * (ei[a].x / ca - es[b].x / cb), qz = 2 * PI * (ei[a].z / ca - es[b].z / cb);
            for (int r = 0; r < R; ++r) {
                size_t ia = (size_t)a * R + r, ib = (size_t)b * R + r, q = ((size_t)a * B + b) * R + r;
                if (!lit[ia]) continue;
                const Run& ru = s.runs[r];
                P.M[q] = ru.w * (Ux[ia] * tx[ib] + Uz[ia] * tz[ib]);
                double h = 0.5 * (ru.m - 1);
                P.psi[q] = qx * (ru.y0.x + h * ru.dy.x) + qz * (ru.y0.z + h * ru.dy.z);
                P.chi[q] = qx * ru.dy.x + qz * ru.dy.z;
            }
        }
    P.pre.resize(F.size());
    for (size_t k = 0; k < F.size(); ++k) P.pre[k] = std::sqrt(2 * PI * F.f[k] / cb / (8 * PI)) * cd(SQRT1_2, -SQRT1_2);
    return P;
}

void ka_one(const KaPre& P, int a, int b, const Freq& F, cd* out) {
    size_t nF = F.size();
    std::fill(out, out + nF, cd(0));
    size_t q0 = ((size_t)a * P.B + b) * P.R;
    for (int r = 0; r < P.R; ++r) {
        cd M = P.M[q0 + r];
        if (M == cd(0)) continue;
        run_sum(out, M, P.psi[q0 + r], P.chi[q0 + r], P.s->runs[r].m, F);
    }
    for (size_t k = 0; k < nF; ++k) out[k] *= P.pre[k];
}

void ka_raw(const Surface& s, const V2* ei, int A, const V2* es, int B, const Freq& F, const Material& part, int min, int mout,
            cd* out, CancelFlag cancel) {
    KaPre P = ka_pre(s, ei, A, es, B, F, part, min, mout);
    size_t nF = F.size();
    parallel_for((int64_t)A * B, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) ka_one(P, (int)(q / B), (int)(q % B), F, out + (size_t)q * nF);
    }, cancel);
}

// ptd_fringe：精确半平面衍射系数 − 对称化 Kirchhoff 端点项（标量软边界）
PtdPre ptd_pre(const Surface& s, const Freq& F, double c_in) {
    PtdPre P;
    P.c_in = c_in;
    size_t nF = F.size();
    P.pre.resize(nF);
    P.d2.resize(nF);
    for (size_t k = 0; k < nF; ++k) {
        double kk = 2 * PI * F.f[k] / c_in;
        P.pre[k] = -std::exp(cd(0, PI / 4)) / (2 * std::sqrt(2 * PI * kk));
        P.d2[k] = 1 / (kk * s.ptd_len);
    }
    return P;
}

void ptd_one(const Surface& s, const PtdPre& P, V2 ei, V2 es, const Freq& F, cd* out) {
    auto clip = [](double v) { return std::min(1.0, std::max(-1.0, v)); };
    size_t nF = F.size();
    for (const auto& tp : s.tips) {
        V2 ye = tp.first, tin = tp.second;
        double c0 = clip(-(ei.x * tin.x + ei.z * tin.z)), c1 = clip(es.x * tin.x + es.z * tin.z);
        double s0 = std::sqrt((1 - c0) / 2), a0 = std::sqrt((1 + c0) / 2);
        double s1 = std::sqrt((1 - c1) / 2), a1 = std::sqrt((1 + c1) / 2);
        double u = a1 + s0, v = a0 + s1;
        double psi = 2 * PI / P.c_in * ((ei.x * ye.x + ei.z * ye.z) - (es.x * ye.x + es.z * ye.z));
        cd z = std::polar(1.0, psi * F.f0), dz = std::polar(1.0, psi * F.df);
        for (size_t k = 0; k < nF; ++k) {
            double D = s1 / std::sqrt(u * u + P.d2[k]) + s0 / std::sqrt(v * v + P.d2[k]);
            out[k] += P.pre[k] * D * (F.uni ? z : std::polar(1.0, psi * F.f[k]));
            z *= dz;
        }
    }
}

void ptd_add(const Surface& s, const V2* ei, int A, const V2* es, int B, const Freq& F, double c_in, cd* out, CancelFlag cancel,
             bool sym) {
    if (!s.tip || s.tips.empty()) return;
    size_t nF = F.size();
    PtdPre P = ptd_pre(s, F, c_in);
    parallel_for(A, [&](int64_t a0, int64_t a1) {
        std::vector<cd> acc(nF);
        for (int64_t a = a0; a < a1; ++a)
            for (int b = sym ? (int)a : 0; b < B; ++b) {
                std::fill(acc.begin(), acc.end(), cd(0));
                ptd_one(s, P, ei[a], es[b], F, acc.data());
                cd* o = out + ((size_t)a * B + b) * nF;
                for (size_t k = 0; k < nF; ++k) o[k] += acc[k];
                if (sym && b != a) {
                    cd* o2 = out + ((size_t)b * B + a) * nF;
                    for (size_t k = 0; k < nF; ++k) o2[k] += acc[k];
                }
            }
    }, cancel);
}

// _sdh_series：圆柱空腔分离变量系数（Pao & Mow），逐频点截断 N_f = floor(k_s a) + 20（SPEC §2），已乘 ε_n
SdhSeries sdh_series(double a, const Freq& F, const Material& part, int mode_in) {
    SdhSeries s;
    size_t nF = F.size();
    double ksmax = 0;
    s.Nf.resize(nF);
    for (size_t k = 0; k < nF; ++k) {
        double ks = 2 * PI * F.f[k] / part.ct;
        ksmax = std::max(ksmax, ks);
        s.Nf[k] = (int)std::floor(ks * a) + 20;
    }
    s.Nmax = (int)(ksmax * a) + 20;
    for (int& v : s.Nf) v = std::min(v, s.Nmax);
    s.same.assign(nF * s.Nmax, cd(0));
    s.conv.assign(nF * s.Nmax, cd(0));
    parallel_for((int64_t)nF, [&](int64_t f0, int64_t f1) {
        std::vector<double> Jp, Yp, Js, Ys;
        for (int64_t k = f0; k < f1; ++k) {
            double w = 2 * PI * F.f[k], kp = w / part.cl, ks = w / part.ct, xp = kp * a, xs = ks * a;
            int N = s.Nf[k];
            Jp.resize(N + 1);
            Yp.resize(N + 1);
            Js.resize(N + 1);
            Ys.resize(N + 1);
            bessel_jy(N, xp, Jp.data(), Yp.data());
            bessel_jy(N, xs, Js.data(), Ys.data());
            auto H = [](const std::vector<double>& J, const std::vector<double>& Y, int n) { return cd(J[n], Y[n]); };
            for (int n = 0; n < N; ++n) {
                cd Hp = H(Jp, Yp, n), Hs = H(Js, Ys, n);
                cd dHp = kp * (n == 0 ? -H(Jp, Yp, 1) : H(Jp, Yp, n - 1) - (n / xp) * Hp);
                cd dHs = ks * (n == 0 ? -H(Js, Ys, 1) : H(Js, Ys, n - 1) - (n / xs) * Hs);
                double c = -ks * ks + 2.0 * n * n / (a * a);
                cd m11 = c * Hp - 2 / a * dHp, m12 = 2.0 * n * (dHs / a - Hs / (a * a));
                cd m21 = -2.0 * n * (dHp / a - Hp / (a * a)), m22 = -c * Hs + 2 / a * dHs;
                cd det = m11 * m22 - m12 * m21, sm, cv;
                if (mode_in == L) {
                    double J = Jp[n], dJ = kp * (n == 0 ? -Jp[1] : Jp[n - 1] - (n / xp) * J);
                    double r1 = -(c * J - 2 / a * dJ), r2 = 2.0 * n * (dJ / a - J / (a * a));
                    sm = (r1 * m22 - m12 * r2) / det;
                    cv = (m11 * r2 - r1 * m21) / det;
                } else {
                    double J = Js[n], dJ = ks * (n == 0 ? -Js[1] : Js[n - 1] - (n / xs) * J);
                    double r1 = 2.0 * n * (dJ / a - J / (a * a)), r2 = c * J - 2 / a * dJ;
                    sm = (m11 * r2 + m21 * r1) / det;
                    cv = (r1 * m22 + m12 * r2) / det;
                }
                double eps = n == 0 ? 1.0 : 2.0;
                s.same[(size_t)k * s.Nmax + n] = sm * eps;
                s.conv[(size_t)k * s.Nmax + n] = cv * eps;
            }
        }
    });
    return s;
}

// SDH.amplitude：A_LL = g Σ ε A_n cos nθ，A_LT = −(k_s/k_p) g Σ ε B_n sin nθ（TT、TL 同理），g = sqrt(2/(πk_out)) e^{−iπ/4}
std::vector<cd> sdh_factors(const Freq& F, const Material& part, int min, int mout, const cd* mul) {
    bool same = min == mout;
    std::vector<cd> fac(F.size());
    for (size_t k = 0; k < F.size(); ++k) {
        double w = 2 * PI * F.f[k], kin = w / part.c(min), kout = w / part.c(mout);
        cd g = std::sqrt(2 / (PI * kout)) * cd(SQRT1_2, -SQRT1_2);
        fac[k] = (same ? g : -(kout / kin) * g) * (mul ? mul[k] : cd(1.0));
    }
    return fac;
}

void sdh_one(V2 e, V2 o, bool same, const cd* co, int Nm, const int* orders, const std::vector<cd>& fac, double* trig, cd* op) {
    size_t nF = fac.size();
    double th = std::atan2(e.x * o.z - e.z * o.x, e.x * o.x + e.z * o.z);
    cd z(std::cos(th), std::sin(th)), zn(1.0, 0.0);
    for (int n = 0; n < Nm; ++n) {
        trig[n] = same ? zn.real() : zn.imag();
        zn *= z;
    }
    for (size_t k = 0; k < nF; ++k) {
        const cd* c = co + k * Nm;
        double re = 0, im = 0;
        for (int n = 0, N = orders[k]; n < N; ++n) {
            re += c[n].real() * trig[n];
            im += c[n].imag() * trig[n];
        }
        op[k] = fac[k] * cd(re, im);
    }
}

void sdh_amp(const SdhSeries& s, const Freq& F, const Material& part, int min, int mout, const V2* ei, int A, const V2* es, int B,
             cd* out, CancelFlag cancel, const cd* mul, bool sym) {
    bool same = min == mout;
    const cd* co = (same ? s.same : s.conv).data();
    size_t nF = F.size();
    int Nm = s.Nmax;
    auto fac = sdh_factors(F, part, min, mout, mul);
    parallel_for(A, [&](int64_t a0, int64_t a1) {
        std::vector<double> trig(Nm);
        for (int64_t q = a0 * B; q < a1 * B; ++q) {
            if (sym && q % B < q / B) continue;
            cd* op = out + (size_t)q * nF;
            sdh_one(ei[q / B], es[q % B], same, co, Nm, s.Nf.data(), fac, trig.data(), op);
            if (sym && q % B != q / B) std::copy(op, op + nF, out + ((size_t)(q % B) * B + q / B) * nF);
        }
    }, cancel);
}

// 单个缺陷的远场幅值：elastic_kirchhoff 的对称化 / 互易规则 + PTD；SDH 级数；PORE = 级数 × 球面适配 L_y（SPEC §3）
void amplitude(const Block& b, const Material& part, int min, int mout, const V2* ei, int A, const V2* es, int B, const Freq& F,
               cd* out, CancelFlag cancel) {
    size_t nF = F.size();
    if (b.type == 0 || b.type == 1) {                    // UNDT_FLAW_SDH、UNDT_FLAW_PORE
        SdhSeries s = sdh_series(b.radius, F, part, min);
        sdh_amp(s, F, part, min, mout, ei, A, es, B, out, cancel);
        if (b.type == 1)
            for (size_t q = 0; q < (size_t)A * B; ++q)
                for (size_t k = 0; k < nF; ++k) {
                    double w = 2 * PI * F.f[k];
                    out[q * nF + k] *= std::sqrt(2 * PI * b.radius / (w / part.c(min) + w / part.c(mout))) * cd(SQRT1_2, SQRT1_2);
                }
        return;
    }
    std::vector<V2> mes(B), mei(A);
    for (int j = 0; j < B; ++j) mes[j] = {-es[j].x, -es[j].z};
    for (int i = 0; i < A; ++i) mei[i] = {-ei[i].x, -ei[i].z};
    if (min == mout) {
        std::vector<cd> r2((size_t)B * A * nF);
        ka_raw(b.surf, ei, A, es, B, F, part, min, mout, out, cancel);
        ka_raw(b.surf, mes.data(), B, mei.data(), A, F, part, min, mout, r2.data(), cancel);
        for (int i = 0; i < A; ++i)
            for (int j = 0; j < B; ++j) {
                cd* o = out + ((size_t)i * B + j) * nF;
                const cd* t = r2.data() + ((size_t)j * A + i) * nF;
                for (size_t k = 0; k < nF; ++k) o[k] = 0.5 * (o[k] + t[k]);
            }
        ptd_add(b.surf, ei, A, es, B, F, part.c(min), out, cancel);
    } else if (min == L) {
        ka_raw(b.surf, ei, A, es, B, F, part, L, T, out, cancel);
    } else {
        std::vector<cd> r2((size_t)B * A * nF);
        ka_raw(b.surf, mes.data(), B, mei.data(), A, F, part, L, T, r2.data(), cancel);
        double w = std::pow(part.ct / part.cl, 1.5);
        for (int i = 0; i < A; ++i)
            for (int j = 0; j < B; ++j) {
                cd* o = out + ((size_t)i * B + j) * nF;
                const cd* t = r2.data() + ((size_t)j * A + i) * nF;
                for (size_t k = 0; k < nF; ++k) o[k] = w * t[k];
            }
    }
}

}  // namespace undt
