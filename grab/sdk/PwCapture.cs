// 从 F:\我的工作\TPAC\software\src\Sdk\PwCapture.cs 移植（真机 td-test-2 的 mini 64:128 上跑通的版本）。改动只有：命名空间；
// 子孔径（PwSetup.ElementOffset）：回调里的绝对阵元号减去它再拼帧，换遍的 SetFMCElement 加上它；Start 加 pulse 参数
// （false = 只写设置、读回、不开发射：调用方读回核对过设置再调 Pulse 开发射，或调 Stop 收尾）；读回的接收范围先落到局部变量（消 CS0420）。
// 其余（含实测结论的注释）原样。
// 原文件头：
// 平面波采集（SDK 这一侧）：设置写进设备 → 锁里读回 → 开发射 → 回调里按（角度 = cycle / 每个角度的 cycle 数，接收阵元号）拼帧（PwAssembler）
// → 采集线程 Next 取最新一帧 → Stop 关发射。
// 两遍切换（RxMode.SwitchPasses）：Start 另开一个换遍线程，这一遍齐了 → 关发射 → 锁里 SetFMCElement 换下一遍 → 解锁 → 开发射。
// 回调规矩（指南 4.5、旧版 T04 在 EmuMon 上实测）：A 扫回调都在驱动的同一个线程上，pMax 回调返回后会被改写，只能在回调里拷走；
// 回调里不分配、不等锁、不调 SDK、不让异常穿出去。
// lFMCElementIndex 当探头上的绝对阵元号：厂商 UTKernelMatlab\mHWDeviceOEMPA.cpp 用它减 FMCElementStart（或这个 cycle 接收孔径的第一个阵元）。
// 回调格式按型号：PA1、PA2 是 0x00010103（带 csAcqInfoEx），mini、max 等是 0x00020203（厂商 OEMPAToolDemo 的 DeviceController.cpp 这样注册）。
// 0x0203 没有 csAcqInfoEx：阵元号在头里的 element（OEMPATool 的 DlgHW.cpp 拿它当 lFMCElementIndex），FMC 开没开看读回的（同 OEMPATool 用 swIsFullMatrixCapture）。
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using csDriverOEMPA;
using TpacGrab;

namespace TpacGrab.Sdk
{
    public sealed class PwCapture
    {
        volatile PwAssembler armed;
        PwSetup armedSetup;
        PwAssembler last;                 // 停了以后诊断还能看
        volatile int cyclesPerAngle = 1, elementOffset;
        volatile bool fmcOn;   // 读回的 FMC 开关（0x0203 回调里没有 bFullMatrixCapture）
        long callbacks, fmcCallbacks, errors, c0, f0;
        int minElement = int.MaxValue, maxElement = int.MinValue;   // 回调里见过的阵元号（只在回调线程上写）
        volatile string lastInfo, switchError, rxRange;
        Thread switcher;
        volatile bool stopping;

        /// <summary>收到的 A 扫回调数（含没上膛时的）、其中带 FMC 标志的、回调里出错的。诊断用。</summary>
        public long Callbacks { get { return Interlocked.Read(ref callbacks); } }
        public long FmcCallbacks { get { return Interlocked.Read(ref fmcCallbacks); } }
        public long Errors { get { return Interlocked.Read(ref errors); } }
        /// <summary>处理跟不上被新帧覆盖掉的帧数（这一次 Start 以来）。</summary>
        public long Dropped { get { PwAssembler a = last; return a == null ? 0 : a.Dropped; } }
        public bool Running { get { return armed != null; } }

        /// <summary>注册回调。当 DeviceSession 的 created 参数用，在会话线程上调。先注册 A 扫再注册 Info（指南 4.1）。</summary>
        public unsafe void Register(csHWDeviceOEMPA dev)
        {
            DeviceSession.Check(dev.SetAcquisitionParameter(this), "SetAcquisitionParameter");
            if (dev is csDriverOEMPA1.csHWDeviceOEMPA1 || dev is csDriverOEMPA2.csHWDeviceOEMPA2) DeviceSession.Check(dev.SetAcquisitionAscan_0x00010103(OnAscan), "SetAcquisitionAscan_0x00010103");
            else DeviceSession.Check(dev.SetAcquisitionAscan_0x00020203(OnAscan2), "SetAcquisitionAscan_0x00020203");
            DeviceSession.Check(dev.SetAcquisitionInfo(OnInfo), "SetAcquisitionInfo");
        }

