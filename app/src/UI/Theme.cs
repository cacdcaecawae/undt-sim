// 界面主题：iOS 浅色配色、4 级字号、DPI 缩放（Theme.Px）、圆角规则，以及几个基础控件：圆角按钮、输入框外壳、开关、ⓘ 提示、结果区状态条。
// 颜色和字体沿用 iOS，形状和密度向工程软件靠（docs\界面风格与演进路线.md 第 4 节）：控件高 24（窄屏的参数行 22）、圆角 4；
// 面板里的图框、三维视口圆角 6；浮层（菜单、弹窗、图上的光标读数药丸）圆角 12。字号只有 4 级：标题 10 pt 粗体、正文 9 pt、辅助 8.5 pt 灰字、图上刻度 8 pt（启动页的大标题另有一级 18 pt）。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace UndtSim
{
    static class Theme
    {
        // 对比度按工程软件来（实机看过 iOS 那套 8E8E93 灰字、E5E5EA 分隔线：满屏发白、像禁用，五块的边界看不出来）：
        // 次要字（单位、摘要、状态条、没选中的标签）5C5C64，刻度 / 图标 424248；面板之间的分隔线 D2D2D8；图里的网格 Grid 仍然很淡
        public static readonly Color Back = Hex(0xF2F2F7), Panel = Color.White, Fill = Hex(0xEFEFF4), Border = Hex(0xD2D2D8), Line = Hex(0xC7C7CC),
            Text = Hex(0x1C1C1E), Label = Hex(0x3C3C43), Muted = Hex(0x5C5C64), Axis = Hex(0x424248), Grid = Hex(0xF0F0F3),
            Edge = Hex(0xC6C6CE), EdgeHover = Hex(0x8E8E98),   // 输入框、下拉：白底 + 1 px 边框（悬停加深，有焦点蓝）；不用灰底块，可改的地方一眼看出来
            Accent = Hex(0x007AFF), AccentDark = Hex(0x0062CC), Green = Hex(0x34C759), Red = Hex(0xFF3B30), Orange = Hex(0xFF9500),
            Purple = Hex(0xAF52DE), Idle = Hex(0xE5E5EA),
            WindowLine = Red, MeanLine = Red, Truth = Green, Running = Green, Band = Color.FromArgb(31, Accent), Error = Red;
        public static readonly Color Mark = Hex(0xFF00CC);   // 三维、截面里标正在改的东西：洋红，灰蓝试块、米色楔块、橙色声束 / 缺陷、红色聚焦点上都显眼
        public static readonly Color Select = Tint(Accent);  // 选中行（模型树）的浅蓝底

        public static readonly Color High = Red, Low = Accent;   // 读数卡片里的最大/最小值，和云图色条两头一致（红高蓝低）

        // 程序图标（app\src\UI\art\app.ico，build.bat 用 /resource 编进 exe）；没编进去时为 null
        public static readonly Icon AppIcon = LoadIcon();
        static Icon LoadIcon() { using (var s = typeof(Theme).Assembly.GetManifestResourceStream("UndtSim.app.ico")) return s == null ? null : new Icon(s); }

        /// <summary>4 级字号：Head 窗口 / 面板标题 10 pt 粗体；Body 正文 9 pt（Bold 只给极少数强调）；Small 辅助灰字 8.5 pt（摘要、单位、小标题）；Tick 图上刻度、轴名、光标读数 8 pt。
        /// Hero 18 pt 粗体只给启动页的大标题（工作台里不用）。</summary>
        public static Font Body, Bold, Head, Small, Tick, Hero;
        public static float K { get; private set; }   // 像素缩放 = 系统 DPI/96 × 字号倍数；界面里的像素常数都过 Px

        static Theme() { Init(1f); }

        /// <summary>按系统 DPI 和字号倍数建字体、算像素缩放。字号是磅，跟着 DPI 走；fontScale 给测试模拟高 DPI 用。</summary>
        public static void Init(float fontScale)
        {
            float dpi;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX;
            K = dpi / 96f * fontScale;
            Body = new Font("Microsoft YaHei UI", 9F * fontScale);
            Bold = new Font(Body, FontStyle.Bold);
            Head = new Font("Microsoft YaHei UI", 10F * fontScale, FontStyle.Bold);
            Small = new Font("Microsoft YaHei UI", 8.5F * fontScale);
            Tick = new Font("Microsoft YaHei UI", 8F * fontScale);
            Hero = new Font("Microsoft YaHei UI", 18F * fontScale, FontStyle.Bold);
        }

        /// <summary>界面上显示的数：负号用「−」（U+2212，和数字一样宽，不像连字符那么短）。导出的文件、输入框里照旧是 ASCII「-」。</summary>
        public static string Num(double v, string format) { return v.ToString(format).Replace('-', '−'); }

        public static int Px(int v) { return (int)Math.Round(v * K); }

        public static int CtlH { get { return Px(24); } }          // 按钮、输入框、分段、下拉的高
        public static int CtlRadius { get { return Px(4); } }
        public static int PanelRadius { get { return Px(6); } }    // 面板里的图框、三维视口
        public static int FloatRadius { get { return Px(12); } }   // 浮层：菜单、弹窗、读数药丸

        static Color Hex(int rgb) { return Color.FromArgb(rgb >> 16, (rgb >> 8) & 255, rgb & 255); }

        /// <summary>加深一点（悬停、按下）：RGB 各乘 (1 − k)。别用 ControlPaint.Dark：它给的是「暗色」档，浅灰 EFEFF4 取 0.05 就成了 (134, 134, 172) 的灰紫。</summary>
        public static Color Shade(Color c, float k) { return Color.FromArgb(c.A, (int)(c.R * (1 - k)), (int)(c.G * (1 - k)), (int)(c.B * (1 - k))); }

        /// <summary>浅色底：同色 15% 透明度叠在白底上（不用半透明，DrawToBitmap 里也一样）。</summary>
        public static Color Tint(Color c) { return Color.FromArgb(255 - (255 - c.R) * 15 / 100, 255 - (255 - c.G) * 15 / 100, 255 - (255 - c.B) * 15 / 100); }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(2 * rad, Math.Min(r.Width, r.Height));
            if (d <= 1) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// <summary>控件四角先涂成父控件的底色，再画抗锯齿圆角块；border 是 1 px 边（压在半像素上，直边不发虚）。</summary>
        public static void FillRound(Graphics g, Control c, Rectangle r, int rad, Color fill, Color border)
        {
            using (var b = new SolidBrush(c.Parent != null ? c.Parent.BackColor : Back)) g.FillRectangle(b, c.ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), rad))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                if (border.A > 0) using (var p = new Pen(border, Math.Max(1f, K))) g.DrawPath(p, path);
            }
            g.SmoothingMode = SmoothingMode.None;
        }

        /// <summary>已经画好的方块（图像、色条）切成圆角：外框减去圆角矩形剩下的四个角涂成底色（抗锯齿，比 SetClip 的锯齿边好看）。</summary>
        public static void RoundCorners(Graphics g, Rectangle r, int rad, Color back)
        {
            using (var mask = new GraphicsPath())
            using (var inner = Round(r, rad))
            using (var b = new SolidBrush(back))
            {
                mask.AddRectangle(Rectangle.Inflate(r, 1, 1));
                mask.AddPath(inner, false);
                SmoothingMode old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPath(b, mask);
                g.SmoothingMode = old;
            }
        }

        /// <summary>小箭头 ⌄（字体里不一定有这个字，自己画），中心 (cx, cy)；up = ⌃。</summary>
        public static void Chevron(Graphics g, float cx, float cy, Color c, bool up = false)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = up ? -Px(2) : Px(2);
            using (var p = new Pen(c, Math.Max(1.5f, K * 1.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(p, new[] { new PointF(cx - Px(4), cy - d), new PointF(cx, cy + d), new PointF(cx + Px(4), cy - d) });
            g.SmoothingMode = old;
        }

        /// <summary>横向小箭头 ‹ / ›（left = ‹），中心 (cx, cy)：侧栏收起 / 展开。</summary>
        public static void Arrow(Graphics g, float cx, float cy, Color c, bool left)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = left ? Px(2) : -Px(2);
            using (var p = new Pen(c, Math.Max(1.5f, K * 1.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(p, new[] { new PointF(cx + d, cy - Px(4)), new PointF(cx - d, cy), new PointF(cx + d, cy + Px(4)) });
            g.SmoothingMode = old;
        }

        /// <summary>圆点里的序号 / ✓ / !（向导的步骤条、任务行、采集位置）：圆心 (cx, cy)、直径 d。数字按字形墨迹的外框居中——
        /// 按行高居中时雅黑的数字偏上偏左 1–2 px；✓ 和 ! 自己画（字体里的 ✓ 宽窄不一、也不居中）。edge 为空不描边。</summary>
        public static void Badge(Graphics g, float cx, float cy, float d, Color fill, Color edge, string mark, Color ink)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(fill)) g.FillEllipse(b, cx - d / 2, cy - d / 2, d, d);
            if (edge.A > 0) using (var p = new Pen(edge, Math.Max(1f, K))) g.DrawEllipse(p, cx - d / 2 + 0.5f, cy - d / 2 + 0.5f, d - 1, d - 1);
            float w = Math.Max(1.5f, d * 0.1f);
            if (mark == "✓")
                using (var p = new Pen(ink, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(p, new[] { new PointF(cx - d * 0.22f, cy + d * 0.01f), new PointF(cx - d * 0.06f, cy + d * 0.17f), new PointF(cx + d * 0.24f, cy - d * 0.15f) });
            else if (mark == "!")
            {
                using (var p = new Pen(ink, w) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, cx, cy - d * 0.23f, cx, cy + d * 0.05f);
                using (var b = new SolidBrush(ink)) g.FillEllipse(b, cx - w * 0.65f, cy + d * 0.19f - w * 0.65f, w * 1.3f, w * 1.3f);
            }
            else if (mark.Length > 0)
                using (var path = new GraphicsPath())
                using (var b = new SolidBrush(ink))
                {
                    path.AddString(mark, Body.FontFamily, (int)(d >= Px(16) ? FontStyle.Bold : FontStyle.Regular), d * 0.64f, PointF.Empty, StringFormat.GenericTypographic);
                    RectangleF ib = path.GetBounds();
                    using (var m = new Matrix()) { m.Translate(cx - ib.X - ib.Width / 2, cy - ib.Y - ib.Height / 2); path.Transform(m); }
                    g.FillPath(b, path);
                }
            g.SmoothingMode = old;
        }

        const TextFormatFlags One = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;

        /// <summary>一排读数「灰字标签 值  灰字标签 值 …」（标签可空），第 key 个值蓝色、其余正文色；从 x 往右画到 maxRight 为止（放不下的整段不画，数字打省略号会看错）。
        /// right = true：整排右对齐到 maxRight。返回实际宽度。结果区状态条、底部抽屉共用。</summary>
        public static int DrawReadout(Graphics g, string[] labels, string[] values, int key, int x, int y, int h, int maxRight, bool right = false)
        {
            if (values == null || values.Length == 0) return 0;
            int gap = Px(14), n = values.Length;
            var lw = new int[n]; var vw = new int[n];
            int total = 0, fit = 0;
            for (int i = 0; i < n; i++)
            {
                Measure(labels[i], values[i], out lw[i], out vw[i]);
                int w = total + (i > 0 ? gap : 0) + lw[i] + vw[i];
                if (x + w > maxRight) break;
                total = w; fit = i + 1;
            }
            int cx = right ? maxRight - total : x;
            for (int i = 0; i < fit; i++)
            {
                if (i > 0) cx += gap;
                if (lw[i] > 0) { TextRenderer.DrawText(g, labels[i], Body, new Rectangle(cx, y, lw[i], h), Muted, One); cx += lw[i]; }
                TextRenderer.DrawText(g, values[i], Body, new Rectangle(cx, y, vw[i] + 1, h), i == key ? Accent : Text, One);
                cx += vw[i];
            }
            return total;
        }

        /// <summary>一排读数全画出来要多宽（DrawReadout 同样的量法）。</summary>
        public static int ReadoutWidth(string[] labels, string[] values)
        {
            int total = 0;
            for (int i = 0; values != null && i < values.Length; i++) { int l, v; Measure(labels[i], values[i], out l, out v); total += (i > 0 ? Px(14) : 0) + l + v; }
            return total;
        }

        static void Measure(string label, string value, out int lw, out int vw)
        {
            lw = string.IsNullOrEmpty(label) ? 0 : TextRenderer.MeasureText(label, Body, Size.Empty, One).Width + Px(4);
            vw = TextRenderer.MeasureText(value, Body, Size.Empty, One).Width;
        }
    }

    /// <summary>圆角按钮（高 24、圆角 4）：fill/fore 由调用方定（主操作蓝底白字，次要灰底黑字；BorderColor 给了就是白底描边的次按钮）；Icon 是字前面的小图标（和字同色，一起居中）。</summary>
    class RButton : Button
    {
        public Color FillColor = Theme.Accent, TextColor = Color.White, BorderColor = Color.Empty;
        bool hover;
        IconBar.IconPainter icon;

        public IconBar.IconPainter Icon { get { return icon; } set { icon = value; Invalidate(); } }
        static int IconSize { get { return Theme.Px(10); } }
        static int IconGap { get { return Theme.Px(6); } }

        public RButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = Theme.Body;
            Height = Theme.CtlH;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;   // AutoSize 时按字宽，不留系统按钮默认的 75 px
            Cursor = Cursors.Hand;
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size s = TextRenderer.MeasureText(Text, Font);
            return new Size(s.Width + Theme.Px(16) + (icon != null ? IconSize + IconGap : 0), Theme.CtlH);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Color fill = !Enabled ? Theme.Idle : hover ? Theme.Shade(FillColor, 0.06f) : FillColor;
            Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.CtlRadius, fill, !Enabled || BorderColor.IsEmpty ? Color.Empty : hover ? Theme.EdgeHover : BorderColor);
            Color fore = Enabled ? TextColor : Theme.Muted;
            if (icon == null)
            {
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                return;
            }
            const TextFormatFlags f = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            Size ts = TextRenderer.MeasureText(e.Graphics, Text, Font, Size.Empty, f);
            int s = IconSize, x = (Width - s - IconGap - ts.Width) / 2;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            icon(e.Graphics, new RectangleF(x, (Height - s) / 2f, s, s), fore, true);
            e.Graphics.SmoothingMode = SmoothingMode.None;
            TextRenderer.DrawText(e.Graphics, Text, Font, new Point(x + s + IconGap, (Height - ts.Height) / 2), fore, f);
        }
    }

    /// <summary>圆角输入框外壳（高 24、圆角 4）：白底 1 px 边框（Theme.Edge，悬停加深，有焦点 / 打了字没提交时蓝边），里面放无边框的 TextBox；灰着（自动值）时浅灰底。
    /// 多行的 TextBox（折线顶点）照外壳的高度铺满。Pending（和模板不一样）时数字变橙色；Plain（算出来的值，只读）不画边框，只是一行灰字。</summary>
    class Field : Panel
    {
        public readonly TextBox Box;
        readonly bool plain;
        bool pending, hover;

        public Field(TextBox box, bool plain = false)
        {
            Box = box;
            this.plain = plain;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Height = Theme.CtlH;
            box.BorderStyle = BorderStyle.None;
            box.Font = Theme.Body;   // 外壳高度按界面字体算（不按系统默认字体）
            box.BackColor = BackColor;
            box.ForeColor = plain ? Theme.Muted : Theme.Text;
            box.Margin = Padding.Empty;
            Controls.Add(box);
            box.TextChanged += (s, e) => Invalidate();
            box.GotFocus += (s, e) => Invalidate();
            box.LostFocus += (s, e) => Invalidate();
            box.EnabledChanged += (s, e) => { box.BackColor = box.Enabled ? Theme.Panel : Theme.Back; box.ForeColor = box.Enabled ? (plain ? Theme.Muted : Theme.Text) : Theme.Muted; Invalidate(); };
            foreach (Control c in new Control[] { this, box })
            {
                c.MouseEnter += (s, e) => Hover(true);
                c.MouseLeave += (s, e) => Hover(ClientRectangle.Contains(PointToClient(MousePosition)));   // 从外壳移到里面的框不算离开
            }
            Resize += (s, e) => Layout2();
            box.Resize += (s, e) => Layout2();
            Click += (s, e) => box.Focus();
        }

        void Hover(bool h) { if (h != hover) { hover = h; Invalidate(); } }

        public bool Pending
        {
            get { return pending; }
            set { if (pending != value) { pending = value; Box.ForeColor = value ? Theme.Orange : plain ? Theme.Muted : Theme.Text; Invalidate(); } }
        }

        bool Typing { get { var n = Box as NumBox; return n != null && n.Typing; } }

        void Layout2()
        {
            int px = Theme.Px(5), w = Math.Max(10, Width - 2 * px);   // 有 1 px 边框了，字离边 5 就够；属性页成对的 50 px 框里放得下「-26.04」（实测要 39 px）
            if (Box.Multiline) Box.SetBounds(px, Theme.Px(4), w, Math.Max(10, Height - Theme.Px(8)));
            else Box.SetBounds(px, (Height - Box.Height) / 2, w, Box.Height);
        }

        public override Size GetPreferredSize(Size proposedSize) { return new Size(Width, Box.Multiline ? Height : Theme.CtlH); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (plain) { Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.CtlRadius, BackColor, Color.Empty); return; }
            var num = Box as NumBox;
            Color edge = !Box.Enabled ? Theme.Border : Box.Focused || Typing ? Theme.Accent : num != null && double.IsNaN(num.Value) ? Theme.Red : hover ? Theme.EdgeHover : Theme.Edge;   // 空着（必填的实物尺寸）描红
            Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.CtlRadius, Box.Enabled ? Theme.Panel : Theme.Back, edge);
        }
    }

    /// <summary>开关（缺陷启用、底面回波、混响、电子噪声、自动适配…）：蓝色圆角底 = 开，灰 = 关；点一下或空格切换。</summary>
    class OnOff : Control
    {
        bool on;
        public event Action Changed;

        public OnOff()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Size = new Size(Theme.Px(30), Theme.Px(17));
            Cursor = Cursors.Hand;
            TabStop = true;
            AccessibleRole = AccessibleRole.CheckButton;
        }

        public bool On { get { return on; } set { on = value; Invalidate(); } }

        /// <summary>切换并发 Changed（点、空格；测试也走这里）。</summary>
        internal void Flip() { on = !on; Invalidate(); if (Changed != null) Changed(); }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Focus(); Flip(); }
        protected override bool IsInputKey(Keys k) { return k == Keys.Space || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { Flip(); e.Handled = true; } base.OnKeyDown(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Panel)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var p = Theme.Round(r, r.Height / 2)) using (var b = new SolidBrush(on ? Theme.Accent : Theme.Line)) g.FillPath(b, p);
            if (Focused) using (var p = Theme.Round(r, r.Height / 2)) using (var pen = new Pen(Theme.AccentDark, Math.Max(1f, Theme.K))) g.DrawPath(pen, p);
            float d = r.Height - Theme.Px(4), x = on ? r.Right - d - Theme.Px(2) : r.Left + Theme.Px(2);
            g.FillEllipse(Brushes.White, x, r.Top + Theme.Px(2), d, d);
        }
    }

    /// <summary>参数名后面的 ⓘ：悬停显示说明（临界角、实际采样率这类不该占参数行的灰字）。说明现取（参数变了跟着变）。</summary>
    class Tip : Control
    {
        readonly ToolTip tip = new ToolTip { InitialDelay = 150, AutoPopDelay = 30000 };
        internal readonly Func<string> Explain;

        public Tip(Func<string> explain)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Explain = explain;
            Size = new Size(Theme.Px(14), Theme.Px(14));
            AccessibleRole = AccessibleRole.HelpBalloon;
        }

        protected override void OnMouseEnter(EventArgs e) { string t = Explain(); AccessibleDescription = t; tip.SetToolTip(this, t); base.OnMouseEnter(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Panel)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = new Pen(Theme.Muted, Math.Max(1f, Theme.K))) g.DrawEllipse(p, 0.5f, 0.5f, Width - 2, Height - 2);
            float cx = (Width - 1) / 2f;
            using (var b = new SolidBrush(Theme.Muted))
            {
                float d = Math.Max(1.6f, Theme.K * 1.6f);
                g.FillEllipse(b, cx - d / 2, Height * 0.22f, d, d);
                g.FillRectangle(b, cx - d / 2, Height * 0.40f, d, Height * 0.34f);
            }
        }

        protected override void Dispose(bool disposing) { if (disposing) tip.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>侧栏标题栏上的小 ‹ / › 按钮（模型树收成图标条 / 展开、属性面板收起）：平时只有一个灰箭头，悬停浅灰圆角底。</summary>
    class FoldButton : Control
    {
        bool shrink = true, hover;

        public FoldButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(Theme.Px(22), Theme.Px(22));
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleName = "收起";
        }

        /// <summary>‹（收起）还是 ›（展开）。</summary>
        public bool Shrink { get { return shrink; } set { shrink = value; AccessibleName = value ? "收起" : "展开"; Invalidate(); } }

        /// <summary>测试用：点一下（走 Click 事件）。</summary>
        internal void PerformClick() { OnClick(EventArgs.Empty); }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Color back = Parent != null ? Parent.BackColor : Theme.Panel;
            if (hover) Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.CtlRadius, Theme.Shade(back, 0.06f), Color.Empty);
            else e.Graphics.Clear(back);
            Theme.Arrow(e.Graphics, Width / 2f, Height / 2f, hover ? Theme.Text : Theme.Axis, shrink);
        }
    }

    /// <summary>结果区底下的状态条：左边状态（「实时 · GPU · 28 ms · 最新」，各段自己的颜色）和一条提示（橙 / 红 / 绿字），右边读数（灰字标签 + 值，关键值蓝色）。</summary>
    class StateBar : Control
    {
        string[] segs = new string[0], labels = new string[0], values = new string[0];
        Color[] colors = new Color[0];
        string note = "";
        Color noteColor = Theme.Muted;
        int key = -1;
        const TextFormatFlags Measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;   // 量宽度不能带 EndEllipsis：按 0 宽省略，量出来只剩「…」
        const TextFormatFlags One = Measure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

        public StateBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
        }

        /// <summary>状态（测试、读屏用）：各段用「 · 」连起来。</summary>
        public string State { get { return string.Join(" · ", segs); } }
        public string Note { get { return note; } }
        public Color NoteColor { get { return noteColor; } }
        /// <summary>读数（测试用）：「峰值 +14.8 dB · x 4.5 · z 11.8 mm」。</summary>
        public string Readout { get { var p = new string[values.Length]; for (int i = 0; i < p.Length; i++) p[i] = (labels[i].Length > 0 ? labels[i] + " " : "") + values[i]; return string.Join(" · ", p); } }

        /// <summary>状态各段和颜色（成对：文字、颜色、文字、颜色…）。</summary>
        public void SetState(params object[] pairs)
        {
            var s = new string[pairs.Length / 2]; var c = new Color[s.Length];
            for (int i = 0; i < s.Length; i++) { s[i] = (string)pairs[2 * i]; c[i] = (Color)pairs[2 * i + 1]; }
            if (State == string.Join(" · ", s) && c.Length == colors.Length && System.Linq.Enumerable.SequenceEqual(c, colors)) return;
            segs = s; colors = c;
            AccessibleName = State;
            Invalidate();
        }

        public void SetNote(string text, Color color) { if (text == note && color == noteColor) return; note = text ?? ""; noteColor = color; Invalidate(); }

        public void SetReadout(string[] l, string[] v, int keyIndex)
        {
            labels = l ?? new string[0]; values = v ?? new string[0]; key = keyIndex;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            using (var p = new Pen(Theme.Border)) g.DrawLine(p, 0, 0, Width, 0);
            int pad = Theme.Px(10), h = Height;
            int rw = Theme.DrawReadout(g, labels, values, key, Width / 2, 0, h, Width - pad, true);   // 读数最多占右半边
            int right = Width - pad - (rw > 0 ? rw + Theme.Px(16) : 0), x = pad;
            for (int i = 0; i < segs.Length && x < right; i++)
            {
                string t = (i > 0 ? " · " : "") + segs[i];
                int w = Math.Min(right - x, TextRenderer.MeasureText(g, t, Theme.Body, Size.Empty, Measure).Width + 1);
                TextRenderer.DrawText(g, t, Theme.Body, new Rectangle(x, 0, w, h), colors[i], One);
                x += w;
            }
            if (note.Length > 0 && x + Theme.Px(30) < right)
                TextRenderer.DrawText(g, "  " + note, Theme.Body, new Rectangle(x, 0, right - x, h), noteColor, One);
        }
    }
}
