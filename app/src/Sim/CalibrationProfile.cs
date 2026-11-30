// 真机标定（docs\实验标定驱动的高保真超声相控阵仿真方法.md 第 10–12 节）：
//   CalibrationProfile    读自包含标定档案 .undtcal.json（契约 v2：contracts\calibration\undtcal.schema.json 的 identity / system / material / scope_evidence
//                         四节 + undt.undtcal.check_undtcal 的语义校验），不可变；
//   CalibrationResolver   单点裁决：工程（WeldSetup）+ 档案 + 成像模式 → 发给 undt.dll v4 的有效参数和各项可信状态（已验证 / 研究用 / 外推 / 未验证 / 不可用）。
// 界面各处（顶栏胶囊、模型树、属性页、消息、读数）只读 CalibrationState，不各自判断。
// 幅值铁律：标定模式下整链响应 S_cal 在内核里只乘一次、电子噪声只注入一次（档案的 noise_rms_rf_equiv，不按参考孔缩放），
// 不算虚拟 Φ2 参考孔；固定增益的 0 dB 是档案里冻结的实测参考幅值 system.amplitude_reference.amplitude。
// system 与 material 解耦：聚焦法则、扇扫 / 成像范围、探头位置随便改；换探头、阵元尺寸、名义激励、楔块 = 换 system（拦计算，要重标）；
// 工件声速、密度、衰减、η_eff 取 material 节的（WeldSetup.CL / CT 也读它：声程、折射角、聚焦法则和内核同一套声速）。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace UndtSim
{
    /// <summary>一份 .undtcal.json（契约 v2）：原始 UTF-8 字节（工程里内嵌的就是它）、SHA-256，和桌面端要用的字段（SI 单位，同档案）。
    /// system 节随探头和仪器走（采集、整链复谱、系统零点、噪底、参考幅值、体检），material 节随工件走（声速、衰减、η_eff），各带编号和节 SHA-256。
    /// 节 SHA-256 导入时按契约重算比对（Canonical：同 Python undtcal._canonical——键按码点排序、紧凑分隔、ensure_ascii=False、浮点按 repr），
    /// 改了节内任何一个值却留着旧哈希的档案拒收；工程里另记整份原始字节的 SHA-256（WeldSetup.Resolve）。</summary>
    sealed class CalibrationProfile
    {
        public const int Abi = 4;                                   // 本程序能跑的标定 ABI（undt.dll v4 入口）
        public const string File = "undtcal/2", Physics = "undt-tg-auld-2d/3";   // 认的档案格式、物理契约（同 Python undt.undtcal.FILE / MODEL_CONTRACT）
        internal static readonly string[] Groups = { "identity", "system", "material", "scope_evidence" };
        // 各节的必填字段（嵌套的节写成「system.acquisition」）：和 Schema 的 required 逐项相同（UndtTests 读 Schema 核对，改一边另一边测试就红）
        internal static readonly Dictionary<string, string[]> Required = new Dictionary<string, string[]>
        {
            { "identity", new[] { "schema_version", "profile_id", "tool_version", "model_contract_id", "required_features", "status" } },
            { "system", new[] { "system_id", "sha256", "acquisition", "chain_response", "noise", "amplitude_reference", "checks", "status" } },
            { "system.acquisition", new[] { "instrument", "probe_id", "probe", "wedge", "excitation", "filter", "fs_hz", "time_zero", "t_zero_s", "gain_analog_db", "gain_digital_db", "ref_gain_db", "tcg_on_rf", "averaging", "channel_mask", "status" } },
            { "system.chain_response", new[] { "kind", "f_hz", "re", "im", "phasor_convention", "reference_time_s", "fft_normalization", "fs_hz", "n_t", "band_hz", "interpolation", "interp_delay_s", "status" } },
            { "system.noise", new[] { "by_gain", "noise_rms_rf_equiv", "p_rand_img_single" } },
            { "system.amplitude_reference", new[] { "unit", "reference_id", "amplitude", "reading", "normalization", "fsh_mapping", "status" } },
            { "system.checks", new[] { "gain_linearity", "window_timing" } },
            { "material", new[] { "material_id", "sha256", "name", "material_batch", "rho", "velocity", "modes", "dispersion", "eta_eff_per_m", "batch_comparison", "status" } },
            { "scope_evidence", new[] { "probe_id", "mode", "band_hz", "path_m", "angles_deg", "flaw_types", "flaw_size_m", "imaging", "fit_ids", "holdout_ids", "results", "fit_results", "baseline", "acceptance", "n_samples", "interval_type", "manifest_sha256", "snapshot_sha256", "status" } },
        };
        internal static readonly string[] Statuses = { "identified", "fixed_prior", "below_detection", "clutter_contaminated", "not_identified", "apparent_only" };

        public byte[] Bytes;
        public string Sha256;
        // identity
        public string Id, Tool, Contract, Release, Created;          // Release：validated（盲测全部通过、体检没有不合格项）/ research_only
        public int AbiNeeded;
        // system
        public string SystemId, SystemSha, SysStatus;
        // system.acquisition
        public string Instrument, ProbeId, Excitation;
        public int Elements, NSeg = 1;
        public bool MillerPursey = true;
        public double Pitch, Width, F0, Bw, WedgeDeg, Height, Elevation, Fs, GainAnalog, GainDigital, RefGainDb;
        public bool HasWedge;
        public string WedgeName = "";
        public double WedgeCl;
        public int Averaging, BadChannels;
        public double? TZero, TZeroSigma;                            // 系统零点（s）：已在 S_cal 的线性相位里，只显示、不进内核
        public string TZeroStatus;
        // system.chain_response：直接替换名义谱的最终双程整链相量 S_cal（e^{-iωt}）
        public double[] F, Re, Im, Band;
        public double Delay, ChainFs;
        public int ChainNt;
        public string ChainStatus;
        // system.noise
        public double? NoiseRms, EquivGainDb;                        // noise_rms_rf_equiv：参考增益下的等效白噪声 RF rms（计数）；EquivGainDb：估它的那组数据的采集增益
        public string NoiseStatus, NoiseUnit;
        public double[] NoiseGains = new double[0], NoiseByGain = new double[0];   // 各增益档原地重复帧的单帧 RF rms（那一档增益下的计数）
        // system.amplitude_reference
        public string RefId, ReadingOperator, ReadingView, RefStatus, RefMaterialId = "", RefKind;   // RefKind：参考反射体类型（sdh / fbh），档案没带特征为 null
        public double Amplitude;                                     // 冻结的实测参考幅值：实测参考 dB = 20 lg(A / Amplitude)
        public double[] RefCenter;                                   // 参考反射体中心 (x, z)，m
        public double RefSize;                                       // 直径，m
        public bool HasFsh;
        // system.checks：没做的项为 null
        public CheckItem Linearity, Timing;
        // material
        public string MaterialId, MaterialSha, MaterialName = "", Batch, MbStatus;
        public double Rho;
        public readonly Dictionary<string, Velocity> Velocities = new Dictionary<string, Velocity>();
        public readonly Dictionary<string, ModeAtt> Modes = new Dictionary<string, ModeAtt>();
        public double? EtaUsed, EtaUpper;
        public double[] EtaCi;
        public string EtaStatus, EtaMode, EtaView;
        public string BatchVerdict, BatchRef;                        // 目标材料对参考试块材料：consistent / different / undetermined；同批（一步标定）为 null
        public double? BatchDc, BatchDa;                             // 声速、衰减的相对差
        // scope_evidence
        public string ScopeMode, ImagingKind, ImagingView, Interval;
        public double[] PathM, AnglesDeg, ScopeBand, FlawSize;       // path_m：工件内往返声程（Python undtcal._paths）；FlawSize：实测过的孔径范围 [最小, 最大]（m），没有为 null
        public string[] FlawTypes;
        public int[][] TxPlans = { new[] { 1, 1 } };   // 通过了留出盲测的 TFM 发法 (count, step)；单阵元全矩阵 = (1, 1)
        public readonly List<Result> Results = new List<Result>(), FitResults = new List<Result>();
        public double FitTol, HoleTol, BgTol;                        // 解盲前定下的门限（dB）
        public double? RemountSd;                                    // 拟合集重耦合散差（dB）；没有重耦合观测为 null（门限落在下限上）

        public sealed class ModeAtt { public double AlphaNp, FRef, N; public string AlphaStatus, AlphaSource, NStatus, Method; public bool Reusable; }
        public sealed class Velocity { public double Value; public double? Sigma; public string Source, Status; }
        public sealed class CheckItem { public bool Passed; public string Text; }
        public sealed class Result { public string Id, Quantity; public double? Measured, Predicted, Tolerance; public double Error, BaselineError; public bool? Passed; }

        public string AcqStatus;                                     // system.acquisition.status（详情里的状态灯）

        /// <summary>工件声速（m/s）：档案 material 节的 value_used；档案没有这个波型给 0（调用方留材料预设）。</summary>
        public double Cl { get { Velocity v; return Velocities.TryGetValue("L", out v) ? v.Value : 0; } }
        public double Ct { get { Velocity v; return Velocities.TryGetValue("T", out v) ? v.Value : 0; } }

        /// <summary>盲测通过（validated）还是研究用。</summary>
        public string ReleaseName { get { return Release == "validated" ? "已验证" : "研究用"; } }

        /// <summary>参数辨识状态的中文名。</summary>
        public static string StatusName(string s)
        {
            switch (s)
            {
                case "identified": return "已辨识";
                case "fixed_prior": return "先验";
                case "below_detection": return "低于检出";
                case "clutter_contaminated": return "杂波污染";
                case "not_identified": return "未辨识";
                case "apparent_only": return "表观值";
                case "validated": return "已验证";
                case "research_only": return "研究用";
                default: return s ?? "";
            }
        }

        /// <summary>衰减辨识方法的中文名（docs 第 5 节、10.3）。</summary>
        public static string MethodName(string m)
        {
            switch (m)
            {
                case "handbook": return "手册";
                case "stepped_first_echo": return "阶梯首次底波";
                case "known_interface": return "已知界面双底波";
                case "single_plate_multi_echo": return "单板多次回波";
                case "spectral_ratio": return "谱比";
                case "amplitude_approx": return "幅值近似";
                case "joint": return "低维联合反演";
                case "calibrated_single_echo": return "单次底波绝对法";
                default: return m ?? "";
            }
        }

        /// <summary>原始字节的 SHA-256（64 位小写十六进制）：工程里记的、档案自己的，都按原始字节算（不受 JSON 重排影响）。</summary>
        internal static string Hash(byte[] b) { using (var h = SHA256.Create()) return string.Concat(h.ComputeHash(b).Select(x => x.ToString("x2"))); }

        /// <summary>原始字节 → 档案；不合格返回 null，error 写第一处原因（指出分组和字段）。</summary>
        public static CalibrationProfile Parse(byte[] utf8, out string error)
        {
            var p = new CalibrationProfile { Bytes = utf8, Sha256 = Hash(utf8) };
            var errs = new List<string>();
            object root;
            try { root = UndtJson.Read(Encoding.UTF8.GetString(utf8).TrimStart('\uFEFF')); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            { error = "不是 JSON：" + ex.Message; return null; }
            try { p.Read(root as Dictionary<string, object>, errs); }
            catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException || ex is KeyNotFoundException || ex is NullReferenceException)
            { errs.Add("字段类型不对：" + ex.Message); }
            if (errs.Count == 0)
                foreach (var kv in new[] { new[] { "system", p.SystemSha }, new[] { "material", p.MaterialSha } })
                {
                    string got = SectionHash(utf8, kv[0]);
                    if (got != kv[1]) errs.Add(kv[0] + " 节的 SHA-256 和内容对不上（" + (got == null ? "算不出" : "按内容算是 " + got.Substring(0, 12) + "…") + "，档案记的是 " + kv[1].Substring(0, Math.Min(12, kv[1].Length)) + "…）：节里的值被改过，拒收");
                }
            error = errs.Count == 0 ? null : string.Join("；", errs.Take(3)) + (errs.Count > 3 ? "（另有 " + (errs.Count - 3) + " 处）" : "");
            return error == null ? p : null;
        }

        // ---------------- 节 SHA-256：按 Python json.dumps(sort_keys=True, ensure_ascii=False, separators=(",", ":")) 重写一遍再哈希 ----------------
        // 直接扫原文（不走 JavaScriptSerializer：它把 7850.0 读成 decimal、整数和浮点分不清）。浮点按 Python repr：最短往返位数，
        // 十进制指数 decpt ≤ −4 或 > 16 用科学计数（1e-05、1.5e+16），否则定点且至少一位小数（7850.0）；整数原样（-0 → 0）。

        /// <summary>顶层某一节（去掉它自己的 sha256 键）的规范化 JSON 的 SHA-256；原文不是合法 JSON 或没有这一节返回 null。</summary>
        internal static string SectionHash(byte[] utf8, string section)
        {
            try
            {
                string s = Encoding.UTF8.GetString(utf8).TrimStart('﻿');
                int i = 0;
                var root = (SortedDictionary<string, string>)CanonValue(s, ref i, 0);
                string body;
                if (root == null || !root.TryGetValue(section, out body) || !body.StartsWith("{")) return null;
                // 节已经规范化过：去掉它的 sha256 键再拼一次（重新扫这一段，键序不变）
                int j = 0;
                var sec = (SortedDictionary<string, string>)CanonValue(body, ref j, 0);
                sec.Remove("sha256");
                return Hash(Encoding.UTF8.GetBytes(Join(sec)));
            }
            catch (FormatException) { return null; }
            catch (InvalidCastException) { return null; }
        }

        internal static string Canonical(string json) { int i = 0; object v = CanonValue(json, ref i, 0); Ws(json, ref i); if (i != json.Length) throw new FormatException("多余字符"); return v as string ?? Join((SortedDictionary<string, string>)v); }

        sealed class CodePoint : IComparer<string>
        {
            public static readonly CodePoint Order = new CodePoint();
            public int Compare(string a, string b)   // Python 按码点比；UTF-16 序数比在 U+E000 以上和代理对之间会不同
            {
                for (int i = 0, j = 0; i < a.Length && j < b.Length; )
                {
                    int x = char.ConvertToUtf32(a, i), y = char.ConvertToUtf32(b, j);
                    if (x != y) return x.CompareTo(y);
                    i += char.IsSurrogatePair(a, i) ? 2 : 1; j += char.IsSurrogatePair(b, j) ? 2 : 1;
                }
                return a.Length.CompareTo(b.Length);
            }
        }

        static string Join(SortedDictionary<string, string> o) { return "{" + string.Join(",", o.Select(kv => PyStr(kv.Key) + ":" + kv.Value)) + "}"; }

        static void Ws(string s, ref int i) { while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++; }

        /// <summary>对象返回 SortedDictionary（键 → 规范化后的值文本），别的返回规范化文本。</summary>
        static object CanonValue(string s, ref int i, int depth)
        {
            if (depth > 64) throw new FormatException("嵌套太深");
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("意外结束");
            char c = s[i];
            if (c == '{')
            {
                var o = new SortedDictionary<string, string>(CodePoint.Order);
                i++; Ws(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = ReadStr(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length || s[i++] != ':') throw new FormatException("缺冒号");
                    object v = CanonValue(s, ref i, depth + 1);
                    o[k] = v as string ?? Join((SortedDictionary<string, string>)v);   // 重复键：后一个算（同 Python）
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return o; }
                    throw new FormatException("对象没闭合");
                }
            }
            if (c == '[')
            {
                var a = new List<string>();
                i++; Ws(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return "[]"; }
                while (true)
                {
                    object v = CanonValue(s, ref i, depth + 1);
                    a.Add(v as string ?? Join((SortedDictionary<string, string>)v));
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return "[" + string.Join(",", a) + "]"; }
                    throw new FormatException("数组没闭合");
                }
            }
            if (c == '"') return PyStr(ReadStr(s, ref i));
            foreach (string w in new[] { "true", "false", "null" })
                if (string.CompareOrdinal(s, i, w, 0, w.Length) == 0) { i += w.Length; return w; }
            int st = i;
            if (s[i] == '-') i++;
            while (i < s.Length && "0123456789+-.eE".IndexOf(s[i]) >= 0) i++;
            string tok = s.Substring(st, i - st);
            if (tok.Length == 0 || tok == "-") throw new FormatException("不认识的值");
            if (tok.IndexOfAny(new[] { '.', 'e', 'E' }) < 0)
            {
                // Python 的 int 不限位数、原样写回；JSON 整数没有前导零和 +，只有 -0 会变成 0
                string mag = tok.TrimStart('-');
                if (mag.Length == 0 || mag.Any(ch => ch < '0' || ch > '9') || tok.LastIndexOf('-') > 0) throw new FormatException("整数 " + tok);
                return mag.All(ch => ch == '0') ? "0" : tok;
            }
            double d = ParseExact(tok);
            if (d == 0 && tok[0] == '-') return "-0.0";   // .NET Framework 把 "-0.0" 读成 +0
            return PyRepr(d);
        }

        static string ReadStr(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') throw new FormatException("要字符串");
            var b = new StringBuilder();
            for (i++; ; i++)
            {
                if (i >= s.Length) throw new FormatException("字符串没闭合");
                char c = s[i];
                if (c == '"') { i++; return b.ToString(); }
                if (c != '\\') { b.Append(c); continue; }
                char e = s[++i];
                switch (e)
                {
                    case '"': case '\\': case '/': b.Append(e); break;
                    case 'b': b.Append('\b'); break;
                    case 'f': b.Append('\f'); break;
                    case 'n': b.Append('\n'); break;
                    case 'r': b.Append('\r'); break;
                    case 't': b.Append('\t'); break;
                    case 'u': b.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; break;
                    default: throw new FormatException("转义 \\" + e);
                }
            }
        }

        /// <summary>Python json.dumps(ensure_ascii=False) 的字符串：只转 " \ 和控制字符（\b \f \n \r \t 用短写，其余 \u00xx 小写）。</summary>
        static string PyStr(string v)
        {
            var b = new StringBuilder(v.Length + 2).Append('"');
            foreach (char c in v)
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\b': b.Append("\\b"); break;
                    case '\f': b.Append("\\f"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    default: if (c < 0x20) b.Append("\\u").Append(((int)c).ToString("x4")); else b.Append(c); break;
                }
            }
            return b.Append('"').ToString();
        }

        /// <summary>Python repr(float)：读回来还是这个数的最短十进制，同样位数里取离真值近的。
        /// 不能用 .NET Framework 的 ToString("E15") 试位数：它的 16 位是从自己的 17 位再四舍五入（第 17 位是 5 就可能进错），
        /// 次正规数更乱——4 万个随机数里 3686 个和 Python 不同（771802.6561826325 写成 …26），向导求出的档案节哈希对不上被拒收。
        /// 这里把 double 精确展开成十进制（尾数 × 2^e 是有限小数），读回判定也按精确的舍入区间算，不靠 double.Parse。</summary>
        internal static string PyRepr(double d)
        {
            if (d == 0) return 1 / d < 0 ? "-0.0" : "0.0";
            bool neg = d < 0;
            Tuple<string, int> x;
            Func<Tuple<string, int>, bool> inside = RoundTrip(BitConverter.DoubleToInt64Bits(d) & long.MaxValue, out x);
            Tuple<string, int> best = x;
            for (int k = 1; k < x.Item1.Length; k++)
            {
                // 截到 k 位的两个候选（往下截、往上进一位）；都在区间里取四舍六入五成双的那个（离真值近），只有一个就取它
                var down = Tuple.Create(x.Item1.Substring(0, k).TrimEnd('0'), x.Item2);
                var up = Inc(x.Item1.Substring(0, k), x.Item2);
                char next = x.Item1[k];
                bool roundUp = next > '5' || next == '5' && (x.Item1.Length > k + 1 || (x.Item1[k - 1] - '0') % 2 == 1);
                bool di = down.Item1.Length > 0 && inside(down), ui = inside(up);
                if (di && ui) { best = roundUp ? up : down; break; }
                if (di || ui) { best = di ? down : up; break; }
            }
            string digits = best.Item1;
            int decpt = best.Item2;   // 值 = 0.d1d2… × 10^decpt
            string r;
            if (decpt <= -4 || decpt > 16)
            {
                int p10 = decpt - 1;
                r = digits.Substring(0, 1) + (digits.Length > 1 ? "." + digits.Substring(1) : "") + "e" + (p10 < 0 ? "-" : "+") + Math.Abs(p10).ToString("00", CultureInfo.InvariantCulture);
            }
            else if (decpt <= 0) r = "0." + new string('0', -decpt) + digits;
            else if (decpt < digits.Length) r = digits.Substring(0, decpt) + "." + digits.Substring(decpt);
            else r = digits + new string('0', decpt - digits.Length) + ".0";
            return neg ? "-" + r : r;
        }

        /// <summary>正的有限 double（按位给）的精确十进制 x，和「这个十进制读回来是不是它」的判定：舍入区间上下各半个间距，
        /// 2 的整次幂下面的间距只有一半，正好落在端点时尾数是偶数才读回成它（就近取偶）。</summary>
        static Func<Tuple<string, int>, bool> RoundTrip(long bits, out Tuple<string, int> x)
        {
            int be = (int)(bits >> 52);
            ulong m = (ulong)(bits & ((1L << 52) - 1));
            int e2 = be == 0 ? -1074 : be - 1075;
            if (be != 0) m |= 1UL << 52;
            x = Exact(m, e2);
            var hi = Exact(2 * m + 1, e2 - 1);
            var lo = m == 1UL << 52 && be > 1 ? Exact(4 * m - 1, e2 - 2) : Exact(2 * m - 1, e2 - 1);
            bool even = (m & 1) == 0;
            return c => { int a = Cmp(c, lo), b = Cmp(c, hi); return (a > 0 || a == 0 && even) && (b < 0 || b == 0 && even); };
        }

        /// <summary>JSON 浮点 → double，同 Python float()（就近取偶）。.NET Framework 的 double.Parse 读次正规数会差一个 ulp
        /// （3.4e-310 读偏，再写回成 3.39999999999997e-310）：先用它粗读，再在前后 8 个 ulp 里找舍入区间包住这个十进制的那个。</summary>
        internal static double ParseExact(string tok)
        {
            double d0;
            if (!double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out d0) || double.IsInfinity(d0)) throw new FormatException("浮点 " + tok);
            if (d0 == 0) return d0;   // shortcut: 小于最小次正规数一半的才读成 0；正好在 2.5e-324 附近的读法没核对（档案里不会有）
            string t = tok.TrimStart('-', '+');
            int ei = t.IndexOfAny(new[] { 'e', 'E' });
            string mant = ei < 0 ? t : t.Substring(0, ei);
            int dot = mant.IndexOf('.');
            string ip = dot < 0 ? mant : mant.Substring(0, dot), all = ip + (dot < 0 ? "" : mant.Substring(dot + 1));
            int decpt = ip.Length + (ei < 0 ? 0 : int.Parse(t.Substring(ei + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture));
            int lead = 0;
            while (lead < all.Length - 1 && all[lead] == '0') lead++;
            var x = Tuple.Create(all.Substring(lead).TrimEnd('0'), decpt - lead);
            long b0 = BitConverter.DoubleToInt64Bits(d0) & long.MaxValue;
            for (int k = 0; k <= 8; k++)
                foreach (long b in k == 0 ? new[] { b0 } : new[] { b0 - k, b0 + k })
                {
                    Tuple<string, int> unused;
                    if (b >= 1 && b < 0x7FF0000000000000L && RoundTrip(b, out unused)(x)) return (d0 < 0 ? -1 : 1) * BitConverter.Int64BitsToDouble(b);
                }
            return d0;
        }

        /// <summary>m × 2^e2 的精确十进制：(数字串，去掉末尾的 0；decpt)，值 = 0.数字串 × 10^decpt。大整数按 10^9 一节存（最多约 85 节）。</summary>
        static Tuple<string, int> Exact(ulong m, int e2)
        {
            const uint B = 1000000000;
            var a = new List<uint> { (uint)(m % B), (uint)(m / B % B), (uint)(m / B / B) };
            Action<uint> mul = f =>
            {
                ulong carry = 0;
                for (int i = 0; i < a.Count; i++) { ulong p = (ulong)a[i] * f + carry; a[i] = (uint)(p % B); carry = p / B; }
                for (; carry > 0; carry /= B) a.Add((uint)(carry % B));
            };
            for (int k = e2; k > 0; k -= 30) mul(1u << Math.Min(30, k));
            for (int k = -e2; k > 0; k -= 13) mul((uint)Math.Pow(5, Math.Min(13, k)));   // m / 2^n = m × 5^n / 10^n；5^13 < 2^32
            int top = a.Count - 1;
            while (top > 0 && a[top] == 0) top--;
            var sb = new StringBuilder(a[top].ToString(CultureInfo.InvariantCulture));
            for (int i = top - 1; i >= 0; i--) sb.Append(a[i].ToString("D9", CultureInfo.InvariantCulture));
            string s = sb.ToString();
            return Tuple.Create(s.TrimEnd('0'), s.Length + Math.Min(0, e2));
        }

        /// <summary>两个正的 0.数字串 × 10^decpt 比大小。</summary>
        static int Cmp(Tuple<string, int> a, Tuple<string, int> b)
        {
            if (a.Item2 != b.Item2) return a.Item2.CompareTo(b.Item2);
            for (int i = 0; i < Math.Max(a.Item1.Length, b.Item1.Length); i++)
            {
                char x = i < a.Item1.Length ? a.Item1[i] : '0', y = i < b.Item1.Length ? b.Item1[i] : '0';
                if (x != y) return x.CompareTo(y);
            }
            return 0;
        }

        /// <summary>数字串末位加 1（99 → 100 时 decpt 进一位），去掉末尾的 0。</summary>
        static Tuple<string, int> Inc(string s, int decpt)
        {
            char[] c = s.ToCharArray();
            int i = c.Length - 1;
            for (; i >= 0 && c[i] == '9'; i--) c[i] = '0';
            if (i >= 0) { c[i]++; return Tuple.Create(new string(c).TrimEnd('0'), decpt); }
            return Tuple.Create("1", decpt + 1);
        }

        // ---------------- 读 + 结构校验（Schema 用到的关键字：required、additionalProperties、const、enum、类型、下限）+ 语义校验 ----------------

        static Dictionary<string, object> O(object o) { return o as Dictionary<string, object>; }
        static bool IsNum(object o) { return o is int || o is long || o is decimal || o is double || o is float; }
        static double D(object o) { return Convert.ToDouble(o, CultureInfo.InvariantCulture); }
        static double? DN(object o) { return o == null ? (double?)null : D(o); }
        static object[] A(object o) { return o as object[] ?? (o as System.Collections.ArrayList)?.ToArray(); }

        // 分组：必填、不许多余字段（allow：Schema 里可选的字段）；where：报错时的全名（嵌套的节），默认就是 key
        static Dictionary<string, object> Group(Dictionary<string, object> d, string key, string[] req, List<string> errs, string[] allow = null, bool closed = true, string where = null)
        {
            where = where ?? key;
            var g = O(d == null ? null : UndtJson.Get(d, key));
            if (g == null) { errs.Add(where + "：缺这个分组或不是对象"); return null; }
            foreach (string k in req) if (!g.ContainsKey(k)) errs.Add(where + "." + k + "：缺字段");
            if (closed) foreach (string k in g.Keys) if (!req.Contains(k) && (allow == null || !allow.Contains(k))) errs.Add(where + "." + k + "：Schema 里没有这个字段");
            return g;
        }

        static double Num(Dictionary<string, object> g, string where, string k, List<string> errs, double min = double.NegativeInfinity, bool open = false)
        {
            object v = UndtJson.Get(g, k);
            if (!IsNum(v)) { errs.Add(where + "." + k + "：要是数"); return double.NaN; }
            double x = D(v);
            if (!WeldSetup.Finite(x) || (open ? !(x > min) : x < min)) errs.Add(where + "." + k + "：" + x.ToString(CultureInfo.InvariantCulture) + " 超出范围");
            return x;
        }

        static double[] Nums(Dictionary<string, object> g, string where, string k, List<string> errs, int n = -1)
        {
            object[] a = A(UndtJson.Get(g, k));
            if (a == null || a.Any(v => !IsNum(v)) || (n > 0 ? a.Length != n : a.Length < 2)) { errs.Add(where + "." + k + "：要是" + (n > 0 ? " " + n + " 个数" : "至少 2 个数") + "的数组"); return new double[0]; }
            return a.Select(D).ToArray();
        }

        static string Str(Dictionary<string, object> g, string where, string k, List<string> errs, params string[] oneOf)
        {
            string s = UndtJson.Str(g, k);
            if (s == null) errs.Add(where + "." + k + "：要是字符串");
            else if (oneOf.Length > 0 && !oneOf.Contains(s)) errs.Add(where + "." + k + "：「" + s + "」不合法（" + string.Join(" / ", oneOf) + "）");
            return s;
        }

        static string Sha(Dictionary<string, object> g, string where, string k, List<string> errs)
        {
            string h = UndtJson.Str(g, k);
            if (h == null || h.Length != 64 || h.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))) errs.Add(where + "." + k + "：要是 64 位小写十六进制 SHA-256");
            return h ?? "";
        }

        void Read(Dictionary<string, object> d, List<string> errs)
        {
            if (d == null) { errs.Add("顶层要是对象"); return; }
            // 先看格式版本：旧版（undtcal/1，六个分组）一句话说清，不逐节报缺字段
            string ver = UndtJson.Str(UndtJson.Get(d, "identity"), "schema_version");
            if (ver != null && ver != File) { errs.Add("档案格式「" + ver + "」本程序不认（只认 " + File + "）：用新版 python -m undt.expcal 重新发布"); return; }
            foreach (string k in d.Keys) if (!Groups.Contains(k)) errs.Add(k + "：Schema 里没有这个分组");
            string[] release = { "validated", "research_only" };

            var id = Group(d, "identity", Required["identity"], errs, new[] { "created_utc" });
            if (id != null)
            {
                Str(id, "identity", "schema_version", errs, File);
                Id = Str(id, "identity", "profile_id", errs);
                Tool = Str(id, "identity", "tool_version", errs);
                Contract = Str(id, "identity", "model_contract_id", errs);
                Created = UndtJson.Str(id, "created_utc") ?? "";
                Release = Str(id, "identity", "status", errs, release);
                var rf = Group(id, "required_features", new[] { "file", "physics", "abi" }, errs, null, true, "identity.required_features");
                if (rf != null)
                {
                    object abi = UndtJson.Get(rf, "abi");
                    if (!(abi is int || abi is long)) errs.Add("identity.required_features.abi：要是整数");
                    else AbiNeeded = Convert.ToInt32(abi, CultureInfo.InvariantCulture);
                    if (AbiNeeded < 4) errs.Add("identity.required_features.abi：至少 4");
                    else if (AbiNeeded > Abi) errs.Add("档案要求 undt.dll ABI " + AbiNeeded + "，本程序只支持到 " + Abi + "（请更新 UNDT Sim）");
                    string file = UndtJson.Str(rf, "file"), phys = UndtJson.Str(rf, "physics");
                    if (file != File) errs.Add("档案格式「" + file + "」本程序不认（只认 " + File + "）");
                    if (phys != Physics) errs.Add("档案的物理契约「" + phys + "」不是本程序内核的 " + Physics);
                }
            }

            var sy = Group(d, "system", Required["system"], errs);
            if (sy != null)
            {
                SystemId = Str(sy, "system", "system_id", errs);
                SystemSha = Sha(sy, "system", "sha256", errs);
                SysStatus = Str(sy, "system", "status", errs, Statuses);
                ReadAcquisition(Group(sy, "acquisition", Required["system.acquisition"], errs, new[] { "first_element" }, true, "system.acquisition"), errs);
                ReadChain(Group(sy, "chain_response", Required["system.chain_response"], errs, null, true, "system.chain_response"), errs);

                var ns = Group(sy, "noise", Required["system.noise"], errs, new[] { "equiv_gain_db" }, true, "system.noise");
                if (ns != null)
                {
                    object[] tab = A(UndtJson.Get(ns, "by_gain"));
                    if (tab == null || tab.Any(r => O(r) == null || !IsNum(UndtJson.Get(r, "gain_db")) || !IsNum(UndtJson.Get(r, "rms")) || !(D(UndtJson.Get(r, "rms")) > 0)))
                        errs.Add("system.noise.by_gain：每项要有 gain_db 和 > 0 的 rms");
                    else { NoiseGains = tab.Select(r => UndtJson.Num(r, "gain_db")).ToArray(); NoiseByGain = tab.Select(r => UndtJson.Num(r, "rms")).ToArray(); }
                    EquivGainDb = DN(UndtJson.Get(ns, "equiv_gain_db"));
                    var nz = Group(ns, "noise_rms_rf_equiv", new[] { "value", "unit", "operator", "roi_m", "status" }, errs, null, false, "system.noise.noise_rms_rf_equiv");
                    if (nz != null)
                    {
                        NoiseRms = DN(UndtJson.Get(nz, "value"));
                        NoiseUnit = UndtJson.Str(nz, "unit") ?? "";
                        NoiseStatus = Str(nz, "system.noise.noise_rms_rf_equiv", "status", errs, Statuses);
                        if (NoiseRms < 0 || NoiseRms != null && !WeldSetup.Finite(NoiseRms.Value)) errs.Add("noise_rms_rf_equiv：value 要是 ≥ 0 的有限数或 null");
                    }
                    Group(ns, "p_rand_img_single", new[] { "value", "unit", "operator", "roi_m", "status" }, errs, null, false, "system.noise.p_rand_img_single");
                }

                var ar = Group(sy, "amplitude_reference", Required["system.amplitude_reference"], errs, new[] { "material_id", "feature", "attenuation" }, true, "system.amplitude_reference");
                if (ar != null)
                {
                    Str(ar, "system.amplitude_reference", "unit", errs, "adc_count_at_ref_gain");
                    RefId = Str(ar, "system.amplitude_reference", "reference_id", errs);
                    RefMaterialId = UndtJson.Str(ar, "material_id") ?? "";
                    Amplitude = Num(ar, "system.amplitude_reference", "amplitude", errs, 0, true);
                    var rd = Group(ar, "reading", new[] { "operator", "view", "box_m", "step_m" }, errs, null, false, "system.amplitude_reference.reading");
                    if (rd != null) { ReadingOperator = UndtJson.Str(rd, "operator") ?? ""; ReadingView = UndtJson.Str(rd, "view") ?? ""; }
                    var fe = O(UndtJson.Get(ar, "feature"));
                    if (fe != null)   // 参考反射体的几何（清单里的 feature 原样）：横通孔给半径、平底孔给直径
                    {
                        RefKind = UndtJson.Str(fe, "kind");
                        object[] c = A(UndtJson.Get(fe, "center_m"));
                        if (c != null && c.Length == 2 && c.All(IsNum)) RefCenter = c.Select(D).ToArray();
                        RefSize = IsNum(UndtJson.Get(fe, "diameter_m")) ? UndtJson.Num(fe, "diameter_m") : 2 * UndtJson.Num(fe, "radius_m", 0);
                    }
                    object fsh = UndtJson.Get(ar, "fsh_mapping");
                    if (fsh != null && O(fsh) == null) errs.Add("system.amplitude_reference.fsh_mapping：要是对象或 null");
                    HasFsh = fsh != null;
                    RefStatus = Str(ar, "system.amplitude_reference", "status", errs, Statuses);
                }

                var ck = Group(sy, "checks", Required["system.checks"], errs, null, true, "system.checks");
                if (ck != null) { Linearity = ReadCheck(ck, "gain_linearity", errs); Timing = ReadCheck(ck, "window_timing", errs); }
            }

            var mb = Group(d, "material", Required["material"], errs);
            if (mb != null)
            {
                MaterialId = Str(mb, "material", "material_id", errs);
                MaterialSha = Sha(mb, "material", "sha256", errs);
                MaterialName = UndtJson.Str(mb, "name") ?? "";
                Batch = UndtJson.Str(mb, "material_batch") ?? "";
                Rho = Num(mb, "material", "rho", errs, 0, true);
                MbStatus = Str(mb, "material", "status", errs, Statuses);
                var vel = O(UndtJson.Get(mb, "velocity"));
                if (vel == null || !vel.ContainsKey("L")) errs.Add("material.velocity：要按波型给声速，至少有 L");
                else foreach (var kv in vel)
                {
                    if (kv.Key != "L" && kv.Key != "T") { errs.Add("material.velocity." + kv.Key + "：波型只能是 L / T"); continue; }
                    var v = Param(vel, "material.velocity", kv.Key, errs);
                    if (v == null) continue;
                    double? used = DN(UndtJson.Get(v, "value_used"));
                    if (used == null || !(used > 0) || !WeldSetup.Finite(used.Value)) errs.Add("material.velocity." + kv.Key + "：value_used 要 > 0（正演要用）");
                    else Velocities[kv.Key] = new Velocity { Value = used.Value, Sigma = DN(UndtJson.Get(v, "sigma")), Source = UndtJson.Str(v, "source"), Status = UndtJson.Str(v, "status") };
                }
                var modes = O(UndtJson.Get(mb, "modes"));
                if (modes == null || modes.Count == 0) errs.Add("material.modes：要按波型给衰减");
                else foreach (var kv in modes)
                {
                    string w = "material.modes." + kv.Key;
                    var m = Group(modes, kv.Key, new[] { "alpha_ref_np_per_m", "f_ref_hz", "n", "method", "reusable" }, errs, null, true, w);
                    if (m == null) continue;
                    if (kv.Key != "L" && kv.Key != "T") errs.Add(w + "：波型只能是 L / T");
                    var a = Param(m, w, "alpha_ref_np_per_m", errs);
                    var n = Param(m, w, "n", errs);
                    var ma = new ModeAtt { FRef = Num(m, w, "f_ref_hz", errs, 0, true), Method = Str(m, w, "method", errs, "handbook", "stepped_first_echo", "known_interface", "single_plate_multi_echo", "spectral_ratio", "amplitude_approx", "joint", "calibrated_single_echo") };
                    ma.Reusable = UndtJson.Get(m, "reusable") is bool && (bool)UndtJson.Get(m, "reusable");
                    if (a != null)
                    {
                        ma.AlphaStatus = UndtJson.Str(a, "status"); ma.AlphaSource = UndtJson.Str(a, "source");
                        double? v = DN(UndtJson.Get(a, "value_used"));
                        if (v == null) errs.Add(w + " 衰减：value_used 不能为空（正演要用）"); else ma.AlphaNp = v.Value;
                        if (ma.Reusable && ma.AlphaStatus != "identified") errs.Add(w + " 衰减：" + ma.AlphaStatus + " 不能 reusable");
                        if (ma.AlphaNp < 0) errs.Add(w + " 衰减：不能为负");
                    }
                    if (n != null)
                    {
                        ma.NStatus = UndtJson.Str(n, "status");
                        double? nu = DN(UndtJson.Get(n, "value_used")), ne = DN(UndtJson.Get(n, "estimate"));
                        if (nu == null || !(nu > 0) || nu > 4) errs.Add(w + " n：value_used 要在 (0, 4]"); else ma.N = nu.Value;
                        // 先验 n 不限 2（清单的 fix_n 可以是 1 / 2 / 4 …）：辨识不了时 value_used 就是那个先验值
                        if (ma.NStatus == "not_identified" && !(ne == null && UndtJson.Str(n, "source") == "fixed_prior")) errs.Add(w + " n：not_identified 要 estimate = null、source = fixed_prior、value_used 为 (0, 4] 里的先验值");
                        if (ma.NStatus == "identified" && (ne == null || ne != nu)) errs.Add(w + " n：identified 要有 estimate 且 value_used = estimate");
                    }
                    Modes[kv.Key] = ma;
                }
                var e = Group(mb, "eta_eff_per_m", new[] { "estimate", "value_used", "source", "status", "sigma", "ci", "upper", "binding" }, errs, null, true, "material.eta_eff_per_m");
                if (e != null)
                {
                    EtaStatus = Str(e, "material.eta_eff_per_m", "status", errs, Statuses);
                    Str(e, "material.eta_eff_per_m", "source", errs, "fit", "none");
                    double? est = DN(UndtJson.Get(e, "estimate"));
                    EtaUsed = DN(UndtJson.Get(e, "value_used"));
                    EtaUpper = DN(UndtJson.Get(e, "upper"));
                    object[] ci = A(UndtJson.Get(e, "ci"));
                    EtaCi = ci == null ? null : ci.Select(D).ToArray();
                    if (EtaUsed < 0) errs.Add("η_eff：value_used 不能为负");
                    if (EtaStatus == "identified" && est == null) errs.Add("η_eff：identified 却没有点估计");
                    if (EtaStatus == "below_detection" && (EtaUpper == null || est != null)) errs.Add("η_eff：below_detection 要给上界、不给点估计");
                    if (EtaStatus == "clutter_contaminated" && (est != null || EtaUpper != null)) errs.Add("η_eff：clutter_contaminated 不报晶粒点估计也不报上界");
                    var b = Group(e, "binding", new[] { "material_batch", "mode", "f_ref_hz", "band_hz", "operator" }, errs, null, false, "material.eta_eff_per_m.binding");
                    if (b != null) { EtaMode = UndtJson.Str(b, "mode"); EtaView = UndtJson.Str(UndtJson.Get(b, "operator"), "view") ?? ""; }
                }
                object bc = UndtJson.Get(mb, "batch_comparison");
                if (bc != null)
                {
                    BatchVerdict = O(bc) == null ? null : Str(O(bc), "material.batch_comparison", "verdict", errs, "consistent", "different", "undetermined");
                    if (O(bc) == null) errs.Add("material.batch_comparison：要是对象或 null");
                    else { BatchRef = UndtJson.Str(bc, "reference_material_id") ?? ""; BatchDc = DN(UndtJson.Get(bc, "delta_c_rel")); BatchDa = DN(UndtJson.Get(bc, "delta_alpha_rel")); }
                }
            }

            var se = Group(d, "scope_evidence", Required["scope_evidence"], errs, new[] { "tx_plans" });
            if (se != null)
            {
                // 通过了留出盲测的发射方式 (count, step)，单阵元全矩阵 = (1, 1)；没有这一项的档案发布时还没有 CTFM，盲测只可能是单阵元全矩阵
                TxPlans = new[] { new[] { 1, 1 } };
                if (se.ContainsKey("tx_plans"))
                {
                    object[] tp = A(UndtJson.Get(se, "tx_plans"));
                    var plans = new List<int[]>();
                    if (tp == null) errs.Add("scope_evidence.tx_plans：要是数组");
                    else foreach (object o in tp)
                    {
                        var e = O(o);
                        if (e == null || e.Count != 2 || !(UndtJson.Get(e, "count") is int) || !(UndtJson.Get(e, "step") is int) || (int)e["count"] < 1 || (int)e["step"] < 1)
                        { errs.Add("scope_evidence.tx_plans：每项要是 {count ≥ 1, step ≥ 1} 两个整数"); continue; }
                        plans.Add(new[] { (int)e["count"], (int)e["step"] });
                    }
                    TxPlans = plans.ToArray();
                }
                ScopeMode = Str(se, "scope_evidence", "mode", errs, "L", "T");
                ScopeBand = Nums(se, "scope_evidence", "band_hz", errs, 2);
                PathM = Nums(se, "scope_evidence", "path_m", errs, 2);
                AnglesDeg = Nums(se, "scope_evidence", "angles_deg", errs, 2);
                if (PathM.Length == 2 && !(PathM[0] >= 0 && PathM[0] <= PathM[1])) errs.Add("scope_evidence.path_m：要 0 ≤ 下限 ≤ 上限");
                if (AnglesDeg.Length == 2 && !(AnglesDeg[0] <= AnglesDeg[1])) errs.Add("scope_evidence.angles_deg：下限要 ≤ 上限");
                if (UndtJson.Get(se, "flaw_size_m") != null)
                {
                    FlawSize = Nums(se, "scope_evidence", "flaw_size_m", errs, 2);
                    if (FlawSize.Length == 2 && !(FlawSize[0] >= 0 && FlawSize[0] <= FlawSize[1])) errs.Add("scope_evidence.flaw_size_m：要 0 ≤ 下限 ≤ 上限");
                }
                object[] ft = A(UndtJson.Get(se, "flaw_types"));
                FlawTypes = ft == null ? new string[0] : ft.OfType<string>().ToArray();
                if (ft == null || FlawTypes.Length != ft.Length) errs.Add("scope_evidence.flaw_types：要是字符串数组");
                var im = Group(se, "imaging", new[] { "kind", "view" }, errs, null, false, "scope_evidence.imaging");
                if (im != null) { ImagingKind = UndtJson.Str(im, "kind") ?? ""; ImagingView = UndtJson.Str(im, "view") ?? ""; }
                Interval = UndtJson.Str(se, "interval_type") ?? "";
                Sha(se, "scope_evidence", "manifest_sha256", errs);
                Sha(se, "scope_evidence", "snapshot_sha256", errs);
                var ac = Group(se, "acceptance", new[] { "fit_tolerance_db", "hole_amplitude_db", "background_power_db" }, errs, null, false, "scope_evidence.acceptance");
                if (ac != null)
                {
                    FitTol = Num(ac, "scope_evidence.acceptance", "fit_tolerance_db", errs, 0, true);
                    HoleTol = Num(ac, "scope_evidence.acceptance", "hole_amplitude_db", errs, 0, true);
                    BgTol = Num(ac, "scope_evidence.acceptance", "background_power_db", errs, 0, true);
                    RemountSd = DN(UndtJson.Get(ac, "remount_sd_db"));
                }
                string st = Str(se, "scope_evidence", "status", errs, release);
                ReadRows(se, "results", Results, errs);
                ReadRows(se, "fit_results", FitResults, errs);
                if (Release != null && st != null && st != Release) errs.Add("scope_evidence.status 与 identity.status 不一致");
                var main = Results.Where(r => r.Quantity != "snr").ToList();
                if (Release == "validated" && !(main.Count > 0 && main.All(r => r.Passed == true))) errs.Add("validated 要有盲测结果且全部在门限里");
                if (Release == "validated" && new[] { Linearity, Timing }.Any(c => c != null && !c.Passed)) errs.Add("validated 的档案系统体检不能有不合格项");
            }
        }

        void ReadAcquisition(Dictionary<string, object> aq, List<string> errs)
        {
            if (aq == null) return;
            const string W = "system.acquisition";
            Instrument = UndtJson.Str(aq, "instrument") ?? "";
            ProbeId = Str(aq, W, "probe_id", errs);
            Excitation = UndtJson.Str(aq, "excitation") ?? "";
            var pr = Group(aq, "probe", new[] { "n_el", "pitch", "width", "f0", "bw", "wedge_deg", "height", "x_center" }, errs, null, false, W + ".probe");
            if (pr != null)
            {
                object n = UndtJson.Get(pr, "n_el");
                Elements = n is int ? (int)n : 0;
                if (Elements < 1 || Elements > 128) errs.Add(W + ".probe.n_el：要是 1 ~ 128 的整数");
                Pitch = Num(pr, W + ".probe", "pitch", errs, 0, true);
                Width = Num(pr, W + ".probe", "width", errs, 0, true);
                F0 = Num(pr, W + ".probe", "f0", errs, 0, true);
                Bw = Num(pr, W + ".probe", "bw", errs, 0, true);
                WedgeDeg = Num(pr, W + ".probe", "wedge_deg", errs);
                Height = Num(pr, W + ".probe", "height", errs, 0);
                Elevation = pr.ContainsKey("elevation") ? Num(pr, W + ".probe", "elevation", errs, 0) : 0;
                NSeg = pr.ContainsKey("n_seg") && UndtJson.Get(pr, "n_seg") is int ? (int)UndtJson.Get(pr, "n_seg") : 1;
                if (NSeg < 1 || NSeg > 64) errs.Add(W + ".probe.n_seg：要是 1 ~ 64");
                MillerPursey = !(UndtJson.Get(pr, "miller_pursey") is bool) || (bool)UndtJson.Get(pr, "miller_pursey");
            }
            object w = UndtJson.Get(aq, "wedge");
            HasWedge = w != null;
            if (HasWedge && O(w) == null) errs.Add(W + ".wedge：要是对象（楔块材料）或 null（接触式）");
            else if (HasWedge) { WedgeName = UndtJson.Str(w, "name") ?? ""; WedgeCl = UndtJson.Num(w, "cl"); if (!(WedgeCl > 0)) errs.Add(W + ".wedge.cl：要 > 0"); }
            Fs = Num(aq, W, "fs_hz", errs, 0, true);
            GainAnalog = Num(aq, W, "gain_analog_db", errs);
            GainDigital = Num(aq, W, "gain_digital_db", errs);
            RefGainDb = Num(aq, W, "ref_gain_db", errs);
            if (!(UndtJson.Get(aq, "tcg_on_rf") is bool) || (bool)UndtJson.Get(aq, "tcg_on_rf")) errs.Add(W + ".tcg_on_rf：要是 false（TCG 作用于 RF 的数据不能标定）");
            var av = O(UndtJson.Get(aq, "averaging"));
            Averaging = av != null && UndtJson.Get(av, "count") is int ? (int)UndtJson.Get(av, "count") : 0;
            if (Averaging < 1 || av == null || !new[] { "none", "block", "moving" }.Contains(UndtJson.Str(av, "mode"))) errs.Add(W + ".averaging：count ≥ 1、mode 为 none / block / moving");
            object[] mask = A(UndtJson.Get(aq, "channel_mask"));
            if (mask == null || mask.Length == 0 || mask.Any(r => A(r) == null || A(r).Any(v => !(v is int) || (int)v != 0 && (int)v != 1))) errs.Add(W + ".channel_mask：要是 0 / 1 的二维数组");
            else BadChannels = mask.Sum(r => A(r).Count(v => (int)v == 0));
            var tz = Param(aq, W, "t_zero_s", errs);
            if (tz != null) { TZero = DN(UndtJson.Get(tz, "value_used")); TZeroSigma = DN(UndtJson.Get(tz, "sigma")); TZeroStatus = UndtJson.Str(tz, "status"); }
            AcqStatus = Str(aq, W, "status", errs, Statuses);
        }

        void ReadChain(Dictionary<string, object> ch, List<string> errs)
        {
            if (ch == null) return;
            const string W = "system.chain_response";
            Str(ch, W, "kind", errs, "full_two_way_chain");
            Str(ch, W, "phasor_convention", errs, "exp(-i*omega*t)");
            F = Nums(ch, W, "f_hz", errs);
            Re = Nums(ch, W, "re", errs);
            Im = Nums(ch, W, "im", errs);
            ChainFs = Num(ch, W, "fs_hz", errs, 0, true);
            object nt = UndtJson.Get(ch, "n_t");
            ChainNt = nt is int ? (int)nt : 0;
            if (ChainNt < 2) errs.Add(W + ".n_t：要是 ≥ 2 的整数");
            Band = Nums(ch, W, "band_hz", errs, 2);
            Delay = Num(ch, W, "interp_delay_s", errs);
            Num(ch, W, "reference_time_s", errs);
            ChainStatus = Str(ch, W, "status", errs, Statuses);
            // 语义（同 check_undtcal）：等长、有限、频点 ≥ 0 严格递增、不过 Nyquist、验证频带在频点范围里
            if (F.Length > 0 && Re.Length > 0 && Im.Length > 0)
            {
                if (!(F.Length == Re.Length && Re.Length == Im.Length)) errs.Add("chain_response：f_hz、re、im 长度不等");
                else if (F.Concat(Re).Concat(Im).Any(v => !WeldSetup.Finite(v))) errs.Add("chain_response：有非有限值");
                else if (F[0] < 0 || Enumerable.Range(1, F.Length - 1).Any(i => !(F[i] > F[i - 1]))) errs.Add("chain_response：f_hz 要 ≥ 0 且严格递增");
                else if (F[F.Length - 1] > ChainFs / 2 * (1 + 1e-12)) errs.Add("chain_response：频点超过 Nyquist");
                else if (Band.Length == 2 && !(F[0] <= Band[0] && Band[0] <= Band[1] && Band[1] <= F[F.Length - 1])) errs.Add("chain_response：band_hz 不在频点范围里");
            }
        }

        // 体检的一项：null = 没做；否则 passed + 一句话摘要（增益线性：相邻档的最大幅值偏差、群延时偏移；延迟窗对时：两个窗起点换成绝对时间后的偏差）
        static CheckItem ReadCheck(Dictionary<string, object> ck, string key, List<string> errs)
        {
            object o = UndtJson.Get(ck, key);
            if (o == null) return null;
            if (O(o) == null || !(UndtJson.Get(o, "passed") is bool)) { errs.Add("system.checks." + key + "：要是 null 或带 passed 的对象"); return null; }
            bool ok = (bool)UndtJson.Get(o, "passed");
            Func<double, string> n2 = v => Math.Abs(v).ToString("0.00", CultureInfo.InvariantCulture);
            string text;
            if (key == "gain_linearity")
            {
                var steps = (A(UndtJson.Get(o, "steps")) ?? new object[0]).Where(s => O(s) != null).ToList();
                // 「3 档，≤ 0.01 dB / ≤ 0.02 采样」：相邻档幅值比对增益差的最大偏差 / 群延时的最大偏移（详情里一行放得下）
                text = (steps.Count + 1) + " 档，≤ " + n2(steps.Select(s => Math.Abs(UndtJson.Num(s, "error_db", 0))).DefaultIfEmpty(0).Max())
                    + " dB / ≤ " + n2(steps.Select(s => Math.Abs(UndtJson.Num(s, "lag_samples", 0))).DefaultIfEmpty(0).Max()) + " 采样";
            }
            else text = "两个窗起点差 " + n2(UndtJson.Num(o, "lag_samples", 0)) + " 采样";
            return new CheckItem { Passed = ok, Text = (ok ? "合格 · " : "不合格 · ") + text };
        }

        // 留出盲测对照表 results、拟合集自回放 fit_results：同一种行（自回放没有基线，baseline_error_db 为 null → NaN）
        static void ReadRows(Dictionary<string, object> se, string key, List<Result> rows, List<string> errs)
        {
            foreach (object o in A(UndtJson.Get(se, key)) ?? new object[0])
            {
                var r = O(o);
                if (r == null) { errs.Add("scope_evidence." + key + "：每项要是对象"); continue; }
                foreach (string k in new[] { "observation_id", "quantity", "measured", "predicted", "baseline", "error_db", "baseline_error_db", "tolerance_db", "passed" })
                    if (!r.ContainsKey(k)) errs.Add("scope_evidence." + key + "." + k + "：缺字段");
                object pass = UndtJson.Get(r, "passed");
                rows.Add(new Result
                {
                    Id = UndtJson.Str(r, "observation_id") ?? "", Quantity = Str(r, "scope_evidence." + key, "quantity", errs, "hole_amplitude", "background_power", "snr"),
                    Measured = DN(UndtJson.Get(r, "measured")), Predicted = DN(UndtJson.Get(r, "predicted")), Tolerance = DN(UndtJson.Get(r, "tolerance_db")),
                    Error = UndtJson.Num(r, "error_db", double.NaN), BaselineError = UndtJson.Num(r, "baseline_error_db", double.NaN), Passed = pass is bool ? (bool?)(bool)pass : null,
                });
            }
        }

        static Dictionary<string, object> Param(Dictionary<string, object> m, string where, string key, List<string> errs)
        {
            var p = Group(m, key, new[] { "estimate", "value_used", "source", "status", "sigma" }, errs, null, false, where + "." + key);
            if (p != null) { Str(p, where + "." + key, "source", errs, "fit", "fixed_prior", "handbook", "none"); Str(p, where + "." + key, "status", errs, Statuses); }
            return p;
        }

        /// <summary>档案楔块对应的预设（WeldSetup.WedgeNames 下标）：先按名字，再按纵波声速 ±1 %；接触式或没有对应的 −1。</summary>
        public int WedgePreset(string[] keys, double[] cl)
        {
            if (!HasWedge) return -1;
            int k = Array.FindIndex(keys, n => string.Equals(n, WedgeName, StringComparison.OrdinalIgnoreCase));
            return k >= 0 ? k : Array.FindIndex(cl, c => Math.Abs(c / WedgeCl - 1) < 0.01);
        }
    }

    /// <summary>消息抽屉的一条（Level：0 说明 / 1 提示（琥珀）/ 2 错误，同 MessageList；Stage、Flaw 指回模型树节点，−1 = 不指）。</summary>
    sealed class CalNote
    {
        public int Level, Stage = -1, Flaw = -1;
        public string Text;
    }

    /// <summary>CalibrationResolver 的裁决：Block（不能按标定算，红）、状态、越界说明，和发给内核的有效参数（SI；衰减已换成 dB/mm）。</summary>
    sealed class CalibrationState
    {
        public CalibrationProfile Profile;
        public Problem Block;
        public bool Unverified, Extrapolated;
        public string View = "";                    // 当前成像读的视图（「L-L」；S 扫 / 声场 / 融合是空）
        public readonly List<CalNote> Notes = new List<CalNote>();
        public double Fs, AttL, AttT, FRef, AttN, Eta, NoiseRms;
        public double Cl, Ct, Rho;                  // 档案 material 节的工件声速（m/s；Ct = 0：档案没有横波，留材料预设）、密度

        /// <summary>状态字：不可用 / 未验证 / 外推 / 已验证 / 研究用。</summary>
        public string Status { get { return Block != null ? "不可用" : Unverified ? "未验证" : Extrapolated ? "外推" : Profile.ReleaseName; } }
        /// <summary>当前读数是档案验证过的定量结果（在验证域里、读法和档案一致）。</summary>
        public bool Quantitative { get { return Block == null && !Unverified && !Extrapolated; } }
        /// <summary>顶栏胶囊：「已验证 · L-L · 0 dB」（参考增益）、「研究用 · 外推」、「未验证 · T-T」、「标定 · 不可用」。</summary>
        public string Chip
        {
            get
            {
                CalibrationProfile p = Profile;
                if (Block != null) return "标定 · 不可用";
                if (Unverified) return "未验证" + (View.Length > 0 ? " · " + View : "");
                if (Extrapolated) return p.ReleaseName + " · 外推";
                return p.ReleaseName + " · " + p.ImagingView + " · " + Theme0(p.RefGainDb) + " dB";
            }
        }
        static string Theme0(double v) { return v.ToString("0.#", CultureInfo.InvariantCulture).Replace('-', '−'); }
    }

    /// <summary>单点裁决（docs 第 12 节）：工程 + 不可变档案 + 当前成像模式 → 有效参数 + 可信状态。界面各处只读结果，不自己判断。</summary>
    static class CalibrationResolver
    {
        static readonly double DbPerNp = 20 / Math.Log(10);

        /// <summary>不能按标定算的原因（Diagnose 的最后一条，模型树「探头」标 ⚠、停止提交）：快照坏了 / 哈希不符、探头和档案不一致。null = 能算。
        /// 换探头只提示换档案或解除绑定，绝不把旧实测谱平移到新探头上。</summary>
        public static Problem Block(WeldSetup s)
        {
            const int B = WeldSetup.StageProbe;
            if (s.CalError != null) return new Problem(B, -1, "标定档案不能用：" + s.CalError + "。「标定 ▾ → 解除标定」回名义仿真，或重新导入档案");
            CalibrationProfile p = s.Cal;
            if (p == null) return null;
            string diff = null;
            Func<double, double, bool> same = (a, b) => Math.Abs(a - b) <= 1e-9 + 1e-9 * Math.Abs(b);
            if (s.Elements != p.Elements) diff = "阵元数 " + s.Elements + " ≠ " + p.Elements;
            else if (!same(s.Pitch / 1e3, p.Pitch)) diff = "间距 " + Mm(s.Pitch) + " ≠ " + Mm(p.Pitch * 1e3) + " mm";
            else if (!same(s.ElemWidth / 1e3, p.Width)) diff = "阵元宽度 " + Mm(s.ElemWidth) + " ≠ " + Mm(p.Width * 1e3) + " mm";
            else if (!same(s.Length / 1e3, p.Elevation)) diff = "阵元长度 " + Mm(s.Length) + " ≠ " + Mm(p.Elevation * 1e3) + " mm";
            else if (!same(s.Freq * 1e6, p.F0) || !same(s.Band / 100, p.Bw)) diff = "名义中心频率 / 带宽和档案不同";
            else if (s.HasWedge != p.HasWedge) diff = p.HasWedge ? "档案是楔块探头，当前是接触式" : "档案是接触式，当前挂了楔块";
            else if (p.HasWedge && !same(s.WedgeAngle, p.WedgeDeg)) diff = "楔块倾角 " + Mm(s.WedgeAngle) + "° ≠ " + Mm(p.WedgeDeg) + "°";
            else if (p.HasWedge && !same(s.WedgeHeight / 1e3, p.Height)) diff = "楔块高度 " + Mm(s.WedgeHeight) + " ≠ " + Mm(p.Height * 1e3) + " mm";
            else if (p.HasWedge && s.WedgeMat != p.WedgePreset(WeldSetup.WedgeKeys, WeldSetup.WedgeCl))
                diff = "楔块材料和档案的 " + (p.WedgeName.Length > 0 ? p.WedgeName : "cL " + Mm(p.WedgeCl) + " m/s") + " 不同" + (p.WedgePreset(WeldSetup.WedgeKeys, WeldSetup.WedgeCl) < 0 ? "（预设里没有它）" : "");
            return diff == null ? null : new Problem(B, -1, "探头和标定档案不一致（" + diff + "）：这是另一套系统（档案的 system 是 " + p.SystemId
                + "），标定失效——换回档案的探头，或重新标定 / 「标定 ▾」导入匹配的档案 / 解除标定回名义仿真");
        }

        static string Mm(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture).Replace('-', '−'); }
        static string Pct(double v) { return (v * 100).ToString("+0.##;-0.##", CultureInfo.InvariantCulture).Replace('-', '−') + " %"; }

        /// <summary>mode：sscan / tfm / multiview_tfm / beam_field。工程没绑档案返回 null。</summary>
        public static CalibrationState Resolve(WeldSetup s, string mode)
        {
            CalibrationProfile p = s.Cal;
            if (p == null && s.CalError == null) return null;
            var c = new CalibrationState { Profile = p, Block = Block(s) };
            if (p == null) return c;
            Action<int, string, int, int> note = (lv, text, st, fl) => c.Notes.Add(new CalNote { Level = lv, Text = text, Stage = st, Flaw = fl });
            if (p.Release != "validated") note(1, "研究用档案：首轮留出盲测没有全部通过（或没做），读数只作研究参考", -1, -1);

            // ---- 发给内核的有效参数：标定采样率；工件声速、密度（material 节）；各波型衰减（Np/m → dB/mm，内核只有一个 f_ref、一个 n：按主波型的，另一波型的 α 折到同一 f_ref）；连续 η_eff；噪底 ----
            c.Fs = p.ChainFs;
            c.Cl = p.Cl; c.Ct = p.Ct; c.Rho = p.Rho;
            CalibrationProfile.ModeAtt main, l, t;
            p.Modes.TryGetValue(p.ScopeMode ?? "L", out main);
            p.Modes.TryGetValue("L", out l);
            p.Modes.TryGetValue("T", out t);
            main = main ?? l ?? t;
            c.FRef = main.FRef;
            c.AttN = main.N;
            Func<CalibrationProfile.ModeAtt, double> db = m => m == null ? double.NaN : m.AlphaNp * Math.Pow(c.FRef / m.FRef, m.N) * DbPerNp / 1e3;
            c.AttL = db(l);
            c.AttT = db(t);
            foreach (var m in new[] { l, t }) if (m != null && m != main && m.N != main.N)
                note(0, "档案里纵、横波的频率指数 n 不同（" + Mm(l == null ? 0 : l.N) + " / " + Mm(t == null ? 0 : t.N) + "）：内核只有一个 n，" + (m == l ? "纵" : "横") + "波按主波型的 n 外推", WeldSetup.StagePiece, -1);
            c.Eta = p.EtaUsed ?? 0;
            c.NoiseRms = p.NoiseRms ?? 0;

            // ---- 可信状态：读法（成像模式 / 视图）、波型、缺陷类型、声程、角度、底面 ----
            string wave = s.WaveIn, scopeView = p.ImagingView ?? "";
            bool tfm = p.ImagingKind == "tfm";
            if (mode == "tfm") c.View = wave + "-" + wave;
            else if (mode == "multiview_tfm" && s.Single >= 0) c.View = WeldSetup.ViewNames[s.Single];
            string read = mode == "sscan" ? "S 扫 / A 扫" : mode == "beam_field" ? "声场（名义发射谱）" : c.View.Length > 0 ? "TFM " + c.View : "多视图融合（" + s.ViewSummary + "）";
            if (!(tfm && c.View == scopeView))
            {
                c.Unverified = true;
                note(1, "未验证：" + read + " 不是档案验证的读法（TFM " + scopeView + "），幅值只作探索参考", -1, -1);
            }
            if (wave != p.ScopeMode)
            {
                c.Unverified = true;
                note(1, "未验证：档案只标了" + (p.ScopeMode == "L" ? "纵波（L）" : "横波（T）") + "，当前主波型是" + (wave == "L" ? "纵波" : "横波") + "（衰减、η_eff、噪底都没有这个波型的验证）", WeldSetup.StageProbe, -1);
            }
            // TFM / 多视图的发法要是盲测考过的：单阵元标的系统谱按分组相加预测 CTFM，阵元一致性、多阵元同时打时高压掉不掉只有 CTFM 盲测看得出
            if ((mode == "tfm" || mode == "multiview_tfm") && !p.TxPlans.Any(tx => tx[0] == s.TxCount && tx[1] == s.TxStep))
            {
                c.Unverified = true;
                Func<int, int, string> plan = (n, k) => n == 1 && k == 1 ? "单阵元全矩阵" : "CTFM 一组 " + n + " 个、间隔 " + k;
                note(1, "未验证：TFM 发法「" + plan(s.TxCount, s.TxStep) + "」没在留出盲测里考过（档案考过："
                    + (p.TxPlans.Length == 0 ? "无" : string.Join("、", p.TxPlans.Select(tx => plan(tx[0], tx[1])))) + "）", WeldSetup.StageProbe, -1);
            }
            string types = string.Join("、", p.FlawTypes.Select(TypeName));
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                // 按内核实际参与正演的缺陷判（engine.cpp prepare：点状的气孔 / 平底孔不在截面里也参与，离面按出平面因子衰减），不只看截面里的
                if (!f.On || !(f.Point || f.InSection(s.Y))) continue;
                if (!p.FlawTypes.Contains(f.Type))
                {
                    c.Extrapolated = true;
                    note(1, "外推：" + f.Id + " 是" + f.KindName + "，不在档案验证的缺陷类型（" + types + "）里", WeldSetup.StageFlaws, k);
                }
                // 孔类缺陷的直径（mm）：横通孔 / 气孔的 Size 是半径，平底孔是直径；比实测过的最小孔还小 → 外推（孔越小 Kirchhoff / 级数的相对偏差越没验证）
                double dia = f.Type == "sdh" || f.Type == "pore" ? 2 * f.Size : f.Type == "fbh" ? f.Size : double.NaN;
                if (p.FlawSize != null && dia < p.FlawSize[0] * 1e3 - 1e-9)
                {
                    c.Extrapolated = true;
                    note(1, "外推：" + f.Id + " 直径 " + Mm(dia) + " mm 小于已验证的最小孔径 " + Mm(p.FlawSize[0] * 1e3) + " mm", WeldSetup.StageFlaws, k);
                }
                double[] pa = FlawPath(s, f);
                if (pa[0] < p.PathM[0] * 1e3 - 1e-6 || pa[0] > p.PathM[1] * 1e3 + 1e-6)
                {
                    c.Extrapolated = true;   // 验证范围 = 实测采集窗和反射体覆盖的深度：用深窗数据仿真浅层（或反过来）就是这一条
                    note(1, "外推：" + f.Id + " 往返声程 " + Mm(Math.Round(pa[0], 1)) + " mm 超出验证范围 " + Mm(p.PathM[0] * 1e3) + " ~ " + Mm(p.PathM[1] * 1e3) + " mm（已实测的窗口深度）", WeldSetup.StageFlaws, k);
                }
                if (pa[1] < p.AnglesDeg[0] - 1e-6 || pa[1] > p.AnglesDeg[1] + 1e-6)
                {
                    c.Extrapolated = true;
                    note(1, "外推：" + f.Id + " 折射角 " + Mm(Math.Round(pa[1], 1)) + "° 超出验证范围 " + Mm(p.AnglesDeg[0]) + "° ~ " + Mm(p.AnglesDeg[1]) + "°", WeldSetup.StageFlaws, k);
                }
            }
            if (s.Backwall)
            {
                double bw = 2 * s.T;
                if (!p.FlawTypes.Contains("backwall")) { c.Extrapolated = true; note(1, "外推：底面回波不在档案验证的反射体（" + types + "）里", WeldSetup.StageEnv, -1); }
                else if (bw < p.PathM[0] * 1e3 - 1e-6 || bw > p.PathM[1] * 1e3 + 1e-6)
                {
                    c.Extrapolated = true;
                    note(1, "外推：底面回波往返声程 " + Mm(bw) + " mm 超出验证范围 " + Mm(p.PathM[0] * 1e3) + " ~ " + Mm(p.PathM[1] * 1e3) + " mm", WeldSetup.StagePiece, -1);
                }
            }
            if (s.HasWedge && s.Reverb) note(0, "标定模式不加楔块混响：档案没有标定混响，混响电平按确定性 FMC 峰值的相对量定会随缺陷变", WeldSetup.StageEnv, -1);
            if (p.EtaUsed == null) note(0, "η_eff " + CalibrationProfile.StatusName(p.EtaStatus) + (p.EtaUpper != null ? "（上界 " + Mm(p.EtaUpper.Value) + " /m）" : "") + "：仿真不加晶粒散斑", WeldSetup.StageEnv, -1);
            if (p.NoiseRms == null) note(0, "档案没辨识出噪底（" + CalibrationProfile.StatusName(p.NoiseStatus) + "）：不加电子噪声", WeldSetup.StageEnv, -1);
            foreach (var ck in new[] { new { c = p.Linearity, name = "增益线性" }, new { c = p.Timing, name = "延迟窗对时" } })
                if (ck.c != null && !ck.c.Passed) note(1, "系统体检不合格：" + ck.name + "（" + ck.c.Text + "），跨增益档的幅值 / 到时不可信", WeldSetup.StageProbe, -1);
            if (p.BatchVerdict == "different")
                note(0, "目标材料「" + p.MaterialId + "」和参考试块的材料「" + p.BatchRef + "」不是同一批" + (p.BatchDc != null ? "（声速差 " + Pct(p.BatchDc.Value) + (p.BatchDa != null ? "、衰减差 " + Pct(p.BatchDa.Value) : "") + "）" : "")
                    + "：声速、衰减、η_eff 是目标件自己标的，整链响应和 0 dB 参考来自参考试块", WeldSetup.StagePiece, -1);
            if (p.BadChannels > 0) note(0, "档案的通道掩码有 " + p.BadChannels + " 个坏收发对，仿真没有屏蔽", WeldSetup.StageProbe, -1);
            return c;
        }

        static string TypeName(string t)
        {
            int k = Array.IndexOf(WeldFlaw.Kinds, t);
            return t == "backwall" ? "底面" : k >= 0 ? WeldFlaw.KindNames[k] : t;
        }

        /// <summary>缺陷的往返声程（mm）和折射角（°），验证域按它判。离面的点状缺陷（气孔、平底孔，内核照算）往返声程带上出平面距离 dy：2·√((L/2)² + dy²)，
        /// L 是截面里的往返声程（楔块里那段也离面，这里按工件里的声程近似）。和 Python undt.undtcal 发布验证域、自动到时门同一个定义（#13：离面 12 mm、深 25 mm 的平底孔两边都是 55.46 mm，以前 Python 给 50）。</summary>
        internal static double[] FlawPath(WeldSetup s, WeldFlaw f)
        {
            double[] pa = PathAngle(s, f.X, f.Z);
            if (f.Point) { double dy = s.Y - f.Y0; pa[0] = 2 * Math.Sqrt(pa[0] * pa[0] / 4 + dy * dy); }
            return pa;
        }

        /// <summary>工件内往返声程（mm）和折射角（°）：同 Python undt.undtcal._paths —— 接触式从阵列中心 (x, 0) 直线；楔块探头按阵列中心出发的 Fermat 声线
        /// （和内核 exit_point 同一入射点公式，在 ±89° 里二分折射角，不夹进扇扫范围）。</summary>
        internal static double[] PathAngle(WeldSetup s, double x, double z)
        {
            if (!s.HasWedge) return new[] { 2 * Math.Sqrt((x - s.X) * (x - s.X) + z * z), Math.Atan2(x - s.X, z) * 180 / Math.PI };
            double lo = -89, hi = 89;
            for (int k = 0; k < 60; k++) { double m = (lo + hi) / 2; if (s.ExitX(m, s.X) + z * Math.Tan(m * Math.PI / 180) > x) hi = m; else lo = m; }
            double a = (lo + hi) / 2, xe = s.ExitX(a, s.X);
            return new[] { 2 * Math.Sqrt((x - xe) * (x - xe) + z * z), a };
        }
    }
}
