// 工作台的图形区（外壳见 WeldForm.cs）：
//   三块 —— 截面成像（S 扫 / TFM / 多视图 / 声场叠在工件截面几何上）、三维、底部面板 —— 按布局放进两道分隔条（ArrangeGraphics）：
//     三维在上：上面整宽三维，下面截面 | 底部面板；并排：上面截面 | 三维，下面整宽底部面板。底部面板收起时只剩标签条，贴在图形区最下面。双击截面 / 三维放大、再双击还原。
//   看结果的选项（[S 扫 | TFM | 多视图 | 声场]、[包络 | 射频]、[单图 | 小图墙] 融合 ⌄ 全选、[固定 | 归一]、动态范围）在功能区的「成像」「色窗」两组。
//   小图墙只是截面那一格里换布局：小图墙 | 融合大图（单击勾选进融合、双击单看，都在内存里合、不调内核），不动三维和窗口其它部分。
//   窗口最下面的状态条：左边「实时 · GPU · 28 ms · 最新」，右边峰值读数（灰字标签 + 蓝色关键值）。底部面板里的 A 扫（只 S 扫）、横 / 竖剖线和截面十字光标联动，原始 FMC 按阵元对看。
using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    partial class WeldForm
    {
        internal readonly Scene3D scene = new Scene3D { Dock = DockStyle.Fill };
        internal readonly WeldView view = new WeldView { Dock = DockStyle.Fill };
        internal readonly Segmented modeSeg = new Segmented("S 扫", "TFM", "多视图", "声场") { Margin = Gap };
        internal readonly RButton viewButton = new RButton { FillColor = Theme.Fill, TextColor = Theme.Text, Margin = Gap, AccessibleName = "多视图选择" };
        readonly ToolStripMenuItem[] fusionItems = new ToolStripMenuItem[21], singleItems = new ToolStripMenuItem[21], presetItems = new ToolStripMenuItem[4];
        ToolStripMenuItem fusionMode;
        internal readonly Segmented layoutSeg = new Segmented("单图", "小图墙") { Margin = Gap };
        internal readonly RButton allButton = new RButton { Text = "全选", FillColor = Theme.Fill, TextColor = Theme.Text, AutoSize = true, Margin = Gap };
        internal readonly ViewGrid grid = new ViewGrid { Dock = DockStyle.Fill };
        internal SoftSplit imgSplit, gfx, pair;      // 小图墙 | 截面大图（单图时左边收起）；图形区上 / 下；两排里左右分开的那一排
        internal Panel gfxHost, imgPane, freshNote;  // 图形区（底部面板收起时标签条贴它底下）；截面那一格；还没算时三维上面那条提示
        internal Control scenePane;
        internal bool noFusion;                     // 小图墙上一个都没勾（「全不选」后再挑）：融合大图空着；配置里的 FusionMask 留着上一次的
        internal readonly Segmented dispSeg = new Segmented("包络", "射频") { Margin = Gap };
        internal readonly Segmented gainSeg = new Segmented("固定", "归一") { Margin = Gap };
        internal readonly NumBox rangeBox = new NumBox(40) { Min = 6, Max = 120, Integer = true, WheelStep = 2 };
        internal double topDb = 6;                  // 色窗上沿（dB）：固定增益默认 +6（相对参考孔）、归一默认 0；下沿 = topDb − 动态范围。主图、三维贴图、剖线、色标共用
        bool topFixed = true;                       // topDb 是按固定增益定的（固定 ↔ 归一一换就复位）
        internal readonly StateBar stateBar = new StateBar { Dock = DockStyle.Bottom };
        internal ToolRow sceneBar;
        internal IconBar lookBar;                   // 三维显示方式：一排 5 个图标单选（实机看过下拉框「剖切 ⌄」，白底灰框放在工具条里像表单，不如图标一眼看到当前是哪种）
        internal IconBar layerBar;
        internal int maxed = -1;                    // 双击放大的那块：0 截面成像、1 三维；−1 没有
        internal bool show3d = true;                // 三维开着（功能区「视图」组的开关）
        int look = LookSection;                     // 默认剖切：钢板只留探头截面后面那半块，截面贴图在切面上看得见（不剖切时埋在钢板里）
        static readonly string[] Modes = { "sscan", "tfm", "multiview_tfm", "beam_field" };
        static readonly string[] Looks = { "着色+边线", "着色", "线框", "透明", "剖切" };
        const int LookShadedEdges = 0, LookShaded = 1, LookWire = 2, LookXRay = 3, LookSection = 4;

        static Padding Gap { get { return new Padding(0, 0, Theme.Px(6), 0); } }

        internal string ModeKey { get { return Modes[modeSeg.Selected]; } }
        bool RfOn { get { return modeSeg.Selected == 0 && dispSeg.Selected == 1; } }
        bool FixedGain { get { return modeSeg.Selected < 3 && gainSeg.Selected == 0; } }
        /// <summary>多视图小图墙开着。</summary>
        internal bool GridOn { get { return modeSeg.Selected == 2 && layoutSeg.Selected == 1; } }
        /// <summary>参与融合的视图（「全不选」后为 0）。</summary>
        uint Fused { get { return noFusion ? 0 : setup.FusionViews; } }
        /// <summary>大图上显示的视图：单看那一个，否则融合。</summary>
        uint ShownViews { get { return setup.Single >= 0 ? setup.ActiveViews : Fused; } }

        static IconBar ActionIcon(string tip, IconBar.IconPainter icon) { return new IconBar(IconBar.Kind.Action, new[] { tip }, new[] { icon }) { Margin = Padding.Empty }; }

        // 图形区：截面那一格（小图墙 | 大图）、三维、底部面板三块，放进 gfx（上 / 下）、pair（左 / 右）两道分隔条 —— 谁放哪儿见 ArrangeGraphics。
        // 分隔条拖完记比例（两种布局各记各的），拉窗口时按比例走
        Control GraphicsArea()
        {
            imgSplit = Split();
            imgSplit.Panel1.Controls.Add(grid);
            imgSplit.Panel2.Controls.Add(view);
            imgSplit.Panel1Collapsed = true;
            imgSplit.SizeChanged += (s, e) => OrientGrid();
            imgPane = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel, Padding = new Padding(Theme.Px(6), Theme.Px(6), Theme.Px(8), Theme.Px(4)) };
            imgPane.Controls.Add(imgSplit);
            scenePane = ScenePane();
            pair = Split();
            gfx = Split(Orientation.Horizontal);
            pair.DragMin = pair.DragMin2 = gfx.DragMin = gfx.DragMin2 = Theme.Px(120);
            pair.Dragged += () => { double f = Frac(pair); if (Stacked) stackLeft = f; else sideLeft = f; };
            gfx.Dragged += () => { double f = Frac(gfx); if (Stacked) stackTop = f; else sideTop = f; };
            gfxHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel };
            gfxHost.Controls.Add(gfx);
            return gfxHost;
        }

        /// <summary>分隔条现在的位置占可分长度的比例（夹在 0.15 ~ 0.85）。</summary>
        static double Frac(SoftSplit s)
        {
            int n = (s.Orientation == Orientation.Vertical ? s.Width : s.Height) - s.SplitterWidth;
            return n > 0 ? Math.Max(.15, Math.Min(.85, s.SplitterDistance / (double)n)) : .5;
        }

        /// <summary>按比例放分隔条（有一边收着就不动）。</summary>
        static void FitSplit(SoftSplit s, double f)
        {
            if (s.Panel1Collapsed || s.Panel2Collapsed) return;
            int n = (s.Orientation == Orientation.Vertical ? s.Width : s.Height) - s.SplitterWidth;
            if (n > 0) s.SetDistance((int)Math.Round(f * n));
        }

        /// <summary>图形区怎么排（布局、还没算、三维开关、底部面板展开 / 收起、双击放大、左栏收起）都在这一处：
        /// 三维在上 = gfx 上三维、下 pair（截面 | 底部面板）；并排 = gfx 上 pair（截面 | 三维）、下底部面板。底部面板收起时只剩标签条，贴在图形区最下面（两种布局一样）。
        /// 新建 / 打开还没算：没有截面，三维铺满（底部面板也不出，除非用户自己打开了消息 / 日志）。放大：那一块占满图形区、左栏收起，底部面板留着（A 扫照样联动）。
        /// 一次 Relayout 排完：VTK 三维每次布局变化只画一帧（UiSmokeTest 数帧）。</summary>
        internal void ArrangeGraphics()
        {
            if (!laidOut) return;
            bool stack = Stacked, sec = !fresh && maxed != 1, s3 = fresh || maxed == 1 || maxed < 0 && show3d;
            bool dv = !fresh || drawerPinned, dOpen = dv && drawer.Open;
            Ios.Relayout(this, () =>
            {
                Put(stack ? gfx.Panel1 : pair.Panel2, scenePane, DockStyle.Fill);
                Put(pair.Panel1, imgPane, DockStyle.Fill);
                Put(stack ? gfx.Panel2 : gfx.Panel1, pair, DockStyle.Fill);
                if (dOpen) Put(stack ? pair.Panel2 : gfx.Panel2, drawer, DockStyle.Fill);
                else { Put(gfxHost, drawer, DockStyle.Bottom); drawer.Height = Drawer.StripH + 1; }
                drawer.Visible = dv;
                if (stack) { Collapse(gfx, !s3, !sec && !dOpen); if (sec || dOpen) Collapse(pair, !sec, !dOpen); }
                else { Collapse(pair, !sec, !s3); Collapse(gfx, false, !dOpen); }
                Collapse(cols, maxed >= 0, false);
                SetTreeCompact(treeFolded);
                freshNote.Visible = fresh;
                FitSplit(gfx, stack ? stackTop : sideTop);
                FitSplit(pair, stack ? stackLeft : sideLeft);
                if (s3) scene.Fit();
            }, true);
            SyncRibbon();
        }

        /// <summary>把 c 放进 host（已经在就只改停靠）。Controls.Add 会先从原来的容器里拿出来；后加的先停靠，所以收起的底部面板贴在图形区最下面整宽。</summary>
        static void Put(Control host, Control c, DockStyle dock)
        {
            if (c.Parent != host) host.Controls.Add(c);
            c.Dock = dock;
        }

        /// <summary>现在是哪种排法（测试、读屏用）：「三维在上」/「并排」+ 还没算 / 放大。</summary>
        internal string Arrangement { get { return (Stacked ? "三维在上" : "并排") + (fresh ? " · 还没算" : "") + (maxed == 0 ? " · 放大截面" : maxed == 1 ? " · 放大三维" : ""); } }

        // 三维副视图：视口 + 下面一行工具：显示方式（5 个图标单选）| 视角与复位 | 图层 | 导出（细竖线分组，组之间分得开；放不下时图标组收起）
        Control ScenePane()
        {
            lookBar = new IconBar(IconBar.Kind.Radio, Looks, new IconBar.IconPainter[] { Icons.ShadedEdges, Icons.Shaded, Icons.Wire, Icons.XRay, Icons.Section }) { Margin = Padding.Empty, AccessibleName = "三维显示方式" };
            lookBar.Selected = look;
            lookBar.Changed += i => { look = i; BuildScene(); };
            var presets = new[] { Tuple.Create(-30.0, 16.0), Tuple.Create(0.0, 0.0), Tuple.Create(0.0, 89.0), Tuple.Create(90.0, 0.0) };
            var viewBar = new IconBar(IconBar.Kind.Action, new[] { "等轴", "正视（看扫查截面）", "俯视", "侧视", "复位（对准探头）" }, new IconBar.IconPainter[] { Icons.Iso, Icons.Front, Icons.Top, Icons.Side, Icons.Fit }) { Margin = Padding.Empty };
            viewBar.Changed += i => { if (i < presets.Length) scene.View(presets[i].Item1, presets[i].Item2); else { FrameProbe(); scene.Home(); } };
            var layerIds = new[] { new[] { Scene3D.Specimen, Scene3D.Edges }, new[] { Scene3D.Probe, Scene3D.Wedge }, new[] { Scene3D.Defect }, new[] { Scene3D.Result } };
            layerBar = new IconBar(IconBar.Kind.Toggle, new[] { "钢板", "探头", "缺陷", "截面图像" }, new IconBar.IconPainter[] { Icons.Block, Icons.Probe, Icons.Defect, Icons.Slice }) { Margin = Padding.Empty };
            for (int k = 0; k < 4; k++) layerBar.SetOn(k, true);
            layerBar.Changed += k => { foreach (int id in layerIds[k]) scene.ShowLayer(id, layerBar.IsOn(k)); };
            var shot = ActionIcon("导出三维图", Icons.Export);
            shot.Changed += i => Export3d();
            sceneBar = new ToolRow { Dock = DockStyle.Bottom, Height = Theme.Px(32), Rule = false };
            Func<Control> rule = () => new Label { AutoSize = false, Size = new Size(1, Theme.Px(16)), BackColor = Theme.Border, Margin = new Padding(Theme.Px(8), Theme.Px(4), Theme.Px(8), 0) };
            sceneBar.LeftGroup.Controls.AddRange(new Control[] { lookBar, rule(), viewBar, rule(), layerBar, rule(), shot });
            // 还没算时三维上面一条提示（深色药丸居中）：点功能区 ▶ 计算或按 F5 出截面和 A 扫
            freshNote = new Panel { Dock = DockStyle.Top, Height = Theme.Px(44), BackColor = Theme.Panel, Visible = false };
            freshNote.Paint += (s, e) => PaintFreshNote(e.Graphics);
            var pane = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel, Padding = new Padding(Theme.Px(2), 0, 0, 0) };
            pane.Controls.Add(scene);
            pane.Controls.Add(sceneBar);
            pane.Controls.Add(freshNote);
            scene.Leave += (s, e) => FieldLeave();
            scene.Press = GizmoPress;   // 探头上的 x / y 移动把手（WeldForm.Scene.cs）
            scene.Moved = GizmoMove;
            scene.Released = GizmoRelease;
            scene.Hover = GizmoHover;
            return pane;
        }

        internal string FreshText { get { return "还没计算 · 点 ▶ 计算或按 F5 出截面和 A 扫，之后改参数" + (manual ? "按 F5 重算" : "实时重算"); } }

        void PaintFreshNote(System.Drawing.Graphics g)
        {
            g.Clear(Theme.Panel);
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
            string t = FreshText;
            int tw = TextRenderer.MeasureText(g, t, Theme.Body, Size.Empty, one).Width, h = Theme.Px(28), pad = Theme.Px(16);
            int w = Math.Min(freshNote.Width - Theme.Px(16), tw + 2 * pad), x = (freshNote.Width - w) / 2, y = (freshNote.Height - h) / 2 + Theme.Px(2);
            if (w < Theme.Px(60)) return;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = Theme.Round(new RectangleF(x, y, w, h), h / 2f)) using (var b = new SolidBrush(Theme.Axis)) g.FillPath(b, path);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            TextRenderer.DrawText(g, t, Theme.Body, new Rectangle(x + pad, y, w - 2 * pad, h), Color.White, one | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
        }

        void ExportSection()
        {
            if (fresh || view.Width < 1 || view.Height < 1) return;   // 还没算：截面那格收着、可能从没排过版（0×0 时 new Bitmap 抛 ArgumentException，ExportPng 不接）
            ExportPng("截面成像.png", path => { using (var b = new Bitmap(view.Width, view.Height)) { view.DrawToBitmap(b, view.ClientRectangle); b.Save(path); } });
        }

        void Export3d() { ExportPng("三维.png", path => { using (var b = scene.Snapshot()) b.Save(path); }); }

        void WireResults()
        {
            view.AngleClicked += a => { setup.Angle = a; SetBox(angleBox, a); Edit(WeldSetup.StageProbe); };
            view.ProbeMoved += x => { setup.X = x; SetBox(xBox, x); Touch(WeldSetup.StageProbe); BuildProbe(); MarkStale(); Request(); };   // 拖着就发（实时、手动都算），内核只算最新一帧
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
            // 小图墙：单击勾选 / 取消参与融合（大图回到融合）；双击单看，先撤回双击第一下的勾选（同 TPAC MainForm）
            grid.Toggled += k => SetFusion(Fused ^ (1u << result.ViewIds[k]));
            grid.Picked += k => { SetFusion(Fused ^ (1u << result.ViewIds[k])); SelectViews(result.ViewIds[k]); };
            allButton.Click += (s, e) => SetFusion(Fused == setup.LegalViews ? 0 : setup.LegalViews);
            layoutSeg.Changed += i =>
            {
                SetLayout();
                if (GridOn && (result == null || result.Views == null)) Recompute();   // 要分图（want_views）：FMC 命中缓存
                else ApplyViews();
            };
            modeSeg.Changed += i => { ApplyMode(); Recompute(); };
            dispSeg.Changed += i => Recompute();   // 射频要内核按 display = rf 出图
            gainSeg.Changed += i => Redraw();
            rangeBox.ValueChanged += (s, e) => Redraw();   // 上沿不动，下沿跟着变
            // 色标：拖柄 / 平移 / 滚轮给新的色窗，双击复位（固定 +6 / 40 dB，归一 0 / 40 dB）；只在界面这边重画，不调内核
            view.ColorWindow += (top, low) => { topDb = top; rangeBox.Value = Math.Round(top - low); Redraw(); };
            view.ColorReset += () => { topDb = topFixed ? 6 : 0; rangeBox.Value = 40; Redraw(); };
            view.ColorReleased += () => ShowGrid();   // 拖色标期间小图墙不重画（21 张一次约 200 ms），松手画一次
            drawer.TabChanged += ShowInfo;            // 抽屉换页：幅值读数跟着换来源（A 扫页取 A 扫，其余取截面）
            // 双击放大 / 还原
            view.DoubleClick += (s, e) => ToggleMax(0);
            scene.DoubleClicked += () => ToggleMax(1);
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
            MarkModified();
            ApplyViews();
        }

        /// <summary>参与融合的集合换成 mask（0 = 一个都不选，只在小图墙上），大图回到融合。</summary>
        void SetFusion(uint mask)
        {
            noFusion = mask == 0;
            if (mask != 0) setup.FusionMask = mask;
            setup.SingleView = -1;
            MarkModified();
            ApplyViews();
        }

        /// <summary>勾选 / 单看变了：手里有这一帧的分图（小图墙）就在内存里逐像素取大立即换图（不调内核，实时、手动都一样）；没有就要重算。</summary>
        void ApplyViews()
        {
            SyncViewMenu();
            if (setup.Cal != null) { RefreshMessages(); UpdateState(); }   // 单看哪个视图决定标定的「未验证」
            UndtResult r = result;
            if (r != null && r.Views != null && !stale) { result = r.Fuse(ShownViews); Redraw(); return; }
            Recompute();
        }

        void SyncViewMenu()
        {
            if (fusionMode == null) return;
            bool multi = modeSeg.Selected == 2;
            viewButton.Visible = layoutSeg.Visible = multi;
            allButton.Visible = GridOn;
            viewButton.Text = (noFusion && setup.Single < 0 ? "融合 (0)" : setup.ViewSummary) + " ⌄";
            viewButton.Size = new Size(TextRenderer.MeasureText(viewButton.Text, viewButton.Font).Width + Theme.Px(16), Theme.CtlH);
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
            bool mx = multi && !setup.AllModes && (ShownViews & ~(setup.WaveIn == "T" ? WeldSetup.DefaultT : WeldSetup.DefaultL)) != 0;
            if (mx != mixed) { mixed = mx; UpdateState(); RefreshMessages(); }
        }

        // S 扫才有「包络 | 射频」；声场只按每帧归一（没有参考孔）；多视图才有「单图 | 小图墙」。
        // 所选角度的主声线、单击选角、抽屉里的「A 扫」都是 S 扫（和声场）的概念：TFM / 多视图不画声线，抽屉没有 A 扫、默认看剖线；声场没有 FMC
        void ApplyMode()
        {
            int m = modeSeg.Selected;
            SetLayout();
            dispSeg.Visible = m == 0;
            gainSeg.Visible = m < 3;
            view.ShowRay = m == 0 || m == 3;
            view.Invalidate();
            drawer.SetMode(m == 0, m != 3);
            RefreshMessages();   // 标定的「未验证」按读法（成像模式、视图）定
        }

        /// <summary>小图墙开 / 关：只是截面那一格左右分栏（左小图、右大图），三维和窗口其它部分不动。关的时候「全不选」那种空融合退回原来的勾选。</summary>
        void SetLayout()
        {
            bool on = GridOn;
            if (!on) noFusion = false;
            SyncViewMenu();
            if (imgSplit == null || imgSplit.Panel1Collapsed == !on) return;
            Ios.Relayout(this, () => { imgSplit.Panel1Collapsed = !on; OrientGrid(true); }, false);
            ShowGrid();
        }

        /// <summary>小图墙开着时截面那一格怎么分：小图墙在左、大图在右，还是小图墙在上、大图在下 —— 按融合大图能画多大挑
        /// （宽扁的焊缝截面上下分，高瘦的锻件左右分；三维开着、截面那一格又高又窄时也是上下分）。split：方向没变也把分隔条放回正中。</summary>
        void OrientGrid(bool split = false)
        {
            if (!GridOn || imgSplit.Width < Theme.Px(200) || imgSplit.Height < Theme.Px(200)) return;
            double[] a = setup.Area;
            double sw = a[1] - a[0], sh = a[3] + 5 - setup.WedgeAt(0).Min(p => p[1]);   // 和 WeldView 画的范围一样：上面留出楔块
            double side = Math.Min(imgSplit.Width / 2.0 / sw, imgSplit.Height / sh), stack = Math.Min(imgSplit.Width / sw, imgSplit.Height / 2.0 / sh);
            Orientation o = stack > side ? Orientation.Horizontal : Orientation.Vertical;
            if (o == imgSplit.Orientation && !split) return;
            imgSplit.Orientation = o;
            imgSplit.SetDistance((o == Orientation.Vertical ? imgSplit.Width : imgSplit.Height) / 2);   // 分隔条能拖
        }

        internal void ToggleMax(int which) { maxed = maxed == which ? -1 : which; ArrangeGraphics(); }

        /// <summary>两边各收不收起。两边不能同时收起：先展开要展开的那边，再收。</summary>
        static void Collapse(SplitContainer sp, bool p1, bool p2)
        {
            if (!p1) sp.Panel1Collapsed = false;
            if (!p2) sp.Panel2Collapsed = false;
            if (p1) sp.Panel1Collapsed = true;
            if (p2) sp.Panel2Collapsed = true;
        }

        // ---------------- 结果 → 画面、读数 ----------------

        /// <summary>当前帧没有结果（失败）：撤下图像和全部读数，不留旧帧的测量值。</summary>
        void ClearResult(string why)
        {
            result = null;
            stale = view.Stale = ascan.Stale = false;
            view.InSection = null;
            view.EmptyText = why;
            view.SetResult(null, false, double.NaN, topDb, rangeBox.Value);
            ascan.SetTrace(null, 0, 1, false);
            drawer.SetFmc(null, false);
            ShowProfiles();
            scene.SetLayer(Scene3D.Result, null);
            ShowGrid();
            stateBar.SetReadout(null, null, -1);
            drawer.SetReadout(null, null, -1);
            drawer.Title = "A 扫";
            BuildFlaws();
        }

        // 0 dB：标定模式算的帧是档案里冻结的实测参考幅值（不随缺陷、孔径变；这一帧带着它）；名义模式是虚拟 Φ2 参考孔的峰值
        double Reference(UndtResult r)
        {
            if (!double.IsNaN(r.CalRef)) return r.CalRef;
            UndtResult v;
            return r.Mode != "beam_field" && refs.TryGetValue(setup.ReferenceKey(r.Mode), out v) ? v.PeakValue : double.NaN;
        }

        /// <summary>色窗的 0 dB：固定增益是参考孔峰值；归一（声场、参考孔还没算好）给 NaN，各处按这一帧最大值。主图、三维贴图、剖线共用。</summary>
        double GainRef(UndtResult r) { double v = FixedGain && r.Mode != "beam_field" ? Reference(r) : double.NaN; return v > 0 ? v : double.NaN; }

        /// <summary>结果或显示方式变了：截面图（和色标）、A 扫、三维里的截面贴图、读数。固定 ↔ 归一换了（增益切换、换到声场）色窗上沿复位到 +6 / 0 dB。</summary>
        void Redraw()
        {
            UndtResult r = result;
            if (r == null) return;
            double refValue = GainRef(r);
            if (!double.IsNaN(refValue) != topFixed) { topFixed = !topFixed; topDb = topFixed ? 6 : 0; }
            view.RfMode = r.Kind == "rf";
            view.SetResult(r, view.RfMode, refValue, topDb, rangeBox.Value);
            view.ValueAtCursor = CursorValue;
            if (double.IsNaN(view.CursorX)) { view.CursorX = r.PeakX * 1e3; view.CursorZ = r.PeakZ * 1e3; }
            if (r.AscanRf != null) ascan.SetTrace(r.AscanRf, r.AscanT0 * 1e6, r.AscanDt * 1e6, stale, r.AscanEnv);   // 采集窗起点自动（t0 > 0）：时间轴从 AscanT0 起
            else ascan.SetTrace(null, 0, 1, false);
            drawer.SetFmc(r, stale);
            LinkAscan();
            SetSection();
            if (!view.BarDragging) ShowGrid();
            drawer.Invalidate();
        }

        /// <summary>小图墙：当前帧的分图（只画 z ≤ T 那几行，多视图 z > T 都是 NaN）、哪些参与融合、动态范围。没开或没有分图时清空。</summary>
        void ShowGrid()
        {
            UndtResult r = result;
            if (!GridOn || r == null || r.Views == null) { grid.SetData(null, 0, 0, null, null, 0); return; }
            OrientGrid();   // 工件换了（截面宽扁 ↔ 高瘦）
            int rows = 0;
            while (rows < r.NZ && r.Z0 + rows * r.DZ <= r.T + 1e-12) rows++;
            if (rows < 2) rows = r.NZ;
            uint m = Fused;
            grid.SetData(r.Views, r.NX, rows, r.ViewIds.Select(b => WeldSetup.ViewNames[b]).ToArray(), r.ViewIds.Select(b => (m & (1u << b)) != 0).ToArray(), rangeBox.Value);
        }

        /// <summary>光标处的读数：包络 dB（固定增益相对参考孔，归一相对这一帧最大值）；射频是相对同一个 0 dB 的幅值（= 1 时色标正满幅）。过期的图、全零的图（没有回波）不给读数。</summary>
        double CursorValue(double x, double z) { return Amplitude(result, result == null ? double.NaN : result.ValueAt(x / 1e3, z / 1e3)); }

        /// <summary>一个幅值（截面像素或 A 扫样点，同一刻度）→ 读数：包络 dB、射频线性幅值；参考是 0（全零归一）或包络为 0 时 NaN，不写 ±∞ dB。</summary>
        double Amplitude(UndtResult r, double v)
        {
            if (r == null || stale || double.IsNaN(v)) return double.NaN;
            double reference = GainRef(r);
            if (double.IsNaN(reference)) reference = r.MaxAbs;
            if (!(reference > 0) || r.Kind != "rf" && v == 0) return double.NaN;
            return r.Kind == "rf" ? v / reference : 20 * Math.Log10(Math.Abs(v) / reference);
        }

        /// <summary>A 扫在 t（µs）处的样点（线性插值；射频取 RF、包络取包络），出了这条 A 扫 NaN。和 S 扫图像同一刻度（图像就是各角度 A 扫按声时取样）。</summary>
        static double AscanAt(UndtResult r, double t)
        {
            float[] a = r.Kind == "rf" ? r.AscanRf : r.AscanEnv;
            if (a == null || a.Length < 2 || double.IsNaN(t) || !(r.AscanDt > 0)) return double.NaN;
            double u = (t * 1e-6 - r.AscanT0) / r.AscanDt;
            if (!(u >= 0 && u <= a.Length - 1)) return double.NaN;
            int k = Math.Min((int)u, a.Length - 2);
            return a[k] + (a[k + 1] - a[k]) * (u - k);
        }

        /// <summary>截面光标的深度 → 所选声线上那一深度的 A 扫时刻（内核给的声线表）。</summary>
        void LinkAscan()
        {
            UndtResult r = result;
            if (r != null && r.RayT != null && !double.IsNaN(view.CursorZ))
            {
                ascan.CursorTime = r.TimeAtDepth(view.CursorZ / 1e3) * 1e6;
                ascan.Invalidate();
                if (!drawer.Open) drawer.Invalidate(new Rectangle(0, 0, drawer.Width, Drawer.StripH));   // 收起时迷你条上的光标
            }
            ShowInfo();
        }

        double RealDepth(double z) { return z <= setup.T ? z : 2 * setup.T - z; }

        // 读数：结果区状态条右边是峰值（灰字标签 + 蓝色关键值）；抽屉标签条右边是十字光标的深度、（S 扫）A 扫时刻、幅值。剖线页跟着光标
        void ShowInfo()
        {
            ShowProfiles();
            UndtResult r = result;
            if (r == null) return;
            if (stale) { stateBar.SetReadout(null, null, -1); drawer.SetReadout(null, null, -1); return; }   // 过期（手动模式等 F5、实时在算）：不留上一帧的测量值
            double reference = Reference(r);
            Func<double, string> mm = d => Theme.Num(d, "0.0");
            if (r.Views != null && ShownViews == 0) stateBar.SetReadout(new[] { "" }, new[] { "一个视图都没选（点小图勾选）" }, -1);
            else if (!(r.PeakValue > 0)) stateBar.SetReadout(new[] { "" }, new[] { "无回波" }, -1);   // 空白工程、视图里没有反射体：不写 −∞ dB
            else if (r.Mode == "beam_field") stateBar.SetReadout(new[] { "峰值深度", "x" }, new[] { mm(RealDepth(r.PeakZ * 1e3)) + " mm", mm(r.PeakX * 1e3) + " mm" }, 0);
            else if (!double.IsNaN(reference) && r.Kind != "rf")   // 标定模式写明是相对实测参考孔的 dB（名义模式的 0 dB 是虚拟 Φ2 孔）
                stateBar.SetReadout(new[] { double.IsNaN(r.CalRef) ? "峰值" : "峰值（实测参考孔）", "x", "z" }, new[] { Theme.Num(20 * Math.Log10(r.PeakValue / reference), "+0.0;-0.0") + " dB", mm(r.PeakX * 1e3), mm(r.PeakZ * 1e3) + " mm" }, 0);
            else stateBar.SetReadout(new[] { "峰值 x", "z" }, new[] { mm(r.PeakX * 1e3), mm(r.PeakZ * 1e3) + " mm" }, -1);
            drawer.Title = r.AscanRf != null ? "A 扫 " + Theme.Num(r.Angle, "0.#") + "°" : "A 扫";
            if (double.IsNaN(view.CursorZ)) { drawer.SetReadout(null, null, -1); return; }
            double t = r.Mode == "sscan" && r.AscanRf != null ? ascan.CursorTime : double.NaN;   // A 扫时刻只有 S 扫有
            // 停在 A 扫页：幅值就是 A 扫在这个时刻的样点（横移光标深度不变、时刻不变，幅值也不变）；别的页是截面光标处的像素，写明「截面幅值」
            bool onAscan = !double.IsNaN(t) && drawer.Tab == Drawer.AscanTab;
            double v = onAscan ? Amplitude(r, AscanAt(r, t)) : CursorValue(view.CursorX, view.CursorZ);
            var labels = new System.Collections.Generic.List<string> { "深度" };
            var values = new System.Collections.Generic.List<string> { mm(RealDepth(view.CursorZ)) + " mm" };
            if (!double.IsNaN(t)) { labels.Add(""); values.Add(Theme.Num(t, "0.00") + " µs"); }
            if (!double.IsNaN(v)) { labels.Add(onAscan ? "幅值" : "截面幅值"); values.Add(r.Kind == "rf" ? Theme.Num(v, "0.00") : Theme.Num(v, "0.0") + " dB"); }
            drawer.SetReadout(labels.ToArray(), values.ToArray(), 0);
        }

        /// <summary>剖线页：过十字光标的那一行（横剖线，固定 z）和那一列（竖剖线，固定 x），直接从当前帧图像里切（不调内核），
        /// 纵轴和主图同一套 dB（固定增益上沿 +6 dB、相对参考孔；归一上沿 0 dB、相对这一帧最大值；跨度 = 动态范围）。光标不在成像网格里那张空着。</summary>
        void ShowProfiles()
        {
            UndtResult r = result;
            ProfileView h = drawer.RowProfile, c = drawer.ColProfile;
            int iz = -1, ix = -1;
            if (r != null && !double.IsNaN(view.CursorX))
            {
                iz = (int)Math.Round((view.CursorZ / 1e3 - r.Z0) / r.DZ);
                ix = (int)Math.Round((view.CursorX / 1e3 - r.X0) / r.DX);
            }
            double refValue = r == null ? double.NaN : GainRef(r), reference = r == null ? 0 : double.IsNaN(refValue) ? r.MaxAbs : refValue, top = topDb;   // 和主图、色标同一个色窗
            bool inRow = iz >= 0 && iz < (r != null ? r.NZ : 0), inCol = ix >= 0 && ix < (r != null ? r.NX : 0);
            bool none = r != null && (!(reference > 0) || !(r.PeakValue > 0));   // 全零图（空白工程、视图里没有反射体）：没有 0 dB，不画一条贴底的线
            if (none) inRow = inCol = false;
            h.EmptyText = c.EmptyText = r == null ? "剖线" : none ? "无回波" : "光标不在成像范围里";
            if (r == null || !inRow) h.Set("", "", null, 0, 1, 1, 0, 40, double.NaN, false);
            if (r == null || !inCol) c.Set("", "", null, 0, 1, 1, 0, 40, double.NaN, false);
            if (r == null || !inRow && !inCol) return;
            Func<double, string> mm = d => Theme.Num(d, "0.0") + " mm";
            if (inRow)
            {
                var row = new float[r.NX];
                Array.Copy(r.Image, iz * r.NX, row, 0, r.NX);
                h.Set("横剖线 z = " + mm(view.CursorZ), "x (mm)", row, r.X0 * 1e3, r.DX * 1e3, reference, top, rangeBox.Value, view.CursorX, stale);
            }
            if (inCol)
            {
                var col = new float[r.NZ];
                for (int i = 0; i < r.NZ; i++) col[i] = r.Image[i * r.NX + ix];
                c.Set("竖剖线 x = " + mm(view.CursorX), "z (mm)", col, r.Z0 * 1e3, r.DZ * 1e3, reference, top, rangeBox.Value, view.CursorZ, stale);
            }
        }
    }
}
