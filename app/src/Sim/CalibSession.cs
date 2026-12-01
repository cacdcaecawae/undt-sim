// 实验标定向导的非界面部分（docs\实验标定驱动的高保真超声相控阵仿真方法.md 第 9、10、13 节，M3）：
//   GrabClient     采集小进程 bin\TpacGrab.exe 的 stdio 客户端（一行 JSON 请求 → 一行 JSON 响应）。TPAC SDK 只在那个进程里，本程序不引用；
//   CalibSession   一次标定的数据集：试块表、每次采集的记录、观测，最后写成契约 v2 的 .undtset.json；
//   CalibPython    调离线标定 CLI（python -m undt.expcal fit → validate → publish）。回放不需要 Python，只有向导求解这一步要。
// 这里不写物理：到时、门、护栏线只是按名义声速算的几何提示，拟合全在 Python 里。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace UndtSim
{
    /// <summary>bin\TpacGrab.exe serve 的客户端。请求用 ASCII JSON（UndtJson.Write：中文路径转义后不受管道编码影响）；一次只等一个响应。
    /// 取消（cancel 行，采集程序不回）只拿写锁、不排在等响应的锁后面：在采的那组帧间看到就关发射、回「已取消」。每个请求有超时，到点先取消、再等 5 s、还不回才杀。
    /// 关掉时发 cancel + quit、关 stdin，等它自己退（取消在采的、关发射、读回确认、断开；--parent 让它在本程序没了时也自己退），8 s 不退才杀。</summary>
    sealed class GrabClient : IDisposable
    {
        Process p;
        readonly object io = new object(), wr = new object();   // io：一问一答排队；wr：只管往 stdin 写一行（取消不等 io）
        public bool Mock { get; private set; }
        public bool Running { get { Process q = p; return q != null && !q.HasExited; } }
        public static string Exe { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TpacGrab.exe"); } }
        internal static double TimeoutScale = 1;   // 测试缩短超时用

        public void Start(bool mock)
        {
            Dispose();
            if (!File.Exists(Exe)) throw new FileNotFoundException("没有采集程序 " + Exe + "（运行 build.bat 生成）");
            Mock = mock;
            p = Process.Start(new ProcessStartInfo(Exe, (mock ? "--mock " : "") + "--parent " + Process.GetCurrentProcess().Id + " serve")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
            });
        }

        /// <summary>每种请求最多等多久（ms）：连采按帧数加，导入按文件数加。connect 3 分钟、configure 2 分钟：真机断开后再连、PaStudio 等别的程序刚放开时
        /// 要等 1–2 分钟（用户采集软件 DEVLOG 11/19），原来 30 s 就取消、5 s 不回还杀进程——SDK 连到一半被杀，连接反倒一直占着。</summary>
        internal static int Timeout(string cmd, Dictionary<string, object> q)
        {
            double ms = cmd == "window" ? 10000 : cmd == "connect" ? 180000 : cmd == "configure" ? 120000 : cmd == "grab" ? 30000 + 3000 * UndtJson.Num(q, "frames", 32)
                : cmd == "import" ? 60000 + 5000 * ((UndtJson.Arr(q, "files") ?? new object[1]).Length) : 30000;
            return (int)(ms * TimeoutScale);
        }

        /// <summary>发一个请求、等响应（后台线程上读写，不卡界面）。ok = false 时抛 InvalidOperationException（原因是采集程序给的中文）；超时抛 TimeoutException。</summary>
        public Task<Dictionary<string, object>> Send(string cmd, Dictionary<string, object> q = null)
        {
            q = q == null ? new Dictionary<string, object>() : new Dictionary<string, object>(q);
            q["cmd"] = cmd;
            string line = UndtJson.Write(q);
            int ms = Timeout(cmd, q);
            return Task.Run(() =>
            {
                lock (io)
                {
                    Process pr = p;
                    if (pr == null || pr.HasExited) throw new InvalidOperationException("采集程序没在运行");
                    lock (wr) { pr.StandardInput.WriteLine(line); pr.StandardInput.Flush(); }
                    Task<string> read = pr.StandardOutput.ReadLineAsync();
                    bool late = !read.Wait(ms);
                    if (late)
                    {
                        Cancel();                                   // 先让它自己停（关发射），再等一会儿它回「已取消」，协议还对得上
                        if (!read.Wait(5000)) { Kill(pr); throw new TimeoutException("采集程序 " + ms / 1000 + " s 没回「" + cmd + "」，取消后也没回：已结束它，重新连接"); }
                    }
                    string a = read.Result;
                    if (a == null) throw new InvalidOperationException("采集程序退出了（退出码 " + ExitCode(pr) + "）");
                    if (late) throw new TimeoutException("采集程序 " + ms / 1000 + " s 没做完「" + cmd + "」：已取消");
                    var r = UndtJson.Read(a) as Dictionary<string, object>;
                    if (r == null || !(UndtJson.Get(r, "ok") is bool) || !(bool)r["ok"]) throw new InvalidOperationException(UndtJson.Str(r, "error") ?? "采集程序的响应看不懂：" + a);
                    return r;
                }
            });
        }

        /// <summary>取消在采的（和排在它前面的）请求：采集程序帧间看到就停、关发射，那个请求回「已取消」。不等响应、不排队，任何线程都能调。</summary>
        public void Cancel()
        {
            Process pr = p;
            if (pr == null) return;
            lock (wr)
                try { if (!pr.HasExited) { pr.StandardInput.WriteLine("{\"cmd\":\"cancel\"}"); pr.StandardInput.Flush(); } }
                catch (Exception e) when (e is IOException || e is InvalidOperationException || e is ObjectDisposedException) { }
        }

        static string ExitCode(Process q) { try { return q.HasExited ? q.ExitCode.ToString() : "?"; } catch (InvalidOperationException) { return "?"; } }   // 已经 Dispose 的进程对象问不了

        static void Kill(Process q) { try { if (!q.HasExited) q.Kill(); } catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception) { } }

        public void Dispose()
        {
            Process q = p;
            p = null;
            if (q == null) return;
            try
            {
                if (!q.HasExited)
                {
                    lock (wr) { q.StandardInput.WriteLine("{\"cmd\":\"cancel\"}"); q.StandardInput.WriteLine("{\"cmd\":\"quit\"}"); q.StandardInput.Close(); }
                    if (!q.WaitForExit(8000)) Kill(q);
                }
            }
            catch (Exception e) when (e is IOException || e is InvalidOperationException || e is ObjectDisposedException) { Kill(q); }
            q.Dispose();
        }
    }

    // 下面三个数据类的字段由向导（UI 层的 CalibWizard）填；UndtTests 只编 Sim 这一层，编译器看不到那些赋值，所以关掉 CS0649
