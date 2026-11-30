/* undt_api.h — undt 半解析超声仿真成像原生内核（bin\undt.dll）的纯 C ABI。
 *
 * 数学定义以 Python 黄金基准库 undt（仓库 python\undt\）为准，本目录 SPEC.md 记录两边必须一致的规则；
 * python\tests\test_native_parity.py 用 ctypes 加载本 DLL 逐函数、逐像素对拍。
 *
 * 约定（与 Python 一致）：
 *   - 全部 SI 单位（m、s、Hz、kg/m³），角度为度；唯一例外：材料衰减 att_l / att_t 为 dB/mm（@ f_ref）。
 *   - 坐标：x 沿工件上表面向右，z 向下为正，上表面 z = 0，底面 z = T，楔块在 z < 0；y 沿焊缝（出平面）。
 *   - 展开坐标：成像网格 z ∈ (T, 2T] 是经一次底面反射的镜像区，真实深度 2T − z。
 *   - 复数数组按 (re, im) 交错存放；图像、A 扫为 float32，其余 double。
 *   - 结构体只用 int32 / double / 指针，自然对齐（MSVC x64 默认，C# StructLayout.Sequential、ctypes.Structure 直接映射）。
 *
 * 线程：一个 undt_ctx 同一时刻只能被一个线程调用；内核内部自带固定线程池。不同 ctx 互不影响（各自的缓存）。
 * 取消：job.cancel 指向调用方的 int32，非 0 时内核在各阶段边界（每个缺陷 / 频率块 / 图像行块）尽快返回 UNDT_CANCELLED。
 * 内存：result 里的指针都指向 ctx 内部缓冲，到同一 ctx 下一次 undt_compute 或 undt_destroy 前有效，调用方自己拷走。
 */
#ifndef UNDT_API_H
#define UNDT_API_H

#include <stdint.h>

#ifdef _WIN32
#  ifdef UNDT_BUILD
#    define UNDT_API __declspec(dllexport)
#  else
#    define UNDT_API __declspec(dllimport)
#  endif
#  define UNDT_CALL __cdecl
#else
#  define UNDT_API __attribute__((visibility("default")))
#  define UNDT_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define UNDT_ABI_VERSION 3          /* 3：job 加 want_views、t0；result 加 t0、n_views、view_bits、view_images；接触式开放全部模式（SPEC §10） */

enum { UNDT_OK = 0, UNDT_CANCELLED = 1, UNDT_ERROR = -1 };
enum { UNDT_MODE_SSCAN = 0, UNDT_MODE_TFM = 1, UNDT_MODE_MULTIVIEW = 2, UNDT_MODE_BEAM = 3 };
enum { UNDT_DISPLAY_ENVELOPE = 0, UNDT_DISPLAY_RF = 1 };          /* RF 只支持 sscan */
enum { UNDT_WAVE_L = 0, UNDT_WAVE_T = 1 };
enum { UNDT_KIND_ENVELOPE = 0, UNDT_KIND_RF = 1, UNDT_KIND_FIELD_CW = 2, UNDT_KIND_FIELD_RF = 3 };
enum { UNDT_LEG_DIRECT = 0, UNDT_LEG_SKIP = 1 };
/* 缺陷类型。挤出型（沿 y 为线状，截面内按 2D 散射 × 线状 2.5D 因子）：SDH、CRACK、POLYLINE、NOTCH、HOLE、POLYGON；
 * 点状（3D，出平面按点目标 Fresnel 因子，见 SPEC.md §3）：PORE（球形气孔）、FBH（平底孔圆盘）。点状缺陷要求 probe.elevation > 0。 */
enum { UNDT_FLAW_SDH = 0, UNDT_FLAW_PORE = 1, UNDT_FLAW_CRACK = 2, UNDT_FLAW_POLYLINE = 3, UNDT_FLAW_NOTCH = 4,
       UNDT_FLAW_FBH = 5, UNDT_FLAW_HOLE = 6, UNDT_FLAW_POLYGON = 7 };

typedef struct undt_ctx undt_ctx;

/* 材料（同 undt.materials.Material）。ct = 0 为流体（楔块近似）。dispersion ≠ 0：Kramers-Kronig 因果色散。 */
typedef struct undt_material {
    double rho, cl, ct;
    double att_l, att_t;      /* dB/mm @ f_ref */
    double f_ref, att_n;      /* α ∝ f^att_n */
    int32_t dispersion;
    int32_t _pad;
} undt_material;

