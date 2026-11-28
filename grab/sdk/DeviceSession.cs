// 从 F:\我的工作\TPAC\software\src\Sdk\DeviceSession.cs 原样移植（真机 td-test-2 的 mini、EmuMon 上跑过的版本），只改了命名空间、多进程登记名，
// 去掉 DeviceInfo 里没用的通信方式字段。实测结论的注释都留着。
// 设备会话：一台设备一个会话线程，设备对象在这个线程上创建、使用、释放，所有 SDK 调用都排队到这里（DESIGN.md 第 4 节）。
// 型号在构造时定死（指南第 2 节）；同一个会话可以反复连接、断开，设备对象尽量复用（指南 3.4：每新建一个都会泄漏一个 gcroot），
// 重连失败时才换新对象（见 Connect）。
// 会话线程跑 WinForms 消息循环，排队就是往它的隐藏窗口 BeginInvoke：驱动把多进程登记做成注册线程上的隐藏窗口
// （UTDriverOEMPA MultiProcess Window），这个线程不处理消息时别的进程查不到我们连着设备（EmuMon 实测）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using csDriverOEMPA;

namespace TpacGrab.Sdk
{
    /// <summary>状态计数的快照。会话线程每秒（以及每次连接、断开后）换一个新的，别的线程直接读。</summary>
    public class DeviceStatus
    {
        public bool Connected, Pulser;
        /// <summary>会话里失败的操作数（SDK 返回 false 或抛异常）。</summary>
        public int Errors;
        /// <summary>通信错误（GetStreamError，严重）。</summary>
        public int StreamErrors;
        public int LostAscan, LostCscan, LostEncoder, LostSocket, LostUsb3;
        /// <summary>收到的数据量，字节/s（GetStreamDataSize 的增量）。</summary>
        public double Throughput;
        public int CrtInvalidParameters;
    }

    public sealed class DeviceSession : IDisposable
    {
        const int PollMs = 1000;
        static readonly object processLock = new object();
        // 本进程各会话连着的地址（processLock 保护）。IsMultiProcessConnected 只查别的进程（EmuMon 实测：自己连着时返回 false）
        static readonly HashSet<string> connectedHere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        readonly Hardware hw;
        readonly Action<csHWDeviceOEMPA> created;
        readonly Thread thread;
        readonly object gate = new object();
        Control pump;          // 会话线程上的隐藏窗口
        bool closed;           // 已经排了释放，不再收新操作（gate 保护）
        csHWDeviceOEMPA dev;   // 静态类型用基类：Dispose 走完整的析构链（指南 3.4）
        bool registered, locked;
        string held;           // 这个会话占着的地址（在 connectedHere 里）
        bool opened;           // 现在这个设备对象连上过（只用来在日志里分清「新对象连」和「原对象再连」）
        int errors;
        ulong lastBytes;
        long lastTicks;
        volatile DeviceStatus status = new DeviceStatus();
        volatile DeviceInfo info = new DeviceInfo();

        public DeviceStatus Status { get { return status; } }
        /// <summary>最近一次连接时读到的设备信息。</summary>
        public DeviceInfo Info { get { return info; } }

        /// <summary>
        /// created：每建一个设备对象就在会话线程上调一次，注册采集回调写在这里（指南 4.1：每个新对象都要重新注册）。
        /// 除了构造时，重连失败换新对象时也会调（见 Connect）。
        /// </summary>
        public DeviceSession(Hardware hw, Action<csHWDeviceOEMPA> created = null)
        {
            this.hw = hw;
            this.created = created;
            var ready = new ManualResetEventSlim();
            thread = new Thread(() =>
            {
                pump = new Control();
                pump.CreateControl();   // 有了句柄，别的线程才能 BeginInvoke
                var poll = new System.Windows.Forms.Timer { Interval = PollMs };
                poll.Tick += (s, e) => Poll();
                poll.Start();
                ready.Set();
                Application.Run();
                poll.Dispose();
                pump.Dispose();
            }) { IsBackground = true, Name = "设备会话 " + hw };
            thread.SetApartmentState(ApartmentState.STA);   // 和厂商示例一样在 STA 的消息循环线程上用 SDK
            thread.Start();
            ready.Wait();
            try { Post(() => { Create(); return true; }).GetAwaiter().GetResult(); }
            catch { Dispose(); throw; }
        }

