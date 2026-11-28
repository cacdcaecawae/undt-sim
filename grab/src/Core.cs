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
    /// <summary>configure 锁定的参数：之后只有增益、窗（start / range）、PRF 倍数能变（换 point_factor 要再发一次 configure）。</summary>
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
        public Dictionary<string, object> Mock;     // {specimen, x_m, y_m, mount, frame_time_s}：只有 --mock 看
        /// <summary>收到这条请求的时刻（Stopwatch 计数）：在它之前就开始拼的帧是旧帧，不交出去。</summary>
        public long ReceivedTicks;
        /// <summary>这条请求被取消了（cancel、quit、EOF、父进程没了）：源在帧与帧之间、等帧的时候查。</summary>
        public Func<bool> Cancelled;
        public void ThrowIfCancelled() { if (Cancelled != null && Cancelled()) throw new OperationCanceledException("已取消"); }
    }

    /// <summary>一帧 FMC：Data 按 [接收][发射][采样]（C 顺序，PaStudio 的布局）。</summary>
    public sealed class GrabFrame
    {
        public int N, Samples;
        public double T0, Dt, GainAnalog, GainDigital;
        public short[] Data;
        public long Seq;
        public string BitSize = "Bits16", Hardware = "", Serial = "", Filter = "none";
        public bool Simulated, GainReadback;
        public int EffectiveBits = 14;
        /// <summary>采这一帧时那份设置的读回检查（Readback.Item 的表）：有 mismatch 的帧不进统计、不落盘。</summary>
        public Dictionary<string, object> Checks;
        public double FullScale { get { return 1 << (EffectiveBits - 1); } }
        public int Index(int tx, int rx, int i) { return (rx * N + tx) * Samples + i; }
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
        public static readonly string[] Keys = { "tgc_off", "averaging_off", "raw_rf", "ctfm_tx1", "rx_aperture", "window", "high_voltage_v" };
        public static readonly string[] States = { "confirmed", "mismatch", "unsupported" };

        public static Dictionary<string, object> Item(string state, object value, object expected, string source, string note)
        {
            return new Dictionary<string, object> { { "state", state }, { "value", value }, { "expected", expected }, { "source", source }, { "note", note } };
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
    /// 门内指标（削波只按门内判）：逐帧喂进来，每个门只留门内那一段（64 阵元 × 32 帧整帧留着要 1 GB）。
    /// 门是闭区间：第 k 个采样在门里当且仅当 起 ≤ t0 + k·dt ≤ 止（只留 1e-6 个采样的浮点余量）；超出采集窗的部分截掉。
    /// 原来按 floor / ceil 取，门边不在采样格上时两头各多算一个门外采样，门外紧挨着的削波会被算成门内。
    /// </summary>
    sealed class GateStats
    {
        const double Eps = 1e-6;
        readonly double[][] gates;           // null：整个窗当一个门
        readonly int element;
        int[] k0, k1;                        // 每个门的采样范围，闭区间 [k0, k1]
        List<short[]>[] segs;
        int n, samples;
        double fullScale;
        long clipAny, total;
        double[] self;                       // element 自发自收那一道，逐帧累加（整个窗）
        public GrabFrame First;

        public GateStats(double[][] gates, int element) { this.gates = gates; this.element = element; }

        public void Add(GrabFrame f)
        {
            if (First == null)
            {
                First = f;
                n = f.N; samples = f.Samples; fullScale = f.FullScale;
                int g = gates == null ? 1 : gates.Length;
                k0 = new int[g]; k1 = new int[g]; segs = new List<short[]>[g];
                for (int i = 0; i < g; i++)
                {
                    segs[i] = new List<short[]>();
                    k0[i] = 0; k1[i] = samples - 1;
                    if (gates == null) continue;
                    // 先在 double 里夹到窗内再转 int（门离窗很远时不溢出）
                    k0[i] = (int)Math.Min(samples, Math.Max(0, Math.Ceiling((gates[i][0] - f.T0) / f.Dt - Eps)));
                    k1[i] = (int)Math.Max(-1, Math.Min(samples - 1, Math.Floor((gates[i][1] - f.T0) / f.Dt + Eps)));
                    if (k1[i] < k0[i]) throw new ArgumentException("时间门" + (g > 1 ? " " + i : "") + " [" + Us(gates[i][0]) + ", " + Us(gates[i][1]) + "] µs 不在采集窗 [" + Us(f.T0) + ", " + Us(f.T0 + (samples - 1) * f.Dt) + "] µs 里");
                }
                self = new double[samples];
            }
            else if (f.N != n || f.Samples != samples || f.T0 != First.T0 || f.Dt != First.Dt || f.GainAnalog != First.GainAnalog || f.GainDigital != First.GainDigital)
                throw new InvalidOperationException("帧的形状、采集窗或增益中途变了（一次 grab / import 的帧要同一组设置）");
            int pairs = n * n;
            for (int g = 0; g < k0.Length; g++)
            {
                int nw = k1[g] - k0[g] + 1;
                var seg = new short[pairs * nw];
                for (int p = 0; p < pairs; p++) Array.Copy(f.Data, p * samples + k0[g], seg, p * nw, nw);
                segs[g].Add(seg);
            }
            double lim = 0.98 * fullScale;
            short[] d = f.Data;
            for (int i = 0; i < d.Length; i++) if (Math.Abs((int)d[i]) >= lim) clipAny++;
            total += d.Length;
            int o = f.Index(element, element, 0);
            for (int i = 0; i < samples; i++) self[i] += d[o + i];
        }

        static string Us(double t) { return (t * 1e6).ToString("0.##", CultureInfo.InvariantCulture); }

        public int[] Ascan() { return self.Select(v => (int)Math.Round(v / segs[0].Count)).ToArray(); }

        /// <summary>grab / import 的 metrics：第一个门（没给门时整个窗）的指标 + clip_any（整帧）。</summary>
        public Dictionary<string, object> Metrics()
        {
            Dictionary<string, object> r = Result(0);
            r["clip_any"] = clipAny / (double)total;
            return r;
        }

        /// <summary>metrics_by_gate：给了的每个门一份，顺序同 gate_s、gates_s；没给门时空。</summary>
        public object[] ByGate() { return Enumerable.Range(0, gates == null ? 0 : gates.Length).Select(g => (object)Result(g)).ToArray(); }

        /// <summary>第 g 个门：clip_gate、peak_gate（平均帧门内 |x| 最大）、rms_gate（平均帧门内全部发收对的 RMS，散斑 RMS 读它）；
        /// ≥ 2 帧时再加 snr_gate_db、frame_corr_min、jitter_samples、noise_rms（帧间差分估的单帧噪声）。</summary>
        Dictionary<string, object> Result(int g)
        {
            List<short[]> ss = segs[g];
            int M = ss.Count, len = ss[0].Length, nw = k1[g] - k0[g] + 1;
            double lim = 0.98 * fullScale;
            long clip = 0;
            var mean = new double[len];
            foreach (short[] s in ss)
                for (int i = 0; i < len; i++) { mean[i] += s[i]; if (Math.Abs((int)s[i]) >= lim) clip++; }
            double peak = 0, mm = 0;
            for (int i = 0; i < len; i++) { mean[i] /= M; peak = Math.Max(peak, Math.Abs(mean[i])); mm += mean[i] * mean[i]; }
            var r = new Dictionary<string, object>
            {
                { "clip_gate", clip / ((double)len * M) }, { "peak_gate", peak }, { "rms_gate", Math.Sqrt(mm / len) },
                { "snr_gate_db", null }, { "frame_corr_min", null }, { "jitter_samples", null }, { "noise_rms", null },
            };
            if (M < 2) return r;
            double dd = 0, corr = 1, jit = 0;
            foreach (short[] s in ss)
            {
                double sm = 0, sq = 0;
                for (int i = 0; i < len; i++) { double e = s[i] - mean[i]; dd += e * e; sm += s[i] * mean[i]; sq += (double)s[i] * s[i]; }
                corr = Math.Min(corr, sm / Math.Sqrt(Math.Max(sq * mm, 1e-300)));
                // 抖动：自发自收各道与平均帧的互相关，滞后 −3 … 3 采样里的峰，抛物线细化
                var c = new double[7];
                for (int L = -3; L <= 3; L++)
                    for (int e = 0; e < n; e++)
                    {
                        int o = (e * n + e) * nw;
                        for (int i = Math.Max(0, -L); i < Math.Min(nw, nw - L); i++) c[L + 3] += s[o + i + L] * mean[o + i];
                    }
                int b = Array.IndexOf(c, c.Max());
                double den = b > 0 && b < 6 ? c[b - 1] - 2 * c[b] + c[b + 1] : 0;
                jit = Math.Max(jit, Math.Abs(b - 3 + (den < 0 ? 0.5 * (c[b - 1] - c[b + 1]) / den : 0)));
            }
            double noise = Math.Sqrt(dd / ((double)len * (M - 1)));
            r["noise_rms"] = noise;
            r["snr_gate_db"] = noise > 0 ? (object)(20 * Math.Log10(Math.Max(peak, 1e-300) / noise)) : null;
            r["frame_corr_min"] = corr;
            r["jitter_samples"] = jit;
            return r;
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
            s.Append("rx=" + d.N + "\r\nangles=" + d.N + "\r\nsamples=" + d.Samples + "\r\n");
            s.Append("fs_hz=" + Inv(fs) + "\r\nt0_s=" + Inv(d.T0) + "\r\ndt_s=" + Inv(d.Dt) + "\r\n");
            s.Append("bit_size=" + d.BitSize + "\r\nfmc=1\r\nseq=" + d.Seq + "\r\n");
            s.Append("time=" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + "\r\n");
            s.Append("hardware=" + d.Hardware + "\r\nserial=" + d.Serial + "\r\nsimulated=" + (d.Simulated ? 1 : 0) + "\r\n");
            // 子孔径：文件里只有这 n × n，阵元从 0 编号（tx_first=0，pastudio.py 现有读法直接能读）；探头上的起始阵元另记在 element_offset
            s.Append("pitch_m=" + Inv(cfg.Pitch) + "\r\ntx_first=0\r\ntx_count=1\r\ntime_zero_s=0\r\nmode=ctfm\r\ntfm_step=1\r\n");
            s.Append("gain_analog_db=" + Inv(d.GainAnalog) + "\r\ngain_digital_db=" + Inv(d.GainDigital) + "\r\nelement_offset=" + cfg.FirstElement + "\r\n");
            // 以下是后加的键（pastudio.py 不用、不冲突）：有效位数、批次、读回来源——再 import 时原样带回记录
            s.Append("effective_bits=" + d.EffectiveBits + "\r\nbatch=" + Json.Str(config, "batch") + "\r\ntcg_on_rf=" + (tcgOn ? 1 : 0) + "\r\naveraging_count=1\r\n");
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
                { "tx_rx_map", new Dictionary<string, object> { { "kind", "ctfm_single_element" }, { "tx_first", 0 } } },
                { "fs_hz", fs }, { "t_first_sample_s", d.T0 },
                { "gain_analog_db", gain(d.GainAnalog) }, { "gain_digital_db", gain(d.GainDigital) },
                { "filter", d.Filter }, { "tcg_on_rf", tcgOn },
                // 平均 > 1 的数据进不来（真机读回开着平均就拒采，import 文件头记了平均就拒收），这里总是 1；来源在 config.readback.averaging
                { "averaging", new Dictionary<string, object> { { "count", 1 }, { "mode", "none" } } },
                { "config", config },
            };
        }

        // 同 PwFile.Npy：NumPy 1.0 头，连同魔数对齐到 64 字节。CreateNew：临时名也不覆盖
        static void Npy(GrabFrame d, string path)
        {
            string dict = "{'descr': '<i2', 'fortran_order': False, 'shape': (" + d.N + ", " + d.N + ", " + d.Samples + "), }";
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