/* 楔块上的线阵探头（同 undt.probe.WedgeArray）+ 沿焊缝位置 y。无楔块（接触式）时 wedge_deg = height = 0。 */
typedef struct undt_probe {
    int32_t n_el;             /* 1..128 */
    int32_t n_seg;            /* 每阵元子线源数，≥ 1 */
    int32_t miller_pursey;    /* 接触式 P 波指向性开关 */
    int32_t _pad;
    double pitch, width;      /* 阵元间距 / 宽度 */
    double f0, bw;            /* 中心频率 / −6 dB 相对带宽 */
    double wedge_deg, height; /* 阵列面倾角 / 阵列中心离工件表面高度 */
    double x_center;          /* 阵列中心 x */
    double elevation;         /* 阵元长度（y 向）；> 0 做 2.5D / 点目标出平面修正，0 = 纯 2D */
    double y;                 /* 探头沿焊缝位置：决定截面 */
} undt_probe;

/* 一个缺陷。各类型用到的字段：
 *   SDH      x, z, radius, y0..y1                                       横通孔弹性精确级数
 *   PORE     x, z, radius, y0 = 球心 y                                  球形气孔：真实半径的级数 × 球面适配 × 点目标出平面因子
 *   CRACK    x, z, length, angle_deg, tip_diffraction, n_pts, y0..y1    n_pts = 0：max(8, ceil(length / (c_wave/f0/16)))
 *   POLYLINE vertices, n_vertices ≥ 2, step, tip_diffraction, y0..y1
 *   NOTCH    x（槽中心）, z_mouth（0 或 T）, z_tip, width, step, y0..y1
 *   FBH      x, z, length = 直径, angle_deg, step, y0 = 圆盘中心 y      圆盘反射面（点状）
 *   HOLE     x, z, radius, n_pts（0 = 256）, y0..y1                      圆形空腔弹性 Kirchhoff
 *   POLYGON  vertices, n_vertices ≥ 3, step, y0..y1
 * step = 0 取默认 0.05 mm。挤出型 y0 ≤ probe.y ≤ y1 时在截面内（参与计算）；点状缺陷总是参与计算（离面由出平面因子衰减），
 * 截面内列表（result.in_section）按 |probe.y − y0| < 半径（PORE）/ 直径的一半（FBH）判定。 */
typedef struct undt_flaw {
    int32_t type;
    int32_t tip_diffraction;
    int32_t n_pts;
    int32_t n_vertices;
    const double* vertices;   /* n_vertices × (x, z)，绝对坐标 */
    double x, z;
    double radius;
    double length;
    double angle_deg;
    double y0, y1;
    double z_mouth, z_tip, width;
    double step;
} undt_flaw;

