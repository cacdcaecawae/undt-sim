// iOS 风格的浮层：无边框圆角窗口（Win11 由系统圆角 + 阴影，Win10 自己描边）、自绘标题和圆形关闭按钮、
// 确认框（Ios.Confirm）、圆角菜单（Ios.Menu）。代替系统的 MessageBox、带边框的对话框和 ContextMenuStrip 默认样式。
// 还有工作台的分隔条（SoftSplit：平时一道 1 px 细线，悬停出把手）和属性面板的细线小标题（GroupHeader）。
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
        [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr hwnd, ref Rc rect, IntPtr rgn, uint flags);
        [StructLayout(LayoutKind.Sequential)] struct Margins { public int L, R, T, B; }
        [StructLayout(LayoutKind.Sequential)] struct Rc { public int L, T, R, B; }

        /// <summary>拖分隔条、拉窗口边时整个窗口双缓冲（WS_EX_COMPOSITED）：子控件全画好再一起上屏，不闪、不出现画到一半的撕裂。
        /// 只在拖的时候开：开着时任何一块重画都要把叠在一起的控件全画一遍，拖光标就慢了。VTK 三维也一样开（它的画面是面板自己贴的位图，见 VtkView）。</summary>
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
        /// （实测 1440×860、拖左栏分隔条每步 62 → 43 ms）。now = false：不当场画，等这一轮的事都做完（结果填进去了）再画。
        /// area：只有这一块变了（拖分隔条：分隔条两边的面板），只重画它 —— 整窗（菜单行、功能区、左栏、状态条）重画一次 1920×1040 要 ~30 ms。</summary>
        public static void Relayout(Form f, Action layout, bool now = true, Control area = null)
        {
            // 没显示出来、或套在外面一层里（重画关着时 WS_VISIBLE 是清掉的）：直接排，交给外面那层一起画；不然打开重画会把还没 Show 的窗口提前显示出来
            if (f == null || !f.IsHandleCreated || (GetWindowLong(f.Handle, -16) & 0x10000000) == 0) { layout(); return; }
            SendMessage(f.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero);
            try { layout(); }
            finally
            {
                SendMessage(f.Handle, 0x000B, (IntPtr)1, IntPtr.Zero);
                uint flags = (uint)(0x1 | 0x4 | 0x80 | (now ? 0x100 : 0));   // INVALIDATE | ERASE | ALLCHILDREN | UPDATENOW
                if (area == null) RedrawWindow(f.Handle, IntPtr.Zero, IntPtr.Zero, flags);
                else
                {
                    Rectangle r = f.RectangleToClient(area.RectangleToScreen(area.ClientRectangle));
                    var rc = new Rc { L = r.Left, T = r.Top, R = r.Right, B = r.Bottom };
                    RedrawWindow(f.Handle, ref rc, IntPtr.Zero, flags);
                }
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

        /// <summary>圆角菜单（浮层，系统大圆角 + 阴影）：白底、选中项浅灰圆角块、没有图标栏；勾选项画蓝色对勾，快捷键灰字。</summary>
        public static ContextMenuStrip Menu()
        {
            var m = new ContextMenuStrip { Font = Theme.Body, Renderer = new MenuRenderer(), ShowImageMargin = false, Padding = new Padding(0, Theme.Px(4), 0, Theme.Px(4)) };
            m.ItemAdded += (s, e) => { if (!(e.Item is ToolStripSeparator)) e.Item.Padding = new Padding(Theme.Px(6), Theme.Px(4), Theme.Px(10), Theme.Px(4)); };
            m.HandleCreated += (s, e) => RoundWindow(m.Handle);
            return m;
        }

        /// <summary>确认框：标题、一句说明、「取消」和确认按钮（destructive = 红色，用于删除）。</summary>
        public static bool Confirm(IWin32Window owner, string title, string message, string ok, bool destructive)
        {
            using (var a = new Alert(title, message, ok, destructive)) return a.ShowDialog(owner) == DialogResult.OK;
        }

        /// <summary>提示框：标题、一句说明、只有「确定」（Esc 也关）。</summary>
        public static void Notice(IWin32Window owner, string title, string message)
        {
            using (var a = new Alert(title, message, "确定", false, cancel: false)) a.ShowDialog(owner);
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

            // 带勾的菜单（视图 ▾、后端 ▾）左边那栏不另涂：系统默认是 F9 → F4 的灰渐变，白菜单看着分成两截
            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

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
                var mi = e.Item as ToolStripMenuItem;
                bool shortcut = mi != null && !string.IsNullOrEmpty(mi.ShortcutKeyDisplayString) && e.Text == mi.ShortcutKeyDisplayString;
                e.TextColor = e.Item.Enabled && !shortcut ? Theme.Text : Theme.Muted;
                base.OnRenderItemText(e);
            }

            // 勾选项：只画一个蓝色对勾，不画系统那个带框的高亮块
            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
            {
                Rectangle r = e.ImageRectangle;
                float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, a = Theme.Px(4);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var p = new Pen(Theme.Accent, Math.Max(1.5f, Theme.K * 1.7f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    e.Graphics.DrawLines(p, new[] { new PointF(cx - a, cy), new PointF(cx - a / 3, cy + a * 0.7f), new PointF(cx + a, cy - a * 0.7f) });
                e.Graphics.SmoothingMode = SmoothingMode.None;
            }

            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Theme.Muted; base.OnRenderArrow(e); }
        }
    }

    /// <summary>iOS 风格弹窗的底子：无边框白底圆角窗口；第一行是标题（Heading，左边还能挂别的控件 HeadLeft）和圆形关闭按钮，
    /// 下面的内容用 Add 一行行往下排（宽度 W），最后 Buttons 一行靠右放按钮。窗口高度跟着内容走；Esc 关闭；按住标题行能拖动。</summary>
    class Sheet : Form
    {
        protected readonly int W;
        protected readonly Label Heading = new Label { AutoSize = true, Font = Theme.Head, ForeColor = Theme.Text, Margin = Padding.Empty };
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

    /// <summary>分隔条：自己处理拖动（面板跟着鼠标走，不画系统那条粗斜纹预览）；平时是两块面板之间一道 1 px 细线（两边各涂成自己面板的底色），
    /// 悬停时中间一个细圆角把手，拖动时变蓝。Fixed：不能拖（收成图标条的左栏）；DragMin / DragMin2：拖动时左 / 上、右 / 下面板最窄多少（默认 Panel1MinSize / Panel2MinSize）。</summary>
    class SoftSplit : SplitContainer
    {
        bool hover, drag;
        int grab;
        public bool Fixed;
        public int DragMin = -1, DragMin2 = -1;   // 拖的时候两边各最少留多少（不用 Panel1/2MinSize：给藏着、还没定大小的分栏设它会抛异常）
        /// <summary>用户拖完一次（工作台按这时的位置记比例、存进布局文件；代码里挪不算）。</summary>
        public event Action Dragged;
        /// <summary>有分隔条正被拖着（三维这时贴上一帧、不画 VTK，见 VtkView.Preview；拉窗边不算，那时每步照样当场画）。</summary>
        public static bool Dragging { get; private set; }

        public SoftSplit()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            IsSplitterFixed = true;   // 关掉系统的拖动（它会画斜纹预览条），下面自己拖
            TabStop = false;
        }

        bool Vertical { get { return Orientation == Orientation.Vertical; } }
        bool CanDrag { get { return !Fixed && !Panel1Collapsed && !Panel2Collapsed; } }

        /// <summary>挪分隔条（代替直接赋 SplitterDistance）：夹在 Panel1MinSize ~ 总长 − Panel2MinSize − 分隔条宽 之间；放不下两边最小宽（窗口最小化、缩得极窄）就不动 ——
        /// 直接赋值这时抛 InvalidOperationException「SplitterDistance must be between Panel1MinSize and Width - Panel2MinSize」（实机最小化窗口时弹过）。</summary>
        public void SetDistance(int d)
        {
            int lo = Panel1MinSize, hi = (Vertical ? Width : Height) - Panel2MinSize - SplitterWidth;
            if (hi < lo) return;
            d = Math.Max(lo, Math.Min(hi, d));
            if (d != SplitterDistance) SplitterDistance = d;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && CanDrag && SplitterRectangle.Contains(e.Location))
            {
                grab = (Vertical ? e.X : e.Y) - SplitterDistance;
                Capture = true;
                drag = Dragging = true;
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
                int max = (Vertical ? Width : Height) - Math.Max(Panel2MinSize, DragMin2) - SplitterWidth;
                int d = Math.Max(Math.Max(Panel1MinSize, DragMin), Math.Min(max, (Vertical ? e.X : e.Y) - grab));
                if (d != SplitterDistance) Ios.Relayout(FindForm(), () => SetDistance(d), true, this);   // 只重画分隔条两边：外面没变
                return;
            }
            bool h = CanDrag && SplitterRectangle.Contains(e.Location);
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

        /// <summary>测试用：按住分隔条拖 d 像素（分 steps 步，走和鼠标一样的路）；each：每一步之后调一次（看拖的过程中的状态）。</summary>
        internal void DragForTest(int d, int steps, Action each = null)
        {
            Rectangle s = SplitterRectangle;
            int x = s.X + s.Width / 2, y = s.Y + s.Height / 2;
            OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, x, y, 0));
            for (int i = 1; i <= steps; i++)
            {
                int k = d * i / steps;
                OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, Vertical ? x + k : x, Vertical ? y : y + k, 0));
                if (each != null) each();
            }
            OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, Vertical ? x + d : x, Vertical ? y : y + d, 0));
        }

        void EndDrag()
        {
            if (!drag) return;
            drag = Dragging = false;
            Capture = false;
            Ios.Smooth(FindForm(), false);
            Invalidate();
            var h = Dragged; if (h != null) h();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (!drag) { hover = false; Cursor = Cursors.Default; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var b = new SolidBrush(BackColor)) e.Graphics.FillRectangle(b, ClientRectangle);
            Rectangle s = SplitterRectangle;
            if (Panel1Collapsed || Panel2Collapsed) return;
            // 两半各涂成那边面板的底色，中间一道细线：看上去就是两块面板贴着、1 px 分开
            int half = Vertical ? s.Width / 2 : s.Height / 2;
            using (var b = new SolidBrush(Panel1.BackColor)) e.Graphics.FillRectangle(b, Vertical ? new Rectangle(s.X, s.Y, half, s.Height) : new Rectangle(s.X, s.Y, s.Width, half));
            using (var b = new SolidBrush(Panel2.BackColor)) e.Graphics.FillRectangle(b, Vertical ? new Rectangle(s.X + half + 1, s.Y, s.Width - half - 1, s.Height) : new Rectangle(s.X, s.Y + half + 1, s.Width, s.Height - half - 1));
            using (var p = new Pen(Theme.Border)) { if (Vertical) e.Graphics.DrawLine(p, s.X + half, s.Y, s.X + half, s.Bottom); else e.Graphics.DrawLine(p, s.X, s.Y + half, s.Right, s.Y + half); }
            if (!hover && !drag) return;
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
            using (var b = new SolidBrush(hover ? Theme.Shade(Theme.Fill, 0.05f) : Theme.Fill)) g.FillEllipse(b, 0, 0, Width - 1, Height - 1);
            float c = Width / 2f, r = Width * 0.17f;
            using (var p = new Pen(Theme.Axis, Math.Max(1.5f, Theme.K * 1.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(p, c - r, c - r, c + r, c + r);
                g.DrawLine(p, c - r, c + r, c + r, c - r);
            }
        }
    }

    /// <summary>确认框：确认（OK）、「取消」（Cancel）；other 不为 null 时中间再加一个（No，如未保存提示的「不保存」）；cancel = false 只有确认一个按钮（Ios.Notice）。</summary>
    class Alert : Sheet
    {
        internal readonly RButton Ok;

        public Alert(string title, string message, string ok, bool destructive, string other = null, bool cancel = true) : base(title, Theme.Px(340))
        {
            var msg = new Label { Text = message, AutoSize = true, MaximumSize = new Size(W, 0), ForeColor = Theme.Label };
            Add(msg, Theme.Px(10));
            Ok = new RButton { Text = ok, FillColor = destructive ? Theme.Red : Theme.Accent, DialogResult = DialogResult.OK };
            AcceptButton = CancelButton = Ok;
            if (!cancel) { AddButtons(Ok); return; }
            var no = new RButton { Text = "取消", FillColor = Theme.Fill, TextColor = Theme.Text, DialogResult = DialogResult.Cancel };
            if (other == null) AddButtons(Ok, no);
            else AddButtons(Ok, new RButton { Text = other, FillColor = Theme.Fill, TextColor = Theme.Text, DialogResult = DialogResult.No }, no);
            CancelButton = no;
        }
    }

    /// <summary>属性面板的分组标题（「单 V 坡口 ────────」）：9 pt 粗体深色字（页面的骨架，比参数名重），右边一道 1 px 分隔线到头；Gap = 上面留的组间距。
    /// 原来是 8.5 pt 灰字，比正文还小还淡，实机看分组立不起来。</summary>
    class GroupHeader : Control
    {
        readonly string title;
        readonly int gap;

        public GroupHeader(string title, int gap)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.title = title;
            this.gap = gap;
            Text = title;
            AccessibleName = title;
            AccessibleRole = AccessibleRole.Grouping;
            Height = gap + Theme.Px(20);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Panel)) g.FillRectangle(b, ClientRectangle);
            const TextFormatFlags f = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            var r = new Rectangle(0, gap, Width, Height - gap);
            int tw = TextRenderer.MeasureText(g, title, Theme.Bold, Size.Empty, f).Width;
            TextRenderer.DrawText(g, title, Theme.Bold, r, Theme.Text, f);
            int y = r.Y + r.Height / 2, x = tw + Theme.Px(8);
            if (x < Width) using (var p = new Pen(Theme.Border)) g.DrawLine(p, x, y, Width, y);
        }
    }
}
