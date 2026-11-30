# undt 原生内核契约（Python 黄金基准 ↔ C++ undt.dll）

Python 库 `python\undt\`（基线 `1a78bda`）是数学真值。本文件列出这一轮**两边都要按同一写法实现**的新规则和改动；
没列出的函数按 Python 源码逐行移植（同样的公式、迭代次数、阈值、网格规则），对拍容差：确定性图像 / 波形相对误差 < 1e-4，
晶粒散斑只比统计量（各深度段 RMS 偏差 < 0.3 dB）。ABI 见 `undt_api.h`。

记号：`c(m)` 为工件 m 波声速（m ∈ {L, T}），`wave` 为作业的成像波型，`f` 为带内频点（`f > 0` 且 `|spectrum(f)| > 1e-3·max_{f>0}|spectrum|`，按 `rfftfreq(n_t, 1/fs)` 取，见 §11.4），
`k = 2πf / c(wave)`（2.5D 参考波数），`H = probe.elevation`。

## 1. 界面系数与声线

### 1.1 `t_fluid_solid`：无 1/cos 的等价式（P1-12）

`Z1 = ρ1 c1L`、`Zp = ρ2 cL`、`Zs = ρ2 cT`，`p = sin1 / c1L`，`cos1 = √(1 − sin1² + 0j)`，`cosp = √(1 − (cL p)² + 0j)`，
`sins = cT p`，`coss = √(1 − sins² + 0j)`，`s2 = 2 sins coss`，`c2 = 1 − 2 sins²`（复数平方根取主值，虚部 ≥ 0）：

```
D  = Zp·cos1·c2² + 4·Zs·cos1·cosp·sins²·coss + Z1·cosp
Tp = 2·Z1·cos1·c2 / D
Ts = 4·Z1·cos1·cosp·sins / D        （m2.ct = 0 时为 0）
R  = (Zp·cos1·c2² + 4·Zs·cos1·cosp·sins²·coss − Z1·cosp) / D
```

即旧式分子分母同乘 `cos1·cosp`，并把 `zs·s2²` 化简成 `4·Zs·sins²·coss`（不能再乘 coss：第二临界角处 coss = 0 会让 D 的三项同时为 0）。
非临界处与旧式相同到舍入；精确第一临界角（cosp = 0）、第二临界角（coss = 0）与掠射（`cos1 = 0` → Tp = Ts = 0、R = −1）都有限。

### 1.2 `fermat_bounce`：零长段的精确退化（P1-12）

三段 `(h1 = −zs, c1)`、`(T, ca)`、`(hb = T − zt, cb)`。**只有 h > 0 的段参与**：`pmax = 1 / max{c_k : h_k > 0}`，
二分 64 次判据 `Σ_{h_k>0} h_k·tan(p c_k) > dx`（`tan(s) = s / √max(1 − s², 1e-300)`），`p` 取最后区间中点。
h > 0 的段：`cos_k = √(1 − s_k²)`，`r_k = h_k / cos_k`；h ≤ 0 的段：`r_k = 0`，`s_k = clip(p c_k, −1, 1)`，`cos_k = √(1 − s_k²)`。
`t = Σ r_k / c_k`，`xi = xs + (h1 > 0 ? h1·s1/cos1 : 0)`，`xb = xi + T·sa/cosa`。目标恰在底面（hb = 0）时声线正好落到目标。
下游的扩散分母（`_bounce_sources` 里的 `c_k·r_k/cos_k²`，`_backwall` 同理）对 r_k = 0 的段取 0（否则 hb = 0 且 p·cb ≥ 1 时 cosb = 0，0·∞ = NaN）。

### 1.3 `_interp`（成像取样，含 numba / C++ das 核）：末样点（P1-18）

长度 n（≥ 2）、小数位置 x：`x < 0` 或 `x > n − 1` 为 0；否则 `i0 = min(floor(x), n − 2)`、`fr = x − i0`，
值 `(a[i0](1 − fr) + a[i0+1]·fr·e^{−iθ})·e^{iθ fr}`。x = n − 1 精确返回 a[n − 1]。

### 1.4 `sscan_grid`：扇区内有界二分（P1-11）

`g(θ) = exit_point(θ) + z·tanθ − x` 在扇区 `[θa, θb]`（`angles[0]`、`angles[-1]`，弧度）内单调增。
`g(θa) > 0` 或 `g(θb) < 0` → NaN（扇区外）；否则在 `[θa, θb]` 上二分 60 次取中点。`u = (deg(θ) − angles[0]) / dang`，
`v = (z − zs[0]) / (zs[1] − zs[0])`，还要求 `0 ≤ v ≤ n_s − 1`；双线性插值 `i = min(floor(u), nA − 2)`（v 同理），实部、虚部各插。
`wedge.cl / c(wave) · max(|sin θa|, |sin θb|, |sin θ_ascan|) ≥ 1`（楔块内超临界）→ 作业报错。桌面端点击选角用同一判据（在 [A0, A1] 内二分，界外取最近端点）。

## 2. 大孔级数（P0-05）

`SDH` 级数**逐频点截断**：频点 f 的项数 `N_f = floor(k_s(f)·a) + 20`（n = 0..N_f − 1，k_s = 2πf / cT）。各频点只算自己的
`N_f` 项（NumPy 可按 N_f 分组，或先用 `np.where` 把 n ≥ N_f 的项置零再求和——不能让溢出的 inf 参与乘法）。
C++：`J_n` 用 Miller 向下递推（按 J0 + 2ΣJ_2k = 1 归一），`Y_0`、`Y_1` 由 Neumann 级数（用同一组 J）给出后向上递推 `Y_n`，
`H_n = J_n + iY_n`，`H'_n = H_{n−1} − (n/x)H_n`；对 scipy 逐点核对到 1e-10 相对误差。
Python 的导数（2026-11-27 起）也用同一递推 `f'_n = f_{n−1} − (n/x)f_n`（n = 0：`−f_1`），不再调 scipy `jvp` / `h1vp`：
两者对 mpmath 精确值同为 J' 1.6e-12、H' 1e-13，系数差最大 6.4e-11（20 mm 孔、横波、n 略大于 k_s·a），默认测试集省 2.5 s。

## 3. 点状缺陷：球形气孔、平底孔（3D，取代“截面圆柱”）

出平面不再用截面。缺陷中心离面 `Δy = probe.y − y_c`，各声路 P、各阵元 i 的出平面等效距离
`R_{P,i} = oop_distance(P)_i · c(P 末字母) / c(wave)`（与现有 2.5D 同一折算），单程点目标 Fresnel 因子：

