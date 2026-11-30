// FMC 正演：Thompson-Gray / Auld 互易型测量模型（2D + 出平面修正），对应 undt.forward.simulate_fmc 与 SPEC §3、§4、§6、§7。
//   X_ij(ω) = S(ω) · Σ_缺陷 Σ_视图 (c_b/c_mode)^{3/2} · V_i^a(x_f) · V_j^b(x_f) · A_ab(e_i, −e_j; ω) · 出平面因子
#include "undt_core.h"

#include <algorithm>
#include <random>

namespace undt {

std::vector<Path> flaw_legs(int wave, bool all_modes, bool contact) {
    if (!all_modes) return {path1(wave), path2(wave, wave)};
    if (contact) return {path1(L), path2(L, L), path2(L, T)};
    return {path1(L), path1(T), path2(L, L), path2(L, T), path2(T, L), path2(T, T)};
}

// 长裂纹自动分块（SPEC §4 / forward.split_flaw）
std::vector<Block> split_flaw(const FlawGeom& g, const Setup& S, double k_max) {
    if (g.type != 2 && g.type != 3) return {whole_block(g)};        // 只有 CRACK、POLYLINE 分块
    int K = g.K1;
    double rmin = HUGE_VAL;
    for (int i = 0; i < S.probe.n_el; ++i) {
        V2 e = S.probe.element(i);
        rmin = std::min(rmin, std::hypot(e.x - g.c.x, e.z - g.c.z));
    }
    // L_max = sqrt(π r/(2k)) / 4（每块 k L_b²/r ≤ π/32）：只按 Fresnel 判据分时，块边界上线性化相位的斜率折角在非镜面方向留下假指示
    int m = std::min(64, std::min(K, std::max(1, (int)std::ceil(g.L / (std::sqrt(PI * rmin / (2 * k_max)) / 4)))));
    if (m == 1) return {whole_block(g)};
    double wsum = 0;
    for (const Facet& f : g.fac) wsum += f.w;
    std::vector<Block> out;
    for (int j = 0; j < m; ++j) {
        std::vector<int> idx;
        for (int k = 0; k < K; ++k)
            if ((long long)k * m / K == j) idx.push_back(k);
        double sw = 0, cx = 0, cz = 0;
        for (int k : idx) {
            cx += g.fac[k].w * g.fac[k].y.x;
            cz += g.fac[k].w * g.fac[k].y.z;
            sw += g.fac[k].w;
        }
        cx /= sw;
        cz /= sw;
        std::vector<Facet> fac;
        for (int face = 0; face < 2; ++face)
            for (int k : idx) {
                Facet f = g.fac[face * K + k];
                f.y = {g.fac[k].y.x - cx, g.fac[k].y.z - cz};
                fac.push_back(f);
            }
        Block b;
        b.type = g.type;
        b.c = {g.c.x + cx, g.c.z + cz};
        b.surf = make_surface(fac);
        b.surf.tip = g.tip;
        b.surf.ptd_len = wsum / 2;
        if (j == 0) b.surf.tips.push_back({{g.tips.front().first.x - cx, g.tips.front().first.z - cz}, g.tips.front().second});
        if (j == m - 1) b.surf.tips.push_back({{g.tips.back().first.x - cx, g.tips.back().first.z - cz}, g.tips.back().second});
        for (const Facet& f : fac) b.ext = std::max(b.ext, std::hypot(f.y.x, f.y.z));
        out.push_back(std::move(b));
    }
    return out;
}

// 一个块在各声路下的入射场 V[(p·N + i)·F + f]、到达方向 D[p·N + i]（取最后一个子源，同 element_fields）、
// 出平面等效距离 R[p·N + i]（已按末段声速折算到 wave 波）；经底面的声路乘粗糙度相干损耗（SPEC §7）
static void block_fields(const Setup& S, const Block& b, const std::vector<Path>& legs, int wave, const Freq& F, double rough,
                         Fields& out, CancelFlag cancel) {
    const Probe& pr = S.probe;
    const Material& part = S.part;
    int N = pr.n_el, P = (int)legs.size();
    size_t nF = F.size();
    double bs = pr.width / pr.n_seg, H = pr.elev, cw = part.c(wave);
    out.V.assign((size_t)P * N * nF, cd(0));
    out.D.assign((size_t)P * N, V2{0, 0});
    out.R.assign((size_t)P * N, 0.0);
    parallel_for((int64_t)P * N, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            int p = (int)(q / N), i = (int)(q % N);
            cd* v = out.V.data() + (size_t)q * nF;
            LS ls{};
            for (int m = 0; m < pr.n_seg; ++m) {
                ls = line_source(S, pr.segment(i, m), b.c, legs[p]);
                for (size_t k = 0; k < nF; ++k) v[k] += ls_field(ls, bs, F, k);
            }
            out.D[(size_t)q] = ls.d;
            V2 el = pr.element(i);
            if (rough > 0 && legs[p].n == 2) {
                double ca = part.c(legs[p].a), cbv = part.c(legs[p].b);
                RayB r = fermat_bounce(el.x, el.z, b.c.x, b.c.z, S.c1(legs[p].a), ca, cbv, S.T);
                for (size_t k = 0; k < nF; ++k) {
                    double u = rough * 2 * PI * F.f[k] * (r.ka / ca + r.kb / cbv);
                    v[k] *= std::exp(-0.5 * u * u);
                }
            }
            if (H > 0) out.R[(size_t)q] = oop_distance(S, el, b.c, legs[p]) * (part.c(legs[p].last()) / cw);
        }
    }, cancel);
}

// 一组 (入射波型 a, 散射波型 b) 的视图：发射声路 Pa（末字母 a）× 接收声路 Pb（末字母 b），e_i、e_s 按 (声路, 阵元) 拼接
static bool make_grp(const std::vector<Path>& legs, int a, int b, const Fields& fl, int N, Grp& g) {
    g.a = a;
    g.b = b;
    g.Pa.clear();
    g.Pb.clear();
    for (int p = 0; p < (int)legs.size(); ++p) {
        if (legs[p].last() == a) g.Pa.push_back(p);
        if (legs[p].last() == b) g.Pb.push_back(p);
    }
    if (g.Pa.empty() || g.Pb.empty()) return false;
    g.nA = (int)g.Pa.size() * N;
    g.nB = (int)g.Pb.size() * N;
    g.ei.resize(g.nA);
    g.es.resize(g.nB);
    for (size_t al = 0; al < g.Pa.size(); ++al)
        for (int i = 0; i < N; ++i) g.ei[al * N + i] = fl.D[(size_t)g.Pa[al] * N + i];
    for (size_t be = 0; be < g.Pb.size(); ++be)
        for (int j = 0; j < N; ++j) {
            V2 d = fl.D[(size_t)g.Pb[be] * N + j];
            g.es[be * N + j] = {-d.x, -d.z};
        }
    return true;
}

