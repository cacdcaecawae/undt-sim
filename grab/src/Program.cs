// TpacGrab.exe：TPAC OEMPA 的隔离采集小进程（UndtSim.exe 不引用 SDK，向导经 stdio 调它；也能单独在命令行里采数）。
//   TpacGrab.exe [--mock] [--scene 场景.json] [--parent <pid>] serve                                 常驻：stdin 每行一个 JSON 请求 → stdout 每行一个 JSON 响应
//   TpacGrab.exe [--mock] [--scene 场景.json] [--parent <pid>] <cmd> [--json <JSON 或 @文件>]   一次性：执行一个命令、打印一行，退出码 0 / 1
// stdout 只出协议行（ASCII，非 ASCII 转 \uXXXX），日志走 stderr。响应 {"ok":true,…} / {"ok":false,"error":"原因"}；被取消的是 {"ok":false,"error":"已取消","cancelled":true}。
// serve：stdin 由单独的读线程收进队列，主线程按顺序一条一条做，每条请求回一行、按顺序（cancel 除外）。
//   读线程给 cancel 以外的每一行编号（1、2、…）。{"cmd":"cancel"}：读线程当场处理、不回行，把取消线设到已读到的最大编号；编号 ≤ 取消线的请求都算取消：
//     正在做的 preview / grab / import 在帧与帧之间（等帧时每 0.1 s）停下、关发射、删掉这一批已写的文件，回「已取消」；还排着的开头就回「已取消」、不碰设备
//     （quit、stop 除外：stop 总是关发射）。没有请求在做时发 cancel 什么也不取消；cancel 之后读到的请求不受影响。
//   quit、stdin 关了（EOF）、父进程没了：取消线设到无穷大。quit 按顺序回 {"bye":true} 后退出；EOF：排着的都回「已取消」后退出。
//   --parent <pid>：那个进程没了 = 全部取消、排着的不再做，退出；启动时它就不在 → 报错、退出码 1。
//   每条退出路径（quit、EOF、父进程没了、异常）都先关发射（SDK 能读回时读回确认）再断开设备。
// 命令（请求里带 address 时先连接、带 probe 时先配置，一次性模式一条命令就能采：grab --json @请求.json）：
//   connect   {address, hardware="OEMPAmini"} → {hardware, serial, elements, aperture, sdk_version, simulated, max_points, fs_max_hz}
//   configure {probe:{n_el, pitch, width, f0, bw, elevation=0, first_element=0}, point_factor=1|2, voltage_v?, pulse_width_s?}
//             → 锁定的参数 {probe, point_factor, fs_hz, voltage_v, pulse_width_s, mode:"ctfm", tx_count:1, rectification:"signed"}
//             （tx_count:1 是 configure 写进设备的默认发法；每条 preview / grab 可以用 tx_plan 换）。
//             已经配置过时先关发射再换（换 25 MHz 就这样）；失败后算没配置。每个 cycle 要收的阵元数超过设备的 aperture 时报错。
//   status    → {connected, configured, simulated, hardware, serial, fs_hz, max_points, locked, checks, emission_off_pending}。checks（没配置时 null）：
//             tgc_off、averaging_off、raw_rf、tx_plan、rx_aperture、window、high_voltage_v、gain 各一个 {state: confirmed|mismatch|unsupported, value, expected,
//             source: readback|setup_file|mock, note}（见 Readback），status 逐 cycle 的项查全部 cycle（preview / grab 开发射前：配置后第一次写、
//             换发法时也查全部，之后只改增益 / 窗 / PRF 每项抽查 8 个 cycle，note 写「抽查 k / n」，记录的 config.checks 就是这份）。有 mismatch 时 preview / grab 拒采，error 里点名
//             （源在开发射前查；这里对每一帧再查一道）。gain：value / expected = {analog_db, digital_db}；各 cycle 读回不同 = mismatch，
//             都相同但和设的不同（设备量化）= confirmed、记录读回值（preview / grab 回的 gain_analog_db / gain_digital_db 也是它）。
//             emission_off_pending = 关发射还没确认（见 stop）。
//             tx_plan：每个 cycle 发的阵元 = 这一次发射的组（探头上的绝对号）、发射延时 0（读得回时）；FMC 开着、cycle 数 = 发射次数 × 每次的 cycle 数。
//             value / expected = {fmc, cycles, cycle, tx_elements, delays_s}，cycle = 第一个不符的 cycle（都符时 0），tx_elements / delays_s 是那个 cycle 的。
//   window   {t_s:[起, 止], margin_s=4e-6, point_factor?} → {start_s, range_s, points, fs_hz, fits, suggest_point_factor}。不碰设备，连接前就能用：
//             point_factor 不给时用已配置的，再没有就 1；没连接时按 4095 点。
//   preview   {gain_analog_db, gain_digital_db=0, start_s, range_s, prf_scale=1, element=n_el/2, tx_plan?, sum?, gate_s?, gates_s?, mock?}
//             → {t0_s, dt_s, full_scale, ascan, ascan_sum?, element, gain_analog_db, gain_digital_db, gain_readback, peak_gate, clip_gate, clip_any,
//                rms_gate, peak_gate_by_gate, clip_gate_by_gate, rms_gate_by_gate, seq}（单帧，by_gate 按门的顺序）
//             tx_plan = {first=0, count=1, step=1}（CTFM，同 PaStudio）：第 a 次发射 = 子孔径里 first + a·step … first + a·step + count − 1 号阵元同时发、延时 0、脉宽同前，
//             每次都收整个子孔径（> 64 个阵元时同单阵元：每次两个 cycle 各收一半）；发射次数 = (n_el − first − count) // step + 1；count ≤ 64（且不超过设备的 aperture）。
//             不给 = 单阵元全矩阵，行为和文件同原来。ascan = element 收、组中心离它最近的那次发射（单阵元时 = 自发自收）。
//             sum = {kind: plane | point, z_m, x_m=0, c_mps}（可省）：响应多一条 ascan_sum = 全部发收对按这个回波（平底面 / 探头正中下方 x_m 的一个点）的几何
//             对齐后相加、÷ 发射次数、按探头频带带通（平均帧；时间轴 = 正下方来回的到时；见 SumSpec）。单道回波太弱时看它：Φ160 × 420 底波单道 3 倍噪声、对齐相加 75 倍。
//             只影响 ascan_sum，不影响门内指标、存盘。
//   grab      preview 的字段 + {frames=32, dir, name, batch?} → {t0_s, dt_s, full_scale, ascan, element, gain_analog_db, gain_digital_db, gain_readback,
//             records, metrics, metrics_by_gate, batch}。文件 <name>_<batch>_<NNN>.npy + .txt（batch 不给时生成：时间 + 计数）；先写 .part 再改名，
//             从不覆盖（同名已有就报错）；半路失败 / 取消时删掉这一批写过的。接不接受这一批由客户端定，不要的它自己删。
//             .npy 是 PaStudio 布局 (n_rx, n_shots, n_t) int16（axis_order "pastudio"，undt.pastudio 解成 (发射, 接收, 采样)）；.txt 头 rx = n_rx、angles = n_shots、
//             mode=ctfm、tx_first、tx_count、tfm_step（同 PaStudio）。记录的 tx_rx_map：count > 1 或 step > 1 时 {kind:"ctfm_group", tx_first, tx_count, step}，
//             否则 {kind:"ctfm_single_element", tx_first}；阵元号都是子孔径里的（探头上的起点在 config.element_offset）。
//   import    {files:[.npy 路径], dir, name, batch?, element?, gate_s?, gates_s?, gain_analog_db?, gain_digital_db?}
//             → {t0_s, dt_s, full_scale, ascan, gain_analog_db, gain_digital_db, gain_readback, n_el, records, metrics, metrics_by_gate, batch}：
//             把已有的 .npy + 同名 .txt 当一次 grab（不碰设备，存法同 grab）。.npy 头逐项查（GrabFile.ReadNpy）；mode 只收 ctfm（ctfm_wedge 等拒收）；
//             发法按头里的 tx_first / tx_count / tfm_step（没写 = 0 / 1 / 1，同 tx_plan 的规矩），angles 要正好是它的发射次数、rx = 子孔径阵元数；
//             bit_size 只收线性的 Bits8 / 12 / 16；effective_bits 文件头有就用（1–16 的整数），没有按 bit_size + 型号（同 pastudio.py）；
//             tcg_on_rf / averaging_count 文件头有且不是 0 / 1 拒收，没有（PaStudio 的 .mat 不记）照收、记成不知道：config.readback 的那项
//             value = null、state = unsupported、source = file_header_missing（记录的 tcg_on_rf / averaging 是契约必填，照写 false / 1），存的 .txt 也不写这两个键；
//             增益逐项：文件头有 = file_header，没有就要请求里给 = operator_log，两边都没有报错；文件头的 source_* 进 record.config。
//   stop      → {}：关发射（预览停下时发；不发的话 5 s 没人取帧也自己关）。连着时每次都真的关一次、读回 IsPulserEnabled 是关的才回 ok；
//             关不掉 / 读回没确认回 ok:false，emission_off_pending 变 true：之后 preview / grab 先重试关发射，还关不掉就拒采（不开发射），
//             每次 stop 都重试硬件，空闲时每秒自动重试，确认关了才清。断开、退出照旧关发射并读回确认。
//   scene     （仅 mock）{truth, materials, specimens, checks?, device?} → {}：换场景；checks = {键: "mismatch"|"unsupported"|"confirmed"} 强制读回检查的状态；
//             device = {fail_off: 接下来几次关发射失败, gain_step_db: 增益读回按这个步进量化, gain_cycle_delta_db: 最后一个 cycle 的模拟增益读回多这么多}（模拟设备故障）。
//   quit      → {bye:true}
// 门：gate_s（一个）在前、gates_s（[[起, 止], …]）接着；闭区间：第 k 个采样在门里当且仅当 起 ≤ t0 + k·dt ≤ 止。metrics = 第一个门（没给门时整个窗）
//   + clip_any；metrics_by_gate 每个门一份 {clip_gate, peak_gate, rms_gate, snr_gate_db, frame_corr_min, jitter_samples, noise_rms}（没给门时 []）。
//   rms_gate = 平均帧门内全部发收对（全部发射 × 全部接收）的 RMS（计数）；noise_rms = 帧间差分估的单帧噪声（≥ 2 帧才有，否则 null）；
//   jitter_samples 读每次发射「自发自收」那一道（收发射组正中间的阵元）。
// 门内指标流式算（只累加和、削波数），≥ 2 帧的帧间相关 / 抖动 / 噪声从已落盘的帧读第二遍；采样范围相同的门只算一份。
// 记录（契约 v2 record）：tcg_on_rf = 读回值（读不回时是设置文件保证的 false；import 的文件头没记时是不知道，见 import），averaging = {1, none}；来源在 record.config：
//   {readback:{tcg_on_rf, averaging: {value, state, source}, gain_analog_db, gain_digital_db: {value, source}}, checks（grab：整份读回检查）,
//    element_offset, hardware, serial, batch, seq, source_*（import）}。
// 每条 preview / grab 都是新的帧边界：收到请求之前就开始拼的帧不要（同一组设置连着预览时不交出旧帧）；改了设置（增益 / 窗 / PRF / 发法）后
// 设备序列整份重写、重新读回检查，第一帧也不要。
// 强制接触式 CTFM（默认单阵元全矩阵，tx_plan 可以一组同时发）、原始 RF、不开 TGC / DAC、不平均；configure 之后只有增益、窗（start / range）、PRF 倍数、发法能变。
// 真机部分在 bin\TpacGrabSdk.dll（有 ext\tpac\ 或 UNDT_TPAC_SDK 时 build.bat 才编），运行时加载；没有它 --mock 照常能用。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

