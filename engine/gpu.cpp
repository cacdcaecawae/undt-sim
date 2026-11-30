// CUDA 后端：运行时从 System32 加载 nvcuda.dll、GetProcAddress 绑定驱动 API（不链接 cuda.lib，undt.dll 的导入表仍只有 KERNEL32），
// 内嵌 PTX（基础核与 fmc.cu 编译结果，.target sm_50）由驱动 JIT 成本机指令（RTX 40 系即 sm_89）。思路同 TPAC 的 PwGpu.cs：只要显卡驱动，
// 不用装 CUDA 工具包；驱动不认 PTX 版本号时往下改版本号再试。
// 显卡负责走时表、DAS、晶粒 splat、缺陷融合收缩（fmc.cu）。特殊函数与散射系数在 CPU 预计算。
// 没有 N 卡 / 驱动 / JIT 失败 → gpu_open 返回空，引擎走 pool.cpp 的 CPU 多线程；计算中途任何 CUDA 出错抛 GpuError，
// 引擎把这个 ctx 永久切回 CPU 并整帧重算（engine.cpp undt_compute）。
#include "undt_core.h"
#include "gpu_args.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include <algorithm>
#include <cctype>
#include <cstring>

extern "C" IMAGE_DOS_HEADER __ImageBase;

namespace undt {
namespace {

typedef int CUresult;
typedef int CUdevice;
typedef void* CUcontext;
typedef void* CUmodule;
typedef void* CUfunction;
typedef unsigned long long CUdeviceptr;
const CUresult CUDA_ERROR_UNSUPPORTED_PTX_VERSION = 222;

// ================================ PTX ================================
// 约定：一个核函数一段原始字符串（MSVC 单个字面量上限 16 KB），运行时拼成一个模块。
// 寄存器注释写「%寄存器 = 含义」；地址先 cvta.to.global。浮点运算一律带 .rn：PTX 里显式写 .rn 的 mul / add 不会被 ptxas 合成 FMA，
// 走时表（Fermat）因此与 CPU（MSVC x64 SSE2，/fp:precise 不合成 FMA）逐位相同。

const char* PTX_HEAD = R"PTX(
.version 7.0
.target sm_50
.address_size 64

// 晶粒 splat 的动态共享内存：s[q][m]（float2），大小在启动时给
.extern .shared .align 16 .b8 sp_s[];
)PTX";

// ---------- 热点 2：走时表 Fermat 二分（physics.cpp fermat，同样 40 次、同样运算顺序）----------
// 一个线程一条声线 k = k0 + 全局线程号（k < k1）：k = i·Pg + q，阵元 i → 网格点 q（ix = q / ngz，iz = q % ngz）。
// 走时对界面交点 xi 是凸函数、导数 g 单调：区间 [min(xs, xt), max(xs, xt)] 二分，lo / hi 用 selp 更新（无分支）。
const char* PTX_FERMAT = R"PTX(
.visible .entry undt_fermat_tab(
    .param .u64 ft_tt,          // double[N·Pg] 输出走时
    .param .u64 ft_ex,          // double[N] 阵元中心 x（相对探头，x_center = 0）
    .param .u64 ft_ez,          // double[N] 阵元中心 z（< 0，楔块里）
    .param .u64 ft_gx,          // double[ngx] 网格 x
    .param .u64 ft_gz,          // double[ngz] 网格 z
    .param .u32 ft_k0,
    .param .u32 ft_k1,
    .param .u32 ft_pg,          // Pg = ngx·ngz
    .param .u32 ft_ngz,
    .param .f64 ft_c1,          // 楔块纵波声速
    .param .f64 ft_c2,          // 工件里该声路的声速
    .param .f64 ft_twoT,        // 2T
    .param .u32 ft_mirror       // 1：经底面同型反射，目标换成镜像 (x, 2T − z)
)
{
    .reg .pred  %p<4>;
    .reg .b32   %r<12>;
    .reg .b64   %rd<4>;
    .reg .f64   %fd<20>;

    mov.u32         %r1, %ctaid.x;
    mov.u32         %r2, %ntid.x;
    mov.u32         %r3, %tid.x;
    mad.lo.u32      %r1, %r1, %r2, %r3;
    ld.param.u32    %r2, [ft_k0];
    add.u32         %r1, %r1, %r2;              // %r1 = k（声线号）
    ld.param.u32    %r3, [ft_k1];
    setp.ge.u32     %p1, %r1, %r3;
    @%p1 bra        FT_END;
    ld.param.u32    %r4, [ft_pg];
    div.u32         %r5, %r1, %r4;              // %r5 = i（阵元）
    rem.u32         %r6, %r1, %r4;              // %r6 = q（网格点）
    ld.param.u32    %r7, [ft_ngz];
    div.u32         %r8, %r6, %r7;              // %r8 = ix
    rem.u32         %r9, %r6, %r7;              // %r9 = iz

    ld.param.u64    %rd1, [ft_ex];
    cvta.to.global.u64 %rd1, %rd1;
    mul.wide.u32    %rd2, %r5, 8;
    add.s64         %rd1, %rd1, %rd2;
    ld.global.f64   %fd1, [%rd1];               // %fd1 = xs
    ld.param.u64    %rd1, [ft_ez];
    cvta.to.global.u64 %rd1, %rd1;
    add.s64         %rd1, %rd1, %rd2;
    ld.global.f64   %fd2, [%rd1];               // %fd2 = zs
    ld.param.u64    %rd1, [ft_gx];
    cvta.to.global.u64 %rd1, %rd1;
    mul.wide.u32    %rd2, %r8, 8;
    add.s64         %rd1, %rd1, %rd2;
    ld.global.f64   %fd3, [%rd1];               // %fd3 = xt
    ld.param.u64    %rd1, [ft_gz];
    cvta.to.global.u64 %rd1, %rd1;
    mul.wide.u32    %rd2, %r9, 8;
    add.s64         %rd1, %rd1, %rd2;
    ld.global.f64   %fd4, [%rd1];               // %fd4 = zt
    ld.param.u32    %r10, [ft_mirror];
    setp.ne.u32     %p2, %r10, 0;
    ld.param.f64    %fd5, [ft_twoT];
    sub.rn.f64      %fd5, %fd5, %fd4;
    selp.f64        %fd4, %fd5, %fd4, %p2;      // 镜像时 zt = 2T − z
    ld.param.f64    %fd5, [ft_c1];              // %fd5 = c1
    ld.param.f64    %fd6, [ft_c2];              // %fd6 = c2
    min.f64         %fd7, %fd1, %fd3;           // %fd7 = lo
    max.f64         %fd8, %fd1, %fd3;           // %fd8 = hi
    mul.rn.f64      %fd9, %fd2, %fd2;           // %fd9 = zs²
    mul.rn.f64      %fd10, %fd4, %fd4;          // %fd10 = zt²
    mov.u32         %r11, 40;                   // %r11 = 剩余二分次数
FT_LOOP:
    add.rn.f64      %fd11, %fd7, %fd8;
    mul.rn.f64      %fd11, %fd11, 0d3FE0000000000000;   // %fd11 = m = 0.5·(lo + hi)
    sub.rn.f64      %fd12, %fd11, %fd1;         // %fd12 = a = m − xs
    sub.rn.f64      %fd13, %fd3, %fd11;         // %fd13 = b = xt − m
    mul.rn.f64      %fd14, %fd12, %fd12;
    add.rn.f64      %fd14, %fd14, %fd9;
    sqrt.rn.f64     %fd14, %fd14;
    mul.rn.f64      %fd14, %fd5, %fd14;
    div.rn.f64      %fd14, %fd12, %fd14;        // %fd14 = a / (c1·√(a² + zs²))
    mul.rn.f64      %fd15, %fd13, %fd13;
    add.rn.f64      %fd15, %fd15, %fd10;
    sqrt.rn.f64     %fd15, %fd15;
    mul.rn.f64      %fd15, %fd6, %fd15;
    div.rn.f64      %fd15, %fd13, %fd15;        // %fd15 = b / (c2·√(b² + zt²))
    sub.rn.f64      %fd16, %fd14, %fd15;        // %fd16 = g（走时对交点的导数）
    setp.gt.f64     %p3, %fd16, 0d0000000000000000;
    selp.f64        %fd8, %fd11, %fd8, %p3;     // g > 0：hi = m
    selp.f64        %fd7, %fd7, %fd11, %p3;     // 否则 lo = m
    sub.u32         %r11, %r11, 1;
    setp.ne.u32     %p1, %r11, 0;
    @%p1 bra        FT_LOOP;
    add.rn.f64      %fd11, %fd7, %fd8;
    mul.rn.f64      %fd11, %fd11, 0d3FE0000000000000;   // %fd11 = xi
    sub.rn.f64      %fd12, %fd11, %fd1;
    sub.rn.f64      %fd13, %fd3, %fd11;
    mul.rn.f64      %fd14, %fd12, %fd12;
    add.rn.f64      %fd14, %fd14, %fd9;
    sqrt.rn.f64     %fd14, %fd14;               // %fd14 = r1
    mul.rn.f64      %fd15, %fd13, %fd13;
    add.rn.f64      %fd15, %fd15, %fd10;
    sqrt.rn.f64     %fd15, %fd15;               // %fd15 = r2
    div.rn.f64      %fd14, %fd14, %fd5;
    div.rn.f64      %fd15, %fd15, %fd6;
    add.rn.f64      %fd16, %fd14, %fd15;        // %fd16 = t = r1/c1 + r2/c2
    ld.param.u64    %rd1, [ft_tt];
    cvta.to.global.u64 %rd1, %rd1;
    mul.wide.u32    %rd2, %r1, 8;
    add.s64         %rd1, %rd1, %rd2;
    st.global.f64   [%rd1], %fd16;
FT_END:
    ret;
}
)PTX";

