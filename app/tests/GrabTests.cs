// bin\TpacGrab.exe 的进程级测试（全部 --mock，走它的 stdio 协议）：延迟开窗、设置文件强制项（离线）、存盘（.npy / .txt 头 / 记录片段 / SHA-256）、
// 削波只按门内判、三档 6 dB 增益线性、延迟窗对时、帧间差分噪底、PRF 减半查鬼波、出错不退进程、关 stdin 后自己退出、没有 SDK 时非 mock 报清楚的错。
// --mock 的确定性部分调 TpacGrab.exe 旁边的 undt.dll（要有 ABI 4 标定入口）；没有时那几项打印 SKIP 并通过（同 UndtTests 的约定）。
//   build.bat grab，再 build.bat test GrabTests
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

static class GrabTests
{
    static int fails;
    static void Check(bool ok, string what) { if (!ok) { Console.WriteLine("FAIL: " + what); fails++; } }
    static readonly string Bin = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
    static readonly string Exe = Path.Combine(Bin, "TpacGrab.exe");
    static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    const double Fs = 50e6, Cl = 5900;

    static Process serve;

    static Process Start(string args, bool noSdk = false)
    {
        var psi = new ProcessStartInfo(Exe, args) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        if (noSdk) psi.EnvironmentVariables["UNDT_TPAC_SDK"] = Path.Combine(Path.GetTempPath(), "undt_no_such_sdk");   // 这台机器有没有 ext\tpac 都走「没有 SDK」
        Process p = Process.Start(psi);
        p.ErrorDataReceived += (s, e) => { };     // stderr 是诊断日志：读掉，不让管道写满
        p.BeginErrorReadLine();
        return p;
    }