/* 一个作业。没有默认值：调用方给全（Python 引擎作业 JSON 的默认值见 docs\引擎接口协议.md）。has_* = 0 时对应字段忽略。 */
typedef struct undt_job {
    int32_t mode;             /* UNDT_MODE_* */
    int32_t display;          /* UNDT_DISPLAY_*（只对 sscan） */
    int32_t wave;             /* UNDT_WAVE_*：聚焦法则、成像与参考波型；接触式只支持 L */
    int32_t all_modes;        /* 1：缺陷与底面都算 L、T 及 L↔T 转换的全部对称配对声路；0：只算 wave 波 */
    int32_t backwall;         /* 底面直接回波 */
    int32_t has_wedge;        /* 0 = 接触式：探头贴 z = 0，wedge_deg = height = 0，wave 只能 L；全部模式都支持（SPEC §10.2） */
    int32_t has_reverb;       /* 楔块近表面混响杂波 */
    int32_t has_noise;        /* 电子噪声（固定绝对 rms） */
    int32_t has_ascan;        /* 要 ascan_angle 那条声线的 A 扫与深度 ↔ 时刻表（beam 模式下即声束角，必须给） */
    int32_t has_point;        /* 读 (point_x, point_z) 最近像素 */
    int32_t has_time;         /* 仅 beam：给了就是该时刻的脉冲声场快照（实部），否则 f0 连续波幅值 */
    int32_t has_focus;        /* 0 = 扇扫平面波偏转（不聚焦） */
    int32_t n_flaws;
    uint32_t view_mask;       /* 多视图成像：L,T,LL,LT,TL,TT 的 (a,b), a<=b 按字典序占 bit 0..20；
                                0 = wave 的旧四方向。沿用 ABI 1 的填充字，后续字段偏移一致。 */
    undt_probe probe;
    undt_material wedge;      /* has_wedge = 1 时用 */
    undt_material part;
    double T;                 /* 板厚 */
    double roughness;         /* 底面均方根粗糙度 σ（m）：底面回波与缺陷经底面的声路都乘相干损耗 */
    double speckle_eta;       /* 晶粒散斑强度 η（1/m）；0 = 无散斑（档位值见 undt_speckle_eta） */
    double reverb_db;         /* 混响起始 rms 相对确定性 FMC 峰值（fmc_peak）的 dB */
    double noise_rms;         /* 电子噪声 rms，绝对值（与 result.fmc_peak 同单位，通常取参考孔的 fmc_peak × 10^(−SNR/20)） */
    double fs;                /* 采样率；0 = 按探头频带自动（SPEC.md §5） */
    double grid_x0, grid_x1, grid_z0, grid_z1, grid_step;   /* 成像网格（展开坐标），x = x0 + k·step（k·step ≤ x1 − x0 + step/2） */
    double ang0, ang1, dang;  /* 扇扫角度范围与步长（°，折射角） */
    double focus_depth;       /* 扇扫聚焦深度（沿主声线，m），has_focus = 1 时用 */
    double ascan_angle;
    double point_x, point_z;
    double time;
    const undt_flaw* flaws;   /* n_flaws 个 */
    const volatile int32_t* cancel;   /* 可为 NULL；非 0 = 请中止 */
    /* ---- ABI 3 ---- */
    int32_t want_views;       /* 1 且 mode = MULTIVIEW：另返全部合法单视图（有楔块 21 个，接触式 L-L、L-LL、LL-LL 3 个），
                                 FMC 与走时表照常复用；其他模式忽略。0 = 不返，零额外开销（SPEC §10.1） */
    int32_t _pad3;
    double t0;                /* 采集窗起点（s）：0 = 从 0 起（同 ABI 2，逐位相同）；< 0 = 自动（按全部回波最早到达的下界裁掉前段）；
                                 > 0 = 请求的门延迟，实际取 min(t0, 安全上界)。实际值写 result.t0（SPEC §10.3） */
} undt_job;

typedef struct undt_peak {
    double x, z, value;       /* 网格坐标（展开）与值 */
    double z_real;            /* 真实深度：z ≤ T 为 z，否则 2T − z */
    int32_t ix, iz;           /* 像素下标 */
    int32_t leg;              /* UNDT_LEG_* */
    int32_t _pad;
} undt_peak;