// ---------- 每帧：走时表双线性插值到像素（engine.cpp tau_lookup 同序，走时与 CPU 逐位相同），并预算 DAS 用的 e^{iθ·ts} ----------
// 一个线程一个像素 p，循环 N 个阵元；输出布局 [i][p]（DAS 里相邻线程读相邻地址）。
// 相位 φ = θ·ts 可到 10³ rad：double 里按 2π（拆成高、低两段 + FMA）约到 [−π, π] 后再 cos.approx / sin.approx（绝对误差 < 1e-6）。
const char* PTX_INTERP = R"PTX(
.visible .entry undt_tau_interp(
    .param .u64 ti_tt,          // double[N·Pg] 走时表（相对探头网格）
    .param .u64 ti_px,          // double[P] 像素 x（工件坐标）
    .param .u64 ti_pz,          // double[P] 像素 z
    .param .u64 ti_ts,          // double[N·P] 输出：走时 × fs（采样数）
    .param .u64 ti_e,           // float2[N·P] 输出：(cos, sin)(θ·ts)
    .param .u32 ti_N,
    .param .u32 ti_P,
    .param .u32 ti_ngx,
    .param .u32 ti_ngz,
    .param .f64 ti_xc,          // 探头 x_center
    .param .f64 ti_gx0,         // 表网格 x 起点（相对探头）
    .param .f64 ti_gz0,
    .param .f64 ti_H,           // 表步长
    .param .f64 ti_fs,
    .param .f64 ti_th           // θ = 2π·fc / fs
)
{
    .reg .pred  %p<4>;
    .reg .b32   %r<8>;
    .reg .b64   %rd<20>;
    .reg .f32   %f<4>;
    .reg .f64   %fd<32>;

    mov.u32         %r1, %ctaid.x;
    mov.u32         %r2, %ntid.x;
    mov.u32         %r3, %tid.x;
    mad.lo.u32      %r1, %r1, %r2, %r3;         // %r1 = p
    ld.param.u32    %r2, [ti_P];                // %r2 = P
    setp.ge.u32     %p1, %r1, %r2;
    @%p1 bra        TI_END;
    mul.wide.u32    %rd1, %r1, 8;               // %rd1 = 8p
    ld.param.u64    %rd2, [ti_px];
    cvta.to.global.u64 %rd2, %rd2;
    add.s64         %rd2, %rd2, %rd1;
    ld.global.f64   %fd1, [%rd2];               // %fd1 = x
    ld.param.u64    %rd2, [ti_pz];
    cvta.to.global.u64 %rd2, %rd2;
    add.s64         %rd2, %rd2, %rd1;
    ld.global.f64   %fd2, [%rd2];               // %fd2 = z
    ld.param.f64    %fd3, [ti_xc];
    ld.param.f64    %fd4, [ti_gx0];
    ld.param.f64    %fd5, [ti_gz0];
    ld.param.f64    %fd6, [ti_H];
    sub.rn.f64      %fd7, %fd1, %fd3;
    sub.rn.f64      %fd7, %fd7, %fd4;
    div.rn.f64      %fd7, %fd7, %fd6;           // %fd7 = ux = (x − xc − gx0) / H
    sub.rn.f64      %fd8, %fd2, %fd5;
    div.rn.f64      %fd8, %fd8, %fd6;           // %fd8 = uz = (z − gz0) / H
    ld.param.u32    %r3, [ti_ngx];
    ld.param.u32    %r4, [ti_ngz];
    cvt.u64.u32     %rd3, %r3;
    sub.s64         %rd3, %rd3, 2;              // %rd3 = ngx − 2
    cvt.u64.u32     %rd4, %r4;                  // %rd4 = ngz
    sub.s64         %rd5, %rd4, 2;              // %rd5 = ngz − 2
    cvt.rzi.s64.f64 %rd6, %fd7;
    max.s64         %rd6, %rd6, 0;
    min.s64         %rd6, %rd6, %rd3;           // %rd6 = ix（网格外按边上的格子线性外推）
    cvt.rzi.s64.f64 %rd7, %fd8;
    max.s64         %rd7, %rd7, 0;
    min.s64         %rd7, %rd7, %rd5;           // %rd7 = iz
    cvt.rn.f64.s64  %fd9, %rd6;
    sub.rn.f64      %fd9, %fd7, %fd9;           // %fd9 = fx
    cvt.rn.f64.s64  %fd10, %rd7;
    sub.rn.f64      %fd10, %fd8, %fd10;         // %fd10 = fz
    mov.f64         %fd11, 0d3FF0000000000000;
    sub.rn.f64      %fd12, %fd11, %fd9;         // 1 − fx
    sub.rn.f64      %fd13, %fd11, %fd10;        // 1 − fz
    mul.rn.f64      %fd14, %fd12, %fd13;        // %fd14 = w0
    mul.rn.f64      %fd15, %fd9, %fd13;         // %fd15 = w1
    mul.rn.f64      %fd16, %fd12, %fd10;        // %fd16 = w2
    mul.rn.f64      %fd17, %fd9, %fd10;         // %fd17 = w3
    mad.lo.s64      %rd8, %rd6, %rd4, %rd7;     // a = ix·ngz + iz
    add.s64         %rd9, %rd8, %rd4;           // b = a + ngz
    shl.b64         %rd8, %rd8, 3;
    shl.b64         %rd9, %rd9, 3;
    cvt.u64.u32     %rd10, %r3;
    mul.lo.s64      %rd10, %rd10, %rd4;
    shl.b64         %rd10, %rd10, 3;            // %rd10 = 8·Pg（表里阵元间的步长）
    ld.param.u64    %rd11, [ti_tt];
    cvta.to.global.u64 %rd11, %rd11;            // %rd11 = 阵元 i 的表
    ld.param.u64    %rd12, [ti_ts];
    cvta.to.global.u64 %rd12, %rd12;
    add.s64         %rd12, %rd12, %rd1;         // %rd12 = &ts[i][p]
    ld.param.u64    %rd13, [ti_e];
    cvta.to.global.u64 %rd13, %rd13;
    add.s64         %rd13, %rd13, %rd1;         // %rd13 = &e[i][p]
    cvt.u64.u32     %rd14, %r2;
    shl.b64         %rd14, %rd14, 3;            // %rd14 = 8·P（输出里阵元间的步长）
    ld.param.f64    %fd18, [ti_fs];
    ld.param.f64    %fd19, [ti_th];
    ld.param.u32    %r5, [ti_N];
    mov.u32         %r6, 0;                     // %r6 = i
TI_LOOP:
    add.s64         %rd15, %rd11, %rd8;
    ld.global.f64   %fd20, [%rd15];             // tt[a]
    ld.global.f64   %fd22, [%rd15+8];           // tt[a + 1]
    add.s64         %rd16, %rd11, %rd9;
    ld.global.f64   %fd21, [%rd16];             // tt[b]
    ld.global.f64   %fd23, [%rd16+8];           // tt[b + 1]
    mul.rn.f64      %fd24, %fd20, %fd14;
    mul.rn.f64      %fd25, %fd21, %fd15;
    add.rn.f64      %fd24, %fd24, %fd25;
    mul.rn.f64      %fd25, %fd22, %fd16;
    add.rn.f64      %fd24, %fd24, %fd25;
    mul.rn.f64      %fd25, %fd23, %fd17;
    add.rn.f64      %fd24, %fd24, %fd25;        // %fd24 = t（与 CPU 同序：((t_a w0 + t_b w1) + t_a1 w2) + t_b1 w3）
    mul.rn.f64      %fd24, %fd24, %fd18;        // %fd24 = ts = t·fs
    st.global.f64   [%rd12], %fd24;
    mul.rn.f64      %fd26, %fd19, %fd24;        // %fd26 = φ = θ·ts
    mul.rn.f64      %fd27, %fd26, 0d3FC45F306DC9C883;   // φ / 2π
    cvt.rni.f64.f64 %fd27, %fd27;               // %fd27 = k
    fma.rn.f64      %fd28, %fd27, 0dC01921FB54442D18, %fd26;   // φ − k·2π（高段）
    fma.rn.f64      %fd28, %fd27, 0dBCB1A62633145C07, %fd28;   //       − k·2π（低段）
    cvt.rn.f32.f64  %f1, %fd28;
    cos.approx.f32  %f2, %f1;
    sin.approx.f32  %f3, %f1;
    st.global.v2.f32 [%rd13], {%f2, %f3};
    add.s64         %rd11, %rd11, %rd10;
    add.s64         %rd12, %rd12, %rd14;
    add.s64         %rd13, %rd13, %rd14;
    add.u32         %r6, %r6, 1;
    setp.lt.u32     %p1, %r6, %r5;
    @%p1 bra        TI_LOOP;
TI_END:
    ret;
}
)PTX";