        static long Join(uint high, uint low) { return (long)high << 32 | low; }   // 不要照抄示例的 low | high << 32（指南第 12 节第 34 条）

        unsafe int OnAscan(object p, ref csAcqInfoEx acq, ref csHeaderStream_0x0001 sh, ref csSubStreamAscan_0x0103 h, void* pMax, void* pMin, void* pSat)
        {
            try
            {
                bool fmc = acq.bFullMatrixCapture != 0;
                Put(fmc, fmc ? acq.lFMCElementIndex : 0, Join(h.seqHigh, h.seqLow), h.cycle, h.max, pMax, h.dataCount, h.dataSize, h.sign, (int)h.bitSize);
            }
            catch { Interlocked.Increment(ref errors); }   // 异常不能穿回驱动（指南 4.5）
            return 0;
        }

        // mini、max 的 A 扫。每点字节数、max、sign 直接从头里的原始字节取（位段同 0x0103：ascan_byte1 高 4 位、ascan_byte2 的 0x10 / 0x80，csDriverOEMPA.h）
        unsafe int OnAscan2(object p, ref csHeaderStream_0x0002 sh, ref csSubStreamAscan_0x0203 h, void* pMax, void* pMin, void* pSat)
        {
            try
            {
                bool fmc = fmcOn;
                Put(fmc, fmc ? h.element : 0, Join(h.seqHigh, h.seqLow), h.cycle, (h.ascan_byte2 & 0x10) != 0, pMax, h.dataCount, (h.ascan_byte1 & 0xf0) >> 4, (h.ascan_byte2 & 0x80) != 0, h.ascan_word1 & 0x3);
            }
            catch { Interlocked.Increment(ref errors); }
            return 0;
        }

        unsafe void Put(bool fmc, int element, long seq, int cycle, bool max, void* pMax, int count, int bytesPerSample, bool signed, int bits)
        {
            Interlocked.Increment(ref callbacks);
            if (fmc) Interlocked.Increment(ref fmcCallbacks);
            PwAssembler a = armed;
            if (a == null || !max || pMax == null) return;
            if (element < minElement) minElement = element;
            if (element > maxElement) maxElement = element;
            a.Put(seq, cycle / cyclesPerAngle, element - elementOffset, pMax, count, bytesPerSample, signed, (AscanBitSize)bits);
        }

        // 字符串是包装层新建的，这里只存引用
        int OnInfo(object p, string info) { lastInfo = info; return 0; }

        /// <summary>
        /// 写设置、读回帧的形状、开发射，之后每收齐一帧就能用 Next 取。返回帧的形状（没有数据）。
        /// setup 是生成 setupFile 用的参数（null = 别处来的设置文件：不是 FMC 时每个 cycle 一条 A 扫，Rx = 1）。
        /// requireFmc：设备没开 FMC 就报错、不开发射（不然采回来的是合成好的 A 扫，看着像每个阵元的）。
        /// </summary>
        public async Task<PwFrame> Start(DeviceSession s, string setupFile, PwSetup setup, bool requireFmc, bool pulse = true)
        {
            if (armed != null) throw new InvalidOperationException("已经在采集");
            // ReadFileWriteHW 自己锁设备，不要放在 Lock 里（指南 5.1）
            Func<Task> write = async () =>
            {
                if (!await s.Run(d => d.GetCustomizedOEMPA().ReadFileWriteHW(setupFile)))
                    throw new IOException("设置文件没写进设备：" + setupFile + (lastInfo != null ? "（驱动：" + lastInfo + "）" : ""));
            };
            await write();
            // td-test-2 的 mini 连上后第一次写 EnableFMC=1 被拒（SDK 报 pOEMPA->EnableFMC / Write data error，ReadFileWriteHW 照样返回 true），
            // 同一个文件再写一次就开了（推测：第一次写时设备里还是连接时的默认设置，1 个 cycle、Compression）。所以 FMC 没开再写一次
            if (requireFmc && !await s.Run(d => FmcEnabled(s, d)))
            {
                System.Diagnostics.Trace.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " 写设置后 FMC 没开，再写一次");
                await write();
            }
            string range = null;   // 不直接 out 到 volatile 字段（CS0420；原版有这条警告，本仓库要零警告）
            PwFrame shape = await s.Run(d => ReadBack(s, d, setup, out range));
            rxRange = range;
            if (requireFmc && !shape.Fmc)
                throw new InvalidOperationException("设备没打开 FMC：设备报告" + (await s.Run(d => d.GetSWDeviceOEMPA().IsFullMatrixCapture()) ? "支持 FMC，但设置写进去后 EnableFMC 读回是关的" : "不支持 FMC（固件选项没开；EmuMon 模拟的设备就是这样）"));
            bool pw = setup != null && shape.Fmc;
            cyclesPerAngle = pw ? setup.CyclesPerAngle : 1;
            elementOffset = pw ? setup.ElementOffset : 0;
            fmcOn = shape.Fmc;
            var asm = new PwAssembler(shape, pw && setup.Mode == RxMode.SwitchPasses ? setup.RxGroup : shape.Rx);   // 一帧几十 MB，在这里分配，不在回调里
            c0 = Callbacks; f0 = FmcCallbacks;
            minElement = int.MaxValue; maxElement = int.MinValue;
            switchError = null;
            stopping = false;
            last = asm;
            armedSetup = setup;
            armed = asm;
            if (pulse) await Pulse(s);   // pulse = false：armed 留着，调用方接着调 Pulse 或 Stop
            return shape;
        }

