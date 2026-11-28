// 真机标定（docs\实验标定驱动的高保真超声相控阵仿真方法.md 第 10–12 节）：
//   CalibrationProfile    读自包含标定档案 .undtcal.json（contracts\calibration\undtcal.schema.json 的六个分组 + undt.undtcal.check_undtcal 的语义校验），不可变；
//   CalibrationResolver   单点裁决：工程（WeldSetup）+ 档案 + 成像模式 → 发给 undt.dll v4 的有效参数和各项可信状态（已验证 / 研究用 / 外推 / 未验证 / 不可用）。
// 界面各处（顶栏胶囊、模型树、属性页、消息、读数）只读 CalibrationState，不各自判断。
// 幅值铁律：标定模式下整链响应 S_cal 在内核里只乘一次、电子噪声只注入一次（档案的 noise_rms_rf_equiv，不按参考孔缩放），
// 不算虚拟 Φ2 参考孔；固定增益的 0 dB 是档案里冻结的实测参考幅值 amplitude_reference.amplitude。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace UndtSim
{
    /// <summary>一份 .undtcal.json：原始 UTF-8 字节（工程里内嵌的就是它）、SHA-256，和桌面端要用的字段（SI 单位，同档案）。</summary>
    sealed class CalibrationProfile
    {
        public const int Abi = 4;                                   // 本程序能跑的标定 ABI（undt.dll v4 入口）
        public const string File = "undtcal/1", Physics = "undt-tg-auld-2d/3";   // 认的档案格式、物理契约（同 Python undt.undtcal.MODEL_CONTRACT）
        internal static readonly string[] Groups = { "identity", "acquisition", "chain_response", "material_background", "amplitude_reference", "scope_evidence" };
        // 各分组的必填字段：和 Schema 的 required 逐项相同（UndtTests 读 Schema 核对，改一边另一边测试就红）
        internal static readonly Dictionary<string, string[]> Required = new Dictionary<string, string[]>
        {
            { "identity", new[] { "schema_version", "profile_id", "tool_version", "model_contract_id", "required_features", "status" } },
            { "acquisition", new[] { "instrument", "probe_id", "probe", "wedge", "excitation", "filter", "fs_hz", "time_zero", "gain_analog_db", "gain_digital_db", "ref_gain_db", "tcg_on_rf", "averaging", "channel_mask", "status" } },
            { "chain_response", new[] { "kind", "f_hz", "re", "im", "phasor_convention", "reference_time_s", "fft_normalization", "fs_hz", "n_t", "band_hz", "interpolation", "interp_delay_s", "status" } },
            { "material_background", new[] { "material_batch", "modes", "dispersion", "eta_eff_per_m", "p_rand_img_single", "noise_rms_rf_equiv", "status" } },
            { "amplitude_reference", new[] { "unit", "reference_id", "amplitude", "reading", "normalization", "fsh_mapping", "status" } },
            { "scope_evidence", new[] { "probe_id", "mode", "band_hz", "path_m", "angles_deg", "flaw_types", "imaging", "fit_ids", "holdout_ids", "results", "baseline", "acceptance", "n_samples", "interval_type", "manifest_sha256", "snapshot_sha256", "status" } },
        };
        internal static readonly string[] Statuses = { "identified", "fixed_prior", "below_detection", "clutter_contaminated", "not_identified", "apparent_only" };

        public byte[] Bytes;
        public string Sha256;
        // identity
        public string Id, Tool, Contract, Release, Created;          // Release：validated（盲测全部通过）/ research_only
        public int AbiNeeded;
        // acquisition
        public string Instrument, ProbeId, Excitation;
        public int Elements, NSeg = 1;
        public bool MillerPursey = true;
        public double Pitch, Width, F0, Bw, WedgeDeg, Height, Elevation, Fs, GainAnalog, GainDigital, RefGainDb;
        public bool HasWedge;
        public string WedgeName = "";
        public double WedgeCl;
        public int Averaging, BadChannels;
        // chain_response：直接替换名义谱的最终双程整链相量 S_cal（e^{-iωt}）
        public double[] F, Re, Im, Band;
        public double Delay, ChainFs;
        public int ChainNt;
        public string ChainStatus;
        // material_background
        public string Batch, MbStatus;
        public readonly Dictionary<string, ModeAtt> Modes = new Dictionary<string, ModeAtt>();
        public double? EtaUsed, EtaUpper;
        public double[] EtaCi;
        public string EtaStatus, EtaMode, EtaView;
        public double? NoiseRms;                                     // noise_rms_rf_equiv：参考增益下的等效白噪声 RF rms（计数）
        public string NoiseStatus, NoiseUnit;
        // amplitude_reference
        public string RefId, ReadingOperator, ReadingView, RefStatus;
        public double Amplitude;                                     // 冻结的实测参考幅值：实测参考 dB = 20 lg(A / Amplitude)
        public bool HasFsh;
        // scope_evidence
        public string ScopeMode, ImagingKind, ImagingView, Interval;
        public double[] PathM, AnglesDeg, ScopeBand;                 // path_m：工件内往返声程（Python undtcal._paths）
        public string[] FlawTypes;
        public readonly List<Result> Results = new List<Result>();

        public sealed class ModeAtt { public double AlphaNp, FRef, N; public string AlphaStatus, AlphaSource, NStatus, Method; public bool Reusable; }
        public sealed class Result { public string Id, Quantity; public double? Measured, Predicted, Tolerance; public double Error, BaselineError; public bool? Passed; }

        public string AcqStatus;                                     // acquisition.status（详情里的状态灯；其余分组的在 ChainStatus、MbStatus、RefStatus）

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

        /// <summary>衰减辨识方法的中文名（docs 第 5 节）。</summary>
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
            try { root = UndtJson.Read(Encoding.UTF8.GetString(utf8).TrimStart('﻿')); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            { error = "不是 JSON：" + ex.Message; return null; }
            try { p.Read(root as Dictionary<string, object>, errs); }
            catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException || ex is KeyNotFoundException || ex is NullReferenceException)
            { errs.Add("字段类型不对：" + ex.Message); }
            error = errs.Count == 0 ? null : string.Join("；", errs.Take(3)) + (errs.Count > 3 ? "（另有 " + (errs.Count - 3) + " 处）" : "");
            return error == null ? p : null;
        }

        // ---------------- 读 + 结构校验（Schema 用到的关键字：required、additionalProperties、const、enum、类型、下限）+ 语义校验 ----------------

        static Dictionary<string, object> O(object o) { return o as Dictionary<string, object>; }
        static bool IsNum(object o) { return o is int || o is long || o is decimal || o is double || o is float; }
        static double D(object o) { return Convert.ToDouble(o, CultureInfo.InvariantCulture); }
        static double? DN(object o) { return o == null ? (double?)null : D(o); }
        static object[] A(object o) { return o as object[] ?? (o as System.Collections.ArrayList)?.ToArray(); }

        // 分组：必填、不许多余字段（allow：Schema 里可选的字段）
        static Dictionary<string, object> Group(Dictionary<string, object> d, string key, string[] req, List<string> errs, string[] allow = null, bool closed = true)
        {
            var g = O(d == null ? null : UndtJson.Get(d, key));
            if (g == null) { errs.Add(key + "：缺这个分组或不是对象"); return null; }
            foreach (string k in req) if (!g.ContainsKey(k)) errs.Add(key + "." + k + "：缺字段");
            if (closed) foreach (string k in g.Keys) if (!req.Contains(k) && (allow == null || !allow.Contains(k))) errs.Add(key + "." + k + "：Schema 里没有这个字段");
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

        void Read(Dictionary<string, object> d, List<string> errs)
        {
            if (d == null) { errs.Add("顶层要是对象"); return; }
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
                var rf = Group(id, "required_features", new[] { "file", "physics", "abi" }, errs);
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

            var aq = Group(d, "acquisition", Required["acquisition"], errs);
            if (aq != null)
            {
                Instrument = UndtJson.Str(aq, "instrument") ?? "";
                ProbeId = Str(aq, "acquisition", "probe_id", errs);
                Excitation = UndtJson.Str(aq, "excitation") ?? "";
                var pr = Group(aq, "probe", new[] { "n_el", "pitch", "width", "f0", "bw", "wedge_deg", "height", "x_center" }, errs, null, false);
                if (pr != null)
                {
                    object n = UndtJson.Get(pr, "n_el");
                    Elements = n is int ? (int)n : 0;
                    if (Elements < 1 || Elements > 128) errs.Add("acquisition.probe.n_el：要是 1 ~ 128 的整数");
                    Pitch = Num(pr, "acquisition.probe", "pitch", errs, 0, true);
                    Width = Num(pr, "acquisition.probe", "width", errs, 0, true);
                    F0 = Num(pr, "acquisition.probe", "f0", errs, 0, true);
                    Bw = Num(pr, "acquisition.probe", "bw", errs, 0, true);
                    WedgeDeg = Num(pr, "acquisition.probe", "wedge_deg", errs);
                    Height = Num(pr, "acquisition.probe", "height", errs, 0);
                    Elevation = pr.ContainsKey("elevation") ? Num(pr, "acquisition.probe", "elevation", errs, 0) : 0;
                    NSeg = pr.ContainsKey("n_seg") && UndtJson.Get(pr, "n_seg") is int ? (int)UndtJson.Get(pr, "n_seg") : 1;
                    if (NSeg < 1 || NSeg > 64) errs.Add("acquisition.probe.n_seg：要是 1 ~ 64");
                    MillerPursey = !(UndtJson.Get(pr, "miller_pursey") is bool) || (bool)UndtJson.Get(pr, "miller_pursey");
                }
                object w = UndtJson.Get(aq, "wedge");
                HasWedge = w != null;
                if (HasWedge && O(w) == null) errs.Add("acquisition.wedge：要是对象（楔块材料）或 null（接触式）");
                else if (HasWedge) { WedgeName = UndtJson.Str(w, "name") ?? ""; WedgeCl = UndtJson.Num(w, "cl"); if (!(WedgeCl > 0)) errs.Add("acquisition.wedge.cl：要 > 0"); }
                Fs = Num(aq, "acquisition", "fs_hz", errs, 0, true);
                GainAnalog = Num(aq, "acquisition", "gain_analog_db", errs);
                GainDigital = Num(aq, "acquisition", "gain_digital_db", errs);
                RefGainDb = Num(aq, "acquisition", "ref_gain_db", errs);
                if (!(UndtJson.Get(aq, "tcg_on_rf") is bool) || (bool)UndtJson.Get(aq, "tcg_on_rf")) errs.Add("acquisition.tcg_on_rf：要是 false（TCG 作用于 RF 的数据不能标定）");
                var av = O(UndtJson.Get(aq, "averaging"));
                Averaging = av != null && UndtJson.Get(av, "count") is int ? (int)UndtJson.Get(av, "count") : 0;
                if (Averaging < 1 || av == null || !new[] { "none", "block", "moving" }.Contains(UndtJson.Str(av, "mode"))) errs.Add("acquisition.averaging：count ≥ 1、mode 为 none / block / moving");
                object[] mask = A(UndtJson.Get(aq, "channel_mask"));
                if (mask == null || mask.Length == 0 || mask.Any(r => A(r) == null || A(r).Any(v => !(v is int) || (int)v != 0 && (int)v != 1))) errs.Add("acquisition.channel_mask：要是 0 / 1 的二维数组");
                else BadChannels = mask.Sum(r => A(r).Count(v => (int)v == 0));
                AcqStatus = Str(aq, "acquisition", "status", errs, Statuses);
            }

            var ch = Group(d, "chain_response", Required["chain_response"], errs);
            if (ch != null)
            {
                Str(ch, "chain_response", "kind", errs, "full_two_way_chain");
                Str(ch, "chain_response", "phasor_convention", errs, "exp(-i*omega*t)");
                F = Nums(ch, "chain_response", "f_hz", errs);
                Re = Nums(ch, "chain_response", "re", errs);
                Im = Nums(ch, "chain_response", "im", errs);
                ChainFs = Num(ch, "chain_response", "fs_hz", errs, 0, true);
                object nt = UndtJson.Get(ch, "n_t");
                ChainNt = nt is int ? (int)nt : 0;
                if (ChainNt < 2) errs.Add("chain_response.n_t：要是 ≥ 2 的整数");
                Band = Nums(ch, "chain_response", "band_hz", errs, 2);
                Delay = Num(ch, "chain_response", "interp_delay_s", errs);
                Num(ch, "chain_response", "reference_time_s", errs);
                ChainStatus = Str(ch, "chain_response", "status", errs, Statuses);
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

            var mb = Group(d, "material_background", Required["material_background"], errs);
            if (mb != null)
            {
                Batch = UndtJson.Str(mb, "material_batch") ?? "";
                MbStatus = Str(mb, "material_background", "status", errs, Statuses);
                var modes = O(UndtJson.Get(mb, "modes"));
                if (modes == null || modes.Count == 0) errs.Add("material_background.modes：要按波型给衰减");
                else foreach (var kv in modes)
                {
                    string w = "material_background.modes." + kv.Key;
                    var m = Group(modes, kv.Key, new[] { "alpha_ref_np_per_m", "f_ref_hz", "n", "method", "reusable" }, errs);
                    if (m == null) continue;
                    if (kv.Key != "L" && kv.Key != "T") errs.Add(w + "：波型只能是 L / T");
                    var a = Param(m, w, "alpha_ref_np_per_m", errs);
                    var n = Param(m, w, "n", errs);
                    var ma = new ModeAtt { FRef = Num(m, w, "f_ref_hz", errs, 0, true), Method = Str(m, w, "method", errs, "handbook", "stepped_first_echo", "known_interface", "single_plate_multi_echo", "spectral_ratio", "amplitude_approx", "joint") };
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
                        if (nu == null || nu < 0 || nu > 4) errs.Add(w + " n：value_used 要在 0 ~ 4"); else ma.N = nu.Value;
                        if (ma.NStatus == "not_identified" && !(ne == null && nu == 2.0 && UndtJson.Str(n, "source") == "fixed_prior")) errs.Add(w + " n：not_identified 要 estimate = null、value_used = 2.0、source = fixed_prior");
                        if (ma.NStatus == "identified" && (ne == null || ne != nu)) errs.Add(w + " n：identified 要有 estimate 且 value_used = estimate");
                    }
                    Modes[kv.Key] = ma;
                }
                var e = Group(mb, "eta_eff_per_m", new[] { "estimate", "value_used", "source", "status", "sigma", "ci", "upper", "binding" }, errs);
                if (e != null)
                {
                    EtaStatus = Str(e, "material_background.eta_eff_per_m", "status", errs, Statuses);
                    Str(e, "material_background.eta_eff_per_m", "source", errs, "fit", "none");
                    double? est = DN(UndtJson.Get(e, "estimate"));
                    EtaUsed = DN(UndtJson.Get(e, "value_used"));
                    EtaUpper = DN(UndtJson.Get(e, "upper"));
                    object[] ci = A(UndtJson.Get(e, "ci"));
                    EtaCi = ci == null ? null : ci.Select(D).ToArray();
                    if (EtaUsed < 0) errs.Add("η_eff：value_used 不能为负");
                    if (EtaStatus == "identified" && est == null) errs.Add("η_eff：identified 却没有点估计");
                    if (EtaStatus == "below_detection" && (EtaUpper == null || est != null)) errs.Add("η_eff：below_detection 要给上界、不给点估计");
                    if (EtaStatus == "clutter_contaminated" && (est != null || EtaUpper != null)) errs.Add("η_eff：clutter_contaminated 不报晶粒点估计也不报上界");
                    var b = Group(e, "binding", new[] { "material_batch", "mode", "f_ref_hz", "band_hz", "operator" }, errs, null, false);
                    if (b != null) { EtaMode = UndtJson.Str(b, "mode"); EtaView = UndtJson.Str(UndtJson.Get(b, "operator"), "view") ?? ""; }
                }
                var nz = Group(mb, "noise_rms_rf_equiv", new[] { "value", "unit", "operator", "roi_m", "status" }, errs, null, false);
                if (nz != null)
                {
                    NoiseRms = DN(UndtJson.Get(nz, "value"));
                    NoiseUnit = UndtJson.Str(nz, "unit") ?? "";
                    NoiseStatus = Str(nz, "material_background.noise_rms_rf_equiv", "status", errs, Statuses);
                    if (NoiseRms < 0 || NoiseRms != null && !WeldSetup.Finite(NoiseRms.Value)) errs.Add("noise_rms_rf_equiv：value 要是 ≥ 0 的有限数或 null");
                }
                Group(mb, "p_rand_img_single", new[] { "value", "unit", "operator", "roi_m", "status" }, errs, null, false);
            }

            var ar = Group(d, "amplitude_reference", Required["amplitude_reference"], errs);
            if (ar != null)
            {
                Str(ar, "amplitude_reference", "unit", errs, "adc_count_at_ref_gain");
                RefId = Str(ar, "amplitude_reference", "reference_id", errs);
                Amplitude = Num(ar, "amplitude_reference", "amplitude", errs, 0, true);
                var rd = Group(ar, "reading", new[] { "operator", "view", "box_m", "step_m" }, errs, null, false);
                if (rd != null) { ReadingOperator = UndtJson.Str(rd, "operator") ?? ""; ReadingView = UndtJson.Str(rd, "view") ?? ""; }
                object fsh = UndtJson.Get(ar, "fsh_mapping");
                if (fsh != null && O(fsh) == null) errs.Add("amplitude_reference.fsh_mapping：要是对象或 null");
                HasFsh = fsh != null;
                RefStatus = Str(ar, "amplitude_reference", "status", errs, Statuses);
            }

            var se = Group(d, "scope_evidence", Required["scope_evidence"], errs);
            if (se != null)
            {
                ScopeMode = Str(se, "scope_evidence", "mode", errs, "L", "T");
                ScopeBand = Nums(se, "scope_evidence", "band_hz", errs, 2);
                PathM = Nums(se, "scope_evidence", "path_m", errs, 2);
                AnglesDeg = Nums(se, "scope_evidence", "angles_deg", errs, 2);
                if (PathM.Length == 2 && !(PathM[0] >= 0 && PathM[0] <= PathM[1])) errs.Add("scope_evidence.path_m：要 0 ≤ 下限 ≤ 上限");
                if (AnglesDeg.Length == 2 && !(AnglesDeg[0] <= AnglesDeg[1])) errs.Add("scope_evidence.angles_deg：下限要 ≤ 上限");
                object[] ft = A(UndtJson.Get(se, "flaw_types"));
                FlawTypes = ft == null ? new string[0] : ft.OfType<string>().ToArray();
                if (ft == null || FlawTypes.Length != ft.Length) errs.Add("scope_evidence.flaw_types：要是字符串数组");
                var im = Group(se, "imaging", new[] { "kind", "view" }, errs, null, false);
                if (im != null) { ImagingKind = UndtJson.Str(im, "kind") ?? ""; ImagingView = UndtJson.Str(im, "view") ?? ""; }
                Interval = UndtJson.Str(se, "interval_type") ?? "";
                foreach (string k in new[] { "manifest_sha256", "snapshot_sha256" })
                {
                    string h = UndtJson.Str(se, k);
                    if (h == null || h.Length != 64 || h.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))) errs.Add("scope_evidence." + k + "：要是 64 位小写十六进制 SHA-256");
                }
                string st = Str(se, "scope_evidence", "status", errs, release);
                foreach (object o in A(UndtJson.Get(se, "results")) ?? new object[0])
                {
                    var r = O(o);
                    if (r == null) { errs.Add("scope_evidence.results：每项要是对象"); continue; }
                    foreach (string k in new[] { "observation_id", "quantity", "measured", "predicted", "baseline", "error_db", "baseline_error_db", "tolerance_db", "passed" })
                        if (!r.ContainsKey(k)) errs.Add("scope_evidence.results." + k + "：缺字段");
                    object pass = UndtJson.Get(r, "passed");
                    Results.Add(new Result
                    {
                        Id = UndtJson.Str(r, "observation_id") ?? "", Quantity = Str(r, "scope_evidence.results", "quantity", errs, "hole_amplitude", "background_power", "snr"),
                        Measured = DN(UndtJson.Get(r, "measured")), Predicted = DN(UndtJson.Get(r, "predicted")), Tolerance = DN(UndtJson.Get(r, "tolerance_db")),
                        Error = UndtJson.Num(r, "error_db", double.NaN), BaselineError = UndtJson.Num(r, "baseline_error_db", double.NaN), Passed = pass is bool ? (bool?)(bool)pass : null,
                    });
                }
                if (Release != null && st != null && st != Release) errs.Add("scope_evidence.status 与 identity.status 不一致");
                var main = Results.Where(r => r.Quantity != "snr").ToList();
                if (Release == "validated" && !(main.Count > 0 && main.All(r => r.Passed == true))) errs.Add("validated 要有盲测结果且全部在门限里");
            }
        }

        static Dictionary<string, object> Param(Dictionary<string, object> m, string where, string key, List<string> errs)
        {
            var p = Group(m, key, new[] { "estimate", "value_used", "source", "status", "sigma" }, errs, null, false);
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
            return diff == null ? null : new Problem(B, -1, "探头和标定档案不一致（" + diff + "）：换回档案的探头，或「标定 ▾」导入匹配的档案 / 解除标定回名义仿真");
        }

        static string Mm(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture).Replace('-', '−'); }

        /// <summary>mode：sscan / tfm / multiview_tfm / beam_field。工程没绑档案返回 null。</summary>
        public static CalibrationState Resolve(WeldSetup s, string mode)
        {
            CalibrationProfile p = s.Cal;
            if (p == null && s.CalError == null) return null;
            var c = new CalibrationState { Profile = p, Block = Block(s) };
            if (p == null) return c;
            Action<int, string, int, int> note = (lv, text, st, fl) => c.Notes.Add(new CalNote { Level = lv, Text = text, Stage = st, Flaw = fl });
            if (p.Release != "validated") note(1, "研究用档案：首轮留出盲测没有全部通过（或没做），读数只作研究参考", -1, -1);

            // ---- 发给内核的有效参数：标定采样率；各波型衰减（Np/m → dB/mm，内核只有一个 f_ref、一个 n：按主波型的，另一波型的 α 折到同一 f_ref）；连续 η_eff；噪底 ----
            c.Fs = p.ChainFs;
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
            string types = string.Join("、", p.FlawTypes.Select(TypeName));
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                if (!f.InSection(s.Y)) continue;
                if (!p.FlawTypes.Contains(f.Type))
                {
                    c.Extrapolated = true;
                    note(1, "外推：" + f.Id + " 是" + f.KindName + "，不在档案验证的缺陷类型（" + types + "）里", WeldSetup.StageFlaws, k);
                }
                double[] pa = PathAngle(s, f.X, f.Z);
                if (pa[0] < p.PathM[0] * 1e3 - 1e-6 || pa[0] > p.PathM[1] * 1e3 + 1e-6)
                {
                    c.Extrapolated = true;
                    note(1, "外推：" + f.Id + " 往返声程 " + Mm(Math.Round(pa[0], 1)) + " mm 超出验证范围 " + Mm(p.PathM[0] * 1e3) + " ~ " + Mm(p.PathM[1] * 1e3) + " mm", WeldSetup.StageFlaws, k);
                }
                if (pa[1] < p.AnglesDeg[0] - 1e-6 || pa[1] > p.AnglesDeg[1] + 1e-6)
                {
                    c.Extrapolated = true;
                    note(1, "外推：" + f.Id + " 折射角 " + Mm(Math.Round(pa[1], 1)) + "° 超出验证范围 " + Mm(p.AnglesDeg[0]) + "° ~ " + Mm(p.AnglesDeg[1]) + "°", WeldSetup.StageFlaws, k);
                }
            }
            // shortcut: 档案的 scope 没有孔径字段，换孔径查不出来；Python publish 写进孔径范围后在这里加一条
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
            if (p.EtaUsed == null) note(0, "η_eff " + p.EtaStatus + (p.EtaUpper != null ? "（上界 " + Mm(p.EtaUpper.Value) + " /m）" : "") + "：仿真不加晶粒散斑", WeldSetup.StageEnv, -1);
            if (p.NoiseRms == null) note(0, "档案没辨识出噪底（" + p.NoiseStatus + "）：不加电子噪声", WeldSetup.StageEnv, -1);
            if (p.BadChannels > 0) note(0, "档案的通道掩码有 " + p.BadChannels + " 个坏收发对，仿真没有屏蔽", WeldSetup.StageProbe, -1);
            return c;
        }

        static string TypeName(string t)
        {
            int k = Array.IndexOf(WeldFlaw.Kinds, t);
            return t == "backwall" ? "底面" : k >= 0 ? WeldFlaw.KindNames[k] : t;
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