// ---------- 热点 1：延时叠加 DAS（imaging.cpp das 的三种 mode），一个线程一个像素，遍历全部收发对 ----------
// 基带迹 b_ij(k) = a_ij(k)·e^{−iθk}（float2[N·N·n]）；a(x) = e^{iθx}·[b_{i0}(1 − fr) + b_{i0+1}·fr]，x = ts_i + tr_j（采样数），
// e^{iθx} = E_tx,i·E_rx,j 可分离。0 ≤ x ≤ n − 1 才取；精确命中末样点 x = n − 1 时 i0 夹到 n − 2、fr = 1，取到 b_{n−1}（同 CPU）。
// mode 0：Σ_ij；mode 1：同一张表，Σ_{i ≤ j}(b_ij + b_ji)（i = j 只取 b_ii；两路 float 相加与 CPU 合并迹逐位相同）；
// mode 2：另累加 b_ji 的那一份，输出 max(|Σ b_ij|, |Σ b_ji|)。内层 j 循环 float 累加，外层 i 循环 double 累加。
// 外层 i 走 A 行发射（CTFM 是发射次数，迹 b_ij 在 (i·N + j)·n；非 CTFM 时 A = N，与加这个参数之前逐位相同）；mode 1、2 要 A = N。
const char* PTX_DAS = R"PTX(
.visible .entry undt_das(
    .param .u64 da_b,           // float2[A·N·n] 基带迹
    .param .u64 da_tx,          // double[A·P] 发射走时（采样数）
    .param .u64 da_ex,          // float2[A·P] e^{iθ·tx}
    .param .u64 da_rx,          // double[N·P] 接收走时
    .param .u64 da_er,          // float2[N·P] e^{iθ·rx}
    .param .u64 da_out,         // float[P] |Σ|
    .param .u32 da_A,           // 发射行数
    .param .u32 da_N,
    .param .u32 da_n,
    .param .u32 da_P,
    .param .u32 da_mode,
    .param .f64 da_s0           // 采集窗起点的样点数 t0·fs：x = ts_i + tr_j − s0
)
{
    .reg .pred  %p<12>;
    .reg .b32   %r<20>;
    .reg .b64   %rd<16>;
    .reg .f32   %f<28>;
    .reg .f64   %fd<20>;

    mov.u32         %r1, %ctaid.x;
    mov.u32         %r2, %ntid.x;
    mov.u32         %r3, %tid.x;
    mad.lo.u32      %r1, %r1, %r2, %r3;         // %r1 = p
    ld.param.u32    %r4, [da_P];                // %r4 = P
    setp.ge.u32     %p1, %r1, %r4;
    @%p1 bra        DA_END;
    ld.param.u32    %r5, [da_N];                // %r5 = N
    ld.param.u32    %r17, [da_A];               // %r17 = A
    ld.param.u32    %r6, [da_n];                // %r6 = n（采样点数）
    ld.param.u32    %r7, [da_mode];
    setp.eq.u32     %p2, %r7, 1;                // %p2 = mode 1
    setp.eq.u32     %p3, %r7, 2;                // %p3 = mode 2
    sub.u32         %r8, %r6, 1;
    cvt.rn.f64.u32  %fd1, %r8;                  // %fd1 = xmax = n − 1
    sub.u32         %r9, %r6, 2;                // %r9 = n − 2
    ld.param.u64    %rd1, [da_b];
    cvta.to.global.u64 %rd1, %rd1;
    ld.param.u64    %rd2, [da_tx];
    cvta.to.global.u64 %rd2, %rd2;
    ld.param.u64    %rd3, [da_ex];
    cvta.to.global.u64 %rd3, %rd3;
    ld.param.u64    %rd4, [da_rx];
    cvta.to.global.u64 %rd4, %rd4;
    ld.param.u64    %rd5, [da_er];
    cvta.to.global.u64 %rd5, %rd5;
    ld.param.f64    %fd18, [da_s0];             // %fd18 = s0
    mov.f64         %fd2, 0d0000000000000000;   // %fd2 = Σ 实部
    mov.f64         %fd3, 0d0000000000000000;   // %fd3 = Σ 虚部
    mov.f64         %fd4, 0d0000000000000000;   // %fd4 = Σ(b_ji) 实部（mode 2）
    mov.f64         %fd5, 0d0000000000000000;   // %fd5 = Σ(b_ji) 虚部
    mov.u32         %r10, 0;                    // %r10 = i
DA_I:
    mad.lo.u32      %r11, %r10, %r4, %r1;
    mul.wide.u32    %rd6, %r11, 8;
    add.s64         %rd7, %rd2, %rd6;
    ld.global.f64   %fd6, [%rd7];               // %fd6 = ts_i
    add.s64         %rd7, %rd3, %rd6;
    ld.global.v2.f32 {%f1, %f2}, [%rd7];        // %f1, %f2 = E_tx,i
    mov.f32         %f3, 0f00000000;            // %f3 = ar
    mov.f32         %f4, 0f00000000;            // %f4 = ai
    mov.f32         %f5, 0f00000000;            // %f5 = br（mode 2）
    mov.f32         %f6, 0f00000000;            // %f6 = bi
    selp.u32        %r12, %r10, 0, %p2;         // %r12 = j：mode 1 从 i 开始
DA_J:
    setp.ge.u32     %p4, %r12, %r5;
    @%p4 bra        DA_JEND;
    mad.lo.u32      %r13, %r12, %r4, %r1;
    mul.wide.u32    %rd8, %r13, 8;              // %rd8 = 8·(j·P + p)
    add.s64         %rd9, %rd4, %rd8;
    ld.global.f64   %fd7, [%rd9];               // %fd7 = tr_j
    add.rn.f64      %fd8, %fd6, %fd7;
    sub.rn.f64      %fd8, %fd8, %fd18;          // %fd8 = x（s0 = 0 时与不减逐位相同）
    setp.ge.f64     %p5, %fd8, 0d0000000000000000;
    setp.le.f64     %p6, %fd8, %fd1;
    and.pred        %p5, %p5, %p6;              // 0 ≤ x ≤ n − 1
    @!%p5 bra       DA_JNEXT;
    cvt.rzi.s32.f64 %r14, %fd8;
    min.s32         %r14, %r14, %r9;            // %r14 = i0
    cvt.rn.f64.s32  %fd9, %r14;
    sub.rn.f64      %fd9, %fd8, %fd9;
    cvt.rn.f32.f64  %f7, %fd9;                  // %f7 = fr
    mad.lo.u32      %r15, %r10, %r5, %r12;      // i·N + j
    mad.lo.u32      %r15, %r15, %r6, %r14;      // (i·N + j)·n + i0
    mul.wide.u32    %rd10, %r15, 8;
    add.s64         %rd10, %rd1, %rd10;
    ld.global.v2.f32 {%f8, %f9}, [%rd10];       // b_ij[i0]
    ld.global.v2.f32 {%f10, %f11}, [%rd10+8];   // b_ij[i0 + 1]
    setp.ne.u32     %p7, %r12, %r10;
    and.pred        %p7, %p7, %p2;              // %p7 = mode 1 且 j ≠ i：加上 b_ji
    or.pred         %p8, %p7, %p3;              // %p8 = 要读 b_ji
    @!%p8 bra       DA_NOJI;
    mad.lo.u32      %r16, %r12, %r5, %r10;      // j·N + i
    mad.lo.u32      %r16, %r16, %r6, %r14;
    mul.wide.u32    %rd11, %r16, 8;
    add.s64         %rd11, %rd1, %rd11;
    ld.global.v2.f32 {%f12, %f13}, [%rd11];     // b_ji[i0]
    ld.global.v2.f32 {%f14, %f15}, [%rd11+8];   // b_ji[i0 + 1]
    @%p7 add.rn.f32 %f8, %f8, %f12;
    @%p7 add.rn.f32 %f9, %f9, %f13;
    @%p7 add.rn.f32 %f10, %f10, %f14;
    @%p7 add.rn.f32 %f11, %f11, %f15;
DA_NOJI:
    add.s64         %rd12, %rd5, %rd8;
    ld.global.v2.f32 {%f16, %f17}, [%rd12];     // %f16, %f17 = E_rx,j
    sub.rn.f32      %f18, %f10, %f8;
    fma.rn.f32      %f18, %f7, %f18, %f8;       // %f18 = vr
    sub.rn.f32      %f19, %f11, %f9;
    fma.rn.f32      %f19, %f7, %f19, %f9;       // %f19 = vi
    fma.rn.f32      %f3, %f16, %f18, %f3;
    mul.rn.f32      %f20, %f17, %f19;
    sub.rn.f32      %f3, %f3, %f20;             // ar += er·vr − ei·vi
    fma.rn.f32      %f4, %f16, %f19, %f4;
    fma.rn.f32      %f4, %f17, %f18, %f4;       // ai += er·vi + ei·vr
    @!%p3 bra       DA_JNEXT;
    sub.rn.f32      %f21, %f14, %f12;
    fma.rn.f32      %f21, %f7, %f21, %f12;      // %f21 = wr（b_ji 插值）
    sub.rn.f32      %f22, %f15, %f13;
    fma.rn.f32      %f22, %f7, %f22, %f13;      // %f22 = wi
    fma.rn.f32      %f5, %f16, %f21, %f5;
    mul.rn.f32      %f23, %f17, %f22;
    sub.rn.f32      %f5, %f5, %f23;
    fma.rn.f32      %f6, %f16, %f22, %f6;
    fma.rn.f32      %f6, %f17, %f21, %f6;
DA_JNEXT:
    add.u32         %r12, %r12, 1;
    bra             DA_J;
DA_JEND:
    cvt.f64.f32     %fd10, %f1;                 // ecr
    cvt.f64.f32     %fd11, %f2;                 // eci
    cvt.f64.f32     %fd12, %f3;
    cvt.f64.f32     %fd13, %f4;
    mul.rn.f64      %fd14, %fd10, %fd12;
    mul.rn.f64      %fd15, %fd11, %fd13;
    sub.rn.f64      %fd14, %fd14, %fd15;
    add.rn.f64      %fd2, %fd2, %fd14;          // Σr += ecr·ar − eci·ai
    mul.rn.f64      %fd14, %fd10, %fd13;
    mul.rn.f64      %fd15, %fd11, %fd12;
    add.rn.f64      %fd14, %fd14, %fd15;
    add.rn.f64      %fd3, %fd3, %fd14;          // Σi += ecr·ai + eci·ar
    @!%p3 bra       DA_INEXT;
    cvt.f64.f32     %fd12, %f5;
    cvt.f64.f32     %fd13, %f6;
    mul.rn.f64      %fd14, %fd10, %fd12;
    mul.rn.f64      %fd15, %fd11, %fd13;
    sub.rn.f64      %fd14, %fd14, %fd15;
    add.rn.f64      %fd4, %fd4, %fd14;
    mul.rn.f64      %fd14, %fd10, %fd13;
    mul.rn.f64      %fd15, %fd11, %fd12;
    add.rn.f64      %fd14, %fd14, %fd15;
    add.rn.f64      %fd5, %fd5, %fd14;
DA_INEXT:
    add.u32         %r10, %r10, 1;
    setp.lt.u32     %p9, %r10, %r17;            // i < A
    @%p9 bra        DA_I;
    mul.rn.f64      %fd16, %fd2, %fd2;
    fma.rn.f64      %fd16, %fd3, %fd3, %fd16;
    sqrt.rn.f64     %fd16, %fd16;               // %fd16 = |Σ|
    mul.rn.f64      %fd17, %fd4, %fd4;
    fma.rn.f64      %fd17, %fd5, %fd5, %fd17;
    sqrt.rn.f64     %fd17, %fd17;
    max.f64         %fd17, %fd16, %fd17;
    selp.f64        %fd16, %fd17, %fd16, %p3;   // mode 2：两份取大
    cvt.rn.f32.f64  %f24, %fd16;
    ld.param.u64    %rd13, [da_out];
    cvta.to.global.u64 %rd13, %rd13;
    mul.wide.u32    %rd14, %r1, 4;
    add.s64         %rd13, %rd13, %rd14;
    st.global.f32   [%rd13], %f24;
DA_END:
    ret;
}
)PTX";