        /// <summary>开发射（Start(pulse: false) 之后，调用方读回核对过设置再调）。开不了时 Stop 再报错。</summary>
        public async Task Pulse(DeviceSession s)
        {
            PwAssembler asm = armed;
            PwSetup setup = armedSetup;
            if (asm == null) throw new InvalidOperationException("还没 Start，不能开发射");
            try { await s.Run(d => DeviceSession.Check(d.GetSWDevice().EnablePulser(true), "开发射")); }
            catch { await Stop(s); throw; }
            if (asm.Passes > 1)
            {
                switcher = new Thread(() => Switch(s, setup, asm)) { IsBackground = true, Name = "换遍" };
                switcher.Start();
            }
        }

        // 换遍线程：等第 k 遍齐了（看只增不减的完成次数），换下一遍。出错就停下不换，记在 Status 里（采集线程等不到帧会超时报出来）
        void Switch(DeviceSession s, PwSetup setup, PwAssembler asm)
        {
            try
            {
                for (int k = 0; !stopping; )
                {
                    long done = asm.PassCompletions(k);
                    while (!stopping && asm.PassCompletions(k) == done)
                    {
                        asm.Progress.Reset();
                        if (asm.PassCompletions(k) != done) break;
                        asm.Progress.Wait(200);
                    }
                    if (stopping) return;
                    k = (k + 1) % asm.Passes;
                    int first, lastEl, step = 1;
                    setup.GroupRange(k, out first, out lastEl);
                    first += setup.ElementOffset; lastEl += setup.ElementOffset;
                    s.Run(d =>
                    {
                        DeviceSession.Check(d.GetSWDevice().EnablePulser(false), "换遍：关发射");
                        bool ok;
                        using (s.Lock()) ok = d.SetFMCElement(ref first, ref lastEl, ref step);
                        DeviceSession.Check(ok, "换遍：SetFMCElement(" + first + ", " + lastEl + ")");
                        if (!stopping) DeviceSession.Check(d.GetSWDevice().EnablePulser(true), "换遍：开发射");
                    }).Wait();
                }
            }
            catch (Exception e) { switchError = e.GetBaseException().Message; }
        }

        /// <summary>取最新一帧（拷贝，调用方可以一直拿着）；timeoutMs 内没有新帧返回 null。只在一个线程上调。</summary>
        public PwFrame Next(int timeoutMs)
        {
            PwAssembler a = armed;
            if (a == null) return null;
            PwFrame f = a.Take(timeoutMs);
            if (f != null) f.Time = DateTime.Now;
            return f;
        }

