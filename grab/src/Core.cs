// TpacGrab 的公共部分（不碰 SDK）：采集源接口、延迟开窗、门内指标、存盘（.npy + .txt 头，格式同 PaStudio PwFile，python\undt\pastudio.py 直接能读）。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace TpacGrab
{
    /// <summary>configure 锁定的参数：之后只有增益、窗（start / range）、PRF 倍数能变。</summary>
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
        public Dictionary<string, object> Mock;     // {specimen, x_m, y_m, mount}：只有 --mock 看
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
        void Configure(GrabConfig c);
        /// <summary>status 的 checks：每项 {ok, source}，source = readback（设备读回）/ setup_file（由设置文件保证，没有读回接口或读回失败）/ mock。</summary>
        Dictionary<string, object> Checks();
        /// <summary>连采 frames 帧，每帧交给 sink（同一个线程上，按顺序）。</summary>
        void Acquire(GrabShot shot, int frames, Action<GrabFrame> sink);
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

        public static double[] Pair(object d, string k)
        {
            object v = Get(d, k);
            if (v == null) return null;
            object[] a = v as object[] ?? (v as System.Collections.ArrayList)?.ToArray();
            if (a == null || a.Length != 2) throw new ArgumentException(k + " 要是两个数 [起, 止]");
            var r = new[] { Convert.ToDouble(a[0], CultureInfo.InvariantCulture), Convert.ToDouble(a[1], CultureInfo.InvariantCulture) };
            if (!(r[1] > r[0])) throw new ArgumentException(k + "：止要大于起");
            return r;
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

    /// <summary>门内指标（削波只按门内判）：逐帧喂进来，只留门内那一段（64 阵元 × 32 帧整帧留着要 1 GB）。</summary>
    sealed class GateStats
    {
        readonly double[] gate;
        readonly int element;
        readonly List<short[]> segs = new List<short[]>();
        int n, samples, k0, k1;
        double fullScale;
        long clipAny, total;
        double[] self;                       // element 自发自收那一道，逐帧累加（整个窗）
        public GrabFrame First;

        public GateStats(double[] gate, int element) { this.gate = gate; this.element = element; }

        public void Add(GrabFrame f)
        {
            if (First == null)
            {
                First = f;
                n = f.N; samples = f.Samples; fullScale = f.FullScale;
                k0 = 0; k1 = samples;
                if (gate != null)
                {
                    k0 = Math.Max(0, (int)Math.Floor((gate[0] - f.T0) / f.Dt + 1e-9));
                    k1 = Math.Min(samples, (int)Math.Ceiling((gate[1] - f.T0) / f.Dt - 1e-9) + 1);
                    if (k1 <= k0) throw new ArgumentException("时间门 [" + Us(gate[0]) + ", " + Us(gate[1]) + "] µs 不在采集窗 [" + Us(f.T0) + ", " + Us(f.T0 + (samples - 1) * f.Dt) + "] µs 里");
                }
                self = new double[samples];
            }
            else if (f.N != n || f.Samples != samples) throw new InvalidOperationException("帧的形状中途变了");
            int nw = k1 - k0, pairs = n * n;
            var seg = new short[pairs * nw];
            for (int p = 0; p < pairs; p++) Array.Copy(f.Data, p * samples + k0, seg, p * nw, nw);
            segs.Add(seg);
            double lim = 0.98 * fullScale;
            short[] d = f.Data;
            for (int i = 0; i < d.Length; i++) if (Math.Abs((int)d[i]) >= lim) clipAny++;
            total += d.Length;
            int o = f.Index(element, element, 0);
            for (int i = 0; i < samples; i++) self[i] += d[o + i];
        }

        static string Us(double t) { return (t * 1e6).ToString("0.##", CultureInfo.InvariantCulture); }

        public int[] Ascan() { return self.Select(v => (int)Math.Round(v / segs.Count)).ToArray(); }

        /// <summary>clip_gate、clip_any、peak_gate（平均帧门内 |x| 最大）；≥ 2 帧时再加 snr_gate_db、frame_corr_min、jitter_samples、noise_rms（帧间差分估的单帧噪声）。</summary>
        public Dictionary<string, object> Result()
        {
            int M = segs.Count, len = segs[0].Length, nw = k1 - k0;
            double lim = 0.98 * fullScale;
            long clip = 0;
            var mean = new double[len];
            foreach (short[] s in segs)
                for (int i = 0; i < len; i++) { mean[i] += s[i]; if (Math.Abs((int)s[i]) >= lim) clip++; }
            double peak = 0, mm = 0;
            for (int i = 0; i < len; i++) { mean[i] /= M; peak = Math.Max(peak, Math.Abs(mean[i])); mm += mean[i] * mean[i]; }
            var r = new Dictionary<string, object>
            {
                { "clip_gate", clip / ((double)len * M) }, { "clip_any", clipAny / (double)total }, { "peak_gate", peak },
                { "snr_gate_db", null }, { "frame_corr_min", null }, { "jitter_samples", null }, { "noise_rms", null },
            };
            if (M < 2) return r;
            double dd = 0, corr = 1, jit = 0;
            foreach (short[] s in segs)
            {
                double sm = 0, ss = 0;
                for (int i = 0; i < len; i++) { double e = s[i] - mean[i]; dd += e * e; sm += s[i] * mean[i]; ss += (double)s[i] * s[i]; }
                corr = Math.Min(corr, sm / Math.Sqrt(Math.Max(ss * mm, 1e-300)));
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

        /// <summary>存一帧：path（.npy）+ 同名 .txt 头；返回契约 v2 的记录片段（path 相对 dir）。</summary>
        public static Dictionary<string, object> Save(GrabFrame d, string dir, string file, GrabConfig cfg)
        {
            string path = Path.Combine(dir, file);
            Npy(d, path);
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
            File.WriteAllText(Path.ChangeExtension(path, ".txt"), s.ToString(), new UTF8Encoding(false));
            string sha;
            using (var h = SHA256.Create())
            using (var f = File.OpenRead(path)) sha = string.Concat(h.ComputeHash(f).Select(x => x.ToString("x2")));
            Func<double, Dictionary<string, object>> gain = v => new Dictionary<string, object> { { "value_db", v }, { "source", "file_header" } };
            return new Dictionary<string, object>
            {
                { "path", file }, { "sha256", sha }, { "format", "pastudio_npy" }, { "format_version", 1 }, { "frames", new[] { 0, 0 } },
                { "encoding", new Dictionary<string, object> { { "dtype", "int16" }, { "effective_bits", d.EffectiveBits } } },
                { "axis_order", "pastudio" },
                { "tx_rx_map", new Dictionary<string, object> { { "kind", "ctfm_single_element" }, { "tx_first", 0 } } },
                { "fs_hz", fs }, { "t_first_sample_s", d.T0 },
                { "gain_analog_db", gain(d.GainAnalog) }, { "gain_digital_db", gain(d.GainDigital) },
                { "filter", d.Filter }, { "tcg_on_rf", false },
                { "averaging", new Dictionary<string, object> { { "count", 1 }, { "mode", "none" } } },
            };
        }

        // 同 PwFile.Npy：NumPy 1.0 头，连同魔数对齐到 64 字节
        static void Npy(GrabFrame d, string path)
        {
            string dict = "{'descr': '<i2', 'fortran_order': False, 'shape': (" + d.N + ", " + d.N + ", " + d.Samples + "), }";
            int len = 10 + dict.Length + 1;
            dict = dict.PadRight(dict.Length + (64 - len % 64) % 64) + "\n";
            using (var f = File.Create(path))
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
    }
}