// ---------- 热点 3：晶粒基带 splat + 取带内频点（forward.cpp grains_fmc 的 splat 与 FFT），一个块一个收发对 (i ≤ j) × 一段频率节点 ----------
// 块内：① 共享内存 s[ql][m] 清零；② 线程按晶粒 g 跨步，4 个视图组合 ab、本段 nq 个节点：c = W·BA·BB，按 x = ta_i + tb_j（以 dtu 为单位，
//   模 M）线性 splat 到 m0、m1（共享内存原子加）；③ 线程按频点 k 跨步：X(k) = Σ_q wk[k, q]·Σ_m s[q][m]·e^{+2πi·bin_k·m / M}
//   （CPU 是 M 点逆 FFT 后取 bin，这里只算要的 nF 个点，免得把 K·M 的 s 传回主机）。输出 out[c][对][k]，主机把各段相加。
const char* PTX_SPLAT = R"PTX(
.visible .entry undt_splat_dft(
    .param .u64 sp_ta,          // double[2][N·G] 各视图单程走时（以 dtu 为单位）
    .param .u64 sp_bp,          // float2[2][N·G·K] B·e^{2πi fc τ}
    .param .u64 sp_w,           // float[4][G·K] 视图组合 ab 的晶粒权重
    .param .u64 sp_tw,          // float2[M] e^{+2πi m / M}
    .param .u64 sp_wk,          // float[nF·K] 频率帽函数 / sinc²
    .param .u64 sp_bins,        // s32[nF] 频点在 M 点网格上的 bin
    .param .u64 sp_pairs,       // s32[npair·2] (i, j)，j ≥ i
    .param .u64 sp_out,         // float2[nchunk][npair][nF]
    .param .u32 sp_N,
    .param .u32 sp_G,
    .param .u32 sp_K,
    .param .u32 sp_M,
    .param .u32 sp_nF,
    .param .u32 sp_Kc,          // 每段节点数（共享内存 Kc·M·8 字节）
    .param .u32 sp_npair
)
{
    .reg .pred  %p<12>;
    .reg .b32   %r<56>;
    .reg .b64   %rd<20>;
    .reg .f32   %f<32>;
    .reg .f64   %fd<8>;

    mov.u32         %r1, %tid.x;                // %r1 = t
    mov.u32         %r2, %ntid.x;               // %r2 = 块内线程数
    mov.u32         %r3, %ctaid.x;              // %r3 = 收发对号
    mov.u32         %r4, %ctaid.y;              // %r4 = 节点段号 c
    ld.param.u32    %r5, [sp_N];
    ld.param.u32    %r6, [sp_G];
    ld.param.u32    %r7, [sp_K];
    ld.param.u32    %r8, [sp_M];
    ld.param.u32    %r9, [sp_nF];
    ld.param.u32    %r10, [sp_Kc];
    ld.param.u32    %r11, [sp_npair];
    mul.lo.u32      %r12, %r4, %r10;            // %r12 = q0（本段首节点）
    sub.u32         %r13, %r7, %r12;
    min.u32         %r13, %r13, %r10;           // %r13 = nq
    ld.param.u64    %rd1, [sp_pairs];
    cvta.to.global.u64 %rd1, %rd1;
    mul.wide.u32    %rd2, %r3, 8;
    add.s64         %rd1, %rd1, %rd2;
    ld.global.v2.u32 {%r14, %r15}, [%rd1];      // %r14 = i，%r15 = j
    mov.u32         %r16, sp_s;                 // %r16 = 共享内存 s 的基址
    // ① 清零 2·nq·M 个 float
    mul.lo.u32      %r17, %r13, %r8;
    shl.b32         %r17, %r17, 1;
    mov.f32         %f30, 0f00000000;
    mov.u32         %r18, %r1;
SP_Z:
    setp.ge.u32     %p1, %r18, %r17;
    @%p1 bra        SP_ZE;
    shl.b32         %r19, %r18, 2;
    add.u32         %r19, %r16, %r19;
    st.shared.f32   [%r19], %f30;
    add.u32         %r18, %r18, %r2;
    bra             SP_Z;
SP_ZE:
    bar.sync        0;
    // ② splat
    ld.param.u64    %rd3, [sp_ta];
    cvta.to.global.u64 %rd3, %rd3;
    ld.param.u64    %rd4, [sp_bp];
    cvta.to.global.u64 %rd4, %rd4;
    ld.param.u64    %rd5, [sp_w];
    cvta.to.global.u64 %rd5, %rd5;
    cvt.rn.f64.u32  %fd1, %r8;                  // %fd1 = M
    mul.lo.u32      %r20, %r5, %r6;             // %r20 = N·G
    sub.u32         %r21, %r8, 1;               // %r21 = M − 1
    shl.b32         %r22, %r8, 3;               // %r22 = 8M（共享内存里节点间的步长）
    mov.u32         %r23, %r1;                  // %r23 = g
SP_G:
    setp.ge.u32     %p2, %r23, %r6;
    @%p2 bra        SP_GE;
    mov.u32         %r24, 0;                    // %r24 = ab
SP_AB:
    shr.u32         %r25, %r24, 1;              // %r25 = a（发射视图）
    and.b32         %r26, %r24, 1;              // %r26 = b（接收视图）
    mad.lo.u32      %r27, %r14, %r6, %r23;
    mad.lo.u32      %r27, %r25, %r20, %r27;     // %r27 = a·NG + i·G + g
    mul.wide.u32    %rd6, %r27, 8;
    add.s64         %rd6, %rd3, %rd6;
    ld.global.f64   %fd2, [%rd6];               // ta_a,i(g)
    mad.lo.u32      %r28, %r15, %r6, %r23;
    mad.lo.u32      %r28, %r26, %r20, %r28;     // %r28 = b·NG + j·G + g
    mul.wide.u32    %rd7, %r28, 8;
    add.s64         %rd7, %rd3, %rd7;
    ld.global.f64   %fd3, [%rd7];               // ta_b,j(g)
    add.rn.f64      %fd4, %fd2, %fd3;           // %fd4 = x
    div.rn.f64      %fd5, %fd4, %fd1;
    cvt.rmi.f64.f64 %fd5, %fd5;
    mul.rn.f64      %fd5, %fd1, %fd5;
    sub.rn.f64      %fd4, %fd4, %fd5;           // x −= M·floor(x / M)（同 CPU）
    cvt.rzi.s32.f64 %r29, %fd4;
    min.s32         %r29, %r29, %r21;           // %r29 = m0
    cvt.rn.f64.s32  %fd6, %r29;
    sub.rn.f64      %fd6, %fd4, %fd6;
    cvt.rn.f32.f64  %f1, %fd6;                  // %f1 = fr
    mov.f32         %f31, 0f3F800000;
    sub.rn.f32      %f2, %f31, %f1;             // %f2 = 1 − fr
    add.u32         %r30, %r29, 1;
    setp.ge.u32     %p3, %r30, %r8;
    selp.u32        %r30, 0, %r30, %p3;         // %r30 = m1（模 M）
    mad.lo.u32      %r31, %r27, %r7, %r12;
    mul.wide.u32    %rd8, %r31, 8;
    add.s64         %rd8, %rd4, %rd8;           // %rd8 = &BA[q0]
    mad.lo.u32      %r32, %r28, %r7, %r12;
    mul.wide.u32    %rd9, %r32, 8;
    add.s64         %rd9, %rd4, %rd9;           // %rd9 = &BB[q0]
    mad.lo.u32      %r33, %r24, %r6, %r23;
    mad.lo.u32      %r33, %r33, %r7, %r12;
    mul.wide.u32    %rd10, %r33, 4;
    add.s64         %rd10, %rd5, %rd10;         // %rd10 = &W[ab][g·K + q0]
    shl.b32         %r34, %r29, 3;
    add.u32         %r34, %r16, %r34;           // %r34 = &s[0][m0]
    shl.b32         %r35, %r30, 3;
    add.u32         %r35, %r16, %r35;           // %r35 = &s[0][m1]
    mov.u32         %r36, 0;                    // %r36 = ql
SP_Q:
    setp.ge.u32     %p4, %r36, %r13;
    @%p4 bra        SP_QE;
    ld.global.f32   %f3, [%rd10];               // w
    ld.global.v2.f32 {%f4, %f5}, [%rd8];        // BA
    ld.global.v2.f32 {%f6, %f7}, [%rd9];        // BB
    mul.rn.f32      %f8, %f3, %f4;
    mul.rn.f32      %f9, %f3, %f5;              // w·BA
    mul.rn.f32      %f10, %f8, %f6;
    mul.rn.f32      %f11, %f9, %f7;
    sub.rn.f32      %f10, %f10, %f11;           // %f10 = cr
    mul.rn.f32      %f12, %f8, %f7;
    mul.rn.f32      %f13, %f9, %f6;
    add.rn.f32      %f12, %f12, %f13;           // %f12 = ci
    mul.rn.f32      %f14, %f10, %f2;
    red.shared.add.f32 [%r34], %f14;
    mul.rn.f32      %f15, %f12, %f2;
    red.shared.add.f32 [%r34+4], %f15;
    mul.rn.f32      %f16, %f10, %f1;
    red.shared.add.f32 [%r35], %f16;
    mul.rn.f32      %f17, %f12, %f1;
    red.shared.add.f32 [%r35+4], %f17;
    add.s64         %rd8, %rd8, 8;
    add.s64         %rd9, %rd9, 8;
    add.s64         %rd10, %rd10, 4;
    add.u32         %r34, %r34, %r22;
    add.u32         %r35, %r35, %r22;
    add.u32         %r36, %r36, 1;
    bra             SP_Q;
SP_QE:
    add.u32         %r24, %r24, 1;
    setp.lt.u32     %p5, %r24, 4;
    @%p5 bra        SP_AB;
    add.u32         %r23, %r23, %r2;
    bra             SP_G;
SP_GE:
    bar.sync        0;
    // ③ 取频点
    ld.param.u64    %rd11, [sp_tw];
    cvta.to.global.u64 %rd11, %rd11;
    ld.param.u64    %rd12, [sp_wk];
    cvta.to.global.u64 %rd12, %rd12;
    ld.param.u64    %rd13, [sp_bins];
    cvta.to.global.u64 %rd13, %rd13;
    ld.param.u64    %rd14, [sp_out];
    cvta.to.global.u64 %rd14, %rd14;
    // Σ_m s[m]·w^m（w = e^{2πi·bin/M}）：m 每 32 个一段，段内从段尾往前 Horner（acc = acc·w + s[m]），段首的 w^{m0} 查表（精确），
    // 舍入只在段内 32 步里积累（~2e-6）；比逐个 m 查表快：查表是线程间不连续的显存读
    mov.u32         %r37, %r1;                  // %r37 = k
SP_K:
    setp.ge.u32     %p6, %r37, %r9;
    @%p6 bra        SP_KE;
    mul.wide.u32    %rd15, %r37, 4;
    add.s64         %rd15, %rd13, %rd15;
    ld.global.u32   %r38, [%rd15];              // %r38 = bin_k
    mul.wide.u32    %rd16, %r38, 8;
    add.s64         %rd16, %rd11, %rd16;
    ld.global.v2.f32 {%f26, %f27}, [%rd16];     // %f26, %f27 = w = e^{2πi·bin/M}
    shl.b32         %r47, %r38, 5;
    rem.u32         %r47, %r47, %r8;            // %r47 = 32·bin mod M（段首查表下标的步长）
    mov.f32         %f20, 0f00000000;           // %f20, %f21 = X(k)
    mov.f32         %f21, 0f00000000;
    mov.u32         %r39, 0;                    // %r39 = ql
    mov.u32         %r40, %r16;                 // %r40 = &s[ql][0]
SP_KQ:
    setp.ge.u32     %p7, %r39, %r13;
    @%p7 bra        SP_KQE;
    mov.f32         %f22, 0f00000000;           // %f22, %f23 = Σ_m s·w^m
    mov.f32         %f23, 0f00000000;
    mov.u32         %r41, 0;                    // %r41 = bin·m0 mod M
    mov.u32         %r42, 0;                    // %r42 = m0（段首）
SP_B:
    setp.ge.u32     %p8, %r42, %r8;
    @%p8 bra        SP_BE;
    sub.u32         %r48, %r8, %r42;
    min.u32         %r48, %r48, 32;             // %r48 = 段长
    shl.b32         %r51, %r42, 3;
    add.u32         %r51, %r40, %r51;           // %r51 = &s[ql][m0]
    shl.b32         %r50, %r48, 3;
    add.u32         %r50, %r51, %r50;           // %r50 = &s[ql][m0 + 段长]
    mov.f32         %f24, 0f00000000;           // %f24, %f25 = acc
    mov.f32         %f25, 0f00000000;
SP_H:
    sub.u32         %r50, %r50, 8;
    ld.shared.v2.f32 {%f28, %f29}, [%r50];      // s[m]（全块同址，广播）
    fma.rn.f32      %f30, %f24, %f26, %f28;
    mul.rn.f32      %f31, %f25, %f27;
    sub.rn.f32      %f30, %f30, %f31;           // acc·w + s 的实部
    fma.rn.f32      %f31, %f24, %f27, %f29;
    fma.rn.f32      %f31, %f25, %f26, %f31;     // 虚部
    mov.f32         %f24, %f30;
    mov.f32         %f25, %f31;
    setp.gt.u32     %p9, %r50, %r51;
    @%p9 bra        SP_H;
    mul.wide.u32    %rd16, %r41, 8;
    add.s64         %rd16, %rd11, %rd16;
    ld.global.v2.f32 {%f28, %f29}, [%rd16];     // w^{m0}
    fma.rn.f32      %f22, %f28, %f24, %f22;
    mul.rn.f32      %f30, %f29, %f25;
    sub.rn.f32      %f22, %f22, %f30;
    fma.rn.f32      %f23, %f28, %f25, %f23;
    fma.rn.f32      %f23, %f29, %f24, %f23;     // Σ += w^{m0}·acc
    add.u32         %r41, %r41, %r47;
    setp.ge.u32     %p10, %r41, %r8;
    @%p10 sub.u32   %r41, %r41, %r8;
    add.u32         %r42, %r42, 32;
    bra             SP_B;
SP_BE:
    add.u32         %r44, %r12, %r39;           // q
    mad.lo.u32      %r45, %r37, %r7, %r44;
    mul.wide.u32    %rd17, %r45, 4;
    add.s64         %rd17, %rd12, %rd17;
    ld.global.f32   %f29, [%rd17];              // wk[k·K + q]
    fma.rn.f32      %f20, %f29, %f22, %f20;
    fma.rn.f32      %f21, %f29, %f23, %f21;
    add.u32         %r40, %r40, %r22;
    add.u32         %r39, %r39, 1;
    bra             SP_KQ;
SP_KQE:
    mad.lo.u32      %r46, %r4, %r11, %r3;
    mad.lo.u32      %r46, %r46, %r9, %r37;      // (c·npair + 对)·nF + k
    mul.wide.u32    %rd18, %r46, 8;
    add.s64         %rd18, %rd14, %rd18;
    st.global.v2.f32 [%rd18], {%f20, %f21};
    add.u32         %r37, %r37, %r2;
    bra             SP_K;
SP_KE:
    ret;
}
)PTX";

