// OEMPA FMC 采集的离线部分（不碰 SDK）：从 F:\我的工作\TPAC\software\src\Core\{Pw.cs, DeviceInfo.cs}（真机 td-test-2 的 mini 64:128 上跑通的版本）移植，
// 只留接触式 CTFM（原版的 PwSetup.Tfm：每次 TxCount 个阵元同时发、延时 0，下一次挪 TfmStep 个；默认 1 / 1 = 单阵元全矩阵）要用的部分，实测结论的注释原样带过来：
//   PwSetup：探头子孔径、发法、窗、增益 → 设置文件（FMC：每个接收阵元单独回一条 A 扫；Rectification=Signed、GateCount=0，不写 DAC / TGC，不平均）
//   PwFrame：一帧，内存按 [接收阵元][发射][采样] 排（C 顺序）
//   PwAssembler：SDK 回调线程上拼帧；三块缓冲轮换，回调里不分配、不加锁（原样）
// 相对原版的改动只有：去掉楔块 / 平面波 / 成像区域；加 ElementOffset（子孔径在探头上的起始阵元，写进设置文件的阵元号都加它，帧里从 0 编号）、
// PulseWidthS（可覆盖默认的半周期脉宽）、PwFrame.StartTicks（这一帧第一条 A 扫进来的时刻：请求之前就开始拼的旧帧据此扔掉）。
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TpacGrab
{
    /// <summary>设备型号。数值和 SDK 的 csEnumHardware（Common.h:30 enumHardware）一一对应，Sdk 层直接强转。</summary>
    public enum Hardware { None, OEMPA1, OEMMC1, OEMPA2, OEMPAmini, OEMMC2, OEMMCu, OEMPAmax, OEMMCuF, OEMPAmicro, OEMPAsave, OEMPAX }

    public class DeviceInfo
    {
        public Hardware Hardware;
        public string SerialNumber = "";
        public string BoardName = "";
        /// <summary>阵元数上限（带多路复用时是复用后的总数）。</summary>
        public int ElementCount;
        /// <summary>孔径上限：一次能激发的阵元数。</summary>
        public int ApertureCount;
        public int FirmwareId;
        /// <summary>SDK 内核版本（csKernelDriver.GetVersion）。</summary>
        public string SdkVersion = "";
    }

    /// <summary>A 扫位数。数值同 SDK 的 csEnumBitSize。</summary>
    public enum AscanBitSize { Bits8, Bits12, Bits16, Log8 }

    /// <summary>
    /// 多于 64 个接收阵元怎么收（设备一次最多收 64 个）。哪种能用只有真机能定，所以三种都留着：
    /// CycleHalves：每次发射两个 cycle（同样的发射），分别收前一半、后一半；[Root] 不写 FMCElementStart/Stop，每个 cycle 按自己 [Receiver] 的阵元收。
    ///   td-test-2 的 mini（64:128）实测能用（2026-11-19）：mini 的驱动按各 cycle 的 [Receiver] 阵元设多路开关。默认。
    /// SwitchPasses：先收前一半，关发射、锁里 SetFMCElement 改成后一半、再开发射；td-test-2 上换遍被拒，留着不删。
    /// AllAtOnce：接收范围一次设成全部，看设备自己能不能分两次收（没实测）。
    /// </summary>
    public enum RxMode { CycleHalves, SwitchPasses, AllAtOnce }

    public class PwSetup
    {
        // ---- 探头子孔径：第 ElementOffset … ElementOffset + Elements − 1 号阵元（0 起），每次发射都收这一整组 ----
        public int Elements = 16;
        public int ElementOffset;
        public double Pitch = 0.6e-3;
        public double Frequency = 5e6;          // 探头中心频率：定默认脉宽（半个周期）
        public double? PulseWidthS;
        // ---- CTFM 发法（同原版）：第 a 次发射 = 子孔径里 TxFirstOf(a) 起的 TxCount 个阵元同时发（延时 0），孔径出了子孔径就停。默认 0 / 1 / 1 = 单阵元全矩阵 ----
        public int TxFirst, TxCount = 1, TfmStep = 1;
        /// <summary>设备一次最多激发几个阵元（原版：「设备一次最多激发 64 个」）。</summary>
        public const int MaxTx = 64;
        // ---- 采集 ----
        public double Start;                    // A 扫起点（相对发射）
        public double Range = 60e-6;
        public double GainAnalog = 40, GainDigital;
        /// <summary>目标吞吐量（字节/s），定 TimeSlot。丢数据就调小；td-test-2 的 mini 填 100 MB/s 实测约 50。</summary>
        public double Throughput = 50e6;
        public RxMode Mode = RxMode.CycleHalves;

        /// <summary>FMC 的最高采样率：厂商 OEMPAToolDemo（mini、max 用的那个）DeviceController.h 的 MAX_SAMPLING_FREQUENCY_FMC（普通相控阵是 100 MHz）。</summary>
        public const double MaxSampleRate = 50e6;
        /// <summary>
        /// 采样率 = 50 MHz / n（1–128）。设备时钟是 100 MHz，设置文件写 PointFactor = 2n（CompressionType=Decimation）：
        /// td-test-2 的 mini 在 FMC 下 PointFactor 1 和 2 都按 50 MHz 采，驱动读回的点数只有 ≥ 2 时和来的对得上（2026-11-19）。
        /// </summary>
        public int PointFactor = 1;
        public double SampleRate { get { return MaxSampleRate / PointFactor; } }

        public int Points { get { return (int)Math.Round(Range * SampleRate); } }
        public double PulseWidth { get { return PulseWidthS ?? 0.5 / Frequency; } }
        /// <summary>设备一个 cycle 最多收几路（mini 64:128）。</summary>
        public const int MaxRx = 64;
        /// <summary>一组接收阵元有几个：一个 cycle 收得下（≤ MaxRx 个阵元）就不分；再多分两半；一次收全部时是全部。</summary>
        public int RxGroup { get { return Mode == RxMode.AllAtOnce || Elements <= MaxRx ? Elements : (Elements + 1) / 2; } }
        public int Groups { get { return (Elements + RxGroup - 1) / RxGroup; } }
        /// <summary>sequence 之间要切换几遍（只有 SwitchPasses 是 2）。</summary>
        public int Passes { get { return Mode == RxMode.SwitchPasses ? Groups : 1; } }
        public int CyclesPerAngle { get { return Mode == RxMode.CycleHalves ? Groups : 1; } }
        /// <summary>一帧发几次（帧里的「发射」维）：从 TxFirst 起每次挪 TfmStep 个阵元，孔径出了子孔径就停（同原版；单阵元全矩阵 = Elements 次）。</summary>
        public int Shots { get { return Math.Max(0, (Elements - TxFirst - TxCount) / Math.Max(1, TfmStep) + 1); } }
        /// <summary>第 a 次发射的第一个阵元（子孔径里的号，0 起）。</summary>
        public int TxFirstOf(int a) { return TxFirst + a * TfmStep; }
        /// <summary>第 a 次发射同时发的阵元（探头上的绝对号）：设置文件写它，读回检查（tx_plan）比它。</summary>
        public int[] TxElements(int a) { return Enumerable.Range(ElementOffset + TxFirstOf(a), TxCount).ToArray(); }
        public int CycleCount { get { return Shots * CyclesPerAngle; } }
        /// <summary>每个 cycle 的时隙（s）：一个 cycle 回 RxGroup 条 A 扫（每点 2 字节），按目标吞吐量摊。</summary>
        public double TimeSlot { get { return RxGroup * Points * 2.0 / Throughput; } }
        /// <summary>采一帧大约要多久（s），不含切换接收范围的时间。</summary>
        public double FrameTime { get { return CycleCount * Passes * TimeSlot; } }

        /// <summary>第 k 组接收阵元（含两头，子孔径里的编号）。</summary>
        public void GroupRange(int k, out int first, out int last)
        {
            first = k * RxGroup;
            last = Math.Min(Elements, first + RxGroup) - 1;
        }

        public void Check()
        {
            if (Elements < 1 || ElementOffset < 0) throw new ArgumentOutOfRangeException("PwSetup", "阵元数要大于 0，起始阵元不能为负");
            if (TxCount < 1 || TxCount > MaxTx || TxFirst < 0 || TfmStep < 1 || TxFirst + TxCount > Elements)
                throw new ArgumentOutOfRangeException("PwSetup", "发射：" + TxFirst + " 起 " + TxCount + " 个、步进 " + TfmStep + "（要 1–" + MaxTx + " 个、步进 ≥ 1、不出 " + Elements + " 个阵元的子孔径）");
            if (Range <= 0 || Start < 0 || Throughput <= 0 || Frequency <= 0 || PulseWidth <= 0) throw new ArgumentOutOfRangeException("PwSetup", "范围、吞吐、频率、脉宽要大于 0，起点不能为负");
            if (PointFactor < 1 || PointFactor > 128) throw new ArgumentOutOfRangeException("PwSetup", "抽点倍数要在 1–128（采样率 50 MHz 除以它）");
        }

        /// <summary>
        /// 设置文件（OEMPA 格式，照厂商 Setup_FMC_example_5MBs.txt 和 Files\OEMPA\setup.txt 的写法）：cycle c 是第 c / CyclesPerAngle 次发射，
        /// 同时发这一次的 TxCount 个阵元、延时全 0、脉宽一样（同原版 CTFM；手册 7.2：FMC 下多阵元发射的延时和相控阵一样写）。接收：CycleHalves 每个 cycle 写全它那一组阵元（延时、增益 0），[Root] 不写 FMCElementStart/Stop
        /// （写了驱动就不读各 cycle 的接收阵元）；另两种用简化写法（一个阵元、延时 0，套用到整个范围），[Root] 写第 0 组（SwitchPasses 由采集在两遍之间改）或全部。
        /// </summary>
        public string Text()
        {
            Check();
            int first, last, off = ElementOffset;
            GroupRange(0, out first, out last);
            var s = new StringBuilder();
            Action<string> L = x => s.Append(x).Append("\r\n");
            Func<double, string> us = v => (v * 1e6).ToString("F6", CultureInfo.InvariantCulture);
            Func<double, string> db = v => v.ToString("F6", CultureInfo.InvariantCulture) + " dB";
            L("[Root]"); L("VersionDriverOEMPA=1.1.5.3"); L("CycleCount=" + CycleCount);
            if (Mode != RxMode.CycleHalves) { L("FMCElementStart=" + (off + first)); L("FMCElementStop=" + (off + last)); }
            L("EnableFMC=1"); L("DisableUSB3=1"); L("AscanBitSize=12Bits"); L("");
            for (int c = 0; c < CycleCount; c++)
            {
                int a = c / CyclesPerAngle, g0, g1;
                GroupRange(c % CyclesPerAngle, out g0, out g1);
                L("[Cycle:" + c + "]"); L("GainDigital=" + db(GainDigital)); L("BeamCorrection=0.0 dB"); L("Start=" + us(Start) + " us"); L("Range=" + us(Range) + " us");
                L("TimeSlot=" + us(TimeSlot) + " us"); L("PointFactor=" + 2 * PointFactor); L("CompressionType=Decimation"); L("Rectification=Signed"); L("FilterIndex=1");   // FMC 下 FIR 不起作用（厂商 MINI_Filters_AppNote），照厂商例子写 1
                L("GainAnalog=" + db(GainAnalog)); L("GateCount=0"); L("");
                // TxCount = 1 时和原来的单阵元写法逐行相同（Element_0=…、Delay_0=0.000000 us、Width_0=…）
                L("[Cycle:" + c + "\\Pulser]"); L("WedgeDelay=0.0 us");
                L("Element.count=" + TxCount); Rows(L, "Element", TxElements(a).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray(), "");
                L("Delay.count=" + TxCount + ";1"); Rows(L, "Delay", Enumerable.Repeat(us(0), TxCount).ToArray(), " us");
                L("Width.count=" + TxCount); Rows(L, "Width", Enumerable.Repeat(us(PulseWidth), TxCount).ToArray(), " us"); L("");
                L("[Cycle:" + c + "\\Receiver]"); L("WedgeDelay=0.0 us");
                if (Mode == RxMode.CycleHalves)
                {
                    int n = g1 - g0 + 1;
                    L("Element.count=" + n); Rows(L, "Element", Enumerable.Range(off + g0, n).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray(), "");
                    L("Focusing=Standard"); L("Delay.count=" + n + ";1"); Rows(L, "Delay", Enumerable.Repeat("0.0", n).ToArray(), " us");
                    L("Gain.count=" + n); Rows(L, "Gain", Enumerable.Repeat("0.0", n).ToArray(), " dB");
                }
                else { L("Element.count=1"); L("Element=" + (off + first)); L("Focusing=Standard"); L("Delay.count=1;1"); L("Delay=0.0 us"); L("Gain.count=1"); L("Gain=0.0 dB"); }
                L("FocalTimeOfFlight.count=1"); L("FocalTimeOfFlight=0.0 us"); L("");
            }
            return s.ToString();
        }

        /// <summary>
        /// 设置文本落成一个只给这一次下载用的文件，交给 read（SDK 的 ReadFileWriteHW）读，读完（成功、失败都）删掉。
        /// 文件名带进程号 + GUID、CreateNew：原来两个 TpacGrab 进程共用一个 tpacgrab_setup.txt，一个能在另一个写完、SDK 还没读的空当里把文件换掉。
        /// 删不掉（SDK 还拿着）只记日志：名字不会再有人用。
        /// </summary>
        public static void Download(string dir, string text, Action<string> read)
        {
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "tpacgrab_setup_" + Process.GetCurrentProcess().Id + "_" + Guid.NewGuid().ToString("N") + ".txt");
            byte[] b = Encoding.ASCII.GetBytes(text);
            using (var f = new FileStream(file, FileMode.CreateNew)) f.Write(b, 0, b.Length);
            try { read(file); }
            finally
            {
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Console.Error.WriteLine("TpacGrab：删设置文件 " + file + "：" + e.Message); }
            }
        }

        // 一行 8 个：Element_0=0;1;…;7、Element_8=…（厂商 setup.txt 的写法）
        static void Rows(Action<string> L, string key, string[] v, string unit)
        {
            for (int i = 0; i < v.Length; i += 8) L(key + "_" + i + "=" + string.Join(";", v.Skip(i).Take(8)) + unit);
        }
    }

    /// <summary>一帧：Data 按 [接收阵元][发射][采样] 排（C 顺序）。</summary>
    public class PwFrame
    {
        public int Angles, Rx, Samples;
        public short[] Data;
        /// <summary>第一个采样的时刻、采样间隔（s），相对发射（设备读回的 A 扫起点）。</summary>
        public double Start, SampleStep;
        public int BytesPerSample = 2;
        public bool Signed = true;
        public AscanBitSize BitSize;
        /// <summary>设备的 FMC 开着：false 时每个 cycle 只有一条合成好的 A 扫（Rx = 1）。</summary>
        public bool Fmc;
        public long Seq;
        public DateTime Time;
        /// <summary>这一帧第一条 A 扫写进缓冲的时刻（Stopwatch 计数）。</summary>
        public long StartTicks;
        public DeviceInfo Device = new DeviceInfo();
        public PwSetup Setup;

        /// <summary>有效位数（满刻度 = 2^(位数 − 1)）：mini / max 的 FMC 数据是 14 位，头里却报 16 位
        /// （厂商 OEMPATool：ChildView.cpp 里按 g_iFMCBitSize = 14 算；td-test-2 实测按 16 位定满刻度时 A 扫只占屏高 1/4）。同 python\undt\pastudio.py 的算法。</summary>
        public int EffectiveBits
        {
            get
            {
                int bits = Math.Min(8 * BytesPerSample, BitSize == AscanBitSize.Bits12 ? 12 : BitSize == AscanBitSize.Bits16 ? 16 : 8);
                Hardware hw = Device != null ? Device.Hardware : Hardware.None;
                return Fmc && (hw == Hardware.OEMPAmini || hw == Hardware.OEMPAmax) && bits > 14 ? 14 : bits;
            }
        }

        /// <summary>拷一份（withData = false 时只拷形状和参数，Data 为 null）。</summary>
        public PwFrame Clone(bool withData = true)
        {
            var c = (PwFrame)MemberwiseClone();
            c.Data = withData && Data != null ? (short[])Data.Clone() : null;
            return c;
        }
    }

    /// <summary>
    /// 在 SDK 回调线程上连续拼帧。一条 A 扫按（发射 = cycle，接收阵元号）放进格子；接收阵元分几遍收，每一遍的格子要来自同一个序号，
    /// 所有遍都齐了发布一帧，换一块缓冲接着收。一遍齐了以后、整帧发布前再来的同一遍数据不收（切换接收范围时还在路上的）。
    /// 三块预分配的缓冲轮换（回调在写的、发布了待取的、采集线程上次取走的）：Put 不分配、不加锁；处理跟不上时新帧覆盖没取走的，记 Dropped。
    /// Put 只能一个线程调（SDK 的 A 扫回调都在同一个线程上，旧版 T04 在 EmuMon 上实测）；Take 只能一个线程调。
    /// </summary>
    public sealed class PwAssembler
    {
        const int Fresh = 4;   // shared 里的标志位：发布了、还没取走
        readonly PwFrame[] buf = new PwFrame[3];
        int write, read = 1, shared = 2;   // 三块缓冲各在谁手里；shared 低两位是下标
        readonly bool[] filled;
        readonly int angles, rx, samples, passWidth, passes;
        readonly long[] passSeq;
        readonly int[] passCount;
        readonly long[] passDone;
        int count, writing;
        long published, dropped, taken, overlaps;
        readonly ManualResetEventSlim ready = new ManualResetEventSlim(), progress = new ManualResetEventSlim();
        /// <summary>诊断：同一格又来一次、阵元号超出范围、没收齐就换了序号（从头收这一遍）、点数和读回的对不上、遍已齐还来的。</summary>
        public int Duplicates, OutOfRange, Restarts, BadLength, Extra;
        /// <summary>最近一条「点数不对」的点数和每点字节数（真机上第一次就靠它定位格式差在哪）。</summary>
        public int LastBadCount, LastBadBytes;
        public int Samples { get { return samples; } }

        /// <param name="shape">帧的形状（Angles、Rx、Samples 和其他字段；Data 不用）。</param>
        /// <param name="rxPerPass">每遍收几个阵元（阵元号 / 它 = 第几遍）。</param>
        public PwAssembler(PwFrame shape, int rxPerPass)
        {
            if (shape.Angles < 1 || shape.Rx < 1 || shape.Samples < 1 || rxPerPass < 1) throw new ArgumentOutOfRangeException("shape", "发射、接收、采样数、每遍阵元数都要大于 0");
            angles = shape.Angles; rx = shape.Rx; samples = shape.Samples; passWidth = rxPerPass;
            passes = (rx + rxPerPass - 1) / rxPerPass;
            int n = checked(angles * rx * samples);
            for (int i = 0; i < 3; i++) { buf[i] = shape.Clone(); buf[i].Data = new short[n]; }
            filled = new bool[angles * rx];
            passSeq = new long[passes];
            passCount = new int[passes];
            passDone = new long[passes];
            for (int p = 0; p < passes; p++) passSeq[p] = long.MinValue;
        }

        public int Passes { get { return passes; } }
        /// <summary>这一帧已经收到的格子数。</summary>
        public int Filled { get { return Volatile.Read(ref count); } }
        /// <summary>第 p 遍一共齐过几次（只增不减；最后一遍齐了整帧马上发布、计数清零，所以换遍看这个，不看格子数）。</summary>
        public long PassCompletions(int p) { return Interlocked.Read(ref passDone[p]); }
        public long Published { get { return Interlocked.Read(ref published); } }
        public long Dropped { get { return Interlocked.Read(ref dropped); } }
        public long Taken { get { return Interlocked.Read(ref taken); } }
        /// <summary>两个线程同时调 Put、后来的那条被扔掉的次数（应当一直是 0）。</summary>
        public long Overlaps { get { return Interlocked.Read(ref overlaps); } }
        /// <summary>有一遍齐了就 Set；只给换遍的那一个线程用（它自己 Reset），和 Take 用的事件分开。</summary>
        public ManualResetEventSlim Progress { get { return progress; } }

        int PassSize(int p) { return Math.Min(rx, (p + 1) * passWidth) - p * passWidth; }

        /// <summary>
        /// 拷一条 A 扫（src 指向 count 个采样，每个 bytesPerSample 字节）到（angle，element）。
        /// count 要等于读回的点数；FMC「简化接收」时一条回调可能装着多个接收阵元（推测，没实测）：count 是点数的整数倍时从 element 往后切开。
        /// 发布了一帧时返回 true。
        /// </summary>
        public unsafe bool Put(long seq, int angle, int element, void* src, int count, int bytesPerSample, bool signed, AscanBitSize bits)
        {
            // 拼帧不加锁，只许一个线程同时写。PA1 的驱动只从一个线程回调（EmuMon 实测），max 没测：真重叠了扔掉后来的那条、计数，不写坏帧
            if (Interlocked.Exchange(ref writing, 1) != 0) { Interlocked.Increment(ref overlaps); return false; }
            try { return Write(seq, angle, element, src, count, bytesPerSample, signed, bits); }
            finally { Volatile.Write(ref writing, 0); }
        }

        unsafe bool Write(long seq, int angle, int element, void* src, int count, int bytesPerSample, bool signed, AscanBitSize bits)
        {
            int chunks = count / samples;
            if (src == null || count <= 0 || (bytesPerSample != 1 && bytesPerSample != 2) || chunks < 1 || chunks * samples != count)
            {   // 不补 0、不截断：这一格空着，超时信息里能看到
                BadLength++; LastBadCount = count; LastBadBytes = bytesPerSample;
                return false;
            }
            PwFrame d = buf[write];
            bool done = false;
            for (int k = 0; k < chunks; k++)
            {
                int r = element + k;
                if (angle < 0 || angle >= angles || r < 0 || r >= rx) { OutOfRange++; continue; }
                int p = r / passWidth;
                if (passCount[p] == angles * PassSize(p)) { Extra++; continue; }
                if (seq != passSeq[p])
                {
                    if (passCount[p] > 0) { ClearPass(p); Restarts++; }
                    passSeq[p] = seq;
                }
                int cell = r * angles + angle;
                if (filled[cell]) { Duplicates++; continue; }
                int o = cell * samples;
                if (this.count == 0) d.StartTicks = Stopwatch.GetTimestamp();   // QPC，回调里能调：不分配、不等锁
                if (bytesPerSample == 2) { short* q = (short*)src + k * samples; for (int i = 0; i < samples; i++) d.Data[o + i] = q[i]; }
                else if (signed) { sbyte* q = (sbyte*)src + k * samples; for (int i = 0; i < samples; i++) d.Data[o + i] = q[i]; }
                else { byte* q = (byte*)src + k * samples; for (int i = 0; i < samples; i++) d.Data[o + i] = q[i]; }
                filled[cell] = true;
                this.count++;
                if (++passCount[p] == angles * PassSize(p)) { Interlocked.Increment(ref passDone[p]); progress.Set(); }   // 一遍齐了：可以换下一遍
                d.BytesPerSample = bytesPerSample; d.Signed = signed; d.BitSize = bits; d.Seq = seq;
                if (this.count == angles * rx) { Publish(d); done = true; d = buf[write]; }   // 这条回调剩下的块写进新的缓冲，不写进刚发布的
            }
            return done;
        }

        void ClearPass(int p)
        {
            for (int r = p * passWidth, e = r + PassSize(p); r < e; r++)
                for (int a = 0; a < angles; a++)
                    if (filled[r * angles + a]) { filled[r * angles + a] = false; count--; }
            passCount[p] = 0;
        }

        void Publish(PwFrame d)
        {
            d.Time = DateTime.Now;
            Array.Clear(filled, 0, filled.Length);
            count = 0;
            for (int p = 0; p < passes; p++) { passCount[p] = 0; passSeq[p] = long.MinValue; }
            int old = Interlocked.Exchange(ref shared, write | Fresh);
            if ((old & Fresh) != 0) Interlocked.Increment(ref dropped);
            write = old & 3;
            Interlocked.Increment(ref published);
            ready.Set();
        }

        /// <summary>
        /// 取最新一帧的拷贝；timeoutMs 内没有新帧返回 null。拷贝在调用线程上分配，调用方可以一直拿着。
        /// shortcut: 每帧新分配一份，GC 成了瓶颈再换对象池
        /// </summary>
        public PwFrame Take(int timeoutMs)
        {
            int deadline = Environment.TickCount + timeoutMs;
            while (true)
            {
                ready.Reset();
                if ((Volatile.Read(ref shared) & Fresh) != 0)
                {
                    read = Interlocked.Exchange(ref shared, read) & 3;
                    Interlocked.Increment(ref taken);
                    return buf[read].Clone();
                }
                int left = deadline - Environment.TickCount;
                if (left <= 0 || !ready.Wait(left)) return null;
            }
        }
    }
}