namespace TpacGrab
{
    static class Program
    {
        static bool mockMode;
        static string sceneJson;
        static IGrabSource src;
        static GrabConfig cfg;
        static Dictionary<string, object> cfgEcho, info;
        static long seq, batches;
        // 取消线：编号 ≤ 它的请求都算取消（cancel：设到已读到的最大编号；quit、EOF、父进程没了：long.MaxValue）。读线程、父进程线程写，主线程读
        static long cancelMark;
        static volatile bool parentGone;

        static int Main(string[] args)
        {
            var o = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            // stderr 只是诊断：父进程没了时管道断开、写不进去，不能让关发射、断开那条退出路径跟着抛出去
            Console.SetError(new QuietWriter(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true }));
            string cmd = null, json = null;
            Process parent = null;
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--mock") mockMode = true;
                    else if (args[i] == "--scene" && i + 1 < args.Length) sceneJson = File.ReadAllText(args[++i], Encoding.UTF8);
                    else if (args[i] == "--json" && i + 1 < args.Length) { json = args[++i]; if (json.StartsWith("@")) json = File.ReadAllText(json.Substring(1), Encoding.UTF8); }
                    else if (args[i] == "--parent" && i + 1 < args.Length) parent = Parent(args[++i]);
                    else if (cmd == null && !args[i].StartsWith("--")) cmd = args[i];
                    else throw new ArgumentException("不认识的参数 " + args[i]);
                }
                if (cmd == null) throw new ArgumentException("用法：TpacGrab.exe [--mock] [--scene 场景.json] [--parent <pid>] serve | <connect|configure|status|window|preview|grab|import|stop|scene> [--json <JSON 或 @文件>]");
            }
            catch (Exception e) when (e is ArgumentException || e is IOException || e is UnauthorizedAccessException)
            {
                o.WriteLine(Json.Write(Fail(e)));
                return 1;
            }
            var queue = new BlockingCollection<Tuple<long, long, string>>();
            if (parent != null)
                new Thread(() =>
                {
                    // 线程顶层：异常穿出去会不走 finally 直接结束进程（发射可能还开着），所以全接住
                    try { parent.WaitForExit(); }
                    catch (Exception e) { Console.Error.WriteLine("TpacGrab：等不了父进程 " + e.Message); return; }
                    Console.Error.WriteLine("TpacGrab：父进程 " + parent.Id + " 没了：取消、关发射、退出");
                    parentGone = true;
                    Cancel(long.MaxValue);
                    try { queue.CompleteAdding(); } catch (ObjectDisposedException) { }
                }) { IsBackground = true, Name = "父进程" }.Start();
            try
            {
                if (cmd != "serve")
                {
                    Dictionary<string, object> r = Handle(cmd, json, 1, Stopwatch.GetTimestamp());
                    o.WriteLine(Json.Write(r));
                    return (bool)r["ok"] ? 0 : 1;
                }
                // 读 stdin 单独一个线程：主线程在采集时 cancel 也能当场收到；客户端往 stdin 写永远不会因为我们忙而堵住
                new Thread(() => Read(queue)) { IsBackground = true, Name = "stdin" }.Start();
                foreach (Tuple<long, long, string> q in queue.GetConsumingEnumerable())
                {
                    if (parentGone) break;   // 没人收了：排着的不再做
                    Dictionary<string, object> r = Handle(null, q.Item3, q.Item1, q.Item2);
                    o.WriteLine(Json.Write(r));   // 父进程没了时管道断开：IOException → 下面的 catch，照样走 finally
                    if (r.ContainsKey("bye")) break;
                }
                return 0;
            }
            // 有 catch，finally 才一定跑（未处理的异常不保证跑 finally）：任何异常都先关发射、断开再退
            catch (Exception e)
            {
                Console.Error.WriteLine("TpacGrab：" + e);
                return 1;
            }
            finally
            {
                try { if (src != null) src.Dispose(); }
                catch (Exception e) { Console.Error.WriteLine("TpacGrab：关闭采集源 " + e.Message); }
            }
        }

        static Process Parent(string pid)
        {
            int id;
            if (!int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out id)) throw new ArgumentException("--parent 要是进程号");
            try { return Process.GetProcessById(id); }
            catch (ArgumentException) { throw new ArgumentException("--parent 的进程 " + id + " 已经不在了"); }
        }

        // stdin 读线程：cancel 当场处理（不进队列、不回行），quit 进队列后不再读；EOF / 读不了 = 全部取消
        static void Read(BlockingCollection<Tuple<long, long, string>> queue)
        {
            try
            {
                var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                long no = 0;
                for (string line; (line = input.ReadLine()) != null; )
                {
                    if (line.Trim().Length == 0) continue;
                    long ticks = Stopwatch.GetTimestamp();
                    string c = Peek(line);
                    if (c == "cancel") { Cancel(no); continue; }
                    no++;
                    if (c == "quit") Cancel(long.MaxValue);
                    queue.Add(Tuple.Create(no, ticks, line));
                    if (c == "quit") return;
                }
                Cancel(long.MaxValue);
            }
            catch (Exception e)   // 线程顶层（同父进程线程）：读不了就当 EOF
            {
                Console.Error.WriteLine("TpacGrab：读 stdin " + e.Message);
                Cancel(long.MaxValue);
            }
            finally { try { queue.CompleteAdding(); } catch (ObjectDisposedException) { } }
        }

        // 只为在读线程上认出 cancel / quit：别的请求（scene 能很大）不整个解析两遍；格式不对的交给主线程回错
        static string Peek(string line)
        {
            if (line.IndexOf("cancel", StringComparison.Ordinal) < 0 && line.IndexOf("quit", StringComparison.Ordinal) < 0) return null;
            try { return Json.Str(Json.Read(line), "cmd"); }
            catch (Exception) { return null; }
        }

        static void Cancel(long upTo)
        {
            for (long cur; (cur = Interlocked.Read(ref cancelMark)) < upTo; )
                if (Interlocked.CompareExchange(ref cancelMark, upTo, cur) == cur) return;
        }

        static Dictionary<string, object> Fail(Exception e)
        {
            e = e is AggregateException || e is TargetInvocationException ? e.GetBaseException() : e;
            return new Dictionary<string, object> { { "ok", false }, { "error", e.Message } };
        }

        static Dictionary<string, object> Handle(string cmd, string json, long no, long ticks)
        {
            try
            {
                Dictionary<string, object> q = string.IsNullOrWhiteSpace(json) ? new Dictionary<string, object>() : Json.Read(json);
                cmd = cmd ?? Json.Str(q, "cmd");
                Func<bool> cancelled = () => no <= Interlocked.Read(ref cancelMark);
                if (cmd != "quit" && cmd != "stop" && cancelled()) throw new OperationCanceledException("已取消");   // cancel 之前就排着的：开头就停
                var r = Run(cmd, q, cancelled, ticks);
                r["ok"] = true;
                return r;
            }
            // 协议边界：任何失败都回一行 ok:false（SDK 的 IOException、超时、内核报错、请求格式不对……），进程不退
            catch (Exception e)
            {
                Exception b = e is AggregateException || e is TargetInvocationException ? e.GetBaseException() : e;
                if (b is OperationCanceledException) return new Dictionary<string, object> { { "ok", false }, { "error", "已取消" }, { "cancelled", true } };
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

        static Dictionary<string, object> Run(string cmd, Dictionary<string, object> q, Func<bool> cancelled, long ticks)
        {
            if (cmd == "cancel") throw new ArgumentException("cancel 只在 serve 里用（读线程当场处理、不回行）");
            if (!new[] { "connect", "configure", "status", "window", "preview", "grab", "import", "stop", "scene", "quit" }.Contains(cmd)) throw new ArgumentException("不认识的命令 " + (cmd ?? "（请求里没有 cmd）"));
            if (cmd == "quit") return new Dictionary<string, object> { { "bye", true } };
            if (cmd == "window")
            {
                double[] t = Json.Pair(q, "t_s");
                if (t == null) throw new ArgumentException("缺 t_s");
                double pf = Json.Num(q, "point_factor", cfg != null ? cfg.PointFactor : 1);
                if (pf != 1 && pf != 2) throw new ArgumentException("point_factor 只能是 1（50 MHz）或 2（25 MHz）");
                return Windowing.Plan(t[0], t[1], Json.Num(q, "margin_s", 4e-6), (int)pf, src != null && src.Connected ? src.MaxPoints : 4095);
            }
            if (cmd == "import") return Import(q, cancelled);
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
                    { "checks", cfg != null ? s.Checks() : null }, { "locked", cfgEcho }, { "emission_off_pending", s is IStoppable p && p.OffPending },
                };
            if (cmd == "stop")
            {
                (s as IStoppable)?.Stop();   // 关不掉、读回没确认时抛出去 = 回 ok:false（原来第二次 stop 不碰硬件就回成功）
                return new Dictionary<string, object>();
            }
            return Acquire(s, q, cmd == "grab", cancelled, ticks);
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
            // 一个 cycle 收的阵元数（> 64 时分两半收，PwSetup.RxGroup）不能超过设备一次能收的（ApertureCount）
            int rx = new PwSetup { Elements = c.NEl }.RxGroup, ap = Aperture();
            if (ap > 0 && rx > ap) throw new ArgumentException("n_el = " + c.NEl + "：每个 cycle 要收 " + rx + " 个阵元，设备一次最多收 " + ap + " 个（ApertureCount）");
            cfg = null;          // 再配置时：源先关发射；失败了就算没配置，不留半新半旧的参数
            cfgEcho = null;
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

        // 设备报的 ApertureCount（一次能激发 / 接收的阵元数）；还没连接、没报时 0 = 不查
        static int Aperture() { return info != null && info.ContainsKey("aperture") ? Convert.ToInt32(info["aperture"], CultureInfo.InvariantCulture) : 0; }

        // 一次 grab / import 的批号：请求给了就用（只查是不是合法的文件名片段），不给时生成（时间 + 进程内计数）；不覆盖由 GrabFile.Save 保证
        static string Batch(Dictionary<string, object> q)
        {
            string b = Json.Str(q, "batch");
            if (b == null) return DateTime.Now.ToString("yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture) + "-" + Interlocked.Increment(ref batches).ToString(CultureInfo.InvariantCulture);
            if (b.Length == 0 || b.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("batch 不能为空、不能含路径分隔符或文件名非法字符");
            return b;
        }

        static string FileName(string name, string batch, int k) { return name + "_" + batch + "_" + k.ToString("000", CultureInfo.InvariantCulture) + ".npy"; }

        static void Delete(List<string> created)
        {
            foreach (string p in created)
                try { File.Delete(p); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Console.Error.WriteLine("TpacGrab：删这一批的文件 " + p + "：" + e.Message); }
        }

        // import：把已有的 PaStudio / TpacGrab 单帧文件（.npy + 同名 .txt）当成一次 grab——拷进数据集目录、算同样的门内指标、回同样的记录片段，
        // 向导的「导入文件夹」和直连采集走同一条路。不碰设备、不要 SDK。
        static Dictionary<string, object> Import(Dictionary<string, object> q, Func<bool> cancelled)
        {
            object[] files = Json.Get(q, "files") as object[];
            string dir = Json.Str(q, "dir"), name = Json.Str(q, "name");
            if (files == null || files.Length == 0 || string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) throw new ArgumentException("import 要 files（.npy 路径）、dir 和 name");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("name 不能含路径分隔符或文件名非法字符");
            string batch = Batch(q);
            if (cancelled()) throw new OperationCanceledException("已取消");
            Directory.CreateDirectory(dir);
            int el = (int)Json.Num(q, "element", -1);
            GateStats st = null;
            var records = new List<object>();
            var created = new List<string>();
            try
            {
                foreach (object o in files)
                {
                    if (cancelled()) throw new OperationCanceledException("已取消");
                    string path = o as string;
                    if (path == null) throw new ArgumentException("files 里要是路径字符串");
                    string hdr = Path.ChangeExtension(path, ".txt"), fn = Path.GetFileName(path);
                    if (!File.Exists(path) || !File.Exists(hdr)) throw new FileNotFoundException("找不到 " + path + " 或它旁边的同名 .txt 文本头");
                    var h = new Dictionary<string, string>();
                    foreach (string line in File.ReadAllLines(hdr, Encoding.UTF8))
                    {
                        int k = line.IndexOf('=');
                        if (k > 0 && !line.TrimStart().StartsWith("#")) h[line.Substring(0, k).Trim()] = line.Substring(k + 1).Trim();
                    }
                    Func<string, string> opt = k => { string v; return h.TryGetValue(k, out v) ? v : null; };
                    Func<string, string> need = k => opt(k) ?? throw new InvalidDataException(Path.GetFileName(hdr) + "：缺 " + k);
                    Func<string, double, double> num = (k, d) => { string v = opt(k); return v != null ? double.Parse(v, CultureInfo.InvariantCulture) : d; };
                    int rx = int.Parse(need("rx"), CultureInfo.InvariantCulture), shots = int.Parse(need("angles"), CultureInfo.InvariantCulture), ns = int.Parse(need("samples"), CultureInfo.InvariantCulture);
                    string mode = opt("mode");
                    if (mode != "ctfm")
                        throw new InvalidDataException(fn + "：mode = " + (mode ?? "（没写）") + "，只收接触式单阵元全矩阵（mode = ctfm）" + (mode != null && mode.StartsWith("ctfm") ? "；" + mode + " 不是接触式 CTFM，不能记成接触式数据" : ""));
                    if (need("dtype") != "int16" || num("fmc", 1) != 1) throw new InvalidDataException(fn + "：不是 int16 的全矩阵数据（要 dtype = int16、fmc = 1）");
                    // 发法照头里的写法（PaStudio 的键），规矩同请求的 tx_plan；数据形状要和它对得上：angles = 发射次数，不能多一次少一次
                    TxPlan tx = TxPlan.Make(num("tx_first", 0), num("tx_count", 1), num("tfm_step", 1), rx, fn + " 的 tx_first / tx_count / tfm_step");
                    if (shots != tx.Shots(rx))
                        throw new InvalidDataException(fn + "：angles = " + shots + "，按 rx = " + rx + "、tx_first = " + tx.First + "、tx_count = " + tx.Count + "、tfm_step = " + tx.Step + " 应该是 " + tx.Shots(rx) + " 次发射");
                    if (num("tcg_on_rf", 0) != 0 || num("averaging_count", 1) != 1) throw new InvalidDataException(fn + "：文件头记着 TCG 作用在 RF 上或做了平均，不是原始 RF");
                    short[] data = GrabFile.ReadNpy(path, rx, shots, ns);
                    string hw = opt("hardware") ?? "", bitSize = opt("bit_size") ?? "Bits16";
                    // bit_size 总要查（原来文件头写了 effective_bits 就跳过：Log8 的对数压缩数据能混进来）；effective_bits 有就用它，不超过 int16 的 16 位
                    int bits = Bits(bitSize, hw, fn);
                    if (opt("effective_bits") != null && (!int.TryParse(opt("effective_bits"), NumberStyles.None, CultureInfo.InvariantCulture, out bits) || bits < 1 || bits > 16))
                        throw new InvalidDataException(fn + "：effective_bits = " + opt("effective_bits") + "，要是 1–16 的整数（数据是 int16）");
                    double ga, gd;
                    string sa = Gain(h, q, "gain_analog_db", fn, out ga), sd = Gain(h, q, "gain_digital_db", fn, out gd);
                    var f = new GrabFrame
                    {
                        N = rx, Shots = shots, Tx = tx, Samples = ns, T0 = double.Parse(need("t0_s"), CultureInfo.InvariantCulture) + num("time_zero_s", 0), Dt = 1 / double.Parse(need("fs_hz"), CultureInfo.InvariantCulture),
                        GainAnalog = ga, GainDigital = gd, Data = data, Hardware = hw, Serial = opt("serial") ?? "", BitSize = bitSize, Seq = (long)num("seq", 0),
                        Simulated = num("simulated", 0) != 0, GainReadback = sa == "file_header" && sd == "file_header", EffectiveBits = bits,
                    };
                    if (st == null) st = new GateStats(Json.Gates(q), el >= 0 && el < rx ? el : rx / 2);
                    st.Add(f, Path.Combine(dir, FileName(name, batch, records.Count)));
                    // 读回来源：TpacGrab 自己写的头里有（*_state、*_source），原样带回；别的头里只有值：有 = file_header。
                    // 头里没记（PaStudio 的 .mat 根本不记 TCG / 平均）：不知道——value = null、unsupported、file_header_missing，不按默认记成「关 / 1」
                    Func<string, string, object, Dictionary<string, object>> prov = (k, key, v) => new Dictionary<string, object>
                        { { "value", opt(key) != null ? v : null }, { "state", opt(k + "_state") ?? "unsupported" }, { "source", opt(k + "_source") ?? (opt(key) != null ? "file_header" : "file_header_missing") } };
                    var config = new Dictionary<string, object>
                    {
                        { "readback", new Dictionary<string, object> { { "tcg_on_rf", prov("tcg_on_rf", "tcg_on_rf", false) }, { "averaging", prov("averaging", "averaging_count", new Dictionary<string, object> { { "count", 1 }, { "mode", "none" } }) } } },
                        { "element_offset", (int)num("element_offset", 0) }, { "hardware", hw }, { "serial", f.Serial }, { "batch", batch }, { "seq", f.Seq },
                    };
                    foreach (var kv in h) if (kv.Key.StartsWith("source_", StringComparison.Ordinal)) config[kv.Key] = kv.Value;
                    var rec = GrabFile.Save(f, dir, FileName(name, batch, records.Count), new GrabConfig { NEl = rx, Pitch = num("pitch_m", 0), FirstElement = (int)num("element_offset", 0) }, config, created);
                    ((Dictionary<string, object>)rec["gain_analog_db"])["source"] = sa;
                    ((Dictionary<string, object>)rec["gain_digital_db"])["source"] = sd;
                    records.Add(rec);
                }
                GrabFrame f0 = st.First;
                return new Dictionary<string, object>
                {
                    { "t0_s", f0.T0 }, { "dt_s", f0.Dt }, { "full_scale", f0.FullScale }, { "ascan", st.Ascan() }, { "gain_analog_db", f0.GainAnalog }, { "gain_digital_db", f0.GainDigital },
                    { "gain_readback", f0.GainReadback }, { "n_el", f0.N }, { "records", records }, { "metrics", st.Metrics() }, { "metrics_by_gate", st.ByGate() }, { "batch", batch },
                };
            }
            catch { Delete(created); throw; }
        }

        // 增益逐项：文件头有 = file_header；没有就要请求里给（按操作记录）= operator_log；两边都没有报错，不默认 0 dB
        static string Gain(Dictionary<string, string> h, Dictionary<string, object> q, string k, string fn, out double v)
        {
            string s;
            if (h.TryGetValue(k, out s)) { v = double.Parse(s, CultureInfo.InvariantCulture); return "file_header"; }
            if (!Json.Has(q, k)) throw new ArgumentException(fn + " 的文件头没记 " + k + "：请在请求里给 " + k + "（按操作记录）");
            v = Json.Num(q, k);
            return "operator_log";
        }

        // 同 python\undt\pastudio.py：bit_size 定位数，mini / max 的 FMC 数据是 14 位（头里却报 16）；对数压缩 / 不认识的不是线性射频
        static int Bits(string bitSize, string hw, string fn)
        {
            int b = bitSize == "Bits16" ? 16 : bitSize == "Bits12" ? 12 : bitSize == "Bits8" ? 8 : 0;
            if (b == 0) throw new InvalidDataException(fn + "：bit_size = " + bitSize + "（对数压缩 / 不认识），不是线性射频");
            return (hw == "OEMPAmini" || hw == "OEMPAmax") && b > 14 ? 14 : b;
        }

        static Dictionary<string, object> Acquire(IGrabSource s, Dictionary<string, object> q, bool grab, Func<bool> cancelled, long ticks)
        {
            if (cfg == null) throw new InvalidOperationException("还没配置探头（先 configure）");
            var shot = new GrabShot
            {
                GainAnalog = Json.Need(q, "gain_analog_db"), GainDigital = Json.Num(q, "gain_digital_db", 0), Start = Json.Need(q, "start_s"), Range = Json.Need(q, "range_s"),
                PrfScale = Json.Num(q, "prf_scale", 1), Mock = Json.Get(q, "mock") as Dictionary<string, object>, ReceivedTicks = ticks, Cancelled = cancelled,
                Tx = TxPlan.Parse(Json.Get(q, "tx_plan"), cfg.NEl),
            };
            if (Aperture() > 0 && shot.Tx.Count > Aperture()) throw new ArgumentException("tx_plan：一次发 " + shot.Tx.Count + " 个阵元，设备一次最多激发 " + Aperture() + " 个（ApertureCount）");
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
            string dir = null, name = null, batch = null;
            if (grab)
            {
                dir = Json.Str(q, "dir");
                name = Json.Str(q, "name");
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) throw new ArgumentException("grab 要 dir 和 name");
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("name 不能含路径分隔符或文件名非法字符");
                batch = Batch(q);
            }
            var st = new GateStats(Json.Gates(q), el, SumSpec.Parse(Json.Get(q, "sum")), cfg.Pitch, cfg.F0, cfg.Bw);
            shot.ThrowIfCancelled();   // cancel 之前就排着的：不碰设备
            if (grab) Directory.CreateDirectory(dir);
            var records = new List<object>();
            var created = new List<string>();
            try
            {
                s.Acquire(shot, frames, f =>
                {
                    shot.ThrowIfCancelled();
                    // 源在开发射前已经查过；这里再拦一道：读回不符的帧不进统计、不落盘
                    string bad = Readback.Mismatch(f.Checks);
                    if (bad != null) throw new InvalidOperationException("设备读回和设置不符，不采：" + bad);
                    st.Add(f, grab ? Path.Combine(dir, FileName(name, batch, records.Count)) : null);
                    if (grab) records.Add(GrabFile.Save(f, dir, FileName(name, batch, records.Count), cfg, Config(f, batch), created));
                });
                if (st.First == null) throw new InvalidOperationException("没有采到帧");
                GrabFrame f0 = st.First;
                Dictionary<string, object> m = st.Metrics();
                object[] by = st.ByGate();
                var r = new Dictionary<string, object>
                {
                    { "t0_s", f0.T0 }, { "dt_s", f0.Dt }, { "full_scale", f0.FullScale }, { "ascan", st.Ascan() }, { "element", el },
                    { "gain_analog_db", f0.GainAnalog }, { "gain_digital_db", f0.GainDigital }, { "gain_readback", f0.GainReadback },
                };
                if (st.HasSum) r["ascan_sum"] = st.AscanSum();
                if (grab) { r["records"] = records; r["metrics"] = m; r["metrics_by_gate"] = by; r["batch"] = batch; }
                else
                {
                    r["peak_gate"] = m["peak_gate"]; r["clip_gate"] = m["clip_gate"]; r["clip_any"] = m["clip_any"]; r["seq"] = ++seq;
                    r["rms_gate"] = m["rms_gate"];
                    r["peak_gate_by_gate"] = by.Select(g => Json.Get(g, "peak_gate")).ToArray();
                    r["clip_gate_by_gate"] = by.Select(g => Json.Get(g, "clip_gate")).ToArray();
                    r["rms_gate_by_gate"] = by.Select(g => Json.Get(g, "rms_gate")).ToArray();
                }
                return r;
            }
            catch { Delete(created); throw; }
        }

        // record.config：读回来源（readback.tcg_on_rf、averaging 定记录里的这两项；增益记读回还是设置）、整份读回检查、子孔径起点、设备、批次
        static Dictionary<string, object> Config(GrabFrame f, string batch)
        {
            Func<string, object, Dictionary<string, object>> from = (k, v) => new Dictionary<string, object>
                { { "value", v }, { "state", Json.Str(Json.Get(f.Checks, k), "state") }, { "source", Json.Str(Json.Get(f.Checks, k), "source") } };
            object dac = Json.Get(Json.Get(f.Checks, "tgc_off"), "value");
            string gs = f.Simulated ? "mock" : f.GainReadback ? "readback" : "setup_file";
            return new Dictionary<string, object>
            {
                { "readback", new Dictionary<string, object>
                    {
                        { "tcg_on_rf", from("tgc_off", dac is bool && (bool)dac) },   // 读不回（null）时是设置文件保证的 false
                        { "averaging", from("averaging_off", new Dictionary<string, object> { { "count", 1 }, { "mode", "none" } }) },
                        { "gain_analog_db", new Dictionary<string, object> { { "value", f.GainAnalog }, { "source", gs } } },
                        { "gain_digital_db", new Dictionary<string, object> { { "value", f.GainDigital }, { "source", gs } } },
                    } },
                { "checks", f.Checks }, { "element_offset", cfg.FirstElement }, { "hardware", f.Hardware }, { "serial", f.Serial }, { "batch", batch }, { "seq", f.Seq },
            };
        }
    }

    /// <summary>「关发射」：预览停下时向导发 stop（不发的话 5 s 没人取帧也自己关）。Stop 连着时每次都真的关一次、读回确认才返回，
    /// 关不掉就抛出、记 OffPending：之后不再开发射，stop 每次重试硬件，空闲定时器每秒重试，直到确认关了。</summary>
    public interface IStoppable
    {
        void Stop();
        /// <summary>关发射还没确认（上一次关失败或读回仍开着）。</summary>
        bool OffPending { get; }
    }

    /// <summary>写不进去就算了的 stderr（管道断了抛的 IOException 吞掉）。SDK 的 Trace 也写它。</summary>
    sealed class QuietWriter : TextWriter
    {
        readonly TextWriter w;
        public QuietWriter(TextWriter w) { this.w = w; }
        public override Encoding Encoding { get { return w.Encoding; } }
        public override void Write(char c) { try { w.Write(c); } catch (Exception e) when (e is IOException || e is ObjectDisposedException) { } }
        public override void Write(string s) { try { w.Write(s); } catch (Exception e) when (e is IOException || e is ObjectDisposedException) { } }
        public override void Write(char[] b, int i, int n) { try { w.Write(b, i, n); } catch (Exception e) when (e is IOException || e is ObjectDisposedException) { } }
    }
}