// 点状缺陷的出平面因子 E(Δy; R, k)：Ea[ia·F + f]，Eb[jb·F + f] 已除 H（SPEC §3）
static void point_factors(const Grp& g, const Fields& fl, double H, double dy, int N, const Freq& F, double cw, std::vector<cd>& Ea,
                          std::vector<cd>& Eb) {
    size_t nF = F.size();
    Ea.resize((size_t)g.nA * nF);
    Eb.resize((size_t)g.nB * nF);
    parallel_for(g.nA + g.nB, [&](int64_t q0, int64_t q1) {
        for (int q = (int)q0; q < q1; ++q) {
            bool isa = q < g.nA;
            int i = isa ? q : q - g.nA;
            double r = isa ? fl.R[(size_t)g.Pa[i / N] * N + i % N] : fl.R[(size_t)g.Pb[i / N] * N + i % N];
            cd* e = isa ? Ea.data() + (size_t)i * nF : Eb.data() + (size_t)i * nF;
            for (size_t k = 0; k < nF; ++k) e[k] = elevation_point(H, dy, r, 2 * PI * F.f[k] / cw) / (isa ? 1.0 : H);
        }
    }, nullptr, 8);
}

// x_ij(f) = Σ_αβ V_α,i·A[(α,i),(β,j)]·出平面因子·V_β,j；A(α, jb) 由 amp(α, jb, out) 给（行 i 固定）
template <class AmpRow>
static void contract_row(const Grp& g, const Fields& fl, int N, int i, int j, const Freq& F, const std::vector<double>& sk, bool line,
                         const std::vector<cd>& Ea, const std::vector<cd>& Eb, const AmpRow& Arow, cd* acc) {
    size_t nF = F.size();
    std::fill(acc, acc + nF, cd(0));
    for (size_t al = 0; al < g.Pa.size(); ++al)
        for (size_t be = 0; be < g.Pb.size(); ++be) {
            size_t ia = al * N + i, jb = be * N + j;
            const cd* Ap = Arow(al, jb);
            const cd* Va = fl.V.data() + ((size_t)g.Pa[al] * N + i) * nF;
            const cd* Vb = fl.V.data() + ((size_t)g.Pb[be] * N + j) * nF;
            if (line) {
                double r = 1 / std::sqrt(fl.R[(size_t)g.Pa[al] * N + i] + fl.R[(size_t)g.Pb[be] * N + j]);
                for (size_t k = 0; k < nF; ++k) acc[k] += Va[k] * Ap[k] * elev_G(sk[k] * r) * Vb[k];
            } else if (!Ea.empty()) {
                const cd* ea = Ea.data() + ia * nF;
                const cd* eb = Eb.data() + jb * nF;
                for (size_t k = 0; k < nF; ++k) acc[k] += Va[k] * Ap[k] * (ea[k] * eb[k]) * Vb[k];
            } else {
                for (size_t k = 0; k < nF; ++k) acc[k] += Va[k] * Ap[k] * Vb[k];
            }
        }
}

// 长条缺陷的最大查表参数发生在最高频与最短两条声程。越界的块整块在 CPU 用精确 Fresnel。
static bool fits_gtab(const Fields& fl, bool line, const std::vector<double>& sk) {
    if (!line) return true;
    double r = *std::min_element(fl.R.begin(), fl.R.end());
    return r > 0 && sk.back() / std::sqrt(2*r) < GTab::XMAX * (1 - 1e-12);
}

// 横通孔 / 气孔：频率系数留在 CPU；GPU 边求角向级数边收缩，CPU 回退最多暂存一个收发对的声路组合。
static void series_fmc(const Setup& S, const Block& b, const std::vector<Path>& legs, int wave, const Freq& F, double y, double rough,
                       cd* X, CancelFlag cancel, Gpu* gpu) {
    const Material& part = S.part;
    int N = S.probe.n_el;
    size_t nF = F.size();
    double H = S.probe.elev, cw = part.c(wave);
    Fields fl;
    block_fields(S, b, legs, wave, F, rough, fl, cancel);
    std::vector<double> sk(nF);
    for (size_t k = 0; k < nF; ++k) sk[k] = H * std::sqrt(2 * PI * F.f[k] / cw / PI);
    bool line = H > 0 && !b.point;
    if (!fits_gtab(fl, line, sk)) gpu = nullptr;
    size_t count = (size_t)N * N * nF;
    if (gpu) {
        gpu_begin_flaw(*gpu, X, count);
        gpu_fields(*gpu, fl, F, sk);
    }
    SdhSeries ser[2];
    bool have[2] = {false, false};
    for (int a = 0; a < 2; ++a)
        for (int bm = 0; bm < 2; ++bm) {
            if (gpu && a == T && bm == L) continue;            // GPU 的 LT 组按 Auld 互易连 TL 一起算（fmc.cu accumulate，同 Kirchhoff）
            Grp g;
            if (!make_grp(legs, a, bm, fl, N, g)) continue;
            check(cancel);
            if (!have[a]) {
                ser[a] = sdh_series(b.radius, F, part, a);
                have[a] = true;
            }
            std::vector<cd> mul;
            if (b.type == 1) {                                  // PORE：球面出平面适配 L_y（只与频率有关）
                mul.resize(nF);
                for (size_t k = 0; k < nF; ++k) {
                    double w = 2 * PI * F.f[k];
                    mul[k] = std::sqrt(2 * PI * b.radius / (w / part.c(a) + w / part.c(bm))) * cd(SQRT1_2, SQRT1_2);
                }
            }
            auto fac = sdh_factors(F, part, a, bm, mul.empty() ? nullptr : mul.data());
            std::vector<cd> Ea, Eb;
            if (H > 0 && b.point) point_factors(g, fl, H, y - b.yc, N, F, cw, Ea, Eb);
            bool symg = a == bm;
            double wb = bm != wave ? std::pow(part.c(bm) / cw, 1.5) : 1.0;
            if (gpu) {
                gpu_series_fmc(*gpu, g, N, wb, line, Ea, Eb, ser[a], fac, cancel);
                continue;
            }
            const auto& ser_a = ser[a];
            const cd* co = (symg ? ser_a.same : ser_a.conv).data();
            parallel_for(N, [&](int64_t i0, int64_t i1) {
                std::vector<double> trig(ser_a.Nmax);
                std::vector<cd> acc(nF), A(g.Pa.size() * g.Pb.size() * nF);
                for (int i = (int)i0; i < i1; ++i) {
                    for (int j = symg ? i : 0; j < N; ++j) {
                        size_t q = (size_t)i * N + j;
                        auto row = [&](size_t al, size_t jb) { return A.data() + (al * g.Pb.size() + jb / N) * nF; };
                        for (size_t al = 0; al < g.Pa.size(); ++al)
                            for (size_t be = 0; be < g.Pb.size(); ++be) {
                                size_t jb = be * N + j;
                                sdh_one(g.ei[al * N + i], g.es[jb], symg, co, ser_a.Nmax, ser_a.Nf.data(), fac, trig.data(), row(al, jb));
                            }
                        contract_row(g, fl, N, i, j, F, sk, line, Ea, Eb, row, acc.data());
                        cd* x = X + (size_t)q * nF;
                        for (size_t k = 0; k < nF; ++k) x[k] += wb * acc[k];
                        if (symg && j != i) {
                            cd* x2 = X + ((size_t)j * N + i) * nF;
                            for (size_t k = 0; k < nF; ++k) x2[k] += wb * acc[k];
                        }
                    }
                }
            }, cancel);
        }
    if (gpu) gpu_end_flaw(*gpu, X, count);
}

