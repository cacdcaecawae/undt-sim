// 真机采集源（bin\TpacGrabSdk.dll，TpacGrab.exe 非 --mock 时运行时加载）：DeviceSession（STA 会话线程）+ PwCapture（FMC 拼帧）包成 IGrabSource。
// 强制接触式 CTFM：设置文件由 PwSetup.Text() 生成（发法按请求的 tx_plan，默认单阵元全矩阵；Rectification=Signed、GateCount=0，不写 DAC / TGC）。
// 每次写设置：写 → 读回帧形状（不开发射）→ 读回检查（ReadChecks：配置后第一次写、换发法时逐 cycle 查全部 cycle，之后只改了增益 / 窗 / PRF 时每项抽查 8 个 cycle，
// 见 Readback.Spot）→ 有 mismatch 就关掉、报错，不开发射（下一次写再整份查）→ 开发射。
// 同一组设置连着取帧时发射一直开着（预览）；设置变了先停再写；5 s 没人取帧自己关发射。等帧时每 0.1 s 看一次取消，取消了先关发射。
// 关发射没读回确认（offPending）时不再开发射：每次 preview / grab 先重试关、还不行就拒采；stop 每次都碰硬件；空闲定时器每秒重试，确认了才清。
// 没实测（本机没有真机；EmuMon 模拟的 PA1 不支持 FMC）：这个文件里除了照搬 PaStudio 调用顺序的部分，ReadChecks 的各项读回
// （GetEmissionEnable / GetReceptionEnable 报的是不是探头上的绝对阵元号、多阵元发射的 cycle 能不能读回整组、GetEmissionDelay 的单位、
//  GetAscanRange 读回的 PointFactor 是不是设置文件写的 2n、IsAveragingEnabled）、
// SetHighVoltage、GetGainAnalog、大的 Start（延迟开窗）在 mini FMC 下的行为都要上真机核对：读回和这里的预期对不上会报 mismatch、拒采（报错里有读回值）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using csDriverOEMPA;

namespace TpacGrab.Sdk
{
    public sealed class SdkSource : IGrabSource, IStoppable
    {
        readonly object gate = new object();
        readonly Timer idle;
        DeviceSession session;
        Hardware sessionHw;
        PwCapture capture;
        GrabConfig cfg;
        PwSetup written;             // 设备里现在这份设置（status 的读回拿它比）
        string runningText;          // 发射开着时的那份设置文本
        Dictionary<string, object> runningChecks;   // 开发射前那次读回检查：帧上带着，进记录的 config
        double gainAnalog, gainDigital;
        bool gainReadback;
        PwSetup checkedFull;         // 上一次整份读回（全部 cycle）且没有不符的那份设置：之后同一配置、同一发法只改增益 / 窗 / PRF 就只抽查
        // 关发射还没读回确认。原来只看 capture.Running：PwCapture.Stop 先清 armed 再关，关失败一次以后 Running 就是 false，
        // 第二次 stop 不碰硬件就回成功、空闲定时器也停了，发射可能一直开着到断开。现在关失败就记着：不再开发射，stop / 空闲定时器每次都重试硬件
        volatile bool offPending;
        const int RetryMs = 1000;