typedef struct undt_result {
    int32_t status;           /* UNDT_OK / UNDT_CANCELLED / UNDT_ERROR（同 undt_compute 返回值） */
    int32_t kind;             /* UNDT_KIND_* */
    int32_t nx, nz;
    double x0, z0, step;      /* 第 j 列 x = x0 + j·step，第 i 行 z = z0 + i·step */
    const float* image;       /* nz × nx 行优先；NaN = 无数据（扇区外、多视图 z > T） */
    double max_abs;           /* |image| 最大值 */
    undt_peak envelope_peak;  /* 包络（|解析信号|，声场为 |值|）最大处 */
    undt_peak display_peak;   /* 实际输出数组 |image| 最大处（display = RF 时是 |实部| 的峰，与 envelope_peak 可不同） */
    int32_t n_in_section;
    int32_t n_ascan;          /* A 扫点数（has_ascan 且非 beam 模式时 > 0；ABI 3 起接触式也有） */
    const int32_t* in_section;/* 截面内缺陷在 job.flaws 中的下标 */
    double ang0, ang1, dang;  /* sscan 实际角度轴；其他模式为 NaN */
    double angle;             /* A 扫 / 声束角；没有为 NaN */
    const float* ascan_rf;    /* n_ascan */
    const float* ascan_env;   /* n_ascan */
    double ascan_t0, ascan_dt;
    double ray_exit_x, ray_tan;
    const double* ray_t;      /* nz 个：图像第 i 行深度 z_i 在所选声线上（x = exit_x + z_i·tan）对应的 A 扫时刻 2·min(δ + τ) */
    double point_value;       /* NaN = 网格外或无数据 */
    int32_t point_ix, point_iz;
    double fs;                /* 实际采样率 */
    double fmc_peak;          /* 确定性 FMC（缺陷 + 底面 + 散斑，不含混响、噪声）|rf| 最大值 */
    const double* fmc;        /* n_el × n_el × n_t 行优先的 FMC 实信号（含混响、噪声），对拍用；beam 模式为 NULL。
                                 undt_compute_v5 带 CTFM 发射计划时是 n_shots × n_el × n_t（见文件末 ABI 5） */
    int32_t n_t;
    int32_t n_el;
    double fmc_ms;            /* 本次重算 FMC 的耗时（命中缓存为 0） */
    double total_ms;
    char error[512];          /* UTF-8，status = UNDT_ERROR 时为原因 */
    /* ---- ABI 3 ---- */
    double t0;                /* 实际采集窗起点（s，fs 采样格上）：fmc 第 k 个样点、A 扫第 k 个点的时刻都是 t0 + k/fs；beam 模式为 0 */
    int32_t n_views;          /* want_views = 1 且 multiview：返回的单视图张数（21 或 3）；否则 0 */
    uint32_t view_bits;       /* 返回了哪些视图（view_mask 的位）；view_images 按位号升序排列 */
    const float* view_images; /* n_views × nz × nx 行优先：各自等于 view_mask = 1<<位 时的 image（包络，z > T 为 NaN）；
                                 image 本身仍是 view_mask 所选视图的逐像素最大，与 want_views = 0 逐位相同 */
} undt_result;

UNDT_API int32_t UNDT_CALL undt_abi_version(void);
/* 建 ctx 时按环境变量 UNDT_BACKEND 选计算后端：auto（默认）| gpu | cpu。auto / gpu：有 NVIDIA 显卡且驱动能 JIT 内嵌 PTX 就用 CUDA
 * （只调系统自带的 nvcuda.dll，运行时加载，不需要 CUDA 工具包），否则静默用 CPU 多线程；cpu：总用 CPU。
 * 用 GPU 的部分：走时表 Fermat 二分、TFM / 多视图 DAS、晶粒散斑 splat；其余（缺陷散射、FFT、扇扫）仍在 CPU。
 * 计算中途 CUDA 出错时该 ctx 永久改用 CPU 并整帧重算（结果照常返回，undt_backend_info 写明原因）。 */
UNDT_API undt_ctx* UNDT_CALL undt_create(void);
/* 本 ctx 实际用的后端（UTF-8，ctx 存续期间有效）："CUDA: <显卡名>" 或 "CPU (<n> threads)"，没用上 GPU 时后面加「 · 原因」。 */
UNDT_API const char* UNDT_CALL undt_backend_info(const undt_ctx* ctx);
UNDT_API void UNDT_CALL undt_destroy(undt_ctx* ctx);
/* 算一个作业，写 *out；返回 out->status。参数不合法返回 UNDT_ERROR 并写 out->error，不崩溃、不抛异常。 */
UNDT_API int32_t UNDT_CALL undt_compute(undt_ctx* ctx, const undt_job* job, undt_result* out);

/* 预设材料：rexolite、pmma、water、fine_steel、carbon_steel、coarse_steel、aluminium（同 undt.materials.MATERIALS）。
 * typical_eta 可为 NULL：该材料的典型散斑 η（楔块材料为 0）。找不到返回 −1。 */
UNDT_API int32_t UNDT_CALL undt_material_preset(const char* name, undt_material* out, double* typical_eta);
/* 散斑档位 none / low / medium / high → η（1/m）；未知档位返回 −1。 */
UNDT_API double UNDT_CALL undt_speckle_eta(const char* level);

