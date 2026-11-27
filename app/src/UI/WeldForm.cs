// 金属结构检测相控阵仿真页（bin\undt.dll，和仿真内核无关，没装内核也能用）：平板试块 / 对接焊缝 / 圆柱锻件端面，有楔块或接触式
//   左列：设置（工件 / 探头 / 缺陷 三页）+「恢复默认」、保存 / 导入配置（.utweld）
//   右边：截面成像（左上：S 扫 / TFM / 多视图 / 声场叠在工件截面几何上）| 三维视图（右上）；所选角度的 A 扫横着铺在下面。分隔条可拖，双击任意一块放大 / 还原
//   多视图「21 视图」（接触式「全视图」）：成像卡片左边小图墙（单击勾选参与融合、双击大图单看，都在内存里合、不调内核），右边融合大图；这时三维卡片临时收起
// 闭环：改参数 / 拖楔块 / 方向键 → 帧序号 +1、画面马上标灰（过期），三维、截面几何马上跟着变 → 后台线程算最新一帧（正在算的旧帧被取消，界面线程不等）
//       → 只收当前序号的帧：截面图、峰值、A 扫、三维截面贴图一起换；当前帧失败就撤下旧读数。拖十字光标、A 扫光标只在界面这边动（读数联动），不重算。
// 固定增益：0 dB = 探头局部坐标里 60° 声线上聚焦深度处 Φ2 横通孔的峰值（每种成像模式第一次用到时算一次，像仪器只标定一次）；也可按每帧最大值归一。
//          电子噪声的绝对 rms 也按这个参考孔的 FMC 峰值定（SPEC §7），开底面、放强缺陷时噪底不变。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Media.Media3D;

