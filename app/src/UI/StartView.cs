// 启动页（没带工程文件双击启动、「文件 ▾ → 返回启动页」时窗口里先看到的；同一个窗口，不另弹窗）。浅灰底上三块，和工作台同一套颜色、字号、圆角：
//   新建空白工程：三张卡片（对接焊缝 / 平板试块 / 圆柱锻件）—— 工件和探头是默认的，没有缺陷（进工作台后在模型树「缺陷」上 ＋）；
//   最近工程：「打开工程…」和最近打开 / 保存过的工程（最多 6 个，工作台存在 %LocalAppData%\UndtSim\recent.txt）；
//   示例工程：带演示缺陷的焊缝、锻件，快速看效果、做对照。
// 整页自己画（每张卡片、每一行是一块热区）：鼠标点；或 Tab 进来，方向键挑、回车 / 空格打开。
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
        public const string NewKind = "new", OpenKind = "open", RecentKind = "recent", ExampleKind = "example";

        /// <summary>一块热区：种类、参数（新建 / 示例是工件键，最近工程是路径）、两行字、位置。</summary>
        internal sealed class Item { public string Kind, Arg, Title, Sub; public Rectangle R; }

        internal readonly List<Item> Items = new List<Item>();
        static readonly string[] Pieces = { "weld", "plate", "forging" };
        static readonly string[] CardSubs = { "单 V 坡口 19.05 mm 钢板 · 斜楔块横波", "25 mm 平板 · 探头可在全宽上拖", "Ø150 × 400 端面 · 接触式纵波" };
        internal static readonly string[] ExampleNames = { "对接焊缝示例（4 个缺陷）", "圆柱锻件示例（平底孔）" }, ExamplePieces = { "weld", "forging" };
        static readonly string[] ExampleSubs = { "未熔合、未焊透、焊趾裂纹、气孔", "Φ3 平底孔和一个气孔，接触式纵波" };
        List<string> recent = new List<string>();
        string note = "";
        Color noteColor = Theme.Muted;
        int hover = -1, focusAt = -1;
        bool keyed;                                      // 用过方向键才画焦点框（一进来就框着第一张卡片，像是选中了）
        Rectangle head, newHead, openHead, exampleHead, recentBox, exampleBox, noteRect;
        readonly ToolTip tip = new ToolTip { InitialDelay = 400 };

        /// <summary>点了一块：(种类, 参数)。</summary>
        public event Action<string, string> Picked;

        public StartView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Back;
            TabStop = true;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = "启动页";
        }

        /// <summary>换最近工程列表和底下一行提示（文件不在了、打不开；warn = 橙字）。</summary>
        public void Set(List<string> recentFiles, string text, bool warn)
        {
            recent = recentFiles ?? new List<string>();
            note = text ?? "";
            noteColor = warn ? Theme.Orange : Theme.Muted;
            hover = -1;
            LayoutItems();
            Invalidate();
        }

        public string Note { get { return note; } }

        /// <summary>测试用：点某一块（arg = null：这种的第一块）。</summary>
        internal void ClickForTest(string kind, string arg = null) { Pick(Items.FindIndex(i => i.Kind == kind && (arg == null || i.Arg == arg))); }

        /// <summary>测试用：排版自查 —— 热区出界、互相压着，或卡片 / 示例的字放不下（最近工程的路径可以省略号），返回第一处；都好返回 null。</summary>
        internal string Overlap()
        {
            for (int i = 0; i < Items.Count; i++)
            {
                Item a = Items[i];
                if (!ClientRectangle.Contains(a.R)) return a.Title + "（出界）";
                if (Items.Skip(i + 1).Any(b => b.R.IntersectsWith(a.R))) return a.Title + "（重叠）";
                if (a.Kind == NewKind || a.Kind == ExampleKind)
                    foreach (string s in new[] { a.Title, a.Sub })
                        if (TextRenderer.MeasureText(s, s == a.Title ? Theme.Body : Theme.Small, Size.Empty, Measure).Width > TextWidth(a)) return s + "（放不下）";
            }
            return null;
        }

        void Add(string kind, string arg, string title, string sub, Rectangle r) { Items.Add(new Item { Kind = kind, Arg = arg, Title = title, Sub = sub, R = r }); }

        protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutItems(); }

        // 竖排：标题、新建（三张卡片）、最近工程 | 示例工程（左宽右窄两栏）、提示一行；整块在窗口里居中，最宽 880
        void LayoutItems()
        {
            Items.Clear();
            int W = Math.Min(Math.Max(Width - Theme.Px(80), Theme.Px(560)), Theme.Px(880)), x0 = (Width - W) / 2;
            int gap = Theme.Px(12), secH = Theme.Px(30), cardH = Theme.Px(104), rowH = Theme.Px(32), exH = Theme.Px(48);
            int listH = Math.Max(1, recent.Count) * rowH + Theme.Px(8), exBoxH = 2 * exH + Theme.Px(8);
            int total = Theme.Px(56) + secH + cardH + Theme.Px(28) + secH + Math.Max(listH, exBoxH) + Theme.Px(30);
            int y = Math.Max(Theme.Px(24), (Height - total) / 2);
            head = new Rectangle(x0, y, W, Theme.Px(56));
            y += head.Height;
            newHead = new Rectangle(x0, y, W, secH);
            y += secH;
            int cw = (W - 2 * gap) / 3;
            for (int i = 0; i < 3; i++) Add(NewKind, Pieces[i], WeldSetup.PieceNames[Array.IndexOf(WeldSetup.PieceKeys, Pieces[i])], CardSubs[i], new Rectangle(x0 + i * (cw + gap), y, cw, cardH));
            y += cardH + Theme.Px(28);
            int lw = (W - Theme.Px(24)) * 3 / 5, rw = W - Theme.Px(24) - lw, rx = x0 + lw + Theme.Px(24);
            openHead = new Rectangle(x0, y, lw, secH);
            exampleHead = new Rectangle(rx, y, rw, secH);
            const string open = "打开工程…";
            int bw = TextRenderer.MeasureText(open, Theme.Body).Width + Theme.Px(20);
            Add(OpenKind, null, open, "", new Rectangle(openHead.Right - bw, openHead.Top + (secH - Theme.CtlH) / 2 - Theme.Px(2), bw, Theme.CtlH));   // 在「最近工程」标题行右头
            y += secH;
            recentBox = new Rectangle(x0, y, lw, listH);
            for (int i = 0; i < recent.Count; i++)
                Add(RecentKind, recent[i], Path.GetFileName(recent[i]), Path.GetDirectoryName(recent[i]) ?? "", new Rectangle(x0 + Theme.Px(4), y + Theme.Px(4) + i * rowH, lw - Theme.Px(8), rowH));
            exampleBox = new Rectangle(rx, y, rw, exBoxH);
            for (int i = 0; i < ExampleNames.Length; i++)
                Add(ExampleKind, ExamplePieces[i], ExampleNames[i], ExampleSubs[i], new Rectangle(rx + Theme.Px(4), y + Theme.Px(4) + i * exH, rw - Theme.Px(8), exH));
            noteRect = new Rectangle(x0, recentBox.Bottom + Theme.Px(8), lw, Theme.Px(20));
            if (focusAt >= Items.Count) focusAt = Items.Count - 1;
            AccessibleDescription = string.Join("；", Items.Select(i => i.Title));
        }

        // ---------------- 画 ----------------

        const TextFormatFlags Measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;   // 量宽度不能带 EndEllipsis
        const TextFormatFlags One = Measure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

        // 卡片和示例行里字能占的宽（左右各留 16 / 示例右边还有 ›）
        static int TextWidth(Item a) { return a.R.Width - Theme.Px(a.Kind == NewKind ? 32 : 44); }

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

        // 小标题：8.5 pt 灰字 + 右边一道细线（同属性面板的 GroupHeader），right 是线画到哪
        static void Section(Graphics g, Rectangle r, string title, int right)
        {
            TextRenderer.DrawText(g, title, Theme.Small, r, Theme.Muted, One);
            int x = r.X + TextRenderer.MeasureText(g, title, Theme.Small, Size.Empty, Measure).Width + Theme.Px(8), y = r.Y + r.Height / 2;
            if (x < right) using (var p = new Pen(Theme.Border)) g.DrawLine(p, x, y, right, y);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            TextRenderer.DrawText(g, "UNDT Sim", Theme.Head, new Rectangle(head.X, head.Y, head.Width, Theme.Px(24)), Theme.Text, One);
            TextRenderer.DrawText(g, "超声相控阵半解析仿真：新建一个空白工程、打开已有的，或从示例开始", Theme.Small, new Rectangle(head.X, head.Y + Theme.Px(24), head.Width, Theme.Px(20)), Theme.Muted, One);
            Section(g, newHead, "新建空白工程", newHead.Right);
            Item openItem = Items.First(i => i.Kind == OpenKind);
            Section(g, openHead, "最近工程", openItem.R.Left - Theme.Px(10));
            Section(g, exampleHead, "示例工程", exampleHead.Right);
            Fill(g, recentBox, Theme.PanelRadius, Theme.Panel, Theme.Border);
            Fill(g, exampleBox, Theme.PanelRadius, Theme.Panel, Theme.Border);
            if (recent.Count == 0) TextRenderer.DrawText(g, "还没有最近的工程", Theme.Small, recentBox, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            for (int i = 0; i < Items.Count; i++)
            {
                Item a = Items[i];
                bool hot = i == hover, focus = i == focusAt && Focused && keyed;
                Rectangle r = a.R;
                switch (a.Kind)
                {
                    case NewKind:
                        Fill(g, r, Theme.PanelRadius, Theme.Panel, hot || focus ? Theme.Accent : Theme.Border, hot || focus ? Math.Max(1.5f, Theme.K * 1.5f) : 1);
                        PieceIcon(g, a.Arg, new RectangleF(r.X + Theme.Px(16), r.Y + Theme.Px(16), Theme.Px(34), Theme.Px(30)), hot ? Theme.Accent : Theme.Axis);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, new Rectangle(r.X + Theme.Px(16), r.Y + Theme.Px(56), TextWidth(a), Theme.Px(20)), Theme.Text, One);
                        TextRenderer.DrawText(g, a.Sub, Theme.Small, new Rectangle(r.X + Theme.Px(16), r.Y + Theme.Px(76), TextWidth(a), Theme.Px(18)), Theme.Muted, One);
                        break;
                    case OpenKind:
                        Fill(g, r, Theme.CtlRadius, hot ? Theme.Shade(Theme.Accent, 0.06f) : Theme.Accent, focus ? Theme.AccentDark : Color.Empty, Math.Max(1.5f, Theme.K * 1.5f));
                        TextRenderer.DrawText(g, a.Title, Theme.Body, r, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                        break;
                    case RecentKind:
                        if (hot || focus) Fill(g, r, Theme.CtlRadius, Theme.Fill, focus ? Theme.Accent : Color.Empty);
                        int nw = Math.Min(r.Width * 3 / 5, TextRenderer.MeasureText(g, a.Title, Theme.Body, Size.Empty, Measure).Width + 1);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, new Rectangle(r.X + Theme.Px(10), r.Y, nw, r.Height), Theme.Text, One);
                        int dx = r.X + Theme.Px(10) + nw + Theme.Px(12);
                        if (dx < r.Right - Theme.Px(40))
                            TextRenderer.DrawText(g, a.Sub, Theme.Small, new Rectangle(dx, r.Y, r.Right - Theme.Px(10) - dx, r.Height), Theme.Muted, Measure | TextFormatFlags.VerticalCenter | TextFormatFlags.PathEllipsis);
                        break;
                    default:
                        if (hot || focus) Fill(g, r, Theme.CtlRadius, Theme.Fill, focus ? Theme.Accent : Color.Empty);
                        TextRenderer.DrawText(g, a.Title, Theme.Body, new Rectangle(r.X + Theme.Px(10), r.Y + Theme.Px(5), TextWidth(a), Theme.Px(20)), Theme.Text, One);
                        TextRenderer.DrawText(g, a.Sub, Theme.Small, new Rectangle(r.X + Theme.Px(10), r.Y + Theme.Px(25), TextWidth(a), Theme.Px(18)), Theme.Muted, One);
                        Theme.Arrow(g, r.Right - Theme.Px(16), r.Y + r.Height / 2f, hot ? Theme.Text : Theme.Muted, false);
                        break;
                }
            }
            if (note.Length > 0) TextRenderer.DrawText(g, note, Theme.Small, noteRect, noteColor, One);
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
            var h = Picked;
            if (h != null) h(Items[i].Kind, Items[i].Arg);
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
