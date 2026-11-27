// iOS 分段控件样式的图标按钮组：浅灰圆角底，选中 / 打开的那格是白色圆角块、图标蓝色，其余灰色；悬停显示名字。
// 三种用法：Radio（单选，比如三维显示方式）、Toggle（各自开关，比如图层）、Action（点一下做一件事，比如视角、卡片标题栏的导出 / 打开文件夹）。
// Segmented 是文字版的单选分段控件（设置区的三页）。
// 两种都能收起（IFoldable）：卡片标题栏放不下时只剩一格 + ⌄，点开是菜单。
// 图标是 GDI+ 画的矢量图（Icons），跟着 DPI 缩放，不用图片文件。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    /// <summary>卡片标题栏放不下时能收成「一格 + ⌄」、点开是菜单的控件（Card 来收）。</summary>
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

        static int Cell { get { return Theme.Px(28); } }
        static int Pad { get { return Theme.Px(2); } }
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
            Theme.FillRound(g, this, ClientRectangle, Height / 2, Theme.Fill, Color.Empty);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int c = 0; c < (folded ? 1 : icons.Length); c++)
            {
                int i = folded ? Face : c;
                bool hot = c == hover || c == press;
                Rectangle r = folded && hot ? new Rectangle(Pad, Pad, Width - 2 * Pad, Cell) : CellRect(c);   // 收起时悬停整个亮
                bool lit = on[i] || c == press;
                if (on[i] || hot)
                {
                    var rr = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1);
                    using (var path = Theme.Round(rr, rr.Height / 2))
                    {
                        if (on[i] && !(folded && hot))
                        {
                            using (var sh = Theme.Round(new RectangleF(rr.X, rr.Y + 1, rr.Width, rr.Height), rr.Height / 2))   // 一点点投影
                            using (var b = new SolidBrush(Color.FromArgb(18, 0, 0, 0))) g.FillPath(b, sh);
                            using (var b = new SolidBrush(Color.White)) g.FillPath(b, path);
                        }
                        else using (var b = new SolidBrush(ControlPaint.Dark(Theme.Fill, c == press ? 0.12f : 0.06f))) g.FillPath(b, path);
                    }
                }
                float s = Theme.Px(16);
                Rectangle cr = CellRect(c);
                var ir = new RectangleF(cr.X + (cr.Width - s) / 2, cr.Y + (cr.Height - s) / 2, s, s);
                icons[i](g, ir, on[i] ? Theme.Accent : lit ? Theme.Text : Theme.Axis, on[i]);
            }
            if (folded) Theme.Chevron(g, Pad + Cell + Theme.Px(5), Height / 2f, Theme.Muted);
            g.SmoothingMode = SmoothingMode.None;
        }

        protected override void Dispose(bool disposing) { if (disposing) tip.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>文字分段控件（设置区的「工件 / 探头 / 缺陷」）：和 IconBar 同款，选中那格白色圆角块 + 粗体字；
    /// SetDot(i) 为真时那格字的右上角一个橙色小圆点（这页有和模板不一样的参数）。</summary>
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
            Size = new Size(items.Length * CellW + 2 * Pad, Theme.Px(28) + 2 * Pad);
        }

        int CellW { get { return Math.Max(Theme.Px(56), items.Max(s => TextRenderer.MeasureText(s, Theme.Bold).Width) + Theme.Px(24)); } }
        static int Pad { get { return Theme.Px(2); } }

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

        /// <summary>换第 i 格的字（声场模式下第三页「缺陷」换成「声场」）。</summary>
        public void SetItem(int i, string text) { if (items[i] != text) { items[i] = text; Invalidate(); } }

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
            Theme.FillRound(g, this, ClientRectangle, Height / 2, Theme.Fill, Color.Empty);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = CellW;
            for (int c = 0; c < (folded ? 1 : items.Length); c++)
            {
                int i = folded ? selected : c;   // 收起时只画选中的那格
                var r = new RectangleF(Pad + c * w + 0.5f, Pad + 0.5f, w - 1, Height - 2 * Pad - 1);
                if (i == selected || c == hover)
                    using (var path = Theme.Round(r, r.Height / 2))
                    {
                        if (i == selected)
                        {
                            using (var sh = Theme.Round(new RectangleF(r.X, r.Y + 1, r.Width, r.Height), r.Height / 2))
                            using (var b = new SolidBrush(Color.FromArgb(18, 0, 0, 0))) g.FillPath(b, sh);
                            g.FillPath(Brushes.White, path);
                        }
                        else using (var b = new SolidBrush(ControlPaint.Dark(Theme.Fill, 0.06f))) g.FillPath(b, path);
                    }
                Font f = i == selected ? Theme.Bold : Theme.Body;
                var cell = Rectangle.Round(r);
                TextRenderer.DrawText(g, items[i], f, cell, i == selected ? Theme.Text : Theme.Label, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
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

    /// <summary>三维工具的矢量图标（在 r 里画，颜色 c）。立方体都按等轴测画：顶面、左面（正面）、右面（侧面）。</summary>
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

        // ---- 显示方式 ----
        public static void ShadedEdges(Graphics g, RectangleF r, Color c, bool on) { var k = new Cube(r); Faces(g, k, c); Edges(g, k, Darker(c)); }
        public static void Shaded(Graphics g, RectangleF r, Color c, bool on) { Faces(g, new Cube(r), c); }
        public static void Wire(Graphics g, RectangleF r, Color c, bool on) { Edges(g, new Cube(r), c, true); }
        public static void XRay(Graphics g, RectangleF r, Color c, bool on) { var k = new Cube(r); Faces(g, k, c, 70); Edges(g, k, c, true); }

        public static void Section(Graphics g, RectangleF r, Color c, bool on)
        {
            var k = new Cube(r);
            Edges(g, k, c, false);
            PointF a = Mid(k.T3, k.T2), b = Mid(k.T0, k.T1), bb = Mid(k.Back, k.B1), ab = Mid(k.B3, k.B2);   // 竖着切开的一刀
            Fill(g, new[] { a, b, bb, ab }, Color.FromArgb(150, c));
            using (var p = P(c)) g.DrawPolygon(p, new[] { a, b, bb, ab });
        }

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

        static PointF Mid(PointF a, PointF b) { return new PointF((a.X + b.X) / 2, (a.Y + b.Y) / 2); }
        static Color Darker(Color c) { return ControlPaint.Dark(c, 0.15f); }
    }
}
