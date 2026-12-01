// 界面冒烟测试：双击先到窗口里的两步启动页（WeldForm.Launch：没带文件 / 打不开 → 启动页首页，命令行打开工程 → 工作台）→ 新建工程（选工件、示例缺陷开关）→ 工作台实调 bin\undt.dll；
// 新建 / 打开先只有三维、第一次 F5 才出截面和底部面板；两种布局（三维在上 / 并排，自动按截面形状挑）、分隔条比例各记各的、关窗存布局下次照旧；菜单行 + 功能区（窄了收组）；
// 色标拖柄、发收 / 动态范围框滚轮、最近工程、未保存提示（保存 / 不保存 / 取消）、多边形空腔（多行顶点框、截面 / 三维闭合轮廓、实算）、功能区后端 GPU ▾ / CPU ▾ 换后端、VTK 改布局只画一帧；
// 没有 dll 就只用假结果核对帧序号状态机。覆盖：模型树（节点、摘要、状态点 ● ⚠ ○（最新不画 ✓）、右键 / ＋ / Delete 增删缺陷、洋红高亮）、下拉、实时 / 手动（F5、500 ms 自动转手动）、
// 小图墙、底部面板（A 扫只在 S 扫 / 剖线和图像逐点一致 / 原始 FMC 换阵元对、互易 / 消息跳节点 / 日志、收起成标签条 / 展开）、TFM 不画 S 扫声线、
// 左栏手动收起（图标条，点阶段展开）、最小化和缩到极小不崩、文件 ▾ 新建工程…三种工件、局部成像范围（探头在范围外照样看得见、拖得动）、窄屏 1366×768、旧 .utweld；
// 真机标定回放（契约 v2：导入黄金 .undtcal.json、胶囊、参考孔自回放 0 dB、换探头 = 另一套系统、外推（声程 / 孔径）/ 未验证、复谱减半 −6.02 dB、system / material 详情、存进工程删原档案再打开、解除；要 ABI 4 的 dll）。
// 截图只截程序自己的窗口（窗口放在屏幕外），在 bin\ui_weld_*.png：还没算（fresh）、1440×860 三维在上 / 并排（side）、1366×768 窄屏、21 视图小图墙、圆柱锻件、底部面板收起 / 展开等。
//   build.bat test UiSmokeTest Sim UI Controls
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using UndtSim;

class UiSmokeTest
{
    static int fails;
    static bool scaled;
    static void Check(bool ok, string what) { if (!ok) { Console.WriteLine("FAIL: " + what); fails++; } }

    // 窗口按逻辑尺寸 w × h（× 界面缩放）：UNDT_UI_SCALE=1.5 时 1440×860 就是 2160×1290 像素，比屏幕还大（看高 DPI 下同样的布局）。
    // Form.Size 会被夹到屏幕大小，所以放开 MaximumSize（窗口消息里的最大尺寸跟着它）再直接 SetWindowPos
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    static void Fit(Form f, int w, int h)
    {
        if (!scaled) { f.Size = new Size(w, h); return; }
        f.MaximumSize = new Size(Theme.Px(1600), Theme.Px(1000));
        SetWindowPos(f.Handle, IntPtr.Zero, 0, 0, Theme.Px(w), Theme.Px(h), 0x2 | 0x4 | 0x10);   // NOMOVE | NOZORDER | NOACTIVATE
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);

    const int Piece = WeldSetup.StagePiece, Probe = WeldSetup.StageProbe, Flaws = WeldSetup.StageFlaws, Env = WeldSetup.StageEnv, Area = WeldSetup.StageArea;