/* ---------- 逐函数对拍入口（tests/test_native_parity.py 用；mode 参数为 UNDT_WAVE_*） ---------- */
/* 复波数 k_c(f)：out[2n]。 */
UNDT_API int32_t UNDT_CALL undt_wavenumber(const undt_material* m, int32_t mode, int32_t n, const double* f, double* out);
/* 流体 m1 → 固体 m2 透射：out[6n] = (Tp, Ts, R) 复数。 */
UNDT_API int32_t UNDT_CALL undt_t_fluid_solid(int32_t n, const double* sin1, const undt_material* m1, const undt_material* m2, double* out);
/* 自由面反射矩阵：out[8n] = (R_PP, R_PS, R_SP, R_SS) 复数。 */
UNDT_API int32_t UNDT_CALL undt_r_free_matrix(int32_t n, const double* sin_inc, const undt_material* m, int32_t mode, double* out);
/* 经底面反射一次的 Fermat 声线：src、pts 各 n × (x, z)；out[9n] = (t, r1, ra, rb, sin1, sina, sinb, xi, xb)。 */
UNDT_API int32_t UNDT_CALL undt_fermat_bounce(int32_t n, const double* src, const double* pts, double c1, double ca, double cb,
                                              double T, double* out);
/* 整数阶 J_n(x)、Y_n(x)，n = 0..nmax：j[nmax+1]、y[nmax+1]。 */
UNDT_API int32_t UNDT_CALL undt_bessel_jy(int32_t nmax, double x, double* j, double* y);
/* Fresnel 积分（scipy.special.fresnel 约定）：out[2n] = (S, C)。 */
UNDT_API int32_t UNDT_CALL undt_fresnel(int32_t n, const double* x, double* out);
/* 单个缺陷的远场散射幅值（不含出平面因子；PORE 为级数 × 球面适配，FBH 为弦长加权 Kirchhoff，见 SPEC.md §3）：
 * e_i[2na]、e_s[2nb] 为单位方向，f[nf] 为频率；out[2·nf·na·nb]，下标 (f, a, b) 行优先。 */
/* crack_step：CRACK 的 n_pts = 0 时的面元间距（作业里是 c_wave / f0 / 16）。 */
UNDT_API int32_t UNDT_CALL undt_scatter(const undt_flaw* flaw, const undt_material* part, int32_t mode_in, int32_t mode_out,
                                        double crack_step, int32_t nf, const double* f, int32_t na, const double* e_i,
                                        int32_t nb, const double* e_s, double* out);

/* x64 下的结构体大小（字节），C# Marshal.SizeOf 与 ctypes.sizeof 必须相同：
 * undt_material 64，undt_probe 88，undt_flaw 112，undt_job 456，undt_peak 48，undt_result 856。
 * ABI 3 新字段的偏移：job.want_views 440、job.t0 448；result.t0 832、n_views 840、view_bits 844、view_images 848。 */

/* ---- ABI 4 增量（SPEC §12）：v3 的导出与结构体一字节不变；下列入口运行时探测（GetProcAddress / ctypes hasattr），缺了就不许跑标定模式 ---- */
enum { UNDT_AMP_LEGACY_VIRTUAL_REF = 0, UNDT_AMP_CALIBRATED_LINEAR_RF = 1 };
enum { UNDT_SPECTRUM_FULL_TWO_WAY_CHAIN = 1 };
typedef struct undt_spectrum_desc_v4 {
    int32_t struct_size;      /* = sizeof(undt_spectrum_desc_v4) = 48 */
    int32_t kind;             /* UNDT_SPECTRUM_FULL_TWO_WAY_CHAIN */
    int32_t count;            /* 频点数 ≥ 2 */
    int32_t flags;            /* 保留，须为 0 */
    const double* f_hz;       /* count 个：有限、≥ 0、严格递增 */
    const double* re;         /* S_cal 实部、虚部：e^{-iωt} 约定的最终双程整链物理相量（直接替换名义谱） */
    const double* im;
    double interp_delay_s;    /* 有限；只用于去线性相位后插值，不额外叠加传播延时 */
} undt_spectrum_desc_v4;
typedef struct undt_spectrum_handle undt_spectrum_handle;
/* 校验 desc（struct_size = 48、kind = 1、flags = 0、2 ≤ count ≤ 1000000、指针非空、数值有限、f_hz[0] ≥ 0 且严格递增），
 * 返回前拷贝数组，*out 为不可变句柄（进程内唯一编号进 FMC 缓存键，ctx 不存句柄指针）。不合法返回 UNDT_ERROR 且 *out = NULL。 */
