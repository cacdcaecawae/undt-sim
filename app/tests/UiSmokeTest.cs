// 界面冒烟测试：双击先到窗口里的启动页（WeldForm.Launch：没带文件 / 打不开 → 启动页，命令行打开工程 → 工作台）→ 新建空白 / 示例 → 工作台实调 bin\undt.dll；
// 色标拖柄、发收 / 动态范围框滚轮、最近工程、未保存提示（保存 / 不保存 / 取消）；
// 没有 dll 就只用假结果核对帧序号状态机。覆盖：模型树（节点、摘要、状态点 ✓ ● ⚠ ○、右键 / ＋ / Delete 增删缺陷、洋红高亮）、下拉、实时 / 手动（F5、500 ms 自动转手动）、
// 小图墙、底部抽屉（A 扫只在 S 扫 / 剖线和图像逐点一致 / 原始 FMC 换阵元对、互易 / 消息跳节点 / 日志、收起展开）、TFM 不画 S 扫声线、
// 侧栏手动收起（模型树图标条、属性面板，点节点展开）、最小化和缩到极小不崩、文件 ▾ 新建三种工件、局部成像范围（探头在范围外照样看得见、拖得动）、窄屏 1366×768、旧 .utweld。
// 截图只截程序自己的窗口（窗口放在屏幕外），在 bin\ui_weld_*.png：1440×860 常规屏、1366×768 窄屏、21 视图小图墙、圆柱锻件、抽屉收起 / 展开等。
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

        WeldForm.RecentPath = Path.Combine(Path.GetTempPath(), "undt_recent_" + Guid.NewGuid().ToString("N") + ".txt");   // 最近工程写临时文件，不碰真实的 %LocalAppData%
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
                int fr0 = await WeldStart(wf, bin, legacy, undt == null);
                if (undt == null) await RunWeld(wf, bin, fr0);
                else
                {
                    wf.tree.Select(Probe, -1);
                    await Task.Delay(400);
                    Check(wf.view.EmptyText == undt && wf.stateBar.State.Contains(undt) && wf.backendLabel.Text == "无引擎" && wf.drawer.Messages.Items.Any(m => m.Text.Contains(undt))
                        && wf.drawer.Messages.Items.Any(m => m.Text.Contains("第二临界角")), "没有 dll：状态条、消息写原因，只看几何：" + wf.stateBar.State);
                    Shot(wf, Path.Combine(bin, "ui_weld_nodll.png"));
                }
                await WeldTree(wf, bin, undt == null);
                await WeldManual(wf, bin, undt == null);
                await WeldFrames(wf);
                await WeldGridFake(wf, bin);
                if (undt == null) await WeldGridLive(wf, bin);
                await WeldDrawer(wf, bin, undt == null);
                await WeldFold(wf, bin, undt == null);
                await WeldMinimize(wf);
                await WeldPieces(wf, bin, undt == null);
                await WeldNarrow(wf, bin);
                await WeldProject(wf, legacy);
            }
            catch (Exception ex) { Console.WriteLine("FAILED: " + ex.Message + "\n" + ex.StackTrace); fails++; }
            wf.SavePrompt = q => DialogResult.No;
            wf.Close();
        };
        Application.Run(wf);
        File.Delete(WeldForm.RecentPath);
        Console.WriteLine(fails == 0 ? "UI SMOKE TEST PASSED" : fails + " FAILED");
        return fails == 0 ? 0 : 1;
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

    // 无参启动：窗口里先是启动页（不发内核）—— 新建空白三张卡片、打开工程…、最近工程（命令行打开过的旧 .utweld）、两个示例；最近工程里的文件不在了：温和提示、从列表去掉。
    // 新建空白对接焊缝 → 工作台，0 个缺陷、照常出图、右边有色标；再从「文件 ▾ → 示例工程」载入 4 个缺陷的焊缝（后面的测试都在它上面）。截图 ui_weld_start / blank.png
    static async Task<int> WeldStart(WeldForm f, string bin, string legacy, bool live)
    {
        await Task.Delay(300);
        StartView sv = f.startView;
        Check(f.onStart && sv.Visible && !f.cols.Visible && !f.drawer.Visible && f.Text == "UNDT Sim" && f.frames == 0 && !f.engine.Busy && f.engine.Computed == 0, "无参启动：停在启动页，不发内核");
        Check(sv.Items.Count(i => i.Kind == StartView.NewKind) == 3 && sv.Items.Count(i => i.Kind == StartView.ExampleKind) == 2 && sv.Items.Count(i => i.Kind == StartView.OpenKind) == 1
            && sv.Items.Any(i => i.Kind == StartView.RecentKind && string.Equals(i.Arg, Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase)), "启动页：新建三张卡片、打开工程…、最近工程（命令行打开过的旧 .utweld）、两个示例");
        Check(sv.Overlap() == null, "启动页排版：" + sv.Overlap());
        Shot(f, Path.Combine(bin, "ui_weld_start.png"));
        string gone = Path.Combine(Path.GetTempPath(), "undt_gone_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        WeldForm.Remember(gone, true);
        f.ShowStart();
        sv.ClickForTest(StartView.RecentKind, gone);
        await Task.Delay(200);
        Check(f.onStart && sv.Note.Contains("找不到") && !sv.Items.Any(i => i.Arg == gone) && !WeldForm.RecentFiles().Contains(gone), "最近工程的文件不在了：还在启动页，提示一句、从列表去掉：" + sv.Note);
        var sw = Stopwatch.StartNew();
        sv.ClickForTest(StartView.NewKind, "weld");
        await Task.Delay(300);
        Check(!f.onStart && f.cols.Visible && !sv.Visible && f.setup.Piece == "weld" && f.setup.Flaws.Count == 0 && f.tree.Rows.Count == 5 && f.tree.Rows[2].Text == "缺陷 (0)"
            && f.propText == "属性 · 工件" && f.Text == "UNDT Sim · 未命名 · 对接焊缝" && !f.modified, "新建空白对接焊缝：进工作台，0 个缺陷，选中工件：" + f.Text + " / " + f.propText);
        Check(!f.narrow && !f.tree.Compact && f.drawer.Open && f.show3d && !f.viewSplit.Panel2Collapsed, "1440×860 是常规布局：模型树展开、三维开着、抽屉展开");
        if (live)
        {
            UndtResult r = await WeldFrame(f, "sscan", 0);
            Console.WriteLine("空白焊缝首帧（参考孔 + S 扫）共 " + sw.ElapsedMilliseconds + " ms，状态条「" + f.stateBar.State + "」");
            Check(r != null && r.FlawsInSection.Length == 0 && r.PeakValue > 0 && f.view.BarScale[0] == -60 && f.view.BarScale[1] >= 24, "空白焊缝照常出图（底面回波、散斑），右边色标 −60 ~ +24 dB 以上");
        }
        Tidy(f, "空白焊缝");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_blank.png"));
        int fr = f.frames;
        f.FileItem(StartView.ExampleNames[0]).PerformClick();
        Check(f.setup.Flaws.Count == 4 && f.tree.Flaw == 0 && f.propText == "属性 · #1 未熔合" && f.stateBar.Note == "示例：对接焊缝", "文件 ▾ → 示例工程：4 个缺陷的对接焊缝，选中 #1：" + f.stateBar.Note);
        return fr;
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

    /// <summary>布局自查：模型树的名字没被截断、属性页左右不挤、结果区工具条两组不重叠也不出界。</summary>
    static void Tidy(WeldForm f, string where)
    {
        Application.DoEvents();
        string clip = f.tree.Clipped(), lap = f.page.Overlap();
        ToolRow bar = f.resultBar;
        Check(clip == null, where + "：模型树的名字被截断：" + clip);
        Check(lap == null, where + "：属性页这一行挤到一起或出界：" + lap);
        Label cut = All<Label>(f.page).FirstOrDefault(l => !l.AutoSize && l.Text.Length > 0 && TextRenderer.MeasureText(l.Text, l.Font).Width > l.Width);
        Check(cut == null, where + "：属性页上的字放不下（单位列）：" + (cut != null ? cut.Text : ""));
        Check(bar.LeftGroup.Right <= bar.RightGroup.Left && bar.RightGroup.Right <= bar.Width, where + "：结果区工具条重叠或出界：左组到 " + bar.LeftGroup.Right + "，右组 " + bar.RightGroup.Left + " ~ " + bar.RightGroup.Right + " / " + bar.Width);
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
        Check(f.backendLabel.Text == (f.engine.Backend.StartsWith("CUDA") ? "GPU" : "CPU"), "顶栏后端：" + f.backendLabel.Text + "（" + f.engine.Backend + "）");
        Check(r.AscanRf != null && f.drawer.Title == "A 扫 60°" && f.drawer.ReadoutText.StartsWith("深度 ") && f.drawer.ReadoutText.Contains(" µs") && f.drawer.ReadoutText.Contains("幅值 "),
            "抽屉里是 60° 的 A 扫，读数深度 · 时刻 · 幅值：" + f.drawer.Title + " · " + f.drawer.ReadoutText);
        Check(!double.IsNaN(f.view.CursorX) && Math.Abs(f.view.CursorX - r.PeakX * 1e3) < 1e-6, "十字光标先放在峰值上");
        Check(f.modeSeg.Visible && f.dispSeg.Visible && f.gainSeg.Visible && !f.viewButton.Visible && !f.layoutSeg.Visible && !f.allButton.Visible && !f.modeSeg.Folded,
            "结果区工具条：成像模式、包络 / 射频、增益在，多视图那几样藏着");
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
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_lwave.png"));
        fr = f.frames;
        f.waveSeg.Selected = 0;
        r = await WeldFrame(f, "sscan", fr);

        f.ToggleMax(0);
        await Task.Delay(400);
        Check(f.maxed == 0 && f.cols.Panel1Collapsed && f.inner.Panel1Collapsed && f.viewSplit.Panel2Collapsed && f.drawer.Visible, "双击截面成像放大：模型树、属性面板、三维收起，抽屉留着");
        Shot(f, Path.Combine(bin, "ui_weld_max.png"));
        f.ToggleMax(0);
        Check(f.maxed < 0 && !f.cols.Panel1Collapsed && !f.inner.Panel1Collapsed && !f.viewSplit.Panel2Collapsed, "再双击还原");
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
        Check(f.viewButton.Parent == f.resultBar.LeftGroup && f.resultBar.LeftGroup.Right <= f.resultBar.RightGroup.Left, "融合选择在结果区工具条里、不和右边那组重叠");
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
        Check(t.Rows[0].Summary == "对接焊缝 · 碳钢" && t.Rows[1].Summary == "16 阵元 · 切角 36°" && t.Rows[3].Summary == "裂纹" && t.Rows[7].Summary == "散斑 中" && t.Rows[8].Summary == "自动",
            "节点尾部灰色摘要：" + string.Join(" | ", t.Rows.Select(r => r.Summary)));
        Check(t.Rows.All(r => r.State == ModelTree.Ok), "参数都合理、结果最新：全是 ✓");
        // 点节点：属性页换成那一阶段，洋红换成探头
        t.ClickForTest(Probe, -1);
        await Task.Delay(100);
        Check(t.Stage == Probe && f.propText == "属性 · 探头" && f.hot == WeldForm.HotProbe && f.view.HotWedge && Shows(f, "阵元数") && Shows(f, "倾角")
            && All<Tip>(f.page).Any(x => x.Explain().Contains("第二临界角")) && f.wedgeSeg != null && f.shapeDrop != null && f.wedgeMatDrop != null, "点「探头」：属性页、楔块洋红、倾角 ⓘ 是临界角");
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
        Check(f.setup.Material == 2 && f.materialDrop.Selected == 2 && t.Rows[0].Summary == "对接焊缝 · 粗晶钢" && f.hot == WeldForm.HotPlate && f.view.HotSurface, "材料下拉：粗晶钢，摘要跟着变；选中工件时工件外形洋红");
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
        Check(f.stateBar.State == "手动 · 已过期（按 F5 计算）" && f.calcButton.Enabled && f.calcButton.FillColor == Theme.Accent && f.modified && f.Text.EndsWith(" •") && f.nameLabel.Text.EndsWith(" •"),
            "手动：状态条「已过期（按 F5 计算）」、▶ 计算高亮、工程名带 •：" + f.stateBar.State);
        await Task.Delay(300);
        Check(f.frames == fr && !f.engine.Busy, "手动：没发内核");
        Shot(f, Path.Combine(bin, "ui_weld_manual.png"));
        if (live)
        {
            Check(f.KeyForTest(Keys.F5), "F5 是快捷键");
            UndtResult r = await WeldFrame(f, "sscan", fr);
            Check(r != null && !f.stale && f.tree.Rows.All(x => x.State == ModelTree.Ok) && f.stateBar.State.StartsWith("手动 · ") && f.stateBar.State.EndsWith("最新") && f.calcButton.FillColor != Theme.Accent,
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
        Check(f.GridOn && f.show3d == had3d && f.viewSplit.Panel2Collapsed == !had3d && !f.cols.Panel1Collapsed && !f.inner.Panel1Collapsed && !f.imgSplit.Panel1Collapsed
            && f.grid.Visible && f.allButton.Visible && f.layoutSeg.Visible && f.drawer.Open == !f.narrow, "小图墙：只在结果区里分出小图墙，三维、模型树、属性面板、抽屉都不动");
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
        Check(!f.GridOn && f.imgSplit.Panel1Collapsed && f.viewSplit.Panel2Collapsed == !had3d && !f.allButton.Visible, "切回单图：小图墙收起，三维照旧");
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
        Check(!f.imgSplit.Panel1Collapsed && f.imgSplit.Orientation == Orientation.Horizontal, "宽扁的焊缝截面：小图墙在上、融合大图在下");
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

    // 底部抽屉：默认展开 160 px、A 扫页；日志页有后端信息；消息页列出当前的错误 / 提示 / 说明，点错误跳到模型树对应节点；收起只剩一行（A 扫迷你条），再展开回 160 px
    static async Task WeldDrawer(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        Drawer d = f.drawer;
        Check(d.Open && d.Tab == Drawer.AscanTab && d.Height == Theme.Px(160) && f.ascan.Visible, "抽屉默认展开 160 px、A 扫页");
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
        NumBox front = Box(f, "端距 前");   // 在探头页的框里改回 4（和用户一样走输入框）
        front.Text = "4";
        front.Commit();
        Check(f.setup.WedgeFront == 4 && f.propNote.Text == "", "端距改回 4：提示消失");
        if (live) await WeldFrame(f, "sscan", fr);
        Check(d.Messages.Errors == 0 && d.Messages.Warnings == 0, "都改好：消息里只剩说明");
        // 收起 / 展开
        d.Tab = Drawer.AscanTab;
        d.Open = false;
        Check(!d.Open && d.Height == Drawer.StripH + 1 && !f.ascan.Visible, "收起成一行（A 扫迷你条）");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_drawer_closed.png"));
        d.Open = true;
        Check(d.Open && d.Height == Theme.Px(160) && f.ascan.Visible, "再展开回 160 px");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_drawer_open.png"));
    }

    // 侧栏手动收起：模型树标题行 ‹ 收成 40 px 图标条（› 展开回原宽），属性面板 ‹ 单独收起、点模型树任一节点（包括已选中的）展开；
    // 用户收起的，窄屏切回常规屏时不弹回。截图 ui_weld_fold.png：两栏都收起、多视图小图墙的宽视野
    static async Task WeldFold(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        f.tree.Select(Probe, -1);
        int treeD = f.cols.SplitterDistance;
        f.tree.Fold.PerformClick();
        Check(f.tree.Compact && f.treeFolded && f.cols.SplitterDistance == ModelTree.CompactWidth && !f.tree.Fold.Shrink && !f.narrow, "模型树 ‹：大屏也能收成 40 px 图标条，按钮换成 ›");
        f.propFold.PerformClick();
        Check(f.propsFolded && f.inner.Panel1Collapsed && !f.cols.Panel1Collapsed, "属性面板 ‹：单独收起，模型树图标条还在");
        int fr = f.frames;
        f.modeSeg.Selected = 2;
        f.layoutSeg.Selected = 1;
        if (live)
        {
            UndtResult r = await WeldFrame(f, "multiview_tfm", fr);
            for (int t = 0; t < 50 && (r == null || r.Views == null); t++) { await Task.Delay(100); r = f.result; }
        }
        Tidy(f, "两栏收起的小图墙");
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_fold.png"));
        Fit(f, 1366, 768);
        await Task.Delay(300);
        Fit(f, 1440, 860);
        await Task.Delay(300);
        Check(!f.narrow && f.tree.Compact && f.inner.Panel1Collapsed && f.show3d && f.drawer.Open, "窄屏切回常规屏：用户收起的模型树、属性面板不弹回（三维、抽屉照常还原）");
        PropPage pg = f.page;
        f.tree.ClickForTest(Probe, -1);
        Check(!f.propsFolded && !f.inner.Panel1Collapsed && f.page == pg && f.tree.Stage == Probe, "图标条上点已选中的「探头」：属性面板展开（选中没变，属性页不重建）");
        f.tree.Fold.PerformClick();
        Check(!f.tree.Compact && !f.treeFolded && f.cols.SplitterDistance == treeD && f.tree.Fold.Shrink, "模型树 ›：展开回 " + treeD + " px：" + f.cols.SplitterDistance);
        f.propFold.PerformClick();
        f.tree.ClickForTest(Probe, -1);
        Check(!f.inner.Panel1Collapsed && f.page == pg, "完整的树上点已选中的行：属性面板展开");
        f.layoutSeg.Selected = 0;
        f.modeSeg.Selected = 0;
        await Idle(f);
    }

    // 最小化再还原、缩到极小再放回（实机最小化时 SplitterDistance 抛过 InvalidOperationException）：不出异常，布局还原
    static async Task WeldMinimize(WeldForm f)
    {
        await Idle(f);
        int treeD = f.cols.SplitterDistance, propD = f.inner.SplitterDistance;
        f.WindowState = FormWindowState.Minimized;
        await Task.Delay(300);
        f.WindowState = FormWindowState.Normal;
        await Task.Delay(300);
        Check(!f.narrow && !f.tree.Compact && f.cols.SplitterDistance == treeD && f.inner.SplitterDistance == propD, "最小化再还原：布局照旧：" + f.cols.SplitterDistance + " / " + f.inner.SplitterDistance);
        Size min = f.MinimumSize;
        f.MinimumSize = new Size(1, 1);
        foreach (Size s in new[] { new Size(600, 400), new Size(320, 200), new Size(160, 90), new Size(60, 40) }) { f.Size = s; await Task.Delay(150); }
        f.MinimumSize = min;
        Fit(f, 1440, 860);
        await Task.Delay(400);
        Check(!f.narrow && !f.tree.Compact && f.cols.SplitterDistance == treeD && f.inner.SplitterDistance == propD && f.show3d && f.drawer.Open,
            "缩到极小再放回 1440×860：没有异常，布局还原：" + f.cols.SplitterDistance + " / " + f.inner.SplitterDistance);
    }

    // 文件 ▾ → 新建空白平板、示例工程（圆柱锻件平底孔、对接焊缝）；平底孔、接触式、楔块外形（下拉）、自定义成像范围（有 dll 时实算，否则只看几何和属性页）。
    // 截图 ui_weld_plate / forging / contact / contact_grid / wedge / area.png
    static async Task WeldPieces(WeldForm f, string bin, bool live)
    {
        await Idle(f);
        int fr = f.frames;
        f.FileItem("平板试块").PerformClick();
        await Task.Delay(300);
        Check(f.setup.Piece == "plate" && f.file == null && !f.modified && f.Text == "UNDT Sim · 未命名 · 平板试块" && f.setup.Flaws.Count == 0 && f.tree.Rows.Count == 5 && f.tree.Stage == Piece
            && f.propText == "属性 · 工件" && f.stateBar.Note == "新建平板试块", "文件 ▾ → 新建平板试块：空白（没有缺陷），默认选中工件：" + f.Text + " / " + f.tree.Rows.Count + " 行 / " + f.stateBar.Note);
        f.tree.Select(Piece, -1);
        Check(!Shows(f, "坡口半角") && Shows(f, "宽") && Shows(f, "厚 T") && f.pieceDrop.Selected == 0, "平板：没有坡口参数、开放宽 / 长 / 厚");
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
        f.FileItem(StartView.ExampleNames[1]).PerformClick();   // 示例：Φ3 平底孔 + 气孔
        await Task.Delay(300);
        Check(f.setup.IsForging && f.setup.Y == 0 && f.setup.X == 0 && f.view.InSectionAt(0) && f.Text == "UNDT Sim · 未命名 · 圆柱锻件" && f.tree.Rows[0].Summary == "圆柱锻件 · 碳钢"
            && f.tree.Rows[1].Summary == "16 阵元 · 接触式", "新建圆柱锻件：探头在圆心、平底孔在截面里，接触式");
        Check(!f.setup.HasWedge && f.setup.WaveIn == "L" && f.setup.D == 150, "锻件默认 Ø150、接触式纵波");
        f.tree.Select(Piece, -1);
        Check(Shows(f, "外径 D") && Shows(f, "高度 T"), "锻件：外径、高度");
        f.modeSeg.Selected = 1;
        var sw = Stopwatch.StartNew();
        r = live ? await WeldFrame(f, "tfm", fr) : null;
        if (live)
        {
            Console.WriteLine("锻件 Ø150 × 400 接触式 TFM 单帧 " + (r != null ? r.RoundMs.ToString("F0") : "?") + " ms（等到 " + sw.ElapsedMilliseconds + " ms，含参考孔）；进程峰值内存 " + MemMb().ToString("F0") + " MB");
            Check(r != null && r.NX == 151 && r.NZ == 400 && r.FlawsInSection.Contains("#1 平底孔"), "锻件 151 × 400、平底孔在截面里");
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
        f.FileItem(StartView.ExampleNames[0]).PerformClick();   // 后面窄屏要看缺陷列表：用 4 个缺陷的示例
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
        Check(f.setup.HasWedge && f.setup.A0 == 35 && Shows(f, "外形") && Shows(f, "端距") && f.shapeDrop != null && f.shapeDrop.Count == 4, "换回有楔块：外形（下拉）、端距回来，扇扫 35° ~ 75°");
        Item(f.shapeDrop.Menu(), "前斜梯形").PerformClick();
        await Task.Delay(200);
        Check(f.setup.WedgeShape == 2 && f.setup.WedgeAt(f.setup.X).Length == 6 && f.tree.Rows[1].Summary == "16 阵元 · 前斜 36°", "下拉换楔块外形：前斜梯形，摘要跟着变");
        Shot(f, Path.Combine(bin, "ui_weld_wedge.png"));
        f.shapeDrop.Selected = 0;

        // 自定义成像范围
        fr = f.frames;
        f.tree.Select(Area, -1);
        await Task.Delay(100);
        Check(f.gridBoxes.All(b => !b.Parent.Enabled) && f.gridBoxes[1].Value == 50 && f.hot == WeldForm.HotArea && f.view.HotArea, "自动适配时成像范围灰着、显示自动值；选中时截面外框洋红");
        f.autoSwitch.Flip();
        await Task.Delay(300);
        Check(!f.setup.AutoGrid && f.gridBoxes.All(b => b.Parent.Enabled) && f.setup.GridX1 == 50, "关掉自动：从自动值开始改");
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

    // 窄屏 1366×768：模型树收成 40 px 图标条（点图标切属性页）、三维默认收起（工具条开关一键打开）、抽屉收成 A 扫迷你条、参数行距 24；回到 1440×860 全部还原
    static async Task WeldNarrow(WeldForm f, string bin)
    {
        await Idle(f);
        Fit(f, 1366, 768);
        await Task.Delay(400);
        Check(f.narrow && f.tree.Compact && f.cols.SplitterDistance == ModelTree.CompactWidth && !f.show3d && f.viewSplit.Panel2Collapsed && !f.drawer.Open && f.drawer.Height == Drawer.StripH + 1,
            "1366×768 窄屏：模型树图标条、三维收起、抽屉收成一行");
        f.tree.ClickForTest(Probe, -1);
        Check(f.tree.Stage == Probe && f.propText == "属性 · 探头" && Box(f, "阵元数").Parent.Height == Theme.Px(22), "窄屏点图标切属性页；输入框 22 px 高（行距 24）");
        Tidy(f, "窄屏探头页");
        f.tree.ClickForTest(Flaws, -1);
        Check(f.tree.Stage == Flaws && f.tree.Flaw == -1 && Shows(f, "#2 未焊透"), "窄屏点缺陷图标：缺陷列表页");
        f.modeSeg.Selected = 2;
        f.layoutSeg.Selected = 1;
        await Idle(f);
        Tidy(f, "窄屏小图墙");
        f.layoutSeg.Selected = 0;
        f.modeSeg.Selected = 0;
        await Idle(f);
        await Task.Delay(400);
        Shot(f, Path.Combine(bin, "ui_weld_narrow.png"));
        f.view3dBar.SetOn(0, true);
        Check(f.show3d && !f.viewSplit.Panel2Collapsed, "窄屏：工具条右边一键打开三维");
        await Task.Delay(300);
        Shot(f, Path.Combine(bin, "ui_weld_narrow_3d.png"));
        f.view3dBar.SetOn(0, false);
        Fit(f, 1440, 860);
        await Task.Delay(400);
        Check(!f.narrow && !f.tree.Compact && f.cols.SplitterDistance == Theme.Px(200) && f.show3d && !f.viewSplit.Panel2Collapsed && f.drawer.Open && f.drawer.Height == Theme.Px(160),
            "回到 1440×860：模型树、三维、抽屉都还原");
    }

    // 工作台「文件 ▾」：新建换工件并改窗口标题；保存成 .undt 再打开一样；打开坏文件不动当前工程；旧 .utweld 能打开（#1 停用：○）；打开、保存都记进最近工程。
    // 未保存提示（SavePrompt 代替弹窗）：没改过不问；取消 → 新建 / 打开 / 返回启动页 / 恢复默认 / 关窗都停下；保存但写不进去 → 停下；保存 → 存好再新建；不保存 → 照常回启动页
    static async Task WeldProject(WeldForm f, string legacy)
    {
        Check(f.FileItem("打开…") != null && f.FileItem("保存") != null && f.FileItem("另存为…") != null && f.FileItem("导出截图…") != null && f.FileItem("圆柱锻件") != null
            && f.FileItem(StartView.ExampleNames[1]) != null && f.FileItem("返回启动页") != null
            && f.FileItem("保存").ShortcutKeyDisplayString == "Ctrl+S" && f.FileItem("打开…").ShortcutKeyDisplayString == "Ctrl+O" && f.FileItem("另存为…").ShortcutKeyDisplayString == "Ctrl+Shift+S",
            "文件 ▾：新建（三种）、示例工程、打开、保存、另存为、导出截图、返回启动页，带快捷键");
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
        f.FileItem("平板试块").PerformClick();
        f.KeyForTest(Keys.Control | Keys.O);   // 打开：先问，取消就不弹文件框
        f.FileItem("返回启动页").PerformClick();
        f.FileItem("恢复默认参数").PerformClick();
        f.Close();
        Check(asked == 5 && f.setup.Piece == "weld" && f.setup.T == 21 && f.modified && !f.onStart && f.Visible && !f.IsDisposed && f.Text == title && title.EndsWith(" •"),
            "取消：新建、打开、返回启动页、恢复默认、关窗都停下，留在原工程：问了 " + asked + " 次，" + f.Text);
        answer = DialogResult.Yes;
        f.file = Path.Combine(Path.GetTempPath(), "undt_nodir_" + Guid.NewGuid().ToString("N"), "x" + WeldSetup.Ext);   // 目录不在：写不进去
        f.FileItem("平板试块").PerformClick();
        Check(f.setup.Piece == "weld" && f.modified && f.stateBar.Note.StartsWith("保存失败"), "保存但写不进去：留在原工程，状态条写原因：" + f.stateBar.Note);
        string saved = Path.Combine(Path.GetTempPath(), "undt_prompt_" + Guid.NewGuid().ToString("N") + WeldSetup.Ext);
        f.file = saved;
        try
        {
            f.FileItem("平板试块").PerformClick();
            WeldSetup back;
            Check(f.setup.Piece == "plate" && f.setup.Flaws.Count == 0 && !f.modified && WeldSetup.TryLoad(saved, out back) == null && back.T == 21 && back.Piece == "weld",
                "保存：先存好（板厚 21 的焊缝）再新建空白平板");
        }
        finally { File.Delete(saved); }
        answer = DialogResult.No;
        int before = asked;
        modify("厚 T");
        f.FileItem("返回启动页").PerformClick();
        Check(asked == before + 1 && f.onStart && f.startView.Visible && !f.cols.Visible && f.Text == "UNDT Sim" && f.ConfirmSave() && asked == before + 1, "不保存：照常回到启动页；在启动页关窗、换工程都不再问");
        f.startView.ClickForTest(StartView.ExampleKind, "weld");
        await Task.Delay(300);
        Check(!f.onStart && f.cols.Visible && f.setup.Flaws.Count == 4 && f.Text == "UNDT Sim · 未命名 · 对接焊缝", "启动页点示例：回到工作台，4 个缺陷的焊缝：" + f.Text);
        f.SavePrompt = q => DialogResult.No;
    }

    static void Shot(Form f, string path)
    {
        Application.DoEvents();
        Scene3D.SaveWindow(f, path);   // 只截自己的窗口，不抓屏幕
        Console.WriteLine("截图 " + path);
    }
}