        void Create()
        {
            opened = false;
            // 要在建第一个设备对象之前注册（CH:1617）。登记窗口建在注册它的线程上，线程结束窗口就没了
            // shortcut: 多进程登记跟着第一个会话；同时开多台设备、先关掉第一台时登记就没了。T12 多设备时改成进程级的线程
            lock (processLock)
                if (!csHWDeviceOEMPA.IsMultiProcessRegistered())
                {
                    Check(csHWDeviceOEMPA.RegisterMultiProcess("TpacGrab"), "RegisterMultiProcess");
                    registered = true;
                }
            dev = New(hw);
            if (created != null) created(dev);
        }

        // new 写在 lambda 里：lambda 是单独的方法，调到才 JIT，所以只加载用到的那个型号的 C# 包装程序集
        // （原生驱动不管用哪个型号都全部加载，实测）。只有 PA1 在 EmuMon 上实测过，其他型号只编译过
        static csHWDeviceOEMPA New(Hardware hw)
        {
            Func<csHWDeviceOEMPA> make;
            switch (hw)
            {
                case Hardware.OEMPA1:
                case Hardware.OEMMC1: make = () => new csDriverOEMPA1.csHWDeviceOEMPA1(); break;   // MC1 共用 PA1 的类：推测（功能清单第 2 节）
                case Hardware.OEMPA2: make = () => new csDriverOEMPA2.csHWDeviceOEMPA2(); break;
                case Hardware.OEMPAmini: make = () => new csDriverOEMPAmini.csHWDeviceOEMPAmini(); break;   // TCP / UDP 由 CfgKernel 定（指南 3.1）
                case Hardware.OEMPAmax: make = () => new csDriverOEMPAmax.csHWDeviceOEMPAmax(); break;
                case Hardware.OEMPAmicro: make = () => new csDriverOEMPAmicro.csHWDeviceOEMPAmicro(); break;
                case Hardware.OEMMC2: make = () => new csDriverOEMMC.csHWDeviceOEMMC2(); break;
                case Hardware.OEMMCu: make = () => new csDriverOEMMC.csHWDeviceOEMMCu(); break;
                case Hardware.OEMMCuF: make = () => new csDriverOEMMC.csHWDeviceOEMMCuF(); break;
                default: throw new NotSupportedException("SDK 的 C# 包装里没有 " + hw + " 的设备类");
            }
            return make();
        }

        // ---- 队列 ----

        /// <summary>
        /// 把操作排到会话线程上执行，完成后 Task 才完成。在会话线程上调用时直接执行（不然等自己会死锁）。
        /// 读写设备参数时在委托里用 <see cref="Lock"/>；设置文件、Wizard 写设备不要在锁里调，它们自己锁（指南 5.1）。
        /// </summary>
        public Task<T> Run<T>(Func<csHWDeviceOEMPA, T> op)
        {
            return Post(() =>
            {
                if (dev == null) throw new ObjectDisposedException("DeviceSession");
                return op(dev);
            });
        }

        public Task Run(Action<csHWDeviceOEMPA> op) { return Run(d => { op(d); return true; }); }

        Task<T> Post<T>(Func<T> op)
        {
            // 续延不在会话线程上跑，不然 await 之后的代码会占住队列
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action job = () =>
            {
                try { tcs.SetResult(op()); }
                catch (Exception e) { errors++; Trace.WriteLine("设备会话：" + e.Message); tcs.SetException(e); }
            };
            if (Thread.CurrentThread == thread) job();
            else
                lock (gate)
                    if (closed) tcs.SetException(new ObjectDisposedException("DeviceSession"));
                    else pump.BeginInvoke(job);
            return tcs.Task;
        }

        /// <summary>
        /// 在 Run 的委托里锁设备，using 结束时 Unlock。指针式 Get 的目标变量声明在同一个委托里，using 结束之后才读：
        /// 驱动在 Unlock 返回时才把值写进去（指南 5.2）。状态默认 csAcqContinue：不改发射状态。
        /// </summary>
        public IDisposable Lock(csEnumAcquisitionState state = csEnumAcquisitionState.csAcqContinue)
        {
            if (Thread.CurrentThread != thread) throw new InvalidOperationException("只能在会话线程上（Run 的委托里）锁设备");
            if (locked) throw new InvalidOperationException("不要嵌套锁设备（指南 5.1：嵌套没实测）");
            Check(dev.LockDevice(state), "LockDevice");   // 失败时不调 Unlock，照示例（EX:1242-1256）
            locked = true;
            return new Unlocker(this, state);
        }