```
E(Δy; R, k) = (F(u₊) − F(u₋)) / (1 + i),   F(u) = C(u) + i·S(u),   u± = (±H/2 − Δy)·√(k / (π R))
```

近场、|Δy| < H/2 时 → 1，远场 ∝ R^{-1/2}。线状缺陷的 2.5D 因子是 `elevation_factor(H, R_tx + R_rx, k)`（= ∫E_tx E_rx dy / H）；
点状缺陷换成 `E(Δy; R_tx, k)·E(Δy; R_rx, k) / H`（收发各自的 R），其余（V_i^a、V_j^b、视图分组、互易权重）不变。
远场 E·E ∝ 1/R，与 2D 的 1/R 合成 r⁻² 的 DAC；沿焊缝扫查得到 E² 的包络。

- **PORE**（球形气孔，半径 a）：面内用 **真实半径 a** 的 SDH 弹性精确级数 `A_SDH`，乘球面出平面驻相适配
  `L_y = √(2π a / (k_a + k_b))·e^{iπ/4}`（`k_a = 2πf/c(mode_in)`，`k_b = 2πf/c(mode_out)`；各 y 切片镜面点后退
  `(k_a + k_b)y²/(2a)` 的相位积分），即 `A_eff = A_SDH(a)·L_y`。shortcut：几何声学级的适配（ka ≳ 3 时成立）。
- **FBH**（平底孔圆盘，直径 d、法向倾角 angle_deg）：沿直径的 `_segments(step)` 面元（同 `scatter.FBH`），每个面元弧长权重再乘
  该处弦长 `2√max(r² − s², 0)`（s 为面元相对中心的有符号位置，r = d/2），按 `elastic_kirchhoff` 同样的对称化 / 互易规则，不加 PTD。
- `H = 0`（纯 2D）时没有出平面声场：作业里有点状缺陷即报错“气孔 / 平底孔是点状缺陷，需要阵元长度 elevation > 0”。
- 点状缺陷总是参与正演（离面由 E 衰减）；“截面内”列表按 `|Δy| < a`（PORE）、`|Δy| < d/2`（FBH）。
- 作业 JSON：`pore` 字段 `center, y_center, radius`；`fbh` 字段 `center, diameter, angle_deg, step（可选）, y_center`（不再有 `y` 范围）。

## 4. 长裂纹自动分块（CRACK、POLYLINE）

总长 L（CRACK 为 length，POLYLINE 为各段长之和）。`c_min` = 本作业缺陷视图所有声路里出现过的波型字母的最小声速，
`k_max = 2π f[-1] / c_min`，`r_min = min_i |el_i − center|`（阵元中心到缺陷中心的直线距离），
`L_max = √(π r_min / (2 k_max)) / 4`（每块 k L_b² / r ≤ π/32），块数 `m = min(64, K, max(1, ceil(L / L_max)))`，K 为单面面元数。
收紧 4 倍的原因（A 实测，接触式 32 阵元 5 MHz、5 mm 40° 斜裂纹深 15 mm、开尖端衍射，TFM 裂纹中点残余相对最强尖端）：
π/2 判据 m = 4 时中点 −24.3 dB，m = 16 起收敛到 −33.7 dB（逐面元 m = 300 同值）。块边界上线性化相位斜率突变，
非镜面方向的端点残余 ∝ 2L_b / r，与 Fresnel 判据无关，所以按收敛实测定系数。

- `f[-1]`：`simulate_fmc` 里分块用带内最高频点；引擎定采集窗（§5 第 2 项）时先要知道各块中心，此时 n_t 未定，调用同一个分块函数但用
  `k_max = 2π f_hi / c_min`（f_hi 见 §5）。两者至多差一个频率格，块数几乎总相同；不同时算出的窗只会更长（更保守）。两种语言都照此做，n_t 才一致。
- m = 1：与现在完全相同（中心、面元、尖端都不变）。
- m > 1：单面面元按弧长顺序 k = 0..K−1 编号，归入块 `floor(k·m / K)`。块中心 = 该块面元位置按弧长权重的加权平均（绝对坐标）；
  块的面元 = 两面（法向 ±n）的这些面元，位置相对块中心。尖端：首端尖端归第 0 块、末端尖端归第 m−1 块（位置相对所在块中心），
  PTD 正则化长度仍用整条裂纹的 `w.sum()/2`。每块当作一个独立缺陷：在块中心算各声路入射场、出平面距离和散射幅值，FMC 相干相加。

## 5. 采样率与采集窗（P0-07、P0-01）

- 高斯谱 `σ_f = bw·f0 / (2√(2 ln 2))`，带上限 `f_hi = f0 + σ_f·√(2 ln 1000)`。作业不给 fs（C ABI：fs = 0）时
  `fs = max(25e6, 1e6·ceil(4 f_hi / 1e6))`；给了 fs 而 `f_hi ≥ fs/2` → 报错（写明需要的最低采样率）。
- 采集窗 `[0, t_max)`，`n_t = 512·ceil(t_max·fs / 512)`，t_max 取下列各项的最大值再加 `2·δ_max + tail`：
  1. 成像网格四角（展开坐标 `(x0, z1)、(x1, z1)、(x0, 0)、(x1, 0)`）的 `2·max_i travel_time(wave)`（直线展开走时，同旧版）；
  2. 每个缺陷（分块后的每块）中心对本作业缺陷声路集合里每条声路的 `2·max_{i,P} travel_time(P)`，再加 `2·ext / c_min`
     （ext = 面元相对中心的最大距离；SDH / PORE 为半径）；点状缺陷（PORE、FBH，H > 0）每个阵元的走时先加出平面延时
     `(|Δy| + H/2)² / (2·oop_distance(P)_i·c(P 末字母))`（§11.1），即 `2·max_{i,P}(travel_time + 出平面延时)`；
  3. 底面回波开启时：各波型组合、各收发对按 `_backwall` 的 `fermat_bounce` 走时的最大值；
  4. 散斑开启时：晶粒区四角 `(gx0, 0)、(gx1, 0)、(gx0, T)、(gx1, T)` 对直射与经底面同型（wave 波）的 `2·max travel_time`；
  - `δ_max`：有楔块时，扇扫全部角度与 A 扫角度的聚焦法则最大延时（与成像模式无关，保证换模式时 FMC 缓存仍有效）；接触式为 0；
  - `tail = 2e-6 + 6/(2π σ_f)`。