// ================================ 驱动 ================================

struct Driver {
    HMODULE dll = nullptr;
    CUresult(__stdcall* cuInit)(unsigned) = nullptr;
    CUresult(__stdcall* cuDeviceGetCount)(int*) = nullptr;
    CUresult(__stdcall* cuDeviceGet)(CUdevice*, int) = nullptr;
    CUresult(__stdcall* cuDeviceGetName)(char*, int, CUdevice) = nullptr;
    CUresult(__stdcall* cuDevicePrimaryCtxRetain)(CUcontext*, CUdevice) = nullptr;
    CUresult(__stdcall* cuDevicePrimaryCtxRelease)(CUdevice) = nullptr;
    CUresult(__stdcall* cuCtxSetCurrent)(CUcontext) = nullptr;
    CUresult(__stdcall* cuModuleLoadData)(CUmodule*, const void*) = nullptr;
    CUresult(__stdcall* cuModuleLoadDataEx)(CUmodule*, const void*, unsigned, int*, void**) = nullptr;   // 可选：取 JIT 错误日志
    CUresult(__stdcall* cuModuleGetFunction)(CUfunction*, CUmodule, const char*) = nullptr;
    CUresult(__stdcall* cuMemAlloc)(CUdeviceptr*, size_t) = nullptr;
    CUresult(__stdcall* cuMemFree)(CUdeviceptr) = nullptr;
    CUresult(__stdcall* cuMemcpyHtoD)(CUdeviceptr, const void*, size_t) = nullptr;
    CUresult(__stdcall* cuMemcpyDtoH)(void*, CUdeviceptr, size_t) = nullptr;
    CUresult(__stdcall* cuLaunchKernel)(CUfunction, unsigned, unsigned, unsigned, unsigned, unsigned, unsigned, unsigned, void*, void**,
                                         void**) = nullptr;
    CUresult(__stdcall* cuCtxSynchronize)() = nullptr;
    CUresult(__stdcall* cuGetErrorName)(CUresult, const char**) = nullptr;   // 可选
    CUdevice dev = 0;
    CUcontext ctx = nullptr;
    CUmodule mod = nullptr;
    CUfunction fFermat = nullptr, fInterp = nullptr, fDas = nullptr, fSplat = nullptr;
    CUfunction fKirch = nullptr, fSeries = nullptr, fBounce = nullptr;
    std::string name, ptx_version, why;   // 显卡名；实际加载的 PTX 版本；不可用的原因
    bool ok = false;
};