        sealed class Unlocker : IDisposable
        {
            readonly DeviceSession s;
            readonly csEnumAcquisitionState state;
            public Unlocker(DeviceSession s, csEnumAcquisitionState state) { this.s = s; this.state = state; }
            public void Dispose()
            {
                if (!s.locked) return;
                s.locked = false;
                Check(s.dev.UnlockDevice(state), "UnlockDevice");
            }
        }

        /// <summary>例子：在锁里从设备读 cycle 数。参数读写照这个写法。</summary>
        public unsafe Task<int> ReadCycleCount()
        {
            return Run(d =>
            {
                int n = -1;
                bool ok;
                using (Lock()) ok = d.GetCycleCount(&n);
                Check(ok, "GetCycleCount");
                return n;
            });
        }

        internal static void Check(bool ok, string what) { if (!ok) throw new IOException(what + " 返回 false"); }

        // ---- 连接 ----

        /// <summary>
        /// 连接。address 原样交给 SetAddress，格式随型号（指南 3.1）：PA1、MC 系列 "IP:端口"；mini、max 走 TCP 时 "IP:端口"
        /// （max 默认端口 4096），UDP 时 "udp://IP"；PA2 "pcie://IP"（推测）；micro ""（USB）。已经连着就什么都不做。
        /// 别的进程或本进程的另一个会话连着这个地址时报错返回，不断开别人（AGENTS.md 硬件安全）。
        /// </summary>
        public Task Connect(string address)
        {
            return Run(d =>
            {
                if (dev.GetSWDevice().IsConnected()) return;
                // 每一步多久写进日志：真机上断开后再连要等很久（2026-11-19），先看慢在哪一步
                var t = Stopwatch.StartNew();
                var steps = new List<string>();
                Action<string> step = what => { steps.Add(what + " " + t.ElapsedMilliseconds + " ms"); t.Restart(); };
                bool done = false;
                try
                {
                    Close();   // 断线后再连：先放掉上一次的连接状态和地址占用
                    step("放掉上次的连接");
                    string ip = Host(address);
                    uint pid;
                    if (ip.Length > 0 && csHWDeviceOEMPA.IsMultiProcessConnected(ip, out pid))
                        throw new InvalidOperationException("设备 " + ip + " 已被进程 " + pid + " 连接");
                    lock (processLock)
                        if (!connectedHere.Add(address)) throw new InvalidOperationException("本进程的另一个会话已连着 " + address);
                    held = address;
                    step("查占用");
                    try
                    {
                        // 同一个设备对象断开后再连，SetConnectionState 时常返回 false（约 1.3 s，正常的约 0.25 s；EmuMon 上 8 次里 1 次到
                        // 9 次里 8 次）：IsConnected 是 true，但之后 Unlock 全部失败、通信错误一直涨，马上再连一次也一样。
                        // 新建的对象连了几十次没出过这种情况（EmuMon 实测）。所以这时换一个新对象再连
                        bool ok = Open(address);
                        step(opened ? "用原来的设备对象连" + (ok ? "" : "（失败）") : "连" + (ok ? "" : "（失败）"));
                        if (!ok)
                        {
                            Hangup();
                            dev.Dispose();
                            dev = null;
                            Create();
                            step("换新的设备对象");
                            Check(Open(address), "连接 " + address);
                            step("用新对象再连");
                        }
                        opened = true;
                        info = ReadInfo(dev);
                        step("读设备信息");
                        done = true;
                    }
                    catch
                    {
                        try { Close(); } catch (Exception e) { Trace.WriteLine("设备会话：连接失败后断开 " + e.Message); }
                        throw;
                    }
                    finally { Poll(); }
                }
                finally { Trace.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " 连接 " + address + "：" + string.Join("，", steps) + (done ? "" : "，没连上（出错的那一步 " + t.ElapsedMilliseconds + " ms）")); }
            });
        }

        // SetConnectionState 是同步的：返回时已经连上并加载了默认设置（指南第 3 节第 6 步）
        bool Open(string address)
        {
            Check(dev.GetSWDeviceOEMPA().SetAddress(address), "SetAddress");
            return dev.GetSWDevice().SetConnectionState(csEnumConnectionState.csConnected, false) && dev.GetSWDevice().IsConnected();
        }