- 窗口参与 FMC 缓存键（n_t 变了重算）。

## 6. 晶粒散斑：固定在工件三维空间（P1-10）

晶粒在工件坐标的三维瓦片里生成，与探头、网格、截面取整无关：瓦片 `(kx, ky)` = `x ∈ [kx·10 mm, (kx+1)·10 mm)`、
`y ∈ [ky·4 mm, (ky+1)·4 mm)`、`z ∈ [0, T]`，种子只由 (kx, ky) 决定。λ = c(wave)/f_ref，`L_y = 2 mm`，
密度 `ρ3 = 4 / (λ²·2L_y)`（截面 ±L_y 内平均每 λ² 4 个，同旧版），每瓦片个数 Poisson(ρ3·体积)，位置均匀，
基础幅值 `s ~ N(0, σ²)`，`σ² = η / (ρ3·0.75·L_y)`（使 Σ 幅值² 的面密度 = η，0.75 L_y = ∫w_y² dy）。

截面 y 上晶粒幅值 `a = w_y·w_x·s`：`w_y = cos²(π(y_g − y)/(2L_y))`（|y_g − y| < L_y，否则 0）；
晶粒区 x ∈ `[gx0, gx1] = [grid_x0 − 5 mm, grid_x1 + 5 mm]`，`w_x` 在两端各 5 mm 内按 `sin²` 从 0 升到 1（网格内恒为 1）。
晶粒的入射场、2.5D 非相干因子、快速 splat 与旧版相同（mode = wave，直射 + 经底面同型）。两种语言随机数不同，只比统计量。

## 7. 电子噪声、混响、粗糙度

- `fmc_peak` = 确定性 FMC（缺陷 + 底面 + 散斑）的 |rf| 最大值。混响（有楔块）仍按 `fmc_peak·10^(reverb_db/20)` 定起始 rms。
- 电子噪声改为**固定绝对 rms**：`rf += N(0, 1)·noise_rms`（作业字段 `noise_rms`；不再随本帧峰值变）。客户端取参考孔作业的
  `fmc_peak × 10^(−SNR/20)` 作 noise_rms，开底面、放强缺陷时噪底不变。`simulate_fmc` 保留旧参数 `snr_db` 给库用户，引擎作业只收 `noise_rms`。
- 底面粗糙度同时作用于**缺陷经底面的声路**：每条经底面的单程声路（LL、TT、LT、TL）的入射场乘
  `exp(−½·(σ·2πf·(cosθa/ca + cosθb/cb))²)`（θa、θb 为该声线在底面的入射、反射角，同型时相等），与 `_backwall` 同一表达式。晶粒不加。
  θa、θb 取自「阵元中心 → 缺陷（块）中心」的 `fermat_bounce`（不按子线源），每条经底面的单程声路一个值。

## 8. 引擎（Python `undt.engine` 协议 2 / C ABI）

- 结果区分两个峰（P1-13）：`envelope_peak` = |解析信号|（声场为 |值|；脉冲声场快照输出的是实部，取 |实部|）最大处；`display_peak` = 实际输出数组 |image| 最大处
  （RF 显示时是 |实部| 的峰）。`max_abs` 同 display。beam_field 模式：`n_t = 0`、`fmc_peak = 0`、`fmc = NULL`。FBH 的 `angle_deg` 缺省 0。
- 其余流程同 `1a78bda` 的 `Engine.compute`：正演视图集合 `flaw_views` / `backwall_combos`、TFM 走时表
  （相对探头、步长见 §10.4、±30 mm 余量、越界并集重建、每个上下文最多 12 张、双线性插值带边格外推）、扇扫 `n_s = max(100, ceil(z1 / (0.5·step)))`、
  A 扫与声线表 `ray_t`、beam_field（CW 与 `beam_pulse` 快照）。C++ 的缓存规则（表的原点、扩张方式）要与 Python 一致，
  否则插值结果差几个 1e-6 也会超对拍容差。
- 作业校验：数值全部有限（JSON 里的 NaN / Infinity 拒收），缺陷结构在截面筛选前校验，`n_el` 1..128，网格 ≤ 400 万像素。

- ABI 2 在作业偏移 52 处放 32 位 `view_mask`，x64 的 `sizeof(undt_job)` 仍为 440。单程路径按 L、T、LL、LT、TL、TT 排序，位 0..20 枚举字典序的 (a, b)，a ≤ b。非零掩码只适用于多视图。接触式只能选 L、LL。
- 掩码 0 按当前主波型 w 做原来的四个收发方向 (w,w)、(w,ww)、(ww,w)、(ww,ww)。有非对称电子噪声时，非对角视图分别成两幅像并取最大。多选再取逐像素最大。成像选项独立于正演声路和 FMC 缓存键。

## 9. CUDA 后端

- `gpu.cpp` 通过 `LoadLibraryExW` 从 System32 加载 `nvcuda.dll`。导入库仅有 KERNEL32。驱动 JIT 编译内嵌 PTX，普通构建只需 MSVC 和 CMake。
- `UNDT_BACKEND=cpu` 强制 CPU。默认或 `gpu` 在 CUDA 初始化失败时使用 CPU，原因可由 `undt_backend_info` 查询。运行期显卡错误使当前上下文清除走时和 FMC 缓存，整帧按 CPU 路径重算。`UNDT_GPU_FAULT` 只在单独配置 `-DUNDT_TEST_HOOKS=ON` 的测试 DLL 中编译。
- `gpu_kirch_fmc` 和 `gpu_series_fmc` 每线程处理一个阵元对（i ≤ j）和频点，直接累加到频域 FMC 的 (i,j)、(j,i) 两处；转换组只发射 LT，
  一个线程算 LT(i,j) + LT(j,i)，TL 按 Auld 互易 `w_L·X^TL_ij = w_T·X^LT_ji` 由它给出（§11.5）。自由面反射矩阵、面元和尖端的频率系数、Bessel/Hankel 级数系数、阵元场、点目标出平面因子由 CPU 预计算。GPU 对相位做双精度约简，三角函数与复数收缩使用单精度。级数只在线累加当前项。线目标的 2.5D 因子查与 CPU 共用的复数三次 Hermite 表（自变量范围 [0,32)，每单位 512 个区间），超出范围的缺陷块交给 CPU。