        /// <summary>一句话说清这一次 Start 以来收到了什么、拼成了多少、丢了多少（超时报错用）。</summary>
        public string Status
        {
            get
            {
                PwAssembler a = last;
                if (a == null) return "还没开始采集";
                return string.Format("读回接收范围 " + rxRange + "；A 扫回调 {0}（FMC {1}），阵元号 {2}，出帧 {3}，处理跟不上丢 {4}，正在拼的帧有 {5} 格，从头收 {6} 次，重复 {7}，阵元号越界 {8}，点数不对 {9}，遍齐后多来 {10}{11}{12}{13}{14}",
                    Callbacks - c0, FmcCallbacks - f0, maxElement < minElement ? "没见过" : minElement + "–" + maxElement, a.Published, a.Dropped, a.Filled,
                    a.Restarts, a.Duplicates, a.OutOfRange,
                    a.BadLength + (a.BadLength > 0 ? "（来的是 " + a.LastBadCount + " 点 × " + a.LastBadBytes + " 字节，读回的点数是 " + a.Samples + "）" : ""), a.Extra, Errors > 0 ? "，回调出错 " + Errors : "",
                    a.Overlaps > 0 ? "，回调重叠（驱动从多个线程同时回调）" + a.Overlaps : "",
                    switchError != null ? "；换遍出错：" + switchError : "", lastInfo != null ? "；驱动：" + lastInfo : "");
            }
        }

        /// <summary>停：不再拼帧、停换遍、关发射。不管成功失败都停拼帧；关不掉时报错。</summary>
        public async Task Stop(DeviceSession s)
        {
            stopping = true;
            armed = null;
            Thread t = switcher;
            switcher = null;
            if (t != null) await Task.Run(() => t.Join(5000));
            bool off = await s.Run(d => d.GetSWDevice().EnablePulser(false) && !d.GetSWDevice().IsPulserEnabled());
            if (!off) throw new IOException("关发射失败，请检查设备");
        }

        // 锁里读回：Get 的值在 Unlock 之后才有效（指南 5.2），所以先全读、出了 using 再看
        static unsafe bool FmcEnabled(DeviceSession s, csHWDeviceOEMPA d)
        {
            bool fmc = false, ok;
            using (s.Lock()) ok = d.GetEnableFMC(&fmc);   // 值在解锁后才有效（指南 5.2）
            return ok && fmc;
        }

        // 吞吐只跑到设置的一半（td-test-2：填 100 MB/s，实测约 50）：把设备实际生效的时隙、FMC 子时隙和它们的下限写进日志，只读，不改设备
        static void LogTiming(DeviceSession s, csHWDeviceOEMPA d, PwSetup setup, bool fmc, bool okT, double slot, bool okS, double subAcq, double subReplay, int subs, double start, double range, int points)
        {
            Func<double, string> us = t => (t * 1e6).ToString("0.###") + " µs";
            var log = new System.Text.StringBuilder(DateTime.Now.ToString("HH:mm:ss") + " 设备时隙：");
            log.Append("cycle 0 时隙 " + (okT ? us(slot) : "读不出") + (setup != null ? "（设置 " + us(setup.TimeSlot) + "）" : ""));
            if (okT && slot > 0 && setup != null && fmc) log.Append("，按它算 " + (setup.RxGroup * points * 2.0 / slot / 1e6).ToString("F1") + " MB/s");
            if (fmc)
            {
                log.Append("；FMC 子时隙 " + subs + " 个，采集 " + (okS ? us(subAcq) + "、回放 " + us(subReplay) : "读不出"));
                double tMin = 0, acqMin = 0, replayMin = 0, replayFast = 0;
                bool okL;
                using (s.Lock()) okL = d.GetFMCTimeLimitation(start, range, slot, ref tMin, ref acqMin, ref replayMin, ref replayFast);
                log.Append(okL ? "；下限：时隙 " + us(tMin) + "、子时隙采集 " + us(acqMin) + "、回放 " + us(replayMin) + "（按吞吐最快的回放 " + us(replayFast) + "）" : "；下限读不出");
            }
            double max = d.GetSWDeviceOEMPA().GetMaximumThroughput();   // 头文件：字节/秒
            log.Append("；设备报的最大吞吐 " + (max / 1e6).ToString("F1") + " MB/s");
            System.Diagnostics.Trace.WriteLine(log.ToString());
        }