// 面元型缺陷（Kirchhoff）：一个缺陷的全部块一次并行。任务 = (组, 发射阵元 i)，在任务里现算本行要用的幅值
// A[(α,i), (β,j)]（同型组 (R + Rᵀ)/2 + PTD，只算 j ≥ i），收缩后写本组输出的第 i 行，没有十几 MB 的中间表，也没有写冲突。
// TL 组按互易 X^TL_ij = X^LT_ji（A_TL(ia, jb) = (c_T/c_L)^{3/2} A_LT(jb, ia)，与两组权重的比正好抵消）。
static void kirch_fmc(const Setup& S, const std::vector<Block>& blocks, const std::vector<Path>& legs, int wave, const Freq& F,
                      double y, double rough, cd* X, CancelFlag cancel, Gpu* gpu) {
    const Material& part = S.part;
    int N = S.probe.n_el, nb = (int)blocks.size();
    size_t nF = F.size(), NN2 = (size_t)N * N * nF;
    double H = S.probe.elev, cw = part.c(wave);
    thread_local std::vector<Fields> tlF;                      // 常驻（lambda 经引用拿调用线程的这一份）
    std::vector<Fields>& fl = tlF;
    fl.resize(nb);
    for (int q = 0; q < nb; ++q) block_fields(S, blocks[q], legs, wave, F, rough, fl[q], cancel);
    const int GA[3] = {L, L, T}, GB[3] = {L, T, T};           // 组 0 = LL，1 = LT（含 TL），2 = TT
    struct BG {
        bool ok = false;
        Grp g;
        KaPre ka;
        PtdPre ptd;
        std::vector<cd> Ea, Eb;
    };
    std::vector<BG> bg((size_t)nb * 3);
    bool any[3] = {false, false, false};
    for (int q = 0; q < nb * 3; ++q) any[q % 3] |= make_grp(legs, GA[q % 3], GB[q % 3], fl[q / 3], N, bg[q].g);
    parallel_for((int64_t)nb * 3, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            BG& G = bg[(size_t)q];
            const Block& b = blocks[(size_t)q / 3];
            int gi = (int)(q % 3);
            if (G.g.Pa.empty() || G.g.Pb.empty()) continue;
            G.ka = ka_pre(b.surf, G.g.ei.data(), G.g.nA, G.g.es.data(), G.g.nB, F, part, GA[gi], GB[gi]);
            if (gi != 1 && b.surf.tip && !b.surf.tips.empty()) G.ptd = ptd_pre(b.surf, F, part.c(GA[gi]));
            if (H > 0 && b.point) point_factors(G.g, fl[(size_t)q / 3], H, y - b.yc, N, F, cw, G.Ea, G.Eb);
            G.ok = true;
        }
    }, cancel);
    std::vector<double> sk(nF);
    for (size_t k = 0; k < nF; ++k) sk[k] = H * std::sqrt(2 * PI * F.f[k] / cw / PI);
    bool line = H > 0 && !blocks[0].point;
    if (gpu) {
        bool started = false, cpu = false;
        for (int q = 0; q < nb; ++q) {
            if (!fits_gtab(fl[q], line, sk)) { cpu = true; continue; }
            if (!started) { gpu_begin_flaw(*gpu, X, NN2); started = true; }
            gpu_fields(*gpu, fl[q], F, sk);
            for (int gi = 0; gi < 3; ++gi) {
                BG& G = bg[(size_t)q * 3 + gi];
                if (!G.ok) continue;
                double wb = std::pow(part.c(GB[gi]) / cw, 1.5);
                gpu_kirch_fmc(*gpu, G.g, N, wb, line, G.Ea, G.Eb, G.ka, G.ptd, cancel);
                G.ok = false;
            }
        }
        if (started) gpu_end_flaw(*gpu, X, NN2);
        if (!cpu) return;
    }
    thread_local std::vector<cd> tlU[3];
    std::vector<cd>* U[3] = {&tlU[0], &tlU[1], &tlU[2]};
    for (int gi = 0; gi < 3; ++gi)
        if (any[gi]) U[gi]->assign(NN2, cd(0));
    parallel_for((int64_t)3 * N, [&](int64_t t0, int64_t t1) {
        thread_local std::vector<cd> Ar, tmp, acc;             // 各工人线程常驻（几百 KB 的块每次新分配会整块缺页）
        tmp.resize(nF);
        acc.resize(nF);
        for (int64_t t = t0; t < t1; ++t) {
            int gi = (int)(t / N), i = (int)(t % N);
            if (!any[gi]) continue;
            bool sym = gi != 1;
            double wb = GB[gi] != wave ? std::pow(part.c(GB[gi]) / cw, 1.5) : 1.0;
            cd* Urow = U[gi]->data() + (size_t)i * N * nF;
            for (int q = 0; q < nb; ++q) {
                const BG& G = bg[(size_t)q * 3 + gi];
                if (!G.ok) continue;
                const Grp& g = G.g;
                const Block& b = blocks[q];
                int nB = g.nB;
                Ar.resize(g.Pa.size() * nB * nF);
                for (size_t al = 0; al < g.Pa.size(); ++al) {
                    int ia = (int)al * N + i;
                    for (int jb = 0; jb < nB; ++jb) {
                        if (sym && jb % N < i) continue;
                        cd* o = Ar.data() + (al * nB + jb) * nF;
                        ka_one(G.ka, ia, jb, F, o);
                        if (sym) {
                            ka_one(G.ka, jb, ia, F, tmp.data());
                            for (size_t k = 0; k < nF; ++k) o[k] = 0.5 * (o[k] + tmp[k]);
                            if (!G.ptd.pre.empty()) ptd_one(b.surf, G.ptd, g.ei[ia], g.es[jb], F, o);
                        }
                    }
                }
                auto row = [&](size_t al, size_t jb) { return Ar.data() + (al * nB + jb) * nF; };
                for (int j = sym ? i : 0; j < N; ++j) {
                    contract_row(g, fl[q], N, i, j, F, sk, line, G.Ea, G.Eb, row, acc.data());
                    cd* u = Urow + (size_t)j * nF;
                    for (size_t k = 0; k < nF; ++k) u[k] += wb * acc[k];
                }
            }
        }
    }, cancel);
    parallel_for((int64_t)N * N, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            int i = (int)(q / N), j = (int)(q % N), lo = std::min(i, j), hi = std::max(i, j);
            cd* x = X + (size_t)q * nF;
            for (int gi = 0; gi < 3; ++gi) {
                if (!any[gi]) continue;
                if (gi == 1) {
                    const cd* u1 = U[1]->data() + (size_t)q * nF;
                    const cd* u2 = U[1]->data() + ((size_t)j * N + i) * nF;
                    for (size_t k = 0; k < nF; ++k) x[k] += u1[k] + u2[k];
                } else {
                    const cd* u = U[gi]->data() + ((size_t)lo * N + hi) * nF;
                    for (size_t k = 0; k < nF; ++k) x[k] += u[k];
                }
            }
        }
    }, cancel);
}