- `fmc.cu` 与 `gpu_args.h` 是这两个核及转换走时核的源文件。更改后用 CUDA 12.x 在本目录以 `nvcc -ptx -arch=compute_50 -std=c++14 fmc.cu -o fmc.ptx` 重新生成 PTX，或用 NVRTC 的同等选项
  （`--gpu-architecture=compute_50 -std=c++14`，头文件 gpu_args.h 按名传入）。`gpu.rc` 将随源码提交的 PTX 嵌入 DLL。
  现在的 PTX 由 NVRTC 12.9 生成：同一份源码它比 nvcc 12.9 多把 5 处双精度相位约简（4 处 `t − n·2π`、1 处 `h − n·π`）收成 `fma.rn.f64`，
  其余指令逐条相同（差在转单精度之前的 1 ulp 以下）。
- 同型走时表在 GPU 上做 Fermat 二分。LT 和 TL 共用三段声线的水平慢度，每条声线用有界 Newton 解水平位移单调方程，零厚度声段从约束中略去。以表 id 缓存，一次 DAS 最多使用六条单程路径。
- DAS 每线程一个像素，内层按接收阵元做单精度累加，外层按发射阵元做双精度累加。晶粒 splat 每个块处理一组互易收发对和一段频率节点，分段 Horner 仅算带内频点。共享内存不足时该运算使用 CPU。
- 无附加电子噪声或楔块混响时，频域正演的正频谱同时供实数逆 FFT 和解析信号基带使用。有时域附加信号时对完整 RF 重新取解析谱。

## 10. ABI 3 / Python 协议 3：多视图分图、接触式全模式、采集窗起点、大厚度适配（2026-11-26）

两边同时实现；本节与上文冲突处以本节为准。Python 作业 JSON 字段名在括号里。

### 10.1 多视图分图 `want_views`（只有 C ABI；Python 用 `views = [[a, b]]` 单看同一视图作对拍）
- 只在 mode = MULTIVIEW 时生效，其他模式忽略（n_views = 0）。合法视图：有楔块 21 个（bit 0..20）；接触式 3 个
  （L-L bit 0、L-LL bit 2、LL-LL bit 11）。`view_bits` = 这些位，`view_images` 按位号升序，每张 = 该视图单看
  （`view_mask = 1<<位`）时的 `image`，同一后端逐位相同。主 `image`、两个峰、point 读数仍按 `view_mask`（0 = 旧四方向）的
  逐像素最大，与 want_views = 0 逐位相同。电子噪声下非对角视图仍取两个方向的最大（同 §8）。
- FMC 缓存键、走时表与 want_views 无关：同一场景切换 want_views 时 `fmc_ms = 0`。DAS 一次算完全部合法视图
  （GPU：共用显存里的 FMC 基带与最多 6 张走时表），不要逐视图重跑整个成像流程。

### 10.2 接触式（has_wedge = 0；`wedge: null`）开放 sscan、beam_field、A 扫
- 仍只支持 wave = L；阵元在 z = 0（wedge_deg = height = 0）。角度可为负：`−90 < ang0 < ang1 < 90`，A 扫角 |θ| < 90
  （常用 −45..45 扇扫、A 扫 0°）。没有楔块临界角检查；接触式改查实际角度轴（`_axis` 生成，末值可比 ang1 多半步）与 A 扫角
  `max|θ| ≥ 90` → 报错。不校验接触式 probe 的 wedge_deg / height（入射点固定取 x_center）。
- 入射点 `exit_point(θ) = probe.x_center`（与 θ 无关）。主声线 `x = x_center + z·tanθ`。
- 聚焦法则（c = part.c(L)，e_i 为阵元中心）：不聚焦 `t_i = e_i·(sinθ, cosθ)/c`，延时 `t_i − min t`；聚焦在深度 d：
  `t_i = |(x_center + d·tanθ, d) − e_i| / c`，延时 `max t − t_i`（即有楔块公式在 c1 = c2、height = 0 时的极限，直线走时不调 Fermat）。
- 扇扫沿主声线取样、`sscan_grid`（κ = 0，入射点不随角度变，二分同 §1.4）、A 扫、`ray_t`（`ray_exit_x = x_center`）、
  beam_field（连续波与脉冲快照，m1 = 无楔块）全部用上面的直线走时与法则；其余流程与有楔块相同。
- 采集窗 §5 的 `δ_max` 接触式也取扇扫全部角度与 A 扫角的最大聚焦延时（不再是 0）。

### 10.3 采集窗起点 t0（`t0`，s，默认 0）
- 全部回波最早到达的严格下界 `t_first = 2·(h_min / c_w + z_first / part.cl)`：h_min = 全部子线源中心 `max(0, −z)` 的最小值，
  c_w = 楔块 cl（接触式 h_min = 0）；z_first = 下列各项的最小值：每个参与正演的缺陷按 §4 分块后每块 `max(0, z_中心 − ext)`
  （ext 同 §5 第 2 项）；底面回波开启时 T；散斑开启时晶粒区 z_lo（§10.5）；楔块混响开启时 0（§11.2）。一项都没有时 t_first = +∞ → t_safe = 0。
  （竖直距离是楔块段、工件段长度的下界，part.cl 是工件内最快声速，所以这是严格下界。）
- `t_safe = max(0, t_first − lead)`，`lead = 2e-6 + 6/(2π σ_f)`（同 §5 tail）。
- 实际起点：作业 t0 = 0 → 0（与旧版逐位相同）；t0 < 0 → t_safe（自动）；t0 > 0 → `min(t0, t_safe)`。
  再落到采样格上：`t0_eff = floor(t0_eff·fs) / fs`。结果写 `t0`（C：result.t0）。
- `n_t = 512·ceil((t_max − t0_eff)·fs / 512)`，t_max 同 §5（含 2·δ_max + tail）。窗口 = [t0_eff, t0_eff + n_t/fs)，
  因为全部回波都在 [t_first, t_max] 内，循环合成不会折返。FMC 缓存键含 t0_eff。
- 频域合成乘 `e^{−iω t0_eff}`（Python simulate_fmc 已有），混响按绝对时刻 t0_eff + k/fs 生成，噪声不变；成像取样位置
  `(τ_tx + τ_rx − t0_eff)·fs`，扇扫 / A 扫时间轴从 t0_eff 起；`ray_t` 仍是绝对时刻。

### 10.4 成像走时表步长自适应（P2 大厚度）
- 走时表（§8，相对探头的表）步长 `H = max(0.25e-3, min(grid_step, 1.0e-3))`；H 进缓存键。其余规则（±30 mm、越界并集重建、
  z 下界 `max(lo − H, 0)`）不变。grid_step ≤ 0.25 mm 时与旧版逐位相同。

