// bin\TpacGrab.exe 的进程级测试（全部 --mock，走它的 stdio 协议）：延迟开窗（含连接前、25 MHz）、设置文件强制项（离线）、存盘（.npy / .txt 头 / 记录片段 / SHA-256 / 批号）、
// 同名不覆盖、失败或取消的这一批删干净、门是闭区间（门外紧挨着的削波不算门内）、多个门、读回检查三态与 mismatch 拒采、取消（正在采的、排着的、不漏到之后的）、
// quit / EOF / --parent 退出、import 的 .npy 头 / mode / 增益来源 / effective_bits / source_*、换 25 MHz、削波只按门内判、三档 6 dB 增益线性、延迟窗对时、
// 帧间差分噪底、PRF 减半查鬼波、出错不退进程、没有 SDK 时非 mock 报清楚的错；
// 关发射没确认（stop 每次重试、拒采、空闲定时器重试）、增益逐 cycle 读回（量化记读回值、cycle 不一致拒采）、设置文件每次一个新名字读完删、
// 流式门内指标和原来的写法逐位对拍 + 大 grab 的峰值内存、import 的文件头没记 TCG / 平均时记成不知道、bit_size 总要查；
// CTFM（tx_plan，一组同时发）：设置文件、文件形状 / 头 / tx_rx_map、信号 = 单阵元行相加、噪声每次发射一份、导入、读回 tx_plan 拒采、换发法、不给 tx_plan 照旧。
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
using System.Threading;
using System.Web.Script.Serialization;

static class GrabTests
{
    static int fails;
    static void Check(bool ok, string what) { if (!ok) { Console.WriteLine("FAIL: " + what); fails++; } }
    static readonly string Bin = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
    static readonly string Exe = Path.Combine(Bin, "TpacGrab.exe");
    static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    static readonly string[] CheckKeys = { "tgc_off", "averaging_off", "raw_rf", "tx_plan", "rx_aperture", "window", "high_voltage_v", "gain" };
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

    static void Send(Process p, Dictionary<string, object> q)
    {
        p.StandardInput.WriteLine(Js.Serialize(q));
        p.StandardInput.Flush();
    }

    static Dictionary<string, object> Recv(Process p)
    {
        string line = p.StandardOutput.ReadLine();
        if (line == null) throw new IOException("TpacGrab 没有回应（进程退出了）");
        return (Dictionary<string, object>)Js.DeserializeObject(line);
    }

    static Dictionary<string, object> Rq(Dictionary<string, object> q, Process p = null)
    {
        Send(p ?? serve, q);
        return Recv(p ?? serve);
    }

    static bool Ok(Dictionary<string, object> r) { return (bool)r["ok"]; }
    static bool Cancelled(Dictionary<string, object> r) { return !Ok(r) && r.ContainsKey("cancelled") && (bool)r["cancelled"] && (string)r["error"] == "已取消"; }
    static double N(object d, string k) { return Convert.ToDouble(((Dictionary<string, object>)d)[k], CultureInfo.InvariantCulture); }
    static object O(object d, string k) { object v; return d is Dictionary<string, object> m && m.TryGetValue(k, out v) ? v : null; }
    static string Err(Dictionary<string, object> r) { return Ok(r) ? "" : (string)r["error"]; }
    static string Sha(string path) { using (var h = SHA256.Create()) return string.Concat(h.ComputeHash(File.ReadAllBytes(path)).Select(x => x.ToString("x2"))); }
    static string TempDir(string tag) { return Path.Combine(Path.GetTempPath(), "undt_grab_" + tag + "_" + Process.GetCurrentProcess().Id); }
    static void Clean(string dir) { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    static bool NoData(string dir) { return !Directory.Exists(dir) || Directory.GetFiles(dir).Length == 0; }

    // 等到 dir 里至少有 n 个 .npy（慢 grab 已经在写了），最多 5 s
    static int WaitFiles(string dir, int n)
    {
        for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < 5000; Thread.Sleep(20))
            if (Directory.Exists(dir) && Directory.GetFiles(dir, "*.npy").Length >= n) break;
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.npy").Length : 0;
    }

    static Dictionary<string, object> Probe(int pointFactor)
    {
        return D("cmd", "configure", "probe", D("n_el", 16, "pitch", 6e-4, "width", 5e-4, "f0", 5e6, "bw", 0.7, "elevation", 0.01, "first_element", 0), "point_factor", pointFactor);
    }

    // 测试场景：一种材料、一块 70 mm 厚的试块，50 mm 深 Φ3 平底孔 + 65 mm 深 Φ15 台阶面 + 底面；没有散斑、没有耦合起伏（比值、时刻都是确定的）
    static Dictionary<string, object> Scene(double gainStepErr = 0, int timingErr = 0, bool ghost = false, Dictionary<string, object> checks = null, Dictionary<string, object> device = null)
    {
        return D("cmd", "scene",
            "truth", D("f0_scale", 0.93, "bw", 0.6, "delay_s", 3e-7, "ripple", 0.2, "counts_per_unit", 3e6, "noise_input_rms", 0.03, "adc_noise_rms", 0.4,
                       "coupling_sd_db", 0.0, "gain_step_error_db", gainStepErr, "timing_error_samples", timingErr, "ghost", ghost, "seed", 7),
            "materials", D("A", D("rho", 7850, "cl", Cl, "ct", 3230, "att_l", 0.02, "att_t", 0, "f_ref", 5e6, "att_n", 2, "eta", 0)),
            "specimens", D("blk", D("material", "A", "thickness_m", 0.07, "backwall", true, "sidewall_e_m", null,
                                    "flaws", new object[] { D("kind", "fbh", "x_m", 0, "z_m", 0.05, "diameter_m", 0.003), D("kind", "fbh", "x_m", 0, "z_m", 0.065, "diameter_m", 0.015) })),
            "checks", checks, "device", device);
    }

    static readonly double TFbh = 2 * 0.05 / Cl + 3e-7;      // 平底孔回波时刻（含真谱的整体延时）
    static readonly object[] Gate = { TFbh - 1.2e-6, TFbh + 1.6e-6 };

    static Dictionary<string, object> Shot(string cmd, double gain, double start = 0, double range = 40e-6)
    {
        return D("cmd", cmd, "gain_analog_db", gain, "start_s", start, "range_s", range, "gate_s", Gate, "mock", D("specimen", "blk", "mount", 1));
    }

    // 慢 grab：mock 每帧 50 ms，200 帧（10 s）——测取消、quit、EOF、父进程没了
    static Dictionary<string, object> SlowGrab(string dir, string name, string batch = null)
    {
        Dictionary<string, object> q = Shot("grab", 40);
        q["frames"] = 200; q["dir"] = dir; q["name"] = name; q["batch"] = batch;
        q["mock"] = D("specimen", "blk", "mount", 1, "frame_time_s", 0.05);
        return q;
    }

    static void Time(string name, Action a)
    {
        var sw = Stopwatch.StartNew();
        a();
        Console.WriteLine("  " + name + " " + sw.ElapsedMilliseconds + " ms");
    }

    static int Main()
    {
        if (!File.Exists(Exe)) { Console.WriteLine("FAILED: 没有 " + Exe + "（先 build.bat grab）"); return 2; }
        var total = Stopwatch.StartNew();
        Time("Offline", Offline);
        Time("NoSdk", NoSdk);
        Time("BadParent", BadParent);
        serve = Start("--mock serve");
        bool mock = false;
        try
        {
            Dictionary<string, object> r = Rq(D("cmd", "status"));
            if (!Ok(r) && ((string)r["error"]).Contains("undt.dll"))
                Console.WriteLine("SKIP: " + r["error"]);
            else
            {
                mock = true;
                Time("Protocol", Protocol);
                Time("Files", Files);
                Time("Gates", Gates);
                Time("Streaming", Streaming);
                Time("Import", ImportChecks);
                Time("Ctfm", Ctfm);
                Time("Checks", Checks);
                Time("GainReadback", GainReadback);
                Time("Pulser", Pulser);
                Time("NoOverwrite", NoOverwrite);
                Time("Cancel", Cancel);
                Time("Reconfigure", Reconfigure);
                Time("Linearity", Linearity);
                Time("Timing", Timing);
                Time("Sum", Sum);
                Time("FieldNoise", FieldNoise);
                Time("Noise", Noise);
                Time("Ghost", Ghost);
                Time("Errors", Errors);
            }
            Time("ExitOnEof", () => ExitOnEof(mock));
        }
        finally { if (!serve.HasExited) serve.Kill(); }
        if (mock)
        {
            Time("Quit", Quit);
            Time("ParentGone", ParentGone);
            Time("Memory", Memory);
        }
        Console.WriteLine("  total " + total.ElapsedMilliseconds + " ms");
        Console.WriteLine(fails == 0 ? "GRAB TESTS PASSED" : fails + " FAILED");
        return fails == 0 ? 0 : 1;
    }

    // 一次性模式：请求从 @文件 读，打印一行
    static Dictionary<string, object> OneShot(string cmd, string json, out int exit)
    {
        string f = Path.Combine(Path.GetTempPath(), "undt_grab_rq_" + Process.GetCurrentProcess().Id + ".json");
        File.WriteAllText(f, json);
        try
        {
            Process w = Start("--mock " + cmd + " --json \"@" + f + "\"");
            var r = (Dictionary<string, object>)Js.DeserializeObject(w.StandardOutput.ReadToEnd());
            w.WaitForExit();
            exit = w.ExitCode;
            return r;
        }
        finally { File.Delete(f); }
    }

