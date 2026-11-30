// 金属结构检测：P/Invoke 结构体大小与布局（ABI 3）、作业字段映射（SI 换算）、焊缝几何（入射点、选角往返、临界角、焊趾防碰撞）、楔块外形、
// 工件类型（平板 / 焊缝 / 锻件）、接触式、成像范围、平底孔、参考孔局部坐标、配置文件（含旧 .utweld）与 Check() 的严格校验（离线，不用 dll）；
// bin\undt.dll（ABI 3）在时再实算：S 扫 / TFM、内核报错原样带回、取消、连发多帧只出最新、参考孔不随探头位置变（审查 P0-04）、拖动帧耗时、
// 多视图分图（want_views）与内存里融合逐位一致、接触式全模式、采集窗起点自动、锻件大网格；有 NVIDIA 显卡时 GPU 与 CPU 逐像素对拍。没有 dll 时实算部分打印 SKIP 并通过。
// 真机标定（离线，契约 v2）：.undtcal.json 黄金样例的 system / material 两节、必填字段对 Schema、坏档案逐条拒收、绑定 / 拦计算（换探头 = 另一套系统）、
//   档案声速进聚焦法则和内核、CalibrationResolver（外推：声程 / 角度 / 类型 / 孔径；未验证）、标定作业、工程内嵌快照；
// dll 有 ABI 4 入口时实算：0 dB = 冻结的实测参考幅值、噪底只注入一次且不随缺陷变、整链复谱减半精确 −6.02 dB。
//   build.bat test UndtTests src\Sim
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UndtSim;