template <class F>
bool bind(HMODULE h, F& f, const char* name) {
    f = reinterpret_cast<F>(GetProcAddress(h, name));
    return f != nullptr;
}

std::string err_name(const Driver& d, CUresult r) {
    const char* s = nullptr;
    std::string n = d.cuGetErrorName && d.cuGetErrorName(r, &s) == 0 && s ? s : "CUDA 错误";
    return n + "（" + std::to_string(r) + "）";
}

// ptxas 只认 ASCII（注释里有中文也报 INVALID_PTX）：交给驱动前去掉 // 注释，源码里的中文寄存器注释照留
std::string strip_comments(const char* src) {
    std::string out;
    for (const char* p = src; *p;) {
        const char* e = std::strchr(p, '\n');
        size_t len = e ? (size_t)(e - p) : std::strlen(p);
        std::string line(p, len);
        size_t c = line.find("//");
        if (c != std::string::npos) line.erase(c);
        while (!line.empty() && line.back() == ' ') line.pop_back();
        if (!line.empty()) out += line + "\n";
        p += len + (e ? 1 : 0);
    }
    return out;
}

CUresult load_module(Driver& d, const std::string& ptx, CUmodule& m, std::string& log) {
    if (!d.cuModuleLoadDataEx) return d.cuModuleLoadData(&m, ptx.c_str());
    static char buf[8192];
    buf[0] = 0;
    int opt[2] = {5, 6};   // CU_JIT_ERROR_LOG_BUFFER、CU_JIT_ERROR_LOG_BUFFER_SIZE_BYTES
    void* val[2] = {buf, reinterpret_cast<void*>(static_cast<uintptr_t>(sizeof(buf)))};
    CUresult r = d.cuModuleLoadDataEx(&m, ptx.c_str(), 2, opt, val);
    log = buf;
    return r;
}

void open(Driver& d) {
    // 只从 System32 加载：不搜 exe 目录和当前目录，旁边放一个假的 nvcuda.dll 不会被加载
    d.dll = LoadLibraryExW(L"nvcuda.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!d.dll) {
        d.why = "没有 NVIDIA 显卡驱动（找不到 nvcuda.dll）";
        return;
    }
    bool all = bind(d.dll, d.cuInit, "cuInit") && bind(d.dll, d.cuDeviceGetCount, "cuDeviceGetCount") &&
               bind(d.dll, d.cuDeviceGet, "cuDeviceGet") && bind(d.dll, d.cuDeviceGetName, "cuDeviceGetName") &&
               bind(d.dll, d.cuDevicePrimaryCtxRetain, "cuDevicePrimaryCtxRetain") && bind(d.dll, d.cuCtxSetCurrent, "cuCtxSetCurrent") &&
               bind(d.dll, d.cuModuleLoadData, "cuModuleLoadData") && bind(d.dll, d.cuModuleGetFunction, "cuModuleGetFunction") &&
               bind(d.dll, d.cuMemAlloc, "cuMemAlloc_v2") && bind(d.dll, d.cuMemFree, "cuMemFree_v2") &&
               bind(d.dll, d.cuMemcpyHtoD, "cuMemcpyHtoD_v2") && bind(d.dll, d.cuMemcpyDtoH, "cuMemcpyDtoH_v2") &&
               bind(d.dll, d.cuLaunchKernel, "cuLaunchKernel") && bind(d.dll, d.cuCtxSynchronize, "cuCtxSynchronize") &&
               (bind(d.dll, d.cuDevicePrimaryCtxRelease, "cuDevicePrimaryCtxRelease_v2") ||
                bind(d.dll, d.cuDevicePrimaryCtxRelease, "cuDevicePrimaryCtxRelease"));
    if (!all) {
        d.why = "NVIDIA 驱动太旧（缺 CUDA 驱动 API 入口）";
        return;
    }
    bind(d.dll, d.cuModuleLoadDataEx, "cuModuleLoadDataEx");
    bind(d.dll, d.cuGetErrorName, "cuGetErrorName");
    CUresult r = d.cuInit(0);
    if (r) {
        d.why = "cuInit 失败：" + err_name(d, r);
        return;
    }
    int n = 0;
    if (d.cuDeviceGetCount(&n) || n < 1) {
        d.why = "没有 CUDA 显卡";
        return;
    }
    char name[256] = {};
    if ((r = d.cuDeviceGet(&d.dev, 0)) || (r = d.cuDeviceGetName(name, 255, d.dev))) {
        d.why = "读显卡信息失败：" + err_name(d, r);
        return;
    }
    d.name = name;
    if ((r = d.cuDevicePrimaryCtxRetain(&d.ctx, d.dev))) {
        d.why = "建 CUDA 上下文失败：" + err_name(d, r);
        return;
    }
    d.cuCtxSetCurrent(d.ctx);
    std::string body = strip_comments(PTX_FERMAT) + strip_comments(PTX_INTERP) + strip_comments(PTX_DAS) + strip_comments(PTX_SPLAT),
                head = strip_comments(PTX_HEAD), log;
    // fmc.cu 离线编译的三个入口与旧核共用一个模块，驱动与算例都不需要 CUDA 工具包。
    HMODULE module = reinterpret_cast<HMODULE>(&__ImageBase);
    HRSRC res = FindResourceW(module, MAKEINTRESOURCEW(101), MAKEINTRESOURCEW(10));
    const char* bytes = res ? static_cast<const char*>(LockResource(LoadResource(module, res))) : nullptr;
    std::string extra = bytes ? std::string(bytes, SizeofResource(module, res)) : "";
    size_t header = extra.find(".address_size 64");
    if (header == std::string::npos) {
        d.why = "缺少散射 PTX";
        d.cuDevicePrimaryCtxRelease(d.dev);
        return;
    }
    body += extra.substr(header + std::strlen(".address_size 64"));
    d.ptx_version = "7.0";
    r = load_module(d, head + body, d.mod, log);
    // 同 PwGpu.LoadPtx：驱动不认 PTX 版本号（222）时只往下改版本号再试，核函数不动；这几个核函数用到的指令 PTX 4.0（sm_50）就有
    for (const char* v : {"6.5", "6.4", "6.3", "6.2", "6.1", "6.0", "5.0", "4.3", "4.2", "4.1", "4.0"}) {
        if (r != CUDA_ERROR_UNSUPPORTED_PTX_VERSION) break;
        std::string h = head;
        h.replace(h.find("7.0"), 3, v);
        r = load_module(d, h + body, d.mod, log);
        d.ptx_version = std::string("7.0 → ") + v;
    }
    if (!r) r = d.cuModuleGetFunction(&d.fFermat, d.mod, "undt_fermat_tab");
    if (!r) r = d.cuModuleGetFunction(&d.fInterp, d.mod, "undt_tau_interp");
    if (!r) r = d.cuModuleGetFunction(&d.fDas, d.mod, "undt_das");
    if (!r) r = d.cuModuleGetFunction(&d.fSplat, d.mod, "undt_splat_dft");
    if (!r) r = d.cuModuleGetFunction(&d.fKirch, d.mod, "gpu_kirch_fmc");
    if (!r) r = d.cuModuleGetFunction(&d.fSeries, d.mod, "gpu_series_fmc");
    if (!r) r = d.cuModuleGetFunction(&d.fBounce, d.mod, "undt_bounce_tab");
    if (r) {
        d.why = "PTX 编译 / 加载失败：" + err_name(d, r) + (log.empty() ? "" : "，" + log.substr(0, 300));
        d.cuDevicePrimaryCtxRelease(d.dev);
        d.ctx = nullptr;
        return;
    }
    d.ok = true;
}

// 进程里只初始化一次（第一次建 ctx 时，JIT 约几十毫秒，驱动会缓存）。故意不释放：主上下文与模块随进程结束，和 pool.cpp 的线程池一样
Driver& drv() {
    static Driver* d = [] {
        Driver* p = new Driver;
        try {
            open(*p);
        } catch (...) {
            p->ok = false;
            p->why = "初始化 CUDA 时出错";
        }
        return p;
    }();
    return *d;
}

void ck(CUresult r, const std::string& what) {
    if (r) throw GpuError(what + " 失败：" + err_name(drv(), r));
}

void current() { ck(drv().cuCtxSetCurrent(drv().ctx), "设 CUDA 上下文"); }

