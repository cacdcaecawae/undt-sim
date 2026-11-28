// TpacGrab.exe：TPAC OEMPA 的隔离采集小进程（UndtSim.exe 不引用 SDK，向导经 stdio 调它；也能单独在命令行里采数）。
//   TpacGrab.exe [--mock] [--scene 场景.json] serve                 常驻：stdin 每行一个 JSON 请求 → stdout 每行一个 JSON 响应，读到 EOF 或 quit 退出
//   TpacGrab.exe [--mock] [--scene 场景.json] <cmd> [--json <JSON 或 @文件>]   一次性：执行一个命令、打印一行，退出码 0 / 1
// 命令：connect、configure、status、window、preview、grab、import（把已有的 .npy + .txt 单帧文件当成一次 grab，不碰设备）、stop、scene（仅 mock）、quit。请求里带 address 时先连接、带 probe 时先配置
// （一次性模式一条命令就能采：grab --json @请求.json）。响应 {"ok":true,…} / {"ok":false,"error":"原因"}；stdout 只出协议行，日志走 stderr。
// 强制接触式单阵元全矩阵（CTFM、TxCount = 1）、原始 RF、不开 TGC / DAC、不平均；configure 之后只有增益、窗（start / range）、PRF 倍数能变。
// 真机部分在 bin\TpacGrabSdk.dll（有 ext\tpac\ 或 UNDT_TPAC_SDK 时 build.bat 才编），运行时加载；没有它 --mock 照常能用。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace TpacGrab
{
    static class Program
    {
        static bool mockMode;
        static string sceneJson;
        static IGrabSource src;
        static GrabConfig cfg;
        static Dictionary<string, object> cfgEcho, info;
        static long seq;

        static int Main(string[] args)
        {
            var o = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
            string cmd = null, json = null;
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--mock") mockMode = true;
                    else if (args[i] == "--scene" && i + 1 < args.Length) sceneJson = File.ReadAllText(args[++i], Encoding.UTF8);
                    else if (args[i] == "--json" && i + 1 < args.Length) { json = args[++i]; if (json.StartsWith("@")) json = File.ReadAllText(json.Substring(1), Encoding.UTF8); }
                    else if (cmd == null && !args[i].StartsWith("--")) cmd = args[i];
                    else throw new ArgumentException("不认识的参数 " + args[i]);
                }
                if (cmd == null) throw new ArgumentException("用法：TpacGrab.exe [--mock] [--scene 场景.json] serve | <connect|configure|status|window|preview|grab|scene> [--json <JSON 或 @文件>]");
            }
            catch (Exception e) when (e is ArgumentException || e is IOException || e is UnauthorizedAccessException)
            {
                o.WriteLine(Json.Write(Fail(e)));
                return 1;
            }
            try
            {
                if (cmd != "serve")
                {
                    Dictionary<string, object> r = Handle(cmd, json);
                    o.WriteLine(Json.Write(r));
                    return (bool)r["ok"] ? 0 : 1;
                }
                // stdin 关了（父进程退出、管道断开）ReadLine 返回 null：走 finally 关发射、断开，不留僵尸进程
                var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                for (string line; (line = input.ReadLine()) != null; )
                {
                    if (line.Trim().Length == 0) continue;
                    Dictionary<string, object> r = Handle(null, line);
                    o.WriteLine(Json.Write(r));
                    if (r.ContainsKey("bye")) break;
                }
                return 0;
            }
            finally
            {
                try { if (src != null) src.Dispose(); }
                catch (Exception e) { Console.Error.WriteLine("TpacGrab：关闭采集源 " + e.Message); }
            }
        }

        static Dictionary<string, object> Fail(Exception e)
        {
            e = e is AggregateException || e is TargetInvocationException ? e.GetBaseException() : e;
            return new Dictionary<string, object> { { "ok", false }, { "error", e.Message } };
        }

        static Dictionary<string, object> Handle(string cmd, string json)
        {
            try
            {
                Dictionary<string, object> q = string.IsNullOrWhiteSpace(json) ? new Dictionary<string, object>() : Json.Read(json);
                cmd = cmd ?? Json.Str(q, "cmd");
                var r = Run(cmd, q);
                r["ok"] = true;
                return r;
            }
            // 协议边界：任何失败都回一行 ok:false（SDK 的 IOException、超时、内核报错、请求格式不对……），进程不退
            catch (Exception e)
            {
                Console.Error.WriteLine("TpacGrab：" + e);
                return Fail(e);
            }
        }

        static IGrabSource Source()
        {
            if (src != null) return src;
            if (mockMode)
            {
                try { return src = new MockSource(sceneJson); }
                catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is BadImageFormatException)
                { throw new InvalidOperationException("--mock 要用 TpacGrab.exe 旁边的 undt.dll（带 ABI 4 标定入口的 64 位版）：先运行 build.bat。" + e.Message); }
            }
            string exe = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string sdk = Environment.GetEnvironmentVariable("UNDT_TPAC_SDK");
            if (string.IsNullOrEmpty(sdk)) sdk = Path.Combine(Path.GetDirectoryName(exe), "ext", "tpac");
            if (!File.Exists(Path.Combine(sdk, "csDriverOEMPA.dll")))
                throw new FileNotFoundException("找不到 TPAC OEMPA SDK 运行库（" + sdk + "\\csDriverOEMPA.dll）：把 SDK 运行库目录拷到 ext\\tpac\\，或设环境变量 UNDT_TPAC_SDK；没有硬件时用 --mock");
            string dll = Path.Combine(exe, "TpacGrabSdk.dll");
            if (!File.Exists(dll)) throw new FileNotFoundException("没有 " + dll + "：有了 ext\\tpac\\ 之后重新运行 build.bat（build.bat grab）才会编真机部分");
            Type t = Assembly.LoadFrom(dll).GetType("TpacGrab.Sdk.SdkSource", true);
            return src = (IGrabSource)Activator.CreateInstance(t, sdk);
        }

        static Dictionary<string, object> Run(string cmd, Dictionary<string, object> q)
        {
            if (!new[] { "connect", "configure", "status", "window", "preview", "grab", "import", "stop", "scene", "quit" }.Contains(cmd)) throw new ArgumentException("不认识的命令 " + (cmd ?? "（请求里没有 cmd）"));
            if (cmd == "quit") return new Dictionary<string, object> { { "bye", true } };
            if (cmd == "window")
            {
                double[] t = Json.Pair(q, "t_s");
                if (t == null) throw new ArgumentException("缺 t_s");
                return Windowing.Plan(t[0], t[1], Json.Num(q, "margin_s", 4e-6), cfg != null ? cfg.PointFactor : (int)Json.Num(q, "point_factor", 1), src != null ? src.MaxPoints : 4095);
            }
            if (cmd == "import") return Import(q);
            IGrabSource s = Source();
            if (cmd == "scene")
            {
                var m = s as MockSource;
                if (m == null) throw new InvalidOperationException("scene 只在 --mock 下有");
                m.SetScene(q);
                return new Dictionary<string, object>();
            }
            Dictionary<string, object> r = null;
            // mock 不用连（Connected 恒真）：第一次用到时补一份设备信息
            if (cmd == "connect" || Json.Has(q, "address") && !s.Connected || info == null && s.Connected)
            {
                info = r = s.Connect(Json.Str(q, "address", ""), Json.Str(q, "hardware", "OEMPAmini"));
                r["max_points"] = s.MaxPoints;
                r["fs_max_hz"] = PwSetup.MaxSampleRate;
            }
            if (cmd == "connect") return new Dictionary<string, object>(r);
            if (cmd == "status" && !s.Connected) return new Dictionary<string, object> { { "connected", false }, { "configured", false }, { "simulated", mockMode } };
            if (!s.Connected) throw new InvalidOperationException("还没连接设备（先 connect）");
            if (cmd == "configure" || Json.Has(q, "probe")) r = Configure(s, q);
            if (cmd == "configure") return r;
            if (cmd == "status")
                return new Dictionary<string, object>
                {
                    { "connected", true }, { "hardware", info["hardware"] }, { "serial", info["serial"] }, { "configured", cfg != null }, { "simulated", mockMode },
                    { "fs_hz", cfg != null ? (object)cfg.Fs : null }, { "max_points", s.MaxPoints },
                    { "checks", cfg != null ? s.Checks() : null }, { "locked", cfgEcho },
                };
            if (cmd == "stop")
            {
                (s as IStoppable)?.Stop();
                return new Dictionary<string, object>();
            }
            return Acquire(s, q, cmd == "grab");
        }

        static Dictionary<string, object> Configure(IGrabSource s, Dictionary<string, object> q)
        {
            object p = Json.Get(q, "probe");
            if (p == null) throw new ArgumentException("缺 probe");
            var c = new GrabConfig
            {
                NEl = (int)Json.Need(p, "n_el"), Pitch = Json.Need(p, "pitch"), Width = Json.Need(p, "width"), F0 = Json.Need(p, "f0"), Bw = Json.Need(p, "bw"),
                Elevation = Json.Num(p, "elevation", 0), FirstElement = (int)Json.Num(p, "first_element", 0), PointFactor = (int)Json.Num(q, "point_factor", 1),
            };
            if (Json.Has(q, "voltage_v")) c.VoltageV = Json.Num(q, "voltage_v");
            if (Json.Has(q, "pulse_width_s")) c.PulseWidthS = Json.Num(q, "pulse_width_s");
            if (c.NEl < 1 || c.NEl > 128 || c.FirstElement < 0 || !(c.Pitch > 0 && c.Width > 0 && c.F0 > 0 && c.Bw > 0) || c.Elevation < 0)
                throw new ArgumentException("probe：n_el 1–128，first_element ≥ 0，pitch / width / f0 / bw 大于 0，elevation ≥ 0");
            if (c.PointFactor != 1 && c.PointFactor != 2) throw new ArgumentException("point_factor 只能是 1（50 MHz）或 2（25 MHz）");
            if (c.VoltageV <= 0 || c.PulseWidthS <= 0) throw new ArgumentException("voltage_v、pulse_width_s 要大于 0");
            s.Configure(c);
            cfg = c;
            cfgEcho = new Dictionary<string, object>
            {
                { "probe", new Dictionary<string, object> { { "n_el", c.NEl }, { "pitch", c.Pitch }, { "width", c.Width }, { "f0", c.F0 }, { "bw", c.Bw }, { "elevation", c.Elevation }, { "first_element", c.FirstElement } } },
                { "point_factor", c.PointFactor }, { "fs_hz", c.Fs }, { "voltage_v", c.VoltageV }, { "pulse_width_s", c.PulseWidthS ?? 0.5 / c.F0 },
                { "mode", "ctfm" }, { "tx_count", 1 }, { "rectification", "signed" },
            };
            return new Dictionary<string, object>(cfgEcho);
        }

        // import：把已有的 PaStudio / TpacGrab 单帧文件（.npy + 同名 .txt）当成一次 grab——拷进数据集目录、算同样的门内指标、回同样的记录片段，
        // 向导的「导入文件夹」和直连采集走同一条路。不碰设备、不要 SDK。文件头没记增益时用请求里的（记录里标 operator_log，不冒充文件头）。
        static Dictionary<string, object> Import(Dictionary<string, object> q)
        {
            object[] files = Json.Get(q, "files") as object[];
            string dir = Json.Str(q, "dir"), name = Json.Str(q, "name");
            if (files == null || files.Length == 0 || string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) throw new ArgumentException("import 要 files（.npy 路径）、dir 和 name");
            Directory.CreateDirectory(dir);
            int el = (int)Json.Num(q, "element", -1);
            GateStats st = null;
            var records = new List<object>();
            foreach (object o in files)
            {
                string path = o as string, hdr = Path.ChangeExtension(path, ".txt");
                if (path == null || !File.Exists(path) || !File.Exists(hdr)) throw new FileNotFoundException("找不到 " + path + " 或它旁边的同名 .txt 文本头");
                var h = new Dictionary<string, string>();
                foreach (string line in File.ReadAllLines(hdr, Encoding.UTF8))
                {
                    int k = line.IndexOf('=');
                    if (k > 0 && !line.TrimStart().StartsWith("#")) h[line.Substring(0, k).Trim()] = line.Substring(k + 1).Trim();
                }
                Func<string, string> need = k => { string v; if (!h.TryGetValue(k, out v)) throw new InvalidDataException(Path.GetFileName(hdr) + "：缺 " + k); return v; };
                Func<string, double, double> num = (k, d) => { string v; return h.TryGetValue(k, out v) ? double.Parse(v, CultureInfo.InvariantCulture) : d; };
                int rx = int.Parse(need("rx"), CultureInfo.InvariantCulture), shots = int.Parse(need("angles"), CultureInfo.InvariantCulture), ns = int.Parse(need("samples"), CultureInfo.InvariantCulture);
                string mode;
                h.TryGetValue("mode", out mode);
                if (need("dtype") != "int16" || rx != shots || mode == null || !mode.StartsWith("ctfm") || num("tx_count", 1) != 1 || num("tfm_step", 1) != 1 || num("fmc", 1) != 1)
                    throw new InvalidDataException(Path.GetFileName(path) + "：不是单阵元发射的方阵 FMC（要 int16、rx = angles、mode = ctfm、tx_count = 1、tfm_step = 1）");
                byte[] raw = File.ReadAllBytes(path);
                int head = raw.Length - rx * shots * ns * 2;      // .npy：数据在文件末尾，前面是对齐过的头
                if (head < 10 || raw[0] != 0x93) throw new InvalidDataException(Path.GetFileName(path) + "：不是 " + rx + " × " + shots + " × " + ns + " 的 int16 .npy");
                string hw;
                h.TryGetValue("hardware", out hw);
                bool hasGain = h.ContainsKey("gain_analog_db");
                if (!hasGain && !Json.Has(q, "gain_analog_db")) throw new ArgumentException(Path.GetFileName(hdr) + " 没记增益：请在请求里给 gain_analog_db（按操作记录）");
                var f = new GrabFrame
                {
                    N = rx, Samples = ns, T0 = double.Parse(need("t0_s"), CultureInfo.InvariantCulture) + num("time_zero_s", 0), Dt = 1 / double.Parse(need("fs_hz"), CultureInfo.InvariantCulture),
                    GainAnalog = hasGain ? num("gain_analog_db", 0) : Json.Need(q, "gain_analog_db"), GainDigital = hasGain ? num("gain_digital_db", 0) : Json.Num(q, "gain_digital_db", 0),
                    Data = new short[rx * shots * ns], Hardware = hw ?? "", Simulated = num("simulated", 0) != 0, GainReadback = hasGain,
                    EffectiveBits = hw == "OEMPAmini" || hw == "OEMPAmax" ? 14 : 16,   // 同 pastudio.py：mini / max 的 FMC 是 14 位
                };
                Buffer.BlockCopy(raw, head, f.Data, 0, f.Data.Length * 2);
                if (st == null) st = new GateStats(Json.Pair(q, "gate_s"), el >= 0 && el < rx ? el : rx / 2);
                st.Add(f);
                var rec = GrabFile.Save(f, dir, name + "_" + records.Count.ToString("000", CultureInfo.InvariantCulture) + ".npy",
                    new GrabConfig { NEl = rx, Pitch = num("pitch_m", 0), FirstElement = (int)num("element_offset", 0) });
                if (!hasGain) foreach (string k in new[] { "gain_analog_db", "gain_digital_db" }) ((Dictionary<string, object>)rec[k])["source"] = "operator_log";
                records.Add(rec);
            }
            GrabFrame f0 = st.First;
            return new Dictionary<string, object>
            {
                { "t0_s", f0.T0 }, { "dt_s", f0.Dt }, { "full_scale", f0.FullScale }, { "ascan", st.Ascan() }, { "gain_analog_db", f0.GainAnalog }, { "gain_digital_db", f0.GainDigital },
                { "gain_readback", f0.GainReadback }, { "n_el", f0.N }, { "records", records }, { "metrics", st.Result() },
            };
        }

        static Dictionary<string, object> Acquire(IGrabSource s, Dictionary<string, object> q, bool grab)
        {
            if (cfg == null) throw new InvalidOperationException("还没配置探头（先 configure）");
            var shot = new GrabShot
            {
                GainAnalog = Json.Need(q, "gain_analog_db"), GainDigital = Json.Num(q, "gain_digital_db", 0), Start = Json.Need(q, "start_s"), Range = Json.Need(q, "range_s"),
                PrfScale = Json.Num(q, "prf_scale", 1), Mock = Json.Get(q, "mock") as Dictionary<string, object>,
            };
            if (shot.Start < 0 || !(shot.Range > 0)) throw new ArgumentException("start_s 不能为负，range_s 要大于 0");
            if (!(shot.PrfScale > 0 && shot.PrfScale <= 1)) throw new ArgumentException("prf_scale 要在 (0, 1]（0.5 = PRF 减半）");
            if (Math.Abs(shot.GainAnalog) > 120 || Math.Abs(shot.GainDigital) > 120) throw new ArgumentException("增益超出 ±120 dB");
            // 点数含两头；设备会把超出的悄悄截掉（mini FMC 4095 点），这里先报，不让范围被缩短
            if ((int)Math.Round(shot.Range * cfg.Fs) + 1 > s.MaxPoints)
                throw new ArgumentException(string.Format(CultureInfo.InvariantCulture, "A 扫最多 {0} 点：{1:0.##} MHz 下范围最多 {2:0.##} µs，现在要 {3:0.##} µs。用 window 命令算延迟窗，或把 point_factor 设成 2（25 MHz）",
                    s.MaxPoints, cfg.Fs / 1e6, (s.MaxPoints - 1) / cfg.Fs * 1e6, shot.Range * 1e6));
            int frames = grab ? (int)Json.Num(q, "frames", 32) : 1, el = (int)Json.Num(q, "element", cfg.NEl / 2);
            if (frames < 1 || frames > 1000) throw new ArgumentException("frames 要在 1–1000");
            if (el < 0 || el >= cfg.NEl) throw new ArgumentException("element 要在 0–" + (cfg.NEl - 1));
            string dir = null, name = null;
            if (grab)
            {
                dir = Json.Str(q, "dir");
                name = Json.Str(q, "name");
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) throw new ArgumentException("grab 要 dir 和 name");
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("name 不能含路径分隔符或文件名非法字符");
                Directory.CreateDirectory(dir);
            }
            var st = new GateStats(Json.Pair(q, "gate_s"), el);
            var records = new List<object>();
            s.Acquire(shot, frames, f =>
            {
                st.Add(f);
                if (grab) records.Add(GrabFile.Save(f, dir, name + "_" + records.Count.ToString("000", CultureInfo.InvariantCulture) + ".npy", cfg));
            });
            if (st.First == null) throw new InvalidOperationException("没有采到帧");
            GrabFrame f0 = st.First;
            Dictionary<string, object> m = st.Result();
            var r = new Dictionary<string, object>
            {
                { "t0_s", f0.T0 }, { "dt_s", f0.Dt }, { "full_scale", f0.FullScale }, { "ascan", st.Ascan() }, { "element", el },
                { "gain_analog_db", f0.GainAnalog }, { "gain_digital_db", f0.GainDigital }, { "gain_readback", f0.GainReadback },
            };
            if (grab) { r["records"] = records; r["metrics"] = m; }
            else { r["peak_gate"] = m["peak_gate"]; r["clip_gate"] = m["clip_gate"]; r["clip_any"] = m["clip_any"]; r["seq"] = ++seq; }
            return r;
        }
    }

    /// <summary>真机源另有「关发射」：预览停下时向导发 stop（不发的话 5 s 没人取帧也自己关）。</summary>
    public interface IStoppable { void Stop(); }
}
