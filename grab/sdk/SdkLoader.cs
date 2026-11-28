// 让 SDK 在独立目录里运行（从 F:\我的工作\TPAC\software\src\Sdk\SdkLoader.cs 移植，去掉 EmuMon 那部分）：运行库从 ext\tpac\（或 UNDT_TPAC_SDK）加载，
// 配置放 %LocalAppData%\UndtSim\tpac\（不写 C:\ProgramData\AOS，也不写仓库目录）。
// Init 必须在碰任何 SDK 类型之前调用：JIT 编译一个用到 SDK 类型的方法时就会去加载 csDriverOEMPA.dll。
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using csDriverOEMPA;

namespace TpacGrab.Sdk
{
    public static class SdkLoader
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool WritePrivateProfileString(string section, string key, string value, string file);

        static bool done;

        public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "tpac");
        public static string CfgKernelPath { get { return Path.Combine(DataDir, "Cfg", "CfgKernel.txt"); } }

        public static void Init(string sdk)
        {
            if (done) return;
            string data = DataDir;
            if (!File.Exists(Path.Combine(sdk, "csDriverOEMPA.dll")))
                throw new FileNotFoundException("找不到 SDK 运行库：" + sdk);
            if (!File.Exists(CfgKernelPath))
            {
                // 第一次运行：拷出厂配置（PaStudio 的 build.bat 放在 bin\sdk\factory\，整个 bin\sdk 拷成 ext\tpac 就带着）
                string factory = Path.Combine(sdk, "factory");
                if (!Directory.Exists(factory)) throw new DirectoryNotFoundException("SDK 目录里没有出厂配置 factory\\（把 F:\\我的工作\\TPAC\\software\\bin\\sdk 整个拷成 ext\\tpac\\）：" + factory);
                CopyDir(factory, data);
            }
            PointFoldersAt(data);
            // mini 的模拟高通（厂商 MINI_Filters_AppNote）：−1 = 驱动默认（同 5 档，−1 dB 截止 0.461 MHz），和 PaStudio 没设 mini_highpass_k 时一样；
            // 它在 ADC 之前，是整链响应 S(f) 的一部分：标定和检测要用同一档，所以这里固定写默认，不开放
            Ini(CfgKernelPath, @"UTKernel\DeviceOEMPAmini", "AriaADCHighPassK", "-1");
            // 私有配置路径，SDK 先找它，找不到才用 ProgramData（win_stub.h:151-163）
            Environment.SetEnvironmentVariable("CfgKernel", CfgKernelPath);
            // 驱动里还有代码按「标准目录」%CommonAppData%\AOS\OEMPA <版本>\ 走（不设时会在 C:\ProgramData 建空目录）；指到 data，标准目录也落进去
            Environment.SetEnvironmentVariable("CommonAppData", data);
            // 原生 DLL（静态依赖和驱动运行时按名字 LoadLibrary 的）从 SDK 目录找
            Environment.SetEnvironmentVariable("PATH", sdk + ";" + Environment.GetEnvironmentVariable("PATH"));
            // C# 包装程序集不在 exe 目录，CLR 找不到时从 SDK 目录加载
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string f = Path.Combine(sdk, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(f) ? Assembly.LoadFrom(f) : null;
            };
            GuardCrt();
            done = true;
        }

        /// <summary>SDK 内核版本（csKernelDriver.GetVersion）。</summary>
        public static string Version() { string v; csKernelDriver.GetVersion(out v); return v; }

        // 出厂 CfgKernel.txt 把这三个目录写死成 C:\ProgramData\AOS\...；数据目录可能被挪走，所以每次启动都改成当前位置
        static void PointFoldersAt(string root)
        {
            string cfg = Path.Combine(root, "Cfg", "CfgKernel.txt");
            Ini(cfg, @"UTKernel\Folders", "OEMPA", Path.Combine(root, "Cfg") + "\\");
            Ini(cfg, @"UTKernel\Folders", "Status", Path.Combine(root, "Files", "Status") + "\\");
            Ini(cfg, @"UTKernel\Folders", "Kernel", Path.Combine(root, "Files", "Kernel") + "\\");
        }

        // ---- CRT 无效参数 ----
        // 厂商缺陷：UTDriverOEMPA1.dll（z_4ddb0ba1）的 CSWDeviceOEMPA1::GetSystemType 调 wcscpy_s(目标, wcslen(源), 源)，
        // 缓冲区少算结尾的 \0，每次调用都会触发；发布版 CRT 默认直接终止进程（0xC0000409）。我们的代码不调 GetSystemType；
        // 这里登记处理函数当保险：同类缺陷不再杀进程，只让那次 CRT 调用返回错误。每次都计数并记日志。
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void InvalidParameterHandler(IntPtr expr, IntPtr func, IntPtr file, uint line, UIntPtr reserved);
        [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr _set_invalid_parameter_handler(InvalidParameterHandler handler);
        static InvalidParameterHandler crtHandler;   // 一直引用着，不然委托被回收后 CRT 调到野指针
        static int crtInvalidParameters;

        /// <summary>SDK 原生代码向 C 运行库传无效参数的次数；不是 0 就是碰到了厂商缺陷。</summary>
        public static int CrtInvalidParameters { get { return Volatile.Read(ref crtInvalidParameters); } }

        static void GuardCrt()
        {
            crtHandler = (e, f, fl, l, r) =>
            {
                int n = Interlocked.Increment(ref crtInvalidParameters);
                Trace.WriteLine("SDK 原生代码向 C 运行库传了无效参数（第 " + n + " 次，线程 " + Thread.CurrentThread.ManagedThreadId + "）");
            };
            _set_invalid_parameter_handler(crtHandler);
        }

        // 用系统的 INI 函数改，文件原来的编码（ANSI）和其他行都不动
        static void Ini(string file, string section, string key, string value)
        {
            if (!WritePrivateProfileString(section, key, value, file))
                throw new IOException("写配置失败：" + file + " [" + section + "] " + key + "，错误 " + Marshal.GetLastWin32Error());
        }

        static void CopyDir(string from, string to)
        {
            foreach (string d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(to, d.Substring(from.Length + 1)));
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                string dst = Path.Combine(to, f.Substring(from.Length + 1));
                if (!File.Exists(dst)) File.Copy(f, dst);   // 上次拷了一半、或只删了 CfgKernel.txt：补齐缺的，不动已有的（可能改过）
            }
        }
    }
}