// 一个缺陷（分块后的全部块）的 FMC 贡献，累加到 X。视图 = legs × legs（engine.flaw_views），同 (入射, 散射) 波型的视图合并成一组
void flaw_fmc(const Setup& S, const std::vector<Block>& blocks, const std::vector<Path>& legs, int wave, const Freq& F, double y,
              double rough, cd* X, CancelFlag cancel, Gpu* gpu) {
    if (blocks.empty()) return;
    if (blocks[0].type == 0 || blocks[0].type == 1) {
        for (const Block& b : blocks) series_fmc(S, b, legs, wave, F, y, rough, X, cancel, gpu);
        return;
    }
    kirch_fmc(S, blocks, legs, wave, F, y, rough, X, cancel, gpu);
}

// _backwall：底面 z = T 镜面直接回波，对反射点驻相的闭式（与缺陷同一测量模型）
void backwall_fmc(const Setup& S, const Freq& F, int wave, double rough, const std::vector<std::pair<int, int>>& combos, cd* X,
                  CancelFlag cancel) {
    const Probe& pr = S.probe;
    const Material& part = S.part;
    int N = pr.n_el;
    size_t nF = F.size();
    double bs = pr.width / pr.n_seg, c1 = S.wedge_on ? S.wedge.cl : part.cl, cw = part.c(wave), H = pr.elev;
    V2 nrm = pr.normal();
    parallel_for((int64_t)N * N, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            int i = (int)(q / N), j = (int)(q % N);
            cd* x = X + (size_t)q * nF;
            for (auto cb_ : combos) {
                int a = cb_.first, b = cb_.second;
                double ca = part.c(a), cb = part.c(b), wgt = b != wave ? std::pow(cb / cw, 1.5) : 1.0;
                for (int ms = 0; ms < pr.n_seg; ++ms)
                    for (int mr = 0; mr < pr.n_seg; ++mr) {
                        V2 s = pr.segment(i, ms), r = pr.segment(j, mr);
                        RayB ray = fermat_bounce(s.x, s.z + r.z, r.x, 0.0, c1, ca, cb, S.T);
                        double s1 = ray.s1, cs1 = ray.k1;
                        cd ta, tb;
                        if (!S.wedge_on) {
                            ta = tb = pr.mp ? contact_directivity(ray.sa, part) : 1.0;
                        } else {
                            cd tp, ts, rr;
                            t_fluid_solid(s1, S.wedge, part, tp, ts, rr);
                            ta = a == T ? ts : tp;
                            t_fluid_solid(-s1, S.wedge, part, tp, ts, rr);
                            tb = b == T ? ts : tp;
                        }
                        cd Rm[4];
                        r_free_matrix(ray.sa, part, a, Rm);
                        double Dd = ray.r1 + cs1 * cs1 / c1 * (ca * ray.ra / (ray.ka * ray.ka) + cb * ray.rb / (ray.kb * ray.kb));
                        cd base = ta * tb * Rm[a * 2 + b] * ray.kb / cs1 * std::sqrt(c1 / cb) / std::sqrt(Dd) * wgt;
                        double Dy = (c1 * ray.r1 + ca * ray.ra + cb * ray.rb) / cw;
                        for (size_t k = 0; k < nF; ++k) {
                            double f = F.f[k], k1 = 2 * PI * f / c1;
                            double g = k1 / (2 * PI) * bs * bs * np_sinc(k1 * bs * (s1 * nrm.z - cs1 * nrm.x) / (2 * PI)) *
                                       np_sinc(k1 * bs * (-s1 * nrm.z - cs1 * nrm.x) / (2 * PI));
                            cd ph = (S.wedge_on ? F.kw[k] * ray.r1 : cd(0)) + F.kp(a, k) * ray.ra + F.kp(b, k) * ray.rb;
                            double u = rough * 2 * PI * f * (ray.ka / ca + ray.kb / cb);
                            cd v = cd(0, -g) * base * std::exp(cd(-ph.imag(), ph.real())) * std::exp(-0.5 * u * u);
                            if (H > 0) v *= elevation_factor(H, Dy, 2 * PI * f / cw);
                            x[k] += v;
                        }
                    }
            }
        }
    }, cancel);
}