        public SdkSource(string sdkDir)
        {
            SdkLoader.Init(sdkDir);   // 在碰任何 SDK 类型之前
            Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));   // SDK 会话、采集的诊断走 stderr（stdout 只出协议行）
            Trace.AutoFlush = true;
            idle = new Timer(_ => { try { Stop(); } catch (Exception e) { Trace.WriteLine("TpacGrab：空闲关发射 " + e.Message); } });
        }

        public bool Connected { get { DeviceSession s = session; return s != null && s.Status.Connected; } }

        // shortcut: 只有 mini 的 FMC 实测过上限（4095 点，td-test-2），别的型号先按同一个数；真机上超了 PwCapture.Start 会按读回的点数报错，那时改成按型号的表
        public int MaxPoints { get { return 4095; } }

        public Dictionary<string, object> Connect(string address, string hardware)
        {
            Hardware hw;
            if (!Enum.TryParse(hardware, true, out hw) || hw == Hardware.None) throw new ArgumentException("不认识的设备型号 " + hardware + "（OEMPAmini、OEMPAmax、OEMPA1、OEMPA2 ……）");
            lock (gate)
            {
                if (session != null && sessionHw != hw) Close();   // 型号在会话构造时定死
                if (session == null)
                {
                    capture = new PwCapture();
                    session = new DeviceSession(hw, capture.Register);
                    sessionHw = hw;
                }
                session.Connect(address).GetAwaiter().GetResult();
                DeviceInfo i = session.Info;
                return new Dictionary<string, object>
                {
                    { "hardware", i.Hardware.ToString() }, { "serial", i.SerialNumber }, { "elements", i.ElementCount }, { "aperture", i.ApertureCount },
                    { "sdk_version", i.SdkVersion }, { "simulated", false },
                };
            }
        }

        PwSetup Setup(GrabShot shot)
        {
            return new PwSetup
            {
                Elements = cfg.NEl, ElementOffset = cfg.FirstElement, Pitch = cfg.Pitch, Frequency = cfg.F0, PulseWidthS = cfg.PulseWidthS, PointFactor = cfg.PointFactor,
                Start = shot.Start, Range = shot.Range, GainAnalog = shot.GainAnalog, GainDigital = shot.GainDigital,
                TxFirst = shot.Tx.First, TxCount = shot.Tx.Count, TfmStep = shot.Tx.Step,   // 发法写进设置文本：换发法 = 文本变了 = 停、整份重写、读回、丢第一帧
                Throughput = 50e6 * shot.PrfScale,   // 时隙（= 1 / PRF）按吞吐摊：PRF 减半 = 时隙加倍
            };
        }

        /// <summary>把设置写进设备（不开发射），让 status 有东西可读回；之后只有增益、窗、PRF 倍数能变。再配置时先关发射；失败了算没配置。</summary>
        public void Configure(GrabConfig c)
        {
            lock (gate)
            {
                if (session == null) throw new InvalidOperationException("还没连接设备");
                int max = session.Info.ElementCount;
                if (max > 0 && c.FirstElement + c.NEl > max) throw new ArgumentException("子孔径 " + c.FirstElement + "–" + (c.FirstElement + c.NEl - 1) + " 超出探头（设备报 " + max + " 个阵元）");
                StopLocked();
                cfg = c;
                checkedFull = null;   // 新配置：第一次写整份读回
                try
                {
                    Write(Setup(new GrabShot { GainAnalog = 20, Range = 20e-6 }), false);
                    if (c.VoltageV != null)
                    {
                        int v = (int)Math.Round(c.VoltageV.Value);
                        session.Run(d =>
                        {
                            bool ok;
                            using (session.Lock()) ok = d.SetHighVoltage(ref v);
                            DeviceSession.Check(ok, "SetHighVoltage(" + v + " V)");
                        }).GetAwaiter().GetResult();
                    }
                }
                catch { cfg = null; written = null; throw; }
            }
        }

        // 写设置（PwCapture.Start：写 → FMC 没开再写一次 → 读回帧形状，不开发射）→ 整份读回检查（含逐 cycle 的增益）；
        // pulse 时没有 mismatch 才开发射（窗的起点 / 范围 / 点数 / 抽点倍数逐 cycle 都核对过），不然关掉、报错；不 pulse 时写完就收尾
        void Write(PwSetup setup, bool pulse)
        {
            string text = setup.Text();
            runningText = null; written = null; runningChecks = null;
            try
            {
                // 每次下载一个新文件名、SDK 读完就删（两个 TpacGrab 进程不再共用一个设置文件）
                PwSetup.Download(SdkLoader.DataDir, text, file => capture.Start(session, file, setup, true, false).GetAwaiter().GetResult());
                written = setup;
                // 增益逐 cycle 读回（ReadChecks 的 gain 项）：各 cycle 不同 = mismatch 拒采；一致时记读回值（量化后的），读不回记设的。
                // 同一配置、同一发法只改了增益 / 窗 / PRF（Setup 里随请求变的只有这几样）：每项抽查 8 个 cycle，不再整份读 256 个（约 12.3 s）
                bool spot = checkedFull != null && checkedFull.TxFirst == setup.TxFirst && checkedFull.TxCount == setup.TxCount && checkedFull.TfmStep == setup.TfmStep;
                runningChecks = ReadChecks(setup, spot);
                string bad = Readback.Mismatch(runningChecks);
                checkedFull = bad != null ? null : spot ? checkedFull : setup;   // 有不符：下一次写整份查
                var g = (Dictionary<string, object>)runningChecks["gain"];
                var gv = g["value"] as Dictionary<string, object>;
                gainReadback = (string)g["state"] == "confirmed";
                gainAnalog = gainReadback ? (double)gv["analog_db"] : setup.GainAnalog;
                gainDigital = gainReadback ? (double)gv["digital_db"] : setup.GainDigital;
                if (gainReadback && (Math.Abs(gainAnalog - setup.GainAnalog) > 0.5 || Math.Abs(gainDigital - setup.GainDigital) > 0.5))
                    Trace.WriteLine("TpacGrab：设备读回的增益 " + gainAnalog + " + " + gainDigital + " dB 和设置的 " + setup.GainAnalog + " + " + setup.GainDigital + " dB 不同，文件头记读回值");
                if (!pulse) { capture.Stop(session).GetAwaiter().GetResult(); return; }
                if (bad != null) throw new InvalidOperationException("设备读回和设置不符，不开发射：" + bad);
                capture.Pulse(session).GetAwaiter().GetResult();
                runningText = text;
            }
            catch
            {
                // 不管 capture 还跑不跑都关一次、读回确认：Pulse 开不了时它自己 Stop，那次关也失败的话 capture 已经不跑了
                try { offPending = true; StopLocked(); }
                catch (Exception e) { Trace.WriteLine("TpacGrab：写设置出错后关发射 " + e.Message); }
                throw;
            }
        }

        public Dictionary<string, object> Checks()
        {
            lock (gate)
            {
                if (session == null || cfg == null || written == null) throw new InvalidOperationException("还没连接 / 配置");
                Dictionary<string, object> r = ReadChecks(written, false);   // status 是明着要核对：整份读
                if (Readback.Mismatch(r) != null)
                {
                    // 整份核对查出不符：之前抽查的「合格」作废、关发射，下一次采集重写设置、整份核对通过才开发射
                    // （以前 status 只回结果：发射开着、设置没变时照旧带着旧的合格结果采，抽查没抽到坏的那个 cycle 也放行，GPT 审查 2026-11-30）
                    checkedFull = null; runningChecks = null;
                    try { StopLocked(); } catch (Exception e) { Trace.WriteLine("TpacGrab：读回不符后关发射 " + e.Message); }
                }
                return r;
            }
        }

        // 读不回的只能靠设置文件保证
        static Dictionary<string, object> Item(string state, object value, object expected, string note)
        {
            return Readback.Item(state, value, expected, state == "unsupported" ? "setup_file" : "readback", note);
        }

        /// <summary>
        /// 读回检查（status 和每次开发射前）：spot = false 逐 cycle 查全部 cycle，true 每项只查 Readback.Spot 那几个 cycle（cycle 数、FMC、平均、高压照旧读）。
        /// 指针式 Get 的目标在委托里声明，值在 Unlock 之后才有效（指南 5.2）：先在锁里全读，出了 using 再比。读不回的一律 unsupported，绝不当成一致。
        /// </summary>
        unsafe Dictionary<string, object> ReadChecks(PwSetup p, bool spot)
        {
            int n = p.CycleCount, cpa = p.CyclesPerAngle, ap = session.Info.ApertureCount, tc = p.TxCount;
            int[] cs = spot ? Readback.Spot(n) : Enumerable.Range(0, n).ToArray();
            double dt = 1 / p.SampleRate;
            double? volt = cfg.VoltageV;
            return session.Run(d =>
            {
                bool fmc = false, okF, okC, okV;
                int cycles = -1, volts = 0;
                using (session.Lock())
                {
                    okF = d.GetEnableFMC(&fmc);
                    okC = d.GetCycleCount(&cycles);
                    okV = d.GetHighVoltage(&volts);
                }
                bool avg = d.GetSWDeviceOEMPA().IsAveragingEnabled();   // SWO 的读，不用锁
                int m = okC && cycles > 0 ? Math.Min(cycles, n) : n;    // cycle 数不对时 tx_plan 报 mismatch；逐 cycle 只读两边都有的
                var dac = new bool[m];
                var rect = new csEnumRectification[m];
                var comp = new csEnumCompressionType[m];
                double[] range = new double[m], start = new double[m], gd = new double[m];
                float[] ga = new float[m], dl = new float[m * tc];
                int[] points = new int[m], factor = new int[m];
                bool[] okD = new bool[m], okR = new bool[m], okA = new bool[m], okT = new bool[m], okX = new bool[m], okG = new bool[m], okL = new bool[m];
                acsInt[] tx = new acsInt[m], rx = new acsInt[m];
                try
                {
                    fixed (bool* pd = dac)
                    fixed (csEnumRectification* pr = rect)
                    fixed (csEnumCompressionType* pc = comp)
                    fixed (double* pg = range, ps = start, pgd = gd)
                    fixed (float* pga = ga, pdl = dl)
                    fixed (int* pn = points, pf = factor)
                    {
                        using (session.Lock())
                            foreach (int c in cs)
                            {
                                if (c >= m) continue;
                                okD[c] = d.GetEnableDAC(c, pd + c);
                                okR[c] = d.GetAscanRectification(c, pr + c);
                                okA[c] = d.GetAscanRange(c, pg + c, pc + c, pn + c, pf + c) & d.GetAscanStart(c, ps + c);
                                okT[c] = d.GetEmissionEnable(c, out tx[c]);   // acsInt 的 list 由回调在解锁时填（EmuMon 上返回 false）
                                okL[c] = true;
                                for (int j = 0; j < tc; j++) okL[c] &= d.GetEmissionDelay(c, j, pdl + c * tc + j);   // 这一组每个通道的发射延时（EmuMon 上返回 false）
                                okX[c] = d.GetReceptionEnable(c, out rx[c]);
                                okG[c] = d.GetGainAnalog(c, pga + c) & d.GetGainDigital(c, pgd + c);   // 设置文件每个 cycle 都写了增益：每个都读
                            }
                    }
                    int[][] txl = tx.Select((a, c) => okT[c] && a != null && a.list != null ? (int[])a.list.Clone() : null).ToArray();
                    int[][] rxl = rx.Select((a, c) => okX[c] && a != null && a.list != null ? (int[])a.list.Clone() : null).ToArray();
                    var r = new Dictionary<string, object>();
                    string st, where;
                    int at;

                    st = Readback.Tri(cs, n, c => c >= m || !okD[c] ? (bool?)null : !dac[c], out where, out at);
                    r["tgc_off"] = Item(st, st == "unsupported" ? null : (object)(st == "mismatch"), false, "value = 有没有 cycle 的 DAC（TGC）开着；" + where + "；设置文件不写 DAC / TGC");

                    r["averaging_off"] = Readback.Item(avg ? "mismatch" : "confirmed", avg, false, "readback", "value = 驱动的 IsAveragingEnabled（SWO 的状态，不是逐 cycle 的读回）；设置文件不写平均");

                    st = Readback.Tri(cs, n, c => c >= m || !okR[c] || !okA[c] ? (bool?)null : rect[c] == csEnumRectification.csSigned && comp[c] == csEnumCompressionType.csDecimation, out where, out at);
                    r["raw_rf"] = Item(st, at < m && okR[at] && okA[at] ? new Dictionary<string, object> { { "rectification", rect[at].ToString() }, { "compression", comp[at].ToString() } } : null,
                        new Dictionary<string, object> { { "rectification", "csSigned" }, { "compression", "csDecimation" } }, "每个 cycle：不取包络、抽点不压缩；" + where + (st == "mismatch" ? "（value 是这个 cycle 的）" : ""));

                    // tx_plan：每个 cycle 发的阵元 = 第 c / cpa 次发射的组（探头上的绝对号，顺序不论），读得回延时的 cycle 延时都要是 0。
                    // 延时读回的单位没实测（推测同 GetAscanStart 是 s）：设的是 0，0 在哪个单位都是 0，所以只按 1e-9 判是不是 0；读不回延时只核对阵元，不降成 unsupported
                    Func<int, double[]> delays = c => okL[c] ? Enumerable.Range(0, tc).Select(j => (double)dl[c * tc + j]).ToArray() : null;
                    int read = cs.Count(c => c < m), noDelay = cs.Count(c => c < m && !okL[c]);
                    st = Readback.Tri(cs, n, c => c >= m || txl[c] == null ? (bool?)null
                        : txl[c].OrderBy(x => x).SequenceEqual(p.TxElements(c / cpa)) && (!okL[c] || Enumerable.Range(0, tc).All(j => Math.Abs(dl[c * tc + j]) <= 1e-9)), out where, out at);
                    if (okF && okC && !(fmc && cycles == n)) { st = "mismatch"; where = "FMC " + (fmc ? "开着" : "关着") + "、" + cycles + " 个 cycle（要开着、" + n + " 个）"; }
                    else if ((!okF || !okC) && st == "confirmed") { st = "unsupported"; where = "FMC 开关 / cycle 数读不回"; }
                    r["tx_plan"] = Item(st, Readback.Tx(okF ? (object)fmc : null, okC ? (object)cycles : null, at, at < m ? txl[at] : null, at < m ? delays(at) : null),
                        Readback.Tx(true, n, at, p.TxElements(at / cpa), new double[tc]),
                        "FMC 开着、cycle 数对、每个 cycle 发这一次的 " + tc + " 个阵元（探头上的绝对号，tx_first " + p.TxFirst + "、步进 " + p.TfmStep + "）、延时 0；" + where
                        + (noDelay > 0 ? "；" + noDelay + " / " + read + " 个 cycle 的发射延时读不回，只核对了阵元" : "") + "（value 是 cycle " + at + " 的）");

                    int off = p.ElementOffset;
                    Func<int, int[]> rxWant = c => { int g0, g1; p.GroupRange(c % cpa, out g0, out g1); return Enumerable.Range(off + g0, g1 - g0 + 1).ToArray(); };
                    st = Readback.Tri(cs, n, c => c >= m || rxl[c] == null ? (bool?)null : rxl[c].OrderBy(x => x).SequenceEqual(rxWant(c)), out where, out at);
                    if (ap > 0 && p.RxGroup > ap) { st = "mismatch"; where = "每个 cycle 要收 " + p.RxGroup + " 个阵元，设备一次最多收 " + ap + " 个（ApertureCount）"; }
                    Func<int[], object> span = l => l == null || l.Length == 0 ? null : new Dictionary<string, object> { { "count", l.Length }, { "first", l.Min() }, { "last", l.Max() }, { "aperture_max", ap } };
                    r["rx_aperture"] = Item(st, at < m ? span(rxl[at]) : null, span(rxWant(at)), "每个 cycle 收的阵元（探头上的绝对号）和设备的 ApertureCount；" + where + (st == "mismatch" ? "（value 是这个 cycle 的）" : ""));

                    // 点数含两头 = Points + 1；起点、范围、点数差不过 1 个采样，PointFactor 是设置文件写的 2 × point_factor（整数，要相等）
                    st = Readback.Tri(cs, n, c => c >= m || !okA[c] ? (bool?)null
                        : Math.Abs(start[c] - p.Start) <= dt * 1.000001 && Math.Abs(range[c] - p.Range) <= dt * 1.000001 && Math.Abs(points[c] - (p.Points + 1)) <= 1 && factor[c] == 2 * p.PointFactor, out where, out at);
                    r["window"] = Item(st, at < m && okA[at] ? Readback.Window(start[at], range[at], points[at], factor[at]) : null, Readback.Window(p.Start, p.Range, p.Points + 1, 2 * p.PointFactor),
                        "每个 cycle 的 A 扫起点、范围、点数、PointFactor；差不过 1 个采样（" + (dt * 1e6).ToString("0.###") + " µs）；" + where + (st == "mismatch" ? "（value 是这个 cycle 的）" : ""));

                    st = !okV ? "unsupported" : volt == null || Math.Abs(volts - volt.Value) <= 1 ? "confirmed" : "mismatch";
                    r["high_voltage_v"] = Item(st, okV ? (object)volts : null, volt, volt == null ? "没设电压：只记读回值" : "设的 " + volt + " V，读回差不过 1 V");

                    r["gain"] = Readback.Gain(cs.Select(c => c < m && okG[c] ? (double?)ga[c] : null).ToArray(),
                        cs.Select(c => c < m && okG[c] ? (double?)gd[c] : null).ToArray(), p.GainAnalog, p.GainDigital, "readback", n, cs);
                    return r;
                }
                finally { foreach (acsInt a in tx.Concat(rx)) if (a != null) a.Dispose(); }
            }).GetAwaiter().GetResult();
        }

        public void Acquire(GrabShot shot, int frames, Action<GrabFrame> sink)
        {
            lock (gate)
            {
                if (session == null || cfg == null) throw new InvalidOperationException("还没连接 / 配置");
                idle.Change(Timeout.Infinite, Timeout.Infinite);
                PwSetup setup = Setup(shot);
                int timeout = 5000 + (int)(4000 * setup.FrameTime);
                try
                {
                    shot.ThrowIfCancelled();
                    if (!capture.Running || setup.Text() != runningText)
                    {
                        StopLocked();
                        Write(setup, true);
                        // 改了增益 / 窗之后的第一帧不要（模拟增益切换的建立过程；没实测要不要，丢一帧只多几十毫秒）
                        if (Next(shot, timeout) == null) throw new TimeoutException("开始采集后没等到帧：" + capture.Status + Device());
                    }
                    DeviceInfo info = session.Info;
                    for (int m = 0; m < frames; )
                    {
                        PwFrame f = Next(shot, timeout);
                        if (f == null) throw new TimeoutException("等帧超时：" + capture.Status + Device());
                        // 帧边界：收到这条请求之前就开始拼的帧（同一组设置连着预览时缓冲里那帧）不交出去
                        if (f.StartTicks < shot.ReceivedTicks) continue;
                        if (!f.Signed || f.BytesPerSample != 2) throw new InvalidDataException("设备回的不是有符号 16 位 A 扫（" + (f.Signed ? "有" : "无") + "符号、" + f.BytesPerSample + " 字节）：不是原始 RF");
                        // 帧的形状要是这份发法的（发射次数 × 子孔径）：对不上就不能按 tx_plan 记进文件头
                        if (f.Angles != setup.Shots || f.Rx != setup.Elements) throw new InvalidDataException("设备回的帧是 " + f.Angles + " 次发射 × " + f.Rx + " 个接收，设置是 " + setup.Shots + " × " + setup.Elements);
                        sink(new GrabFrame
                        {
                            N = f.Rx, Shots = f.Angles, Tx = shot.Tx, Samples = f.Samples, T0 = f.Start, Dt = f.SampleStep, Data = f.Data, Seq = f.Seq, BitSize = f.BitSize.ToString(), EffectiveBits = f.EffectiveBits,
                            GainAnalog = gainAnalog, GainDigital = gainDigital, GainReadback = gainReadback, Hardware = info.Hardware.ToString(), Serial = info.SerialNumber,
                            Filter = info.Hardware == Hardware.OEMPAmini ? "mini analog high-pass (driver default); FIR inactive in FMC" : "device default; FilterIndex=1",
                            Checks = runningChecks,
                        });
                        m++;
                    }
                }
                catch { try { StopLocked(); } catch (Exception e) { Trace.WriteLine("TpacGrab：出错 / 取消后关发射 " + e.Message); } throw; }
                idle.Change(5000, Timeout.Infinite);
            }
        }

        // 等下一帧：每 0.1 s 看一次取消（取消了抛 OperationCanceledException，Acquire 的 catch 关发射）；timeoutMs 内没有帧返回 null
        PwFrame Next(GrabShot shot, int timeoutMs)
        {
            for (var sw = Stopwatch.StartNew(); ; )
            {
                shot.ThrowIfCancelled();
                long left = timeoutMs - sw.ElapsedMilliseconds;
                if (left <= 0) return null;
                PwFrame f = capture.Next((int)Math.Min(100, left));
                if (f != null) return f;
            }
        }

        string Device() { DeviceStatus d = session.Status; return "；设备丢 A 扫 " + d.LostAscan + "，通信错误 " + d.StreamErrors; }

        public bool OffPending { get { return offPending; } }

        /// <summary>关发射（设置留在设备里）：stop 命令、空闲定时器。连着时不管 capture 跑不跑都真的关一次、读回 IsPulserEnabled 确认。</summary>
        public void Stop() { lock (gate) { if (Connected) offPending = true; StopLocked(); } }

        // 要关的（capture 在跑，或上次没确认）才碰硬件；关失败：记着没确认、空闲定时器每秒重试，抛出去（调用方别再开发射）
        void StopLocked()
        {
            idle.Change(Timeout.Infinite, Timeout.Infinite);
            runningText = null;
            if (capture == null || !capture.Running && !offPending) return;
            offPending = true;
            try { capture.Stop(session).GetAwaiter().GetResult(); }
            catch (Exception e)
            {
                idle.Change(RetryMs, Timeout.Infinite);
                throw Readback.OffUnconfirmed(e);
            }
            offPending = false;
        }

        // 断开前不管 capture 在不在跑都再关一次发射，读回 IsPulserEnabled 确认（驱动的状态；读不到硬件寄存器）；关不掉照样断开（Hangup 还会再关一次）
        void Close()
        {
            try { StopLocked(); }
            catch (Exception e) { Trace.WriteLine("TpacGrab：断开前关发射 " + e.Message); }
            try
            {
                bool off = session.Run(d => !d.GetSWDevice().IsConnected() || d.GetSWDevice().EnablePulser(false) && !d.GetSWDevice().IsPulserEnabled()).GetAwaiter().GetResult();
                Trace.WriteLine(off ? "TpacGrab：断开前确认发射已关" : "TpacGrab：断开前关发射失败（IsPulserEnabled 仍为真），照样断开");
            }
            catch (Exception e) { Trace.WriteLine("TpacGrab：断开前确认发射 " + e.Message); }
            session.Dispose(); session = null; capture = null;   // Dispose 里先关发射再断开（DeviceSession.Hangup）
        }

        public void Dispose()
        {
            lock (gate)
            {
                try { if (session != null) Close(); }
                finally { idle.Dispose(); }   // 定时器最后放：Close 里还要停它
            }
        }
    }
}