// 显存缓冲：容量不够才重新分配（不保留内容），随 ctx 常驻，免得每帧 cuMemAlloc
struct DevBuf {
    CUdeviceptr p = 0;
    size_t cap = 0;
    DevBuf() = default;
    DevBuf(const DevBuf&) = delete;
    DevBuf& operator=(const DevBuf&) = delete;
    DevBuf(DevBuf&& o) noexcept : p(o.p), cap(o.cap) { o.p = 0, o.cap = 0; }
    DevBuf& operator=(DevBuf&& o) noexcept {
        std::swap(p, o.p);
        std::swap(cap, o.cap);
        return *this;
    }
    ~DevBuf() {
        if (p) drv().cuMemFree(p);
    }
    void need(size_t bytes) {
        if (p && bytes <= cap) return;
        if (p) drv().cuMemFree(p);
        p = 0;
        cap = 0;
        size_t n = std::max<size_t>(bytes, 256);
        ck(drv().cuMemAlloc(&p, n), "分配显存 " + std::to_string((n + (1 << 20) - 1) >> 20) + " MB");
        cap = n;
    }
    void put(const void* src, size_t bytes, size_t off = 0) { ck(drv().cuMemcpyHtoD(p + off, src, bytes), "上传到显存"); }
    template<class T, class S> T* upload(const std::vector<S>& src) {
        static_assert(sizeof(T) == sizeof(S), "设备数组元素大小");
        if (src.empty()) return nullptr;
        size_t bytes = src.size() * sizeof(S);
        need(bytes);
        put(src.data(), bytes);
        return reinterpret_cast<T*>(p);
    }
    void get(void* dst, size_t bytes) const { ck(drv().cuMemcpyDtoH(dst, p, bytes), "从显存取回"); }
};

// 参数类型必须与 PTX 的 .param 一一对应：CUdeviceptr ↔ .u64，uint32_t ↔ .u32，double ↔ .f64
template <class... A>
void launch(CUfunction f, unsigned gx, unsigned gy, unsigned bx, unsigned shared, A... a) {
    void* args[] = {static_cast<void*>(&a)...};
    ck(drv().cuLaunchKernel(f, gx, gy, 1, bx, 1, 1, shared, nullptr, args, nullptr), "启动核函数");
    ck(drv().cuCtxSynchronize(), "核函数执行");   // 核函数里的错误在这里报
}

inline uint32_t u32(size_t v) { return static_cast<uint32_t>(v); }
const size_t U32_MAX = 0xFFFFFFFFull;

}  // namespace

static_assert(sizeof(device::Scatter) == 152 && sizeof(device::Kirch) == 80 && sizeof(device::Series) == 24, "PTX 参数布局");

struct Gpu {
    DevBuf bb, px, pz, out, ex, ez, gx, gz, ts[12], e[12], ta, bp, w, tw, wk, bins, pairs, sout;   // CTFM 多视图：6 条声路 × 发射点 / 阵元两套表
    std::vector<std::pair<uint64_t, DevBuf>> tabs;   // 走时表的显存副本（按 TauTab 的 id，最近用的在后，最多 16 张）
    DevBuf X, V, R, f, sk, G, dG, ei, es, Ea, Eb, coeff, pre, psi, chi, orders, tips, ptd, d2;
    device::Scatter scatter{};
    uint64_t bb_gen = 0;                             // 显存里的基带迹是第几代（引擎每算一次基带加一）
    ~Gpu() { drv().cuCtxSetCurrent(drv().ctx); }    // 成员（显存）在这之后释放，要先设当前上下文
};

void GpuDel::operator()(Gpu* g) const noexcept { delete g; }

static std::string env_backend() {
    wchar_t buf[32] = {};
    DWORD n = GetEnvironmentVariableW(L"UNDT_BACKEND", buf, 32);   // Win32 进程环境：/MT 静态 CRT 的 getenv 看不到宿主进程后来设的值
    std::string s;
    for (DWORD k = 0; k < n && k < 31; ++k) s += (char)std::tolower(buf[k] < 128 ? (int)buf[k] : '?');
    return s;
}

GpuPtr gpu_open(std::string& info) {
    std::string cpu = "CPU (" + std::to_string(n_threads()) + " threads)", want = env_backend();
    if (want == "cpu") {
        info = cpu;
        return GpuPtr();
    }
    Driver& d = drv();
    if (!d.ok) {
        info = cpu + " · GPU 不可用：" + d.why;
        return GpuPtr();
    }
    try {
        current();
        GpuPtr g(new Gpu);
        const GTab& t = gtab();
        g->scatter.G = g->G.upload<device::Z>(t.g);
        g->scatter.dG = g->dG.upload<device::Z>(t.d);
        g->scatter.npu = GTab::NPU;
        info = "CUDA: " + d.name;
        return g;
    } catch (const GpuError& e) {
        info = cpu + " · GPU 不可用：" + e.what();
        return {};
    }
}

void gpu_begin_flaw(Gpu& g, const cd* X, size_t n) {
    current();
    g.X.need(n * sizeof(cd));
    g.X.put(X, n * sizeof(cd));
    g.scatter.X = reinterpret_cast<device::Z*>(g.X.p);
}
void gpu_end_flaw(Gpu& g, cd* X, size_t n) { g.X.get(X, n * sizeof(cd)); }

void gpu_fields(Gpu& g, const Fields& fl, const Freq& f, const std::vector<double>& sk) {
    auto& s = g.scatter;
    s.V = g.V.upload<device::Z>(fl.V);
    s.R = g.R.upload<double>(fl.R);
    s.f = g.f.upload<double>(f.f);
    s.sk = g.sk.upload<double>(sk);
    s.nf = (int)f.size();
}

static void scatter_group(Gpu& g, const Grp& group, int N, double weight, bool line, const std::vector<cd>& Ea, const std::vector<cd>& Eb) {
    auto& s = g.scatter;
    s.N = N;
    s.ei = g.ei.upload<device::Z>(group.ei);
    s.es = g.es.upload<device::Z>(group.es);
    s.Ea = g.Ea.upload<device::Z>(Ea);
    s.Eb = g.Eb.upload<device::Z>(Eb);
    s.weight = weight;
    s.same = group.a == group.b;
    s.line = line;
    s.na = (int)group.Pa.size();
    s.nb = (int)group.Pb.size();
    std::copy(group.Pa.begin(), group.Pa.end(), s.pa);
    std::copy(group.Pb.begin(), group.Pb.end(), s.pb);
}

template<class Params>
static void scatter_launch(CUfunction fn, const device::Scatter& s, const Params& p, int terms, CancelFlag c) {
    // 大孔、多面元的块按收发对分批，限制一次核函数耗时，也给取消留出检查点。
    int chunk = (int)std::max<int64_t>(1, 100000000LL / ((int64_t)terms * s.na * s.nb * s.nf));
    for (int q = 0; q < s.N*s.N; q += chunk) {
        check(c);
        launch(fn, (s.nf + 127) / 128, std::min(s.N*s.N-q, chunk), 128, 0, s, p, q);
    }
}

void gpu_kirch_fmc(Gpu& g, const Grp& group, int N, double weight, bool line, const std::vector<cd>& Ea, const std::vector<cd>& Eb,
                   const KaPre& ka, const PtdPre& ptd, CancelFlag c) {
    scatter_group(g, group, N, weight, line, Ea, Eb);
    device::Kirch p{};
    std::vector<int> m;
    for (const Run& r : ka.s->runs) m.push_back(r.m);
    p.M = g.coeff.upload<device::Z>(ka.M);
    p.psi = g.psi.upload<double>(ka.psi);
    p.chi = g.chi.upload<double>(ka.chi);
    p.m = g.orders.upload<int>(m);
    p.runs = ka.R;
    p.pre = g.pre.upload<device::Z>(ka.pre);
    if (!ptd.pre.empty()) {
        std::vector<V2> tips;
        for (const auto& tip : ka.s->tips) {
            tips.push_back(tip.first);
            tips.push_back(tip.second);
        }
        p.ntip = (int)ka.s->tips.size();
        p.tips = g.tips.upload<device::Z>(tips);
        p.ptd = g.ptd.upload<device::Z>(ptd.pre);
        p.d2 = g.d2.upload<double>(ptd.d2);
        p.tip_phase = 2 * PI / ptd.c_in;
    }
    scatter_launch(drv().fKirch, g.scatter, p, p.runs, c);
}

void gpu_series_fmc(Gpu& g, const Grp& group, int N, double weight, bool line, const std::vector<cd>& Ea, const std::vector<cd>& Eb,
                    const SdhSeries& series, const std::vector<cd>& fac, CancelFlag c) {
    scatter_group(g, group, N, weight, line, Ea, Eb);
    const auto& co = group.a == group.b ? series.same : series.conv;
    std::vector<cd> coeff(co.size());              // 连续线程读相邻频点，同一阶的系数放在一起
    for (size_t k = 0; k < fac.size(); ++k)
        for (int n = 0; n < series.Nmax; ++n) coeff[n * fac.size() + k] = co[k * series.Nmax + n];
    device::Series p{g.coeff.upload<device::Z>(coeff), g.pre.upload<device::Z>(fac), g.orders.upload<int>(series.Nf)};
    scatter_launch(drv().fSeries, g.scatter, p, series.Nmax, c);
}

static DevBuf* dev_find(Gpu& g, uint64_t id) {
    for (size_t k = 0; k < g.tabs.size(); ++k)
        if (g.tabs[k].first == id) {
            std::rotate(g.tabs.begin() + (long long)k, g.tabs.begin() + (long long)k + 1, g.tabs.end());   // 挪到最后（最近用）
            return &g.tabs.back().second;
        }
    return nullptr;
}

void gpu_keep_tab(Gpu& g, const GpuTab& t) {
    current();
    if (dev_find(g, t.id)) return;
    DevBuf b;
    size_t bytes = (size_t)t.n * t.Pg * 8;
    b.need(bytes);
    b.put(t.tt, bytes);
    if (g.tabs.size() >= 16) g.tabs.erase(g.tabs.begin());
    g.tabs.emplace_back(t.id, std::move(b));
}