#pragma warning disable 0649
    /// <summary>参考试块 / 目标件上的一个已知反射体布置（界面用 mm，写清单时换 SI）。通用：独立圆柱块、多孔块、阶梯块都是这一行行拼出来的。</summary>
    sealed class CalBlock
    {
        public string Id = "块";
        /// <summary>行的固定标识：建行时取当时的名字，之后改名不变；采集组按它起名（#12：按名字起，改名重采会多出一组「第 1 次耦合」，删行再加的默认名还会顶掉别的行）。</summary>
        public string Tag;
        public string Name { get { return Tag ?? Id; } }
        public string Kind = "fbh";          // fbh / sdh / plane（没有孔，只有底面：阶梯厚度块的一级）
        public double Depth = 50, Dia = 3;   // 孔深 B（平底孔的孔底 / 横通孔的孔心）、孔径 Φ，mm
        public double Height = 70;           // 试块高度 C（底面深度），mm
        public double Side = 25;             // 声轴到最近侧壁的距离 e，mm；0 = 很宽，不画护栏线
        public double Step;                  // 孔后台阶面的深度，mm；0 = 没有
        public bool Backwall = true;         // 底面是完整平面（能当到时参考）
        public CalBlock Copy() { return (CalBlock)MemberwiseClone(); }
        /// <summary>几何指纹：采集时冻结，之后表里这一行改了就对不上（那几组采集作废）。</summary>
        public string Geometry { get { return string.Join("|", Kind, CalibPython.Num(Depth), CalibPython.Num(Dia), CalibPython.Num(Height), CalibPython.Num(Side), CalibPython.Num(Step), Backwall); } }
    }

    /// <summary>试块库里的一块（mm）：圆柱体，探头放在上端面；平底孔从底面往上钻，孔底离探头面 B，孔口可以有沉孔（直径、深度都填 0 = 没有）。
    /// 放进向导：沉孔底面那一圈是台阶面（深 C − 沉孔深），底面在 C，侧壁距 = D / 2。
    /// shortcut: 只有这一种形式（F13 系列、Φ160 × 420、Φ125 × 300 都是），以后有方块横通孔、阶梯板再加 Kind 和各自的参数、截面画法。</summary>
    sealed class LibBlock
    {
        public string Name = "", Material = "";
        public double D = 50, C = 45, Dia = 3, B = 25, CbDia, CbDepth;
        public bool Use;   // 选用：放进向导的试块清单
        public LibBlock Copy() { return (LibBlock)MemberwiseClone(); }

        /// <summary>尺寸能不能做成这块试块（不管名字）；能返回 null。截面按它决定画不画。</summary>
        public string Shape()
        {
            if (!(D > 0 && C > 0 && Dia > 0 && B > 0)) return "直径、高、孔径、孔深都要大于 0";
            if (Dia >= D) return "孔径要小于试块直径";
            if (B >= C) return "孔深 B 要小于高 C（孔从底面钻，孔底在试块里）";
            if (CbDia > 0 || CbDepth > 0)
            {
                if (!(CbDepth > 0 && CbDia > Dia && CbDia < D)) return "沉孔直径要大于孔径、小于试块直径，深度大于 0（没有沉孔两个都填 0）";
                if (B >= C - CbDepth) return "孔底要在沉孔底面上方：孔深 B < 高 C − 沉孔深";
            }
            return null;
        }

        public string Check() { string s = Shape(); return Name.Trim().Length == 0 ? "试块要有名称" : s == null ? null : Name.Trim() + "：" + s; }

        /// <summary>向导试块清单里的一行。名字里进不了文件名的字符（F13-5/25/3 的「/」）换成「-」：采集组、数据文件按它起名。</summary>
        public CalBlock ToCalBlock()
        {
            char[] bad = Path.GetInvalidFileNameChars();
            string id = new string(Name.Trim().Select(c => Array.IndexOf(bad, c) >= 0 ? '-' : c).ToArray());
            return new CalBlock { Id = id, Tag = id, Kind = "fbh", Depth = B, Dia = Dia, Height = C, Side = D / 2, Step = CbDepth > 0 ? C - CbDepth : 0, Backwall = true };
        }
    }

    /// <summary>试块库，存在 %LocalAppData%\UndtSim\blocks.json（测试换临时文件）：向导第 ② 步「试块库…」里加、改、选用，选用的就是下次打开向导的试块清单。</summary>
    static class BlockLibrary
    {
        internal static string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "blocks.json");

        /// <summary>读库。还没有文件 = 图纸上那 14 块；文件读不出来先另存一份 .bad（不悄悄丢掉改过的），再从那 14 块开始。</summary>
        internal static List<LibBlock> Load()
        {
            if (!File.Exists(FilePath)) return Seed();
            try
            {
                return UndtJson.Arr(UndtJson.Read(File.ReadAllText(FilePath)), "blocks").Select(o => new LibBlock
                {
                    Name = UndtJson.Str(o, "name") ?? "", Material = UndtJson.Str(o, "material") ?? "",
                    D = UndtJson.Num(o, "d_mm"), C = UndtJson.Num(o, "c_mm"), Dia = UndtJson.Num(o, "hole_mm"), B = UndtJson.Num(o, "b_mm"),
                    CbDia = UndtJson.Num(o, "cb_dia_mm", 0), CbDepth = UndtJson.Num(o, "cb_depth_mm", 0), Use = UndtJson.Get(o, "use") as bool? == true
                }).ToList();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException || e is FormatException || e is InvalidCastException)
            {
                try { File.Copy(FilePath, FilePath + ".bad", true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return Seed();
            }
        }

        /// <summary>向导试块清单：选用的、尺寸对的，按孔深从浅到深排（第一行有孔的是参考孔：最浅、回波最强）；名字重了只留第一块。</summary>
        internal static List<CalBlock> Rows(IEnumerable<LibBlock> lib)
        {
            return lib.Where(b => b.Use && b.Check() == null).OrderBy(b => b.B).Select(b => b.ToCalBlock()).GroupBy(c => c.Tag).Select(g => g.First()).ToList();
        }

        /// <summary>存库（先写临时文件再换掉，写到一半断电不毁旧的）；存不进去返回原因。</summary>
        internal static string Save(List<LibBlock> blocks)
        {
            var doc = new Dictionary<string, object> { { "version", 1 }, { "blocks", blocks.Select(b => new Dictionary<string, object> {
                { "name", b.Name }, { "material", b.Material }, { "d_mm", b.D }, { "c_mm", b.C }, { "hole_mm", b.Dia }, { "b_mm", b.B },
                { "cb_dia_mm", b.CbDia }, { "cb_depth_mm", b.CbDepth }, { "use", b.Use } }).ToList() } };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, UndtJson.Write(doc));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
                return null;
            }
            catch (IOException e) { return e.Message; }
            catch (UnauthorizedAccessException e) { return e.Message; }
        }

        /// <summary>图纸上的 14 块（04Cr13Ni5Mo 锻件）：F13 系列 ø2、ø3 各 6 块（平底孔从底面钻、孔口 Φ15 × 5 沉孔、孔底离底面 20 mm），
        /// Φ160 × 420（Φ1.5，图上没画沉孔），Φ125 × 300（Φ1、Φ15 × 5 沉孔，图上没写材料）。默认选用 F13 ø3 的 25 / 50 / 75。</summary>
        internal static List<LibBlock> Seed()
        {
            var l = new List<LibBlock>();
            foreach (double dia in new[] { 2.0, 3 })
                foreach (double[] r in new[] { new[] { 25.0, 45, 50 }, new[] { 50.0, 70, 50 }, new[] { 75.0, 95, 50 }, new[] { 150.0, 170, 75 }, new[] { 255.0, 275, 100 }, new[] { 380.0, 400, 125 } })
                    l.Add(new LibBlock { Name = "F13-5/" + CalibPython.Num(r[0]) + "/" + CalibPython.Num(dia), Material = "04Cr13Ni5Mo", B = r[0], C = r[1], D = r[2], Dia = dia, CbDia = 15, CbDepth = 5, Use = dia == 3 && r[0] <= 75 });
            l.Add(new LibBlock { Name = "Φ160×420-Φ1.5", Material = "04Cr13Ni5Mo", D = 160, C = 420, Dia = 1.5, B = 400 });
            l.Add(new LibBlock { Name = "Φ125×300-Φ1", D = 125, C = 300, Dia = 1, B = 280, CbDia = 15, CbDepth = 5 });
            return l;
        }
    }

    /// <summary>向导记住的上次填的（%LocalAppData%\UndtSim\wizard.txt，测试换临时文件）：数据文件夹、探头、名义材料、设备地址。一行一个「键=值」。
    /// 采样率、增益不记（每次按这一次的回波定）。</summary>
    static class WizardPrefs
    {
        internal static string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "wizard.txt");
        internal static string DefaultRoot { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "calib"); } }

        internal static Dictionary<string, string> Load()
        {
            var d = new Dictionary<string, string>();
            try
            {
                if (File.Exists(FilePath))
                    foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        int k = line.IndexOf('=');
                        if (k > 0) d[line.Substring(0, k)] = line.Substring(k + 1);
                    }
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            return d;
        }

        /// <summary>合进已有的再写（只改给的键）；写不进去不影响标定。</summary>
        internal static void Save(Dictionary<string, string> set)
        {
            Dictionary<string, string> d = Load();
            foreach (var kv in set) d[kv.Key] = kv.Value;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllLines(FilePath, d.Select(kv => kv.Key + "=" + kv.Value), new UTF8Encoding(false));
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>一次采集（一个采集组）：干什么用的、在哪块上、第几次耦合 / 第几个位置、增益、验收用的门。观测在写清单时由它们生成。
    /// Snap / Roi / Key 是采集那一刻冻结的（#5）：之后改试块表、目标件参数、换采集源都不会把旧 RF 改记成别的几何或仪器——依赖变了这组就作废、要重采。</summary>
    sealed class CalAcq
    {
        public string Group, Purpose;        // Purpose：lin / tim / noise / hole / plane / tgt-bw / bg / hold
        public CalBlock Block;               // 表里的那一行（界面按它分组显示）
        public CalBlock Snap;                // 冻结的几何（孔、台阶、底面、侧壁距；目标件底波 / 留出孔也放这里）
        public double[] Roi;                 // 母材背景框深度 [z0, z1]，mm
        public int Mount, Position;
        public double Gain, Peak;            // Peak：门内平均帧峰值（计数），重耦合极差用
        public string Key = "", Material = CalibSession.RefMat;
        public string[] Files = new string[0];   // 这一批写的 .npy（相对数据集目录）
        public int[] Tx;                     // CTFM 发射分组 {一组几个, 间隔}；null = 单阵元全矩阵（只有留出盲测可以用 CTFM：考的是现场真用的发法）
        /// <summary>验收用的门（s），原样写进对应观测：第 0 个是主特征；台阶面 / 底波那组有台阶面时 [台阶面, 底面]。</summary>
        public List<double[]> Gates = new List<double[]>();
        public double[] Gate { get { return Gates.Count > 0 ? Gates[0] : null; } set { Gates.Clear(); if (value != null) Gates.Add(value); } }
    }

    /// <summary>一次标定的数据集。Dir 里是数据文件（TpacGrab 写的 .npy + .txt）和清单；内容全是清单里的字典，最后原样序列化。</summary>
    sealed class CalibSession
    {
        public string Dir = "";
        // 探头（SI，WedgeArray 的字段）；接触式纵波：向导第一版只做这一种（楔块横波的 FMC 采集、几何提示另做）
        public int Elements = 16, FirstElement = 0;
        public double Pitch = 0.6e-3, Width = 0.5e-3, F0 = 5e6, Bw = 0.7, Elevation = 10e-3;
        public string ProbeId = "probe", Instrument = "TPAC OEMPA";
        // 手册名义材料（参考块、目标件的初值相同；真值由标定给）
        public string MaterialName = "steel";
        public double Rho = 7850, Cl = 5900, Ct = 3230;
        public bool SameBatch = true;
        /// <summary>参考增益 = 参考孔（第 1 个有孔的试块）第一次耦合那组采集的增益；那组作废了就跟着变（没有就是 NaN）。</summary>
        public double RefGainDb
        {
            get
            {
                CalBlock rb = Blocks.FirstOrDefault(b => b.Kind != "plane");
                CalAcq q = Acqs.Where(a => a.Purpose == "hole" && a.Block == rb).OrderBy(a => a.Mount).FirstOrDefault();
                return q == null ? double.NaN : q.Gain;
            }
        }
        public readonly List<CalBlock> Blocks = new List<CalBlock>();
        public readonly List<object> Records = new List<object>(), Groups = new List<object>();
        public readonly List<CalAcq> Acqs = new List<CalAcq>();
        public const string RefMat = "ref", TargetMat = "target";
        // 目标件：厚度、声轴到侧壁、母材背景框的深度范围、留出缺陷（Block 的字段），mm。描述实物的不给编的默认值：NaN = 还没填，向导里描红、不让采
        public double TargetT = double.NaN, TargetSide = double.NaN, RoiZ0 = double.NaN, RoiZ1 = double.NaN;
        public readonly CalBlock Holdout = new CalBlock { Id = "留出孔", Kind = "fbh", Depth = double.NaN, Dia = double.NaN };
        List<object> obs;

        public double Time(double depthMm) { return 2 * depthMm / 1e3 / Cl; }

        /// <summary>CTFM 一帧发几次：第 a 次从 a·step 号阵元起连发 count 个，孔径挪出探头就停（同用户采集软件 PwSetup.Shots；128 阵元、32 个一组、间隔 1 = 97 次）。
        /// 参数不成立（一组比探头多、超过设备一次 64 个、间隔 &lt; 1）返回 0。</summary>
        public static int Shots(int nEl, int count, int step) { return count < 1 || count > 64 || count > nEl || step < 1 ? 0 : (nEl - count) / step + 1; }

        /// <summary>母材背景框要的到时范围（s，#2）：框横向盖住整个孔径（±A/2，A = (N − 1)·间距）、深 z0 ~ z1，接触式直线声程。最早 = 正下方 2·z0/c；
        /// 最晚 = 孔径一头的阵元到另一头最深的角来回 2·√(A² + z1²)/c —— 不是正下方的 2·z1/c（64 阵元 0.6 mm、框深 10–20 mm：14.50 µs 对 6.78 µs，
        /// 以前按后者开窗，远端阵元的回波没采到、成像当零，散斑照样拟合）。前后再各留一个脉冲长 3 /（带宽·f0）。设备开窗、门内验收、清单里的门都用它。</summary>
        public double[] BackgroundGate(double z0Mm, double z1Mm)
        {
            double a = (Elements - 1) * Pitch, z1 = z1Mm / 1e3, m = 3 / (Bw * F0);
            return new[] { Math.Max(0, 2 * z0Mm / 1e3 / Cl - m), 2 * Math.Sqrt(a * a + z1 * z1) / Cl + m };
        }
        /// <summary>最早侧壁波比直达晚多少（s）：反射体在声轴上、深 z，墙离声轴 e，一条腿经墙（镜像）。按孔径最外的阵元（离墙最近，a = (N − 1)·间距 / 2）算、
        /// 在合成 A 扫的时间轴上（各道已按直达对齐）：Δt = (√((2e − a)² + z²) − √(a² + z²))/c；a = 0 就是以前只按中心声轴的 (√(z² + 4e²) − z)/c。
        /// 以前只按中心算太乐观：td-test-2 上 128 阵元 0.8 mm 放在 F13-5-380-2（Φ125）上，380 mm 深的孔中心 3.39 µs、最外的阵元 0.64 µs（原始时间轴上 1.22 µs，
        /// 求解端 undtcal 按它报护栏线，总不早于这里），门收在中心护栏线前、侧壁波照样进门（参考孔回放偏 −5 ~ −13 dB，推测和它有关）。
        /// 阵列够到墙（a ≥ e）= 0。只算到时，不建模。elements：按几个阵元的孔径算（缺省 = 现在的阵元段；向导拿它试「用中间几个」）。
        /// plane：底面 / 台阶面是一整个平面，不是声轴上一个点——最外的阵元经侧壁、平面两次反射回来（两平面镜像，自发自收那一对最早），
        /// 原始轴、合成轴一样晚 2·(√((e − a)² + z²) − z)/c：F13 Φ50 × 45 配 64 阵元 0.6 mm 0.14 µs（按点 1.00 µs），Φ160 × 420 配 128 阵元 0.8 mm 0.34 µs（按点 1.85 µs），GPT 审查 2026-11-30。</summary>
        public double SideDelay(double depthMm, double sideMm, int elements = 0, bool plane = false)
        {
            if (!(sideMm > 0)) return double.PositiveInfinity;
            double z = depthMm / 1e3, e = sideMm / 1e3, a = ((elements > 0 ? elements : Elements) - 1) * Pitch / 2;
            return a >= e ? 0 : plane ? 2 * (Math.Sqrt((e - a) * (e - a) + z * z) - z) / Cl : (Math.Sqrt((2 * e - a) * (2 * e - a) + z * z) - Math.Sqrt(a * a + z * z)) / Cl;
        }

        /// <summary>门盖住多少收发对（0–1）：回波在合成 A 扫上峰在 te，第 (i, j) 对原始迹线上晚 d_ij 到（同 TpacGrab 合成 A 扫的对齐：平面 2·√(z² + ((x_i − x_j)/2)²)、
        /// 点 √(z² + x_i²) + √(z² + x_j²)，减 2z，除名义声速）。门是按原始时间套在每一道上的：晚到门外的那几对，验收（削波、门内峰）、求解（门外置 0）都不用它们——
        /// 浅孔配宽孔径时大半个孔径都在门外（128 阵元 0.8 mm、25 mm 深：最外的一对晚 10.7 µs），屏上的合成 A 扫却像全孔径都框住了。
        /// txCount / txStep：CTFM 按这次的发法遍历（第 a 次从 a·step 号起连发 count 个，发射点按组中心，同 TpacGrab 合成 A 扫的对齐）；
        /// 以前一律按单阵元全矩阵算，一组 1 个、间隔 32 时报 92 %，实际 80 %（GPT 审查 2026-11-30）。</summary>
        public double Coverage(double depthMm, bool plane, double te, double[] gate, int txCount = 1, int txStep = 1)
        {
            if (gate == null || Elements < 1) return double.NaN;
            double z = depthMm / 1e3;
            int n = Elements, shots = Shots(n, txCount, txStep), inside = 0;
            if (shots < 1) return double.NaN;
            for (int s = 0; s < shots; s++)
                for (int j = 0; j < n; j++)
                {
                    double xi = (s * txStep + (txCount - 1) / 2.0 - (n - 1) / 2.0) * Pitch, xj = (j - (n - 1) / 2.0) * Pitch;
                    double path = plane ? 2 * Math.Sqrt(z * z + (xi - xj) * (xi - xj) / 4) : Math.Sqrt(z * z + xi * xi) + Math.Sqrt(z * z + xj * xj);
                    double t = te + (path - 2 * z) / Cl;
                    if (t >= gate[0] && t <= gate[1]) inside++;
                }
            return inside / (double)(shots * n);
        }

        /// <summary>回波前沿比峰早多少（s）：半个脉宽，至少 0.3 µs。向导的门、求解端去掉收发对（undtcal._lead）判「侧壁波进没进门」用同一个数。</summary>
        public double Lead { get { return Math.Max(0.3e-6, 0.5 / (Bw * F0)); } }

        /// <summary>求解时还用得上的收发对占多少（0–1）：同 undtcal._sidewall_keep——第 (i, j) 对的回波比合成 A 扫的峰晚 d_ij 到（同 Coverage），侧壁波再晚绕墙那一截
        /// （孔：两腿里绕墙多走的较短那一截，一腿按侧壁镜像的缺陷；平面：经侧壁、平面的角反射）。侧壁波前沿（提前 Lead）落在门尾前、阵元伸出端面的对是脏的；
        /// 有脏的就连同回波被门截断（峰在门尾前 Lead 之后）的对一起去掉，没有脏的一对都不去掉。end：门尾离峰多远（s）。walls：有没有因为侧壁去掉的对。
        /// 孔在声轴上、探头放在端面正中。宽孔径放在细试块上照样采，求解端只用剩下的对，档案照样是全孔径的（2026-11-30 用户：128 阵元在 F13-380 上采、仿真要全部阵元）。</summary>
        public double Clean(double depthMm, double sideMm, bool plane, double end, out bool walls, int elements = 0)
        {
            int n = elements > 0 ? elements : Elements;
            double z = depthMm / 1e3, e = sideMm / 1e3, lead = Lead;
            Func<double, double, double> h = (a, b) => Math.Sqrt(a * a + b * b);
            var x = Enumerable.Range(0, n).Select(k => (k - (n - 1) / 2.0) * Pitch).ToArray();
            var leg = x.Select(xk => Math.Min(h(2 * e - xk, z), h(2 * e + xk, z)) - h(xk, z)).ToArray();   // 孔：这个阵元那一腿绕墙多走多少
            int dirty = 0, cut = 0;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    double d = (plane ? h(x[i] - x[j], 2 * z) : h(x[i], z) + h(x[j], z)) - 2 * z;
                    double w = plane ? Math.Min(h(2 * e - x[i] - x[j], 2 * z), h(2 * e + x[i] + x[j], 2 * z)) - h(x[i] - x[j], 2 * z) : Math.Min(leg[i], leg[j]);
                    if (!(e > 0)) w = double.PositiveInfinity;
                    if (e > 0 && (Math.Abs(x[i]) >= e || Math.Abs(x[j]) >= e) || (d + w) / Cl - lead < end) dirty++;
                    else if (d / Cl > end - lead) cut++;
                }
            walls = dirty > 0;
            return 1 - (dirty + (walls ? cut : 0)) / (double)(n * n);
        }

        /// <summary>登记一次已验收的采集（grab / import 的响应）：一个采集组 + 它这一批的记录。同名的组是重采：引用换成新的这一批
        /// （采集程序按批次号写新文件、从不覆盖，上一批的文件留在盘上；没验收的批次由调用方删掉，见 DeleteFiles）。</summary>
        public CalAcq Add(Dictionary<string, object> resp, CalAcq a, string specimen, string material)
        {
            Remove(a.Group);
            a.Material = material;
            Groups.Add(new Dictionary<string, object> { { "group_id", a.Group }, { "specimen_id", specimen }, { "material_id", material }, { "mount_id", "m" + a.Mount }, { "position_id", "p" + a.Position } });
            a.Files = RecordFiles(resp);
            foreach (object o in UndtJson.Arr(resp, "records"))
            {
                var r = new Dictionary<string, object>((Dictionary<string, object>)o);
                r["record_id"] = Path.GetFileNameWithoutExtension((string)r["path"]);
                r["group_id"] = a.Group;
                Records.Add(r);
            }
            a.Peak = UndtJson.Num(UndtJson.Get(resp, "metrics"), "peak_gate");
            Acqs.Add(a);
            return a;
        }

        public static string[] RecordFiles(Dictionary<string, object> resp) { return (UndtJson.Arr(resp, "records") ?? new object[0]).Select(r => UndtJson.Str(r, "path")).Where(x => x != null).ToArray(); }

        /// <summary>没验收的一批（门内削波……）：删掉它刚写的 .npy + .txt，不碰别的批次。</summary>
        public void DeleteFiles(string[] files)
        {
            foreach (string f in files)
                foreach (string x in new[] { Path.Combine(Dir, f), Path.ChangeExtension(Path.Combine(Dir, f), ".txt") })
                    try { if (File.Exists(x)) File.Delete(x); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        /// <summary>这一组退出数据集（重采换下来的、参数改了作废的）：清单不再引用它，文件挪进 superseded\ 留着（不删：原始 RF 归档要全）。</summary>
        public void Remove(string group)
        {
            foreach (CalAcq a in Acqs.Where(q => q.Group == group))
                foreach (string f in a.Files)
                    foreach (string x in new[] { f, Path.ChangeExtension(f, ".txt") })
                        try
                        {
                            string src = Path.Combine(Dir, x), dst = Path.Combine(Dir, Superseded, Path.GetFileName(x));
                            if (!File.Exists(src) || File.Exists(dst)) continue;   // 批次号不重，dst 不会已经有；有就别覆盖
                            Directory.CreateDirectory(Path.GetDirectoryName(dst));
                            File.Move(src, dst);
                        }
                        catch (IOException) { } catch (UnauthorizedAccessException) { }
            Groups.RemoveAll(g => (string)((Dictionary<string, object>)g)["group_id"] == group);
            Records.RemoveAll(r => (string)((Dictionary<string, object>)r)["group_id"] == group);
            Acqs.RemoveAll(q => q.Group == group);
        }

        public const string Superseded = "superseded";

        /// <summary>归档清单：数据目录里清单引用的每个文件（记录的 .npy + .txt 文件头）和 extra（清单、快照、盲测报告、档案）的 SHA-256，
        /// 按 sha256sum 的格式（「哈希  相对路径」）原子写出 SHA256SUMS.txt。.npy 用采集程序写盘时记的 sha256（几 GB 不再读一遍），没记的现算。</summary>
        public void WriteChecksums(IEnumerable<string> extra)
        {
            var lines = new List<string>();
            Action<string, string> add = (rel, sha) => { if (File.Exists(Path.Combine(Dir, rel))) lines.Add((sha ?? Sha256File(Path.Combine(Dir, rel))) + "  " + rel.Replace('\\', '/')); };
            foreach (object r in Records)
            {
                string p = UndtJson.Str(r, "path");
                if (p == null) continue;
                add(p, UndtJson.Str(r, "sha256"));
                add(Path.ChangeExtension(p, ".txt"), null);
            }
            foreach (string f in extra) if (f != null) add(f.StartsWith(Dir, StringComparison.OrdinalIgnoreCase) ? f.Substring(Dir.Length).TrimStart('\\', '/') : f, null);
            string path = Path.Combine(Dir, "SHA256SUMS.txt"), tmp = path + ".tmp";
            File.WriteAllText(tmp, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        public static string Sha256File(string path)
        {
            using (var h = System.Security.Cryptography.SHA256.Create()) using (FileStream s = File.OpenRead(path))
                return string.Concat(h.ComputeHash(s).Select(b => b.ToString("x2")));
        }

        public int Count(string purpose, CalBlock b = null) { return Acqs.Count(q => q.Purpose == purpose && (b == null || q.Block == b)); }

        void Observe(string id, string featureId, string role, string split, CalAcq a, Dictionary<string, object> feature, double[] gate = null)
        {
            var o = new Dictionary<string, object> { { "observation_id", id }, { "feature_id", featureId }, { "role", role }, { "split", split }, { "group_id", a.Group }, { "feature", feature } };
            if (gate != null) o["gate_s"] = gate;   // 验收时用的那个门，原样（#6：求解端只看门内样点，和采集时判削波的是同一段）
            // 同一特征的第 2、3 次耦合；第一次那条不标（它就是基准）
            if (a.Mount > 0 && Acqs.Any(q => q.Purpose == a.Purpose && q.Block == a.Block && q.Mount == 0)) o["repeat"] = "remount";
            obs.Add(o);
        }

        /// <summary>由登记的采集生成观测（通用规则，不看是哪种试块）：
        /// 孔的高增益采集 → 到时（声速 / 零点）；第 1 行试块的孔是参考孔（各次耦合都算，参考幅值取平均）；孔的深度 ≥ 3 种时都参与谱比法衰减。
        /// 低增益采集 → 台阶面、底面的到时（各带自己的门）；只有底面的试块（阶梯）≥ 2 种厚度时参与阶梯首次底波衰减。
        /// 目标件底波 → 声速 + 单次底波衰减（带侧壁距离）；母材位置 → 背景框；留出孔 → 盲测。几何一律取采集时冻结的（a.Snap），
        /// 门一律是采集时验收用的那个（孔、参考孔、留出孔、台阶面、底面、体检回波，母材背景框是全孔径的 BackgroundGate）。</summary>
        List<object> BuildObservations()
        {
            obs = new List<object>();
            bool spectral = Acqs.Where(q => q.Purpose == "hole").Select(q => q.Snap.Depth).Distinct().Count() >= 3;
            bool stepped = Acqs.Where(q => q.Purpose == "plane" && q.Snap.Kind == "plane").Select(q => q.Snap.Height).Distinct().Count() >= 2;
            CalBlock refBlock = Blocks.FirstOrDefault(b => b.Kind != "plane");
            Func<CalAcq, int, double[]> gate = (a, k) => k < a.Gates.Count ? a.Gates[k] : null;
            foreach (CalAcq a in Acqs)
            {
                string g = a.Group;
                CalBlock b = a.Snap, row = a.Block;
                string id = row == null ? "" : row.Name;   // 固定标识（#12）：改了试块名，特征、试块的标识不变
                switch (a.Purpose)
                {
                    case "lin": Observe("o-" + g, "lin", "linearity", "qc", a, Echo(), a.Gate); break;
                    case "tim": Observe("o-" + g, "tim", "timing", "qc", a, Echo(), a.Gate); break;
                    case "noise": Observe("o-" + g, g, "noise", "qc", a, Echo(), a.Gate); break;
                    case "hole":
                        Observe("o-" + g + "-t", id + "-hole-t", "velocity", "fit", a, Hole(b), a.Gate);
                        if (spectral) Observe("o-" + g + "-a", id + "-hole-a", "attenuation", "fit", a, Hole(b), a.Gate);
                        if (row == refBlock) Observe("o-" + g + "-r", "ref-hole", "reference", "fit", a, Hole(b), a.Gate);
                        break;
                    case "plane":
                        int kb = b.Step > 0 ? 1 : 0;              // 台阶面在前（第 0 个门），底面在后
                        if (b.Step > 0) Observe("o-" + g + "-s", id + "-step-t", "velocity", "fit", a, Plane(b.Step), gate(a, 0));
                        if (b.Backwall) Observe("o-" + g + "-b", id + "-bw-t", "velocity", "fit", a, Plane(b.Height), gate(a, kb));
                        if (b.Backwall && b.Kind == "plane" && stepped && a.Mount == 0) Observe("o-" + g + "-a", id + "-bw-a", "attenuation", "fit", a, BackwallOnce(b.Height, b.Side), gate(a, kb));
                        break;
                    case "tgt-bw":
                        Observe("o-" + g + "-a", "target-bw-a", "attenuation", "fit", a, BackwallOnce(b.Height, b.Side), a.Gate);
                        Observe("o-" + g + "-t", "target-bw-t", "velocity", "fit", a, Plane(b.Height), a.Gate);
                        break;
                    case "bg": Observe("o-" + g, "bg-p" + a.Position, "background", "fit", a, Roi((Elements - 1) * Pitch * 1e3 / 2, a.Roi[0], a.Roi[1]), a.Gate); break;
                    case "hold": Observe("o-" + g, "hold-hole", "hole", "holdout", a, Hole(b), a.Gate); break;
                }
            }
            return obs;
        }

        public static Dictionary<string, object> Echo() { return new Dictionary<string, object> { { "kind", "echo" } }; }
        public static Dictionary<string, object> Plane(double depthMm) { return new Dictionary<string, object> { { "kind", "plane" }, { "depth_m", depthMm / 1e3 } }; }
        public static Dictionary<string, object> BackwallOnce(double thicknessMm, double sideMm = 0)
        {
            var f = new Dictionary<string, object> { { "kind", "backwall" }, { "thickness_m", thicknessMm / 1e3 }, { "orders", new[] { 1 } } };
            if (sideMm > 0) f["sidewall_e_m"] = sideMm / 1e3;
            return f;
        }
        public static Dictionary<string, object> Roi(double halfWidthMm, double z0Mm, double z1Mm)
        {
            return new Dictionary<string, object> { { "kind", "roi" }, { "rois_m", new[] { new[] { -halfWidthMm / 1e3, halfWidthMm / 1e3, z0Mm / 1e3, z1Mm / 1e3 } } } };
        }
        public static Dictionary<string, object> Hole(CalBlock b)
        {
            var f = b.Kind == "sdh"
                ? new Dictionary<string, object> { { "kind", "sdh" }, { "center_m", new[] { 0.0, b.Depth / 1e3 } }, { "radius_m", b.Dia / 2e3 } }
                : new Dictionary<string, object> { { "kind", "fbh" }, { "center_m", new[] { 0.0, b.Depth / 1e3 } }, { "diameter_m", b.Dia / 1e3 } };
            if (b.Side > 0) f["sidewall_e_m"] = b.Side / 1e3;
            return f;
        }

        public Dictionary<string, object> Manifest(string datasetId)
        {
            var nominal = new Dictionary<string, object> { { "name", MaterialName }, { "rho", Rho }, { "cl", Cl }, { "ct", Ct }, { "att_l", 0.0 }, { "att_t", 0.0 }, { "f_ref", F0 }, { "att_n", 2.0 } };
            var mats = new List<object> { new Dictionary<string, object> { { "material_id", RefMat }, { "batch", "参考试块" }, { "nominal", nominal } } };
            var setup = new Dictionary<string, object>
            {
                { "profile_id", datasetId }, { "system_id", ProbeId + "@" + Instrument }, { "probe_id", ProbeId }, { "instrument", Instrument }, { "excitation", "TpacGrab CTFM 单阵元发射" },
                { "probe", new Dictionary<string, object> { { "n_el", Elements }, { "pitch", Pitch }, { "width", Width }, { "f0", F0 }, { "bw", Bw }, { "wedge_deg", 0.0 }, { "height", 0.0 }, { "x_center", 0.0 }, { "elevation", Elevation } } },
                { "wedge", null }, { "mode", "L" }, { "ref_gain_db", RefGainDb }, { "reference_material_id", RefMat }, { "fix_n", 2.0 },
                { "first_element", FirstElement },   // 探头上的起始阵元（物理阵元段）：复用冻结的 system 时要核对
            };
            if (!SameBatch)
            {
                mats.Add(new Dictionary<string, object> { { "material_id", TargetMat }, { "batch", "目标件" }, { "nominal", nominal } });
                setup["target_material_id"] = TargetMat;
            }
            return new Dictionary<string, object>
            {
                { "schema_version", "undtset/2" }, { "dataset_id", datasetId }, { "description", "UNDT Sim 实验标定向导采集" }, { "setup", setup }, { "materials", mats },
                { "records", Records }, { "acquisition_groups", Groups }, { "observations", BuildObservations() },
            };
        }

        /// <summary>清单内容的指纹：求解结果绑着它（#15），之后重采、删组、改参数，指纹一变旧结果就过期。</summary>
        public string Fingerprint(string datasetId) { return CalibrationProfile.Hash(Encoding.UTF8.GetBytes(UndtJson.Write(Manifest(datasetId)))); }

        /// <summary>原子写出清单：先写临时文件再替换（写到一半断电也不会留下半份清单）。</summary>
        public void WriteManifest(string path, string datasetId)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, UndtJson.Write(Manifest(datasetId)), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }
    }

#pragma warning restore 0649

    /// <summary>离线标定 CLI。Python 找法：环境变量 UNDT_PYTHON，否则仓库根的 .venv（exe 在 bin\ 下）。找不到返回 null，向导给出提示、不崩。</summary>
    static class CalibPython
    {
        static string Root { get { return Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\')); } }

        public static string Find()
        {
            string env = Environment.GetEnvironmentVariable("UNDT_PYTHON");
            if (!string.IsNullOrEmpty(env)) return File.Exists(env) ? env : null;
            string venv = Path.Combine(Root, ".venv", "Scripts", "python.exe");
            return File.Exists(venv) && Directory.Exists(Path.Combine(Root, "python", "undt")) ? venv : null;
        }

        /// <summary>python -m undt.expcal …（工作目录 = 仓库的 python\）。失败抛 InvalidOperationException，带标准错误的最后几行。</summary>
        public static Task Run(string python, params string[] args) { return RunModule(python, "undt.expcal", args); }

        /// <summary>python -m 模块 …，返回标准输出（.mat 转单帧格式的 undt.pastudio to-npy 打一行 JSON）。</summary>
        public static Task<string> RunModule(string python, string module, params string[] args)
        {
            return Task.Run(() =>
            {
                var si = new ProcessStartInfo(python, "-m " + module + " " + string.Join(" ", args.Select(a => "\"" + a + "\"")))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                    StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.Combine(Root, "python"),
                };
                si.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                using (Process p = Process.Start(si))
                {
                    Task<string> err = p.StandardError.ReadToEndAsync(), outp = p.StandardOutput.ReadToEndAsync();
                    p.WaitForExit();
                    if (p.ExitCode != 0)
                    {
                        string[] lines = err.Result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        // Python 的 ValueError 最后一行是原因（多行的清单问题跟在后面）：从最后一个「XxxError:」起都要
                        int k = Array.FindLastIndex(lines, l => l.Contains("Error:") && !l.StartsWith(" "));
                        throw new InvalidOperationException(k >= 0 ? string.Join("\n", lines.Skip(k).Take(8)) : string.Join("\n", lines.Reverse().Take(4).Reverse()));
                    }
                    return outp.Result;
                }
            });
        }

        public static string Num(double v) { return v.ToString("R", CultureInfo.InvariantCulture); }
    }
}