    // ---- 离线：设置文件的强制项（反射调 TpacGrab.exe 里的 PwSetup）、一次性模式的 window（连接前，没有采集源） ----
    static void Offline()
    {
        Assembly a = Assembly.LoadFrom(Exe);
        // 合成 A 扫的带通（2.25 MHz、70 %）：直流 500 + 0.2 MHz 的低频 400（各道都有、相加后不抵消的那种）滤掉，2.25 MHz 的 100 原样留下（中段，避开窗两头）
        MethodInfo band = a.GetType("TpacGrab.SumSpec", true).GetMethod("Band");
        Func<bool, double> mid = withTone =>
        {
            double[] mix = Enumerable.Range(0, 3000).Select(i => 500 + 400 * Math.Sin(2 * Math.PI * 0.2e6 * i * 20e-9) + (withTone ? 100 * Math.Sin(2 * Math.PI * 2.25e6 * i * 20e-9) : 0)).ToArray();
            return ((double[])band.Invoke(null, new object[] { mix, 20e-9, 2.25e6, 0.7 })).Skip(500).Take(2000).Max(Math.Abs);
        };
        double amp = mid(true), left = mid(false);
        Check(Math.Abs(amp - 100) < 10 && left < 10, "合成 A 扫带通：直流 500 + 0.2 MHz 400 只剩 " + left.ToString("0.0") + "（< 10），2.25 MHz 的 100 留下 " + amp.ToString("0.0"));
        // 改了增益 / 窗之后读回只抽查几个 cycle（Readback.Spot，真机 SdkSource 用；整份 256 个约 12.3 s）：抽头尾 + 中间；没抽到的不算读不回；抽到的不符照样 mismatch；说明写「抽查」
        Type rb = a.GetType("TpacGrab.Readback", true);
        var spot = (int[])rb.GetMethod("Spot").Invoke(null, new object[] { 256, 8 });
        Check(spot.Length == 8 && spot[0] == 0 && spot[7] == 255 && spot.Distinct().Count() == 8 && ((int[])rb.GetMethod("Spot").Invoke(null, new object[] { 5, 8 })).SequenceEqual(new[] { 0, 1, 2, 3, 4 }),
            "读回抽查：256 个 cycle 抽 8 个（含头尾）、5 个就全查：" + string.Join(",", spot));
        Func<int[], Func<int, bool?>, string[]> tri = (cs, ok) => { var x = new object[] { cs, 256, ok, null, 0 }; string st = (string)rb.GetMethod("Tri").Invoke(null, x); return new[] { st, (string)x[3], x[4].ToString() }; };
        string[] r1 = tri(spot, c => true), r2 = tri(spot, c => c == 255 ? false : (bool?)true), r3 = tri(Enumerable.Range(0, 256).ToArray(), c => c < 200 ? true : (bool?)null);
        Check(r1[0] == "confirmed" && r1[1].StartsWith("抽查 8 / 256") && r1[2] == "0", "抽到的都一致 = confirmed（没抽到的不算读不回），说明写抽查：" + r1[1]);
        Check(r2[0] == "mismatch" && r2[2] == "255", "抽到的最后一个 cycle 不符 = mismatch、点名它：" + r2[1]);
        Check(r3[0] == "unsupported" && r3[1].StartsWith("56 / 256"), "整份读时读不回的照旧 unsupported：" + r3[1]);
        var sg = (Dictionary<string, object>)rb.GetMethod("Gain").Invoke(null, new object[] { spot.Select(c => (double?)40.5).ToArray(), spot.Select(c => (double?)0.0).ToArray(), 40.3, 0.0, "readback", 256, null });
        Check((string)sg["state"] == "confirmed" && ((string)sg["note"]).StartsWith("抽查 8 / 256"), "增益抽查 8 个 cycle：confirmed，说明写抽查：" + sg["note"]);
        sg = (Dictionary<string, object>)rb.GetMethod("Gain").Invoke(null, new object[] { spot.Select(c => (double?)(c == 255 ? 41.0 : 40.0)).ToArray(), spot.Select(c => (double?)0.0).ToArray(), 40.0, 0.0, "readback", 256, spot });
        Check((string)sg["state"] == "mismatch" && ((string)sg["note"]).Contains("cycle 255 读回") && !((string)sg["note"]).Contains("cycle 7"), "增益抽查不符：报真的 cycle 号 255（以前报成抽到的第 7 个）：" + sg["note"]);
        // 合成 A 扫门里用到的是每一对「门 + 它挪的采样数」那一段：挪出原始门的外侧收发对削波也算门内削波（以前只查原始门，GPT 审查 2026-11-30）
        {
            Type gs = a.GetType("TpacGrab.GateStats", true), gf = a.GetType("TpacGrab.GrabFrame", true);
            object plane = a.GetType("TpacGrab.SumSpec", true).GetMethod("Parse").Invoke(null, new object[] { D("kind", "plane", "z_m", 0.01, "c_mps", 5900.0) });
            const int nn = 16, ns = 400;
            Func<object, Action<short[]>, double> clipGate2 = (spec, fill) =>
            {
                var data = new short[nn * nn * ns];
                fill(data);
                object f = Activator.CreateInstance(gf);
                foreach (var kv in new Dictionary<string, object> { { "N", nn }, { "Shots", nn }, { "Samples", ns }, { "T0", 0.0 }, { "Dt", 20e-9 }, { "Data", data } }) gf.GetField(kv.Key).SetValue(f, kv.Value);
                object st = Activator.CreateInstance(gs, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { new[] { new[] { 100 * 20e-9, 120 * 20e-9 } }, 0, spec, 0.8e-3, 2.25e6, 0.7 }, null);
                gs.GetMethod("Add").Invoke(st, new object[] { f, null });
                return Convert.ToDouble(((Dictionary<string, object>)gs.GetMethod("Metrics").Invoke(st, null))["clip_gate"]);
            };
            // 发 0 收 15（最远的一对，平面 10 mm、0.8 mm 间距挪 28 个采样）：原始门 [100, 120] 外，挪过的门 [128, 148] 里
            Func<object, double> clipGate = spec => clipGate2(spec, d => d[(15 * nn + 0) * ns + 135] = 8191);
            double withSum = clipGate(plane), raw = clipGate(null);
            Check(withSum > 0 && raw == 0, "合成 A 扫门里挪进来的外侧收发对削波算门内削波（clip_gate " + withSum + "）；不做合成 A 扫照旧只查原始门（" + raw + "）");
            // 带通核两边各用 BandHalf 个样点（2.25 MHz、70 %、20 ns 是 42 个）：发 0 收 0（不挪）紧挨着门外的第 99 点削波也算；第 300 点够不着；
            // 全帧削顶 clip_gate = 1（以前分母只算原始门，报 1.26，GPT 审查 2026-11-30）
            double edge = clipGate2(plane, d => d[99] = 8191), edgeRaw = clipGate2(null, d => d[99] = 8191), far = clipGate2(plane, d => d[300] = 8191);
            double full = clipGate2(plane, d => { for (int i = 0; i < d.Length; i++) d[i] = 8191; });
            int half = (int)a.GetType("TpacGrab.SumSpec", true).GetMethod("BandHalf").Invoke(null, new object[] { 20e-9, 2.25e6, 0.7 });
            Check(half == 42 && edge > 0 && edgeRaw == 0 && far == 0 && Math.Abs(full - 1) < 1e-12,
                "合成 A 扫的削波连带通核用到的门边样点一起查（半宽 " + half + "）：门外第 99 点 " + edge + "、不做合成 A 扫 " + edgeRaw + "、第 300 点 " + far + "；全削顶 clip_gate " + full);
        }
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
        // CTFM（tx_plan 1 / 4 / 3）：第 a 次发射同时发子孔径里 1 + 3a 起的 4 个阵元（探头上 25 + 3a 起）、延时全 0、脉宽同单阵元；(16 − 1 − 4) / 3 + 1 = 4 次 = 4 个 cycle，接收不变
        Func<int, int, string> run = (from, count) => string.Join(";", Enumerable.Range(from, count));
        set("TxFirst", 1); set("TxCount", 4); set("TfmStep", 3);
        lines = ((string)t.GetMethod("Text").Invoke(s, null)).Split(new[] { "\r\n" }, StringSplitOptions.None);
        int pc = Array.IndexOf(lines, "[Cycle:3\\Pulser]"), qc = Array.IndexOf(lines, "[Cycle:3\\Receiver]");
        Check(lines.Contains("CycleCount=4") && pc > 0 && lines[pc + 2] == "Element.count=4" && lines[pc + 3] == "Element_0=" + run(34, 4) && lines[pc + 4] == "Delay.count=4;1"
              && lines[pc + 5] == "Delay_0=0.000000;0.000000;0.000000;0.000000 us" && lines[pc + 6] == "Width.count=4" && lines[pc + 7] == "Width_0=0.100000;0.100000;0.100000;0.100000 us"
              && qc > 0 && lines[qc + 2] == "Element.count=16" && lines[qc + 3] == "Element_0=" + run(24, 8),
            "设置文件（CTFM 1 / 4 / 3）：4 个 cycle，cycle 3 同时发探头上 34–37 号、延时 0、脉宽 0.1 µs，收整个子孔径");
        // 128 阵元、一次发 32 个、步进 16：7 次发射，每次两个 cycle（同样的发射，各收一半，同单阵元的 128 收）；发射阵元一行 8 个
        set("Elements", 128); set("ElementOffset", 0); set("TxFirst", 0); set("TxCount", 32); set("TfmStep", 16);
        lines = ((string)t.GetMethod("Text").Invoke(s, null)).Split(new[] { "\r\n" }, StringSplitOptions.None);
        bool halves = lines.Contains("CycleCount=14");
        for (int c = 2; c <= 3; c++)
        {
            int pp = Array.IndexOf(lines, "[Cycle:" + c + "\\Pulser]"), qq = Array.IndexOf(lines, "[Cycle:" + c + "\\Receiver]");
            halves &= pp > 0 && lines[pp + 2] == "Element.count=32" && lines[pp + 3] == "Element_0=" + run(16, 8) && lines[pp + 6] == "Element_24=" + run(40, 8) && lines[pp + 7] == "Delay.count=32;1"
                && qq > 0 && lines[qq + 2] == "Element.count=64" && lines[qq + 3] == "Element_0=" + run(c == 2 ? 0 : 64, 8);
        }
        Check(halves, "设置文件（128 阵元、CTFM 0 / 32 / 16）：14 个 cycle，第 1 次发射的两个 cycle 都发 16–47 号，分别收 0–63、64–127");
        foreach (int[] bad in new[] { new[] { 0, 65, 1 }, new[] { 126, 4, 1 }, new[] { 0, 4, 0 } })
        {
            set("TxFirst", bad[0]); set("TxCount", bad[1]); set("TfmStep", bad[2]);
            bool threw = false;
            try { t.GetMethod("Text").Invoke(s, null); }
            catch (TargetInvocationException e) { threw = e.InnerException is ArgumentOutOfRangeException; }
            Check(threw, "设置文件：发射 " + string.Join(" / ", bad) + " 拒写（一次最多 64 个、不出子孔径、步进 ≥ 1）");
        }
        // 设置文件下载（真机 SdkSource.Write 走它）：每次一个新文件名，另一个进程这时下载不会换掉这一份；读完删，读的时候出错也删
        MethodInfo dl = t.GetMethod("Download", BindingFlags.Public | BindingFlags.Static);
        Check(dl != null, "PwSetup.Download：每次下载一个新的设置文件（原来两个进程共用 tpacgrab_setup.txt）");
        if (dl != null)
        {
            string sd = TempDir("setup"), outer = null, inner = null;
            bool both = false;
            try
            {
                dl.Invoke(null, new object[] { sd, "A", (Action<string>)(f =>
                {
                    outer = f;
                    dl.Invoke(null, new object[] { sd, "B", (Action<string>)(g => { inner = g; both = File.ReadAllText(f) == "A" && File.ReadAllText(g) == "B"; }) });
                    both &= File.ReadAllText(f) == "A";
                }) });
                Check(outer != null && inner != null && outer != inner && both && Path.GetFileName(outer).StartsWith("tpacgrab_setup_" + Process.GetCurrentProcess().Id + "_"),
                    "设置文件：两次下载各用各的文件（" + Path.GetFileName(outer) + "、" + Path.GetFileName(inner) + "），一份在读时另一份不动");
                try { dl.Invoke(null, new object[] { sd, "C", (Action<string>)(f => { inner = f; throw new IOException("SDK 没读进去"); }) }); }
                catch (TargetInvocationException) { }
                Check(!File.Exists(outer) && !File.Exists(inner) && Directory.GetFiles(sd).Length == 0, "设置文件：读完删掉，读的时候出错也删");
            }
            finally { Clean(sd); }
        }

        int exit;
        Dictionary<string, object> r = OneShot("window", "{\"t_s\": [100e-6, 150e-6]}", out exit);
        // 4095 点 @ 50 MHz（81.88 µs）：[100, 150] µs 前后各留 4 µs 装得下，起点 96 µs
        Check(exit == 0 && Ok(r) && (bool)r["fits"] && Math.Abs(N(r, "start_s") - 96e-6) < 1e-12 && Math.Abs(N(r, "range_s") - 58e-6) < 1e-12 && (int)r["points"] == 2901 && (int)r["suggest_point_factor"] == 1,
            "window：[100, 150] µs 装得下，起点 96 µs、58 µs、2901 点");
        // 连接前的预检：请求里的 point_factor 2 按 25 MHz、4095 点算（[0, 160] µs 在 50 MHz 装不下，25 MHz 装得下）
        r = OneShot("window", "{\"t_s\": [0, 160e-6], \"point_factor\": 2}", out exit);
        Check(exit == 0 && Ok(r) && (bool)r["fits"] && N(r, "fs_hz") == 25e6 && N(r, "start_s") == 0 && (int)r["points"] <= 4095 && (int)r["suggest_point_factor"] == 2,
            "window（连接前）：point_factor 2 按 25 MHz 算，[0, 160] µs 装得下");
        r = OneShot("window", "{\"t_s\": [0, 160e-6], \"point_factor\": 3}", out exit);
        Check(exit == 1 && !Ok(r) && Err(r).Contains("point_factor"), "window：point_factor 只认 1 / 2");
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

    // --parent 给的进程不在（Windows 的进程号是 4 的倍数，奇数的一定没有）或不是数：一行 ok:false，退出码 1
    static void BadParent()
    {
        foreach (string pid in new[] { "999999", "abc" })
        {
            Process p = Start("--mock --parent " + pid + " serve");
            string o = p.StandardOutput.ReadToEnd();
            bool exited = p.WaitForExit(3000);
            var r = Js.DeserializeObject(o) as Dictionary<string, object>;
            Check(exited && p.ExitCode == 1 && r != null && !Ok(r) && Err(r).Contains("--parent"), "--parent " + pid + "：报错、退出码 1（" + o.Trim() + "）");
        }
    }

    static void Protocol()
    {
        Dictionary<string, object> r = Rq(D("cmd", "status"));
        Check(Ok(r) && (bool)r["connected"] && !(bool)r["configured"] && (bool)r["simulated"] && r["checks"] == null, "status：没配置时 configured = false、没有 checks");
        Check(!Ok(Rq(Shot("preview", 30))), "没 configure 不能采");
        r = Rq(D("cmd", "connect", "address", "ignored", "hardware", "OEMPAmini"));
        Check(Ok(r) && (int)r["max_points"] == 4095 && N(r, "fs_max_hz") == 50e6 && (bool)r["simulated"] && (int)r["aperture"] == 64, "connect（mock）：设备信息、aperture 64、4095 点、50 MHz");
        Check(!Ok(Rq(D("cmd", "configure", "probe", D("n_el", 16, "pitch", 6e-4, "width", 5e-4, "f0", 5e6, "bw", 0.7), "point_factor", 3))), "configure：point_factor 只能 1 / 2");
        r = Rq(Probe(1));
        Check(Ok(r) && N(r, "fs_hz") == Fs && (int)r["tx_count"] == 1 && (string)r["mode"] == "ctfm" && Math.Abs(N(r, "pulse_width_s") - 1e-7) < 1e-15, "configure：回显并锁定（CTFM、单阵元发射、50 MHz、默认半周期脉宽）");
        r = Rq(D("cmd", "status"));
        var checks = (Dictionary<string, object>)r["checks"];
        Check(Ok(r) && (bool)r["configured"] && checks.Count == CheckKeys.Length && CheckKeys.All(k => checks.ContainsKey(k) && (string)O(checks[k], "state") == "confirmed" && (string)O(checks[k], "source") == "mock"
                && ((Dictionary<string, object>)checks[k]).ContainsKey("value") && ((Dictionary<string, object>)checks[k]).ContainsKey("expected") && O(checks[k], "note") != null && O(checks[k], "ok") == null)
            && (int)O(O(r["locked"], "probe"), "n_el") == 16, "status：八项检查（含 gain）都是 {state, value, expected, source, note}（mock = confirmed），没有旧的 ok 布尔；locked 是锁定的参数");
        object tv = O(checks["tx_plan"], "value");
        Check((int)O(O(checks["window"], "value"), "points") == 1001 && (int)O(O(checks["window"], "expected"), "device_point_factor") == 2
              && (int)O(tv, "cycles") == 16 && (int)O(tv, "cycle") == 0 && string.Join(",", (object[])O(tv, "tx_elements")) == "0" && string.Join(",", (object[])O(tv, "delays_s")) == "0",
            "status：window 读回 configure 写的 20 µs（1001 点、PointFactor 2），tx_plan 是单阵元全矩阵（16 个 cycle，cycle 0 发 0 号、延时 0）");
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
        string dir = TempDir("files");
        try
        {
            Dictionary<string, object> q = Shot("grab", 40);
            q["frames"] = 8; q["dir"] = dir; q["name"] = "blk_fbh_40dB"; q["batch"] = "t1";
            Dictionary<string, object> r = Rq(q);
            Check(Ok(r), "grab：" + Err(r));
            if (!Ok(r)) return;
            object[] recs = (object[])r["records"];
            var m = (Dictionary<string, object>)r["metrics"];
            var by = (object[])r["metrics_by_gate"];
            Check((string)r["batch"] == "t1" && recs.Length == 8 && Directory.GetFiles(dir, "*.npy").Length == 8 && Directory.GetFiles(dir, "*.txt").Length == 8 && Directory.GetFiles(dir, "*.part").Length == 0,
                "grab：8 帧各一个 .npy + .txt，没有留下 .part 临时文件，回 batch");
            Check(by.Length == 1 && N(by[0], "clip_gate") == N(m, "clip_gate") && N(by[0], "peak_gate") == N(m, "peak_gate") && N(by[0], "rms_gate") == N(m, "rms_gate") && N(m, "rms_gate") > 0 && N(m, "rms_gate") < N(m, "peak_gate"),
                "grab：metrics_by_gate[0] = metrics（只给了 gate_s），带 rms_gate（0 < rms < peak）");
            int points = (int)Math.Round(40e-6 * Fs) + 1;
            for (int k = 0; k < recs.Length; k += 7)
            {
                string name = (string)O(recs[k], "path"), path = Path.Combine(dir, name);
                Check(name == "blk_fbh_40dB_t1_00" + k + ".npy" && File.Exists(path), "grab：文件名 <name>_<batch>_<三位帧号>.npy，path 相对 dir");
                byte[] b = File.ReadAllBytes(path);
                int hl = BitConverter.ToUInt16(b, 8);
                string head = Encoding.ASCII.GetString(b, 10, hl);
                Check(b[0] == 0x93 && Encoding.ASCII.GetString(b, 1, 5) == "NUMPY" && (10 + hl) % 64 == 0 && head.Contains("'descr': '<i2'") && head.Contains("'fortran_order': False") && head.Contains("'shape': (16, 16, " + points + ")"), ".npy 头：int16、C 序、(16, 16, " + points + ")");
                Check(b.Length == 10 + hl + 2 * 16 * 16 * points, ".npy 大小 = 头 + 2 字节 × 16 × 16 × 点数");
                Check(Sha(path) == (string)O(recs[k], "sha256"), "记录的 sha256 = 文件的");
                Dictionary<string, string> t = File.ReadAllLines(Path.ChangeExtension(path, ".txt")).Where(l => !l.StartsWith("#") && l.Contains("=")).ToDictionary(l => l.Substring(0, l.IndexOf('=')), l => l.Substring(l.IndexOf('=') + 1));
                Func<string, double> num = key => double.Parse(t[key], CultureInfo.InvariantCulture);
                Check(t["dtype"] == "int16" && t["rx"] == "16" && t["angles"] == "16" && t["samples"] == points.ToString() && t["fmc"] == "1" && t["mode"] == "ctfm" && t["tx_first"] == "0" && t["tx_count"] == "1" && t["tfm_step"] == "1"
                      && t["simulated"] == "1" && t["element_offset"] == "0" && t["time_zero_s"] == "0" && t["data"] == name && t["batch"] == "t1" && t["effective_bits"] == "14" && t["tcg_on_rf"] == "0",
                    ".txt 头：形状、单阵元全矩阵、模拟数据标记、批号、有效位数、TCG 关");
                Check(num("fs_hz") == N(recs[k], "fs_hz") && num("fs_hz") == Fs && num("t0_s") == N(recs[k], "t_first_sample_s") && num("gain_analog_db") == 40 && num("gain_analog_db") == N(O(recs[k], "gain_analog_db"), "value_db"),
                    ".txt 头与记录片段：采样率、首样本时刻（t_first_sample_s = t0_s）、增益逐位相同");
                Check((string)O(recs[k], "format") == "pastudio_npy" && (int)O(O(recs[k], "encoding"), "effective_bits") == 14 && !(bool)O(recs[k], "tcg_on_rf") && (string)O(O(recs[k], "tx_rx_map"), "kind") == "ctfm_single_element"
                      && (string)O(O(recs[k], "gain_analog_db"), "source") == "file_header" && (int)O(O(recs[k], "averaging"), "count") == 1, "记录片段：契约字段（格式、14 位、不开 TCG、单阵元发射、增益来源、不平均）");
                object cf = O(recs[k], "config"), rb = O(cf, "readback");
                Check((string)O(O(rb, "tcg_on_rf"), "state") == "confirmed" && (string)O(O(rb, "tcg_on_rf"), "source") == "mock" && (bool)O(O(rb, "tcg_on_rf"), "value") == false
                      && (string)O(O(rb, "averaging"), "state") == "confirmed" && (string)O(O(rb, "gain_analog_db"), "source") == "mock" && (string)O(cf, "batch") == "t1" && (int)O(cf, "element_offset") == 0
                      && (string)O(cf, "hardware") == "OEMPAmini" && ((Dictionary<string, object>)O(cf, "checks")).Count == CheckKeys.Length,
                    "记录的 config：读回来源（tcg_on_rf、averaging、增益）、整份读回检查、子孔径起点、设备、批号");
            }
            double peak = N(m, "peak_gate");
            Check(N(m, "clip_gate") == 0 && N(m, "clip_any") > 0, "削波只按门内判：门外的台阶面 / 底面削波（clip_any " + N(m, "clip_any").ToString("0.####") + "），门内 clip_gate = 0");
            Check(peak > 0.2 * 8192 && peak < 0.8 * 8192 && N(r, "full_scale") == 8192, "门内峰值在满刻度的 20–80 %（" + peak.ToString("0") + " / 8192）");
            Check(N(m, "snr_gate_db") > 40 && N(m, "frame_corr_min") > 0.99 && N(m, "jitter_samples") < 0.1, "原地重复帧：信噪比、帧间相关、抖动（" + N(m, "snr_gate_db").ToString("0.0") + " dB、" + N(m, "frame_corr_min").ToString("0.0000") + "、" + N(m, "jitter_samples").ToString("0.000") + " 采样）");
            Check(((object[])r["ascan"]).Length == points && N(r, "t0_s") == 0 && N(r, "dt_s") == 1 / Fs, "grab 回平均帧的 A 扫（整个窗）");
            // import：把刚才存的 8 帧当成已有文件导入（向导的「导入文件夹」）——同样的记录、同样的门内指标；数据逐字节相同（sha256 不变），读回来源从 .txt 头带回来
            var files = recs.Select(o => (object)Path.Combine(dir, (string)O(o, "path"))).ToArray();
            Dictionary<string, object> im = Rq(D("cmd", "import", "files", files, "dir", Path.Combine(dir, "imp"), "name", "again", "gate_s", q["gate_s"]));
            Check(Ok(im), "import：" + Err(im));
            if (Ok(im))
            {
                object[] ir = (object[])im["records"];
                var mm = (Dictionary<string, object>)im["metrics"];
                string ib = (string)im["batch"];
                Check(!string.IsNullOrEmpty(ib) && ib != "t1" && ir.Length == 8 && Enumerable.Range(0, 8).All(k => (string)O(ir[k], "sha256") == (string)O(recs[k], "sha256") && (string)O(ir[k], "path") == "again_" + ib + "_00" + k + ".npy"
                    && N(ir[k], "t_first_sample_s") == N(recs[k], "t_first_sample_s") && (string)O(O(ir[k], "gain_analog_db"), "source") == "file_header"
                    && (string)O(O(O(O(ir[k], "config"), "readback"), "tcg_on_rf"), "state") == "confirmed" && (string)O(O(O(O(ir[k], "config"), "readback"), "tcg_on_rf"), "source") == "mock"),
                    "import：记录与原采集一致（数据、窗起点、增益来源、读回来源），批号是新生成的");
                Check(N(mm, "peak_gate") == N(m, "peak_gate") && N(mm, "clip_gate") == 0 && N(mm, "rms_gate") == N(m, "rms_gate") && Math.Abs(N(mm, "noise_rms") / N(m, "noise_rms") - 1) < 1e-9, "import：门内指标与 grab 相同");
                // 文件头没记增益（PaStudio 的单帧导出）：每一项都要在请求里给，记录里标 operator_log，不冒充文件头、不默认 0 dB
                string bare = Path.Combine(dir, "bare.npy");
                File.Copy((string)files[0], bare);
                File.WriteAllLines(Path.ChangeExtension(bare, ".txt"), File.ReadAllLines(Path.ChangeExtension((string)files[0], ".txt")).Where(l => !l.StartsWith("gain_")));
                Check(!Ok(Rq(D("cmd", "import", "files", new object[] { bare }, "dir", Path.Combine(dir, "imp"), "name", "bare"))), "import：文件头没增益、请求也没给 → 拒收");
                Dictionary<string, object> e = Rq(D("cmd", "import", "files", new object[] { bare }, "dir", Path.Combine(dir, "imp"), "name", "bare", "gain_analog_db", 40));
                Check(!Ok(e) && Err(e).Contains("gain_digital_db"), "import：只给了模拟增益 → 拒收，点名缺 gain_digital_db（不再默认数字增益 0）");
                Dictionary<string, object> ok = Rq(D("cmd", "import", "files", new object[] { bare }, "dir", Path.Combine(dir, "imp"), "name", "bare", "gain_analog_db", 40, "gain_digital_db", 0));
                object rec0 = Ok(ok) ? ((object[])ok["records"])[0] : null;
                Check(Ok(ok) && (string)O(O(rec0, "gain_analog_db"), "source") == "operator_log" && (string)O(O(rec0, "gain_digital_db"), "source") == "operator_log" && N(O(rec0, "gain_analog_db"), "value_db") == 40 && !(bool)ok["gain_readback"],
                    "import：请求给的两项增益都标 operator_log");
                Check(!Ok(Rq(D("cmd", "import", "files", new object[] { Path.Combine(dir, "nope.npy") }, "dir", dir, "name", "x"))), "import：文件不存在报错");
            }
            // 门内也削波时要报出来；preview 回单帧的 rms 和逐门的 peak / clip / rms
            q = Shot("preview", 62);
            q["gates_s"] = new object[] { new object[] { 4e-6, 12e-6 } };
            r = Rq(q);
            Check(Ok(r) && N(r, "clip_gate") > 0, "增益加到门内也削波：clip_gate > 0");
            Check(Ok(r) && new[] { "peak_gate_by_gate", "clip_gate_by_gate", "rms_gate_by_gate" }.All(k => ((object[])r[k]).Length == 2) && N(r, "rms_gate") == Convert.ToDouble(((object[])r["rms_gate_by_gate"])[0])
                && Convert.ToDouble(((object[])r["clip_gate_by_gate"])[1]) == 0 && Convert.ToDouble(((object[])r["rms_gate_by_gate"])[1]) < N(r, "rms_gate"),
                "preview：gate_s + gates_s 两个门各一份 peak / clip / rms，第一个 = 顶层的（回波前那个门不削波、rms 小）");
        }
        finally { Clean(dir); }
    }

    // ---- 合成的 2 × 2 FMC：200 点 @ 50 MHz，t0 = 10 ns（门边 1.2 / 2.8 µs 正好落在两个采样中间）；按 [接收][发射][采样] 写 .npy（NumPy 1.0 头）+ .txt ----
    static string Synth(string dir, string name, Action<short[]> fill, string npyDict = null, int extraBytes = 0, string mode = "ctfm", string[] drop = null, params string[] extra)
    {
        var data = new short[2 * 2 * 200];
        if (fill != null) fill(data);
        string dict = npyDict ?? "{'descr': '<i2', 'fortran_order': False, 'shape': (2, 2, 200), }";
        int len = 10 + dict.Length + 1;
        dict = dict.PadRight(dict.Length + (64 - len % 64) % 64) + "\n";
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name + ".npy");
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write((byte)0x93); w.Write(Encoding.ASCII.GetBytes("NUMPY")); w.Write((byte)1); w.Write((byte)0);
            w.Write((ushort)dict.Length); w.Write(Encoding.ASCII.GetBytes(dict));
            foreach (short s in data) w.Write(s);
            for (int i = 0; i < extraBytes; i++) w.Write((byte)0);
        }
        var h = new List<string> { "dtype=int16", "rx=2", "angles=2", "samples=200", "fs_hz=50000000", "t0_s=1E-08", "hardware=OEMPAmini", "mode=" + mode,
                                   "tx_first=0", "tx_count=1", "tfm_step=1", "fmc=1", "gain_analog_db=30", "gain_digital_db=0", "pitch_m=0.0006" };
        h.RemoveAll(l => drop != null && drop.Contains(l.Substring(0, l.IndexOf('='))));
        h.AddRange(extra);
        File.WriteAllLines(Path.ChangeExtension(path, ".txt"), h);
        return path;
    }

    // 四个发收对的 k = 100–119（2.01–2.39 µs）是 100 计数的方块；clip 里的采样（发收对 0）削到 8191
    static Action<short[]> Block(params int[] clip)
    {
        return d => { for (int p = 0; p < 4; p++) for (int k = 100; k < 120; k++) d[p * 200 + k] = 100; foreach (int k in clip) d[k] = 8191; };
    }

    static Dictionary<string, object> Import(string path, string dir, params object[] kv)
    {
        Dictionary<string, object> q = D(kv);
        q["cmd"] = "import"; q["files"] = new object[] { path }; q["dir"] = dir; q["name"] = Path.GetFileNameWithoutExtension(path);
        return Rq(q);
    }

    // 门是闭区间（起 ≤ t0 + k·dt ≤ 止）：门边不在采样格上时，门外紧挨着的那个采样不算门内（原来 floor / ceil 两头各多算一个）；多个门按 gate_s、gates_s 的顺序
    static void Gates()
    {
        string dir = TempDir("gates");
        try
        {
            object[] g = { 1.2e-6, 2.8e-6 };
            string outside = Synth(dir, "outside", Block(59, 140)), inside = Synth(dir, "inside", Block(60));
            Dictionary<string, object> r = Import(outside, Path.Combine(dir, "o"), "gate_s", g);
            Check(Ok(r) && N(r["metrics"], "clip_gate") == 0 && N(r["metrics"], "clip_any") > 0,
                "门是闭区间：门外紧挨着的削波（1.19、2.81 µs）不算门内（clip_gate " + (Ok(r) ? N(r["metrics"], "clip_gate").ToString() : Err(r)) + "）");
            Check(Ok(r) && N(r["metrics"], "rms_gate") == 50 && N(r["metrics"], "peak_gate") == 100 && O(r["metrics"], "noise_rms") == null,
                "rms_gate：门内 80 点里 20 点是 100 → 50（单帧没有帧间噪声 → null）");
            r = Import(inside, Path.Combine(dir, "i"), "gate_s", g);
            Check(Ok(r) && N(r["metrics"], "clip_gate") > 0, "门内第一个采样（1.21 µs）削波：clip_gate > 0");
            // gate_s 在前、gates_s 接着：[1.0, 1.195] µs 含 1.19 µs 那个削波；[2.0, 2.4] µs 正好是方块
            r = Import(outside, Path.Combine(dir, "m"), "gate_s", g, "gates_s", new object[] { new object[] { 1.0e-6, 1.195e-6 }, new object[] { 2.0e-6, 2.4e-6 } });
            object[] by = Ok(r) ? (object[])r["metrics_by_gate"] : new object[0];
            Check(by.Length == 3 && N(by[0], "clip_gate") == N(r["metrics"], "clip_gate") && N(by[0], "rms_gate") == N(r["metrics"], "rms_gate")
                  && N(by[1], "clip_gate") > 0 && N(by[2], "clip_gate") == 0 && N(by[2], "peak_gate") == 100 && N(by[2], "rms_gate") == 100,
                "多个门：metrics_by_gate 三份按顺序，第一份 = metrics；1.19 µs 的削波只进第二个门；第三个门正好是方块（rms 100）");
            r = Import(outside, Path.Combine(dir, "x"), "gate_s", new object[] { 5e-6, 6e-6 });
            Check(!Ok(r) && Err(r).Contains("门"), "门整个在采集窗外：报错");
            Check(NoData(Path.Combine(dir, "x")), "报错的 import 不留文件");
        }
        finally { Clean(dir); }
    }

    // 读 TpacGrab 写的 .npy（NumPy 1.0 头）的数据
    static short[] Npy(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        int start = 10 + BitConverter.ToUInt16(b, 8);
        var d = new short[(b.Length - start) / 2];
        Buffer.BlockCopy(b, start, d, 0, d.Length * 2);
        return d;
    }

    // 原来的门内指标写法（审查 #11 之前的 GateStats：每个门留每帧门内那一段，再一次算完），只当流式写法的对拍参考，逐行照抄
    static Dictionary<string, object> OldResult(List<short[]> frames, int n, int samples, double t0, double dt, double fullScale, double[] gate)
    {
        const double Eps = 1e-6;
        int k0 = (int)Math.Min(samples, Math.Max(0, Math.Ceiling((gate[0] - t0) / dt - Eps)));
        int k1 = (int)Math.Max(-1, Math.Min(samples - 1, Math.Floor((gate[1] - t0) / dt + Eps)));
        int nw = k1 - k0 + 1, pairs = n * n;
        var ss = frames.Select(f => { var seg = new short[pairs * nw]; for (int p = 0; p < pairs; p++) Array.Copy(f, p * samples + k0, seg, p * nw, nw); return seg; }).ToList();
        int M = ss.Count, len = ss[0].Length;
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

    // 两份指标相同：都是 null，或差在 JSON 往返的舍入里（JavaScriptSerializer 读成 decimal 再转 double）
    static bool Same(object a, object b)
    {
        if (a == null || b == null) return a == null && b == null;
        double x = Convert.ToDouble(a, CultureInfo.InvariantCulture), y = Convert.ToDouble(b, CultureInfo.InvariantCulture);
        return Math.Abs(x - y) <= 1e-12 * Math.Max(1, Math.Abs(y));
    }

    static readonly string[] GateKeys = { "clip_gate", "peak_gate", "rms_gate", "snr_gate_db", "frame_corr_min", "jitter_samples", "noise_rms" };

    // 流式门内指标（审查 #11）：和原来逐帧留段的写法逐位一样（这里差在 JSON 的舍入里）；重复的门（和 gate_s 一样的、gates_s 里重复的）各回一份、值相同
    static void Streaming()
    {
        string dir = TempDir("stream");
        try
        {
            double end = 40e-6;
            var gates = new[] { (double[])new[] { (double)Gate[0], (double)Gate[1] }, new[] { (double)Gate[0], (double)Gate[1] }, new[] { 4e-6, 12e-6 }, new[] { 0, end }, new[] { (double)Gate[0] + 1e-9, (double)Gate[1] - 1e-9 } };
            Dictionary<string, object> q = Shot("grab", 46);
            q["frames"] = 6; q["dir"] = dir; q["name"] = "s"; q["batch"] = "b";
            q["gates_s"] = gates.Skip(1).Select(g => (object)new object[] { g[0], g[1] }).ToArray();
            Dictionary<string, object> r = Rq(q);
            Check(Ok(r), "grab（流式指标）：" + Err(r));
            if (!Ok(r)) return;
            var by = (object[])r["metrics_by_gate"];
            var frames = ((object[])r["records"]).Select(x => Npy(Path.Combine(dir, (string)O(x, "path")))).ToList();
            bool same = by.Length == gates.Length;
            for (int g = 0; same && g < gates.Length; g++)
            {
                Dictionary<string, object> want = OldResult(frames, 16, (int)Math.Round(end * Fs) + 1, N(r, "t0_s"), N(r, "dt_s"), N(r, "full_scale"), gates[g]);
                foreach (string k in GateKeys)
                    if (!Same(O(by[g], k), want[k])) { same = false; Console.WriteLine("  门 " + g + " 的 " + k + "：流式 " + O(by[g], k) + "，原来 " + want[k]); }
            }
            Check(same && O(by[0], "noise_rms") != null && O(by[0], "jitter_samples") != null, "流式门内指标：5 个门 × 7 项和原来逐帧留段的写法一致（含帧间相关、抖动、噪声）");
            Check(GateKeys.All(k => Same(O(by[0], k), O(by[1], k)) && Same(O(by[0], k), O(by[4], k)) && Same(O(by[0], k), O(r["metrics"], k))),
                "重复的门（gates_s 里再给一次 gate_s、起止差 1 ns 落在同样采样上的）各回一份、值相同，metrics = 第一个门");
        }
        finally { Clean(dir); }
    }

    // import 的入口检查：.npy 头逐项查、mode 只收 ctfm、增益逐项来源、effective_bits、source_* 进 config
    static void ImportChecks()
    {
        string dir = TempDir("import"), o = Path.Combine(dir, "out");
        try
        {
            Func<Dictionary<string, object>, string, bool> bad = (x, word) => !Ok(x) && Err(x).Contains(word);
            Check(bad(Import(Synth(dir, "wedge", null, mode: "ctfm_wedge"), o), "ctfm_wedge"), "import：mode = ctfm_wedge 拒收（不当成接触式 CTFM）");
            Check(bad(Import(Synth(dir, "nomode", null, drop: new[] { "mode" }), o), "mode"), "import：没写 mode 拒收");
            Check(bad(Import(Synth(dir, "be", null, "{'descr': '>i2', 'fortran_order': False, 'shape': (2, 2, 200), }"), o), ">i2"), "import：大端 int16（'>i2'）拒收");
            Check(bad(Import(Synth(dir, "f4", null, "{'descr': '<f4', 'fortran_order': False, 'shape': (2, 2, 200), }"), o), "<f4"), "import：float32 拒收");
            Check(bad(Import(Synth(dir, "fort", null, "{'descr': '<i2', 'fortran_order': True, 'shape': (2, 2, 200), }"), o), "fortran_order"), "import：Fortran 顺序拒收");
            Check(bad(Import(Synth(dir, "shape", null, "{'descr': '<i2', 'fortran_order': False, 'shape': (2, 2, 199), }"), o), "形状"), "import：.npy 的形状和 .txt 对不上拒收");
            Check(bad(Import(Synth(dir, "tail", null, extraBytes: 1), o), "字节"), "import：文件比头 + 数据多一个字节拒收");
            Check(bad(Import(Synth(dir, "avg", null, null, 0, "ctfm", null, "averaging_count=4"), o), "平均"), "import：文件头记着做了平均拒收");
            string nod = Synth(dir, "nod", Block(), drop: new[] { "gain_digital_db" });
            Check(bad(Import(nod, o), "gain_digital_db"), "import：文件头缺数字增益、请求也没给 → 拒收，点名 gain_digital_db");
            Dictionary<string, object> r = Import(nod, o, "gain_digital_db", 6);
            object rec = Ok(r) ? ((object[])r["records"])[0] : null;
            Check(Ok(r) && (string)O(O(rec, "gain_analog_db"), "source") == "file_header" && N(O(rec, "gain_analog_db"), "value_db") == 30
                  && (string)O(O(rec, "gain_digital_db"), "source") == "operator_log" && N(O(rec, "gain_digital_db"), "value_db") == 6 && N(r, "gain_digital_db") == 6 && !(bool)r["gain_readback"],
                "import：增益逐项定来源（模拟 file_header、数字 operator_log）");
            Check(Ok(r) && (int)O(O(rec, "encoding"), "effective_bits") == 14 && N(r, "full_scale") == 8192, "import：没写 effective_bits 时 mini 按 14 位");
            // 文件头没记 TCG / 平均（PaStudio 的 .mat 根本不记）：照收，但记成不知道——不按默认冒充「关 / 1」；记录的 tcg_on_rf / averaging 是契约必填，照写
            Func<object, string, object> rb = (x, k) => O(O(O(x, "config"), "readback"), k);
            Func<object, bool> unknown = x => new[] { "tcg_on_rf", "averaging" }.All(k => rb(x, k) is Dictionary<string, object> v && v.ContainsKey("value") && v["value"] == null
                && (string)v["state"] == "unsupported" && (string)v["source"] == "file_header_missing") && !(bool)O(x, "tcg_on_rf") && (int)O(O(x, "averaging"), "count") == 1;
            Check(Ok(r) && unknown(rec), "import：文件头没记 tcg_on_rf / averaging_count → readback 的 value = null、unsupported、file_header_missing（原来记成 false / 1、来源 unknown）");
            if (Ok(r))
            {
                string saved = Path.Combine(o, (string)O(rec, "path"));
                string[] sl = File.ReadAllLines(Path.ChangeExtension(saved, ".txt"));
                Check(!sl.Any(l => l.StartsWith("tcg_on_rf=") || l.StartsWith("averaging_count=")) && sl.Contains("tcg_on_rf_source=file_header_missing"), "import：存的 .txt 也不写 tcg_on_rf / averaging_count（不知道不写成 0 / 1），带着来源");
                Dictionary<string, object> again = Import(saved, Path.Combine(dir, "again"), "gain_digital_db", 6);
                Check(Ok(again) && unknown(((object[])again["records"])[0]), "import：再导入存下来的那份，仍是不知道");
            }
            r = Import(Synth(dir, "stated", Block(), null, 0, "ctfm", null, "tcg_on_rf=0", "averaging_count=1"), o);
            rec = Ok(r) ? ((object[])r["records"])[0] : null;
            Check(Ok(r) && (bool)O(rb(rec, "tcg_on_rf"), "value") == false && (int)O(O(rb(rec, "averaging"), "value"), "count") == 1 && (string)O(rb(rec, "tcg_on_rf"), "source") == "file_header"
                  && (string)O(rb(rec, "averaging"), "source") == "file_header", "import：文件头写明 tcg_on_rf = 0、averaging_count = 1 → 值照记，来源 file_header");
            Check(bad(Import(Synth(dir, "tcg", null, null, 0, "ctfm", null, "tcg_on_rf=1"), o), "TCG"), "import：文件头记着 TCG 作用在 RF 上拒收");
            foreach (string eb in new[] { "17", "0", "14.5", "+14" })
                Check(bad(Import(Synth(dir, "eb" + eb.Replace(".", "_").Replace("+", "p"), null, null, 0, "ctfm", null, "effective_bits=" + eb), o), "effective_bits"), "import：effective_bits = " + eb + " 拒收（要 1–16 的整数）");
            Check(bad(Import(Synth(dir, "log8", null, null, 0, "ctfm", null, "bit_size=Log8", "effective_bits=8"), o), "Log8"), "import：bit_size = Log8 拒收，文件头另写了 effective_bits 也不收（原来写了就跳过 bit_size 检查）");
            r = Import(Synth(dir, "conv", Block(), null, 0, "ctfm", null, "effective_bits=12", "source_file=probe scan.mat", "source_sha256=abc123"), o);
            rec = Ok(r) ? ((object[])r["records"])[0] : null;
            Check(Ok(r) && N(r, "full_scale") == 2048 && (int)O(O(rec, "encoding"), "effective_bits") == 12 && (string)O(O(rec, "config"), "source_file") == "probe scan.mat" && (string)O(O(rec, "config"), "source_sha256") == "abc123",
                "import：文件头的 effective_bits 优先；source_* 原样进 record.config");
            if (Ok(r))
            {
                string txt = Path.ChangeExtension(Path.Combine(o, (string)O(rec, "path")), ".txt");
                string[] lines = File.ReadAllLines(txt);
                Check(lines.Contains("source_file=probe scan.mat") && lines.Contains("effective_bits=12"), "import：存下来的 .txt 也带着 source_* 和 effective_bits（再导入不丢）");
            }
        }
        finally { Clean(dir); }
    }

    // CTFM（tx_plan，一组同时发、延时 0）：mock 的信号 = 这组单阵元行（无噪声）相加、噪声每次发射只加一次；文件形状 / 头 / tx_rx_map；
    // 读回的 tx_plan 跟着请求换（设备序列重写）、强制 mismatch 拒采；不合法的 tx_plan 拒收；import 按头里的发法核对形状、TCG / 平均照旧拒收；不给 tx_plan 照旧
    static void Ctfm()
    {
        string dir = TempDir("ctfm");
        try
        {
            // 16 阵元、1 起、一次 4 个、步进 3：(16 − 1 − 4) / 3 + 1 = 4 次发射，各发 1–4、4–7、7–10、10–13 号
            var plan = D("first", 1, "count", 4, "step", 3);
            const int shots = 4;
            int points = (int)Math.Round(40e-6 * Fs) + 1;
            object[] noiseGate = { new object[] { 4e-6, 12e-6 } };   // 回波之前：只有噪声
            Func<string, object, Dictionary<string, object>> grab = (name, tx) =>
            {
                // 22 dB：单阵元 40 dB 时平底孔约占满刻度的 20–80 %，低 18 dB 再四路叠加，门内也不削波（下面查 clip_gate = 0）
                Dictionary<string, object> q = Shot("grab", 22);
                q["frames"] = 8; q["dir"] = dir; q["name"] = name; q["batch"] = "b"; q["gates_s"] = noiseGate;
                if (tx != null) q["tx_plan"] = tx;
                return Rq(q);
            };
            Dictionary<string, object> one = grab("one", null), ctfm = grab("ctfm", plan);
            Check(Ok(one) && Ok(ctfm), "grab（单阵元 / CTFM）：" + Err(one) + Err(ctfm));
            if (!Ok(one) || !Ok(ctfm)) return;
            object[] recs = (object[])ctfm["records"];
            object rec = recs[0], map = O(rec, "tx_rx_map"), map1 = O(((object[])one["records"])[0], "tx_rx_map");
            string path = Path.Combine(dir, (string)O(rec, "path"));
            byte[] b = File.ReadAllBytes(path);
            int hl = BitConverter.ToUInt16(b, 8);
            Check(recs.Length == 8 && Encoding.ASCII.GetString(b, 10, hl).Contains("'shape': (16, 4, " + points + ")") && b.Length == 10 + hl + 2 * 16 * shots * points,
                "CTFM 的 .npy：(接收 16, 发射 4, " + points + ") int16");
            Dictionary<string, string> h = File.ReadAllLines(Path.ChangeExtension(path, ".txt")).Where(l => !l.StartsWith("#") && l.Contains("=")).ToDictionary(l => l.Substring(0, l.IndexOf('=')), l => l.Substring(l.IndexOf('=') + 1));
            Check(h["rx"] == "16" && h["angles"] == "4" && h["mode"] == "ctfm" && h["tx_first"] == "1" && h["tx_count"] == "4" && h["tfm_step"] == "3" && h["element_offset"] == "0",
                "CTFM 的 .txt 头：rx 16、angles 4、mode=ctfm、tx_first 1、tx_count 4、tfm_step 3（PaStudio 的键）");
            Check(((Dictionary<string, object>)map).Count == 4 && (string)O(map, "kind") == "ctfm_group" && (int)O(map, "tx_first") == 1 && (int)O(map, "tx_count") == 4 && (int)O(map, "step") == 3
                  && ((Dictionary<string, object>)map1).Count == 2 && (string)O(map1, "kind") == "ctfm_single_element" && (int)O(map1, "tx_first") == 0,
                "tx_rx_map：CTFM 是 {ctfm_group, 1, 4, 3}；不给 tx_plan 照旧只有 {ctfm_single_element, 0}");
            object tc = O(O(O(rec, "config"), "checks"), "tx_plan");
            Check((string)O(tc, "state") == "confirmed" && (int)O(O(tc, "value"), "cycles") == shots && string.Join(",", (object[])O(O(tc, "value"), "tx_elements")) == "1,2,3,4",
                "记录的 config.checks.tx_plan：4 个 cycle，cycle 0 发 1–4 号");

            // 信号 = 这组单阵元行相加：两次 grab 各 8 帧平均，平底孔门内逐点比（全部发射 × 全部接收）
            Func<Dictionary<string, object>, double[]> avg = r =>
            {
                object[] rs = (object[])r["records"];
                double[] m = null;
                foreach (object x in rs)
                {
                    short[] d = Npy(Path.Combine(dir, (string)O(x, "path")));
                    if (m == null) m = new double[d.Length];
                    for (int i = 0; i < d.Length; i++) m[i] += d[i] / (double)rs.Length;
                }
                return m;
            };
            double[] a1 = avg(one), ac = avg(ctfm);
            int k0 = (int)Math.Ceiling((double)Gate[0] * Fs), k1 = (int)Math.Floor((double)Gate[1] * Fs);   // t0 = 0
            double e2 = 0, s2 = 0;
            for (int rx = 0; rx < 16; rx++)
                for (int a = 0; a < shots; a++)
                    for (int k = k0; k <= k1; k++)
                    {
                        double sum = 0, c = ac[(rx * shots + a) * points + k];
                        for (int j = 0; j < 4; j++) sum += a1[(rx * 16 + 1 + 3 * a + j) * points + k];
                        e2 += (c - sum) * (c - sum); s2 += c * c;
                    }
            double rel = Math.Sqrt(e2 / Math.Max(s2, 1e-300)), p1 = N(one["metrics"], "peak_gate"), pg = N(ctfm["metrics"], "peak_gate");
            Check(N(ctfm["metrics"], "clip_gate") == 0 && pg > 2 * p1 && rel < 0.01,
                "CTFM 信号 = 同一组单阵元行相加：门内相对误差 " + rel.ToString("0.0000") + "，门内峰值 " + p1.ToString("0") + " → " + pg.ToString("0") + " 计数，不削波");
            double n1 = N(((object[])one["metrics_by_gate"])[1], "noise_rms"), nc = N(((object[])ctfm["metrics_by_gate"])[1], "noise_rms");
            Console.WriteLine("  Ctfm：门内相对误差 " + rel.ToString("0.00000") + "，门内峰值 " + p1.ToString("0") + " → " + pg.ToString("0") + " 计数，回波前噪底 " + n1.ToString("0.000") + " → " + nc.ToString("0.000") + " 计数");
            Check(Math.Abs(nc / n1 - 1) < 0.05, "CTFM 的噪声每次发射只加一次：回波前的帧间差分噪底 " + nc.ToString("0.000") + " ≈ 单阵元 " + n1.ToString("0.000") + " 计数（把四路带噪的行相加会大到约 2 倍）");

            // 读回跟着请求换：设备里现在是 CTFM 那份序列；不给 tx_plan 的下一条整份重写回单阵元全矩阵
            Func<object> txv = () => O(O(O(Rq(D("cmd", "status")), "checks"), "tx_plan"), "value");
            object v = txv();
            Check((int)O(v, "cycles") == shots && string.Join(",", (object[])O(v, "tx_elements")) == "1,2,3,4", "status：设备里是 CTFM 那份序列（4 个 cycle，cycle 0 发 1–4 号）");
            Dictionary<string, object> pv = Rq(Shot("preview", 22));
            v = txv();
            Check(Ok(pv) && (int)O(v, "cycles") == 16 && string.Join(",", (object[])O(v, "tx_elements")) == "0", "不给 tx_plan 的 preview：序列重写回单阵元全矩阵（16 个 cycle）");
            Dictionary<string, object> withPlan = Shot("preview", 22);
            withPlan["tx_plan"] = plan;
            pv = Rq(withPlan);
            Check(Ok(pv) && (int)pv["element"] == 8 && ((object[])pv["ascan"]).Length == points, "CTFM preview：照常回 A 扫（8 号收、组中心离它最近的那次发射）：" + Err(pv));
            foreach (object bad in new object[] { D("count", 0), D("first", 13, "count", 4), D("step", 0), D("first", 1.5), D("cnt", 2), "1,4,3" })
            {
                Dictionary<string, object> q = Shot("preview", 22);
                q["tx_plan"] = bad;
                Dictionary<string, object> r = Rq(q);
                Check(!Ok(r) && Err(r).Contains("tx_plan"), "tx_plan " + Js.Serialize(bad) + " 拒收：" + Err(r));
            }

            // import：存下来的 CTFM 文件当一次 grab——数据逐字节相同、发法照头里的记、门内指标同 grab
            var files = recs.Select(x => (object)Path.Combine(dir, (string)O(x, "path"))).ToArray();
            Dictionary<string, object> im = Rq(D("cmd", "import", "files", files, "dir", Path.Combine(dir, "imp"), "name", "again", "gate_s", Gate, "gates_s", noiseGate));
            object[] ir = Ok(im) ? (object[])im["records"] : new object[0];
            Check(Ok(im) && ir.Length == 8 && Enumerable.Range(0, 8).All(k => (string)O(ir[k], "sha256") == (string)O(recs[k], "sha256") && Js.Serialize(O(ir[k], "tx_rx_map")) == Js.Serialize(map))
                  && (int)im["n_el"] == 16 && N(im["metrics"], "peak_gate") == pg && Same(O(((object[])im["metrics_by_gate"])[1], "noise_rms"), nc)
                  && File.ReadAllLines(Path.Combine(dir, "imp", Path.ChangeExtension((string)O(ir[0], "path"), ".txt"))).Contains("tx_count=4"),
                "import CTFM 文件：数据逐字节相同、tx_rx_map = ctfm_group、门内指标同 grab、存的 .txt 照写发法：" + Err(im));
            Func<string, Func<string, string>, string> variant = (tag, edit) =>
            {
                string dst = Path.Combine(dir, "v", tag + ".npy");
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                File.Copy(path, dst);
                File.WriteAllLines(Path.ChangeExtension(dst, ".txt"), File.ReadAllLines(Path.ChangeExtension(path, ".txt")).Select(edit));
                return dst;
            };
            string vo = Path.Combine(dir, "vo");
            Dictionary<string, object> e1 = Import(variant("shape", l => l == "tx_count=4" ? "tx_count=3" : l), vo);
            Check(!Ok(e1) && Err(e1).Contains("angles"), "import：头里的发法（tx_count 3 → 5 次发射）和数据的 4 次对不上 → 拒收：" + Err(e1));
            Dictionary<string, object> e2r = Import(variant("tcg", l => l == "tcg_on_rf=0" ? "tcg_on_rf=1" : l), vo);
            Dictionary<string, object> e3r = Import(variant("avg", l => l == "averaging_count=1" ? "averaging_count=4" : l), vo);
            Check(!Ok(e2r) && Err(e2r).Contains("TCG") && !Ok(e3r) && Err(e3r).Contains("平均") && NoData(vo), "import CTFM：头里记着 TCG 作用在 RF 上 / 做了平均照旧拒收、不留文件");

            // 强制读回 tx_plan 不符：preview、grab 都拒采并点名、不写文件；旧的检查键 ctfm_tx1 不再认
            Check(Ok(Rq(Scene(checks: D("tx_plan", "mismatch")))), "scene：强制 tx_plan mismatch");
            Dictionary<string, object> pm = Rq(withPlan), gq = Shot("grab", 22);
            gq["frames"] = 2; gq["dir"] = Path.Combine(dir, "mm"); gq["name"] = "mm"; gq["tx_plan"] = plan;
            Dictionary<string, object> gm = Rq(gq);
            Check(!Ok(pm) && Err(pm).Contains("tx_plan") && !Ok(gm) && Err(gm).Contains("tx_plan") && NoData(Path.Combine(dir, "mm")), "读回 tx_plan 不符：preview、grab 都拒采、点名 tx_plan、不写文件：" + Err(pm));
            Check(!Ok(Rq(Scene(checks: D("ctfm_tx1", "mismatch")))), "scene：旧的检查键 ctfm_tx1 不再认（换成 tx_plan）");
        }
        finally { Rq(Scene()); Clean(dir); }
    }

    // 读回检查三态：场景能强制；mismatch 时 preview / grab 拒采并点名、不写文件；unsupported 不拦
    static void Checks()
    {
        string dir = TempDir("checks");
        try
        {
            Check(Ok(Rq(Scene(checks: D("raw_rf", "mismatch", "averaging_off", "unsupported")))), "scene：强制 raw_rf mismatch、averaging_off unsupported");
            Dictionary<string, object> r = Rq(D("cmd", "status"));
            var c = (Dictionary<string, object>)r["checks"];
            Check((string)O(c["raw_rf"], "state") == "mismatch" && O(c["raw_rf"], "value") == null && O(c["raw_rf"], "expected") != null && (string)O(c["averaging_off"], "state") == "unsupported" && (string)O(c["tgc_off"], "state") == "confirmed",
                "status：强制的状态照实报（mismatch 不冒充一致，没强制的仍是 confirmed）");
            r = Rq(Shot("preview", 40));
            Check(!Ok(r) && Err(r).Contains("raw_rf") && !Err(r).Contains("averaging_off"), "mismatch：preview 拒采，报错点名 raw_rf（unsupported 的不点）：" + Err(r));
            Dictionary<string, object> q = Shot("grab", 40);
            q["frames"] = 2; q["dir"] = dir; q["name"] = "mm";
            r = Rq(q);
            Check(!Ok(r) && Err(r).Contains("raw_rf") && NoData(dir), "mismatch：grab 拒采、不写文件");
            Check(Ok(Rq(Scene(checks: D("averaging_off", "unsupported")))) && Ok(Rq(Shot("preview", 40))), "只有 unsupported：照常能采（不拦，只靠设置文件保证）");
            Check(!Ok(Rq(Scene(checks: D("nope", "mismatch")))) && !Ok(Rq(Scene(checks: D("raw_rf", "maybe")))), "scene：checks 不认识的键 / 状态拒收");
            Check(Ok(Rq(Scene())), "scene：换回测试场景");
        }
        finally { Clean(dir); }
    }

    // 增益逐 cycle 读回（审查 #9，原来只读 cycle 0、整帧记它）：设备按 0.5 dB 量化时回的、文件头、记录都是读回值；有 cycle 读回不一样 = mismatch 拒采；读不回记设的
    static void GainReadback()
    {
        string dir = TempDir("gain");
        try
        {
            Check(Ok(Rq(Scene(device: D("gain_step_db", 0.5)))), "scene：增益读回按 0.5 dB 量化");
            Dictionary<string, object> q = Shot("grab", 40.3);
            q["gain_digital_db"] = 1.2; q["frames"] = 2; q["dir"] = dir; q["name"] = "g"; q["batch"] = "q";
            Dictionary<string, object> r = Rq(q);
            object rec = Ok(r) ? ((object[])r["records"])[0] : null;
            Check(Ok(r) && N(r, "gain_analog_db") == 40.5 && N(r, "gain_digital_db") == 1.0 && (bool)r["gain_readback"]
                  && N(O(rec, "gain_analog_db"), "value_db") == 40.5 && N(O(rec, "gain_digital_db"), "value_db") == 1.0 && N(O(O(O(rec, "config"), "readback"), "gain_analog_db"), "value") == 40.5,
                "增益量化：设 40.3 + 1.2 dB、读回 40.5 + 1.0 dB → 回的、记录、config.readback 都记读回值（" + (Ok(r) ? r["gain_analog_db"] + " + " + r["gain_digital_db"] : Err(r)) + "）");
            if (Ok(r))
            {
                string[] t = File.ReadAllLines(Path.Combine(dir, Path.ChangeExtension((string)O(rec, "path"), ".txt")));
                object g = O(O(O(rec, "config"), "checks"), "gain");
                Check(t.Contains("gain_analog_db=40.5") && t.Contains("gain_digital_db=1") && (string)O(g, "state") == "confirmed" && N(O(g, "value"), "analog_db") == 40.5 && N(O(g, "expected"), "analog_db") == 40.3,
                    ".txt 头记读回值；config.checks.gain = confirmed，value 读回、expected 设的");
            }
            object sg = O(O(Rq(D("cmd", "status")), "checks"), "gain");
            Check((string)O(sg, "state") == "confirmed" && N(O(sg, "value"), "digital_db") == 1.0 && N(O(sg, "expected"), "digital_db") == 1.2, "status：gain 项逐 cycle 读回、量化后 confirmed");
            Check(Ok(Rq(Scene(device: D("gain_cycle_delta_db", 0.5)))), "scene：最后一个 cycle 的模拟增益读回多 0.5 dB");
            r = Rq(Shot("preview", 40));
            sg = O(O(Rq(D("cmd", "status")), "checks"), "gain");
            Check(!Ok(r) && Err(r).Contains("gain") && (string)O(sg, "state") == "mismatch" && N(O(sg, "value"), "analog_db") == 40.5, "各 cycle 增益读回不一样：preview 拒采、点名 gain（" + Err(r) + "），status 里 mismatch、value 是不一样的那个 cycle");
            Check(Ok(Rq(Scene(checks: D("gain", "unsupported")))), "scene：增益读不回");
            r = Rq(Shot("preview", 40.3));
            Check(Ok(r) && N(r, "gain_analog_db") == 40.3 && !(bool)r["gain_readback"], "增益读不回：照常能采，记设的值、gain_readback = false");
        }
        finally { Rq(Scene()); Clean(dir); }
    }

    // 关发射没确认（审查 #1，原来 PwCapture.Stop 先清 armed，关失败一次后第二次 stop 不碰硬件就回成功）：stop 每次都真去关，
    // 读回确认了才回 ok；没确认时 emission_off_pending = true、preview / grab 拒采（不开发射）、不写文件；空闲定时器每秒自己重试
    static void Pulser()
    {
        string dir = TempDir("pulser");
        try
        {
            Func<bool> pending = () => { Dictionary<string, object> s = Rq(D("cmd", "status")); return O(s, "emission_off_pending") is bool b && b; };
            Check(Ok(Rq(Shot("preview", 40))) && Ok(Rq(D("cmd", "stop"))) && O(Rq(D("cmd", "status")), "emission_off_pending") is bool b0 && !b0, "stop：关得掉时回 ok，status 的 emission_off_pending = false");
            Check(Ok(Rq(Scene(device: D("fail_off", 2)))) && Ok(Rq(Shot("preview", 40))), "scene：接下来两次关发射失败；preview 开着发射");
            Dictionary<string, object> r1 = Rq(D("cmd", "stop")), r2 = Rq(D("cmd", "stop"));
            Check(!Ok(r1) && Err(r1).Contains("关发射没确认") && pending(), "stop：关不掉回 ok:false（" + Err(r1) + "），emission_off_pending = true");
            Check(!Ok(r2) && Err(r2).Contains("关发射没确认"), "第二次 stop 也真去关（又失败）：仍回 ok:false，不是不碰硬件就回成功");
            Check(Ok(Rq(D("cmd", "stop"))) && !pending(), "第三次 stop 关掉了：回 ok，emission_off_pending 清掉");
            Check(Ok(Rq(Shot("preview", 40))), "确认关了以后照常能开发射");
            // 一直关不掉：preview / grab 先重试关，还不行就拒采、不开发射，不写文件
            Check(Ok(Rq(Scene(device: D("fail_off", 1000)))) && !Ok(Rq(D("cmd", "stop"))) && pending(), "scene：关发射一直失败；stop 回 ok:false");
            Dictionary<string, object> pv = Rq(Shot("preview", 40)), q = Shot("grab", 40);
            q["frames"] = 2; q["dir"] = dir; q["name"] = "p";
            Dictionary<string, object> gr = Rq(q);
            Check(!Ok(pv) && Err(pv).Contains("不开发射") && !Ok(gr) && Err(gr).Contains("不开发射") && NoData(dir) && pending(),
                "关发射没确认：preview / grab 拒采、点明不开发射（" + Err(pv) + "），不写文件");
            // 设备好了（fail_off 0）、不发 stop：空闲定时器每秒重试，几秒内确认关了
            Rq(Scene());
            bool cleared = false;
            for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 5000 && !(cleared = !pending()); ) Thread.Sleep(100);
            Check(cleared && Ok(Rq(Shot("preview", 40))) && Ok(Rq(D("cmd", "stop"))), "空闲定时器自己重试关发射：确认关了以后 emission_off_pending 清掉、能接着采");
            Check(!Ok(Rq(Scene(device: D("fail_off", -1)))) && !Ok(Rq(Scene(device: D("fail_off", 1.5)))) && !Ok(Rq(Scene(device: D("nope", 1)))), "scene：device 的键 / 值不对拒收");
        }
        finally { Rq(Scene()); Clean(dir); }
    }

    // 不覆盖：同一批号再采报错、已有文件逐字节不变；半路撞上已有文件时只删这一批自己写的；不给批号时每次生成新的
    static void NoOverwrite()
    {
        string dir = TempDir("rep");
        try
        {
            Func<string, int, Dictionary<string, object>> grab = (batch, frames) =>
            {
                Dictionary<string, object> q = Shot("grab", 40);
                q["frames"] = frames; q["dir"] = dir; q["name"] = "rep"; q["batch"] = batch;
                return Rq(q);
            };
            Dictionary<string, object> r = grab("b1", 2);
            Check(Ok(r) && (string)r["batch"] == "b1" && ((object[])r["records"]).Select(x => (string)O(x, "path")).SequenceEqual(new[] { "rep_b1_000.npy", "rep_b1_001.npy" }), "grab：文件名带批号");
            Dictionary<string, string> first = Directory.GetFiles(dir).ToDictionary(f => f, Sha);
            r = grab("b1", 2);
            Check(!Ok(r) && Err(r).Contains("已经有了"), "同一批号再采：报错、不覆盖：" + Err(r));
            Check(Directory.GetFiles(dir).Length == 4 && first.All(kv => File.Exists(kv.Key) && Sha(kv.Key) == kv.Value), "同一批号再采：第一批 4 个文件逐字节不变（sha256 相同）");
            // 半路失败：第 1 帧的目标已经有人占着 → 报错；这一批已写的第 0 帧删掉，占着的那个文件不动
            string junk = Path.Combine(dir, "rep_b2_001.npy");
            File.WriteAllText(junk, "junk");
            r = grab("b2", 3);
            Check(!Ok(r) && !File.Exists(Path.Combine(dir, "rep_b2_000.npy")) && !File.Exists(Path.Combine(dir, "rep_b2_000.txt")) && File.ReadAllText(junk) == "junk" && !File.Exists(Path.Combine(dir, "rep_b2_002.npy"))
                  && Directory.GetFiles(dir, "*.part").Length == 0, "半路失败：删掉这一批已写的，不碰别人的文件，不留 .part");
            Check(first.All(kv => File.Exists(kv.Key) && Sha(kv.Key) == kv.Value), "半路失败：第一批仍逐字节不变");
            Dictionary<string, object> a = grab(null, 1), b = grab(null, 1);
            Check(Ok(a) && Ok(b) && (string)a["batch"] != (string)b["batch"] && File.Exists(Path.Combine(dir, (string)O(((object[])a["records"])[0], "path"))) && File.Exists(Path.Combine(dir, (string)O(((object[])b["records"])[0], "path"))),
                "不给批号：两次同名 grab 各生成一个批号，两批都在（" + (Ok(a) ? (string)a["batch"] : Err(a)) + "、" + (Ok(b) ? (string)b["batch"] : Err(b)) + "）");
            Check(!Ok(grab("a/b", 1)), "批号带路径分隔符：拒收");
        }
        finally { Clean(dir); }
    }

    // 取消：读线程当场收 cancel、不回行；正在采的在帧与帧之间停、删掉这一批；cancel 之前排着的开头就回「已取消」；不漏到 cancel 之后的请求
    static void Cancel()
    {
        string dir = TempDir("cancel");
        try
        {
            Send(serve, D("cmd", "cancel"));
            Check(Ok(Rq(D("cmd", "status"))), "空闲时的 cancel：不回行，也不取消之后的请求");
            Send(serve, SlowGrab(dir, "slow", "c1"));
            Send(serve, Shot("preview", 40));
            int written = WaitFiles(dir, 2);
            var sw = Stopwatch.StartNew();
            Send(serve, D("cmd", "cancel"));
            Dictionary<string, object> r1 = Recv(serve);
            double ms = sw.Elapsed.TotalMilliseconds;
            Dictionary<string, object> r2 = Recv(serve);
            Check(written >= 2 && Cancelled(r1) && ms < 1000, "cancel：正在采的 grab（已写 " + written + " 帧）" + ms.ToString("0") + " ms 内回「已取消」");
            Check(Cancelled(r2), "cancel 之前就排着的 preview：开头就回「已取消」");
            Check(NoData(dir), "取消的这一批：已写的 .npy / .txt 都删了，不留 .part");
            Check(Ok(Rq(Shot("preview", 40))), "取消之后照常能采（cancel 不漏到之后的请求）");
        }
        finally { Clean(dir); }
    }

    // 已经配置过时换 25 MHz（向导确认后的受控切换），再换回来
    static void Reconfigure()
    {
        Dictionary<string, object> r = Rq(Probe(2));
        Check(Ok(r) && N(r, "fs_hz") == 25e6 && (int)r["point_factor"] == 2, "再 configure：point_factor 2 → 25 MHz");
        r = Rq(D("cmd", "status"));
        Check(Ok(r) && N(r, "fs_hz") == 25e6 && (int)O(r["locked"], "point_factor") == 2 && (int)O(O(O(r["checks"], "window"), "expected"), "device_point_factor") == 4, "status：锁定 25 MHz，读回检查按 PointFactor 4");
        r = Rq(D("cmd", "window", "t_s", new object[] { 0, 160e-6 }));
        Check(Ok(r) && (bool)r["fits"] && N(r, "fs_hz") == 25e6, "window：不给 point_factor 时用已配置的 25 MHz");
        r = Rq(Shot("preview", 40, 0, 160e-6));
        Check(Ok(r) && N(r, "dt_s") == 4e-8 && ((object[])r["ascan"]).Length == 4001, "25 MHz：160 µs 窗 4001 点、40 ns 一个采样：" + Err(r));
        r = Rq(Shot("preview", 40, 0, 4095 / 25e6));
        Check(!Ok(r) && Err(r).Contains("4095"), "25 MHz 下也是最多 4095 点");
        r = Rq(Probe(1));
        Check(Ok(r) && N(r, "fs_hz") == Fs && Ok(Rq(Shot("preview", 40))), "换回 50 MHz 照常能采");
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

    // 合成 A 扫：sum 按孔（点）/ 底面（平面）对齐相加 ÷ 发射次数，回波在正下方来回的到时上、比单道高一个数量级（16 阵元对齐后约 16 倍）；
    // 不给 sum 没有 ascan_sum；sum 写错拒收
    static void Sum()
    {
        Func<object, int[]> arr = o => ((object[])o).Select(v => Convert.ToInt32(v)).ToArray();
        Dictionary<string, object> q = Shot("preview", 40);
        Dictionary<string, object> r = Rq(q);
        Check(Ok(r) && !r.ContainsKey("ascan_sum"), "不给 sum：没有 ascan_sum");
        foreach (var c in new[] { new { kind = "point", z = 0.05, t = TFbh }, new { kind = "plane", z = 0.07, t = 2 * 0.07 / Cl + 3e-7 } })
        {
            q["sum"] = D("kind", c.kind, "z_m", c.z, "c_mps", Cl);
            r = Rq(q);
            if (!Ok(r)) { Check(false, "preview + sum（" + c.kind + "）：" + Err(r)); continue; }
            int[] s = arr(r["ascan_sum"]), a = arr(r["ascan"]);
            double t0 = N(r, "t0_s"), dt = N(r, "dt_s");
            int k0 = (int)((c.t - 1e-6 - t0) / dt), k1 = (int)((c.t + 1e-6 - t0) / dt), ks = k0, ka = k0;
            for (int k = k0; k <= k1; k++) { if (Math.Abs(s[k]) > Math.Abs(s[ks])) ks = k; if (Math.Abs(a[k]) > Math.Abs(a[ka])) ka = k; }
            Check(s.Length == a.Length && Math.Abs(t0 + ks * dt - c.t) < 0.3e-6 && Math.Abs(s[ks]) > 8 * Math.Abs(a[ka]),
                "合成 A 扫（" + c.kind + "，深 " + c.z * 1e3 + " mm）：峰在 " + ((t0 + ks * dt) * 1e6).ToString("0.00") + " µs（预计 " + (c.t * 1e6).ToString("0.00") + "），峰 " + s[ks] + "，单道 " + a[ka]);
        }
        q["sum"] = D("kind", "plane", "z_m", -0.07, "c_mps", Cl);
        r = Rq(q);
        Check(!Ok(r) && Err(r).Contains("z_m"), "sum 深度为负：拒收（" + Err(r) + "）");
        q["sum"] = D("kind", "cone", "z_m", 0.07, "c_mps", Cl);
        Check(!Ok(Rq(q)), "sum 的 kind 不认识：拒收");
    }

    // 真机上有的两样（td-test-2）：各道相位一致的低频干扰 + 每个通道的 ADC 零点。单道里看得见零点；合成 A 扫带通后照样在孔的到时上、回波前那段干净
    // （不带通时这两样和回波一样按道数涨，F13-380 的孔只有「噪声」的 1.7 倍）。老场景不给这两个键：逐位不变（上面各项照旧过）
    static void FieldNoise()
    {
        Dictionary<string, object> s = Scene();
        var truth = (Dictionary<string, object>)s["truth"];
        truth["common_mode_rms"] = 0.5; truth["dc_offset"] = 300.0;
        Check(Ok(Rq(s)), "场景加低频干扰、ADC 零点：收下");
        Dictionary<string, object> q = Shot("preview", 40);
        q["sum"] = D("kind", "point", "z_m", 0.05, "c_mps", Cl);
        Dictionary<string, object> r = Rq(q);
        Rq(Scene());
        if (!Ok(r)) { Check(false, "preview（低频干扰）：" + Err(r)); return; }
        int[] a = ((object[])r["ascan"]).Select(v => Convert.ToInt32(v)).ToArray(), sum = ((object[])r["ascan_sum"]).Select(v => Convert.ToInt32(v)).ToArray();
        double t0 = N(r, "t0_s"), dt = N(r, "dt_s");
        int kf = (int)((TFbh - t0) / dt), before = (int)((TFbh - 4e-6 - t0) / dt);
        int peak = Enumerable.Range(kf - 50, 100).Max(k => Math.Abs(sum[k])), quiet = Enumerable.Range(before - 50, 100).Max(k => Math.Abs(sum[k]));
        double mean = a.Take(before).Average();
        Check(Math.Abs(mean) > 100, "单道里看得见 ADC 零点（回波前均值 " + mean.ToString("0") + " 计数）");
        Check(peak > 10 * quiet, "合成 A 扫带通后：孔 " + peak + "、回波前 4 µs " + quiet + "（低频干扰和零点滤掉了）");
    }

    // 原地重复帧差分估的噪声 rms ≈ noise_input_rms·10^(G/20)（ADC 噪声、量化只占百分之一二）
    static void Noise()
    {
        string dir = TempDir("noise");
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
        finally { Clean(dir); }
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
        Check(!Ok(Recv(serve)), "请求不是 JSON：报错");
        Dictionary<string, object> q = Shot("grab", 30);
        q["dir"] = Path.GetTempPath(); q["name"] = "a\\b";
        Check(!Ok(Rq(q)), "grab 的 name 带路径分隔符：拒收");
        q = Shot("preview", 30);
        q["mock"] = D("specimen", "nope");
        Check(!Ok(Rq(q)), "场景里没有的试块：报错");
        Check(Ok(Rq(D("cmd", "status"))) && !serve.HasExited, "出错之后进程还在、还能用");
    }

    // 关 stdin（父进程退出时管道也是这样断的）：正在采的回「已取消」、删掉这一批，3 s 内退出（退出码 0），不留僵尸进程
    static void ExitOnEof(bool mock)
    {
        string dir = TempDir("eof");
        try
        {
            if (mock) { Send(serve, SlowGrab(dir, "eof")); WaitFiles(dir, 1); }
            serve.StandardInput.Close();
            if (mock) Check(Cancelled(Recv(serve)), "stdin 关了：正在采的 grab 回「已取消」");
            bool exited = serve.WaitForExit(3000);
            Check(exited && serve.ExitCode == 0, "关 stdin 后 3 s 内退出（退出码 0）");
            if (mock) Check(NoData(dir), "stdin 关了：这一批已写的文件删了");
        }
        finally { Clean(dir); }
    }

    // 单独一个进程：quit 也取消正在采的，再按顺序回 bye、退出
    static void Quit()
    {
        string dir = TempDir("quit");
        Process p = Start("--mock serve");
        try
        {
            Check(Ok(Rq(Scene(), p)) && Ok(Rq(Probe(1), p)), "quit：新进程配置好");
            Send(p, SlowGrab(dir, "q"));
            WaitFiles(dir, 1);
            var sw = Stopwatch.StartNew();
            Send(p, D("cmd", "quit"));
            Dictionary<string, object> r1 = Recv(p), r2 = Recv(p);
            bool exited = p.WaitForExit(3000);
            Check(Cancelled(r1) && r2.ContainsKey("bye") && (bool)r2["bye"] && exited && p.ExitCode == 0 && NoData(dir),
                "quit：正在采的 grab 回「已取消」，再回 {bye:true}，" + sw.ElapsedMilliseconds + " ms 内退出（退出码 0），这一批删了");
        }
        finally { if (!p.HasExited) p.Kill(); Clean(dir); }
    }

    // 大 grab 的峰值内存（审查 #11）：新进程，32 阵元 × 4095 点 × 32 帧，一个整窗的门在 gates_s 里再给一次（向导现在就这样发）。
    // 原来每个门留每帧门内那一段：2 × 32 帧 × 32 × 32 × 4095 × 2 字节 ≈ 537 MB；流式只留一份 double 和（≈ 34 MB）+ 逐帧的垃圾。
    // mock 的内核算一次确定性 FMC 本身就要 ~500 MB（之后读缓存），所以先 1 帧热身，只量 32 帧那次比热身多涨的峰值：
    // 实测（本机）原来 +586 MB、流式 +146 MB（不重复给门时原来 +302、流式 +147）
    static void Memory()
    {
        string dir = TempDir("mem");
        Process p = Start("--mock serve");
        try
        {
            Dictionary<string, object> probe = Probe(1);
            ((Dictionary<string, object>)probe["probe"])["n_el"] = 32;
            Check(Ok(Rq(Scene(), p)) && Ok(Rq(probe, p)), "内存：新进程配置 32 阵元");
            double range = 4094 / Fs;
            Dictionary<string, object> q = Shot("grab", 40, 0, range);
            q["gate_s"] = new object[] { 0, range }; q["gates_s"] = new object[] { new object[] { 0, range } };
            q["frames"] = 1; q["dir"] = dir; q["name"] = "m"; q["batch"] = "w";
            Dictionary<string, object> w = Rq(q, p);
            p.Refresh();
            long warm = p.PeakPagedMemorySize64 >> 20;
            q["frames"] = 32; q["batch"] = "b";
            Dictionary<string, object> r = Rq(q, p);
            p.Refresh();
            long peak = p.PeakPagedMemorySize64 >> 20;
            Console.WriteLine("  Memory：32 阵元 × 4095 点 × 32 帧、整窗门给两遍，TpacGrab 峰值私有内存 " + warm + " → " + peak + " MB（+" + (peak - warm) + "）");
            Check(Ok(w) && Ok(r) && peak - warm < 300, "大 grab 比热身多涨的峰值私有内存 " + (peak - warm) + " MB < 300 MB（原来要多留 ≈ 537 MB 的门内段）：" + Err(w) + Err(r));
            Rq(D("cmd", "quit"), p);
            p.WaitForExit(3000);
        }
        finally { if (!p.HasExited) p.Kill(); Clean(dir); }
    }

    // --parent：父进程没了 = 取消正在采的、关发射、退出
    static void ParentGone()
    {
        string dir = TempDir("parent");
        Process parent = Start("--mock serve"), p = null;   // 「父进程」：一个空等 stdin 的 TpacGrab
        try
        {
            p = Start("--mock --parent " + parent.Id + " serve");
            Check(Ok(Rq(Scene(), p)) && Ok(Rq(Probe(1), p)), "--parent：新进程配置好");
            Send(p, SlowGrab(dir, "p"));
            WaitFiles(dir, 1);
            var sw = Stopwatch.StartNew();
            parent.Kill();
            Dictionary<string, object> r = Recv(p);
            bool exited = p.WaitForExit(3000);
            Check(Cancelled(r) && exited && NoData(dir), "--parent：父进程没了，正在采的 grab 回「已取消」、这一批删了，" + sw.ElapsedMilliseconds + " ms 内退出");
        }
        finally
        {
            if (!parent.HasExited) parent.Kill();
            if (p != null && !p.HasExited) p.Kill();
            Clean(dir);
        }
    }
}