### 10.5 晶粒区：三维瓦片 + 深度范围（取代 §6 的 z ∈ [0, T] 瓦片）
- 瓦片 `(kx, ky, kz)`：x 10 mm、y 4 mm、z 10 mm（`TILE_Z = 10e-3`），种子只由 (kx, ky, kz) 决定（Python
  `default_rng([kx & m, ky & m, kz & m])`），个数 Poisson(ρ3·10 mm·4 mm·10 mm)，位置在整块瓦片内均匀；ρ3、σ、w_y、w_x 同 §6。
- 只生成并保留真实深度 `z ∈ [z_lo, z_hi]` 的晶粒：网格各行的真实深度（z ≤ T 取 z，z > T 取 2T − z，再夹到 [0, T]）的最小、最大值
  各向外扩 5 mm，再夹到 [0, T]。z 向不做渐变。x 范围、y 规则不变。[z_lo, z_hi] 进 FMC 缓存键（晶粒随网格 z 范围变）。
- §5 第 4 项的四角改为 `(gx0, z_lo)、(gx1, z_lo)、(gx0, z_hi)、(gx1, z_hi)`。
- 统计量与旧版同档位一致（同一深度的散斑 RMS）；具体实现两种语言随机数不同。

### 10.6 PMMA 楔块预设
- `pmma`：ρ = 1180 kg/m³、cl = 2730 m/s、ct = 0（楔块按流体）、att_l = 0.2 dB/mm、att_n = 1、f_ref 同 Rexolite（2.25 MHz）。
  （经验值：有机玻璃比 Rexolite 损耗大。）

### 10.7 大厚度（T ≤ 600 mm 的平板 / 锻件端面）
- 引擎本身不限 T；网格仍 ≤ 400 万像素。C++ 在分配 FMC / 频谱 / 走时表前估算峰值内存，超过 2 GB 报中文错误
  （提示用 t0 自动、缩小成像范围或增大步长），不得崩溃或抛出到调用方。晶粒 splat 共享内存放不下时按 §9 回退 CPU，CPU 路径
  按收发对分块，不得按 N²·M 一次性分配。

### 10.8 晶粒插值表步长自适应（大厚度内存）
- 晶粒快速正演（Stage 6 的相对探头粗网格，τ 与光滑幅值 B 分开插值）的表步长 `h_g = max(0.5e-3, min(grid_step, 1.0e-3))`
  （Python：`_grains_fast(h=…)`，由 `simulate_fmc(grain_step=…)` 传入，引擎按作业网格步长给；默认 0.5 mm 不变）。h_g 进晶粒表缓存键。
  grid_step ≤ 0.5 mm 时与旧版逐位相同。只影响散斑（统计比较），不影响缺陷、底面等确定性部分。
- 理由：Ø400 × 400 mm 锻件（网格 1 mm、x ±200 mm）在 0.5 mm 表下晶粒表约 1.2 GB，DLL 峰值约 2 GB，压在 §10.7 的守卫线上；
  1 mm 表为 1/4。深部声场光滑，1 mm 插值误差远小于散斑统计起伏（验收：同深度散斑 RMS 对逐点精确 < 0.4 dB，同 Stage 6）。
- 实测（C++，同一组晶粒，h_g = 1 mm 对 0.5 mm 的分深度散斑 RMS 差）：10–390 mm ≤ 0.003 dB，5–10 mm −0.06 dB，**0–5 mm −0.56 dB**。
  已知局限：阵元正下方最浅几毫米的近场晶粒走时曲率大，1 mm 双线性插值偏粗，散斑偏低约半个 dB；只在网格步长 > 0.5 mm 时出现
  （大厚度工件这一段通常是盲区）。h_g 只在有散斑时进 FMC 缓存键（C++；Python 无条件进键，只差缓存命中，数值相同）。

## 11. 采集窗、脉冲声场、频带与 GPU 互易修正（2026-11-27，ABI 仍为 3）

### 11.1 点状缺陷的出平面延时进窗尾（§5 第 2 项）
- 点目标因子 `E(Δy)`（§3）是阵元长度上 `e^{ik(y' − Δy)²/(2R)}` 的积分，相位 `k(y' − Δy)²/(2R) = ω·(y' − Δy)²/(2·Σ r_m c_m)`，
  `Σ r_m c_m = R·c(wave) = oop_distance(P)_i · c(P 末字母)`。最晚的一份在 `y' = −sign(Δy)·H/2`：单程延时 `(|Δy| + H/2)² / (2·Σ r_m c_m)`，加到该阵元的走时上。
- 旧窗只按面内走时：600 mm 板、接触式 5 MHz、气孔深 597 mm、离面 200 mm 时自动窗 512 点（13.1 μs），214.69 μs 的回波折返到 201.56 μs。

### 11.2 楔块混响开启时自动窗不裁混响（§10.3）
- 混响从各收发对楔块界面镜面回波时刻 `t_ij`（§7）起；`t_ij ≥ 2·h_min / c_w`，所以 z_first 计入 0 后 t_safe ≤ 最早的 `t_ij` − lead。
  旧版只按底面 / 缺陷定 t0（100 mm 板 40.24 μs），楔块近表面混响整段在窗外。

### 11.3 脉冲声场展开坐标的反射次数（`beam_pulse`）
- 反射次数 `n = max(0, ceil(z / T) − 1)`：`[0, T]` 为 0、`(T, 2T]` 为 1，与 AGENTS §3 的展开约定一致。旧版 `floor(z / T)` 把 z = T 这一行算成一次反射
  （纵波正入射 r_free = −1，底面那一行提前反相）。

### 11.4 带内频点按谱峰的相对门限
- `f > 0` 且 `|S(f)| > 1e-3·max_{f>0}|S|`（全零谱 → 空频带 → 报错）。标定成弱参考回波的系统函数（Python `CalibratedProbe`，|S| ~ 1e-3）
  不再被绝对门限整段滤掉，绝对增益不变。C ABI 的名义高斯谱（峰值 ≈ 1）与旧门限只差恰好落在 `[1e-3·max, 1e-3]` 的格点（标定复谱见 §12）。
  楔块混响的带限波形用同一频带。`beam_pulse` 的频点（0.1 MHz 起、20 kHz 步、名义谱）仍按绝对 1e-3。