    static Dictionary<string, object> D(params object[] kv)
    {
        var d = new Dictionary<string, object>();
        for (int i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
        return d;
    }

    static Dictionary<string, object> Rq(Dictionary<string, object> q)
    {
        serve.StandardInput.WriteLine(Js.Serialize(q));
        serve.StandardInput.Flush();
        string line = serve.StandardOutput.ReadLine();
        if (line == null) throw new IOException("TpacGrab 没有回应（进程退出了）");
        return (Dictionary<string, object>)Js.DeserializeObject(line);
    }

    static bool Ok(Dictionary<string, object> r) { return (bool)r["ok"]; }
    static double N(object d, string k) { return Convert.ToDouble(((Dictionary<string, object>)d)[k], CultureInfo.InvariantCulture); }
    static object O(object d, string k) { return ((Dictionary<string, object>)d)[k]; }

    // 测试场景：一种材料、一块 70 mm 厚的试块，50 mm 深 Φ3 平底孔 + 65 mm 深 Φ15 台阶面 + 底面；没有散斑、没有耦合起伏（比值、时刻都是确定的）
    static Dictionary<string, object> Scene(double gainStepErr = 0, int timingErr = 0, bool ghost = false)
    {
        return D("cmd", "scene",
            "truth", D("f0_scale", 0.93, "bw", 0.6, "delay_s", 3e-7, "ripple", 0.2, "counts_per_unit", 3e6, "noise_input_rms", 0.03, "adc_noise_rms", 0.4,
                       "coupling_sd_db", 0.0, "gain_step_error_db", gainStepErr, "timing_error_samples", timingErr, "ghost", ghost, "seed", 7),
            "materials", D("A", D("rho", 7850, "cl", Cl, "ct", 3230, "att_l", 0.02, "att_t", 0, "f_ref", 5e6, "att_n", 2, "eta", 0)),
            "specimens", D("blk", D("material", "A", "thickness_m", 0.07, "backwall", true, "sidewall_e_m", null,
                                    "flaws", new object[] { D("kind", "fbh", "x_m", 0, "z_m", 0.05, "diameter_m", 0.003), D("kind", "fbh", "x_m", 0, "z_m", 0.065, "diameter_m", 0.015) })));
    }

    static readonly double TFbh = 2 * 0.05 / Cl + 3e-7;      // 平底孔回波时刻（含真谱的整体延时）
    static readonly object[] Gate = { TFbh - 1.2e-6, TFbh + 1.6e-6 };

    static Dictionary<string, object> Shot(string cmd, double gain, double start = 0, double range = 40e-6)
    {
        return D("cmd", cmd, "gain_analog_db", gain, "start_s", start, "range_s", range, "gate_s", Gate, "mock", D("specimen", "blk", "mount", 1));
    }

    static int Main()
    {
        if (!File.Exists(Exe)) { Console.WriteLine("FAILED: 没有 " + Exe + "（先 build.bat grab）"); return 2; }
        Offline();
        NoSdk();
        serve = Start("--mock serve");
        try
        {
            Dictionary<string, object> r = Rq(D("cmd", "status"));
            if (!Ok(r) && ((string)r["error"]).Contains("undt.dll"))
                Console.WriteLine("SKIP: " + r["error"]);
            else
            {
                Protocol();
                Files();
                Linearity();
                Timing();
                Noise();
                Ghost();
                Errors();
            }
            ExitOnEof();
        }
        finally { if (!serve.HasExited) serve.Kill(); }
        Console.WriteLine(fails == 0 ? "GRAB TESTS PASSED" : fails + " FAILED");
        return fails == 0 ? 0 : 1;
    }

    // ---- 离线：设置文件的强制项（反射调 TpacGrab.exe 里的 PwSetup）、一次性模式的 window ----
    static void Offline()
    {
        Assembly a = Assembly.LoadFrom(Exe);
        Type t = a.GetType("TpacGrab.PwSetup", true);
        object s = Activator.CreateInstance(t);
        Action<string, object> set = (k, v) => t.GetField(k).SetValue(s, v);
        set("Elements", 16); set("ElementOffset", 24); set("PointFactor", 2); set("Start", 68e-6); set("Range", 81e-6); set("GainAnalog", 37.5);
        string text = (string)t.GetMethod("Text").Invoke(s, null);
        string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
        Check(lines.Contains("CycleCount=16") && lines.Contains("EnableFMC=1"), "设置文件：16 个阵元各发一次、FMC 开");
        Check(lines.Count(l => l == "Rectification=Signed") == 16 && lines.Count(l => l == "GateCount=0") == 16 && lines.Count(l => l == "CompressionType=Decimation") == 16, "设置文件：每个 cycle 原始 RF（Signed、Decimation）、不设闸门");
        Check(lines.Count(l => l == "PointFactor=4") == 16, "设置文件：25 MHz 写 PointFactor=4（设备时钟 100 MHz）");
        Check(lines.Count(l => l == "Start=68.000000 us") == 16 && lines.Count(l => l == "Range=81.000000 us") == 16 && lines.Count(l => l == "GainAnalog=37.500000 dB") == 16, "设置文件：延迟窗和增益写进每个 cycle");
        Check(!text.Contains("DAC") && !text.Contains("Average") && !text.Contains("FMCElementStart"), "设置文件：不写 DAC / TGC、平均；按 cycle 收时不写 FMCElementStart");
        // 第 c 个 cycle 只发子孔径的第 c 个阵元（探头上的 24 + c 号），收整个子孔径 24–39
        for (int c = 0; c < 16; c += 5)
        {
            int p = Array.IndexOf(lines, "[Cycle:" + c + "\\Pulser]"), q = Array.IndexOf(lines, "[Cycle:" + c + "\\Receiver]");
            Check(p > 0 && lines[p + 2] == "Element.count=1" && lines[p + 3] == "Element_0=" + (24 + c) && lines[p + 5] == "Delay_0=0.000000 us", "设置文件：cycle " + c + " 单阵元发射、延时 0");
            Check(q > 0 && lines[q + 2] == "Element.count=16" && lines[q + 3] == "Element_0=24;25;26;27;28;29;30;31" && lines[q + 4] == "Element_8=32;33;34;35;36;37;38;39", "设置文件：cycle " + c + " 收整个子孔径");
        }

        // 一次性模式：请求从 @文件 读，打印一行，退出码 0
        string f = Path.Combine(Path.GetTempPath(), "undt_grab_rq.json");
        File.WriteAllText(f, "{\"t_s\": [100e-6, 150e-6]}");
        Process w = Start("--mock window --json \"@" + f + "\"");
        var r = (Dictionary<string, object>)Js.DeserializeObject(w.StandardOutput.ReadToEnd());
        w.WaitForExit();
        File.Delete(f);
        // 4095 点 @ 50 MHz（81.88 µs）：[100, 150] µs 前后各留 4 µs 装得下，起点 96 µs
        Check(w.ExitCode == 0 && Ok(r) && (bool)r["fits"] && Math.Abs(N(r, "start_s") - 96e-6) < 1e-12 && Math.Abs(N(r, "range_s") - 58e-6) < 1e-12 && (int)r["points"] == 2901 && (int)r["suggest_point_factor"] == 1,
            "window：[100, 150] µs 装得下，起点 96 µs、58 µs、2901 点");
    }

    // 非 mock、没有 SDK：一行 ok:false + 清楚的原因，退出码 1，不崩
    static void NoSdk()
    {
        Process p = Start("status", true);
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        var r = Js.DeserializeObject(o) as Dictionary<string, object>;
        Check(p.ExitCode == 1 && r != null && !Ok(r) && ((string)r["error"]).Contains("SDK") && ((string)r["error"]).Contains("--mock"), "没有 SDK 时非 mock：ok:false、说明要 ext\\tpac 或 --mock、退出码 1（实际 " + p.ExitCode + "：" + o.Trim() + "）");
    }

    static void Protocol()
    {
        Dictionary<string, object> r = Rq(D("cmd", "status"));
        Check(Ok(r) && (bool)r["connected"] && !(bool)r["configured"] && (bool)r["simulated"] && r["checks"] == null, "status：没配置时 configured = false、没有 checks");
        Check(!Ok(Rq(Shot("preview", 30))), "没 configure 不能采");
        r = Rq(D("cmd", "connect", "address", "ignored", "hardware", "OEMPAmini"));
        Check(Ok(r) && (int)r["max_points"] == 4095 && N(r, "fs_max_hz") == 50e6 && (bool)r["simulated"], "connect（mock）：设备信息、4095 点、50 MHz");
        Check(!Ok(Rq(D("cmd", "configure", "probe", D("n_el", 16, "pitch", 6e-4, "width", 5e-4, "f0", 5e6, "bw", 0.7), "point_factor", 3))), "configure：point_factor 只能 1 / 2");
        r = Rq(D("cmd", "configure", "probe", D("n_el", 16, "pitch", 6e-4, "width", 5e-4, "f0", 5e6, "bw", 0.7, "elevation", 0.01, "first_element", 0), "point_factor", 1));
        Check(Ok(r) && N(r, "fs_hz") == Fs && (int)r["tx_count"] == 1 && (string)r["mode"] == "ctfm" && Math.Abs(N(r, "pulse_width_s") - 1e-7) < 1e-15, "configure：回显并锁定（CTFM、单阵元发射、50 MHz、默认半周期脉宽）");
        r = Rq(D("cmd", "status"));
        var checks = (Dictionary<string, object>)r["checks"];
        Check(Ok(r) && (bool)r["configured"] && new[] { "tgc_off", "averaging_off", "raw_rf", "ctfm_tx1" }.All(k => (bool)O(checks[k], "ok") && O(checks[k], "source") != null) && (int)O(O(r["locked"], "probe"), "n_el") == 16,
            "status：四项检查都带 ok 和 source，locked 是锁定的参数");
        // 延迟开窗
        r = Rq(D("cmd", "window", "t_s", new object[] { 0, 160e-6 }));
        Check(Ok(r) && !(bool)r["fits"] && (int)r["suggest_point_factor"] == 2 && N(r, "start_s") == 0 && (int)r["points"] == 4095, "window：[0, 160] µs 在 50 MHz 装不下，建议 point_factor 2");
        r = Rq(D("cmd", "window", "t_s", new object[] { 0, 400e-6 }));
        Check(Ok(r) && !(bool)r["fits"] && r["suggest_point_factor"] == null, "window：25 MHz 也装不下时不给建议（要分窗）");
        r = Rq(D("cmd", "window", "t_s", new object[] { 10e-6, 90e-6 }));
        Check(Ok(r) && (bool)r["fits"] && N(r, "start_s") > 6e-6 && N(r, "start_s") <= 10e-6 && N(r, "start_s") + N(r, "range_s") >= 90e-6 - 1e-12, "window：留了前余量装不下时起点往后挪到刚好装下");
        r = Rq(D("cmd", "window", "t_s", new object[] { 135e-6, 147e-6 }, "margin_s", 2e-6));
        Check(Ok(r) && Math.Abs(N(r, "start_s") * Fs - Math.Round(N(r, "start_s") * Fs)) < 1e-6 && Math.Abs(N(r, "start_s") - 133e-6) < 1e-12 && (int)r["points"] == 801, "window：起点落在采样格上，前后各留 margin_s");
        Check(Ok(Rq(Scene())), "scene：换成测试场景");
        Check(!Ok(Rq(D("cmd", "scene", "truth", D("f0_scale", 1)))), "scene：不完整的场景拒收");
    }

    // grab 8 帧：文件、头、记录片段一致；40 dB 下门外的台阶面 / 底面削波、门内的平底孔不削波 → clip_gate = 0、clip_any > 0
    static void Files()
    {
        string dir = Path.Combine(Path.GetTempPath(), "undt_grab_test_" + Process.GetCurrentProcess().Id);
        try
        {
            Dictionary<string, object> q = Shot("grab", 40);
            q["frames"] = 8; q["dir"] = dir; q["name"] = "blk_fbh_40dB";
            Dictionary<string, object> r = Rq(q);
            Check(Ok(r), "grab：" + (Ok(r) ? "" : (string)r["error"]));
            if (!Ok(r)) return;
            object[] recs = (object[])r["records"];
            var m = (Dictionary<string, object>)r["metrics"];
            Check(recs.Length == 8 && Directory.GetFiles(dir, "*.npy").Length == 8 && Directory.GetFiles(dir, "*.txt").Length == 8, "grab：8 帧各一个 .npy + .txt");
            int points = (int)Math.Round(40e-6 * Fs) + 1;
            for (int k = 0; k < recs.Length; k += 7)
            {
                string name = (string)O(recs[k], "path"), path = Path.Combine(dir, name);
                Check(name == "blk_fbh_40dB_00" + k + ".npy" && File.Exists(path), "grab：文件名 <name>_<三位帧号>.npy，path 相对 dir");
                byte[] b = File.ReadAllBytes(path);
                int hl = BitConverter.ToUInt16(b, 8);
                string head = Encoding.ASCII.GetString(b, 10, hl);
                Check(b[0] == 0x93 && Encoding.ASCII.GetString(b, 1, 5) == "NUMPY" && (10 + hl) % 64 == 0 && head.Contains("'descr': '<i2'") && head.Contains("'fortran_order': False") && head.Contains("'shape': (16, 16, " + points + ")"), ".npy 头：int16、C 序、(16, 16, " + points + ")");
                Check(b.Length == 10 + hl + 2 * 16 * 16 * points, ".npy 大小 = 头 + 2 字节 × 16 × 16 × 点数");
                using (var h = SHA256.Create()) Check(string.Concat(h.ComputeHash(b).Select(x => x.ToString("x2"))) == (string)O(recs[k], "sha256"), "记录的 sha256 = 文件的");
                Dictionary<string, string> t = File.ReadAllLines(Path.ChangeExtension(path, ".txt")).Where(l => !l.StartsWith("#") && l.Contains("=")).ToDictionary(l => l.Substring(0, l.IndexOf('=')), l => l.Substring(l.IndexOf('=') + 1));
                Func<string, double> num = key => double.Parse(t[key], CultureInfo.InvariantCulture);
                Check(t["dtype"] == "int16" && t["rx"] == "16" && t["angles"] == "16" && t["samples"] == points.ToString() && t["fmc"] == "1" && t["mode"] == "ctfm" && t["tx_first"] == "0" && t["tx_count"] == "1" && t["tfm_step"] == "1"
                      && t["simulated"] == "1" && t["element_offset"] == "0" && t["time_zero_s"] == "0" && t["data"] == name, ".txt 头：形状、单阵元全矩阵、模拟数据标记");
                Check(num("fs_hz") == N(recs[k], "fs_hz") && num("fs_hz") == Fs && num("t0_s") == N(recs[k], "t_first_sample_s") && num("gain_analog_db") == 40 && num("gain_analog_db") == N(O(recs[k], "gain_analog_db"), "value_db"),
                    ".txt 头与记录片段：采样率、首样本时刻（t_first_sample_s = t0_s）、增益逐位相同");
                Check((string)O(recs[k], "format") == "pastudio_npy" && (int)O(O(recs[k], "encoding"), "effective_bits") == 14 && !(bool)O(recs[k], "tcg_on_rf") && (string)O(O(recs[k], "tx_rx_map"), "kind") == "ctfm_single_element"
                      && (string)O(O(recs[k], "gain_analog_db"), "source") == "file_header" && (int)O(O(recs[k], "averaging"), "count") == 1, "记录片段：契约字段（格式、14 位、不开 TCG、单阵元发射、增益来源、不平均）");
            }
            double peak = N(m, "peak_gate");
            Check(N(m, "clip_gate") == 0 && N(m, "clip_any") > 0, "削波只按门内判：门外的台阶面 / 底面削波（clip_any " + N(m, "clip_any").ToString("0.####") + "），门内 clip_gate = 0");
            Check(peak > 0.2 * 8192 && peak < 0.8 * 8192 && N(r, "full_scale") == 8192, "门内峰值在满刻度的 20–80 %（" + peak.ToString("0") + " / 8192）");
            Check(N(m, "snr_gate_db") > 40 && N(m, "frame_corr_min") > 0.99 && N(m, "jitter_samples") < 0.1, "原地重复帧：信噪比、帧间相关、抖动（" + N(m, "snr_gate_db").ToString("0.0") + " dB、" + N(m, "frame_corr_min").ToString("0.0000") + "、" + N(m, "jitter_samples").ToString("0.000") + " 采样）");
            Check(((object[])r["ascan"]).Length == points && N(r, "t0_s") == 0 && N(r, "dt_s") == 1 / Fs, "grab 回平均帧的 A 扫（整个窗）");
            // import：把刚才存的 8 帧当成已有文件导入（向导的「导入文件夹」）——同样的记录、同样的门内指标；数据逐字节相同（sha256 不变）
            var files = recs.Select(o => (object)Path.Combine(dir, (string)O(o, "path"))).ToArray();
            Dictionary<string, object> im = Rq(D("cmd", "import", "files", files, "dir", Path.Combine(dir, "imp"), "name", "again", "gate_s", q["gate_s"]));
            Check(Ok(im), "import：" + (Ok(im) ? "" : (string)im["error"]));
            if (Ok(im))
            {
                object[] ir = (object[])im["records"];
                var mm = (Dictionary<string, object>)im["metrics"];
                Check(ir.Length == 8 && Enumerable.Range(0, 8).All(k => (string)O(ir[k], "sha256") == (string)O(recs[k], "sha256") && (string)O(ir[k], "path") == "again_00" + k + ".npy"
                    && N(ir[k], "t_first_sample_s") == N(recs[k], "t_first_sample_s") && (string)O(O(ir[k], "gain_analog_db"), "source") == "file_header"), "import：记录与原采集一致（数据、窗起点、增益来源）");
                Check(N(mm, "peak_gate") == N(m, "peak_gate") && N(mm, "clip_gate") == 0 && Math.Abs(N(mm, "noise_rms") / N(m, "noise_rms") - 1) < 1e-9, "import：门内指标与 grab 相同");
                // 文件头没记增益（PaStudio 的单帧导出）：必须在请求里给，记录里标 operator_log，不冒充文件头
                string bare = Path.Combine(dir, "bare.npy");
                File.Copy((string)files[0], bare);
                File.WriteAllLines(Path.ChangeExtension(bare, ".txt"), File.ReadAllLines(Path.ChangeExtension((string)files[0], ".txt")).Where(l => !l.StartsWith("gain_")));
                Check(!Ok(Rq(D("cmd", "import", "files", new object[] { bare }, "dir", Path.Combine(dir, "imp"), "name", "bare"))), "import：文件头没增益、请求也没给 → 拒收");
                Dictionary<string, object> ib = Rq(D("cmd", "import", "files", new object[] { bare }, "dir", Path.Combine(dir, "imp"), "name", "bare", "gain_analog_db", 40));
                Check(Ok(ib) && (string)O(O(((object[])ib["records"])[0], "gain_analog_db"), "source") == "operator_log" && N(O(((object[])ib["records"])[0], "gain_analog_db"), "value_db") == 40, "import：请求给的增益标 operator_log");
                Check(!Ok(Rq(D("cmd", "import", "files", new object[] { Path.Combine(dir, "nope.npy") }, "dir", dir, "name", "x"))), "import：文件不存在报错");
            }
            // 门内也削波时要报出来
            q = Shot("preview", 62);
            r = Rq(q);
            Check(Ok(r) && N(r, "clip_gate") > 0, "增益加到门内也削波：clip_gate > 0");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    static double GatePeak(double gain, double start = 0, double range = 40e-6)
    {
        Dictionary<string, object> r = Rq(Shot("preview", gain, start, range));
        if (!Ok(r)) { Check(false, "preview：" + r["error"]); return double.NaN; }
        return N(r, "peak_gate");
    }

    // 三档各差 6 dB：门内峰值比 6.0 ± 0.5 dB；增益步进有 1.5 dB 误差的场景明显偏出
    static void Linearity()
    {
        double a = GatePeak(28), b = GatePeak(34), c = GatePeak(40);
        double s1 = 20 * Math.Log10(b / a), s2 = 20 * Math.Log10(c / b);
        Check(Math.Abs(s1 - 6) < 0.5 && Math.Abs(s2 - 6) < 0.5, "增益线性：三档 6 dB 步进的门内峰值比 " + s1.ToString("0.00") + "、" + s2.ToString("0.00") + " dB");
        Rq(Scene(1.5));
        a = GatePeak(22); b = GatePeak(28);
        Check(Math.Abs(20 * Math.Log10(b / a) - 7.5) < 0.5, "增益步进误差 1.5 dB 的场景：比值 " + (20 * Math.Log10(b / a)).ToString("0.00") + " dB，明显偏出 6.0 ± 0.5");
        Rq(Scene());
    }

    // 门内 |A 扫| 最大处的绝对时刻（s）
    static double PeakTime(double start, double range)
    {
        Dictionary<string, object> r = Rq(Shot("preview", 40, start, range));
        if (!Ok(r)) { Check(false, "preview：" + r["error"]); return double.NaN; }
        double t0 = N(r, "t0_s"), dt = N(r, "dt_s");
        int[] x = ((object[])r["ascan"]).Select(v => Convert.ToInt32(v)).ToArray();
        int k0 = (int)Math.Ceiling(((double)Gate[0] - t0) / dt), k1 = (int)Math.Floor(((double)Gate[1] - t0) / dt), best = k0;
        for (int k = k0; k <= k1; k++) if (Math.Abs(x[k]) > Math.Abs(x[best])) best = k;
        return t0 + best * dt;
    }

    // Start = 0 与 Start = 10 µs：同一回波的绝对时刻差 ≤ 1 采样；对时偏 3 个采样的场景查得出来
    static void Timing()
    {
        double t0 = PeakTime(0, 40e-6), t1 = PeakTime(10e-6, 30e-6);
        Check(Math.Abs(t1 - t0) * Fs <= 1 && Math.Abs(t0 - TFbh) < 0.3e-6, "延迟窗对时：Start 0 / 10 µs 的回波时刻差 " + ((t1 - t0) * Fs).ToString("0.##") + " 采样，回波在 " + (t0 * 1e6).ToString("0.00") + " µs（预计 " + (TFbh * 1e6).ToString("0.00") + "）");
        Rq(Scene(0, 3));
        double t2 = PeakTime(10e-6, 30e-6);
        Check(Math.Abs(Math.Abs(t2 - t0) * Fs - 3) < 0.01, "对时偏 3 采样的场景：差 " + ((t2 - t0) * Fs).ToString("0.##") + " 采样");
        Rq(Scene());
    }

    // 原地重复帧差分估的噪声 rms ≈ noise_input_rms·10^(G/20)（ADC 噪声、量化只占百分之一二）
    static void Noise()
    {
        string dir = Path.Combine(Path.GetTempPath(), "undt_grab_noise_" + Process.GetCurrentProcess().Id);
        try
        {
            Dictionary<string, object> q = Shot("grab", 46);
            q["frames"] = 16; q["dir"] = dir; q["name"] = "n";
            q["gate_s"] = new object[] { 4e-6, 12e-6 };     // 回波之前的一段：只有噪声
            Dictionary<string, object> r = Rq(q);
            double got = Ok(r) ? N(r["metrics"], "noise_rms") : double.NaN, want = 0.03 * Math.Pow(10, 46 / 20.0);
            Check(Math.Abs(got / want - 1) < 0.1, "帧间差分噪底 " + got.ToString("0.00") + " 计数，应为 " + want.ToString("0.00") + "（±10 %）");
            Check(Ok(r) && N(r["metrics"], "frame_corr_min") < 0.9, "只有噪声的门：帧间相关低");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    // 鬼波场景（上一次发射的回波晚 20 µs / PRF 倍数再出现）：PRF 减半（prf_scale = 0.5）后那个回波挪走，真回波不动
    static void Ghost()
    {
        Rq(Scene(0, 0, true));
        var peaks = new double[2, 2];
        for (int k = 0; k < 2; k++)
        {
            Dictionary<string, object> q = Shot("preview", 40, 0, 70e-6);
            q["prf_scale"] = k == 0 ? 1.0 : 0.5;
            Dictionary<string, object> r = Rq(q);
            if (!Ok(r)) { Check(false, "preview（鬼波）：" + r["error"]); return; }
            int[] x = ((object[])r["ascan"]).Select(v => Convert.ToInt32(v)).ToArray();
            for (int g = 0; g < 2; g++)
            {
                double t = TFbh + (g == 0 ? 0 : 20e-6);
                for (int i = (int)((t - 1e-6) * Fs); i < (int)((t + 1.5e-6) * Fs); i++) peaks[k, g] = Math.Max(peaks[k, g], Math.Abs(x[i]));
            }
        }
        Check(peaks[0, 1] > 0.05 * peaks[0, 0] && peaks[1, 1] < 0.2 * peaks[0, 1] && Math.Abs(peaks[1, 0] / peaks[0, 0] - 1) < 0.02,
            "鬼波：PRF 减半后晚 20 µs 的那个回波挪走（" + peaks[0, 1].ToString("0") + " → " + peaks[1, 1].ToString("0") + " 计数），真回波不动");
        Rq(Scene());
    }

    // 出错回一行 ok:false，进程不退、还能接着用
    static void Errors()
    {
        Dictionary<string, object> r = Rq(Shot("preview", 30, 0, 4095 / Fs));
        Check(!Ok(r) && ((string)r["error"]).Contains("4095"), "超过 4095 点：报错说明上限，不悄悄截短");
        Check(Ok(Rq(Shot("preview", 30, 0, 4094 / Fs))), "正好 4095 点能采");
        r = Rq(Shot("preview", 30, 30e-6, 20e-6));
        Check(!Ok(r) && ((string)r["error"]).Contains("门"), "时间门不在采集窗里：报错");
        Check(!Ok(Rq(D("cmd", "nonsense"))) && !Ok(Rq(D("x", 1))), "不认识的命令、没有 cmd：报错");
        serve.StandardInput.WriteLine("{not json");
        serve.StandardInput.Flush();
        Check(!Ok((Dictionary<string, object>)Js.DeserializeObject(serve.StandardOutput.ReadLine())), "请求不是 JSON：报错");
        Dictionary<string, object> q = Shot("grab", 30);
        q["dir"] = Path.GetTempPath(); q["name"] = "a\\b";
        Check(!Ok(Rq(q)), "grab 的 name 带路径分隔符：拒收");
        q = Shot("preview", 30);
        q["mock"] = D("specimen", "nope");
        Check(!Ok(Rq(q)), "场景里没有的试块：报错");
        Check(Ok(Rq(D("cmd", "status"))) && !serve.HasExited, "出错之后进程还在、还能用");
    }

    // 关 stdin（父进程退出时管道也是这样断的）：3 s 内自己退出，不留僵尸进程
    static void ExitOnEof()
    {
        serve.StandardInput.Close();
        bool exited = serve.WaitForExit(3000);
        Check(exited && serve.ExitCode == 0, "关 stdin 后 3 s 内退出（退出码 0）");
    }
}
