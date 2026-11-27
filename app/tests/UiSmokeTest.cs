// 界面冒烟测试：起始画面（新建三种工件 / 打开工程，ui_start.png）→ 仿真工作台。工作台实调 bin\undt.dll（ui_weld_*.png）；
// 没有 dll 就只用假结果核对帧序号状态机。截图只截程序自己的窗口（窗口放在屏幕外）。
//   build.bat test UiSmokeTest Sim UI Controls
using System;
using System.Drawing;
using System.Drawing.Imaging;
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

    // UNDT_UI_SCALE=1.5 时工作台按 150% 缩放的 1920×1080 屏的大小（看高 DPI 布局；这台电脑的屏只有 1024×768）。
    // Form.Size 会被夹到屏幕大小，所以放开 MaximumSize（窗口消息里的最大尺寸跟着它）再直接 SetWindowPos
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    static void Fit(Form f)
    {
        if (!scaled) return;
        f.MaximumSize = new Size(Theme.Px(1280), Theme.Px(720));
        SetWindowPos(f.Handle, IntPtr.Zero, 0, 0, Theme.Px(1280), Theme.Px(720), 0x2 | 0x4 | 0x10);   // NOMOVE | NOZORDER | NOACTIVATE
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);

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

        // 起始画面：三张同样大的新建卡片；打开坏文件红字写原因、不关窗；打开旧 .utweld、点卡片都给出工程
        string legacy = Path.Combine(root, "app", "tests", "data", "weld_legacy.utweld");
        var sf = new StartForm { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, 40), ShowInTaskbar = false };
        sf.Shown += async (s, e) =>
        {
            await Task.Delay(500);
            Shot(sf, Path.Combine(bin, "ui_start.png"));
            Check(sf.cards.Length == 3 && sf.cards.All(c => c.Visible && c.Size == sf.cards[0].Size) && sf.cards.Select(c => c.Text).SequenceEqual(WeldSetup.PieceNames), "起始画面：平板试块、对接焊缝、圆柱锻件三张同样大的卡片");
            Check(sf.cards.All(c => sf.ClientRectangle.Contains(sf.RectangleToClient(c.RectangleToScreen(c.ClientRectangle)))), "卡片都在窗口里");
            string bad = Path.Combine(Path.GetTempPath(), "undt_bad_" + Guid.NewGuid().ToString("N") + ".undt");
            File.WriteAllText(bad, "乱写的");
            sf.Open(bad);
            File.Delete(bad);
            Check(sf.Setup == null && sf.Visible && sf.error.Text.Contains("不是 UNDT 工程文件"), "打开坏文件：红字写原因、留在起始画面：" + sf.error.Text);
            Shot(sf, Path.Combine(bin, "ui_start_error.png"));
            sf.Open(legacy);
        };
        Application.Run(sf);
        Check(sf.Setup != null && sf.File == legacy && sf.Setup.X == -35 && sf.Setup.Piece == "weld", "起始画面打开旧 .utweld");
        foreach (string key in WeldSetup.PieceKeys)
        {
            var pick = new StartForm();
            pick.Choose(key);
            Check(pick.Setup != null && pick.Setup.Piece == key && pick.File == null && UndtJson.Write(pick.Setup) == UndtJson.Write(WeldSetup.New(key)), "起始画面新建" + key);
        }

        // 仿真工作台：bin\undt.dll 在就实算；不在也打开页面，用假结果核对帧序号状态机
        string undt = UndtEngine.Check();
        if (undt != null) Console.WriteLine("SKIP 焊缝页实算：" + undt + "（只用假结果测帧序号）");
        var wf = new WeldForm { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, 20), ShowInTaskbar = false }; Fit(wf);
        wf.Shown += async (s, e) =>
        {
            try
            {
                if (undt == null) await RunWeld(wf, bin);
                else
                {
                    wf.tabs.Selected = 1;   // 探头页：主波型、临界角、采样率灰字
                    await Task.Delay(400);
                    Check(wf.view.EmptyText == undt && wf.status.Text == undt && wf.critNote.Text.Contains("第二临界角"), "没有 dll：焊缝页写原因、只看几何：" + wf.status.Text);
                    Shot(wf, Path.Combine(bin, "ui_weld_nodll.png"));
                    wf.tabs.Selected = 2;
                }
                await WeldFrames(wf);
                await WeldGridFake(wf, bin);
                if (undt == null) await WeldGridLive(wf, bin);
                await WeldPieces(wf, bin, undt == null);
                WeldProject(wf, legacy);
            }
            catch (Exception ex) { Console.WriteLine("FAILED: " + ex.Message + "\n" + ex.StackTrace); fails++; }
            wf.Close();
        };
        Application.Run(wf);
        Console.WriteLine(fails == 0 ? "UI SMOKE TEST PASSED" : fails + " FAILED");
        return fails == 0 ? 0 : 1;
    }

    // 工作台顶栏「新建 / 打开 / 保存」：新建换工件并改窗口标题；保存成 .undt 再打开一样；打开坏文件不动当前工程；旧 .utweld 能打开
    static void WeldProject(WeldForm f, string legacy)
    {
        Check(f.newButton.Visible && All<RButton>(f).Any(b => b.Visible && b.Text == "打开") && All<RButton>(f).Any(b => b.Visible && b.Text == "保存"), "顶栏有新建 / 打开 / 保存");
        f.NewProject("plate");
        Check(f.setup.Piece == "plate" && f.file == null && f.Text == "UNDT Sim · 未命名 · 平板试块", "新建平板试块：" + f.Text);
        string path = Path.Combine(Path.GetTempPath(), "undt_sim_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        try
        {
            f.setup.T = 30;
            f.file = path;
            f.SaveProject(false);
            Check(File.Exists(path) && f.Text == "UNDT Sim · " + Path.GetFileNameWithoutExtension(path), "保存 .undt：" + f.Text);
            f.NewProject("forging");
            Check(f.OpenFile(path) == null && f.setup.Piece == "plate" && f.setup.T == 30 && f.file == path, "打开刚存的 .undt 一样");
            File.WriteAllText(path, "{\"Elements\": 0}");
            string why = f.OpenFile(path);
            Check(why != null && why.Contains("阵元数") && f.setup.T == 30, "打开坏工程：给原因、当前工程不动：" + why);
        }
        finally { File.Delete(path); }
        Check(f.OpenFile(legacy) == null && f.setup.X == -35 && f.Text == "UNDT Sim · weld_legacy", "工作台打开旧 .utweld：" + f.Text);
    }

    static System.Collections.Generic.IEnumerable<T> All<T>(Control c) where T : Control
    {
        foreach (Control k in c.Controls)
        {
            if (k is T) yield return (T)k;
            foreach (T x in All<T>(k)) yield return x;
        }
    }

    /// <summary>等焊缝页收到模式为 mode 的新一帧（frames 超过 after）且内核空下来；第一次要算参考孔。</summary>
    static async Task<UndtResult> WeldFrame(WeldForm f, string mode, int after)
    {
        for (int t = 0; t < 600; t++)
        {
            if (f.frames > after && f.result != null && f.result.Mode == mode && !f.engine.Busy) return f.result;
            await Task.Delay(100);
        }
        Check(false, "焊缝页没等到 " + mode + " 的结果：" + f.status.Text);
        return null;
    }

    // 焊缝页：首帧 S 扫（Y = 220 截面：未熔合 + 气孔，固定增益相对参考孔）→ 拖十字光标（不重算、一帧以内、A 扫光标跟着）→ 拖楔块撞焊趾
    // → → 键换截面（气孔出去）→ 缺陷输入框聚焦（洋红）→ TFM / 多视图 / 声场 → 纵波 → 双击放大。截图 ui_weld_*.png
    static async Task RunWeld(WeldForm f, string bin)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        UndtResult r = await WeldFrame(f, "sscan", 0);
        if (r == null) return;
        Console.WriteLine("焊缝页首帧（参考孔 + S 扫）共 " + sw.ElapsedMilliseconds + " ms，" + f.fsNote.Text);
        Check(r.FlawsInSection.SequenceEqual(new[] { "#1 未熔合", "#4 气孔" }) && f.view.InSection.SequenceEqual(new[] { 0, 3 }), "Y = 220 截面：未熔合 + 气孔（内核判的），实际 " + string.Join(",", r.FlawsInSection));
        Check(f.fsNote.Text.StartsWith("采样率 ") && f.fsNote.Text.Contains("MHz"), "探头页灰字写实际采样率：" + f.fsNote.Text);
        Check(f.refs.Count == 1 && f.viewCard.Info.StartsWith("峰值 +"), "固定增益：峰值相对 Φ2 参考孔（未熔合比它强）：" + f.viewCard.Info);
        Check(r.AscanRf != null && f.ascanCard.Title == "A 扫 60°" && f.ascanCard.Info.StartsWith("深度 "), "下面是 60° 的 A 扫：" + f.ascanCard.Title + " · " + f.ascanCard.Info);
        Check(!double.IsNaN(f.view.CursorX) && Math.Abs(f.view.CursorX - r.PeakX * 1e3) < 1e-6, "十字光标先放在峰值上");
        Control head = f.modeSeg.Parent;   // 截面成像标题栏：成像模式、包络 / 射频、增益、范围、导出都在、没被卡片右边裁掉
        Check(head != null && head.Parent == f.viewCard && head.Controls.Cast<Control>().Count(control => control.Visible) == 6 && !f.viewButton.Visible && f.modeSeg.Visible && f.gainSeg.Visible && head.Right <= f.viewCard.Width,
            "截面成像标题栏的切换都在：" + (head == null ? "没有" : head.Controls.Count + " 个，右边 " + head.Right + " / 卡片 " + f.viewCard.Width));
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_sscan.png"));

        int fr = f.frames;
        double t0 = f.ascan.CursorTime;
        var c = new PointF((float)f.view.CursorX, (float)f.view.CursorZ);
        var d = System.Diagnostics.Stopwatch.StartNew();
        f.view.DragForTest(c, new PointF(c.X - 3, c.Y + 4), 10);
        double per = d.Elapsed.TotalMilliseconds / 10;
        Console.WriteLine("焊缝页拖十字光标：每步 " + per.ToString("F1") + " ms");
        Check(per < 16, "拖光标每步要在一帧（16 ms）以内：" + per.ToString("F1") + " ms");
        Check(Math.Abs(f.ascan.CursorTime - t0) > 0.1 && f.frames == fr && !f.engine.Busy, "拖光标：A 扫时间光标跟着动、不发给引擎");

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

        f.tabs.Selected = 2;
        f.flawBoxes[0].Focus();
        await Task.Delay(200);
        Check(f.hot == WeldForm.HotFlaw && f.view.HotFlaw == 0, "缺陷输入框有焦点：截面、三维里洋红标出 #1");
        Shot(f, Path.Combine(bin, "ui_weld_hot.png"));
        f.ActiveControl = null;

        // 改参数接着算，状态栏不留旧提示
        fr = f.frames;
        f.Changed();
        r = await WeldFrame(f, "sscan", fr);
        Check(r != null && f.status.Text == "", "改参数后接着算：" + f.status.Text);

        foreach (var m in new[] { Tuple.Create(1, "tfm"), Tuple.Create(2, "multiview_tfm"), Tuple.Create(3, "beam_field") })
        {
            fr = f.frames;
            sw.Restart();
            f.modeSeg.Selected = m.Item1;
            r = await WeldFrame(f, m.Item2, fr);
            Console.WriteLine("焊缝页切到 " + m.Item2 + "：" + sw.ElapsedMilliseconds + " ms（最后一帧 " + (r != null ? r.RoundMs.ToString("F0") : "?") + " ms）");
            Check(f.viewButton.Visible == (m.Item1 == 2), "模态菜单仅在多视图显示");
            if (m.Item1 == 2) await WeldViewMenu(f);
            await Task.Delay(300);
            Shot(f, Path.Combine(bin, "ui_weld_" + m.Item2 + ".png"));
        }
        Check(r != null && !f.dispSeg.Visible && !f.gainSeg.Visible && f.viewCard.Info.StartsWith("峰值深度"), "声场：没有包络 / 射频、增益切换，读数是峰值深度");

        // 纵波：探头页切「主波型」，入射点、临界角说明跟着变（36° 楔角对纵波是法向超临界，照样能算）
        fr = f.frames;
        f.modeSeg.Selected = 0;
        f.tabs.Selected = 1;
        f.waveSeg.Selected = 1;
        r = await WeldFrame(f, "sscan", fr);
        Check(r != null && Math.Abs(r.RayExitX * 1e3 - f.setup.ExitX(f.setup.Angle, f.setup.X)) < 1e-6 && f.critNote.Text.Contains("纵波法向超临界"), "纵波 S 扫：入射点按纵波声速，临界角说明：" + f.critNote.Text);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_lwave.png"));
        fr = f.frames;
        f.waveSeg.Selected = 0;
        f.tabs.Selected = 2;
        r = await WeldFrame(f, "sscan", fr);

        f.ToggleMax(0);
        await Task.Delay(400);
        Check(f.maxed == 0, "双击截面成像放大");
        Shot(f, Path.Combine(bin, "ui_weld_max.png"));
        f.ToggleMax(0);
    }

    static async Task WeldViewMenu(WeldForm f)
    {
        string mode = "multiview_tfm";
        Check(f.viewButton.Parent.Right <= f.viewCard.Width, "多视图菜单和标题栏工具均在卡片内");
        var menu = f.viewButton.ContextMenuStrip;
        ToolStripMenuItem Item(ToolStrip owner, string name) { return owner.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == name); }
        var fusion = Item(menu, "参与融合");
        var mixed = Item(menu, "半跨与转换");
        var single = Item(mixed.DropDown, "T-TL");
        string key = f.setup.ReferenceKey(mode);
        var reference = f.refs[key];
        int frame = f.frames;
        single.PerformClick();
        var result = await WeldFrame(f, mode, frame);
        Check(single.Checked && f.viewButton.Text.StartsWith("T-TL") && result != null && result.FmcMs == 0, "单看转换视图、复用 FMC");
        Item(fusion.DropDown, "全部 21 视图").PerformClick();
        Check(f.viewButton.Text.Contains("全 21") && !single.Checked, "全部视图预设恢复融合");
        Item(fusion.DropDown, "默认横波 (4)").PerformClick();
        f.viewButton.PerformClick();
        fusion.ShowDropDown();
        var check = Item(fusion.DropDown, "T-TL");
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
        Item(menu, "多视图融合").PerformClick();
        result = await WeldFrame(f, mode, frame);
        Check(!single.Checked && Item(menu, "多视图融合").Checked && f.setup.FusionViews == saved && saved == WeldSetup.CornerT, "切回原勾选集合");
        Check(result != null && result.FmcMs == 0 && ReferenceEquals(reference, f.refs[key]), "模态重绘沿用原参考孔");
        frame = f.frames;
        f.setup.AllModes = false;
        f.Changed();
        await WeldFrame(f, mode, frame);
        Check(!f.setup.AllModes && f.status.Text.Contains("纯单波型"), "异波型视图提示，保留用户的正演设置");
        f.setup.AllModes = true;
        f.Changed();
    }

    // 帧序号状态机（审查 P0-03），用假结果直接喂 ShowResult、不经过内核：旧序号的帧丢掉；当前序号的帧图像、峰值、截面内缺陷一起换；
    // 改了参数马上标过期（图灰、光标不给读数、截面内缺陷改回按几何估）；取消的帧不动画面；当前帧失败撤下旧读数。
    static async Task WeldFrames(WeldForm f)
    {
        for (int t = 0; t < 600 && f.engine.Busy; t++) await Task.Delay(50);   // 实算的帧都回来了，后面不会再有内核的帧插进来
        Func<UndtResult> fake = () => new UndtResult
        {
            Ok = true, Mode = "sscan", Kind = "envelope", Y = f.setup.Y / 1e3, T = f.setup.T / 1e3, NX = 3, NZ = 2, X0 = -0.01, DX = 0.25e-3, Z0 = 0.25e-3, DZ = 0.25e-3,
            MaxAbs = 2, PeakX = -0.01, PeakZ = 0.5e-3, PeakValue = 2, Image = new float[] { 1, 2, 0.5f, 1, 1, 1 }, InSection = new[] { 1 }, FlawsInSection = new[] { f.setup.Flaws[1].Id }, Fs = 25e6, RoundMs = 12,
        };
        f.MarkStale();
        int n = f.seq, fr = f.frames;
        UndtResult was = f.result;
        f.ShowResult(n - 1, fake(), null, null);
        Check(f.frames == fr && f.result == was && f.stale, "旧序号的帧要丢掉");
        UndtResult good = fake();
        f.ShowResult(n, good, null, null);
        Check(f.frames == fr + 1 && f.result == good && !f.stale && !f.view.Stale && !f.ascan.Stale && f.viewCard.Info.StartsWith("峰值") && f.view.InSection == good.InSection && f.view.InSectionAt(1) && !f.view.InSectionAt(0),
            "当前序号的帧：图像、峰值、截面内缺陷（内核判的 #2）一起换：" + f.viewCard.Info);
        f.view.CursorX = -10; f.view.CursorZ = 0.5;
        Check(f.view.Readout.Contains("dB"), "当前帧：光标有读数：" + f.view.Readout);
        f.MarkStale();
        Check(f.stale && f.view.Stale && f.ascan.Stale && f.view.InSection == null && !f.view.Readout.Contains("dB") && f.seq == n + 1, "改了参数：马上标过期、光标不给读数、截面内缺陷按几何估：" + f.view.Readout);
        f.ShowResult(f.seq, new UndtResult { Cancelled = true, Error = "已取消" }, null, null);
        Check(f.result == good && f.stale, "被取消的帧不动画面");
        f.ShowResult(f.seq, UndtResult.Fail("内核出错了"), null, null);
        Check(f.result == null && f.viewCard.Info == "" && f.ascanCard.Info == "" && f.view.EmptyText == "内核出错了" && !f.view.Stale, "当前帧失败：撤下旧图和读数：" + f.viewCard.Info);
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

    static double MemMb() { var p = System.Diagnostics.Process.GetCurrentProcess(); p.Refresh(); return p.PeakWorkingSet64 / 1048576.0; }

    // 小图墙（假分图，不经过内核，有没有 dll 都跑）：多视图切「21 视图」三维收起、成像卡片左右分栏；单击勾选 / 取消立即在内存里合（帧数不变、不发内核），
    // 菜单和读数跟着；双击单看并撤回双击第一下的勾选；全选 / 全不选（一个都不选时大图空、标题写明）；切回单图三维回来
    static async Task WeldGridFake(WeldForm f, string bin)
    {
        f.setup.FusionMask = 0; f.setup.SingleView = -1;   // 前面菜单测试留下的是端角 6 方向
        f.tabs.Selected = 2;
        f.modeSeg.Selected = 2;
        f.layoutSeg.Selected = 1;
        for (int t = 0; t < 600 && f.engine.Busy; t++) await Task.Delay(50);   // 有 dll 时那一帧先回来
        await Task.Delay(200);
        Check(f.GridOn && !f.sceneCard.Visible && f.grid.Visible && f.allButton.Visible && f.layoutSeg.Visible, "21 视图：三维收起、小图墙和全选出来");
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
        var sw = System.Diagnostics.Stopwatch.StartNew();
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
        Check(f.noFusion && f.result.PeakValue == 0 && f.viewCard.Info.Contains("一个视图都没选") && f.viewButton.Text.StartsWith("融合 (0)") && f.allButton.Text == "全选", "全不选：大图空着、标题写明：" + f.viewCard.Info);
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_grid_none.png"));
        f.grid.ClickForTest(3, 1);
        Check(!f.noFusion && f.setup.FusionViews == 1u << 3 && f.frames == fr, "全不选后再点一张：只有它");
        f.grid.ClickForTest(3, 1);
        f.grid.ClickForTest(6, 1);   // 回到一个都不选再点 T-T
        f.allButton.PerformClick();  // 全选
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_grid_fake.png"));
        f.setup.FusionMask = 0;
        f.layoutSeg.Selected = 0;
        await Task.Delay(300);
        Check(!f.GridOn && f.sceneCard.Visible && !f.grid.Visible && !f.allButton.Visible, "切回单图：三维回来、小图墙收起");
        f.modeSeg.Selected = 0;
        for (int t = 0; t < 600 && f.engine.Busy; t++) await Task.Delay(50);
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
        Check(r.Views != null && r.Views.Length == 21 && r.FmcMs == 0 && f.grid.Count == 21, "切 21 视图：内核另返 21 张分图、FMC 命中缓存：" + r.FmcMs + " ms");
        Console.WriteLine("16 阵元小图墙单帧 " + r.RoundMs.ToString("F0") + " ms（内核 " + r.TotalMs.ToString("F0") + " ms）；进程峰值内存 " + MemMb().ToString("F0") + " MB");
        fr = f.frames;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        f.grid.ClickForTest(9, 1);
        double ms = sw.Elapsed.TotalMilliseconds;
        Console.WriteLine("小图墙单击后内存里重合融合图并重画 " + ms.ToString("F1") + " ms（" + r.NX + " × " + r.NZ + " × 21）");
        Check(f.frames == fr && !f.engine.Busy && Same(f.result.Image, Max(f.result, WeldSetup.CornerT)), "实算分图：单击不发内核，融合图 = 勾选的分图逐像素取大");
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

    static bool Shows(WeldForm f, string label) { Application.DoEvents(); return All<Label>(f).Any(l => l.Visible && l.Text == label); }

    // 工件类型、平底孔、接触式、楔块外形、自定义成像范围（有 dll 时实算，否则只看几何和设置页）。截图 ui_weld_plate / forging / contact / contact_grid / wedge / area.png
    static async Task WeldPieces(WeldForm f, string bin, bool live)
    {
        Func<string, Task<UndtResult>> frame = async mode => live ? await WeldFrame(f, mode, f.frames) : null;
        f.tabs.Selected = 0;
        await Task.Delay(100);
        int fr = f.frames;
        f.pieceSeg.Selected = 0;   // 平板试块
        await Task.Delay(300);
        Check(f.setup.Piece == "plate" && !Shows(f, "坡口半角") && Shows(f, "宽") && Shows(f, "厚 T") && f.setup.Flaws.Count == 1, "平板：没有坡口参数、开放宽 / 长 / 厚");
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
        f.pieceSeg.Selected = 2;   // 圆柱锻件
        await Task.Delay(300);
        Check(f.setup.IsForging && Shows(f, "外径 D") && Shows(f, "高度 T") && f.setup.Y == 0 && f.setup.X == 0 && f.view.InSectionAt(0), "锻件：外径、高度，探头在圆心、平底孔在截面里");
        Check(!f.setup.HasWedge && f.setup.WaveIn == "L" && f.setup.D == 150, "锻件默认 Ø150、接触式纵波");
        f.modeSeg.Selected = 1;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        r = live ? await WeldFrame(f, "tfm", fr) : null;
        if (live)
        {
            Console.WriteLine("锻件 Ø150 × 400 接触式 TFM 单帧 " + (r != null ? r.RoundMs.ToString("F0") : "?") + " ms（等到 " + sw.ElapsedMilliseconds + " ms，含参考孔）；进程峰值内存 " + MemMb().ToString("F0") + " MB");
            Check(r != null && r.NX == 151 && r.NZ == 400 && r.FlawsInSection.Contains("#1 平底孔"), "锻件 151 × 400、平底孔在截面里");
        }
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_forging.png"));
        f.tabs.Selected = 2;
        f.AddFlaw(Array.IndexOf(WeldFlaw.Kinds, "fbh"));
        await Task.Delay(200);
        Check(f.setup.Flaws.Last().Type == "fbh" && Shows(f, "直径") && Shows(f, "倾角") && Shows(f, "中心 y"), "新增平底孔：直径、倾角、中心 y");
        f.modeSeg.Selected = 0;

        // 接触式
        fr = f.frames;
        f.pieceSeg.Selected = 1;
        await Task.Delay(300);
        f.tabs.Selected = 1;
        await Task.Delay(100);
        f.wedgeSeg.Selected = 1;
        await Task.Delay(300);
        Check(!f.setup.HasWedge && f.setup.A0 == -45 && f.setup.A1 == 45 && f.setup.Angle == 0 && !Shows(f, "倾角") && !Shows(f, "外形") && !Shows(f, "高度") && f.critNote == null, "接触式：楔块参数收起、扇扫 −45° ~ 45°、A 扫 0°");
        f.tabs.Selected = 0;
        await Task.Delay(100);
        Check(!Shows(f, "楔块混响"), "接触式没有楔块混响");
        f.tabs.Selected = 1;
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

        // 楔块外形
        f.wedgeSeg.Selected = 0;
        await Task.Delay(300);
        Check(f.setup.HasWedge && f.setup.A0 == 35 && Shows(f, "外形") && Shows(f, "端距"), "换回有楔块：外形、端距回来，扇扫 35° ~ 75°");
        f.shapeSeg.Selected = 2;
        await Task.Delay(200);
        Check(f.setup.WedgeShape == 2 && f.setup.WedgeAt(f.setup.X).Length == 6, "前斜梯形");
        Shot(f, Path.Combine(bin, "ui_weld_wedge.png"));
        f.shapeSeg.Selected = 0;

        // 自定义成像范围
        fr = f.frames;
        f.tabs.Selected = 0;
        await Task.Delay(100);
        Check(f.gridBoxes.All(b => !b.Parent.Enabled) && f.gridBoxes[1].Value == 50, "自动适配时成像范围灰着、显示自动值");
        f.autoSeg.Selected = 0;
        await Task.Delay(300);
        Check(!f.setup.AutoGrid && f.gridBoxes.All(b => b.Parent.Enabled) && f.setup.GridX1 == 50, "关掉自动：从自动值开始改");
        foreach (var kv in new[] { Tuple.Create(0, "-50"), Tuple.Create(1, "30"), Tuple.Create(3, "19"), Tuple.Create(4, "0.2") }) { f.gridBoxes[kv.Item1].Text = kv.Item2; f.gridBoxes[kv.Item1].Commit(); }
        Check(f.setup.GridX0 == -50 && f.setup.GridX1 == 30 && f.setup.GridZ1 == 19 && f.setup.GridStep == 0.2 && f.paramNote.Text == "", "自定义成像范围：" + f.paramNote.Text);
        if (live)
        {
            r = await WeldFrame(f, "sscan", fr);
            Check(r != null && Math.Abs(r.X0 + 0.05) < 1e-9 && r.NX == 401 && Math.Abs(r.DX - 0.2e-3) < 1e-12, "内核网格就是自定义的范围：" + (r != null ? r.X0 + " " + r.NX : ""));
        }
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_area.png"));
        f.autoSeg.Selected = 1;
        await Task.Delay(300);
        Check(f.setup.AutoGrid && f.gridBoxes[0].Value == -80, "打开自动适配：回到自动范围");
    }

    static void Shot(Form f, string path)
    {
        Application.DoEvents();
        Scene3D.SaveWindow(f, path);   // 只截自己的窗口，不抓屏幕
        Console.WriteLine("截图 " + path);
    }
}