    [STAThread]
    static int Main()
    {
        // UNDT_DLL：先加载指定的 undt.dll（bin 里那份被运行中的软件锁着换不了时用；之后 DllImport("undt.dll") 复用这个已加载的模块）
        string pre = Environment.GetEnvironmentVariable("UNDT_DLL");
        if (!string.IsNullOrEmpty(pre) && LoadLibraryW(pre) == IntPtr.Zero) { Console.WriteLine("FAILED: UNDT_DLL 加载不了：" + pre + "（错误 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + "）"); return 2; }
        // UNDT_UI_SCALE：按这个字号倍数渲染（模拟高 DPI），截图看布局用
        string scale = Environment.GetEnvironmentVariable("UNDT_UI_SCALE");
        scaled = !string.IsNullOrEmpty(scale);
        if (scaled) Theme.Init(float.Parse(scale, System.Globalization.CultureInfo.InvariantCulture));
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        new Thread(() => { Thread.Sleep(480000); Console.WriteLine("FAILED: 超时"); Environment.Exit(2); }) { IsBackground = true }.Start();   // 焊缝页要算参考孔、64 阵元小图墙、400 mm 锻件
        string bin = AppDomain.CurrentDomain.BaseDirectory, root = Path.GetDirectoryName(bin.TrimEnd('\\'));

        // 输入框没打字时离开不改值：显示只有 6 位有效数字，模板里楔块密度 1.1799999475479126 读回来会变成 1.18（点一下就「已改」）
        var nb = new NumBox(1.1799999475479126);
        nb.Commit();
        Check(nb.Value == 1.1799999475479126, "没打字离开不该改值：" + nb.Value.ToString("R"));
        nb.Text = "1.5";
        nb.Commit();
        Check(nb.Value == 1.5, "打了字回车应生效：" + nb.Value.ToString("R"));

        WeldForm.RecentPath = Path.Combine(Path.GetTempPath(), "undt_recent_" + Guid.NewGuid().ToString("N") + ".txt");   // 最近工程、布局写临时文件，不碰真实的 %LocalAppData%
        WeldForm.LayoutPath = Path.Combine(Path.GetTempPath(), "undt_layout_" + Guid.NewGuid().ToString("N") + ".txt");
        // 试块库也写临时文件：标定向导那段按「块25 / 块50 / 块75」认采集组（尺寸就是 F13-5/25/3 ~ 75/3）；试块库自己的测试（WeldBlocks）另用一个没有文件的库
        BlockLibrary.FilePath = Path.Combine(Path.GetTempPath(), "undt_blocks_" + Guid.NewGuid().ToString("N") + ".json");
        WizardPrefs.FilePath = Path.Combine(Path.GetTempPath(), "undt_wizard_" + Guid.NewGuid().ToString("N") + ".txt");   // 向导记住的探头、数据文件夹
        BlockLibrary.Save(new[] { 25.0, 50, 75 }.Select(z => new LibBlock { Name = "块" + z, Material = "04Cr13Ni5Mo", D = 50, C = z + 20, Dia = 3, B = z, CbDia = 15, CbDepth = 5, Use = true }).ToList());
        string legacy = Path.Combine(root, "app", "tests", "data", "weld_legacy.utweld");
        Launches(legacy);

        // 仿真工作台：bin\undt.dll 在就实算；不在也打开页面，用假结果核对帧序号状态机
        string undt = UndtEngine.Check();
        if (undt != null) Console.WriteLine("SKIP 焊缝页实算：" + undt + "（只用假结果测帧序号）");
        var wf = WeldForm.Launch(null);
        wf.SavePrompt = q => DialogResult.No;      // 换工程、关窗时不弹「保存修改」框（三种回答在 WeldProject 里逐条测）
        wf.WindowState = FormWindowState.Normal;   // 双击打开是最大化；测试要固定尺寸（1440×860 / 1366×768）、放在屏幕外截图
        wf.StartPosition = FormStartPosition.Manual;
        wf.Location = new Point(-4000, 20);
        wf.ShowInTaskbar = false;
        Fit(wf, 1440, 860);
        wf.Shown += async (s, e) =>
        {
            try
            {
                int fr0 = await WeldStart(wf, bin, legacy, undt == null);                if (undt == null) await RunWeld(wf, bin, fr0);
                else
                {
                    wf.tree.Select(Probe, -1);
                    await Task.Delay(400);
                    Check(wf.view.EmptyText == undt && wf.stateBar.State.Contains(undt) && wf.backendButton.Text == "无引擎 ▾" && wf.drawer.Messages.Items.Any(m => m.Text.Contains(undt))
                        && wf.drawer.Messages.Items.Any(m => m.Text.Contains("第二临界角")), "没有 dll：状态条、消息写原因，只看几何：" + wf.stateBar.State);
                    Shot(wf, Path.Combine(bin, "ui_weld_nodll.png"));
                }
                await WeldTree(wf, bin, undt == null);
                await WeldPolygon(wf, bin, undt == null);
                await WeldBackend(wf, bin, undt == null);
                await WeldTopBar(wf, bin, undt == null);
                await WeldManual(wf, bin, undt == null);
                await WeldFrames(wf);
                await WeldGridFake(wf, bin);
                if (undt == null) { await WeldGridLive(wf, bin); await WeldFixes(wf, bin); }
                await WeldDrawer(wf, bin, undt == null);
                await WeldFold(wf, bin, undt == null);
                await WeldVtk(wf, undt == null);
                await WeldGizmo(wf, bin);
                await WeldMinimize(wf);
                await WeldPieces(wf, bin, undt == null);
                await WeldNarrow(wf, bin);
                WeldCommit(wf);
                await WeldProject(wf, legacy);
                await WeldCalibration(wf, bin, Path.Combine(root, "contracts", "calibration", "golden", "minimal.undtcal.json"), undt == null);
                await WeldBlocks(wf, bin);
                await WeldWizard(wf, bin, undt == null);
            }
            catch (Exception ex) { Console.WriteLine("FAILED: " + ex.Message + "\n" + ex.StackTrace); fails++; }
            wf.SavePrompt = q => DialogResult.No;
            wf.sideLeft = .55;   // 关窗时存进布局文件，LayoutSaved 看下次打开是不是照旧
            wf.SetLayoutPref(1);
            wf.Close();
        };
        Application.Run(wf);
        File.Delete(WeldForm.RecentPath);
        LayoutSaved();
        File.Delete(WeldForm.LayoutPath);
        Console.WriteLine(fails == 0 ? "UI SMOKE TEST PASSED" : fails + " FAILED");
        return fails == 0 ? 0 : 1;
    }

    // 三维里探头的移动把手（建模软件那种）：原点在探头正中，x / y 箭头 + 中间的 xy 方块，大小按屏幕固定；悬停认得出（光标变手、那部分变洋红）；
    // 按住 x 箭头拖 → 探头只沿 x 走，y 箭头 → 只沿 y 走（截面框跟着走），方块 → x、y 一起走；按在别处不认领（照旧转视角）；
    // 探头图层关掉时把手跟着藏、也拖不了。走的是鼠标那几个钩子（Press / Moved / Released / Hover），VTK、WPF 都跑
    static async Task WeldGizmo(WeldForm f, string bin)
    {
        await Idle(f);
        double x0 = f.setup.X, y0 = f.setup.Y;
        double[][] wp = f.setup.WedgeAt(x0);
        Check(Math.Abs(f.gizmoO[0] - (wp.Min(p => p[0]) + wp.Max(p => p[0])) / 2) < 1e-9 && f.gizmoO[1] == y0 && f.gizmoO[2] < 0,
            "把手原点在探头正中（楔块外框中心，x " + f.gizmoO[0].ToString("0.0") + " mm）");
        System.Windows.Point o = default(System.Windows.Point), mx = o, my = o, mq = o;
        System.Windows.Point?[] tips = null;
        System.Windows.Point[] quad = null;
        Func<System.Windows.Point, System.Windows.Point, double, System.Windows.Point> lerp = (a, b, t) => a + (b - a) * t;
        Action shape = () =>
        {
            Check(f.scene.GizmoShape(out o, out tips, out quad) && tips[0] != null && tips[1] != null && quad != null, "默认视角下两根箭头、xy 方块都在");
            mx = lerp(o, tips[0].Value, 0.6); my = lerp(o, tips[1].Value, 0.6);
            mq = new System.Windows.Point(quad.Average(p => p.X), quad.Average(p => p.Y));
        };
        shape();
        double lx = (tips[0].Value - o).Length, max = f.scene.Px(78) + 1;
        Check(lx > f.scene.Px(30) && lx <= max && (tips[1].Value - o).Length <= max, "箭头按屏幕像素定长（x " + lx.ToString("0") + " px，不超过 " + max.ToString("0") + "）");
        Check(f.GizmoAt(mx) == 0 && f.GizmoAt(my) == 1 && f.GizmoAt(mq) == 2 && f.GizmoAt(o) == 2 && f.scene.Hover(mx) && f.gizmoHover == 0,
            "认得出 x 箭头、y 箭头、xy 方块和原点小圆；悬停在 x 箭头上光标变手（" + f.scene.Backend + "）");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_gizmo.png"));
        Check(f.scene.Hover(mq) && f.gizmoHover == 2, "悬停在 xy 方块上认得出");
        Shot(f, Path.Combine(bin, "ui_weld_gizmo_xy.png"));
        Func<double, double, double, System.Windows.Point> at = (x, y, z) => f.scene.ToScreen(x, y, z).Value;
        double[] g = (double[])f.gizmoO.Clone();
        double s0 = f.scene.AlongLine(mx, g[0], g[1], g[2], 1, 0, 0).Value, want = f.setup.ClampX(Math.Round(x0 - 6, 1));
        Check(f.scene.Press(mx), "按住 x 箭头：把手接管这次拖动（不转视角）");
        f.scene.Moved(at(g[0] + s0 - 6, g[1], g[2]));
        Check(Math.Abs(f.setup.X - want) < 0.15 && f.setup.Y == y0 && f.gizmoDrag == 0 && f.stale, "拖 x 箭头 −6 mm：探头 x " + x0 + " → " + f.setup.X + "（应 " + want + "），y 不动，画面过期等新帧");
        f.scene.Released();
        shape();
        g = (double[])f.gizmoO.Clone();
        s0 = f.scene.AlongLine(my, g[0], g[1], g[2], 0, 1, 0).Value;
        double x1 = f.setup.X, wantY = Math.Max(f.setup.YMin, Math.Min(f.setup.YMax, Math.Round(y0 + 8, 1)));
        Check(f.scene.Press(my), "按住 y 箭头");
        f.scene.Moved(at(g[0], g[1] + s0 + 8, g[2]));
        Check(Math.Abs(f.setup.Y - wantY) < 0.15 && f.setup.X == x1 && Math.Abs(f.gizmoO[1] - f.setup.Y) < 1e-9, "拖 y 箭头 +8 mm：探头 y " + y0 + " → " + f.setup.Y + "（应 " + wantY + "），x 不动，把手跟着走");
        f.scene.Released();
        shape();
        g = (double[])f.gizmoO.Clone();
        double[] q0 = f.scene.OnPlane(mq, g[2]);
        double x2 = f.setup.X, y2 = f.setup.Y, wantX2 = f.setup.ClampX(Math.Round(x2 - 4, 1)), wantY2 = Math.Max(f.setup.YMin, Math.Min(f.setup.YMax, Math.Round(y2 - 5, 1)));
        Check(q0 != null && f.scene.Press(mq) && f.gizmoDrag == 2, "按住 xy 方块");
        f.scene.Moved(at(q0[0] - 4, q0[1] - 5, g[2]));
        Check(Math.Abs(f.setup.X - wantX2) < 0.15 && Math.Abs(f.setup.Y - wantY2) < 0.15, "拖 xy 方块（−4, −5）mm：探头 (" + x2 + ", " + y2 + ") → (" + f.setup.X + ", " + f.setup.Y + ")（应 (" + wantX2 + ", " + wantY2 + ")）");
        f.scene.Released();
        // 拖着时左键在窗口外松开（Alt+Tab、弹窗抢走鼠标，收不到松开）：回来不按键移动 → 拖动就地结束，探头不动（WPF 以前会粘住接着挪）
        shape();
        double xs = f.setup.X, ys = f.setup.Y;
        f.scene.PointerDown(mx, true, false);
        Check(f.gizmoDrag == 0, "从鼠标按下那条路按住 x 箭头");
        f.scene.PointerMove(lerp(o, tips[0].Value, 1.8), false, 0, 0);
        Check(f.gizmoDrag == -1 && f.setup.X == xs && f.setup.Y == ys, "左键已经松了（没收到松开）还在移动：拖动结束，探头不动（x " + f.setup.X + "，应 " + xs + "）");
        f.scene.PointerEnd();
        Check(f.gizmoDrag == -1 && !f.scene.Press(new System.Windows.Point(2, 2)), "松手；按在空白处不认领（照旧转视角）");
        shape();
        f.layerBar.SetOn(1, false);
        Check(f.GizmoAt(mx) == -1 && f.GizmoAt(mq) == -1, "探头图层关掉：把手跟着藏，也拖不了");
        f.layerBar.SetOn(1, true);
        f.scene.Hover(null);
        f.setup.X = x0;
        f.setup.Y = y0;
        f.Changed();
        await Idle(f);
    }

    // 关窗时布局写进 %LocalAppData%\UndtSim\layout.txt（测试换成临时文件）；下次打开照旧：布局种类、两种布局各自的分隔条比例、截面只看成像区
    static void LayoutSaved()
    {
        string text = File.Exists(WeldForm.LayoutPath) ? File.ReadAllText(WeldForm.LayoutPath) : "";
        using (var f = new WeldForm())
            Check(text.Contains("layout=1") && text.Contains("sideLeft=0.55") && text.Contains("left=") && text.Contains("areaOnly=0") && f.layoutPref == 1 && f.sideLeft == .55 && !f.Stacked && !f.view.AreaOnly,
                "关窗存布局、下次打开照旧（并排、截面 | 三维 55%、截面不只看成像区）：" + text.Replace("\r\n", " "));
    }

    // 截面图放大：滚轮绕鼠标那一点放大（那一点不动、刻度变细）、放大后拖光标照常、空白处拖动平移（不选角、不调内核）、缩回适配就是原来的画面；
    // 功能区「视图 → 成像区」：适配只包住成像范围（不带楔块），再点回来。截图 ui_weld_zoom.png、ui_weld_area_only.png
    static async Task ZoomChecks(WeldForm f, string bin, int fr)
    {
        WeldView v = f.view;
        RectangleF fit0 = v.World;
        double angle = f.setup.Angle;
        var c = new PointF((float)v.CursorX, (float)v.CursorZ);
        Point mp = Point.Round(v.S(c.X, c.Y));
        v.WheelForTest(mp, 4 * 120);
        PointF under = v.W(mp);
        Check(v.Zoomed && Math.Abs(v.ZoomFactor - Math.Pow(1.25, 4)) < 0.01 && Math.Abs(under.X - c.X) < 0.2 && Math.Abs(under.Y - c.Y) < 0.2 && v.World.Width < fit0.Width / 2,
            "滚轮放大 4 格（×" + v.ZoomFactor.ToString("F2") + "）：鼠标下那一点不动 (" + under.X.ToString("F2") + ", " + under.Y.ToString("F2") + ") ≈ (" + c.X.ToString("F2") + ", " + c.Y.ToString("F2") + ")");
        // 放大后拖光标：照常跟着鼠标
        v.DragForTest(c, new PointF(c.X + 1, c.Y + 1), 4);
        double cx = v.CursorX, cz = v.CursorZ;
        Check(Math.Abs(cx - (c.X + 1)) < 0.2 && Math.Abs(cz - (c.Y + 1)) < 0.2, "放大后拖光标照常：" + cx.ToString("F2") + ", " + cz.ToString("F2"));
        // 空白处（离开光标的两条线、往画面中间去）按住左键拖 60 像素：画面平移 60 / k mm
        mp = Point.Round(v.S(v.CursorX, v.CursorZ));
        Point a = new Point(mp.X + Math.Sign(v.Width / 2 - mp.X) * Theme.Px(40), mp.Y + Math.Sign(v.Height / 2 - mp.Y) * Theme.Px(30));
        RectangleF w0 = v.World;
        v.MouseForTest(a, new Point(a.X + Theme.Px(60), a.Y), 6);
        RectangleF w1 = v.World;
        double want = -Theme.Px(60) * w0.Width / Math.Max(1, v.Width - Theme.Px(90));
        Check(w1.Left < w0.Left - 1 && Math.Abs(w1.Width - w0.Width) < 1e-3 && f.setup.Angle == angle && f.frames == fr && !f.engine.Busy,
            "放大后空白处拖动：画面平移（左边 " + w0.Left.ToString("F1") + " → " + w1.Left.ToString("F1") + " mm，约 " + want.ToString("F1") + "）、不选角、不调内核");
        Tidy(f, "截面放大");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_zoom.png"));
        v.WheelForTest(mp, -40 * 120);
        RectangleF back = v.World;
        Check(!v.Zoomed && Math.Abs(back.Left - fit0.Left) < 1e-3 && Math.Abs(back.Right - fit0.Right) < 1e-3 && Math.Abs(back.Top - fit0.Top) < 1e-3 && Math.Abs(back.Bottom - fit0.Bottom) < 1e-3,
            "缩回去：回到原来的画面（包住成像范围和楔块）");
        // 功能区「成像区」：适配只包住成像范围（四边留 1 mm）；再点回来
        f.areaButton.PerformClick();
        double[] ar = f.setup.Area;
        RectangleF ao = v.World;
        Check(v.AreaOnly && f.areaButton.Checked && Math.Abs(ao.Left - (ar[0] - 1)) < 1e-3 && Math.Abs(ao.Right - (ar[1] + 1)) < 1e-3 && Math.Abs(ao.Top - (ar[2] - 1)) < 1e-3 && Math.Abs(ao.Bottom - (ar[3] + 1)) < 1e-3,
            "视图 → 成像区：截面只包住成像范围 " + ao.Left.ToString("F1") + " ~ " + ao.Right.ToString("F1") + " × " + ao.Top.ToString("F1") + " ~ " + ao.Bottom.ToString("F1") + " mm");
        Tidy(f, "截面只看成像区");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_area_only.png"));
        f.areaButton.PerformClick();
        Check(!v.AreaOnly && !f.areaButton.Checked && Math.Abs(v.World.Left - fit0.Left) < 1e-3, "再点「成像区」：回到包住成像范围和楔块");
    }

    // 双击 UndtSim.exe：没带文件先到启动页（窗口最大化，还没起内核）；命令行给旧 .utweld 直接打开进工作台、记进最近工程；给坏文件停在启动页、原因写在底下
    static void Launches(string legacy)
    {
        using (WeldForm f = WeldForm.Launch(null))
            Check(f.onStart && f.file == null && f.launchError == null && f.Text == "UNDT Sim" && f.WindowState == FormWindowState.Maximized, "无参启动：先到启动页、窗口最大化：" + f.Text + " / " + f.WindowState);
        using (WeldForm f = WeldForm.Launch(legacy))
            Check(!f.onStart && f.file == legacy && f.launchError == null && f.setup.X == -35 && f.setup.Piece == "weld" && f.Text == "UNDT Sim · weld_legacy"
                && string.Equals(WeldForm.RecentFiles().FirstOrDefault(), Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase), "命令行打开旧 .utweld：直接进工作台、记进最近工程：" + f.Text);
        string bad = Path.Combine(Path.GetTempPath(), "undt_bad_" + Guid.NewGuid().ToString("N") + ".undt");
        File.WriteAllText(bad, "乱写的");
        try
        {
            using (WeldForm f = WeldForm.Launch(bad))
                Check(f.onStart && f.file == null && f.launchError != null && f.launchError.Contains("不是 UNDT 工程文件"), "命令行给坏文件：停在启动页，原因留着显示：" + f.launchError);
        }
        finally { File.Delete(bad); }
    }

    // 无参启动：窗口里先是启动页首页（不发内核）—— 大标题、「+ 新建工程」「打开工程…」并排、下面同宽的最近工程卡片（命令行打开过的旧 .utweld 等），没有示例区、没有工件卡片；
    // 最近工程空着：卡片里一行灰字；文件不在了：温和提示、从列表去掉。+ 新建工程 → 第 2 步（三张等高卡片 + 「包含示例缺陷」开关，默认关），← 返回回首页；1366×768 两步都不挤。
    // 开关关着点对接焊缝 → 工作台，0 个缺陷、照常出图、右边有色标；再「文件 ▾ → 新建工程…」开关打开点对接焊缝：4 个缺陷的示例（后面的测试都在它上面）。
    // 截图 ui_weld_start（首页，有最近工程）/ start_empty（最近工程空着）/ start_new（第 2 步）/ start_small（1366×768，开关开着）/ blank.png
    static async Task<int> WeldStart(WeldForm f, string bin, string legacy, bool live)
    {
        await Task.Delay(300);
        StartView sv = f.startView;
        Check(f.onStart && sv.Visible && !sv.Choosing && !f.cols.Visible && !f.topBar.Visible && !f.stateBar.Visible && f.Text == "UNDT Sim" && f.frames == 0 && !f.engine.Busy && f.engine.Computed == 0, "无参启动：停在启动页首页，不发内核");
        Check(Kinds(sv) == "new open recent" && sv.Items.Any(i => i.Kind == StartView.RecentKind && string.Equals(i.Arg, Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase)),
            "首页只有新建工程、打开工程…、最近工程（命令行打开过的旧 .utweld），没有示例区和工件卡片：" + Kinds(sv));
        string demo = Path.Combine(Path.GetTempPath(), "undt_demo_" + Guid.NewGuid().ToString("N"));   // 截图里多两个像样的最近工程
        Directory.CreateDirectory(demo);
        string[] demos = { Path.Combine(demo, "焊缝 V 坡口 A 区" + WeldSetup.Ext), Path.Combine(demo, "锻件 Ø150 平底孔" + WeldSetup.Ext) };
        WeldSetup.New("weld").Save(demos[0]);
        WeldSetup.New("forging").Save(demos[1]);
        foreach (string p in demos) WeldForm.Remember(p, true);
        f.ShowStart();
        Check(sv.Items.Count(i => i.Kind == StartView.RecentKind) == 3 && sv.LayoutCheck() == null, "首页排版（3 个最近工程；按钮和卡片同宽对齐）：" + sv.LayoutCheck());
        Shot(f, Path.Combine(bin, "ui_weld_start.png"));
        string keep = WeldForm.RecentPath;
        WeldForm.RecentPath = keep + ".none";   // 还没有最近工程的样子
        f.ShowStart();
        Check(!sv.Items.Any(i => i.Kind == StartView.RecentKind) && sv.LayoutCheck() == null, "最近工程空着：排版照常：" + sv.LayoutCheck());
        Shot(f, Path.Combine(bin, "ui_weld_start_empty.png"));
        WeldForm.RecentPath = keep;
        foreach (string p in demos) WeldForm.Remember(p, false);
        Directory.Delete(demo, true);
        string gone = Path.Combine(Path.GetTempPath(), "undt_gone_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        WeldForm.Remember(gone, true);
        f.ShowStart();
        sv.ClickForTest(StartView.RecentKind, gone);
        await Task.Delay(200);
        Check(f.onStart && sv.Note.Contains("找不到") && !sv.Items.Any(i => i.Arg == gone) && !WeldForm.RecentFiles().Contains(gone), "最近工程的文件不在了：还在启动页，提示一句、从列表去掉：" + sv.Note);

        sv.ClickForTest(StartView.NewKind);
        Check(f.onStart && sv.Choosing && Kinds(sv) == "back piece switch" && sv.Note == ""
            && sv.Items.Where(i => i.Kind == StartView.PieceKind).Select(i => i.Arg).SequenceEqual(new[] { "weld", "plate", "forging" })
            && sv.Examples.Visible && !sv.Examples.On && f.engine.Computed == 0, "+ 新建工程 → 第 2 步：← 返回、三张工件卡片、「包含示例缺陷」（默认关），还不发内核：" + Kinds(sv));
        Check(sv.LayoutCheck() == null, "第 2 步排版（三张卡片等高、顶对齐、居中）：" + sv.LayoutCheck());
        Shot(f, Path.Combine(bin, "ui_weld_start_new.png"));
        sv.ClickForTest(StartView.SwitchKind);
        Check(sv.Examples.On, "点「包含示例缺陷」的字也切换开关");
        Fit(f, 1366, 768);
        await Task.Delay(200);
        Check(sv.LayoutCheck() == null, "1366×768 第 2 步排版：" + sv.LayoutCheck());
        Shot(f, Path.Combine(bin, "ui_weld_start_small.png"));
        sv.ClickForTest(StartView.BackKind);
        Check(f.onStart && !sv.Choosing && !sv.Examples.Visible && sv.LayoutCheck() == null, "← 返回：回到首页；1366×768 首页排版：" + sv.LayoutCheck());
        Fit(f, 1440, 860);
        await Task.Delay(200);
        sv.ClickForTest(StartView.NewKind);
        sv.ClickForTest(StartView.SwitchKind);
        Check(sv.Choosing && !sv.Examples.On, "开关这次运行里记着，再点一下关掉（空白工程）");
        var sw = Stopwatch.StartNew();
        sv.ClickForTest(StartView.PieceKind, "weld");
        await Task.Delay(300);
        Check(!f.onStart && f.cols.Visible && !sv.Visible && f.setup.Piece == "weld" && f.setup.Flaws.Count == 0 && f.tree.Rows.Count == 5 && f.tree.Rows[2].Text == "缺陷 (0)"
            && f.propText == "属性 · 工件" && f.Text == "UNDT Sim · 未命名 · 对接焊缝" && !f.modified, "新建空白对接焊缝：进工作台，0 个缺陷，选中工件：" + f.Text + " / " + f.propText);
        Check(!f.narrow && !f.tree.Compact && f.drawer.Open && f.show3d && f.layoutPref == 0 && f.Stacked && f.leftSplit.Panel1.Controls.Contains(f.tree) && !f.leftSplit.Panel2Collapsed,
            "1440×860 常规布局：左栏模型树在上、属性在下；焊缝截面宽扁，自动用「三维在上」：" + f.Arrangement);
        Check(f.setup.Speckle == 0 && f.tree.Rows[3].Summary == "散斑 无" && f.hot == -1 && !f.view.HotSurface && !Shows(f, "UNDT Sim") && !All<Label>(f.topBar).Any(l => l.Text.Contains("UNDT") || l.Text.Contains("未命名"))
            && f.menuButtons.Select(b => b.Text).SequenceEqual(new[] { "文件 ▾", "视图 ▾", "标定 ▾", "工具 ▾" }) && f.ribbon.Groups.Select(g => g.Name).SequenceEqual(new[] { "工程", "模型", "计算", "成像", "色窗", "视图", "输出" }),
            "空白工程：没有散斑；选中工件不把整块板子染成洋红；菜单行「文件 / 视图 / 标定 / 工具 ▾」+ 功能区七组，不重复标题栏里的「UNDT Sim」和工程名：" + f.tree.Rows[3].Summary + " / hot " + f.hot);
        TopBarTidy(f, "1440×860 空白焊缝");
        Check(f.lookBar.Selected == 4 && f.lookBar.Parent == f.sceneBar.LeftGroup && f.sceneBar.LeftGroup.Controls.IndexOf(f.lookBar) == 0,
            "三维视口底下：显示方式是一排 5 个图标（默认剖切），排在最前，不是下拉框");
        if (live)
        {
            Check(f.fresh && f.scenePane.Visible && !f.imgPane.Visible && !f.drawer.Visible && f.freshNote.Visible && f.FreshText.Contains("实时重算") && f.frames == 0 && f.engine.Computed == 0
                && f.stateBar.State == "实时 · 还没计算（▶ 计算 / F5）" && f.calcButton.Primary && f.calcButton.Enabled && f.view3dButton.Checked && !f.panelButton.Checked,
                "新建：还没算，只有三维铺满图形区（没有截面、底部面板），不发内核；▶ 计算蓝底：" + f.stateBar.State + " / " + f.Arrangement);
            f.ToggleView(1);
            f.view3dButton.PerformClick();
            Check(f.show3d && f.ViewOn(1) && !f.view3dButton.Enabled && !f.sectionButton.Enabled,
                "还没算：功能区「三维」「截面图」灰着；点「三维」不把三维悄悄记成关（原来 F5 后三维突然没了，还存进布局文件）");
            await Task.Delay(400);
            Check(f.frames == 0 && f.engine.Computed == 0 && !f.engine.Busy, "实时模式下还没算也不自己算（等 ▶ 计算）");
            Shot(f, Path.Combine(bin, "ui_weld_fresh.png"));
            sw.Restart();
            Check(f.KeyForTest(Keys.F5), "F5 是快捷键");
            Check(!f.fresh && f.imgPane.Visible && f.drawer.Visible && f.scenePane.Visible && !f.freshNote.Visible
                && f.scenePane.Parent == f.gfx.Panel1 && f.pair.Parent == f.gfx.Panel2 && f.imgPane.Parent == f.pair.Panel1 && f.drawer.Parent == f.pair.Panel2,
                "第一次 F5：截面、底部面板出来 —— 三维在上整宽，下面截面 | 底部面板：" + f.Arrangement);
            UndtResult r = await WeldFrame(f, "sscan", 0);
            Console.WriteLine("空白焊缝首帧（参考孔 + S 扫）共 " + sw.ElapsedMilliseconds + " ms，状态条「" + f.stateBar.State + "」");
            Check(r != null && r.FlawsInSection.Length == 0 && r.PeakValue > 0 && f.view.BarScale[0] == -60 && f.view.BarScale[1] >= 24, "空白焊缝照常出图（底面回波），右边色标 −60 ~ +24 dB 以上");
            Check(f.show3d && f.scenePane.Visible && f.view3dButton.Enabled && f.view3dButton.Checked && f.sectionButton.Enabled, "算过以后：三维还在，「三维」「截面图」能点");
            double top = f.gfx.SplitterDistance / (double)(f.gfx.Height - f.gfx.SplitterWidth), left = f.pair.SplitterDistance / (double)(f.pair.Width - f.pair.SplitterWidth);
            Check(Math.Abs(top - .6) < .01 && Math.Abs(left - .5) < .01 && f.panelButton.Checked, "三维在上的默认比例：三维占图形区 60%，下排截面 | 底部面板各半：" + top.ToString("F3") + " / " + left.ToString("F3"));
        }
        else Check(!f.fresh && f.imgPane.Visible, "没有 dll：不等计算，直接出截面看几何（截面上写原因）");
        Tidy(f, "空白焊缝");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_blank.png"));
        int fr = f.frames;
        await NewVia(f, "weld", true);
        Check(f.setup.Flaws.Count == 4 && f.tree.Flaw == 0 && f.propText == "属性 · #1 未熔合" && f.stateBar.Note == "示例：对接焊缝", "新建工程 → 开关打开点对接焊缝：4 个缺陷的示例，选中 #1：" + f.stateBar.Note);
        return fr;
    }

    /// <summary>启动页当前这一步有哪几种热区（按出现顺序去重）。</summary>
    static string Kinds(StartView sv) { return string.Join(" ", sv.Items.Select(i => i.Kind).Distinct()); }

    /// <summary>工作台「文件 ▾ → 新建工程…」→ 启动页第 2 步，开关拨到 examples、点 piece 卡片，等回到工作台。</summary>
    static async Task NewVia(WeldForm f, string piece, bool examples)
    {
        f.FileItem("新建工程…").PerformClick();
        Check(f.onStart && f.startView.Choosing && !f.cols.Visible, "文件 ▾ → 新建工程…：到启动页第 2 步");
        f.startView.Examples.On = examples;
        f.startView.ClickForTest(StartView.PieceKind, piece);
        for (int t = 0; t < 100 && f.onStart; t++) await Task.Delay(20);
        Check(!f.onStart && f.cols.Visible && f.setup.Piece == piece && (f.setup.Flaws.Count > 0) == examples, "新建 " + piece + (examples ? "（示例缺陷）" : "（空白）") + "：回到工作台");
    }

    static System.Collections.Generic.IEnumerable<T> All<T>(Control c) where T : Control
    {
        foreach (Control k in c.Controls)
        {
            if (k is T) yield return (T)k;
            foreach (T x in All<T>(k)) yield return x;
        }
    }

    static bool Shows(WeldForm f, string label) { Application.DoEvents(); return All<Label>(f).Any(l => l.Visible && l.Text == label); }

    /// <summary>属性页上名字是 name 的数值框。</summary>
    static NumBox Box(WeldForm f, string name) { return All<NumBox>(f.page).FirstOrDefault(b => b.AccessibleName == name); }

    static ToolStripItem Item(ToolStrip m, string text) { return m.Items.Cast<ToolStripItem>().First(i => i.Text == text); }

    /// <summary>等焊缝页收到模式为 mode 的新一帧（frames 超过 after）、内核空下来、画面不过期（最新那一帧已经显示：内核算完到界面线程显示之间
    /// 还隔着一条消息，只看「内核空了」会拿到上一帧 —— 实测偶发过一次，自定义成像范围那步拿到了改范围之前的帧）；第一次要算参考孔。</summary>
    static async Task<UndtResult> WeldFrame(WeldForm f, string mode, int after)
    {
        if (f.fresh) f.ComputeNow();   // 新建 / 打开的工程还没算（只有三维）：按一下 ▶ 计算（「还没算」本身在 WeldStart、WeldPieces 里测）
        for (int t = 0; t < 600; t++)
        {
            if (f.frames > after && f.result != null && f.result.Mode == mode && !f.engine.Busy && !f.stale) return f.result;
            await Task.Delay(100);
        }
        Check(false, "焊缝页没等到 " + mode + " 的结果：" + f.stateBar.State);
        return null;
    }

    static async Task Idle(WeldForm f) { for (int t = 0; t < 600 && f.engine.Busy; t++) await Task.Delay(50); }

    /// <summary>剖线页的两条线和当前帧图像过十字光标的那一行 / 一列逐点一致（NaN 也一致），标题写着光标的 z / x。</summary>
    static void CheckProfiles(WeldForm f, string where)
    {
        UndtResult r = f.result;
        int iz = (int)Math.Round((f.view.CursorZ / 1e3 - r.Z0) / r.DZ), ix = (int)Math.Round((f.view.CursorX / 1e3 - r.X0) / r.DX);
        ProfileView h = f.drawer.RowProfile, v = f.drawer.ColProfile;
        Check(h.Raw != null && h.Raw.SequenceEqual(r.Image.Skip(iz * r.NX).Take(r.NX)) && v.Raw != null && v.Raw.SequenceEqual(Enumerable.Range(0, r.NZ).Select(i => r.Image[i * r.NX + ix]))
            && h.Title == "横剖线 z = " + Theme.Num(f.view.CursorZ, "0.0") + " mm" && v.Title == "竖剖线 x = " + Theme.Num(f.view.CursorX, "0.0") + " mm",
            where + "：剖线和当前帧图像过光标的行 / 列逐点一致：" + h.Title + " / " + v.Title);
    }

    /// <summary>布局自查：模型树的名字没被截断、属性页左右不挤、功能区各组不重叠也不出界。</summary>
    static void Tidy(WeldForm f, string where)
    {
        Application.DoEvents();
        string clip = f.tree.Clipped(), lap = f.page.Overlap(), rib = f.ribbon.Check();
        Check(clip == null, where + "：模型树的名字被截断：" + clip);
        Check(lap == null, where + "：属性页这一行挤到一起或出界：" + lap);
        Label cut = All<Label>(f.page).FirstOrDefault(l => !l.AutoSize && l.Text.Length > 0 && TextRenderer.MeasureText(l.Text, l.Font).Width > l.Width);
        Check(cut == null, where + "：属性页上的字放不下（单位列）：" + (cut != null ? cut.Text : ""));
        NumBox nb = All<NumBox>(f.page).FirstOrDefault(b => b.Visible && TextRenderer.MeasureText(b.Text, b.Font, Size.Empty, TextFormatFlags.NoPadding).Width + Theme.Px(3) > b.ClientSize.Width);   // 编辑框自己左右还有 1~2 px 边距
        Check(nb == null, where + "：属性页数值框里的数显示不全：" + (nb != null ? nb.AccessibleName + " = " + nb.Text + "（框 " + nb.ClientSize.Width + " px）" : ""));
        Check(rib == null, where + "：功能区重叠或出界：" + rib);
        ToolRow sb = f.sceneBar;
        Check(!sb.Visible || sb.LeftGroup.Right <= sb.Width, where + "：三维工具条（显示方式 ⌄ | 视角 | 图层 | 导出）出界：到 " + sb.LeftGroup.Right + " / " + sb.Width);
        Rectangle cb = f.view.BarBounds;   // 色标和最宽的刻度字「−120」都在截面图控件里
        Check(cb.Height > Theme.Px(40) && cb.Right + Theme.Px(5) + TextRenderer.MeasureText("−120", Theme.Tick).Width <= f.view.Width, where + "：色标放不下：" + cb + " / " + f.view.Width);
    }

    // 焊缝页：首帧 S 扫（Y = 220 截面：未熔合 + 气孔，固定增益相对参考孔）→ 拖十字光标（不重算、一帧以内、A 扫光标跟着）→ 拖楔块撞焊趾
    // → → 键换截面（气孔出去）→ 选中缺陷节点（洋红）→ TFM / 多视图 / 声场 → 纵波 → 双击放大。截图 ui_weld_*.png
    static async Task RunWeld(WeldForm f, string bin, int after)
    {
        var sw = Stopwatch.StartNew();
        UndtResult r = await WeldFrame(f, "sscan", after);
        if (r == null) return;
        Console.WriteLine("示例焊缝首帧（参考孔已有）" + sw.ElapsedMilliseconds + " ms，" + f.fsText + "，状态条「" + f.stateBar.State + "」");
        Check(r.FlawsInSection.SequenceEqual(new[] { "#1 未熔合", "#4 气孔" }) && f.view.InSection.SequenceEqual(new[] { 0, 3 }), "Y = 220 截面：未熔合 + 气孔（内核判的），实际 " + string.Join(",", r.FlawsInSection));
        Check(f.fsText != null && f.fsText.StartsWith("采样率 ") && f.fsText.Contains("MHz") && f.drawer.Messages.Items.Any(m => m.Text == f.fsText && m.Level == MessageList.Info), "实际采样率进消息（说明）：" + f.fsText);
        Check(f.refs.Count == 1 && f.stateBar.Readout.StartsWith("峰值 +"), "固定增益：峰值相对 Φ2 参考孔（未熔合比它强）：" + f.stateBar.Readout);
        Check((f.stateBar.State.StartsWith("实时 · GPU · ") || f.stateBar.State.StartsWith("实时 · CPU · ")) && f.stateBar.State.EndsWith(" ms · 最新"), "状态条：实时 · 后端 · 耗时 · 最新：" + f.stateBar.State);
        Check(f.backendButton.Text == (f.engine.Backend.StartsWith("CUDA") ? "GPU ▾" : "CPU ▾"), "顶栏后端：" + f.backendButton.Text + "（" + f.engine.Backend + "）");
        Check(r.AscanRf != null && f.drawer.Title == "A 扫 60°" && f.drawer.ReadoutText.StartsWith("深度 ") && f.drawer.ReadoutText.Contains(" µs") && f.drawer.ReadoutText.Contains("幅值 "),
            "抽屉里是 60° 的 A 扫，读数深度 · 时刻 · 幅值：" + f.drawer.Title + " · " + f.drawer.ReadoutText);
        Check(!double.IsNaN(f.view.CursorX) && Math.Abs(f.view.CursorX - r.PeakX * 1e3) < 1e-6, "十字光标先放在峰值上");
        Check(f.modeSeg.Visible && f.dispSeg.Visible && f.gainSeg.Visible && !f.viewButton.Visible && !f.layoutSeg.Visible && !f.allButton.Visible && !f.modeSeg.Folded,
            "功能区「成像」「色窗」：成像模式、包络 / 射频、增益在，多视图那几样藏着");
        Check(f.view.ShowRay && f.drawer.Tab == Drawer.AscanTab && f.drawer.Shows(Drawer.AscanTab) && f.drawer.Shows(Drawer.ProfileTab) && f.drawer.Shows(Drawer.FmcTab),
            "S 扫：截面上画所选角度的声线；抽屉 A 扫 | 剖线 | 原始 FMC，默认 A 扫");
        Tidy(f, "常规屏焊缝");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_sscan.png"));

        int fr = f.frames;
        double t0 = f.ascan.CursorTime;
        var c = new PointF((float)f.view.CursorX, (float)f.view.CursorZ);
        var d = Stopwatch.StartNew();
        f.view.DragForTest(c, new PointF(c.X - 3, c.Y + 4), 10);
        double per = d.Elapsed.TotalMilliseconds / 10;
        Console.WriteLine("焊缝页拖十字光标：每步 " + per.ToString("F1") + " ms");
        Check(per < 16, "拖光标每步要在一帧（16 ms）以内：" + per.ToString("F1") + " ms");
        Check(Math.Abs(f.ascan.CursorTime - t0) > 0.1 && f.frames == fr && !f.engine.Busy, "拖光标：A 扫时间光标跟着动、不发给引擎");
        await ZoomChecks(f, bin, fr);

        // 剖线页：过光标的横 / 竖剖线就是当前帧图像那一行 / 一列（拖光标时内存里切，不调内核）
        Drawer dw = f.drawer;
        dw.Tab = Drawer.ProfileTab;
        CheckProfiles(f, "拖过光标");
        c = new PointF((float)f.view.CursorX, (float)f.view.CursorZ);
        d.Restart();
        f.view.DragForTest(c, new PointF(c.X + 2, c.Y - 3), 10);
        per = d.Elapsed.TotalMilliseconds / 10;
        Console.WriteLine("剖线页开着拖十字光标：每步 " + per.ToString("F1") + " ms");
        Check(per < 16 && f.frames == fr && !f.engine.Busy, "剖线页开着拖光标：每步一帧以内、不发给引擎：" + per.ToString("F1") + " ms");
        CheckProfiles(f, "剖线页开着拖光标");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_profile.png"));

        // 原始 FMC 页：N² 道里按（发, 收）挑一道，换阵元对只在内存里取；互易对 (3, 12) 与 (12, 3) 一样；rx = tx；阵元数变少时发 / 收夹回 1 ~ N
        dw.Tab = Drawer.FmcTab;
        UndtResult cur = f.result;
        Check(cur.Fmc != null && cur.FmcEl == 16 && cur.FmcNt > 0 && dw.TxBox.Max == 16 && dw.Fmc.Trace != null && dw.Fmc.Trace.SequenceEqual(cur.FmcTrace(0, 0)),
            "原始 FMC：16 × 16 道，默认看 (1, 1)");
        Action<NumBox, int> type = (b, v) => { b.Text = v.ToString(); b.Commit(); };
        type(dw.TxBox, 3); type(dw.RxBox, 12);
        float[] a312 = dw.Fmc.Trace;
        type(dw.TxBox, 12); type(dw.RxBox, 3);
        float[] a123 = dw.Fmc.Trace;
        double fpeak = cur.Fmc.Max(v => Math.Abs(v)), asym = a312.Zip(a123, (p, q) => (double)Math.Abs(p - q)).Max();
        Console.WriteLine("原始 FMC 页互易：max |(3, 12) − (12, 3)| = " + (asym / fpeak).ToString("E1") + " × FMC 峰值");
        Check(a312.SequenceEqual(cur.FmcTrace(2, 11)) && a123.SequenceEqual(cur.FmcTrace(11, 2)) && !a312.SequenceEqual(cur.FmcTrace(0, 0)) && asym <= 1e-4 * fpeak && f.frames == fr && !f.engine.Busy,
            "换阵元对：波形跟着变、不发给引擎；(3, 12) 与 (12, 3) 互易");
        dw.SameSwitch.Flip();
        Check(dw.RxBox.Value == 12 && !dw.RxBox.Parent.Enabled && dw.Fmc.Trace.SequenceEqual(cur.FmcTrace(11, 11)), "rx = tx：收跟着发、收的框灰掉");
        type(dw.TxBox, 16);
        Check(dw.RxBox.Value == 16 && dw.Fmc.Trace.SequenceEqual(cur.FmcTrace(15, 15)), "rx = tx：改发，收跟着");
        dw.SameSwitch.Flip();
        type(dw.RxBox, 5);
        // 发 / 收框上滚轮、有焦点时 ↑ / ↓：一格一个阵元、马上换波形，夹在 1 ~ N；方向键不被当成挪探头
        double px0 = f.setup.X;
        dw.TxBox.WheelForTest(-120);
        Check(dw.TxBox.Value == 15 && dw.Fmc.Trace.SequenceEqual(cur.FmcTrace(14, 4)), "发 tx 上往下滚一格：16 → 15，波形跟着换");
        dw.TxBox.WheelForTest(120); dw.TxBox.WheelForTest(120);
        Check(dw.TxBox.Value == 16 && dw.Fmc.Trace.SequenceEqual(cur.FmcTrace(15, 4)), "滚过头夹在 16");
        dw.RxBox.Focus();
        Check(!f.KeyForTest(Keys.Up) && f.setup.X == px0, "收 rx 有焦点：↑ 不被工作台当成挪探头");
        dw.RxBox.KeyForTest(Keys.Up);
        Check(dw.RxBox.Value == 6 && dw.Fmc.Trace.SequenceEqual(cur.FmcTrace(15, 5)) && f.frames == fr, "收 rx ↑：5 → 6，不发内核");
        dw.RxBox.KeyForTest(Keys.Down);
        f.ActiveControl = null;
        // 动态范围框：滚轮一格 ±2 dB、马上重画；属性页的输入框不吃滚轮（滚属性面板时不误改参数）
        f.rangeBox.WheelForTest(120);
        Check(f.rangeBox.Value == 42 && f.view.RangeDb == 42 && f.drawer.RowProfile.DbTop == 6, "动态范围框滚轮 +2：42 dB，主图跟着");
        f.rangeBox.WheelForTest(-120);
        f.tree.Select(Probe, -1);
        NumBox els = Box(f, "阵元数");
        els.WheelForTest(120);
        Check(f.rangeBox.Value == 40 && els.Value == 16 && f.setup.Elements == 16, "属性页的输入框不吃滚轮");
        f.tree.Select(Flaws, 0);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_fmc.png"));
        fr = f.frames;
        f.setup.Elements = 8;
        f.Changed();
        r = await WeldFrame(f, "sscan", fr);
        Check(r != null && r.FmcEl == 8 && dw.TxBox.Value == 8 && dw.RxBox.Value == 5 && dw.TxBox.Max == 8 && dw.Fmc.Trace != null && dw.Fmc.Trace.SequenceEqual(r.FmcTrace(7, 4)),
            "阵元数 16 → 8：发 16 夹回 8，收 5 不动：" + dw.TxBox.Value + " / " + dw.RxBox.Value);
        fr = f.frames;
        f.setup.Elements = 16;
        f.Changed();
        r = await WeldFrame(f, "sscan", fr);
        dw.Tab = Drawer.AscanTab;
        fr = f.frames;

        f.tree.Select(Probe, -1);   // 探头页：位置框跟着拖
        double[][] w = f.setup.WedgeAt(f.setup.X);
        var grab = new PointF((float)w.Average(p => p[0]), (float)(w.Average(p => p[1]) * 0.5));
        sw.Restart();
        f.view.DragForTest(grab, new PointF(grab.X + 60, grab.Y), 12);
        Check(Math.Abs(f.setup.X - f.setup.MaxX) < 0.06 && Math.Abs(f.xBox.Value - f.setup.X) < 0.01, "拖楔块撞到焊趾就停，位置框跟着：" + f.setup.X + " / " + f.setup.MaxX);
        r = await WeldFrame(f, "sscan", fr);
        Console.WriteLine("拖楔块到最后一帧 " + sw.ElapsedMilliseconds + " ms（期间收到 " + (f.frames - fr) + " 帧；最后一帧 " + (r != null ? r.RoundMs.ToString("F0") : "?") + " ms）");
        Check(r != null && Math.Abs(r.RayExitX * 1e3 - f.setup.ExitX(f.setup.Angle, f.setup.X)) < 1e-6 && !f.stale, "松手后显示的是最终位置那一帧（按用户设置补算）");
        Shot(f, Path.Combine(bin, "ui_weld_drag.png"));

        fr = f.frames;
        int before = f.seq;
        f.Nudge(Keys.Right);
        Check(f.setup.Y == 222 && f.yBox.Value == 222 && f.seq > before && f.stale && f.view.Stale, "→ 键沿焊缝挪 2 mm：防抖等待期间画面就标过期");
        r = await WeldFrame(f, "sscan", fr);
        Check(r != null && r.FlawsInSection.SequenceEqual(new[] { "#1 未熔合" }) && !f.stale, "Y = 222：气孔（半径 1）出了截面");

        // 选中缺陷节点：截面、三维里洋红标出那一条（不用先点进输入框）；输入框有焦点时照旧
        f.tree.Select(Flaws, 0);
        await Task.Delay(200);
        Check(f.hot == WeldForm.HotFlaw && f.view.HotFlaw == 0 && f.propText == "属性 · #1 未熔合", "选中 #1：截面、三维里洋红标出：" + f.hot);
        f.flawBoxes[0].Focus();
        await Task.Delay(200);
        Check(f.hot == WeldForm.HotFlaw && f.view.HotFlaw == 0, "#1 的输入框有焦点：还是标 #1");
        Shot(f, Path.Combine(bin, "ui_weld_hot.png"));
        f.ActiveControl = null;

        // 改参数接着算，状态条不留旧提示
        fr = f.frames;
        f.Changed();
        r = await WeldFrame(f, "sscan", fr);
        Check(r != null && f.stateBar.Note == "" && f.stateBar.State.EndsWith("最新"), "改参数后接着算：" + f.stateBar.State + " " + f.stateBar.Note);

        foreach (var m in new[] { Tuple.Create(1, "tfm"), Tuple.Create(2, "multiview_tfm"), Tuple.Create(3, "beam_field") })
        {
            fr = f.frames;
            sw.Restart();
            f.modeSeg.Selected = m.Item1;
            r = await WeldFrame(f, m.Item2, fr);
            Console.WriteLine("焊缝页切到 " + m.Item2 + "：" + sw.ElapsedMilliseconds + " ms（最后一帧 " + (r != null ? r.RoundMs.ToString("F0") : "?") + " ms）");
            Check(f.viewButton.Visible == (m.Item1 == 2) && f.layoutSeg.Visible == (m.Item1 == 2), "融合选择、单图 / 小图墙只在多视图显示");
            bool beam = m.Item1 == 3;
            Check(f.view.ShowRay == beam && f.drawer.Tab == Drawer.ProfileTab && !f.drawer.Shows(Drawer.AscanTab) && f.drawer.Shows(Drawer.FmcTab) == !beam && f.drawer.Shows(Drawer.ProfileTab),
                m.Item2 + "：截面上" + (beam ? "照画" : "不画") + "所选角度的声线；抽屉没有 A 扫、默认剖线" + (beam ? "、没有原始 FMC" : "、有原始 FMC"));
            if (m.Item1 == 1)
            {
                double a0 = f.setup.Angle;
                int sq = f.seq;
                f.view.DragForTest(new PointF(25, 25), new PointF(25, 25), 1);
                Check(f.setup.Angle == a0 && f.seq == sq, "TFM：单击截面不改 A 扫角度、不重算");
                CheckProfiles(f, "TFM");
                await ColorBar(f, bin);
            }
            if (m.Item1 == 2) await WeldViewMenu(f);
            await Task.Delay(300);
            Shot(f, Path.Combine(bin, "ui_weld_" + m.Item2 + ".png"));
        }
        Check(r != null && !f.dispSeg.Visible && !f.gainSeg.Visible && f.stateBar.Readout.StartsWith("峰值深度"), "声场：没有包络 / 射频、增益切换，读数是峰值深度：" + f.stateBar.Readout);

        // 纵波：探头页切「主波型」，入射点、临界角说明（ⓘ 和消息里）跟着变（36° 楔角对纵波是法向超临界，照样能算）
        fr = f.frames;
        f.modeSeg.Selected = 0;
        Check(f.view.ShowRay && f.drawer.Tab == Drawer.AscanTab && f.drawer.Shows(Drawer.AscanTab) && f.drawer.Shows(Drawer.FmcTab), "切回 S 扫：声线、A 扫回来，抽屉默认 A 扫");
        f.tree.Select(Probe, -1);
        f.waveSeg.Selected = 1;
        r = await WeldFrame(f, "sscan", fr);
        Check(r != null && Math.Abs(r.RayExitX * 1e3 - f.setup.ExitX(f.setup.Angle, f.setup.X)) < 1e-6 && All<Tip>(f.page).Any(x => x.Explain().Contains("纵波法向超临界"))
            && f.drawer.Messages.Items.Any(x => x.Text.Contains("纵波法向超临界")), "纵波 S 扫：入射点按纵波声速，倾角 ⓘ 和消息里的临界角说明跟着变");
        Tidy(f, "纵波探头页（探头夹在焊趾 x −26.04）");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_lwave.png"));
        fr = f.frames;
        f.waveSeg.Selected = 0;
        r = await WeldFrame(f, "sscan", fr);

        f.ToggleMax(0);
        await Task.Delay(400);
        Check(f.maxed == 0 && f.cols.Panel1Collapsed && !f.scenePane.Visible && f.imgPane.Visible && f.drawer.Visible, "双击截面成像放大：左栏、三维收起，底部面板留着：" + f.Arrangement);
        Shot(f, Path.Combine(bin, "ui_weld_max.png"));
        f.ToggleMax(0);
        Check(f.maxed < 0 && !f.cols.Panel1Collapsed && f.scenePane.Visible && f.imgPane.Visible, "再双击还原");
    }

    // 截面图右边的色标：拖上柄把固定增益的上沿从 +6 拉到 +18 dB（+14.6 dB 的未熔合不再过曝、剖线不再削顶）、拖下柄、拖中间平移、色标上滚轮、双击复位、固定 ↔ 归一复位；
    // 主图、剖线、动态范围框一起变，全程不调内核。截图 ui_weld_tfm_cbar.png（上沿 +18、抽屉看剖线）
    static async Task ColorBar(WeldForm f, string bin)
    {
        WeldView v = f.view;
        UndtResult r = f.result;
        int fr = f.frames, done = f.engine.Computed;
        double peak = 20 * Math.Log10(r.PeakValue / f.refs[f.setup.ReferenceKey("tfm")].PeakValue);
        Check(f.topDb == 6 && v.TopDb == 6 && v.RangeDb == 40 && f.drawer.RowProfile.DbTop == 6 && v.BarScale[0] == -60 && v.BarScale[1] >= peak + 6,
            "固定增益默认色窗 +6 / 40 dB；色标量程留到峰值 +" + peak.ToString("F1") + " dB 再往上：" + v.BarScale[0] + " ~ " + v.BarScale[1]);
        f.drawer.Tab = Drawer.ProfileTab;
        var sw = Stopwatch.StartNew();
        v.MouseForTest(v.BarPoint(6), v.BarPoint(18), 8);
        Console.WriteLine("拖色标上柄：每步 " + (sw.Elapsed.TotalMilliseconds / 8).ToString("F1") + " ms（主图、三维贴图、剖线一起重画）");
        Check(f.topDb == 18 && v.TopDb == 18 && v.RangeDb == 52 && f.rangeBox.Value == 52 && f.drawer.RowProfile.DbTop == 18 && f.drawer.ColProfile.DbTop == 18 && peak < 18
            && WeldView.Level(r.PeakValue, false, f.refs[f.setup.ReferenceKey("tfm")].PeakValue, v.TopDb, v.RangeDb) < 1 && f.frames == fr && f.engine.Computed == done && !f.engine.Busy,
            "拖上柄到 +18 dB：主图、剖线、动态范围 52 一起变，峰值 +" + peak.ToString("F1") + " dB 不再饱和，不调内核：" + f.topDb + " / " + f.rangeBox.Value);
        Tidy(f, "TFM 色标拉高");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_tfm_cbar.png"));
        v.MouseForTest(v.BarPoint(-34), v.BarPoint(-40), 6);
        Check(f.topDb == 18 && f.rangeBox.Value == 58 && v.RangeDb == 58, "拖下柄 −34 → −40 dB：上沿不动，动态范围 58：" + f.rangeBox.Value);
        v.MouseForTest(v.BarPoint(-10), v.BarPoint(-14), 6);
        Check(f.topDb == 14 && f.rangeBox.Value == 58, "拖色条中间往下 4 dB：整个色窗平移，范围不变：" + f.topDb);
        v.WheelForTest(v.BarPoint(-10), 120);
        Check(f.topDb == 16 && f.rangeBox.Value == 58, "色标上滚轮一格：上移 2 dB：" + f.topDb);
        v.DoubleClickForTest(v.BarPoint(-10));
        Check(f.topDb == 6 && f.rangeBox.Value == 40 && f.maxed < 0, "双击色标：复位 +6 / 40 dB（不是放大截面图）");
        f.gainSeg.Selected = 1;
        Check(f.topDb == 0 && v.TopDb == 0 && v.BarScale[0] == -80 && v.BarScale[1] == 0 && f.drawer.RowProfile.DbTop == 0, "切归一：上沿复位 0 dB，色标 −80 ~ 0");
        v.MouseForTest(v.BarPoint(0), v.BarPoint(10), 4);
        Check(f.topDb == 0, "归一：上沿拉不过 0 dB");
        f.gainSeg.Selected = 0;
        Check(f.topDb == 6 && v.TopDb == 6 && f.frames == fr && f.engine.Computed == done, "切回固定：上沿复位 +6 dB；色标全程不调内核");
    }

    static async Task WeldViewMenu(WeldForm f)
    {
        string mode = "multiview_tfm";
        Check(f.viewButton.Parent == f.ribbon && f.viewButton.Visible && f.ribbon.Check() == null, "融合选择在功能区「成像」组里、不和别的挤：" + f.ribbon.Check());
        var menu = f.viewButton.ContextMenuStrip;
        ToolStripMenuItem Find(ToolStrip owner, string name) { return owner.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == name); }
        var fusion = Find(menu, "参与融合");
        var mixed = Find(menu, "半跨与转换");
        var single = Find(mixed.DropDown, "T-TL");
        string key = f.setup.ReferenceKey(mode);
        var reference = f.refs[key];
        int frame = f.frames;
        single.PerformClick();
        var result = await WeldFrame(f, mode, frame);
        Check(single.Checked && f.viewButton.Text.StartsWith("T-TL") && result != null && result.FmcMs == 0, "单看转换视图、复用 FMC");
        Find(fusion.DropDown, "全部 21 视图").PerformClick();
        Check(f.viewButton.Text.Contains("全 21") && !single.Checked, "全部视图预设恢复融合");
        Find(fusion.DropDown, "默认横波 (4)").PerformClick();
        f.viewButton.PerformClick();
        fusion.ShowDropDown();
        var check = Find(fusion.DropDown, "T-TL");
        check.Select();
        // 发菜单实际的鼠标消息，覆盖点击后整棵菜单保持展开（PerformClick 不经过自动关闭流程）。
        var pt = new Point(check.Bounds.Left + 12, check.Bounds.Top + check.Height / 2);
        IntPtr pos = (IntPtr)(pt.X | (pt.Y << 16));
        SendMessage(fusion.DropDown.Handle, 0x201, (IntPtr)1, pos);
        SendMessage(fusion.DropDown.Handle, 0x202, IntPtr.Zero, pos);
        Check(check.Checked && fusion.DropDown.Visible && menu.Visible, "连续勾选时「参与融合」保持展开");
        menu.Close();
        uint saved = f.setup.FusionViews;
        single.PerformClick();
        frame = f.frames;
        Find(menu, "多视图融合").PerformClick();
        result = await WeldFrame(f, mode, frame);
        Check(!single.Checked && Find(menu, "多视图融合").Checked && f.setup.FusionViews == saved && saved == WeldSetup.CornerT, "切回原勾选集合");
        Check(result != null && result.FmcMs == 0 && ReferenceEquals(reference, f.refs[key]), "模态重绘沿用原参考孔");
        frame = f.frames;
        f.setup.AllModes = false;
        f.Changed();
        await WeldFrame(f, mode, frame);
        Check(!f.setup.AllModes && f.stateBar.Note.Contains("仅主波") && f.drawer.Messages.Items.Any(m => m.Level == MessageList.Warning && m.Text.Contains("仅主波") && m.Stage == Env),
            "异波型视图提示（状态条橙字、消息指回环境），保留用户的正演设置");
        f.setup.AllModes = true;
        f.Changed();
    }

    // 模型树：五个阶段固定顺序 + 每条缺陷，节点尾部灰色摘要；点节点换属性页、洋红跟着换；↑ / ↓ 换节点；
    // 状态点 ⚠（参数不合理，标在该去改的节点上）/ ○（缺陷关闭）/ ✓；右键菜单、行尾 ＋ 新增，复制，Delete 删；下拉换材料 / 散斑 / 缺陷类型
    static async Task WeldTree(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        ModelTree t = f.tree;
        Check(t.Rows.Count == 9 && t.Rows.Select(r => r.Text).SequenceEqual(new[] { "工件", "探头", "缺陷 (4)", "#1 未熔合", "#2 未焊透", "#3 焊趾裂纹", "#4 气孔", "环境", "成像范围" }),
            "模型树：工件 → 探头 → 缺陷 (4) → 环境 → 成像范围：" + string.Join(" | ", t.Rows.Select(r => r.Text)));
        Check(t.Rows[0].Summary == "焊缝 · 碳钢" && t.Rows[1].Summary == "16 阵元 · 36°" && t.Rows[3].Summary == "裂纹" && t.Rows[7].Summary == "散斑 中" && t.Rows[8].Summary == "自动",
            "节点尾部灰色摘要：" + string.Join(" | ", t.Rows.Select(r => r.Summary)));
        Check(t.Width == Theme.Px(272) && t.Clipped() == null, "默认 272 px 的左栏：模型树名字和摘要都不截断（探头行的 36° 在）：" + t.Width + " / " + t.Clipped());
        using (var w = new ModelTree { Width = Theme.Px(184), Height = Theme.Px(300) })   // 常用里最长的阶段摘要：三个字的材料、两位数阵元和楔块角、接触式
        {
            w.SetRows(new System.Collections.Generic.List<ModelTree.Row>
            {
                new ModelTree.Row { Stage = Piece, Flaw = -1, Text = "工件", Summary = "锻件 · 细晶钢" },
                new ModelTree.Row { Stage = Probe, Flaw = -1, Text = "探头", Summary = "64 阵元 · 55°" },
                new ModelTree.Row { Stage = Flaws, Flaw = -1, Text = "缺陷 (12)", Summary = "" },
                new ModelTree.Row { Stage = Env, Flaw = -1, Text = "环境", Summary = "散斑 中" },
                new ModelTree.Row { Stage = Area, Flaw = -1, Text = "成像范围", Summary = "自定义" },
            });
            Check(w.Clipped() == null, "184 px 的树放得下最长的阶段摘要：" + w.Clipped());
        }
        Check(t.Rows.All(r => r.State == ModelTree.Ok), "参数都合理、结果最新：状态全是 Ok");
        using (var b = new Bitmap(t.Width, t.Height))   // 最新（Ok）不画东西：原来满屏绿 ✓ 是噪音，只在要人注意时画 ● ⚠ ○
        {
            t.DrawToBitmap(b, new Rectangle(Point.Empty, t.Size));
            int green = 0;
            for (int y = 0; y < b.Height; y++)
                for (int x = b.Width * 3 / 4; x < b.Width; x++) { Color c = b.GetPixel(x, y); if (c.G > 150 && c.R < 120 && c.B < 140) green++; }
            Check(green == 0, "状态最新时模型树不画绿 ✓：" + green + " 个绿像素");
        }
        // 点节点：属性页换成那一阶段；选「探头」节点本身不标洋红（具体输入框有焦点时才标它管的东西）
        t.ClickForTest(Probe, -1);
        await Task.Delay(100);
        Check(t.Stage == Probe && f.propText == "属性 · 探头" && f.hot == -1 && !f.view.HotWedge && Shows(f, "阵元数") && Shows(f, "倾角")
            && All<Tip>(f.page).Any(x => x.Explain().Contains("第二临界角")) && f.wedgeSeg != null && f.shapeDrop != null && f.wedgeMatDrop != null, "点「探头」：属性页换了、楔块不标洋红、倾角 ⓘ 是临界角");
        All<NumBox>(f.page).First(x => x.AccessibleName == "倾角").Focus();
        await Task.Delay(100);
        Check(f.hot == WeldForm.HotProbe && f.view.HotWedge, "倾角框有焦点：楔块洋红（它管的东西）");
        t.Focus();
        await Task.Delay(100);
        Tidy(f, "探头页");
        // ↓：到「缺陷」（列表页），再 ↓ 到 #1
        t.KeyForTest(Keys.Down);
        Check(t.Stage == Flaws && t.Flaw == -1 && f.propText == "属性 · 缺陷" && Shows(f, "#3 焊趾裂纹") && f.hot == -1, "↓ 到「缺陷」：列表页");
        t.KeyForTest(Keys.Down);
        Check(t.Flaw == 0 && f.hot == WeldForm.HotFlaw && f.view.HotFlaw == 0 && f.typeDrop != null && f.typeDrop.Selected == 1, "↓ 到 #1：洋红标出，类型下拉是裂纹");
        // 参数不合理：⚠ 标在该去改的节点上（气孔是点状缺陷，要阵元长度 > 0：标在 #4 气孔和「缺陷」上），属性面板底部红字，不发内核
        int fr = f.frames;
        f.setup.Length = 0;
        f.Changed();
        Check(t.StateOf(Flaws, 3) == ModelTree.Error && t.StateOf(Flaws, -1) == ModelTree.Error && t.StateOf(Probe, -1) == ModelTree.Ok && f.propNote.Text.Contains("阵元长度") && f.propNote.ForeColor == Theme.Red
            && f.stateBar.State.Contains("参数不合理") && !f.calcButton.Enabled, "参数不合理：#4 和「缺陷」⚠、底部红字、状态条红字、▶ 计算灰掉：" + f.propNote.Text);
        MessageList.Msg first = f.drawer.Messages.Items.FirstOrDefault();
        Check(first != null && first.Level == MessageList.Failure && first.Stage == Flaws && first.Flaw == 3 && first.Where == "#4 气孔", "消息第一条是这条错误，指回 #4 气孔");
        await Task.Delay(300);
        Check(f.frames == fr && !f.engine.Busy, "参数不合理不发内核");
        f.setup.Length = 10;
        f.Changed();
        Check(t.Rows.All(r => r.State == ModelTree.Ok) && f.propNote.Text == "", "改回来：⚠ 消失");
        // 右键关闭 #2：○，属性页开关跟着；再启用
        t.ClickForTest(Flaws, 1, MouseButtons.Right);
        Check(t.Flaw == 1 && t.OpenMenu != null && t.OpenMenu.Items.Cast<ToolStripItem>().Select(i => i.Text).Where(s => s.Length > 0).SequenceEqual(new[] { "新增", "复制", "关闭", "删除" }), "缺陷右键菜单：新增、复制、关闭、删除");
        Item(t.OpenMenu, "关闭").PerformClick();
        t.OpenMenu.Close();
        Check(!f.setup.Flaws[1].On && t.StateOf(Flaws, 1) == ModelTree.Off && f.flawSwitch != null && !f.flawSwitch.On, "右键关闭 #2：○、属性页开关跟着关");
        f.flawSwitch.Flip();
        Check(f.setup.Flaws[1].On && t.StateOf(Flaws, 1) == ModelTree.Ok, "属性页开关再打开：✓");
        // 行尾 ＋：新增平底孔（编号接着、选中它、洋红标出）
        Check(t.PlusBounds.Right <= t.Width && t.PlusBounds.Width > 0, "「缺陷」行尾有 ＋");
        Item(t.AddMenu(), "平底孔").PerformClick();
        await Task.Delay(100);
        Check(f.setup.Flaws.Count == 5 && f.setup.Flaws[4].Type == "fbh" && f.setup.Flaws[4].Id == "#5 平底孔" && t.Flaw == 4 && f.hot == WeldForm.HotFlaw + 4 && f.view.HotFlaw == 4
            && Shows(f, "直径") && Shows(f, "中心 y") && t.Rows[2].Text == "缺陷 (5)", "＋ 新增平底孔：#5，选中、洋红、属性页是直径 / 中心 y");
        // 类型下拉：平底孔 → 横通孔（自动起的名字跟着改，属性页换成半径、沿焊缝范围）
        Item(f.typeDrop.Menu(), "横通孔").PerformClick();
        await Task.Delay(200);
        Check(f.setup.Flaws[4].Type == "sdh" && f.setup.Flaws[4].Id == "#5 横通孔" && t.Rows.Any(r => r.Text == "#5 横通孔") && Shows(f, "半径") && !Shows(f, "直径") && f.propText == "属性 · #5 横通孔",
            "类型下拉换成横通孔：名字、属性页跟着换：" + f.propText);
        // 右键复制：#6，选中它
        t.ClickForTest(Flaws, 4, MouseButtons.Right);
        Item(t.OpenMenu, "复制").PerformClick();
        t.OpenMenu.Close();
        Check(f.setup.Flaws.Count == 6 && f.setup.Flaws[5].Id == "#6 横通孔" && f.setup.Flaws[5].Type == "sdh" && t.Flaw == 5, "右键复制：#6 横通孔");
        Tidy(f, "6 条缺陷");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_tree.png"));
        // Delete：删掉 #6、#5，选中挪到前一条，回到原来 4 条
        t.Focus();
        t.KeyForTest(Keys.Delete);
        Check(f.setup.Flaws.Count == 5 && t.Flaw == 4, "Delete 删 #6，选中挪到 #5");
        t.KeyForTest(Keys.Delete);
        Check(f.setup.Flaws.Count == 4 && t.Flaw == 3 && f.setup.Flaws.Select(x => x.Id).SequenceEqual(new[] { "#1 未熔合", "#2 未焊透", "#3 焊趾裂纹", "#4 气孔" }) && f.view.HotFlaw == 3,
            "再删 #5：回到原来 4 条，选中 #4");
        // 属性页上的「复制」「删除」按钮（下一轮消息才做：不在按钮自己的 Click 里拆掉属性页）
        All<RButton>(f.page).First(b => b.Text == "复制").PerformClick();
        await Task.Delay(150);
        Check(f.setup.Flaws.Count == 5 && f.setup.Flaws[4].Id == "#5 气孔" && t.Flaw == 4 && f.propText == "属性 · #5 气孔", "属性页「复制」：#5 气孔，选中它");
        All<RButton>(f.page).First(b => b.Text == "删除").PerformClick();
        await Task.Delay(150);
        Check(f.setup.Flaws.Count == 4 && t.Flaw == 3 && f.propText == "属性 · #4 气孔", "属性页「删除」：回到 4 条");
        // 下拉：材料（工件）、散斑档位（环境）；摘要跟着变
        t.ClickForTest(Piece, -1);
        Item(f.materialDrop.Menu(), "粗晶钢").PerformClick();
        Check(f.setup.Material == 2 && f.materialDrop.Selected == 2 && t.Rows[0].Summary == "焊缝 · 粗晶钢" && f.hot == -1 && !f.view.HotSurface, "材料下拉：粗晶钢，摘要跟着变；选中工件时板子不染洋红");
        Check(!All<GroupHeader>(f.page).Any(h => h.Text == "工件" || h.Text == "材料") && All<GroupHeader>(f.page).Any(h => h.Text == "单 V 坡口"),
            "工件页：页顶不再写一遍「工件」，材料跟在板厚后面、不另起「材料 / 材料」一组：" + string.Join(" | ", All<GroupHeader>(f.page).Select(h => h.Text)));
        f.materialDrop.Selected = 1;
        t.ClickForTest(Env, -1);
        f.speckleDrop.Selected = 3;
        Check(f.setup.Speckle == 3 && t.Rows.First(r => r.Stage == Env).Summary == "散斑 高", "散斑下拉：高");
        Check(Shows(f, "仿真波型") && !Shows(f, "波型") && All<Tip>(f.page).Any(x => x.Explain().Contains("主波型") && x.Explain().Contains("L↔T")),
            "环境：「仿真波型（全波型 / 仅主波）」，ⓘ 写清和探头「主波型」的区别");
        f.speckleDrop.Selected = 2;
        Tidy(f, "环境页");
        if (live) await WeldFrame(f, "sscan", fr);
        f.tree.Select(Flaws, 0);
    }

    /// <summary>当前帧图像在 x0 ~ x1、z0 ~ z1（mm，展开坐标）里的最大值（NaN 不算；没有像素为 0）。</summary>
    static double WindowMax(UndtResult r, double x0, double x1, double z0, double z1)
    {
        double m = 0;
        for (int i = 0; i < r.NX * r.NZ; i++)
        {
            double x = (r.X0 + i % r.NX * r.DX) * 1e3, z = (r.Z0 + i / r.NX * r.DZ) * 1e3, v = r.Image[i];
            if (x >= x0 && x <= x1 && z >= z0 && z <= z1 && v > m) m = v;
        }
        return m;
    }

    /// <summary>截面图上 (x, z)（mm）周围 ±3 px 有没有洋红（正在改的缺陷）。</summary>
    static bool MagentaAt(Bitmap b, WeldForm f, double x, double z)
    {
        PointF c = f.view.S(x, z);
        for (int dy = -3; dy <= 3; dy++)
            for (int dx = -3; dx <= 3; dx++)
            {
                int px = (int)c.X + dx, py = (int)c.Y + dy;
                if (px < 0 || py < 0 || px >= b.Width || py >= b.Height) continue;
                Color k = b.GetPixel(px, py);
                if (k.R > 200 && k.G < 90 && k.B > 150) return true;
            }
        return false;
    }

    // 多边形空腔：模型树 ＋ 新增（默认五边形、选中、洋红）→ 属性页「顶点」一行字回车生效：两个顶点、出了底面 → ⚠ 红字不发内核；L 形（凹、末点照抄首点）→ 没问题
    // → 实算：截面内、图上空腔那块比关掉它时强；截面图上洋红闭合轮廓（镜像区虚线也是）、三维里沿 y 拉伸的 L 形棱柱（凹多边形端盖耳切成 4 个三角形）
    // → 截图 ui_weld_polygon.png → Delete 删掉，回到 4 条
    static async Task WeldPolygon(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        ModelTree t = f.tree;
        string mode = f.result != null ? f.result.Mode : "sscan";
        Item(t.AddMenu(), "多边形空腔").PerformClick();
        await Task.Delay(150);
        int k = f.setup.Flaws.Count - 1;
        WeldFlaw p = f.setup.Flaws[k];
        Check(k == 4 && p.Type == "polygon" && p.Id == "#5 多边形空腔" && t.Flaw == k && f.view.HotFlaw == k && Shows(f, "顶点") && !Shows(f, "位置") && f.problem == null && t.Rows[2].Text == "缺陷 (5)",
            "＋ 新增多边形空腔：#5，选中、洋红，属性页是「顶点」（默认五边形）：" + p.Vertices);
        TextBox tb = All<TextBox>(f.page).First(x => !(x is NumBox) && x.Text == p.Vertices);
        Action<string> type = v => { tb.Text = v; SendMessage(tb.Handle, 0x0100, (IntPtr)Keys.Enter, IntPtr.Zero); };   // WM_KEYDOWN 回车：和用户一样回车生效
        type("9,11; 13,11");
        Check(p.Vertices == "9,11; 13,11" && t.StateOf(Flaws, k) == ModelTree.Error && f.propNote.Text.Contains("至少三个顶点") && f.propNote.ForeColor == Theme.Red && !f.calcButton.Enabled,
            "两个顶点：#5 ⚠、底部红字、▶ 计算灰掉：" + f.propNote.Text);
        type("9,11; 13,11; 11,21");
        Check(t.StateOf(Flaws, k) == ModelTree.Error && f.propNote.Text.Contains("伸出工件了"), "顶点出了底面：⚠、红字：" + f.propNote.Text);
        type("9,11\r\n13,11;\r\n 11,14\r\n");
        Check(f.problem == null && p.Outline(f.setup.T, f.setup.Y).Length == 3, "一行一个顶点（换行隔开、分号换行混着、末尾空行）也认：" + f.propNote.Text);
        int fr = f.frames;
        type("9,11; 13,11; 13,12.5; 10.5,12.5; 10.5,15; 9,15; 9,11");
        Check(f.problem == null && f.propNote.Text == "" && t.StateOf(Flaws, k) != ModelTree.Error && p.Outline(f.setup.T, f.setup.Y).Length == 6, "L 形（末点照抄首点）：没问题，6 个顶点");
        int textH = TextRenderer.MeasureText(tb.Text, tb.Font, new Size(tb.ClientSize.Width - Theme.Px(6), 0), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height;   // 编辑框左右各有几像素边距，按窄一点量
        Check(tb.Multiline && tb.Parent.Height >= 3 * Theme.Body.Height && textH <= tb.ClientSize.Height,
            "顶点框三行高、自动折行：7 个顶点整段看得见（原来一行截成「12.!」）：字高 " + textH + " / 框高 " + tb.ClientSize.Height);
        if (live)
        {
            UndtResult r = await WeldFrame(f, mode, fr);
            if (r == null) return;
            double on = WindowMax(r, 7.5, 14.5, 9.5, 16.5);
            Check(r.FlawsInSection.Contains(p.Id) && f.view.InSectionAt(k), "多边形空腔在截面里（内核判的）：" + string.Join(",", r.FlawsInSection));
            fr = f.frames;
            f.flawSwitch.Flip();
            r = await WeldFrame(f, mode, fr);
            double off = r == null ? double.NaN : WindowMax(r, 7.5, 14.5, 9.5, 16.5);
            Console.WriteLine("多边形空腔 " + mode + "：空腔那块开着比关掉强 " + (20 * Math.Log10(on / off)).ToString("F1") + " dB");
            Check(on > 2 * off, "多边形空腔出图：开着比关掉强 6 dB 以上：" + on + " / " + off);
            fr = f.frames;
            f.flawSwitch.Flip();
            await WeldFrame(f, mode, fr);
        }
        await Task.Delay(300);
        using (var b = new Bitmap(f.view.Width, f.view.Height))
        {
            f.view.DrawToBitmap(b, new Rectangle(Point.Empty, f.view.Size));
            double T = f.setup.T;
            Check(MagentaAt(b, f, 11, 11) && MagentaAt(b, f, 13, 11.75) && MagentaAt(b, f, 9, 13), "截面图：多边形洋红闭合轮廓（上边、右边、左边）");
            Check(Enumerable.Range(0, 19).Any(i => MagentaAt(b, f, 9.2 + 0.2 * i, 2 * T - 11)), "截面图：镜像区（二次波）洋红虚线轮廓");
        }
        var grp = f.scene.Content(Scene3D.Defect) as System.Windows.Media.Media3D.Model3DGroup;
        System.Windows.Media.Media3D.MeshGeometry3D prism = grp == null ? null : grp.Children.OfType<System.Windows.Media.Media3D.GeometryModel3D>()
            .Select(m => m.Geometry as System.Windows.Media.Media3D.MeshGeometry3D)
            .FirstOrDefault(m => m != null && Math.Abs(m.Bounds.X - 9) < 1e-6 && Math.Abs(m.Bounds.SizeX - 4) < 1e-6 && Math.Abs(m.Bounds.Y + 15) < 1e-6 && Math.Abs(m.Bounds.SizeY - 4) < 1e-6
                && Math.Abs(m.Bounds.Z - p.YFrom) < 1e-6 && Math.Abs(m.Bounds.SizeZ - (p.YTo - p.YFrom)) < 1e-6);
        Check(prism != null && prism.TriangleIndices.Count == 3 * (6 * 2 + 2 * 4), "三维：L 形沿 y 拉成棱柱（6 个侧面 + 两头凹多边形端盖各 4 个三角形）：" + (prism == null ? "没找到" : prism.TriangleIndices.Count / 3 + " 个三角形"));
        Tidy(f, "多边形空腔");
        Shot(f, Path.Combine(bin, "ui_weld_polygon.png"));
        t.Focus();
        t.KeyForTest(Keys.Delete);
        Check(f.setup.Flaws.Count == 4 && f.setup.Flaws.All(x => x.Type != "polygon"), "Delete 删掉多边形空腔，回到 4 条");
        f.tree.Select(Flaws, 0);
        if (live) await WeldFrame(f, mode, f.frames);
    }

    /// <summary>弹出菜单是单独的窗口，SaveWindow 截不到：截完窗口，再把菜单画在它挂着的按钮下面（右对齐，和 BelowLeft 弹出的位置一样）。</summary>
    /// <summary>窗口截图上把打开着的菜单 m 画在 under 下面（left：和按钮左边对齐，否则右边对齐）。窗口在屏幕外，菜单会被系统挪回屏幕里，所以按按钮的位置贴。</summary>
    static void ShotMenu(Form f, ToolStripDropDown m, Control under, string path, bool left = false)
    {
        Shot(f, path);
        Point at = under.PointToScreen(Point.Empty);
        using (var shot = new Bitmap(path))
        using (var copy = new Bitmap(shot))
        using (var mb = new Bitmap(m.Width, m.Height))
        {
            m.DrawToBitmap(mb, new Rectangle(Point.Empty, m.Size));
            using (Graphics g = Graphics.FromImage(copy)) g.DrawImage(mb, at.X - f.Left + (left ? 0 : under.Width - m.Width), at.Y - f.Top + under.Height + Theme.Px(2));
            shot.Dispose();
            copy.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    // 顶栏右上角后端 ▾：菜单「自动（优先 GPU）/ 仅 CPU 多线程」+ 灰字实际设备。实时下换成仅 CPU：丢掉 ctx 和参考孔缓存、马上按 CPU 重算（参考孔也重算）、日志记一条；
    // 手动下换回自动只标过期、不发内核，F5 才按自动（有 N 卡就是 GPU）算。截图 ui_weld_backend_gpu.png（菜单打开）/ ui_weld_backend_cpu.png
    static async Task WeldBackend(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        ContextMenuStrip m = f.backendMenu;
        string first = f.engine.Backend, mode = f.result != null ? f.result.Mode : "sscan";
        f.backendButton.PerformClick();
        await Task.Delay(100);
        Check(m.Visible && ((ToolStripMenuItem)m.Items[0]).Checked && !((ToolStripMenuItem)m.Items[1]).Checked && !m.Items[3].Enabled && m.Items[0].Text == "自动（优先 GPU）" && m.Items[1].Text == "仅 CPU 多线程"
            && m.Items[3].Text == (live ? first : UndtEngine.Check()), "后端菜单：自动（勾着）/ 仅 CPU 多线程，灰字是实际设备：" + m.Items[3].Text);
        ShotMenu(f, m, f.backendButton, Path.Combine(bin, "ui_weld_backend_gpu.png"));
        m.Close();
        if (!live) return;
        int fr = f.frames;
        m.Items[1].PerformClick();
        UndtResult r = await WeldFrame(f, mode, fr);
        Check(r != null && UndtEngine.CpuOnly && f.engine.Backend.StartsWith("CPU (") && f.backendButton.Text == "CPU ▾" && f.stateBar.State.StartsWith("实时 · CPU · ") && f.refs.Count == 1
            && f.drawer.Log.Text.Contains("计算后端：仅 CPU 多线程") && f.drawer.Log.Text.Contains("焊缝仿真内核：CPU ("), "换成仅 CPU：马上按 CPU 重算（参考孔也重算），顶栏 CPU ▾，日志记下：" + f.engine.Backend + " / " + f.stateBar.State);
        f.backendButton.PerformClick();
        await Task.Delay(100);
        Check(((ToolStripMenuItem)m.Items[1]).Checked && !((ToolStripMenuItem)m.Items[0]).Checked && m.Items[3].Text == f.engine.Backend, "菜单勾到仅 CPU，灰字跟着换：" + m.Items[3].Text);
        m.Close();
        Tidy(f, "CPU 后端");
        Shot(f, Path.Combine(bin, "ui_weld_backend_cpu.png"));
        f.SetManual(true, null);
        fr = f.frames;
        int computed = f.engine.Computed;
        m.Items[0].PerformClick();
        await Task.Delay(300);
        Check(!UndtEngine.CpuOnly && f.engine.Backend == null && f.backendButton.Text == "自动 ▾" && f.stale && f.frames == fr && f.engine.Computed == computed && f.stateBar.State.Contains("已过期"),
            "手动下换回自动：只标过期、不发内核，顶栏先写「自动 ▾」：" + f.backendButton.Text + " / " + f.stateBar.State);
        f.KeyForTest(Keys.F5);
        r = await WeldFrame(f, mode, fr);
        Check(r != null && f.engine.Backend == first && f.backendButton.Text == (first.StartsWith("CUDA") ? "GPU ▾" : "CPU ▾"), "F5：按自动重建，回到 " + first + "：" + f.engine.Backend);
        f.SetManual(false, null);
        await Idle(f);
    }

    /// <summary>菜单行：左边 4 个菜单按钮（绑了标定档案右边一个胶囊）互不重叠、不出界、字放得下；功能区各组不重叠、不出界（Ribbon.Check）。
    /// 返回功能区收起了哪几组（窄了按 模型 → 输出 → 工程 → 视图 收，计算、成像、色窗不收）。</summary>
    static string TopBarTidy(WeldForm f, string where)
    {
        Application.DoEvents();
        Control t = f.menuButtons[0].Parent;
        var cs = t.Controls.Cast<Control>().Where(c => c.Visible).OrderBy(c => c.Left).ToList();
        int k = f.calChip.Visible ? 1 : 0;
        string bad = cs.Count == 4 + k && cs.Take(4).SequenceEqual(f.menuButtons) && (k == 0 || cs[4] == f.calChip) ? null : "顺序不对：" + string.Join(" | ", cs.Select(c => c.Text));
        for (int i = 0; i < cs.Count && bad == null; i++)
        {
            Control c = cs[i];
            if (c.Left < 0 || c.Right > t.Width || c.Top < 0 || c.Bottom > t.Height) bad = c.Text + " 出界 " + c.Bounds + " / " + t.Size;
            else if (i > 0 && cs[i - 1].Right > c.Left) bad = cs[i - 1].Text + " 和 " + c.Text + " 重叠";
            else if (c is RButton && TextRenderer.MeasureText(c.Text, c.Font).Width > c.Width) bad = c.Text + " 的字放不下（" + c.Width + " px）";
        }
        string rib = f.ribbon.Check(), folded = string.Join(" ", f.ribbon.Groups.Where(g => g.Folded).Select(g => g.Name));
        Check(bad == null && rib == null && f.calcButton.Visible && f.modeSeg.Visible && f.rangeBox.Parent.Visible && f.ribbon.Groups.Where(g => g.Folded).All(g => g.Fold != null),
            where + "：菜单行「文件 / 视图 / 标定 / 工具 ▾」、功能区不挤（计算、成像、色窗一直展开）：" + (bad ?? rib));
        int nf = f.ribbon.Groups.Count(g => g.Folded);
        Check(f.ribbon.FoldOrder.Take(nf).All(g => g.Folded), where + "：功能区按 模型 → 输出 → 工程 → 视图 的顺序收：" + folded);
        Console.WriteLine(where + "：功能区收起的组「" + (folded.Length > 0 ? folded : "无") + "」");
        return folded;
    }

    // 菜单行 + 布局：视图 ▾ 的勾跟着实际显示（和功能区「视图」组的开关双向一致，双击放大时左栏、三维都不勾），点了翻转、放大着的先还原；
    // 布局（自动 / 并排 / 三维在上）换得过来，两种布局的分隔条比例各记各的；恢复默认布局回到 自动 / 272 / 288 / 三维 60%；
    // 工具 ▾ 打开消息 / 日志（展开底部面板切页），计算后端 ▸ 和功能区后端 ▾ 同一套；标定 ▾；1366×768、1024×600（最小窗口）不挤。截图 ui_weld_menu_view.png、ui_weld_side.png
    static async Task WeldTopBar(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        TopBarTidy(f, "1440×860");
        ContextMenuStrip vm = f.layoutMenu;
        Func<string> ticks = () => string.Concat(Enumerable.Range(0, 3).Select(i => ((ToolStripMenuItem)vm.Items[i]).Checked ? "✓" : "·"));
        Func<string> open = () => { f.menuButtons[1].PerformClick(); Application.DoEvents(); string s = ticks(); vm.Close(); return s; };
        f.menuButtons[1].PerformClick();
        await Task.Delay(100);
        Check(vm.Visible && vm.Items.Cast<ToolStripItem>().Where(i => !(i is ToolStripSeparator)).Select(i => i.Text).SequenceEqual(new[] { "模型与属性", "三维视图", "底部面板", "截面只看成像区", "自动（按截面形状）", "并排：截面 | 三维", "三维在上", "恢复默认布局" })
            && ticks() == "✓✓✓" && ((ToolStripMenuItem)Item(vm, "自动（按截面形状）")).Checked, "视图 ▾：模型与属性 / 三维视图 / 底部面板（都开着、都勾上）+ 布局（勾着自动）+ 恢复默认布局：" + ticks());
        ShotMenu(f, vm, f.menuButtons[1], Path.Combine(bin, "ui_weld_menu_view.png"), true);
        vm.Close();
        vm.Items[0].PerformClick();
        Check(f.tree.Compact && f.treeFolded && f.cols.SplitterDistance == ModelTree.CompactWidth && f.leftSplit.Panel2Collapsed, "视图 ▾ → 模型与属性：左栏收成图标条（属性页收起）");
        vm.Items[1].PerformClick();
        Check(!f.show3d && !f.scenePane.Visible && !f.view3dButton.Checked, "视图 ▾ → 三维视图：收起，功能区的三维开关跟着灭");
        vm.Items[2].PerformClick();
        Check(!f.drawer.Open && f.drawer.Parent == f.gfxHost && f.drawer.Height == Drawer.StripH + 1 && !f.panelButton.Checked, "视图 ▾ → 底部面板：收成标签条，贴在图形区最下面");
        string all = open();
        Check(all == "···", "三块都收起：菜单一个都不勾：" + all);
        f.view3dButton.PerformClick();
        string one = open();
        Check(one == "·✓·" && f.show3d && f.scenePane.Visible, "功能区的开关打开三维：菜单里三维跟着勾上：" + one);
        vm.Items[0].PerformClick();
        vm.Items[2].PerformClick();
        Check(!f.tree.Compact && !f.treeFolded && f.cols.SplitterDistance == Theme.Px(272) && !f.leftSplit.Panel2Collapsed && f.drawer.Open && f.drawer.Parent == f.pair.Panel2 && open() == "✓✓✓",
            "再点一次都回来，左栏回到原来的宽：" + f.cols.SplitterDistance);
        f.ToggleMax(0);
        string max = open();
        Check(max == "··✓", "双击放大截面：左栏、三维都看不见，菜单不勾（底部面板不受放大影响）：" + max);
        vm.Items[1].PerformClick();
        Check(f.maxed == -1 && f.show3d && f.scenePane.Visible && !f.cols.Panel1Collapsed, "放大着点「三维视图」：先还原，三维和左栏都回来");

        // 布局：三维在上 ↔ 并排，两种的分隔条比例各记各的
        f.gfx.DragForTest(-40, 4);
        double stack = f.stackTop;
        Item(vm, "并排：截面 | 三维").PerformClick();
        Check(f.layoutPref == 1 && !f.Stacked && f.pair.Parent == f.gfx.Panel1 && f.imgPane.Parent == f.pair.Panel1 && f.scenePane.Parent == f.pair.Panel2 && f.drawer.Parent == f.gfx.Panel2
            && Math.Abs(f.pair.SplitterDistance - .62 * (f.pair.Width - f.pair.SplitterWidth)) <= 1 && Math.Abs(f.gfx.SplitterDistance - .72 * (f.gfx.Height - f.gfx.SplitterWidth)) <= 1,
            "布局 → 并排：上面截面 | 三维（62 / 38），下面整宽底部面板：" + f.Arrangement + " / " + f.pair.SplitterDistance);
        Tidy(f, "并排");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_side.png"));
        f.layoutButton.PerformClick();
        Application.DoEvents();
        Item(f.Popped, "三维在上").PerformClick();
        Check(f.layoutPref == 2 && f.Stacked && f.scenePane.Parent == f.gfx.Panel1 && f.drawer.Parent == f.pair.Panel2 && stack < .6 - .02 && f.stackTop == stack
            && Math.Abs(f.gfx.SplitterDistance - stack * (f.gfx.Height - f.gfx.SplitterWidth)) <= 1, "功能区「布局 ▾ → 三维在上」：回到三维在上，刚才拖的比例 " + stack.ToString("F3") + " 还在");

        f.cols.DragForTest(-30, 3);
        f.leftSplit.DragForTest(40, 2);
        f.ToggleMax(1);
        f.drawer.Open = false;
        Item(vm, "恢复默认布局").PerformClick();
        await Task.Delay(100);
        double top = f.gfx.SplitterDistance / (double)(f.gfx.Height - f.gfx.SplitterWidth);
        Check(f.maxed == -1 && f.layoutPref == 0 && f.Stacked && !f.tree.Compact && f.show3d && f.view3dButton.Checked && f.drawer.Open && f.cols.SplitterDistance == Theme.Px(272)
            && f.leftSplit.SplitterDistance == Theme.Px(288) && Math.Abs(top - .6) < .01,
            "视图 ▾ → 恢复默认布局：自动布局、取消放大、全部展开，左栏 272 / 模型树 288 / 三维 60%：" + f.cols.SplitterDistance + " / " + f.leftSplit.SplitterDistance + " / " + top.ToString("F3"));
        Tidy(f, "恢复默认布局");

        ContextMenuStrip tm = f.toolMenu;
        int tab0 = f.drawer.Tab;
        f.drawer.Open = false;
        Item(tm, "打开消息列表").PerformClick();
        Check(f.drawer.Open && f.drawer.Tab == Drawer.MessageTab && f.drawer.Messages.Visible, "工具 ▾ → 打开消息列表：抽屉展开、切到消息");
        Item(tm, "打开仿真日志").PerformClick();
        Check(f.drawer.Open && f.drawer.Tab == Drawer.LogTab && f.drawer.Log.Visible, "工具 ▾ → 打开仿真日志：切到日志");
        f.drawer.Tab = tab0;
        var bi = (ToolStripMenuItem)Item(tm, "计算后端");
        f.menuButtons[3].PerformClick();
        bi.ShowDropDown();
        await Task.Delay(100);
        ToolStripDropDown sub = bi.DropDown;
        Check(sub.Visible && sub.Items[0].Text == "自动（优先 GPU）" && sub.Items[1].Text == "仅 CPU 多线程" && ((ToolStripMenuItem)sub.Items[0]).Checked && !((ToolStripMenuItem)sub.Items[1]).Checked
            && !sub.Items[3].Enabled && sub.Items[3].Text == (live ? f.engine.Backend : UndtEngine.Check()), "工具 ▾ → 计算后端 ▸：和右上角 GPU ▾ 一样的两项，勾着自动，灰字是实际设备：" + sub.Items[3].Text);
        tm.Close();
        if (live)
        {
            string mode = f.result != null ? f.result.Mode : "sscan";
            f.SetManual(true, null);
            int fr = f.frames;
            sub.Items[1].PerformClick();
            Check(UndtEngine.CpuOnly && f.refs.Count == 0 && f.stale && f.frames == fr, "计算后端 ▸ 仅 CPU：走同一个 SetBackend（换后端、清参考孔，手动下只标过期）");
            sub.Items[0].PerformClick();
            Check(!UndtEngine.CpuOnly, "计算后端 ▸ 自动：换回来");
            f.KeyForTest(Keys.F5);
            UndtResult r = await WeldFrame(f, mode, fr);
            Check(r != null && f.backendButton.Text == (f.engine.Backend.StartsWith("CUDA") ? "GPU ▾" : "CPU ▾"), "F5 按自动重算：" + f.engine.Backend);
            f.SetManual(false, null);
            await Idle(f);
        }

        ContextMenuStrip cm = f.calMenu;
        f.SyncCalMenu(cm);
        Check(cm.Items.Cast<ToolStripItem>().Where(i => !(i is ToolStripSeparator)).Select(i => i.Text).SequenceEqual(new[] { "新建实验标定向导…", "试块库…", "导入标定配置 (.undtcal)…", "当前标定详情…", "解除标定", "当前标定：名义参数（未标定）" })
            && cm.Items[0].Enabled && cm.Items[1].Enabled && cm.Items[2].Enabled && !cm.Items[3].Enabled && !cm.Items[4].Enabled && !cm.Items[6].Enabled, "标定 ▾：向导、试块库、导入 .undtcal 能点，详情 / 解除没绑时灰，灰字一行当前标定");
        string seen = Modal<CalibWizard>(() => cm.Items[0].PerformClick());
        Check(seen != null && seen.Contains("实验标定向导") && seen.Contains("上一步") && seen.Contains("下一步") && f.Wizard == null, "标定 ▾ → 新建实验标定向导…：开出四步向导（模态），关掉后主窗口不留引用：" + seen);

        Fit(f, 1366, 768);
        await Task.Delay(400);
        TopBarTidy(f, "1366×768");
        Fit(f, 1024, 600);
        await Task.Delay(400);
        Check(f.narrow && f.Width == (scaled ? Theme.Px(1024) : 1024), "缩到最小窗口 1024×600：" + f.Size);
        TopBarTidy(f, "1024×600");
        Shot(f, Path.Combine(bin, "ui_weld_min.png"));
        if (!scaled)
        {
            Fit(f, 1920, 1040);   // 1080p 屏最大化差不多这么大
            await Task.Delay(400);
            Check(TopBarTidy(f, "1920×1040") == "" && f.stageButtons.All(b => b.Visible) && f.stageButtons[Flaws].Visible, "1920 宽：功能区七组全展开（模型组的阶段按钮都在）");
            Shot(f, Path.Combine(bin, "ui_weld_1920.png"));
        }
        Fit(f, 1440, 860);
        await Task.Delay(400);
        Check(!f.narrow && !f.tree.Compact && f.show3d && f.drawer.Open, "回到 1440×860：常规布局");
    }

    static UndtResult Fake(WeldForm f, double ms)
    {
        return new UndtResult
        {
            Ok = true, Mode = "sscan", Kind = "envelope", Y = f.setup.Y / 1e3, T = f.setup.T / 1e3, NX = 3, NZ = 2, X0 = -0.01, DX = 0.25e-3, Z0 = 0.25e-3, DZ = 0.25e-3,
            MaxAbs = 2, PeakX = -0.01, PeakZ = 0.5e-3, PeakValue = 2, Image = new float[] { 1, 2, 0.5f, 1, 1, 1 }, InSection = new[] { 1 }, FlawsInSection = new[] { f.setup.Flaws[1].Id }, Fs = 25e6, RoundMs = ms,
        };
    }

    // 实时 / 手动：手动时改参数不发内核，树上 ●、状态条「已过期（按 F5 计算）」、▶ 计算高亮、顶栏工程名带 •；F5 算完 ● 清掉；拖楔块手动模式也照算；
    // 实时下最近 3 帧（完整帧）中位数 > 500 ms 自动转手动（假帧喂 ShowResult：一帧冷启动慢、预览帧都不算），用户切回实时后这个工程不再自动切
    static async Task WeldManual(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        f.calcSeg.Selected = 1;
        Check(f.manual && f.stateBar.State.StartsWith("手动"), "切到手动：" + f.stateBar.State);
        int fr = f.frames;
        f.tree.Select(Probe, -1);
        NumBox freq = Box(f, "中心频率");
        freq.Text = "3";
        freq.Commit();
        Check(f.setup.Freq == 3 && f.stale && !f.engine.Busy && f.tree.StateOf(Probe, -1) == ModelTree.Pending && f.tree.StateOf(Piece, -1) == ModelTree.Ok, "手动：改频率只标过期，探头节点 ●、别的 ✓");
        Check(f.stateBar.State == "手动 · 已过期（按 F5 计算）" && f.calcButton.Enabled && f.calcButton.Primary && f.modified && f.Text.EndsWith(" •"),
            "手动：状态条「已过期（按 F5 计算）」、▶ 计算高亮、标题栏工程名带 •：" + f.stateBar.State);
        await Task.Delay(300);
        Check(f.frames == fr && !f.engine.Busy, "手动：没发内核");
        Shot(f, Path.Combine(bin, "ui_weld_manual.png"));
        if (live)
        {
            Check(f.KeyForTest(Keys.F5), "F5 是快捷键");
            UndtResult r = await WeldFrame(f, "sscan", fr);
            Check(r != null && !f.stale && f.tree.Rows.All(x => x.State == ModelTree.Ok) && f.stateBar.State.StartsWith("手动 · ") && f.stateBar.State.EndsWith("最新") && !f.calcButton.Primary,
                "F5 算完：● 清掉、状态条「手动 · … · 最新」：" + f.stateBar.State);
            // 拖楔块：手动模式照算，松手是最终位置那一帧
            fr = f.frames;
            double[][] w = f.setup.WedgeAt(f.setup.X);
            var grab = new PointF((float)w.Average(p => p[0]), (float)(w.Average(p => p[1]) * 0.5));
            f.view.DragForTest(grab, new PointF(grab.X - 6, grab.Y), 6);
            r = await WeldFrame(f, "sscan", fr);
            Check(r != null && !f.stale && Math.Abs(r.RayExitX * 1e3 - f.setup.ExitX(f.setup.Angle, f.setup.X)) < 1e-6, "手动模式下拖楔块照算，松手显示最终位置那一帧");
        }
        freq = Box(f, "中心频率");
        freq.Text = "2.25";
        freq.Commit();
        fr = f.frames;
        f.calcSeg.Selected = 0;   // 切回实时：过期的马上算
        Check(!f.manual && f.calcSeg.Selected == 0, "切回实时");
        if (live) Check(await WeldFrame(f, "sscan", fr) != null && !f.stale, "切回实时：过期的马上算");
        await Idle(f);

        // 自动转手动：最近 3 帧中位数 > 500 ms
        Action<double, bool> feed = (ms, pv) => { f.MarkStale(); f.ShowResult(f.seq, Fake(f, ms), null, null, pv); };
        feed(1000, false); feed(300, false); feed(450, false);
        Check(!f.manual, "1000 / 300 / 450 ms：中位数 450，不转（冷启动一帧慢不算数）");
        feed(900, true); feed(900, true); feed(900, true);
        Check(!f.manual, "拖动中的纯单波型预览帧不算数");
        feed(620, false);
        Check(!f.manual, "300 / 450 / 620：中位数 450，不转");
        feed(700, false);
        Check(f.manual && f.calcSeg.Selected == 1 && f.stateBar.Note.Contains("已改为手动计算") && f.stateBar.NoteColor == Theme.Orange
            && f.drawer.Messages.Items.Any(m => m.Level == MessageList.Warning && m.Text.Contains("0.62 s")), "450 / 620 / 700：中位数 620 > 500，自动转手动、状态条橙字、消息里有：" + f.stateBar.Note);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_auto_manual.png"));
        f.calcSeg.Selected = 0;
        feed(800, false); feed(800, false); feed(800, false);
        Check(!f.manual && f.stateBar.Note == "", "用户切回实时后，这个工程不再自动切");
    }

    // 帧序号状态机（审查 P0-03），用假结果直接喂 ShowResult、不经过内核：旧序号的帧丢掉；当前序号的帧图像、峰值、截面内缺陷一起换；
    // 改了参数马上标过期（图灰、光标不给读数、截面内缺陷改回按几何估）；取消的帧不动画面；当前帧失败撤下旧读数，状态条和消息写原因。
    static async Task WeldFrames(WeldForm f)
    {
        await Idle(f);   // 实算的帧都回来了，后面不会再有内核的帧插进来
        f.MarkStale();
        int n = f.seq, fr = f.frames;
        UndtResult was = f.result;
        f.ShowResult(n - 1, Fake(f, 12), null, null);
        Check(f.frames == fr && f.result == was && f.stale, "旧序号的帧要丢掉");
        UndtResult good = Fake(f, 12);
        f.ShowResult(n, good, null, null);
        Check(f.frames == fr + 1 && f.result == good && !f.stale && !f.view.Stale && !f.ascan.Stale && f.stateBar.Readout.StartsWith("峰值") && f.view.InSection == good.InSection && f.view.InSectionAt(1) && !f.view.InSectionAt(0),
            "当前序号的帧：图像、峰值、截面内缺陷（内核判的 #2）一起换：" + f.stateBar.Readout);
        f.view.CursorX = -10; f.view.CursorZ = 0.5;
        Check(f.view.Readout.Contains("dB"), "当前帧：光标有读数：" + f.view.Readout);
        f.MarkStale();
        Check(f.stale && f.view.Stale && f.ascan.Stale && f.view.InSection == null && !f.view.Readout.Contains("dB") && f.seq == n + 1, "改了参数：马上标过期、光标不给读数、截面内缺陷按几何估：" + f.view.Readout);
        f.ShowResult(f.seq, new UndtResult { Cancelled = true, Error = "已取消" }, null, null);
        Check(f.result == good && f.stale, "被取消的帧不动画面");
        f.ShowResult(f.seq, UndtResult.Fail("内核出错了"), null, null);
        Check(f.result == null && f.stateBar.Readout == "" && f.drawer.ReadoutText == "" && f.view.EmptyText == "内核出错了" && !f.view.Stale && f.stateBar.State.Contains("内核出错")
            && f.drawer.Messages.Items.Any(m => m.Level == MessageList.Failure && m.Text.Contains("内核出错了")), "当前帧失败：撤下旧图和读数，状态条、消息写原因：" + f.stateBar.State);
        await Task.Delay(100);
    }

    static bool Same(float[] a, float[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (!(a[i] == b[i] || float.IsNaN(a[i]) && float.IsNaN(b[i]))) return false;
        return true;
    }

    /// <summary>分图 views 里 mask 选中的逐像素取大（核对界面合的融合图）。</summary>
    static float[] Max(UndtResult r, uint mask)
    {
        var m = Enumerable.Repeat(float.NaN, r.NX * r.NZ).ToArray();
        for (int k = 0; k < r.ViewIds.Length; k++)
            if ((mask & (1u << r.ViewIds[k])) != 0) for (int i = 0; i < m.Length; i++) if (r.Views[k][i] > m[i] || float.IsNaN(m[i])) m[i] = r.Views[k][i];
        return m;
    }

    static double MemMb() { var p = Process.GetCurrentProcess(); p.Refresh(); return p.PeakWorkingSet64 / 1048576.0; }

    // 小图墙（假分图，不经过内核，有没有 dll 都跑）：多视图切「小图墙」只在结果区里分出小图墙 | 大图，三维、模型树、窗口布局都不动；单击勾选 / 取消立即在内存里合
    // （帧数不变、不发内核），菜单和读数跟着；双击单看并撤回双击第一下的勾选；全选 / 全不选（一个都不选时大图空、读数写明）；切回单图小图墙收起、三维照旧
    static async Task WeldGridFake(WeldForm f, string bin)
    {
        f.setup.FusionMask = 0; f.setup.SingleView = -1;   // 前面菜单测试留下的是端角 6 方向
        bool had3d = f.show3d;
        f.modeSeg.Selected = 2;
        f.layoutSeg.Selected = 1;
        await Idle(f);   // 有 dll 时那一帧先回来
        await Task.Delay(200);
        Check(f.GridOn && f.show3d == had3d && f.scenePane.Visible == had3d && !f.cols.Panel1Collapsed && !f.leftSplit.Panel2Collapsed && !f.imgSplit.Panel1Collapsed
            && f.grid.Visible && f.allButton.Visible && f.layoutSeg.Visible && f.drawer.Open == !f.narrow, "小图墙：只在截面那一格里分出小图墙，三维、左栏、底部面板都不动");
        int nx = 40, nz = 20;
        var views = Enumerable.Range(0, 21).Select(k => Enumerable.Range(0, nx * nz).Select(i => i / nx >= 10 ? float.NaN : (float)(1 + ((i * 7 + k * 13) % 50) / 50.0 * (k + 1))).ToArray()).ToArray();
        Func<UndtResult> fake = () => new UndtResult
        {
            Ok = true, Mode = "multiview_tfm", Kind = "envelope", Y = f.setup.Y / 1e3, T = 2.5e-3, NX = nx, NZ = nz, X0 = -0.01, DX = 0.25e-3, Z0 = 0.25e-3, DZ = 0.25e-3,
            MaxAbs = 1, PeakX = -0.01, PeakZ = 0.5e-3, PeakValue = 1, Image = new float[nx * nz], Fs = 25e6, RoundMs = 12, ViewIds = Enumerable.Range(0, 21).ToArray(), Views = views,
        };
        f.MarkStale();
        f.ShowResult(f.seq, fake(), null, null);
        int fr = f.frames;
        Check(f.grid.Count == 21 && (f.grid.Text.Contains("3 列 × 7 行") || f.grid.Text.Contains("7 列 × 3 行")), "小图墙 21 张：" + f.grid.Text);
        Check(Same(f.result.Image, Max(f.result, WeldSetup.DefaultT)) && f.viewButton.Text.StartsWith("融合 (4)"), "默认融合横波 4 个方向：图是那 3 张互易视图逐像素取大");
        var sw = Stopwatch.StartNew();
        f.grid.ClickForTest(9, 1);   // T-TL
        double ms = sw.Elapsed.TotalMilliseconds;
        Check(f.setup.FusionViews == WeldSetup.CornerT && f.frames == fr && !f.engine.Busy && !f.stale && Same(f.result.Image, Max(f.result, WeldSetup.CornerT)) && f.viewButton.Text.StartsWith("融合 (6)"),
            "单击 T-TL：勾进融合、立即在内存里合、不发内核（" + ms.ToString("F1") + " ms）：" + f.viewButton.Text);
        f.grid.ClickForTest(9, 1);
        Check(f.setup.FusionViews == WeldSetup.DefaultT, "再单击取消");
        f.grid.ClickForTest(20, 1);
        f.grid.ClickForTest(20, 2);
        Check(f.setup.Single == 20 && f.setup.FusionViews == WeldSetup.DefaultT && Same(f.result.Image, views[20]) && f.viewButton.Text.StartsWith("TT-TT") && f.frames == fr,
            "双击 TT-TT：大图单看它，第一下的勾选撤回：" + f.viewButton.Text);
        f.allButton.PerformClick();
        Check(f.setup.FusionViews == WeldSetup.AllViews && f.setup.Single < 0 && f.allButton.Text == "全不选" && Same(f.result.Image, Max(f.result, WeldSetup.AllViews)), "全选：21 个都参与融合");
        f.allButton.PerformClick();
        Check(f.noFusion && f.result.PeakValue == 0 && f.stateBar.Readout.Contains("一个视图都没选") && f.viewButton.Text.StartsWith("融合 (0)") && f.allButton.Text == "全选", "全不选：大图空着、读数写明：" + f.stateBar.Readout);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_grid_none.png"));
        f.grid.ClickForTest(3, 1);
        Check(!f.noFusion && f.setup.FusionViews == 1u << 3 && f.frames == fr, "全不选后再点一张：只有它");
        f.grid.ClickForTest(3, 1);
        f.grid.ClickForTest(6, 1);   // 回到一个都不选再点 T-T
        f.allButton.PerformClick();  // 全选
        Tidy(f, "小图墙");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_grid_fake.png"));
        f.setup.FusionMask = 0;
        f.layoutSeg.Selected = 0;
        await Task.Delay(300);
        Check(!f.GridOn && f.imgSplit.Panel1Collapsed && f.scenePane.Visible == had3d && !f.allButton.Visible, "切回单图：小图墙收起，三维照旧");
        f.modeSeg.Selected = 0;
        await Idle(f);
    }

    // 小图墙实算：want_views 的帧 FMC 命中缓存；点小图不发内核、合图在一帧以内；16 / 64 阵元单帧耗时、进程内存
    static async Task WeldGridLive(WeldForm f, string bin)
    {
        int fr = f.frames;
        f.modeSeg.Selected = 2;
        UndtResult r = await WeldFrame(f, "multiview_tfm", fr);
        fr = f.frames;
        f.layoutSeg.Selected = 1;
        r = await WeldFrame(f, "multiview_tfm", fr);
        if (r == null) return;
        Check(r.Views != null && r.Views.Length == 21 && r.FmcMs == 0 && f.grid.Count == 21, "切小图墙：内核另返 21 张分图、FMC 命中缓存：" + r.FmcMs + " ms");
        Console.WriteLine("16 阵元小图墙单帧 " + r.RoundMs.ToString("F0") + " ms（内核 " + r.TotalMs.ToString("F0") + " ms）；进程峰值内存 " + MemMb().ToString("F0") + " MB");
        fr = f.frames;
        var sw = Stopwatch.StartNew();
        f.grid.ClickForTest(9, 1);
        double ms = sw.Elapsed.TotalMilliseconds;
        Console.WriteLine("小图墙单击后内存里重合融合图并重画 " + ms.ToString("F1") + " ms（" + r.NX + " × " + r.NZ + " × 21）");
        Check(f.frames == fr && !f.engine.Busy && Same(f.result.Image, Max(f.result, WeldSetup.CornerT)), "实算分图：单击不发内核，融合图 = 勾选的分图逐像素取大");
        Check(ms < 16, "单击勾选在一帧以内：" + ms.ToString("F1") + " ms");
        double[] ga = f.setup.Area;
        double gw = ga[1] - ga[0], gh = ga[3] + 5 - f.setup.WedgeAt(0).Min(p => p[1]), W = f.imgSplit.Width, H = f.imgSplit.Height;
        Orientation want = Math.Min(W / gw, H / 2 / gh) > Math.Min(W / 2 / gw, H / gh) ? Orientation.Horizontal : Orientation.Vertical;
        Check(!f.imgSplit.Panel1Collapsed && f.imgSplit.Orientation == want, "小图墙和融合大图上下还是左右，按融合大图能画多大挑（截面格 " + W + "×" + H + "）：" + f.imgSplit.Orientation);
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_grid.png"));
        f.grid.ClickForTest(9, 1);
        fr = f.frames;
        f.setup.Elements = 64; f.setup.X = -45;
        f.Changed();
        r = await WeldFrame(f, "multiview_tfm", fr);
        if (r != null) Console.WriteLine("64 阵元小图墙单帧 " + r.RoundMs.ToString("F0") + " ms（内核 " + r.TotalMs.ToString("F0") + " ms，FMC " + r.FmcMs.ToString("F0") + " ms）；进程峰值内存 " + MemMb().ToString("F0") + " MB");
        Check(r != null && r.Views != null && r.Views.Length == 21, "64 阵元小图墙算成");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_grid64.png"));
        fr = f.frames;
        f.setup.Elements = 16; f.setup.X = -30;
        f.layoutSeg.Selected = 0;
        f.modeSeg.Selected = 0;
        f.Changed();
        await WeldFrame(f, "sscan", fr);
    }

    // 桌面端审查修复（实算）：#1 焦点框没回车按 F5；#10 手动过期清读数；#2 板减薄后板外缺陷拦计算；#4 窄扇扫 + 粗步长参考孔能算、参考孔失败时状态条和消息报警；
    // #6 零信号不写 ±∞ dB、不误报没选视图；#7 只框 z > T 时三维截面贴图不空；#8 射频色标和光标同一刻度、点色标不改角；#9 A 扫页的幅值取 A 扫；#11 拖色标时小图墙不重画
    static async Task WeldFixes(WeldForm f, string bin)
    {
        await Idle(f);
        Drawer d = f.drawer;
        WeldView v = f.view;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double f0 = f.setup.Freq, T0 = f.setup.T;

        // #1 + #10：手动模式，频率框里打了 3 没回车就按 F5：先提交再算；过期时状态条、抽屉不留上一帧的测量值
        f.calcSeg.Selected = 1;
        f.tree.Select(Probe, -1);
        NumBox fq = Box(f, "中心频率");
        fq.Text = "3";
        f.ActiveControl = fq;
        Check(fq.Typing && f.setup.Freq == f0 && !f.stale, "打了字还没回车：参数没变");
        int fr = f.frames;
        f.KeyForTest(Keys.F5);
        Check(f.setup.Freq == 3 && f.stale && f.stateBar.Readout == "" && d.ReadoutText == "", "#1 焦点框里打了 3 直接按 F5：先提交再算；#10 过期这段峰值、光标读数清空：" + f.stateBar.Readout + " / " + d.ReadoutText);
        UndtResult r = await WeldFrame(f, "sscan", fr);
        Check(r != null && f.stateBar.Readout.StartsWith("峰值") && d.ReadoutText.Contains("幅值 "), "F5 算完：读数回来：" + f.stateBar.Readout);
        f.ActiveControl = null;
        fq = Box(f, "中心频率");
        fq.Text = f0.ToString(inv);
        fq.Commit();
        Check(f.stale && f.stateBar.State == "手动 · 已过期（按 F5 计算）" && f.stateBar.Readout == "" && d.ReadoutText == "" && !v.Readout.Contains("dB"), "#10 手动改参数过期：不在「已过期」旁留旧的 dB 读数：" + f.stateBar.Readout);
        fr = f.frames;
        f.calcSeg.Selected = 0;
        await WeldFrame(f, "sscan", fr);

        // #2：板厚 19.05 → 10，#1 未熔合（z ≈ 12.6）出了底面：树上 ⚠、消息写原因、不发内核
        int done = f.engine.Computed;
        fr = f.frames;
        f.tree.Select(Piece, -1);
        NumBox tb = Box(f, "板厚 T");
        tb.Text = "10";
        tb.Commit();
        await Task.Delay(300);
        Check(f.tree.StateOf(Flaws, 0) == ModelTree.Error && f.stateBar.State.Contains("参数不合理") && d.Messages.Items.Any(m => m.Level == MessageList.Failure && m.Text.StartsWith("#1 未熔合：伸出工件"))
            && f.engine.Computed == done && f.frames == fr, "#2 板减薄到 10 mm：板外缺陷报错、树上 #1 ⚠、不发内核：" + f.stateBar.State);
        tb = Box(f, "板厚 T");
        tb.Text = T0.ToString(inv);
        tb.Commit();
        await WeldFrame(f, "sscan", fr);

        // #4：窄扇扫 59.8° ~ 60.2° + 2 mm 网格：参考孔照样算成（原来「网格与成像区域没有交集」后悄悄没了固定增益）；参考孔失败时状态条橙字、消息写原因
        fr = f.frames;
        WeldSetup s = f.setup;
        double[] grid0 = { s.GridX0, s.GridX1, s.GridZ0, s.GridZ1, s.GridStep };
        s.A0 = 59.8; s.A1 = 60.2; s.AStep = 0.1; s.AutoGrid = false; s.GridStep = 2;
        s.GridZ0 = 10; s.GridZ1 = 30; s.GridX0 = s.ExitX(60, s.X) + 10 * Math.Tan(Math.PI / 3) - 40; s.GridX1 = s.GridX0 + 80;   // 主网格第 0 行有一个点正好在 60° 声线上：主图一定有像素（这里只考参考孔）
        f.Changed();
        r = await WeldFrame(f, "sscan", fr);
        string key = f.setup.ReferenceKey("sscan");
        Check(r != null && f.refError == null && f.refs.ContainsKey(key) && f.stateBar.State.EndsWith("最新") && f.stateBar.Readout.StartsWith("峰值 "), "#4 窄扇扫 + 粗步长：参考孔算成、固定增益照常：" + f.stateBar.State);
        f.setup.Noise = true;
        f.MarkStale();
        f.ShowResult(f.seq, r, key, UndtResult.Fail("模拟：参考孔没算成"));
        Check(f.refError == "模拟：参考孔没算成" && f.stateBar.State.EndsWith("参考孔标定失败") && !f.stateBar.State.EndsWith("最新")
            && d.Messages.Items.Any(m => m.Level == MessageList.Warning && m.Text.StartsWith("参考孔标定失败：模拟") && m.Text.Contains("电子噪声没加")), "#4 参考孔失败：状态条不写绿字「最新」、消息写原因：" + f.stateBar.State);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_ref_fail.png"));
        s.Noise = false;
        s.A0 = 35; s.A1 = 75; s.AStep = 1; s.AutoGrid = true;
        s.GridX0 = grid0[0]; s.GridX1 = grid0[1]; s.GridZ0 = grid0[2]; s.GridZ1 = grid0[3]; s.GridStep = grid0[4];
        fr = f.frames;
        f.Changed();
        r = await WeldFrame(f, "sscan", fr);
        key = s.ReferenceKey("sscan");
        Check(r != null && f.refError == null && f.stateBar.State.EndsWith("最新"), "参考孔好了：警告撤掉：" + f.stateBar.State);

        // #9：停在 A 扫页时幅值取 A 扫在光标时刻的包络（横移光标深度、时刻不变，幅值也不变）；别的页写「截面幅值」
        d.Tab = Drawer.AscanTab;
        v.CursorX = r.PeakX * 1e3; v.CursorZ = r.PeakZ * 1e3;   // 前面假帧的测试把光标留在扇区外了
        var c = new PointF((float)v.CursorX, (float)v.CursorZ);
        v.DragForTest(c, new PointF(c.X + 1, c.Y), 2);   // 先让光标落在像素对得上的位置
        string s1 = d.ReadoutText;
        c = new PointF((float)v.CursorX, (float)v.CursorZ);
        v.DragForTest(c, new PointF(c.X + 3, c.Y), 6);
        string s2 = d.ReadoutText;
        double u = (f.ascan.CursorTime * 1e-6 - r.AscanT0) / r.AscanDt;
        int k = (int)u;
        double env = r.AscanEnv[k] + (r.AscanEnv[k + 1] - r.AscanEnv[k]) * (u - k);
        string want = "幅值 " + Theme.Num(20 * Math.Log10(env / f.refs[key].PeakValue), "0.0") + " dB";
        Check(s1 == s2 && s2.EndsWith(want), "#9 A 扫页：幅值就是 A 扫在光标时刻的样点，横移光标不变：" + s1 + " → " + s2 + "（应为 " + want + "）");
        d.Tab = Drawer.ProfileTab;
        Check(d.ReadoutText.Contains("截面幅值 ") && d.ReadoutText.Contains(" µs"), "#9 剖线页：写明「截面幅值」：" + d.ReadoutText);
        d.Tab = Drawer.AscanTab;

        // #8：射频 —— v = 参考孔峰值时色标正满幅 +1、光标读 1.00（原来按 2 × 参考画，差 2 倍）；点射频色标（色带、刻度字）、双击都不改 A 扫角度
        fr = f.frames;
        f.dispSeg.Selected = 1;
        r = await WeldFrame(f, "sscan", fr);
        double refv = f.refs[key].PeakValue, pv = r.ValueAt(r.PeakX, r.PeakZ);
        v.CursorX = r.PeakX * 1e3; v.CursorZ = r.PeakZ * 1e3;
        Check(r.Kind == "rf" && WeldView.Level(refv, true, refv, 0, 40) == 1 && Math.Abs(WeldView.Level(pv, true, refv, 0, 40) - pv / refv) < 1e-12 && v.Readout.EndsWith(" · " + Theme.Num(pv / refv, "0.00")),
            "#8 射频：色标和光标同一刻度（v = 参考 → +1）：" + v.Readout);
        Rectangle cb = v.BarBounds;
        double a0 = f.setup.Angle;
        int sq = f.seq;
        foreach (Point p in new[] { new Point(cb.Left + cb.Width / 2, cb.Top + cb.Height / 2), new Point(cb.Right + Theme.Px(8), cb.Top + Theme.Px(12)), new Point(cb.Left + 1, cb.Bottom - 2) })
            v.MouseForTest(p, p, 1);
        v.DoubleClickForTest(new Point(cb.Left + cb.Width / 2, cb.Top + cb.Height / 2));
        Check(f.setup.Angle == a0 && f.seq == sq && f.maxed < 0, "#8 点射频色标、刻度字、双击：不改 A 扫角度、不重算、不放大：" + f.setup.Angle);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_rf.png"));
        fr = f.frames;
        f.dispSeg.Selected = 0;
        await WeldFrame(f, "sscan", fr);

        // #7：成像范围只框二次波展开区（z 在 T 之下）：三维截面贴图按真实深度 2T − z 折回来，不空
        fr = f.frames;
        s.AutoGrid = false; s.GridX0 = -80; s.GridX1 = 50; s.GridStep = 0.25; s.GridZ0 = Math.Round(T0 + 1, 2); s.GridZ1 = Math.Round(2 * T0, 2);
        f.Changed();
        r = await WeldFrame(f, "sscan", fr);
        Check(r != null && r.Z0 * 1e3 > T0 && f.scene.Content(Scene3D.Result) != null, "#7 只看 z > T：三维截面贴图不空");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_mirror3d.png"));
        s.AutoGrid = true; s.GridX0 = grid0[0]; s.GridX1 = grid0[1]; s.GridZ0 = grid0[2]; s.GridZ1 = grid0[3]; s.GridStep = grid0[4];
        fr = f.frames;
        f.Changed();
        await WeldFrame(f, "sscan", fr);

        // #6：全零的图（空白工程、视图里没有反射体）：峰值写「无回波」，不写 ±∞ dB、不说「一个视图都没选」；剖线空着；固定、归一都一样
        int nx = 3, nz = 2;
        var zero = new UndtResult
        {
            Ok = true, Mode = "multiview_tfm", Kind = "envelope", Y = f.setup.Y / 1e3, T = f.setup.T / 1e3, NX = nx, NZ = nz, X0 = -0.01, DX = 0.25e-3, Z0 = 0.25e-3, DZ = 0.25e-3,
            MaxAbs = 0, PeakX = -0.01, PeakZ = 0.5e-3, PeakValue = 0, Image = new float[nx * nz], Fs = 25e6, RoundMs = 12,
            ViewIds = Enumerable.Range(0, 21).ToArray(), Views = Enumerable.Range(0, 21).Select(i => new float[nx * nz]).ToArray(),
        };
        foreach (int gain in new[] { 0, 1 })
        {
            f.gainSeg.Selected = gain;
            v.CursorX = -10; v.CursorZ = 0.5;
            f.MarkStale();
            f.ShowResult(f.seq, zero, null, null);
            string all = f.stateBar.Readout + " | " + d.ReadoutText + " | " + v.Readout;
            Check(f.stateBar.Readout == "无回波" && !all.Contains("∞") && !all.Contains("dB") && d.RowProfile.Raw == null && d.ColProfile.Raw == null && d.RowProfile.EmptyText == "无回波",
                "#6 零信号（" + (gain == 0 ? "固定" : "归一") + "）：读数「无回波」、没有 ±∞ dB、剖线空着：" + all);
        }
        f.gainSeg.Selected = 0;
        fr = f.frames;
        f.Changed();
        await WeldFrame(f, "sscan", fr);

        // #11：多视图小图墙，拖色标上柄：拖的每一步只重画主图、三维贴图、剖线（< 10 ms），21 张小图松手才重画一次
        fr = f.frames;
        f.modeSeg.Selected = 2;
        await WeldFrame(f, "multiview_tfm", fr);
        fr = f.frames;
        f.layoutSeg.Selected = 1;
        r = await WeldFrame(f, "multiview_tfm", fr);
        if (r != null && r.Views != null)
        {
            int renders = f.grid.Renders;
            var stamps = new System.Collections.Generic.List<double>();
            var sw = Stopwatch.StartNew();
            Action<double, double> tick = (a, b) => stamps.Add(sw.Elapsed.TotalMilliseconds);
            v.ColorWindow += tick;
            v.MouseForTest(v.BarPoint(6), v.BarPoint(18), 8);
            v.ColorWindow -= tick;
            double per = stamps.Count > 1 ? (stamps.Last() - stamps.First()) / (stamps.Count - 1) : double.NaN;
            Console.WriteLine("小图墙开着拖色标上柄：每步 " + per.ToString("F1") + " ms（" + stamps.Count + " 步；21 张小图松手重画一次）");
            Check(Math.Abs(f.topDb - 18) <= 1 && f.rangeBox.Value == Math.Round(f.topDb + 34) && f.grid.Renders == renders + 1 && per < 10,   // 截面格矮（三维在上 + 小图墙），色标 1 px 约 1 dB
                "#11 拖色标：小图墙只在松手时重画一次（" + (f.grid.Renders - renders) + " 次），每步 " + per.ToString("F1") + " ms，上沿 " + f.topDb + " / 范围 " + f.rangeBox.Value);
            v.DoubleClickForTest(v.BarPoint(-10));
        }
        fr = f.frames;
        f.layoutSeg.Selected = 0;
        f.modeSeg.Selected = 0;
        await WeldFrame(f, "sscan", fr);
        f.tree.Select(Flaws, 0);
        Check(f.setup.Freq == f0 && f.setup.T == T0 && f.topDb == 6 && f.rangeBox.Value == 40 && d.Tab == Drawer.AscanTab, "审查修复测完：参数、色窗、抽屉都回原样");
    }

    // #1：焦点还在数值框里、打了字没回车：Ctrl+S 存的是框里的值；关窗先提交、照样问保存（取消就留在工程里）
    static void WeldCommit(WeldForm f)
    {
        string path = Path.Combine(Path.GetTempPath(), "undt_commit_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        var prompt = f.SavePrompt;
        try
        {
            f.file = path;
            f.tree.Select(Probe, -1);
            double f0 = f.setup.Freq, typed = f0 == 3 ? 4 : 3;
            NumBox fq = Box(f, "中心频率");
            fq.Text = typed.ToString(System.Globalization.CultureInfo.InvariantCulture);
            f.ActiveControl = fq;
            Check(fq.Typing && f.setup.Freq == f0, "打了字还没回车：参数没变");
            f.KeyForTest(Keys.Control | Keys.S);
            WeldSetup back;
            Check(WeldSetup.TryLoad(path, out back) == null && back.Freq == typed && f.setup.Freq == typed && !f.modified, "#1 焦点框里打了字直接 Ctrl+S：存的是框里的值");
            int asked = 0;
            f.SavePrompt = q => { asked++; return DialogResult.Cancel; };
            fq = Box(f, "中心频率");
            fq.Text = f0.ToString(System.Globalization.CultureInfo.InvariantCulture);
            f.ActiveControl = fq;
            Check(!f.modified, "打了字没回车：还不算改过");
            f.Close();
            Check(asked == 1 && !f.IsDisposed && f.Visible && f.setup.Freq == f0 && f.modified,"#1 焦点框里打了字直接关窗：先提交、问保存（取消留在工程里）：问了 " + asked + " 次");
            f.ActiveControl = null;
        }
        finally { File.Delete(path); f.SavePrompt = prompt; }
    }

    // 底部面板：默认展开（三维在上时在截面右边）、A 扫页；日志页有后端信息；消息页列出当前的错误 / 提示 / 说明，点错误跳到模型树对应节点；
    // 收起只剩标签条（A 扫缩略图），贴在图形区最下面整宽、截面占满下排；再展开回到截面右边
    static async Task WeldDrawer(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        Drawer d = f.drawer;
        int w0 = d.Width;
        Check(d.Open && d.Tab == Drawer.AscanTab && d.Parent == f.pair.Panel2 && f.ascan.Visible, "底部面板默认展开在截面右边、A 扫页：" + f.Arrangement);
        d.Tab = Drawer.LogTab;
        Check(d.Log.Visible && !f.ascan.Visible && d.Log.Text.Contains("三维渲染") && (!live || d.Log.Text.Contains("焊缝仿真内核：")), "日志页：三维渲染、计算后端");
        // 造一条错误（#3 沿焊缝范围起点大于终点）、一条提示（楔块前端距 0：终止角入射点出了楔块前端）
        f.setup.WedgeFront = 0;
        f.setup.Flaws[2].Y1 = 0;
        f.Changed();
        d.Tab = Drawer.MessageTab;
        Check(d.Messages.Visible && d.Messages.Errors == 1 && f.tree.StateOf(Flaws, 2) == ModelTree.Error, "消息页：一条错误（#3），树上 #3 ⚠");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_messages.png"));
        f.setup.Flaws[2].Y1 = 340;
        f.Changed();
        Check(d.Messages.Errors == 0 && d.Messages.Warnings == 1 && d.Messages.Items.Any(m => m.Level == MessageList.Warning && m.Text.Contains("前端外") && m.Stage == Probe), "改好 #3：剩一条提示（入射点出了楔块前端），指回探头");
        f.setup.Flaws[2].Y1 = 0;
        f.Changed();
        f.tree.Select(Piece, -1);
        int i = d.Messages.Items.FindIndex(m => m.Level == MessageList.Failure);
        d.Messages.ClickForTest(i);
        Check(f.tree.Stage == Flaws && f.tree.Flaw == 2 && f.propText == "属性 · #3 焊趾裂纹" && f.propNote.Text.Contains("沿焊缝范围起点大于终点") && f.hot == WeldForm.HotFlaw + 2,
            "点错误消息：跳到 #3 焊趾裂纹，属性面板底部红字，洋红标出：" + f.propText);
        f.setup.Flaws[2].Y1 = 340;   // 有错误时不出提示（先改错）：改好 #3，提示才出来
        f.Changed();
        i = d.Messages.Items.FindIndex(m => m.Level == MessageList.Warning);
        Check(i >= 0, "改好 #3 后提示出来");
        if (i >= 0) d.Messages.ClickForTest(i);
        Check(f.tree.Stage == Probe && f.propText == "属性 · 探头" && f.propNote.ForeColor == Theme.Orange && f.propNote.Text.Contains("前端外"), "点提示消息：跳到探头，属性面板底部橙字");
        int fr = f.frames;
        NumBox front = Box(f, "前端距");   // 在探头页的框里改回 4（和用户一样走输入框）
        front.Text = "4";
        front.Commit();
        Check(f.setup.WedgeFront == 4 && f.propNote.Text == "", "端距改回 4：提示消失");
        if (live) await WeldFrame(f, "sscan", fr);
        Check(d.Messages.Errors == 0 && d.Messages.Warnings == 0, "都改好：消息里只剩说明");
        // 收起 / 展开
        d.Tab = Drawer.AscanTab;
        d.Open = false;
        Check(!d.Open && d.Parent == f.gfxHost && d.Height == Drawer.StripH + 1 && d.Width == f.gfxHost.Width && f.pair.Panel2Collapsed && !f.ascan.Visible && f.imgPane.Visible,
            "收起成一行（A 扫缩略图），贴在图形区最下面整宽，截面占满下排");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_drawer_closed.png"));
        d.Open = true;
        Check(d.Open && d.Parent == f.pair.Panel2 && Math.Abs(d.Width - w0) <= 1 && f.ascan.Visible, "再展开回到截面右边，宽度照旧：" + d.Width + " / " + w0);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_drawer_open.png"));
    }

    // 左栏手动收起：模型树标题行 ‹ 把左栏（模型树 + 属性页）收成 40 px 图标条（› 展开回原宽）；图标条上点一个阶段：左栏展开、属性页换到那一阶段；
    // 用户收起的，窄屏切回常规屏时不弹回。截图 ui_weld_fold.png：左栏收起、多视图小图墙的宽视野
    static async Task WeldFold(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        f.tree.Select(Probe, -1);
        int treeD = f.cols.SplitterDistance;
        f.tree.Fold.PerformClick();
        Check(f.tree.Compact && f.treeFolded && f.cols.SplitterDistance == ModelTree.CompactWidth && f.leftSplit.Panel2Collapsed && !f.tree.Fold.Shrink && !f.narrow,
            "模型树 ‹：左栏收成 40 px 图标条（属性页一起收起），按钮换成 ›");
        int fr = f.frames;
        f.modeSeg.Selected = 2;
        f.layoutSeg.Selected = 1;
        if (live)
        {
            UndtResult r = await WeldFrame(f, "multiview_tfm", fr);
            for (int t = 0; t < 50 && (r == null || r.Views == null); t++) { await Task.Delay(100); r = f.result; }
        }
        Tidy(f, "左栏收起的小图墙");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_fold.png"));
        Fit(f, 1366, 768);
        await Task.Delay(300);
        Fit(f, 1440, 860);
        await Task.Delay(300);
        Check(!f.narrow && f.tree.Compact && f.leftSplit.Panel2Collapsed && f.show3d && f.drawer.Open, "窄屏切回常规屏：用户收起的左栏不弹回（三维、底部面板照常）");
        f.tree.ClickForTest(Env, -1);
        Check(!f.tree.Compact && !f.treeFolded && !f.leftSplit.Panel2Collapsed && f.cols.SplitterDistance == treeD && f.tree.Stage == Env && f.propText == "属性 · 环境",
            "图标条上点「环境」：左栏展开回 " + treeD + " px、属性页换到环境：" + f.cols.SplitterDistance);
        f.tree.Fold.PerformClick();
        f.tree.Fold.PerformClick();
        Check(!f.tree.Compact && f.cols.SplitterDistance == treeD && f.tree.Fold.Shrink, "‹ 再 ›：展开回 " + treeD + " px：" + f.cols.SplitterDistance);
        f.layoutSeg.Selected = 0;
        f.modeSeg.Selected = 0;
        await Idle(f);
    }


    // 三维改布局不闪、拉窗边不抖：VTK（默认）的 OpenGL 子窗口藏着，三维面板在 WM_PAINT 里贴 VTK 读回的那一帧（和窗口其余部分同一次上屏）；
    // 拖分隔条、拉窗边时和 WPF 一样开整窗双缓冲，松手关掉；拖分隔条的过程中三维不画 VTK（贴上一帧）、松手补画一帧最终大小的，每步 ms 另外量；拉窗边每一步当场按新大小画。
    // 收起 / 展开左栏、换布局、底部面板收起 / 展开、放大 / 还原、三维开关、切小图墙 —— 每一下三维只画一帧（排完版整窗重画那一次：不画中间大小、不画两遍），
    // 画的就是最终大小（面板 = VTK 窗口 = 那一帧的大小）；拖截面 | 底部面板、模型树 | 属性页分隔条三维大小不变，一帧都不画。
    static async Task WeldVtk(WeldForm f, bool live)
    {
        for (int t = 0; t < 60 && (f.engine.Busy || live && f.stale); t++) await Task.Delay(100);
        Scene3D sc = f.scene;
        bool smooth = false;
        if (sc.VtkHostControl == null)
        {
            f.gfx.DragForTest(-20, 2, () => smooth |= Ios.IsSmooth(f));
            f.gfx.DragForTest(20, 2);
            Check(smooth && !Ios.IsSmooth(f), "WPF 三维（" + sc.Backend + "）：拖分隔条时照旧整窗双缓冲，松手关掉");
            Console.WriteLine("三维用 WPF：拖分隔条时整窗双缓冲" + (smooth ? "开着" : "没开") + "，松手" + (Ios.IsSmooth(f) ? "没关" : "关掉"));
            return;
        }
        Control vh = sc.VtkHostControl;
        int same = 0, all = 0;
        using (var a = new Bitmap(vh.Width, vh.Height))
        using (Bitmap b = sc.Snapshot())
        {
            vh.DrawToBitmap(a, new Rectangle(0, 0, vh.Width, vh.Height));   // WM_PRINT 走面板自己的 OnPaint
            for (int y = 0; y < a.Height; y += 3)
                for (int x = 0; x < a.Width; x += 3) { all++; Color p = a.GetPixel(x, y), q = b.GetPixel(x, y); if (Math.Abs(p.R - q.R) <= 2 && Math.Abs(p.G - q.G) <= 2 && Math.Abs(p.B - q.B) <= 2) same++; }
        }
        Check(sc.GlHidden && same == all, "VTK 三维走普通窗口绘制：OpenGL 子窗口藏着，面板贴的和 VTK 现画的一帧逐点一样（" + same + " / " + all + "）");
        int steps = 0;
        Func<string, int, Action, Task> one = async (what, want, act) =>
        {
            for (int t = 0, last = -1; t < 30 && sc.Renders != last; t++) { last = sc.Renders; await Task.Delay(100); }   // 上一步排着的都画完、静下来
            int r0 = sc.Renders;
            act();
            await Task.Delay(300);
            int n = sc.Renders - r0;
            Size[] z = sc.VtkSizes;
            Check(n == want && (want == 0 || z[0] == z[1] && z[1] == z[2]) && !Ios.IsSmooth(f),
                "VTK " + what + "：三维画了 " + n + " 帧（应 " + want + "）；面板 / VTK 窗口 / 那一帧 " + string.Join(" / ", z.Select(s => s.Width + "×" + s.Height)));
            steps++;
        };
        Check(f.Stacked, "VTK 数帧在「三维在上」里做：" + f.Arrangement);
        int d0 = f.gfx.SplitterDistance, p0 = f.pair.SplitterDistance, c0 = f.cols.SplitterDistance, l0 = f.leftSplit.SplitterDistance;
        // 拖分隔条：拖动中三维一帧都不画（贴上一帧、按 VTK 水平视场角摆），松手补画一帧最终大小的；只重画分隔条两边。每步多少 ms 记下来，图形区里的分隔条 < 20 ms
        int during = 0;
        var stepMs = new System.Collections.Generic.Dictionary<string, double>();
        Action<string, SoftSplit, int, int> drag = (name, s, d, n) =>
        {
            int r = sc.Renders;
            var ms = new System.Collections.Generic.List<double>();
            var sw = Stopwatch.StartNew();
            double last = 0;
            s.DragForTest(d, n, () => { smooth |= Ios.IsSmooth(f); double now = sw.Elapsed.TotalMilliseconds; ms.Add(now - last); last = now; });
            during += sc.Renders - r;
            ms.Sort();
            stepMs[name] = Math.Max(stepMs.ContainsKey(name) ? stepMs[name] : 0, ms[ms.Count / 2]);
        };
        await one("拖三维 | 下排分隔条 6 步", 1, () => drag("三维 | 下排", f.gfx, -60, 6));
        await one("拖回去", 1, () => drag("三维 | 下排", f.gfx, 60, 6));
        await one("拖截面 | 底部面板分隔条（三维大小不变，不画）", 0, () => drag("截面 | 底部面板", f.pair, -60, 6));
        await one("拖回去", 0, () => drag("截面 | 底部面板", f.pair, 60, 6));
        await one("拖左栏分隔条 4 步", 1, () => drag("左栏", f.cols, 40, 4));
        await one("拖回去", 1, () => drag("左栏", f.cols, -40, 4));
        await one("拖模型树 / 属性页分隔条（三维不动，不画）", 0, () => drag("模型树 | 属性页", f.leftSplit, 30, 6));
        await one("拖回去", 0, () => drag("模型树 | 属性页", f.leftSplit, -30, 6));
        Check(smooth && during == 0 && f.gfx.SplitterDistance == d0 && f.pair.SplitterDistance == p0 && f.cols.SplitterDistance == c0 && f.leftSplit.SplitterDistance == l0,
            "拖的时候开整窗双缓冲、三维一帧都不画（" + during + "），拖回去布局照旧：" + f.gfx.SplitterDistance + "/" + d0 + " " + f.pair.SplitterDistance + "/" + p0 + " " + f.cols.SplitterDistance + "/" + c0 + " " + f.leftSplit.SplitterDistance + "/" + l0);
        // 耗时和上面的帧数分开验收：机器忙（后台下载、别的测试）只会让一步变慢、不会变快，所以每条来回拖 3 趟、取最快那趟（每趟是每步中位数）；限值照旧 20 ms
        var best = new System.Collections.Generic.Dictionary<string, double>();
        foreach (var it in new[] { Tuple.Create("三维 | 下排", f.gfx, -60, 6), Tuple.Create("截面 | 底部面板", f.pair, -60, 6), Tuple.Create("左栏", f.cols, 40, 4), Tuple.Create("模型树 | 属性页", f.leftSplit, 30, 6) })
            for (int k = 0; k < 3; k++)
            {
                for (int t = 0, last = -1; t < 30 && sc.Renders != last; t++) { last = sc.Renders; await Task.Delay(100); }
                stepMs.Remove(it.Item1);
                drag(it.Item1, it.Item2, it.Item3, it.Item4);
                drag(it.Item1, it.Item2, -it.Item3, it.Item4);
                best[it.Item1] = Math.Min(best.ContainsKey(it.Item1) ? best[it.Item1] : double.MaxValue, stepMs[it.Item1]);
            }
        string steps1 = string.Join("，", best.Select(kv => kv.Key + " " + kv.Value.ToString("F1") + " ms"));
        Console.WriteLine("拖分隔条每步（3 趟里最快那趟的中位数，" + f.Width + "×" + f.Height + "）：" + steps1);
        Check(best.Where(kv => kv.Key != "左栏").All(kv => kv.Value < 20), "图形区、模型树 | 属性页的分隔条拖一步 < 20 ms：" + steps1);
        // 拉窗边（系统拖动循环 WM_ENTERSIZEMOVE … WM_EXITSIZEMOVE，这里不用鼠标、直接改大小）：整窗双缓冲开着；每一步三维当场按新大小画一帧
        // （和窗口边同一步上屏、不拉伸上一帧），松手不用再补。帧数、大小在这里验，耗时不卡
        for (int t = 0, last = -1; t < 30 && sc.Renders != last; t++) { last = sc.Renders; await Task.Delay(100); }
        Size keep = f.Size;
        SendMessage(f.Handle, 0x0231, IntPtr.Zero, IntPtr.Zero);
        bool sizing = Ios.IsSmooth(f), each = true;
        var perStep = new System.Collections.Generic.List<int>();
        foreach (Size st in new[] { new Size(9, 0), new Size(9, 0), new Size(9, 7), new Size(-9, 0), new Size(-9, -7), new Size(-9, 0) })
        {
            int r = sc.Renders;
            f.Size = new Size(f.Width + st.Width, f.Height + st.Height);
            Size[] z = sc.VtkSizes;
            perStep.Add(sc.Renders - r);
            each &= z[0] == z[1] && z[1] == z[2];
        }
        SendMessage(f.Handle, 0x0232, IntPtr.Zero, IntPtr.Zero);
        int r1 = sc.Renders;
        await Task.Delay(300);
        Size[] zs = sc.VtkSizes;
        Check(sizing && each && perStep.All(n => n == 1) && sc.Renders - r1 == 0 && zs[0] == zs[1] && zs[1] == zs[2] && !Ios.IsSmooth(f) && f.Size == keep,
            "VTK 拉窗边 6 步：整窗双缓冲开着，每一步三维当场按新大小画一帧（" + string.Join(" ", perStep) + "），松手不用补（" + (sc.Renders - r1) + " 帧）：面板 / VTK 窗口 / 那一帧 " + string.Join(" / ", zs.Select(s => s.Width + "×" + s.Height)));
        steps++;
        await one("左栏 ‹ 收成图标条", 1, () => f.tree.Fold.PerformClick());
        await one("左栏 › 展开", 1, () => f.tree.Fold.PerformClick());
        await one("换成并排", 1, () => f.SetLayoutPref(1));
        await one("换回自动（三维在上）", 1, () => f.SetLayoutPref(0));
        await one("底部面板收起（标签条贴到最下面，三维跟着变矮）", 1, () => f.drawer.Open = false);
        await one("底部面板展开", 1, () => f.drawer.Open = true);
        await one("双击三维放大", 1, () => f.ToggleMax(1));
        await one("再双击还原", 1, () => f.ToggleMax(1));
        await one("双击截面放大（三维收起，不画）", 0, () => f.ToggleMax(0));
        await one("还原（三维回来）", 1, () => f.ToggleMax(0));
        await one("关三维", 0, () => f.view3dButton.PerformClick());
        await one("开三维", 1, () => f.view3dButton.PerformClick());
        if (live)
        {
            int fr = f.frames;
            f.modeSeg.Selected = 2;
            f.layoutSeg.Selected = 1;
            UndtResult r = await WeldFrame(f, "multiview_tfm", fr);
            for (int t = 0; t < 50 && (r == null || r.Views == null); t++) { await Task.Delay(100); r = f.result; }
            await one("小图墙 → 单图（内存里重合融合图、换三维截面贴图，和排版的重画并成一帧）", 1, () => f.layoutSeg.Selected = 0);
            await one("单图 → 小图墙", 1, () => f.layoutSeg.Selected = 1);
            fr = f.frames;
            f.layoutSeg.Selected = 0;
            f.modeSeg.Selected = 0;
            await WeldFrame(f, "sscan", fr);
        }
        Console.WriteLine("VTK 改布局：" + steps + " 种操作逐一核对三维帧数、大小；" + sc.Backend);
    }

    // 最小化再还原、缩到极小再放回（实机最小化时 SplitterDistance 抛过 InvalidOperationException）：不出异常，布局还原
    static async Task WeldMinimize(WeldForm f)
    {
        await Idle(f);
        int treeD = f.cols.SplitterDistance, propD = f.leftSplit.SplitterDistance;
        f.WindowState = FormWindowState.Minimized;
        await Task.Delay(300);
        f.WindowState = FormWindowState.Normal;
        await Task.Delay(300);
        Check(!f.narrow && !f.tree.Compact && f.cols.SplitterDistance == treeD && f.leftSplit.SplitterDistance == propD, "最小化再还原：布局照旧：" + f.cols.SplitterDistance + " / " + f.leftSplit.SplitterDistance);
        Size min = f.MinimumSize;
        f.MinimumSize = new Size(1, 1);
        foreach (Size s in new[] { new Size(600, 400), new Size(320, 200), new Size(160, 90), new Size(60, 40) }) { f.Size = s; await Task.Delay(150); }
        f.MinimumSize = min;
        Fit(f, 1440, 860);
        await Task.Delay(400);
        Check(!f.narrow && !f.tree.Compact && f.cols.SplitterDistance == treeD && f.leftSplit.SplitterDistance == propD && f.show3d && f.drawer.Open,
            "缩到极小再放回 1440×860：没有异常，布局还原：" + f.cols.SplitterDistance + " / " + f.leftSplit.SplitterDistance);
    }

    // 文件 ▾ → 新建工程…：空白平板、示例（圆柱锻件平底孔、对接焊缝）；平底孔、接触式、楔块外形（下拉）、自定义成像范围（有 dll 时实算，否则只看几何和属性页）。
    // 截图 ui_weld_plate / forging / contact / contact_grid / wedge / area.png
    static async Task WeldPieces(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        int fr = f.frames;
        await NewVia(f, "plate", false);
        await Task.Delay(300);
        Check(f.setup.Piece == "plate" && f.file == null && !f.modified && f.Text == "UNDT Sim · 未命名 · 平板试块" && f.setup.Flaws.Count == 0 && f.tree.Rows.Count == 5 && f.tree.Stage == Piece
            && f.propText == "属性 · 工件" && f.stateBar.Note == "新建平板试块", "文件 ▾ → 新建平板试块：空白（没有缺陷），默认选中工件：" + f.Text + " / " + f.tree.Rows.Count + " 行 / " + f.stateBar.Note);
        f.tree.Select(Piece, -1);
        Check(!Shows(f, "坡口半角") && Shows(f, "宽") && Shows(f, "厚 T") && f.pieceDrop.Selected == 0, "平板：没有坡口参数、开放宽 / 长 / 厚");
        if (live) Check(f.fresh && f.Stacked && !f.imgPane.Visible && f.frames == fr, "新建平板：还没算、只有三维；截面宽扁，自动「三维在上」：" + f.Arrangement);
        UndtResult r = live ? await WeldFrame(f, "sscan", fr) : null;
        if (live) Check(r != null && r.NX == 801, "平板全宽成像网格 801 列：" + (r != null ? r.NX : 0));
        double[][] w = f.setup.WedgeAt(f.setup.X);
        var grab = new PointF((float)w.Average(p => p[0]), (float)(w.Average(p => p[1]) * 0.5));
        f.view.DragForTest(grab, new PointF(grab.X + 50, grab.Y), 10);
        Check(f.setup.X > 0, "平板：探头能拖过中心（没有焊趾防碰撞）：x = " + f.setup.X);
        if (live) await WeldFrame(f, "sscan", fr);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_plate.png"));

        fr = f.frames;
        await NewVia(f, "forging", true);   // 示例：Φ3 平底孔 + 气孔
        await Task.Delay(300);
        Check(f.setup.IsForging && f.setup.Y == 0 && f.setup.X == 0 && f.view.InSectionAt(0) && f.Text == "UNDT Sim · 未命名 · 圆柱锻件" && f.tree.Rows[0].Summary == "锻件 · 碳钢"
            && f.tree.Rows[1].Summary == "16 阵元 · 接触", "新建圆柱锻件：探头在圆心、平底孔在截面里，接触式");
        Check(!f.setup.HasWedge && f.setup.WaveIn == "L" && f.setup.D == 150, "锻件默认 Ø150、接触式纵波");
        Check(f.layoutPref == 0 && !f.Stacked && (!live || f.fresh && !f.imgPane.Visible && f.scenePane.Visible), "锻件截面高瘦：自动换成并排（还没算时只有三维）：" + f.Arrangement);
        if (live)
        {
            await Task.Delay(300);
            Shot(f, Path.Combine(bin, "ui_weld_forging_fresh.png"));
        }
        f.tree.Select(Piece, -1);
        Check(Shows(f, "外径 D") && Shows(f, "高度 T"), "锻件：外径、高度");
        f.modeSeg.Selected = 1;
        var sw = Stopwatch.StartNew();
        r = live ? await WeldFrame(f, "tfm", fr) : null;
        if (live)
        {
            Console.WriteLine("锻件 Ø150 × 400 接触式 TFM 单帧 " + (r != null ? r.RoundMs.ToString("F0") : "?") + " ms（等到 " + sw.ElapsedMilliseconds + " ms，含参考孔）；进程峰值内存 " + MemMb().ToString("F0") + " MB");
            Check(r != null && r.NX == 151 && r.NZ == 400 && r.FlawsInSection.Contains("#1 平底孔"), "锻件 151 × 400、平底孔在截面里");
            Check(f.pair.Parent == f.gfx.Panel1 && f.imgPane.Parent == f.pair.Panel1 && f.scenePane.Parent == f.pair.Panel2 && f.drawer.Parent == f.gfx.Panel2, "锻件算过：上面截面 | 三维，下面整宽底部面板：" + f.Arrangement);
        }
        f.tree.Select(Flaws, 0);
        Tidy(f, "锻件平底孔");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_forging.png"));
        f.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "fbh"));
        await Task.Delay(200);
        Check(f.setup.Flaws.Last().Type == "fbh" && f.setup.Flaws.Last().Id == "#3 平底孔" && Shows(f, "直径") && Shows(f, "倾角") && Shows(f, "中心 y"), "新增平底孔：直径、倾角、中心 y");
        f.modeSeg.Selected = 0;

        // 新建对接焊缝 → 接触式
        fr = f.frames;
        await NewVia(f, "weld", true);   // 后面窄屏要看缺陷列表：用 4 个缺陷的示例
        await Task.Delay(300);
        f.tree.Select(Probe, -1);
        await Task.Delay(100);
        f.wedgeSeg.Selected = 1;
        await Task.Delay(300);
        Check(!f.setup.HasWedge && f.setup.A0 == -45 && f.setup.A1 == 45 && f.setup.Angle == 0 && !Shows(f, "倾角") && !Shows(f, "外形") && !Shows(f, "高度") && Shows(f, "纵波（接触式）")
            && !f.drawer.Messages.Items.Any(m => m.Text.Contains("临界角")), "接触式：楔块参数收起、扇扫 −45° ~ 45°、A 扫 0°，没有临界角说明");
        f.tree.Select(Env, -1);
        await Task.Delay(100);
        Check(!Shows(f, "楔块混响") && Shows(f, "晶粒散斑"), "接触式没有楔块混响");
        f.tree.Select(Probe, -1);
        r = live ? await WeldFrame(f, "sscan", fr) : null;
        if (live) Check(r != null && r.AscanRf != null && Math.Abs(r.RayExitX * 1e3 - f.setup.X) < 1e-6, "接触式 S 扫、A 扫：入射点是阵列中心");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_contact.png"));
        fr = f.frames;
        f.modeSeg.Selected = 2;
        f.layoutSeg.Selected = 1;
        Check(f.viewButton.Visible && f.allButton.Visible, "接触式多视图有小图墙");
        if (live)
        {
            r = await WeldFrame(f, "multiview_tfm", fr);
            for (int t = 0; t < 50 && (r == null || r.Views == null); t++) { await Task.Delay(100); r = f.result; }
            Check(r != null && r.Views != null && r.Views.Length == 3 && f.grid.Count == 3 && f.grid.Text.Contains("3 列 × 1 行"), "接触式全视图 3 张横排：" + f.grid.Text);
            await Task.Delay(300);
            Shot(f, Path.Combine(bin, "ui_weld_contact_grid.png"));
        }
        f.layoutSeg.Selected = 0;
        f.modeSeg.Selected = 0;

        // 楔块外形：下拉
        f.wedgeSeg.Selected = 0;
        await Task.Delay(300);
        Check(f.setup.HasWedge && f.setup.A0 == 35 && Shows(f, "外形") && Shows(f, "前端距") && f.shapeDrop != null && f.shapeDrop.Count == 4, "换回有楔块：外形（下拉）、端距回来，扇扫 35° ~ 75°");
        Item(f.shapeDrop.Menu(), "前斜梯形").PerformClick();
        await Task.Delay(200);
        Check(f.setup.WedgeShape == 2 && f.setup.WedgeAt(f.setup.X).Length == 6 && f.tree.Rows[1].Summary == "16 阵元 · 36°", "下拉换楔块外形：前斜梯形（树上摘要只写阵元数和楔块角，外形看属性页）");
        Shot(f, Path.Combine(bin, "ui_weld_wedge.png"));
        f.shapeDrop.Selected = 0;

        // 自定义成像范围
        fr = f.frames;
        f.tree.Select(Area, -1);
        await Task.Delay(100);
        Check(f.gridBoxes.All(b => !b.Parent.Enabled) && f.gridBoxes[1].Value == 50 && f.hot == -1 && !f.view.HotArea && !All<GroupHeader>(f.page).Any(h => h.Text == "成像范围"),
            "自动适配时成像范围灰着、显示自动值；自动的范围就是整张图，选中不标洋红；页顶不再写一遍「成像范围」");
        f.autoSwitch.Flip();
        await Task.Delay(300);
        Check(!f.setup.AutoGrid && f.gridBoxes.All(b => b.Parent.Enabled) && f.setup.GridX1 == 50 && f.hot == WeldForm.HotArea && f.view.HotArea, "关掉自动：从自动值开始改；自定义的范围选中时洋红标出");
        foreach (var kv in new[] { Tuple.Create(0, "-50"), Tuple.Create(1, "30"), Tuple.Create(3, "19"), Tuple.Create(4, "0.2") }) { f.gridBoxes[kv.Item1].Text = kv.Item2; f.gridBoxes[kv.Item1].Commit(); }
        Check(f.setup.GridX0 == -50 && f.setup.GridX1 == 30 && f.setup.GridZ1 == 19 && f.setup.GridStep == 0.2 && f.propNote.Text == "" && f.tree.Rows.Last().Summary == "自定义", "自定义成像范围：" + f.propNote.Text);
        if (live)
        {
            r = await WeldFrame(f, "sscan", fr);
            Check(r != null && Math.Abs(r.X0 + 0.05) < 1e-9 && r.NX == 401 && Math.Abs(r.DX - 0.2e-3) < 1e-12, "内核网格就是自定义的范围：" + (r != null ? r.X0 + " " + r.NX : "") + "（" + (f.manual ? "手动" : "实时") + "，" + f.stateBar.State + "，" + f.stateBar.Note + "）");
        }
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_area.png"));

        // 局部成像（反馈：成像范围缩到焊缝右边 10 ~ 50，探头被夹过焊缝、报「探头放不下」）：成像范围只管算哪块图，探头留在原地；
        // 截面画面包住楔块和成像范围、范围虚线框出来；范围外的楔块照样拖（拖时画面不动，松手再包住）
        double px = f.setup.X;
        fr = f.frames;
        foreach (var kv in new[] { Tuple.Create(1, "50"), Tuple.Create(0, "10"), Tuple.Create(3, "38.1") }) { f.gridBoxes[kv.Item1].Text = kv.Item2; f.gridBoxes[kv.Item1].Commit(); }
        double[][] wg = f.setup.WedgeAt(f.setup.X);
        RectangleF vw = f.view.World;
        Check(f.setup.X == px && f.setup.Check() == null && f.propNote.Text == "" && vw.Left <= wg.Min(p => p[0]) && vw.Right >= 50 - 1e-3,
            "成像范围缩到 10 ~ 50：探头不动、不报错，截面画面包住楔块：x = " + f.setup.X + "，画面 " + vw.Left + " ~ " + vw.Right.ToString("R") + "，" + f.setup.Check());
        if (live)
        {
            r = await WeldFrame(f, "sscan", fr);
            Check(r != null && Math.Abs(r.X0 - 0.01) < 1e-9 && Math.Abs(r.RayExitX * 1e3 - f.setup.ExitX(f.setup.Angle, px)) < 1e-6, "局部成像照算，探头还在原处：" + (r != null ? r.X0 + " " + r.RayExitX : ""));
        }
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_area_local.png"));
        f.tree.Select(Probe, -1);
        fr = f.frames;
        grab = new PointF((float)wg.Average(p => p[0]), (float)(wg.Average(p => p[1]) * 0.5));
        double tol = 1 / (f.view.S(1, 0).X - f.view.S(0, 0).X) + 0.05;   // 鼠标按整像素走，位置再按 0.1 mm 取整
        f.view.DragForTest(grab, new PointF(grab.X - 10, grab.Y), 5);
        Check(Math.Abs(f.setup.X - (px - 10)) <= tol && f.view.World.Left <= f.setup.WedgeAt(f.setup.X).Min(p => p[0]),
            "范围外的楔块照样拖，松手后画面包住它：x = " + f.setup.X + "（容差 " + tol.ToString("F2") + " mm），画面左边 " + f.view.World.Left);
        if (live) await WeldFrame(f, "sscan", fr);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_area_drag.png"));
        f.xBox.Text = px.ToString(System.Globalization.CultureInfo.InvariantCulture);
        f.xBox.Commit();
        Check(f.setup.X == px, "位置框改回原处：x = " + f.setup.X);
        f.tree.Select(Area, -1);
        await Task.Delay(100);
        f.autoSwitch.Flip();
        await Task.Delay(300);
        Check(f.setup.AutoGrid && f.gridBoxes[0].Value == -80, "打开自动适配：回到自动范围");
    }

    // 窄屏 1366×768：左栏照旧（模型树在上、属性在下，参数行距 24）、三维照旧在上、底部面板收成标签条（A 扫缩略图），功能区放不下的组收成「组名 ▾」；
    // 底部面板一键展开；回到 1440×860 全部还原
    static async Task WeldNarrow(WeldForm f, string bin)
    {
        await Idle(f);
        Fit(f, 1366, 768);
        await Task.Delay(400);
        Check(f.narrow && !f.tree.Compact && f.cols.SplitterDistance == Theme.Px(272) && f.show3d && f.scenePane.Visible && f.Stacked && !f.drawer.Open && f.drawer.Parent == f.gfxHost && f.drawer.Height == Drawer.StripH + 1,
            "1366×768 窄屏：左栏、三维照旧，底部面板收成一行：" + f.Arrangement);
        string folded = TopBarTidy(f, "1366×768");
        f.tree.ClickForTest(Probe, -1);
        Check(f.tree.Stage == Probe && f.propText == "属性 · 探头" && Box(f, "阵元数").Parent.Height == Theme.Px(22), "窄屏：输入框 22 px 高（行距 24）");
        Tidy(f, "窄屏探头页");
        f.tree.ClickForTest(Flaws, -1);
        Check(f.tree.Stage == Flaws && f.tree.Flaw == -1 && Shows(f, "#2 未焊透"), "窄屏点「缺陷」：缺陷列表页");
        f.modeSeg.Selected = 2;
        f.layoutSeg.Selected = 1;
        await Idle(f);
        Tidy(f, "窄屏小图墙");
        f.layoutSeg.Selected = 0;
        f.modeSeg.Selected = 0;
        await Idle(f);
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_narrow.png"));
        Ribbon.Group model = f.ribbon.Groups.First(g => g.Name == "模型");
        Check(model.Folded && folded.StartsWith("模型"), "1366×768：功能区先收「模型」（模型树就在左边）：" + folded);
        if (model.Folded)
        {
            model.Fold.PerformClick();
            ContextMenuStrip mm = f.ribbon.LastFold;
            Check(mm != null && mm.Visible && mm.Items.Cast<ToolStripItem>().Select(i => i.Text).SequenceEqual(new[] { "工件", "探头", "环境", "成像范围", "", "新增缺陷" }), "收起的「模型 ▾」点开：选阶段、新增缺陷");
            Item(mm, "环境").PerformClick();
            Check(f.tree.Stage == Env && f.propText == "属性 · 环境", "「模型 ▾ → 环境」：选中环境");
            mm.Close();
            ToolStripDropDown add = ((ToolStripMenuItem)Item(mm, "新增缺陷")).DropDown;
            model.Fold.PerformClick();   // 再点一次：上一个收起组菜单先释放
            f.ribbon.LastFold.Close();
            ContextMenuStrip fm = f.tree.FlawMenu(0);
            ToolStripDropDown sub = ((ToolStripMenuItem)fm.Items[0]).DropDown;
            fm.Dispose();
            Check(mm.IsDisposed && add.IsDisposed && sub.IsDisposed, "菜单释放时，自己挂上去的子菜单（「新增缺陷 ▸」、缺陷右键「新增 ▸」）一起释放");
        }
        f.panelButton.PerformClick();
        Check(f.drawer.Open && f.drawer.Parent == f.pair.Panel2 && f.ascan.Visible, "窄屏：功能区「底部面板」一键展开");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_narrow_panel.png"));
        f.panelButton.PerformClick();
        Fit(f, 1440, 860);
        await Task.Delay(400);
        Check(!f.narrow && !f.tree.Compact && f.cols.SplitterDistance == Theme.Px(272) && f.show3d && f.drawer.Open && f.drawer.Parent == f.pair.Panel2,
            "回到 1440×860：底部面板还原");
    }

    // 工作台「文件 ▾」：新建换工件并改窗口标题；保存成 .undt 再打开一样；打开坏文件不动当前工程；旧 .utweld 能打开（#1 停用：○）；打开、保存都记进最近工程。
    // 未保存提示（SavePrompt 代替弹窗）：没改过不问；取消 → 新建 / 打开 / 返回启动页 / 恢复默认 / 关窗都停下；保存但写不进去 → 停下；保存 → 存好再新建；不保存 → 照常回启动页
    static async Task WeldProject(WeldForm f, string legacy)
    {
        Check(f.FileItem("新建工程…") != null && f.FileItem("打开…") != null && f.FileItem("保存") != null && f.FileItem("另存为…") != null && f.FileItem("导出截图…") != null
            && f.FileItem("返回启动页") != null && f.FileItem("新建") == null && f.FileItem("示例工程") == null
            && f.FileItem("保存").ShortcutKeyDisplayString == "Ctrl+S" && f.FileItem("打开…").ShortcutKeyDisplayString == "Ctrl+O" && f.FileItem("另存为…").ShortcutKeyDisplayString == "Ctrl+Shift+S",
            "文件 ▾：新建工程…（没有新建 ▸ / 示例工程 ▸ 子菜单）、打开、保存、另存为、导出截图、返回启动页，带快捷键");
        f.NewProject("plate");
        Check(f.setup.Piece == "plate" && f.file == null && !f.modified && f.Text == "UNDT Sim · 未命名 · 平板试块", "新建平板试块：" + f.Text);
        string path = Path.Combine(Path.GetTempPath(), "undt_sim_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        try
        {
            f.setup.T = 30;
            f.file = path;
            f.SaveProject(false);
            Check(File.Exists(path) && f.Text == "UNDT Sim · " + Path.GetFileNameWithoutExtension(path) && !f.modified && f.stateBar.Note.StartsWith("已保存 "), "保存 .undt：" + f.Text);
            f.NewProject("forging");
            Check(f.OpenFile(path) == null && f.setup.Piece == "plate" && f.setup.T == 30 && f.file == path, "打开刚存的 .undt 一样");
            File.WriteAllText(path, "{\"Elements\": 0}");
            string why = f.OpenFile(path);
            Check(why != null && why.Contains("阵元数") && f.setup.T == 30, "打开坏工程：给原因、当前工程不动：" + why);
        }
        finally { File.Delete(path); }
        Check(f.OpenFile(legacy) == null && f.setup.X == -35 && f.Text == "UNDT Sim · weld_legacy" && f.tree.Rows.Count(r => r.Flaw >= 0) == 4 && f.tree.StateOf(Flaws, 0) == ModelTree.Off,
            "工作台打开旧 .utweld：4 条缺陷，#1 停用（○）：" + f.Text);
        Check(WeldForm.RecentFiles().Take(2).SequenceEqual(new[] { Path.GetFullPath(legacy), path }, StringComparer.OrdinalIgnoreCase), "最近工程：刚打开的旧 .utweld 在最前，刚存过的 .undt 跟着：" + string.Join(" | ", WeldForm.RecentFiles()));

        int asked = 0;
        DialogResult answer = DialogResult.Cancel;
        f.SavePrompt = q => { asked++; return answer; };
        Check(f.ConfirmSave() && asked == 0, "没改过：直接过，不问");
        Action<string> modify = name => { f.tree.Select(Piece, -1); NumBox t = Box(f, name); t.Text = "21"; t.Commit(); };   // 和用户一样在属性页改
        modify("板厚 T");
        string title = f.Text;
        f.FileItem("新建工程…").PerformClick();
        f.KeyForTest(Keys.Control | Keys.O);   // 打开：先问，取消就不弹文件框
        f.FileItem("返回启动页").PerformClick();
        f.FileItem("恢复默认参数").PerformClick();
        f.Close();
        Check(asked == 5 && f.setup.Piece == "weld" && f.setup.T == 21 && f.modified && !f.onStart && f.Visible && !f.IsDisposed && f.Text == title && title.EndsWith(" •"),
            "取消：新建、打开、返回启动页、恢复默认、关窗都停下，留在原工程：问了 " + asked + " 次，" + f.Text);
        answer = DialogResult.Yes;
        f.file = Path.Combine(Path.GetTempPath(), "undt_nodir_" + Guid.NewGuid().ToString("N"), "x" + WeldSetup.Ext);   // 目录不在：写不进去
        f.FileItem("新建工程…").PerformClick();
        Check(!f.onStart && f.setup.Piece == "weld" && f.modified && f.stateBar.Note.StartsWith("保存失败"), "保存但写不进去：留在原工程，状态条写原因：" + f.stateBar.Note);
        string saved = Path.Combine(Path.GetTempPath(), "undt_prompt_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        f.file = saved;
        try
        {
            f.FileItem("新建工程…").PerformClick();
            WeldSetup back;
            Check(f.onStart && f.startView.Choosing && WeldSetup.TryLoad(saved, out back) == null && back.T == 21 && back.Piece == "weld", "保存：先存好（板厚 21 的焊缝）再到第 2 步选工件");
            f.startView.Examples.On = false;
            f.startView.ClickForTest(StartView.PieceKind, "plate");
            await Task.Delay(300);
            Check(!f.onStart && f.setup.Piece == "plate" && f.setup.Flaws.Count == 0 && !f.modified, "第 2 步点平板试块：空白平板");
        }
        finally { File.Delete(saved); }
        answer = DialogResult.No;
        int before = asked;
        modify("厚 T");
        f.FileItem("返回启动页").PerformClick();
        Check(asked == before + 1 && f.onStart && f.startView.Visible && !f.startView.Choosing && !f.cols.Visible && f.Text == "UNDT Sim" && f.ConfirmSave() && asked == before + 1,
            "不保存：照常回到启动页首页；在启动页关窗、换工程都不再问");
        f.startView.ClickForTest(StartView.NewKind);
        f.startView.Examples.On = true;
        f.startView.ClickForTest(StartView.PieceKind, "weld");
        await Task.Delay(300);
        Check(!f.onStart && f.cols.Visible && f.setup.Flaws.Count == 4 && f.Text == "UNDT Sim · 未命名 · 对接焊缝", "首页 → 新建工程 → 开关打开点对接焊缝：回到工作台，4 个缺陷的焊缝：" + f.Text);
        f.SavePrompt = q => DialogResult.No;
    }

    static void Shot(Form f, string path)
    {
        Application.DoEvents();
        Scene3D.SaveWindow(f, path);   // 只截自己的窗口，不抓屏幕
        Console.WriteLine("截图 " + path);
    }

    /// <summary>点一下会弹模态框（T）的东西：计时器在模态框自己的消息循环里读完它的字（标签 | … / 按钮 …）再关掉；没弹返回 null。</summary>
    static string Modal<T>(Action click) where T : Form
    {
        string seen = null;
        var timer = new System.Windows.Forms.Timer { Interval = 150 };
        timer.Tick += (s, e) =>
        {
            Form d = Application.OpenForms.Cast<Form>().FirstOrDefault(x => x is T);
            if (d == null) return;
            timer.Stop();
            seen = string.Join(" | ", All<Label>(d).Select(l => l.Text)) + " / 按钮 " + string.Join(",", All<RButton>(d).Select(b => b.Text));
            d.Close();
        };
        timer.Start();
        click();
        timer.Dispose();
        return seen;
    }

    /// <summary>黄金档案的整链复谱乘 k（0.5 在浮点里精确减半），去掉噪底（噪声不跟着减半，留着差就不是精确的 6.02 dB）→ 档案文本。</summary>
    static string Derive(string golden, double k)
    {
        var d = (System.Collections.Generic.Dictionary<string, object>)UndtJson.Read(File.ReadAllText(golden, System.Text.Encoding.UTF8));
        var sy = (System.Collections.Generic.Dictionary<string, object>)d["system"];
        var ch = (System.Collections.Generic.Dictionary<string, object>)sy["chain_response"];
        foreach (string c in new[] { "re", "im" }) ch[c] = UndtJson.Arr(ch, c).Select(v => (object)(Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) * k)).ToArray();
        var noise = (System.Collections.Generic.Dictionary<string, object>)((System.Collections.Generic.Dictionary<string, object>)sy["noise"])["noise_rms_rf_equiv"];
        noise["value"] = null;
        noise["status"] = "not_identified";
        // 改了 system 节：像重新发布一样重算它的节 SHA-256（导入时按内容核对，留旧哈希的会被拒收）
        sy["sha256"] = CalibrationProfile.SectionHash(System.Text.Encoding.UTF8.GetBytes(UndtJson.Write(d)), "system");
        return UndtJson.Write(d);
    }

    // 真机标定回放（docs 第 10–12 节，契约 v2）：导入黄金 .undtcal.json（16 阵元接触式、system / material 两节）→ 顶栏胶囊、模型树三个节点的标定摘要、
    // 探头页「已绑定实测谱」且名义 f0 / 带宽锁住、环境页 η_eff 和噪底（没有四档下拉、混响、信噪比开关）、工件页档案的声速和衰减；
    // 回放档案自己的参考孔（声轴上 Φ3 平底孔深 20）：不算虚拟 Φ2 参考孔（refs 不加），0 dB = 档案冻结的实测参考幅值，峰值落在 0 dB 附近、读数写「实测参考孔」；
    // 整链复谱减半（派生档案）→ 峰值精确低 6.02 dB；换阵元数 / 间距 → 另一套系统、拦计算；孔挪到 10 mm 深（比实测的窗口浅）或孔径改到 Φ1 → 照算、琥珀「外推」+ 消息
    // （点它跳到那条缺陷）；单看 L-LL（经底面）→「未验证」；胶囊点开详情（system / material 两栏、盲测表 + 参考孔自回放、%FSH 不显示）；
    // 1366×768 顶栏放得下胶囊；保存 .undt、删掉原档案再打开 → 照样回放、峰值一样；解除标定 → 回名义。
    // 截图 ui_weld_calibrated / cal_env / cal_extrap / cal_detail / cal_narrow.png
    static async Task WeldCalibration(WeldForm f, string bin, string golden, bool live)
    {
        if (live && !UndtEngine.V4) { Check(false, "标定回放要新版 undt.dll：" + UndtEngine.NoV4); return; }
        await Idle(f);
        string tmp = Path.Combine(Path.GetTempPath(), "undt_cal_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        string cal = Path.Combine(tmp, "probe-A.undtcal.json"), proj = Path.Combine(tmp, "标定回放" + WeldSetup.Ext);
        File.Copy(golden, cal);
        ToolStripMenuItem Find(ToolStrip owner, string name) { return owner.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == name); }
        void Set(string box, string text)
        {
            Application.DoEvents();
            NumBox b = Box(f, box);
            if (b == null) throw new InvalidOperationException("属性页上没有数值框「" + box + "」（有：" + string.Join("、", All<NumBox>(f.page).Select(x => x.AccessibleName)) + "）");
            b.Text = text;
            b.Commit();
        }
        try
        {
            f.NewProject("plate");
            f.modeSeg.Selected = 1;   // TFM：档案验证的读法是 TFM L-L
            if (live) await WeldFrame(f, "tfm", f.frames - 1);
            await Idle(f);
            int refs0 = f.refs.Count;
            string why = f.ImportCalibration(Path.Combine(tmp, "没有这个.undtcal.json"));
            Check(why != null && f.setup.Cal == null && !f.calChip.Visible && f.stateBar.Note.StartsWith("导入标定失败") && f.drawer.Messages.Items.Any(m => m.Level == MessageList.Failure && m.Text.StartsWith("导入标定失败")),
                "导入不存在的档案：状态条、消息写原因，工程不动：" + why);
            Check(f.ImportCalibration(cal) == null && f.setup.Cal != null && f.setup.Elements == 16 && !f.setup.HasWedge && f.modified && f.stateBar.Note == "已导入标定 " + f.setup.Cal.Id,
                "导入黄金档案：探头换成档案的 16 阵元接触式：" + f.stateBar.Note);
            CalibrationProfile cp = f.setup.Cal;
            // 回放档案自己的参考孔：30 mm 板、不算底面（底面不在档案验证的反射体里）、探头在 x = 0，正下方 Φ3 平底孔深 20（往返 40 mm、0°、孔径在 Φ2 ~ 3 里）
            f.tree.Select(Piece, -1);
            Set("厚 T", "30");
            f.setup.Backwall = false;
            f.Changed();
            f.tree.Select(Probe, -1);
            Set("探头 x", "0");
            f.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, cp.RefKind));
            Set("位置 x", "0");
            Set("直径", "3");
            Set("倾角", "0");
            int fr = f.frames;
            Set("位置 z", "20");
            UndtResult r = live ? await WeldFrame(f, "tfm", fr) : null;
            ModelTree t = f.tree;
            Check(f.calChip.Visible && f.calChip.Text == "已验证 · L-L · 30 dB", "顶栏胶囊：" + f.calChip.Text);
            Check(t.Rows[0].Summary == "平板 · 实测α" && t.Rows[1].Summary == "实测谱 · 接触" && t.Rows.First(x => x.Stage == Env).Summary == "η 未辨识" && t.Clipped() == null,
                "模型树：工件实测衰减、探头实测谱、环境 η_eff（黄金档案没标晶粒），184 px 放得下：" + string.Join(" | ", t.Rows.Select(x => x.Summary)) + " / " + t.Clipped());
            if (live)
            {
                double self = r == null ? double.NaN : 20 * Math.Log10(r.PeakValue / r.CalRef);
                Check(r != null && r.CalRef == cp.Amplitude && f.refs.Count == refs0 && f.stateBar.Readout.StartsWith("峰值（实测参考孔） ") && f.stateBar.State.EndsWith("· 最新") && f.fsText == "采样率 25 MHz（标定档案）",
                    "标定帧：不算虚拟参考孔，0 dB = 档案冻结的实测参考幅值，读数写明「实测参考孔」：" + f.stateBar.Readout + " / " + f.stateBar.State + " / " + f.fsText);
                Check(Math.Abs(self) < 0.5 && Math.Abs(r.PeakZ * 1e3 - 20) < 1.5, "回放档案自己的参考孔：峰在孔上、落在 0 dB 附近：" + self.ToString("F3") + " dB @ z " + (r.PeakZ * 1e3).ToString("F2"));
                Check(!f.drawer.Messages.Items.Any(m => m.Level >= MessageList.Warning), "在验证域里：没有外推 / 未验证消息：" + string.Join(" | ", f.drawer.Messages.Items.Select(m => m.Text)));
                Console.WriteLine("标定回放（黄金档案、TFM L-L、回放它自己的参考孔 Φ3 平底孔深 20）：" + f.stateBar.Readout + "（" + self.ToString("+0.000;-0.000") + " dB），" + r.RoundMs.ToString("F0") + " ms");
            }
            f.tree.Select(Probe, -1);
            Check(Shows(f, "已绑定实测谱") && !Box(f, "中心频率").Parent.Enabled && !Box(f, "带宽").Parent.Enabled && Box(f, "阵元数").Parent.Enabled, "探头页：系统谱「已绑定实测谱」，名义中心频率、带宽锁住，阵元能改（改了拦计算）");
            Tidy(f, "标定探头页");
            TopBarTidy(f, "1440×860 带标定胶囊");
            await Task.Delay(300);
            Shot(f, Path.Combine(bin, "ui_weld_calibrated.png"));
            f.tree.Select(Env, -1);
            Check(Shows(f, "无") && Shows(f, Theme.Num(cp.NoiseRms.Value, "0.###") + " 计数") && f.speckleDrop == null && !Shows(f, "楔块混响") && !Shows(f, "信噪比"), "环境页：η_eff 没标（不加散斑）、噪底是档案的等效 rms，没有散斑四档、混响、信噪比开关");
            Tidy(f, "标定环境页");
            Shot(f, Path.Combine(bin, "ui_weld_cal_env.png"));
            f.tree.Select(Piece, -1);
            Check(Shows(f, Theme.Num(cp.Cl, "0.#") + " m/s") && Shows(f, Theme.Num(cp.Ct, "0.#") + " m/s") && Shows(f, Theme.Num(cp.Modes["L"].AlphaNp * 20 / Math.Log(10) / 1e3, "0.0###") + " dB/mm") && Shows(f, "0.0 dB/mm") && Shows(f, "频率指数 n") && Math.Abs(f.setup.CL - cp.Cl) < 1e-9,
                "工件页：档案 material 节的声速（纵波实测、横波手册）、标定衰减（纵波约 0.02 dB/mm、横波 0）、频率指数 n");
            Tidy(f, "标定工件页");
            f.tree.Select(Probe, -1);
            f.setup.Elements = 4;   // 换探头 = 换 system：不把旧实测谱挪过去，拦计算
            f.Changed();
            Check(f.problem != null && f.problem.Text.Contains("阵元数 4 ≠ 16") && f.problem.Text.Contains("另一套系统") && f.tree.StateOf(Probe, -1) == ModelTree.Error && f.calChip.Text == "标定 · 不可用",
                "换探头：探头 ⚠、胶囊「不可用」、不算：" + f.calChip.Text + " / " + (f.problem == null ? "" : f.problem.Text));
            f.setup.Elements = 16;
            f.setup.Pitch = 0.7;
            f.Changed();
            Check(f.problem != null && f.problem.Text.Contains("间距 0.7 ≠ 0.6 mm") && f.problem.Text.Contains("另一套系统") && f.calChip.Text == "标定 · 不可用", "改阵元间距：也是另一套系统，拦：" + (f.problem == null ? "" : f.problem.Text));
            f.setup.Pitch = 0.6;
            fr = f.frames;
            f.Changed();
            if (live) await WeldFrame(f, "tfm", fr);

            if (live)   // 整链复谱减半：峰值精确低 20·lg 2 = 6.0206 dB（0 dB 是档案冻结的参考幅值，不会被虚拟参考孔归一回去）；两份派生档案都去掉噪底
            {
                string quiet = Path.Combine(tmp, "quiet.undtcal.json"), half = Path.Combine(tmp, "half.undtcal.json");
                File.WriteAllText(quiet, Derive(golden, 1));
                File.WriteAllText(half, Derive(golden, 0.5));
                fr = f.frames;
                f.ImportCalibration(quiet);
                UndtResult q1 = await WeldFrame(f, "tfm", fr);
                fr = f.frames;
                f.ImportCalibration(half);
                UndtResult q2 = await WeldFrame(f, "tfm", fr);
                double d1 = 20 * Math.Log10(q1.PeakValue / q1.CalRef), d2 = 20 * Math.Log10(q2.PeakValue / q2.CalRef);
                Console.WriteLine("整链复谱减半：峰值 " + Theme.Num(d1, "+0.0000;-0.0000") + " → " + Theme.Num(d2, "+0.0000;-0.0000") + " dB（差 " + (d2 - d1).ToString("F6") + " dB）");
                Check(Math.Abs(d2 - d1 + 20 * Math.Log10(2)) < 1e-6 && f.stateBar.Readout.StartsWith("峰值（实测参考孔） " + Theme.Num(d2, "+0.0;-0.0") + " dB"), "整链复谱减半：峰值精确低 6.02 dB：" + (d2 - d1));
                fr = f.frames;
                f.ImportCalibration(cal);
                await WeldFrame(f, "tfm", fr);
            }

            // 外推 1：孔径改到 Φ1（实测过的最小是 Φ2）—— 照算，琥珀「外推」，消息写「小于已验证的最小孔径」
            f.tree.Select(Flaws, 0);
            fr = f.frames;
            Set("直径", "1");
            if (live) await WeldFrame(f, "tfm", fr);
            Check(f.calChip.Text == "已验证 · 外推" && f.drawer.Messages.Items.Any(m => m.Level == MessageList.Warning && m.Flaw == 0 && m.Text.Contains("直径 1 mm 小于已验证的最小孔径 2 mm")),
                "孔径改到 Φ1：外推（小于已验证的最小孔径）：" + f.calChip.Text + " / " + string.Join(" | ", f.drawer.Messages.Items.Select(m => m.Text)));
            Set("直径", "3");
            // 外推 2：孔挪到 10 mm 深（往返 20 mm，比实测的窗口浅）—— 照算，胶囊和结果旁琥珀「外推」，消息写超出项，点它跳到那条缺陷
            fr = f.frames;
            Set("位置 z", "10");
            if (live) await WeldFrame(f, "tfm", fr);
            MessageList.Msg ex = f.drawer.Messages.Items.FirstOrDefault(m => m.Level == MessageList.Warning && m.Text.Contains("往返声程 20 mm 超出验证范围 " + Theme.Num(cp.PathM[0] * 1e3, "0.###") + " ~ " + Theme.Num(cp.PathM[1] * 1e3, "0.###") + " mm（已实测的窗口深度）"));
            Check(f.calChip.Text == "已验证 · 外推" && ex != null && ex.Stage == Flaws && ex.Flaw == 0 && (!live || f.stateBar.State.EndsWith("· 最新 · 外推")),
                "孔挪到 10 mm 深：照算，胶囊、结果旁琥珀「外推」，消息写超出项：" + f.calChip.Text + " / " + f.stateBar.State + " / " + string.Join(" | ", f.drawer.Messages.Items.Select(m => m.Text)));
            f.drawer.Open = true;
            f.drawer.Tab = Drawer.MessageTab;
            await Task.Delay(300);
            Shot(f, Path.Combine(bin, "ui_weld_cal_extrap.png"));
            f.tree.Select(Piece, -1);
            if (ex != null) f.drawer.Messages.ClickForTest(f.drawer.Messages.Items.IndexOf(ex));
            Check(f.tree.Stage == Flaws && f.tree.Flaw == 0, "点外推那条消息：跳到那个缺陷");
            f.drawer.Tab = Drawer.ProfileTab;
            Set("位置 z", "20");

            // 未验证：单看 L-LL（经底面）—— 不是档案验证的读法
            f.modeSeg.Selected = 2;
            var menu = f.viewButton.ContextMenuStrip;
            fr = f.frames;
            Find(Find(menu, "半跨与转换").DropDown, "L-LL").PerformClick();
            if (live) await WeldFrame(f, "multiview_tfm", fr);
            Check(f.calChip.Text == "未验证 · L-LL" && f.drawer.Messages.Items.Any(m => m.Level == MessageList.Warning && m.Text.StartsWith("未验证：TFM L-LL 不是档案验证的读法（TFM L-L）"))
                && (!live || f.stateBar.State.EndsWith("· 最新 · 未验证")), "单看 L-LL：未验证：" + f.calChip.Text + " / " + f.stateBar.State);
            Find(menu, "多视图融合").PerformClick();
            fr = f.frames;
            f.modeSeg.Selected = 1;
            if (live) r = await WeldFrame(f, "tfm", fr);
            Check(f.calChip.Text == "已验证 · L-L · 30 dB", "回到 TFM L-L：又是已验证：" + f.calChip.Text);

            // 详情：胶囊点开（模态）；另开一份放在屏幕外截图
            string seen = Modal<CalibrationSheet>(() => f.calChip.PerformClick());
            Check(seen != null && seen.Contains(cp.RefId + " = " + Theme.Num(cp.Amplitude, "0.###") + " 计数（0 dB）") && seen.Contains("没有台架实测映射，不显示") && seen.Contains("在验证域里：读数是定量结果") && seen.Contains("✓")
                && seen.Contains("系统 system") && seen.Contains(cp.SystemId + " · " + cp.SystemSha.Substring(0, 16) + "…") && seen.Contains("材料 material") && seen.Contains(cp.MaterialId + " · " + cp.MaterialSha.Substring(0, 16) + "…")
                && seen.Contains("（实测）") && seen.Contains("（手册）") && seen.Contains("同批一步标定") && seen.Contains("平底孔 Φ3 mm，深 20 mm · 材料 A") && seen.Contains("孔径 Φ2 ~ 3 mm") && seen.Contains("重耦合散差")
                && seen.Contains("合格 · 3 档") && seen.Contains(cp.RefId + "（参考孔自回放）") && seen.EndsWith("按钮 关闭,解除标定"),
                "胶囊点开标定详情：system / material 两节（编号、节哈希）、实测参考幅值、声速来源、体检、孔径范围、参考孔自回放、%FSH 不显示、在验证域里、盲测通过，有解除按钮：" + seen);
            using (var sh = new CalibrationSheet(CalibrationResolver.Resolve(f.setup, f.ModeKey), f.UnbindCalibration) { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, 20), ShowInTaskbar = false })
            {
                sh.Show(f);
                Application.DoEvents();
                // 盲测 1 行 + 参考孔自回放 1 行 + 表头；1366×768 放得下（任务栏以上约 728 px 高）
                Check(sh.Table.GetRowHeights().Length == 3 && sh.Height <= Theme.Px(724) && sh.Width <= Theme.Px(760), "详情：盲测表 1 行 + 自回放 1 行 + 表头；1366×768 放得下：" + sh.Size);
                string clip = string.Join("、", All<Label>(sh).Where(l => l.Visible && l.Parent != null && (l.Right > l.Parent.ClientSize.Width + 1 || l.Bottom > l.Parent.ClientSize.Height + 1)).Select(l => l.Text));
                Check(clip.Length == 0, "详情：没有被父容器截断的文字：" + clip);
                using (var b = new Bitmap(sh.Width, sh.Height))
                {
                    sh.DrawToBitmap(b, new Rectangle(Point.Empty, sh.Size));
                    b.Save(Path.Combine(bin, "ui_weld_cal_detail.png"));
                }
                Console.WriteLine("截图 " + Path.Combine(bin, "ui_weld_cal_detail.png") + "（" + sh.Width + " × " + sh.Height + "）");
                sh.Close();
            }

            Fit(f, 1366, 768);
            await Task.Delay(400);
            TopBarTidy(f, "1366×768 带标定胶囊");
            Tidy(f, "1366×768 标定");
            Shot(f, Path.Combine(bin, "ui_weld_cal_narrow.png"));
            Fit(f, 1440, 860);
            await Task.Delay(400);

            // 保存 → 删掉原 .undtcal.json → 新建 → 打开：工程自己带着快照，照样回放
            double peak = live ? f.result.PeakValue : 0;
            f.file = proj;
            Check(f.SaveProject(false) && !f.modified, "保存标定工程");
            string json = File.ReadAllText(proj), sha = f.setup.Cal.Sha256;
            Check(json.Contains("\"MinReader\":3") && json.Contains("\"CalibrationSha256\":\"" + sha + "\""), "工程里存了档案快照、SHA-256、最低读取器版本 3（契约 v2 的档案旧程序读不了）");
            File.Delete(cal);
            f.NewProject("plate");
            Check(f.setup.Cal == null && !f.calChip.Visible, "新建：没有标定，胶囊收起");
            fr = f.frames;
            Check(f.OpenFile(proj) == null && f.setup.Cal != null && f.setup.Cal.Sha256 == sha && f.calChip.Text == "已验证 · L-L · 30 dB", "原档案删了，打开工程照样是标定模式：" + f.calChip.Text);
            if (live)
            {
                r = await WeldFrame(f, "tfm", fr);
                Check(r != null && r.CalRef == cp.Amplitude && Math.Abs(r.PeakValue / peak - 1) < 1e-6, "重新打开回放：峰值和保存前一样：" + (r == null ? 0 : r.PeakValue) + " / " + peak);
            }

            // 解除标定 → 名义：胶囊收起、摘要回去、f0 / 带宽解锁、虚拟参考孔又算、工件声速回材料预设
            f.SyncCalMenu(f.calMenu);
            Check(f.calMenu.Items[3].Enabled && f.calMenu.Items[4].Enabled && f.calMenu.Items[6].Text == "当前标定：" + cp.Id + " · 已验证", "标定 ▾：绑了档案时详情、解除能点，灰字写档案");
            fr = f.frames;
            f.calMenu.Items[4].PerformClick();
            Check(f.setup.Cal == null && f.setup.Calibration == "" && f.setup.MinReader == 0 && !f.calChip.Visible && t.Rows[0].Summary == "平板 · 碳钢" && t.Rows[1].Summary == "16 阵元 · 接触"
                && t.Rows.First(x => x.Stage == Env).Summary == "散斑 无" && f.modified && f.setup.CL != cp.Cl, "解除标定：回名义，胶囊收起、摘要回去、声速回材料预设：" + string.Join(" | ", t.Rows.Select(x => x.Summary)));
            if (live)
            {
                r = await WeldFrame(f, "tfm", fr);
                Check(r != null && double.IsNaN(r.CalRef) && f.refs.Count > refs0 && f.stateBar.Readout.StartsWith("峰值 ") && f.fsText.EndsWith("（自动）"), "名义模式：虚拟参考孔又算，读数相对它：" + f.stateBar.Readout);
            }
            f.tree.Select(Probe, -1);
            Check(Box(f, "中心频率").Parent.Enabled && !Shows(f, "已绑定实测谱"), "探头页：f0 / 带宽解锁");
        }
        finally { Directory.Delete(tmp, true); }
    }

    // 实验标定向导（M3）端到端：bin\TpacGrab.exe --mock 当真机 → 四步走完（① 系统体检 → ② 参考试块 → ③ 目标件材料（另一批）→ ④ 留出盲测）
    // → Python 求解出体检单 → 「立即应用到当前仿真」→ 主工作台按这份档案进标定模式（胶囊、回放参考孔落在 0 dB 附近、小孔径外推、存进工程重开一致）。
    // 再用「导入文件夹」把同一批文件按同样的顺序喂一遍：同一个适配器，结果一样。最后核对没有残留的 TpacGrab 进程。
    // 要 ABI 4 的 undt.dll、bin\TpacGrab.exe 和仓库的 Python 环境（.venv）；缺了就跳过并写明（回放不依赖它们）。
    // 试块库：没有库文件时向导的清单是默认选用的 F13 ø3 25 / 50 / 75；「试块库…」里选中一块画出截面、改尺寸跟着变、尺寸不对红字且不让放进清单、
    // ＋ 新试块照选中的复制、删除；「放进试块清单」按孔深排换掉向导的清单；关窗存进库，下次读回来一样。不用真内核、采集程序
    static async Task WeldBlocks(WeldForm f, string bin)
    {
        string keep = BlockLibrary.FilePath;
        BlockLibrary.FilePath = Path.Combine(Path.GetTempPath(), "undt_blocks_" + Guid.NewGuid().ToString("N") + ".json");
        // 工程是接触式探头：向导的探头参数和摘要用工程的（用户在工作台改成 128 阵元，向导还写 16）；楔块探头的工程不动记住的。不显示、不关窗（不写 wizard.txt）
        var contact = new WeldSetup { HasWedge = false, Elements = 128, Pitch = 0.8, ElemWidth = 0.7, Length = 12, Freq = 5, Band = 70 };
        using (var cw = new CalibWizard(f, null, contact))
        {
            Check(cw.nEl.Value == 128 && Math.Abs(cw.pitch.Value - 0.8) < 1e-9 && Math.Abs(cw.width.Value - 0.7) < 1e-9 && cw.elev.Value == 12 && cw.f0.Value == 5 && cw.summary.Text.Contains("128 阵元 · 5 MHz"),
                "接触式工程打开向导：探头用工程的 128 阵元 / 0.8 / 0.7 / 12 mm / 5 MHz，摘要「" + cw.summary.Text + "」");
            // 探头孔径对试块太宽（128 阵元 0.8 mm = 102 mm 放在 Φ50 的 F13 上，大半个阵列伸出端面）：照样能采，但求解用得上的收发对不到三成——
            // 第 ① 步连接前就橙字说（不拦），建议的「中间几个阵元」按「护栏线前装得下一个脉冲」再算一遍就不用去掉
            string adv = cw.ApertureAdvice();
            var mm = adv == null ? null : System.Text.RegularExpressions.Regex.Match(adv, "用中间 (\\d+) 个阵元");
            int sug = mm != null && mm.Success ? int.Parse(mm.Groups[1].Value) : 0;
            cw.S.Elements = sug > 0 ? sug : 128;
            Check(sug >= 8 && sug < 128 && cw.ApertureAdvice() == null && cw.apertureNote.Text == adv && cw.apertureNote.ForeColor == Theme.Orange,
                "128 阵元 0.8 mm 对 Φ50 的 F13 太宽：第 ① 步橙字提示（不拦），建议中间 " + sug + " 个（按它算都过三成）：" + adv);
            // td-test-2 的用法（2026-11-30 用户）：128 阵元 2.25 MHz，试块 F13-5-255 / 380（Φ100 / Φ125）、目标件 Φ160 × 420 不同批：侧壁太近的对求解时去掉，
            // 剩下的都过三成，不提示；导入的名义门照样留声速容差：声速慢 0.86 %（5850 / 5900）的底波还在门里
            cw.S.Elements = 128; cw.S.F0 = 2.25e6; cw.S.Bw = 0.7; cw.S.SameBatch = false; cw.S.TargetT = 420; cw.S.TargetSide = 80;
            cw.S.Blocks.RemoveAll(b => b.Depth < 255);
            cw.S.Blocks.Add(new CalBlock { Id = "F13-5-255-3", Kind = "fbh", Depth = 255, Height = 275, Side = 50, Dia = 3, Step = 270, Backwall = true });
            cw.S.Blocks.Add(new CalBlock { Id = "F13-5-380-3", Kind = "fbh", Depth = 380, Height = 400, Side = 62.5, Dia = 3, Step = 395, Backwall = true });
            double[] ig = cw.NominalGate(420, 80, 1, true);
            Check(cw.ApertureAdvice() == null && ig[1] > cw.S.Time(420) * 1.0086 + 0.3e-6,
                "128 阵元放在 F13-255 / 380 上、目标件 Φ160 × 420：不提示孔径太宽（" + cw.ApertureAdvice() + "）；导入门止于 " + (ig[1] * 1e6).ToString("F2") + " µs（名义 " + (cw.S.Time(420) * 1e6).ToString("F2") + "）");
        }
        using (var ww = new CalibWizard(f, null, new WeldSetup { Elements = 64 }))
            Check(ww.nEl.Value != 64, "楔块探头的工程不改向导的探头（向导只标接触式）：阵元数 " + ww.nEl.Value);
        f.OpenCalibWizard(false);
        CalibWizard w = f.Wizard;
        try
        {
            Func<string> ids = () => string.Join(",", w.S.Blocks.Select(b => b.Id));
            Check(ids() == "F13-5-25-3,F13-5-50-3,F13-5-75-3", "没有试块库文件：向导的试块清单是库里默认选用的 F13 ø3 25 / 50 / 75：" + ids());
            // 试块的加、改、删在主窗口「标定 ▾ → 试块库…」；向导第 ② 步「选试块…」只选（2026-11-30 用户：标定窗口里再套一层试块库编辑很乱）
            Func<Func<BlockSheet, string>, Func<Task>, Task<string>> drive = async (how, open) =>
            {
                string trouble = "试块库窗口没弹出来";
                var timer = new System.Windows.Forms.Timer { Interval = 150 };
                timer.Tick += (s, e) =>
                {
                    BlockSheet d = Application.OpenForms.OfType<BlockSheet>().FirstOrDefault();
                    if (d == null) return;
                    timer.Stop();
                    try { trouble = how(d); }
                    catch (Exception ex) { trouble = "异常：" + ex.Message; }
                    if (!d.IsDisposed && d.Visible) d.Close();   // 选试块正常时已经点了「放进试块清单」
                };
                timer.Start();
                await open();
                timer.Dispose();
                return trouble;
            };
            w.Visible = false;   // 主窗口的菜单只在向导关着时点得到（向导是模态的）；测试里向导不模态，先藏起来
            var libItem = f.calMenu.Items.OfType<ToolStripMenuItem>().FirstOrDefault(i => i.Text == "试块库…");
            Check(libItem != null, "主窗口「标定 ▾」里有「试块库…」");
            string libTrouble = libItem == null ? "没有菜单项" : await drive(d => DriveBlocks(d, bin), () => { libItem.PerformClick(); return Task.CompletedTask; });
            Check(libTrouble == null, "试块库（主窗口，加改删）：" + libTrouble);
            w.Visible = true;
            w.Go(1);
            await Task.Delay(100);
            string pickTrouble = await drive(DrivePick, w.OpenLibrary);
            Check(pickTrouble == null, "向导「选试块…」：" + pickTrouble);
            Check(ids() == "F13-5-25-3,F13-5-50-3,F13-5-75-3,台阶样件测试,F13-5-380-2" && w.Table.Rows.Count == 5 && w.LayoutCheck() == null,
                "「放进试块清单」：选用的 5 块按孔深排换掉向导的清单（最浅的 F13-5/25/3 是参考孔），排版：" + ids() + " " + w.LayoutCheck());
            var back = BlockLibrary.Load();
            Check(back.Count == 15 && back[14].Name == "台阶样件测试" && back[14].Use && back[5].Use && back[5].B == 380, "关窗存进库：新加的块、选用都在，改坏又改回的孔深是 380");
            // 向导里的尺寸只读，直径单列（D = 2e）
            w.Table.Selected = 4;
            Check(!w.bDepth.Enabled && !w.bSide.Enabled && w.bSide.Value == 125 && w.S.Blocks[4].Side == 62.5, "向导里试块尺寸只读、显示直径 D：" + w.bSide.Value);
            // 反射体都挤在一个深度（td-test-2 只放了 F13-5-380-2：孔 380、台阶面 395、底面 400）：声速、零点分不开，第 ② 步就说
            var all = w.S.Blocks.ToList();
            w.S.Blocks.RemoveAll(b => b.Id != "F13-5-380-2");
            string dep = w.DepthAdvice();
            w.S.Blocks.Clear(); w.S.Blocks.AddRange(all);
            Check(dep != null && dep.Contains("一个深度") && w.DepthAdvice() == null, "只有 380 mm 一块：提示声速、零点分不开；25–380 mm 几块：不提示：" + dep);
        }
        finally
        {
            w.Close();
            foreach (string x in new[] { "", ".bad", ".tmp" }) try { File.Delete(BlockLibrary.FilePath + x); } catch (IOException) { }
            BlockLibrary.FilePath = keep;
        }
    }

    // 在试块库（主窗口「标定 ▾ → 试块库…」，加改删）的模态窗口里一步步点（计时器里调）；都对返回 null，不然返回哪一步不对
    static string DriveBlocks(BlockSheet d, string bin)
    {
        if (!(!d.PickOnly && d.Lib.Count == 14 && d.Table.Rows.Count == 14 && d.Table.Selected == 6 && d.NameBox.Text == "F13-5/25/3" && d.Section.Block == d.Lib[6] && d.NameBox.Enabled && d.NewOne.Parent != null))
            return "打开时应是 14 块、选中第一块选用的 F13-5/25/3、尺寸能改、有「＋ 新试块」：选中 " + d.Table.Selected + "「" + d.NameBox.Text + "」";
        const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        string wide = d.Lib.SelectMany(b => BlockSection.Foot(b)).FirstOrDefault(t => TextRenderer.MeasureText(t, Theme.Small, Size.Empty, one).Width > d.Section.Width);
        if (wide != null) return "截面下面一行放不下：" + wide;
        Control left = d.Table.Parent.Parent;
        foreach (Control r in left.Controls) if (r.Visible && r.Width > d.Table.Parent.Width + 1) return "左栏一行比表宽：" + r.Width + " > " + d.Table.Parent.Width;
        if (d.Section.Left < left.Right) return "截面压到左栏";
        Shot(d, Path.Combine(bin, "ui_calib_blocks.png"));
        d.Table.Selected = 12;
        if (!(d.Dd.Value == 160 && d.Cc.Value == 420 && d.Dia.Value == 1.5 && d.Bb.Value == 400 && d.CbDepth.Value == 0 && d.Section.Block == d.Lib[12]))
            return "选中 Φ160 × 420：尺寸框、截面跟着换：" + d.Dd.Value + " × " + d.Cc.Value;
        Shot(d, Path.Combine(bin, "ui_calib_blocks_tall.png"));
        d.Table.Selected = 5;   // F13-5/380/2：高 400、沉孔深 5 → 孔深要 < 395
        d.Bb.Text = "396"; d.Bb.Commit();
        if (!(d.Note.Text.Contains("沉孔底面上方") && d.Lib[5].B == 396)) return "孔底挖穿沉孔底面：红字说清：" + d.Note.Text;
        d.Bb.Text = "380"; d.Bb.Commit();
        if (d.Note.Text != "") return "改回 380：红字没了：" + d.Note.Text;
        d.NewOne.PerformClick();
        if (!(d.Lib.Count == 15 && d.Table.Selected == 14 && d.NameBox.Text == "新试块1" && d.Bb.Value == 380 && d.Dd.Value == 125 && !d.Use.On))
            return "＋ 新试块：照选中的复制一份、名字另起、先不选用：选中 " + d.Table.Selected + "「" + d.NameBox.Text + "」";
        d.Delete.PerformClick();
        if (!(d.Lib.Count == 14 && d.Table.Selected == 13 && d.NameBox.Text == "Φ125×300-Φ1")) return "删掉新加的：剩 14 块，选中前一块：「" + d.NameBox.Text + "」";
        d.NewOne.PerformClick();   // 照 Φ125 × 300 复制：孔深 280
        d.NameBox.Text = "台阶样件测试";
        if (!(d.Lib[14].Name == "台阶样件测试" && !d.Lib[14].Use && d.Lib[14].B == 280 && d.Table.Rows[14].Id == "台阶样件测试")) return "改名马上进表（选用在向导里）：" + d.Table.Rows[14].Id;
        return null;   // 关窗就存库
    }

    // 向导第 ② 步「选试块…」：只选、不改（尺寸框灰着、没有「＋ 新试块」「删除」）；选用 F13-5/380/2 和新加的台阶样件，放进清单
    static string DrivePick(BlockSheet d)
    {
        if (!(d.PickOnly && !d.NameBox.Enabled && !d.Bb.Enabled && d.NewOne.Parent == null && d.Delete.Parent == null && d.Lib.Count == 15 && d.Table.Selected == 6))
            return "选试块：只选不改（尺寸框灰着、没有加删），打开时选中第一块选用的：选中 " + d.Table.Selected + "，" + d.Lib.Count + " 块";
        d.Table.Selected = 5; d.Use.Flip();
        d.Table.Selected = 14; d.Use.Flip();
        if (!(d.Lib[5].Use && d.Lib[14].Use && d.Lib[5].B == 380 && d.Put.Enabled)) return "选用两块、尺寸没被只读框改掉、能放进清单：" + d.Note.Text;
        d.Put.PerformClick();
        return null;
    }

    static async Task WeldWizard(WeldForm f, string bin, bool live)
    {
        // 圆点里的数字 / ✓ / !（步骤条、任务行、采集位置）按墨迹居中：各画在白底上，深色像素外框的中心离圆心不超过 1 px
        using (var bmp = new Bitmap(48, 48))
        using (Graphics g = Graphics.FromImage(bmp))
            foreach (int d in new[] { 18, 20, 22 })
                foreach (string mk in new[] { "1", "2", "3", "4", "5", "8", "✓", "!" })
                {
                    g.Clear(Color.White);
                    Theme.Badge(g, 24, 24, d, Color.White, Color.Empty, mk, Color.Black);
                    int x0 = 48, x1 = -1, y0 = 48, y1 = -1;
                    for (int y = 0; y < 48; y++)
                        for (int x = 0; x < 48; x++)
                            if (bmp.GetPixel(x, y).R < 128) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
                    double cx = (x0 + x1 + 1) / 2.0, cy = (y0 + y1 + 1) / 2.0;
                    Check(x1 >= 0 && Math.Abs(cx - 24) <= 1 && Math.Abs(cy - 24) <= 1, "直径 " + d + " 的圆点里「" + mk + "」居中：墨迹中心 (" + cx + ", " + cy + ")，圆心 (24, 24)");
                }
        // 找峰范围里两个差不多高的回波（到时差灯变橙、请人拖门）：主峰 1000、紧挨着的副瓣 −800 不算，远处 900 算；范围外的不算；只有噪声（主峰 < 5 % 满刻度）不算
        int[] echo = new int[200];
        echo[50] = 1000; echo[52] = -800; echo[120] = 900;
        int[] quiet = new int[200];
        quiet[50] = 300; quiet[120] = 290;
        const double floor = 0.05 * 8192;   // 单道的「有回波」门槛（满刻度 5 %）；合成 A 扫是噪声的 6 倍（EchoFloor）
        Check(CalibWizard.TwoPeaks(echo, 0, 199, 50, 10, floor) && !CalibWizard.TwoPeaks(echo, 0, 100, 50, 10, floor) && !CalibWizard.TwoPeaks(quiet, 0, 199, 50, 10, floor),
            "两个差不多高的回波：认得出、副瓣和范围外的不算、只有噪声不报");
        // 认底面：台阶面（预测 13.56 µs）、底面（15.25 µs）都削波、实测都晚 2 %；「范围里最强的」会锁到台阶面，按两处一起对位置要认出底面
        int[] wall = new int[1000];   // t0 = 0、dt = 20 ns
        for (int i = -3; i <= 3; i++) { wall[(int)Math.Round(13.56e-6 * 1.02 / 20e-9) + i] = 8192; wall[(int)Math.Round(15.25e-6 * 1.02 / 20e-9) + i] = 8192; }
        int kw = CalibWizard.WallPeak(wall, 0, 20e-9, 15.25e-6, 13.56e-6, 0.29e-6, floor), kw0 = CalibWizard.WallPeak(wall, 0, 20e-9, 15.25e-6, 0, 0.29e-6, floor);
        Check(Math.Abs(kw * 20e-9 / 15.25e-6 - 1.02) < 0.002 && kw0 >= 0 && CalibWizard.WallPeak(new int[1000], 0, 20e-9, 15.25e-6, 13.56e-6, 0.29e-6, floor) < 0,
            "认底面：台阶面和底面一样强时认出底面（比例 " + (kw * 20e-9 / 15.25e-6).ToString("F4") + "）、没回波不认");
        // F13-5/380/3：孔底 380、沉孔底 395、底面 400 mm（128.8 / 133.9 / 135.6 µs），沉孔底和底面只差 1.25 %；2.25 MHz 70 % 带宽脉冲 0.63 µs、25 MHz 采样，
        // 三个回波都削波、都晚 2 %（全宽 ±1 个脉冲）：要认出底面，比例差 < 0.2 %
        int[] deep = new int[4500];   // t0 = 0、dt = 40 ns，到 180 µs
        foreach (double t in new[] { 128.81e-6, 133.90e-6, 135.59e-6 })
            for (int i = -16; i <= 16; i++) deep[(int)Math.Round(t * 1.02 / 40e-9) + i] = (i & 1) == 0 ? 8192 : -8192;
        int kd = CalibWizard.WallPeak(deep, 0, 40e-9, 135.59e-6, 133.90e-6, 0.635e-6, floor);
        // 噪声按分段 RMS 的下四分位估：σ = 100 的高斯噪声里夹三个回波，或者后 40 % 全是回波（深块底面后面的侧壁波），估出来都还 ≈ 100
        var rnd = new Random(5);
        Func<double> gauss = () => 100 * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        int[] nz = Enumerable.Range(0, 5000).Select(i => (int)Math.Round((i % 1600 < 60 ? 3000 * Math.Sin(i * 0.4) : 0) + gauss())).ToArray();
        int[] tail = Enumerable.Range(0, 5000).Select(i => (int)Math.Round((i >= 3000 ? 2000 * Math.Sin(i * 0.4) : 0) + gauss())).ToArray();
        Check(Math.Abs(CalibWizard.NoiseOf(nz) / 100 - 1) < 0.1 && Math.Abs(CalibWizard.NoiseOf(tail) / 100 - 1) < 0.1 && CalibWizard.NoiseOf(new int[0]) == 0,
            "噪声按分段 RMS 的下四分位估（夹三个回波 / 后 40 % 全是回波）：" + CalibWizard.NoiseOf(nz).ToString("0.0") + " / " + CalibWizard.NoiseOf(tail).ToString("0.0") + "，应约 100");
        Check(kd >= 0 && Math.Abs(kd * 40e-9 / 135.59e-6 - 1.02) < 0.002, "认底面 F13-5/380/3（沉孔底离底面 1.7 µs、孔底也在范围里，都削波）：比例 " + (kd * 40e-9 / 135.59e-6).ToString("F4") + "，应为 1.0200");
        // 128 阵元放在 F13-5-380-2（Φ125）上（td-test-2 2026-12-01 实测的相对强弱）：台阶面 0.23、底面 1、底面后 1.64 µs 的侧壁角反射 0.55，都晚 1.8 %；
        // 以前「台阶面→底面、底面→角反射」那一对分数更高，比例认成 1.030
        int[] corner = new int[4500];
        foreach (var e in new[] { Tuple.Create(133.90e-6 * 1.018, 1900), Tuple.Create(135.59e-6 * 1.018, 8000), Tuple.Create(135.59e-6 * 1.018 + 1.64e-6, 4400) })
            for (int i = -8; i <= 8; i++) corner[(int)Math.Round(e.Item1 / 40e-9) + i] = (int)(e.Item2 * Math.Cos(Math.PI * i / 8.0) * ((i & 1) == 0 ? 1 : -1));
        int kc = CalibWizard.WallPeak(corner, 0, 40e-9, 135.59e-6, 133.90e-6, 0.635e-6, floor);
        Check(kc >= 0 && Math.Abs(kc * 40e-9 / 135.59e-6 - 1.018) < 0.002, "认底面：底面后面跟着侧壁角反射（比台阶面强）时不错位：比例 " + (kc * 40e-9 / 135.59e-6).ToString("F4") + "，应为 1.0180");
        // 比例认对了以后找台阶面的范围不能够到底面（F13-380 只差 1.69 µs，3 个脉冲 1.9 µs 会框到比它强 4 倍的底面）；找孔照旧 ±3 个脉冲
        var s380 = new CalibSession { Cl = 5900, F0 = 2.25e6, Bw = 0.7 };
        var b380 = new CalBlock { Depth = 380, Dia = 2, Height = 400, Side = 62.5, Step = 395 };
        double pulse380 = 3 / (0.7 * 2.25e6);
        double tolStep = CalibWizard.SearchTol(s380, b380, 395, 1.018, Math.Max(pulse380, 0.005 * s380.Time(395) * 1.018));
        double stepTo = s380.Time(395) * 1.018 + tolStep, wallLead = s380.Time(400) * 1.018 - 0.32e-6;
        // 孔按手册声速 ±3 % 找、够不到台阶面（td-test-2 2026-12-01：孔 130.88、台阶面 136.06 µs，手册预测 128.81 / 133.90 µs）
        double tolHole = CalibWizard.SearchTol(s380, b380, 380, 1, 0.03 * s380.Time(380)), holeLo = s380.Time(380) - tolHole, holeHi = s380.Time(380) + tolHole;
        Check(stepTo < wallLead && holeLo < 130.88e-6 && holeHi > 130.88e-6 && holeHi < 136.06e-6 - 0.32e-6,
            "找台阶面的范围到 " + (stepTo * 1e6).ToString("F2") + " µs、够不到底面（起跳 " + (wallLead * 1e6).ToString("F2") + " µs）；找孔 " + (holeLo * 1e6).ToString("F2") + "–" + (holeHi * 1e6).ToString("F2") + " µs");
        // 侧壁护栏线按孔径最外的阵元算（GPT 审查 #6）：64 阵元 0.6 mm、孔深 25、侧壁距 25 mm → 合成 A 扫上 1.45 µs（只按中心声轴是 5.24 µs）；
        // td-test-2 的 128 阵元 0.8 mm 放在 F13-5-380-2（Φ125）上、380 mm 深 → 0.64 µs；阵列够到墙 → 0
        var cs = new CalibSession { Elements = 64, Pitch = 0.6e-3, Cl = 5900 };
        double sd64 = cs.SideDelay(25, 25) * 1e6, sd1 = cs.SideDelay(25, 25, 1) * 1e6;
        cs.Elements = 128; cs.Pitch = 0.8e-3;
        double sd380 = cs.SideDelay(380, 62.5) * 1e6, sdWall = cs.SideDelay(25, 25);
        Check(Math.Abs(sd64 - 1.45) < 0.02 && Math.Abs(sd1 - 5.24) < 0.02 && Math.Abs(sd380 - 0.64) < 0.02 && sdWall == 0,
            "侧壁护栏线按最外的阵元：64 × 0.6 mm " + sd64.ToString("F2") + " µs（中心 " + sd1.ToString("F2") + "）、128 × 0.8 mm 在 Φ125 上 380 mm 深 " + sd380.ToString("F2") + " µs、够到墙 " + sdWall);
        // 门盖住多少收发对（GPT 审查 #1）：128 阵元 0.8 mm、25 mm 深的孔、门到峰后 2.5 µs：一大半在门外；16 阵元 0.6 mm、50 mm 深：全在门里
        double te25 = 2 * 25e-3 / 5900, cov128 = cs.Coverage(25, false, te25, new[] { te25 - 1.5e-6, te25 + 2.5e-6 });
        cs.Elements = 16; cs.Pitch = 0.6e-3;
        double te50 = 2 * 50e-3 / 5900, cov16 = cs.Coverage(50, false, te50, new[] { te50 - 1.5e-6, te50 + 2.5e-6 });
        Check(cov128 < 0.6 && cov16 == 1, "门盖住的收发对：128 阵元 25 mm 深 " + cov128.ToString("P0") + "、16 阵元 50 mm 深 " + cov16.ToString("P0"));
        // 底面 / 台阶面按两平面镜像（GPT 审查 2026-11-30）：F13 Φ50 × 45 配 64 阵元 0.6 mm → 0.14 µs（按点算 1.00 µs）；CTFM 的覆盖率按发法遍历：
        // 64 阵元 0.8 mm、25 mm 深的孔、一组 1 个间隔 32 → 79.69 %（全矩阵 91.99 %；Python 独立算的同样两个数）
        var cpl = new CalibSession { Elements = 64, Pitch = 0.6e-3, Cl = 5900 };
        double sdPlane = cpl.SideDelay(45, 25, 0, true) * 1e6, sdPoint = cpl.SideDelay(45, 25) * 1e6;
        cpl.Pitch = 0.8e-3;
        double covFull = cpl.Coverage(25, false, te25, new[] { te25 - 1.5e-6, te25 + 2.5e-6 }), covCtfm = cpl.Coverage(25, false, te25, new[] { te25 - 1.5e-6, te25 + 2.5e-6 }, 1, 32);
        Check(Math.Abs(sdPlane - 0.140) < 0.002 && Math.Abs(sdPoint - 1.00) < 0.01 && Math.Abs(covFull - 0.9199) < 0.0005 && Math.Abs(covCtfm - 0.7969) < 0.0005,
            "底面的侧壁护栏线按两平面镜像 " + sdPlane.ToString("F3") + " µs（按点 " + sdPoint.ToString("F2") + "）；CTFM 门覆盖率 " + covCtfm.ToString("P2") + "（全矩阵 " + covFull.ToString("P2") + "）");
        // 侧壁太近不拦，求解端逐对去掉侧壁波进门的收发对（2026-11-30 用户：128 阵元在 F13-380 上采、仿真要全部阵元）：Clean 和 undtcal._sidewall_keep 同一规则——
        // 16 阵元 0.6 mm 5 MHz、20 mm 深的孔、侧壁距 10 mm、门尾在峰后 0.7 µs：Python 去掉 100 对、剩 156 对（test_sidewall_pairs_are_dropped_from_the_reference_fit）；
        // td-test-2 的 128 阵元 0.8 mm 2.25 MHz：F13-380 的孔门收在峰后一个脉冲 + Lead 剩 82 %，Φ160 × 420 的孔（侧壁 1.94 µs）一对不去
        var cc = new CalibSession { Elements = 16, Pitch = 0.6e-3, Cl = 5900, F0 = 5e6, Bw = 0.7 };
        bool w16, w380, w160;
        double c16 = cc.Clean(20, 10, false, 0.7e-6, out w16);
        cc.Elements = 128; cc.Pitch = 0.8e-3; cc.F0 = 2.25e6;
        double c380 = cc.Clean(380, 62.5, false, 1 / (0.7 * 2.25e6) + cc.Lead, out w380), c160 = cc.Clean(400, 80, false, cc.SideDelay(400, 80) - cc.Lead, out w160);
        Check(w16 && Math.Abs(c16 * 256 - 156) < 1e-9 && w380 && Math.Abs(c380 - 0.821) < 0.001 && !w160 && c160 == 1,
            "侧壁太近时求解用得上的收发对：16 阵元 " + (c16 * 256).ToString("0") + " / 256（Python 156）、F13-380 " + c380.ToString("P1") + "、Φ160 的孔 " + c160.ToString("P0"));
        // 导入噪底：从 2.5 µs 起要有完整的 2 µs，装不下不收（以前 0–3 µs 的文件把门退到 1–3 µs、压在主声脉冲上，还先换掉了上一组，GPT 审查 2026-11-30）
        double[] q0 = CalibWizard.ImportNoiseGate(0, 10.5e-6), q1 = CalibWizard.ImportNoiseGate(0, 3e-6), q2 = CalibWizard.ImportNoiseGate(5e-6, 9e-6), q3 = CalibWizard.ImportNoiseGate(5e-6, 6e-6);
        Check(q0 != null && q0[0] == 2.5e-6 && Math.Abs(q0[1] - 4.5e-6) < 1e-15 && q1 == null && q2 != null && q2[0] == 5e-6 && q3 == null,
            "导入噪底门：0–10.5 µs 取 2.5–4.5、0–3 µs 不收、5–9 µs 从窗头取 2 µs、5–6 µs 不收");
        // 合成 A 扫纵轴按这次对准见过的最大峰、只涨不缩（挪探头找最大回波时看得出变小，GPT 审查 #8）；换对准（Clear）重来
        var sc = new WizardScope();
        sc.Set(new[] { 0, 1000, 0 }, 0, 1e-8, 8192, true); sc.Set(new[] { 0, 500, 0 }, 0, 1e-8, 8192, true);
        double held = sc.Full;
        sc.Clear(); sc.Set(new[] { 0, 500, 0 }, 0, 1e-8, 8192, true);
        Check(Math.Abs(held - 1250) < 1e-9 && Math.Abs(sc.Full - 625) < 1e-9, "合成 A 扫纵轴：峰 1000 之后来 500 还按 1000 画（" + held + "）；重新对准按新的（" + sc.Full + "）");
        sc.Dispose();
        string skip =!live ? "没有真内核" : !File.Exists(GrabClient.Exe) ? "没有 bin\\TpacGrab.exe" : CalibPython.Find() == null ? "没有 Python 标定环境（.venv / UNDT_PYTHON）" : null;
        if (skip != null) { Console.WriteLine("SKIP 标定向导端到端：" + skip); return; }
        string tmp = Path.Combine(Path.GetTempPath(), "undt_wizard_" + System.Diagnostics.Process.GetCurrentProcess().Id);
        Directory.CreateDirectory(tmp);
        void Set(string box, string text)
        {
            NumBox b = Box(f, box);
            if (b == null) throw new InvalidOperationException("属性页上没有「" + box + "」：现在有 " + string.Join("、", All<NumBox>(f.page).Select(x => x.AccessibleName)));
            b.Text = text; b.Commit();
        }
        CalibWizard w = null;
        async Task Step(Func<Task> act, string what)
        {
            for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
            if (!await w.Do(act)) throw new InvalidOperationException("向导「" + what + "」失败：" + w.LastError);
        }
        // 数据目录里那份清单引用的采集组：每采完一组就自动写，不点求解也在盘上（以前只在求解时写，关向导就丢了文件和试块、门的对应）
        string[] ManGroups()
        {
            string p = Path.Combine(w.S.Dir, "wizard-" + Path.GetFileName(w.S.Dir) + ".undtset.json");
            return File.Exists(p) ? UndtJson.Arr(UndtJson.Read(File.ReadAllText(p)), "acquisition_groups").Select(g => UndtJson.Str(g, "group_id")).OrderBy(x => x).ToArray() : new string[0];
        }
        bool ManMatches() { return ManGroups().SequenceEqual(w.S.Acqs.Select(a => a.Group).Distinct().OrderBy(x => x)); }
        // 一遍流程：files = null 用模拟源；否则是导入模式，按采集顺序给文件
        async Task Run(System.Collections.Generic.Queue<string[]> files, bool shots)
        {
            w.Source.Selected = files == null ? 1 : 2;
            if (files != null) w.PickFiles = what => files.Dequeue();
            w.rate.Selected = 1;                                   // 25 MHz：点数少，Python 求解快
            w.noiseFrames.Value = 8; w.holeFrames.Value = 2; w.bgN.Value = 3; w.bgFrames.Value = 4; w.holdFrames.Value = 4;
            string root = Path.Combine(tmp, "标定数据");
            if (files == null) w.SetDataRoot(root);                // 选数据文件夹：这次的子目录建在它下面，记住（下一个向导默认就是它）
            else Check(w.DataRoot == root, "数据文件夹记住了上次选的：" + w.DataRoot);
            Check(w.S.Dir.StartsWith(root + "\\"), "这次标定的数据目录在选的文件夹下：" + w.S.Dir);
            Check(w.LayoutCheck() == null, "向导第 ① 步（没连接）排版：" + w.LayoutCheck());
            Check(w.Primary != null && w.Primary.Text == "连接并锁定", "没连接时唯一的主按钮是「连接并锁定」：" + (w.Primary == null ? "没有" : w.Primary.Text));
            await Step(w.Connect, "连接");
            if (files == null)
            {
                Check(new[] { w.LConn, w.LTgc, w.LAvg, w.LRaw, w.LTx, w.LAper }.All(l => l.State == 1) && !w.nEl.Enabled && !w.pitch.Enabled && !w.rate.Enabled && w.baseGain.Enabled,
                    "第 ① 步：连上后六盏读回灯都绿（已连接、TGC 关、检波 / 平均关、原始 RF、CTFM 单阵元发射、接收孔径），探头和采样率锁死，增益还能改：" + string.Join(" | ", new[] { w.LConn, w.LTgc, w.LAvg, w.LRaw, w.LTx, w.LAper }.Select(l => l.Text)));
                Check(w.Primary != null && w.Primary.Text.StartsWith("采 3 档"), "连上后主按钮移到下一件事「采 3 档」：" + (w.Primary == null ? "没有" : w.Primary.Text));
                // 体检样件第 ① 步自己选：试块库里每块 + 最后「其他工件」填厚度；厚度没填不采；填了按它的底面开延迟窗、门框在底波上
                int other = w.qcPick.Count - 1;
                Check(other == BlockLibrary.Load().Count(b => b.Check() == null) && w.qcPick.Item(other).StartsWith("其他工件"), "体检样件：试块库 " + other + " 块 + 「其他工件」");
                w.qcPick.Selected = other;
                Check(!await w.Do(w.CheckLinearity) && w.LastError.Contains("先填体检工件的厚度") && w.LayoutCheck() == null, "其他工件没填厚度：不采，说先填：" + w.LastError.Split('\n')[0]);
                w.qcT.Text = "300"; w.qcT.Commit();
                // 填了厚度（换体检样件也一样）：马上按它对准（只预览不采）——以前不重新对准，窗和门停在上一块上，自己改窗又被「要盖住门」退回
                for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
                double t300 = w.S.Time(300) / 0.997;
                Check(w.CurrentGate != null && w.CurrentGate[0] < t300 && t300 < w.CurrentGate[1] && w.Scope.Synth && w.S.Acqs.Count == 0,
                    "填了「其他工件」厚度 300：马上对准它的底面（门 " + (w.CurrentGate == null ? "无" : (w.CurrentGate[0] * 1e6).ToString("F1") + "–" + (w.CurrentGate[1] * 1e6).ToString("F1")) + " µs），没采：" + w.Status.Text);
                Check(w.Est.Text.Contains("最长一次按住 ≥"), "还没采过：按住时间只算传帧、写「≥」（真机一次请求另有十几秒开销）：" + w.Est.Text);
                // 真机 128 阵元一档要 20 s，点了以后状态条要马上说在做什么、走秒，做完写结果（以前一分多钟一声不吭）
                var lin = w.Do(w.CheckLinearity, "采 3 档（各差 6 dB）");
                Check(w.Busy && w.Status.Text.Contains(" … ") && w.Status.Text.EndsWith(" s"), "点了「采 3 档」马上有反馈（在做什么 … 秒数）：" + w.Status.Text);
                if (!await lin) throw new InvalidOperationException("向导「增益线性（300 mm 体检工件）」失败：" + w.LastError);
                Check(w.Status.Text.StartsWith("增益线性合格") && w.Est.Text.Contains("最长一次按住约"), "做完写结果；采过一次后按住时间按实测：" + w.Status.Text + " | " + w.Est.Text);
                double tw = w.S.Time(300) / 0.997;   // 模拟的「真机」声速是手册的 0.997
                Check(w.LLin.State == 1 && w.CurrentGate[0] < tw && tw < w.CurrentGate[1], "300 mm 体检工件：门框在底波（" + (tw * 1e6).ToString("F1") + " µs）上，增益线性合格：" + w.LLin.Text);
                Check(w.Scope.Synth && w.Scope.Trace != null, "对准回波时 A 扫画合成的那条（全部发收对按底面对齐相加），不是 64 号自发自收");
                // 体检三档整组提交（GPT 审查 #3）：重采时第二档失败，第一档已采成的那批删掉，上一轮三组（文件、引用）和绿灯原样留着
                Func<string> linSig = () => string.Join("|", w.S.Acqs.Where(q => q.Purpose == "lin").Select(q => q.Group + ":" + string.Join(",", q.Files)));
                string lin0 = linSig(), linText = w.LLin.Text;
                int npyLin = Directory.GetFiles(w.S.Dir, "*.npy").Length;
                w.FailGroupForTest = "lin-1";
                bool linKept = !await w.Do(w.CheckLinearity) && w.LastError.Contains("这一组采集失败");
                Check(linKept && w.LLin.State == 1 && w.LLin.Text == linText && linSig() == lin0 && Directory.GetFiles(w.S.Dir, "*.npy").Length == npyLin,
                    "重采三档时第二档失败：上一轮三档原样留着（" + w.LLin.Text + "），第一档新采的那批删了：" + w.LastError.Split('\n')[0]);
                // 拖门换回波（GPT 审查 #5）：到时差灯跟着门里的峰；门挪到回波前的噪声上写「到时待确认」，拖回来又是到时差
                string kq = w.EchoKey(w.QcPicked, 300);
                double[] gq = (double[])w.CurrentGate.Clone();
                w.Scope.MoveGate(gq[0] - 6e-6, gq[0] - 3e-6);
                string onNoise = w.LArrive.Text;
                w.Scope.MoveGate(gq[0], gq[1]);
                string onEcho = w.LArrive.Text;
                w.manualGates.Remove(kq);
                Check(onNoise.StartsWith("到时待确认") && onEcho.StartsWith("到时差"), "拖门：门里只有噪声写「" + onNoise + "」，拖回回波上「" + onEcho + "」");
                // 现场条件（td-test-2）：各道相位一致的低频干扰 + 每个通道的 ADC 零点（单道里看着不起眼，全部收发对相加后和回波一样涨）：合成 A 扫带通后照样认底面、线性合格
                var field = new System.Collections.Generic.Dictionary<string, object> { { "f0_scale", 0.93 }, { "bw", 0.6 }, { "delay_s", 3e-7 }, { "ripple", 0.2 }, { "counts_per_unit", 3e6 },
                    { "noise_input_rms", 0.03 }, { "adc_noise_rms", 0.4 }, { "coupling_sd_db", 0.3 }, { "seed", 1 }, { "common_mode_rms", 0.5 }, { "dc_offset", 300.0 } };
                w.SetMockTruth(field);
                await Step(w.CheckLinearity, "增益线性（现场：低频干扰 + ADC 零点）");
                Check(w.LLin.State == 1 && w.CurrentGate[0] < tw && tw < w.CurrentGate[1], "低频干扰 + ADC 零点：门照样框在 300 mm 底面上、线性合格：" + w.LLin.Text);
                w.SetMockTruth(null);
                // 窗里没有回波（把这个回波的采集窗挪到 20–40 µs）：不调增益去追噪声、不采，说没找到回波；A 扫照画、门能拖
                string k300 = w.EchoKey(w.QcPicked, 300);
                int npy = Directory.GetFiles(w.S.Dir, "*.npy", SearchOption.AllDirectories).Length;
                w.manualWindows[k300] = new[] { 20e-6, 20e-6 };
                Check(!await w.Do(w.CheckLinearity) && w.LastError.Contains("没找到回波") && w.Scope.Synth && w.Scope.Draggable && Directory.GetFiles(w.S.Dir, "*.npy", SearchOption.AllDirectories).Length == npy,
                    "窗里没有回波：不采、说没找到回波、A 扫照画能拖门：" + w.LastError.Split('\n')[0]);
                w.manualWindows.Remove(k300);
                // 深块真模拟（模拟设备按试块几何出孔底、沉孔底、底面三个回波）：体检样件选 F13-5/380/3，门要框在 400 mm 底面上、不锁到 1.7 µs 前的沉孔底。
                // 测试的库只有块25 / 50 / 75：往库里加这块（不选用，试块清单不变）、重列体检样件——选着的「其他工件」照旧选着
                var lib = BlockLibrary.Load();
                lib.Add(new LibBlock { Name = "F13-5/380/3", Material = "04Cr13Ni5Mo", D = 125, C = 400, Dia = 3, B = 380, CbDia = 15, CbDepth = 5 });
                BlockLibrary.Save(lib);
                w.ReloadQcLib();
                Check(w.qcPick.Count == other + 2 && w.qcPick.Selected == other + 1 && w.qcT.Value == 300, "试块库加了一块：体检样件重列（多一项），选着的「其他工件」和厚度照旧");
                other++;
                int deepQc = Enumerable.Range(0, other).First(i => w.qcPick.Item(i).StartsWith("F13-5/380/3"));
                w.qcPick.Selected = deepQc;
                for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
                double tw400 = w.S.Time(400) / 0.997;
                Check(w.CurrentGate != null && Math.Abs(w.CurrentGate[0] + 1.5e-6 - tw400) < 0.8e-6, "换体检样件 F13-5/380/3：马上对准它 400 mm 的底面，窗、门不停在上一块（300 mm）上：门 "
                    + (w.CurrentGate == null ? "无" : (w.CurrentGate[0] * 1e6).ToString("F1")) + " µs 起");
                await Step(w.CheckLinearity, "增益线性（F13-5/380/3）");
                double te380 = w.CurrentGate[0] + 1.5e-6, tw380 = w.S.Time(400) / 0.997, ts380 = w.S.Time(395) / 0.997;   // 门 = 峰前 1.5 µs 起
                Check(Math.Abs(te380 - tw380) < 0.8e-6 && Math.Abs(te380 - ts380) > 1.0e-6 && w.LLin.State == 1,
                    "F13-5/380/3 体检：认的是底面（峰 " + (te380 * 1e6).ToString("F2") + " µs，底面 " + (tw380 * 1e6).ToString("F2") + "、沉孔底 " + (ts380 * 1e6).ToString("F2") + " µs），增益线性合格：" + w.LLin.Text);
                w.qcPick.Selected = 0;
            }
            await Step(w.CheckLinearity, "增益线性");
            if (files != null)
            {
                double[] lg = w.S.Acqs.Last(q => q.Purpose == "lin").Gate;
                Check(lg != null && Math.Abs(w.Scope.GateFrom - lg[0]) < 1e-12 && Math.Abs(w.Scope.GateTo - lg[1]) < 1e-12 && w.Scope.Caption.Contains("增益线性"),
                    "导入：屏上画这次实际用的门、标题写是哪一组（以前算了门不画，GPT 审查 #7）：" + w.Scope.Caption);
            }
            if (files == null)
            {
                double tq = w.S.Time(w.QcPicked.Height) / 0.997;
                Check(w.CurrentGate[0] < tq && tq < w.CurrentGate[1], "体检门框在体检样件「" + w.qcPick.Item(0) + "」的底波（" + (tq * 1e6).ToString("F1") + " µs）上");
                // 实时预览来了一帧、门里回波没了（挪了探头、耦合掉了）：到时灯不能还按对准时的峰亮绿，跟着峰画的护栏线撤掉（GPT 审查 2026-11-30）
                object[] zeros = Enumerable.Repeat((object)0, w.Scope.Trace.Length).ToArray();
                w.Show(new System.Collections.Generic.Dictionary<string, object> { { "t0_s", w.Scope.T0 }, { "dt_s", w.Scope.Dt }, { "full_scale", 8192.0 }, { "ascan", zeros }, { "ascan_sum", zeros } });
                Check(w.LArrive.Text.StartsWith("到时待确认") && w.LArrive.State == 2 && double.IsNaN(w.Scope.Guard), "实时预览里回波没了：到时灯「到时待确认」、护栏线撤掉：" + w.LArrive.Text);
            }
            await Step(w.CheckTiming, "延迟窗对时");
            await Step(w.CheckNoise, "噪底");
            if (files != null)
            {
                double[] ngi = w.S.Acqs.Single(q => q.Purpose == "noise").Gate;
                Check(ngi[0] >= 2.5e-6 - 1e-12 && Math.Abs(ngi[1] - ngi[0] - 2e-6) < 1e-9 && w.LNoise.State == 2 && w.LNoise.Text.Contains("求解时") && w.Scope.Caption.StartsWith("噪底") && w.Scope.GateFrom == ngi[0],
                    "导入噪底：门从主声脉冲之后取（" + (ngi[0] * 1e6).ToString("F2") + " µs 起，不是文件窗的开头），屏上画这个门、标题写噪底，σ 不拿整窗的数冒充：" + w.LNoise.Text);
            }
            if (files == null)
            {
                Check(w.Scope.Trace != null && w.Scope.Trace.Length < 1000, "噪底连采按需开窗（不满窗）：" + (w.Scope.Trace == null ? 0 : w.Scope.Trace.Length) + " 点");
                double[] ng0 = w.S.Acqs.Single(q => q.Purpose == "noise").Gate;
                Check(Math.Abs(ng0[0] - 2.5e-6) < 1e-12 && Math.Abs(ng0[1] - 4.5e-6) < 1e-12 && w.Scope.Caption.StartsWith("噪底") && !w.Scope.Synth, "噪底默认门 2.5–4.5 µs，A 扫标题写噪底、画单道：" + w.Scope.Caption);
                // 真机主声脉冲拖得长：在 A 扫上把噪底的门往后拖，再点「原地连采」就按拖的门重采（窗是门前后各 6 µs，看得到主声脉冲）
                w.Scope.MoveGate(3.5e-6, 5.5e-6);
                await Step(w.CheckNoise, "噪底（按拖过的门重采）");
                double[] ng = w.S.Acqs.Single(q => q.Purpose == "noise").Gate;
                Check(Math.Abs(ng[0] - 3.5e-6) < 1e-12 && Math.Abs(ng[1] - 5.5e-6) < 1e-12 && w.LNoise.State == 1 && w.Scope.GateFrom == 3.5e-6,
                    "噪底的门可拖、重采照用：" + (ng[0] * 1e6).ToString("F2") + "–" + (ng[1] * 1e6).ToString("F2") + " µs，" + w.LNoise.Text);
                Check(ManMatches() && ManGroups().Contains("noise-hi") && ManGroups().Contains("lin-0"), "没点求解，清单已经在数据目录里、引用的就是现在这几组：" + string.Join(",", ManGroups()));
            }
            await Step(w.CheckGhost, "PRF 鬼波");
            if (files == null)
            {
                Check(w.LLin.State == 1 && w.LTim.State == 1 && w.LNoise.State == 1 && w.LGhost.State == 1 && w.TLin.State == 2 && w.TTim.State == 2 && w.TNoise.State == 2,
                    "第 ① 步体检：增益步进、延迟窗对时、噪底、鬼波都合格，三项任务都打 ✓：" + string.Join(" | ", new[] { w.LLin, w.LTim, w.LNoise, w.LGhost }.Select(l => l.Text)));
                Check(w.Scope.Trace != null && !double.IsNaN(w.Scope.GateFrom), "第 ① 步：右边实时 A 扫有波形和时间门");
                var qcGroups = w.S.Acqs.Where(q => q.Purpose == "lin" || q.Purpose == "tim" || q.Purpose == "noise").ToList();
                Check(qcGroups.Count == 6 && qcGroups.All(q => q.Block == null) && w.S.Groups.Cast<System.Collections.Generic.Dictionary<string, object>>()
                        .Where(gr => qcGroups.Any(q => q.Group == (string)gr["group_id"])).All(gr => (string)gr["specimen_id"] == "qc-echo"),
                    "第 ① 步不看试块清单：3 档线性 + 2 窗对时 + 噪底 6 组都不挂试块行、试块标签 qc-echo（改试块表不作废它们）");
                Check(w.Primary == w.Next && w.LayoutCheck() == null, "体检做完：主按钮是「下一步」，排版干净：" + w.LayoutCheck());
            }
            if (shots) Shot(w, Path.Combine(bin, "ui_calib_step1.png"));
            w.Go(1);
            Check(w.Steps.Current == 1 && w.Table.Rows.Count == 3 && w.S.Blocks.Count == 3 && w.LayoutCheck() == null, "第 ② 步：默认预设填了 3 行试块（可增删），排版：" + w.LayoutCheck());
            Check(!w.apertureNote.Visible && !w.depthNote.Visible, "16 阵元 0.6 mm、F13 25 / 50 / 75：不提示孔径太宽、深度太挤：" + w.apertureNote.Text + w.depthNote.Text);
            for (int k = 0; k < w.S.Blocks.Count; k++)
            {
                if (files == null && k == 1)
                {
                    // 「下一块」本身是一个动作：做完才对准新的那块，标题、波形、门、实时预览一起换过去（以前直接跳过对准，标题写块50、预览和门还停在块25，GPT 审查 #4）
                    await Step(w.NextBlock, "下一块");
                    await Task.Delay(150);
                    for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
                    double sk1 = w.ScaleOf(w.S.Blocks[1]), t1 = w.S.Time(w.S.Blocks[1].Depth) * (double.IsNaN(sk1) ? 1 : sk1);
                    Check(w.Table.Selected == 1 && w.Scope.Caption.StartsWith(w.S.Blocks[1].Id) && !w.Scope.Caption.Contains("对准中") && w.CurrentGate != null && Math.Abs(w.CurrentGate[0] + 1.5e-6 - t1) < 0.6e-6,
                        "点「下一块」：对准了块50 才一起换标题和门（" + w.Scope.Caption + "，门 " + (w.CurrentGate == null ? "无" : (w.CurrentGate[0] * 1e6).ToString("F2")) + " µs 起，孔约 " + (t1 * 1e6).ToString("F2") + " µs）");
                }
                else w.Table.Selected = k;
                for (int m = 0; m < (k == 0 ? 3 : 1); m++)        // 参考孔重耦合 3 次
                {
                    if (m > 0) await Step(w.NextMount, "下一次耦合");
                    if (files == null && k == 0 && m == 0)
                    {
                        // 找峰范围里只有噪声、窗里后面的台阶面（Φ15）照常削波：照样说没找到回波、不采（以前看整窗的削波就放行，把噪声当成孔，GPT 审查 #2）
                        double dia0 = w.S.Blocks[0].Dia;
                        int npy0 = Directory.GetFiles(w.S.Dir, "*.npy").Length;
                        w.bDia.Text = "0.01"; w.bDia.Commit();   // 孔小到看不见（向导里尺寸框只读，测试直接改）
                        await Task.Delay(100);
                        for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
                        bool refused = !await w.Do(w.GrabHole) && w.LastError.Contains("没找到回波") && Directory.GetFiles(w.S.Dir, "*.npy").Length == npy0;
                        string why = w.LastError.Split('\n')[0];
                        w.bDia.Text = dia0.ToString(System.Globalization.CultureInfo.InvariantCulture); w.bDia.Commit();
                        await Task.Delay(100);
                        for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
                        Check(refused, "找峰范围里只有噪声、后面的台阶面削波：不把噪声当孔，说没找到回波、不采：" + why);
                    }
                    if (m == 0) await Step(w.AutoGain, "自动增益");
                    double[] dragged = null;
                    if (files == null && k == 1 && m == 0)
                    {
                        // 在 A 扫上拖门（起点往后挪 0.1 µs）：这次对准、采集、写清单都用拖过的门
                        double[] g0 = (double[])w.CurrentGate.Clone();
                        // 护栏线在门中间（宽孔径放在细试块上就这样）：门照样拖得过去，不再夹在护栏线上把孔自己的回波截掉（2026-12-01 真机）
                        w.Scope.Guard = (g0[0] + g0[1]) / 2;
                        w.Scope.MoveGate(g0[0] + 1e-7, g0[1]);
                        dragged = new[] { g0[0] + 1e-7, g0[1] };
                        Check(Math.Abs(w.CurrentGate[0] - dragged[0]) < 1e-12 && Math.Abs(w.CurrentGate[1] - dragged[1]) < 1e-12, "拖门：对准用的门跟着改，拖得过护栏线");
                    }
                    await Step(w.GrabHole, w.S.Blocks[k].Id + " 孔");
                    if (dragged != null)
                    {
                        double[] got = w.S.Acqs.Single(q => q.Group == CalibWizard.GroupOf(w.S.Blocks[1], "hole", 0)).Gate;
                        Check(Math.Abs(got[0] - dragged[0]) < 1e-12 && Math.Abs(got[1] - dragged[1]) < 1e-12, "拖过的门：重新对准、采集都照用，写进这组的门：" + (got[0] * 1e6).ToString("F2") + "–" + (got[1] * 1e6).ToString("F2") + " µs");
                    }
                    if (files == null && k == 0 && m == 0)
                    {
                        // 采集窗不再满窗（128 阵元满窗一帧 134 MB，真机预览 3–5 s 一刷）：按试块建议 = 孔底到底面，前后留到时的 10 %（至少 6 µs）；
                        // 孔按手册声速找到以后，按它定了块25 的到时比例（模拟「真机」声速 0.997 倍、链路延时 0.3 µs → 约 1.02–1.04）
                        double sk = w.ScaleOf(w.S.Blocks[0]);
                        Func<int> len = () => w.Scope.Trace == null ? 0 : w.Scope.Trace.Length;
                        Check(len() > 0 && len() < 1200 && sk > 1.0 && sk < 1.05 && w.winInfo.Text.Contains("按试块建议"), "块25 孔：采集窗按试块建议 " + len() + " 点（" + w.winInfo.Text + "）；按孔定的到时比例 " + sk.ToString("F4"));
                        double[] shown = w.Scope.Shown;
                        Check(shown[0] <= w.Scope.GateFrom && shown[1] >= w.Scope.Guard, "块25 孔：A 扫画整个采集窗，门和护栏线都在里面：" + (shown[0] * 1e6).ToString("F1") + "–" + (shown[1] * 1e6).ToString("F1") + " µs");
                        // 护栏线：块25 的侧壁距 25 mm，按孔径最外的阵元（16 × 0.6 mm，离墙 20.5 mm）算最早侧壁波比孔晚 (√((2e − a)² + z²) − √(a² + z²))/c ≈ 4.5 µs
                        // （只按中心声轴是 5.24 µs，宽孔径时太乐观，GPT 审查 #6）；门收在它之前
                        double sd25 = w.S.SideDelay(25, 25) * 1e6;
                        Check(!double.IsNaN(w.Scope.Guard) && w.Scope.GateTo < w.Scope.Guard && sd25 < 5.0 && Math.Abs((w.Scope.Guard - w.Scope.GateFrom) * 1e6 - (1.5 - 0.3 + sd25)) < 0.3 && w.LClip.State == 1,
                            "第 ② 步：时间门在橙色护栏线（最早侧壁波）之前，门内不削波：门 " + (w.Scope.GateFrom * 1e6).ToString("F2") + "–" + (w.Scope.GateTo * 1e6).ToString("F2") + " µs，护栏线 " + (w.Scope.Guard * 1e6).ToString("F2") + " µs");
                        Check(w.Primary != null && w.Primary.Text.StartsWith("采台阶面") && w.THole.State == 2, "采完孔：主按钮移到「采台阶面 / 底波」：" + (w.Primary == null ? "没有" : w.Primary.Text));
                        if (shots) Shot(w, Path.Combine(bin, "ui_calib_step2.png"));   // 在故意削波之前截：正常采完孔的样子
                        // #4 重采门内削波：这一批当场删掉，已经接受的那一份（文件和引用）不动
                        CalAcq kept = w.S.Acqs.Single(q => q.Group == "块25-hole-m0");
                        string keptFile = Path.Combine(w.S.Dir, kept.Files[0]), keptSha = Sha(keptFile);
                        int nfiles = Directory.GetFiles(w.S.Dir, "*.npy").Length;
                        double g0 = w.hiGain.Value;
                        w.hiGain.Value = g0 + 40;
                        Check(!await w.Do(w.GrabHole) && w.LastError.Contains("门内削波") && Directory.GetFiles(w.S.Dir, "*.npy").Length == nfiles
                            && w.S.Acqs.Single(q => q.Group == "块25-hole-m0") == kept && File.Exists(keptFile) && Sha(keptFile) == keptSha,
                            "#4 重采削波：不登记、这一批文件删掉、上一份已接受的文件和引用不变：" + w.LastError.Split('\n')[0]);
                        w.hiGain.Value = g0;
                        // 采集窗自己设（同 PaStudio：起点 + 范围，点「应用」）：起点 2、范围 38 µs，重新对准同一个回波照用；盖不住门的拒收（框里退回）；「按试块建议」恢复。
                        // 放在门 / 削波灯检查之后：重新对准会把信号灯清回未知
                        w.winFrom.Text = "2";   // 打了字、还没回车
                        Check(w.WinPending && w.winInfo.Text.Contains("已改，未应用") && w.winInfo.ForeColor == Theme.Orange, "打了字没应用：橙字提示：" + w.winInfo.Text);
                        await w.Preview();      // 实时预览来一帧：以前每帧都重写框，打了一半的数被盖掉
                        Check(w.winFrom.Text == "2" && w.WinPending, "实时预览来一帧不盖掉框里打了一半的数：" + w.winFrom.Text);
                        w.winFrom.Commit();     // 离开框只提交、不应用（先改起点时窗会短暂盖不住门）
                        Check(w.WinPending && w.winFrom.Value == 2, "离开框：还是「未应用」");
                        w.winLen.Text = "38"; w.winLen.KeyForTest(Keys.Enter);   // 回车 = 应用
                        Check(!w.WinPending && w.winInfo.Text.Contains("自己设的"), "回车应用：" + w.winInfo.Text);
                        await Step(() => w.AimBlock(w.S.Blocks[0]), "按自己设的窗重新对准");
                        int want = (int)Math.Round(38e-6 * 50e6 / (w.rate.Selected + 1)) + 1;   // 这里已切到 25 MHz：951 点
                        Check(Math.Abs(len() - want) <= 1 && w.winInfo.Text.Contains("自己设的"), "自己设的采集窗 起点 2、范围 38 µs：重新对准照用，" + len() + " 点，应为 " + want + "（" + w.winInfo.Text + "）");
                        w.winFrom.Text = "30"; w.winFrom.Commit(); w.ApplyWindow();
                        Check(w.Status.Text.Contains("盖住门") && w.winFrom.Value == 2 && !w.WinPending, "采集窗 30–68 µs 盖不住孔的门：拒收、框里退回 2：" + w.Status.Text);
                        // 改了没应用就去点采集：先按框里的数应用；不合格这次不采、红字说原因（以前一对准就被盖回去，改的数悄悄没了）
                        int npy = Directory.GetFiles(w.S.Dir, "*.npy").Length;
                        w.winFrom.Text = "30"; w.winFrom.Commit();
                        Check(!await w.Do(w.GrabHole) && w.LastError.Contains("盖住门") && Directory.GetFiles(w.S.Dir, "*.npy").Length == npy && w.winFrom.Value == 2,
                            "没应用的窗不合格就不采：" + w.LastError.Split('\n')[0]);
                        w.SuggestWindow();
                        await Step(() => w.AimBlock(w.S.Blocks[0]), "按试块建议重新对准");
                        Check(len() < 1200 && w.winInfo.Text.Contains("按试块建议"), "「按试块建议」恢复：" + len() + " 点");
                    }
                    await Step(w.GrabPlane, w.S.Blocks[k].Id + " 台阶面 / 底波");
                    if (files != null && k == 0 && m == 0)
                        Check(w.Scope.Trace != null && !double.IsNaN(w.Scope.GateFrom), "导入第 ② 步：采完照样画着这次的 A 扫和门（以前采完刷新当成换了块、清屏，GPT 审查 2026-11-30）");
                    if (files == null && k == 0 && m == 0)
                        Check(w.Scope.Caption.Contains("台阶面") && !w.Scope.Caption.Contains("平底孔"), "采完台阶面 / 底波：标题还说屏上这一帧（台阶面），不改回平底孔（GPT 审查 #4）：" + w.Scope.Caption);
                }
            }
            if (files == null)
            {
                Check(w.Guide.Mode == WizardGuide.Kind.Center || w.Guide.Mode == WizardGuide.Kind.Remount, "第 ② 步：左下是探头对中 / 重耦合的引导示意");
                // #5 改了试块几何：这块的采集作废（不把旧 RF 记成新几何），别的块不动；改回来也不复活（冻结的是采集那一刻的几何），重采
                w.Table.Selected = 2;
                int others = w.S.Acqs.Count(q => q.Block != w.S.Blocks[2]);
                w.bDepth.Text = "76"; w.bDepth.Commit();
                Check(!w.S.Acqs.Any(q => q.Block == w.S.Blocks[2]) && w.S.Acqs.Count == others && w.Status.Text.Contains("作废"), "#5 改了块75 的孔深：这块的采集作废、别的不动：" + w.Status.Text);
                for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
                Check(w.Status.Text.Contains("作废、要重采"), "#5 按新尺寸自动重新对准做完，状态条还说有采集作废（以前被「处理中」和对准结果盖掉）：" + w.Status.Text);
                w.bDepth.Text = "75"; w.bDepth.Commit();
                Check(!w.S.Acqs.Any(q => q.Block == w.S.Blocks[2]), "#5 改回原值也不复活：要重采");
                Check(ManMatches() && !ManGroups().Any(g => g.StartsWith("块75")), "#5 作废之后清单马上重写，不再引用块75 那几组（文件挪进 superseded\\）：" + string.Join(",", ManGroups()));
                await Step(w.GrabHole, "块75 孔（重采）");
                await Step(w.GrabPlane, "块75 台阶面 / 底波（重采）");
                // 作废、重采换下来的批次不删：挪进 superseded\（原始 RF 归档要全），清单只引用新的那批
                string sup = Path.Combine(w.S.Dir, CalibSession.Superseded);
                CalAcq h75 = w.S.Acqs.Single(q => q.Group == CalibWizard.GroupOf(w.S.Blocks[2], "hole", 0));
                Check(Directory.Exists(sup) && Directory.GetFiles(sup, "块75-hole-m0_*.npy").Length >= 1 && Directory.GetFiles(sup, "块75-hole-m0_*.txt").Length >= 1
                    && h75.Files.All(x => File.Exists(Path.Combine(w.S.Dir, x))) && !h75.Files.Any(x => File.Exists(Path.Combine(sup, Path.GetFileName(x)))),
                    "作废的块75 那批挪进 superseded\\（.npy + .txt），重采的新批次在数据目录里：" + (Directory.Exists(sup) ? Directory.GetFiles(sup).Length : 0) + " 个文件");
            }
            w.Go(2);                                                // 到时差只是提示灯：不管它什么颜色，下一步都能走
            Check(w.Steps.Current == 2, "到时差提示灯不拦下一步（声速还没标）：" + w.LArrive.Text);
            w.Batch.Selected = 1;                                   // 不同批：独立标定目标件
            // 目标件的实物尺寸不给编的默认值：空着、描红，不填不让采，数据量也不估
            Check(double.IsNaN(w.tgtT.Value) && w.tgtT.Text == "" && double.IsNaN(w.roi0.Value) && !await w.Do(w.GrabTargetBackwall) && w.LastError.Contains("先填") && w.LastError.Contains("厚度")
                && w.S.Count("tgt-bw") == 0 && w.Est.Text.StartsWith("填好"), "第 ③ 步：目标件厚度、侧壁距、背景框空着，点采集说「先填…」、不采：" + w.LastError.Split('\n')[0] + " / " + w.Est.Text);
            foreach (var kv in new[] { Tuple.Create(w.tgtT, "120"), Tuple.Create(w.tgtSide, "80"), Tuple.Create(w.roi0, "40"), Tuple.Create(w.roi1, "80") }) { kv.Item1.Text = kv.Item2; kv.Item1.Commit(); }   // 直径 80 → 侧壁距 40
            Check(w.S.TargetSide == 40, "第 ③ 步填的是直径 D（80），侧壁距按 D / 2：" + w.S.TargetSide);
            Check(w.S.TargetT == 120 && w.S.RoiZ1 == 80 && w.Est.Text.StartsWith("本步约") && w.Est.Text.Contains("数据盘剩"), "填好后：读进数据集，底栏估出这一步的数据量和数据盘余量：" + w.Est.Text);
            for (int m = 0; m < 3; m++)
            {
                if (m > 0) await Step(w.NextBwMount, "下一次耦合（目标件底波）");
                await Step(w.GrabTargetBackwall, "目标件底波");
                if (m == 0 && files == null)
                {
                    await Step(w.GrabTargetBackwall, "目标件底波（同一次重采）");   // #18 不点「下一次耦合」重采：还是第 1 次，不会多出一组
                    Check(w.S.Count("tgt-bw") == 1, "#18 没点「下一次耦合」的重采不算新的耦合：" + w.S.Count("tgt-bw"));
                }
            }
            if (files == null)
            {
                // 改了侧壁距：3 次底波都作废，要从第 1 次补起（以前计数停在第 3 次：只补 1 次、却显示「✓ 已耦合 3 次」，td-test-2 实测）
                w.tgtSide.Text = "82"; w.tgtSide.Commit(); w.tgtSide.Text = "80"; w.tgtSide.Commit();
                Check(w.S.Count("tgt-bw") == 0, "改侧壁距：目标件底波作废：" + w.S.Count("tgt-bw"));
                for (int m = 0; m < 3; m++)
                {
                    if (m > 0) await Step(w.NextBwMount, "下一次耦合（作废后补采）");
                    await Step(w.GrabTargetBackwall, "目标件底波（作废后补采）");
                }
                Check(w.S.Acqs.Where(q => q.Purpose == "tgt-bw").Select(q => q.Mount).OrderBy(x => x).SequenceEqual(new[] { 0, 1, 2 }),
                    "作废后从第 1 次耦合补起、补满 3 次：" + string.Join(",", w.S.Acqs.Where(q => q.Purpose == "tgt-bw").Select(q => q.Mount)));
            }
            for (int k = 0; k < 3; k++)
            {
                await Step(w.GrabBackground, "母材位置");
                // 采完自动换到下一处：A 扫留着刚采的那条（以前清空，真机一帧 99 MB 要几秒才刷出来，像是坏了），标题写第几处
                if (k == 0 && files == null)
                {
                    // 标题说的是屏上这一帧（GPT 审查 #4）：留着的是第 1 处刚采的那条，标题照写第 1 处；第 2 处的第一帧来了才换
                    Check(w.Scope.Trace != null && w.Scope.Caption.StartsWith("母材第 1 处") && w.Scope.Caption.Contains("刚采"), "采完第 1 处换到第 2 处：A 扫留着刚采的那条、标题还写它（第 1 处 · 刚采）：" + w.Scope.Caption);
                    await w.Preview();
                    Check(w.Scope.Caption.StartsWith("母材第 2 处"), "第 2 处的第一帧来了，标题才换成第 2 处：" + w.Scope.Caption);
                }
            }
            if (files == null)
            {
                int before = w.S.Count("bg");
                await Step(w.GrabBackground, "母材（都采完后再点：重采选中的那一处）");
                Check(before == 3 && w.S.Count("bg") == 3 && w.S.Acqs.Where(q => q.Purpose == "bg").Select(q => q.Position).OrderBy(x => x).SequenceEqual(new[] { 1, 2, 3 }),
                    "#18 采满 3 处后再采：重采选中的那一处，不绕回第 1 处多出第 4 处：" + string.Join(",", w.S.Acqs.Where(q => q.Purpose == "bg").Select(q => q.Position)));
                Check(w.Ring.Mode == WizardGuide.Kind.Ring && w.Ring.Done == 3, "第 ③ 步：母材卡片里的圆盘上 3 个位置都变绿");
                // 示意图按实物比例：位置离圆心 27.5 mm / 直径 2e，阵列长 (N − 1)·间距 / 2e（以前位置画在 0.31 倍直径，真机上照着画把阵列摆到了边上）
                Check(Math.Abs(w.Ring.RingFrac - 27.5 / (2 * w.S.TargetSide)) < 1e-6 && Math.Abs(w.Ring.ArrayFrac - (w.S.Elements - 1) * w.S.Pitch * 1e3 / (2 * w.S.TargetSide)) < 1e-6,
                    "母材位置示意按实物比例：位置 " + w.Ring.RingFrac.ToString("0.000") + "、阵列 " + w.Ring.ArrayFrac.ToString("0.000") + " 倍直径");
                Check(w.LBgCount.Visible && w.LBgNoise.Visible && !w.LLevel.Visible && !w.LArrive.Visible && w.LBgNoise.Text.Contains("散斑 RMS"),
                    "#18 母材模式只显示门内削波、帧间噪底 / 散斑 RMS、已采位置，不显示幅值和到时差灯：" + w.LBgNoise.Text);
                Check(w.LayoutCheck() == null, "第 ③ 步排版：" + w.LayoutCheck());
            }
            if (shots) Shot(w, Path.Combine(bin, "ui_calib_step3.png"));
            w.Go(3);
            Check(double.IsNaN(w.holdDepth.Value) && !await w.Do(w.GrabHoldout) && w.LastError.Contains("留出缺陷深度"), "第 ④ 步：留出缺陷的深度、孔径空着，不采：" + w.LastError.Split('\n')[0]);
            w.holdDepth.Text = "100"; w.holdDepth.Commit(); w.holdDia.Text = "2"; w.holdDia.Commit();
            // 留出缺陷用 CTFM 考（16 阵元：一组 4 个、间隔 2 = 7 次发射）：单阵元标出来的按分组相加去预测
            w.holdTx.Selected = 1; w.txCount.Text = "4"; w.txCount.Commit(); w.txStep.Text = "2"; w.txStep.Commit();
            await Step(w.GrabHoldout, "留出缺陷（CTFM）");
            CalAcq ho = w.S.Acqs.Single(q => q.Group == "hold-m0");
            object hrec = w.S.Records.First(x => UndtJson.Str(x, "group_id") == "hold-m0"), map = UndtJson.Get(hrec, "tx_rx_map");
            Check(ho.Tx != null && ho.Tx[0] == 4 && ho.Tx[1] == 2 && UndtJson.Str(map, "kind") == "ctfm_group" && UndtJson.Num(map, "tx_count") == 4 && UndtJson.Num(map, "step") == 2,
                "留出缺陷按 CTFM 采：采集组记发法，记录的 tx_rx_map 是 ctfm_group 4 / 2：" + UndtJson.Write(map));
            // #15 没有 Python：清单照样先原子写出，原因里写清单在哪
            string py = Environment.GetEnvironmentVariable("UNDT_PYTHON");
            Environment.SetEnvironmentVariable("UNDT_PYTHON", Path.Combine(tmp, "没有这个 python.exe"));
            bool solved = await w.Do(w.Solve);
            Environment.SetEnvironmentVariable("UNDT_PYTHON", py);
            string man = Path.Combine(w.S.Dir, "wizard-" + Path.GetFileName(w.S.Dir) + ".undtset.json");
            Check(!solved && w.LastError.Contains("清单已写出") && File.Exists(man) && w.CalPath == null, "#15 找不到 Python：清单先写出了（" + man + "）：" + w.LastError.Split('\n')[0]);
            await Step(w.Solve, "求解");
        }

        string Sha(string path) { using (var h = System.Security.Cryptography.SHA256.Create()) return string.Concat(h.ComputeHash(File.ReadAllBytes(path)).Select(x => x.ToString("x2"))); }
        try
        {
            f.NewProject("plate");
            f.modeSeg.Selected = 1;
            await Idle(f);
            f.OpenCalibWizard(false);
            w = f.Wizard;
            Check(w != null && w.Width == Math.Max(Theme.Px(1000), Math.Min(Theme.Px(1360), f.Width - Theme.Px(48))) && w.Width <= f.Width && w.Steps.Current == 0 && WizardSteps.Names.Length == 4,
                "向导：宽 = min(1360, 主窗口 − 48)（大屏不铺满），四步进度条：" + (w == null ? 0 : w.Width) + " / 主窗口 " + f.Width);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Run(null, true);
            {
                // 归档：数据目录就是这次标定的全部；SHA256SUMS.txt 列出清单引用的每个记录（.npy + .txt）和清单、快照、盲测报告、档案
                string sums = Path.Combine(w.S.Dir, "SHA256SUMS.txt");
                string[] sl = File.Exists(sums) ? File.ReadAllLines(sums) : new string[0];
                string npy = sl.FirstOrDefault(l => l.EndsWith(".npy"));
                Check(sl.Length == 2 * w.S.Records.Count + 4 && sl.Any(l => l.EndsWith(".undtset.json")) && sl.Any(l => l.EndsWith(".undtcal.json")) && sl.Any(l => l.EndsWith("validation.json"))
                    && npy != null && Sha(Path.Combine(w.S.Dir, npy.Substring(66))) == npy.Substring(0, 64) && !sl.Any(l => l.Contains(CalibSession.Superseded)),
                    "归档校验 SHA256SUMS.txt：" + sl.Length + " 行（" + w.S.Records.Count + " 条记录 × 2 + 4 个 json），抽查的 .npy 哈希对得上，不含 superseded");
            }
            object id = UndtJson.Get(w.Doc, "identity"), se = UndtJson.Get(w.Doc, "scope_evidence"), mat = UndtJson.Get(w.Doc, "material"), sys = UndtJson.Get(w.Doc, "system");
            object hold = UndtJson.Arr(se, "results")[0], refRow = UndtJson.Arr(se, "fit_results").First(x => UndtJson.Str(x, "observation_id").EndsWith("块25-hole-m0-r"));
            double herr = UndtJson.Num(hold, "error_db"), cL = UndtJson.Num(UndtJson.Get(UndtJson.Get(mat, "velocity"), "L"), "value_used");
            Check(UndtJson.Str(id, "status") == "validated" && Math.Abs(herr) < 1.5 && Math.Abs(UndtJson.Num(hold, "baseline_error_db")) > 3 && Math.Abs(UndtJson.Num(refRow, "error_db")) < 0.5,
                "求解：留出盲测在门限里（已验证），远好于手册基线，参考孔自回放在 0 dB 附近：盲孔 " + herr.ToString("F2") + " dB、基线 " + UndtJson.Num(hold, "baseline_error_db").ToString("F2") + " dB、参考孔 " + UndtJson.Num(refRow, "error_db").ToString("F2") + " dB");
            // 模拟「真机」的目标件声速是手册值的 0.99 倍、和参考块不是一批；系统体检两项都在档案里
            Check(Math.Abs(cL / (5900 * 0.99) - 1) < 3e-3 && UndtJson.Str(UndtJson.Get(mat, "batch_comparison"), "verdict") == "different" && UndtJson.Str(mat, "material_id") == "target",
                "材料节：目标件的声速标出来了（" + cL.ToString("F1") + " m/s，真值 5841），和参考块判为不同批");
            Check((bool)UndtJson.Get(UndtJson.Get(UndtJson.Get(sys, "checks"), "gain_linearity"), "passed") && (bool)UndtJson.Get(UndtJson.Get(UndtJson.Get(sys, "checks"), "window_timing"), "passed")
                && UndtJson.Arr(UndtJson.Get(sys, "noise"), "by_gain").Length >= 1, "系统节：增益线性、延迟窗对时合格，有各增益档噪底表");
            Check(w.Overlay.Trace != null && All<Label>(w.Report).Any(l => l.Text == "system 系统") && All<Label>(w.Report).Any(l => l.Text == "material 材料") && All<Label>(w.Report).Any(l => l.Text == "✓")
                && All<Label>(w.Report).Any(l => l.Text.StartsWith("✓ 盲测 ")) && w.SaveButton.Visible && w.ApplyButton.Visible && w.ApplyButton.Enabled && w.Primary == w.ApplyButton,
                "体检单：上面叠画留出盲测波形，下面 system / material 两张卡片、盲测徽章和对照表；主按钮是「立即应用」");
            Check(w.LayoutCheck() == null, "第 ④ 步体检单排版：" + w.LayoutCheck());
            // #6 每个定量观测都带验收用的门；台阶面块的台阶面、底面各一个门；#13 目标件底波带侧壁距离
            var mf = (System.Collections.Generic.Dictionary<string, object>)UndtJson.Read(File.ReadAllText(Path.Combine(w.S.Dir, "wizard-" + Path.GetFileName(w.S.Dir) + ".undtset.json"), System.Text.Encoding.UTF8));
            object[] obs = UndtJson.Arr(mf, "observations");
            Func<string, object> ob = oid => obs.FirstOrDefault(o => UndtJson.Str(o, "observation_id") == oid);
            string[] gated = obs.Where(o => new[] { "velocity", "attenuation", "reference", "hole" }.Contains(UndtJson.Str(o, "role")) && UndtJson.Str(UndtJson.Get(o, "feature"), "kind") != "roi").Select(o => UndtJson.Str(o, "observation_id")).ToArray();
            object[] gs = UndtJson.Arr(ob("o-块25-plane-m0-s"), "gate_s"), gb = UndtJson.Arr(ob("o-块25-plane-m0-b"), "gate_s");
            Check(gated.Length > 10 && gated.All(oid => UndtJson.Arr(ob(oid), "gate_s") != null) && gs != null && gb != null && System.Convert.ToDouble(gb[0]) > System.Convert.ToDouble(gs[1])
                && UndtJson.Num(UndtJson.Get(ob("o-tgt-bw-m0-a"), "feature"), "sidewall_e_m") == 0.04 && UndtJson.Arr(ob("o-tgt-bw-m0-a"), "gate_s") != null && UndtJson.Num(UndtJson.Get(mf, "setup"), "first_element") == 0,
                "#6 / #13 清单：孔、参考孔、留出孔、台阶面、底面、目标件底波的观测都带门（台阶面和底面各一个），目标件底波带侧壁距 40 mm，setup 记起始阵元：" + gated.Length + " 条");
            Application.DoEvents();
            Shot(w, Path.Combine(bin, "ui_calib_step4.png"));
            // #15 结果绑在清单版本上：之后再采一次（数据集变了），结果过期、保存 / 应用变灰，「立即应用」点了也不应用；重新求解又能用
            await Step(w.NextHoldMount, "留出缺陷下一次耦合");
            await Step(w.GrabHoldout, "留出缺陷第 2 次");
            Check(!w.Fresh && !w.ApplyButton.Enabled && !w.SaveButton.Enabled && w.Primary != null && w.Primary.Text.Contains("求解"), "#15 求解后又采：结果过期，保存 / 应用变灰，主按钮回到求解：" + (w.Primary == null ? "没有" : w.Primary.Text));
            w.Apply();
            Check(f.Wizard == w && f.setup.Cal == null, "#15 过期的结果点「立即应用」不应用");
            await Step(w.Solve, "重新求解");
            Check(w.Fresh && w.ApplyButton.Enabled, "#15 重新求解：结果又对应现在的清单");
            {
                // #12 试块改名不改几何：采集组、试块、特征的标识都按建行时的固定标识 —— 再采还是替换原来那一组（以前按新名字起名，会多出一组「第 1 次耦合」），
                // 清单不变、结果不过期。求解完再验、不多采：模拟源的噪声按全局帧号走，多采几帧目标件声速就跳一个周期（提交说明里的新问题）
                w.Table.Selected = 2;
                CalBlock row2 = w.S.Blocks[2];
                string fp = w.S.Fingerprint("x");
                w.bName.Text = "改名块"; w.ReadBlock();                // 和名称框失去焦点时同一条路
                string grp = CalibWizard.GroupOf(row2, "hole", 0);
                Check(row2.Id == "改名块" && row2.Tag == "块75" && grp == "块75-hole-m0" && w.S.Acqs.Count(q => q.Group == grp && q.Block == row2) == 1 && w.S.Fingerprint("x") == fp && w.Fresh,
                    "#12 改名：固定标识不变（" + row2.Id + " / " + row2.Tag + "），再采的组名还是 " + grp + "、替换原来那一组，清单不变、结果不过期");
                w.bName.Text = "块75"; w.ReadBlock();
            }
            Console.WriteLine("标定向导（模拟源，四步 + Python 求解）：" + sw.Elapsed.TotalSeconds.ToString("F1") + " s，盲孔 " + herr.ToString("+0.00;-0.00") + " dB，参考孔自回放 " + UndtJson.Num(refRow, "error_db").ToString("+0.00;-0.00") + " dB");
            // 导入回放的文件：每组验收通过的那一批（重采过的组只用最后接受的那批；没验收的批次已经删了）
            var files = new System.Collections.Generic.Queue<string[]>(w.S.Acqs.Where(a => a.Group != "hold-m1").Select(a => a.Files.Select(x => Path.Combine(w.S.Dir, x)).OrderBy(x => x).ToArray()));
            string dir1 = w.S.Dir, profile = UndtJson.Str(id, "profile_id");

            // 「立即应用到当前仿真」：向导关掉，主工作台按这份档案进标定模式。先让工程回到刚打开、还没算的样子（只有三维）：应用了就要马上出图，不用再按 F5
            f.LoadSetup(f.setup);
            Check(f.fresh && !f.imgPane.Visible, "应用前：工程像刚打开，还没算（只有三维）");
            int fr = f.frames;
            w.Apply();
            for (int t = 0; t < 40 && !f.calChip.Visible; t++) await Task.Delay(50);
            for (int t = 0; t < 200 && f.frames == fr; t++) await Task.Delay(50);
            Check(!f.fresh && f.imgPane.Visible && f.frames > fr, "立即应用：还没算的工程也马上算一帧、出截面（原来停在「还没计算」）：帧 " + fr + " → " + f.frames);
            Check(f.Wizard == null && f.setup.Cal != null && f.setup.Cal.Id == profile && f.calChip.Visible && f.calChip.Text.StartsWith("已验证") && f.setup.Elements == 16 && !f.setup.HasWedge,
                "立即应用：向导关闭，工程绑上刚求出的档案、探头换成档案的：" + f.calChip.Text + " / " + (f.Wizard == null) + " " + (f.setup.Cal == null ? "无档案" : f.setup.Cal.Id) + " " + profile + " " + f.setup.Elements + " " + f.setup.HasWedge + " " + f.stateBar.Note);
            CalibrationProfile cp = f.setup.Cal;
            // 回放向导的参考孔（块25：Φ3 平底孔深 25，在参考块材料上标的幅值；工件现在是目标件材料，衰减、声速不同，所以只要求落在 0 dB 附近 ±1.5 dB）
            f.tree.Select(Piece, -1);
            Set("厚 T", "45");
            f.setup.Backwall = false;
            f.Changed();
            f.tree.Select(Probe, -1);
            Set("探头 x", "0");
            f.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "fbh"));
            Set("位置 x", "0");
            Set("直径", "3");
            Set("倾角", "0");
            fr = f.frames;
            Set("位置 z", "25");
            UndtResult r = await WeldFrame(f, "tfm", fr);
            double ctfm = r == null ? double.NaN : 20 * Math.Log10(r.PeakValue / r.CalRef);
            // 0 dB 标尺 = 档案的实测参考幅值，那是单阵元全矩阵 TFM 采的：按单阵元回放参考孔应在 0 dB 附近。
            // 「立即应用」把发法切到了档案考过的 CTFM：同一个孔每次发射几个阵元相加，TFM 峰值比单阵元的实测参考高（模拟 4 个一组、间隔 2 约 +4 dB）
            int tc = f.setup.TxCount, ts = f.setup.TxStep;
            f.setup.TxCount = f.setup.TxStep = 1;
            fr = f.frames;
            f.Changed();
            r = await WeldFrame(f, "tfm", fr);
            double self = r == null ? double.NaN : 20 * Math.Log10(r.PeakValue / r.CalRef);
            Check(r != null && r.CalRef == cp.Amplitude && Math.Abs(self) < 1.5 && f.stateBar.Readout.StartsWith("峰值（实测参考孔） "), "应用后按单阵元回放参考孔：0 dB 标尺是档案的实测参考幅值，峰值在 0 dB 附近：" + self.ToString("F2") + " dB / " + f.stateBar.Readout);
            Check(tc > 1 && ctfm > self + 1, "按档案考过的 CTFM（一组 " + tc + " 个、间隔 " + ts + "）回放同一个孔：比单阵元高 " + (ctfm - self).ToString("F2") + " dB");
            f.setup.TxCount = tc; f.setup.TxStep = ts;
            fr = f.frames;
            f.Changed();
            r = await WeldFrame(f, "tfm", fr);
            Check(!f.drawer.Messages.Items.Any(m => m.Text.StartsWith("外推")), "参考孔在验证域里：没有外推消息：" + string.Join(" | ", f.drawer.Messages.Items.Select(m => m.Text)));
            fr = f.frames;
            Set("直径", "1");                                       // 比实测过的最小孔（Φ2 留出孔）还小：照算，琥珀外推
            r = await WeldFrame(f, "tfm", fr);
            Check(r != null && f.drawer.Messages.Items.Any(m => m.Text.StartsWith("外推") && m.Text.Contains("最小孔径")) && f.calChip.Text.Contains("外推"), "改小孔径：外推告警（照算）：" + f.calChip.Text);
            double peak = r == null ? 0 : r.PeakValue;
            string proj = Path.Combine(tmp, "向导标定" + WeldSetup.Ext);
            f.file = proj;
            Check(f.SaveProject(false), "保存绑着向导档案的工程");
            f.NewProject("plate");
            fr = f.frames;
            Check(f.OpenFile(proj) == null && f.setup.Cal != null && f.setup.Cal.Sha256 == cp.Sha256, "重新打开：工程自己带着档案快照");
            r = await WeldFrame(f, "tfm", fr);
            Check(r != null && Math.Abs(r.PeakValue / peak - 1) < 1e-6, "保存重开一致：峰值 " + (r == null ? 0 : r.PeakValue) + " / " + peak);

            // 导入文件夹：同一批文件、同样的顺序、同一个适配器 → 同样的结论
            f.OpenCalibWizard(false);
            w = f.Wizard;
            await Run(files, false);
            double herr2 = UndtJson.Num(UndtJson.Arr(UndtJson.Get(w.Doc, "scope_evidence"), "results")[0], "error_db");
            Check(UndtJson.Str(UndtJson.Get(w.Doc, "identity"), "status") == "validated" && Math.Abs(herr2 - herr) < 0.1 && w.LConn.Text.StartsWith("导入文件夹"),
                "导入文件夹模式：和直连采集同一个结论（盲孔 " + herr2.ToString("F2") + " / " + herr.ToString("F2") + " dB）");
            // #14 文件头没记增益：开关关着拒收（默认值不冒充实际增益）；打开后按操作记录填，数字增益就是填的那个
            string bare = Path.Combine(tmp, "无增益头"), src = Path.Combine(w.S.Dir, w.S.Acqs.First(a => a.Group == "lin-0").Files[0]);
            Directory.CreateDirectory(bare);
            string bareNpy = Path.Combine(bare, "frame.npy");
            File.Copy(src, bareNpy, true);
            File.WriteAllLines(Path.ChangeExtension(bareNpy, ".txt"), File.ReadAllLines(Path.ChangeExtension(src, ".txt")).Where(l => !l.StartsWith("gain_")));
            w.PickFiles = what => new[] { bareNpy };
            Check(!await w.Do(w.CheckLinearity) && w.LastError.Contains("文件头没记增益") && w.LastError.Contains("按记录填增益"), "#14 文件头没记增益、开关关着：拒收并说清怎么办：" + w.LastError.Split('\n')[0]);
            w.logGain.Flip();
            w.digitalGain.Text = "3"; w.digitalGain.Commit();
            await Step(w.CheckLinearity, "按记录填增益导入");
            string lin0 = Path.ChangeExtension(Path.Combine(w.S.Dir, w.S.Acqs.First(a => a.Group == "lin-0").Files[0]), ".txt");
            Check(File.ReadAllLines(lin0).Contains("gain_digital_db=3"), "#14 打开「按记录填增益」：数字增益按填的 3 dB 记");
            string dir2 = w.S.Dir;
            w.Close();
            await Task.Delay(300);
            Check(f.Wizard == null && System.Diagnostics.Process.GetProcessesByName("TpacGrab").Length == 0, "向导关掉后没有残留的 TpacGrab 进程");
            Check(ManGroups().Contains("lin-0"), "没求解就关向导：清单留在数据目录里，引用这次导入的组：" + string.Join(",", ManGroups()));
            foreach (string d in new[] { dir1, dir2 }) if (Directory.Exists(d)) Directory.Delete(d, true);

            // 窄屏 1366×768 的向导；#1 读回明确不符就不算连上；#2 连接前预检改 25 MHz、连上后受控切 25 MHz；#3 采集中途关向导：先取消（关发射）再关，不留进程
            Fit(f, 1366, 768);
            Application.DoEvents();
            f.OpenCalibWizard(false);
            w = f.Wizard;
            w.Source.Selected = 1;
            w.MockChecks = new System.Collections.Generic.Dictionary<string, object> { { "tgc_off", "mismatch" } };
            Check(!await w.Do(w.Connect) && !w.Connected && w.LTgc.State == 3 && w.LastError.Contains("读回和设置不符") && w.LastError.Contains("TGC"),
                "#1 读回 TGC 明确不符：红灯、不算连上、不许采：" + w.LastError.Split('\n')[0]);
            Check(!await w.Do(w.CheckLinearity) && w.LastError.Contains("先在第 ① 步连接"), "#1 没连上（读回不符）不能采");
            w.MockChecks = new System.Collections.Generic.Dictionary<string, object> { { "averaging_off", "unsupported" } };
            w.Source.Selected = 0; w.Source.Selected = 1;           // 换一下来源：断开重连
            w.tgtT.Text = "300"; w.tgtT.Commit(); w.holdDepth.Text = "50"; w.holdDepth.Commit();   // 留出孔 50 → 底面 300 mm：一个窗 50 MHz 装不下、25 MHz 装得下
            w.roi0.Text = "40"; w.roi0.Commit(); w.roi1.Text = "80"; w.roi1.Commit();
            Check(w.rate.Selected == 0, "测试前提：50 MHz");
            await Step(w.Connect, "连接（预检）");
            Check(w.Connected && w.rate.Selected == 1 && w.LAvg.State == 2 && w.LTgc.State == 1, "#2 连接前预检：最深的窗 50 MHz 装不下 → 先改 25 MHz；#1 设备不能读回的项橙灯、照样能连：" + w.LAvg.Text);
            Check(w.LayoutCheck() == null, "1366×768 向导第 ① 步排版：" + w.LayoutCheck());
            await Step(w.SwitchRate, "受控切 25 MHz");
            Check(w.Connected && w.rate.Selected == 1 && !w.RateButton.Visible && w.LTgc.State == 1, "#2 已连接时受控切 25 MHz：停发射、重新配置、读回核对后照样连着");
            w.Go(1);
            for (int t = 0; t < 100 && w.Busy; t++) await Task.Delay(30);
            Check(w.LayoutCheck() == null, "1366×768 向导第 ② 步排版：" + w.LayoutCheck());
            Shot(w, Path.Combine(bin, "ui_calib_narrow.png"));
            w.Go(2);
            for (int t = 0; t < 100 && w.Busy; t++) await Task.Delay(30);
            // #13 侧壁太近（直径 4 mm：侧壁距 2 mm，16 阵元的阵列大半伸出端面）：底面、孔都不拦、照样采，门至少留一个脉冲；
            // 侧壁波进门、伸出端面的收发对求解时逐对去掉（CurrentUse 是剩下的占比；2026-11-30 用户：128 阵元在 F13-380 上采、仿真要全部阵元）
            w.Batch.Selected = 1;
            w.tgtSide.Text = "4"; w.tgtSide.Commit();
            for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);   // 改了尺寸自动重新对准：等它做完
            double pulse = 1 / (w.S.Bw * w.S.F0);
            Check(await w.Do(w.GrabTargetBackwall) && w.S.Count("tgt-bw") == 1 && w.CurrentGate[1] - w.CurrentGate[0] >= 1.5e-6 + pulse - 1e-9,
                "#13 底面侧壁距 2 mm：不拦、照样采，门至少留一个脉冲：" + w.Status.Text);
            w.holdDia.Text = "2"; w.holdDia.Commit();
            w.Go(3);
            for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
            int hold0 = w.S.Count("hold");
            Check(await w.Do(w.GrabHoldout) && w.S.Count("hold") == hold0 + 1 && w.CurrentUse < 0.3 && w.CurrentGate[1] - w.CurrentGate[0] >= 1.5e-6 + pulse - 1e-9,
                "#13 留出孔侧壁距 2 mm：不拦、照样采，求解时只用剩下 " + w.CurrentUse.ToString("P0") + " 的收发对：" + w.Status.Text + " " + w.LastError);
            w.Go(2);
            w.tgtSide.Text = "80"; w.tgtSide.Commit();
            for (int t = 0; t < 400 && w.Busy; t++) await Task.Delay(30);
            w.bgFrames.Value = 400;                                 // 一组 400 帧：够关窗时还在采
            Task<bool> longGrab = w.Do(w.GrabBackground);
            for (int t = 0; t < 100 && !w.Busy; t++) await Task.Delay(20);
            await Task.Delay(400);
            var closing = System.Diagnostics.Stopwatch.StartNew();
            w.Close();
            Check(f.Wizard == w, "#3 采集中途关：不硬关，先取消");
            await longGrab;
            for (int t = 0; t < 200 && f.Wizard != null; t++) await Task.Delay(50);
            await Task.Delay(300);
            Check(f.Wizard == null && closing.ElapsedMilliseconds < 8000 && System.Diagnostics.Process.GetProcessesByName("TpacGrab").Length == 0 && w.S.Count("bg") == 0,
                "#3 采集中途关向导：取消在采的组（不登记）、" + closing.ElapsedMilliseconds + " ms 内关掉，没有残留的 TpacGrab 进程");
            if (Directory.Exists(w.S.Dir)) Directory.Delete(w.S.Dir, true);
            Fit(f, 1440, 860);
            f.UnbindCalibration();
        }
        finally
        {
            if (f.Wizard != null) f.Wizard.Close();
            Directory.Delete(tmp, true);
        }
    }
}
