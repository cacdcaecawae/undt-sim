// 界面主题：iOS 浅色配色、字体层级、DPI 缩放（Theme.Px），以及圆角按钮 / 输入行 / 标签 / 卡片等基础控件。
// 界面配色（iOS 系统色）、字体、像素缩放，以及圆角卡片、彩色标签、圆角按钮 / 输入框、标题下拉
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    static class Theme
    {
        public static readonly Color Back = Hex(0xF2F2F7), Panel = Color.White, Fill = Hex(0xEFEFF4), Border = Hex(0xE5E5EA), Line = Hex(0xC7C7CC),
            Text = Hex(0x1C1C1E), Label = Hex(0x3C3C43), Muted = Hex(0x8E8E93), Axis = Hex(0x6E6E73), Grid = Hex(0xF0F0F3),
            Accent = Hex(0x007AFF), AccentDark = Hex(0x0062CC), Green = Hex(0x34C759), Red = Hex(0xFF3B30), Orange = Hex(0xFF9500),
            Purple = Hex(0xAF52DE), Idle = Hex(0xE5E5EA),
            WindowLine = Red, MeanLine = Red, Truth = Green, Running = Green, Band = Color.FromArgb(31, Accent), Error = Red;
        public static readonly Color Mark = Hex(0xFF00CC);   // 三维里标正在改的参数：洋红，灰蓝试块、米色楔块、橙色声束 / 缺陷、红色聚焦点上都显眼

        public static readonly Color High = Red, Low = Accent;   // 读数卡片里的最大/最小值，和云图色条两头一致（红高蓝低）

        // 程序图标（app\src\UI\art\app.ico，build.bat 用 /resource 编进 exe）；没编进去时为 null
        public static readonly Icon AppIcon = LoadIcon();
        static Icon LoadIcon() { using (var s = typeof(Theme).Assembly.GetManifestResourceStream("UndtSim.app.ico")) return s == null ? null : new Icon(s); }

        public static Font Body, Bold, Title, Big, Unit, Small, Tick;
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
            Title = new Font("Microsoft YaHei UI", 15F * fontScale, FontStyle.Bold);
            Big = new Font("Microsoft YaHei UI", 20F * fontScale, FontStyle.Bold);
            Unit = new Font("Microsoft YaHei UI", 10F * fontScale);
            Small = new Font("Microsoft YaHei UI", 8.5F * fontScale, FontStyle.Bold);
            Tick = new Font("Microsoft YaHei UI", 8F * fontScale);   // 图上的刻度、轴名、光标读数
        }

        /// <summary>界面上显示的数：负号用「−」（U+2212，和数字一样宽，不像连字符那么短）。导出的文件、输入框里照旧是 ASCII「-」。</summary>
        public static string Num(double v, string format) { return v.ToString(format).Replace('-', '\u2212'); }

        public static int Px(int v) { return (int)Math.Round(v * K); }
        public static int Radius { get { return Px(12); } }

        static Color Hex(int rgb) { return Color.FromArgb(rgb >> 16, (rgb >> 8) & 255, rgb & 255); }

        /// <summary>标签底色：同色 15% 透明度叠在白底上（不用半透明，DrawToBitmap 里也一样）。</summary>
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

        /// <summary>控件四角先涂成父控件的底色，再画抗锯齿圆角块。</summary>
        public static void FillRound(Graphics g, Control c, Rectangle r, int rad, Color fill, Color border)
        {
            using (var b = new SolidBrush(c.Parent != null ? c.Parent.BackColor : Back)) g.FillRectangle(b, c.ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), rad))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                if (border.A > 0) using (var p = new Pen(border, Math.Max(1.5f, K * 1.5f))) g.DrawPath(p, path);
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

        public struct Tag
        {
            public string Text; public Color Color;
            public Tag(string text, Color color) { Text = text; Color = color; }
        }

        public static int TagHeight { get { return Small.Height + Px(6); } }

        const TextFormatFlags TagMeasure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

        /// <summary>标签文字的宽度 + 两边各 pad。</summary>
        public static int TagWidth(string text, int pad) { return TextRenderer.MeasureText(text, Small, Size.Empty, TagMeasure).Width + 2 * pad; }

        /// <summary>画一个彩色圆角标签（浅色底 + 同色字），返回宽度；maxRight 之外不画，放不下打省略号。
        /// pad：字两边的空白（默认 8 px）；fill = false 只画字（标签挤不下时用）。</summary>
        public static int DrawTag(Graphics g, Tag t, int x, int y, int maxRight, int pad = -1, bool fill = true)
        {
            const TextFormatFlags f = TagMeasure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            int h = TagHeight;
            if (pad < 0) pad = Px(8);
            int w = Math.Min(TextRenderer.MeasureText(g, t.Text, Small, Size.Empty, TagMeasure).Width + 2 * pad, maxRight - x);
            if (w <= 2 * pad) return 0;
            if (fill)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Round(new RectangleF(x, y, w, h), h / 2f))
                using (var b = new SolidBrush(Tint(t.Color))) g.FillPath(b, path);
                g.SmoothingMode = SmoothingMode.None;
            }
            TextRenderer.DrawText(g, t.Text, Small, new Rectangle(x + pad, y, w - 2 * pad, h), t.Color, f);
            return w;
        }

        /// <summary>一排标签，从 x 画到 maxRight。放不下时依次：边距收紧 → 除关键读数（第 key 个）外去掉底色只留字
        /// → 从右往左省掉非关键的（数字打省略号会看错，整个省掉；一个都不剩时才给最后那个打省略号）；关键读数保持完整，最后实在放不下才打省略号。</summary>
        public static void DrawTags(Graphics g, IList<Tag> tags, int x, int y, int maxRight, int key = -1)
        {
            int n = tags.Count, room = maxRight - x;
            if (n == 0 || room <= 0) return;
            int[] tw = tags.Select(t => TextRenderer.MeasureText(g, t.Text, Small, Size.Empty, TagMeasure).Width).ToArray();
            for (int level = 0; level < 3; level++)
            {
                int pad = Px(level == 0 ? 8 : 5), gap = Px(level == 0 ? 6 : level == 1 ? 4 : 10);
                Func<int, bool> plain = i => level == 2 && i != key;
                int[] w = Enumerable.Range(0, n).Select(i => tw[i] + (plain(i) ? 0 : 2 * pad)).ToArray();
                int total = w.Sum() + gap * (n - 1);
                if (total > room && level < 2) continue;
                var keep = Enumerable.Repeat(true, n).ToArray();
                int cut = -1;
                for (int i = n - 1; i >= 0 && total > room; i--)
                    if (i != key) { keep[i] = false; total -= w[i] + gap; cut = i; }
                if (cut >= 0 && !keep.Contains(true)) { keep[cut] = true; w[cut] = room; }
                for (int i = 0; i < n; i++)
                {
                    if (!keep[i]) continue;
                    int used = DrawTag(g, tags[i], x, y, Math.Min(x + w[i], maxRight), plain(i) ? 0 : pad, !plain(i));
                    if (used == 0) return;
                    x += used + gap;
                }
                return;
            }
        }

        /// <summary>小箭头 ⌄（字体里不一定有这个字，自己画），中心 (cx, cy)。</summary>
        public static void Chevron(Graphics g, float cx, float cy, Color c)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = new Pen(c, Math.Max(1.5f, K * 1.8f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(p, new[] { new PointF(cx - Px(4), cy - Px(2)), new PointF(cx, cy + Px(2)), new PointF(cx + Px(4), cy - Px(2)) });
            g.SmoothingMode = old;
        }
    }

    /// <summary>圆角按钮：fill/fore 由调用方定（主操作蓝底白字，次要灰底黑字）；Icon 是字前面的小图标（和字同色，一起居中）。</summary>
    class RButton : Button
    {
        public Color FillColor = Theme.Accent, TextColor = Color.White;
        bool hover;
        IconBar.IconPainter icon;

        public IconBar.IconPainter Icon { get { return icon; } set { icon = value; Invalidate(); } }
        static int IconSize { get { return Theme.Px(11); } }
        static int IconGap { get { return Theme.Px(6); } }

        public RButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = Theme.Bold;
            Cursor = Cursors.Hand;
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size s = TextRenderer.MeasureText(Text, Font);
            return new Size(s.Width + Theme.Px(28) + (icon != null ? IconSize + IconGap : 0), s.Height + Theme.Px(12));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Color fill = !Enabled ? Theme.Idle : hover ? ControlPaint.Dark(FillColor, 0.05f) : FillColor;
            Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.Px(10), fill, Color.Empty);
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

    /// <summary>圆角输入框外壳：灰底圆角，里面放无边框的 TextBox；正在输入（有焦点）时描蓝边。
    /// Pending（和模板不一样）时数字变橙色；Plain（算出来的值，只读）不画灰底，只是一行灰字。</summary>
    class Field : Panel
    {
        public readonly TextBox Box;
        readonly bool plain;
        bool pending;

        public Field(TextBox box, bool plain = false)
        {
            Box = box;
            this.plain = plain;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = plain ? Theme.Panel : Theme.Fill;
            box.BorderStyle = BorderStyle.None;
            box.Font = Theme.Body;   // 外壳高度按界面字体算（不按系统默认字体）
            box.BackColor = BackColor;
            box.ForeColor = plain ? Theme.Muted : Theme.Text;
            box.Margin = Padding.Empty;
            Controls.Add(box);
            box.TextChanged += (s, e) => Invalidate();
            box.GotFocus += (s, e) => Invalidate();
            box.LostFocus += (s, e) => Invalidate();
            Resize += (s, e) => Layout2();
            box.Resize += (s, e) => Layout2();
            Click += (s, e) => box.Focus();
        }

        public bool Pending
        {
            get { return pending; }
            set { if (pending != value) { pending = value; Box.ForeColor = value ? Theme.Orange : plain ? Theme.Muted : Theme.Text; Invalidate(); } }
        }

        bool Typing { get { var n = Box as NumBox; return n != null && n.Typing; } }

        void Layout2()
        {
            int px = Theme.Px(8);
            Box.SetBounds(px, (Height - Box.Height) / 2, Math.Max(10, Width - 2 * px), Box.Height);
        }

        public override Size GetPreferredSize(Size proposedSize) { return new Size(Width, Box.Height + Theme.Px(10)); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.Px(8), BackColor, !plain && (Box.Focused || Typing) ? Theme.Accent : Color.Empty);
        }
    }

    /// <summary>彩色标签当 Label 用（顶栏消息、帧率、插值步长）：Text 照常读写，Color 定颜色；宽度不够时打省略号。</summary>
    class TagLabel : Label
    {
        Color color = Theme.Accent;

        public TagLabel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AutoSize = false;
        }

        public Color Color { get { return color; } set { if (color != value) { color = value; Invalidate(); } } }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size s = TextRenderer.MeasureText(Text, Theme.Small, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            return new Size(Text.Length == 0 ? 0 : s.Width + Theme.Px(16) + 1, Theme.TagHeight);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (Dock == DockStyle.None) Size = GetPreferredSize(Size.Empty);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Back)) e.Graphics.FillRectangle(b, ClientRectangle);
            if (Text.Length > 0) Theme.DrawTag(e.Graphics, new Theme.Tag(Text, color), 0, (Height - Theme.TagHeight) / 2, Width);
        }
    }

    /// <summary>内容卡片：白底圆角；标题栏 = 粗体标题 + 彩色标签（Info 按「 · 」分段，每段一个标签），右上角可放一个小控件。
    /// 内容停靠在 Padding 里，和标题栏不重叠（DrawToBitmap 画重叠控件的次序是反的）。</summary>
    class Card : Panel
    {
        public static int HeaderH { get { return Math.Max(Theme.Bold.Height, Theme.TagHeight) + Theme.Px(16); } }
        const TextFormatFlags TitleFlags = TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        string title;
        readonly Control headerRight;
        bool placing;
        int keyW;   // 关键读数标签的宽度：右上角的控件先给它让地方

        /// <summary>标题（声场模式下 B 扫 / A 扫两块改叫声场 / 剖面）。</summary>
        public string Title { get { return title; } set { if (value != title) { title = value; Place(); Invalidate(new Rectangle(0, 0, Width, HeaderH)); } } }
        string info = "";

        public Card(string title, Control headerRight = null)
        {
            this.title = title;
            this.headerRight = headerRight;
            BackColor = Theme.Panel;
            Dock = DockStyle.Fill;
            Margin = new Padding(Theme.Px(4));
            int p = Theme.Px(10);
            Padding = new Padding(p, HeaderH, p, p);
            DoubleBuffered = true;
            ResizeRedraw = true;
            if (headerRight == null) return;
            var flow = headerRight as FlowLayoutPanel;
            if (flow != null) flow.AutoSizeMode = AutoSizeMode.GrowAndShrink;   // 里面的控件收起后跟着变窄
            Controls.Add(headerRight);
            EventHandler place = (s, e) => Place();
            Resize += place;
            VisibleChanged += place;            // 藏着的时候量不准（子控件 Visible 都是 false），显示出来再排一次
            headerRight.SizeChanged += place;   // 右上角的控件会变宽变窄（声场模式藏起 A 扫 | 回波动态）
        }

        int TitleRight { get { return Theme.Px(14) + TextRenderer.MeasureText(title, Theme.Bold, Size.Empty, TitleFlags).Width + Theme.Px(10); } }

        /// <summary>右上角的控件靠右放，放不下（要给标题和关键读数留地方）就从右往左把能收起的（三格以上的图标组、分段控件）收成「一格 + ⌄」，点开是菜单。
        /// ponytail: 都收起还放不下时紧跟在标题后面、多出来的被卡片右边裁掉（标题不会被盖住）；真有这么窄的用法再加一个总的「更多」菜单。</summary>
        void Place()
        {
            if (headerRight == null || placing) return;
            placing = true;
            try
            {
                int p = Theme.Px(10), left = TitleRight, room = Width - p - left - (keyW > 0 ? keyW + Theme.Px(8) : 0);
                var flow = headerRight as FlowLayoutPanel;
                List<IFoldable> folds = (flow != null ? flow.Controls.Cast<Control>() : new[] { headerRight }).OfType<IFoldable>().Where(f => f.CanFold).Reverse().ToList();
                Func<int> need = () => flow != null ? flow.GetPreferredSize(Size.Empty).Width : headerRight.Width;   // FlowLayoutPanel 只量 Visible 的子控件
                int full = need() + folds.Where(f => f.Folded).Sum(f => f.FoldSaving);   // 全展开时要多宽
                foreach (IFoldable f in folds) { bool fold = full > room; f.Folded = fold; if (fold) full -= f.FoldSaving; }
                // 收起 / 展开、里面的控件显示 / 隐藏以后，FlowLayoutPanel 自己的大小要等下一轮排版才跟上（这时 placing 挡着不再排），
                // 就会按新宽度靠右放、却还是旧宽度，最右边那格被裁掉（B 扫标题栏切时间 / 深度、结果过期藏起切换时出现过）
                if (flow != null) flow.Size = flow.GetPreferredSize(Size.Empty);
                headerRight.Location = new Point(Math.Max(left, Width - need() - p), (HeaderH - headerRight.Height) / 2 + 1);
            }
            finally { placing = false; }
            Invalidate(new Rectangle(0, 0, Width, HeaderH));
        }

        // 自动大小（左栏表单卡片）：内容的首选大小 + Padding（标题栏）。Panel 自己算不对停靠在上面的子控件的宽度
        public override Size GetPreferredSize(Size proposedSize)
        {
            int w = 0, h = 0;
            foreach (Control c in Controls)
            {
                if (c == headerRight) continue;
                Size s = c.GetPreferredSize(Size.Empty);
                w = Math.Max(w, s.Width + c.Margin.Horizontal);
                h += s.Height + c.Margin.Vertical;
            }
            return new Size(w + Padding.Horizontal, h + Padding.Vertical);
        }

        /// <summary>标题后面的动态信息，按「 · 」分成几个彩色标签。</summary>
        public string Info
        {
            get { return info; }
            set
            {
                if (value == info) return;
                info = value;
                string[] parts = Parts();
                int k = KeyOf(parts), w = k < 0 ? 0 : Theme.TagWidth(parts[k], Theme.Px(5));
                if (w != keyW) { keyW = w; Place(); }
                Invalidate(new Rectangle(0, 0, Width, HeaderH));
            }
        }

        public Color InfoColor = Theme.Accent;

        /// <summary>InfoColor 是蓝色时，只有含 InfoKey 的那段（关键读数）是蓝的，其余灰色；先设它再设 Info。null：都灰。</summary>
        public string InfoKey;

        string[] Parts() { return info.Split(new[] { " · " }, StringSplitOptions.RemoveEmptyEntries); }
        int KeyOf(string[] parts) { return InfoColor != Theme.Accent || string.IsNullOrEmpty(InfoKey) ? -1 : Array.FindIndex(parts, s => s.Contains(InfoKey)); }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Theme.FillRound(g, this, ClientRectangle, Theme.Radius, Theme.Panel, Color.Empty);
            int h = HeaderH, x = Theme.Px(14);
            int tw = TextRenderer.MeasureText(g, title, Theme.Bold, Size.Empty, TitleFlags).Width;
            TextRenderer.DrawText(g, title, Theme.Bold, new Rectangle(x, 1, tw, h), Theme.Text, TitleFlags);
            int ix = x + tw + Theme.Px(10), right = headerRight != null ? headerRight.Left - Theme.Px(8) : Width - x;
            string[] parts = Parts();
            int key = KeyOf(parts);
            bool accent = InfoColor == Theme.Accent;
            var tags = parts.Select((s, i) => new Theme.Tag(s, !accent || i == key ? InfoColor : Theme.Axis)).ToList();
            Theme.DrawTags(g, tags, ix, (h - Theme.TagHeight) / 2 + 1, right, key);
        }
    }

}