namespace UndtSim
{
    class WeldForm : Form
    {
        internal string file;   // 当前工程文件（.undt；打开的旧 .utweld 也记在这里，保存时另存为 .undt）；null = 新建未保存
        internal WeldSetup setup = new WeldSetup();
        internal readonly UndtEngine engine = new UndtEngine();
        internal readonly Scene3D scene = new Scene3D { Dock = DockStyle.Fill };
        internal readonly WeldView view = new WeldView { Dock = DockStyle.Fill };
        internal readonly AScanView ascan = new AScanView { Dock = DockStyle.Fill };
        internal readonly Segmented modeSeg = new Segmented("S 扫", "TFM", "多视图", "声场") { Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0) };
        internal readonly RButton viewButton = new RButton { FillColor = Theme.Fill, TextColor = Theme.Text, Font = Theme.Body,
            Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0), AccessibleName = "多视图选择" };
        readonly ToolStripMenuItem[] fusionItems = new ToolStripMenuItem[21], singleItems = new ToolStripMenuItem[21], presetItems = new ToolStripMenuItem[4];
        ToolStripMenuItem fusionMode;
        internal readonly Segmented layoutSeg = new Segmented("单图", "21 视图") { Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0) };
        internal readonly RButton allButton = new RButton { Text = "全选", FillColor = Theme.Fill, TextColor = Theme.Text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0) };
        internal readonly ViewGrid grid = new ViewGrid { Dock = DockStyle.Fill };
        SplitContainer imgSplit;              // 成像卡片里：左小图墙 | 右大图（单图时左边收起）
        internal bool noFusion;               // 小图墙上一个都没勾（「全不选」后再挑）：融合大图空着；配置里的 FusionMask 留着上一次的
        const string MixedHint = "纯单波型正演，当前视图包含其他波型";
        internal readonly Segmented dispSeg = new Segmented("包络", "射频") { Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0) };
        internal readonly Segmented gainSeg = new Segmented("固定", "归一") { Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0) };
        internal readonly NumBox rangeBox = new NumBox(40) { Min = 6, Max = 120, Integer = true };
        internal readonly Segmented tabs = new Segmented("工件", "探头", "缺陷");
        internal readonly TagLabel status = new TagLabel { Anchor = AnchorStyles.Left, Color = Theme.Muted };
        internal Card viewCard, sceneCard, ascanCard;
        internal UndtResult result;           // 正在显示的结果
        internal int frames;                  // 收到过几帧（测试用）
        internal int seq;                     // 帧序号：参数 / 位置每变一次 +1，后台只回写当前序号的帧
        internal bool stale;                  // 正在显示的结果过期了（画灰）
        internal readonly Dictionary<string, UndtResult> refs = new Dictionary<string, UndtResult>();   // 固定增益的 0 dB、电子噪声的基准：参考键 → 参考孔结果
        bool started, previewed;              // previewed：拖动中发过纯单波型预览帧，松手要按用户设置补一帧
        double lastMs;                        // 上一帧的耗时：超过 50 ms 时拖动中用纯单波型预览
        string engineError;                   // undt.dll 不能用的原因
        string loggedBackend;                 // 已写进日志的计算后端（CUDA / CPU）
        readonly TextBox log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f), WordWrap = false };
        internal Label paramNote, critNote, fsNote;   // critNote：临界角、自然折射角；fsNote：实际采样率（灰字）
        Panel pageHost;
        readonly Control[] pages = new Control[3];
        internal NumBox xBox, yBox, angleBox;
        internal NumBox[] gridBoxes = new NumBox[0];   // 成像范围 x0、x1、z0、z1、步长：自动适配时灰着、跟着显示自动值
        internal Segmented waveSeg;           // 探头页「主波型」：横波 / 纵波（接触式只有「纵波」一格）
        internal Segmented pieceSeg, wedgeSeg, shapeSeg, autoSeg;   // 工件类型、有无楔块、楔块外形、成像范围自动适配（测试拿来点）
        internal readonly List<NumBox> flawBoxes = new List<NumBox>();   // 缺陷页的输入框（测试拿来点焦点）
        SplitContainer body, topSplit, resultSplit;
        Control rangeField, dbLbl;
        internal int maxed = -1;              // 双击放大的那块：0 截面成像、1 三维、2 A 扫；-1 没有
        int look = LookSection;   // 默认剖切：钢板只留探头截面后面那半块，截面贴图在切面上看得见（不剖切时埋在钢板里）
        internal IconBar lookBar, layerBar;
        internal int hot = -1;                // 正在改的东西（输入框有焦点）：三维里洋红粗线标出来
        int hotCount;
        bool placed;
        Label fileLabel;
        internal RButton newButton;
        readonly System.Windows.Forms.Timer keyTimer = new System.Windows.Forms.Timer { Interval = 250 };   // 方向键：停下 0.25 s 再重算（几何马上跟着变）
        internal const int HotPlate = 0, HotGroove = 1, HotProbe = 2, HotPos = 3, HotFocus = 4, HotFlaw = 100;
        static readonly string[] Modes = { "sscan", "tfm", "multiview_tfm", "beam_field" };
        static readonly string[] Looks = { "着色 + 边线", "着色", "线框", "透明", "剖切（扫查面）" };
        const int LookShadedEdges = 0, LookShaded = 1, LookWire = 2, LookXRay = 3, LookSection = 4;
        static readonly Color SteelColor = Color.FromArgb(0xB4, 0xBE, 0xCA), EdgeColor = Color.FromArgb(0x5A, 0x6E, 0x82),
            WedgeColor = Color.FromArgb(0xD8, 0xC8, 0x9A), WedgeEdge = Color.FromArgb(0xA0, 0x8C, 0x5A), FlawColor = Color.FromArgb(0xE8, 0x5D, 0x04);

        internal string ModeKey { get { return Modes[modeSeg.Selected]; } }
        bool RfOn { get { return modeSeg.Selected == 0 && dispSeg.Selected == 1; } }
        bool FixedGain { get { return modeSeg.Selected < 3 && gainSeg.Selected == 0; } }
        /// <summary>多视图「21 视图 / 全视图」小图墙开着。</summary>
        internal bool GridOn { get { return modeSeg.Selected == 2 && layoutSeg.Selected == 1; } }
        /// <summary>参与融合的视图（「全不选」后为 0）。</summary>
        uint Fused { get { return noFusion ? 0 : setup.FusionViews; } }
        /// <summary>大图上显示的视图：单看那一个，否则融合。</summary>
        uint ShownViews { get { return setup.Single >= 0 ? setup.ActiveViews : Fused; } }

        public WeldForm(WeldSetup initial = null, string path = null)
        {
            if (initial != null) setup = initial;
            file = path;
            Text = Caption();
            Font = Theme.Body;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;   // 1366×768 或 125% 缩放的屏幕放不下默认尺寸
            Size = new Size(Math.Min(Theme.Px(1440), wa.Width), Math.Min(Theme.Px(860), wa.Height));
            MinimumSize = new Size(Math.Min(Theme.Px(1100), wa.Width), Math.Min(Theme.Px(640), wa.Height));
            Ios.Caption(this);
            ResizeBegin += (s, e) => Ios.Smooth(this, true);
            ResizeEnd += (s, e) => Ios.Smooth(this, false);
            Ios.Modern(log);
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(Theme.Px(8)) };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.Controls.Add(Header(), 0, 0);
            body = Split(Orientation.Vertical);
            body.FixedPanel = FixedPanel.Panel1;   // 拉大窗口时左栏宽度不变
            body.Panel1.Controls.Add(SettingsCard());
            body.Panel2.Controls.Add(Views());
            root.Controls.Add(body, 0, 1);
            Controls.Add(root);

            view.AngleClicked += a => { setup.Angle = a; angleBox.Value = a; Changed(); };
            view.ProbeMoved += x => { setup.X = x; xBox.Value = x; BuildProbe(); MarkStale(); Request(); };   // 拖着就发，内核只算最新一帧
            view.ProbeReleased += () => { if (previewed) { MarkStale(); Request(); } };   // 拖动中是纯单波型预览：松手按用户设置补一帧
            view.CursorMoved += () => { scene.Hold = view.Dragging; LinkAscan(); };
            view.MouseUp += (s, e) => scene.Hold = false;
            ascan.MouseUp += (s, e) => scene.Hold = false;
            ascan.EmptyText = "A 扫";
            ascan.CursorMoved += () =>
            {
                scene.Hold = ascan.Dragging;
                UndtResult r = result;
                if (r == null || r.RayT == null) return;
                double z = r.DepthAtTime(ascan.CursorTime * 1e-6);   // A 扫时刻 → 所选声线上的深度 → 截面光标
                view.CursorZ = z * 1e3;
                view.CursorX = (r.RayExitX + z * r.RayTan) * 1e3;
                view.Invalidate();
                view.Update();
                ShowInfo();
            };
            keyTimer.Tick += (s, e) => { keyTimer.Stop(); Changed(); };
            FormClosed += (s, e) => { keyTimer.Stop(); engine.Dispose(); };
            Shown += (s, e) =>
            {
                body.SplitterDistance = Theme.Px(372);
                body.Panel1MinSize = Theme.Px(300);
                PlacePanes();
                scene.Home();
                AppendLog("三维渲染：" + scene.Backend);
                Start();
            };
            FrameProbe();
            view.Setup = setup;
            ApplyMode();
            BuildScene();
        }

        // ---------------- 布局 ----------------

        // 顶栏：工程名 + 新建 / 打开 / 保存 …… 状态、仿真日志
        Control Header()
        {
            fileLabel = new Label { Text = ProjectName(), Font = Theme.Title, ForeColor = Theme.Text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Theme.Px(4), 0, Theme.Px(12), 0) };
            Func<string, RButton> button = t => new RButton { Text = t, FillColor = Theme.Fill, TextColor = Theme.Text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0) };
            newButton = button("新建 ⌄");
            var newMenu = Ios.Menu();
            for (int i = 0; i < WeldSetup.PieceKeys.Length; i++)
            {
                string key = WeldSetup.PieceKeys[i];
                newMenu.Items.Add(new ToolStripMenuItem(WeldSetup.PieceNames[i], null, (s, e) => NewProject(key)));
            }
            newButton.Click += (s, e) => newMenu.Show(newButton, new Point(0, newButton.Height));
            Disposed += (s, e) => newMenu.Dispose();
            var open = button("打开");
            open.Click += (s, e) => OpenProject();
            var save = button("保存");
            save.Click += (s, e) => SaveProject(false);
            var logBar = new IconBar(IconBar.Kind.Action, new[] { "仿真日志" }, new IconBar.IconPainter[] { Icons.Log }) { Anchor = AnchorStyles.Right, Margin = new Padding(Theme.Px(10), 0, 0, 0) };
            logBar.Changed += i => { using (var d = new LogSheet(log)) d.ShowDialog(this); };
            var h = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 7, BackColor = Theme.Back, Margin = new Padding(0, 0, 0, Theme.Px(4)) };
            foreach (int k in Enumerable.Range(0, 7)) h.ColumnStyles.Add(k == 4 ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
            h.Controls.Add(fileLabel, 0, 0);
            h.Controls.Add(newButton, 1, 0);
            h.Controls.Add(open, 2, 0);
            h.Controls.Add(save, 3, 0);
            h.Controls.Add(status, 5, 0);
            h.Controls.Add(logBar, 6, 0);
            return h;
        }

        static SplitContainer Split(Orientation o)
        {
            return new SoftSplit { Dock = DockStyle.Fill, Orientation = o, SplitterWidth = Theme.Px(10), BackColor = Theme.Back, Margin = Padding.Empty };
        }

        static IconBar Tools(string tip, IconBar.IconPainter icon)
        {
            return new IconBar(IconBar.Kind.Action, new[] { tip }, new[] { icon }) { BackColor = Theme.Panel, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        }

        Control SettingsCard()
        {
            var card = new Card("设置", tabs) { Dock = DockStyle.Fill };
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, Margin = Padding.Empty };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            pageHost = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty, BackColor = Theme.Panel };
            Ios.Modern(pageHost);
            BuildPages();
            tabs.Changed += k => ShowPage();
            tabs.Selected = 2;   // 默认缺陷页：最常改的
            var foot = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, Theme.Px(6), 0, 0) };
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            paramNote = new Label { ForeColor = Theme.Red, AutoSize = true, MaximumSize = new Size(Theme.Px(330), 0), Margin = new Padding(0, 0, 0, Theme.Px(6)), Anchor = AnchorStyles.Left };
            foot.Controls.Add(paramNote, 0, 0);
            foot.SetColumnSpan(paramNote, 2);
            var restore = new RButton { Text = "恢复默认", FillColor = Theme.Fill, TextColor = Theme.Text, AutoSize = true, Anchor = AnchorStyles.Left };
            restore.Click += (s, e) => LoadSetup(WeldSetup.New(setup.Piece));   // 回到当前工件类型的默认，不换工件
            foot.Controls.Add(restore, 0, 1);
            t.Controls.Add(pageHost, 0, 0);
            t.Controls.Add(foot, 0, 1);
            card.Controls.Add(t);
            return card;
        }

        void BuildPages()
        {
            pageHost.SuspendLayout();
            foreach (Control c in pageHost.Controls.Cast<Control>().ToList()) c.Dispose();
            flawBoxes.Clear();
            pages[0] = SpecimenPage();
            pages[1] = ProbePage();
            pages[2] = FlawPage();
            foreach (Control pg in pages) pageHost.Controls.Add(pg);
            ShowPage();
            pageHost.ResumeLayout(true);
        }

        void RebuildFlaws()
        {
            pageHost.SuspendLayout();
            pages[2].Dispose();
            flawBoxes.Clear();
            pages[2] = FlawPage();
            pageHost.Controls.Add(pages[2]);
            ShowPage();
            pageHost.ResumeLayout(true);
        }

        void ShowPage() { for (int i = 0; i < pages.Length; i++) if (pages[i] != null) pages[i].Visible = i == tabs.Selected; }

        // ---- 参数行（名字 | 空白 | 输入框 | 单位，输入框和单位靠右成一列；小标题是不折叠的组头） ----

        static TableLayoutPanel Grid()
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, Padding = new Padding(Theme.Px(4), 0, Theme.Px(2), Theme.Px(6)) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return grid;
        }

        static Label Lbl(string text, Color color, int minWidth = 0)
        {
            return new Label { Text = text, ForeColor = color, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(6), 0), MinimumSize = new Size(minWidth, 0) };
        }

        static Label Sep(string s) { var l = Lbl(s, Theme.Muted); l.Margin = new Padding(Theme.Px(2), 0, Theme.Px(6), 0); return l; }

        static TableLayoutPanel Line(Label name, params Control[] items)
        {
            var t = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty, ColumnCount = items.Length + 2, RowCount = 1 };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (Control x in items) t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.Controls.Add(name, 0, 0);
            for (int k = 0; k < items.Length; k++) t.Controls.Add(items[k], k + 2, 0);
            return t;
        }

        static void Head(TableLayoutPanel g, ref int row, string text)
        {
            var h = new GroupHeader(text) { Foldable = false, Rule = row != 0, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty };
            g.Controls.Add(h, 0, row++);
            g.SetColumnSpan(h, 4);
        }

        NumBox Num(double v, double min, double max, Action<double> set, bool integer = false)
        {
            var b = new NumBox(v) { Min = min, Max = max, Integer = integer };
            b.ValueChanged += (s, e) => { set(b.Value); Changed(); };
            return b;
        }

        Field Box(NumBox b, int width, int tag)
        {
            if (tag >= 0) { b.Enter += (s, e) => Hot(tag); b.Leave += (s, e) => Unhot(); }
            var f = new Field(b) { Width = Theme.Px(width), Anchor = AnchorStyles.Right, Margin = new Padding(0, Theme.Px(2), Theme.Px(4), Theme.Px(2)) };
            f.Height = f.GetPreferredSize(Size.Empty).Height;
            return f;
        }

        NumBox Row(TableLayoutPanel g, ref int row, string name, string unit, double v, double min, double max, Action<double> set, int tag, bool integer = false)
        {
            NumBox b = Num(v, min, max, set, integer);
            g.Controls.Add(Lbl(name, Theme.Label), 0, row);
            g.Controls.Add(Box(b, 88, tag), 2, row);
            g.Controls.Add(Lbl(unit, Theme.Muted, Theme.Px(36)), 3, row++);
            return b;
        }

        // 两项并排：「位置  x [ ] z [ ] mm」
        void Pair(TableLayoutPanel g, ref int row, string name, string first, NumBox a, string sep, NumBox b, string unit, int tag)
        {
            var items = new List<Control>();
            if (first.Length > 0) items.Add(Lbl(first, Theme.Muted));
            items.AddRange(new Control[] { Box(a, 64, tag), Sep(sep), Box(b, 64, tag) });
            var line = Line(Lbl(name, Theme.Label), items.ToArray());
            g.Controls.Add(line, 0, row);
            g.SetColumnSpan(line, 3);
            g.Controls.Add(Lbl(unit, Theme.Muted, Theme.Px(36)), 3, row++);
        }

        // 多选一：分段切换。name 为空时整行给分段（组头就是名字）
        Segmented Choice(TableLayoutPanel g, ref int row, string name, string[] items, int sel, Action<int> set)
        {
            var seg = new Segmented(items) { Anchor = name == null ? AnchorStyles.Left : AnchorStyles.Right, Margin = new Padding(0, Theme.Px(2), Theme.Px(4), Theme.Px(4)) };
            seg.Set(sel);
            seg.Changed += i => { set(i); Changed(); };
            if (name == null) { g.Controls.Add(seg, 0, row); g.SetColumnSpan(seg, 4); }
            else { g.Controls.Add(Lbl(name, Theme.Label), 0, row); g.Controls.Add(seg, 1, row); g.SetColumnSpan(seg, 3); }
            row++;
            return seg;
        }

        // 一行灰字（整行宽，会折行）
        static Label Note(TableLayoutPanel g, ref int row, string text)
        {
            var l = new Label { Text = text, ForeColor = Theme.Muted, AutoSize = true, MaximumSize = new Size(Theme.Px(320), 0), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 0, Theme.Px(4)) };
            g.Controls.Add(l, 0, row);
            g.SetColumnSpan(l, 4);
            row++;
            return l;
        }

        // 开关 + 数值：「楔块混响 [关|开] [−30] dB」，关着时数值框灰掉
        void Toggle(TableLayoutPanel g, ref int row, string name, bool on, Action<bool> setOn, double v, double min, double max, Action<double> set, string unit)
        {
            NumBox b = Num(v, min, max, set);
            Field f = Box(b, 56, -1);
            f.Enabled = on;
            var seg = new Segmented("关", "开") { Anchor = AnchorStyles.Left, Margin = new Padding(0, Theme.Px(2), Theme.Px(6), Theme.Px(4)) };
            seg.Set(on ? 1 : 0);
            seg.Changed += i => { setOn(i == 1); f.Enabled = i == 1; Changed(); };
            var line = Line(Lbl(name, Theme.Label), seg, f);
            g.Controls.Add(line, 0, row);
            g.SetColumnSpan(line, 3);
            g.Controls.Add(Lbl(unit, Theme.Muted, Theme.Px(36)), 3, row++);
        }

        Control SpecimenPage()
        {
            var g = Grid();
            int row = 0;
            WeldSetup s = setup;
            Head(g, ref row, "工件类型");
            pieceSeg = Choice(g, ref row, null, WeldSetup.PieceNames, Array.IndexOf(WeldSetup.PieceKeys, s.Piece), i => Restructure(() => s.ApplyPiece(WeldSetup.PieceKeys[i]), true));
            if (s.Piece == "plate")
            {
                Head(g, ref row, "试块");
                Row(g, ref row, "宽", "mm", s.BlockW, 20, 1000, v => s.BlockW = v, HotPlate);
                Row(g, ref row, "长", "mm", s.BlockL, 20, 2000, v => s.BlockL = v, HotPlate);
                Row(g, ref row, "厚 T", "mm", s.T, 3, 600, v => s.T = v, HotPlate);
            }
            else if (s.IsForging)
            {
                Head(g, ref row, "锻件（端面扫查）");
                Row(g, ref row, "外径 D", "mm", s.D, 20, 1200, v => s.D = v, HotPlate);
                Row(g, ref row, "高度 T", "mm", s.T, 3, 600, v => s.T = v, HotPlate);
            }
            else
            {
                Head(g, ref row, "板厚");
                Row(g, ref row, "板厚 T", "mm", s.T, 3, 100, v => s.T = v, HotPlate);
                Head(g, ref row, "单 V 坡口");
                Row(g, ref row, "坡口半角", "°", s.Bevel, 5, 60, v => s.Bevel = v, HotGroove);
                Row(g, ref row, "根部间隙", "mm", s.Gap, 0, 10, v => s.Gap = v, HotGroove);
                Row(g, ref row, "钝边", "mm", s.Land, 0, 20, v => s.Land = v, HotGroove);
            }
            Head(g, ref row, "材料");
            Choice(g, ref row, null, WeldSetup.MaterialNames, s.Material, i => s.Material = i);
            Head(g, ref row, "晶粒散斑");
            Choice(g, ref row, null, WeldSetup.SpeckleNames, s.Speckle, i => s.Speckle = i);
            Head(g, ref row, "回波与噪声");
            Choice(g, ref row, "底面回波", new[] { "关", "开" }, s.Backwall ? 1 : 0, i => s.Backwall = i == 1);
            Choice(g, ref row, "波型", new[] { "全波型", "纯单波型" }, s.AllModes ? 0 : 1, i => s.AllModes = i == 0);
            Row(g, ref row, "底面粗糙度", "µm", s.Roughness, 0, 500, v => s.Roughness = v, -1);
            if (s.HasWedge) Toggle(g, ref row, "楔块混响", s.Reverb, v => s.Reverb = v, s.ReverbDb, -80, 0, v => s.ReverbDb = v, "dB");
            Toggle(g, ref row, "电子信噪比", s.Noise, v => s.Noise = v, s.SnrDb, 0, 80, v => s.SnrDb = v, "dB");
            // 成像范围：自动适配时灰着、显示自动值（Changed 里跟着刷新）；切到自定义从当前自动值开始改
            Head(g, ref row, "成像范围");
            autoSeg = Choice(g, ref row, "自动适配", new[] { "关", "开" }, s.AutoGrid ? 1 : 0, i => Restructure(() =>
            {
                double[] a = s.Area;
                s.AutoGrid = i == 1;
                if (!s.AutoGrid) { s.GridX0 = a[0]; s.GridX1 = a[1]; s.GridZ0 = a[2]; s.GridZ1 = a[3]; s.GridStep = a[4]; }
            }, false));
            double[] r = s.Area;
            gridBoxes = new[]
            {
                Num(r[0], -2000, 2000, v => s.GridX0 = v), Num(r[1], -2000, 2000, v => s.GridX1 = v),
                Num(r[2], 0, 1200, v => s.GridZ0 = v), Num(r[3], 0, 1200, v => s.GridZ1 = v),
            };
            Pair(g, ref row, "", "x", gridBoxes[0], "~", gridBoxes[1], "mm", -1);
            Pair(g, ref row, "", "z", gridBoxes[2], "~", gridBoxes[3], "mm", -1);
            gridBoxes = gridBoxes.Concat(new[] { Row(g, ref row, "网格步长", "mm", r[4], 0.05, 5, v => s.GridStep = v, -1) }).ToArray();
            foreach (NumBox b in gridBoxes) b.Parent.Enabled = !s.AutoGrid;
            return g;
        }

        /// <summary>改了会增减设置行的选项（工件类型、有无楔块、自动成像范围）：改 setup，下一轮消息再重建设置页（不在 Segmented 自己的事件里拆掉它）；
        /// reframe：三维视角对准新工件。Changed 由 Choice 接着调。</summary>
        void Restructure(Action change, bool reframe)
        {
            change();
            SyncTitle();   // 换工件类型时未命名工程的名字跟着变
            view.CursorX = view.CursorZ = double.NaN;   // 网格变了，光标回到下一帧的峰值上
            BeginInvoke((Action)(() => { BuildPages(); if (reframe) { FrameProbe(); scene.Home(); } }));
        }

        Control ProbePage()
        {
            var g = Grid();
            int row = 0;
            WeldSetup s = setup;
            Head(g, ref row, "阵元");
            Row(g, ref row, "阵元数", "", s.Elements, 1, 128, v => s.Elements = (int)v, HotProbe, true);
            Row(g, ref row, "间距", "mm", s.Pitch, 0.05, 10, v => s.Pitch = v, HotProbe);
            Row(g, ref row, "宽度", "mm", s.ElemWidth, 0.05, 10, v => s.ElemWidth = v, HotProbe);
            Row(g, ref row, "长度", "mm", s.Length, 0, 50, v => s.Length = v, HotProbe);
            Head(g, ref row, "激励");
            Row(g, ref row, "中心频率", "MHz", s.Freq, 0.2, 20, v => s.Freq = v, -1);
            Row(g, ref row, "带宽", "%", s.Band, 10, 150, v => s.Band = v, -1);
            fsNote = Note(g, ref row, fsNote != null ? fsNote.Text : "采样率 自动");   // 内核按频带自动选，算完写实际值
            Head(g, ref row, "楔块");
            // 无楔块 = 接触式：扇扫换成对称 −45° ~ 45°、A 扫 0°；换回有楔块恢复 35° ~ 75°、60°
            wedgeSeg = Choice(g, ref row, "楔块", new[] { "有", "无（接触式）" }, s.HasWedge ? 0 : 1, i => Restructure(() => s.SetWedge(i == 0), false));
            critNote = null;
            if (s.HasWedge)
            {
                g.Controls.Add(Lbl("外形", Theme.Label), 0, row++);   // 四格放在名字后面超出左栏：分段另起一行占满
                shapeSeg = Choice(g, ref row, null, WeldSetup.ShapeNames, s.WedgeShape, i => s.WedgeShape = i);
                Choice(g, ref row, "材料", WeldSetup.WedgeNames, s.WedgeMat, i => s.WedgeMat = i);
                waveSeg = Choice(g, ref row, "主波型", new[] { "横波", "纵波" }, s.Wave == "L" ? 1 : 0, i => s.Wave = i == 1 ? "L" : "T");   // 楔块里始终纵波激励
                Row(g, ref row, "倾角", "°", s.WedgeAngle, 0, 60, v => s.WedgeAngle = v, HotProbe);
                critNote = Note(g, ref row, s.CriticalNote());
                Row(g, ref row, "高度", "mm", s.WedgeHeight, 2, 60, v => s.WedgeHeight = v, HotProbe);
                Pair(g, ref row, "端距", "前", Num(s.WedgeFront, 0, 100, v => s.WedgeFront = v), "后", Num(s.WedgeBack, 0, 100, v => s.WedgeBack = v), "mm", HotProbe);
            }
            else waveSeg = Choice(g, ref row, "主波型", new[] { "纵波" }, 0, i => { });   // 接触式只有纵波（锁定）
            Head(g, ref row, "位置");
            xBox = Num(Math.Round(s.X, 2), -2000, 2000, v => s.X = v);   // 不在框里夹上下限：超出时 Changed 夹到焊趾 / 工件边（楔块前端不压过焊趾），框里显示夹过的值
            yBox = Num(Math.Round(s.Y, 2), -2000, 2000, v => s.Y = v);   // 同上，Changed 夹到工件上（锻件 −R ~ R）
            Pair(g, ref row, "", "x", xBox, "y", yBox, "mm", HotPos);
            Head(g, ref row, "扇扫");
            double amin = s.HasWedge ? 0 : -89;
            Pair(g, ref row, "角度", "", Num(s.A0, amin, 89, v => s.A0 = v), "~", Num(s.A1, amin, 89, v => s.A1 = v), "°", HotFocus);
            Row(g, ref row, "步长", "°", s.AStep, 0.1, 10, v => s.AStep = v, -1);
            Row(g, ref row, "聚焦深度", "mm", s.Focus, 1, 1200, v => s.Focus = v, HotFocus);
            angleBox = Row(g, ref row, "A 扫角度", "°", s.Angle, amin, 89, v => s.Angle = v, HotFocus);
            return g;
        }

        // 缺陷页：每个缺陷一组（开关 + 名称 · 类型 + 删除），下面是这种缺陷的参数；最后「＋ 新增缺陷」
        Control FlawPage()
        {
            var g = Grid();
            int row = 0;
            WeldSetup s = setup;
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                int tag = HotFlaw + k;
                var on = new OnOff { On = f.On, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(8), 0) };
                on.Changed += () => { f.On = on.On; Changed(); };
                // 「#4 气孔」已含类型词，不再拼「 · 气孔」
                var name = new Label { Text = f.Id.Contains(f.KindName) ? f.Id : f.Id + " · " + f.KindName, Font = Theme.Bold, ForeColor = Theme.Text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
                var del = Tools("删除这个缺陷", Cross);
                del.Anchor = AnchorStyles.Right;
                del.Changed += i => { s.Flaws.Remove(f); RebuildFlaws(); Changed(); };
                if (k > 0)
                {
                    var rule = new Panel { Height = 1, BackColor = Theme.Border, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, Theme.Px(8), 0, Theme.Px(6)) };
                    g.Controls.Add(rule, 0, row);
                    g.SetColumnSpan(rule, 4);
                    row++;
                }
                var head = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, Theme.Px(2)) };
                head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                head.Controls.Add(on, 0, 0);
                head.Controls.Add(name, 1, 0);
                head.Controls.Add(del, 2, 0);
                g.Controls.Add(head, 0, row);
                g.SetColumnSpan(head, 4);
                row++;
                Func<double, double, double, Action<double>, NumBox> num = (v, min, max, set) => { NumBox b = Num(v, min, max, set); flawBoxes.Add(b); return b; };
                if (f.Type == "polyline") Vertices(g, ref row, f, tag);
                else if (f.Type == "notch")
                {
                    flawBoxes.Add(Row(g, ref row, "位置 x", "mm", f.X, -600, 600, v => f.X = v, tag));
                    Choice(g, ref row, "槽口", new[] { "上表面", "底面" }, f.Bottom ? 1 : 0, i => f.Bottom = i == 1);
                }
                else Pair(g, ref row, "位置", "x", num(f.X, -600, 600, v => f.X = v), "z", num(f.Z, 0, 1200, v => f.Z = v), "mm", tag);
                if (f.Type == "sdh" || f.Type == "pore") flawBoxes.Add(Row(g, ref row, "半径", "mm", f.Size, 0.05, 20, v => f.Size = v, tag));
                if (f.Type == "fbh")
                {
                    flawBoxes.Add(Row(g, ref row, "直径", "mm", f.Size, 0.1, 50, v => f.Size = v, tag));
                    flawBoxes.Add(Row(g, ref row, "倾角", "°", f.Angle, -90, 90, v => f.Angle = v, tag));
                }
                if (f.Type == "crack")
                {
                    flawBoxes.Add(Row(g, ref row, "长度", "mm", f.Size, 0.1, 50, v => f.Size = v, tag));
                    flawBoxes.Add(Row(g, ref row, "方向角", "°", f.Angle, -180, 180, v => f.Angle = v, tag));
                }
                if (f.Type == "notch")
                {
                    flawBoxes.Add(Row(g, ref row, "深度", "mm", f.Size, 0.1, 50, v => f.Size = v, tag));
                    flawBoxes.Add(Row(g, ref row, "宽度", "mm", f.Width, 0.05, 20, v => f.Width = v, tag));
                }
                if (f.Type == "crack" || f.Type == "polyline") Choice(g, ref row, "尖端衍射", new[] { "关", "开" }, f.Tip ? 1 : 0, i => f.Tip = i == 1);
                if (f.Point) flawBoxes.Add(Row(g, ref row, f.Type == "pore" ? "球心 y" : "中心 y", "mm", f.Y0, -600, 2000, v => f.Y0 = v, tag));
                else Pair(g, ref row, s.IsWeld ? "沿焊缝" : "沿长度", "y", num(f.Y0, -600, 2000, v => f.Y0 = v), "~", num(f.Y1, -600, 2000, v => f.Y1 = v), "mm", tag);
            }
            var add = new RButton { Text = "＋ 新增缺陷", FillColor = Theme.Fill, TextColor = Theme.Accent, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, Theme.Px(10), 0, Theme.Px(6)) };
            add.Click += (o, e) =>
            {
                var m = Ios.Menu();
                for (int k = 0; k < WeldFlaw.Kinds.Length; k++) { int j = k; m.Items.Add(WeldFlaw.KindNames[k]).Click += (s2, e2) => AddFlaw(j); }
                m.Show(add, new Point(0, add.Height + Theme.Px(2)));
            };
            g.Controls.Add(add, 0, row);
            g.SetColumnSpan(add, 4);
            return g;
        }

        // 折线裂纹的顶点：一行字「x,z; x,z; …」（mm），回车或离开生效；写错了底部红字、不发给内核
        void Vertices(TableLayoutPanel g, ref int row, WeldFlaw f, int tag)
        {
            var tb = new TextBox { Text = f.Vertices };
            var field = new Field(tb) { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, Theme.Px(2), Theme.Px(4), Theme.Px(2)) };
            field.Height = field.GetPreferredSize(Size.Empty).Height;
            Action commit = () => { if (tb.Text != f.Vertices) { f.Vertices = tb.Text; Changed(); } };
            tb.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { commit(); e.SuppressKeyPress = true; } };
            tb.Leave += (s, e) => { commit(); Unhot(); };
            tb.Enter += (s, e) => Hot(tag);
            g.Controls.Add(Lbl("顶点", Theme.Label), 0, row);
            g.Controls.Add(field, 1, row);
            g.SetColumnSpan(field, 2);
            g.Controls.Add(Lbl("mm", Theme.Muted, Theme.Px(36)), 3, row++);
        }

        internal void AddFlaw(int kind)
        {
            int n = setup.Flaws.Select(x => { int v; return int.TryParse(x.Id.TrimStart('#').Split(' ')[0], out v) ? v : 0; }).DefaultIfEmpty(0).Max() + 1;
            string type = WeldFlaw.Kinds[kind];
            double y = setup.Y;
            var f = new WeldFlaw
            {
                Id = "#" + n + " " + WeldFlaw.KindNames[kind], Type = type, X = 0, Z = Math.Round(setup.T / 2, 1), Angle = type == "fbh" ? 0 : 90, Width = 0.5, Bottom = true,
                Size = type == "crack" || type == "fbh" ? 3 : type == "notch" ? 2 : 1,
                Y0 = type == "pore" || type == "fbh" ? y : Math.Max(setup.YMin, y - 20), Y1 = Math.Min(setup.YMax, y + 20),
                Vertices = "-1,8; 0,10; 0.5,12",
            };
            setup.Flaws.Add(f);
            RebuildFlaws();
            tabs.Selected = 2;
            Changed();
        }

        // 右边：上面截面成像 | 三维，下面 A 扫
        Control Views()
        {
            var export = Tools("导出图片", Icons.Export);
            export.Changed += i => ExportPng("截面成像.png", path => { using (var b = new Bitmap(view.Width, view.Height)) { view.DrawToBitmap(b, view.ClientRectangle); b.Save(path); } });
            rangeField = new Field(rangeBox) { Size = new Size(Theme.Px(48), Theme.Px(28)), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Theme.Px(2), 0) };
            dbLbl = Lbl("dB", Theme.Muted);
            var head = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Theme.Panel, Margin = Padding.Empty };
            new ToolTip().SetToolTip(rangeBox, "动态范围");   // 不写「范围」两个字：标题栏给峰值读数留地方
            var viewMenu = ViewMenu();
            viewButton.ContextMenuStrip = viewMenu;
            viewButton.Click += (s, e) => viewButton.ContextMenuStrip.Show(viewButton, new Point(0, viewButton.Height));
            Disposed += (s, e) => viewMenu.Dispose();
            head.Controls.AddRange(new Control[] { modeSeg, viewButton, layoutSeg, allButton, dispSeg, gainSeg, rangeField, dbLbl, export });
            viewCard = new Card("截面成像", head) { Dock = DockStyle.Fill, InfoKey = "峰值" };
            imgSplit = Split(Orientation.Vertical);
            imgSplit.BackColor = Theme.Panel;   // 在卡片里面：分隔的空隙和卡片一样白，不画成一道灰条
            imgSplit.Panel1.Controls.Add(grid);
            imgSplit.Panel2.Controls.Add(view);
            imgSplit.Panel1Collapsed = true;
            viewCard.Controls.Add(imgSplit);
            // 小图墙：单击勾选 / 取消参与融合（大图回到融合）；双击单看，先撤回双击第一下的勾选（同 TPAC MainForm）
            grid.Toggled += k => SetFusion(Fused ^ (1u << result.ViewIds[k]));
            grid.Picked += k => { SetFusion(Fused ^ (1u << result.ViewIds[k])); SelectViews(result.ViewIds[k]); };
            allButton.Click += (s, e) => SetFusion(Fused == setup.LegalViews ? 0 : setup.LegalViews);
            layoutSeg.Changed += i =>
            {
                SetLayout();
                if (GridOn && (result == null || result.Views == null)) { MarkStale(); Request(); }   // 要分图（want_views）：FMC 命中缓存
                else ApplyViews();
            };
            modeSeg.Changed += i => { ApplyMode(); MarkStale(); Request(); };
            dispSeg.Changed += i => { MarkStale(); Request(); };   // 射频要内核按 display = rf 出图
            gainSeg.Changed += i => Redraw();
            rangeBox.ValueChanged += (s, e) => Redraw();

            // 三维：显示方式、视角、导出在标题栏右边，图层开关在左下
            lookBar = new IconBar(IconBar.Kind.Radio, Looks, new IconBar.IconPainter[] { Icons.ShadedEdges, Icons.Shaded, Icons.Wire, Icons.XRay, Icons.Section }) { Margin = new Padding(0, 0, Theme.Px(8), 0) };
            lookBar.Selected = look;
            lookBar.Changed += i => { look = i; BuildScene(); };
            var presets = new[] { Tuple.Create(-30.0, 16.0), Tuple.Create(0.0, 0.0), Tuple.Create(0.0, 89.0), Tuple.Create(90.0, 0.0) };
            var viewBar = new IconBar(IconBar.Kind.Action, new[] { "等轴", "正视（看扫查截面）", "俯视", "侧视", "复位（对准探头）" }, new IconBar.IconPainter[] { Icons.Iso, Icons.Front, Icons.Top, Icons.Side, Icons.Fit }) { Margin = new Padding(0, 0, Theme.Px(8), 0) };
            viewBar.Changed += i => { if (i < presets.Length) scene.View(presets[i].Item1, presets[i].Item2); else { FrameProbe(); scene.Home(); } };
            var shot = Tools("导出图片", Icons.Export);
            shot.Changed += i => ExportPng("三维.png", path => { using (var b = scene.Snapshot()) b.Save(path); });
            var views = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Panel };
            views.Controls.AddRange(new Control[] { lookBar, viewBar, shot });
            views.Size = views.GetPreferredSize(Size.Empty);
            sceneCard = new Card("三维视图", views) { Dock = DockStyle.Fill };
            var sc = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, Margin = Padding.Empty };
            sc.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            sc.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sc.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            sc.Controls.Add(scene, 0, 0);
            scene.Leave += (s, e) => Unhot();
            var layerIds = new[] { new[] { Scene3D.Specimen, Scene3D.Edges }, new[] { Scene3D.Probe, Scene3D.Wedge }, new[] { Scene3D.Defect }, new[] { Scene3D.Result } };
            layerBar = new IconBar(IconBar.Kind.Toggle, new[] { "钢板", "探头", "缺陷", "截面图像" }, new IconBar.IconPainter[] { Icons.Block, Icons.Probe, Icons.Defect, Icons.Slice })
                { Anchor = AnchorStyles.Left, Margin = new Padding(0, Theme.Px(8), 0, 0) };
            for (int k = 0; k < 4; k++) layerBar.SetOn(k, true);
            layerBar.Changed += k => { foreach (int id in layerIds[k]) scene.ShowLayer(id, layerBar.IsOn(k)); };
            sc.Controls.Add(layerBar, 0, 1);
            sceneCard.Controls.Add(sc);

            ascanCard = new Card("A 扫") { Dock = DockStyle.Fill, InfoKey = "深度" };
            ascanCard.Controls.Add(ascan);

            topSplit = Split(Orientation.Vertical);
            topSplit.Panel1.Controls.Add(viewCard);
            topSplit.Panel2.Controls.Add(sceneCard);
            resultSplit = Split(Orientation.Horizontal);
            resultSplit.Panel1.Controls.Add(topSplit);
            resultSplit.Panel2.Controls.Add(ascanCard);
            // 双击放大 / 还原：视图里面、卡片标题栏都行
            view.DoubleClick += (s, e) => ToggleMax(0);
            viewCard.DoubleClick += (s, e) => ToggleMax(0);
            scene.DoubleClicked += () => ToggleMax(1);
            sceneCard.DoubleClick += (s, e) => ToggleMax(1);
            ascan.DoubleClick += (s, e) => ToggleMax(2);
            ascanCard.DoubleClick += (s, e) => ToggleMax(2);
            return resultSplit;
        }

        ContextMenuStrip ViewMenu()
        {
            var menu = Ios.Menu();
            menu.ShowCheckMargin = true;
            fusionMode = new ToolStripMenuItem("多视图融合", null, (s, e) => SelectViews(-1));
            menu.Items.Add(fusionMode);

            ContextMenuStrip Submenu(string label)
            {
                var sub = Ios.Menu();
                sub.ShowCheckMargin = true;
                menu.Items.Add(new ToolStripMenuItem(label) { DropDown = sub });
                return sub;
            }
            var fusion = Submenu("参与融合");
            string[] presets = { "默认横波 (4)", "横波+端角转换 (6)", "默认纵波 (4)", "全部 21 视图" };
            uint[] masks = { WeldSetup.DefaultT, WeldSetup.CornerT, WeldSetup.DefaultL, WeldSetup.AllViews };
            for (int i = 0; i < masks.Length; i++)
            {
                uint mask = masks[i];
                presetItems[i] = new ToolStripMenuItem(presets[i], null, (s, e) => SelectViews(-1, mask));
                fusion.Items.Add(presetItems[i]);
            }
            fusion.Items.Add(new ToolStripSeparator());
            for (int i = 0; i < WeldSetup.ViewNames.Length; i++)
            {
                uint bit = 1u << i;
                fusionItems[i] = new ToolStripMenuItem(WeldSetup.ViewNames[i], null, (s, e) => SelectViews(-1, Fused ^ bit));
                fusion.Items.Add(fusionItems[i]);
            }
            // 只拦勾选项触发的关闭；键盘 Esc、点菜单外、选单视图仍正常关闭。
            ToolStripDropDownClosingEventHandler keepChecks = (s, e) =>
            {
                if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked && fusion.Visible &&
                    fusionItems.Any(item => item.Selected)) e.Cancel = true;
            };
            fusion.Closing += keepChecks;
            menu.Closing += keepChecks;

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("单视图直看") { Enabled = false });
            void Singles(string group, params int[] ids)
            {
                var sub = Submenu(group);
                foreach (int id in ids)
                {
                    singleItems[id] = new ToolStripMenuItem(WeldSetup.ViewNames[id], null, (s, e) => SelectViews(id));
                    sub.Items.Add(singleItems[id]);
                }
            }
            Singles("直射", 0, 1, 6);
            Singles("半跨与转换", 10, 9, 8, 2, 3, 4, 5, 7);
            Singles("全跨", 20, 19, 17, 18, 16, 15, 14, 13, 12, 11);
            return menu;
        }

        void SelectViews(int single, uint? mask = null)
        {
            if (mask == 0) return;
            setup.SingleView = single;
            if (mask.HasValue) { setup.FusionMask = mask.Value; noFusion = false; }
            ApplyViews();
        }

        /// <summary>参与融合的集合换成 mask（0 = 一个都不选，只在小图墙上），大图回到融合。</summary>
        void SetFusion(uint mask)
        {
            noFusion = mask == 0;
            if (mask != 0) setup.FusionMask = mask;
            setup.SingleView = -1;
            ApplyViews();
        }

        /// <summary>勾选 / 单看变了：手里有这一帧的分图（小图墙）就在内存里逐像素取大立即换图（不调内核）；没有就重算。</summary>
        void ApplyViews()
        {
            SyncViewMenu();
            UndtResult r = result;
            if (r != null && r.Views != null && !stale) { result = r.Fuse(ShownViews); Redraw(); return; }
            MarkStale();
            Request();
        }

        void SyncViewMenu()
        {
            if (fusionMode == null) return;
            bool multi = modeSeg.Selected == 2;
            viewButton.Visible = layoutSeg.Visible = multi;
            allButton.Visible = GridOn;
            viewButton.Text = (noFusion && setup.Single < 0 ? "融合 (0)" : setup.ViewSummary) + " ⌄";
            viewButton.Size = new Size(TextRenderer.MeasureText(viewButton.Text, viewButton.Font).Width + Theme.Px(12), Theme.Px(26));
            layoutSeg.SetItem(1, setup.HasWedge ? "21 视图" : "全视图");
            allButton.Text = Fused == setup.LegalViews ? "全不选" : "全选";
            fusionMode.Checked = setup.Single < 0;
            uint mask = Fused, legal = setup.LegalViews;
            for (int i = 0; i < fusionItems.Length; i++)
            {
                uint bit = 1u << i;
                fusionItems[i].Checked = (mask & bit) != 0;
                fusionItems[i].Enabled = mask != bit;
                fusionItems[i].Visible = singleItems[i].Visible = (legal & bit) != 0;   // 接触式只有 L-L、L-LL、LL-LL
                singleItems[i].Checked = setup.Single == i;
            }
            for (int i = 0; i < presetItems.Length; i++) presetItems[i].Visible = setup.HasWedge || i == 2;
            bool mixed = multi && !setup.AllModes && (ShownViews & ~(setup.WaveIn == "T" ? WeldSetup.DefaultT : WeldSetup.DefaultL)) != 0;
            if (mixed && status.Color != Theme.Red) SetStatus(MixedHint, Theme.Orange);
            else if (!mixed && status.Text == MixedHint) SetStatus("", Theme.Muted);
        }

        // S 扫才有「包络 | 射频」；声场只按每帧归一（没有参考孔）；多视图才有「单图 | 21 视图」
        void ApplyMode()
        {
            int m = modeSeg.Selected;
            SetLayout();
            dispSeg.Visible = m == 0;
            gainSeg.Visible = m < 3;
            ascan.EmptyText = m == 3 ? "声场没有 A 扫" : "A 扫";
        }

        /// <summary>小图墙开 / 关：成像卡片左右分栏（左小图、右大图），开着时三维卡片收起、成像占满上半边（照 TPAC Arrange），关了还原。
        /// 关的时候「全不选」那种空融合退回原来的勾选。</summary>
        void SetLayout()
        {
            bool on = GridOn;
            if (!on) noFusion = false;
            SyncViewMenu();
            if (imgSplit == null || imgSplit.Panel1Collapsed == !on) return;
            imgSplit.Panel1Collapsed = !on;
            ShowPanes();
            if (on && imgSplit.Width > Theme.Px(200)) imgSplit.SplitterDistance = imgSplit.Width / 2;   // 分隔条能拖
            ShowGrid();
        }

        internal void ToggleMax(int which) { maxed = maxed == which ? -1 : which; ShowPanes(); }

        // 哪几块收起：放大的那块占满；没放大、开着小图墙时三维收起（21 张小图 + 大图半张卡片放不下）
        void ShowPanes()
        {
            bool b1 = maxed >= 0, t1 = maxed == 1, t2 = maxed == 0 || maxed < 0 && GridOn, r1 = maxed == 2, r2 = maxed == 0 || maxed == 1;
            Ios.Relayout(this, () => { Collapse(body, b1, false); Collapse(topSplit, t1, t2); Collapse(resultSplit, r1, r2); PlacePanes(); scene.Fit(); }, false);
            if (Visible) BeginInvoke((Action)scene.Fit);
        }

        /// <summary>两边各收不收起。两边不能同时收起：先展开要展开的那边，再收。</summary>
        static void Collapse(SplitContainer sp, bool p1, bool p2)
        {
            if (!p1) sp.Panel1Collapsed = false;
            if (!p2) sp.Panel2Collapsed = false;
            if (p1) sp.Panel1Collapsed = true;
            if (p2) sp.Panel2Collapsed = true;
        }

        // 第一次显示时：截面成像占上面的 56%，A 扫占整个右边高度的 36%
        void PlacePanes()
        {
            if (placed || maxed >= 0 || !Visible || topSplit.Width < Theme.Px(200) || resultSplit.Height < Theme.Px(200)) return;
            topSplit.SplitterDistance = topSplit.Width * 56 / 100;
            resultSplit.SplitterDistance = resultSplit.Height * 64 / 100;
            placed = true;
        }

        // ---------------- 参数 → 几何、内核 ----------------

        /// <summary>界面打开后：undt.dll 不能用就只看几何；否则发第一帧。</summary>
        void Start()
        {
            engineError = UndtEngine.Check();
            if (engineError != null) { SetStatus(engineError, Theme.Red); view.EmptyText = engineError; view.Invalidate(); return; }
            started = true;
            SetStatus("仿真中…", Theme.Muted);
            view.EmptyText = "仿真中…";
            Changed();
        }

        /// <summary>参数改了：夹探头位置和 A 扫角度、检查合理性（不合理红字、不发内核；只是提示的橙字）、刷新几何，画面标过期，发一帧。</summary>
        internal void Changed()
        {
            WeldSetup s = setup;
            SyncViewMenu();
            double y = Math.Max(s.YMin, Math.Min(s.YMax, s.Y));   // 先夹 y：锻件的 x 范围按这个截面的弦宽
            if (y != s.Y) { s.Y = y; yBox.Value = Math.Round(y, 2); }
            double x = s.ClampX(s.X);
            if (x != s.X) { s.X = x; xBox.Value = Math.Round(x, 2); }
            double a = Math.Max(s.A0, Math.Min(s.A1, s.Angle));
            if (a != s.Angle) { s.Angle = a; angleBox.Value = a; }
            string err = s.Check(), hint = err == null ? s.Hint() : null;
            paramNote.Text = err ?? hint ?? "";
            paramNote.ForeColor = err != null ? Theme.Red : Theme.Orange;
            if (critNote != null) critNote.Text = s.CriticalNote();
            if (s.AutoGrid) { double[] g = s.Area; for (int i = 0; i < gridBoxes.Length; i++) gridBoxes[i].Value = g[i]; }
            view.Setup = s;
            MarkStale();
            BuildScene();
            if (err == null) Request();
        }

        /// <summary>参数 / 探头位置变了（防抖等待期也算）：帧序号 +1，正在显示的结果马上标灰；之前发出去的帧回来也不再显示。</summary>
        internal void MarkStale()
        {
            seq++;
            view.InSection = null;   // 截面内缺陷先按几何估，等当前帧回来再换内核判的
            if (!stale && result != null)
            {
                stale = view.Stale = ascan.Stale = grid.Stale = true;
                ascan.Invalidate();
                grid.Invalidate();
                SetSection();
            }
            stale = true;
            view.Invalidate();
        }

        /// <summary>把当前参数发给内核（后台线程算；排着没算的旧帧丢掉，正在算的取消）。固定增益 / 电子噪声要的参考孔还没有就先算参考孔。</summary>
        void Request()
        {
            if (!started || engineError != null || setup.Check() != null) return;
            int n = seq;
            string mode = ModeKey;
            UndtRequest job = setup.Job(mode, RfOn ? "rf" : "envelope");
            job.Job.want_views = GridOn ? 1 : 0;   // 小图墙要全部分图（同一场景切换时 FMC 命中缓存）
            previewed = view.Dragging && lastMs > 50 && job.Job.all_modes == 1;   // 上一帧慢：拖动中先看纯单波型，松手补全
            if (previewed) job.Job.all_modes = 0;
            string key = mode != "beam_field" ? setup.ReferenceKey(mode) : null;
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
                Ui(() => ShowResult(n, r, key, refJob != null ? rr : null));
            });
        }

        void Ui(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (InvalidOperationException) { }   // 窗口正在关
        }

        /// <summary>后台算完回到界面线程：参考孔结果按键存下（和帧序号无关）；只有序号 n 还是当前序号的帧才显示，旧帧、被取消的帧直接丢。</summary>
        internal void ShowResult(int n, UndtResult r, string key, UndtResult rr)
        {
            if (rr != null && rr.Ok) refs[key] = rr;
            else if (rr != null && !rr.Cancelled) AppendLog("参考孔：" + rr.Error);
            if (n != seq || r.Cancelled) return;
            if (!r.Ok)
            {
                SetStatus("仿真内核出错（详见日志）", Theme.Red);
                AppendLog(r.Error);
                ClearResult(r.Error);
                return;
            }
            if (status.Color == Theme.Red || status.Text == "仿真中…") SetStatus("", Theme.Muted);
            SyncViewMenu();
            string be = engine.Backend;
            if (be != null && be != loggedBackend) { loggedBackend = be; AppendLog("焊缝仿真内核：" + be); }   // 首帧写一次；GPU 出错改用 CPU 时再写
            result = r.Fuse(ShownViews);   // 有分图时按当前勾选合（算的途中又点过小图）；没有分图原样
            stale = view.Stale = ascan.Stale = grid.Stale = false;
            view.InSection = r.InSection;
            frames++;
            if (r.Fs > 0) fsNote.Text = "采样率 " + Theme.Num(r.Fs / 1e6, "0.#") + " MHz（自动）";
            BuildFlaws();
            Redraw();
        }

        /// <summary>当前帧没有结果（失败）：撤下图像和全部读数，不留旧帧的测量值。</summary>
        void ClearResult(string why)
        {
            result = null;
            stale = view.Stale = ascan.Stale = false;
            view.InSection = null;
            view.EmptyText = why;
            view.SetResult(null, false, double.NaN, rangeBox.Value);
            ascan.SetTrace(null, 0, 1, false);
            scene.SetLayer(Scene3D.Result, null);
            ShowGrid();
            viewCard.Info = ascanCard.Info = "";
            ascanCard.Title = "A 扫";
            BuildFlaws();
        }

        double Reference(UndtResult r)
        {
            UndtResult v;
            return r.Mode != "beam_field" && refs.TryGetValue(setup.ReferenceKey(r.Mode), out v) ? v.PeakValue : double.NaN;
        }

        /// <summary>结果或显示方式变了：截面图、A 扫、三维里的截面贴图、读数。</summary>
        void Redraw()
        {
            UndtResult r = result;
            if (r == null) return;
            double reference = Reference(r);
            view.RfMode = r.Kind == "rf";
            view.SetResult(r, view.RfMode, FixedGain && r.Mode != "beam_field" ? reference : double.NaN, rangeBox.Value);
            view.ValueAtCursor = CursorValue;
            if (double.IsNaN(view.CursorX)) { view.CursorX = r.PeakX * 1e3; view.CursorZ = r.PeakZ * 1e3; }
            if (r.AscanRf != null) ascan.SetTrace(r.AscanRf, r.AscanT0 * 1e6, r.AscanDt * 1e6, stale, r.AscanEnv);   // 采集窗起点自动（t0 > 0）：时间轴从 AscanT0 起
            else ascan.SetTrace(null, 0, 1, false);
            LinkAscan();
            SetSection();
            ShowGrid();
        }

        /// <summary>小图墙：当前帧的分图（只画 z ≤ T 那几行，多视图 z > T 都是 NaN）、哪些参与融合、动态范围。没开或没有分图时清空。</summary>
        void ShowGrid()
        {
            UndtResult r = result;
            if (!GridOn || r == null || r.Views == null) { grid.SetData(null, 0, 0, null, null, 0); return; }
            int rows = 0;
            while (rows < r.NZ && r.Z0 + rows * r.DZ <= r.T + 1e-12) rows++;
            if (rows < 2) rows = r.NZ;
            uint m = Fused;
            grid.SetData(r.Views, r.NX, rows, r.ViewIds.Select(b => WeldSetup.ViewNames[b]).ToArray(), r.ViewIds.Select(b => (m & (1u << b)) != 0).ToArray(), rangeBox.Value);
        }

        /// <summary>光标处的读数：包络 dB（固定增益相对参考孔，归一相对这一帧最大值）；射频是相对参考孔的幅值。过期的图不给读数。</summary>
        double CursorValue(double x, double z)
        {
            UndtResult r = result;
            if (r == null || stale) return double.NaN;
            double v = r.ValueAt(x / 1e3, z / 1e3), reference = FixedGain && r.Mode != "beam_field" ? Reference(r) : double.NaN;
            if (double.IsNaN(v)) return double.NaN;
            if (double.IsNaN(reference)) reference = r.MaxAbs;
            return r.Kind == "rf" ? v / reference : 20 * Math.Log10(Math.Max(1e-30, Math.Abs(v)) / reference);
        }

        /// <summary>截面光标的深度 → 所选声线上那一深度的 A 扫时刻（内核给的声线表）。</summary>
        void LinkAscan()
        {
            UndtResult r = result;
            if (r != null && r.RayT != null && !double.IsNaN(view.CursorZ))
            {
                ascan.CursorTime = r.TimeAtDepth(view.CursorZ / 1e3) * 1e6;
                ascan.Invalidate();
            }
            ShowInfo();
        }

        double RealDepth(double z) { return z <= setup.T ? z : 2 * setup.T - z; }

        void ShowInfo()
        {
            UndtResult r = result;
            if (r == null) return;
            double reference = Reference(r);
            if (r.Views != null && !(r.PeakValue > 0)) { viewCard.Info = "一个视图都没选（点小图勾选）"; return; }
            string peak = r.Mode == "beam_field" ? "峰值深度 " + Theme.Num(RealDepth(r.PeakZ * 1e3), "0.0") + " mm"
                : !double.IsNaN(reference) && r.Kind != "rf" ? "峰值 " + Theme.Num(20 * Math.Log10(r.PeakValue / reference), "+0.0;-0.0") + " dB" : "峰值";
            viewCard.Info = peak + " · x " + Theme.Num(r.PeakX * 1e3, "0.0") + " z " + Theme.Num(r.PeakZ * 1e3, "0.0") + " mm · " + Theme.Num(r.RoundMs / 1e3, "0.00") + " s";
            if (r.AscanRf == null) { ascanCard.Title = "A 扫"; ascanCard.Info = ""; return; }
            ascanCard.Title = "A 扫 " + Theme.Num(r.Angle, "0.#") + "°";
            double t = ascan.CursorTime;
            ascanCard.Info = double.IsNaN(t) || double.IsNaN(view.CursorZ) ? "" : "深度 " + Theme.Num(RealDepth(view.CursorZ), "0.0") + " mm · " + Theme.Num(t, "0.00") + " µs";
        }

        // ---------------- 三维 ----------------

        // 对准探头：焊缝（T ≤ 30）就是原来的 x − 30 ~ 40、y − 45 ~ y + 15；厚件（锻件）按厚度放大
        void FrameProbe()
        {
            WeldSetup s = setup;
            double m = Math.Max(30, s.T);
            scene.Frame(s.X - m, Math.Max(40, s.X + m), s.Y - 1.5 * m, s.Y + m / 2, -s.WedgeHeight - 10, s.T + 3);
        }

        // 改聚焦、缺陷时标记在钢板里面：着色显示时钢板、楔块临时变透明（显示方式按钮不动），离开就换回来
        bool Ghost { get { return (hot == HotFocus || hot >= HotFlaw) && (look == LookShadedEdges || look == LookShaded); } }

        void BuildScene() { BuildPlate(); BuildProbe(); BuildFlaws(); }

        static double[] Flat(double[][] pts) { return pts.SelectMany(p => p).ToArray(); }

        /// <summary>截面折线 / 多边形（mm）在 y0 ~ y1 拉伸体的轮廓线：两头各一圈，沿 y 的棱画在每个顶点（allEdges = false：只画首尾两个）。</summary>
        static MeshGeometry3D Outline(double[][] pts, bool closed, double y0, double y1, bool allEdges = true, double r = 0.12)
        {
            var m = new MeshGeometry3D();
            int n = pts.Length;
            for (int i = 0; i < (closed ? n : n - 1); i++)
            {
                double[] a = pts[i], b = pts[(i + 1) % n];
                foreach (double y in new[] { y0, y1 }) Scene3D.Bar(a[0], y, a[1], b[0], y, b[1], r, m);
            }
            for (int i = 0; i < n; i++) if (allEdges || i == 0 || i == n - 1) Scene3D.Bar(pts[i][0], y0, pts[i][1], pts[i][0], y1, pts[i][1], r, m);
            return m;
        }

        // 工件：焊缝是坡口两侧两块（截面多边形沿 y 拉伸）、坡口面橙色半透明；平板是整块长方体；锻件是竖直圆柱。边线、当前扫查截面框（蓝）。
        // 剖切：只留 y 小于探头截面的那部分（锻件切成弓形柱，切面就是截面）
        void BuildPlate()
        {
            WeldSetup s = setup;
            double T = s.T, yEnd = look == LookSection ? Math.Max(s.YMin + 1, s.Y - 0.3) : s.YMax;
            var solid = new MeshGeometry3D();
            var outlines = new List<MeshGeometry3D>();
            if (s.IsForging)
            {
                // 圆周上 y ≤ yEnd 的那段 + 弦：θ 从 π − α 到 2π + α，sin α = yEnd / R
                double R = s.R, al = Math.Asin(Math.Max(-1, Math.Min(1, yEnd / R)));
                double[][] ring = Enumerable.Range(0, 97).Select(k => { double th = Math.PI - al + (Math.PI + 2 * al) * k / 96; return new[] { R * Math.Cos(th), R * Math.Sin(th) }; }).ToArray();
                Scene3D.Slab(Flat(ring), 0, T, solid);
                var o = new MeshGeometry3D();
                foreach (double z in new[] { 0, T })
                    for (int i = 0; i < ring.Length; i++) { double[] a = ring[i], b = ring[(i + 1) % ring.Length]; Scene3D.Bar(a[0], a[1], z, b[0], b[1], z, 0.12, o); }
                if (al < Math.PI / 2 - 1e-9) foreach (double[] p in new[] { ring[0], ring[ring.Length - 1] }) Scene3D.Bar(p[0], p[1], 0, p[0], p[1], T, 0.12, o);
                outlines.Add(o);
            }
            else if (!s.IsWeld)
            {
                double W = s.BlockW / 2;
                double[][] box = { new[] { -W, 0.0 }, new[] { W, 0.0 }, new[] { W, T }, new[] { -W, T } };
                Scene3D.Prism(Flat(box), 0, yEnd, solid);
                outlines.Add(Outline(box, true, 0, yEnd));
            }
            else
            {
                double t = s.ToeX, gp = s.Gap / 2, W = WeldSetup.PlateHalf;
                double[][] left = { new[] { -W, 0.0 }, new[] { -t, 0.0 }, new[] { -gp, T - s.Land }, new[] { -gp, T }, new[] { -W, T } };
                double[][] right = { new[] { t, 0.0 }, new[] { W, 0.0 }, new[] { W, T }, new[] { gp, T }, new[] { gp, T - s.Land } };
                Scene3D.Prism(Flat(left), 0, yEnd, solid);
                Scene3D.Prism(Flat(right), 0, yEnd, solid);
                outlines.Add(Outline(left, true, 0, yEnd));
                outlines.Add(Outline(right, true, 0, yEnd));
            }
            var faces = new Model3DGroup();
            if (look != LookWire)
            {
                faces.Children.Add(Scene3D.Model(solid, Scene3D.Solid(SteelColor, look == LookXRay || Ghost ? 0.2 : 1)));
                if (s.IsWeld)
                {
                    var gm = new MeshGeometry3D();
                    double[][] gr = s.Groove();
                    for (int i = 0; i + 1 < gr.Length; i++) Scene3D.Wall(gr[i][0], gr[i][1], gr[i + 1][0], gr[i + 1][1], 0, yEnd, gm);
                    faces.Children.Add(Scene3D.Model(gm, Scene3D.Solid(Theme.Orange, 0.35)));
                }
            }
            scene.SetLayer(Scene3D.Specimen, faces);
            var edges = new Model3DGroup();
            if (look != LookShaded || hot == HotPlate || hot == HotGroove)
            {
                foreach (MeshGeometry3D o in outlines) edges.Children.Add(Scene3D.Model(o, Scene3D.Solid(hot == HotPlate ? Theme.Mark : EdgeColor)));
                if (s.IsWeld) edges.Children.Add(Scene3D.Model(Outline(s.Groove(), false, 0, yEnd), Scene3D.Solid(hot == HotGroove ? Theme.Mark : Theme.Orange)));
            }
            var frame = new MeshGeometry3D();   // 扫查截面框：探头所在的 y，成像范围的 x（夹到工件上）、上表面到底面
            double[] g = s.Area, sp = s.Span(s.Y);
            double fx0 = Math.Max(g[0], sp[0]), fx1 = Math.Min(g[1], sp[1]);
            double[][] box2 = { new[] { fx0, 0.0 }, new[] { fx1, 0.0 }, new[] { fx1, T }, new[] { fx0, T } };
            for (int i = 0; i < 4; i++) Scene3D.Bar(box2[i][0], s.Y, box2[i][1], box2[(i + 1) % 4][0], s.Y, box2[(i + 1) % 4][1], 0.12, frame);
            edges.Children.Add(Scene3D.Model(frame, Scene3D.Solid(Theme.Accent)));
            scene.SetLayer(Scene3D.Edges, edges);
        }

        // 楔块（截面多边形沿 y 拉伸）、阵元、主声线（入射点 → 底面 → 上表面，一次、二次波）、聚焦点
        void BuildProbe()
        {
            WeldSetup s = setup;
            double y = s.Y, x = s.X, ww = Math.Max(s.Length + 6, 24), T = s.T;
            double[][] wp = s.WedgeAt(x);
            var wg = new Model3DGroup();
            if (look != LookWire)
            {
                var wm = new MeshGeometry3D();
                Scene3D.Prism(Flat(wp), y - ww / 2, y + ww / 2, wm);
                wg.Children.Add(Scene3D.Model(wm, Scene3D.Solid(WedgeColor, look == LookXRay || Ghost ? 0.45 : 1)));
            }
            bool hotProbe = hot == HotProbe || hot == HotPos;
            wg.Children.Add(Scene3D.Model(Outline(wp, true, y - ww / 2, y + ww / 2), Scene3D.Solid(hotProbe ? Theme.Mark : WedgeEdge)));
            scene.SetLayer(Scene3D.Wedge, wg);
            var g = new Model3DGroup();
            var el = new MeshGeometry3D();
            double ew = Math.Max(s.Length, 10) / 2;
            foreach (double[] e in s.ElementsAt(x)) Scene3D.Bar(e[0], y - ew, e[1], e[0], y + ew, e[1], 0.22, el);
            g.Children.Add(Scene3D.Model(el, Scene3D.Solid(Theme.Accent)));
            double xe = s.ExitX(s.Angle, x), tn = Math.Tan(s.Angle * Math.PI / 180);
            var beam = new MeshGeometry3D();
            Scene3D.Bar(x, y, s.ElementsAt(x).Average(p => p[1]), xe, y, 0, 0.15, beam);   // 接触式长度 0，Bar 自己跳过
            // 一次、二次波：碰到工件侧边（锻件弦端、平板边）就停，厚件斜声线不伸出工件
            double[] sp = s.Span(y);
            double[][] path = { new[] { xe, 0.0 }, new[] { xe + T * tn, T }, new[] { xe + 2 * T * tn, 0.0 } };
            for (int i = 0; i + 1 < path.Length; i++)
            {
                double[] a = path[i], b = path[i + 1];
                double xc = Math.Max(sp[0], Math.Min(sp[1], b[0])), u = b[0] == a[0] ? 1 : (xc - a[0]) / (b[0] - a[0]);
                if (u <= 0) break;   // 入射点已经在工件外
                Scene3D.Bar(a[0], y, a[1], xc, y, a[1] + (b[1] - a[1]) * u, 0.15, beam);
                if (u < 1) break;
            }
            g.Children.Add(Scene3D.Model(beam, Scene3D.Solid(Theme.Orange)));
            double fz = s.Focus <= T ? s.Focus : 2 * T - Math.Min(s.Focus, 2 * T);   // 聚焦深度是展开坐标：过了底面折回去
            g.Children.Add(Scene3D.Model(Scene3D.Sphere(xe + Math.Min(s.Focus, 2 * T) * tn, y, fz, hot == HotFocus ? 1.2 : 0.8), Scene3D.Solid(hot == HotFocus ? Theme.Mark : Theme.Red)));
            scene.SetLayer(Scene3D.Probe, g);
        }

        // 缺陷：裂纹 / 折线是沿 y 拉伸的薄片，横通孔、刻槽是棱柱，气孔是球，平底孔是圆盘；截面里的红色，别的橙色，正在改的洋红（加粗轮廓线）
        void BuildFlaws()
        {
            WeldSetup s = setup;
            var g = new Model3DGroup();
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                bool hotF = hot == HotFlaw + k;
                if (!f.On && !hotF) continue;
                Color c = hotF ? Theme.Mark : view.InSectionAt(k) ? Theme.Red : FlawColor;   // 有当前帧时按内核的 in_section
                double[][] o = f.Outline(s.T, f.Y0);
                if (o.Length < 2 && f.Type != "pore") continue;
                MeshGeometry3D m;
                if (f.Type == "pore") m = Scene3D.Sphere(f.X, f.Y0, f.Z, f.Size);
                else if (f.Type == "fbh") m = Scene3D.Disc(f.X, f.Y0, f.Z, f.Size / 2, f.Angle * Math.PI / 180);
                else
                {
                    m = new MeshGeometry3D();
                    if (f.Closed) Scene3D.Prism(Flat(o), f.YFrom, f.YTo, m);
                    else for (int i = 0; i + 1 < o.Length; i++) Scene3D.Wall(o[i][0], o[i][1], o[i + 1][0], o[i + 1][1], f.YFrom, f.YTo, m);
                }
                g.Children.Add(Scene3D.Model(m, Scene3D.Solid(c, f.On ? 1 : 0.4)));
                if (hotF && !f.Point) g.Children.Add(Scene3D.Model(Outline(o, f.Closed, f.YFrom, f.YTo, f.Type != "sdh", 0.25), Scene3D.Solid(Theme.Mark)));
            }
            scene.SetLayer(Scene3D.Defect, g);
        }

        /// <summary>三维里的截面贴图：当前显示的图像，二次波展开区折回真实深度后和直射区取大；低于动态范围下限透明，过期的画成半透明的灰。
        /// 每个像素是以网格点为中心的小格子（和二维一样），贴图向外扩半个像素，在上表面、底面处裁掉伸出去的部分。</summary>
        void SetSection()
        {
            UndtResult r = result;
            if (r == null) { scene.SetLayer(Scene3D.Result, null); return; }
            double T = r.T * 1e3, reference = FixedGain && r.Mode != "beam_field" ? Reference(r) : double.NaN;
            bool fixedGain = !double.IsNaN(reference);
            double refv = fixedGain ? reference : Math.Max(1e-30, r.MaxAbs), top = fixedGain ? 6 : 0, range = rangeBox.Value;
            int rows = 0;
            while (rows < r.NZ && (r.Z0 + rows * r.DZ) * 1e3 <= T + 1e-9) rows++;
            if (rows < 2) { scene.SetLayer(Scene3D.Result, null); return; }
            var px = new byte[r.NX * rows * 4];
            double[] span = setup.Span(r.Y * 1e3);   // 工件外（锻件弦外）透明：内核按无限宽平板算
            for (int i = 0; i < rows; i++)
            {
                double z = (r.Z0 + i * r.DZ) * 1e3;
                int j = (int)Math.Round(((2 * T - z) / 1e3 - r.Z0) / r.DZ);   // 同一真实深度在二次波展开区的那一行
                for (int ix = 0; ix < r.NX; ix++)
                {
                    double xm = (r.X0 + ix * r.DX) * 1e3;
                    if (xm < span[0] || xm > span[1]) continue;
                    double a = Math.Abs(r.At(i, ix)), b = Math.Abs(r.At(j, ix)), v = double.IsNaN(a) ? b : double.IsNaN(b) ? a : Math.Max(a, b);
                    double t = WeldView.Level(v, false, refv, top, range);
                    if (double.IsNaN(t) || t <= 0) continue;
                    Color c = Scene3D.Palette(t);
                    double alpha = Math.Min(1, t / 0.15) * (stale ? 0.35 : 0.92);
                    if (stale) { int gr = (c.R * 3 + c.G * 6 + c.B) / 10; c = Color.FromArgb(gr, gr, gr); }   // 和 Scene3D.Image 的过期画法一样
                    int o = (i * r.NX + ix) * 4;   // Pbgra32：颜色预乘 alpha
                    px[o] = (byte)(c.B * alpha); px[o + 1] = (byte)(c.G * alpha); px[o + 2] = (byte)(c.R * alpha); px[o + 3] = (byte)(255 * alpha);
                }
            }
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(r.NX, rows, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null, px, r.NX * 4);
            bmp.Freeze();
            double h = r.DX * 1e3 / 2, x0 = r.X0 * 1e3 - h, x1 = (r.X0 + (r.NX - 1) * r.DX) * 1e3 + h;
            double up = r.Z0 * 1e3 - h, down = (r.Z0 + (rows - 1) * r.DZ) * 1e3 + h, zt = Math.Max(0, up), zb = Math.Min(T, down);
            scene.SetLayer(Scene3D.Result, Scene3D.Section(x0, x1, r.Y * 1e3, zt, zb, bmp, 0, (zt - up) / (down - up), (zb - up) / (down - up)));
        }

        /// <summary>输入框拿到焦点：三维、截面里洋红标出对应的东西（tag：HotPlate … / HotFlaw + 缺陷序号；-1 = 不标）。</summary>
        internal void Hot(int tag)
        {
            hotCount++;
            if (tag == hot) return;
            hot = tag;
            view.HotFlaw = tag >= HotFlaw ? tag - HotFlaw : -1;
            view.Invalidate();
            BuildScene();
        }

        // 失去焦点：等下一个框的 Enter 先换过去（框之间跳，三维不闪）；没有框接着拿到焦点才去掉；焦点到了三维视图（转过去看标记）先留着
        void Unhot()
        {
            int n = hotCount;
            if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => { if (hotCount == n && hot >= 0 && !scene.ContainsFocus) Hot(-1); }));
        }

        // ---------------- 键盘、文件、状态 ----------------

        Control FocusedLeaf()
        {
            Control c = ActiveControl;
            while (c is ContainerControl cc && cc.ActiveControl != null) c = cc.ActiveControl;
            return c;
        }

        /// <summary>←/→ 沿焊缝挪 2 mm（换截面），↑/↓ 前后挪 1 mm；几何马上跟着变，停下 0.25 s 再重算。输入框里的方向键照常移光标。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if ((keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Up || keyData == Keys.Down) && !(FocusedLeaf() is TextBoxBase)) { Nudge(keyData); return true; }
            if (keyData == (Keys.Control | Keys.S)) { SaveProject(false); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.S)) { SaveProject(true); return true; }
            if (keyData == (Keys.Control | Keys.O)) { OpenProject(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        internal void Nudge(Keys k)
        {
            if (k == Keys.Left || k == Keys.Right) { setup.Y = Math.Max(setup.YMin, Math.Min(setup.YMax, setup.Y + (k == Keys.Right ? 2 : -2))); yBox.Value = setup.Y; }
            else { setup.X = setup.ClampX(setup.X + (k == Keys.Up ? 1 : -1)); xBox.Value = Math.Round(setup.X, 2); }
            MarkStale();   // 防抖等待期间旧帧就已经过期：回来了也不显示
            BuildScene();
            keyTimer.Stop();
            keyTimer.Start();
        }

        internal void LoadSetup(WeldSetup s)
        {
            setup = s;
            noFusion = false;
            view.CursorX = view.CursorZ = double.NaN;
            BuildPages();
            Changed();
            FrameProbe();   // 工件类型可能变了
            scene.Home();
        }

        // ---------------- 工程：新建 / 打开 / 保存 ----------------

        internal static readonly string OpenFilter = "UNDT 工程 (*" + WeldSetup.Ext + ";*" + WeldSetup.LegacyExt + ")|*" + WeldSetup.Ext + ";*" + WeldSetup.LegacyExt
            + "|UNDT 工程 (*" + WeldSetup.Ext + ")|*" + WeldSetup.Ext + "|旧版焊缝配置 (*" + WeldSetup.LegacyExt + ")|*" + WeldSetup.LegacyExt + "|所有文件|*.*";

        string ProjectName() { return file == null ? "未命名 · " + setup.PieceName : Path.GetFileNameWithoutExtension(file); }
        string Caption() { return "UNDT Sim · " + ProjectName(); }
        void SyncTitle() { Text = Caption(); if (fileLabel != null) fileLabel.Text = ProjectName(); }

        internal void NewProject(string piece)
        {
            file = null;
            LoadSetup(WeldSetup.New(piece));
            SyncTitle();
            SetStatus("新建" + setup.PieceName, Theme.Muted);
        }

        void OpenProject()
        {
            using (var d = new OpenFileDialog { Filter = OpenFilter, Title = "打开工程" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string why = OpenFile(d.FileName);
                SetStatus(why ?? "已打开 " + Path.GetFileName(d.FileName), why == null ? Theme.Green : Theme.Red);
            }
        }

        /// <summary>读工程（.undt，或旧 .utweld）：成功返回 null；读不了返回原因，当前工程不动。</summary>
        internal string OpenFile(string path)
        {
            WeldSetup s;
            string why = WeldSetup.TryLoad(path, out s);
            if (why != null) return why;
            file = path;
            LoadSetup(s);
            SyncTitle();
            return null;
        }

        /// <summary>保存：有 .undt 文件名就直接写，否则（新建、旧 .utweld、另存为）问文件名。</summary>
        internal void SaveProject(bool saveAs)
        {
            string path = file;
            if (saveAs || path == null || !path.EndsWith(WeldSetup.Ext, StringComparison.OrdinalIgnoreCase))
                using (var d = new SaveFileDialog { Filter = "UNDT 工程 (*" + WeldSetup.Ext + ")|*" + WeldSetup.Ext, FileName = ProjectName() + WeldSetup.Ext, Title = "保存工程" })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    path = d.FileName;
                }
            try { setup.Save(path); file = path; SyncTitle(); SetStatus("已保存 " + Path.GetFileName(path), Theme.Green); }
            catch (IOException ex) { SetStatus("保存失败：" + ex.Message, Theme.Red); }
            catch (UnauthorizedAccessException ex) { SetStatus("保存失败：" + ex.Message, Theme.Red); }
        }

        void ExportPng(string name, Action<string> save)
        {
            using (var d = new SaveFileDialog { Filter = "PNG 图片 (*.png)|*.png", FileName = name, Title = "导出图片" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { save(d.FileName); SetStatus("已导出 " + Path.GetFileName(d.FileName), Theme.Green); }
                catch (System.Runtime.InteropServices.ExternalException ex) { SetStatus("导出失败：" + ex.Message, Theme.Red); }
                catch (IOException ex) { SetStatus("导出失败：" + ex.Message, Theme.Red); }
            }
        }

        void SetStatus(string text, Color color) { status.Color = color; status.Text = text; }

        void AppendLog(string s) { log.AppendText(DateTime.Now.ToString("HH:mm:ss ") + s + "\r\n"); }

        // 删除缺陷的图标：×
        static void Cross(Graphics g, RectangleF r, Color c, bool on)
        {
            using (var p = new Pen(c, 1.6f * Theme.K) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                float m = r.Width * 0.22f;
                g.DrawLine(p, r.Left + m, r.Top + m, r.Right - m, r.Bottom - m);
                g.DrawLine(p, r.Right - m, r.Top + m, r.Left + m, r.Bottom - m);
            }
        }
    }

    /// <summary>iOS 开关（缺陷的启用 / 停用）：绿色圆角底 = 开，灰 = 关；点一下切换。</summary>
    class OnOff : Control
    {
        bool on;
        public event Action Changed;

        public OnOff()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(Theme.Px(36), Theme.Px(20));
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.CheckButton;
        }

        public bool On { get { return on; } set { on = value; Invalidate(); } }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            on = !on;
            Invalidate();
            if (Changed != null) Changed();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Panel)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var p = Theme.Round(r, r.Height / 2)) using (var b = new SolidBrush(on ? Theme.Green : Theme.Line)) g.FillPath(b, p);
            float d = r.Height - Theme.Px(4), x = on ? r.Right - d - Theme.Px(2) : r.Left + Theme.Px(2);
            g.FillEllipse(Brushes.White, x, r.Top + Theme.Px(2), d, d);
        }
    }
}