        static unsafe PwFrame ReadBack(DeviceSession s, csHWDeviceOEMPA d, PwSetup setup, out string rxRange)
        {
            int cycles = -1, start = 0, stop = -1, step = 1;
            bool fmc = false, okC, okF, okE;
            using (s.Lock())
            {
                okC = d.GetCycleCount(&cycles);
                okF = d.GetEnableFMC(&fmc);
                okE = d.GetFMCElement(&start, &stop, &step);   // 设备没开 FMC 时返回 false（EmuMon 实测）
            }
            DeviceSession.Check(okC && cycles > 0, "读回 cycle 数");
            fmc = okF && fmc;
            double slot = 0, subAcq = 0, subReplay = 0;
            int subs;
            bool okT, okS;
            using (s.Lock())
            {
                okT = d.GetTimeSlot(0, &slot);
                okS = d.GetFMCSubTimeSlotAcq(0, &subAcq) & d.GetFMCSubTimeSlotReplay(0, &subReplay);
                subs = d.GetFMCSubTimeSlotCount();
            }
            // 只记下来给诊断看：拼帧用数据里的绝对阵元号，不用它；按 cycle 分两半时驱动把它设成 -1（用各 cycle 的孔径）
            rxRange = !fmc ? "（不是 FMC）" : okE ? start + "–" + stop + (step != 1 ? " 步 " + step : "") : "读不出";
            // 每个 cycle 的点数、范围、起点：一帧是规整的 [接收][角度][采样]，要求都一样；不一样时明确报错，不补 0、不截断
            var points = new int[cycles];
            var range = new double[cycles];
            var a0 = new double[cycles];
            var ok = new bool[cycles];
            csEnumCompressionType comp;
            int factor = 0;
            fixed (int* pp = points)
            fixed (double* pr = range, ps = a0)
            {
                using (s.Lock())
                    for (int c = 0; c < cycles; c++) ok[c] = d.GetAscanRange(c, pr + c, &comp, pp + c, &factor) & d.GetAscanStart(c, ps + c);
            }
            for (int c = 0; c < cycles; c++)
            {
                DeviceSession.Check(ok[c] && points[c] > 1 && range[c] > 0, "读回 cycle " + c + " 的 A 扫范围");
                if (points[c] != points[0] || Math.Abs(range[c] - range[0]) > 1e-12 || Math.Abs(a0[c] - a0[0]) > 1e-12)
                    throw new InvalidOperationException(string.Format("各 cycle 的 A 扫不一样（cycle 0：起点 {0:F2} µs、范围 {1:F2} µs、{2} 点；cycle {3}：{4:F2} µs、{5:F2} µs、{6} 点）：一帧要求每个 cycle 都一样",
                        a0[0] * 1e6, range[0] * 1e6, points[0], c, a0[c] * 1e6, range[c] * 1e6, points[c]));
            }
            bool pw = setup != null && fmc;
            if (pw && cycles != setup.CycleCount) throw new InvalidOperationException("读回 " + cycles + " 个 cycle，设置是 " + setup.CycleCount + " 个");
            // 点数含两头：旧版在 EmuMon 上 30 µs 读回 3001 点，100 MHz（时钟周期 1e-8 s）
            // 设置文件的 PointFactor ≥ 2 时驱动读回的点数就是设备来的（td-test-2 的 mini FMC 实测），见 PwSetup.PointFactor
            int n = points[0];
            double dt = range[0] / (points[0] - 1);
            rxRange += "；读回 " + n + " 点、" + (1e-6 / dt).ToString("0.##") + " MHz";
            LogTiming(s, d, setup, fmc, okT, slot, okS, subAcq, subReplay, subs, a0[0], range[0], n);
            // 驱动把点数截到上限（mini FMC 是 4095 点），来的就只有这么长：直接报，不悄悄把范围缩短
            if (pw && n < setup.Points)
                throw new InvalidOperationException(string.Format("A 扫最多 {0} 点：{1:0.##} MHz 下范围最多 {2:0.#} µs，现在要 {3:0.#} µs（{4} 点）。降低采样率或缩短 A 扫范围",
                    n, setup.SampleRate / 1e6, (n - 1) / setup.SampleRate * 1e6, setup.Range * 1e6, setup.Points + 1));
            return new PwFrame
            {
                Angles = pw ? setup.Shots : cycles,
                Rx = pw ? setup.Elements : 1,
                Samples = n,
                Start = a0[0],
                SampleStep = dt,
                Fmc = fmc,
                Device = s.Info,
                Setup = setup,
            };
        }
    }
}
