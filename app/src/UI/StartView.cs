// 启动页（没带工程文件双击启动、「文件 ▾ → 新建工程… / 返回启动页」时窗口里看到的；同一个窗口，不另弹窗）。两步，浅灰底上居中一列，和工作台同一套颜色、圆角：
//   第 1 步（首页）：大标题和一行简介；「+ 新建工程」（蓝）、「打开工程…」（白底细边）并排，下面同宽一张「最近工程」卡片（最多 6 个，工作台存在 %LocalAppData%\UndtSim\recent.txt）。
//   第 2 步（新建）：← 返回、「选择工件类型」；三张等高卡片（对接焊缝 / 平板试块 / 圆柱锻件），下面「包含示例缺陷」开关：关 = 空白工程（没有缺陷），开 = 带演示缺陷的示例。
// 整页自己画（按钮、卡片、每一行是一块热区），只有开关是真控件（OnOff）。鼠标点；或 Tab 进来，方向键挑、回车 / 空格打开。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    class StartView : Control
    {
        public const string NewKind = "new", OpenKind = "open", RecentKind = "recent", PieceKind = "piece", BackKind = "back", SwitchKind = "switch";

        /// <summary>一块热区：种类、参数（工件键 / 最近工程的路径）、字（卡片：名字、模板一行、示例缺陷一行；最近工程：文件名、目录）、位置。</summary>
        internal sealed class Item { public string Kind, Arg, Title, Sub, Alt; public Rectangle R; }

        internal readonly List<Item> Items = new List<Item>();
        /// <summary>第 2 步的「包含示例缺陷」：关 = 空白工程（WeldSetup.NewBlank），开 = 示例（WeldSetup.New）。</summary>
        internal readonly OnOff Examples = new OnOff { Visible = false, AccessibleName = "包含示例缺陷" };
        static readonly string[] Pieces = { "weld", "plate", "forging" };
        // 卡片上的两行灰字现取自模板：改了默认板厚、探头、示例缺陷，这里跟着变
        static readonly WeldSetup[] Templates = Pieces.Select(p => WeldSetup.New(p)).ToArray();
        const string Blank = "空白，不带缺陷", Intro = "超声相控阵半解析快速仿真与多视图成像", SwitchText = "包含示例缺陷";
        List<string> recent = new List<string>();
        string note = "";
        Color noteColor = Theme.Muted;
        int hover = -1, focusAt = -1, nameW;             // nameW：最近工程的文件名一栏宽（目录从同一条竖线起，不跟着文件名长短参差）
        bool keyed;                                      // 用过方向键才画焦点框（一进来就框着第一块，像是选中了）
        Rectangle head, recentBox, noteRect;
        readonly ToolTip tip = new ToolTip { InitialDelay = 400 };

        /// <summary>点了一块（打开工程、最近工程、工件卡片）：(种类, 参数)。新建 / 返回 / 开关在启动页里自己处理。</summary>
        public event Action<string, string> Picked;

        /// <summary>在第 2 步（选工件类型）。</summary>
        public bool Choosing { get; private set; }

        public StartView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Back;
            TabStop = true;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = "启动页";
            Controls.Add(Examples);
            Examples.Changed += () => Invalidate();   // 卡片第二行跟着换：空白 / 示例缺陷
        }

        /// <summary>换最近工程列表、首页底下一行提示（文件不在了、打不开；warn = 橙字）和页（choose：第 2 步）。</summary>
        public void Set(List<string> recentFiles, string text, bool warn, bool choose = false)
        {
            recent = recentFiles ?? new List<string>();
            note = text ?? "";
            noteColor = warn ? Theme.Orange : Theme.Muted;
            Page(choose);
        }

        void Page(bool choose)
        {
            Choosing = choose;
            Examples.Visible = choose;
            hover = -1;
            Cursor = Cursors.Default;
            LayoutItems();
            focusAt = choose ? Items.FindIndex(i => i.Kind == PieceKind) : 0;   // 方向键从第一张卡片 / 「新建工程」起
            Invalidate();
        }

        public string Note { get { return note; } }
        internal Rectangle RecentBox { get { return recentBox; } }

        /// <summary>测试用：点某一块（arg = null：这种的第一块）。</summary>
        internal void ClickForTest(string kind, string arg = null) { Pick(Items.FindIndex(i => i.Kind == kind && (arg == null || i.Arg == arg))); }

        /// <summary>测试用：排版自查 —— 热区出界、互相压着、标题 / 按钮 / 卡片的字放不下（最近工程的路径可以省略号）；
        /// 首页两个按钮和最近工程卡片同宽、左右对齐；第 2 步三张卡片等宽等高、顶对齐、整排居中。返回第一处毛病，都好返回 null。</summary>
        internal string LayoutCheck()
        {
            string title = Choosing ? "选择工件类型" : "UNDT Sim";
            if (Wide(title, Theme.Hero) > head.Width) return title + "（放不下）";
            for (int i = 0; i < Items.Count; i++)
            {
                Item a = Items[i];
                if (!ClientRectangle.Contains(a.R)) return a.Title + "（出界）";
                if (Items.Skip(i + 1).Any(b => b.R.IntersectsWith(a.R))) return a.Title + "（重叠）";
                int room = a.R.Width - Theme.Px(24);
                if ((a.Kind == NewKind || a.Kind == OpenKind || a.Kind == PieceKind) && Wide(a.Title, a.Kind == PieceKind ? Theme.Head : Theme.Body) > room) return a.Title + "（放不下）";
                if (a.Kind == PieceKind)
                    foreach (string s in new[] { a.Sub, a.Alt, Blank })
                        if (Wide(s, Theme.Small) > room) return s + "（放不下）";
            }
            if (!Choosing)
            {
                Item n = Items.First(i => i.Kind == NewKind), o = Items.First(i => i.Kind == OpenKind);
                if (n.R.Left != recentBox.Left || o.R.Right != recentBox.Right || n.R.Top != o.R.Top || n.R.Height != o.R.Height) return "按钮和最近工程卡片没对齐";
                if (!ClientRectangle.Contains(recentBox)) return "最近工程（出界）";
            }
            else
            {
                List<Item> c = Items.Where(i => i.Kind == PieceKind).ToList();
                if (c.Any(k => k.R.Top != c[0].R.Top || k.R.Size != c[0].R.Size)) return "工件卡片不等高 / 没对齐";
                if (Math.Abs(c[0].R.Left + c[c.Count - 1].R.Right - Width) > 1) return "工件卡片没居中";
            }
            return null;
        }

        static int Wide(string s, Font f) { return TextRenderer.MeasureText(s, f, Size.Empty, Measure).Width; }

        void Add(string kind, string arg, string title, string sub, Rectangle r, string alt = null) { Items.Add(new Item { Kind = kind, Arg = arg, Title = title, Sub = sub, Alt = alt, R = r }); }

        protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutItems(); }

        // 卡片第一行：板厚（锻件：直径 × 高）· 探头；第二行（开关开着）：示例缺陷的名字
        static string Brief(WeldSetup s)
        {
            string body = s.IsForging ? "Ø" + s.D.ToString("0.##") + " × " + s.T.ToString("0.##") + " mm" : "板厚 " + s.T.ToString("0.##") + " mm";
            return body + " · " + (!s.HasWedge ? "接触式纵波" : s.WaveIn == "L" ? "斜楔块纵波" : "斜楔块横波");
        }

        static string FlawNames(WeldSetup s) { return string.Join(" · ", s.Flaws.Select(f => f.Id.Substring(f.Id.IndexOf(' ') + 1))); }   // 「#1 未熔合」→「未熔合」

        // 居中一列，略偏上（上下空白 2 : 3）
        void LayoutItems()
        {
            Items.Clear();
            int y;
            if (!Choosing)
            {
                int W = Math.Min(Theme.Px(560), Width - Theme.Px(48)), x0 = (Width - W) / 2, bh = Theme.Px(38), rowH = Theme.Px(34), top = Theme.Px(38);
                int cardH = top + Math.Max(1, recent.Count) * rowH + Theme.Px(8);   // 空列表也留一行放灰字
                y = Math.Max(Theme.Px(24), (Height - (Theme.Px(64 + 32 + 20) + bh + cardH)) * 2 / 5);
                head = new Rectangle(x0, y, W, Theme.Px(64));   // 大标题 44 + 简介 20
                y = head.Bottom + Theme.Px(32);
                int bw = (W - Theme.Px(12)) / 2;
                Add(NewKind, null, "+ 新建工程", null, new Rectangle(x0, y, bw, bh));
                Add(OpenKind, null, "打开工程…", null, new Rectangle(x0 + W - bw, y, bw, bh));
                recentBox = new Rectangle(x0, y + bh + Theme.Px(20), W, cardH);
                nameW = Math.Min(W * 2 / 5, recent.Select(p => Wide(Path.GetFileName(p), Theme.Body) + 1).DefaultIfEmpty(0).Max());
                for (int i = 0; i < recent.Count; i++)
                    Add(RecentKind, recent[i], Path.GetFileName(recent[i]), Path.GetDirectoryName(recent[i]) ?? "",
                        new Rectangle(x0 + Theme.Px(6), recentBox.Y + top + i * rowH, W - Theme.Px(12), rowH));
                noteRect = new Rectangle(x0, recentBox.Bottom + Theme.Px(8), W, Theme.Px(20));
            }
            else
            {
                int cw = Theme.Px(220), ch = Theme.Px(156), gap = Theme.Px(16), W = 3 * cw + 2 * gap, x0 = (Width - W) / 2;
                y = Math.Max(Theme.Px(24), (Height - (Theme.Px(40 + 44 + 28 + 24) + ch + Theme.CtlH)) * 2 / 5);
                const string back = "← 返回";
                Add(BackKind, null, back, null, new Rectangle(x0, y, Wide(back, Theme.Body) + Theme.Px(20), Theme.Px(28)));
                head = new Rectangle(x0, y + Theme.Px(40), W, Theme.Px(44));
                y = head.Bottom + Theme.Px(28);
                for (int i = 0; i < Pieces.Length; i++)
                    Add(PieceKind, Pieces[i], Templates[i].PieceName, Brief(Templates[i]), new Rectangle(x0 + i * (cw + gap), y, cw, ch), FlawNames(Templates[i]));
                y += ch + Theme.Px(24);
                int rw = Theme.Px(8) + Examples.Width + Theme.Px(8) + Wide(SwitchText, Theme.Body) + Theme.Px(10);
                var r = new Rectangle((Width - rw) / 2, y, rw, Theme.CtlH);   // 开关连字一块热区：点字也切换
                Add(SwitchKind, null, SwitchText, null, r);
                Examples.Location = new Point(r.X + Theme.Px(8), r.Y + (r.Height - Examples.Height) / 2);
            }
            if (focusAt >= Items.Count) focusAt = Items.Count - 1;
            AccessibleDescription = string.Join("；", Items.Select(i => i.Title));
        }

        // ---------------- 画 ----------------

        const TextFormatFlags Measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;   // 量宽度不能带 EndEllipsis
        const TextFormatFlags One = Measure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        const TextFormatFlags Center = One | TextFormatFlags.HorizontalCenter;

        static void Fill(Graphics g, Rectangle r, int radius, Color fill, Color border, float width = 1)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Theme.Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), radius))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                if (border.A > 0) using (var p = new Pen(border, width)) g.DrawPath(p, path);
            }
            g.SmoothingMode = SmoothingMode.None;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            float thick = Math.Max(1.5f, Theme.K * 1.5f);
            TextRenderer.DrawText(g, Choosing ? "选择工件类型" : "UNDT Sim", Theme.Hero, new Rectangle(head.X, head.Y, head.Width, Theme.Px(44)), Theme.Text, Center);
            if (!Choosing)
            {
                TextRenderer.DrawText(g, Intro, Theme.Small, new Rectangle(head.X, head.Y + Theme.Px(44), head.Width, Theme.Px(20)), Theme.Muted, Center);
                Fill(g, recentBox, Theme.PanelRadius, Theme.Panel, Theme.Border);
                TextRenderer.DrawText(g, "最近工程", Theme.Small, new Rectangle(recentBox.X + Theme.Px(16), recentBox.Y + Theme.Px(4), recentBox.Width - Theme.Px(32), Theme.Px(34)), Theme.Muted, One);
                if (recent.Count == 0)
                    TextRenderer.DrawText(g, "还没有最近的工程", Theme.Small, new Rectangle(recentBox.X, recentBox.Y + Theme.Px(38), recentBox.Width, Theme.Px(34)), Theme.Muted, Center);
                if (note.Length > 0) TextRenderer.DrawText(g, note, Theme.Small, noteRect, noteColor, Center);
            }
            for (int i = 0; i < Items.Count; i++)
            {
                Item a = Items[i];
                bool hot = i == hover, focus = i == focusAt && Focused && keyed;
                Rectangle r = a.R;
                switch (a.Kind)
                {
                    case NewKind:
                        Fill(g, r, Theme.CtlRadius, hot ? Theme.Shade(Theme.Accent, 0.08f) : Theme.Accent, focus ? Theme.AccentDark : Color.Empty, thick);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, r, Color.White, Center);
                        break;
                    case OpenKind:
                        Fill(g, r, Theme.CtlRadius, hot ? Theme.Fill : Theme.Panel, focus ? Theme.Accent : hot ? Theme.Line : Theme.Border, focus ? thick : 1);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, r, Theme.Text, Center);
                        break;
                    case BackKind:
                        if (hot || focus) Fill(g, r, Theme.CtlRadius, Theme.Fill, focus ? Theme.Accent : Color.Empty);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, r, Theme.Accent, Center);
                        break;
                    case PieceKind:
                        Fill(g, r, Theme.PanelRadius, Theme.Panel, hot || focus ? Theme.Accent : Theme.Border, hot || focus ? thick : 1);
                        PieceIcon(g, a.Arg, new RectangleF(r.X + (r.Width - Theme.Px(44)) / 2f, r.Y + Theme.Px(22), Theme.Px(44), Theme.Px(38)), hot ? Theme.Accent : Theme.Axis);
                        var line = new Rectangle(r.X + Theme.Px(12), r.Y + Theme.Px(72), r.Width - Theme.Px(24), Theme.Px(22));
                        TextRenderer.DrawText(g, a.Title, Theme.Head, line, Theme.Text, Center);
                        line.Offset(0, Theme.Px(26));
                        line.Height = Theme.Px(18);
                        TextRenderer.DrawText(g, a.Sub, Theme.Small, line, Theme.Muted, Center);
                        line.Offset(0, Theme.Px(20));
                        TextRenderer.DrawText(g, Examples.On ? a.Alt : Blank, Theme.Small, line, Examples.On ? Theme.Accent : Theme.Muted, Center);
                        break;
                    case SwitchKind:
                        if (focus) Fill(g, r, Theme.CtlRadius, BackColor, Theme.Accent);
                        int tx = Examples.Right + Theme.Px(8);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, new Rectangle(tx, r.Y, r.Right - tx, r.Height), Theme.Text, One);
                        break;
                    default:   // 最近工程一行：文件名，后面灰字目录（太长中间省略，悬停看全路径）
                        if (hot || focus) Fill(g, r, Theme.CtlRadius, Theme.Fill, focus ? Theme.Accent : Color.Empty);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, new Rectangle(r.X + Theme.Px(10), r.Y, nameW, r.Height), Theme.Text, One);
                        int dx = r.X + Theme.Px(10) + nameW + Theme.Px(16);
                        if (dx < r.Right - Theme.Px(40))
                            TextRenderer.DrawText(g, a.Sub, Theme.Small, new Rectangle(dx, r.Y, r.Right - Theme.Px(10) - dx, r.Height), Theme.Muted, Measure | TextFormatFlags.VerticalCenter | TextFormatFlags.PathEllipsis);
                        break;
                }
            }
        }

        // 卡片上的工件轮廓：对接焊缝 = 上面开 V 坡口的钢板截面，平板 = 一块板，圆柱锻件 = 圆柱
        static void PieceIcon(Graphics g, string piece, RectangleF r, Color c)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = new Pen(c, Math.Max(1.4f, Theme.K * 1.5f)) { LineJoin = LineJoin.Round })
            {
                Func<float, float, PointF> P = (u, v) => new PointF(r.X + u * r.Width, r.Y + v * r.Height);
                if (piece == "weld") g.DrawPolygon(p, new[] { P(0, .35f), P(.36f, .35f), P(.46f, .85f), P(.54f, .85f), P(.64f, .35f), P(1, .35f), P(1, .85f), P(0, .85f) });
                else if (piece == "plate") g.DrawRectangle(p, r.X, r.Y + .35f * r.Height, r.Width, .5f * r.Height);
                else
                {
                    float l = r.X + .22f * r.Width, w = .56f * r.Width, eh = .26f * r.Height, top = r.Y + .04f * r.Height, bot = r.Y + .82f * r.Height;
                    g.DrawEllipse(p, l, top, w, eh);
                    g.DrawLine(p, l, top + eh / 2, l, bot);
                    g.DrawLine(p, l + w, top + eh / 2, l + w, bot);
                    g.DrawArc(p, l, bot - eh / 2, w, eh, 0, 180);
                }
            }
            g.SmoothingMode = SmoothingMode.None;
        }

        // ---------------- 鼠标、键盘 ----------------

        void Pick(int i)
        {
            if (i < 0 || i >= Items.Count) return;
            Item a = Items[i];
            if (a.Kind == NewKind || a.Kind == BackKind) { note = ""; Page(a.Kind == NewKind); return; }
            if (a.Kind == SwitchKind) { Examples.Flip(); return; }
            var h = Picked;
            if (h != null) h(a.Kind, a.Arg);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = Items.FindIndex(i => i.R.Contains(e.Location));
            if (keyed && h >= 0) { keyed = false; Invalidate(); }   // 又用鼠标了：焦点框收起来
            if (h == hover) return;
            hover = h;
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            tip.SetToolTip(this, h >= 0 && Items[h].Kind == RecentKind ? Items[h].Arg : null);   // 最近工程：悬停看完整路径
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) Pick(Items.FindIndex(i => i.R.Contains(e.Location)));
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Items.Count > 0 && (e.KeyCode == Keys.Up || e.KeyCode == Keys.Left || e.KeyCode == Keys.Down || e.KeyCode == Keys.Right))
            {
                int d = e.KeyCode == Keys.Up || e.KeyCode == Keys.Left ? -1 : 1;
                focusAt = keyed ? Math.Max(0, Math.Min(Items.Count - 1, focusAt + d)) : Math.Max(0, focusAt);   // 第一下只把框亮出来
                keyed = true;
                Invalidate();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { Pick(focusAt); e.Handled = true; }
            base.OnKeyDown(e);
        }

        protected override void OnGotFocus(EventArgs e) { if (focusAt < 0 && Items.Count > 0) focusAt = 0; Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void Dispose(bool disposing) { if (disposing) tip.Dispose(); base.Dispose(disposing); }
    }
}
