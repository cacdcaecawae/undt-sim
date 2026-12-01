// TpacGrab 的公共部分（不碰 SDK）：采集源接口、设置读回检查、延迟开窗、门内指标、存盘（.npy + .txt 头，格式同 PaStudio PwFile，python\undt\pastudio.py 直接能读）、读 .npy。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace TpacGrab
{
    /// <summary>configure 锁定的参数：之后只有增益、窗（start / range）、PRF 倍数、发法（tx_plan）能变（换 point_factor 要再发一次 configure）。</summary>
    public sealed class GrabConfig
    {
        public int NEl, FirstElement, PointFactor = 1;
        public double Pitch, Width, F0, Bw, Elevation;
        public double? VoltageV, PulseWidthS;
        /// <summary>FMC 采样率 = 50 MHz / point_factor（设备时钟 100 MHz，设置文件写 PointFactor = 2n，见 PwSetup.PointFactor）。</summary>
        public double Fs { get { return PwSetup.MaxSampleRate / PointFactor; } }
    }

    public sealed class GrabShot
    {
        public double GainAnalog, GainDigital, Start, Range, PrfScale = 1;
        public TxPlan Tx = new TxPlan();
        public Dictionary<string, object> Mock;     // {specimen, x_m, y_m, mount, frame_time_s}：只有 --mock 看
        /// <summary>收到这条请求的时刻（Stopwatch 计数）：在它之前就开始拼的帧是旧帧，不交出去。</summary>
        public long ReceivedTicks;
        /// <summary>这条请求被取消了（cancel、quit、EOF、父进程没了）：源在帧与帧之间、等帧的时候查。</summary>
        public Func<bool> Cancelled;
        public void ThrowIfCancelled() { if (Cancelled != null && Cancelled()) throw new OperationCanceledException("已取消"); }
    }

    /// <summary>
    /// 发法（preview / grab 的 tx_plan，import 读文件头的 tx_first / tx_count / tfm_step，同 PaStudio 的 CTFM）：第 a 次发射 = 子孔径里
    /// First + a·Step … First + a·Step + Count − 1 号阵元同时发（延时 0），每次都收整个子孔径；Shots = (n_el − First − Count) / Step + 1。默认 {0, 1, 1} = 单阵元全矩阵。
    /// </summary>
    public sealed class TxPlan
    {
        public int First, Count = 1, Step = 1;
        public bool IsDefault { get { return First == 0 && Count == 1 && Step == 1; } }
        public int Shots(int nEl) { return (nEl - First - Count) / Step + 1; }
        public int FirstOf(int a) { return First + a * Step; }
        /// <summary>第 a 次发射当「自发自收」用的接收阵元：发射组正中间那个（单阵元时就是它自己，抖动照旧读对角线）。</summary>
        public int Self(int a) { return FirstOf(a) + (Count - 1) / 2; }
        /// <summary>接收阵元 el 的 A 扫取哪次发射：组中心离 el 最近的那次（单阵元时就是第 el 次）。</summary>
        public int ShotOf(int el, int shots) { return Math.Max(0, Math.Min(shots - 1, (int)Math.Round((el - First - (Count - 1) / 2.0) / Step))); }
        public bool Same(TxPlan o) { return o.First == First && o.Count == Count && o.Step == Step; }
        public override string ToString() { return First + "," + Count + "," + Step; }

        /// <summary>整数、First ≥ 0、Count 1–64（设备一次最多激发 64 个）、Step ≥ 1、组不出 nEl 个阵元的子孔径；不合格抛 ArgumentException（what 开头）。</summary>
        public static TxPlan Make(double first, double count, double step, int nEl, string what)
        {
            Func<double, bool> whole = v => v == Math.Floor(v) && Math.Abs(v) < 1e6;
            if (!whole(first) || !whole(count) || !whole(step) || first < 0 || count < 1 || count > PwSetup.MaxTx || step < 1 || first + count > nEl)
                throw new ArgumentException(string.Format(CultureInfo.InvariantCulture, "{0}：first = {1}、count = {2}、step = {3}，要整数、first ≥ 0、count 1–{4}（设备一次最多激发 {4} 个）、step ≥ 1、first + count ≤ {5}（子孔径的阵元数）",
                    what, first, count, step, PwSetup.MaxTx, nEl));
            return new TxPlan { First = (int)first, Count = (int)count, Step = (int)step };
        }

        /// <summary>请求里的 tx_plan：没给 = 单阵元全矩阵；只认 first / count / step 三个键（写错的键不悄悄当默认）。</summary>
        public static TxPlan Parse(object v, int nEl)
        {
            if (v == null) return new TxPlan();
            var d = v as Dictionary<string, object>;
            if (d == null || d.Keys.Any(k => k != "first" && k != "count" && k != "step")) throw new ArgumentException("tx_plan 要是 {first, count, step}（都可省，默认 0 / 1 / 1）");
            return Make(Json.Num(d, "first", 0), Json.Num(d, "count", 1), Json.Num(d, "step", 1), nEl, "tx_plan");
        }
    }

    /// <summary>
    /// 合成 A 扫（preview / grab 的 sum）：全部发收对按一个回波的几何对齐后相加——kind = plane 是深 z_m 的平底面（镜面反射，按发收间距），
    /// point 是探头正中下方 x_m、深 z_m 的一个点（孔）；c_mps 是名义声速（差 3 % 时对齐只差最大声程差的 3 %：128 阵元 0.8 mm、420 mm 深约 0.03 µs）。
    /// 单道自发自收太弱时看回波、找峰用它：td-test-2 上 Φ160 × 420 的底波单道只有噪声的 3 倍，对齐相加 75 倍（2026-11-30 实测）。
    /// 阵元 x 以子孔径正中为 0，一组同时发的按组中心算。
    /// </summary>
    public sealed class SumSpec
    {
        public double Z, X, C;
        public bool Plane;

        /// <summary>没给 = null（不算合成 A 扫）；只认 kind / z_m / x_m / c_mps。</summary>
        public static SumSpec Parse(object v)
        {
            if (v == null) return null;
            var d = v as Dictionary<string, object>;
            string kind = d == null ? null : Json.Str(d, "kind");
            if (d == null || d.Keys.Any(k => k != "kind" && k != "z_m" && k != "x_m" && k != "c_mps") || kind != "plane" && kind != "point")
                throw new ArgumentException("sum 要是 {kind: plane | point, z_m, x_m = 0, c_mps}");
            var s = new SumSpec { Plane = kind == "plane", Z = Json.Num(d, "z_m", double.NaN), X = Json.Num(d, "x_m", 0), C = Json.Num(d, "c_mps", double.NaN) };
            if (!(s.Z > 0 && s.Z < 10 && Math.Abs(s.X) < 10 && s.C > 100 && s.C < 20000)) throw new ArgumentException("sum：z_m 要在 (0, 10) m、|x_m| < 10 m、c_mps 在 100–20000");
            return s;
        }

        /// <summary>
        /// 按探头频带带通（零相位：高斯包络的余弦核 = 频域以 ±f0 为中心、半高全宽 bw·f0 的高斯；f0 处增益 1）。合成 A 扫必须带通：
        /// 各道都有、相位一致的低频干扰（和 ADC 零点）相加后和回波一样按道数涨，不带通时 td-test-2 上 F13-380 的 Φ2 孔只有「噪声」的 1.7 倍、
        /// 底面 111 倍；带通后孔 10.5 倍（对回波前的噪声）、底面 399 倍（PaStudio 存的一帧，CTFM 单阵元，2026-11-30）。PaStudio 成像前也有预处理。
        /// 窗两头当 0 补。
        /// </summary>
        /// <summary>Band 核的半宽（采样）：±3.5σ。门里的滤波输出用到门两边各这么多个原始样点（2.25 MHz、70 %、50 MHz 是 42 个，0.83 µs；同 Python expcal._band_half）。</summary>
        public static int BandHalf(double dt, double f0, double bw) { return (int)Math.Ceiling(3.5 * 2.355 / (2 * Math.PI * bw * f0) / dt); }

        public static double[] Band(double[] s, double dt, double f0, double bw)
        {
            double st = 2.355 / (2 * Math.PI * bw * f0);   // 时域高斯的 σ（s）
            int h = BandHalf(dt, f0, bw);
            var k = new double[2 * h + 1];
            double norm = 0;
            for (int j = -h; j <= h; j++)
            {
                double t = j * dt, g = Math.Exp(-t * t / (2 * st * st)), cs = Math.Cos(2 * Math.PI * f0 * t);
                k[j + h] = g * cs; norm += g * cs * cs;
            }
            var o = new double[s.Length];
            for (int i = 0; i < s.Length; i++)
            {
                double a = 0;
                for (int j = Math.Max(-h, -i), m = Math.Min(h, s.Length - 1 - i); j <= m; j++) a += k[j + h] * s[i + j];
                o[i] = a / norm;
            }
            return o;
        }

        /// <summary>发射点 xs、接收点 xr 这一对比正下方一来一回（2z / c）晚到多少秒（≥ 0）。</summary>
        public double Delay(double xs, double xr)
        {
            double t = Plane ? 2 * Math.Sqrt(Z * Z + (xs - xr) * (xs - xr) / 4) : Math.Sqrt(Z * Z + (xs - X) * (xs - X)) + Math.Sqrt(Z * Z + (xr - X) * (xr - X));
            return (t - 2 * Z) / C;
        }
    }

    /// <summary>一帧 FMC：Data 按 [接收][发射][采样]（C 顺序，PaStudio 的布局）：N 个接收阵元（整个子孔径）× Shots 次发射（Tx 的发法）。</summary>
    public sealed class GrabFrame
    {
        public int N, Shots, Samples;
        public TxPlan Tx = new TxPlan();
        public double T0, Dt, GainAnalog, GainDigital;
        public short[] Data;
        public long Seq;
        public string BitSize = "Bits16", Hardware = "", Serial = "", Filter = "none";
        public bool Simulated, GainReadback;
        public int EffectiveBits = 14;
        /// <summary>采这一帧时那份设置的读回检查（Readback.Item 的表）：有 mismatch 的帧不进统计、不落盘。</summary>
        public Dictionary<string, object> Checks;
        public double FullScale { get { return 1 << (EffectiveBits - 1); } }
        public int Index(int tx, int rx, int i) { return (rx * Shots + tx) * Samples + i; }
    }

    /// <summary>采集源：--mock（undt.dll 合成）或真机（bin\TpacGrabSdk.dll，运行时加载）。</summary>
    public interface IGrabSource : IDisposable
    {
        bool Connected { get; }
        /// <summary>一条 A 扫最多几点（mini FMC 实测 4095）。</summary>
        int MaxPoints { get; }
        Dictionary<string, object> Connect(string address, string hardware);
        /// <summary>已经配置过时先关发射再换（point_factor 能这样换）；失败后算没配置。</summary>
        void Configure(GrabConfig c);
        /// <summary>status 的 checks：Readback.Keys 每项一个 Readback.Item（设备里现在这份设置的读回）。</summary>
        Dictionary<string, object> Checks();
        /// <summary>连采 frames 帧，每帧交给 sink（同一个线程上，按顺序）。读回有 mismatch 时不开发射、报错；
        /// shot.Cancelled 在帧与帧之间、等帧时查（抛 OperationCanceledException，先关发射）。</summary>
        void Acquire(GrabShot shot, int frames, Action<GrabFrame> sink);
    }

    /// <summary>
    /// 设置读回检查（status.checks，也原样进记录的 config.checks）：每项 {state, value, expected, source, note}。
    /// state：confirmed = 设备读回且和设置一致；mismatch = 读回和设置不符（grab / preview 拒采）；unsupported = 读不回，只能靠设置文件保证（不拦）。
    /// 读回失败一律 unsupported，绝不当成一致。source：readback / setup_file / mock。
    /// </summary>
    public static class Readback
    {
        public static readonly string[] Keys = { "tgc_off", "averaging_off", "raw_rf", "tx_plan", "rx_aperture", "window", "high_voltage_v", "gain" };
        public static readonly string[] States = { "confirmed", "mismatch", "unsupported" };

        public static Dictionary<string, object> Item(string state, object value, object expected, string source, string note)
        {
            return new Dictionary<string, object> { { "state", state }, { "value", value }, { "expected", expected }, { "source", source }, { "note", note } };
        }

        /// <summary>
        /// gain 项：设置文件给每个 cycle 都写了模拟 / 数字增益（PwSetup.Text），所以逐 cycle 读（原来只读 cycle 0、整帧记它）。a[c] / d[c] 为 null = 第 c 个 cycle 读不回。
        /// 各 cycle 读回彼此不同 = mismatch（拒采）；全部读回、彼此相同 = confirmed，value 是读回值——和设的差一点（设备按步进量化）时记录、文件头记读回值；
        /// 有 cycle 读不回 = unsupported（只能记设的值，source = setup_file）。
        /// </summary>
        public static Dictionary<string, object> Gain(double?[] a, double?[] d, double wantA, double wantD, string source, int total = 0, int[] cycles = null)
        {
            int first = -1, bad = -1, unread = 0;
            total = Math.Max(total, a.Length);
            Func<int, int> no = c => cycles != null ? cycles[c] : c;   // 抽查时 a[c] 是第 cycles[c] 个 cycle：报错写真的 cycle 号（以前抽到的 cycle 255 报成「cycle 7」）
            for (int c = 0; c < a.Length; c++)
            {
                if (a[c] == null || d[c] == null) { unread++; continue; }
                if (first < 0) first = c;
                else if (bad < 0 && (a[c] != a[first] || d[c] != d[first])) bad = c;
            }
            Func<double?, double?, string> db = (x, y) => string.Format(CultureInfo.InvariantCulture, "{0} + {1} dB", x, y);
            Func<int, object> val = c => new Dictionary<string, object> { { "analog_db", a[c] }, { "digital_db", d[c] } };
            var want = new Dictionary<string, object> { { "analog_db", wantA }, { "digital_db", wantD } };
            if (bad >= 0)
                return Item("mismatch", val(bad), want, source, "cycle " + no(first) + " 读回 " + db(a[first], d[first]) + "，cycle " + no(bad) + " 读回 " + db(a[bad], d[bad]) + "：各 cycle 的增益不一样（value 是 cycle " + no(bad) + " 的）");
            if (first < 0 || unread > 0) return Item("unsupported", null, want, "setup_file", unread + " / " + a.Length + " 个 cycle 读不回增益：记设的值");
            return Item("confirmed", val(first), want, source, Scope(a.Length, total) + " 读回 " + db(a[first], d[first])
                + (a[first] != wantA || d[first] != wantD ? "，和设的 " + db(wantA, wantD) + " 不同（设备量化）：记录读回值" : ""));
        }

        /// <summary>
        /// 改了增益 / 窗 / PRF 之后只抽查这几个 cycle（第一个、最后一个、中间均匀的，共 k 个；n ≤ k 时全部）。整份逐 cycle 读回 256 个 cycle 约 12.3 s
        /// （td-test-2，2026-11-30，改一次增益要等 16–22 s）；用户原来的软件（TPAC\software 的 PwCapture.ReadBack）只读 cycle 数、FMC 和各 cycle 的窗。
        /// 配置后第一次写、换发法时仍然全部核对（SdkSource.Write）。shortcut: 没抽到的 cycle 写坏了查不出来，要严格时 status 会整份读一遍
        /// </summary>
        public static int[] Spot(int n, int k = 8)
        {
            return n <= k ? Enumerable.Range(0, n).ToArray() : Enumerable.Range(0, k).Select(i => (int)Math.Round(i * (n - 1.0) / (k - 1))).Distinct().ToArray();
        }

        /// <summary>逐 cycle 汇总，只看 cs 里的 cycle（没抽到的不算读不回）：有不符 = mismatch（at = 第一个不符的 cycle），有读不回的 = unsupported，都读回且一致 = confirmed。</summary>
        public static string Tri(int[] cs, int n, Func<int, bool?> ok, out string where, out int at)
        {
            int bad = -1, unread = 0;
            foreach (int c in cs)
            {
                bool? v = ok(c);
                if (v == false) { if (bad < 0) bad = c; }
                else if (v == null) unread++;
            }
            at = bad >= 0 ? bad : cs.Length > 0 ? cs[0] : 0;
            where = bad >= 0 ? "cycle " + bad + " 不符" : unread > 0 ? unread + " / " + cs.Length + " 个 cycle 读不回" : Scope(cs.Length, n) + " 读回一致";
            return bad >= 0 ? "mismatch" : unread > 0 ? "unsupported" : "confirmed";
        }

        /// <summary>说明里写查了几个 cycle：全部，或者抽查。</summary>
        public static string Scope(int k, int n) { return k < n ? "抽查 " + k + " / " + n + " 个 cycle（改了增益 / 窗 / PRF；配置后第一次写全部核对过）" : "全部 " + n + " 个 cycle"; }

        /// <summary>关发射没读回确认（真机、mock 同一句话）：确认关掉之前不再开发射，stop 每次都重试硬件，空闲定时器也每秒重试。</summary>
        public static IOException OffUnconfirmed(Exception e)
        {
            return new IOException("关发射没确认（" + e.GetBaseException().Message + "）：发射可能还开着，确认关掉之前不开发射；发 stop 重试（空闲时每秒也自动重试），一直不行就断开设备、断高压", e);
        }

        /// <summary>tx_plan 项的值：FMC 开关、cycle 数、第 cycle 个 cycle（不符时是第一个不符的）发的阵元（探头上的绝对号）和各自的发射延时（读不回为 null）。</summary>
        public static Dictionary<string, object> Tx(object fmc, object cycles, int cycle, object elements, object delays)
        {
            return new Dictionary<string, object> { { "fmc", fmc }, { "cycles", cycles }, { "cycle", cycle }, { "tx_elements", elements }, { "delays_s", delays } };
        }

        /// <summary>window 项的值：A 扫起点、范围、点数（含两头）、设备的 PointFactor（= 2 × point_factor）。</summary>
        public static Dictionary<string, object> Window(double start, double range, int points, int devicePointFactor)
        {
            return new Dictionary<string, object> { { "start_s", start }, { "range_s", range }, { "points", points }, { "device_point_factor", devicePointFactor } };
        }

        /// <summary>不符的项（「键（说明）」，分号隔开）；都没有时 null。没有检查表也算不符（不能当成一致）。</summary>
        public static string Mismatch(Dictionary<string, object> checks)
        {
            if (checks == null) return "没有读回检查";
            string[] bad = checks.Where(kv => Json.Str(kv.Value, "state") == "mismatch").Select(kv => kv.Key + "（" + Json.Str(kv.Value, "note") + "）").ToArray();
            return bad.Length > 0 ? string.Join("；", bad) : null;
        }
    }

    static class Json
    {
        static JavaScriptSerializer Js { get { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 }; } }

        /// <summary>一行 ASCII JSON（非 ASCII 转 \uXXXX：不依赖管道两头的代码页）。</summary>
        public static string Write(object o)
        {
            string s = Js.Serialize(o);
            var b = new StringBuilder(s.Length + 16);
            foreach (char c in s) if (c < 0x80) b.Append(c); else b.Append("\\u").Append(((int)c).ToString("x4"));
            return b.ToString();
        }

        public static Dictionary<string, object> Read(string json)
        {
            var d = Js.DeserializeObject(json) as Dictionary<string, object>;
            if (d == null) throw new ArgumentException("请求要是 JSON 对象");
            return d;
        }

        public static object Get(object d, string k) { object v; return d is Dictionary<string, object> m && m.TryGetValue(k, out v) ? v : null; }
        public static bool Has(object d, string k) { return Get(d, k) != null; }
        public static string Str(object d, string k, string dflt = null) { return Get(d, k) as string ?? dflt; }

        public static double Num(object d, string k, double dflt = double.NaN)
        {
            object v = Get(d, k);
            if (v == null) return dflt;
            if (v is string || v is bool) throw new ArgumentException(k + " 要是数");
            double x = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            if (double.IsNaN(x) || double.IsInfinity(x)) throw new ArgumentException(k + " 要是有限数");
            return x;
        }

        /// <summary>必填的数。</summary>
        public static double Need(object d, string k)
        {
            double x = Num(d, k);
            if (double.IsNaN(x)) throw new ArgumentException("缺 " + k);
            return x;
        }

        public static double[] Pair(object d, string k) { return ToPair(Get(d, k), k); }

        static double[] ToPair(object v, string k)
        {
            if (v == null) return null;
            object[] a = v as object[] ?? (v as System.Collections.ArrayList)?.ToArray();
            if (a == null || a.Length != 2) throw new ArgumentException(k + " 要是两个数 [起, 止]");
            var r = new[] { Convert.ToDouble(a[0], CultureInfo.InvariantCulture), Convert.ToDouble(a[1], CultureInfo.InvariantCulture) };
            if (!(r[1] > r[0])) throw new ArgumentException(k + "：止要大于起");
            return r;
        }

        /// <summary>时间门：gate_s（一个）在前、gates_s（[[起, 止], …]）接着，metrics_by_gate 按这个顺序；都没给时 null（整个窗当门）。</summary>
        public static double[][] Gates(object d)
        {
            var r = new List<double[]>();
            double[] g = Pair(d, "gate_s");
            if (g != null) r.Add(g);
            object v = Get(d, "gates_s");
            if (v != null)
            {
                object[] a = v as object[];
                if (a == null) throw new ArgumentException("gates_s 要是 [[起, 止], …]");
                for (int i = 0; i < a.Length; i++) r.Add(ToPair(a[i] ?? new object[0], "gates_s[" + i + "]"));
            }
            return r.Count > 0 ? r.ToArray() : null;
        }
    }

    static class Windowing
    {
        /// <summary>
        /// 延迟开窗：目标时间段 [ta, tb]（s）前后各留 margin，落在采样格上，不超过设备一条 A 扫的点数上限。
        /// 留了余量装不下、不留前余量就装得下时把起点往后挪到刚好装下（不越过 ta）。fits = 目标段本身整段在窗里。
        /// 装不下时 suggest_point_factor = 能装下的最小抽点倍数（只试到 2 = 25 MHz）；都装不下为 null（要分窗）。
        /// </summary>
        public static Dictionary<string, object> Plan(double ta, double tb, double margin, int pointFactor, int maxPoints)
        {
            if (!(tb > ta) || ta < 0 || margin < 0) throw new ArgumentException("t_s 要 0 ≤ 起 < 止，margin_s ≥ 0");
            double start, range;
            bool fits = Fit(ta, tb, margin, PwSetup.MaxSampleRate / pointFactor, maxPoints, out start, out range);
            object suggest = fits ? (object)pointFactor : null;
            for (int pf = pointFactor + 1; suggest == null && pf <= 2; pf++)
            {
                double s, r;
                if (Fit(ta, tb, margin, PwSetup.MaxSampleRate / pf, maxPoints, out s, out r)) suggest = pf;
            }
            double fs = PwSetup.MaxSampleRate / pointFactor;
            return new Dictionary<string, object>
            {
                { "start_s", start }, { "range_s", range }, { "points", (int)Math.Round(range * fs) + 1 }, { "fs_hz", fs },
                { "fits", fits }, { "suggest_point_factor", suggest },
            };
        }

        static bool Fit(double ta, double tb, double margin, double fs, int maxPoints, out double start, out double range)
        {
            double cap = (maxPoints - 1) / fs;            // 点数含两头：n 点覆盖 (n − 1)/fs
            double k = Math.Max(0, Math.Floor((ta - margin) * fs + 1e-9));
            if (tb > k / fs + cap) k = Math.Min(Math.Floor(ta * fs + 1e-9), Math.Ceiling((tb - cap) * fs - 1e-9));
            start = k / fs;
            range = Math.Min(Math.Ceiling((tb + margin - start) * fs - 1e-9) / fs, cap);
            return tb <= start + range + 1e-12;
        }
    }

    /// <summary>
    /// 门内指标（削波只按门内判），流式：逐帧只累加门内各点的和、削波数（原来每个门留每帧门内那一段：64 × 64 阵元 × 4095 点 × 32 帧、一个整窗的门
    /// 就是 1 GiB，门重复给两遍再翻倍）。要用平均帧的项（帧间相关、抖动、噪声）等全部帧到齐后再从已落盘的帧读第二遍；
    /// 两遍的运算顺序和原来逐帧留段的写法一样（double 累加整数是精确的），结果逐位相同（GrabTests 拿原来的写法对拍）。
    /// 采样范围相同的门（gates_s 里重复给的、和 gate_s 一样的）只算一份。
    /// 实测（mock，64 阵元 × 4095 点 × 32 帧、一个整窗的门，比 1 帧热身多涨的峰值私有内存）：原来 +1424 MB，现在 +734 MB，64 帧还是 +735 MB——
    /// 剩下的是逐帧的大对象垃圾等 GC（mock 每帧新分配一份，真机 PwAssembler.Take 也是），不随帧数涨；常驻的只有一份 double 和（134 MB）。
    /// 门是闭区间：第 k 个采样在门里当且仅当 起 ≤ t0 + k·dt ≤ 止（只留 1e-6 个采样的浮点余量）；超出采集窗的部分截掉。
    /// 原来按 floor / ceil 取，门边不在采样格上时两头各多算一个门外采样，门外紧挨着的削波会被算成门内。
    /// </summary>
    sealed class GateStats
    {
        const double Eps = 1e-6;
        readonly double[][] gates;           // null：整个窗当一个门
        readonly int element;
        int[] k0, k1;                        // 每个门的采样范围，闭区间 [k0, k1]
        int[] of;                            // 第 g 个门用第 of[g] 份统计（采样范围和前面的门相同时指向那一个）
        double[][] sum;                      // 每份：门内各点（[发收对][门内采样]，发收对 = 全部接收 × 全部发射）逐帧累加；算指标时就地除成平均帧
        long[] clip, seen;                   // 每份门：削波的样点数、查过的样点数（带合成 A 扫时比原始门多：挪过的段 + 带通核两边，clip_gate = clip / seen）
        int half;                            // 合成 A 扫带通核的半宽（采样），没有合成 A 扫时 0
        Dictionary<string, object>[] res;
        readonly List<string> files = new List<string>();   // 每帧落盘的 .npy：第二遍从这里读
        int n, shots, samples, frames;       // n 个接收 × shots 次发射
        double fullScale;
        long clipAny, total;
        double[] self;                       // element 收、离它最近的那次发射（单阵元时 = 自发自收）那一道，逐帧累加（整个窗）
        readonly SumSpec sumSpec;            // 有：全部发收对按它对齐相加，逐帧累加进 syn（合成 A 扫）
        readonly double pitch, f0, bw;       // 阵元间距；探头中心频率、相对带宽（合成 A 扫按它带通）
        double[] syn;
        int[] shift;                         // 每个发收对（按 Data 的顺序）往前挪几个采样再加
        public GrabFrame First;

        public GateStats(double[][] gates, int element, SumSpec sum = null, double pitch = 0, double f0 = 0, double bw = 0)
        {
            this.gates = gates; this.element = element; sumSpec = sum; this.pitch = pitch; this.f0 = f0; this.bw = bw;
            if (sum != null && !(pitch > 0 && f0 > 0 && bw > 0)) throw new ArgumentException("合成 A 扫要阵元间距、探头中心频率和带宽（先 configure）");
        }

        public bool HasSum { get { return sumSpec != null; } }

        /// <summary>file：这一帧落盘的 .npy（可以还没写，第二遍才读）；只有单帧的 preview 给 null。</summary>
        public void Add(GrabFrame f, string file)
        {
            if (First == null)
            {
                First = f;
                n = f.N; shots = f.Shots; samples = f.Samples; fullScale = f.FullScale;
                int g = gates == null ? 1 : gates.Length;
                k0 = new int[g]; k1 = new int[g]; of = new int[g]; sum = new double[g][]; clip = new long[g]; seen = new long[g];
                for (int i = 0; i < g; i++)
                {
                    k0[i] = 0; k1[i] = samples - 1;
                    if (gates != null)
                    {
                        // 先在 double 里夹到窗内再转 int（门离窗很远时不溢出）
                        k0[i] = (int)Math.Min(samples, Math.Max(0, Math.Ceiling((gates[i][0] - f.T0) / f.Dt - Eps)));
                        k1[i] = (int)Math.Max(-1, Math.Min(samples - 1, Math.Floor((gates[i][1] - f.T0) / f.Dt + Eps)));
                        if (k1[i] < k0[i]) throw new ArgumentException("时间门" + (g > 1 ? " " + i : "") + " [" + Us(gates[i][0]) + ", " + Us(gates[i][1]) + "] µs 不在采集窗 [" + Us(f.T0) + ", " + Us(f.T0 + (samples - 1) * f.Dt) + "] µs 里");
                    }
                    of[i] = i;
                    for (int j = 0; j < i; j++) if (k0[j] == k0[i] && k1[j] == k1[i]) { of[i] = j; break; }
                    if (of[i] == i) sum[i] = new double[n * shots * (k1[i] - k0[i] + 1)];
                }
                self = new double[samples];
                if (sumSpec != null)
                {
                    syn = new double[samples];
                    shift = new int[n * shots];
                    half = SumSpec.BandHalf(f.Dt, f0, bw);
                    Func<double, double> x = e => (e - (n - 1) / 2.0) * pitch;
                    for (int r = 0; r < n; r++)
                        for (int a = 0; a < shots; a++)
                            shift[r * shots + a] = (int)Math.Round(sumSpec.Delay(x(f.Tx.FirstOf(a) + (f.Tx.Count - 1) / 2.0), x(r)) / f.Dt);
                }
            }
            else if (f.N != n || f.Shots != shots || !f.Tx.Same(First.Tx) || f.Samples != samples || f.T0 != First.T0 || f.Dt != First.Dt || f.GainAnalog != First.GainAnalog || f.GainDigital != First.GainDigital)
                throw new InvalidOperationException("帧的形状、发法、采集窗或增益中途变了（一次 grab / import 的帧要同一组设置）");
            int pairs = n * shots;
            double lim = 0.98 * fullScale;
            short[] d = f.Data;
            for (int g = 0; g < k0.Length; g++)
            {
                if (of[g] != g) continue;
                int nw = k1[g] - k0[g] + 1;
                double[] s = sum[g];
                long c = 0, m = 0;
                for (int p = 0; p < pairs; p++)
                {
                    for (int i = 0, o = p * samples + k0[g], q = p * nw; i < nw; i++) { short v = d[o + i]; s[q + i] += v; if (Math.Abs((int)v) >= lim) c++; }
                    m += nw;
                    // 合成 A 扫门里用到的是每一对「门 + 它挪的采样数」那一段、带通核两边再各多用 half 个：原始门外的这些样点也查削波
                    // （以前只查原始门：浅平面配宽孔径时外侧收发对晚到原始门外、削波了没人查，增益线性照样合格；又漏了紧挨着门外、滤波核用得到的样点，
                    // F13 的沉孔底只比底面门早 0.2 µs，GPT 审查 2026-11-30）
                    if (shift == null) continue;
                    int lo = Math.Max(0, k0[g] + shift[p] - half), hi = Math.Min(samples - 1, k1[g] + shift[p] + half), o0 = p * samples;
                    for (int i = lo, e = Math.Min(hi, k0[g] - 1); i <= e; i++, m++) if (Math.Abs((int)d[o0 + i]) >= lim) c++;
                    for (int i = Math.Max(lo, k1[g] + 1); i <= hi; i++, m++) if (Math.Abs((int)d[o0 + i]) >= lim) c++;
                }
                clip[g] += c;
                seen[g] += m;
            }
            for (int i = 0; i < d.Length; i++) if (Math.Abs((int)d[i]) >= lim) clipAny++;
            total += d.Length;
            int e0 = f.Index(f.Tx.ShotOf(element, shots), element, 0);
            for (int i = 0; i < samples; i++) self[i] += d[e0 + i];
            if (syn != null)
                for (int p = 0; p < pairs; p++)
                    for (int i = 0, o = p * samples + shift[p], m = samples - shift[p]; i < m; i++) syn[i] += d[o + i];
            files.Add(file);
            frames++;
        }

        static string Us(double t) { return (t * 1e6).ToString("0.##", CultureInfo.InvariantCulture); }

        public int[] Ascan() { return self.Select(v => (int)Math.Round(v / frames)).ToArray(); }

        /// <summary>合成 A 扫（平均帧）÷ 发射次数、按探头频带带通（SumSpec.Band）：全矩阵时各道不相关的噪声还是单道那么大，对齐了的回波按道数涨；
        /// 时间轴是正下方来回的到时。</summary>
        public int[] AscanSum()
        {
            double[] m = syn.Select(v => v / ((double)frames * shots)).ToArray();
            return SumSpec.Band(m, First.Dt, f0, bw).Select(v => (int)Math.Round(v)).ToArray();
        }

        /// <summary>grab / import 的 metrics：第一个门（没给门时整个窗）的指标 + clip_any（整帧）。</summary>
        public Dictionary<string, object> Metrics()
        {
            var r = new Dictionary<string, object>(Results()[of[0]]);
            r["clip_any"] = clipAny / (double)total;
            return r;
        }

        /// <summary>metrics_by_gate：给了的每个门一份，顺序同 gate_s、gates_s；没给门时空。</summary>
        public object[] ByGate() { return Enumerable.Range(0, gates == null ? 0 : gates.Length).Select(g => (object)new Dictionary<string, object>(Results()[of[g]])).ToArray(); }

        /// <summary>每份门：clip_gate、peak_gate（平均帧门内 |x| 最大）、rms_gate（平均帧门内全部发收对的 RMS，散斑 RMS 读它）；
        /// ≥ 2 帧时再加 snr_gate_db、frame_corr_min、jitter_samples、noise_rms（帧间差分估的单帧噪声）。只算一次（sum 就地变成平均帧）。</summary>
        Dictionary<string, object>[] Results()
        {
            if (res != null) return res;
            int G = k0.Length, M = frames;
            var r = new Dictionary<string, object>[G];
            var mm = new double[G];
            var peaks = new double[G];
            for (int g = 0; g < G; g++)
            {
                if (of[g] != g) continue;
                double[] mean = sum[g];
                int len = mean.Length;
                double peak = 0, m2 = 0;
                for (int i = 0; i < len; i++) { mean[i] /= M; peak = Math.Max(peak, Math.Abs(mean[i])); m2 += mean[i] * mean[i]; }
                mm[g] = m2; peaks[g] = peak;
                r[g] = new Dictionary<string, object>
                {
                    // clip_gate 按真查过的样点数（以前分母只算原始门，带合成 A 扫时全削顶报 1.26）
                    { "clip_gate", clip[g] / (double)seen[g] }, { "peak_gate", peak }, { "rms_gate", Math.Sqrt(m2 / len) },
                    { "snr_gate_db", null }, { "frame_corr_min", null }, { "jitter_samples", null }, { "noise_rms", null },
                };
            }
            if (M >= 2)
            {
                // 第二遍：按帧的先后从盘上读回来（每次只有一帧在内存里），每份门的运算顺序同原来逐帧留段的写法
                var dd = new double[G];
                var corr = Enumerable.Repeat(1.0, G).ToArray();
                var jit = new double[G];
                foreach (string file in files)
                {
                    if (file == null) throw new InvalidOperationException("多帧的统计要从落盘的帧读第二遍，这一帧没有落盘");
                    short[] d = GrabFile.ReadNpy(file, n, shots, samples);
                    for (int g = 0; g < G; g++)
                    {
                        if (of[g] != g) continue;
                        double[] mean = sum[g];
                        int nw = k1[g] - k0[g] + 1, a = k0[g];
                        double sm = 0, sq = 0, e2 = dd[g];
                        for (int p = 0, i = 0; p < n * shots; p++)
                            for (int k = 0, o = p * samples + a; k < nw; k++, i++) { short v = d[o + k]; double e = v - mean[i]; e2 += e * e; sm += v * mean[i]; sq += (double)v * v; }
                        dd[g] = e2;
                        corr[g] = Math.Min(corr[g], sm / Math.Sqrt(Math.Max(sq * mm[g], 1e-300)));
                        // 抖动：每次发射「自发自收」那一道（收的是发射组正中间的阵元，单阵元时就是对角线、顺序同原来）与平均帧的互相关，滞后 −3 … 3 采样里的峰，抛物线细化
                        var c = new double[7];
                        for (int L = -3; L <= 3; L++)
                            for (int e = 0; e < shots; e++)
                            {
                                int pe = First.Tx.Self(e) * shots + e, o = pe * nw, so = pe * samples + a;
                                for (int i = Math.Max(0, -L); i < Math.Min(nw, nw - L); i++) c[L + 3] += d[so + i + L] * mean[o + i];
                            }
                        int b = Array.IndexOf(c, c.Max());
                        double den = b > 0 && b < 6 ? c[b - 1] - 2 * c[b] + c[b + 1] : 0;
                        jit[g] = Math.Max(jit[g], Math.Abs(b - 3 + (den < 0 ? 0.5 * (c[b - 1] - c[b + 1]) / den : 0)));
                    }
                }
                for (int g = 0; g < G; g++)
                {
                    if (of[g] != g) continue;
                    double noise = Math.Sqrt(dd[g] / ((double)sum[g].Length * (M - 1)));
                    r[g]["noise_rms"] = noise;
                    r[g]["snr_gate_db"] = noise > 0 ? (object)(20 * Math.Log10(Math.Max(peaks[g], 1e-300) / noise)) : null;
                    r[g]["frame_corr_min"] = corr[g];
                    r[g]["jitter_samples"] = jit[g];
                }
            }
            return res = r;
        }
    }

    static class GrabFile
    {
        static string Inv(double v) { return v.ToString("R", CultureInfo.InvariantCulture); }

        /// <summary>
        /// 存一帧：file（.npy）+ 同名 .txt 头；返回契约 v2 的记录片段（path 相对 dir）。config 原样进 record.config，其中 readback.tcg_on_rf 定记录的 tcg_on_rf。
        /// 不覆盖：先写成 .part 临时文件（CreateNew），写完再改名（目标已有就报错，File.Move 本身也不覆盖）；改好名的路径记进 created，
        /// 这一批半路失败或取消时调用方按它删（只删这一批自己写的）。
        /// </summary>
        public static Dictionary<string, object> Save(GrabFrame d, string dir, string file, GrabConfig cfg, Dictionary<string, object> config, List<string> created)
        {
            string path = Path.Combine(dir, file), txt = Path.ChangeExtension(path, ".txt");
            if (File.Exists(path) || File.Exists(txt)) throw new IOException(file + " 已经有了：不覆盖已采的数据（换 name 或 batch）");
            object rb = Json.Get(config, "readback");
            object tcg = Json.Get(Json.Get(rb, "tcg_on_rf"), "value");
            bool tcgOn = tcg is bool && (bool)tcg;
            double fs = 1 / d.Dt;
            var s = new StringBuilder();
            s.Append("# FMC 数据，TpacGrab 写（格式同 PaStudio PwFile）。数组按 C 顺序 [接收阵元][发射][采样]，小端\r\n");
            s.Append("data=" + file + "\r\ndtype=int16\r\n");
            s.Append("rx=" + d.N + "\r\nangles=" + d.Shots + "\r\nsamples=" + d.Samples + "\r\n");
            s.Append("fs_hz=" + Inv(fs) + "\r\nt0_s=" + Inv(d.T0) + "\r\ndt_s=" + Inv(d.Dt) + "\r\n");
            s.Append("bit_size=" + d.BitSize + "\r\nfmc=1\r\nseq=" + d.Seq + "\r\n");
            s.Append("time=" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + "\r\n");
            s.Append("hardware=" + d.Hardware + "\r\nserial=" + d.Serial + "\r\nsimulated=" + (d.Simulated ? 1 : 0) + "\r\n");
            // 子孔径：文件里只有这 n 个接收阵元，阵元从 0 编号；探头上的起始阵元另记在 element_offset。
            // 发法的键同 PaStudio：「发射」维第 a 次从 tx_first + a·tfm_step 号起（子孔径里的号）连发 tx_count 个；单阵元全矩阵写 0 / 1 / 1（同原来，pastudio.py 现有读法直接能读）
            s.Append("pitch_m=" + Inv(cfg.Pitch) + "\r\ntx_first=" + d.Tx.First + "\r\ntx_count=" + d.Tx.Count + "\r\ntime_zero_s=0\r\nmode=ctfm\r\ntfm_step=" + d.Tx.Step + "\r\n");
            s.Append("gain_analog_db=" + Inv(d.GainAnalog) + "\r\ngain_digital_db=" + Inv(d.GainDigital) + "\r\nelement_offset=" + cfg.FirstElement + "\r\n");
            // 以下是后加的键（pastudio.py 不用、不冲突）：有效位数、批次、读回来源——再 import 时原样带回记录。
            // tcg_on_rf、averaging_count 只在知道时写（import 的源文件没记时 value 是 null）：不把「不知道」写成「关 / 1」
            s.Append("effective_bits=" + d.EffectiveBits + "\r\nbatch=" + Json.Str(config, "batch") + "\r\n");
            if (tcg is bool) s.Append("tcg_on_rf=" + (tcgOn ? 1 : 0) + "\r\n");
            if (Json.Get(Json.Get(rb, "averaging"), "value") != null) s.Append("averaging_count=1\r\n");
            foreach (string k in new[] { "tcg_on_rf", "averaging" })
                foreach (string f in new[] { "state", "source" })
                {
                    string v = Json.Str(Json.Get(rb, k), f);
                    if (v != null) s.Append(k + "_" + f + "=" + v + "\r\n");
                }
            string gs = Json.Str(Json.Get(rb, "gain_analog_db"), "source");
            if (gs != null) s.Append("gain_source=" + gs + "\r\n");
            foreach (var kv in config.Where(kv => kv.Key.StartsWith("source_", StringComparison.Ordinal)))
                s.Append(kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture).Replace("\r", " ").Replace("\n", " ") + "\r\n");
            string tag = "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".part", tn = path + tag, tt = txt + tag, sha;
            try
            {
                Npy(d, tn);
                using (var h = SHA256.Create())
                using (var f = File.OpenRead(tn)) sha = string.Concat(h.ComputeHash(f).Select(x => x.ToString("x2")));
                byte[] head = new UTF8Encoding(false).GetBytes(s.ToString());
                using (var f = new FileStream(tt, FileMode.CreateNew)) f.Write(head, 0, head.Length);
                File.Move(tn, path);
                created.Add(path);
                File.Move(tt, txt);
                created.Add(txt);
            }
            finally
            {
                foreach (string t in new[] { tn, tt })
                    try { if (File.Exists(t)) File.Delete(t); }
                    catch (IOException e) { Console.Error.WriteLine("TpacGrab：删临时文件 " + e.Message); }
            }
            Func<double, Dictionary<string, object>> gain = v => new Dictionary<string, object> { { "value_db", v }, { "source", "file_header" } };
            return new Dictionary<string, object>
            {
                { "path", file }, { "sha256", sha }, { "format", "pastudio_npy" }, { "format_version", 1 }, { "frames", new[] { 0, 0 } },
                { "encoding", new Dictionary<string, object> { { "dtype", "int16" }, { "effective_bits", d.EffectiveBits } } },
                { "axis_order", "pastudio" },
                // 一组同时发 / 跳着发 = ctfm_group；每次一个阵元、挨个发 = 原来的 ctfm_single_element（tx_first 默认 0）
                { "tx_rx_map", d.Tx.Count > 1 || d.Tx.Step > 1
                    ? new Dictionary<string, object> { { "kind", "ctfm_group" }, { "tx_first", d.Tx.First }, { "tx_count", d.Tx.Count }, { "step", d.Tx.Step } }
                    : new Dictionary<string, object> { { "kind", "ctfm_single_element" }, { "tx_first", d.Tx.First } } },
                { "fs_hz", fs }, { "t_first_sample_s", d.T0 },
                { "gain_analog_db", gain(d.GainAnalog) }, { "gain_digital_db", gain(d.GainDigital) },
                // 契约要布尔：不知道时（import 的源文件没记）也写 false，config.readback.tcg_on_rf 写明 value = null、source = file_header_missing
                { "filter", d.Filter }, { "tcg_on_rf", tcgOn },
                // 平均 > 1 的数据进不来（真机读回开着平均就拒采，import 文件头记了平均就拒收），这里总是 1；来源在 config.readback.averaging（不知道时同上）
                { "averaging", new Dictionary<string, object> { { "count", 1 }, { "mode", "none" } } },
                { "config", config },
            };
        }

        // 同 PwFile.Npy：NumPy 1.0 头，连同魔数对齐到 64 字节。CreateNew：临时名也不覆盖
        static void Npy(GrabFrame d, string path)
        {
            string dict = "{'descr': '<i2', 'fortran_order': False, 'shape': (" + d.N + ", " + d.Shots + ", " + d.Samples + "), }";
            int len = 10 + dict.Length + 1;
            dict = dict.PadRight(dict.Length + (64 - len % 64) % 64) + "\n";
            using (var f = new FileStream(path, FileMode.CreateNew))
            using (var w = new BinaryWriter(f))
            {
                w.Write((byte)0x93); w.Write(Encoding.ASCII.GetBytes("NUMPY")); w.Write((byte)1); w.Write((byte)0);
                w.Write((ushort)dict.Length);
                w.Write(Encoding.ASCII.GetBytes(dict));
                var buf = new byte[1 << 20];
                for (int i = 0; i < d.Data.Length; )
                {
                    int n = Math.Min(buf.Length / 2, d.Data.Length - i);
                    Buffer.BlockCopy(d.Data, i * 2, buf, 0, n * 2);
                    w.Write(buf, 0, n * 2);
                    i += n;
                }
            }
        }

        /// <summary>
        /// 读 .npy（import 用）：魔数、版本 1 / 2 / 3、头长度、头里的 descr 只认 '&lt;i2'（小端 int16）、fortran_order 要 False、
        /// shape 要正好是 .txt 的 (rx, angles, samples)，文件大小要正好 = 头 + 数据（多一个字节、少一个字节都不收）。
        /// </summary>
        public static short[] ReadNpy(string path, int rx, int angles, int samples)
        {
            string name = Path.GetFileName(path);
            byte[] b = File.ReadAllBytes(path);
            if (b.Length < 10 || b[0] != 0x93 || Encoding.ASCII.GetString(b, 1, 5) != "NUMPY") throw new InvalidDataException(name + "：不是 .npy（魔数不对）");
            int major = b[6];
            if (major < 1 || major > 3) throw new InvalidDataException(name + "：.npy 版本 " + major + "." + b[7] + "，只认 1 / 2 / 3");
            int start = major == 1 ? 10 : 12;
            long hl = major == 1 ? (long)BitConverter.ToUInt16(b, 8) : b.Length >= 12 ? (long)BitConverter.ToUInt32(b, 8) : -1;
            if (hl < 0 || start + hl > b.Length) throw new InvalidDataException(name + "：.npy 头长度不对");
            string h = Encoding.UTF8.GetString(b, start, (int)hl);
            Match descr = Regex.Match(h, @"['""]descr['""]\s*:\s*['""]([^'""]*)['""]"), fo = Regex.Match(h, @"['""]fortran_order['""]\s*:\s*(\w+)"), sh = Regex.Match(h, @"['""]shape['""]\s*:\s*\(([^)]*)\)");
            if (!descr.Success || !fo.Success || !sh.Success) throw new InvalidDataException(name + "：.npy 头里缺 descr / fortran_order / shape");
            if (descr.Groups[1].Value != "<i2") throw new InvalidDataException(name + "：数据类型 '" + descr.Groups[1].Value + "'，只认小端 int16（'<i2'）");
            if (fo.Groups[1].Value != "False") throw new InvalidDataException(name + "：fortran_order = " + fo.Groups[1].Value + "，只认 C 顺序");
            string[] dims = sh.Groups[1].Value.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            long[] shape = dims.Select(x => { long v; return long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out v) ? v : -1; }).ToArray();
            if (shape.Length != 3 || shape[0] != rx || shape[1] != angles || shape[2] != samples)
                throw new InvalidDataException(name + "：.npy 的形状 (" + string.Join(", ", dims) + ")，.txt 头是 (" + rx + ", " + angles + ", " + samples + ")");
            long data = (long)rx * angles * samples * 2;
            if (b.Length != start + hl + data) throw new InvalidDataException(name + "：文件 " + b.Length + " 字节，应为头 " + (start + hl) + " + 数据 " + data + " 字节");
            var r = new short[rx * angles * samples];
            Buffer.BlockCopy(b, (int)(start + hl), r, 0, (int)data);
            return r;
        }
    }
}