        // IsMultiProcessConnected 的参数：头文件写的是 IP（UTDriverOEMPA.h:1630），OEMPATool 传「IP_端口」（DlgHW.cpp:2297）；
        // EmuMon 上 IP、IP:端口、IP_端口 都认（实测）。同一 IP 不同端口（EmuMon 多台模拟设备）可能分不开，宁可报占用
        static string Host(string address)
        {
            int i = address.IndexOf("://");
            if (i >= 0) address = address.Substring(i + 3);
            i = address.IndexOf(':');
            return i >= 0 ? address.Substring(0, i) : address;
        }

        static DeviceInfo ReadInfo(csHWDeviceOEMPA d)
        {
            csSWDevice sw = d.GetSWDevice();
            csSWDeviceOEMPA swo = d.GetSWDeviceOEMPA();
            string sn, board;
            Check(swo.GetSerialNumber(out sn), "GetSerialNumber");
            Check(sw.GetBoardName(out board), "GetBoardName");
            // 系统类型留空：PA1 的 GetSystemType 必触发厂商缺陷、终止进程（指南第 12 节第 44 条）
            return new DeviceInfo
            {
                Hardware = (Hardware)(int)sw.GetHardware(),
                SerialNumber = sn ?? "",
                BoardName = board ?? "",
                ElementCount = swo.GetElementCountMax(),
                ApertureCount = swo.GetApertureCountMax(),
                FirmwareId = swo.GetFirmwareId(),
                SdkVersion = SdkLoader.Version(),
            };
        }

        public Task Disconnect() { return Run(d => { try { Close(); } finally { Poll(); } }); }

        // 断开并放掉地址占用
        void Close()
        {
            try { Hangup(); }
            finally
            {
                if (held != null) lock (processLock) connectedHere.Remove(held);
                held = null;
            }
        }

        void Hangup()
        {
            csSWDevice sw = dev.GetSWDevice();
            if (sw.GetConnectionState() == csEnumConnectionState.csDisconnected) return;
            if (sw.IsPulserEnabled()) Check(sw.EnablePulser(false), "关发射");
            Check(sw.SetConnectionState(csEnumConnectionState.csDisconnected, false), "断开");
        }

        /// <summary>断开、释放设备对象，结束会话线程。会阻塞：释放设备约 0.2–2 s（指南 3.4 的 DeleteHWDeviceSleepMs）。</summary>
        public void Dispose()
        {
            if (Thread.CurrentThread == thread) throw new InvalidOperationException("不能在会话线程上 Dispose");
            lock (gate)
            {
                if (closed) return;
                closed = true;
                pump.BeginInvoke((Action)(() => { Free(); Application.ExitThread(); }));   // 排在已经排队的操作后面
            }
            if (!thread.Join(15000)) Trace.WriteLine("设备会话：释放 15 s 没结束");
        }

        void Free()
        {
            try
            {
                if (dev != null)
                    try { Close(); }
                    finally { dev.Dispose(); dev = null; }
            }
            catch (Exception e) { errors++; Trace.WriteLine("设备会话：释放 " + e.Message); }
            finally
            {
                if (registered) lock (processLock) csHWDeviceOEMPA.UnregisterMultiProcess();
                registered = false;
                status = new DeviceStatus { Errors = errors, CrtInvalidParameters = SdkLoader.CrtInvalidParameters };
            }
        }

        // C# 包装没有断线回调，靠轮询 IsConnected 发现断线（指南第 3 节末尾）。只读 SW 对象，不用锁
        void Poll()
        {
            if (dev == null) return;
            try
            {
                csSWDevice sw = dev.GetSWDevice();
                ulong bytes = sw.GetStreamDataSize();
                long now = Stopwatch.GetTimestamp();
                status = new DeviceStatus
                {
                    Connected = sw.IsConnected(),
                    Pulser = sw.IsPulserEnabled(),
                    Errors = errors,
                    StreamErrors = sw.GetStreamError(),
                    LostAscan = sw.GetLostCountAscan(),
                    LostCscan = sw.GetLostCountCscan(),
                    LostEncoder = sw.GetLostCountEncoder(),
                    LostSocket = sw.GetLostCountSocket(),
                    LostUsb3 = sw.GetLostCountUSB3(),
                    // 计数被清零（ResetCounters）时这一次记 0
                    Throughput = lastTicks == 0 || bytes < lastBytes ? 0 : (bytes - lastBytes) * (double)Stopwatch.Frequency / (now - lastTicks),
                    CrtInvalidParameters = SdkLoader.CrtInvalidParameters,
                };
                lastBytes = bytes;
                lastTicks = now;
            }
            catch (Exception e) { errors++; Trace.WriteLine("设备会话：轮询 " + e.Message); }
        }
    }
}