void gpu_tau_table(Gpu& g, uint64_t id, const std::vector<V2>& el, const std::vector<double>& gx, const std::vector<double>& gz, double c1,
                   double ca, double cb, Path path, double T, double* tt, CancelFlag cancel) {
    current();
    Driver& d = drv();
    size_t N = el.size(), ngz = gz.size(), Pg = gx.size() * ngz, n = N * Pg;
    if (n >= U32_MAX) throw GpuError("走时表太大（" + std::to_string(n) + " 条声线）");
    std::vector<double> ex(N), ez(N);
    for (size_t i = 0; i < N; ++i) ex[i] = el[i].x, ez[i] = el[i].z;
    g.ex.need(N * 8);
    g.ex.put(ex.data(), N * 8);
    g.ez.need(N * 8);
    g.ez.put(ez.data(), N * 8);
    g.gx.need(gx.size() * 8);
    g.gx.put(gx.data(), gx.size() * 8);
    g.gz.need(ngz * 8);
    g.gz.put(gz.data(), ngz * 8);
    DevBuf tab;
    tab.need(n * 8);
    const size_t CH = (size_t)1 << 22;   // 每次启动至多 4M 条声线：单次核函数远短于 Windows 的 2 s 显卡看门狗
    for (size_t k0 = 0; k0 < n; k0 += CH) {
        check(cancel);
        size_t k1 = std::min(n, k0 + CH);
        if (path.conv())
            launch(d.fBounce, u32((k1-k0+255)/256), 1, 256, 0, tab.p, g.ex.p, g.ez.p, g.gx.p, g.gz.p, u32(k0), u32(k1), u32(Pg),
                   u32(ngz), c1, ca, cb, T);
        else
            launch(d.fFermat, u32((k1-k0+255)/256), 1, 256, 0, tab.p, g.ex.p, g.ez.p, g.gx.p, g.gz.p, u32(k0), u32(k1), u32(Pg),
                   u32(ngz), c1, ca, 2*T, (uint32_t)(path.n == 2));
    }
    tab.get(tt, n * 8);
    if (g.tabs.size() >= 16) g.tabs.erase(g.tabs.begin());
    g.tabs.emplace_back(id, std::move(tab));
}

void gpu_das(Gpu& g, const cf* bb, uint64_t gen, int A, int N, int n, double fs, double th, double s0, const GpuTab* tabs, int ntab,
             const std::vector<V2>& pts, const GpuView* views, int nv, float* out, CancelFlag cancel) {
#ifdef UNDT_TEST_HOOKS
    // 测试用：环境变量 UNDT_GPU_FAULT 存在时模拟显卡出错，检查引擎整帧改用 CPU 的回退（tests/test_native_parity.py）
    if (GetEnvironmentVariableW(L"UNDT_GPU_FAULT", nullptr, 0)) throw GpuError("模拟的显卡故障（UNDT_GPU_FAULT）");
#endif
    current();
    Driver& d = drv();
    if (ntab > 12) throw GpuError("内部错误：一次 DAS 至多 12 张走时表");
    size_t P = pts.size(), nb = (size_t)A * N * n;
    if (nb + n >= U32_MAX) throw GpuError("FMC 太大（" + std::to_string(nb) + " 个采样）");
    if (g.bb_gen != gen) {                   // 每帧 FMC 变了才传一次（所有视图共用）
        g.bb_gen = 0;
        g.bb.need(nb * 8);
        g.bb.put(bb, nb * 8);
        g.bb_gen = gen;
    }
    std::vector<double> x(P), z(P);
    for (size_t p = 0; p < P; ++p) x[p] = pts[p].x, z[p] = pts[p].z;
    g.px.need(P * 8);
    g.px.put(x.data(), P * 8);
    g.pz.need(P * 8);
    g.pz.put(z.data(), P * 8);
    CUdeviceptr tp[12] = {};
    for (int t = 0; t < ntab; ++t) {                 // 表由 gpu_keep_tab 先放进显存（主机上的表可能已被后建的表挤掉，这里不再读它）
        DevBuf* b = dev_find(g, tabs[t].id);
        if (!b) throw GpuError("内部错误：走时表不在显存里");
        tp[t] = b->p;
    }
    const size_t CH = (size_t)1 << 18;   // 像素分块：每块的走时、相位 n_表·CH 个，显存与单次核函数时长都有界
    size_t ch = std::min(P, CH);
    if ((size_t)N * ch >= U32_MAX) throw GpuError("像素块太大");
    for (int t = 0; t < ntab; ++t) {
        g.ts[t].need((size_t)tabs[t].n * ch * 8);
        g.e[t].need((size_t)tabs[t].n * ch * 8);
    }
    g.out.need((size_t)nv * P * 4);
    for (size_t p0 = 0; p0 < P; p0 += CH) {
        check(cancel);
        size_t m = std::min(CH, P - p0);
        for (int t = 0; t < ntab; ++t)
            launch(d.fInterp, u32((m + 255) / 256), 1, 256, 0, tp[t], g.px.p + p0 * 8, g.pz.p + p0 * 8, g.ts[t].p, g.e[t].p,
                   (uint32_t)tabs[t].n, u32(m), (uint32_t)tabs[t].ngx, (uint32_t)tabs[t].ngz, tabs[t].xc, tabs[t].gx0, tabs[t].gz0,
                   tabs[t].H, fs, th);
        for (int v = 0; v < nv; ++v) {
            int a = views[v].tx, b = views[v].rx;
            launch(d.fDas, u32((m + 127) / 128), 1, 128, 0, g.bb.p, g.ts[a].p, g.e[a].p, g.ts[b].p, g.e[b].p,
                   g.out.p + ((size_t)v * P + p0) * 4, (uint32_t)A, (uint32_t)N, (uint32_t)n, u32(m), (uint32_t)views[v].mode, s0);
        }
    }
    g.out.get(out, (size_t)nv * P * 4);
}

bool gpu_splat(Gpu& g, int N, size_t G, int K, int M, const std::vector<std::vector<double>>& ta, const std::vector<std::vector<cf>>& Bp,
               const std::vector<std::vector<float>>& W, const std::vector<int>& bins, const std::vector<double>& wk, cd* X,
               CancelFlag cancel) {
    // shortcut: 一个块把 Kc 个节点的 s[M] 放进默认 48 KB 共享内存；M > 6144（很长的采集窗）时一个节点都放不下，返回 false 走 CPU。
    //           要支持就把 M 分段或用 cuFuncSetAttribute 开到 99 KB
    int Kc = std::min(K, 49152 / (M * 8));
    size_t NG = (size_t)N * G, nF = bins.size();
    if (Kc < 1 || 2 * NG * K >= U32_MAX || 4 * G * K >= U32_MAX) return false;
    current();
    Driver& d = drv();
    int npair = N * (N + 1) / 2, nch = (K + Kc - 1) / Kc;
    g.ta.need(2 * NG * 8);
    for (int v = 0; v < 2; ++v) g.ta.put(ta[v].data(), NG * 8, v * NG * 8);
    g.bp.need(2 * NG * K * 8);
    for (int v = 0; v < 2; ++v) g.bp.put(Bp[v].data(), NG * K * 8, v * NG * K * 8);
    g.w.need(4 * G * K * 4);
    for (int ab = 0; ab < 4; ++ab) g.w.put(W[ab].data(), G * K * 4, ab * G * K * 4);
    std::vector<cf> tw(M);
    for (int m = 0; m < M; ++m) tw[m] = cf(std::polar(1.0, 2 * PI * m / M));
    g.tw.need(M * 8);
    g.tw.put(tw.data(), M * 8);
    std::vector<float> wkf(wk.size());
    for (size_t k = 0; k < wk.size(); ++k) wkf[k] = (float)wk[k];
    g.wk.need(wkf.size() * 4);
    g.wk.put(wkf.data(), wkf.size() * 4);
    g.bins.need(nF * 4);
    g.bins.put(bins.data(), nF * 4);
    std::vector<int32_t> pr;
    pr.reserve(2 * (size_t)npair);
    for (int i = 0; i < N; ++i)
        for (int j = i; j < N; ++j) pr.push_back(i), pr.push_back(j);
    g.pairs.need(pr.size() * 4);
    g.pairs.put(pr.data(), pr.size() * 4);
    size_t no = (size_t)nch * npair * nF;
    g.sout.need(no * 8);
    check(cancel);
    launch(d.fSplat, (unsigned)npair, (unsigned)nch, 256, u32((size_t)Kc * M * 8), g.ta.p, g.bp.p, g.w.p, g.tw.p, g.wk.p, g.bins.p, g.pairs.p,
           g.sout.p, (uint32_t)N, u32(G), (uint32_t)K, (uint32_t)M, u32(nF), (uint32_t)Kc, (uint32_t)npair);
    std::vector<cf> o(no);
    g.sout.get(o.data(), no * 8);
    parallel_for(npair, [&](int64_t q0, int64_t q1) {
        for (int64_t q = q0; q < q1; ++q) {
            int i = pr[2 * (size_t)q], j = pr[2 * (size_t)q + 1];
            cd* x1 = X + ((size_t)i * N + j) * nF;
            cd* x2 = X + ((size_t)j * N + i) * nF;
            for (size_t k = 0; k < nF; ++k) {
                cd v = 0;
                for (int c = 0; c < nch; ++c) v += cd(o[((size_t)c * npair + (size_t)q) * nF + k]);
                x1[k] += v;
                if (j != i) x2[k] += v;
            }
        }
    }, cancel);
    return true;
}

}  // namespace undt