static class UndtTests
{
    static int fails;
    static void Check(bool ok, string what) { if (!ok) { Console.WriteLine("FAIL: " + what); fails++; } }
    static bool Near(double a, double b, double tol) { return Math.Abs(a - b) <= tol; }
    // 测试 exe 在 bin\ 下，仓库根是它的上一级
    static readonly string Root = Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);

    static int Main()
    {
        // UNDT_DLL：先加载指定的 undt.dll（bin 里那份被运行中的软件锁着换不了时用；同名模块已加载，之后 DllImport("undt.dll") 就用它，同 Python 对拍的约定）
        string pre = Environment.GetEnvironmentVariable("UNDT_DLL");
        if (!string.IsNullOrEmpty(pre) && LoadLibraryW(pre) == IntPtr.Zero) { Console.WriteLine("FAILED: UNDT_DLL 加载不了：" + pre + "（错误 " + Marshal.GetLastWin32Error() + "）"); return 2; }
        Json();
        Layout();
        Geometry();
        Wedges();
        Jobs();
        Pieces();
        Contact();
        Validation();
        Edits();
        Config();
        Blanks();
        Polygons();
        FmcTraces();
        Ctfm();
        Archive();
        Calibration();
        BlockLib();
        Live();
        Live3();
        Backends();
        LiveCalibration();
        Console.WriteLine(fails == 0 ? "UNDT TESTS PASSED" : fails + " FAILED");
        return fails == 0 ? 0 : 1;
    }

    // .utweld 用的 JSON：数不跟系统区域设置（德语区小数点是逗号），非 ASCII 转 \uXXXX，读回来一样
    static void Json()
    {
        CultureInfo old = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            string s = UndtJson.Write(new Dictionary<string, object> { { "x", 0.5 }, { "id", "#1 未熔合" }, { "v", new[] { 1e-5, -2.25e6 } } });
            Check(s.All(c => c < 0x80), "JSON 应全是 ASCII：" + s);
            Check(s.Contains("0.5") && !s.Contains("0,5"), "数要按不变区域性写：" + s);
            object back = UndtJson.Read(s);
            Check(UndtJson.Str(back, "id") == "#1 未熔合", "中文转义后读回不变");
            Check(Near(UndtJson.Num(back, "x"), 0.5, 1e-15) && Near(Convert.ToDouble(UndtJson.Arr(back, "v")[1], CultureInfo.InvariantCulture), -2.25e6, 1e-6), "数读回不变");
        }
        finally { Thread.CurrentThread.CurrentCulture = old; }
    }

    // 结构体和 undt_api.h 末尾写的 x64 大小一致；几个关键字段的偏移按头文件逐个累加核对（错一个 int 后面全错位）
    static void Layout()
    {
        Check(IntPtr.Size == 8, "要按 64 位进程跑（undt.dll 是 x64）：IntPtr.Size = " + IntPtr.Size);
        if (IntPtr.Size != 8) return;
        Func<Type, int> size = Marshal.SizeOf;
        Check(size(typeof(UndtMaterial)) == 64 && size(typeof(UndtProbe)) == 88 && size(typeof(UndtFlaw)) == 112, "material / probe / flaw 应 64 / 88 / 112：" +
            size(typeof(UndtMaterial)) + " / " + size(typeof(UndtProbe)) + " / " + size(typeof(UndtFlaw)));
        Check(size(typeof(UndtJob)) == 456 && Marshal.OffsetOf(typeof(UndtJob), "view_mask").ToInt32() == 52 && size(typeof(UndtPeak)) == 48 && size(typeof(UndtResultNative)) == 856, "job / peak / result 应 456 / 48 / 856（ABI 3）：" +
            size(typeof(UndtJob)) + " / " + size(typeof(UndtPeak)) + " / " + size(typeof(UndtResultNative)));
        Func<Type, string, int> at = (t, f) => (int)Marshal.OffsetOf(t, f);
        Check(at(typeof(UndtJob), "want_views") == 440 && at(typeof(UndtJob), "t0") == 448, "ABI 3 job 新字段偏移：want_views 440、t0 448");
        Check(at(typeof(UndtResultNative), "t0") == 832 && at(typeof(UndtResultNative), "n_views") == 840 && at(typeof(UndtResultNative), "view_bits") == 844
            && at(typeof(UndtResultNative), "view_images") == 848, "ABI 3 result 新字段偏移：t0 832、n_views 840、view_bits 844、view_images 848");
        Check(at(typeof(UndtJob), "probe") == 56 && at(typeof(UndtJob), "wedge") == 144 && at(typeof(UndtJob), "part") == 208 && at(typeof(UndtJob), "T") == 272
            && at(typeof(UndtJob), "grid_x0") == 320 && at(typeof(UndtJob), "ang0") == 360 && at(typeof(UndtJob), "flaws") == 424 && at(typeof(UndtJob), "cancel") == 432, "job 字段偏移");
        Check(at(typeof(UndtFlaw), "vertices") == 16 && at(typeof(UndtFlaw), "x") == 24 && at(typeof(UndtFlaw), "step") == 104, "flaw 字段偏移");
        Check(size(typeof(UndtSpectrumDesc)) == 48 && at(typeof(UndtSpectrumDesc), "f_hz") == 16 && at(typeof(UndtSpectrumDesc), "re") == 24 && at(typeof(UndtSpectrumDesc), "im") == 32
            && at(typeof(UndtSpectrumDesc), "interp_delay_s") == 40, "ABI 4 复谱描述 48 字节：f_hz 16、re 24、im 32、interp_delay_s 40");
        Check(size(typeof(UndtTxPlan)) == 16 && at(typeof(UndtTxPlan), "first") == 4 && at(typeof(UndtTxPlan), "count") == 8 && at(typeof(UndtTxPlan), "step") == 12,
            "ABI 5 发射计划 16 字节：first 4、count 8、step 12（undt_api.h、C++ static_assert、Python ctypes 同一组数）");
        Check(at(typeof(UndtResultNative), "image") == 40 && at(typeof(UndtResultNative), "envelope_peak") == 56 && at(typeof(UndtResultNative), "n_in_section") == 152
            && at(typeof(UndtResultNative), "ray_t") == 248 && at(typeof(UndtResultNative), "fs") == 272 && at(typeof(UndtResultNative), "fmc") == 288
            && at(typeof(UndtResultNative), "total_ms") == 312 && at(typeof(UndtResultNative), "error") == 320, "result 字段偏移");
    }

    static void Geometry()
    {
        var s = new WeldSetup();
        Check(Near(s.ExitX(60, -30), -17.999276399401083, 1e-9), "60° 横波入射点应和内核 physics.exit_point 一致：" + s.ExitX(60, -30));
        Check(Near(s.ToeX, 1 + 17.55 * Math.Tan(Math.PI / 6), 1e-12), "焊趾 x");
        double x = s.ClampX(0);
        Check(Near(x, s.MaxX, 1e-12) && Near(s.WedgeAt(x).Max(p => p[0]), -s.ToeX, 1e-9), "往焊缝推到头时楔块前端正好在焊趾：" + s.WedgeAt(x).Max(p => p[0]));
        Check(Near(s.WedgeAt(s.ClampX(-1000)).Min(p => p[0]), -WeldSetup.PlateHalf, 1e-9), "往后推到头时楔块后端正好在钢板边：" + s.WedgeAt(s.ClampX(-1000)).Min(p => p[0]));
        Check(s.ClampX(-30) == -30, "默认位置不用夹");
        // 成像范围只管算哪块图、不管探头（反馈：自定义成像范围 10 ~ 50 时下限跟着范围左沿跑到 +23.8，比焊趾上限 −26 还大，探头被夹到焊缝右边、报「放不下」）
        var local = new WeldSetup { AutoGrid = false, GridX0 = 10, GridX1 = 50 };
        Check(local.MinX == s.MinX && local.MaxX == s.MaxX && local.ClampX(-30) == -30 && local.Check() == null, "局部成像范围不动探头上下限：" + local.MinX + " ~ " + local.MaxX + "，" + local.Check());
        // 选角往返（审查 P1-11）：从真实 50° 声线上取点，反算回 50°；z = 1 mm 浅层原来的固定点迭代给 75°
        foreach (double z in new[] { 10.0, 1.0 })
        {
            double px = s.ExitX(50, s.X) + z * Math.Tan(50 * Math.PI / 180);
            Check(s.AngleTo(px, z) == 50, "点在 50° 声线上、深 " + z + " mm 应选 50°：" + s.AngleTo(px, z));
        }
        Check(s.AngleTo(1000, 1) == s.A1 && s.AngleTo(s.X, 100) == s.A0, "选角在扇扫范围外取最近的端点");
        var el = s.ElementsAt(-30);
        Check(el.Length == 16 && Near((el[0][0] + el[15][0]) / 2, -30, 1e-12) && el[15][1] < el[0][1], "阵元：中心在 x、往前升高");
        Check(s.Groove()[0][0] == -s.ToeX && s.Groove()[2][1] == s.T, "坡口：左焊趾、根部在底面");
        Check(s.Check() == null, "默认参数应合理：" + s.Check());
        // 截面里有哪些缺陷（没有当前帧时界面这样估；判据同 SPEC §3）：Y = 220 未熔合 + 气孔；气孔半径 1，挪 2 mm 就出去了
        Func<double, string> ids = y => string.Join(",", s.Flaws.Where(f => f.InSection(y)).Select(f => f.Id.Split(' ')[0]));
        Check(ids(220) == "#1,#4" && ids(222) == "#1" && ids(100) == "#2" && ids(300) == "#3", "截面内缺陷：" + ids(220) + " | " + ids(222) + " | " + ids(100) + " | " + ids(300));
        // 临界角（楔块 Rexolite 2330 m/s，碳钢 5900 / 3230）：23.3°、46.2°；36° 楔角横波 0 延时折射 54.6°，纵波法向超临界
        string note = s.CriticalNote();
        Check(note.Contains("第一临界角 23.3°") && note.Contains("第二临界角 46.2°") && note.Contains("横波自然折射角 54.6°"), "临界角说明：" + note);
        var l = new WeldSetup { Wave = "L" };
        Check(l.CriticalNote().Contains("纵波法向超临界"), "纵波 36° 楔角法向超临界：" + l.CriticalNote());
        Check(l.Check() == null, "楔角过第一临界角也不拦纵波（偏转 / 柱面波照样激发）：" + l.Check());
        double sl = 2330.0 / 5900 * Math.Sin(60 * Math.PI / 180);
        Check(Near(l.ExitX(60, -30), -30 + 15 * sl / Math.Sqrt(1 - sl * sl), 1e-12), "纵波入射点按纵波声速");
        Check(new WeldSetup { Wave = "L", A1 = 89 }.Check() == null, "纵波终止角 89° 时楔块里不超临界（c_wedge / c_wave < 1），不报错");
    }

    // 楔块外形：四种都从后壁底角起、回到前壁底角（首尾在 z = 0、其余在上面，闭合）；没有原来后端 3 mm 的水平台阶，也没有拉到 ExitX(A1) + 3 的悬空平顶：
    // 后壁顶点在阵列面的延长线上；前壁在楔块入射点（阵列中心法线打到底面，x + H·tanα）前 WedgeFront，不随扇扫终止角变；阵元几何不变
    static void Wedges()
    {
        double a = 36 * Math.PI / 180, xf = -30 + 15 * Math.Tan(a) + 4;
        int[] corners = { 5, 4, 6, 4 }, flats = { 1, 0, 1, 1 };   // 顶点数；水平的边（不算底边）：切角块只有平顶，直角梯形没有
        for (int k = 0; k < 4; k++)
        {
            var s = new WeldSetup { WedgeShape = k };
            double[][] w = s.WedgeAt(-30), el = s.ElementsAt(-30);
            string name = WeldSetup.ShapeNames[k];
            Check(w[0][1] == 0 && w[w.Length - 1][1] == 0 && w.Skip(1).Take(w.Length - 2).All(p => p[1] < 0), name + "：首尾在底面、其余在底面上方（闭合）");
            Check(w.Length == corners[k], name + " 顶点数应 " + corners[k] + "：" + w.Length);
            int flat = Enumerable.Range(1, w.Length - 2).Count(i => Math.Abs(w[i][1] - w[i + 1][1]) < 1e-9 && Math.Abs(w[i][0] - w[i + 1][0]) > 1e-9);
            Check(flat == flats[k], name + " 水平边应 " + flats[k] + " 条（没有后台阶 / 多余平台）：" + flat);
            Check(Near(w.Max(p => p[0]), xf, 1e-9) && Near(new WeldSetup { WedgeShape = k, A1 = 50 }.WedgeAt(-30).Max(p => p[0]), xf, 1e-9), name + "：前壁在楔块入射点前 4 mm，不随终止角变");
            Check(Near(w.Min(p => p[0]), el[0][0] - Math.Cos(a) * (0.75 / 2 + 1) - 3, 1e-9), name + "：后壁在阵列后端（含 间距 / 2 + 1 mm）后 3 mm");
            Check(el.SequenceEqual(new WeldSetup().ElementsAt(-30), new Pts()), name + "：阵元几何不变");
            if (k == 3) continue;
            // 后壁顶点、阵列两端在一条线上（阵列面延长线）
            Func<double[], double> cross = p => (el[15][0] - el[0][0]) * (p[1] - el[0][1]) - (el[15][1] - el[0][1]) * (p[0] - el[0][0]);
            Check(Math.Abs(cross(w[1])) < 1e-9, name + "：后壁顶点在阵列面延长线上：" + cross(w[1]));
        }
        // 切角块的平顶从阵列前端（含余量）p1 开始；后端距大到阵列面先碰底面时后壁退化掉
        var c = new WeldSetup();
        double[][] cw = c.WedgeAt(-30), ce = c.ElementsAt(-30);
        Check(Near(cw[2][0], ce[15][0] + Math.Cos(a) * 1.375, 1e-9) && Near(cw[2][1], cw[3][1], 1e-12), "切角块：平顶从阵列前端开始");
        double[][] big = new WeldSetup { WedgeBack = 40 }.WedgeAt(-30);
        Check(big.Length == 4 && big[0][1] == 0 && big[1][1] < 0, "后端距太大：阵列面延长线落到底面，后壁没了：" + big.Length);
        Check(new WeldSetup().Hint() == null, "默认终止角 75° 的入射点在楔块底面内：" + new WeldSetup().Hint());
        var h = new WeldSetup { WedgeFront = 0 };
        Check(h.Hint() != null && h.Hint().Contains("前端外") && h.Check() == null, "入射点出了前壁只是提示、不拦仿真：" + h.Hint());
        // 楔块材料：PMMA 2730 m/s（第一临界角 27.6°），水 1480；参考键跟着变
        var pm = new WeldSetup { WedgeMat = 1 };
        Check(pm.WC == 2730 && pm.Job("sscan").Wedge == "pmma" && new WeldSetup { WedgeMat = 2 }.Job("sscan").Wedge == "water" && new WeldSetup().Job("sscan").Wedge == "rexolite", "楔块材料按名字查预设");
        Check(pm.CriticalNote().Contains("第一临界角 27.6°") && pm.ReferenceKey("sscan") != new WeldSetup().ReferenceKey("sscan"), "PMMA：临界角、参考孔跟着变：" + pm.CriticalNote());
        double sp = 2730.0 / 3230 * Math.Sin(60 * Math.PI / 180);
        Check(Near(pm.ExitX(60, -30), -30 + 15 * sp / Math.Sqrt(1 - sp * sp), 1e-12), "PMMA 入射点按 2730 m/s");
    }

    class Pts : IEqualityComparer<double[]>
    {
        public bool Equals(double[] a, double[] b) { return a.SequenceEqual(b); }
        public int GetHashCode(double[] a) { return 0; }
    }

    // 工件类型：换类型换成该类型的默认工件和缺陷；平板 / 锻件没有焊趾防碰撞（探头在上表面全宽）；自动成像范围；锻件截面弦宽
    static void Pieces()
    {
        double[] w = new WeldSetup().Area;
        Check(w.SequenceEqual(new[] { -80, 50, 0.25, 38.1, 0.25 }), "焊缝自动成像范围不变：x −80 ~ 50、z 0.25 ~ 2T、0.25 mm：" + string.Join(",", w));
        var p = new WeldSetup();
        p.ApplyPiece("plate");
        Check(p.Piece == "plate" && p.T == 25 && p.Flaws.Count == 1 && p.Flaws[0].Type == "sdh" && p.Check() == null, "平板默认：25 mm + 一个横通孔：" + p.Check());
        Check(p.Area.SequenceEqual(new[] { -100, 100, 0.25, 50, 0.25 }), "平板自动成像：全宽、z 到 2T");
        Check(Near(p.WedgeAt(p.ClampX(1000)).Max(v => v[0]), 100, 1e-9) && Near(p.WedgeAt(p.ClampX(-1000)).Min(v => v[0]), -100, 1e-9) && p.ClampX(0) == 0, "平板：探头能在上表面全宽拖（越过中心，前后都到试块边）");
        p.BlockW = 600; p.T = 600;
        Check(p.Check() == null && p.Area[1] == 300 && p.Area[4] == 1 && p.Area[3] == 1200, "平板厚 600：步长 1 mm、z 到 1200：" + p.Check());
        Check(new WeldSetup { Piece = "plate", T = 601 }.Check().Contains("600") && new WeldSetup { T = 101 }.Check().Contains("100"), "厚度上限：平板 600、焊缝 100");
        var f = new WeldSetup();
        f.ApplyPiece("forging");
        double[] a = f.Area;
        Check(f.T == 400 && f.D == 150 && f.Y == 0 && f.X == 0 && f.Check() == null, "锻件默认 Ø150 × 400、探头在端面圆心：" + f.Check());
        Check(!f.HasWedge && f.WaveIn == "L" && f.A0 == -45 && f.A1 == 45 && f.Angle == 0, "锻件默认接触式纵波、扇扫 −45° ~ 45°、A 扫 0°");
        Check(a.SequenceEqual(new double[] { -75, 75, 1, 400, 1 }), "锻件自动成像：x ±R、z 1 ~ T、步长 1 mm：" + string.Join(",", a));
        UndtRequest q = f.Job("tfm");
        Check(Near(q.Job.grid_step, 1e-3, 1e-15) && Near(q.Job.grid_z0, 1e-3, 1e-15) && Near(q.Job.grid_z1, 0.4, 1e-15) && Near(q.Job.T, 0.4, 1e-15) && q.Job.t0 == -1 && q.Job.has_wedge == 0, "锻件作业：1 mm 网格、t0 自动、接触式");
        Check(Near(f.Span(60)[1], 45, 1e-9) && Near(f.Span(-60)[0], -45, 1e-9), "锻件截面弦宽 2√(R² − y²)");
        f.Y = 60;
        Check(f.WedgeAt(f.ClampX(1000)).Max(k => k[0]) <= 45 + 1e-9 && f.WedgeAt(f.ClampX(-1000)).Min(k => k[0]) >= -45 - 1e-9, "锻件：探头夹在这个截面的弦内");
        f.Y = 250;
        Check(f.Check() != null && f.Check().Contains("探头 y"), "锻件：探头 y 出了端面要报错：" + f.Check());
        f.Y = 0;
        // 平底孔：类型 5、直径 → length、圆盘中心 y；截面判据 |y − y0| < 直径 / 2；点状要阵元长度 > 0
        UndtFlaw fb = q.Flaws[0];
        WeldFlaw ff = f.Flaws[0];
        Check(ff.Type == "fbh" && fb.type == 5 && Near(fb.length, 3e-3, 1e-15) && fb.angle_deg == 0 && fb.y0 == 0 && fb.y1 == 0 && Near(fb.z, 0.2, 1e-15), "平底孔作业字段");
        Check(ff.InSection(1.4) && !ff.InSection(1.6) && ff.YFrom == -1.5 && ff.YTo == 1.5, "平底孔截面判据：直径的一半");
        double[][] o = ff.Outline(f.T, 0);
        Check(o.Length == 2 && Near(o[1][0] - o[0][0], 3, 1e-12) && o[0][1] == 200 && Near(ff.Outline(f.T, 1.2)[1][0], 0.9, 1e-12), "平底孔截面上是一条弦（圆盘直径 3、离中心 1.2 时半弦 0.9）");
        ff.Angle = 30;
        Check(Near(ff.Outline(f.T, 0)[1][1] - 200, 1.5 * Math.Sin(Math.PI / 6), 1e-12), "平底孔倾角");
        f.Length = 0;
        Check(f.Check() != null && f.Check().Contains("平底孔是点状缺陷"), "平底孔要阵元长度 > 0：" + f.Check());
        Check(Math.Abs(new WeldSetup { T = 150 }.Area[4] - 0.4) < 1e-12 && new WeldSetup { Piece = "forging", T = 600 }.Area[4] == 1, "自动步长 T / 400 夹到 0.25 ~ 1、取整到 0.05");
        var w2 = new WeldSetup();
        w2.ApplyPiece("forging"); w2.Wave = "L"; w2.ApplyPiece("weld");
        Check(UndtJson.Write(w2) == UndtJson.Write(new WeldSetup { Piece = "weld" }), "换回对接焊缝：完整回到原来的焊缝默认（有楔块横波、探头回默认位置）");
        // 自定义成像范围：作业网格就是用户给的（声场也不改步长）
        var c = new WeldSetup { AutoGrid = false, GridX0 = -40, GridX1 = 20, GridZ0 = 2, GridZ1 = 30, GridStep = 0.5 };
        foreach (string mode in new[] { "tfm", "beam_field" })
        {
            UndtJob j = c.Job(mode).Job;
            Check(Near(j.grid_x0, -0.04, 1e-15) && Near(j.grid_x1, 0.02, 1e-15) && Near(j.grid_z0, 2e-3, 1e-15) && Near(j.grid_z1, 0.03, 1e-15) && Near(j.grid_step, 0.5e-3, 1e-18), mode + "：自定义成像范围原样进作业");
        }
        Check(c.Check() == null && new WeldSetup { AutoGrid = false, GridX0 = 10, GridX1 = 0 }.Check() != null && new WeldSetup { AutoGrid = false, GridStep = 0.01 }.Check() != null
            && new WeldSetup { AutoGrid = false, GridZ1 = 50 }.Check() != null, "成像范围：起点小于终点、z 不超过 2T、步长 0.05 ~ 5");
        Check(new WeldSetup { AutoGrid = false, GridX0 = -1000, GridX1 = 1000, GridZ0 = 0, GridZ1 = 38, GridStep = 0.05 }.Check().Contains("400 万"), "成像网格超过 400 万像素要报错");
    }

    // 接触式（无楔块）：阵元贴 z = 0、入射点就是阵列中心、只有纵波、没有混响；负角扇扫；参考孔在正下方 0° 声线；多视图只有 L-L、L-LL、LL-LL
    static void Contact()
    {
        var s = new WeldSetup { HasWedge = false, A0 = -45, A1 = 45, Angle = 0, Reverb = true };
        Check(s.Check() == null && s.Hint() == null, "接触式默认合理：" + s.Check());
        UndtRequest q = s.Job("sscan");
        Check(q.Job.has_wedge == 0 && q.Job.probe.wedge_deg == 0 && q.Job.probe.height == 0 && q.Job.wave == 0 && q.Job.has_reverb == 0 && q.Job.ang0 == -45 && q.Job.ascan_angle == 0, "接触式作业：无楔块、纵波、没有混响");
        Check(s.Wave == "T" && s.WaveIn == "L" && s.CW == s.CL, "接触式锁定纵波（存着的楔块主波型不动）");
        Check(s.ElementsAt(-30).All(e => e[1] == 0) && s.ExitX(30, -30) == -30 && s.ExitX(-30, -30) == -30, "阵元贴 z = 0、入射点就是阵列中心");
        double[][] body = s.WedgeAt(-30);
        Check(body.Length == 4 && body[0][1] == 0 && body[3][1] == 0 && body.Min(p => p[1]) < 0, "接触式探头外壳贴在 z = 0 上");
        Check(s.AngleTo(-30 + 10 * Math.Tan(-20 * Math.PI / 180), 10) == -20, "负角也能点选");
        UndtRequest r = s.ReferenceJob("sscan");
        Check(Near(r.Flaws[0].x, 0, 1e-15) && Near(r.Flaws[0].z, 0.015, 1e-15) && r.Job.ascan_angle == 0 && r.Job.has_wedge == 0, "参考孔在探头正下方 0° 声线、深 min(聚焦, 0.8T)");
        Check(Near(r.Job.T, 0.04, 1e-15) && Near(r.Job.grid_step, 0.25e-3, 1e-18) && s.ReferenceJob("multiview_tfm").Job.view_mask == 1 && new WeldSetup().ReferenceJob("multiview_tfm").Job.view_mask == 0,
            "参考件加厚到 2·深 + 10（半跨回波出窗口）、步长同主网格；接触式多视图参考只用 L-L（正下方 L-LL 没有深度峰）");
        Check(new WeldSetup { HasWedge = false, WedgeHeight = 2, A0 = -45, A1 = 45, Angle = 0 }.Check() == null, "接触式不查阵元伸进钢板（本来就在 z = 0）");
        Check(new WeldSetup { A0 = -45 }.Check() != null && new WeldSetup { HasWedge = false, A0 = -90, A1 = 45 }.Check() != null, "有楔块不许负角；接触式 −89° ~ 89°");
        Check(s.LegalViews == WeldSetup.DefaultL && s.ViewSummary == "融合 (全 3)", "接触式 3 个视图：" + s.ViewSummary);
        Check(new WeldSetup { HasWedge = false, FusionMask = WeldSetup.CornerT }.Job("multiview_tfm").Job.view_mask == 0, "横波视图的勾选不发给接触式内核（退回默认 3 个）");
        Check(new WeldSetup { HasWedge = false, SingleView = 9 }.Job("multiview_tfm").Job.view_mask == 0 && new WeldSetup { HasWedge = false, SingleView = 2 }.Job("multiview_tfm").Job.view_mask == 4, "接触式单看：只认 L-L、L-LL、LL-LL");
        Check(new WeldSetup { FusionMask = WeldSetup.CornerT }.Job("multiview_tfm").Job.view_mask == WeldSetup.CornerT, "有楔块的勾选照旧");
    }

    static void Jobs()
    {
        var s = new WeldSetup();
        UndtRequest q = s.Job("sscan");
        UndtJob j = q.Job;
        Check(q.Mode == "sscan" && j.mode == 0 && j.display == 0 && j.wave == 1 && j.all_modes == 1 && j.backwall == 1 && j.has_wedge == 1 && j.has_ascan == 1 && j.has_focus == 1, "作业：模式、横波、全波型、底面回波");
        Check(j.has_noise == 0 && j.has_reverb == 0 && double.IsNaN(q.SnrDb) && j.fs == 0, "默认无噪声、无混响；采样率交给内核（0 = 自动）");
        Check(j.t0 == -1 && j.want_views == 0 && s.ReferenceJob("sscan").Job.t0 == -1, "ABI 3：采集窗起点一律自动（−1），默认不要分图");
        Check(Near(j.probe.x_center, -0.03, 1e-15) && Near(j.probe.y, 0.22, 1e-15) && j.probe.n_el == 16 && Near(j.probe.f0, 2.25e6, 1e-6) && Near(j.probe.bw, 0.6, 1e-15)
            && Near(j.probe.pitch, 0.75e-3, 1e-18) && Near(j.probe.width, 0.65e-3, 1e-18) && Near(j.probe.elevation, 0.01, 1e-15) && Near(j.probe.height, 0.015, 1e-15)
            && j.probe.wedge_deg == 36 && j.probe.n_seg == 1 && j.probe.miller_pursey == 1, "作业：探头按 SI，阵元长度默认 10 mm");
        Check(Near(j.T, 0.01905, 1e-15) && j.roughness == 0 && q.Part == "carbon_steel" && q.Speckle == "medium" && q.Wedge == "rexolite", "作业：工件");
        Check(Near(j.grid_x0, -0.08, 1e-15) && Near(j.grid_x1, 0.05, 1e-15) && Near(j.grid_z0, 0.25e-3, 1e-18) && Near(j.grid_z1, 0.0381, 1e-15) && Near(j.grid_step, 0.25e-3, 1e-18), "作业：网格");
        Check(j.ang0 == 35 && j.ang1 == 75 && j.dang == 1 && Near(j.focus_depth, 0.015, 1e-15) && j.ascan_angle == 60, "作业：扇扫角度、聚焦、A 扫角度");
        Check(q.Flaws.Length == 4 && q.Flaws[0].type == 2 && Near(q.Flaws[0].length, 0.004, 1e-15) && q.Flaws[0].angle_deg == 120 && Near(q.Flaws[0].y0, 0.18, 1e-15) && Near(q.Flaws[0].y1, 0.26, 1e-15), "作业：裂纹长度按 m、沿焊缝范围");
        Check(q.Flaws[2].tip_diffraction == 1 && q.Flaws[0].tip_diffraction == 0 && q.Flaws[0].n_pts == 0, "尖端衍射开关；面元数交给内核");
        Check(q.Flaws[3].type == 1 && Near(q.Flaws[3].radius, 0.001, 1e-15) && Near(q.Flaws[3].y0, 0.22, 1e-15) && Near(q.Flaws[3].x, -0.002, 1e-15) && Near(q.Flaws[3].z, 0.01, 1e-15), "气孔：半径、球心 y、x / z");
        Check(q.Ids.SequenceEqual(s.Flaws.Select(f => f.Id)) && q.Index.SequenceEqual(new[] { 0, 1, 2, 3 }) && q.Vertices.All(v => v == null), "缺陷名、下标一一对应");
        s.Flaws[1].On = false;
        s.Reverb = s.Noise = true;
        s.Wave = "L";
        s.Flaws.Add(new WeldFlaw { Id = "#5", Type = "notch", X = 5, Size = 2, Width = 0.5, Bottom = true, Y0 = 0, Y1 = 400 });
        s.Flaws.Add(new WeldFlaw { Id = "#6", Type = "polyline", Vertices = "-1,8; 0,10; 0.5,12", Y0 = 0, Y1 = 400 });
        q = s.Job("tfm");
        Check(q.Job.mode == 1 && q.Job.wave == 0 && q.Job.has_reverb == 1 && q.Job.reverb_db == -30 && q.SnrDb == 40 && q.Job.has_noise == 0, "TFM、纵波、混响；噪声 rms 等参考孔算完再填");
        Check(q.Flaws.Length == 5 && q.Index.SequenceEqual(new[] { 0, 2, 3, 4, 5 }) && q.Ids[1] == "#3 焊趾裂纹", "停用的缺陷不发，下标指回 WeldSetup.Flaws");
        UndtFlaw n = q.Flaws[3];
        Check(n.type == 4 && Near(n.x, 0.005, 1e-15) && Near(n.z_mouth, 0.01905, 1e-15) && Near(n.z_tip, 0.01705, 1e-15) && Near(n.width, 0.5e-3, 1e-18), "底面刻槽：槽口在 T、槽底在 T − 深度");
        UndtFlaw p = q.Flaws[4];
        Check(p.type == 3 && p.n_vertices == 3 && q.Vertices[4].SequenceEqual(new[] { -0.001, 0.008, 0.0, 0.01, 0.0005, 0.012 }), "折线：顶点 x, z 交错（m）");
        Check(s.Job("sscan", "rf").Job.display == 1 && s.Job("multiview_tfm").Job.mode == 2 && s.Job("beam_field").Job.mode == 3 && Near(s.Job("beam_field").Job.grid_step, 0.5e-3, 1e-18), "射频、多视图、声场（声场 0.5 mm 网格）");

        // 参考孔（审查 P0-04）：放在探头局部坐标（探头 x = y = 0），键里没有探头位置：探头怎么挪都是同一个参考
        var a = new WeldSetup { X = -30 }; var b = new WeldSetup { X = -40, Y = 50 };
        Check(a.ReferenceKey("sscan") == b.ReferenceKey("sscan") && a.ReferenceKey("sscan") != a.ReferenceKey("tfm"), "参考键只随模式、探头参数变");
        Check(a.ReferenceKey("sscan") != new WeldSetup { Freq = 5 }.ReferenceKey("sscan") && a.ReferenceKey("sscan") != new WeldSetup { Wave = "L" }.ReferenceKey("sscan")
            && a.ReferenceKey("sscan") != new WeldSetup { Material = 2 }.ReferenceKey("sscan"), "频率、波型、材料变了参考也变");
        Check(a.ReferenceKey("sscan") == new WeldSetup { Noise = true, SnrDb = 20, Backwall = false, Speckle = 3, Roughness = 50 }.ReferenceKey("sscan"), "噪声、底面、散斑、粗糙度不改参考孔");
        UndtRequest r = a.ReferenceJob("tfm");
        double d = Math.Min(a.Focus, 0.8 * a.T), hx = a.ExitX(60, 0) + d * Math.Tan(Math.PI / 3);
        Check(r.Flaws.Length == 1 && r.Flaws[0].type == 0 && Near(r.Flaws[0].radius, 1e-3, 1e-18) && Near(r.Flaws[0].x, hx / 1e3, 1e-15) && Near(r.Flaws[0].z, d / 1e3, 1e-15), "参考作业：一个 Φ2 横通孔，在局部 60° 声线上：" + r.Flaws[0].x);
        Check(r.Job.probe.x_center == 0 && r.Job.probe.y == 0 && r.Flaws[0].y0 <= 0 && r.Flaws[0].y1 >= 0, "参考作业：探头在原点、孔在截面里");
        Check(r.Job.all_modes == 0 && r.Job.backwall == 0 && r.Job.has_reverb == 0 && r.Job.has_noise == 0 && r.Speckle == "none" && r.Job.roughness == 0 && r.Job.ascan_angle == 60, "参考作业：纯单波型、无底面、混响、噪声、散斑、粗糙度");
        Check(Near(r.Job.grid_x0 * 1e3, hx - 3, 1e-9) && Near(r.Job.grid_x1 * 1e3, hx + 3, 1e-9) && Near(r.Job.grid_z0 * 1e3, d - 3, 1e-9) && Near(r.Job.grid_z1 * 1e3, d + 3, 1e-9)
            && Near(r.Job.grid_step, 0.25e-3, 1e-18), "参考作业：网格只取孔周 ±3 mm");
        var c = new WeldSetup { A0 = 30, A1 = 50, Focus = 2 };
        r = c.ReferenceJob("sscan");
        Check(Near(r.Job.ascan_angle, 50, 1e-5) && r.Job.ascan_angle < 50 && Near(r.Flaws[0].z, 2e-3, 1e-15) && r.Job.grid_z0 == 0, "60° 不在扇区里时夹到 50°（离边 1e-6°）；孔浅时网格不出上表面");
        // 内核实际扫到的最后一个角是 arange(A0, A1 + 步长/2, 步长) 的末项：30 ~ 50.3、步长 1 只扫到 50（原来夹到 50.3，在扇区外）；59.5 ~ 60.2、步长 0.4 扫到 60.3，60° 在里面
        double a50 = new WeldSetup { A0 = 30, A1 = 50.3 }.ReferenceJob("sscan").Job.ascan_angle;
        Check(Near(a50, 50, 1e-5) && a50 < 50 && new WeldSetup { A0 = 59.5, A1 = 60.2, AStep = 0.4 }.ReferenceJob("sscan").Job.ascan_angle == 60, "参考声线夹进内核实际扫的角度：" + a50);
        // 窄扇扫 + 粗步长：孔心（标定声线上）是网格点，网格包住它
        foreach (double st in new[] { 2.0, 0.7, 5.0 })
        {
            r = new WeldSetup { A0 = 59.8, A1 = 60.2, AStep = 0.1, AutoGrid = false, GridStep = st }.ReferenceJob("sscan");
            double fx = (r.Flaws[0].x - r.Job.grid_x0) / r.Job.grid_step, fz = (r.Flaws[0].z - r.Job.grid_z0) / r.Job.grid_step;
            Check(Near(fx, Math.Round(fx), 1e-6) && Near(fz, Math.Round(fz), 1e-6) && fx > 1 - 1e-6 && r.Job.grid_x1 >= r.Flaws[0].x + 1e-6 && r.Job.grid_z0 >= 0 && r.Job.grid_z1 > r.Flaws[0].z,
                "步长 " + st + " mm：孔心在参考网格节点上：" + fx + ", " + fz);
        }
    }

    // Check() / 导入的严格校验（审查 P0-08）
    static void Validation()
    {
        var s = new WeldSetup { Elements = 0 };
        Check(s.Check() != null && s.Check().Contains("阵元数"), "阵元数 0 要报错：" + s.Check());
        s = new WeldSetup { Elements = 16, WedgeAngle = 36, WedgeHeight = 2 };   // 审查里的例子：最深的阵元中心在 z = +1.31 mm
        Check(s.Check() != null && s.Check().Contains("伸进钢板"), "阵元穿进钢板要报错：" + s.Check());
        double a = 36 * Math.PI / 180, edge = -15 + (7.5 * 0.75 + 0.65 / 2) * Math.Sin(a);
        Check(new WeldSetup().Validate() == null && edge < 0, "默认探头的阵元端点都在楔块里：" + edge);
        s = new WeldSetup { WedgeHeight = 7.5 * 0.75 * Math.Sin(a) + 0.1 };   // 中心在楔块里、端点伸进钢板：要按端点判
        Check(s.Check() != null && s.Check().Contains("伸进钢板"), "阵元中心在楔块里但端点伸进钢板也要报错：" + s.Check());
        s = new WeldSetup { T = double.NaN };
        Check(s.Check() != null && s.Check().StartsWith("T "), "NaN 要报错并指出字段：" + s.Check());
        s = new WeldSetup { Focus = double.PositiveInfinity };
        Check(s.Check() != null && s.Check().Contains("Focus"), "无穷大要报错：" + s.Check());
        s = new WeldSetup();
        s.Flaws[2].Z = double.NaN;
        Check(s.Check() != null && s.Check().StartsWith("#3 焊趾裂纹：Z"), "缺陷字段 NaN 要报错：" + s.Check());
        s = new WeldSetup { Length = 0 };
        Check(s.Check() != null && s.Check().StartsWith("#4 气孔") && s.Check().Contains("阵元长度"), "有气孔时阵元长度 0 要报错：" + s.Check());
        s.Flaws[3].On = false;
        Check(s.Check() == null, "气孔停用后阵元长度 0 可以（线状缺陷纯 2D）");
        s = new WeldSetup();
        s.Flaws.Add(new WeldFlaw { Id = "#5", Type = "polyline", Vertices = "1,2; x" });
        Check(s.Check() != null && s.Check().StartsWith("#5"), "折线顶点写错要报错：" + s.Check());
        s.Flaws[4].Vertices = "NaN,1; 2,3";
        Check(s.Check() != null && s.Check().Contains("NaN"), "折线顶点 NaN 要报错：" + s.Check());
        Check(new WeldSetup { A0 = 70, A1 = 40 }.Check() != null, "起始角大于终止角要报错");
        Check(new WeldSetup { Pitch = 0, ElemWidth = 0 }.Check() != null && new WeldSetup { AStep = 0 }.Check() != null, "间距、步长为 0 要报错");
        Check(new WeldSetup { Piece = "pipe" }.Validate().Contains("Piece") && new WeldSetup { WedgeShape = 4 }.Validate().Contains("WedgeShape") && new WeldSetup { WedgeMat = -1 }.Validate().Contains("WedgeMat"), "工件类型、楔块外形 / 材料超出范围");
        Check(new WeldSetup { D = double.NaN }.Validate().StartsWith("D ") && new WeldSetup { GridStep = double.PositiveInfinity }.Validate().StartsWith("GridStep "), "新加的数值字段也查 NaN / 无穷大");
        Check(new WeldSetup { WedgeFront = -1 }.Check() != null && new WeldSetup { Piece = "forging", T = 400, Y = 0, D = 10 }.Check().Contains("外径"), "端距不能为负、锻件外径 20 ~ 1200");

        // 缺陷伸出工件（内核按无限大平板算，板外缺陷会在图上出板内的假指示）：按整个缺陷的几何查 [0, T]
        foreach (string k in WeldSetup.PieceKeys) Check(WeldSetup.New(k).Check() == null, "示例工程 " + k + " 的缺陷都在工件里：" + WeldSetup.New(k).Check());
        s = new WeldSetup { T = 10 };   // 板减薄：#1 未熔合（z 12.6 附近）出了底面
        Problem pb = s.Diagnose();
        Check(pb != null && pb.Stage == WeldSetup.StageFlaws && pb.Flaw == 0 && pb.Text.StartsWith("#1 未熔合：伸出工件") && pb.Text.Contains("板厚 10"), "板减薄后板外缺陷报错、指回那条缺陷：" + (pb == null ? "null" : pb.Text));
        Func<WeldFlaw, string> one = f => { var w = new WeldSetup(); w.Flaws.Clear(); f.Id = "#9"; f.Y0 = 100; f.Y1 = 200; w.Flaws.Add(f); return w.Check(); };
        Check(one(new WeldFlaw { Type = "sdh", X = 0, Z = 1, Size = 1.5 }) != null && one(new WeldFlaw { Type = "sdh", X = 0, Z = 1.5, Size = 1.5 }) == null, "横通孔：z − r < 0 报错，贴着上表面可以");
        Check(one(new WeldFlaw { Type = "pore", X = 0, Z = 18.5, Size = 1, Y0 = 150 }) != null && one(new WeldFlaw { Type = "pore", X = 0, Z = 18, Size = 1 }) == null, "气孔：按球半径查底面");
        Check(one(new WeldFlaw { Type = "crack", X = 0, Z = 18, Size = 4, Angle = 90 }) != null && one(new WeldFlaw { Type = "crack", X = 0, Z = 18, Size = 4, Angle = 0 }) == null, "裂纹：两个端点都要在板内");
        Check(one(new WeldFlaw { Type = "polyline", Vertices = "0,5; 1,-0.5; 2,3" }) != null && one(new WeldFlaw { Type = "polyline", Vertices = "0,5; 1,0; 2,3" }) == null, "折线：每个顶点都查");
        Check(one(new WeldFlaw { Type = "fbh", X = 0, Z = 2, Size = 6, Angle = 90, Y0 = 150 }) != null && one(new WeldFlaw { Type = "fbh", X = 0, Z = 2, Size = 6, Angle = 0, Y0 = 150 }) == null, "平底孔：按整个圆盘（不按探头截面切）");
        Check(one(new WeldFlaw { Type = "notch", X = 0, Size = 3, Bottom = true }) == null && one(new WeldFlaw { Type = "notch", X = 0, Size = 3 }) == null, "刻槽口在上表面 / 底面，深度小于板厚就在板内");
        s = new WeldSetup { T = 10 };
        s.Flaws[0].On = s.Flaws[1].On = s.Flaws[2].On = s.Flaws[3].On = false;
        Check(s.Check() == null, "关掉的缺陷不查");
    }

    // 模型树要的：Diagnose 把问题指回该去改的节点（原因和 Check 一字不差）；缺陷的新增 / 复制 / 换类型：编号接着最大的、默认尺寸、沿焊缝范围、自动起的名字跟着类型改
    static void Edits()
    {
        Func<WeldSetup, string> where = x => { Problem p = x.Diagnose(); return p == null ? "-" : p.Stage + "/" + p.Flaw; };
        Check(where(new WeldSetup()) == "-", "默认没问题");
        Check(where(new WeldSetup { Land = 30 }) == WeldSetup.StagePiece + "/-1" && where(new WeldSetup { ElemWidth = 1 }) == WeldSetup.StageProbe + "/-1"
            && where(new WeldSetup { WedgeHeight = 2 }) == WeldSetup.StageProbe + "/-1" && where(new WeldSetup { A0 = 70, A1 = 40 }) == WeldSetup.StageProbe + "/-1"
            && where(new WeldSetup { AutoGrid = false, GridStep = 0.01 }) == WeldSetup.StageArea + "/-1", "问题指回节点：钝边 → 工件；阵元宽度、阵元伸进钢板、扇扫角度 → 探头；网格步长 → 成像范围");
        var len = new WeldSetup { Length = 0 };
        Check(where(len) == WeldSetup.StageFlaws + "/3" && len.Check() == len.Diagnose().Text && len.Check().StartsWith("#4 气孔"), "点状缺陷要阵元长度 > 0：指回 #4 气孔，原因和 Check 一样：" + len.Check());
        len.Flaws[3].On = false;
        Check(where(len) == "-", "气孔关掉就没问题了");

        var a = new WeldSetup();
        WeldFlaw pore = a.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "pore"));
        Check(pore.Id == "#5 气孔" && pore.Type == "pore" && pore.X == 0 && pore.Z == Math.Round(a.T / 2, 1) && pore.Size == 1 && pore.Y0 == a.Y && pore.InSection(a.Y) && a.Flaws.Last() == pore,
            "新增气孔：#5，在探头截面上");
        WeldFlaw crack = a.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "crack"));
        Check(crack.Id == "#6 裂纹" && crack.Size == 3 && crack.Angle == 90 && crack.Y0 == a.Y - 20 && crack.Y1 == a.Y + 20, "新增裂纹：沿焊缝以探头 y 为中心 ±20 mm");
        WeldFlaw copy = a.CopyFlaw(0);
        Check(copy.Id == "#7 未熔合" && copy.Type == "crack" && copy.X == a.Flaws[0].X && copy.Angle == 120 && !ReferenceEquals(copy, a.Flaws[0]) && a.Flaws.Count == 7, "复制 #1：#7 未熔合，参数一样");
        a.Retype(crack, Array.IndexOf(WeldFlaw.Kinds, "fbh"));
        Check(crack.Type == "fbh" && crack.Id == "#6 平底孔" && crack.Y0 == a.Y && crack.Size == 3 && crack.Angle == 0, "裂纹 → 平底孔：名字跟着改，中心取原范围中点");
        a.Retype(crack, Array.IndexOf(WeldFlaw.Kinds, "notch"));
        Check(crack.Type == "notch" && crack.Id == "#6 开口刻槽" && crack.Y0 == a.Y - 20 && crack.Y1 == a.Y + 20 && crack.Size == 2, "平底孔 → 刻槽：沿焊缝中心 ±20 mm");
        a.Retype(a.Flaws[0], Array.IndexOf(WeldFlaw.Kinds, "sdh"));
        Check(a.Flaws[0].Id == "#1 未熔合" && a.Flaws[0].Type == "sdh" && a.Flaws[0].Size == 1 && a.Flaws[0].Y0 == 180 && a.Flaws[0].Y1 == 260, "用户起的名字不动；线状 → 线状沿焊缝范围不动");
        Check(a.Check() == null, "改完仍合理：" + a.Check());
        var f = WeldSetup.New("forging");
        WeldFlaw sdh = f.AddFlaw(0);
        Check(sdh.Y0 == -20 && sdh.Y1 == 20 && f.Check() == null, "锻件（探头在圆心 y = 0）新增横通孔：沿长度 −20 ~ 20：" + sdh.Y0 + " ~ " + sdh.Y1);
    }

    static void Config()
    {
        string path = Path.Combine(Path.GetTempPath(), "undt_sim_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        try
        {
            var s = new WeldSetup { T = 25, Material = 2, AllModes = false, X = -40, Wave = "L", FusionMask = WeldSetup.CornerT, SingleView = 9 };
            s.Flaws.Add(new WeldFlaw { Id = "#5 折线", Type = "polyline", Vertices = "0,5; 1,7; 0.5,9", Tip = true, Y0 = 10, Y1 = 20 });
            s.Flaws[0].On = false;
            s.Save(path);
            WeldSetup t = WeldSetup.Load(path);
            Check(UndtJson.Write(t) == UndtJson.Write(s) && t.Wave == "L", "焊缝配置存了再读应一样");
            Check(t.Job("multiview_tfm").Job.view_mask == 1u << 9 && t.FusionViews == WeldSetup.CornerT, "配置恢复单看和融合选择");
            Check(!File.ReadAllText(path).Contains("ToeX"), "算出来的量（焊趾等）不存进配置");
            var n = new WeldSetup { HasWedge = false, WedgeShape = 2, WedgeMat = 1, WedgeFront = 6, AutoGrid = false, GridStep = 0.5, BlockW = 300 };
            n.ApplyPiece("forging");
            n.D = 600;
            n.Save(path);
            t = WeldSetup.Load(path);
            Check(UndtJson.Write(t) == UndtJson.Write(n) && t.Piece == "forging" && !t.HasWedge && t.WedgeShape == 2 && t.WedgeMat == 1 && !t.AutoGrid && t.Flaws[0].Type == "fbh", "新字段（工件类型、接触式、楔块外形 / 材料、成像范围、平底孔）存了再读一样");
            File.WriteAllText(path, "{\"T\": 30}");
            t = WeldSetup.Load(path);
            Check(t.FusionMask == 0 && t.SingleView == -1 && t.ViewSummary == "融合 (4)", "旧文件沿用四方向默认融合");
            Check(t.T == 30 && t.Flaws.Count == 4 && t.Elements == 16 && t.Wave == "T" && t.Length == 10, "配置里没有的字段用默认值");
            // 旧版程序（HEAD 84a324c 的 WeldSetup.Save）存的完整文件：新字段全取默认 —— 对接焊缝、有楔块、切角块、Rexolite、自动成像范围
            string legacy = Path.Combine(Root, "app", "tests", "data", "weld_legacy.utweld");
            WeldSetup old = WeldSetup.Load(legacy);
            Check(old.Piece == "weld" && old.HasWedge && old.WedgeShape == 0 && old.WedgeMat == 0 && old.AutoGrid && old.WedgeFront == 4 && old.WedgeBack == 3, "旧 .utweld：新字段取默认");
            Check(old.X == -35 && old.FusionMask == WeldSetup.CornerT && !old.Flaws[0].On && old.Flaws.Count == 4 && old.Check() == null && old.ClampX(old.X) == old.X, "旧 .utweld：原有字段照读、仍然合理、探头位置不用夹：" + old.Check());
            Check(old.Job("sscan").Job.has_wedge == 1 && old.Job("sscan").Wedge == "rexolite" && old.Area.SequenceEqual(new WeldSetup().Area), "旧 .utweld：作业和以前一样（楔块、材料、网格）");
            // 工程文件：新存 .undt，旧 .utweld 照样打开；TryLoad 不抛异常，读不了给原因
            WeldSetup opened;
            Check(WeldSetup.Ext == ".undt" && WeldSetup.LegacyExt == ".utweld" && WeldSetup.TryLoad(legacy, out opened) == null && opened.X == -35, "旧 .utweld 用 TryLoad 打开");
            Check(WeldSetup.TryLoad(Path.Combine(Root, "没有这个文件.undt"), out opened) != null && opened == null, "打不开的文件：给原因、不给工程");
            Check(UndtJson.Write(WeldSetup.New("weld")) == UndtJson.Write(new WeldSetup()) && WeldSetup.New("plate").Piece == "plate" && WeldSetup.New("forging").PieceName == "圆柱锻件", "新建三种工件的默认工程");
            // 结构上不成立的拒收，原因指出字段（界面上保留原配置）
            var bad = new Dictionary<string, string>
            {
                { "{\"FusionMask\": 2097152}", "多视图" }, { "{\"SingleView\": 21}", "多视图" },
                { "{\"Elements\": 0}", "阵元数" }, { "{\"T\": \"NaN\"}", "" }, { "{\"Focus\": 1e400}", "" }, { "{\"Wave\": \"X\"}", "Wave" },
                { "{\"WedgeHeight\": 2}", "伸进钢板" }, { "{\"Flaws\": [{\"Type\": \"pore\", \"X\": \"Infinity\"}]}", "" }, { "乱写的", "" },
                { "{\"Piece\": \"pipe\"}", "Piece" }, { "{\"WedgeShape\": 9}", "WedgeShape" }, { "{\"Flaws\": [{\"Type\": \"hole\"}]}", "" },
            };
            foreach (var kv in bad)
            {
                File.WriteAllText(path, kv.Key);
                try { WeldSetup.Load(path); Check(false, "坏配置应拒收：" + kv.Key); }
                catch (InvalidDataException ex) { Check(ex.Message.Contains(kv.Value), "拒收原因要指出 " + kv.Value + "：" + ex.Message); }
            }
        }
        finally { File.Delete(path); }
    }

    // 多边形空腔（内核 UNDT_FLAW_POLYGON = 7）：顶点解析（末点照抄首点去掉、少于 3 个 / 相邻重合 / 出了板厚报错）、作业里的类型和顶点（m）、
    // 新增 / 换类型给的默认顶点、工程文件存了再读一样、外部手写的（小写键）也能打开；有 dll 时实算：截面内、图上比没有它时强
    static void Polygons()
    {
        string e;
        var s = new WeldSetup();
        var p = new WeldFlaw { Id = "#5 空腔", Type = "polygon", Vertices = "9,11; 13,11; 13,12.5; 10.5,12.5; 10.5,15; 9,15; 9,11", Y0 = 200, Y1 = 240 };   // L 形（凹），末点照抄首点
        s.Flaws.Add(p);
        Check(p.Polyline(out e).Length == 6 && p.Closed && p.Outline(s.T, 220).Length == 6 && p.KindName == "多边形空腔" && s.Check() == null, "多边形：末点照抄首点的去掉，6 个顶点、闭合：" + s.Check());
        UndtRequest q = s.Job("tfm");
        Check(q.Flaws[4].type == 7 && q.Flaws[4].n_vertices == 6 && q.Vertices[4].Length == 12 && q.Vertices[4].Take(4).SequenceEqual(new[] { 0.009, 0.011, 0.013, 0.011 }) && Near(q.Flaws[4].y1, 0.24, 1e-15),
            "作业：类型 7，顶点 x, z 交错（m），沿焊缝范围");
        Func<string, string> check = vs => { p.Vertices = vs; Problem pr = s.Diagnose(); return pr == null ? null : pr.Stage + "/" + pr.Flaw + " " + pr.Text; };
        Check(check("9,11; 13,11") == WeldSetup.StageFlaws + "/4 #5 空腔：至少三个顶点", "两个顶点不够：指回 #5：" + check("9,11; 13,11"));
        Check(check("9,11; 13,11; 9,11") == WeldSetup.StageFlaws + "/4 #5 空腔：至少三个顶点", "去掉照抄的首点后只剩两个也不够");
        Check(check("9,11; 13,11; 13,11; 9,15") == WeldSetup.StageFlaws + "/4 #5 空腔：相邻顶点不能重合", "相邻重合（零长边，内核法向是 NaN）要报错");
        Check(check("9,-0.5; 13,11; 9,15") != null && check("9,11; 13,11; 9,19.1").Contains("伸出工件了（z 11 ~ 19.1 mm，板厚 19.05 mm）"), "顶点出了上表面 / 底面要报错：" + check("9,11; 13,11; 9,19.1"));
        Check(check("9,0; 13,11; 9,19.05") == null && check("9,11;13,11;9,15") == null && check("9，11；13，11；9，15") == null, "贴着上表面 / 底面可以；分隔符不带空格、全角都认");
        Check(check("9,11\r\n13,11\n9,15") == null && check("9,11;\r\n 13,11; \r\n9,15\r\n") == null && p.Polyline(out e).Length == 3 && check("9,11\r\n13,11\r\nx") != null,
            "顶点框是多行的：换行也是分隔符，分号后面换行、只剩空格的段、末尾空行都跳过；写错照样报错");
        // 自相交（「8」字：内核按有向面积定内外，绕错了出假回波）、顶点落在不相邻的边上、面积为 0 都拦；简单的凸 / 凹多边形照算
        string bow = check("9,11; 13,15; 13,11; 9,15");
        Check(bow != null && bow.StartsWith(WeldSetup.StageFlaws + "/4 #5 空腔：顶点 1–2 的边和顶点 3–4 的边相交"), "「8」字自相交要报错、指回 #5：" + bow);
        Check(check("9,11; 13,11; 11,11; 11,15").Contains("的边相交") && check("9,11; 11,11; 13,11").EndsWith("顶点都在一条线上，围不成面积"),
            "顶点落在不相邻的边上、全在一条线上要报错：" + check("9,11; 13,11; 11,11; 11,15") + " / " + check("9,11; 11,11; 13,11"));
        Check(check("9,11; 13,11; 13,15; 11,13; 9,15") == null && check("9,15; 9,11; 13,11; 13,15") == null && check("9,11; 13,11; 11,15") == null,
            "凹五边形、顺时针四边形、三角形照算");
        Check(WeldFlaw.PolygonFault(new[] { new[] { 0.0, 0 }, new[] { 4.0, 0 }, new[] { 4.0, 2 }, new[] { 2.0, 0 }, new[] { 0.0, 2 } }) != null, "顶点碰到不相邻的边（2,0 在 0–4 那条边上）也算自相交");
        p.On = false;
        Check(check("9,11") == null, "关掉的多边形不查");

        var a = new WeldSetup();
        WeldFlaw g = a.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "polygon"));
        double[][] gv = g.Polyline(out e);
        Func<WeldFlaw, bool> around = x => x.Polyline(out e).All(pt => Math.Abs(pt[0] - x.X) <= 1.51 && Math.Abs(pt[1] - x.Z) <= 1.41);   // 顶点取整到 0.01 mm
        Check(g.Id == "#5 多边形空腔" && gv != null && gv.Length == 5 && around(g) && g.Y0 == a.Y - 20 && g.Y1 == a.Y + 20 && a.Check() == null,
            "新增多边形空腔：(0, T/2) 周围的五边形，沿焊缝探头 y ± 20：" + g.Vertices);
        WeldFlaw c = a.Flaws[0];
        a.Retype(c, Array.IndexOf(WeldFlaw.Kinds, "polygon"));
        Check(c.Type == "polygon" && c.Id == "#1 未熔合" && around(c) && a.Check() == null, "裂纹 → 多边形：在原来的中心周围给五边形：" + c.Vertices);
        WeldFlaw line = a.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "polyline"));
        line.Vertices = "0,5; 1,7; 0.5,9";
        a.Retype(line, Array.IndexOf(WeldFlaw.Kinds, "polygon"));
        Check(line.Vertices == "0,5; 1,7; 0.5,9" && line.Id == "#6 多边形空腔", "折线（3 个顶点）→ 多边形：顶点沿用，自动起的名字跟着改");
        a.Retype(line, Array.IndexOf(WeldFlaw.Kinds, "polyline"));
        Check(line.Vertices == "0,5; 1,7; 0.5,9" && line.Type == "polyline", "多边形 → 折线：顶点沿用");
        line.Vertices = "0,5; 1,7";
        a.Retype(line, Array.IndexOf(WeldFlaw.Kinds, "polygon"));
        Check(line.Polyline(out e) != null && line.Polyline(out e).Length == 5, "两点的折线 → 多边形：围不成，换成默认五边形");

        string path = Path.Combine(Path.GetTempPath(), "undt_poly_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        try
        {
            p.On = true;
            p.Vertices = "9,11; 13,11; 13,12.5; 10.5,12.5; 10.5,15; 9,15";
            s.Save(path);
            WeldSetup t = WeldSetup.Load(path);
            Check(UndtJson.Write(t) == UndtJson.Write(s) && t.Flaws[4].Type == "polygon" && t.Check() == null, "带多边形的工程存了再读一样");
            File.WriteAllText(path, "{\"piece\": \"plate\", \"t\": 25, \"flaws\": [{\"id\": \"#1 空腔\", \"type\": \"polygon\", \"vertices\": \"-2,10; 2,10; 0,13\", \"y0\": 0, \"y1\": 400}]}");
            t = WeldSetup.Load(path);
            Check(t.Piece == "plate" && t.T == 25 && t.Flaws.Count == 1 && t.Flaws[0].Type == "polygon" && t.Flaws[0].Y1 == 400 && t.Check() == null && t.Job("tfm").Flaws[0].type == 7,
                "外部手写的工程（小写键、type: polygon）能打开、能算：" + t.Check());
        }
        finally { File.Delete(path); }

        if (UndtEngine.Check() != null) { Console.WriteLine("SKIP 多边形实算：没有 dll"); return; }
        var eng = new UndtEngine();
        try
        {
            var b = WeldSetup.NewBlank("weld");
            b.Speckle = 0;
            b.Backwall = false;
            UndtResult none = eng.Compute(b.Job("tfm"));
            b.Flaws.Add(new WeldFlaw { Id = "#1 空腔", Type = "polygon", Vertices = p.Vertices, Y0 = b.Y - 20, Y1 = b.Y + 20 });
            UndtResult with = eng.Compute(b.Job("tfm"));
            Func<UndtResult, double> near = r => Enumerable.Range(0, r.NX * r.NZ).Where(i => { double x = (r.X0 + i % r.NX * r.DX) * 1e3, z = (r.Z0 + i / r.NX * r.DZ) * 1e3; return x >= 7.5 && x <= 14.5 && z >= 9.5 && z <= 16.5; })
                .Select(i => (double)r.Image[i]).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
            Check(none.Ok && with.Ok && with.FlawsInSection.SequenceEqual(new[] { "#1 空腔" }), "多边形实算：截面内：" + with.Error);
            if (none.Ok && with.Ok)
            {
                // 没有缺陷、关了底面和散斑的 TFM 全是 0：比的是「空腔周围有没有东西、够不够强」。全图峰值不一定落在轮廓上
                // （实测在 x 10、z 17.5，轮廓下沿 15 以下：推测是空腔和底面之间的角反射，全波型的 FMC 照算经底面的声路）
                double gain = 20 * Math.Log10(near(with) / Math.Max(1e-30, near(none))), rel = 20 * Math.Log10(near(with) / with.PeakValue);
                Console.WriteLine("多边形空腔 TFM：空腔周围比没有它时强 " + gain.ToString("F1") + " dB，比全图峰值低 " + (-rel).ToString("F1") + " dB（全图峰值 x " + (with.PeakX * 1e3).ToString("F2") + "、z " + (with.PeakZ * 1e3).ToString("F2") + " mm）");
                Check(gain > 20 && rel > -6, "多边形空腔在 TFM 图上出现在它的位置（比没有它时强 20 dB 以上，和全图峰值差不到 6 dB）：" + gain.ToString("F1") + " / " + rel.ToString("F1") + " dB");
            }
        }
        finally { eng.Dispose(); }

        // #17 Dispose 等不到 io 锁（内核迟迟不按取消返回，这里把等待改成 0 模拟）：那一帧返回、出 io 锁前由算的人放掉 ctx 和取消标志，不漏
        var e2 = new UndtEngine();
        int wait = UndtEngine.DisposeWaitMs;
        try
        {
            var big = WeldSetup.NewBlank("weld");
            big.Elements = 64;
            UndtRequest heavy = big.Job("multiview_tfm");
            UndtJob hj = heavy.Job;
            hj.grid_step = 0.1e-3;                            // 细网格：这一帧在内核里待得够久
            heavy.Job = hj;
            e2.Compute(big.Job("tfm"));                       // 先建好 ctx（之后那帧就在内核里）
            var inside = new System.Threading.ManualResetEventSlim();
            e2.Post(() => { inside.Set(); e2.Compute(heavy); });
            inside.Wait(5000);
            System.Threading.Thread.Sleep(20);
            UndtEngine.DisposeWaitMs = 0;
            e2.Dispose();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!e2.Released && sw.ElapsedMilliseconds < 20000) System.Threading.Thread.Sleep(10);
            Console.WriteLine("Dispose 等不到 io 锁：由 " + (e2.ReleasedBy ?? "没人") + " 放，" + sw.ElapsedMilliseconds + " ms");
            Check(e2.Released && e2.ReleasedBy == "worker", "Dispose 等不到 io 锁：在算的那帧返回后自己放 ctx、取消标志（" + e2.ReleasedBy + "）");
        }
        finally { UndtEngine.DisposeWaitMs = wait; }
    }

    // 空白工程（启动页、文件 ▾ → 新建）：和示例工程一样的工件、探头和其余参数，只是没有缺陷；参数合理，直接能算
    static void Blanks()
    {
        foreach (string k in WeldSetup.PieceKeys)
        {
            WeldSetup b = WeldSetup.NewBlank(k), e = WeldSetup.New(k);
            Check(e.Flaws.Count > 0 && e.Speckle == 2, "示例工程 " + k + " 带演示缺陷、「中」档散斑");
            e.Flaws.Clear();
            e.Speckle = 0;
            Check(b.Flaws.Count == 0 && b.Piece == k && b.Check() == null && UndtJson.Write(b) == UndtJson.Write(e), "空白工程 " + k + "：同示例，只是没有缺陷、没有散斑：" + b.Check());
        }
    }

    // 原始 FMC 按（发, 收, 时刻）行优先取一道（同 Python simulate_fmc 的形状 (N_tx, N_rx, n_t)）；越界、没有 FMC 给 null；多视图在内存里重合时 FMC 共用一份不拷
    static void FmcTraces()
    {
        var r = new UndtResult { Fmc = Enumerable.Range(0, 2 * 2 * 3).Select(i => (float)i).ToArray(), FmcEl = 2, FmcNt = 3, Views = new float[0][] };
        Check(r.FmcTrace(1, 0).SequenceEqual(new float[] { 6, 7, 8 }) && r.FmcTrace(0, 1).SequenceEqual(new float[] { 3, 4, 5 }), "FmcTrace：(发, 收) 行优先");
        Check(r.FmcTrace(2, 0) == null && r.FmcTrace(0, -1) == null && new UndtResult().FmcTrace(0, 0) == null, "FmcTrace：越界、没有 FMC 给 null");
        Check(ReferenceEquals(r.Fuse(0).Fmc, r.Fmc), "Fuse 换图不拷 FMC");
    }

    // CTFM（离线）：发射次数、按发射取道、作业只给 TFM / 多视图带分组、参考孔按同样的发法、旧工程没这两个键 = 单阵元
    static void Ctfm()
    {
        Check(CalibSession.Shots(128, 32, 1) == 97 && CalibSession.Shots(16, 4, 2) == 7 && CalibSession.Shots(16, 1, 1) == 16
            && CalibSession.Shots(16, 32, 1) == 0 && CalibSession.Shots(128, 65, 1) == 0 && CalibSession.Shots(16, 4, 0) == 0,
            "CTFM 发射次数 (N − 一组) / 间隔 + 1：128 阵元 32 / 1 = 97（用户采集软件真机那次），一组比探头多、超过 64、间隔 0 给 0");
        var r = new UndtResult { Fmc = Enumerable.Range(0, 3 * 4 * 2).Select(i => (float)i).ToArray(), FmcEl = 4, FmcNt = 2, FmcTx = 3, TxCount = 2, TxStep = 1, Views = new float[0][] };
        Check(r.FmcTrace(2, 3).SequenceEqual(new float[] { 22, 23 }) && r.FmcTrace(3, 0) == null && r.FmcTrace(0, 4) == null, "CTFM 原始 FMC：按（第几次发射, 收）取道，发射次数之外给 null");
        var s = WeldSetup.New("weld");
        s.TxCount = 32; s.TxStep = 1;
        Check(s.Check() != null && s.Check().Contains("CTFM"), "CTFM 一组 32 个比 16 阵元多：参数不合理、标红：" + s.Check());
        s.TxCount = 8; s.TxStep = 2;
        UndtRequest t = s.Job("tfm"), m = s.Job("multiview_tfm"), ss = s.Job("sscan");
        Check(s.Check() == null && t.Ctfm && t.TxCount == 8 && t.TxStep == 2 && m.Ctfm && !ss.Ctfm, "CTFM 只给 TFM、多视图（S 扫照旧按聚焦法则）");
        string k1 = s.ReferenceKey("tfm");
        s.TxCount = 1; s.TxStep = 1;
        Check(k1 != s.ReferenceKey("tfm") && k1.EndsWith("tx 8/2"), "参考孔按同样的发法算：发法进参考值的缓存键");
        string json = UndtJson.Write(WeldSetup.New("weld"));
        Check(json.Contains("\"TxCount\":1") && !json.Contains("Ctfm"), "工程文件存发法（TxCount / TxStep），不存算出来的属性");
        var old = UndtJson.Read<WeldSetup>(json.Replace("\"TxCount\":1,", "").Replace("\"TxStep\":1,", ""));
        Check(old.TxCount == 1 && old.TxStep == 1 && !old.Ctfm, "旧工程没有发法的键：单阵元全矩阵，结果不变");
    }

    // 向导的数据目录（离线）：作废 / 重采换下来的一组文件挪进 superseded\（不删），SHA256SUMS.txt 只列清单引用的；记住的设置合进去写、只改给的键
    static void Archive()
    {
        string dir = Path.Combine(Path.GetTempPath(), "undt_archive_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var S = new CalibSession { Dir = dir };
            Func<string, Dictionary<string, object>> grab = name =>
            {
                File.WriteAllBytes(Path.Combine(dir, name + ".npy"), Encoding.UTF8.GetBytes(name));
                File.WriteAllText(Path.Combine(dir, name + ".txt"), "head " + name);
                return new Dictionary<string, object> { { "records", new object[] { new Dictionary<string, object> { { "path", name + ".npy" } } } } };
            };
            S.Add(grab("g_b1_000"), new CalAcq { Group = "g", Purpose = "hole" }, "s", CalibSession.RefMat);
            S.Add(grab("g_b2_000"), new CalAcq { Group = "g", Purpose = "hole" }, "s", CalibSession.RefMat);   // 重采：替换
            string sup = Path.Combine(dir, CalibSession.Superseded);
            Check(File.Exists(Path.Combine(sup, "g_b1_000.npy")) && File.Exists(Path.Combine(sup, "g_b1_000.txt")) && !File.Exists(Path.Combine(dir, "g_b1_000.npy"))
                && File.Exists(Path.Combine(dir, "g_b2_000.npy")) && S.Records.Count == 1, "重采换下来的批次挪进 superseded\\（.npy + .txt），新批次留在数据目录、清单只引用它");
            File.WriteAllText(Path.Combine(dir, "x.undtcal.json"), "{}");
            S.WriteChecksums(new[] { Path.Combine(dir, "x.undtcal.json"), null });
            string[] sums = File.ReadAllLines(Path.Combine(dir, "SHA256SUMS.txt"));
            Check(sums.Length == 3 && sums.Any(l => l == CalibSession.Sha256File(Path.Combine(dir, "g_b2_000.npy")) + "  g_b2_000.npy") && sums.Any(l => l.EndsWith("  x.undtcal.json")) && !sums.Any(l => l.Contains("b1")),
                "SHA256SUMS.txt：清单引用的记录（.npy + .txt）+ 给的 json，sha256sum 格式，不含 superseded：" + string.Join(" | ", sums));
        }
        finally { Directory.Delete(dir, true); }
        string keep = WizardPrefs.FilePath;
        WizardPrefs.FilePath = Path.Combine(Path.GetTempPath(), "undt_prefs_" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            WizardPrefs.Save(new Dictionary<string, string> { { "n_el", "128" }, { "data_dir", "F:\\标定数据" } });
            WizardPrefs.Save(new Dictionary<string, string> { { "n_el", "64" } });
            Dictionary<string, string> p = WizardPrefs.Load();
            Check(p["n_el"] == "64" && p["data_dir"] == "F:\\标定数据", "向导设置合进去写：只改给的键，别的（数据文件夹）留着");
        }
        finally { if (File.Exists(WizardPrefs.FilePath)) File.Delete(WizardPrefs.FilePath); WizardPrefs.FilePath = keep; }
    }

    static readonly string Golden = Path.Combine(Root, "contracts", "calibration", "golden", "minimal.undtcal.json");

    static Dictionary<string, object> G(object d, string k) { return (Dictionary<string, object>)UndtJson.Get(d, k); }
    static Dictionary<string, object> Sys(object d, string k) { return G(G(d, "system"), k); }
    static object[] Arr(Dictionary<string, object> d, string k) { object[] a = UndtJson.Arr(d, k); d[k] = a; return a; }   // 放回去：改元素就是改字典里那个数组

    /// <summary>黄金档案解开、改几处（edit 直接改字典）、再写回原始字节。reseal：edit 没碰过哈希的那两节按新内容重算节 SHA-256
    /// （像 publish 重新发布一样；false = 留着旧哈希，模拟有人手改档案）。</summary>
    static byte[] Derive(Action<Dictionary<string, object>> edit, bool reseal = true)
    {
        var d = (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(Golden, Encoding.UTF8));
        string[] secs = { "system", "material" };
        var old = secs.Select(k => UndtJson.Str(UndtJson.Get(d, k), "sha256")).ToArray();
        edit(d);
        byte[] b = Encoding.UTF8.GetBytes(UndtJson.Write(d));
        if (!reseal) return b;
        for (int i = 0; i < secs.Length; i++)
        {
            var sec = UndtJson.Get(d, secs[i]) as Dictionary<string, object>;
            if (sec != null && UndtJson.Str(sec, "sha256") == old[i]) sec["sha256"] = CalibrationProfile.SectionHash(b, secs[i]);
        }
        return Encoding.UTF8.GetBytes(UndtJson.Write(d));
    }

    /// <summary>整链复谱乘 k（0.5 精确减半：乘 2 的幂在浮点里是精确的）；noise = false 时去掉噪底（value = null、not_identified）。</summary>
    static byte[] Scaled(double k, bool noise)
    {
        return Derive(d =>
        {
            var ch = Sys(d, "chain_response");
            foreach (string c in new[] { "re", "im" }) ch[c] = Arr(ch, c).Select(v => (object)(Convert.ToDouble(v, CultureInfo.InvariantCulture) * k)).ToArray();
            if (!noise) { var nz = G(Sys(d, "noise"), "noise_rms_rf_equiv"); nz["value"] = null; nz["status"] = "not_identified"; }
        });
    }

    static CalibrationProfile Profile(byte[] b) { string why; CalibrationProfile p = CalibrationProfile.Parse(b, out why); Check(p != null, "派生档案应合格：" + why); return p; }

    /// <summary>黄金档案自己的参考反射体（system.amplitude_reference.feature：声轴上的平底孔）放进工程：探头在 x = 0，板厚够放下它，不算底面
    /// （底面不在档案验证的反射体里，回波也会盖过孔）。回放它的 TFM L-L 峰值应落在 0 dB（档案冻结的实测参考幅值）附近。</summary>
    static WeldFlaw AddReference(WeldSetup s)
    {
        CalibrationProfile p = s.Cal;
        s.X = 0;
        s.T = 30;
        s.Backwall = false;
        WeldFlaw f = s.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, p.RefKind));
        f.X = p.RefCenter[0] * 1e3; f.Z = p.RefCenter[1] * 1e3; f.Size = p.RefSize * 1e3; f.Angle = 0;
        return f;
    }

    // 真机标定档案 .undtcal.json（契约 v2，contracts\calibration）：黄金样例的字段（system / material 两节）、各节的必填字段和 Schema 逐节一致；
    // 坏档案逐条拒收（原因指出节 / 字段），旧版 undtcal/1 一句话拒收；先验 n 不限 2；
    // 绑定 → 探头换成档案的、工件声速取 material 节，之后换探头 / 改激励就拦（另一套系统，不把旧实测谱平移过去）；
    // CalibrationResolver：TFM L-L 在验证域里是定量结果，声程 / 角度 / 缺陷类型 / 孔径越界「外推」，换读法 / 视图 / 主波型「未验证」，体检不合格、不同批各有说明；
    // 标定作业（档案的采样率、噪底、声速、密度，不加混响；参考孔作业不带档案；声场照旧名义谱但声速仍是档案的）；
    // 工程内嵌快照（Base64 + SHA-256）存了再读一样，快照改过一个字节、读取器版本不够、内嵌着旧版档案、旧 .utweld 各自的行为
    // 试块库：图纸上的 14 块；F13-5/25/3 放进向导就是原来默认那一行；尺寸检查；按孔深排；存了读回来一样；文件坏了另存 .bad 再从图纸那 14 块开始
    static void BlockLib()
    {
        List<LibBlock> seed = BlockLibrary.Seed();
        Check(seed.Count == 14 && seed.All(b => b.Check() == null), "试块库种子：图纸上 14 块，尺寸都对：" + string.Join(" | ", seed.Select(b => b.Check()).Where(x => x != null)));
        Check(string.Join(",", BlockLibrary.Rows(seed).Select(b => b.Id)) == "F13-5-25-3,F13-5-50-3,F13-5-75-3", "默认选用 F13 ø3 的 25 / 50 / 75：" + string.Join(",", BlockLibrary.Rows(seed).Select(b => b.Id)));
        CalBlock c = seed.First(b => b.Name == "F13-5/25/3").ToCalBlock();
        Check(c.Id == "F13-5-25-3" && c.Tag == c.Id && c.Geometry == "fbh|25|3|45|25|40|True",
            "F13-5/25/3 放进向导：「/」换成「-」，几何就是原来默认那一行（孔深 25、Φ3、高 45、侧壁距 25、台阶面 = 沉孔底 40）：" + c.Id + " " + c.Geometry);
        CalBlock big = seed.First(b => b.Name.StartsWith("Φ160")).ToCalBlock();
        Check(big.Step == 0 && big.Height == 420 && big.Depth == 400 && big.Side == 80 && big.Dia == 1.5, "Φ160 × 420 没有沉孔：没有台阶面，底面 420、孔底 400、侧壁距 80：" + big.Geometry);
        LibBlock bad = seed[0].Copy(); bad.B = 41;   // F13-5/25/2：高 45、沉孔深 5 → 孔底要浅于 40
        Check(bad.Check() != null && bad.Check().Contains("沉孔底面上方"), "孔底挖穿沉孔底面要报：" + bad.Check());
        bad = seed[0].Copy(); bad.CbDia = 2;
        Check(bad.Shape() != null && bad.Shape().Contains("沉孔直径"), "沉孔不比孔粗要报：" + bad.Shape());
        bad = seed[0].Copy(); bad.Name = " ";
        Check(bad.Check() == "试块要有名称", "没名字要报：" + bad.Check());
        var mix = BlockLibrary.Seed(); mix.ForEach(b => b.Use = b.Name == "F13-5/380/2" || b.Name == "F13-5/50/3");
        Check(string.Join(",", BlockLibrary.Rows(mix).Select(b => b.Id)) == "F13-5-50-3,F13-5-380-2", "清单按孔深从浅到深排（第一行是参考孔），不按库里的顺序：" + string.Join(",", BlockLibrary.Rows(mix).Select(b => b.Id)));

        string keep = BlockLibrary.FilePath;
        BlockLibrary.FilePath = Path.Combine(Path.GetTempPath(), "undt_blocks_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Check(BlockLibrary.Load().Count == 14, "没有库文件：读到图纸上那 14 块");
            List<LibBlock> l = BlockLibrary.Seed();
            l[0].Use = true; l[5].B = 379.5;
            l.Add(new LibBlock { Name = "测试块", D = 60, C = 80, Dia = 2, B = 60 });
            Check(BlockLibrary.Save(l) == null, "存得进去");
            List<LibBlock> back = BlockLibrary.Load();
            Check(back.Count == 15 && back[0].Use && back[5].B == 379.5 && back[14].Name == "测试块" && back[14].CbDepth == 0 && back[14].Material == ""
                && back.Select(b => b.Use).SequenceEqual(l.Select(b => b.Use)) && back[12].Name == "Φ160×420-Φ1.5", "存了读回来一样（选用、改过的孔深、新加的块、中文名）");
            File.WriteAllText(BlockLibrary.FilePath, "{ 坏了");
            Check(BlockLibrary.Load().Count == 14 && File.ReadAllText(BlockLibrary.FilePath + ".bad") == "{ 坏了", "库文件坏了：另存一份 .bad（不悄悄丢掉），从图纸那 14 块开始");
        }
        finally
        {
            foreach (string x in new[] { "", ".bad", ".tmp" }) try { File.Delete(BlockLibrary.FilePath + x); } catch (IOException) { }
            BlockLibrary.FilePath = keep;
        }
    }

    static void Calibration()
    {
        byte[] bytes = File.ReadAllBytes(Golden);
        string why;
        CalibrationProfile p = CalibrationProfile.Parse(bytes, out why);
        Check(p != null, "黄金档案读得出：" + why);
        if (p == null) return;
        var gd = (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(Golden, Encoding.UTF8));
        string sha;
        using (var h = System.Security.Cryptography.SHA256.Create()) sha = string.Concat(h.ComputeHash(bytes).Select(b => b.ToString("x2")));
        Check(p.Sha256 == sha && p.Id == "golden-blocks-A" && p.Release == "validated" && p.AbiNeeded == 4 && p.Elements == 16 && !p.HasWedge && Near(p.Elevation, 0.01, 1e-15) && p.Fs == 25e6 && p.ChainFs == 25e6
            && p.F.Length == Arr(Sys(gd, "chain_response"), "f_hz").Length && p.F.Length >= 2 && p.Delay > 0 && p.Amplitude == UndtJson.Num(Sys(gd, "amplitude_reference"), "amplitude") && p.Amplitude > 1e3
            && Near(p.NoiseRms.Value, 4.74, 0.3) && p.EtaUsed == null && p.EtaStatus == "not_identified" && !p.HasFsh
            && p.ScopeMode == "L" && p.ImagingKind == "tfm" && p.ImagingView == "L-L" && Near(p.PathM[0], 0.04, 1e-12) && p.Results.Count == 1 && p.Results[0].Passed == true,
            "黄金档案的字段（SHA-256 按原始字节）");
        Check(p.SystemId == "16el-5MHz-contact@synthetic" && p.SystemSha.Length == 64 && p.SysStatus == "identified" && p.MaterialId == "A" && p.MaterialSha.Length == 64 && p.MaterialSha != p.SystemSha
            && p.Batch == "heat-A" && p.Rho == 7850 && Near(p.Cl, 5900, 20) && p.Velocities["L"].Source == "fit" && p.Velocities["L"].Sigma > 0 && p.Ct == 3240 && p.Velocities["T"].Source == "handbook"
            && Near(p.TZero.Value, 2e-7, 1e-7) && p.TZeroStatus == "identified" && p.NoiseGains.SequenceEqual(new[] { -6.0, 30.0 }) && Near(p.NoiseByGain[1], p.NoiseRms.Value, 1e-9) && p.EquivGainDb == 30
            && p.Linearity != null && p.Linearity.Passed && p.Linearity.Text.StartsWith("合格 · 3 档") && p.Timing != null && p.Timing.Passed
            && p.RefKind == "fbh" && p.RefCenter.SequenceEqual(new[] { 0.0, 0.02 }) && p.RefSize == 0.003 && p.RefMaterialId == "A" && p.FlawSize.SequenceEqual(new[] { 0.002, 0.003 })
            && p.FitResults.Count >= 1 && Math.Abs(p.FitResults.Single(r => r.Id == p.RefId).Error) < 0.2 && double.IsNaN(p.FitResults[0].BaselineError)
            && p.FitTol == 2 && p.HoleTol == 3 && p.BgTol == 3 && Near(p.RemountSd.Value, 0.2, 0.15) && p.BatchVerdict == null && p.Modes["L"].Method == "spectral_ratio" && p.Modes["L"].Reusable,
            "黄金档案的 system / material 两节：编号、节哈希、实测声速、系统零点、噪底表、体检、参考反射体、孔径范围、自回放、门限");
        object schema = UndtJson.Read(File.ReadAllText(Path.Combine(Root, "contracts", "calibration", "undtcal.schema.json"), Encoding.UTF8));
        Func<object, string[]> req = o => UndtJson.Arr(o, "required").Cast<string>().ToArray();
        Check(req(schema).SequenceEqual(CalibrationProfile.Groups), "四节和 Schema 一致");
        foreach (var kv in CalibrationProfile.Required)   // 嵌套的节「system.acquisition」：逐层进 properties
        {
            object node = schema;
            foreach (string part in kv.Key.Split('.')) node = G(G(node, "properties"), part);
            Check(req(node).SequenceEqual(kv.Value), kv.Key + "：必填字段和 Schema 一致");
        }
        var bad = new Dictionary<string, Action<Dictionary<string, object>>>
        {
            { "严格递增", d => Arr(Sys(d, "chain_response"), "f_hz")[2] = 100000.0 },
            { "长度不等", d => Sys(d, "chain_response")["re"] = Arr(Sys(d, "chain_response"), "re").Take(5).ToArray() },
            { "Nyquist", d => { object[] fq = Arr(Sys(d, "chain_response"), "f_hz"); fq[fq.Length - 1] = 13000000.0; } },
            { "只支持到 4", d => G(G(d, "identity"), "required_features")["abi"] = 5 },
            { "物理契约", d => G(G(d, "identity"), "required_features")["physics"] = "other/1" },
            { "tcg_on_rf", d => Sys(d, "acquisition")["tcg_on_rf"] = true },
            { "盲测结果且全部在门限里", d => ((Dictionary<string, object>)Arr(G(d, "scope_evidence"), "results")[0])["passed"] = false },
            { "Schema 里没有这个字段", d => Sys(d, "chain_response")["gain"] = 1.0 },
            { "system.amplitude_reference：缺这个分组", d => G(d, "system").Remove("amplitude_reference") },
            { "amplitude_reference.amplitude", d => Sys(d, "amplitude_reference")["amplitude"] = 0.0 },
            { "noise_rms_rf_equiv", d => G(Sys(d, "noise"), "noise_rms_rf_equiv")["value"] = -1.0 },
            { "by_gain", d => ((Dictionary<string, object>)Arr(Sys(d, "noise"), "by_gain")[0])["rms"] = 0.0 },
            { "not_identified", d => { var n = G(G(G(G(d, "material"), "modes"), "L"), "n"); n["status"] = "not_identified"; n["estimate"] = 1.5; } },
            { "material.velocity.L", d => G(G(G(d, "material"), "velocity"), "L")["value_used"] = 0.0 },
            { "system.sha256", d => G(d, "system")["sha256"] = "abc" },
            { "体检不能有不合格项", d => Sys(d, "checks")["window_timing"] = new Dictionary<string, object> { { "passed", false }, { "lag_samples", 3.0 } } },
            { "material：缺这个分组", d => d.Remove("material") },
            { "「undtcal/1」本程序不认", d => G(d, "identity")["schema_version"] = "undtcal/1" },
            { "manifest_sha256", d => G(d, "scope_evidence")["manifest_sha256"] = "XYZ" },
        };
        foreach (var kv in bad)
        {
            CalibrationProfile.Parse(Derive(kv.Value), out why);
            Check(why != null && why.Contains(kv.Key), "坏档案应拒收并写明「" + kv.Key + "」：" + why);
        }
        Check(CalibrationProfile.Parse(Encoding.UTF8.GetBytes("{ 不是 json"), out why) == null && why.StartsWith("不是 JSON"), "不是 JSON：" + why);
        // Schema 里的可选字段（Python 发布时写：起始阵元段、参考材料衰减的来源）照收；同一节里 Schema 没有的字段照样拒收
        Check(Profile(Derive(d => { Sys(d, "acquisition")["first_element"] = 0; Sys(d, "amplitude_reference")["attenuation"] = new Dictionary<string, object> { { "method", "spectral_ratio" }, { "independent", true } }; })) != null,
            "acquisition.first_element、amplitude_reference.attenuation（Schema 可选）照收");
        CalibrationProfile.Parse(Derive(d => Sys(d, "acquisition")["gain"] = 1.0), out why);
        Check(why != null && why.Contains("Schema 里没有这个字段"), "acquisition 里 Schema 没有的字段照样拒收：" + why);
        // scope_evidence.tx_plans（Schema 可选，Python 发布时写盲测考过的发法）照收；没有这一项 = 只考过单阵元全矩阵；坏的一项拒收
        Func<object, Dictionary<string, object>> txPlanJ = n => new Dictionary<string, object> { { "count", n }, { "step", 1 } };
        CalibrationProfile txProf = Profile(Derive(d => G(d, "scope_evidence")["tx_plans"] = new object[] { txPlanJ(2) }));
        Check(txProf != null && txProf.TxPlans.Length == 1 && txProf.TxPlans[0][0] == 2 && txProf.TxPlans[0][1] == 1 && Profile(Derive(d => { })).TxPlans.Single().SequenceEqual(new[] { 1, 1 }),
            "scope_evidence.tx_plans 照收；旧档案没有这一项 = 只考过单阵元全矩阵");
        CalibrationProfile.Parse(Derive(d => G(d, "scope_evidence")["tx_plans"] = new object[] { txPlanJ(0) }), out why);
        string txWhy;
        CalibrationProfile.Parse(Derive(d => G(d, "scope_evidence")["tx_plans"] = new object[] { txPlanJ(1.5) }), out txWhy);
        Check(why != null && why.Contains("tx_plans") && txWhy != null && txWhy.Contains("tx_plans"), "tx_plans 里 count 0、1.5 拒收：" + why + " / " + txWhy);
        // 节 SHA-256 按契约重算（#12）：规范化写法和 Python undtcal._canonical 逐字节一致（这串期望值是 Python 算的：-0、科学计数、次正规数、
        // 大整数、转义、非 ASCII 键），黄金档案两节对得上；改 material 的密度 7850 → 7800、留旧哈希的档案拒收
        const string vec = "{\"b\":[1,-0,7850.0,1e-05,0.0001,1.5e16,1e16,1234567890123456.0,0.1,2.675,-3.4e-310,5e-324,1.7976931348623157e308,123456789012345678,-0.0,100.0,1e22,0.001,12345.678e-3],"
            + "\"a\":\"中\\\"\\\\\\n\\t\\u0001é\\u007f\",\"é\":true,\"Z\":null,\"sha256\":\"x\",\"n\":{\"k\":0.30000000000000004,\"j\":[]}}";
        string canon = CalibrationProfile.Canonical(vec);
        Check(canon == "{\"Z\":null,\"a\":\"中\\\"\\\\\\n\\t\\u0001é\u007f\",\"b\":[1,0,7850.0,1e-05,0.0001,1.5e+16,1e+16,1234567890123456.0,0.1,2.675,-3.4e-310,5e-324,1.7976931348623157e+308,123456789012345678,-0.0,100.0,1e+22,0.001,12.345678],\"n\":{\"j\":[],\"k\":0.30000000000000004},\"sha256\":\"x\",\"é\":true}"
            && CalibrationProfile.Hash(Encoding.UTF8.GetBytes(canon)) == "b7da1c56bc67e47ca7e115de982854571619d3ad9205fea260037ecb349a0122", "规范化 JSON 和 Python 逐字节一致：" + canon);
        Check(CalibrationProfile.SectionHash(bytes, "system") == p.SystemSha && CalibrationProfile.SectionHash(bytes, "material") == p.MaterialSha, "黄金档案两节的 SHA-256 按内容重算对得上");
        // 浮点按 Python repr 写、按 Python float() 读：这几个是 .NET Framework 自己的 16 位 / 次正规数格式化写错过的（向导求出的档案里 771802.6561826325 写成 …26，
        // 节哈希对不上被拒收），读回也要按位一样（Framework 的 double.Parse 把 3.4e-310 读偏一个 ulp）。期望值是 Python repr，按位给 double。
        // 另外 30 万个随机 double 的写、读都和 Python 逐个比过一致（没进仓库的一次性核对）
        var reprs = new Dictionary<long, string>
        {
            { 0x41278DB54FF72B86L, "771802.6561826325" }, { 0x0006B0D56F03675AL, "9.30464244595729e-309" }, { 0x00014F473E7D1BFBL, "1.821335387061207e-309" },
            { 0x0009A2EF58EE8571L, "1.3401153490064067e-308" }, { 0x000A4963FA7F0EABL, "1.430539172867379e-308" }, { 0x0000000000000001L, "5e-324" },
            { 0x0010000000000000L, "2.2250738585072014e-308" }, { 0x4340000000000000L, "9007199254740992.0" }, { 0x00003E96A6E641C6L, "3.4e-310" },
        };
        foreach (var kv in reprs)
        {
            string got = CalibrationProfile.PyRepr(BitConverter.Int64BitsToDouble(kv.Key));
            long back = BitConverter.DoubleToInt64Bits(CalibrationProfile.ParseExact(kv.Value));
            Check(got == kv.Value && back == kv.Key, "浮点按 Python repr 写、按 float() 读：" + kv.Value + "，本程序写成 " + got + "，读回 0x" + back.ToString("X16"));
        }
        CalibrationProfile.Parse(Derive(d => G(d, "material")["rho"] = 7800.0, false), out why);
        Check(why != null && why.Contains("material 节的 SHA-256 和内容对不上"), "改密度 7850 → 7800、留旧节哈希：拒收：" + why);
        CalibrationProfile.Parse(Derive(d => Sys(d, "acquisition")["fs_hz"] = 50e6, false), out why);
        Check(why != null && why.Contains("system 节的 SHA-256 和内容对不上"), "改 system 节、留旧哈希：拒收：" + why);
        // 先验 n 不限 2：辨识不了时 value_used 就是清单给的先验（这里 4）；体检不合格的研究用档案照样能读，Resolver 出一条说明
        CalibrationProfile n4 = Profile(Derive(d => { var n = G(G(G(G(d, "material"), "modes"), "L"), "n"); n["status"] = "not_identified"; n["value_used"] = 4.0; }));
        Check(n4 != null && n4.Modes["L"].N == 4 && n4.Modes["L"].NStatus == "not_identified", "先验 n = 4（not_identified、fixed_prior）照样合格");

        // 绑定：探头换成档案的（阵元、间距、宽度、长度、名义 f0 / bw、接触式），工件声速取档案 material 节，工程存快照；之后换探头、改激励、挂楔块都拦
        var s = WeldSetup.NewBlank("plate");
        double cl0 = s.CL;
        s.Bind(p);
        Check(s.Cal == p && s.Elements == 16 && Near(s.Pitch, 0.6, 1e-12) && Near(s.ElemWidth, 0.5, 1e-12) && Near(s.Length, 10, 1e-12) && s.Freq == 5 && Near(s.Band, 70, 1e-12) && !s.HasWedge
            && s.Calibration == Convert.ToBase64String(bytes) && s.CalibrationSha256 == sha && s.MinReader == WeldSetup.ReaderVersion && WeldSetup.ReaderVersion == 3 && s.Check() == null,
            "绑定：探头换成档案的，工程存快照：" + s.Check());
        Check(s.CL == p.Cl && s.CL != cl0 && s.CT == 3240 && s.CW == p.Cl, "绑定后工件声速取档案 material 节的（聚焦法则、声程和内核同一套）：" + s.CL + " / " + s.CT);
        s.Elements = 4;
        Problem pb = s.Diagnose();
        Check(pb != null && pb.Stage == WeldSetup.StageProbe && pb.Text.Contains("阵元数 4 ≠ 16") && pb.Text.Contains("另一套系统（档案的 system 是 16el-5MHz-contact@synthetic）") && pb.Text.Contains("解除标定"),
            "换探头：拦计算，写明是另一套系统，提示重标、换档案或解除：" + (pb == null ? "" : pb.Text));
        s.Elements = 16;
        s.Pitch = 0.7;
        Check(s.Check() != null && s.Check().Contains("间距 0.7 ≠ 0.6 mm") && s.Check().Contains("另一套系统"), "改阵元间距也是换 system：" + s.Check());
        s.Pitch = 0.6;
        s.Freq = 2.25;
        Check(s.Check() != null && s.Check().Contains("中心频率"), "改激励频率也拦（旧实测谱不平移到新 f0）：" + s.Check());
        s.Freq = 5;
        s.SetWedge(true);
        Check(s.Check() != null && s.Check().Contains("档案是接触式"), "挂上楔块也拦：" + s.Check());
        s.SetWedge(false);

        // CalibrationResolver：回放档案自己的参考孔（声轴上 Φ3 平底孔深 20：往返 40 mm、0°、孔径在 2 ~ 3 mm 里），不算底面 → 在验证域里
        WeldFlaw f = AddReference(s);
        CalibrationState c = CalibrationResolver.Resolve(s, "tfm");
        Check(c.Block == null && c.Quantitative && c.View == "L-L" && c.Chip == "已验证 · L-L · 30 dB" && !c.Notes.Any(n => n.Level >= 1) && c.Fs == 25e6 && c.NoiseRms == p.NoiseRms && c.Eta == 0
            && Near(c.AttL, p.Modes["L"].AlphaNp * 20 / Math.Log(10) / 1e3, 1e-15) && c.AttT == 0 && c.FRef == 5e6 && c.AttN == 2 && c.Cl == p.Cl && c.Ct == 3240 && c.Rho == 7850
            && c.Notes.Any(n => n.Level == 0 && n.Text.Contains("仿真不加晶粒散斑")),
            "TFM L-L、参考孔在验证域里：定量结果，有效参数（含声速、密度）取档案的：" + c.Chip + " / " + string.Join(" | ", c.Notes.Select(n => n.Text)));
        f.Z = 10;
        c = CalibrationResolver.Resolve(s, "tfm");
        Check(c.Extrapolated && !c.Unverified && c.Chip == "已验证 · 外推" && c.Notes.Any(n => n.Level == 1 && n.Stage == WeldSetup.StageFlaws && n.Flaw == 0 && n.Text.Contains("往返声程 20 mm 超出验证范围 40 ~ " + (p.PathM[1] * 1e3).ToString("0.###", CultureInfo.InvariantCulture) + " mm（已实测的窗口深度）")),
            "缺陷浅到 10 mm（往返 20 mm，比实测的窗口浅）：外推，消息指回这个缺陷：" + string.Join(" | ", c.Notes.Select(n => n.Text)));
        f.Z = 20;
        s.X = -30;
        c = CalibrationResolver.Resolve(s, "tfm");
        Check(c.Extrapolated && c.Notes.Any(n => n.Text.Contains("折射角 56.3° 超出验证范围 0° ~ 0°")), "探头挪到 −30：折射角外推：" + string.Join(" | ", c.Notes.Select(n => n.Text)));
        s.X = 0;
        f.Size = 1;
        c = CalibrationResolver.Resolve(s, "tfm");
        Check(c.Extrapolated && c.Chip == "已验证 · 外推" && c.Notes.Count(n => n.Level == 1) == 1 && c.Notes.Any(n => n.Level == 1 && n.Flaw == 0 && n.Text.Contains("直径 1 mm 小于已验证的最小孔径 2 mm")),
            "孔径改到 Φ1（实测过的最小是 Φ2）：外推：" + string.Join(" | ", c.Notes.Select(n => n.Text)));
        f.Size = 3;
        s.Retype(f, 1);
        c = CalibrationResolver.Resolve(s, "tfm");
        Check(c.Extrapolated && c.Notes.Any(n => n.Text.Contains("是裂纹，不在档案验证的缺陷类型（平底孔）里")), "换成裂纹：缺陷类型外推：" + string.Join(" | ", c.Notes.Select(n => n.Text)));
        s.Flaws.Clear();
        f = AddReference(s);
        s.Backwall = true;
        Check(CalibrationResolver.Resolve(s, "tfm").Notes.Any(n => n.Level == 1 && n.Text.Contains("底面回波不在档案验证的反射体（平底孔）里")), "打开底面回波：底面没验证过，外推");
        s.Backwall = false;
        Check(CalibrationResolver.Resolve(s, "tfm").Quantitative, "换回参考孔、关掉底面：又在验证域里");
        // #16 离面点状缺陷：内核照算（engine.cpp prepare：点状的不在截面里也参与），外推也要按它判，声程带上出平面距离
        WeldFlaw off = s.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "fbh"));
        off.X = 0; off.Z = 20; off.Size = 3; off.Angle = 0; off.Y0 = s.Y + 200;
        c = CalibrationResolver.Resolve(s, "tfm");
        Check(!off.InSection(s.Y) && c.Extrapolated && c.Notes.Any(n => n.Flaw == 1 && n.Text.Contains("往返声程 402 mm")),
            "离面 200 mm 的平底孔不在截面里也判外推（往返 2√(20² + 200²) ≈ 402 mm）："+ string.Join(" | ", c.Notes.Select(n => n.Text)));
        // #13 Python、C# 同一个离面声程定义（金样：接触式正上方、深 25 mm、离面 12 mm 的平底孔 → 2·√(25² + 12²) = 55.4617 mm；Python 的测试钉同一个数）
        off.Z = 25; off.Y0 = s.Y + 12;
        double offPath = CalibrationResolver.FlawPath(s, off)[0];
        Check(Math.Abs(offPath - 55.4617) < 1e-4, "#13 离面点状缺陷的往返声程 2√(25² + 12²) = " + offPath.ToString("F4") + " mm（Python 发布验证域用同一个定义）");
        s.Flaws.Remove(off);
        Check(CalibrationResolver.Resolve(s, "tfm").Quantitative, "去掉离面孔：又在验证域里");
        Check(CalibrationResolver.Resolve(s, "sscan").Unverified && CalibrationResolver.Resolve(s, "sscan").Chip == "未验证", "S 扫：读法不是档案的 TFM L-L，未验证");
        Check(CalibrationResolver.Resolve(s, "multiview_tfm").Unverified, "多视图融合：未验证");
        s.SingleView = 2;
        c = CalibrationResolver.Resolve(s, "multiview_tfm");
        Check(c.Unverified && c.View == "L-LL" && c.Chip == "未验证 · L-LL", "单看 L-LL（经底面）：未验证：" + c.Chip);
        s.SingleView = 0;
        Check(CalibrationResolver.Resolve(s, "multiview_tfm").Quantitative, "单看 L-L：和 TFM L-L 同一读法，定量");
        s.SingleView = -1;
        // 聚焦法则、扇扫 / 成像范围随便改：不换 system，TFM L-L 照样定量
        s.Focus += 5; s.A0 += 5; s.AutoGrid = false;
        Check(CalibrationResolver.Resolve(s, "tfm").Quantitative && s.Check() == null, "改聚焦深度、扇扫范围、成像范围：不影响标定");
        s.Focus -= 5; s.A0 -= 5; s.AutoGrid = true;
        // TFM 发法：档案（没有 tx_plans）只考过单阵元全矩阵，换成 CTFM 就「未验证」、消息指回探头；S 扫照旧按聚焦法则，不看发法
        s.TxCount = 2; s.TxStep = 1;
        c = CalibrationResolver.Resolve(s, "tfm");
        Check(c.Unverified && c.Notes.Any(n => n.Stage == WeldSetup.StageProbe && n.Text.Contains("CTFM 一组 2 个、间隔 1") && n.Text.Contains("档案考过：单阵元全矩阵")),
            "CTFM 没在盲测里考过：未验证：" + string.Join(" | ", c.Notes.Select(n => n.Text)));
        s.TxCount = 1;
        Check(CalibrationResolver.Resolve(s, "tfm").Quantitative, "换回单阵元全矩阵：又定量");
        // 绑档案时 TFM 发法跟着它盲测考过的走：只考过 CTFM 2 / 1 的 → 切到 2 / 1、定量；再绑回只考过单阵元的 → 切回 1 / 1
        s.Bind(txProf);
        Check(s.TxCount == 2 && s.TxStep == 1 && CalibrationResolver.Resolve(s, "tfm").Quantitative, "绑只考过 CTFM 的档案：发法切到 CTFM 2 / 1、定量");
        s.Bind(p);
        Check(s.TxCount == 1 && s.TxStep == 1 && CalibrationResolver.Resolve(s, "tfm").Quantitative, "绑回只考过单阵元的档案：切回单阵元、定量");

        // 研究用档案：体检不合格、目标件和参考试块不同批，各出一条说明，不拦计算
        var sr = WeldSetup.NewBlank("plate");
        sr.Bind(Profile(Derive(d =>
        {
            G(d, "identity")["status"] = G(d, "scope_evidence")["status"] = "research_only";
            Sys(d, "checks")["window_timing"] = new Dictionary<string, object> { { "passed", false }, { "lag_samples", 3.0 } };
            G(d, "material")["batch_comparison"] = new Dictionary<string, object> { { "reference_material_id", "REF" }, { "delta_c_rel", -0.0076 }, { "delta_alpha_rel", 0.78 }, { "verdict", "different" } };
        })));
        AddReference(sr);
        c = CalibrationResolver.Resolve(sr, "tfm");
        Check(c.Block == null && c.Chip.StartsWith("研究用") && c.Notes.Any(n => n.Level == 1 && n.Text.Contains("系统体检不合格：延迟窗对时（不合格 · 两个窗起点差 3.00 采样）"))
            && c.Notes.Any(n => n.Level == 0 && n.Stage == WeldSetup.StagePiece && n.Text.Contains("和参考试块的材料「REF」不是同一批（声速差 −0.76 %、衰减差 +78 %）")),
            "体检不合格、不同批：各一条说明，照算：" + string.Join(" | ", c.Notes.Select(n => n.Text)));

        // 标定作业：档案的采样率、噪底直接给（不按参考孔缩放），不加混响，工件声速 / 密度是档案的；参考孔作业不带档案；声场照旧按名义谱、声速仍是档案的
        s.Noise = true;
        UndtRequest q = s.Job("tfm");
        Check(q.Cal != null && q.Job.fs == 25e6 && q.Job.has_noise == 1 && q.Job.noise_rms == p.NoiseRms && q.Job.has_reverb == 0 && q.Job.probe.n_seg == 1 && q.Job.probe.miller_pursey == 1 && double.IsNaN(q.SnrDb)
            && q.Cl == p.Cl && q.Ct == 3240 && q.Rho == 7850, "标定作业：采样率、噪底、声速、密度取档案，不按信噪比开关、不加混响");
        UndtRequest qb = s.Job("beam_field"), qr = s.ReferenceJob("tfm");
        Check(qb.Cal == null && qb.Cl == p.Cl && qr.Cal == null && qr.Cl == 0 && s.Cal == p, "声场不带档案的谱但声速是档案的；虚拟参考孔作业完全名义（也不动原工程）");
        s.Noise = false;

        // 楔块版档案（倾角 36°、Rexolite、纵波）：绑定后楔块参数跟着档案；主波型切横波 → 未验证
        byte[] wb = Derive(d =>
        {
            var aq = Sys(d, "acquisition");
            G(aq, "probe")["wedge_deg"] = 36.0;
            G(aq, "probe")["height"] = 0.015;
            aq["wedge"] = new Dictionary<string, object> { { "name", "rexolite" }, { "rho", 1050.0 }, { "cl", 2330.0 }, { "ct", 0.0 }, { "att_l", 0.0 }, { "att_t", 0.0 }, { "f_ref", 2250000.0 }, { "att_n", 1.0 }, { "dispersion", false } };
        });
        var sw = WeldSetup.NewBlank("weld");
        sw.Bind(Profile(wb));
        Check(sw.HasWedge && sw.WedgeAngle == 36 && Near(sw.WedgeHeight, 15, 1e-12) && sw.WedgeMat == 0 && sw.Wave == "L" && sw.Check() == null && !CalibrationResolver.Resolve(sw, "tfm").Unverified,
            "楔块档案：倾角、高度、Rexolite、纵波跟着档案：" + sw.Check());
        sw.Wave = "T";
        c = CalibrationResolver.Resolve(sw, "tfm");
        Check(c.Unverified && c.Chip == "未验证 · T-T" && c.Notes.Any(n => n.Stage == WeldSetup.StageProbe && n.Text.Contains("档案只标了纵波（L），当前主波型是横波")), "主波型切横波：未验证：" + c.Chip);
        sw.WedgeMat = 1;
        sw.Wave = "L";
        Check(sw.Check() != null && sw.Check().Contains("楔块材料"), "换楔块材料：拦：" + sw.Check());

        // 工程内嵌快照：存了再读一样；快照改过一个字节 → 照常打开但不能按标定算（可以解除）；要求的读取器版本比本程序高 → 拒收；
        // 内嵌着旧版 undtcal/1 档案的工程 → 照常打开，写明档案格式不认；旧 .utweld 没有标定
        string path = Path.Combine(Path.GetTempPath(), "undt_cal_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        try
        {
            s.Save(path);
            WeldSetup back = WeldSetup.Load(path);
            Check(back.Cal != null && back.Cal.Sha256 == sha && back.CalError == null && back.Cal.Bytes.SequenceEqual(bytes) && back.Check() == null && UndtJson.Write(back) == UndtJson.Write(s),
                "存了再读：快照原样、档案重新解开");
            string text = File.ReadAllText(path);
            File.WriteAllText(path, text.Replace(back.Calibration, Convert.ToBase64String(bytes.Select((b, i) => i == 100 ? (byte)(b ^ 1) : b).ToArray())));
            back = WeldSetup.Load(path);
            Check(back.Cal == null && back.CalError != null && back.CalError.Contains("SHA-256") && back.Check() != null && back.Check().Contains("标定档案不能用"), "快照被改过一个字节：照常打开，不许按标定算：" + back.CalError);
            back.Unbind();
            Check(back.Check() == null && back.Calibration == "" && back.MinReader == 0, "解除后回名义");
            File.WriteAllText(path, text.Replace("\"MinReader\":3", "\"MinReader\":4"));
            WeldSetup none;
            why = WeldSetup.TryLoad(path, out none);
            Check(none == null && why != null && why.Contains("新版 UNDT Sim") && text.Contains("\"MinReader\":3"), "读取器版本不够：拒收，不静默按名义打开：" + why);
            byte[] v1 = Derive(d => G(d, "identity")["schema_version"] = "undtcal/1");
            File.WriteAllText(path, text.Replace(s.Calibration, Convert.ToBase64String(v1)).Replace(sha, CalibrationProfile.Hash(v1)).Replace("\"MinReader\":3", "\"MinReader\":2"));
            back = WeldSetup.Load(path);
            Check(back.Cal == null && back.CalError != null && back.CalError.Contains("档案格式「undtcal/1」本程序不认") && back.Check().Contains("标定档案不能用") && back.Flaws.Count == s.Flaws.Count,
                "工程里内嵌着旧版 undtcal/1 档案：照常打开，写明格式不认，可以解除或重新导入：" + back.CalError);
        }
        finally { File.Delete(path); }
        WeldSetup legacy = WeldSetup.Load(Path.Combine(Root, "app", "tests", "data", "weld_legacy.utweld"));
        Check(legacy.Cal == null && legacy.CalError == null && legacy.MinReader == 0 && legacy.Calibration == "" && legacy.Job("tfm").Cal == null && legacy.Job("tfm").Cl == 0, "旧 .utweld：没有标定，照旧名义（声速是材料预设）");
    }

    // 有 v4 的 dll 时标定模式实算（undt_compute_v4）：0 dB = 档案冻结的实测参考幅值；回放档案自己的参考孔（Φ3 平底孔深 20）峰值落在 0 dB 附近；
    // 整链复谱减半 → 截面峰值精确低 6.02 dB（不按虚拟参考孔重新归一）；
    // 噪底按档案的等效 RF rms 注入一次：有噪声减没噪声的 FMC 就是噪声本身，rms ≈ 档案值，有没有缺陷都一样（换缺陷不重标噪底）
    static void LiveCalibration()
    {
        if (UndtEngine.Check() != null) { Console.WriteLine("SKIP 标定实算：没有 undt.dll"); return; }
        if (!UndtEngine.V4) { Console.WriteLine("SKIP 标定实算：" + UndtEngine.NoV4); return; }
        var eng = new UndtEngine();
        try
        {
            double noise = 0;
            Func<byte[], bool, UndtResult> run = (raw, flaw) =>
            {
                var s = WeldSetup.NewBlank("plate");
                s.Bind(Profile(raw));
                if (s.Cal.NoiseRms != null) noise = s.Cal.NoiseRms.Value;
                WeldFlaw f = AddReference(s);
                if (!flaw) s.Flaws.Remove(f);
                UndtRequest q = s.Job("tfm");
                q.Job.t0 = 0;   // 有没有缺陷采集窗都从 0 起、一样长：噪声图样逐样点对得上
                UndtResult r = eng.Compute(q);
                Check(r.Ok, "标定模式实算应成功：" + r.Error);
                return r;
            };
            var sw = Stopwatch.StartNew();
            UndtResult a = run(File.ReadAllBytes(Golden), true);
            if (!a.Ok) return;
            double self = 20 * Math.Log10(a.PeakValue / a.CalRef);
            Console.WriteLine("标定模式 TFM（黄金档案：16 阵元接触式、回放它自己的参考孔 Φ3 平底孔深 20）" + sw.ElapsedMilliseconds + " ms，峰值 " + a.PeakValue.ToString("G6") + " 计数 = "
                + self.ToString("+0.000;-0.000") + " dB（相对档案冻结的实测参考 " + a.CalRef.ToString("G6") + "），峰在 x " + (a.PeakX * 1e3).ToString("F2") + " z " + (a.PeakZ * 1e3).ToString("F2") + " mm（" + eng.Backend + "）");
            Check(a.CalRef > 1e3 && a.Fs == 25e6 && a.PeakValue > 0 && a.Fmc != null && a.FmcEl == 16, "标定帧：0 dB = 档案冻结的实测参考幅值、采样率是档案的");
            // 桌面端的读法是整幅 TFM 的最大值（自动网格 0.25 mm），比 Python 的读数框细读（0.1 mm）低约 0.1 dB：步长的取样损失，见下面的细网格对照
            Check(Math.Abs(self) < 0.5 && Math.Abs(a.PeakZ * 1e3 - 20) < 1 && Math.Abs(a.PeakX * 1e3) < 1, "回放黄金档案自己的参考孔：峰在孔上，相对实测参考幅值在 0 dB 附近：" + self.ToString("F3") + " dB");
            string be = eng.Backend;
            eng.SetBackend("cpu");   // 同一帧换 CPU 后端：读数一样（GPU 与 CPU 对拍 < 1e-4）
            UndtResult ac = run(File.ReadAllBytes(Golden), true);
            Console.WriteLine("参考孔自回放 " + (20 * Math.Log10(ac.PeakValue / ac.CalRef)).ToString("+0.000;-0.000") + " dB（" + eng.Backend + "）；" + self.ToString("+0.000;-0.000") + " dB（" + be + "）");
            Check(ac.Ok && Math.Abs(ac.PeakValue / a.PeakValue - 1) < 1e-4, "CPU 与 " + be + " 的参考孔自回放一致");
            eng.SetBackend("auto");
            // 同一帧换成孔附近 0.1 mm 的细网格（Python 读数框的细读步长）：读数往 Python 的预测收 —— 自动网格（0.25 mm）多出来的约 0.1 dB 是步长的取样损失，不是模型差
            var sf = WeldSetup.NewBlank("plate");
            sf.Bind(Profile(File.ReadAllBytes(Golden)));
            AddReference(sf);
            sf.AutoGrid = false; sf.GridX0 = -3; sf.GridX1 = 3; sf.GridZ0 = 17; sf.GridZ1 = 24; sf.GridStep = 0.1;
            UndtResult fine = eng.Compute(sf.Job("tfm"));
            Check(fine.Ok, "细网格回放应成功：" + fine.Error);
            if (!fine.Ok) return;
            double selfFine = 20 * Math.Log10(fine.PeakValue / fine.CalRef), py = 20 * Math.Log10(sf.Cal.FitResults.Single(r => r.Id == sf.Cal.RefId).Predicted.Value / sf.Cal.Amplitude);
            Console.WriteLine("参考孔自回放：自动网格（步长 " + (a.DX * 1e3).ToString("0.###") + " mm）" + self.ToString("+0.000;-0.000") + " dB，0.1 mm 细网格 " + selfFine.ToString("+0.000;-0.000")
                + " dB，Python 冻结参数的预测 " + py.ToString("+0.000;-0.000") + " dB");
            // 实测（2026-11-28，CPU / GPU 相同）：自动网格 −0.174、0.1 mm 细网格 −0.071 dB，Python −0.052 dB（差 0.02 dB）；
            // 全波型 / 仅主波、采集窗长短、加不加噪声都只差 0.005 dB（上一版黄金档案试过）。门限留给黄金档案重新生成时的小变化
            Check(Math.Abs(selfFine - py) < 0.2 && Math.Abs(selfFine) < 0.3 && selfFine >= self - 1e-9, "细网格的自回放和 Python 的预测一致（< 0.2 dB）：" + selfFine + " / " + py);
            UndtResult b = run(Scaled(1, false), true), c = run(File.ReadAllBytes(Golden), false), d = run(Scaled(1, false), false);
            if (!(b.Ok && c.Ok && d.Ok)) return;
            Check(a.FmcNt == b.FmcNt && b.FmcNt == c.FmcNt && c.FmcNt == d.FmcNt, "四帧同一采集窗");
            double sum = 0, worst = 0, big = 0;
            for (int i = 0; i < a.Fmc.Length; i++)
            {
                double n1 = a.Fmc[i] - b.Fmc[i], n2 = c.Fmc[i] - d.Fmc[i];
                sum += n1 * n1;
                worst = Math.Max(worst, Math.Abs(n1 - n2));
                big = Math.Max(big, Math.Abs(n1));
            }
            double rms = Math.Sqrt(sum / a.Fmc.Length);
            Console.WriteLine("标定噪底：有噪声减没噪声的 FMC rms " + rms.ToString("F3") + " 计数（档案 " + noise.ToString("F3") + "），有 / 没有缺陷时两份噪声最大差 " + (worst / big).ToString("E1") + " × 峰值");
            Check(Math.Abs(rms / noise - 1) < 0.05 && worst < 1e-2 * big, "噪底只注入一次、按档案的等效 rms，去掉缺陷也不变（不按参考孔或本帧峰值重标）");
            UndtResult h = run(Scaled(0.5, false), true);
            if (!h.Ok) return;
            double ddb = 20 * Math.Log10(h.PeakValue / h.CalRef) - 20 * Math.Log10(b.PeakValue / b.CalRef);
            Console.WriteLine("整链复谱减半：峰值 " + ddb.ToString("F6") + " dB");
            Check(Math.Abs(ddb + 20 * Math.Log10(2)) < 1e-6 && h.CalRef == b.CalRef, "整链复谱减半：峰值精确低 6.02 dB（G0 S 只乘一次，不按虚拟参考孔重新归一）：" + ddb);
        }
        finally { eng.Dispose(); }
    }

    static void Live()
    {
        string why = UndtEngine.Check();
        if (why != null) { Console.WriteLine("SKIP 实算：" + why + "（bin\\undt.dll 还没有）"); return; }
        var eng = new UndtEngine();
        try
        {
            var s = new WeldSetup();
            var sw = Stopwatch.StartNew();
            UndtResult r = eng.Compute(s.Job("sscan"));
            Console.WriteLine("首帧 S 扫 " + sw.ElapsedMilliseconds + " ms（内核 " + r.TotalMs.ToString("F0") + " ms，FMC " + r.FmcMs.ToString("F0") + " ms），采样率 " + (r.Fs / 1e6) + " MHz");
            Check(r.Ok, "S 扫应成功：" + r.Error);
            if (!r.Ok) return;
            Check(r.Mode == "sscan" && r.Kind == "envelope" && r.NX == (int)Math.Round((s.Area[1] - s.Area[0]) / 0.25) + 1 && r.NZ == (int)Math.Round(2 * s.T / 0.25), "图像大小和网格一致：" + r.NX + "×" + r.NZ);
            Check(r.FlawsInSection.SequenceEqual(new[] { "#1 未熔合", "#4 气孔" }) && r.InSection.SequenceEqual(new[] { 0, 3 }), "截面内缺陷（内核判的）：" + string.Join(",", r.FlawsInSection));
            Check(r.RayT != null && r.RayT.Length == r.NZ && Near(r.RayExitX * 1e3, s.ExitX(60, s.X), 1e-6) && r.AscanRf != null && r.AscanRf.Length == r.AscanEnv.Length, "A 扫、声线表；入射点和界面算的一致");
            Check(r.Image.Any(v => v > 0) && r.Image.Any(float.IsNaN) && r.Fs >= 25e6 && r.FmcPeak > 0, "扇扫有值、扇区外 NaN；采样率自动");
            // 原始 FMC 带回界面（抽屉「原始 FMC」页）：无噪声、无混响时 (i, j) 与 (j, i) 互易（GPU 三角函数单精度，按 GPU / CPU 对拍的 1e-4 容差）
            Check(r.Fmc != null && r.FmcEl == 16 && r.FmcNt > 0 && r.Fmc.Length == 256 * r.FmcNt, "S 扫带回原始 FMC 16 × 16 × n_t：" + r.FmcEl + " × " + r.FmcNt);
            if (r.Fmc != null)
            {
                double peak = r.Fmc.Max(v => Math.Abs(v)), asym = 0;
                for (int i = 0; i < 16; i++)
                    for (int j = i + 1; j < 16; j++)
                    {
                        float[] a = r.FmcTrace(i, j), b = r.FmcTrace(j, i);
                        for (int k = 0; k < a.Length; k++) asym = Math.Max(asym, Math.Abs(a[k] - b[k]));
                    }
                Console.WriteLine("原始 FMC 互易：max |(i, j) − (j, i)| = " + (asym / peak).ToString("E1") + " × 峰值（" + eng.Backend + "）");
                Check(peak > 0 && asym <= 1e-4 * peak, "原始 FMC 互易：" + (asym / peak).ToString("E1"));
            }
            UndtResult rr = eng.Compute(s.ReferenceJob("sscan"), true);
            Check(rr.Ok && rr.Fmc == null && rr.FmcPeak > 0, "参考孔不拷 FMC（只用它的峰值）：" + rr.Error);
            // 窄扇扫（59.8° ~ 60.2°）+ 2 mm 网格：参考孔照样算得出；原来的 hx ± 3 网格（孔心不在网格上）复现「没有交集」
            UndtRequest nq = new WeldSetup { A0 = 59.8, A1 = 60.2, AStep = 0.1, AutoGrid = false, GridStep = 2 }.ReferenceJob("sscan");
            UndtResult nr = eng.Compute(nq, true);
            Check(nr.Ok && nr.PeakValue > 0 && nr.FmcPeak > 0, "窄扇扫 + 粗步长的参考孔能算：" + nr.Error);
            nq.Job.grid_x0 = nq.Flaws[0].x - 3e-3; nq.Job.grid_x1 = nq.Flaws[0].x + 3e-3; nq.Job.grid_z0 = nq.Flaws[0].z - 3e-3; nq.Job.grid_z1 = nq.Flaws[0].z + 3e-3;
            UndtResult no = eng.Compute(nq, true);
            Check(!no.Ok && no.Error.Contains("交集"), "原来的 ±3 mm 参考网格在这里没有像素（复现 bug）：" + (no.Ok ? "算成了" : no.Error));
            UndtResult bf = eng.Compute(s.Job("beam_field"));
            Check(bf.Ok && bf.Fmc == null, "声场没有 FMC：" + bf.Error);
            r = eng.Compute(s.Job("tfm"));
            Check(r.Ok && r.Kind == "envelope" && r.Image.Any(v => v > 0), "TFM 应成功：" + r.Error);
            string reference = s.ReferenceKey("multiview_tfm");
            s.SingleView = 9;     // T-TL
            var single = eng.Compute(s.Job("multiview_tfm"));
            Check(single.Ok && single.FmcMs == 0 && single.PeakValue > 0, "切 T-TL 命中 FMC 缓存：" + single.Error);
            s.SingleView = -1; s.FusionMask = WeldSetup.AllViews;
            var fused = eng.Compute(s.Job("multiview_tfm"));
            Check(fused.Ok && fused.FmcMs == 0 && fused.PeakValue >= single.PeakValue, "全部 21 视图融合复用缓存");
            Check(s.ReferenceKey("multiview_tfm") == reference && s.ReferenceJob("multiview_tfm").Job.view_mask == 0, "各视图共用同一参考孔与峰值");
            r = eng.Compute(new WeldSetup { Wave = "L" }.Job("sscan"));
            Check(r.Ok && Near(r.RayExitX * 1e3, new WeldSetup { Wave = "L" }.ExitX(60, -30), 1e-6), "纵波 S 扫：入射点按纵波声速：" + r.Error);
            // 内核报错原样带回（UTF-8 中文）：气孔要阵元长度 > 0
            r = eng.Compute(new WeldSetup { Length = 0 }.Job("sscan"));
            Check(!r.Ok && !r.Cancelled && r.Error.Contains("点状"), "阵元长度 0 + 气孔：内核报错带回界面：" + r.Error);

            // 取消：后台正在做的事里又来了新的一件，正在算的那帧立即返回 CANCELLED
            UndtResult rc = null;
            var gone = new ManualResetEvent(false);
            var heavy = new WeldSetup { Speckle = 3, Y = 123 }.Job("tfm");
            eng.Post(() => { eng.Post(() => gone.Set()); rc = eng.Compute(heavy); });
            Check(gone.WaitOne(60000) && rc != null && rc.Cancelled, "新帧进来时旧帧要取消：" + (rc == null ? "没算" : rc.Error));
            // 连发 6 帧：排着没开始的丢掉，正在算的取消，只有最后一帧算完
            var ok = new List<int>();
            for (int k = 0; k < 6; k++)
            {
                int n = k;
                var job = new WeldSetup { Y = 200 + k }.Job("tfm");
                eng.Post(() => { UndtResult x = eng.Compute(job); if (x.Ok) lock (ok) ok.Add(n); });
            }
            for (int t = 0; t < 1200 && (eng.Busy || ok.Count == 0); t++) Thread.Sleep(50);
            Check(ok.Count >= 1 && ok.Last() == 5 && ok.Count <= 2, "只出最新一帧：算完的是 " + string.Join(",", ok));

            // 参考孔不随探头 x 变（审查 P0-04：板厚 60、焦深 48、坡口 5°，原来 x = −60 和 −30 差 26 dB）
            foreach (string mode in new[] { "sscan", "tfm" })
            {
                var p1 = new WeldSetup { T = 60, Focus = 48, Bevel = 5, X = -60 }; var p2 = new WeldSetup { T = 60, Focus = 48, Bevel = 5, X = -30 };
                Check(p1.Check() == null && p2.Check() == null && p1.ClampX(-60) == -60 && p2.ClampX(-30) == -30, "两个位置都合法");
                UndtResult a = eng.Compute(p1.ReferenceJob(mode), true), b = eng.Compute(p2.ReferenceJob(mode), true);
                Check(a.Ok && b.Ok && p1.ReferenceKey(mode) == p2.ReferenceKey(mode) && a.PeakValue > 0 && Near(a.PeakValue, b.PeakValue, 1e-9 * a.PeakValue), mode + " 两处参考峰应一致：" + a.PeakValue + " / " + b.PeakValue + " " + a.Error + b.Error);
                if (!a.Ok) continue;
                UndtFlaw h = p2.ReferenceJob(mode).Flaws[0];
                Check(Near(a.PeakX, h.x, 1.5e-3) && Near(a.PeakZ, h.z, 1.5e-3), mode + " 参考峰在孔上：(" + a.PeakX * 1e3 + ", " + a.PeakZ * 1e3 + ") mm，孔 (" + h.x * 1e3 + ", " + h.z * 1e3 + ")");
                // 同一个孔放进探头在 x = −60 的整幅图里（绝对坐标 = 局部 + x；x = −30 时孔在 65 mm、出了图），峰值应和局部参考一样（平板平移不变）
                var full = new WeldSetup { T = 60, Focus = 48, Bevel = 5, X = -60, AllModes = false, Backwall = false, Speckle = 0 };
                full.Flaws = new List<WeldFlaw> { new WeldFlaw { Id = "孔", Type = "sdh", X = h.x * 1e3 - 60, Z = h.z * 1e3, Size = 1, Y0 = 0, Y1 = 400 } };
                full.Angle = 60;
                UndtResult f = eng.Compute(full.Job(mode));
                double db = f.Ok ? 20 * Math.Log10(f.PeakValue / a.PeakValue) : double.NaN;
                Console.WriteLine(mode + " 参考孔：局部窗口峰 " + a.PeakValue.ToString("G6") + "，整幅图里同一个孔 " + (f.Ok ? f.PeakValue.ToString("G6") : f.Error) + "（差 " + db.ToString("F3") + " dB）");
                Check(f.Ok && Math.Abs(db) < 0.5, mode + " 整幅图里同一个孔的峰和局部参考差 < 0.5 dB：" + db);
            }

            // 拖动帧耗时：探头 x 每次挪 0.5 mm 的 S 扫（全波型、中档散斑），和纯单波型预览
            foreach (bool all in new[] { true, false })
            {
                var ms = new List<double>();
                var d = new WeldSetup { AllModes = all };
                for (double x = -40; x <= -30; x += 0.5) { d.X = x; UndtResult k = eng.Compute(d.Job("sscan")); if (k.Ok) ms.Add(k.RoundMs); }
                ms.Sort();
                Console.WriteLine("拖动 S 扫（" + (all ? "全波型" : "纯单波型") + "）每帧中位数 " + (ms.Count > 0 ? ms[ms.Count / 2].ToString("F1") : "?") + " ms，最慢 " + (ms.Count > 0 ? ms.Last().ToString("F1") : "?") + " ms（" + ms.Count + " 帧）");
                Check(ms.Count == 21, "拖动的每一帧都应算成");
            }
            eng.Dispose();
            Check(!eng.Compute(s.Job("tfm")).Ok, "关闭后不再算");
        }
        finally { eng.Dispose(); }
    }

    static double MemMb() { var p = Process.GetCurrentProcess(); p.Refresh(); return p.PeakWorkingSet64 / 1048576.0; }

    static double Median(List<double> l) { l.Sort(); return l[l.Count / 2]; }

    static bool SameImage(float[] a, float[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (!(a[i] == b[i] || float.IsNaN(a[i]) && float.IsNaN(b[i]))) return false;
        return true;
    }

    // ABI 3 实算：采集窗起点自动；多视图分图（want_views）21 / 3 张、FMC 命中缓存、内存里按勾选取大和内核按 view_mask 出的图逐位相同；
    // 接触式 S 扫 / TFM / 多视图 / 声场 / A 扫；平板全宽；Ø400 × 400 锻件不爆内存。打印 16 / 64 阵元小图墙单帧、锻件单帧耗时和进程峰值内存
    static void Live3()
    {
        string why = UndtEngine.Check();
        if (why != null) { Console.WriteLine("SKIP ABI 3 实算：" + why); return; }
        var eng = new UndtEngine();
        try
        {
            var s = new WeldSetup();
            UndtResult r = eng.Compute(s.Job("sscan"));
            Check(r.Ok && r.T0 > 0 && Math.Abs(r.AscanT0 - r.T0) < r.AscanDt && r.RayT[0] > r.T0, "采集窗起点自动 > 0、A 扫从 t0 起：t0 " + r.T0 * 1e6 + " µs，A 扫 " + r.AscanT0 * 1e6 + " µs " + r.Error);
            UndtRequest q = s.Job("multiview_tfm");
            UndtResult plain = eng.Compute(q);
            q.Job.want_views = 1;
            UndtResult all = eng.Compute(q);
            Check(all.Ok && all.Views != null && all.Views.Length == 21 && all.ViewIds.SequenceEqual(Enumerable.Range(0, 21)) && all.FmcMs == 0, "有楔块 21 张分图、FMC 命中缓存：" + all.Error + " fmc " + all.FmcMs);
            if (!all.Ok || all.Views == null) return;
            Check(SameImage(all.Image, plain.Image) && SameImage(all.Fuse(s.FusionViews).Image, all.Image), "分图按勾选逐像素取大 = 内核按 view_mask 出的图（逐位）");
            Check(SameImage(all.Fuse(1u << 9).Image, all.Views[9]) && all.Fuse(0).PeakValue == 0, "单看一张就是那张分图；一个不选时空图");
            s.SingleView = 9;
            UndtResult one = eng.Compute(s.Job("multiview_tfm"));
            Check(one.Ok && SameImage(one.Image, all.Views[9]) && Near(one.PeakValue, all.Fuse(1u << 9).PeakValue, 1e-6 * one.PeakValue), "内核单看 T-TL 和分图第 9 张逐位一样");
            s.SingleView = -1;

            // 接触式全模式（SPEC §10.2）
            var c = new WeldSetup { HasWedge = false, A0 = -45, A1 = 45, Angle = 0, X = -10 };
            foreach (string mode in new[] { "sscan", "tfm", "multiview_tfm", "beam_field" })
            {
                UndtRequest cq = c.Job(mode);
                cq.Job.want_views = 1;
                UndtResult cr = eng.Compute(cq);
                Check(cr.Ok, "接触式 " + mode + " 应能算：" + cr.Error);
                if (!cr.Ok) continue;
                if (mode != "beam_field") Check(cr.AscanRf != null && Near(cr.RayExitX * 1e3, -10, 1e-9), "接触式 " + mode + "：有 A 扫，入射点就是阵列中心");
                if (mode == "multiview_tfm") Check(cr.Views != null && cr.ViewIds.SequenceEqual(new[] { 0, 2, 11 }), "接触式多视图 3 张：L-L、L-LL、LL-LL");
            }
            UndtResult cref = eng.Compute(c.ReferenceJob("tfm"), true);
            Check(cref.Ok && cref.PeakValue > 0 && Near(cref.PeakX, 0, 1.5e-3) && Near(cref.PeakZ, 0.015, 1.5e-3), "接触式参考孔：探头正下方 0° 声线上：" + cref.Error + " 峰 (" + cref.PeakX * 1e3 + ", " + cref.PeakZ * 1e3 + ") mm " + cref.PeakValue + " 网格 x0 " + cref.X0 * 1e3 + " z0 " + cref.Z0 * 1e3 + " " + cref.NX + "x" + cref.NZ);

            // 小图墙单帧：16 / 64 阵元多视图 want_views，冷帧 + 探头每帧挪 1 mm 的 3 帧中位数
            foreach (int n in new[] { 16, 64 })
            {
                var d = new WeldSetup { Elements = n, X = -45 };
                var ms = new List<double>();
                double cold = 0;
                for (int k = 0; k < 4; k++)
                {
                    d.X = -45 + k;
                    UndtRequest gq = d.Job("multiview_tfm");
                    gq.Job.want_views = 1;
                    UndtResult gr = eng.Compute(gq);
                    Check(gr.Ok && gr.Views != null && gr.Views.Length == 21, n + " 阵元小图墙应算成：" + gr.Error);
                    if (k == 0) cold = gr.RoundMs; else ms.Add(gr.RoundMs);
                }
                Console.WriteLine(n + " 阵元小图墙（多视图 + 21 张分图）单帧：冷 " + cold.ToString("F0") + " ms，暖 " + Median(ms).ToString("F0") + " ms；进程峰值内存 " + MemMb().ToString("F0") + " MB");
            }

            // 平板：全宽网格；锻件 Ø400 × 400：1 mm 网格 401 × 400，S 扫 / TFM / 多视图都要算成、不爆内存
            var p = new WeldSetup();
            p.ApplyPiece("plate");
            r = eng.Compute(p.Job("tfm"));
            Check(r.Ok && r.NX == 801 && Near(r.X0, -0.1, 1e-12), "平板全宽 TFM：" + r.Error + " " + r.NX);
            var f = new WeldSetup();
            f.ApplyPiece("forging");
            f.D = 400; f.SetWedge(true);   // 内存最重的情形：Ø400 × 400 挂横波楔块（横波晶粒最密）；默认 Ø150 接触式由 UiSmokeTest 实算
            foreach (string mode in new[] { "sscan", "tfm", "multiview_tfm" })
            {
                var sw = Stopwatch.StartNew();
                UndtResult fr = eng.Compute(f.Job(mode));
                Console.WriteLine("锻件 Ø400 × 400 " + mode + "：" + sw.ElapsedMilliseconds + " ms（内核 " + fr.TotalMs.ToString("F0") + " ms，FMC " + fr.FmcMs.ToString("F0") + " ms，t0 " + (fr.T0 * 1e6).ToString("F1") + " µs）；进程峰值内存 " + MemMb().ToString("F0") + " MB");
                Check(fr.Ok && fr.NX == 401 && fr.NZ == 400, "锻件 " + mode + " 应算成（401 × 400）：" + fr.Error + " " + fr.NX + "×" + fr.NZ);
                if (mode == "tfm") Check(fr.FlawsInSection.Contains("#1 平底孔") && fr.PeakValue > 0, "锻件 TFM：平底孔在截面里");
            }
        }
        finally { eng.Dispose(); }
    }

    // 计算后端：环境变量 UNDT_BACKEND 在建 ctx 时生效。cpu 必须是 CPU；有 N 卡时 gpu 与 cpu 对同一组作业（16 / 64 阵元 × S 扫 / TFM / 多视图，
    // 全波型 + 中档散斑 + 默认 4 个缺陷 + 底面）逐像素对拍（相对峰值 < 1e-4），并打印拖动时每帧耗时（探头 x 每帧挪 1 mm，后 3 帧中位数）
    static void Backends()
    {
        if (UndtEngine.Check() != null) { Console.WriteLine("SKIP 后端对拍：没有 dll"); return; }
        try
        {
            Environment.SetEnvironmentVariable("UNDT_BACKEND", "cpu");
            var cpu = new UndtEngine();
            Environment.SetEnvironmentVariable("UNDT_BACKEND", "gpu");
            var gpu = new UndtEngine();
            try
            {
                var s = new WeldSetup();
                // ctx 在第一次 Compute 时建：环境变量要在那时还是对应的值
                Environment.SetEnvironmentVariable("UNDT_BACKEND", "cpu");
                Check(cpu.Compute(s.Job("tfm")).Ok, "CPU 后端应能算");
                Environment.SetEnvironmentVariable("UNDT_BACKEND", "gpu");
                UndtResult g0 = gpu.Compute(s.Job("tfm"));
                Console.WriteLine("后端：UNDT_BACKEND=cpu → " + cpu.Backend + "；UNDT_BACKEND=gpu → " + gpu.Backend);
                Check(cpu.Backend.StartsWith("CPU ("), "UNDT_BACKEND=cpu 应是 CPU：" + cpu.Backend);
                Check(g0.Ok, "UNDT_BACKEND=gpu 也应算成（没 GPU 时回退 CPU）：" + g0.Error);
                // 顶栏 GPU ▾ 菜单：同一个引擎换后端（SetBackend 改环境变量、丢掉 ctx），下一帧按新后端重建；没 N 卡时 auto 和 gpu 一样回落 CPU
                var sw = new UndtEngine();
                try
                {
                    sw.SetBackend("cpu");
                    UndtResult c1 = sw.Compute(s.Job("tfm"));
                    Check(UndtEngine.CpuOnly && c1.Ok && sw.Backend == cpu.Backend, "SetBackend(cpu)：用 CPU 算成：" + sw.Backend);
                    sw.SetBackend("auto");
                    Check(sw.Backend == null && !UndtEngine.CpuOnly, "换了后端 Backend 先清空，等下一帧再定");
                    UndtResult g1 = sw.Compute(s.Job("tfm"));
                    Check(g1.Ok && sw.Backend == gpu.Backend && Near(c1.PeakValue, g1.PeakValue, 1e-4 * c1.PeakValue), "SetBackend(auto)：回到 " + gpu.Backend + "，实际 " + sw.Backend + "，峰值一致");
                }
                finally { sw.Dispose(); }
                if (!gpu.Backend.StartsWith("CUDA: ")) { Console.WriteLine("SKIP GPU 对拍：" + gpu.Backend); return; }
                foreach (int n in new[] { 16, 64 })
                    foreach (string mode in new[] { "sscan", "tfm", "multiview_tfm" })
                    {
                        var d = new WeldSetup { Elements = n, X = -45 };
                        Check(d.Check() == null, n + " 阵元配置应合理：" + d.Check());
                        var ms = new List<double>[] { new List<double>(), new List<double>() };
                        UndtResult[] last = new UndtResult[2];
                        for (int k = 0; k < 4; k++)
                        {
                            d.X = -45 + k;
                            for (int b = 0; b < 2; b++)
                            {
                                UndtResult r = (b == 0 ? cpu : gpu).Compute(d.Job(mode));
                                Check(r.Ok, n + " 阵元 " + mode + (b == 0 ? " CPU" : " GPU") + " 应算成：" + r.Error);
                                if (!r.Ok) return;
                                if (k > 0) ms[b].Add(r.RoundMs);
                                last[b] = r;
                            }
                        }
                        float[] a = last[0].Image, c = last[1].Image;
                        double peak = a.Where(v => !float.IsNaN(v)).Max(v => Math.Abs(v)), err = 0;
                        bool nanSame = true;
                        for (int i = 0; i < a.Length; i++)
                        {
                            if (float.IsNaN(a[i]) != float.IsNaN(c[i])) nanSame = false;
                            else if (!float.IsNaN(a[i])) err = Math.Max(err, Math.Abs(a[i] - c[i]));
                        }
                        Func<List<double>, double> med = l => { l.Sort(); return l[l.Count / 2]; };
                        double mc = med(ms[0]), mg = med(ms[1]);
                        Console.WriteLine(n + " 阵元 " + mode.PadRight(13) + " CPU " + mc.ToString("F1").PadLeft(6) + " ms  GPU " + mg.ToString("F1").PadLeft(6) +
                                          " ms（" + (1000 / mg).ToString("F1") + " fps）  图像相对误差 " + (err / peak).ToString("E2"));
                        Check(nanSame && err < 1e-4 * peak, n + " 阵元 " + mode + " GPU 与 CPU 图像逐像素一致（< 1e-4 峰值）：" + (err / peak).ToString("E2"));
                        Check(Near(last[0].PeakValue, last[1].PeakValue, 1e-4 * last[0].PeakValue), mode + " 峰值一致");
                    }
            }
            finally { cpu.Dispose(); gpu.Dispose(); }
        }
        finally { Environment.SetEnvironmentVariable("UNDT_BACKEND", null); }
    }
}
