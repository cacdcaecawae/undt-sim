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
    /// <summary>bin\TpacGrab.exe serve 的客户端。请求用 ASCII JSON（UndtJson.Write：中文路径转义后不受管道编码影响）；一次只发一个请求。
    /// 关掉时发 quit 再等它自己退出（真机要先关发射、断开），3 s 不退才杀。</summary>
    sealed class GrabClient : IDisposable
    {
        Process p;
        readonly object gate = new object();
        public bool Mock { get; private set; }
        public bool Running { get { return p != null && !p.HasExited; } }
        public static string Exe { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TpacGrab.exe"); } }

        public void Start(bool mock)
        {
            Dispose();
            if (!File.Exists(Exe)) throw new FileNotFoundException("没有采集程序 " + Exe + "（运行 build.bat 生成）");
            Mock = mock;
            p = Process.Start(new ProcessStartInfo(Exe, (mock ? "--mock " : "") + "serve")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
            });
        }

        /// <summary>发一个请求、等响应（后台线程上读写，不卡界面）。ok = false 时抛 InvalidOperationException（原因是采集程序给的中文）。</summary>
        public Task<Dictionary<string, object>> Send(string cmd, Dictionary<string, object> q = null)
        {
            q = q == null ? new Dictionary<string, object>() : new Dictionary<string, object>(q);
            q["cmd"] = cmd;
            string line = UndtJson.Write(q);
            return Task.Run(() =>
            {
                lock (gate)
                {
                    if (!Running) throw new InvalidOperationException("采集程序没在运行");
                    p.StandardInput.WriteLine(line);
                    p.StandardInput.Flush();
                    string a = p.StandardOutput.ReadLine();
                    if (a == null) throw new InvalidOperationException("采集程序退出了（退出码 " + (p.HasExited ? p.ExitCode.ToString() : "?") + "）");
                    var r = UndtJson.Read(a) as Dictionary<string, object>;
                    if (r == null || !(UndtJson.Get(r, "ok") is bool) || !(bool)r["ok"]) throw new InvalidOperationException(UndtJson.Str(r, "error") ?? "采集程序的响应看不懂：" + a);
                    return r;
                }
            });
        }

        public void Dispose()
        {
            Process q = p;
            p = null;
            if (q == null) return;
            try
            {
                if (!q.HasExited)
                {
                    lock (gate) { q.StandardInput.WriteLine("{\"cmd\":\"quit\"}"); q.StandardInput.Close(); }
                    if (!q.WaitForExit(3000)) q.Kill();
                }
            }
            catch (Exception e) when (e is IOException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception) { try { q.Kill(); } catch (InvalidOperationException) { } }
            q.Dispose();
        }
    }

    // 下面三个数据类的字段由向导（UI 层的 CalibWizard）填；UndtTests 只编 Sim 这一层，编译器看不到那些赋值，所以关掉 CS0649
