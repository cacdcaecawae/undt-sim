// iOS 风格的弹窗和菜单：无边框圆角窗口（Win11 由系统圆角 + 阴影，Win10 自己描边）、自绘标题和圆形关闭按钮、
// 确认框（Ios.Confirm）、圆角菜单（Ios.Menu）。代替系统的 MessageBox、带边框的对话框和 ContextMenuStrip 默认样式。
// 末尾是设置页可折叠的小标题（GroupHeader）。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UndtSim
{
    static class Ios
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr rgn, uint flags);
        [StructLayout(LayoutKind.Sequential)] struct Margins { public int L, R, T, B; }

        /// <summary>拖分隔条、拉窗口边时整个窗口双缓冲（WS_EX_COMPOSITED）：子控件全画好再一起上屏，不闪、不出现画到一半的撕裂。
        /// 只在拖的时候开：开着时任何一块重画都要把叠在一起的控件全画一遍，拖光标就慢了。</summary>
        public static void Smooth(Form f, bool on)
        {
            if (f == null || !f.IsHandleCreated) return;
            int ex = GetWindowLong(f.Handle, -20);   // GWL_EXSTYLE
            int want = on ? ex | 0x02000000 : ex & ~0x02000000;
            if (want == ex) return;
            SetWindowLong(f.Handle, -20, want);
            SetWindowPos(f.Handle, IntPtr.Zero, 0, 0, 0, 0, 0x1 | 0x2 | 0x4 | 0x10 | 0x20);   // NOSIZE | NOMOVE | NOZORDER | NOACTIVATE | FRAMECHANGED
        }

        public static bool IsSmooth(Form f) { return (GetWindowLong(f.Handle, -20) & 0x02000000) != 0; }

        /// <summary>排版时先不画（WM_SETREDRAW），排完整个窗口一次画好：不然每挪一个控件就画一次，又慢又撕裂
        /// （实测 1440×860、拖左栏分隔条每步 62 → 43 ms）。now = false：不当场画，等这一轮的事都做完（结果填进去了）再画。</summary>
        public static void Relayout(Form f, Action layout, bool now = true)
        {
            // 没显示出来、或套在外面一层里（重画关着时 WS_VISIBLE 是清掉的）：直接排，交给外面那层一起画；不然打开重画会把还没 Show 的窗口提前显示出来
            if (f == null || !f.IsHandleCreated || (GetWindowLong(f.Handle, -16) & 0x10000000) == 0) { layout(); return; }
            SendMessage(f.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero);
            try { layout(); }
            finally
            {
                SendMessage(f.Handle, 0x000B, (IntPtr)1, IntPtr.Zero);
                RedrawWindow(f.Handle, IntPtr.Zero, IntPtr.Zero, (uint)(0x1 | 0x4 | 0x80 | (now ? 0x100 : 0)));   // INVALIDATE | ERASE | ALLCHILDREN | UPDATENOW
            }
        }

        /// <summary>原生控件换成资源管理器的样式：树用箭头代替方框加号、没有虚线；滚动条是 Win11 的细圆角滚动条。</summary>
        public static void Modern(Control c)
        {
            Action apply = () =>
            {
                SetWindowTheme(c.Handle, "Explorer", null);
                if (c is TreeView) SendMessage(c.Handle, 0x112C, (IntPtr)4, (IntPtr)4);   // TVM_SETEXTENDEDSTYLE：TVS_EX_DOUBLEBUFFER，拖宽左栏时选中行的底色不闪（树自己画，整窗双缓冲管不到）
            };
            if (c.IsHandleCreated) apply();
            else c.HandleCreated += (s, e) => apply();
        }

        public static bool TreeBuffered(TreeView t) { return (SendMessage(t.Handle, 0x112D, IntPtr.Zero, IntPtr.Zero).ToInt64() & 4) != 0; }   // TVM_GETEXTENDEDSTYLE

        /// <summary>系统圆角（Win11）+ 阴影；圆角成功返回 true（Win10 返回 false，调用方自己描边）。</summary>
        public static bool RoundWindow(IntPtr hwnd, bool small = false)
        {
            try
            {
                int policy = 2;   // DWMWA_NCRENDERING_POLICY = 2 → DWMNCRP_ENABLED：无边框窗口也有阴影
                DwmSetWindowAttribute(hwnd, 2, ref policy, 4);
                var m = new Margins { L = 1, R = 1, T = 1, B = 1 };
                DwmExtendFrameIntoClientArea(hwnd, ref m);
                int corner = small ? 3 : 2;   // DWMWA_WINDOW_CORNER_PREFERENCE = 33：2 圆角，3 小圆角
                return DwmSetWindowAttribute(hwnd, 33, ref corner, 4) == 0;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }

        /// <summary>窗口图标；标题栏和窗口边框染成界面底色（Win11；别的系统没这个属性，不起作用）。</summary>
        public static void Caption(Form f)
        {
            if (Theme.AppIcon != null) f.Icon = Theme.AppIcon;
            f.HandleCreated += (s, e) =>
            {
                try
                {
                    int back = Theme.Back.R | Theme.Back.G << 8 | Theme.Back.B << 16, border = Theme.Border.R | Theme.Border.G << 8 | Theme.Border.B << 16;
                    DwmSetWindowAttribute(f.Handle, 35, ref back, 4);     // DWMWA_CAPTION_COLOR
                    DwmSetWindowAttribute(f.Handle, 34, ref border, 4);   // DWMWA_BORDER_COLOR
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            };
        }

        /// <summary>按住拖动窗口（无边框窗口没有标题栏）。</summary>
        public static void Drag(Form f)
        {
            ReleaseCapture();
            SendMessage(f.Handle, 0xA1, (IntPtr)2, IntPtr.Zero);   // WM_NCLBUTTONDOWN, HTCAPTION
        }

        /// <summary>圆角菜单：白底、选中项浅灰圆角块、没有图标栏。</summary>
        public static ContextMenuStrip Menu()
        {
            var m = new ContextMenuStrip { Font = Theme.Body, Renderer = new MenuRenderer(), ShowImageMargin = false, Padding = new Padding(0, Theme.Px(4), 0, Theme.Px(4)) };
            m.ItemAdded += (s, e) => { if (!(e.Item is ToolStripSeparator)) e.Item.Padding = new Padding(Theme.Px(6), Theme.Px(4), Theme.Px(10), Theme.Px(4)); };
            m.HandleCreated += (s, e) => RoundWindow(m.Handle, true);
            return m;
        }

        /// <summary>确认框：标题、一句说明、「取消」和确认按钮（destructive = 红色，用于删除）。</summary>
        public static bool Confirm(IWin32Window owner, string title, string message, string ok, bool destructive)
        {
            using (var a = new Alert(title, message, ok, destructive)) return a.ShowDialog(owner) == DialogResult.OK;
        }

        class MenuRenderer : ToolStripProfessionalRenderer
        {
            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using (var b = new SolidBrush(Theme.Panel)) e.Graphics.FillRectangle(b, e.AffectedBounds);
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                using (var p = new Pen(Theme.Border)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected || !e.Item.Enabled) return;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Theme.Round(new RectangleF(Theme.Px(4), 1, e.Item.Width - Theme.Px(8), e.Item.Height - 2), Theme.Px(6)))
                using (var b = new SolidBrush(Theme.Fill)) e.Graphics.FillPath(b, path);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                int y = e.Item.Height / 2;
                using (var p = new Pen(Theme.Border)) e.Graphics.DrawLine(p, Theme.Px(10), y, e.Item.Width - Theme.Px(10), y);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Muted;
                base.OnRenderItemText(e);
            }

            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Theme.Muted; base.OnRenderArrow(e); }
        }
    }

    /// <summary>iOS 风格弹窗的底子：无边框白底圆角窗口；第一行是标题（Heading，左边还能挂别的控件 HeadLeft）和圆形关闭按钮，
    /// 下面的内容用 Add 一行行往下排（宽度 W），最后 Buttons 一行靠右放按钮。窗口高度跟着内容走；Esc 关闭；按住标题行能拖动。</summary>
    class Sheet : Form
    {
        protected readonly int W;
        protected readonly Label Heading = new Label { AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text, Margin = Padding.Empty };
        protected readonly FlowLayoutPanel HeadLeft = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        protected readonly FlowLayoutPanel Buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, WrapContents = false, AutoSize = true, Margin = new Padding(0, Theme.Px(20), 0, 0) };
        protected readonly CircleButton CloseBox = new CircleButton();
        readonly TableLayoutPanel body = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = Point.Empty };
        bool rounded;

        public Sheet(string title, int width)
        {
            W = width;
            Text = title;
            Heading.Text = title;
            Font = Theme.Body;
            BackColor = Theme.Panel;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            KeyPreview = true;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            body.Padding = new Padding(Theme.Px(24), Theme.Px(20), Theme.Px(20), Theme.Px(20));
            body.BackColor = Theme.Panel;
            var head = new TableLayoutPanel { ColumnCount = 2, Size = new Size(W + Theme.Px(4), CloseBox.Height), Margin = Padding.Empty };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            HeadLeft.Controls.Add(Heading);
            HeadLeft.Anchor = AnchorStyles.Left;
            head.Controls.Add(HeadLeft, 0, 0);
            CloseBox.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            CloseBox.Click += (s, e) => Close();
            head.Controls.Add(CloseBox, 1, 0);
            head.Height = Math.Max(CloseBox.Height, HeadLeft.GetPreferredSize(Size.Empty).Height);
            foreach (Control c in new Control[] { head, HeadLeft, Heading })
                c.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) Ios.Drag(this); };
            body.Controls.Add(head);
            Controls.Add(body);
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        }

        /// <summary>内容一行（宽度自己定；topGap 是和上一行的间距）。</summary>
        protected void Add(Control c, int topGap)
        {
            c.Margin = new Padding(0, topGap, 0, 0);
            body.Controls.Add(c);
        }

        /// <summary>按钮行放在最后（宽度 W，按钮靠右；先加的在最右边）。</summary>
        protected void AddButtons(params RButton[] bs)
        {
            foreach (RButton b in bs)
            {
                b.Size = b.GetPreferredSize(Size.Empty);
                b.Margin = new Padding(Theme.Px(8), 0, 0, 0);
                Buttons.Controls.Add(b);
            }
            Buttons.AutoSize = false;
            Buttons.Size = new Size(W, new RButton { Text = "确定" }.GetPreferredSize(Size.Empty).Height);   // 按钮的字可能之后才设，按一行字的按钮高定行高
            body.Controls.Add(Buttons);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            rounded = Ios.RoundWindow(Handle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!rounded) using (var p = new Pen(Theme.Border)) e.Graphics.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }
    }

    /// <summary>分隔条：自己处理拖动（面板跟着鼠标走，不画系统那条粗斜纹预览）；平时只是卡片之间的空隙，悬停时中间一个细圆角把手，拖动时变蓝。</summary>
    class SoftSplit : SplitContainer
    {
        bool hover, drag;
        int grab;

        public SoftSplit()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            IsSplitterFixed = true;   // 关掉系统的拖动（它会画斜纹预览条），下面自己拖
            TabStop = false;
        }

        bool Vertical { get { return Orientation == Orientation.Vertical; } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && SplitterRectangle.Contains(e.Location))
            {
                grab = (Vertical ? e.X : e.Y) - SplitterDistance;
                Capture = true;
                drag = true;
                Ios.Smooth(FindForm(), true);
                Invalidate();
                return;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (drag)
            {
                int max = (Vertical ? Width : Height) - Panel2MinSize - SplitterWidth;
                int d = Math.Max(Panel1MinSize, Math.Min(max, (Vertical ? e.X : e.Y) - grab));
                if (d != SplitterDistance) Ios.Relayout(FindForm(), () => SplitterDistance = d);
                return;
            }
            bool h = SplitterRectangle.Contains(e.Location);
            if (h != hover) { hover = h; Invalidate(); }
            Cursor = h ? (Vertical ? Cursors.VSplit : Cursors.HSplit) : Cursors.Default;
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (drag) { EndDrag(); return; }
            base.OnMouseUp(e);
        }

        // 鼠标被别的窗口抢走（弹窗、Alt+Tab）也算拖完：不然整窗双缓冲一直开着
        protected override void OnMouseCaptureChanged(EventArgs e) { EndDrag(); base.OnMouseCaptureChanged(e); }

        void EndDrag()
        {
            if (!drag) return;
            drag = false;
            Capture = false;
            Ios.Smooth(FindForm(), false);
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (!drag) { hover = false; Cursor = Cursors.Default; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var b = new SolidBrush(BackColor)) e.Graphics.FillRectangle(b, ClientRectangle);
            if (!hover && !drag) return;
            Rectangle s = SplitterRectangle;
            float len = Theme.Px(40), th = Theme.Px(4);
            var r = Vertical ? new RectangleF(s.X + (s.Width - th) / 2f, s.Y + (s.Height - len) / 2f, th, len) : new RectangleF(s.X + (s.Width - len) / 2f, s.Y + (s.Height - th) / 2f, len, th);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Theme.Round(r, th / 2)) using (var b = new SolidBrush(drag ? Theme.Accent : Theme.Line)) e.Graphics.FillPath(b, path);
        }
    }

    class CircleButton : Control
    {
        bool hover;

        public CircleButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(Theme.Px(26), Theme.Px(26));
            Cursor = Cursors.Hand;
            Margin = Padding.Empty;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Panel)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(hover ? ControlPaint.Dark(Theme.Fill, 0.05f) : Theme.Fill)) g.FillEllipse(b, 0, 0, Width - 1, Height - 1);
            float c = Width / 2f, r = Width * 0.17f;
            using (var p = new Pen(Theme.Axis, Math.Max(1.5f, Theme.K * 1.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(p, c - r, c - r, c + r, c + r);
                g.DrawLine(p, c - r, c + r, c + r, c - r);
            }
        }
    }

    /// <summary>确认框。</summary>
    class Alert : Sheet
    {
        internal readonly RButton Ok;

        public Alert(string title, string message, string ok, bool destructive) : base(title, Theme.Px(340))
        {
            var msg = new Label { Text = message, AutoSize = true, MaximumSize = new Size(W, 0), ForeColor = Theme.Label };
            Add(msg, Theme.Px(10));
            Ok = new RButton { Text = ok, FillColor = destructive ? Theme.Red : Theme.Accent, DialogResult = DialogResult.OK };
            var cancel = new RButton { Text = "取消", FillColor = Theme.Fill, TextColor = Theme.Text, DialogResult = DialogResult.Cancel };
            AddButtons(Ok, cancel);
            AcceptButton = Ok;
            CancelButton = cancel;
        }
    }

    /// <summary>日志弹窗：浅灰圆角块里放工作台的日志框（弹窗开着时仿真照样往里追加）；关掉时把日志框拿回来，不跟着弹窗销毁。</summary>
    class LogSheet : Sheet
    {
        public LogSheet(TextBox log) : base("仿真日志", Theme.Px(600))
        {
            var box = new Panel { Size = new Size(W, Theme.Px(360)), BackColor = Theme.Fill, Padding = new Padding(Theme.Px(12)) };
            box.Paint += (s, e) => Theme.FillRound(e.Graphics, box, box.ClientRectangle, Theme.Px(12), Theme.Fill, Color.Empty);
            log.Dock = DockStyle.Fill;
            log.BorderStyle = BorderStyle.None;
            log.BackColor = Theme.Fill;
            box.Controls.Add(log);
            Add(box, Theme.Px(12));
            FormClosed += (s, e) => box.Controls.Remove(log);
            Shown += (s, e) => { log.SelectionStart = log.TextLength; log.ScrollToCaret(); };
        }
    }

    /// <summary>设置页的小标题：粗体标题；能折叠的右边一个箭头，点一下（或聚焦后回车 / 空格）展开、折起，
    /// 折起时箭头左边一行摘要（灰字；组里有和模板不一样的值时橙色），放不下打省略号。</summary>
    class GroupHeader : Control
    {
        readonly string title;
        bool foldable, open = true, changed, rule;
        string summary = "";
        public event Action Toggled;
        /// <summary>上面一道细线和上一组隔开（每页第一组不画）：展开的组下面几行和下一组的标题一样靠左，不画线分不清是哪组的。
        /// 组间距（8）画在标题里、线在它正中：两个折起的组之间，标题离上下两道线一样远。</summary>
        public bool Rule { get { return rule; } set { rule = value; Height = Theme.Bold.Height + Theme.Px(value ? 20 : 12); Invalidate(); } }

        public GroupHeader(string title)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.title = title;
            AccessibleName = title;
            Height = Theme.Bold.Height + Theme.Px(12);
        }

        /// <summary>只有一行的组（类型、水层…）不折叠：折起来也省不了地方。</summary>
        public bool Foldable
        {
            get { return foldable; }
            set { foldable = value; TabStop = value; SetStyle(ControlStyles.Selectable, value); Cursor = value ? Cursors.Hand : Cursors.Default; AccessibleRole = value ? AccessibleRole.OutlineButton : AccessibleRole.StaticText; Invalidate(); }
        }

        public bool Open { get { return open; } set { if (open != value) { open = value; Invalidate(); } } }
        public string Summary { get { return summary; } }
        public bool Changed { get { return changed; } }
        public void SetSummary(string s, bool changed) { if (s != summary || changed != this.changed) { summary = s; this.changed = changed; Invalidate(); } }

        public void Toggle() { if (!foldable) return; Open = !open; var h = Toggled; if (h != null) h(); }

        // 按下时先把焦点拿过来：正在改的输入框先生效（离开时提交），再折起，免得折起时藏掉有焦点的框又触发一遍参数联动
        protected override void OnMouseDown(MouseEventArgs e) { if (foldable) Focus(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) Toggle(); base.OnMouseUp(e); }
        protected override bool IsInputKey(Keys k) { return k == Keys.Enter || k == Keys.Space || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { Toggle(); e.Handled = true; } base.OnKeyDown(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Panel)) g.FillRectangle(b, ClientRectangle);
            int top = rule ? Theme.Px(8) : 0, h = Height - top;   // 标题、箭头、摘要都在线下面那段里居中
            if (rule) using (var p = new Pen(Theme.Border)) g.DrawLine(p, 0, top / 2, Width, top / 2);
            const TextFormatFlags f = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            const TextFormatFlags tf = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;   // 标题带默认的左右留白，和下面各行的名字（Label）左边对齐
            int tw = TextRenderer.MeasureText(g, title, Theme.Bold, Size.Empty, tf).Width;
            TextRenderer.DrawText(g, title, Theme.Bold, new Rectangle(0, top, tw, h), Focused ? Theme.Accent : Theme.Text, tf);
            if (!foldable) return;
            // 箭头：折起朝右、展开朝下
            float s = Theme.Px(4), cx = Width - Theme.Px(8), cy = top + h / 2f;
            var pts = open ? new[] { new PointF(cx - s, cy - s / 2), new PointF(cx, cy + s / 2), new PointF(cx + s, cy - s / 2) }
                           : new[] { new PointF(cx - s / 2, cy - s), new PointF(cx + s / 2, cy), new PointF(cx - s / 2, cy + s) };
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = new Pen(Theme.Muted, Math.Max(1.5f, Theme.K * 1.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) g.DrawLines(p, pts);
            g.SmoothingMode = SmoothingMode.None;
            if (open || summary.Length == 0) return;
            int sx = tw + Theme.Px(10), right = Width - Theme.Px(20);
            if (right > sx) TextRenderer.DrawText(g, summary, Theme.Body, new Rectangle(sx, top, right - sx, h), changed ? Theme.Orange : Theme.Muted, f | TextFormatFlags.Right | TextFormatFlags.EndEllipsis);
        }
    }
}