// ---------------- 晶粒散斑（SPEC §6、§10.5）：工件三维瓦片（x 10 mm、y 4 mm、z 10 mm）里的固定晶粒，截面上按 w_y·w_x 加权 ----------------
Grains section_grains(const Setup& S, int wave, double eta, double gx0, double gx1, double y, double z_lo, double z_hi) {
    Grains G;
    if (!(eta > 0)) return G;
    const double TX = 10e-3, TY = 4e-3, TZ = 10e-3, Ly = 2e-3, W = 5e-3;
    double lam = S.part.c(wave) / S.part.f_ref, rho3 = 4 / (lam * lam * 2 * Ly), sigma = std::sqrt(eta / (rho3 * 0.75 * Ly));
    long long kx0 = (long long)std::floor(gx0 / TX), kx1 = (long long)std::floor(gx1 / TX);
    long long ky0 = (long long)std::floor((y - Ly) / TY), ky1 = (long long)std::floor((y + Ly) / TY);
    long long kz0 = (long long)std::floor(z_lo / TZ), kz1 = (long long)std::floor(z_hi / TZ);
    for (long long kx = kx0; kx <= kx1; ++kx)
        for (long long ky = ky0; ky <= ky1; ++ky)
            for (long long kz = kz0; kz <= kz1; ++kz) {
                std::seed_seq seq{(uint32_t)kx, (uint32_t)((uint64_t)kx >> 32), (uint32_t)ky, (uint32_t)((uint64_t)ky >> 32),
                                  (uint32_t)kz, (uint32_t)((uint64_t)kz >> 32), 0x5eedu};
                std::mt19937_64 rng(seq);                          // 种子只由瓦片号决定：与探头、网格、截面取整无关
                std::poisson_distribution<long long> pois(rho3 * TX * TY * TZ);
                std::uniform_real_distribution<double> U(0.0, 1.0);
                std::normal_distribution<double> Nn(0.0, 1.0);
                long long n = pois(rng);
                for (long long g = 0; g < n; ++g) {
                    double x = (kx + U(rng)) * TX, yg = (ky + U(rng)) * TY, z = (kz + U(rng)) * TZ, s = Nn(rng) * sigma;
                    double dy = yg - y;
                    if (x < gx0 || x > gx1 || !(std::fabs(dy) < Ly) || z < z_lo || z > z_hi) continue;
                    double wy = std::cos(PI * dy / (2 * Ly));
                    double wx = 1;
                    if (x < gx0 + W) wx = std::sin(PI / 2 * (x - gx0) / W);
                    else if (x > gx1 - W) wx = std::sin(PI / 2 * (gx1 - x) / W);
                    G.pos.push_back({x, z});
                    G.amp.push_back(wy * wy * wx * wx * s);
                }
            }
    return G;
}

// 相对探头（x_center = 0）网格上各视图的 τ、B = V·e^{−iωτ}（K 个频率节点）、平均出平面距离，以及非相干 2.5D 因子的对数 R 表。
// 按网格点连续存放（[p][i][q]）：插值时一个晶粒的 4 个角点各是一段连续内存。散斑只比统计量，表用 float。
struct GrainTab {
    double lo[2], hi[2];
    std::vector<double> gx, gz;
    std::vector<std::vector<float>> tau, Rm;   // tau[v][p·N + i]
    std::vector<std::vector<cf>> B;            // B[v][(p·N + i)·K + q]
    double lr0 = 0, dlr = 1;
    std::vector<double> ne;                    // [q·NN + node]
};
static const int NN = 48;
static const int KN = 6;                       // 频率节点数（_grains_fast 的 n_nodes）

// elevation_noise_factor：sqrt(∫|E(y;R)|⁴dy / H)，E 为阵元长度方向的 Fresnel 衍射因子（n_y = 2001 梯形积分）
static void noise_factor(double H, double R, const std::vector<double>& k, double* out) {
    double kmin = *std::min_element(k.begin(), k.end());
    double half = H / 2 + 4 * PI * R / (kmin * H) + 4 * std::sqrt(PI * R / kmin);
    std::vector<double> y = np_linspace(-half, half, 2001);
    for (size_t q = 0; q < k.size(); ++q) {
        double s = std::sqrt(k[q] / (PI * R)), acc = 0, prev = 0;
        for (size_t n = 0; n < y.size(); ++n) {
            double S1, C1, S2, C2;
            fresnel((H / 2 - y[n]) * s, S1, C1);
            fresnel((-H / 2 - y[n]) * s, S2, C2);
            double e2 = ((C1 - C2) * (C1 - C2) + (S1 - S2) * (S1 - S2)) / 2, v = e2 * e2;
            if (n) acc += (y[n] - y[n - 1]) * (v + prev) / 2;
            prev = v;
        }
        out[q] = std::sqrt(acc / H);
    }
}

static std::shared_ptr<GrainTab> build_grain_tab(const Setup& base, int wave, const std::vector<double>& fk, double lo[2], double hi[2],
                                                 double h, CancelFlag cancel) {
    auto tb = std::make_shared<GrainTab>();
    for (int d = 0; d < 2; ++d) {
        tb->lo[d] = lo[d];
        tb->hi[d] = hi[d];
    }
    tb->gx = np_arange(lo[0], hi[0] + h, h);
    tb->gz = np_arange(lo[1], hi[1] + h, h);
    size_t ngz = tb->gz.size(), Pg = tb->gx.size() * ngz;
    const Probe& pr = base.probe;
    int N = pr.n_el, K = KN;
    double bs = pr.width / pr.n_seg;
    Freq Fk;
    Fk.set(fk, base);
    Path views[2] = {path1(wave), path2(wave, wave)};
    tb->tau.resize(2);                         // 逐个就地分配：assign(2, 临时数组) 会多一份临时拷贝，峰值多一半
    tb->Rm.resize(2);
    tb->B.resize(2);
    for (int v = 0; v < 2; ++v) {
        tb->tau[v].resize((size_t)N * Pg);
        tb->Rm[v].assign(Pg, 0.0f);
        tb->B[v].resize((size_t)K * N * Pg);
    }
    for (int v = 0; v < 2; ++v)
        parallel_for((int64_t)Pg, [&](int64_t p0, int64_t p1) {
            for (int64_t p = p0; p < p1; ++p) {
                V2 pt{tb->gx[(size_t)p / ngz], tb->gz[(size_t)p % ngz]};
                double rsum = 0;
                cd acc[KN];
                for (int i = 0; i < N; ++i) {
                    V2 el = pr.element(i);
                    double t = travel_time(base, el, pt, views[v]);
                    tb->tau[v][(size_t)p * N + i] = (float)t;
                    if (pr.elev > 0) rsum += oop_distance(base, el, pt, views[v]);
                    for (int q = 0; q < K; ++q) acc[q] = 0;
                    for (int m = 0; m < pr.n_seg; ++m) {
                        LS ls = line_source(base, pr.segment(i, m), pt, views[v]);
                        for (int q = 0; q < K; ++q) acc[q] += ls_field(ls, bs, Fk, q);
                    }
                    for (int q = 0; q < K; ++q)
                        tb->B[v][((size_t)p * N + i) * K + q] = cf(acc[q] * std::polar(1.0, -2 * PI * fk[q] * t));
                }
                tb->Rm[v][(size_t)p] = (float)(rsum / N);
            }
        }, cancel);
    if (pr.elev > 0) {
        double rmin = HUGE_VAL, rmax = 0;
        for (int v = 0; v < 2; ++v)
            for (float r : tb->Rm[v]) {
                rmin = std::min(rmin, (double)r);
                rmax = std::max(rmax, (double)r);
            }
        tb->lr0 = std::log(rmin);
        tb->dlr = (std::log(rmax * 1.0001) - tb->lr0) / (NN - 1);
        std::vector<double> k(K);
        for (int q = 0; q < K; ++q) k[q] = 2 * PI * fk[q] / base.part.c(wave);
        tb->ne.assign((size_t)K * NN, 0.0);
        parallel_for(NN, [&](int64_t n0, int64_t n1) {
            std::vector<double> o(K);
            for (int64_t n = n0; n < n1; ++n) {
                noise_factor(pr.elev, std::exp(tb->lr0 + n * tb->dlr), k, o.data());
                for (int q = 0; q < K; ++q) tb->ne[(size_t)q * NN + n] = o[q];
            }
        }, cancel);
    }
    return tb;
}