### 11.5 GPU 级数核的转换组互易
- 横通孔 / 气孔的级数在 GPU 上原先按 LT、TL 两组各自用精确系数算全部 (i,j)。两组数学上满足 Auld 互易
  `c_b^{3/2}·A_ab(ê_i, ê_s) = c_a^{3/2}·A_ba(−ê_s, −ê_i)`（Python `test_sdh_four_channels_obey_elastic_reciprocity`，1e-12），
  但单精度里各算一遍舍入不同，FMC 互易误差 1.2e-8（CPU 双精度 6e-16），过不了 AGENTS §4 第 2 条的 `rtol 1e-10`。
- 现与 Kirchhoff 核同一写法：只发射 LT，一个线程算 LT(i,j) + LT(j,i) 写 (i,j)、(j,i) 两处。这是代数恒等式（不是对 FMC 求 (X + Xᵀ)/2），
  省掉 TL 一组的计算；CPU 仍按两组独立精确系数算，所以 CPU 互易测试继续独立核对系数，GPU 对 CPU 对拍（1e-4）核对 GPU 的 LT。

## 12. ABI 4 增量：标定复谱句柄与线性幅值模式（2026-11-27，v3 不变）

`UNDT_ABI_VERSION` 仍是 3，v3 的导出与结构体一字节不变；新增三个导出 `undt_spectrum_create_v4`、`undt_spectrum_release_v4`、
`undt_compute_v4`，调用方按名字运行时探测（C# GetProcAddress、ctypes hasattr），缺了就不许跑标定模式（绝不静默退回高斯谱）。
Python 协议仍是 3：作业加 `amplitude_mode`（`"legacy_virtual_ref"` 默认 | `"calibrated_linear_rf"`）与 `spectrum`。

### 12.1 描述符与句柄
- `undt_spectrum_desc_v4`（x64 48 字节：struct_size 0、kind 4、count 8、flags 12、f_hz 16、re 24、im 32、interp_delay_s 40），
  C++ static_assert、Python ctypes 断言、C# 三处写死。
- `create` 校验：desc、out 非空；struct_size = 48，kind = `UNDT_SPECTRUM_FULL_TWO_WAY_CHAIN`（1），flags = 0；2 ≤ count ≤ 1 000 000
  （先查 count 再读数组）；f_hz、re、im 非空；全部数值与 interp_delay_s 有限；f_hz[0] ≥ 0 且严格递增。不合法 → UNDT_ERROR，*out = NULL。
  Python 的 `spectrum = {f_hz, re, im, interp_delay_s}` 同一套规则（另要求字段不多不少、三个数组一维等长）。
- 句柄不可变：返回前拷贝数组，并预算去线性相位的样点 `d_k = S_k·e^{−i2π f_k τ}`（τ = interp_delay_s）。进程内唯一的 64 位编号（原子计数）
  进 FMC 缓存键，ctx 不存句柄指针，所以用到它的 `compute_v4` 都返回后即可释放（C# SafeHandle 保证顺序）；释放后新建的句柄可能落在同一地址，
  键用编号不会串帧。`release(NULL)` 空操作。只读：多个 ctx、多个线程可同时用同一个句柄。

### 12.2 复谱取值（两种语言同一公式）
- f < f_0 或 f > f_{n−1}：`S(f) = 0`（不外推、不退回高斯谱）；否则 `S(f) = [interp(f; Re d) + i·interp(f; Im d)]·e^{+i2π f τ}`。
  interp 为 `np.interp` 语义：f 等于某个 f_j（含末点）取 d_j，其余 `(d_{j+1} − d_j)/(f_{j+1} − f_j)·(f − f_j) + d_j`，f_j ≤ f < f_{j+1}。
- 内核不做带边渐消（发布的 S_cal 已是最终值）。τ 只让插值走在慢变的残余相位上，不额外叠加传播延时：粗网格上 e^{iωτ} 每格转好几圈时直接插
  实虚部会塌幅（0.25 MHz 网格、τ = 3 μs 每格 4.7 rad，格中间幅值 0.71）。
- Python：`CalibratedProbe(f_cal, s_cal, interp_delay)`；interp_delay = 0 时不乘 e^0（乘 1 − 0i 会翻转零的符号），与旧版逐位相同。

### 12.3 标定模式（`UNDT_AMP_CALIBRATED_LINEAR_RF`）
- S(f) 替换名义高斯谱，用在名义谱进 FMC 的所有地方：
  - 带内频点：rfftfreq 格点上 `f > 0` 且 `|S(f)| > 1e-3·max_{f>0}|S|`（同 §11.4）。C++ 把首、末带内频点之间低于门限的缺口频点也放进频点表、
    谱值置 0：Python 的布尔掩码在那里本来就是 0（代数等价），频点表仍连续。名义高斯谱单峰，没有缺口，旧路径不变。
  - `to_time`：每个收发对、每个频点乘一次 S(f)（复数），`conj` + irfft 仍是全库唯一的共轭出口；DC、Nyquist 频点只取实部
    （同 numpy irfft，支撑到 fs/2 且末点虚部非零时 Nyquist 的虚部照样丢掉）。C++ 的 `to_time` 是谱元素类型的模板
    （double：名义谱，与 ABI 3 逐位相同；complex：标定谱），不把名义谱转成复数。
- 电子噪声不变：`rf += N(0, 1)·job.noise_rms`，在整链响应之后、成像之前注入一次，不按 fmc_peak 缩放（客户端给档案的 noise_rms_rf_equiv）。
  fmc_peak 仍是确定性 FMC 的 |rf| 峰值，只作读数。输出是参考增益下的线性 RF，不做任何峰值归一。
- 仍按名义 f0 / bw（客户端锁定）：给定 fs 的 `f_hi ≥ fs/2` 检查、采集窗尾长 `2 μs + 6/(2πσ_f)`、裂纹面元间距 c/f0/16。
  窗尾另加 S_cal 冲激响应的晚端 `late`（§12.6）。
- 拒收（UNDT_ERROR、原因写 out->error；Python 抛 ValueError，同文）：
  beam 模式「标定模式不支持声场：S_cal 是双程整链响应，没有单程发射谱」；has_reverb ≠ 0（`wedge_reverb_db` 非 null）
  「标定模式不加楔块混响：混响电平按 fmc_peak 的相对量定，会随缺陷变，档案也没有标定混响」；fs ≤ 0「标定模式要给标定采样率 fs（不按名义频带自动选）」；
  缺句柄（缺 `spectrum`）。LEGACY 带句柄（带 `spectrum`）、未知 amplitude_mode 也拒收。