#pragma warning disable 0649
    /// <summary>参考试块 / 目标件上的一个已知反射体布置（界面用 mm，写清单时换 SI）。通用：独立圆柱块、多孔块、阶梯块都是这一行行拼出来的。</summary>
    sealed class CalBlock
    {
        public string Id = "块";
        public string Kind = "fbh";          // fbh / sdh / plane（没有孔，只有底面：阶梯厚度块的一级）
        public double Depth = 50, Dia = 3;   // 孔深 B（平底孔的孔底 / 横通孔的孔心）、孔径 Φ，mm
        public double Height = 70;           // 试块高度 C（底面深度），mm
        public double Side = 25;             // 声轴到最近侧壁的距离 e，mm；0 = 很宽，不画护栏线
        public double Step;                  // 孔后台阶面的深度，mm；0 = 没有
        public bool Backwall = true;         // 底面是完整平面（能当到时参考）
    }

    /// <summary>一次采集（一个采集组）：干什么用的、在哪块上、第几次耦合 / 第几个位置、增益、门。观测在写清单时由它们生成。</summary>
    sealed class CalAcq
    {
        public string Group, Purpose;        // Purpose：lin / tim / noise / hole / plane / tgt-bw / bg / hold
        public CalBlock Block;
        public int Mount, Position;
        public double Gain, Peak;            // Peak：门内平均帧峰值（计数），重耦合极差用
        public double[] Gate;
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
        public double RefGainDb = double.NaN;         // 参考增益 = 参考孔那次采集的增益
        public readonly List<CalBlock> Blocks = new List<CalBlock>();
        public readonly List<object> Records = new List<object>(), Groups = new List<object>();
        public readonly List<CalAcq> Acqs = new List<CalAcq>();
        public const string RefMat = "ref", TargetMat = "target";
        // 目标件：厚度、声轴到侧壁、母材背景框的深度范围、留出缺陷（Block 的字段），mm
        public double TargetT = 120, TargetSide = 40, RoiZ0 = 40, RoiZ1 = 80;
        public readonly CalBlock Holdout = new CalBlock { Id = "留出孔", Kind = "fbh", Depth = 100, Dia = 2 };
        List<object> obs;

        public double Time(double depthMm) { return 2 * depthMm / 1e3 / Cl; }
        /// <summary>最早侧壁波比直达晚多少（s）：经侧壁到反射体再直接返回，Δt = (√(z² + 4e²) − z)/c。只算到时，不建模。</summary>
        public double SideDelay(double depthMm, double sideMm) { return sideMm > 0 ? (Math.Sqrt(depthMm * depthMm + 4 * sideMm * sideMm) - depthMm) / 1e3 / Cl : double.PositiveInfinity; }

        /// <summary>登记一次采集（grab / import 的响应）：一个采集组 + 它的记录；同名的组是重采，换掉上一次的。</summary>
        public CalAcq Add(Dictionary<string, object> resp, CalAcq a, string specimen, string material)
        {
            Remove(a.Group);
            Groups.Add(new Dictionary<string, object> { { "group_id", a.Group }, { "specimen_id", specimen }, { "material_id", material }, { "mount_id", "m" + a.Mount }, { "position_id", "p" + a.Position } });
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

        public void Remove(string group)
        {
            Groups.RemoveAll(g => (string)((Dictionary<string, object>)g)["group_id"] == group);
            Records.RemoveAll(r => (string)((Dictionary<string, object>)r)["group_id"] == group);
            Acqs.RemoveAll(q => q.Group == group);
        }

        public int Count(string purpose, CalBlock b = null) { return Acqs.Count(q => q.Purpose == purpose && (b == null || q.Block == b)); }

        void Observe(string id, string featureId, string role, string split, CalAcq a, Dictionary<string, object> feature, bool gated = false)
        {
            var o = new Dictionary<string, object> { { "observation_id", id }, { "feature_id", featureId }, { "role", role }, { "split", split }, { "group_id", a.Group }, { "feature", feature } };
            if (gated && a.Gate != null) o["gate_s"] = a.Gate;
            // 同一特征的第 2、3 次耦合；第一次那条不标（它就是基准）
            if (a.Mount > 0 && Acqs.Any(q => q.Purpose == a.Purpose && q.Block == a.Block && q.Mount == 0)) o["repeat"] = "remount";
            obs.Add(o);
        }

        /// <summary>由登记的采集生成观测（通用规则，不看是哪种试块）：
        /// 孔的高增益采集 → 到时（声速 / 零点）；第 1 行试块的孔是参考孔（各次耦合都算，参考幅值取平均）；孔的深度 ≥ 3 种时都参与谱比法衰减。
        /// 低增益采集 → 台阶面、底面的到时；只有底面的试块（阶梯）≥ 2 种厚度时参与阶梯首次底波衰减。
        /// 目标件底波 → 声速 + 单次底波衰减；母材位置 → 背景框；留出孔 → 盲测。孔类特征带侧壁距离，门由求解端按预测到时 + 脉宽自动生成并收在护栏线前；
        /// 体检回波、目标件底波的门是现场按实测回波定的，写进清单。</summary>
        List<object> BuildObservations()
        {
            obs = new List<object>();
            bool spectral = Acqs.Where(q => q.Purpose == "hole").Select(q => q.Block.Depth).Distinct().Count() >= 3;
            bool stepped = Acqs.Where(q => q.Purpose == "plane" && q.Block.Kind == "plane").Select(q => q.Block.Height).Distinct().Count() >= 2;
            CalBlock refBlock = Blocks.FirstOrDefault(b => b.Kind != "plane");
            foreach (CalAcq a in Acqs)
            {
                string g = a.Group;
                CalBlock b = a.Block;
                switch (a.Purpose)
                {
                    case "lin": Observe("o-" + g, "lin", "linearity", "qc", a, Echo(), true); break;
                    case "tim": Observe("o-" + g, "tim", "timing", "qc", a, Echo(), true); break;
                    case "noise": Observe("o-" + g, g, "noise", "qc", a, Echo(), true); break;
                    case "hole":
                        Observe("o-" + g + "-t", b.Id + "-hole-t", "velocity", "fit", a, Hole(b));
                        if (spectral) Observe("o-" + g + "-a", b.Id + "-hole-a", "attenuation", "fit", a, Hole(b));
                        if (b == refBlock) Observe("o-" + g + "-r", "ref-hole", "reference", "fit", a, Hole(b));
                        break;
                    case "plane":
                        if (b.Step > 0) Observe("o-" + g + "-s", b.Id + "-step-t", "velocity", "fit", a, Plane(b.Step));
                        if (b.Backwall) Observe("o-" + g + "-b", b.Id + "-bw-t", "velocity", "fit", a, Plane(b.Height));
                        if (b.Kind == "plane" && stepped && a.Mount == 0) Observe("o-" + g + "-a", b.Id + "-bw-a", "attenuation", "fit", a, BackwallOnce(b.Height));
                        break;
                    case "tgt-bw":
                        Observe("o-" + g + "-a", "target-bw-a", "attenuation", "fit", a, BackwallOnce(TargetT), true);
                        Observe("o-" + g + "-t", "target-bw-t", "velocity", "fit", a, Plane(TargetT), true);
                        break;
                    case "bg": Observe("o-" + g, "bg-p" + a.Position, "background", "fit", a, Roi((Elements - 1) * Pitch * 1e3 / 2, RoiZ0, RoiZ1)); break;
                    case "hold": Observe("o-" + g, "hold-hole", "hole", "holdout", a, Hole(new CalBlock { Kind = Holdout.Kind, Depth = Holdout.Depth, Dia = Holdout.Dia, Side = TargetSide })); break;
                }
            }
            return obs;
        }

        public static Dictionary<string, object> Echo() { return new Dictionary<string, object> { { "kind", "echo" } }; }
        public static Dictionary<string, object> Plane(double depthMm) { return new Dictionary<string, object> { { "kind", "plane" }, { "depth_m", depthMm / 1e3 } }; }
        public static Dictionary<string, object> BackwallOnce(double thicknessMm) { return new Dictionary<string, object> { { "kind", "backwall" }, { "thickness_m", thicknessMm / 1e3 }, { "orders", new[] { 1 } } }; }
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
        public static Task Run(string python, params string[] args)
        {
            return Task.Run(() =>
            {
                var si = new ProcessStartInfo(python, "-m undt.expcal " + string.Join(" ", args.Select(a => "\"" + a + "\"")))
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
                }
            });
        }

        public static string Num(double v) { return v.ToString("R", CultureInfo.InvariantCulture); }
    }
}