// _grains_fast：网格插值 τ、B + 基带时域 splat（帽核）+ FFT，代价与频点数无关
static double tab_bytes(const GrainTab& t) {
    double b = 0;
    for (int v = 0; v < 2; ++v) b += 4.0 * (t.tau[v].size() + t.Rm[v].size()) + 8.0 * t.B[v].size();
    return b;
}

double grain_cache_bytes(const GrainCache& cache) {
    double b = 0;
    for (const auto& e : cache.tabs)
        if (e.second) b += tab_bytes(*e.second);
    return b;
}

void grains_fmc(const Setup& S, int wave, const Grains& Gr, const Freq& F, double fs, int n_t, double h, GrainCache& cache, cd* X,
                CancelFlag cancel, Gpu* gpu) {
    size_t G = Gr.pos.size(), nF = F.size();
    if (!G || !nF) return;
    const Probe& pr = S.probe;
    const int N = pr.n_el, K = KN;
    std::vector<double> fk = np_linspace(F.f[0], F.f[nF - 1], K);
    Setup base = S;
    base.probe.xc = 0;
    // 相对探头坐标：平板 + 均匀材料下探头平移 Δx 等于晶粒平移 −Δx
    double lo[2] = {HUGE_VAL, HUGE_VAL}, hi[2] = {-HUGE_VAL, -HUGE_VAL};
    for (size_t g = 0; g < G; ++g) {
        double rx = Gr.pos[g].x - pr.xc, rz = Gr.pos[g].z;
        lo[0] = std::min(lo[0], rx);
        lo[1] = std::min(lo[1], rz);
        hi[0] = std::max(hi[0], rx);
        hi[1] = std::max(hi[1], rz);
    }
    for (int d = 0; d < 2; ++d) {
        lo[d] -= h;
        hi[d] += h;
    }
    std::vector<double> key = {pr.pitch, pr.width, pr.f0, pr.bw, pr.wedge_deg, pr.height, pr.elev, (double)pr.n_el, (double)pr.n_seg,
                               (double)pr.mp, (double)S.wedge_on, S.wedge.rho, S.wedge.cl, S.wedge.att_l, S.wedge.f_ref,
                               S.wedge.att_n, (double)S.wedge.disp, S.part.rho, S.part.cl, S.part.ct, S.part.att_l, S.part.att_t,
                               S.part.f_ref, S.part.att_n, (double)S.part.disp, S.T, (double)wave, h};
    key.insert(key.end(), fk.begin(), fk.end());
    std::shared_ptr<GrainTab> tab;
    size_t slot = cache.tabs.size();
    for (size_t s = 0; s < cache.tabs.size(); ++s)
        if (cache.tabs[s].first == key) {
            tab = cache.tabs[s].second;
            slot = s;
        }
    if (!tab || lo[0] < tab->lo[0] || lo[1] < tab->lo[1] || hi[0] > tab->hi[0] || hi[1] > tab->hi[1]) {
        if (tab)
            for (int d = 0; d < 2; ++d) {
                lo[d] = std::min(lo[d], tab->lo[d]);
                hi[d] = std::max(hi[d], tab->hi[d]);
            }
        lo[0] -= 20e-3;                                        // 横向多留 20 mm、纵向 1 mm：拖探头、换截面时不必重算
        lo[1] -= 1e-3;
        hi[0] += 20e-3;
        hi[1] += 1e-3;
        // shortcut: 晶粒表合计限 1 GB（大厚度工件一张表就几百 MB）：超了先丢掉别的表，之后切回那些场景要重建
        double need = ((hi[0] - lo[0]) / h + 2) * ((hi[1] - lo[1]) / h + 2) * (N * (2 * 4 + 2 * K * 8) + 2 * 4), have = 0;
        for (auto& e : cache.tabs)
            if (e.first != key && e.second) have += tab_bytes(*e.second);   // 建表时被取消的槽是空的
        if (have + need > (double)(1u << 30)) {
            cache.tabs.erase(std::remove_if(cache.tabs.begin(), cache.tabs.end(), [&](const auto& e) { return e.first != key; }),
                             cache.tabs.end());
            slot = 0;
        }
        tab.reset();                                           // 先放掉旧表再建新表：峰值内存不叠两张
        if (slot < cache.tabs.size()) cache.tabs[slot].second.reset();
        tab = build_grain_tab(base, wave, fk, lo, hi, h, cancel);
        if (slot < cache.tabs.size()) cache.tabs[slot].second = tab;
        else cache.tabs.push_back({key, tab});
    }
    const GrainTab& tb = *tab;
    size_t ngz = tb.gz.size(), ngx = tb.gx.size();
    // 基带 splat 参数（P 为 FMC 周期，取模与频域正演的循环混叠一致）
    double Pd = n_t / fs, fmean = 0;
    for (double f : F.f) fmean += f;
    fmean /= (double)nF;
    double kc = round_half_even(fmean * Pd), fc = kc / Pd;
    int M = next_fast_len((int)std::ceil(6 * std::max(F.f[nF - 1] - fc, fc - F.f[0]) * Pd) + 2);
    double dtu = Pd / M;
    std::vector<int> bins(nF);
    std::vector<double> wk(nF * K);
    for (size_t k = 0; k < nF; ++k) {
        long long b = (long long)std::nearbyint(F.f[k] * Pd) - (long long)kc;
        bins[k] = (int)(((b % M) + M) % M);
        double sc = np_sinc((F.f[k] - fc) * dtu);
        for (int q = 0; q < K; ++q) wk[k * K + q] = std::max(0.0, 1 - std::fabs(F.f[k] - fk[q]) / (fk[1] - fk[0])) / (sc * sc);
    }
    // 插值到晶粒（网格外按边上的格子线性外推，同 forward._bilinear）：ta[v][i·G + g]（以 dtu 为单位），
    // Bp[v][(i·G + g)·K + q] = B·e^{+2πi fc τ}（e^{2πi fc (τa+τb)} 可分离），W[ab][g·K + q] = (f_q/f_ref)^{3/2}·amp·非相干 2.5D 因子
    auto& ta = cache.ta;
    auto& Bp = cache.Bp;
    auto& Wt = cache.W;
    ta.resize(2);
    Bp.resize(2);
    Wt.resize(4);
    for (int v = 0; v < 2; ++v) {
        ta[v].resize((size_t)N * G);
        Bp[v].resize((size_t)N * G * K);
    }
    for (int ab = 0; ab < 4; ++ab) Wt[ab].resize(G * K);
    double wq[KN];
    for (int q = 0; q < K; ++q) wq[q] = std::pow(fk[q] / S.part.f_ref, 1.5);
    parallel_for((int64_t)G, [&](int64_t g0, int64_t g1) {
        for (int64_t g = g0; g < g1; ++g) {
            double ux = (Gr.pos[g].x - pr.xc - tb.gx[0]) / h, uz = (Gr.pos[g].z - tb.gz[0]) / h;
            long long ix = std::min(std::max((long long)ux, 0LL), (long long)ngx - 2);
            long long iz = std::min(std::max((long long)uz, 0LL), (long long)ngz - 2);
            double fx = ux - ix, fz = uz - iz;
            size_t c[4] = {(size_t)(ix * ngz + iz), (size_t)((ix + 1) * ngz + iz), (size_t)(ix * ngz + iz + 1),
                           (size_t)((ix + 1) * ngz + iz + 1)};
            double w[4] = {(1 - fx) * (1 - fz), fx * (1 - fz), (1 - fx) * fz, fx * fz};
            double Rg[2];
            for (int v = 0; v < 2; ++v) {
                Rg[v] = tb.Rm[v][c[0]] * w[0] + tb.Rm[v][c[1]] * w[1] + tb.Rm[v][c[2]] * w[2] + tb.Rm[v][c[3]] * w[3];
                for (int i = 0; i < N; ++i) {
                    double t = 0;
                    cd acc[KN];
                    for (int q = 0; q < K; ++q) acc[q] = 0;
                    for (int cc = 0; cc < 4; ++cc) {
                        t += tb.tau[v][c[cc] * N + i] * w[cc];
                        const cf* bq = tb.B[v].data() + (c[cc] * N + i) * K;
                        for (int q = 0; q < K; ++q) acc[q] += cd(bq[q]) * w[cc];
                    }
                    ta[v][(size_t)i * G + g] = t / dtu;
                    cd ph = std::polar(1.0, 2 * PI * fc * t);
                    for (int q = 0; q < K; ++q) Bp[v][((size_t)i * G + g) * K + q] = cf(acc[q] * ph);
                }
            }
            for (int ab = 0; ab < 4; ++ab) {
                double x = 0, fr = 0;
                int i0 = 0;
                if (pr.elev > 0) {
                    double r = 0.5 * (Rg[ab / 2] + Rg[ab % 2]);
                    x = std::min(std::max((std::log(r) - tb.lr0) / tb.dlr, 0.0), (double)NN - 1);
                    i0 = std::min((int)x, NN - 2);
                    fr = x - i0;
                }
                for (int q = 0; q < K; ++q) {
                    double ne = pr.elev > 0 ? tb.ne[(size_t)q * NN + i0] * (1 - fr) + tb.ne[(size_t)q * NN + i0 + 1] * fr : 1.0;
                    Wt[ab][(size_t)g * K + q] = (float)(wq[q] * Gr.amp[g] * ne);
                }
            }
        }
    }, cancel);
    if (gpu && gpu_splat(*gpu, N, G, K, M, ta, Bp, Wt, bins, wk, X, cancel)) return;
    // splat：X_ij = X_ji（视图组合 (a,b)、(b,a) 都在且权重对称），只算 j ≥ i。任务 = (i, 至多 4 个 j)，晶粒分块复用 Bp_a,i
    std::vector<std::pair<int, int>> tasks;
    for (int i = 0; i < N; ++i)
        for (int j = i; j < N; j += 4) tasks.push_back({i, j});
    const size_t GB = 256;
    parallel_for((int64_t)tasks.size(), [&](int64_t t0, int64_t t1) {
        thread_local std::vector<cf> s;                         // 各工人线程常驻；散斑只比统计量，累加用 float
        s.resize((size_t)4 * K * M);
        thread_local std::vector<cd> sf;
        sf.resize((size_t)M);
        for (int64_t tq = t0; tq < t1; ++tq) {
            int i = tasks[(size_t)tq].first, j0 = tasks[(size_t)tq].second, nj = std::min(4, N - j0);
            std::fill(s.begin(), s.begin() + (size_t)nj * K * M, cf(0));
            for (size_t g0 = 0; g0 < G; g0 += GB) {
                size_t g1 = std::min(G, g0 + GB);
                for (int jj = 0; jj < nj; ++jj) {
                    int j = j0 + jj;
                    cf* sj = s.data() + (size_t)jj * K * M;
                    for (int ab = 0; ab < 4; ++ab) {
                        int a = ab / 2, b = ab % 2;
                        const double* tA = ta[a].data() + (size_t)i * G;
                        const double* tB = ta[b].data() + (size_t)j * G;
                        const cf* BA = Bp[a].data() + (size_t)i * G * K;
                        const cf* BB = Bp[b].data() + (size_t)j * G * K;
                        const float* w = Wt[ab].data();
                        for (size_t g = g0; g < g1; ++g) {
                            double x = tA[g] + tB[g];
                            x -= M * std::floor(x / M);
                            int m0 = std::min((int)x, M - 1);
                            float fr = (float)(x - m0), f0 = 1 - fr;
                            int m1 = m0 + 1 < M ? m0 + 1 : 0;
                            for (int q = 0; q < K; ++q) {
                                cf c = w[g * K + q] * BA[g * K + q] * BB[g * K + q];
                                cf* sq = sj + (size_t)q * M;
                                sq[m0] += c * f0;
                                sq[m1] += c * fr;
                            }
                        }
                    }
                }
            }
            for (int jj = 0; jj < nj; ++jj) {
                int j = j0 + jj;
                cd* x1 = X + ((size_t)i * N + j) * nF;
                cd* x2 = X + ((size_t)j * N + i) * nF;
                for (int q = 0; q < K; ++q) {
                    const cf* sq = s.data() + ((size_t)jj * K + q) * M;
                    for (int m = 0; m < M; ++m) sf[m] = cd(sq[m]);
                    fft(sf.data(), M, true);                    // M·ifft = Σ c e^{+iωT}
                    for (size_t k = 0; k < nF; ++k) {
                        cd v = wk[k * K + q] * sf[bins[k]];
                        x1[k] += v;
                        if (j != i) x2[k] += v;
                    }
                }
            }
        }
    }, cancel);
}