- FMC 缓存键加 (amplitude_mode, 句柄编号)，放在键的定长段（缺陷段变长，放末尾理论上会和折线顶点撞键）。Python 的键本来就逐字段含
  CalibratedProbe（f_cal、s_cal 全字节、interp_delay）。走时表、晶粒表、底面回波与谱无关：Python 的走时表也改成只按几何进键，与 C++ 同一规则
  （否则同一引擎先算名义、再算标定时 Python 重建、C++ 复用，表原点不同）。

### 12.4 LEGACY（`UNDT_AMP_LEGACY_VIRTUAL_REF`）与入口
- spectrum 必须为 NULL。`undt_compute` 就是 `compute(LEGACY, NULL)`，与 `undt_compute_v4` 共用参数检查、取消、GPU 出错整帧改 CPU、异常处理，
  结果逐位相同（对拍：5 个 ABI 3 用例 × CPU / GPU，各自新建 ctx，图像、FMC、A 扫、逐视图图 `array_equal`）。
- GPU 不用改（`fmc.cu` / `fmc.ptx` 不动）：CUDA 只做谱相乘之前（缺陷散射、晶粒 splat 写进频域 X）和 FMC 之后（走时表、DAS）的部分，
  谱相乘在 CPU 的 `to_time` 里。

### 12.5 对拍与自检（实测，2026-11-27）
- 非高斯复谱（双峰 + 非线性相位 + 线性相位 0.3 μs，0.25 MHz 网格支撑到 fs/2 = 12.5 MHz、末点虚部非零，6.0–6.25 MHz 置零形成带内缺口）：
  接触式 8 阵元 / 楔块 8 阵元横通孔，FMC 对本库 CPU 4e-16 / 1e-15、GPU 1.1e-7 / 6e-8；TFM 与单视图多视图图像 ≤ 2.3e-7；A 扫 ≤ 6.5e-8；FMC 互易 4e-16。
- S1 = 3.7·S0·e^{+i2πf·10/fs}、τ1 = τ0 + 10/fs：FMC1 = 3.7·roll(FMC0, 10) 到 4.9e-16（CPU、GPU），主峰晚 10 点；参考谱减半 TFM 峰 −6.0206 dB（误差 0）。
- 标定模式 (加噪 − 不加噪) 与缺陷无关（舍入级），rms = noise_rms；同一句柄再算 fmc_ms = 0，换句柄、切回 LEGACY 都重算。

### 12.6 采集窗按 S_cal 的晚端加长（#11，2026-11-28）
- S_cal 带整体延时（系统零点、电路、脉冲群延时）：回波比几何走时晚。窗只按几何定（§5）时深处回波越过窗尾，irfft 循环合成把它折返到窗头。
- 标定模式 `t_max = (§5 的 t_max) + late`，先按 §5 的顺序加完再加 late（C++ `if (cal) t_max += late`，Python 加 `cal_late(probe)`，
  名义谱加 0.0 / 不加，逐位不变）。t0、t_safe 不变（延时只让回波更晚）。
- `late = max(0, τ + t̄ + 3σ)`，τ = interp_delay_s；t̄、σ 是去线性相位的残余 `d_k = S_k·e^{−i2π f_k τ}` 分段线性插值后 |h(t)|² 的质心与均方根宽度，
  全部 f_cal 格点上闭式求和（不 unwrap，与 n_t 无关，C++ 在 create 时算进句柄），对段 k（a = d_k，b = d_{k+1}，w = f_{k+1} − f_k）：
  `E = Σ w(|a|² + Re(a*b) + |b|²) / 3`，`t̄ = Σ Im(a*b) / (2π E)`，`M2 = Σ |b − a|²/w / ((2π)² E)`，`σ = sqrt(max(0, M2 − t̄²))`；
  E = 0 时 `late = max(0, τ)`。这是 ∫|d|²、Im ∫d* d′ / 2π、∫|d′|² / (2π)² 对插值函数的精确值；f_cal 首末点的跳变（发布谱不渐消）
  在一阶矩里贡献为 0、在二阶矩里发散，按定义不计。§5 的 `2 μs + 6/(2πσ_f)` 照加，是名义谱脉宽之外的余量。
- 实测：接触式 8 阵元 5 MHz、fs = 25 MHz、深 25 mm 横通孔（T = 26 mm），§12.5 的非高斯谱（含缺口）带 τ = 13.96 μs（349 点）：late = 14.40 μs，
  n_t 512 → 1024；回波峰 22.80 μs（= τ = 0 的峰 + 349 点），旧窗折返到 2.32 μs。FMC CPU 对 Python 6e-16、GPU 对 CPU 1.0e-7；
  同一调用强制 4096 点长窗的前 1024 点与自动窗差 2.4e-4（只差带边跳变的泄漏）。§12.5 的两个对拍用例 τ = 0.3 / 0.7 μs 时 n_t 不变（512、1536）。
- shortcut: 负延时（S_cal 冲激响应在 0 之前）不往前加长窗头：t0 = 0 时窗不能早于 0，自动 / 请求的 t0 只靠 §10.3 的 lead 余量；
  有负延时的档案再按 `max(0, −(τ + t̄ − 3σ))` 加大 lead，两边一起改。

## 13. ABI 5 增量：CTFM 分组发射（2026-11-29，v3 / v4 不变）

`UNDT_ABI_VERSION` 仍是 3，v3 / v4 的导出与结构体一字节不变；新增导出 `undt_compute_v5(ctx, job, amplitude_mode, spectrum, tx, out)`，
调用方按名字运行时探测。`undt_tx_plan_v5`（x64 16 字节：struct_size 0、first 4、count 8、step 12），C++ static_assert、Python ctypes 断言。
Python 协议仍是 3：作业加可选的 `tx = {first, count, step}`（字段不多不少）。发法同 TPAC 采集软件的 CTFM（`PwSetup.Tfm`、`Shots`、`TxFirstOf`）。

### 13.1 发射计划
- 第 a 次发射（a = 0 … A − 1）从阵元 `first + a·step` 起同时发 `count` 个（延时 0），每次收全部 n_el 个；`A = (n_el − first − count) // step + 1`。
- 校验（两边同一句话）：struct_size = 16；整数 `first ≥ 0`、`1 ≤ count ≤ min(64, n_el)`、`step ≥ 1`、`first + count ≤ n_el`（至少发一次）。
- tx = NULL 或 `{0, 1, 1}`（单阵元全矩阵）与 `undt_compute_v4` 逐位相同（Python 与不带 tx 逐位相同），任何模式都收。
  其余计划只用于 TFM、MULTIVIEW（含 want_views）；SSCAN、BEAM 报错「CTFM 发射计划只用于 tfm / multiview_tfm（扇扫、声场按聚焦法则发射，没有分组发射）」，不静默退回。

