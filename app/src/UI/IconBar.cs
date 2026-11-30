// 选项控件（高 24、圆角 4，和输入框一套）：
//   IconBar：分段样式的图标按钮组，浅灰底，选中 / 打开的那格白色块、图标蓝色；悬停显示名字。Radio（单选，三维显示方式）、Toggle（各自开关，图层）、Action（点一下做一件事，视角、导出）。
//   Segmented：文字分段（2–3 项、经常切换的：成像模式、包络 / 射频、实时 / 手动、有无楔块）。
//   Dropdown：下拉（低频或 4 项以上的：材料、楔块外形 / 材料、散斑档位、缺陷类型、工件类型），点开是圆角浮层菜单。
//   ToolRow：一行工具（三维视口的工具条），放不下时把能收的（IFoldable）收成「一格 + ⌄」，点开是菜单。工作台顶部的功能区见 Ribbon.cs。
// 图标是 GDI+ 画的矢量图（Icons），跟着 DPI 缩放，不用图片文件。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    /// <summary>工具条放不下时能收成「一格 + ⌄」、点开是菜单的控件（ToolRow 来收）。</summary>
    interface IFoldable
    {
        bool CanFold { get; }
        bool Folded { get; set; }
        int FoldSaving { get; }   // 收起能省多宽：Card 先算好收哪几个再改，不用全展开再一个个收（拖宽窄时每步都来回变宽、多排两遍）
    }

    class IconBar : Control, IFoldable
    {
        public enum Kind { Radio, Toggle, Action }
        public delegate void IconPainter(Graphics g, RectangleF r, Color c, bool on);

        readonly Kind kind;
        readonly string[] tips;
        readonly IconPainter[] icons;
        readonly bool[] on;
        readonly ToolTip tip = new ToolTip { InitialDelay = 300 };
        int hover = -1, press = -1;
        bool folded;

        /// <summary>点了第几格（Radio：选中变了；Toggle：开关变了；Action：按了一下）。代码里改 Selected / SetOn 也会触发。</summary>
        public event Action<int> Changed;

        public IconBar(Kind kind, string[] tips, IconPainter[] icons)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.kind = kind; this.tips = tips; this.icons = icons;
            on = new bool[icons.Length];
            Cursor = Cursors.Hand;
            Size = new Size(icons.Length * Cell + 2 * Pad, Cell + 2 * Pad);
        }

        static int Cell { get { return Theme.Px(24); } }
        static int Pad { get { return 0; } }
        public int Count { get { return icons.Length; } }

        public bool CanFold { get { return icons.Length >= 3; } }   // 一两格收起来反而更宽
        public int FoldSaving { get { return (icons.Length - 1) * Cell - Theme.Px(14); } }

        /// <summary>收起：只剩一格（单选显示选中的那个，别的显示第一个）+ ⌄，点开菜单列出全部。</summary>
        public bool Folded
        {
            get { return folded; }
            set
            {
                if (folded == value) return;
                folded = value;
                hover = press = -1;
                Width = (folded ? Cell + Theme.Px(14) : icons.Length * Cell) + 2 * Pad;
                Invalidate();
            }
        }

        int Face { get { return kind == Kind.Radio && Selected >= 0 ? Selected : 0; } }

        public int Selected
        {
            get { return Array.IndexOf(on, true); }
            set { for (int i = 0; i < on.Length; i++) on[i] = i == value; Invalidate(); Raise(value); }
        }

        public bool IsOn(int i) { return on[i]; }
        public void SetOn(int i, bool v) { if (on[i] == v) return; on[i] = v; Invalidate(); Raise(i); }
        /// <summary>同 SetOn，不发 Changed（代码同步界面用）。</summary>
        public void Set(int i, bool v) { if (on[i] == v) return; on[i] = v; Invalidate(); }

        void Raise(int i) { var h = Changed; if (h != null && i >= 0) h(i); }

        Rectangle CellRect(int i) { return new Rectangle(Pad + i * Cell, Pad, Cell, Cell); }
        int At(Point p)
        {
            if (folded) return ClientRectangle.Contains(p) ? 0 : -1;
            int i = (p.X - Pad) / Cell;
            return p.X >= Pad && i >= 0 && i < icons.Length && p.Y >= 0 && p.Y < Height ? i : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int i = At(e.Location);
            if (i != hover) { hover = i; tip.SetToolTip(this, i >= 0 && !folded ? tips[i] : null); Invalidate(); }
            base.OnMouseMove(e);
        }

        /// <summary>按了第 i 格（点图标和收起时点菜单都走这里）。</summary>
        void Press(int i)
        {
            if (kind == Kind.Radio) { if (!on[i]) Selected = i; }
            else if (kind == Kind.Toggle) SetOn(i, !on[i]);
            else Raise(i);
        }

        /// <summary>收起时点开的菜单（测试直接点里面的项）。</summary>
        internal ContextMenuStrip FoldMenu()
        {
            var m = Ios.Menu();
            for (int i = 0; i < icons.Length; i++)
            {
                int k = i;
                ToolStripItem it = m.Items.Add(tips[i]);
                if (on[i]) it.Font = Theme.Bold;   // 菜单没有打勾那一栏，选中 / 打开的用粗体
                it.Click += (s, e) => Press(k);
            }
            return m;
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; press = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { press = At(e.Location); Invalidate(); } base.OnMouseDown(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            int i = At(e.Location);
            bool hit = e.Button == MouseButtons.Left && i >= 0 && i == press;
            press = -1;
            Invalidate();
            if (hit) { if (folded) FoldMenu().Show(this, new Point(0, Height + Theme.Px(2))); else Press(i); }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.FillRound(g, this, ClientRectangle, Theme.CtlRadius, kind == Kind.Action ? Parent != null ? Parent.BackColor : Theme.Panel : Theme.Fill, Color.Empty);   // 动作按钮不要灰底：一排图标像工具条，不像选项
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int c = 0; c < (folded ? 1 : icons.Length); c++)
            {
                int i = folded ? Face : c;
                bool hot = c == hover || c == press;
                Rectangle r = folded && hot ? new Rectangle(Pad, Pad, Width - 2 * Pad, Cell) : CellRect(c);   // 收起时悬停整个亮
                bool lit = on[i] || c == press;
                if (on[i] || hot)
                {
                    var rr = new RectangleF(r.X + 2.5f, r.Y + 2.5f, r.Width - 5, r.Height - 5);
                    using (var path = Theme.Round(rr, Theme.Px(3)))
                    {
                        if (on[i] && !(folded && hot))
                        {
                            using (var sh = Theme.Round(new RectangleF(rr.X, rr.Y + 1, rr.Width, rr.Height), Theme.Px(3)))   // 一点点投影
                            using (var b = new SolidBrush(Color.FromArgb(18, 0, 0, 0))) g.FillPath(b, sh);
                            using (var b = new SolidBrush(Color.White)) g.FillPath(b, path);
                        }
                        else using (var b = new SolidBrush(Theme.Shade(Theme.Fill, c == press ? 0.1f : 0.05f))) g.FillPath(b, path);
                    }
                }
                float s = Theme.Px(14);
                Rectangle cr = CellRect(c);
                var ir = new RectangleF(cr.X + (cr.Width - s) / 2, cr.Y + (cr.Height - s) / 2, s, s);
                icons[i](g, ir, on[i] ? Theme.Accent : lit ? Theme.Text : Theme.Axis, on[i]);
            }
            if (folded) Theme.Chevron(g, Pad + Cell + Theme.Px(5), Height / 2f, Theme.Muted);
            g.SmoothingMode = SmoothingMode.None;
        }

        protected override void Dispose(bool disposing) { if (disposing) tip.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>文字分段控件（2–3 项、经常切换的选项）：和 IconBar 同款，选中那格白色块；
    /// SetDot(i) 为真时那格字的右上角一个橙色小圆点。</summary>
    class Segmented : Control, IFoldable
    {
        readonly string[] items;
        readonly bool[] dots;
        int selected, hover = -1;
        bool folded;
        public event Action<int> Changed;

        public Segmented(params string[] items)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.items = items;
            dots = new bool[items.Length];
            Cursor = Cursors.Hand;
            Size = new Size(items.Length * CellW + 2 * Pad, Theme.CtlH);
            AccessibleRole = AccessibleRole.PageTabList;
            AccessibleName = string.Join(" / ", items);
        }

        int CellW { get { return Math.Max(Theme.Px(40), items.Max(s => TextRenderer.MeasureText(s, Theme.Body).Width) + Theme.Px(18)); } }
        static int Pad { get { return Theme.Px(2); } }

        /// <summary>第 i 格的字（测试、读屏用）。</summary>
        public string Item(int i) { return items[i]; }
        public int Count { get { return items.Length; } }

        public bool CanFold { get { return true; } }
        public int FoldSaving { get { return (items.Length - 1) * CellW - Theme.Px(14); } }

        /// <summary>收起：只剩选中的那格 + ⌄，点开菜单选。</summary>
        public bool Folded
        {
            get { return folded; }
            set
            {
                if (folded == value) return;
                folded = value;
                hover = -1;
                Width = (folded ? CellW + Theme.Px(14) : items.Length * CellW) + 2 * Pad;
                Invalidate();
            }
        }

        public int Selected
        {
            get { return selected; }
            set { selected = value; Invalidate(); var h = Changed; if (h != null) h(value); }
        }

        /// <summary>选中第 i 格，不触发 Changed（代码同步界面用）。</summary>
        public void Set(int i) { if (selected != i) { selected = i; Invalidate(); } }

        /// <summary>换第 i 格的字（格宽跟着重算）。</summary>
        public void SetItem(int i, string text)
        {
            if (items[i] == text) return;
            items[i] = text;
            Width = (folded ? CellW + Theme.Px(14) : items.Length * CellW) + 2 * Pad;
            Invalidate();
        }

        /// <summary>收起时点开的菜单（测试直接点里面的项）。</summary>
        internal ContextMenuStrip FoldMenu()
        {
            var m = Ios.Menu();
            for (int k = 0; k < items.Length; k++)
            {
                int j = k;
                ToolStripItem it = m.Items.Add(items[k]);
                if (k == selected) it.Font = Theme.Bold;
                it.Click += (s, a) => { if (j != selected) Selected = j; };
            }
            return m;
        }

        public bool Dot(int i) { return dots[i]; }
        public void SetDot(int i, bool v) { if (dots[i] != v) { dots[i] = v; Invalidate(); } }

        int At(Point p)
        {
            if (folded) return ClientRectangle.Contains(p) ? 0 : -1;
            int i = (p.X - Pad) / CellW;
            return p.X >= Pad && i >= 0 && i < items.Length ? i : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e) { int i = At(e.Location); if (i != hover) { hover = i; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            int i = At(e.Location);
            if (e.Button == MouseButtons.Left && i >= 0)
            {
                if (folded) FoldMenu().Show(this, new Point(0, Height + Theme.Px(2)));
                else if (i != selected) Selected = i;
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.FillRound(g, this, ClientRectangle, Theme.CtlRadius, Theme.Fill, Color.Empty);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = CellW;
            for (int c = 0; c < (folded ? 1 : items.Length); c++)
            {
                int i = folded ? selected : c;   // 收起时只画选中的那格
                var r = new RectangleF(Pad + c * w + 0.5f, Pad + 0.5f, w - 1, Height - 2 * Pad - 1);
                if (i == selected || c == hover)
                    using (var path = Theme.Round(r, Theme.Px(3)))
                    {
                        if (i == selected)
                        {
                            using (var sh = Theme.Round(new RectangleF(r.X, r.Y + 1, r.Width, r.Height), Theme.Px(3)))
                            using (var b = new SolidBrush(Color.FromArgb(22, 0, 0, 0))) g.FillPath(b, sh);
                            g.FillPath(Brushes.White, path);
                        }
                        else using (var b = new SolidBrush(Theme.Shade(Theme.Fill, 0.05f))) g.FillPath(b, path);
                    }
                Font f = Theme.Body;
                var cell = Rectangle.Round(r);
                TextRenderer.DrawText(g, items[i], f, cell, i == selected ? Theme.Text : Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                if (dots[i])
                {
                    float tw = TextRenderer.MeasureText(items[i], f, Size.Empty, TextFormatFlags.NoPadding).Width, d = Theme.Px(5);
                    using (var b = new SolidBrush(Theme.Orange)) g.FillEllipse(b, r.X + (r.Width + tw) / 2 + Theme.Px(2), r.Y + Theme.Px(5), d, d);
                }
            }
            if (folded) Theme.Chevron(g, Pad + w + Theme.Px(6), Height / 2f, hover >= 0 ? Theme.Text : Theme.Muted);
            g.SmoothingMode = SmoothingMode.None;
        }
    }

    /// <summary>下拉（低频或 4 项以上的选项）：和输入框同款的白底 1 px 边圆角块，右边 ⌄；点开是圆角浮层菜单，当前项打勾。
    /// 键盘：↑ / ↓ 直接换上一个 / 下一个；回车、空格、F4、Alt+↓ 打开菜单。</summary>
    class Dropdown : Control
    {
        string[] items;
        int selected;
        bool hover;
        ContextMenuStrip open;
        public event Action<int> Changed;

        public Dropdown(string[] items, int selected)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.ComboBox;
            SetItems(items, selected);
        }

        /// <summary>换一套选项（列表来自会变的库时用，例如向导的体检样件跟着试块库）；不触发 Changed。</summary>
        public void SetItems(string[] items, int selected)
        {
            this.items = items;
            this.selected = Math.Max(0, Math.Min(items.Length - 1, selected));
            Size = new Size(Math.Max(Theme.Px(88), items.Max(s => TextRenderer.MeasureText(s, Theme.Body).Width) + Theme.Px(30)), Theme.CtlH);
            base.Text = items[this.selected];
            Invalidate();
        }

        public int Count { get { return items.Length; } }
        public string Item(int i) { return items[i]; }

        /// <summary>选中第几项；代码里改也触发 Changed（同 Segmented.Selected）。</summary>
        public int Selected
        {
            get { return selected; }
            set { if (value == selected || value < 0 || value >= items.Length) return; selected = value; base.Text = items[value]; Invalidate(); var h = Changed; if (h != null) h(value); }
        }

        /// <summary>点开的菜单（测试直接点里面的项）。</summary>
        internal ContextMenuStrip Menu()
        {
            var m = Ios.Menu();
            m.ShowCheckMargin = true;
            for (int k = 0; k < items.Length; k++)
            {
                int j = k;
                var it = new ToolStripMenuItem(items[k]) { Checked = k == selected };
                it.Click += (s, e) => Selected = j;
                m.Items.Add(it);
            }
            m.MinimumSize = new Size(Width, 0);
            return m;
        }

        void Open()
        {
            if (open != null) open.Dispose();
            open = Menu();
            open.Show(this, new Point(0, Height + Theme.Px(2)));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { Focus(); Open(); } }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || k == Keys.Enter || k == Keys.Space || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F4 || e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space || e.Alt && e.KeyCode == Keys.Down) { Open(); e.Handled = true; }
            else if (e.KeyCode == Keys.Up) { Selected = Math.Max(0, selected - 1); e.Handled = true; }
            else if (e.KeyCode == Keys.Down) { Selected = Math.Min(items.Length - 1, selected + 1); e.Handled = true; }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Theme.FillRound(g, this, ClientRectangle, Theme.CtlRadius, Enabled ? Theme.Panel : Theme.Back, !Enabled ? Theme.Border : Focused ? Theme.Accent : hover ? Theme.EdgeHover : Theme.Edge);   // 和输入框一套：白底 1 px 边
            int cw = Theme.Px(20);
            TextRenderer.DrawText(g, items[selected], Font, new Rectangle(Theme.Px(8), 0, Width - Theme.Px(8) - cw, Height), Enabled ? Theme.Text : Theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            Theme.Chevron(g, Width - cw / 2f - Theme.Px(2), Height / 2f, Theme.Axis);
        }

        protected override void Dispose(bool disposing) { if (disposing && open != null) open.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>一行工具（结果区、三维视口的工具条）：LeftGroup 一组靠左、RightGroup 一组靠右、竖直居中，底边一道细线（Rule）；
    /// 放不下时从右组最右边起、再到左组，把能收的（IFoldable）依次收成「一格 + ⌄」。</summary>
    class ToolRow : Panel
    {
        public readonly FlowLayoutPanel LeftGroup = Flow(), RightGroup = Flow();
        public bool Rule = true;
        bool placing;

        public ToolRow()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Controls.Add(LeftGroup);
            Controls.Add(RightGroup);
            EventHandler place = (s, e) => Place();
            LeftGroup.SizeChanged += place;
            RightGroup.SizeChanged += place;
            VisibleChanged += place;   // 藏着的时候量不准（子控件 Visible 都是 false），显示出来再排一次
        }

        static FlowLayoutPanel Flow() { return new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty }; }

        protected override void OnBackColorChanged(EventArgs e) { LeftGroup.BackColor = RightGroup.BackColor = BackColor; base.OnBackColorChanged(e); }
        protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); Place(); }

        internal void Place()
        {
            if (placing || Width < 10) return;
            placing = true;
            try
            {
                int pad = Theme.Px(8), room = Width - 2 * pad - Theme.Px(10);
                var folds = RightGroup.Controls.Cast<Control>().Reverse().Concat(LeftGroup.Controls.Cast<Control>().Reverse()).Where(c => c.Visible).OfType<IFoldable>().Where(f => f.CanFold).ToList();
                Func<int> need = () => LeftGroup.GetPreferredSize(Size.Empty).Width + RightGroup.GetPreferredSize(Size.Empty).Width;   // FlowLayoutPanel 只量 Visible 的子控件
                int full = need() + folds.Where(f => f.Folded).Sum(f => f.FoldSaving);   // 全展开时要多宽
                foreach (IFoldable f in folds) { bool fold = full > room; f.Folded = fold; if (fold) full -= f.FoldSaving; }
                LeftGroup.Size = LeftGroup.GetPreferredSize(Size.Empty);
                RightGroup.Size = RightGroup.GetPreferredSize(Size.Empty);
                int h = Height - 1;
                LeftGroup.Location = new Point(pad, (h - LeftGroup.Height) / 2);
                RightGroup.Location = new Point(Math.Max(LeftGroup.Right + Theme.Px(10), Width - pad - RightGroup.Width), (h - RightGroup.Height) / 2);
            }
            finally { placing = false; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Rule) using (var p = new Pen(Theme.Border)) e.Graphics.DrawLine(p, 0, Height - 1, Width, Height - 1);
        }
    }

    /// <summary>三维工具、模型树阶段的矢量图标（在 r 里画，颜色 c）。立方体都按等轴测画：顶面、左面（正面）、右面（侧面）。</summary>
    static class Icons
    {
        // 等轴测立方体的 7 个可见顶点 + 背后那个：top 四点、底下三点
        struct Cube
        {
            public PointF T0, T1, T2, T3, B1, B2, B3, Back;   // T0 上、T1 右、T2 前（中心）、T3 左；B1 右下、B2 前下、B3 左下；Back 背后下面
            public Cube(RectangleF r, float h = 1)
            {
                float x0 = r.Left, x1 = r.Right, cx = (x0 + x1) / 2, w = r.Width, top = r.Top + (r.Height - (0.5f + 0.5f * h) * w) / 2, q = w * 0.25f, d = w * 0.5f * h;
                T0 = new PointF(cx, top); T1 = new PointF(x1, top + q); T2 = new PointF(cx, top + 2 * q); T3 = new PointF(x0, top + q);
                B1 = new PointF(x1, top + q + d); B2 = new PointF(cx, top + 2 * q + d); B3 = new PointF(x0, top + q + d); Back = new PointF(cx, top + d);
            }
            public PointF[] Top { get { return new[] { T0, T1, T2, T3 }; } }
            public PointF[] Left { get { return new[] { T3, T2, B2, B3 }; } }
            public PointF[] Right { get { return new[] { T2, T1, B1, B2 }; } }
            public PointF[] Outline { get { return new[] { T0, T1, B1, B2, B3, T3 }; } }
        }

        static Color Mix(Color c, float white) { return Color.FromArgb((int)(c.R + (255 - c.R) * white), (int)(c.G + (255 - c.G) * white), (int)(c.B + (255 - c.B) * white)); }
        static Pen P(Color c, float w = 1.4f) { return new Pen(c, Math.Max(1f, w * Theme.K)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }; }
        static void Fill(Graphics g, PointF[] pts, Color c) { using (var b = new SolidBrush(c)) g.FillPolygon(b, pts); }

        static void Faces(Graphics g, Cube k, Color c, int alpha = 255)
        {
            Fill(g, k.Top, Color.FromArgb(alpha, Mix(c, 0.55f)));
            Fill(g, k.Left, Color.FromArgb(alpha, Mix(c, 0.25f)));
            Fill(g, k.Right, Color.FromArgb(alpha, c));
        }

        static void Edges(Graphics g, Cube k, Color c, bool hidden = false)
        {
            using (var p = P(c))
            {
                g.DrawPolygon(p, k.Outline);
                g.DrawLines(p, new[] { k.T3, k.T2, k.T1 });
                g.DrawLine(p, k.T2, k.B2);
            }
            if (hidden)
                using (var p = P(c, 1f)) { p.DashStyle = DashStyle.Dot; g.DrawLines(p, new[] { k.B3, k.Back, k.B1 }); g.DrawLine(p, k.Back, k.T0); }
        }

        // ---- 显示方式（三维视口底下那组单选）----
        public static void ShadedEdges(Graphics g, RectangleF r, Color c, bool on) { var k = new Cube(r); Faces(g, k, c); Edges(g, k, Theme.Shade(c, 0.3f)); }
        public static void Shaded(Graphics g, RectangleF r, Color c, bool on) { Faces(g, new Cube(r), c); }
        public static void Wire(Graphics g, RectangleF r, Color c, bool on) { Edges(g, new Cube(r), c, true); }
        public static void XRay(Graphics g, RectangleF r, Color c, bool on) { var k = new Cube(r); Faces(g, k, c, 70); Edges(g, k, c, true); }

        public static void Section(Graphics g, RectangleF r, Color c, bool on)
        {
            var k = new Cube(r);
            Edges(g, k, c);
            PointF a = Mid(k.T3, k.T2), b = Mid(k.T0, k.T1), bb = Mid(k.Back, k.B1), ab = Mid(k.B3, k.B2);   // 竖着切开的一刀
            Fill(g, new[] { a, b, bb, ab }, Color.FromArgb(150, c));
            using (var p = P(c)) g.DrawPolygon(p, new[] { a, b, bb, ab });
        }

        static PointF Mid(PointF a, PointF b) { return new PointF((a.X + b.X) / 2, (a.Y + b.Y) / 2); }

        // ---- 视角 ----
        static void ViewCube(Graphics g, RectangleF r, Color c, int face)
        {
            var k = new Cube(r);
            if (face == 0) Faces(g, k, c, 140);
            else Fill(g, face == 1 ? k.Left : face == 2 ? k.Top : k.Right, Color.FromArgb(200, c));
            Edges(g, k, c);
        }
        public static void Iso(Graphics g, RectangleF r, Color c, bool on) { ViewCube(g, r, c, 0); }
        public static void Front(Graphics g, RectangleF r, Color c, bool on) { ViewCube(g, r, c, 1); }
        public static void Top(Graphics g, RectangleF r, Color c, bool on) { ViewCube(g, r, c, 2); }
        public static void Side(Graphics g, RectangleF r, Color c, bool on) { ViewCube(g, r, c, 3); }

        /// <summary>复位：四个角的取景框 + 中间一点。</summary>
        public static void Fit(Graphics g, RectangleF r, Color c, bool on)
        {
            float l = r.Width * 0.3f;
            using (var p = P(c, 1.6f))
            {
                g.DrawLines(p, new[] { new PointF(r.Left, r.Top + l), new PointF(r.Left, r.Top), new PointF(r.Left + l, r.Top) });
                g.DrawLines(p, new[] { new PointF(r.Right - l, r.Top), new PointF(r.Right, r.Top), new PointF(r.Right, r.Top + l) });
                g.DrawLines(p, new[] { new PointF(r.Right, r.Bottom - l), new PointF(r.Right, r.Bottom), new PointF(r.Right - l, r.Bottom) });
                g.DrawLines(p, new[] { new PointF(r.Left + l, r.Bottom), new PointF(r.Left, r.Bottom), new PointF(r.Left, r.Bottom - l) });
            }
            float d = r.Width * 0.22f;
            using (var b = new SolidBrush(c)) g.FillEllipse(b, r.X + (r.Width - d) / 2, r.Y + (r.Height - d) / 2, d, d);
        }

        // ---- 图层 ----
        /// <summary>试块：扁平的板。</summary>
        public static void Block(Graphics g, RectangleF r, Color c, bool on) { var k = new Cube(r, 0.35f); Faces(g, k, c, on ? 255 : 110); Edges(g, k, c); }

        /// <summary>探头：一块楔块上面一排阵元。</summary>
        public static void Probe(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height, x = r.X + w * 0.12f, bw = w * 0.76f, by = r.Y + h * 0.42f, bh = h * 0.42f;
            using (var path = Theme.Round(new RectangleF(x, by, bw, bh), w * 0.08f))
            {
                using (var b = new SolidBrush(Color.FromArgb(on ? 255 : 110, Mix(c, 0.45f)))) g.FillPath(b, path);
                using (var p = P(c)) g.DrawPath(p, path);
            }
            using (var p = P(c, 1.8f))
                for (int i = 0; i < 5; i++) { float ex = x + bw * (0.14f + 0.18f * i); g.DrawLine(p, ex, r.Y + h * 0.14f, ex, by - h * 0.06f); }
        }

        /// <summary>缺陷：板里一道裂纹。</summary>
        public static void Defect(Graphics g, RectangleF r, Color c, bool on)
        {
            using (var p = P(c)) using (var path = Theme.Round(new RectangleF(r.X + 0.5f, r.Y + r.Height * 0.18f, r.Width - 1, r.Height * 0.64f), r.Width * 0.12f)) g.DrawPath(p, path);
            float w = r.Width, h = r.Height;
            var crack = new[] { new PointF(r.X + w * 0.2f, r.Y + h * 0.55f), new PointF(r.X + w * 0.4f, r.Y + h * 0.4f), new PointF(r.X + w * 0.55f, r.Y + h * 0.6f), new PointF(r.X + w * 0.8f, r.Y + h * 0.42f) };
            using (var p = P(on ? Theme.Red : c, 2f)) g.DrawLines(p, crack);
        }

        /// <summary>结果剖面：一块竖着的彩色截面（打开时是色表的颜色）。</summary>
        public static void Slice(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height;
            var pts = new[] { new PointF(r.X + w * 0.12f, r.Y + h * 0.28f), new PointF(r.X + w * 0.88f, r.Y + h * 0.08f), new PointF(r.X + w * 0.88f, r.Y + h * 0.72f), new PointF(r.X + w * 0.12f, r.Y + h * 0.92f) };
            if (on)
                using (var b = new LinearGradientBrush(new PointF(r.X, r.Y), new PointF(r.X, r.Bottom), Color.FromArgb(0, 70, 220), Color.Red))
                {
                    var blend = new ColorBlend { Positions = new[] { 0f, 0.35f, 0.65f, 1f }, Colors = new[] { Color.FromArgb(30, 60, 220), Color.FromArgb(0, 200, 230), Color.FromArgb(250, 220, 0), Color.FromArgb(240, 40, 30) } };
                    b.InterpolationColors = blend;
                    g.FillPolygon(b, pts);
                }
            else Fill(g, pts, Color.FromArgb(60, c));
            using (var p = P(c)) g.DrawPolygon(p, pts);
        }

        // ---- 卡片标题栏的小按钮 ----
        // 托盘（开口朝上的 U）+ 竖箭头：朝上 = 导出（存成文件），朝下 = 导入
        static void TrayArrow(Graphics g, RectangleF r, Color c, bool up)
        {
            float w = r.Width, h = r.Height, cx = r.X + w / 2, y0 = r.Y + h * 0.06f, y1 = r.Y + h * 0.66f, a = w * 0.22f;
            using (var p = P(c))
            {
                g.DrawLines(p, new[] { new PointF(r.X + w * 0.08f, r.Y + h * 0.52f), new PointF(r.X + w * 0.08f, r.Y + h * 0.92f), new PointF(r.Right - w * 0.08f, r.Y + h * 0.92f), new PointF(r.Right - w * 0.08f, r.Y + h * 0.52f) });
                g.DrawLine(p, cx, y0, cx, y1);
                float tip = up ? y0 : y1, d = up ? a : -a;
                g.DrawLines(p, new[] { new PointF(cx - a, tip + d), new PointF(cx, tip), new PointF(cx + a, tip + d) });
            }
        }
        public static void Export(Graphics g, RectangleF r, Color c, bool on) { TrayArrow(g, r, c, true); }

        /// <summary>闸门：一条 A 扫波形，中间一段被两道竖线框起来（打开时竖线是橙色，和图上的闸门一样）。</summary>
        public static void Gate(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height, mid = r.Y + h * 0.62f;
            var wave = new[] { new PointF(r.X, mid), new PointF(r.X + w * 0.3f, mid), new PointF(r.X + w * 0.4f, r.Y + h * 0.3f), new PointF(r.X + w * 0.5f, r.Y + h * 0.88f),
                new PointF(r.X + w * 0.6f, r.Y + h * 0.42f), new PointF(r.X + w * 0.68f, mid), new PointF(r.Right, mid) };
            using (var p = P(c, 1.4f)) g.DrawLines(p, wave);
            using (var p = P(on ? Theme.Orange : c, 2f))
            {
                g.DrawLine(p, r.X + w * 0.2f, r.Y + h * 0.08f, r.X + w * 0.2f, r.Bottom);
                g.DrawLine(p, r.X + w * 0.8f, r.Y + h * 0.08f, r.X + w * 0.8f, r.Bottom);
            }
        }
        public static void Import(Graphics g, RectangleF r, Color c, bool on) { TrayArrow(g, r, c, false); }

        /// <summary>文件夹。</summary>
        public static void Folder(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height, x0 = r.X + w * 0.06f, x1 = r.Right - w * 0.06f, y0 = r.Y + h * 0.16f, tab = r.Y + h * 0.3f, y1 = r.Bottom - h * 0.12f;
            using (var p = P(c))
                g.DrawPolygon(p, new[] { new PointF(x0, y1), new PointF(x0, y0), new PointF(x0 + w * 0.34f, y0), new PointF(x0 + w * 0.44f, tab), new PointF(x1, tab), new PointF(x1, y1) });
        }

        /// <summary>另存为：一张纸上一个加号。</summary>
        public static void SaveAs(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height, cx = r.X + w / 2, cy = r.Y + h / 2, a = w * 0.18f;
            using (var p = P(c))
            {
                using (var path = Theme.Round(new RectangleF(r.X + w * 0.16f, r.Y + h * 0.04f, w * 0.68f, h * 0.92f), w * 0.14f)) g.DrawPath(p, path);
                g.DrawLine(p, cx - a, cy, cx + a, cy);
                g.DrawLine(p, cx, cy - a, cx, cy + a);
            }
        }

        /// <summary>仿真按钮：开始（实心三角）。</summary>
        public static void Play(Graphics g, RectangleF r, Color c, bool on)
        {
            using (var b = new SolidBrush(c))
                g.FillPolygon(b, new[] { new PointF(r.X + r.Width * 0.12f, r.Y), new PointF(r.Right, r.Y + r.Height / 2), new PointF(r.X + r.Width * 0.12f, r.Bottom) });
        }

        /// <summary>仿真按钮：取消（实心圆角方块）。</summary>
        public static void Stop(Graphics g, RectangleF r, Color c, bool on)
        {
            using (var b = new SolidBrush(c)) using (var p = Theme.Round(RectangleF.Inflate(r, -r.Width * 0.06f, -r.Height * 0.06f), r.Width * 0.18f)) g.FillPath(b, p);
        }

        /// <summary>日志：三行字。</summary>
        public static void Log(Graphics g, RectangleF r, Color c, bool on)
        {
            using (var p = P(c, 1.6f))
                for (int i = 0; i < 3; i++)
                {
                    float y = r.Y + r.Height * (0.24f + 0.26f * i);
                    g.DrawLine(p, r.X + r.Width * 0.12f, y, r.Right - r.Width * (i == 2 ? 0.4f : 0.12f), y);
                }
        }

        // ---- 模型树的阶段 ----
        /// <summary>环境：三道起伏的细波纹（晶粒散斑、噪声、底面回波这类条件）。</summary>
        public static void Env(Graphics g, RectangleF r, Color c, bool on)
        {
            using (var p = P(c, 1.4f))
                for (int k = 0; k < 3; k++)
                {
                    float y = r.Y + r.Height * (0.22f + 0.28f * k), a = r.Height * 0.07f;
                    var pts = new PointF[7];
                    for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(r.X + r.Width * i / 6f, y + (i % 2 == 0 ? -a : a) * (k == 1 ? -1 : 1));
                    g.DrawCurve(p, pts, 0.5f);
                }
        }

        /// <summary>成像范围：带网格的方框。</summary>
        public static void Area(Graphics g, RectangleF r, Color c, bool on)
        {
            var b = RectangleF.Inflate(r, -r.Width * 0.04f, -r.Height * 0.14f);
            using (var p = P(c, 1.4f)) using (var path = Theme.Round(b, r.Width * 0.1f)) g.DrawPath(p, path);
            using (var p = P(c, 1f))
            {
                for (int i = 1; i < 3; i++) g.DrawLine(p, b.X + b.Width * i / 3, b.Top, b.X + b.Width * i / 3, b.Bottom);
                g.DrawLine(p, b.Left, b.Y + b.Height / 2, b.Right, b.Y + b.Height / 2);
            }
        }

        /// <summary>加号（新增缺陷）。</summary>
        public static void Plus(Graphics g, RectangleF r, Color c, bool on)
        {
            using (var p = P(c, 1.6f))
            {
                float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, a = r.Width * 0.36f;
                g.DrawLine(p, cx - a, cy, cx + a, cy);
                g.DrawLine(p, cx, cy - a, cx, cy + a);
            }
        }

        // ---- 功能区 ----
        /// <summary>新建：右上折角的一张纸，中间一个加号。</summary>
        public static void NewDoc(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height, x0 = r.X + w * 0.16f, x1 = r.Right - w * 0.16f, y0 = r.Y + h * 0.04f, y1 = r.Bottom - h * 0.04f, f = w * 0.24f;
            using (var p = P(c))
            {
                g.DrawPolygon(p, new[] { new PointF(x0, y0), new PointF(x1 - f, y0), new PointF(x1, y0 + f), new PointF(x1, y1), new PointF(x0, y1) });
                g.DrawLines(p, new[] { new PointF(x1 - f, y0), new PointF(x1 - f, y0 + f), new PointF(x1, y0 + f) });
                float cx = (x0 + x1) / 2, cy = r.Y + h * 0.6f, a = w * 0.15f;
                g.DrawLine(p, cx - a, cy, cx + a, cy);
                g.DrawLine(p, cx, cy - a, cx, cy + a);
            }
        }

        /// <summary>保存：软盘（右上切角，上面标签、下面一块）。</summary>
        public static void Save(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height, x0 = r.X + w * 0.1f, x1 = r.Right - w * 0.1f, y0 = r.Y + h * 0.1f, y1 = r.Bottom - h * 0.1f, f = w * 0.18f;
            using (var p = P(c))
            {
                g.DrawPolygon(p, new[] { new PointF(x0, y0), new PointF(x1 - f, y0), new PointF(x1, y0 + f), new PointF(x1, y1), new PointF(x0, y1) });
                g.DrawLines(p, new[] { new PointF(x0 + w * 0.2f, y0), new PointF(x0 + w * 0.2f, y0 + h * 0.24f), new PointF(x1 - w * 0.3f, y0 + h * 0.24f), new PointF(x1 - w * 0.3f, y0) });
                g.DrawLines(p, new[] { new PointF(x0 + w * 0.16f, y1), new PointF(x0 + w * 0.16f, y1 - h * 0.32f), new PointF(x1 - w * 0.16f, y1 - h * 0.32f), new PointF(x1 - w * 0.16f, y1) });
            }
        }

        /// <summary>截图：相机。</summary>
        public static void Camera(Graphics g, RectangleF r, Color c, bool on)
        {
            float w = r.Width, h = r.Height;
            var body = new RectangleF(r.X + w * 0.06f, r.Y + h * 0.28f, w * 0.88f, h * 0.58f);
            using (var p = P(c))
            {
                using (var path = Theme.Round(body, w * 0.1f)) g.DrawPath(p, path);
                g.DrawLines(p, new[] { new PointF(r.X + w * 0.32f, body.Top), new PointF(r.X + w * 0.4f, r.Y + h * 0.14f), new PointF(r.X + w * 0.6f, r.Y + h * 0.14f), new PointF(r.X + w * 0.68f, body.Top) });
                float d = w * 0.34f;
                g.DrawEllipse(p, r.X + (w - d) / 2, body.Y + (body.Height - d) / 2, d, d);
            }
        }

        /// <summary>底部面板：一个窗框，下面一条涂了色的面板。</summary>
        public static void PanelBottom(Graphics g, RectangleF r, Color c, bool on)
        {
            var b = RectangleF.Inflate(r, -r.Width * 0.06f, -r.Height * 0.12f);
            float y = b.Y + b.Height * 0.62f;
            using (var br = new SolidBrush(Color.FromArgb(70, c))) g.FillRectangle(br, b.X, y, b.Width, b.Bottom - y);
            using (var p = P(c)) { using (var path = Theme.Round(b, r.Width * 0.08f)) g.DrawPath(p, path); g.DrawLine(p, b.Left, y, b.Right, y); }
        }

        /// <summary>布局：窗框里一横一竖（上面一块、下面左右两块）。</summary>
        public static void Layout(Graphics g, RectangleF r, Color c, bool on)
        {
            var b = RectangleF.Inflate(r, -r.Width * 0.06f, -r.Height * 0.12f);
            float y = b.Y + b.Height * 0.55f, x = b.X + b.Width / 2;
            using (var p = P(c)) { using (var path = Theme.Round(b, r.Width * 0.08f)) g.DrawPath(p, path); g.DrawLine(p, b.Left, y, b.Right, y); g.DrawLine(p, x, y, x, b.Bottom); }
        }
    }
}
