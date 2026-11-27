"""可选的 numba 加速核。没装 numba（或设环境变量 UNDT_NO_NUMBA=1）时全部为 None，调用方回退到各自的纯 NumPy 实现。

每个核与对应的 NumPy 版做同一件事、同样的浮点运算顺序（逐元素），tests/test_kernels.py 逐一对照。
"""
import math
import os

import numpy as np

das = fermat_xi = splat = gather4 = bounce_p = None

if not os.environ.get("UNDT_NO_NUMBA"):
    try:
        from numba import njit, prange
    except ImportError:
        njit = None
    if njit is not None:

        @njit(parallel=True, cache=True)
        def das(data, fs, t_tx, t_rx, pairs, t0, th):  # noqa: F811
            """imaging._das：逐像素并行，相位校正线性插值取样 (t_tx[i] + t_rx[j] − t0)·fs（th = 2π fc/fs，见 imaging._interp）。"""
            P, n_t = t_tx.shape[1], data.shape[2]
            s = np.zeros(P, np.complex128)
            s2 = np.zeros(P)
            sg = np.zeros(P)
            back = complex(math.cos(th), -math.sin(th))
            for p in prange(P):
                acc, acc2, accs = 0j, 0.0, 0.0
                for q in range(pairs.shape[0]):
                    i, j = pairs[q, 0], pairs[q, 1]
                    x = (t_tx[i, p] + t_rx[j, p] - t0) * fs
                    if 0 <= x <= n_t - 1:                    # 闭区间：恰在末样点时 i0 = n_t − 2、fr = 1（见 imaging._interp）
                        i0 = min(int(math.floor(x)), n_t - 2)
                        fr = x - i0
                        a = (data[i, j, i0] * (1 - fr) + data[i, j, i0 + 1] * fr * back) \
                            * complex(math.cos(th * fr), math.sin(th * fr))
                        acc += a
                        acc2 += a.real * a.real + a.imag * a.imag
                        accs += np.sign(a.real)
                s[p], s2[p], sg[p] = acc, acc2, accs
            return s, s2, sg

        @njit(parallel=True, cache=True)
        def fermat_xi(xs, zs, xt, zt, c1, c2, n_iter):  # noqa: F811
            """physics.fermat 的二分：逐条声线并行，返回界面交点 x。"""
            xi = np.empty(xs.size)
            for k in prange(xs.size):
                lo, hi = min(xs[k], xt[k]), max(xs[k], xt[k])
                for _ in range(n_iter):
                    m = 0.5 * (lo + hi)
                    g = (m - xs[k]) / (c1 * math.hypot(m - xs[k], zs[k])) - (xt[k] - m) / (c2 * math.hypot(xt[k] - m, zt[k]))
                    if g > 0:
                        hi = m
                    else:
                        lo = m
                xi[k] = 0.5 * (lo + hi)
            return xi

        @njit(parallel=True, cache=True)
        def gather4(A, idx, w):  # noqa: F811
            """forward._bilinear：out[m, g] = Σ_c A[m, idx[g, c]]·w[g, c]（双线性插值的 4 个角点），A (M, P)，按行并行。"""
            M, G = A.shape[0], idx.shape[0]
            out = np.empty((M, G), A.dtype)
            for m in prange(M):
                for g in range(G):
                    out[m, g] = (A[m, idx[g, 0]] * w[g, 0] + A[m, idx[g, 1]] * w[g, 1]
                                 + A[m, idx[g, 2]] * w[g, 2] + A[m, idx[g, 3]] * w[g, 3])
            return out

        @njit(parallel=True, cache=True)
        def splat(ta, tb, Ba, Bb, w, dtu, fc, s):  # noqa: F811
            """forward._grains_fast 的基带 splat：s[q,i,j,m] += w[q,g]·Ba[q,i,g]·Bb[q,j,g]·e^{+2πi fc T}·帽核(T − m·dtu)，
            T = ta[i,g] + tb[j,g]，按周期 M 取模。按发射阵元 i 并行，各线程写不同的 s[:, i]，无竞争。"""
            K, R, N, M = s.shape
            for i in prange(R):
                for j in range(N):
                    for g in range(ta.shape[1]):
                        T = ta[i, g] + tb[j, g]
                        x = T / dtu
                        x -= M * math.floor(x / M)
                        m0 = min(int(x), M - 1)
                        fr = x - m0
                        m1 = m0 + 1 if m0 + 1 < M else 0
                        ph = complex(math.cos(2 * math.pi * fc * T), math.sin(2 * math.pi * fc * T))
                        for q in range(K):
                            c = w[q, g] * Ba[q, i, g] * Bb[q, j, g] * ph
                            s[q, i, j, m0] += c * (1 - fr)
                            s[q, i, j, m1] += c * fr

        @njit(parallel=True, cache=True)
        def bounce_p(dx, h1, hb, c1, ca, cb, thickness, n_iter):  # noqa: F811
            """转换走时表的大批声线，逐条做与 NumPy 参考相同的水平慢度二分。"""
            roots = np.empty(dx.size)
            for i in prange(dx.size):
                hi = 1 / max(c1 if h1[i] > 0 else 0.0, ca, cb if hb[i] > 0 else 0.0)
                lo = -hi
                for _ in range(n_iter):
                    p = 0.5 * (lo + hi)
                    s1, sa, sb = p*c1, p*ca, p*cb
                    x1 = h1[i] * (s1 / math.sqrt(max(1-s1*s1, 1e-300))) if h1[i] > 0 else 0.0
                    xa = thickness * (sa / math.sqrt(max(1-sa*sa, 1e-300)))
                    xb = hb[i] * (sb / math.sqrt(max(1-sb*sb, 1e-300))) if hb[i] > 0 else 0.0
                    if x1 + xa + xb > dx[i]:
                        hi = p
                    else:
                        lo = p
                roots[i] = 0.5 * (lo + hi)
            return roots