### 13.2 正演
- 模型是线性的，没有新的散射物理：第 a 次发射的信号 = 组内 count 个阵元单发的 FMC 行之和。谱 S(f)（名义高斯谱或 §12 的 S_cal）、
  `e^{−iω t0}` 都逐收发对乘一次，在求和之前：Python 乘谱之后 `forward.tx_sum`，C++ 对频域 X 的行求和后 `to_time` 只做 A·N 条迹（代数等价）。
  共轭出口仍只有 irfft 前那一次。`out->fmc` 是 A × n_el × n_t 行优先（发射次序在最外层），`out->n_el` 不变；`fmc_peak` 是分组求和后确定性数据的峰。
- 电子噪声：每个样点一份 `N(0, 1)·noise_rms`，在求和之后——每次发射的噪底与 count 无关（组内 count 行各带一份相加是 √count 倍）。
- 楔块混响：每次发射一份，发射点取孔径中心 c_a（§13.3 的虚拟线阵），`t_aj = |c_a − e_j*| / c_楔块`，起始电平按分组后的 fmc_peak。
- 采集窗、t0 同 §5、§10.3：单阵元全部收发对的走时已经覆盖分组后的到时（组内每个阵元都是一个单发阵元）。

### 13.3 成像
- 每次发射当成孔径中心的点源（阵元面上：接触式 z = 0，有楔块是楔块里的虚拟阵元）。A 个发射点排成等间距虚拟线阵：A 个、间距 `step·pitch`，
  中心相对探头中心沿阵列方向挪 `u·pitch`，`u = first + ((A − 1)·step + count − n_el)/2`（半整数，二进制精确）；其余几何同探头
  （Python `probe.tx_sources`，C++ `tx_probe`）。发射腿的走时表就按这个阵列算（§8、§10.4 的表规则不变，按几何进键，自然和阵元表分开），
  六条声路都不用改；接收腿查阵元的表。
- TFM：`|Σ_{a, j} a_aj(τ_src,a + τ_el,j)|`，一般 DAS（没有互易合并迹）。多视图：对角视图 (p, p) 一遍；非对角 (p, q) 两个方向
  (src p, el q)、(src q, el p) 各一遍、逐像素取大（发射腿是点源，两个方向的像不同；Python 的 views 本来就含两个方向）。want_views 同 §10.1，
  每张 = 那个视图单看。GPU：DAS 核多一个发射行数 A（非 CTFM 时 A = N，逐位不变），一次至多 12 张表（6 条声路 × 阵元 / 发射点）。
- 没有扇扫、A 扫（发射不能按聚焦法则合成）：has_ascan 照收、不报错，`n_ascan = 0`、ascan / ray_t 为 NULL、angle = NaN；Python 结果里没有 ascan。
- shortcut: 点源近似（同 TPAC PwImager，图像能和他们的软件比）。远场、散射体在每一组的主瓣里（|sin θ| < λ / (count·pitch)）时准：
  接触式 16 阵元 0.6 mm、5 MHz、count 8，Φ0.2 横通孔在 (0, 20)、(4, 40) mm，CTFM 峰与单阵元 TFM 的峰差 0.05 mm、0（0.05 mm 网格，即至多一格）；
  楔块横波 T-T、16 阵元 0.75 mm、2.25 MHz、count 4，Φ0.4 在 (−20, 10)、(0, 30) mm 都是 0。有的组看散射体在第一个零点之外（旁瓣，相位翻转）时峰横向偏：
  接触式 count 8、(4, 20) mm 偏 0.45 mm（λ = 1.18 mm）；32 阵元 count 16、(4, 40) mm 偏 0.40 mm；楔块 count 8、(−20, 10) mm 偏 0.65 mm（λ_T = 1.44 mm）。
  （`python\tests\test_ctfm.py` 钉住。）要近场准：发射走时改成按组内各阵元的走时合成（包络或逐阵元相干），两边一起改。

### 13.4 缓存与内存
- FMC 缓存键加 (first, count, step)（定长段，单阵元为 0, 1, 1）；混响键加计划；噪声键加发射行数。Python 的 fkey 含 tx（None = 单阵元）。
- 内存守卫（§10.7）：迹、解析谱、基带按 A·N 条，没有合并迹；另加 A 个发射点的走时表，非对角视图的像按两幅算；频域 X 仍按 N × N（先算整个 FMC 再求和）。

### 13.5 对拍与实测（2026-11-29，RTX 4070 SUPER）
- 对本库（< 1e-4）：接触式 TFM（16 阵元，first 1、count 5、step 3）、接触式多视图（count 4、step 2）、楔块 TFM（first 2、count 8、step 3）、
  楔块混合视图（6 阵元，count 3）：FMC CPU ≤ 4.0e-13、GPU ≤ 4.3e-7，图像 CPU ≤ 4.9e-8、GPU ≤ 6.2e-7。标定模式（§12.5 的非高斯谱，count 3、step 2）：
  FMC CPU ≤ 9.3e-16、GPU ≤ 4.5e-8，TFM / 单视图图像 ≤ 2.1e-7。DLL 的 CTFM 数据 = 同一 DLL 单阵元 FMC 的发射行分组和（< 1e-12）。
- GPU 对 CPU（焊缝场景，含散斑、全波型、底面）：16 阵元 count 4 图像 7.4e-7、FMC 4.1e-7、21 张单视图 7.4e-7；64 阵元 count 16、step 4（13 次）6.6e-7 / 4.1e-7。
- 用时（undt.dll，tfm 冷帧 / 多视图换模式 FMC 命中 / 探头 y 变的新 FMC、表命中，ms）：
  64 阵元焊缝 n_t 2560，CPU FMC 962 / 556 / 578，CTFM（count 32，33 次）1121 / 723 / 594；GPU FMC 406 / 123 / 254，CTFM 381 / 138 / 201。
  128 阵元接触式，CPU FMC 1827 / 1734 / 1475，CTFM（count 32，97 次）2028 / 2888 / 1816；GPU FMC 894 / 136 / 591，CTFM 866 / 224 / 535。
  CPU 的 CTFM 多视图慢：没有互易合并迹（对角视图 mode 1 → 0），非对角视图两个方向各算一遍。
