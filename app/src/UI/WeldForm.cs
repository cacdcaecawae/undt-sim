// 仿真工作台（外壳）：菜单行 + 功能区 | 左栏（模型树在上、属性面板在下）| 图形区（三维、截面、底部面板 A 扫 / 剖线 / 原始 FMC / 消息 / 日志）| 最下面一整行状态条。
// 图形区两种布局，分隔条都能拖：「三维在上」（上面整宽三维，下面截面 | 底部面板）、「并排」（上面截面 | 三维，下面整宽底部面板）；自动按截面形状挑（宽扁的焊缝、平板三维在上，高瘦的锻件并排）。
// 新建 / 打开以后先只有三维（铺满图形区，不发内核），第一次 ▶ 计算 / F5 才出截面和底部面板，之后改参数实时重算。用的哪种布局、各分隔条的位置存在 %LocalAppData%\UndtSim\layout.txt。
// 双击 UndtSim.exe（Program.cs）先到同一窗口里的两步启动页（StartView：首页新建 / 打开 / 最近工程，第 2 步选工件），选好以后进工作台。
// 按区域拆在几个文件里，是同一个类：几块共用一套参数、帧序号和结果，拆成几个类只会多出互相传话的接口。
//   WeldForm.cs          外壳：菜单行、功能区（Ribbon）、左栏、布局记忆、窄屏、键盘、工程文件、帧序号闭环
//   WeldForm.Tree.cs     模型树的行（摘要、状态点）、缺陷新增 / 复制 / 启用关闭 / 删除；消息（参数诊断，点一条跳到节点）
//   WeldForm.Props.cs    属性面板：模型树选中节点的参数页
//   WeldForm.Results.cs  图形区：两种布局怎么排（ArrangeGraphics）、截面 / 小图墙、融合、读数、状态条、A 扫联动
//   WeldForm.Scene.cs    三维场景和洋红高亮
// 闭环：改参数 / 拖楔块 / 方向键 → 帧序号 +1、画面马上标灰（过期），三维、截面几何马上跟着变 → 后台线程算最新一帧（正在算的旧帧被取消，界面线程不等）
//       → 只收当前序号的帧：截面图、峰值、A 扫、三维截面贴图一起换；当前帧失败就撤下旧读数。拖十字光标、A 扫光标只在界面这边动（读数联动），不重算。
// 实时 / 手动：默认实时；实时下最近 3 帧（完整帧）中位数 > 500 ms 自动转手动（状态条橙字说一次）。手动时改参数只标过期（模型树 ●），F5 / ▶ 计算才算；
//       拖楔块不管哪种模式都照算（上一帧慢时拖动中用纯单波型预览，松手补完整帧），手感不因参数多变差。
// 固定增益：0 dB = 探头局部坐标里 60° 声线上聚焦深度处 Φ2 横通孔的峰值（每种成像模式第一次用到时算一次，像仪器只标定一次）；也可按每帧最大值归一。
//          电子噪声的绝对 rms 也按这个参考孔的 FMC 峰值定（SPEC §7），开底面、放强缺陷时噪底不变。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    partial class WeldForm : Form
    {
        internal string file;   // 当前工程文件（.undt；打开的旧 .utweld 也记在这里，保存时另存为 .undt）；null = 新建未保存
        internal WeldSetup setup = new WeldSetup();
        internal readonly UndtEngine engine = new UndtEngine();
        internal readonly ModelTree tree = new ModelTree { Dock = DockStyle.Fill };
        internal readonly Drawer drawer = new Drawer();      // 底部面板（放在图形区哪儿由 ArrangeGraphics 定）
        internal readonly AScanView ascan;                   // 底部面板里那个 A 扫
        internal readonly Segmented calcSeg = new Segmented("实时", "手动");
        internal readonly RibbonButton calcButton = new RibbonButton { Text = "计算 F5", Icon = Icons.Play };
        internal ContextMenuStrip fileMenu, layoutMenu, calMenu, toolMenu, backendMenu;
        internal RButton[] menuButtons;                      // 菜单行：文件 / 视图 / 标定 / 工具 ▾
        internal RButton backendButton;                      // 功能区「计算」组里的「GPU ▾ / CPU ▾」
        internal RButton calChip;                            // 菜单行右边的标定胶囊（绑了档案才显示）
        internal Ribbon ribbon;
        internal RibbonButton[] stageButtons;                // 功能区「模型」组：工件 / 探头 / 缺陷 ▾ / 环境 / 成像范围（选中的节点浅蓝）
        internal RibbonButton view3dButton, panelButton, layoutButton;   // 功能区「视图」组：三维开关、底部面板开关、布局 ▾
        internal RibbonButton areaButton;                                // 功能区「视图 → 成像区」：截面图只看成像区（开关）
        internal RibbonButton sectionButton;                             // 功能区「输出 → 截面图」：还没算时没有截面，灰着
        ContextMenuStrip popped;                             // 功能区按钮现建的菜单（下一个弹出来时释放）
        Color chipDot = Theme.Green;
        readonly ToolTip toolTip = new ToolTip { InitialDelay = 300 };
        string backendTip;
        internal SoftSplit cols, leftSplit;                  // 左栏 | 图形区；左栏里模型树 / 属性面板（上下）
        internal UndtResult result;                          // 正在显示的结果
        internal int frames;                                 // 收到过几帧（测试用）
        internal int seq;                                    // 帧序号：参数 / 位置每变一次 +1，后台只回写当前序号的帧
        internal bool stale;                                 // 正在显示的结果过期了（画灰）
        internal readonly Dictionary<string, UndtResult> refs = new Dictionary<string, UndtResult>();   // 固定增益的 0 dB、电子噪声的基准：参考键 → 参考孔结果
        bool started, previewed, shownPreview, laidOut;      // previewed：拖动中发过纯单波型预览帧，松手要按用户设置补一帧；shownPreview：正在显示的是预览帧
        double lastMs;                                       // 上一帧（完整帧）的耗时：超过 50 ms 时拖动中用纯单波型预览
        string engineError, loggedBackend, computeError;     // undt.dll 不能用的原因；已写进日志的后端；当前帧内核报的错
        internal string refError;                            // 当前帧的参考孔没算成（固定增益退回按本帧归一、电子噪声没加）：状态条橙字、消息里写原因
        internal string launchError;                         // 命令行给的工程打不开的原因（照常开模板，显示出来后写进状态条、消息、日志）
        internal string fsText;                              // 实际采样率「采样率 25 MHz（自动）」：探头页 ⓘ 和消息里的说明
        internal Problem problem;                            // 当前参数的问题（null = 没问题）：属性面板底部红字、模型树 ⚠、不发内核
        internal bool manual, narrow, modified;              // 手动计算；窄屏布局；改过没存（标题栏 •）
        bool autoManual, autoOff;                            // 手动是帧太慢自动转的；自动转过以后用户又切回实时，这个工程不再自动切
        readonly List<double> recent = new List<double>();   // 实时模式下最近 3 帧（完整帧）的耗时
        internal const double SlowMs = 500;                  // 中位数超过它自动转手动（64 阵元小图墙暖帧 ~0.36–0.4 s 不该被切走）
        readonly bool[] dirtyStage = new bool[5];            // 改过、还没算的节点（手动模式下模型树标 ●）
        readonly HashSet<WeldFlaw> dirtyFlaws = new HashSet<WeldFlaw>();
        string notice = "";                                  // 状态条上的一条提示（打开 / 保存 / 导出的结果、自动转手动、启动时打不开的文件）；用户再改参数时清掉
        Color noticeColor = Theme.Muted;
        int noticeLevel = -1;                                // MessageList.Info / Warning / Failure；提示以上也进消息抽屉
        internal bool treeFolded;                            // 用户把左栏收成了 40 px 图标条（‹ / 视图 ▾）
        readonly Timer keyTimer = new Timer { Interval = 250 };   // 方向键：停下 0.25 s 再重算（几何马上跟着变）
        internal readonly StartView startView = new StartView { Dock = DockStyle.Fill, Visible = false };
        internal bool onStart;                               // 正在启动页（工作台藏着，不发内核）
        internal Control topBar;                             // 菜单行 + 功能区
        // 布局：layoutPref 0 自动（按截面形状）、1 并排（截面 | 三维，底部面板在下面一整行）、2 三维在上（截面 | 底部面板在下面一排）
        internal int layoutPref;
        internal bool autoStack;                             // 自动时用「三维在上」：截面宽扁（焊缝、平板）；高瘦的（锻件）并排
        internal bool fresh = true;                          // 新建 / 打开以后还没点过计算：只有三维铺满（不出截面、不发内核）；第一次 ▶ 计算 / F5 才出
        bool drawerPinned;                                   // 还没算时用户自己打开了底部面板（消息、日志）：照样显示
        bool panelOpen = true;                               // 常规屏上底部面板展开着（窄屏自动收起不算，存布局时存这个）
        internal double stackTop = .6, stackLeft = .5, sideTop = .72, sideLeft = .62;   // 两种布局各自的分隔条位置（比例；拖了就记，存进布局文件）
        internal bool Stacked { get { return layoutPref == 2 || layoutPref == 0 && autoStack; } }   // 现在是「三维在上」
        int leftW, treeH;                                    // 左栏宽、模型树高（px）
        const int LeftW0 = 272, TreeH0 = 288;                // 默认值（逻辑 px，按 DPI 放大）；「恢复默认布局」回到它
        /// <summary>未保存提示（测试换成不弹窗的，返回 Yes / No / Cancel）；null = 圆角对话框。显式初值：只有测试赋值，不写 CS0649。</summary>
        internal Func<string, DialogResult> SavePrompt = null;

        public WeldForm(WeldSetup initial = null, string path = null)
        {
            if (initial != null) setup = initial;
            file = path;
            ascan = drawer.Ascan;
            Text = Caption();
            Font = Theme.Body;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;   // 1366×768 或 125% 缩放的屏幕放不下默认尺寸
            Size = new Size(Math.Min(Theme.Px(1440), wa.Width), Math.Min(Theme.Px(860), wa.Height));
            MinimumSize = new Size(Math.Min(Theme.Px(1024), wa.Width), Math.Min(Theme.Px(600), wa.Height));
            Ios.Caption(this);
            ResizeBegin += (s, e) => Ios.Smooth(this, true);
            ResizeEnd += (s, e) => Ios.Smooth(this, false);

            topBar = Toolbar();
            leftSplit = Split(Orientation.Horizontal);
            leftSplit.FixedPanel = FixedPanel.Panel1;   // 拉高窗口时模型树高度不变，多出来的给属性页
            leftSplit.DragMin = Theme.Px(120);
            leftSplit.DragMin2 = Theme.Px(160);
            leftSplit.Panel1.BackColor = Theme.Back;
            leftSplit.Panel1.Controls.Add(tree);
            leftSplit.Panel2.Controls.Add(PropsPanel());
            leftSplit.Dragged += () => treeH = leftSplit.SplitterDistance;
            cols = Split();
            cols.FixedPanel = FixedPanel.Panel1;   // 拉大窗口时左栏宽度不变，多出来的给图形区
            cols.DragMin = Theme.Px(256);   // 属性页按 256 宽排过（成对数值框、单位列），再窄就挤
            cols.DragMin2 = Theme.Px(400);
            cols.Panel1.BackColor = Theme.Back;
            cols.Panel1.Controls.Add(leftSplit);
            cols.Panel2.Controls.Add(GraphicsArea());
            cols.Dragged += () => { if (!tree.Compact) leftW = cols.SplitterDistance; };
            stateBar.Height = Theme.Px(26);
            stateBar.BackColor = Theme.Back;
            Controls.Add(cols);      // 停靠按加入的倒序排：顶栏、状态条先占满整宽，左栏 | 图形区填剩下的
            Controls.Add(stateBar);
            Controls.Add(topBar);
            Controls.Add(startView); // 启动页时上面三块都藏起来，它占满整个窗口
            LoadLayout();
            autoStack = WideSection(setup);

            WireTree();
            WireResults();
            drawer.OpenChanged += () => { if (!narrow) panelOpen = drawer.Open; ArrangeGraphics(); };
            drawer.Messages.Picked += m => { if (m.Stage >= 0) tree.Select(m.Stage, m.Flaw); };
            startView.Picked += (kind, arg) => BeginInvoke((Action)(() =>   // 下一轮消息再换：不在启动页自己的鼠标事件里把它藏起来
            {
                if (kind == StartView.PieceKind) NewProject(arg, startView.Examples.On);
                else if (kind == StartView.OpenKind) OpenProject();
                else OpenPath(arg);
            }));
            keyTimer.Tick += (s, e) => { keyTimer.Stop(); Changed(); };
            FormClosed += (s, e) => { keyTimer.Stop(); SaveLayout(); engine.Dispose(); };
            Disposed += (s, e) => { if (popped != null) popped.Dispose(); };
            Resize += (s, e) => CheckNarrow();
            Shown += (s, e) =>
            {
                AppendLog("三维渲染：" + scene.Backend);
                if (launchError != null) AppendLog(launchError);
                if (onStart) ShowStart(launchError, launchError != null); else EnterWorkbench();
            };
            FrameProbe();
            view.Setup = setup;
            ApplyMode();
            RefreshTree();
            SelectDefault();
            BuildScene();
            UpdateState();
        }

        /// <summary>双击 UndtSim.exe（窗口最大化，还原是 1440×860 居中）：先到启动页首页（新建工程 / 打开 / 最近工程，还不发内核）；
        /// 命令行给了工程文件（.undt / 旧 .utweld）直接打开进工作台，打不开就停在启动页、底下写原因。</summary>
        internal static WeldForm Launch(string path)
        {
            WeldSetup s = null;
            string why = string.IsNullOrEmpty(path) ? null : WeldSetup.TryLoad(path, out s);
            var f = new WeldForm(why == null ? s : null, why == null ? path : null) { WindowState = FormWindowState.Maximized };
            if (why != null) f.launchError = "打不开 " + Path.GetFileName(path) + "：" + why;
            f.onStart = s == null;
            if (f.onStart) f.Text = "UNDT Sim";
            else Remember(path, true);
            return f;
        }

        /// <summary>到启动页（启动、「文件 ▾ → 返回启动页」到首页；「文件 ▾ → 新建工程…」choose = true 到第 2 步选工件）：藏起工作台，最近工程重读一遍；
        /// note：首页底下一行提示（warn = 橙字）。</summary>
        internal void ShowStart(string note = null, bool warn = false, bool choose = false)
        {
            onStart = true;
            startView.Set(RecentFiles(), note, warn, choose);
            Ios.Relayout(this, () => { topBar.Visible = cols.Visible = stateBar.Visible = false; startView.Visible = true; });
            Text = "UNDT Sim";
            startView.Focus();
        }

        /// <summary>「文件 ▾ → 返回启动页」：先问未保存的修改。</summary>
        internal void BackToStart() { if (ConfirmSave()) ShowStart(); }

        /// <summary>启动页 → 工作台：第一次进来按真实尺寸排分栏（启动页上工作台藏着，尺寸不对）、起内核（还没算：新建 / 打开的工程等 ▶ 计算）。</summary>
        void EnterWorkbench()
        {
            onStart = false;
            Ios.Relayout(this, () => { startView.Visible = false; topBar.Visible = cols.Visible = stateBar.Visible = true; });
            if (!laidOut)
            {
                cols.Panel1MinSize = ModelTree.CompactWidth;
                leftSplit.SetDistance(treeH);
                laidOut = true;
                narrow = IsNarrow;
                if (narrow) { drawer.Open = false; ShowProps(); }   // 窄屏：底部面板收成标签条，行距 24
                ArrangeGraphics();
            }
            SyncTitle();
            FrameProbe();
            scene.Home();
            if (!started) Start();
        }

        // ---------------- 布局 ----------------

        static SoftSplit Split(Orientation o = Orientation.Vertical)
        {
            return new SoftSplit { Dock = DockStyle.Fill, Orientation = o, SplitterWidth = Theme.Px(5), BackColor = Theme.Panel, Margin = Padding.Empty };
        }

        // 顶部两行：菜单行（浅灰 30 px：文件 / 视图 / 标定 / 工具 ▾ …… 标定胶囊）+ 功能区（白：工程 | 模型 | 计算 | 成像 | 色窗 | 视图 | 输出）。
        // 不写「UNDT Sim」和工程名：系统标题栏已经是「UNDT Sim · 工程名 •」。原来结果区自己那一行工具条并进了功能区（成像、色窗两组）
        Control Toolbar()
        {
            var menus = new TableLayoutPanel { Dock = DockStyle.Top, Height = Theme.Px(30), ColumnCount = 6, RowCount = 1, Padding = new Padding(Theme.Px(4), 0, Theme.Px(10), 0), BackColor = Theme.Back, Margin = Padding.Empty };
            for (int k = 0; k < 6; k++) menus.ColumnStyles.Add(k == 4 ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
            menus.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            menuButtons = new[]
            {
                MenuButton("文件", fileMenu = FileMenu()), MenuButton("视图", layoutMenu = LayoutMenu()),
                MenuButton("标定", calMenu = CalMenu()), MenuButton("工具", toolMenu = ToolMenu()),
            };
            // 标定胶囊：绑了档案才显示（没绑不占位），「已验证 · L-L · 0 dB」/「研究用 · 外推」/「未验证 · L-LL」，点开看详情
            calChip = new RButton { Font = Theme.Small, FillColor = Theme.Back, TextColor = Theme.Text, AutoSize = true, Anchor = AnchorStyles.Right, Margin = Padding.Empty, Visible = false, AccessibleName = "标定状态" };
            calChip.Icon = (g, r, c, on) => { float d = Theme.Px(7); using (var b = new SolidBrush(chipDot)) g.FillEllipse(b, r.X + (r.Width - d) / 2, r.Y + (r.Height - d) / 2, d, d); };
            calChip.Click += (s, e) => ShowCalibration();
            toolTip.SetToolTip(calChip, "真机标定档案：点开看详情、验证域和盲测对照，也可以解除");
            for (int k = 0; k < menuButtons.Length; k++) menus.Controls.Add(menuButtons[k], k, 0);
            menus.Controls.Add(calChip, 5, 0);
            ribbon = new Ribbon { Dock = DockStyle.Top };
            BuildRibbon();
            var bar = new Panel { Dock = DockStyle.Top, Height = menus.Height + ribbon.Height, BackColor = Theme.Panel };
            bar.Controls.Add(ribbon);
            bar.Controls.Add(menus);
            return bar;
        }

        /// <summary>菜单行上一个菜单按钮「文本 ▾」：点开在按钮下面、左边对齐。</summary>
        RButton MenuButton(string text, ContextMenuStrip m)
        {
            var b = new RButton { Text = text + " ▾", FillColor = Theme.Back, TextColor = Theme.Text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(2), 0) };
            b.Click += (s, e) => m.Show(b, new Point(0, b.Height + Theme.Px(2)));
            Disposed += (s, e) => m.Dispose();
            return b;
        }

        /// <summary>最近一次功能区按钮弹出的菜单（测试点里面的项）。</summary>
        internal ContextMenuStrip Popped { get { return popped; } }

        /// <summary>功能区按钮现建的菜单（缺陷 ▾、布局 ▾、最近 ▾）：弹在按钮下面；上一个这样的菜单先释放。</summary>
        void Pop(Control under, ContextMenuStrip m)
        {
            if (popped != null) popped.Dispose();
            popped = m;
            m.Show(under, new Point(0, under.Height + Theme.Px(2)));
        }

        // 功能区七组（放不下时按 模型 → 输出 → 工程 → 视图 的顺序收成「组名 ▾」；计算、成像、色窗一直展开）：
        //   工程 [新建][打开] 保存 / 另存为 / 最近 ▾ | 模型 [工件][探头][缺陷 ▾][环境][成像范围] | 计算 [▶ 计算 F5] [实时 | 手动] / 后端 GPU ▾
        //   成像 [S 扫 | TFM | 多视图 | 声场] / [包络 | 射频] 或 [单图 | 小图墙] 融合 ⌄ 全选 | 色窗 [固定 | 归一] / 动态范围 [40] dB | 视图 [三维][底部面板][布局 ▾] | 输出 [截图][截面图]
        void BuildRibbon()
        {
            Func<string, IconBar.IconPainter, Action, bool, RibbonButton> B = (text, icon, act, small) =>
            {
                var b = new RibbonButton { Text = text, Icon = icon, Small = small };
                if (act != null) b.Click += (s, e) => act();
                return b;
            };
            Func<string, Label> lbl = t => new Label { Text = t, AutoSize = true, ForeColor = Theme.Muted, BackColor = Theme.Panel, Margin = Padding.Empty };
            Func<Control[], Control[][]> col = row => new[] { row };

            RibbonButton recent = B("最近", null, null, true);
            recent.Arrow = true;
            recent.Click += (s, e) => Pop(recent, RecentMenu());
            Ribbon.Group project = ribbon.Add("工程", Icons.Folder, ProjectMenu,
                col(new Control[] { B("新建", Icons.NewDoc, NewFromMenu, false), B("打开", Icons.Folder, OpenProject, false) }),
                new[] { new Control[] { B("保存", Icons.Save, () => SaveProject(false), true) }, new Control[] { B("另存为", Icons.SaveAs, () => SaveProject(true), true) }, new Control[] { recent } });

            IconBar.IconPainter[] stageIcons = { Icons.Block, Icons.Probe, Icons.Defect, Icons.Env, Icons.Area };
            stageButtons = new RibbonButton[stageIcons.Length];
            for (int k = 0; k < stageButtons.Length; k++) { int st = k; stageButtons[k] = B(ModelTree.Names[k], stageIcons[k], () => PickStage(st), false); }
            stageButtons[WeldSetup.StageFlaws].Arrow = true;
            toolTip.SetToolTip(stageButtons[WeldSetup.StageFlaws], "新增缺陷");
            Ribbon.Group model = ribbon.Add("模型", Icons.Probe, ModelMenu, col(stageButtons));

            calcSeg.Changed += i => SetManual(i == 1, null);
            calcButton.Click += (s, e) => ComputeNow();
            toolTip.SetToolTip(calcButton, "按当前参数算一帧（F5）");
            toolTip.SetToolTip(calcSeg, "实时：改参数立刻算；手动：改参数只标过期，F5 才算");
            backendButton = new RButton { Text = "自动 ▾", FillColor = Theme.Fill, TextColor = Theme.Text, AutoSize = true, Margin = Padding.Empty, AccessibleName = "计算后端" };
            backendMenu = BackendMenu();
            backendButton.Click += (s, e) => { SyncBackendMenu(backendMenu); backendMenu.Show(backendButton, new Point(0, backendButton.Height + Theme.Px(2))); };
            Disposed += (s, e) => backendMenu.Dispose();
            ribbon.Add("计算", null, null, col(new Control[] { calcButton }), new[] { new Control[] { calcSeg }, new Control[] { lbl("后端"), backendButton } });

            ContextMenuStrip viewMenu = ViewMenu();
            viewButton.Click += (s, e) => viewMenu.Show(viewButton, new Point(0, viewButton.Height + Theme.Px(2)));
            viewButton.ContextMenuStrip = viewMenu;
            Disposed += (s, e) => viewMenu.Dispose();
            ribbon.Add("成像", null, null, new[] { new Control[] { modeSeg }, new Control[] { dispSeg, layoutSeg, viewButton, allButton } });

            var rangeField = new Field(rangeBox) { Width = Theme.Px(44), AccessibleName = "动态范围" };
            toolTip.SetToolTip(rangeBox, "动态范围（滚轮 ±2 dB）");
            ribbon.Add("色窗", null, null, new[] { new Control[] { gainSeg }, new Control[] { lbl("动态范围"), rangeField, lbl("dB") } });

            view3dButton = B("三维", Icons.Iso, () => ToggleView(1), false);
            panelButton = B("底部面板", Icons.PanelBottom, () => ToggleView(2), false);
            layoutButton = B("布局", Icons.Layout, null, false);
            layoutButton.Arrow = true;
            layoutButton.Click += (s, e) => Pop(layoutButton, LayoutChoiceMenu());
            toolTip.SetToolTip(panelButton, "A 扫 / 剖线 / 原始 FMC / 消息 / 日志");
            toolTip.SetToolTip(layoutButton, "并排（截面 | 三维）或三维在上；分隔条都能拖");
            areaButton = B("成像区", Icons.Area, ToggleAreaOnly, false);
            toolTip.SetToolTip(areaButton, "截面图只看成像区（不带楔块）。截面上滚轮放大，按住空白处拖动平移");
            Ribbon.Group views = ribbon.Add("视图", Icons.Layout, LayoutMenu, col(new Control[] { view3dButton, panelButton, layoutButton, areaButton }));

            sectionButton = B("截面图", Icons.Export, ExportSection, false);
            Ribbon.Group output = ribbon.Add("输出", Icons.Camera, OutputMenu, col(new Control[] { B("截图", Icons.Camera, ExportWindow, false), sectionButton }));
            ribbon.FoldOrder = new[] { model, output, project, views };
        }

        void NewFromMenu() { if (ConfirmSave()) ShowStart(choose: true); }

        /// <summary>功能区「模型」组：选模型树上那一阶段（左栏收着先展开）；「缺陷 ▾」是新增缺陷的菜单。</summary>
        internal void PickStage(int stage)
        {
            if (stage == WeldSetup.StageFlaws) { Pop(stageButtons[stage], tree.AddMenu()); return; }
            if (tree.Compact) FoldTree(false);
            tree.Select(stage, -1);
        }

        /// <summary>功能区按钮的选中态跟着走：「模型」组浅蓝的是模型树选中的阶段；「视图」组的三维、底部面板开关按实际显示。</summary>
        void SyncRibbon()
        {
            if (stageButtons == null) return;
            for (int k = 0; k < stageButtons.Length; k++) stageButtons[k].Checked = k != WeldSetup.StageFlaws && tree.Stage == k;
            view3dButton.Checked = ViewOn(1);
            view3dButton.Enabled = sectionButton.Enabled = !fresh;   // 还没算：三维一定铺满（点了也看不出变化，F5 后却消失）；没有截面可导
            panelButton.Checked = ViewOn(2);
            areaButton.Checked = view.AreaOnly;
        }

        /// <summary>截面图只看成像区 ↔ 包住成像范围和楔块；换的时候回到适配（放大的那一块是按原来的画面定的）。</summary>
        internal void ToggleAreaOnly()
        {
            view.AreaOnly = !view.AreaOnly;
            view.ResetZoom();
            SyncRibbon();
        }

        // 下面几个是功能区组收起后点开的菜单（每次现建）
        ContextMenuStrip ProjectMenu()
        {
            var m = Ios.Menu();
            m.Items.Add(new ToolStripMenuItem("新建工程…", null, (s, e) => NewFromMenu()));
            m.Items.Add(new ToolStripMenuItem("打开…", null, (s, e) => OpenProject()) { ShortcutKeyDisplayString = "Ctrl+O" });
            m.Items.Add(new ToolStripMenuItem("保存", null, (s, e) => SaveProject(false)) { ShortcutKeyDisplayString = "Ctrl+S" });
            m.Items.Add(new ToolStripMenuItem("另存为…", null, (s, e) => SaveProject(true)));
            ContextMenuStrip recentMenu = RecentMenu();
            m.Items.Add(new ToolStripMenuItem("最近") { DropDown = recentMenu });
            m.Disposed += (s, e) => recentMenu.Dispose();   // 自己挂的子菜单不随父菜单释放（只有自动生成的才会）
            return m;
        }

        ContextMenuStrip RecentMenu()
        {
            var m = Ios.Menu();
            foreach (string p in RecentFiles()) { string path = p; m.Items.Add(new ToolStripMenuItem(Path.GetFileName(p), null, (s, e) => { if (ConfirmSave()) OpenPath(path); }) { ToolTipText = p }); }
            if (m.Items.Count == 0) m.Items.Add(new ToolStripMenuItem("还没有最近的工程") { Enabled = false });
            return m;
        }

        ContextMenuStrip ModelMenu()
        {
            var m = Ios.Menu();
            foreach (int k in new[] { WeldSetup.StagePiece, WeldSetup.StageProbe, WeldSetup.StageEnv, WeldSetup.StageArea }) { int st = k; m.Items.Add(new ToolStripMenuItem(ModelTree.Names[k], null, (s, e) => PickStage(st))); }
            m.Items.Add(new ToolStripSeparator());
            ContextMenuStrip add = tree.AddMenu();
            m.Items.Add(new ToolStripMenuItem("新增缺陷") { DropDown = add });
            m.Disposed += (s, e) => add.Dispose();
            return m;
        }

        ContextMenuStrip OutputMenu()
        {
            var m = Ios.Menu();
            m.Items.Add(new ToolStripMenuItem("导出窗口截图…", null, (s, e) => ExportWindow()));
            m.Items.Add(new ToolStripMenuItem("导出截面图…", null, (s, e) => ExportSection()) { Enabled = !fresh });
            m.Items.Add(new ToolStripMenuItem("导出三维图…", null, (s, e) => Export3d()));
            return m;
        }

        void ExportWindow() { ExportPng(ProjectName() + ".png", path => Scene3D.SaveWindow(this, path)); }

        // 文件 ▾：新建工程…（启动页第 2 步选工件，那里的开关决定带不带示例缺陷）、打开、保存、另存为、导出截图、恢复默认、返回启动页
        ContextMenuStrip FileMenu()
        {
            var m = Ios.Menu();
            m.Items.Add(new ToolStripMenuItem("新建工程…", null, (s, e) => { if (ConfirmSave()) ShowStart(choose: true); }));
            m.Items.Add(new ToolStripMenuItem("打开…", null, (s, e) => OpenProject()) { ShortcutKeyDisplayString = "Ctrl+O" });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("保存", null, (s, e) => SaveProject(false)) { ShortcutKeyDisplayString = "Ctrl+S" });
            m.Items.Add(new ToolStripMenuItem("另存为…", null, (s, e) => SaveProject(true)) { ShortcutKeyDisplayString = "Ctrl+Shift+S" });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("导出截图…", null, (s, e) => ExportWindow()));
            m.Items.Add(new ToolStripMenuItem("恢复默认参数", null, (s, e) => RestoreDefaults()));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("返回启动页", null, (s, e) => BackToStart()));
            return m;
        }

        static readonly string[] ViewNames = { "模型与属性", "三维视图", "底部面板" };
        internal static readonly string[] LayoutNames = { "自动（按截面形状）", "并排：截面 | 三维", "三维在上" };
        const string AreaOnlyName = "截面只看成像区";

        // 视图 ▾：三块的显示开关（打开前按实际显示勾上；和功能区「视图」组的开关是同一个状态）+ 布局（自动 / 并排 / 三维在上）+ 恢复默认布局
        ContextMenuStrip LayoutMenu()
        {
            var m = Ios.Menu();
            m.ShowCheckMargin = true;
            for (int k = 0; k < ViewNames.Length; k++) { int i = k; m.Items.Add(new ToolStripMenuItem(ViewNames[i], null, (s, e) => ToggleView(i))); }
            var area = new ToolStripMenuItem(AreaOnlyName, null, (s, e) => ToggleAreaOnly());
            m.Items.Add(area);
            m.Items.Add(new ToolStripSeparator());
            LayoutItems(m);
            m.Opening += (s, e) => { for (int i = 0; i < ViewNames.Length; i++) ((ToolStripMenuItem)m.Items[i]).Checked = ViewOn(i); m.Items[1].Enabled = !fresh; area.Checked = view.AreaOnly; };
            return m;
        }

        /// <summary>功能区「布局 ▾」：只有布局那几项。</summary>
        ContextMenuStrip LayoutChoiceMenu() { var m = Ios.Menu(); m.ShowCheckMargin = true; LayoutItems(m); return m; }

        void LayoutItems(ContextMenuStrip m)
        {
            int first = m.Items.Count;
            for (int k = 0; k < LayoutNames.Length; k++) { int p = k; m.Items.Add(new ToolStripMenuItem(LayoutNames[k], null, (s, e) => SetLayoutPref(p))); }
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("恢复默认布局", null, (s, e) => ResetLayout()));
            m.Opening += (s, e) => { for (int k = 0; k < LayoutNames.Length; k++) ((ToolStripMenuItem)m.Items[first + k]).Checked = layoutPref == k; };
        }

        /// <summary>视图 ▾ 第 i 项现在看不看得见：左栏（完整的；图标条不算）、三维、展开的底部面板。还没算时三维一定在；双击放大着时左栏和另一块看不见。</summary>
        internal bool ViewOn(int i)
        {
            switch (i)
            {
                case 0: return maxed < 0 && !tree.Compact;
                case 1: return fresh || maxed == 1 || maxed < 0 && show3d;
                default: return (!fresh || drawerPinned) && drawer.Open;
            }
        }

        /// <summary>视图 ▾ / 功能区点第 i 项：翻转它看不看得见。左栏、三维先取消放大（放大着看不见，不还原等于没点）；底部面板和放大无关，还没算时点开也显示（看消息、日志）。</summary>
        internal void ToggleView(int i)
        {
            if (i == 1 && fresh) return;   // 还没算时三维一定铺满：不让它悄悄记成「关」，F5 后三维突然没了（还会存进 layout.txt）
            bool on = !ViewOn(i);
            if (i == 2)
            {
                if (on) drawerPinned = true;
                if (drawer.Open == on) ArrangeGraphics(); else drawer.Open = on;
                return;
            }
            maxed = -1;
            if (i == 1) show3d = on; else treeFolded = !on;
            ArrangeGraphics();
        }

        /// <summary>换布局：0 自动（宽扁截面三维在上、高瘦并排）、1 并排、2 三维在上。两种布局的分隔条位置各记各的。</summary>
        internal void SetLayoutPref(int p)
        {
            layoutPref = p;
            maxed = -1;
            ArrangeGraphics();
        }

        /// <summary>恢复默认布局：自动布局、各分隔条回默认（三维在上 60 / 40、下排截面 | 面板各半；并排截面 | 三维 62 / 38）、左栏 272 / 模型树 288（放得下 4 条缺陷的 9 行）、全部展开、取消放大。</summary>
        void ResetLayout()
        {
            layoutPref = 0;
            stackTop = .6; stackLeft = .5; sideTop = .72; sideLeft = .62;
            leftW = Theme.Px(LeftW0);
            treeH = Theme.Px(TreeH0);
            maxed = -1;
            treeFolded = false;
            show3d = true;
            view.AreaOnly = false;
            view.ResetZoom();
            SyncRibbon();
            leftSplit.SetDistance(treeH);
            if (drawer.Open) ArrangeGraphics(); else drawer.Open = true;
        }

        /// <summary>截面宽扁（焊缝、平板）：自动布局用「三维在上」，截面在下排也放得大；高瘦的（锻件）并排。量的范围和截面图画的一样（上面留出楔块）。</summary>
        internal static bool WideSection(WeldSetup s)
        {
            double[] a = s.Area;
            return (a[1] - a[0]) / (a[3] + 5 - s.WedgeAt(0).Min(p => p[1])) >= 1.3;
        }

        /// <summary>布局（哪种、左栏宽、模型树高、各分隔条比例、三维 / 底部面板开着没）存在 %LocalAppData%\UndtSim\layout.txt，下次打开照旧；测试换成临时文件。读不了、写不进去都不影响使用。</summary>
        internal static string LayoutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "layout.txt");

        void LoadLayout()
        {
            leftW = Theme.Px(LeftW0);
            treeH = Theme.Px(TreeH0);
            string[] lines;
            try { if (!File.Exists(LayoutPath)) return; lines = File.ReadAllLines(LayoutPath); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                double v;
                if (eq < 0 || !double.TryParse(line.Substring(eq + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || double.IsNaN(v) || double.IsInfinity(v)) continue;
                double f = Math.Max(.15, Math.Min(.85, v));   // 拖不到这么偏；坏文件也不把哪块挤没
                switch (line.Substring(0, eq).Trim())
                {
                    case "layout": layoutPref = (int)Math.Max(0, Math.Min(2, v)); break;
                    case "left": leftW = Theme.Px((int)Math.Max(256, Math.Min(640, v))); break;
                    case "tree": treeH = Theme.Px((int)Math.Max(120, Math.Min(900, v))); break;
                    case "stackTop": stackTop = f; break;
                    case "stackLeft": stackLeft = f; break;
                    case "sideTop": sideTop = f; break;
                    case "sideLeft": sideLeft = f; break;
                    case "show3d": show3d = v != 0; break;
                    case "panel": panelOpen = v != 0; drawer.Open = panelOpen; break;
                    case "areaOnly": view.AreaOnly = v != 0; break;
                }
            }
        }

        void SaveLayout()
        {
            if (!laidOut) return;   // 没进过工作台：布局没动过
            Func<double, string> n = v => v.ToString("0.###", CultureInfo.InvariantCulture);
            string[] lines = { "layout=" + layoutPref, "left=" + n(leftW / Theme.K), "tree=" + n(treeH / Theme.K), "stackTop=" + n(stackTop), "stackLeft=" + n(stackLeft),
                "sideTop=" + n(sideTop), "sideLeft=" + n(sideLeft), "show3d=" + (show3d ? 1 : 0), "panel=" + (panelOpen ? 1 : 0), "areaOnly=" + (view.AreaOnly ? 1 : 0) };
            try { Directory.CreateDirectory(Path.GetDirectoryName(LayoutPath)); File.WriteAllLines(LayoutPath, lines); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // 标定 ▾：新建实验标定向导（M3，CalibWizard）、试块库（加改删）、导入 .undtcal.json、当前标定详情、解除标定；灰字一行是当前标定
        ContextMenuStrip CalMenu()
        {
            var m = Ios.Menu();
            m.Items.Add(new ToolStripMenuItem("新建实验标定向导…", null, (s, e) => OpenCalibWizard()));
            m.Items.Add(new ToolStripMenuItem("试块库…", null, (s, e) => { using (var d = new BlockSheet()) d.ShowDialog(this); }));   // 加、改、删试块；向导里只选
            m.Items.Add(new ToolStripMenuItem("导入标定配置 (.undtcal)…", null, (s, e) => ImportCalibrationDialog()));
            m.Items.Add(new ToolStripMenuItem("当前标定详情…", null, (s, e) => ShowCalibration()));
            m.Items.Add(new ToolStripMenuItem("解除标定", null, (s, e) => UnbindCalibration()));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("") { Enabled = false });
            m.Opening += (s, e) => SyncCalMenu(m);
            return m;
        }

        internal CalibWizard Wizard;   // 开着的向导（测试拿它走流程）

        /// <summary>实验标定向导（M3）：四步采集 → 求解 → 体检单；「立即应用到当前仿真」就是导入它求出来的档案。modal = false 只给测试用（不挡消息循环）。</summary>
        internal void OpenCalibWizard(bool modal = true)
        {
            // 「立即应用」= 绑上 + 马上算一帧（还没算过、手动模式下也算：按钮说的是立即应用）；实时模式下 Changed() 已经发了，不重发
            var w = new CalibWizard(this, path => { if (ImportCalibration(path) == null && (fresh || manual)) ComputeNow(); }, setup);
            Wizard = w;
            w.FormClosed += (s, e) => { if (Wizard == w) Wizard = null; };
            if (modal) using (w) w.ShowDialog(this);
            else { w.FormClosed += (s, e) => w.Dispose(); w.Show(this); }
        }

        /// <summary>标定菜单打开前：详情、解除只在绑了档案时能点；灰字写当前标定。</summary>
        internal void SyncCalMenu(ToolStrip m)
        {
            CalibrationProfile p = setup.Cal;
            m.Items[3].Enabled = p != null;                                  // 次序见 CalMenu：向导、试块库、导入、详情、解除、分隔、灰字
            m.Items[4].Enabled = p != null || setup.CalError != null;
            m.Items[6].Text ="当前标定：" + (p != null ? p.Id + " · " + p.ReleaseName : setup.CalError != null ? "档案坏了（不能用）" : "名义参数（未标定）");
        }

        void ImportCalibrationDialog()
        {
            using (var d = new OpenFileDialog { Filter = "UNDT 标定档案 (*.undtcal.json;*.undtcal)|*.undtcal.json;*.undtcal|JSON (*.json)|*.json|所有文件|*.*", Title = "导入标定配置" })
                if (d.ShowDialog(this) == DialogResult.OK) ImportCalibration(d.FileName);
        }

        /// <summary>导入 .undtcal.json 绑到当前工程（探头换成档案的，见 WeldSetup.Bind）：读不了、不合格返回原因（状态条红字、消息、日志），当前工程不动；成功返回 null。
        /// 工程里存的是原始字节的快照：之后原文件删了、改了都不影响这个工程。</summary>
        internal string ImportCalibration(string path)
        {
            string why = null;
            CalibrationProfile p = null;
            try { p = CalibrationProfile.Parse(File.ReadAllBytes(path), out why); }
            catch (IOException ex) { why = "读不了：" + ex.Message; }
            catch (UnauthorizedAccessException ex) { why = "读不了：" + ex.Message; }
            if (p == null)
            {
                AppendLog("导入标定档案 " + path + " 失败：" + why);
                SetNotice("导入标定失败：" + why, Theme.Red, MessageList.Failure);
                return why;
            }
            CommitActive();
            setup.Bind(p);
            CalibrationChanged("导入标定档案 " + Path.GetFileName(path) + "：" + p.Id + "（" + p.ReleaseName + "，SHA-256 " + p.Sha256.Substring(0, 12) + "…）");
            SetNotice("已导入标定 " + p.Id, Theme.Green);
            return null;
        }

        /// <summary>解除标定：回名义仿真（高斯谱、虚拟 Φ2 参考孔、散斑档位、信噪比开关），探头参数留着。</summary>
        internal void UnbindCalibration()
        {
            if (setup.Cal == null && setup.CalError == null) return;
            CommitActive();
            string id = setup.Cal != null ? setup.Cal.Id : "（快照坏了）";
            setup.Unbind();
            CalibrationChanged("解除标定 " + id + "：回到名义仿真");
            SetNotice("已解除标定，回到名义仿真", Theme.Muted);
        }

        // 绑上 / 解除：探头、衰减、散斑、噪底都换了 —— 全部节点记「改过」，属性页重建，三维对准新探头，重算
        void CalibrationChanged(string log)
        {
            for (int k = 0; k < dirtyStage.Length; k++) dirtyStage[k] = true;
            MarkModified();
            AppendLog(log);
            ShowProps();
            Changed();
            FrameProbe();
            scene.Home();
        }

        /// <summary>标定详情（顶栏胶囊、标定 ▾ → 当前标定详情…）：六组要点、状态灯、当前工况、留出盲测对照表；里面能解除标定。</summary>
        internal void ShowCalibration()
        {
            CalibrationState c = CalibrationResolver.Resolve(setup, ModeKey);
            if (c == null) return;
            if (c.Profile == null) { Ios.Notice(this, "标定档案不能用", setup.CalError + "。可以「标定 ▾ → 解除标定」回到名义仿真，或重新导入档案。"); return; }
            using (var d = new CalibrationSheet(c, UnbindCalibration)) d.ShowDialog(this);
        }

        /// <summary>绑了档案而 undt.dll 没有 v4 入口：属性面板红字、树上「探头」⚠、不发内核（绝不退回名义高斯谱）。</summary>
        Problem CalGate()
        {
            return setup.Cal != null && engineError == null && !UndtEngine.V4 ? new Problem(WeldSetup.StageProbe, -1, UndtEngine.NoV4 + "：换新版 undt.dll，或「标定 ▾ → 解除标定」") : null;
        }

        // 工具 ▾：消息、日志（展开抽屉切到那页）；计算后端 ▸ 和右上角 GPU ▾ 是同一套（SetBackend）
        ContextMenuStrip ToolMenu()
        {
            var m = Ios.Menu();
            m.Items.Add(new ToolStripMenuItem("打开消息列表", null, (s, e) => OpenDrawer(Drawer.MessageTab)));
            m.Items.Add(new ToolStripMenuItem("打开仿真日志", null, (s, e) => OpenDrawer(Drawer.LogTab)));
            m.Items.Add(new ToolStripSeparator());
            var sub = BackendMenu();
            var backend = new ToolStripMenuItem("计算后端") { DropDown = sub };
            backend.DropDownOpening += (s, e) => SyncBackendMenu(sub);
            m.Items.Add(backend);
            Disposed += (s, e) => sub.Dispose();
            return m;
        }

        void OpenDrawer(int tab)
        {
            drawer.Tab = tab;
            drawerPinned = true;   // 还没算也显示
            if (drawer.Open) ArrangeGraphics(); else drawer.Open = true;
        }

        // 后端 ▾：自动（优先 GPU）/ 仅 CPU 多线程，分隔线下一行灰字是实际设备（没有 N 卡时自动也是 CPU，灰字里写原因）
        ContextMenuStrip BackendMenu()
        {
            var m = Ios.Menu();
            m.ShowCheckMargin = true;
            m.Items.Add(new ToolStripMenuItem("自动（优先 GPU）", null, (s, e) => SetBackend("auto")));
            m.Items.Add(new ToolStripMenuItem("仅 CPU 多线程", null, (s, e) => SetBackend("cpu")));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("") { Enabled = false });
            return m;
        }

        /// <summary>后端菜单（右上角的，或工具 ▾ → 计算后端 ▸）打开前：勾当前选择，灰字换成实际设备。</summary>
        internal void SyncBackendMenu(ToolStrip m)
        {
            bool cpu = UndtEngine.CpuOnly;
            ((ToolStripMenuItem)m.Items[0]).Checked = !cpu;
            ((ToolStripMenuItem)m.Items[1]).Checked = cpu;
            m.Items[3].Text = engineError ?? engine.Backend ?? "还没算过（下一帧按所选后端建）";
        }

        /// <summary>换计算后端：内核那边取消正在算的帧、丢掉两个 ctx（下一帧按新后端重建）；参考孔缓存一起清掉（新后端重算），记日志；实时就重算，手动标过期。选的就是当前的不动。</summary>
        internal void SetBackend(string mode)
        {
            if ((mode == "cpu") == UndtEngine.CpuOnly) return;
            engine.SetBackend(mode);
            refs.Clear();
            AppendLog("计算后端：" + (mode == "cpu" ? "仅 CPU 多线程" : "自动（优先 GPU）"));
            Recompute();
        }

        /// <summary>文件菜单里的一项（测试点它）；没有返回 null。</summary>
        internal ToolStripMenuItem FileItem(string text) { return fileMenu.Items.OfType<ToolStripMenuItem>().FirstOrDefault(mi => mi.Text == text); }

        // 窄屏：窗口宽 < 1280 或高 < 800（1366×768 这类笔记本屏：高度放不下展开的底部面板和 26 px 行距）
        bool IsNarrow { get { return Width < Theme.Px(1280) || Height < Theme.Px(800); } }

        void CheckNarrow()
        {
            if (WindowState == FormWindowState.Minimized || ClientSize.Width < 100 || ClientSize.Height < 100) return;   // 最小化时只剩标题条那么大，不当窄屏重排；还原时再按真实尺寸来
            if (laidOut && IsNarrow != narrow) ApplyNarrow(!narrow);
        }

        /// <summary>窄屏 ↔ 常规：底部面板默认收起（标签条 + A 扫缩略图）/ 展开，参数行距 24 / 26（属性页重建），取消放大。左栏、三维照旧（左栏一栏 272 宽，窄屏也放得下；
        /// 三维是主角，不再像原来那样窄屏藏起来）；功能区放不下的组自己收成「组名 ▾」。切过去以后用户再手动打开底部面板照常，下次跨过阈值再按默认来。</summary>
        void ApplyNarrow(bool on)
        {
            narrow = on;
            maxed = -1;
            if (drawer.Open == on) drawer.Open = !on; else ArrangeGraphics();
            ShowProps();
        }

        /// <summary>左栏完整 ↔ 40 px 图标条（图标条下面放不下属性页：属性页收起）。完整时回到用户拖成的宽度。</summary>
        void SetTreeCompact(bool on)
        {
            tree.Compact = on;
            leftSplit.Panel2Collapsed = on;
            cols.Fixed = on;
            cols.SetDistance(on ? ModelTree.CompactWidth : leftW);
        }

        /// <summary>模型树标题行的 ‹ / ›、视图 ▾ → 模型与属性：左栏收成图标条 / 展开（点图标条上的阶段也展开）。</summary>
        internal void FoldTree(bool fold)
        {
            treeFolded = fold;
            if (!fold) maxed = -1;   // 放大着左栏整个收着，展开得先还原
            ArrangeGraphics();
        }

        // ---------------- 参数 → 内核：帧序号闭环 ----------------

        /// <summary>界面打开后：undt.dll 不能用就只看几何（状态条、消息、日志写原因）；否则发第一帧。</summary>
        void Start()
        {
            engineError = UndtEngine.Check();
            if (engineError != null)
            {
                fresh = false;   // 算不了：直接出截面看几何（截面上写原因），不等 ▶ 计算
                ArrangeGraphics();
                view.EmptyText = engineError;
                view.Invalidate();
                AppendLog(engineError);
                UpdateState();
                RefreshMessages();
                return;
            }
            started = true;
            view.EmptyText = "仿真中…";
            Changed();
        }

        static void SetBox(NumBox b, double v) { if (b != null && !b.IsDisposed) b.Value = Math.Round(v, 2); }

        /// <summary>参数改了：夹探头位置和 A 扫角度、检查合理性（不合理红字、树上 ⚠、不发内核；只是提示的橙字）、刷新几何和模型树，画面标过期；实时模式下发一帧。</summary>
        internal void Changed()
        {
            WeldSetup s = setup;
            SyncViewMenu();
            double y = Math.Max(s.YMin, Math.Min(s.YMax, s.Y));   // 先夹 y：锻件的 x 范围按这个截面的弦宽
            if (y != s.Y) { s.Y = y; SetBox(yBox, y); }
            double x = s.ClampX(s.X);
            if (x != s.X) { s.X = x; SetBox(xBox, x); }
            double a = Math.Max(s.A0, Math.Min(s.A1, s.Angle));
            if (a != s.Angle) { s.Angle = a; SetBox(angleBox, a); }
            problem = s.Diagnose() ?? CalGate();
            ShowNote();
            if (s.AutoGrid) { double[] g = s.Area; for (int i = 0; i < gridBoxes.Length; i++) gridBoxes[i].Value = g[i]; }
            view.Setup = s;
            nodeHot = HotOf(tree.Stage, tree.Flaw);   // 成像范围自动 ↔ 自定义换了，选中节点的高亮跟着变（下面 BuildScene 按新的画）
            if (fieldHot < 0) Hot(nodeHot);
            MarkStale();
            BuildScene();
            RefreshTree();
            RefreshMessages();
            if (problem == null && !manual) Request();
            UpdateState();
        }

        /// <summary>用户改了某个节点的参数（属性面板、拖楔块、树上的缺陷命令）：记「改过」—— 顶栏 •、手动模式下树上 ●；清掉状态条上一条提示。</summary>
        void Touch(int stage, WeldFlaw flaw = null)
        {
            if (flaw != null) dirtyFlaws.Add(flaw); else dirtyStage[stage] = true;
            MarkModified();
            notice = "";
            noticeLevel = -1;
        }

        void Edit(int stage, WeldFlaw flaw = null) { Touch(stage, flaw); Changed(); }

        void MarkModified() { if (!modified) { modified = true; SyncTitle(); } }

        void ClearDirty() { Array.Clear(dirtyStage, 0, dirtyStage.Length); dirtyFlaws.Clear(); }

        /// <summary>参数 / 探头位置变了（防抖等待期也算）：帧序号 +1，正在显示的结果马上标灰；之前发出去的帧回来也不再显示。</summary>
        internal void MarkStale()
        {
            seq++;
            view.InSection = null;   // 截面内缺陷先按几何估，等当前帧回来再换内核判的
            if (!stale && result != null)
            {
                stale = view.Stale = grid.Stale = drawer.Stale = true;   // 抽屉里 A 扫、剖线、原始 FMC 一起灰
                grid.Invalidate();
                SetSection();
            }
            stale = true;
            view.Invalidate();
            ShowInfo();   // 过期的帧不留峰值、光标处的测量值
            UpdateState();
        }

        /// <summary>看结果的方式变了、要内核重出图（成像模式、射频、要分图）：标过期；实时就发一帧，手动等 F5。</summary>
        void Recompute() { MarkStale(); if (!manual) Request(); }

        /// <summary>F5 / ▶ 计算：按现在的参数算一帧（手动模式下唯一的入口；实时模式下就是重算一遍）。新建 / 打开后的第一次：截面、底部面板出来，之后实时重算。</summary>
        internal void ComputeNow()
        {
            CommitActive();
            if (!started || engineError != null || problem != null) return;
            if (fresh) { fresh = false; view.EmptyText = "仿真中…"; ArrangeGraphics(); }
            MarkStale();
            Request();
        }

        /// <summary>把当前参数发给内核（后台线程算；排着没算的旧帧丢掉，正在算的取消）。固定增益 / 电子噪声要的参考孔还没有就先算参考孔。</summary>
        void Request()
        {
            if (fresh || !started || engineError != null || setup.Check() != null || CalGate() != null) return;   // 新建 / 打开后还没点过计算：不发
            int n = seq;
            string mode = ModeKey;
            UndtRequest job = setup.Job(mode, RfOn ? "rf" : "envelope");
            job.Job.want_views = GridOn ? 1 : 0;   // 小图墙要全部分图（同一场景切换时 FMC 命中缓存）
            previewed = (view.Dragging || gizmoDrag >= 0) && lastMs > 50 && job.Job.all_modes == 1;   // 上一帧慢：拖动中（截面里拖楔块、三维里拖移动把手）先看纯单波型，松手补全
            if (previewed) job.Job.all_modes = 0;
            // 标定模式不算虚拟 Φ2 参考孔（幅值铁律：整链响应只乘一次、噪声只注入一次、虚拟参考孔归一化一次也不做）：0 dB 是档案的实测参考幅值，噪底是档案的
            string key = mode != "beam_field" && job.Cal == null ? setup.ReferenceKey(mode) : null;
            UndtResult known;
            refs.TryGetValue(key ?? "", out known);
            UndtRequest refJob = key != null && known == null ? setup.ReferenceJob(mode) : null;
            bool pv = previewed;
            engine.Post(() =>
            {
                UndtResult rr = refJob != null ? engine.Compute(refJob, true) : known;
                if (!double.IsNaN(job.SnrDb) && rr != null && rr.Ok && rr.FmcPeak > 0)
                {
                    job.Job.has_noise = 1;
                    job.Job.noise_rms = rr.FmcPeak * Math.Pow(10, -job.SnrDb / 20);
                }
                UndtResult r = rr != null && rr.Cancelled ? rr : engine.Compute(job);
                if (r.Ok && !pv) lastMs = r.RoundMs;   // 只按完整设置的帧量快慢（预览帧本来就快）
                Ui(() => ShowResult(n, r, key, refJob != null ? rr : null, pv));
            });
            UpdateState();
        }

        void Ui(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (InvalidOperationException) { }   // 窗口正在关
        }

        /// <summary>后台算完回到界面线程：参考孔结果按键存下（和帧序号无关）；只有序号 n 还是当前序号的帧才显示，旧帧、被取消的帧直接丢。
        /// 完整帧（不是拖动中的纯单波型预览）回来：树上的 ● 清掉；实时模式下记耗时，最近 3 帧中位数 > 500 ms 自动转手动。</summary>
        internal void ShowResult(int n, UndtResult r, string key, UndtResult rr, bool preview = false)
        {
            if (rr != null && rr.Ok) refs[key] = rr;
            else if (rr != null && !rr.Cancelled) AppendLog("参考孔：" + rr.Error);
            if (n != seq || r.Cancelled) { UpdateState(); return; }
            if (!r.Ok)
            {
                computeError = r.Error;
                AppendLog(r.Error);
                ClearResult(r.Error);
                UpdateState();
                RefreshMessages();
                return;
            }
            computeError = null;
            refError = rr != null && !rr.Ok ? rr.Error : null;   // rr == null：声场不要参考孔，或用的是缓存里算成功的
            SyncViewMenu();
            string be = engine.Backend;
            if (be != null && be != loggedBackend) { loggedBackend = be; AppendLog("焊缝仿真内核：" + be); }   // 首帧写一次；GPU 出错改用 CPU 时再写
            result = r.Fuse(ShownViews);   // 有分图时按当前勾选合（算的途中又点过小图）；没有分图原样
            stale = view.Stale = ascan.Stale = grid.Stale = false;
            shownPreview = preview;
            view.InSection = r.InSection;
            frames++;
            if (r.Fs > 0) fsText = "采样率 " + Theme.Num(r.Fs / 1e6, "0.#") + " MHz" + (double.IsNaN(r.CalRef) ? "（自动）" : "（标定档案）");
            if (!preview) { ClearDirty(); Track(r.RoundMs); }
            BuildFlaws();
            Redraw();
            RefreshTree();
            RefreshMessages();
            UpdateState();
        }

        // 实时模式下的完整帧耗时：最近 3 帧中位数超过 SlowMs 就自动转手动（一帧冷启动的慢不算数）
        void Track(double ms)
        {
            if (manual) return;
            recent.Add(ms);
            if (recent.Count > 3) recent.RemoveAt(0);
            double med = recent.Count == 3 ? recent.OrderBy(v => v).ElementAt(1) : 0;
            if (med > SlowMs && !autoOff) SetManual(true, "这组参数一帧约 " + Theme.Num(med / 1e3, "0.00") + " s，已改为手动计算（F5 计算）");
        }

        /// <summary>实时 ↔ 手动。why 不为 null：实时下帧太慢自动转的（状态条橙字说一次、进消息和日志）。
        /// 切回实时：过期的马上算；自动转过以后用户又切回实时，这个工程就不再自动切（用户明确要实时）。</summary>
        internal void SetManual(bool on, string why)
        {
            calcSeg.Set(on ? 1 : 0);
            if (on == manual) return;
            if (!on && autoManual) autoOff = true;
            manual = on;
            autoManual = on && why != null;
            recent.Clear();
            if (why != null) { AppendLog(why); SetNotice(why, Theme.Orange, MessageList.Warning); }
            else { notice = ""; noticeLevel = -1; }
            RefreshTree();
            RefreshMessages();
            if (!on && stale && problem == null) Request();
            UpdateState();
        }

        /// <summary>状态条、▶ 计算、后端标签跟着状态走：「实时 · GPU · 28 ms · 最新」/「手动 · 已过期（按 F5 计算）」/「预览（仅主波）」；
        /// 内核不能用、参数不合理、内核出错红字。</summary>
        void UpdateState()
        {
            if (backendButton == null) return;
            string be = engine.Backend, mode = manual ? "手动" : "实时", kind = be == null ? null : be.StartsWith("CUDA") ? "GPU" : "CPU";
            Color m = Theme.Muted;
            UndtResult r = result;
            CalibrationState cs = CalibrationResolver.Resolve(setup, ModeKey);
            if (engineError != null) stateBar.SetState("仿真内核不可用：" + engineError, Theme.Red);
            else if (problem != null) stateBar.SetState(mode, m, "参数不合理，没有计算（见属性面板）", Theme.Red);
            else if (fresh) stateBar.SetState(mode, m, "还没计算（▶ 计算 / F5）", m);
            else if (!started) stateBar.SetState(mode, m, "准备中…", m);
            else if (computeError != null && r == null) stateBar.SetState(mode, m, "仿真内核出错（详见日志）", Theme.Red);
            else if (stale && (engine.Busy || !manual)) stateBar.SetState(mode, m, kind ?? "…", m, "计算中…", m);
            else if (stale) stateBar.SetState(mode, m, "已过期（按 F5 计算）", Theme.Orange);
            else if (r != null)
            {
                var segs = new List<object> { mode, m, kind ?? "…", m, Theme.Num(r.RoundMs, "0") + " ms", m, shownPreview ? "预览（仅主波）" : refError != null ? "参考孔标定失败" : "最新", shownPreview || refError != null ? Theme.Orange : Theme.Green };
                if (cs != null && cs.Block == null && !cs.Quantitative) { segs.Add(cs.Unverified ? "未验证" : "外推"); segs.Add(Theme.Orange); }   // 结果旁的琥珀字：不是档案验证过的定量结果
                stateBar.SetState(segs.ToArray());
            }
            ShowChip(cs);
            stateBar.SetNote(notice.Length > 0 ? notice : mixed ? MixedHint : "", notice.Length > 0 ? noticeColor : Theme.Orange);
            bool can = started && engineError == null && problem == null;
            calcButton.Enabled = can;
            calcButton.Primary = can && (stale || fresh) && !engine.Busy;   // 过期了、还没算：蓝底，当下最该点的
            if (freshNote != null && freshNote.Visible) freshNote.Invalidate();   // 「之后实时重算 / 按 F5」跟着实时 / 手动
            string bt = (engineError != null ? "无引擎" : kind ?? (UndtEngine.CpuOnly ? "CPU" : "自动")) + " ▾";   // 还没算过 / 刚换后端（手动模式等 F5）：先按所选的写
            Color bc = engineError != null ? Theme.Red : Theme.Muted;
            if (backendButton.Text != bt || backendButton.TextColor != bc) { backendButton.Text = bt; backendButton.TextColor = bc; backendButton.Invalidate(); }
            string tip = engineError ?? be ?? "还没算过（有 NVIDIA 显卡时自动用 GPU）";
            if (tip != backendTip) { backendTip = tip; toolTip.SetToolTip(backendButton, tip); }
        }

        /// <summary>顶栏标定胶囊：没绑档案不显示（不占位）；圆点绿 = 已验证档案、在验证域里，橙 = 研究用 / 外推 / 未验证，红 = 不能按标定算。</summary>
        void ShowChip(CalibrationState cs)
        {
            if (calChip == null) return;
            if (calChip.Visible != (cs != null)) calChip.Visible = cs != null;
            if (cs == null) return;
            Color dot = cs.Block != null ? Theme.Red : cs.Quantitative && cs.Profile.Release == "validated" ? Theme.Green : Theme.Orange;
            if (calChip.Text == cs.Chip && chipDot == dot) return;
            calChip.Text = cs.Chip;
            chipDot = dot;
            calChip.FillColor = Theme.Tint(dot);
            calChip.Invalidate();
        }

        /// <summary>状态条上的一条提示；level ≥ 提示时也进消息抽屉。</summary>
        void SetNotice(string text, Color color, int level = MessageList.Info)
        {
            notice = text ?? "";
            noticeColor = color;
            noticeLevel = level;
            UpdateState();
            RefreshMessages();
        }

        void AppendLog(string s) { drawer.AppendLog(DateTime.Now.ToString("HH:mm:ss ") + s); }

        // ---------------- 键盘 ----------------

        Control FocusedLeaf()
        {
            Control c = ActiveControl;
            while (c is ContainerControl cc && cc.ActiveControl != null) c = cc.ActiveControl;
            return c;
        }

        /// <summary>焦点还在数值框里、打了字没回车：先提交（F5 / ▶ 计算、保存、关窗 / 换工程之前），不然这个值没进参数、也不算「改过」。</summary>
        void CommitActive() { var nb = FocusedLeaf() as NumBox; if (nb != null) nb.Commit(); }

        /// <summary>←/→ 沿焊缝挪 2 mm（换截面），↑/↓ 前后挪 1 mm；几何马上跟着变，停下 0.25 s 再重算。输入框里的方向键照常移光标，模型树里 ↑/↓ 换节点、下拉里换选项。
        /// F5 计算；Ctrl+S 保存、Ctrl+Shift+S 另存为、Ctrl+O 打开。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (onStart)   // 启动页：方向键、回车给启动页挑选，只认 Ctrl+O（藏着的工程不保存、不计算、不挪探头）
            {
                if (keyData == (Keys.Control | Keys.O)) { OpenProject(); return true; }
                return base.ProcessCmdKey(ref msg, keyData);
            }
            Control leaf = FocusedLeaf();
            bool vertical = keyData == Keys.Up || keyData == Keys.Down;
            if ((vertical || keyData == Keys.Left || keyData == Keys.Right) && !(leaf is TextBoxBase) && !(leaf is Dropdown) && !(vertical && leaf is ModelTree)) { Nudge(keyData); return true; }
            if (keyData == Keys.F5) { ComputeNow(); return true; }
            if (keyData == (Keys.Control | Keys.S)) { SaveProject(false); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.S)) { SaveProject(true); return true; }
            if (keyData == (Keys.Control | Keys.O)) { OpenProject(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>测试用：按一个快捷键（F5、Ctrl+S、方向键…），走和键盘一样的路。</summary>
        internal bool KeyForTest(Keys k) { var m = new Message(); return ProcessCmdKey(ref m, k); }

        internal void Nudge(Keys k)
        {
            if (k == Keys.Left || k == Keys.Right) { setup.Y = Math.Max(setup.YMin, Math.Min(setup.YMax, setup.Y + (k == Keys.Right ? 2 : -2))); SetBox(yBox, setup.Y); }
            else { setup.X = setup.ClampX(setup.X + (k == Keys.Up ? 1 : -1)); SetBox(xBox, setup.X); }
            Touch(WeldSetup.StageProbe);
            MarkStale();   // 防抖等待期间旧帧就已经过期：回来了也不显示
            BuildScene();
            keyTimer.Stop();
            keyTimer.Start();
        }

        // ---------------- 工程：新建 / 打开 / 保存 ----------------

        internal static readonly string OpenFilter = "UNDT 工程 (*" + WeldSetup.Ext + ";*" + WeldSetup.LegacyExt + ")|*" + WeldSetup.Ext + ";*" + WeldSetup.LegacyExt
            + "|UNDT 工程 (*" + WeldSetup.Ext + ")|*" + WeldSetup.Ext + "|旧版焊缝配置 (*" + WeldSetup.LegacyExt + ")|*" + WeldSetup.LegacyExt + "|所有文件|*.*";

        string ProjectName() { return file == null ? "未命名 · " + setup.PieceName : Path.GetFileNameWithoutExtension(file); }
        string Caption() { return "UNDT Sim · " + ProjectName() + (modified ? " •" : ""); }
        void SyncTitle() { Text = Caption(); }

        /// <summary>换一个工程（新建、打开、恢复默认）：重建模型树和属性页、选回默认节点；上一个工程的结果撤掉，回到「还没算」—— 只有三维，等 ▶ 计算 / F5。
        /// 自动布局按新工程的截面形状重挑。上一个工程是帧太慢自动转的手动：回到实时。</summary>
        internal void LoadSetup(WeldSetup s)
        {
            setup = s;
            view.Setup = s;           // 选节点会马上重建三维缺陷（按截面图判截面内）：截面图先换成新工程，旧帧的截面内下标作废
            view.InSection = null;
            noFusion = false;
            view.CursorX = view.CursorZ = double.NaN;
            ClearDirty();
            recent.Clear();
            autoOff = false;
            if (autoManual) { manual = autoManual = false; calcSeg.Set(0); }
            fresh = engineError == null;
            drawerPinned = false;
            maxed = -1;
            autoStack = WideSection(s);
            if (result != null) ClearResult("仿真中…");
            RefreshTree();
            SelectDefault();
            Changed();
            ArrangeGraphics();
            FrameProbe();   // 工件类型可能变了
            scene.Home();
        }

        /// <summary>新建（启动页第 2 步的工件卡片）：空白工程 —— 工件、探头默认，没有缺陷；example（「包含示例缺陷」开着）：带演示缺陷的示例工程。先问未保存的修改。</summary>
        internal void NewProject(string piece, bool example = false)
        {
            if (!ConfirmSave()) return;
            file = null;
            LoadSetup(example ? WeldSetup.New(piece) : WeldSetup.NewBlank(piece));
            modified = false;
            SyncTitle();
            SetNotice((example ? "示例：" : "新建") + setup.PieceName, Theme.Muted);
            if (onStart) EnterWorkbench();
        }

        void RestoreDefaults()
        {
            if (!ConfirmSave()) return;
            LoadSetup(WeldSetup.New(setup.Piece));   // 回到当前工件类型的默认，不换工件、不换文件名
            modified = false;
            MarkModified();
            SetNotice("已恢复" + setup.PieceName + "的默认参数", Theme.Muted);
        }

        void OpenProject()
        {
            if (!ConfirmSave()) return;
            using (var d = new OpenFileDialog { Filter = OpenFilter, Title = "打开工程" })
                if (d.ShowDialog(this) == DialogResult.OK) OpenPath(d.FileName);
        }

        /// <summary>打开一个工程（文件 ▾ → 打开、启动页的最近工程）：成功进工作台；文件不在了温和提示、从最近列表去掉；读不了写原因（启动页底下 / 状态条）。</summary>
        void OpenPath(string path)
        {
            string name = Path.GetFileName(path), why = File.Exists(path) ? OpenFile(path) : null;
            if (!File.Exists(path))
            {
                Remember(path, false);
                string t = "找不到 " + name + "（可能被移走或删掉了），已从最近工程里去掉";
                if (onStart) ShowStart(t, true); else SetNotice(t, Theme.Orange, MessageList.Warning);
                return;
            }
            if (why != null)
            {
                AppendLog("打不开 " + path + "：" + why);
                if (onStart) ShowStart("打不开 " + name + "：" + why, true); else SetNotice("打不开 " + name + "：" + why, Theme.Red, MessageList.Failure);
                return;
            }
            if (onStart) EnterWorkbench();
            SetNotice("已打开 " + name, Theme.Green);
        }

        /// <summary>读工程（.undt，或旧 .utweld）：成功返回 null（记进最近工程）；读不了返回原因，当前工程不动。</summary>
        internal string OpenFile(string path)
        {
            WeldSetup s;
            string why = WeldSetup.TryLoad(path, out s);
            if (why != null) return why;
            file = path;
            LoadSetup(s);
            modified = false;
            SyncTitle();
            Remember(path, true);
            return null;
        }

        /// <summary>保存：有 .undt 文件名就直接写，否则（新建、旧 .utweld、另存为）问文件名。真存下了返回 true；取消存、写不进去返回 false（要丢工程的地方据此停下）。</summary>
        internal bool SaveProject(bool saveAs)
        {
            CommitActive();
            string path = file;
            if (saveAs || path == null || !path.EndsWith(WeldSetup.Ext, StringComparison.OrdinalIgnoreCase))
                using (var d = new SaveFileDialog { Filter = "UNDT 工程 (*" + WeldSetup.Ext + ")|*" + WeldSetup.Ext, FileName = ProjectName() + WeldSetup.Ext, Title = "保存工程" })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return false;
                    path = d.FileName;
                }
            try { setup.Save(path); file = path; modified = false; SyncTitle(); Remember(path, true); SetNotice("已保存 " + Path.GetFileName(path), Theme.Green); return true; }
            catch (IOException ex) { SetNotice("保存失败：" + ex.Message, Theme.Red, MessageList.Failure); }
            catch (UnauthorizedAccessException ex) { SetNotice("保存失败：" + ex.Message, Theme.Red, MessageList.Failure); }
            return false;
        }

        /// <summary>要丢掉当前工程之前（关窗、新建、打开、返回启动页、恢复默认）：有没存的修改就问「保存 / 不保存 / 取消」。
        /// 保存（真存下了才继续：取消存、写不进去都留在原工程）、不保存 → true；取消 → false。在启动页、没改过直接 true。</summary>
        internal bool ConfirmSave()
        {
            if (onStart) return true;
            CommitActive();
            if (!modified) return true;
            string q ="当前工程「" + ProjectName() + "」有未保存的修改，是否保存？";
            DialogResult a = SavePrompt != null ? SavePrompt(q) : AskSave(q);
            if (a == DialogResult.Yes) return SaveProject(false);
            return a == DialogResult.No;
        }

        // 圆角确认框（Ios.Alert，不用系统 MessageBox）：保存 / 不保存 / 取消；Esc、× 都算取消
        DialogResult AskSave(string q)
        {
            using (var a = new Alert("保存修改", q, "保存", false, "不保存"))
            {
                DialogResult d = a.ShowDialog(this);
                return d == DialogResult.OK ? DialogResult.Yes : d == DialogResult.No ? DialogResult.No : DialogResult.Cancel;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!ConfirmSave()) e.Cancel = true;
            base.OnFormClosing(e);
        }

        /// <summary>最近打开 / 保存过的工程（最多 6 个，新的在前）存在 %LocalAppData%\UndtSim\recent.txt，不写仓库目录；测试换成临时文件。</summary>
        internal static string RecentPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "recent.txt");

        internal static List<string> RecentFiles()
        {
            try { return File.Exists(RecentPath) ? File.ReadAllLines(RecentPath).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList() : new List<string>(); }
            catch (IOException) { return new List<string>(); }
            catch (UnauthorizedAccessException) { return new List<string>(); }
        }

        /// <summary>记进最近工程（放最前）/ 从里面去掉。记不下来不影响打开、保存。</summary>
        internal static void Remember(string path, bool add)
        {
            string full = Path.GetFullPath(path);
            List<string> list = RecentFiles();
            list.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
            if (add) list.Insert(0, full);
            try { Directory.CreateDirectory(Path.GetDirectoryName(RecentPath)); File.WriteAllLines(RecentPath, list.Take(6)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void ExportPng(string name, Action<string> save)
        {
            using (var d = new SaveFileDialog { Filter = "PNG 图片 (*.png)|*.png", FileName = name, Title = "导出图片" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { save(d.FileName); SetNotice("已导出 " + Path.GetFileName(d.FileName), Theme.Green); }
                catch (System.Runtime.InteropServices.ExternalException ex) { SetNotice("导出失败：" + ex.Message, Theme.Red, MessageList.Failure); }
                catch (IOException ex) { SetNotice("导出失败：" + ex.Message, Theme.Red, MessageList.Failure); }
            }
        }
    }
}
