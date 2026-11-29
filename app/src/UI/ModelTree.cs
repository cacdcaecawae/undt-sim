// 模型树（工作台左栏）：工件 → 探头 → 缺陷（每条缺陷一个子项）→ 环境 → 成像范围，按 CIVA 的工艺阶段固定排序、最多两层，不能拖动排序（缺陷顺序没有物理意义）。
// 每行：阶段图标、名字（阶段粗体，缺陷子项正常字重、缩进、左边一道引导线）、灰色短摘要（不展开也看得到关键值）、最右边状态点：
// 只在要人注意时画 —— 橙 ● 改过还没算（手动模式）/ 红 ⚠ 参数不合理 / 空心 ○ 缺陷关闭；最新（Ok）不画（原来满屏绿 ✓，是噪音）。
// 选中整行浅蓝底；「缺陷」行尾一个 ＋（新增），缺陷上右键：新增、复制、启用 / 关闭、删除；↑ / ↓ 换节点，Delete 删缺陷。
// 收起（Compact）是 40 px 的竖图标条：5 个阶段图标（有 ⚠ / ● 时右上角一个小点），悬停写名字和摘要，点一个图标工作台就把左栏展开、属性页换到那一阶段。
// 标题行右头一个 ‹（左栏收成图标条，属性页一起收），图标条顶上一个 ›（展开）：给图形区让地方（工作台记住用户收起的，宽窄屏切换时不弹回）。
// 行由工作台按参数和诊断给（WeldForm.RefreshTree），这里只管画、点、键盘和右键菜单。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace UndtSim
{
    class ModelTree : Control
    {
        public const int Ok = 0, Pending = 1, Error = 2, Off = 3;   // 状态点
        public static readonly string[] Names = { "工件", "探头", "缺陷", "环境", "成像范围" };
        static readonly IconBar.IconPainter[] StageIcons = { Icons.Block, Icons.Probe, Icons.Defect, Icons.Env, Icons.Area };

        /// <summary>一行：阶段（WeldSetup.Stage*）、缺陷下标（阶段行为 −1）、名字、摘要、状态点；On：缺陷启用着（右键菜单写「关闭」还是「启用」）。</summary>
        internal sealed class Row
        {
            public int Stage, Flaw = -1, State;
            public string Text, Summary = "";
            public bool On = true;
        }

        internal List<Row> Rows = new List<Row>();
        int sel, hover = -1, scroll;
        bool compact, plusHot;
        readonly ToolTip tip = new ToolTip { InitialDelay = 300 };
        string tipText;
        ContextMenuStrip menu;

        /// <summary>选中变了（点、键盘、Select）：工作台换属性页、换洋红高亮。</summary>
        public event Action Selected;
        /// <summary>点了一行 / 一个图标（包括已选中的那个）、键盘换行：属性面板收着时工作台把它展开。</summary>
        public event Action Picked;
        /// <summary>标题行的 ‹ / ›：工作台收起 / 展开模型树。</summary>
        internal readonly FoldButton Fold = new FoldButton();
        /// <summary>新增（缺陷种类下标）、复制 / 启用关闭 / 删除（缺陷下标）。</summary>
        public event Action<int> AddFlaw, CopyFlaw, ToggleFlaw, DeleteFlaw;

        public ModelTree()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Back;
            TabStop = true;
            AccessibleRole = AccessibleRole.Outline;
            AccessibleName = "模型树";
            Controls.Add(Fold);
            tip.SetToolTip(Fold, "收起模型树");
        }

        // 完整时在标题行右头（和状态点一列），图标条时在标题行正中
        void PlaceFold()
        {
            int s = Fold.Width;
            Fold.Location = new Point(compact ? (Width - s) / 2 : Width - Theme.Px(8) - s, (TitleH - s) / 2);
        }

        public int Stage { get { return Rows.Count > 0 ? Rows[sel].Stage : 0; } }
        public int Flaw { get { return Rows.Count > 0 ? Rows[sel].Flaw : -1; } }

        /// <summary>40 px 图标条（窄屏自动、‹ 手动）。</summary>
        public bool Compact
        {
            get { return compact; }
            set
            {
                if (compact == value) return;
                compact = value;
                scroll = 0; hover = -1;
                Fold.Shrink = !value;
                tip.SetToolTip(Fold, value ? "展开模型树" : "收起模型树");
                PlaceFold();
                Invalidate();
            }
        }
        public static int CompactWidth { get { return Theme.Px(40); } }

        public static int TitleH { get { return Theme.Px(34); } }
        static int RowH { get { return Theme.Px(26); } }
        static int CellH { get { return Theme.Px(38); } }
        static int Top0 { get { return TitleH + Theme.Px(4); } }

        int Find(int stage, int flaw) { return Rows.FindIndex(r => r.Stage == stage && r.Flaw == flaw); }

        /// <summary>某一行的状态点（测试用）；没有这一行返回 −1。</summary>
        internal int StateOf(int stage, int flaw) { int i = Find(stage, flaw); return i < 0 ? -1 : Rows[i].State; }

        /// <summary>换一套行（参数、状态变了）：选中留在同一阶段 / 同一缺陷，那条缺陷没了退到「缺陷」行。不发 Selected。</summary>
        public void SetRows(List<Row> rows)
        {
            int st = Stage, fl = Flaw;
            Rows = rows;
            sel = Find(st, fl);
            if (sel < 0) sel = Math.Max(0, Find(st, -1));
            hover = -1;
            ClampScroll();
            Describe();
            Invalidate();
        }

        /// <summary>选中某一行（消息抽屉点一条、属性面板里点缺陷名、新增 / 复制后）；那条缺陷没有就选「缺陷」行。raise：发 Selected。</summary>
        public void Select(int stage, int flaw, bool raise = true)
        {
            int i = Find(stage, flaw);
            if (i < 0) i = Find(stage, -1);
            if (i < 0) return;
            sel = i;
            EnsureVisible();
            Describe();
            Invalidate();
            if (raise) { var h = Selected; if (h != null) h(); }
        }

        void Pick(int i)
        {
            if (i < 0 || i >= Rows.Count) return;
            bool changed = i != sel;
            sel = i;
            EnsureVisible();
            Describe();
            Invalidate();
            if (changed) { var h = Selected; if (h != null) h(); }
            var p = Picked; if (p != null) p();   // 点已选中的那行也发：选中没变，不重建属性页
        }

        void Describe() { AccessibleDescription = Rows.Count > 0 ? Rows[sel].Text + " " + Rows[sel].Summary : ""; }

        // ---------------- 位置 ----------------

        Rectangle RowRect(int i) { return new Rectangle(0, Top0 + i * RowH - scroll, Width, RowH); }

        int RowAt(Point p)
        {
            int y = p.Y - Top0 + scroll;
            if (p.Y < TitleH || y < 0) return -1;
            int i = y / RowH;
            return i < Rows.Count ? i : -1;
        }

        Rectangle PlusRect(int i) { Rectangle r = RowRect(i); int s = Theme.Px(20); return new Rectangle(Width - Theme.Px(30) - s, r.Y + (RowH - s) / 2, s, s); }

        // 图标条：标题行（放 ›）下面一格一个阶段
        Rectangle CellRect(int stage) { return new Rectangle(0, Top0 + stage * CellH, Width, CellH); }

        int StageAt(Point p) { int y = p.Y - Top0; return y >= 0 && y / CellH < Names.Length ? y / CellH : -1; }

        /// <summary>某一行在控件里的位置（测试拿来点）；窄屏时是那个阶段的图标格。</summary>
        internal Rectangle RowBounds(int stage, int flaw) { return compact ? CellRect(stage) : RowRect(Math.Max(0, Find(stage, flaw))); }

        /// <summary>测试用：在那一行（窄屏：那个图标）上按一下鼠标，走和鼠标一样的路（右键弹菜单）。</summary>
        internal void ClickForTest(int stage, int flaw, MouseButtons button = MouseButtons.Left)
        {
            Rectangle r = RowBounds(stage, flaw);
            OnMouseDown(new MouseEventArgs(button, 1, r.X + Theme.Px(20), r.Y + r.Height / 2, 0));
        }

        /// <summary>测试用：按一个键（↑ / ↓ / Delete / 菜单键），走和键盘一样的路。</summary>
        internal void KeyForTest(Keys k) { OnKeyDown(new KeyEventArgs(k)); }

        /// <summary>测试用：名字或摘要放不下、被省略号截断的第一行（「名字 摘要」）；都放得下返回 null。摘要也查：原来放过它，「16 阵元 · 切角 36°」被截成「切角…」没人发现。</summary>
        internal string Clipped()
        {
            if (compact) return null;
            foreach (Row r in Rows)
            {
                int x, right;
                Span(r, out x, out right);
                int tw = TextRenderer.MeasureText(r.Text, FontOf(r), Size.Empty, Measure).Width;
                if (tw > right - x || r.Summary.Length > 0 && x + tw + Gap + TextRenderer.MeasureText(r.Summary, Theme.Small, Size.Empty, Measure).Width > right) return r.Text + " " + r.Summary;
            }
            return null;
        }

        /// <summary>阶段行粗体（树的骨架），缺陷子项正常字重。</summary>
        static Font FontOf(Row r) { return r.Flaw >= 0 ? Theme.Body : Theme.Bold; }

        // 一行里名字从哪开始、名字和摘要最多画到哪（右边留给 ＋ 和状态点：最宽的 ⚠ 到右边 21 px，留 24）
        void Span(Row r, out int x, out int right)
        {
            x = Theme.Px(12) + Theme.Px(14) + (r.Flaw >= 0 ? Theme.Px(16) : Theme.Px(8));   // 缺陷子项缩进到父项文字后面一点
            right = Width - Theme.Px(24) - (r.Stage == WeldSetup.StageFlaws && r.Flaw < 0 ? Theme.Px(26) : 0);
        }

        static int Gap { get { return Theme.Px(6); } }   // 名字和灰字摘要之间（粗黑 / 细灰对比已经分得开）

        /// <summary>测试用：「缺陷」行尾的 ＋ 在哪。</summary>
        internal Rectangle PlusBounds { get { return PlusRect(Math.Max(0, Find(WeldSetup.StageFlaws, -1))); } }

        /// <summary>最近弹出的菜单（测试点里面的项）。</summary>
        internal ContextMenuStrip OpenMenu { get { return menu; } }

        int ContentH { get { return Theme.Px(4) + Rows.Count * RowH + Theme.Px(8); } }

        void ClampScroll() { scroll = Math.Max(0, Math.Min(Math.Max(0, ContentH - (Height - TitleH)), scroll)); }

        void EnsureVisible()
        {
            if (compact || Rows.Count == 0) return;
            Rectangle r = RowRect(sel);
            if (r.Top < Top0) scroll -= Top0 - r.Top;
            else if (r.Bottom > Height) scroll += r.Bottom - Height;
            ClampScroll();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); ClampScroll(); PlaceFold(); }

        // ---------------- 鼠标、键盘 ----------------

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = compact ? StageAt(e.Location) : RowAt(e.Location);
            bool ph = !compact && h >= 0 && Rows[h].Stage == WeldSetup.StageFlaws && Rows[h].Flaw < 0 && PlusRect(h).Contains(e.Location);
            if (h != hover || ph != plusHot) { hover = h; plusHot = ph; Invalidate(); }
            string t = null;
            if (compact && h >= 0) { int i = Find(h, -1); t = Names[h] + (i >= 0 && Rows[i].Summary.Length > 0 ? " · " + Rows[i].Summary : ""); }
            else if (ph) t = "新增缺陷";
            if (t != tipText) { tipText = t; tip.SetToolTip(this, t); }
            Cursor = ph || compact && h >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; plusHot = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (compact)
            {
                int s = StageAt(e.Location);
                if (s >= 0 && e.Button == MouseButtons.Left) Pick(Find(s, -1));
                return;
            }
            int i = RowAt(e.Location);
            if (i < 0) return;
            Row r = Rows[i];
            if (e.Button == MouseButtons.Left && r.Stage == WeldSetup.StageFlaws && r.Flaw < 0 && PlusRect(i).Contains(e.Location)) { Show(AddMenu(), new Point(PlusRect(i).Left, PlusRect(i).Bottom + Theme.Px(2))); return; }
            Pick(i);
            if (e.Button == MouseButtons.Right && r.Stage == WeldSetup.StageFlaws) Show(FlawMenu(r.Flaw), e.Location);
        }

        void Show(ContextMenuStrip m, Point at)
        {
            if (menu != null) menu.Dispose();
            menu = m;
            m.Show(this, at);
        }

        /// <summary>「新增」菜单：7 种缺陷。</summary>
        internal ContextMenuStrip AddMenu()
        {
            var m = Ios.Menu();
            for (int k = 0; k < WeldFlaw.KindNames.Length; k++)
            {
                int j = k;
                m.Items.Add(new ToolStripMenuItem(WeldFlaw.KindNames[k], null, (s, e) => { var h = AddFlaw; if (h != null) h(j); }));
            }
            return m;
        }

        /// <summary>缺陷的右键菜单（flaw = −1：「缺陷」行，只能新增）：新增 ▸、复制、启用 / 关闭、删除。</summary>
        internal ContextMenuStrip FlawMenu(int flaw)
        {
            var m = Ios.Menu();
            ContextMenuStrip add = AddMenu();
            m.Items.Add(new ToolStripMenuItem("新增") { DropDown = add });
            m.Disposed += (s, e) => add.Dispose();   // 自己挂的子菜单不随父菜单释放
            int i = Find(WeldSetup.StageFlaws, flaw);
            if (flaw < 0 || i < 0) return m;
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("复制", null, (s, e) => { var h = CopyFlaw; if (h != null) h(flaw); }));
            m.Items.Add(new ToolStripMenuItem(Rows[i].On ? "关闭" : "启用", null, (s, e) => { var h = ToggleFlaw; if (h != null) h(flaw); }));
            m.Items.Add(new ToolStripMenuItem("删除", null, (s, e) => { var h = DeleteFlaw; if (h != null) h(flaw); }) { ShortcutKeyDisplayString = "Delete" });
            return m;
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || k == Keys.Delete || k == Keys.Apps || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Rows.Count > 0 && (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down))
            {
                int d = e.KeyCode == Keys.Up ? -1 : 1;
                if (compact) Pick(Find(Math.Max(0, Math.Min(Names.Length - 1, Stage + d)), -1));   // 图标条只有阶段
                else Pick(Math.Max(0, Math.Min(Rows.Count - 1, sel + d)));
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Delete && Flaw >= 0) { int k = Flaw; var h = DeleteFlaw; if (h != null) h(k); e.Handled = true; }
            else if ((e.KeyCode == Keys.Apps || e.KeyCode == Keys.F10 && e.Shift) && Stage == WeldSetup.StageFlaws && !compact)
            {
                Rectangle r = RowRect(sel);
                Show(FlawMenu(Flaw), new Point(Theme.Px(40), r.Bottom));
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (!compact) { scroll -= e.Delta / 120 * RowH * 3; ClampScroll(); Invalidate(); }
            base.OnMouseWheel(e);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        // ---------------- 画 ----------------

        const TextFormatFlags Measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;   // 量宽度不能带 EndEllipsis：按 0 宽省略，量出来只剩「…」
        const TextFormatFlags One = Measure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

        static Color Hover { get { return Theme.Shade(Theme.Back, 0.035f); } }

        static void Fill(Graphics g, Rectangle r, Color c)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Theme.Round(r, Theme.CtlRadius)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
            g.SmoothingMode = SmoothingMode.None;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (compact) { PaintCompact(g); return; }
            TextRenderer.DrawText(g, "模型", Theme.Head, new Rectangle(Theme.Px(12), 0, Width - Theme.Px(12), TitleH), Theme.Text, One);
            using (var p = new Pen(Theme.Border)) g.DrawLine(p, 0, TitleH - 1, Width, TitleH - 1);
            g.SetClip(new Rectangle(0, TitleH, Width, Height - TitleH));
            int ic = Theme.Px(14);
            for (int i = 0; i < Rows.Count; i++)
            {
                Row r = Rows[i];
                Rectangle rr = RowRect(i);
                if (rr.Bottom < TitleH || rr.Top > Height) continue;
                var band = Rectangle.FromLTRB(Theme.Px(4), rr.Top + 1, Width - Theme.Px(4), rr.Bottom - 1);
                if (i == sel) Fill(g, band, Theme.Select);
                else if (i == hover) Fill(g, band, Hover);
                bool child = r.Flaw >= 0, on = i == sel, plus = r.Stage == WeldSetup.StageFlaws && !child;
                if (!child)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    StageIcons[r.Stage](g, new RectangleF(Theme.Px(12), rr.Y + (RowH - ic) / 2f, ic, ic), on ? Theme.Accent : Theme.Axis, on);
                    g.SmoothingMode = SmoothingMode.None;
                }
                else using (var p = new Pen(Theme.Border)) g.DrawLine(p, Theme.Px(12) + ic / 2, rr.Top, Theme.Px(12) + ic / 2, rr.Bottom);   // 缩进引导线：从「缺陷」图标正下方一路连下来
                int x, right;
                Span(r, out x, out right);
                Font font = FontOf(r);
                Color fore = r.State == Off ? Theme.Muted : child ? Theme.Label : Theme.Text;
                int tw = Math.Min(right - x, TextRenderer.MeasureText(g, r.Text, font, Size.Empty, Measure).Width);
                TextRenderer.DrawText(g, r.Text, font, new Rectangle(x, rr.Y, tw + 1, RowH), fore, One);
                int sx = x + tw + Gap;
                if (r.Summary.Length > 0 && sx < right - Theme.Px(12))
                    TextRenderer.DrawText(g, r.Summary, Theme.Small, new Rectangle(sx, rr.Y, right - sx, RowH), Theme.Muted, One);
                if (plus)
                {
                    Rectangle pr = PlusRect(i);
                    if (plusHot && i == hover) Fill(g, pr, Theme.Shade(on ? Theme.Select : Theme.Back, 0.07f));
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Icons.Plus(g, RectangleF.Inflate(pr, -Theme.Px(5), -Theme.Px(5)), plusHot && i == hover ? Theme.Accent : Theme.Axis, false);
                    g.SmoothingMode = SmoothingMode.None;
                }
                DrawState(g, r.State, Width - Theme.Px(15), rr.Y + RowH / 2f);
            }
            g.ResetClip();
            int view = Height - TitleH, content = ContentH;
            if (content > view && view > 0)   // 缺陷多了：右边一道细滚动指示
            {
                float h = Math.Max(Theme.Px(20), view * (float)view / content), y = TitleH + (view - h) * scroll / (float)(content - view);
                Fill(g, Rectangle.Round(new RectangleF(Width - Theme.Px(4), y, Theme.Px(3), h)), Theme.Line);
            }
        }

        void PaintCompact(Graphics g)
        {
            using (var p = new Pen(Theme.Border)) g.DrawLine(p, 0, TitleH - 1, Width, TitleH - 1);   // 和属性面板的标题栏一条线
            int ic = Theme.Px(18), box = Theme.Px(30);
            for (int s = 0; s < Names.Length; s++)
            {
                Rectangle c = CellRect(s);
                var b = new Rectangle(c.X + (c.Width - box) / 2, c.Y + (c.Height - box) / 2, box, box);
                bool on = Stage == s;
                if (on) Fill(g, b, Theme.Select);
                else if (hover == s) Fill(g, b, Hover);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                StageIcons[s](g, new RectangleF(b.X + (box - ic) / 2f, b.Y + (box - ic) / 2f, ic, ic), on ? Theme.Accent : Theme.Axis, on);
                int i = Find(s, -1), st = i >= 0 ? Rows[i].State : Ok;
                if (st == Error || st == Pending)   // 这一阶段有 ⚠ / ●：图标右上角一个小点
                {
                    float d = Theme.Px(7);
                    using (var br = new SolidBrush(st == Error ? Theme.Red : Theme.Orange)) g.FillEllipse(br, b.Right - d - Theme.Px(1), b.Top + Theme.Px(1), d, d);
                }
                g.SmoothingMode = SmoothingMode.None;
            }
        }

        /// <summary>状态点：橙 ●、红 ⚠、空心 ○，中心 (cx, cy)；最新（Ok）不画。</summary>
        internal static void DrawState(Graphics g, int state, float cx, float cy)
        {
            if (state == Ok) return;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Theme.Px(5);
            switch (state)
            {
                case Pending:
                    using (var b = new SolidBrush(Theme.Orange)) g.FillEllipse(b, cx - s * 0.8f, cy - s * 0.8f, s * 1.6f, s * 1.6f);
                    break;
                case Error:
                    using (var b = new SolidBrush(Theme.Red)) g.FillPolygon(b, new[] { new PointF(cx, cy - s * 1.15f), new PointF(cx + s * 1.25f, cy + s * 0.95f), new PointF(cx - s * 1.25f, cy + s * 0.95f) });
                    using (var p = new Pen(Color.White, Math.Max(1.2f, Theme.K * 1.3f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawLine(p, cx, cy - s * 0.45f, cx, cy + s * 0.2f);
                        g.DrawLine(p, cx, cy + s * 0.55f, cx, cy + s * 0.6f);
                    }
                    break;
                default:
                    using (var p = new Pen(Theme.Muted, Math.Max(1f, Theme.K * 1.2f))) g.DrawEllipse(p, cx - s * 0.8f, cy - s * 0.8f, s * 1.6f, s * 1.6f);
                    break;
            }
            g.SmoothingMode = old;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { tip.Dispose(); if (menu != null) menu.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
