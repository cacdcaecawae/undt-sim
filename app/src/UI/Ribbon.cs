// 工作台顶部的功能区（白底，在菜单行下面）：按工作流分组 —— 工程 | 模型 | 计算 | 成像 | 色窗 | 视图 | 输出，组名灰字在下，组之间一道细竖线。
// 一组里一列一列排：大按钮（RibbonButton，图标在上、字在下）占满高；或者一列 2–3 行小控件（分段、数值框、小按钮，一行可以几个并排），各行上下等距。
// 窗口窄放不下时按 FoldOrder 把有菜单的组收成一个「组名 ▾」大按钮（点开是同样的命令）；计算、成像、色窗没有菜单，不收。
// 组里哪个控件显示（S 扫才有「包络 | 射频」、多视图才有小图墙那几个）由工作台定，这里跟着重排。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    class Ribbon : Control
    {
        internal sealed class Group
        {
            public string Name;
            public Control[][][] Cols;   // 列 → 行 → 控件
            public RibbonButton Fold;    // 收起时那个「组名 ▾」；null = 不收
            public bool Folded;
            public Rectangle Bounds;
        }

        internal readonly List<Group> Groups = new List<Group>();
        internal Group[] FoldOrder = new Group[0];
        internal ContextMenuStrip LastFold;   // 最近一次点开的收起组菜单（测试点里面的项）
        readonly HashSet<Control> foldHidden = new HashSet<Control>();   // 因为组收起才藏的（展开时放回来；工作台按模式藏的不动）
        bool placing;

        public static int ContentH { get { return Theme.Px(62); } }   // 大按钮的高；一列小控件在这个高度里上下等距
        static int Top0 { get { return Theme.Px(4); } }
        static int LabelH { get { return Theme.Px(17); } }
        static int PadX { get { return Theme.Px(8); } }
        static int ColGap { get { return Theme.Px(4); } }
        static int ItemGap { get { return Theme.Px(6); } }

        public Ribbon()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Height = Top0 + ContentH + LabelH + Theme.Px(3);
        }

        /// <summary>加一组。fold：窄了收成「name ▾」时点开的菜单（每次现建）；null = 这组不收。</summary>
        public Group Add(string name, IconBar.IconPainter icon, Func<ContextMenuStrip> fold, params Control[][][] cols)
        {
            var g = new Group { Name = name, Cols = cols };
            foreach (Control c in cols.SelectMany(r => r).SelectMany(r => r))
            {
                Controls.Add(c);
                c.VisibleChanged += Relay;
                c.SizeChanged += Relay;
            }
            if (fold != null)
            {
                g.Fold = new RibbonButton { Text = name, Icon = icon, Arrow = true, Visible = false, AccessibleName = name };
                g.Fold.Click += (s, e) =>
                {
                    if (LastFold != null) LastFold.Dispose();
                    LastFold = fold();
                    LastFold.Show(g.Fold, new Point(0, g.Fold.Height + Theme.Px(2)));
                };
                Controls.Add(g.Fold);
            }
            Groups.Add(g);
            return g;
        }

        void Relay(object s, EventArgs e) { if (!placing) Place(); }

        protected override void Dispose(bool disposing) { if (disposing && LastFold != null) LastFold.Dispose(); base.Dispose(disposing); }

        protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); Place(); }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible) Place(); }   // 藏着时子控件的 Visible 都是 false，量不准

        bool Shown(Control c) { return c.Visible || foldHidden.Contains(c); }

        Control[][] Rows(Control[][] col) { return col.Select(r => r.Where(Shown).ToArray()).Where(r => r.Length > 0).ToArray(); }

        int ColWidth(Control[][] col) { return Rows(col).Select(r => r.Sum(c => c.Width) + (r.Length - 1) * ItemGap).DefaultIfEmpty(0).Max(); }

        int LabelW(Group g) { return TextRenderer.MeasureText(g.Name, Theme.Small, Size.Empty, TextFormatFlags.NoPadding).Width; }

        int FullWidth(Group g)
        {
            int[] w = g.Cols.Select(ColWidth).Where(x => x > 0).ToArray();
            return 2 * PadX + Math.Max(LabelW(g), w.Sum() + Math.Max(0, w.Length - 1) * ColGap);
        }

        int FoldedWidth(Group g) { return 2 * PadX + g.Fold.Width; }

        internal void Place()
        {
            if (placing || !Visible || Width < 10) return;
            placing = true;
            try
            {
                var full = Groups.ToDictionary(g => g, FullWidth);
                int room = Width - 2 * Theme.Px(4), total = full.Values.Sum();
                var fold = new HashSet<Group>();
                foreach (Group g in FoldOrder)
                {
                    if (total <= room) break;
                    if (g.Fold == null) continue;
                    fold.Add(g);
                    total -= full[g] - FoldedWidth(g);
                }
                foreach (Group g in Groups) SetFolded(g, fold.Contains(g));
                int x = Theme.Px(4);
                foreach (Group g in Groups)
                {
                    int gw = g.Folded ? FoldedWidth(g) : full[g];
                    if (g.Folded) g.Fold.SetBounds(x + PadX, Top0, g.Fold.Width, ContentH);
                    else
                    {
                        int inner = full[g] - 2 * PadX, used = g.Cols.Select(ColWidth).Where(w => w > 0).Sum() + Math.Max(0, g.Cols.Count(c => ColWidth(c) > 0) - 1) * ColGap;
                        int cx = x + PadX + (inner - used) / 2;   // 组名比内容宽时内容居中
                        foreach (Control[][] col in g.Cols)
                        {
                            Control[][] rows = Rows(col);
                            if (rows.Length == 0) continue;
                            int[] rh = rows.Select(r => r.Max(c => c.Height)).ToArray();
                            float gap = Math.Max(0, ContentH - rh.Sum()) / (float)(rows.Length + 1), y = Top0 + gap;
                            for (int i = 0; i < rows.Length; i++)
                            {
                                int ix = cx;
                                foreach (Control c in rows[i]) { c.Location = new Point(ix, (int)Math.Round(y) + (rh[i] - c.Height) / 2); ix += c.Width + ItemGap; }
                                y += rh[i] + gap;
                            }
                            cx += ColWidth(col) + ColGap;
                        }
                    }
                    g.Bounds = new Rectangle(x, 0, gw, Height);
                    x += gw;
                }
                Invalidate();
            }
            finally { placing = false; }
        }

        void SetFolded(Group g, bool on)
        {
            if (g.Folded == on) return;
            g.Folded = on;
            foreach (Control c in g.Cols.SelectMany(r => r).SelectMany(r => r))
            {
                if (on && c.Visible) { foldHidden.Add(c); c.Visible = false; }
                else if (!on && foldHidden.Remove(c)) c.Visible = true;
            }
            g.Fold.Visible = on;
        }

        /// <summary>布局自查（测试用）：显示着的控件互相压着、或出了功能区，返回第一处；没有 null。</summary>
        internal string Check()
        {
            var vis = Controls.Cast<Control>().Where(c => c.Visible).ToList();
            foreach (Control c in vis)
            {
                if (c.Left < 0 || c.Right > Width || c.Top < 0 || c.Bottom > Top0 + ContentH + 1) return (c.AccessibleName ?? c.Text) + " 出界：" + c.Bounds + " / " + Size;
                Control o = vis.FirstOrDefault(k => k != c && k.Bounds.IntersectsWith(c.Bounds));
                if (o != null) return (c.AccessibleName ?? c.Text) + " 和 " + (o.AccessibleName ?? o.Text) + " 重叠";
            }
            return Groups.Count > 0 && Groups.Last().Bounds.Right > Width ? "最后一组出界：" + Groups.Last().Bounds.Right + " / " + Width : null;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            using (var p = new Pen(Theme.Border))
            {
                g.DrawLine(p, 0, Height - 1, Width, Height - 1);
                for (int i = 0; i < Groups.Count; i++)
                {
                    Group gr = Groups[i];
                    if (!gr.Folded)
                        TextRenderer.DrawText(g, gr.Name, Theme.Small, new Rectangle(gr.Bounds.X, Top0 + ContentH, gr.Bounds.Width, LabelH), Theme.Muted,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    if (i < Groups.Count - 1) g.DrawLine(p, gr.Bounds.Right - 1, Theme.Px(8), gr.Bounds.Right - 1, Height - Theme.Px(8));
                }
            }
        }
    }

    /// <summary>功能区按钮：大的图标在上、字在下（高 = Ribbon.ContentH）；Small 的图标在左、字在右（高 20，一列放 3 个）。
    /// Checked：开着的开关 / 选中的节点，浅蓝底、图标蓝；Primary：当下最该点的（▶ 计算 过期时），蓝底白字；Arrow：字后面一个 ⌄（点开是菜单）。</summary>
    class RibbonButton : Control
    {
        IconBar.IconPainter icon;
        bool small, arrow, check, primary, hover, press;

        public RibbonButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = Theme.Body;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.PushButton;
            Fit();
        }

        public IconBar.IconPainter Icon { get { return icon; } set { icon = value; Fit(); } }
        public bool Small { get { return small; } set { small = value; Fit(); } }
        public bool Arrow { get { return arrow; } set { arrow = value; Fit(); } }
        public bool Checked { get { return check; } set { if (check != value) { check = value; Invalidate(); } } }
        public bool Primary { get { return primary; } set { if (primary != value) { primary = value; Invalidate(); } } }

        static int IconBig { get { return Theme.Px(24); } }
        static int IconSmall { get { return Theme.Px(14); } }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); if (AccessibleName == null) AccessibleName = Text; Fit(); }

        int TextW { get { return TextRenderer.MeasureText(Text ?? "", Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width; } }
        int ArrowW { get { return arrow ? Theme.Px(12) : 0; } }

        void Fit()
        {
            Size = small ? new Size((icon != null ? IconSmall + Theme.Px(5) : 0) + TextW + ArrowW + Theme.Px(12), Theme.Px(20))
                         : new Size(Math.Max(Theme.Px(46), TextW + ArrowW + Theme.Px(16)), Ribbon.ContentH);
            Invalidate();
        }

        /// <summary>测试用：点一下（走 Click 事件；灰着时不点）。</summary>
        internal void PerformClick() { if (Enabled) OnClick(EventArgs.Empty); }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = press = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { press = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { press = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Color back = Parent != null ? Parent.BackColor : Theme.Panel;
            Color fill = primary && Enabled ? (press ? Theme.AccentDark : hover ? Theme.Shade(Theme.Accent, 0.08f) : Theme.Accent)
                : check ? (hover || press ? Theme.Shade(Theme.Select, 0.04f) : Theme.Select)
                : press ? Theme.Shade(back, 0.1f) : hover && Enabled ? Theme.Shade(back, 0.05f) : back;
            Theme.FillRound(g, this, ClientRectangle, Theme.CtlRadius, fill, Color.Empty);
            Color ink = !Enabled ? Theme.Muted : primary ? Color.White : Theme.Text;
            Color ic = !Enabled ? Theme.Line : primary ? Color.White : check ? Theme.Accent : Theme.Axis;
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
            int tw = TextW;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (small)
            {
                int x = Theme.Px(6);
                if (icon != null) { icon(g, new RectangleF(x, (Height - IconSmall) / 2f, IconSmall, IconSmall), ic, true); x += IconSmall + Theme.Px(5); }
                g.SmoothingMode = SmoothingMode.None;
                TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, tw + 1, Height), ink, one);
                if (arrow) Theme.Chevron(g, x + tw + Theme.Px(8), Height / 2f, primary ? Color.White : Theme.Muted);
                return;
            }
            float s = IconBig;
            if (icon != null) icon(g, new RectangleF((Width - s) / 2f, Theme.Px(7), s, s), ic, true);
            g.SmoothingMode = SmoothingMode.None;
            int ty = Theme.Px(7) + IconBig + Theme.Px(4), tx = (Width - tw - ArrowW) / 2, th = Height - ty - Theme.Px(4);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(tx, ty, tw + 1, th), ink, one);
            if (arrow) Theme.Chevron(g, tx + tw + Theme.Px(7), ty + th / 2f, primary ? Color.White : Theme.Muted);
        }
    }
}
