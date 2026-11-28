// 真机采集源（bin\TpacGrabSdk.dll，TpacGrab.exe 非 --mock 时运行时加载）：DeviceSession（STA 会话线程）+ PwCapture（FMC 拼帧）包成 IGrabSource。
// 强制接触式单阵元全矩阵：设置文件由 PwSetup.Text() 生成（TxCount = 1、Rectification=Signed、GateCount=0，不写 DAC / TGC）。
// 同一组设置连着取帧时发射一直开着（预览）；设置变了先停再写；5 s 没人取帧自己关发射。
// 没实测（本机没有真机；EmuMon 模拟的 PA1 不支持 FMC）：这个文件里除了照搬 PaStudio 调用顺序的部分，Checks 的读回、SetHighVoltage、
// GetGainAnalog、大的 Start（延迟开窗）在 mini FMC 下的行为都要上真机核对。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
        string runningText;          // 设备里现在这份设置（发射开着时）
        double gainAnalog, gainDigital;
        bool gainReadback;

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
                Throughput = 50e6 * shot.PrfScale,   // 时隙（= 1 / PRF）按吞吐摊：PRF 减半 = 时隙加倍
            };
        }

        /// <summary>把设置写进设备（不开发射），让 status 有东西可读回；之后只有增益、窗、PRF 倍数能变。</summary>
        public void Configure(GrabConfig c)
        {
            lock (gate)
            {
                if (session == null) throw new InvalidOperationException("还没连接设备");
                int max = session.Info.ElementCount;
                if (max > 0 && c.FirstElement + c.NEl > max) throw new ArgumentException("子孔径 " + c.FirstElement + "–" + (c.FirstElement + c.NEl - 1) + " 超出探头（设备报 " + max + " 个阵元）");
                StopLocked();
                cfg = c;
                Write(Setup(new GrabShot { GainAnalog = 20, Range = 20e-6 }), false);
                capture.Stop(session).GetAwaiter().GetResult();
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
        }

        // 写设置（PwCapture.Start：写 → FMC 没开再写一次 → 读回帧形状 → pulse 时开发射），再读回增益
        unsafe void Write(PwSetup setup, bool pulse)
        {
            string text = setup.Text(), file = Path.Combine(SdkLoader.DataDir, "tpacgrab_setup.txt");
            File.WriteAllText(file, text, Encoding.ASCII);
            capture.Start(session, file, setup, true, pulse).GetAwaiter().GetResult();
            runningText = pulse ? text : null;
            gainReadback = session.Run(d =>
            {
                float ga = 0;
                double gd = 0;
                bool ok;
                using (session.Lock()) ok = d.GetGainAnalog(0, &ga) & d.GetGainDigital(0, &gd);   // 值在解锁后才有效（指南 5.2）
                if (ok) { gainAnalog = ga; gainDigital = gd; }
                return ok;
            }).GetAwaiter().GetResult();
            if (!gainReadback) { gainAnalog = setup.GainAnalog; gainDigital = setup.GainDigital; }
            else if (Math.Abs(gainAnalog - setup.GainAnalog) > 0.5 || Math.Abs(gainDigital - setup.GainDigital) > 0.5)
                Trace.WriteLine("TpacGrab：设备读回的增益 " + gainAnalog + " + " + gainDigital + " dB 和设置的 " + setup.GainAnalog + " + " + setup.GainDigital + " dB 不同，文件头记读回值");
        }

        public unsafe Dictionary<string, object> Checks()
        {
            lock (gate)
            {
                if (session == null || cfg == null) throw new InvalidOperationException("还没连接 / 配置");
                Func<bool, bool, string, Dictionary<string, object>> item = (read, ok, note) => new Dictionary<string, object>
                    { { "ok", read ? ok : true }, { "source", read ? "readback" : "setup_file" }, { "note", note } };
                int want = cfg.NEl * (cfg.NEl <= PwSetup.MaxRx ? 1 : 2);
                return session.Run(d =>
                {
                    // 指针式 Get 的目标变量声明在同一个委托里，值在 Unlock 之后才有效（指南 5.2）：先全读，出了 using 再看
                    bool fmc = false, dac = false, okF, okC, okD, okR, okA, okV;
                    int cycles = -1, volts = 0, points = 0, factor = 0;
                    double range = 0;
                    csEnumRectification rect = csEnumRectification.csSigned;
                    csEnumCompressionType comp = csEnumCompressionType.csDecimation;
                    using (session.Lock())
                    {
                        okF = d.GetEnableFMC(&fmc);
                        okC = d.GetCycleCount(&cycles);
                        okD = d.GetEnableDAC(0, &dac);
                        okR = d.GetAscanRectification(0, &rect);
                        okA = d.GetAscanRange(0, &range, &comp, &points, &factor);
                        okV = d.GetHighVoltage(&volts);
                    }
                    var r = new Dictionary<string, object>
                    {
                        { "tgc_off", item(okD, !dac, "cycle 0 的 DAC 开关（设置文件不写 DAC / TGC）") },
                        { "averaging_off", item(false, true, "OEMPA 的 FMC 设置没有硬件平均项，驱动也没有读回接口") },
                        { "raw_rf", item(okR && okA, rect == csEnumRectification.csSigned && comp == csEnumCompressionType.csDecimation, "cycle 0：Rectification=Signed、CompressionType=Decimation（不取包络、不压缩）") },
                        { "ctfm_tx1", item(okF && okC, fmc && cycles == want, "FMC 开着、cycle 数 = " + want + "；每个 cycle 只发 1 个阵元由设置文件保证（发射孔径没有读回）") },
                    };
                    if (okV) r["high_voltage_v"] = new Dictionary<string, object> { { "value", volts }, { "source", "readback" } };
                    return r;
                }).GetAwaiter().GetResult();
            }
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
                    if (!capture.Running || setup.Text() != runningText)
                    {
                        StopLocked();
                        Write(setup, true);
                        // 改了增益 / 窗之后的第一帧不要（模拟增益切换的建立过程；没实测要不要，丢一帧只多几十毫秒）
                        if (capture.Next(timeout) == null) throw new TimeoutException("开始采集后没等到帧：" + capture.Status + Device());
                    }
                    DeviceInfo info = session.Info;
                    for (int m = 0; m < frames; m++)
                    {
                        PwFrame f = capture.Next(timeout);
                        if (f == null) throw new TimeoutException("等帧超时：" + capture.Status + Device());
                        if (!f.Signed || f.BytesPerSample != 2) throw new InvalidDataException("设备回的不是有符号 16 位 A 扫（" + (f.Signed ? "有" : "无") + "符号、" + f.BytesPerSample + " 字节）：不是原始 RF");
                        sink(new GrabFrame
                        {
                            N = f.Rx, Samples = f.Samples, T0 = f.Start, Dt = f.SampleStep, Data = f.Data, Seq = f.Seq, BitSize = f.BitSize.ToString(), EffectiveBits = f.EffectiveBits,
                            GainAnalog = gainAnalog, GainDigital = gainDigital, GainReadback = gainReadback, Hardware = info.Hardware.ToString(), Serial = info.SerialNumber,
                            Filter = info.Hardware == Hardware.OEMPAmini ? "mini analog high-pass (driver default); FIR inactive in FMC" : "device default; FilterIndex=1",
                        });
                    }
                }
                catch { try { StopLocked(); } catch (Exception e) { Trace.WriteLine("TpacGrab：出错后关发射 " + e.Message); } throw; }
                idle.Change(5000, Timeout.Infinite);
            }
        }

        string Device() { DeviceStatus d = session.Status; return "；设备丢 A 扫 " + d.LostAscan + "，通信错误 " + d.StreamErrors; }

        /// <summary>关发射（设置留在设备里）。</summary>
        public void Stop() { lock (gate) StopLocked(); }

        void StopLocked()
        {
            idle.Change(Timeout.Infinite, Timeout.Infinite);
            runningText = null;
            if (capture != null && capture.Running) capture.Stop(session).GetAwaiter().GetResult();
        }

        void Close()
        {
            try { StopLocked(); }
            finally { session.Dispose(); session = null; capture = null; }   // Dispose 里先关发射再断开（DeviceSession.Hangup）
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
