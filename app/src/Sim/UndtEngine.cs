// 金属焊缝仿真内核 undt.dll（C++，源码在 engine\）：P/Invoke 直接调，契约见 engine\undt_api.h（结构体一一照它映射）。
// 没有子进程、没有中间文件：作业结构体传进去，结果数组从内核缓冲 Marshal.Copy 拷走。
//   Compute：同步算一个作业（后台线程里调）。
//   Post：交一件事给后台线程；排着没开始的旧事直接丢掉，正在算的旧帧置取消标志让内核尽快返回 CANCELLED，只算最新一帧。
// 一个 ctx 同一时刻只能一个线程用：主场景、固定增益参考孔各一个 ctx（参考孔不冲掉主场景的缓存），都只在 Compute 的锁里调。
// 真机标定（ABI 4 增量，v3 一字节不变）：作业带 CalibrationState 时走 undt_compute_v4 标定模式，档案的整链复谱建成内核里不可变的句柄（UndtSpectrum）复用；
// 三个 v4 入口运行时探测（V4），dll 没有就报错不算，不退回名义高斯谱。
// UndtJson 只剩焊缝配置文件（.utweld）在用。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace UndtSim
{
    static class UndtJson
    {
        static JavaScriptSerializer Js { get { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 }; } }

        /// <summary>对象 → 一行 ASCII JSON（数按不变区域性写，非 ASCII 转 \uXXXX；非 ASCII 字符只会出现在字符串里，转义后含义不变）。</summary>
        public static string Write(object o)
        {
            string s = Js.Serialize(o);
            var b = new StringBuilder(s.Length + 16);
            foreach (char c in s) if (c < 0x80) b.Append(c); else b.Append("\\u").Append(((int)c).ToString("x4"));
            return b.ToString();
        }

        public static object Read(string json) { return Js.DeserializeObject(json); }
        public static T Read<T>(string json) { return Js.Deserialize<T>(json); }

        // 读字段：数字可能是 int / decimal / double，统一按不变区域性转成 double
        internal static object Get(object d, string k) { object v; return d is Dictionary<string, object> m && m.TryGetValue(k, out v) ? v : null; }
        internal static double Num(object d, string k, double dflt = double.NaN) { object v = Get(d, k); return v == null ? dflt : Convert.ToDouble(v, CultureInfo.InvariantCulture); }
        internal static string Str(object d, string k) { return Get(d, k) as string; }
        internal static object[] Arr(object d, string k) { return Get(d, k) as object[] ?? (Get(d, k) as System.Collections.ArrayList)?.ToArray(); }
    }

    // ---------------- C ABI 3（undt_api.h，x64 大小：material 64、probe 88、flaw 112、job 456、peak 48、result 856，UndtTests 用 Marshal.SizeOf 核对） ----------------
    // 字段名照抄头文件，方便逐行对照；结果结构体的字段只由内核写，编译器看不到赋值，所以关掉 CS0649 / CS0169。