// _wedge_reverb：一条带限随机波形 r(t)，各收发对按楔块界面镜面回波时刻 t_ij 平移、指数衰减（decay 5 µs）；rms 归一。按绝对时刻 t0 + s/fs。
// 发射点 i 走 tx 的 n_el 个（CTFM 是孔径中心，SPEC §13），接收 j 走 S.probe 的阵元
std::vector<double> wedge_reverb(const Setup& S, const Probe& tx, const std::vector<double>& fband, double fs, int n_t, uint64_t seed,
                                 double t0) {
    const Probe& pr = S.probe;
    int N = pr.n_el, A = tx.n_el, nh = n_t / 2 + 1;
    double decay = 5e-6, val = 1.0 / (n_t * (1.0 / fs));
    std::mt19937_64 rng(seed ^ 0x72657662ull);
    std::normal_distribution<double> Nn(0.0, 1.0);
    std::vector<cd> r(fband.size());
    for (size_t k = 0; k < fband.size(); ++k) {
        double re = Nn(rng), im = Nn(rng);
        r[k] = cd(re, im) * pr.spectrum(fband[k]);
    }
    int k0 = (int)std::nearbyint(fband[0] / val);
    std::vector<double> out((size_t)A * N * n_t), tij((size_t)A * N);
    for (int i = 0; i < A; ++i)
        for (int j = 0; j < N; ++j) {
            V2 a = tx.element(i), b = pr.element(j);
            tij[(size_t)i * N + j] = std::hypot(a.x - b.x, a.z + b.z) / S.wedge.cl;
        }
    parallel_for((int64_t)A * N, [&](int64_t q0, int64_t q1) {
        std::vector<cd> Z(n_t);
        for (int64_t q = q0; q < q1; ++q) {
            std::fill(Z.begin(), Z.end(), cd(0));
            double t = tij[(size_t)q] - t0;                     // 相对窗口起点 t0 的延时
            for (size_t k = 0; k < fband.size(); ++k) {
                int kk = k0 + (int)k;
                if (kk >= nh) break;
                cd z = r[k] * std::polar(1.0, -2 * PI * fband[k] * t);   // numpy e^{+iωt} 约定下延时 τ ↔ e^{−iωτ}
                Z[kk] = z;
                if (kk > 0 && kk < n_t - kk) Z[n_t - kk] = std::conj(z);
            }
            if (n_t % 2 == 0) Z[n_t / 2] = Z[n_t / 2].real();
            Z[0] = Z[0].real();
            fft(Z.data(), n_t, true);
            double* o = out.data() + (size_t)q * n_t;
            for (int s = 0; s < n_t; ++s) o[s] = Z[s].real() / n_t;
        }
    });
    double m = 0, v = 0;
    for (double x : out) m += x;
    m /= (double)out.size();
    for (double x : out) v += (x - m) * (x - m);
    double sd = std::sqrt(v / (double)out.size()) + 1e-300;
    for (int64_t q = 0; q < (int64_t)A * N; ++q)
        for (int s = 0; s < n_t; ++s) {
            double dt = t0 + s / fs - tij[(size_t)q];
            double& o = out[(size_t)q * n_t + s];
            o = dt >= 0 ? o / sd * std::exp(-dt / decay) : 0.0;
        }
    return out;
}