UNDT_API int32_t UNDT_CALL undt_spectrum_create_v4(const undt_spectrum_desc_v4* desc, undt_spectrum_handle** out);
/* NULL 为空操作。只在用到它的 undt_compute_v4 调用都已返回之后释放（C# SafeHandle 保证）；之后同一 ctx 照常可用。 */
UNDT_API void UNDT_CALL undt_spectrum_release_v4(undt_spectrum_handle* h);
/* 同 undt_compute（参数校验、取消、GPU 出错整帧改 CPU、result 指针有效期都相同），另选幅值模式：
 *   LEGACY_VIRTUAL_REF：spectrum 须为 NULL，结果与 undt_compute 逐位相同；
 *   CALIBRATED_LINEAR_RF：S_cal(f) 替换名义高斯谱（每收发对乘一次），输出参考增益下的线性 RF，不做任何峰值归一；
 *     不支持 beam 模式、楔块混响，job.fs 必须 > 0（标定采样率）。电子噪声照旧按 job.noise_rms 绝对值注入一次。 */
UNDT_API int32_t UNDT_CALL undt_compute_v4(undt_ctx* ctx, const undt_job* job, int32_t amplitude_mode,
                                           const undt_spectrum_handle* spectrum, undt_result* out);
/* x64：undt_spectrum_desc_v4 48 字节，偏移 struct_size 0、kind 4、count 8、flags 12、f_hz 16、re 24、im 32、interp_delay_s 40。 */

/* ---- ABI 5 增量（SPEC §13）：CTFM 分组发射。v3 / v4 的导出与结构体一字节不变；undt_compute_v5 运行时按名字探测 ----
 * 第 a 次发射（a = 0 … n_shots − 1）从阵元 first + a·step 起同时发 count 个（延时 0），每次收全部 n_el 个；
 * n_shots = (n_el − first − count) / step + 1（整数除法，同 TPAC PwSetup.Shots），调用方用这个式子自己推。 */
typedef struct undt_tx_plan_v5 {
    int32_t struct_size;   /* sizeof = 16 */
    int32_t first;         /* 第一次发射的起始阵元（0 起，相对 probe） */
    int32_t count;         /* 每次同时发几个（延时 0，1..64） */
    int32_t step;          /* 下一次往后挪几个（≥ 1） */
} undt_tx_plan_v5;
/* 同 undt_compute_v4（幅值模式、复谱句柄、参数校验、取消、GPU 出错整帧改 CPU、result 指针有效期都相同），另给发射计划：
 *   tx = NULL 或 {first 0, count 1, step 1}：与 undt_compute_v4 逐位相同（amplitude_mode = 0 且 spectrum = NULL 时即 undt_compute）；
 *   其余计划（CTFM）：只用于 UNDT_MODE_TFM / UNDT_MODE_MULTIVIEW（含 want_views），SSCAN / BEAM 报错，不静默退回。
 *     校验：struct_size = 16、0 ≤ first、1 ≤ count ≤ min(64, n_el)、step ≥ 1、first + count ≤ n_el（至少发一次）。
 *     out->fmc 为 n_shots × n_el × n_t 行优先（发射次序在最外层）的每次发射数据，out->n_el 不变；fmc_peak 是分组求和后确定性数据的峰。
 *     电子噪声、楔块混响按每次发射加一次（不是组内 count 份相加）；标定模式的 S_cal 仍是每个收发对乘一次（在求和之前）。
 *     成像把每次发射当成孔径中心（阵元面上）的点源；多视图非对角视图两个方向各成一幅取大。
 *     CTFM 没有 A 扫：has_ascan 照收、不报错，n_ascan = 0，ascan_rf / ascan_env / ray_t = NULL，angle 为 NaN。 */
UNDT_API int32_t UNDT_CALL undt_compute_v5(undt_ctx* ctx, const undt_job* job, int32_t amplitude_mode,
                                           const undt_spectrum_handle* spectrum, const undt_tx_plan_v5* tx, undt_result* out);
/* x64：undt_tx_plan_v5 16 字节，偏移 struct_size 0、first 4、count 8、step 12。 */

#ifdef __cplusplus
}
#endif

#endif /* UNDT_API_H */