#pragma warning disable 0649, 0169
    [StructLayout(LayoutKind.Sequential)]
    struct UndtMaterial
    {
        public double rho, cl, ct;
        public double att_l, att_t;      // dB/mm @ f_ref
        public double f_ref, att_n;
        public int dispersion;
        int _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtProbe
    {
        public int n_el, n_seg, miller_pursey;
        int _pad;
        public double pitch, width, f0, bw, wedge_deg, height, x_center, elevation, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtFlaw
    {
        public int type, tip_diffraction, n_pts, n_vertices;
        public IntPtr vertices;           // n_vertices × (x, z)，调内核时才钉住
        public double x, z, radius, length, angle_deg, y0, y1, z_mouth, z_tip, width, step;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtJob
    {
        public int mode, display, wave, all_modes, backwall, has_wedge, has_reverb, has_noise, has_ascan, has_point, has_time, has_focus, n_flaws;
        public uint view_mask;
        public UndtProbe probe;
        public UndtMaterial wedge, part;
        public double T, roughness, speckle_eta, reverb_db, noise_rms, fs;
        public double grid_x0, grid_x1, grid_z0, grid_z1, grid_step;
        public double ang0, ang1, dang, focus_depth, ascan_angle, point_x, point_z, time;
        public IntPtr flaws, cancel;
        public int want_views;            // ABI 3：1 且多视图时另返全部合法单视图（SPEC §10.1）
        int _pad3;
        public double t0;                 // ABI 3：采集窗起点（s）；−1 = 自动（SPEC §10.3）
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtPeak
    {
        public double x, z, value, z_real;
        public int ix, iz, leg;
        int _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtResultNative
    {
        public int status, kind, nx, nz;
        public double x0, z0, step;
        public IntPtr image;
        public double max_abs;
        public UndtPeak envelope_peak, display_peak;
        public int n_in_section, n_ascan;
        public IntPtr in_section;
        public double ang0, ang1, dang, angle;
        public IntPtr ascan_rf, ascan_env;
        public double ascan_t0, ascan_dt, ray_exit_x, ray_tan;
        public IntPtr ray_t;
        public double point_value;
        public int point_ix, point_iz;
        public double fs, fmc_peak;
        public IntPtr fmc;
        public int n_t, n_el;
        public double fmc_ms, total_ms;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 512)] public byte[] error;   // UTF-8，0 结尾
        public double t0;                 // ABI 3：实际采集窗起点（s）
        public int n_views;
        public uint view_bits;            // 返回了哪些视图（view_mask 的位），view_images 按位号升序
        public IntPtr view_images;        // n_views × nz × nx
    }

    // ---------------- ABI 4 增量（undt_api.h 末尾，SPEC §12）：v3 的结构体和导出一字节不变；标定入口运行时探测 ----------------
    // 复谱描述（x64 48 字节：struct_size 0、kind 4、count 8、flags 12、f_hz 16、re 24、im 32、interp_delay_s 40；UndtTests 核对）
    [StructLayout(LayoutKind.Sequential)]
    struct UndtSpectrumDesc
    {
        public int struct_size, kind, count, flags;
        public IntPtr f_hz, re, im;       // 调 create 时才钉住；内核返回前拷走，之后不再碰
        public double interp_delay_s;
    }

    // CTFM 发射分组（undt_tx_plan_v5，16 字节：struct_size 0、first 4、count 8、step 12）：第 a 次从 first + a·step 号阵元起、count 个同时发（延时 0），每次全收
    [StructLayout(LayoutKind.Sequential)]
    struct UndtTxPlan
    {
        public int struct_size, first, count, step;
    }
#pragma warning restore 0649, 0169

    /// <summary>内核里不可变的标定复谱句柄（undt_spectrum_create_v4 建、release_v4 放）。按 SafeHandle 传给 compute_v4 时封送层自动加引用计数，
    /// 在途的那次计算返回之前不会真放（Dispose 只是记下，等计数归零）。</summary>
    sealed class UndtSpectrum : SafeHandle
    {
        UndtSpectrum() : base(IntPtr.Zero, true) { }
        public override bool IsInvalid { get { return handle == IntPtr.Zero; } }
        protected override bool ReleaseHandle() { UndtNative.undt_spectrum_release_v4(handle); return true; }
    }

    static class UndtNative
    {
        public const int AbiVersion = 3, Ok = 0, Cancelled = 1;
        public const int FlawSdh = 0, FlawPore = 1, FlawCrack = 2, FlawPolyline = 3, FlawNotch = 4, FlawFbh = 5, FlawPolygon = 7;
        public const int AmpLegacy = 0, AmpCalibrated = 1, SpectrumFullChain = 1;   // undt_compute_v4 的 amplitude_mode；复谱 kind
        const string Dll = "undt.dll";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_abi_version();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr undt_create();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void undt_destroy(IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_compute(IntPtr ctx, ref UndtJob job, out UndtResultNative res);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_material_preset([MarshalAs(UnmanagedType.LPStr)] string name, out UndtMaterial m, out double typicalEta);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern double undt_speckle_eta([MarshalAs(UnmanagedType.LPStr)] string level);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr undt_backend_info(IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_spectrum_create_v4(ref UndtSpectrumDesc desc, out UndtSpectrum handle);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void undt_spectrum_release_v4(IntPtr handle);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_compute_v4(IntPtr ctx, ref UndtJob job, int amplitudeMode, UndtSpectrum spectrum, out UndtResultNative res);
        // CTFM 增量入口（v5，undt_api.h；ABI 3 / 4 一字节不变）：名义模式复谱传 NULL（SafeHandle 不能是 null，另起一个 IntPtr 的声明）
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_compute_v5(IntPtr ctx, ref UndtJob job, int amplitudeMode, UndtSpectrum spectrum, ref UndtTxPlan tx, out UndtResultNative res);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "undt_compute_v5")] public static extern int undt_compute_v5_nominal(IntPtr ctx, ref UndtJob job, int amplitudeMode, IntPtr spectrum, ref UndtTxPlan tx, out UndtResultNative res);
        public static bool HasV5()
        {
            try { Marshal.Prelink(typeof(UndtNative).GetMethod("undt_compute_v5")); return true; }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is BadImageFormatException) { return false; }
        }
        /// <summary>undt.dll 有没有 ABI 4 的三个标定入口（Marshal.Prelink 解析入口，不调）。没有就不许跑标定模式，绝不退回名义高斯谱。
        /// 用 Prelink 不用 GetModuleHandle + GetProcAddress：DllImport 先按 exe 目录的全路径载 undt.dll，那里有一份时它和预先载进来的同名模块
        /// （UNDT_DLL）是两个模块，按名字查到的不一定是调用真正绑上的那个（实测：查到 v4、调用时 EntryPointNotFound）。</summary>
        public static bool HasV4()
        {
            try
            {
                foreach (string n in new[] { "undt_spectrum_create_v4", "undt_spectrum_release_v4", "undt_compute_v4" }) Marshal.Prelink(typeof(UndtNative).GetMethod(n));
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is BadImageFormatException) { return false; }
        }

        /// <summary>内核给的 0 结尾 UTF-8 字符串（.NET Framework 没有 PtrToStringUTF8）。</summary>
        public static string Utf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            var b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }
    }

    /// <summary>一个作业：C 结构体（SI）+ 缺陷表；材料、散斑档位按名字存，调内核时查预设（离线测试用不着 dll）。</summary>
    class UndtRequest
    {
        public UndtJob Job;
        public string Mode;                       // sscan / tfm / multiview_tfm / beam_field
        public string Wedge = "rexolite", Part = "carbon_steel", Speckle = "none";
        public UndtFlaw[] Flaws = new UndtFlaw[0];
        public double[][] Vertices = new double[0][];   // 和 Flaws 一一对应：折线 / 多边形顶点 x, z 交错（m）；别的类型为 null
        public string[] Ids = new string[0];      // 缺陷名：结果里的截面内下标换回名字
        public int[] Index = new int[0];          // 缺陷在 WeldSetup.Flaws 里的下标
        public double SnrDb = double.NaN;         // 开了电子噪声：后台按参考孔的 fmc_peak 换成 noise_rms（SPEC §7）
        public double Cl, Ct, Rho;                // 工件声速（m/s）、密度覆盖材料预设（标定档案 material 节的）；0 = 用预设
        public CalibrationState Cal;              // 绑了标定档案：走 undt_compute_v4 标定模式（复谱句柄、档案的衰减 / η_eff 覆盖预设）；null = 名义（v3）
        public int TxCount = 1, TxStep = 1;       // CTFM 发射分组（只给 TFM / 多视图）：1 / 1 = 单阵元全矩阵，走 v3 / v4；别的走 v5
        public bool Ctfm { get { return TxCount > 1 || TxStep > 1; } }
    }

    /// <summary>一次焊缝仿真的结果：图像（nz 行 × nx 列，行优先；NaN = 没数据）、峰值、所选角度的 A 扫和它的声线深度 ↔ 时刻表。长度单位 m，时间 s。</summary>
    class UndtResult
    {
        public bool Ok, Cancelled;
        public string Error;
        public string Mode, Kind;          // Kind：envelope / rf / field_cw / field_rf
        public double Y, T;
        public string[] FlawsInSection = new string[0];
        public int[] InSection = new int[0];   // 截面内缺陷在 WeldSetup.Flaws 里的下标（内核判的）
        public float[] Image;
        public int NX, NZ;
        public double X0, DX, Z0, DZ, MaxAbs;
        public double PeakX, PeakZ, PeakValue; // 包络峰（envelope_peak）
        public double Angle = double.NaN;
        public float[] AscanRf, AscanEnv;
        public double AscanT0, AscanDt;
        public double RayExitX, RayTan;
        public double[] RayT;              // 图像第 i 行深度在所选声线上那一点对应的 A 扫时刻
        public double Fs, FmcPeak;         // 实际采样率；确定性 FMC 的 |rf| 峰（参考孔的拿来定电子噪声）
        public double T0;                  // 实际采集窗起点（A 扫第 0 点的时刻 = AscanT0）
        public int[] ViewIds = new int[0]; // 多视图分图（want_views）：各张的视图位号，升序
        public float[][] Views;            // 和 ViewIds 一一对应，每张 nz × nx（包络，z > T 为 NaN）；没要分图为 null
        public double FmcMs, TotalMs;      // 内核里算 FMC 的时间（命中缓存为 0）、内核总耗时
        public double RoundMs;             // 界面这边量的整次调用时间
        public double CalRef = double.NaN; // 标定模式算的：0 dB = 档案里冻结的实测参考幅值（参考增益下的线性 RF 计数，不算虚拟 Φ2 孔）；名义模式 NaN
        public float[] Fmc;                // 原始 FMC（含混响、噪声）：FmcTx × FmcEl × FmcNt，(发, 收, 时刻) 行优先（同 Python simulate_fmc），第 k 点时刻 T0 + k / Fs；
        public int FmcEl, FmcNt;           //   声场模式、参考孔没有（null）。float 存：64 阵元、n_t ≈ 2000 一帧约 32 MB（估算），double 要翻倍
        public int FmcTx;                  // 发射次数：单阵元全矩阵 = FmcEl；CTFM = (FmcEl − 一组) / 间隔 + 1（第 a 次从 a·间隔号阵元起）
        public int TxCount = 1, TxStep = 1;   // 这一帧的发法（原始 FMC 页按它写「发射 a：阵元 …」）
        static readonly string[] Kinds = { "envelope", "rf", "field_cw", "field_rf" };

        public static UndtResult Fail(string error) { return new UndtResult { Error = error }; }

        /// <summary>内核写的结果 → 托管数组（指针指向 ctx 内部缓冲，下次 compute 前拷走）。keepFmc：连原始 FMC 一起拷（参考孔不要）。</summary>
        internal static UndtResult From(int rc, ref UndtResultNative o, UndtRequest q, bool keepFmc)
        {
            if (rc == UndtNative.Cancelled) return new UndtResult { Cancelled = true, Error = "已取消" };
            if (rc != UndtNative.Ok)
            {
                byte[] e = o.error ?? new byte[0];
                int n = Array.IndexOf(e, (byte)0);
                string msg = Encoding.UTF8.GetString(e, 0, n < 0 ? e.Length : n);
                return Fail(msg.Length > 0 ? msg : "仿真内核没有给出原因（返回 " + rc + "）");
            }
            if (o.kind < 0 || o.kind >= Kinds.Length || o.nx < 1 || o.nz < 1 || o.image == IntPtr.Zero) return Fail("仿真内核结果读不懂（kind " + o.kind + "，" + o.nx + " × " + o.nz + "）");
            var r = new UndtResult
            {
                Ok = true, Mode = q.Mode, Kind = Kinds[o.kind], Y = q.Job.probe.y, T = q.Job.T,
                NX = o.nx, NZ = o.nz, X0 = o.x0, Z0 = o.z0, DX = o.step, DZ = o.step, MaxAbs = o.max_abs,
                PeakX = o.envelope_peak.x, PeakZ = o.envelope_peak.z, PeakValue = o.envelope_peak.value,
                Angle = o.angle, Fs = o.fs, FmcPeak = o.fmc_peak, FmcMs = o.fmc_ms, TotalMs = o.total_ms, T0 = o.t0,
            };
            r.Image = new float[o.nx * o.nz];
            Marshal.Copy(o.image, r.Image, 0, r.Image.Length);
            var sec = new int[o.in_section == IntPtr.Zero ? 0 : Math.Max(0, o.n_in_section)];
            if (sec.Length > 0) Marshal.Copy(o.in_section, sec, 0, sec.Length);
            sec = sec.Where(k => k >= 0 && k < q.Ids.Length).ToArray();
            r.InSection = sec.Select(k => q.Index[k]).ToArray();
            r.FlawsInSection = sec.Select(k => q.Ids[k]).ToArray();
            if (o.n_ascan > 0 && o.ascan_rf != IntPtr.Zero && o.ascan_env != IntPtr.Zero)
            {
                r.AscanRf = new float[o.n_ascan]; r.AscanEnv = new float[o.n_ascan];
                Marshal.Copy(o.ascan_rf, r.AscanRf, 0, o.n_ascan);
                Marshal.Copy(o.ascan_env, r.AscanEnv, 0, o.n_ascan);
                r.AscanT0 = o.ascan_t0; r.AscanDt = o.ascan_dt;
                r.RayExitX = o.ray_exit_x; r.RayTan = o.ray_tan;
                if (o.ray_t != IntPtr.Zero) { r.RayT = new double[o.nz]; Marshal.Copy(o.ray_t, r.RayT, 0, o.nz); }
            }
            if (o.n_views > 0 && o.view_images != IntPtr.Zero)
            {
                uint bits = o.view_bits;
                r.ViewIds = Enumerable.Range(0, 21).Where(b => (bits & (1u << b)) != 0).ToArray();
                if (r.ViewIds.Length != o.n_views) return Fail("仿真内核分图读不懂（" + o.n_views + " 张，位 0x" + bits.ToString("x") + "）");
                int np = o.nx * o.nz;
                r.Views = new float[o.n_views][];
                for (int k = 0; k < o.n_views; k++) { r.Views[k] = new float[np]; Marshal.Copy(new IntPtr(o.view_images.ToInt64() + 4L * k * np), r.Views[k], 0, np); }
            }
            r.TxCount = q.TxCount; r.TxStep = q.TxStep;
            if (keepFmc && o.fmc != IntPtr.Zero && o.n_el > 0 && o.n_t > 0)
            {
                int ne = o.n_el, nt = o.n_t, ns = q.Ctfm ? CalibSession.Shots(ne, q.TxCount, q.TxStep) : ne;   // v5 的 fmc 是 发射次数 × n_el × n_t，次数由调用方按公式推
                r.Fmc = new float[(long)ns * ne * nt];
                var row = new double[nt];   // 一道一道拷：不整块拷成 double 再转（64 阵元要多占 80 MB）
                for (int k = 0; k < ns * ne; k++)
                {
                    Marshal.Copy(new IntPtr(o.fmc.ToInt64() + 8L * k * nt), row, 0, nt);
                    for (int i = 0; i < nt; i++) r.Fmc[(long)k * nt + i] = (float)row[i];
                }
                r.FmcEl = ne; r.FmcNt = nt; r.FmcTx = ns;
            }
            return r;
        }

        /// <summary>第 tx 次发射、收 rx（都从 0 起）那一道原始 FMC（拷一份，FmcNt 点）；没有 FMC 或越界返回 null。单阵元全矩阵 tx 就是发射阵元。</summary>
        public float[] FmcTrace(int tx, int rx)
        {
            int ns = FmcTx > 0 ? FmcTx : FmcEl;   // 离线拼的结果（测试）没填 FmcTx：按全矩阵
            if (Fmc == null || tx < 0 || rx < 0 || tx >= ns || rx >= FmcEl) return null;
            var a = new float[FmcNt];
            Array.Copy(Fmc, ((long)tx * FmcEl + rx) * FmcNt, a, 0, FmcNt);
            return a;
        }

        /// <summary>多视图分图里 mask 选中的视图逐像素取大（内核按 view_mask 出的 image 就是这样合的，SPEC §10.1），峰值跟着重算；不调内核。
        /// 没有分图时原样返回；mask 一个也没选时图像全 NaN、峰值 0。</summary>
        internal UndtResult Fuse(uint mask)
        {
            if (Views == null) return this;
            var r = (UndtResult)MemberwiseClone();
            var img = new float[NX * NZ];
            for (int i = 0; i < img.Length; i++) img[i] = float.NaN;
            for (int k = 0; k < ViewIds.Length; k++)
            {
                if ((mask & (1u << ViewIds[k])) == 0) continue;
                float[] v = Views[k];
                for (int i = 0; i < img.Length; i++) if (v[i] > img[i] || float.IsNaN(img[i])) img[i] = v[i];
            }
            int best = -1;
            for (int i = 0; i < img.Length; i++) if (img[i] > 0 && (best < 0 || img[i] > img[best])) best = i;
            r.Image = img;
            r.MaxAbs = r.PeakValue = best < 0 ? 0 : img[best];
            if (best >= 0) { r.PeakX = X0 + best % NX * DX; r.PeakZ = Z0 + best / NX * DZ; }
            return r;
        }

        /// <summary>第 (iz, ix) 个像素的值；出界返回 NaN。</summary>
        public double At(int iz, int ix) { return ix < 0 || iz < 0 || ix >= NX || iz >= NZ ? double.NaN : Image[iz * NX + ix]; }

        /// <summary>点 (x, z)（m，展开坐标）上的值：最近的像素。</summary>
        public double ValueAt(double x, double z) { return At((int)Math.Round((z - Z0) / DZ), (int)Math.Round((x - X0) / DX)); }

        /// <summary>所选声线上深度 z（m，展开坐标）对应的 A 扫时刻 s（声线表按图像的 z 轴，线性插值）；没有表时 NaN。</summary>
        public double TimeAtDepth(double z)
        {
            if (RayT == null || RayT.Length < 2) return double.NaN;
            double u = Math.Max(0, Math.Min(RayT.Length - 1, (z - Z0) / DZ));
            int i = Math.Min(RayT.Length - 2, (int)u);
            return RayT[i] + (RayT[i + 1] - RayT[i]) * (u - i);
        }

        /// <summary>TimeAtDepth 的反函数（表随深度单调增）。</summary>
        public double DepthAtTime(double t)
        {
            if (RayT == null || RayT.Length < 2) return double.NaN;
            if (t <= RayT[0]) return Z0;
            if (t >= RayT[RayT.Length - 1]) return Z0 + (RayT.Length - 1) * DZ;
            int i = Array.BinarySearch(RayT, t);
            if (i >= 0) return Z0 + i * DZ;
            i = ~i - 1;
            return Z0 + (i + (t - RayT[i]) / (RayT[i + 1] - RayT[i])) * DZ;
        }
    }

    sealed class UndtEngine : IDisposable
    {
        public const string Missing = "找不到焊缝仿真内核 undt.dll";
        readonly object io = new object(), gate = new object();
        IntPtr ctx, refCtx, cancel;        // cancel：内核轮询的 int32（非托管内存，地址不动）
        Action pending;
        Thread worker;
        bool busy;
        volatile bool disposed;            // 在 gate 锁里置；io 锁里的人退出前看它（Dispose 等不到 io 锁时由最后一个出 io 锁的人释放）
        internal static int DisposeWaitMs = 3000;   // 测试改成 0：模拟内核迟迟不响应取消
        internal string ReleasedBy;        // "dispose" / "worker"：谁放的 ctx（测试看）
        public int Computed;               // 内核真正算完（没取消）的次数（测试看只算最新一帧）
        /// <summary>主场景 ctx 实际用的计算后端："CUDA: 显卡名" 或 "CPU (n threads)"（建 ctx 时按环境变量 UNDT_BACKEND 选）；还没算过为 null，GPU 中途出错改用 CPU 后会变。</summary>
        public string Backend { get; private set; }

        public UndtEngine()
        {
            cancel = Marshal.AllocHGlobal(4);
            Marshal.WriteInt32(cancel, 0);
        }

        /// <summary>undt.dll 能不能用：null = 能；否则是原因（一句话，直接显示）。缺 dll、缺入口、位数不对都在这里挡住。</summary>
        public static string Check()
        {
            try
            {
                int v = UndtNative.undt_abi_version();
                return v == UndtNative.AbiVersion ? null : "焊缝仿真内核 undt.dll 版本不对（接口 " + v + "，要 " + UndtNative.AbiVersion + "）";
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is BadImageFormatException) { return Missing; }
        }

        static int v4 = -1;                // −1 还没查
        /// <summary>undt.dll 有 ABI 4 的标定入口（查一次）。Check() 不看它：名义模式照样能用旧 dll。</summary>
        public static bool V4 { get { if (v4 < 0) v4 = UndtNative.HasV4() ? 1 : 0; return v4 == 1; } }
        public const string NoV4 = "undt.dll 没有标定入口（ABI 4）：标定模式不能算（不会退回名义高斯谱）";
        static int v5 = -1;
        public static bool V5 { get { if (v5 < 0) v5 = UndtNative.HasV5() ? 1 : 0; return v5 == 1; } }
        public const string NoV5 = "undt.dll 没有 CTFM 入口（v5）：CTFM 发法算不了（不会悄悄按单阵元全矩阵算）";

        UndtSpectrum spectrum;             // 当前档案的复谱句柄：档案不变就一直复用（连续重算、GPU 都用这一个），换档案才重建；只在 io 锁里碰
        CalibrationProfile spectrumOf;

        UndtSpectrum Spectrum(CalibrationProfile p)
        {
            if (spectrum != null && spectrumOf == p) return spectrum;
            if (spectrum != null) spectrum.Dispose();
            spectrum = null;
            spectrumOf = null;
            GCHandle f = GCHandle.Alloc(p.F, GCHandleType.Pinned), re = GCHandle.Alloc(p.Re, GCHandleType.Pinned), im = GCHandle.Alloc(p.Im, GCHandleType.Pinned);
            try
            {
                var d = new UndtSpectrumDesc
                {
                    struct_size = Marshal.SizeOf(typeof(UndtSpectrumDesc)), kind = UndtNative.SpectrumFullChain, count = p.F.Length,
                    f_hz = f.AddrOfPinnedObject(), re = re.AddrOfPinnedObject(), im = im.AddrOfPinnedObject(), interp_delay_s = p.Delay,
                };
                UndtSpectrum h;
                if (UndtNative.undt_spectrum_create_v4(ref d, out h) != UndtNative.Ok || h.IsInvalid) { h.Dispose(); return null; }
                spectrum = h;
                spectrumOf = p;
                return h;
            }
            finally { f.Free(); re.Free(); im.Free(); }
        }

        /// <summary>只用 CPU：进程环境变量 UNDT_BACKEND = cpu（顶栏菜单选的，或启动前外面设的；内核同样不分大小写比）。</summary>
        public static bool CpuOnly { get { return string.Equals(Environment.GetEnvironmentVariable("UNDT_BACKEND"), "cpu", StringComparison.OrdinalIgnoreCase); } }

        /// <summary>换计算后端（顶栏 GPU ▾）："cpu" 只用 CPU 多线程，"auto" 有 NVIDIA 显卡用 GPU、没有回落 CPU（原因写在 Backend 里）。
        /// 内核在 undt_create 时读进程环境变量 UNDT_BACKEND（engine\gpu.cpp 用 GetEnvironmentVariableW），所以不动 ABI：正在算的帧置取消，
        /// 等它返回后在 io 锁里改变量、销毁两个 ctx（缓存跟着丢），下一帧按新后端重建；Backend 到那时才更新，这之前为 null。</summary>
        public void SetBackend(string mode)
        {
            lock (gate)
            {
                if (disposed) return;
                Marshal.WriteInt32(cancel, 1);
            }
            lock (io)
            {
                if (disposed) { ReleaseLocked("worker"); return; }
                Environment.SetEnvironmentVariable("UNDT_BACKEND", mode);
                if (ctx != IntPtr.Zero) UndtNative.undt_destroy(ctx);
                if (refCtx != IntPtr.Zero) UndtNative.undt_destroy(refCtx);
                ctx = refCtx = IntPtr.Zero;
                Backend = null;
                // 拿到 io 锁时要取消的那帧已经返回：清掉标志，不然直接调 Compute 的（测试）会一上来就被取消；排着新事时不清（那是 Post 要取消正在等锁的旧帧）
                lock (gate) if (pending == null) Marshal.WriteInt32(cancel, 0);
                if (disposed) ReleaseLocked("worker");
            }
        }

        /// <summary>放两个 ctx、复谱句柄、取消标志（只在 io 锁里调，可重复调）。</summary>
        void ReleaseLocked(string who)
        {
            if (ctx != IntPtr.Zero) UndtNative.undt_destroy(ctx);
            if (refCtx != IntPtr.Zero) UndtNative.undt_destroy(refCtx);
            ctx = refCtx = IntPtr.Zero;
            if (spectrum != null) spectrum.Dispose();
            spectrum = null;
            if (cancel != IntPtr.Zero) { Marshal.FreeHGlobal(cancel); cancel = IntPtr.Zero; ReleasedBy = who; }
        }

        internal bool Released { get { lock (io) return ctx == IntPtr.Zero && refCtx == IntPtr.Zero && cancel == IntPtr.Zero; } }

        /// <summary>有排着或正在算的事。</summary>
        public bool Busy { get { lock (gate) return busy || pending != null; } }

        /// <summary>同步算一个作业（后台线程里调）；reference = 用参考孔那个 ctx。出错不抛异常，返回 Ok = false 的结果；被新帧取消时 Cancelled = true。</summary>
        public UndtResult Compute(UndtRequest q, bool reference = false)
        {
            lock (io)
            {
                if (disposed) return UndtResult.Fail("仿真内核已关闭");
                var pins = new List<GCHandle>();
                var sw = Stopwatch.StartNew();
                try
                {
                    if (reference ? refCtx == IntPtr.Zero : ctx == IntPtr.Zero)
                    {
                        IntPtr c = UndtNative.undt_create();
                        if (c == IntPtr.Zero) return UndtResult.Fail("焊缝仿真内核起不来（undt_create 返回空）");
                        if (reference) refCtx = c; else ctx = c;
                    }
                    UndtJob job = q.Job;
                    double eta;
                    if (UndtNative.undt_material_preset(q.Part, out job.part, out eta) != 0) return UndtResult.Fail("仿真内核没有这种材料：" + q.Part);
                    if (UndtNative.undt_material_preset(q.Wedge, out job.wedge, out eta) != 0) return UndtResult.Fail("仿真内核没有这种楔块材料：" + q.Wedge);
                    job.speckle_eta = UndtNative.undt_speckle_eta(q.Speckle);
                    if (job.speckle_eta < 0) return UndtResult.Fail("仿真内核没有这个散斑档位：" + q.Speckle);
                    if (q.Cl > 0) job.part.cl = q.Cl;
                    if (q.Ct > 0) job.part.ct = q.Ct;
                    if (q.Rho > 0) job.part.rho = q.Rho;
                    CalibrationState cal = q.Cal;
                    UndtSpectrum spec = null;
                    if (cal != null)
                    {
                        // 标定模式：衰减（主波型的 f_ref、n，另一波型已折到同一 f_ref）、连续 η_eff 用档案的；声速、密度上面已换成档案 material 节的。缺 v4 入口就不算，不退回高斯谱
                        if (!V4) return UndtResult.Fail(NoV4);
                        if (!double.IsNaN(cal.AttL)) job.part.att_l = cal.AttL;
                        if (!double.IsNaN(cal.AttT)) job.part.att_t = cal.AttT;   // 档案缺这一波型（publish 对固体总写两个，不会发生）：留预设值
                        job.part.f_ref = cal.FRef;
                        job.part.att_n = cal.AttN;
                        job.speckle_eta = cal.Eta;
                        spec = Spectrum(cal.Profile);
                        if (spec == null) return UndtResult.Fail("内核拒收了档案的整链复谱（undt_spectrum_create_v4：频点要有限、≥ 0、严格递增，至少 2 个）");
                    }
                    var flaws = (UndtFlaw[])q.Flaws.Clone();
                    for (int i = 0; i < flaws.Length; i++)
                    {
                        if (q.Vertices[i] == null) continue;
                        GCHandle h = GCHandle.Alloc(q.Vertices[i], GCHandleType.Pinned);
                        pins.Add(h);
                        flaws[i].vertices = h.AddrOfPinnedObject();
                        flaws[i].n_vertices = q.Vertices[i].Length / 2;
                    }
                    GCHandle fh = GCHandle.Alloc(flaws, GCHandleType.Pinned);
                    pins.Add(fh);
                    job.n_flaws = flaws.Length;
                    job.flaws = flaws.Length > 0 ? fh.AddrOfPinnedObject() : IntPtr.Zero;
                    job.cancel = cancel;
                    UndtResultNative o;
                    IntPtr c0 = reference ? refCtx : ctx;
                    int rc;
                    if (q.Ctfm)
                    {
                        // CTFM：没有 v5 入口就不算（不悄悄按单阵元全矩阵出一张图冒充）
                        if (!V5) return UndtResult.Fail(NoV5);
                        var tx = new UndtTxPlan { struct_size = Marshal.SizeOf(typeof(UndtTxPlan)), first = 0, count = q.TxCount, step = q.TxStep };
                        rc = spec != null ? UndtNative.undt_compute_v5(c0, ref job, UndtNative.AmpCalibrated, spec, ref tx, out o)
                                          : UndtNative.undt_compute_v5_nominal(c0, ref job, UndtNative.AmpLegacy, IntPtr.Zero, ref tx, out o);
                    }
                    else rc = spec != null ? UndtNative.undt_compute_v4(c0, ref job, UndtNative.AmpCalibrated, spec, out o) : UndtNative.undt_compute(c0, ref job, out o);
                    if (!reference) Backend = UndtNative.Utf8(UndtNative.undt_backend_info(ctx));
                    UndtResult r = UndtResult.From(rc, ref o, q, !reference);
                    if (spec != null) r.CalRef = cal.Profile.Amplitude;
                    r.RoundMs = sw.Elapsed.TotalMilliseconds;
                    if (r.Ok) Computed++;
                    return r;
                }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is BadImageFormatException)
                {
                    return UndtResult.Fail(Missing + "：" + ex.Message);
                }
                finally
                {
                    foreach (GCHandle h in pins) h.Free();
                    if (disposed) ReleaseLocked("worker");   // Dispose 没等到 io 锁就走了：这一帧返回后由这里放，不漏
                }
            }
        }

        /// <summary>交给后台线程做；排着还没开始的那件直接换成这件，正在算的置取消（只做最新的）。work 在后台线程上跑，界面要自己 BeginInvoke 回去。</summary>
        public void Post(Action work)
        {
            lock (gate)
            {
                if (disposed) return;
                pending = work;
                Marshal.WriteInt32(cancel, 1);
                if (worker == null) { worker = new Thread(Loop) { IsBackground = true, Name = "undt" }; worker.Start(); }
                Monitor.Pulse(gate);
            }
        }

        void Loop()
        {
            while (true)
            {
                Action work;
                lock (gate)
                {
                    busy = false;
                    while (pending == null && !disposed) Monitor.Wait(gate);
                    if (disposed) return;
                    work = pending;
                    pending = null;
                    busy = true;
                    Marshal.WriteInt32(cancel, 0);   // 在锁里清：之后再 Post 置的 1 一定落在这一帧上
                }
                work();
            }
        }

        /// <summary>关掉：没开始的事丢掉，正在算的取消；等它返回（最多 3 s）再释放。等不到（内核迟迟不按取消返回）就不等了：
        /// 那一帧返回、出 io 锁之前由 Compute 自己放（放早了内核还在用会崩），不漏 ctx 和取消标志。</summary>
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                pending = null;
                Marshal.WriteInt32(cancel, 1);
                Monitor.PulseAll(gate);
            }
            if (!Monitor.TryEnter(io, DisposeWaitMs)) return;
            try { ReleaseLocked("dispose"); }
            finally { Monitor.Exit(io); }
        }
    }
}