// 频域 → 时域：spec[band] = conj(X·S(f))，irfft。两路实信号拼成一次复 IFFT（z = x1 + i·x2）。
// 全库唯一的共轭出口：S 为复数（标定谱）时也只在这里乘一次、共轭一次
template <class S>
void to_time(const cd* X, int64_t C, const std::vector<S>& spec, int k0, int n_t, double* rf, cd* analytic_spec, CancelFlag cancel) {
    size_t nF = spec.size();
    int64_t nh = n_t / 2 + 1;
    parallel_for((C + 1) / 2, [&](int64_t p0, int64_t p1) {
        std::vector<cd> Z(n_t);
        for (int64_t p = p0; p < p1; ++p) {
            int64_t c1 = 2 * p, c2 = 2 * p + 1;
            if (analytic_spec) std::fill(analytic_spec + c1*n_t, analytic_spec + std::min(c2+1,C)*n_t, cd(0));
            std::fill(Z.begin(), Z.end(), cd(0));
            for (size_t k = 0; k < nF; ++k) {
                int64_t kk = k0 + (int64_t)k;
                if (kk >= nh) break;
                cd a = std::conj(X[c1 * nF + k] * spec[k]);
                cd b = c2 < C ? std::conj(X[c2 * nF + k] * spec[k]) : cd(0);
                if (kk == 0 || (n_t % 2 == 0 && kk == n_t / 2)) {   // DC、Nyquist 只取实部（同 numpy irfft）
                    a = a.real();
                    b = b.real();
                }
                // RF 没有时域附加项时，Hilbert 正频谱已知，省去对 RF 再做一次正向 FFT。
                if (analytic_spec) {
                    double h = kk > 0 && kk < n_t-kk ? 2.0 : 1.0;
                    analytic_spec[c1*n_t+kk] = h*a;
                    if (c2<C) analytic_spec[c2*n_t+kk] = h*b;
                }
                Z[kk] += a + cd(-b.imag(), b.real());
                if (kk > 0 && kk < n_t - kk) Z[n_t - kk] += std::conj(a) + cd(0, 1) * std::conj(b);
            }
            fft(Z.data(), n_t, true);
            double sc = 1.0 / n_t;
            double* o1 = rf + c1 * n_t;
            for (int s = 0; s < n_t; ++s) o1[s] = Z[s].real() * sc;
            if (c2 < C) {
                double* o2 = rf + c2 * n_t;
                for (int s = 0; s < n_t; ++s) o2[s] = Z[s].imag() * sc;
            }
        }
    }, cancel);
}
template void to_time(const cd*, int64_t, const std::vector<double>&, int, int, double*, cd*, CancelFlag);
template void to_time(const cd*, int64_t, const std::vector<cd>&, int, int, double*, cd*, CancelFlag);

}  // namespace undt
