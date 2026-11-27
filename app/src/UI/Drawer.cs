// 底部抽屉（工作台最下面一整行）：标签条「A 扫 60° | 消息 (n) | 日志 …… 读数 · 收起」+ 内容。默认 160 px，一键收成只剩标签条
// （收起时标签和读数之间画一条 A 扫缩略波形，点它展开）；展开时按住上沿能拖高矮。
//   A 扫：所选角度的 A 扫，和截面十字光标联动；「深度 · 时刻 · 幅值」读数写在标签条右边（深度是蓝色的关键读数）。
//   消息：当前的参数错误（红）、提示（橙）和说明（灰），工作台按诊断给；点一条跳到模型树对应节点。
//   日志：后端信息、计算日志（代替原来的日志弹窗）。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    class Drawer : Panel
    {
        public const int AscanTab = 0, MessageTab = 1, LogTab = 2;
        internal readonly AScanView Ascan = new AScanView { Dock = DockStyle.Fill };
        internal readonly MessageList Messages = new MessageList { Dock = DockStyle.Fill };
        internal readonly TextBox Log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f), WordWrap = false, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, BackColor = Theme.Panel };
        int tab, openH = Theme.Px(160), hover = -1;   // hover：0–2 标签、3 收起 / 展开、4 缩略波形
        bool open = true, resizing;
        int grabY, grabH;
        string title = "A 扫";
        string[] rl = new string[0], rv = new string[0];
        int rk = -1;
        const TextFormatFlags One = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;

        /// <summary>收起 / 展开了（测试、工作台记窄屏时的状态用）。</summary>
        public event Action OpenChanged;

        public Drawer()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Padding = new Padding(Theme.Px(6), StripH, Theme.Px(6), Theme.Px(4));
            Ios.Modern(Log);
            Controls.Add(Ascan);
            Controls.Add(Messages);
            Controls.Add(Log);
            Height = openH;
            Messages.Changed += Invalidate;
            ShowTab();
        }

        public static int StripH { get { return Theme.Px(30); } }

        public int Tab { get { return tab; } set { if (tab == value) return; tab = value; ShowTab(); Invalidate(); } }

        /// <summary>展开（默认 160 px，拖过就是拖成的高度）/ 收起（只剩标签条）。</summary>
        public bool Open
        {
            get { return open; }
            set
            {
                if (open == value) return;
                open = value;
                Ios.Relayout(FindForm(), () => { Height = open ? openH : StripH + 1; ShowTab(); }, false);
                Invalidate();
                var h = OpenChanged; if (h != null) h();
            }
        }

        void ShowTab() { Ascan.Visible = open && tab == AscanTab; Messages.Visible = open && tab == MessageTab; Log.Visible = open && tab == LogTab; }

        /// <summary>A 扫标签上的字（「A 扫 60°」）。</summary>
        public string Title { get { return title; } set { if (value == title) return; title = value; Invalidate(); } }

        /// <summary>A 扫读数（灰字标签 + 值，第 key 个值蓝色）；没有就给空数组。</summary>
        public void SetReadout(string[] labels, string[] values, int key)
        {
            rl = labels ?? new string[0]; rv = values ?? new string[0]; rk = key;
            Invalidate(new Rectangle(0, 0, Width, StripH));
        }

        /// <summary>读数（测试用）：「深度 11.8 mm · 31.36 µs · 幅值 −3.2 dB」。</summary>
        public string ReadoutText { get { return string.Join(" · ", rv.Select((v, i) => (rl[i].Length > 0 ? rl[i] + " " : "") + v)); } }

        public void AppendLog(string line) { Log.AppendText(line + "\r\n"); }

        string MessageCount { get { int n = Messages.Errors + Messages.Warnings; return n > 0 ? " (" + n + ")" : ""; } }

        // 标签条上各块的位置：三个标签、右边的收起 / 展开、收起时中间的缩略波形
        Rectangle[] Parts()
        {
            int x = Theme.Px(8), h = StripH, pad = Theme.Px(10);
            var r = new Rectangle[5];
            string[] names = { title, "消息" + MessageCount, "日志" };
            for (int i = 0; i < 3; i++)
            {
                int w = TextRenderer.MeasureText(names[i], Theme.Body, Size.Empty, One).Width + 2 * pad;
                r[i] = new Rectangle(x, 0, w, h);
                x += w;
            }
            int tw = TextRenderer.MeasureText("收起", Theme.Small, Size.Empty, One).Width + Theme.Px(26);
            r[3] = new Rectangle(Width - Theme.Px(6) - tw, 0, tw, h);
            int rw = Theme.ReadoutWidth(rl, rv), left = x + Theme.Px(16), right = r[3].Left - Theme.Px(12) - (rw > 0 ? rw + Theme.Px(16) : 0);
            r[4] = right - left > Theme.Px(60) ? new Rectangle(left, Theme.Px(6), right - left, h - Theme.Px(12)) : Rectangle.Empty;
            return r;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            using (var p = new Pen(Theme.Border)) { g.DrawLine(p, 0, 0, Width, 0); if (open) g.DrawLine(p, 0, StripH - 1, Width, StripH - 1); }
            Rectangle[] r = Parts();
            int pad = Theme.Px(10);
            string[] names = { title, "消息", "日志" };
            for (int i = 0; i < 3; i++)
            {
                bool on = i == tab;
                Color c = on ? Theme.Text : i == hover ? Theme.Label : Theme.Axis;
                int x = r[i].X + pad, w = TextRenderer.MeasureText(g, names[i], Theme.Body, Size.Empty, One).Width;
                TextRenderer.DrawText(g, names[i], Theme.Body, new Rectangle(x, 0, w + 1, StripH), c, One);
                if (i == MessageTab && MessageCount.Length > 0)
                    TextRenderer.DrawText(g, MessageCount, Theme.Body, new Rectangle(x + w, 0, r[i].Right - pad - x - w + 2, StripH), Messages.Errors > 0 ? Theme.Red : Theme.Orange, One);
                if (on && open) using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, r[i].X + pad, StripH - Theme.Px(3), r[i].Width - 2 * pad, Theme.Px(2));
            }
            // 右边：收起 / 展开
            Color tc = hover == 3 ? Theme.Text : Theme.Muted;
            string tt = open ? "收起" : "展开";
            int ttw = TextRenderer.MeasureText(g, tt, Theme.Small, Size.Empty, One).Width;
            TextRenderer.DrawText(g, tt, Theme.Small, new Rectangle(r[3].X + Theme.Px(4), 0, ttw + 1, StripH), tc, One);
            Theme.Chevron(g, r[3].X + Theme.Px(4) + ttw + Theme.Px(10), StripH / 2f, tc, !open);
            // 读数靠右，紧挨着收起 / 展开
            Theme.DrawReadout(g, rl, rv, rk, r[2].Right + Theme.Px(16), 0, StripH, r[3].Left - Theme.Px(12), true);
            if (!open && !r[4].IsEmpty) Ascan.DrawMini(g, r[4]);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (resizing)
            {
                Control host = Parent;
                int max = host != null ? Math.Max(Theme.Px(120), host.ClientSize.Height - Theme.Px(300)) : Theme.Px(600);
                int h = Math.Max(Theme.Px(96), Math.Min(max, grabH + grabY - MousePosition.Y));
                if (h != Height) { openH = h; Ios.Relayout(FindForm(), () => Height = h); }
                return;
            }
            bool edge = open && e.Y < Theme.Px(4);
            Rectangle[] r = Parts();
            int hv = -1;
            for (int i = 0; i < r.Length; i++) if (r[i].Contains(e.Location) && (i != 4 || !open)) hv = i;
            if (hv != hover) { hover = hv; Invalidate(new Rectangle(0, 0, Width, StripH)); }
            Cursor = edge ? Cursors.HSplit : hv >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e) { if (hover >= 0) { hover = -1; Invalidate(); } base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (open && e.Y < Theme.Px(4)) { resizing = true; grabY = MousePosition.Y; grabH = Height; Capture = true; Ios.Smooth(FindForm(), true); return; }
            Rectangle[] r = Parts();
            for (int i = 0; i < 3; i++) if (r[i].Contains(e.Location)) { Tab = i; Open = true; return; }
            if (r[3].Contains(e.Location)) { Open = !open; return; }
            if (!open && r[4].Contains(e.Location)) { Tab = AscanTab; Open = true; }
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); EndResize(); }
        protected override void OnMouseCaptureChanged(EventArgs e) { EndResize(); base.OnMouseCaptureChanged(e); }

        void EndResize()
        {
            if (!resizing) return;
            resizing = false;
            Capture = false;
            Ios.Smooth(FindForm(), false);
        }
    }

    /// <summary>消息列表：一行一条（红点错误 / 橙点提示 / 灰点说明 + 文字 + 右边灰字节点名），点一条发 Picked（工作台跳到那个节点）。</summary>
    class MessageList : Control
    {
        public const int Info = 0, Warning = 1, Failure = 2;

        internal sealed class Msg
        {
            public int Level, Stage = -1, Flaw = -1;
            public string Text, Where = "";
            public string Key { get { return Level + "|" + Stage + "|" + Flaw + "|" + Text + "|" + Where; } }
        }

        internal List<Msg> Items = new List<Msg>();
        int hover = -1;
        public event Action<Msg> Picked;
        public event Action Changed;

        public MessageList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = "消息";
        }

        public int Errors { get { return Items.Count(m => m.Level == Failure); } }
        public int Warnings { get { return Items.Count(m => m.Level == Warning); } }

        public void Set(List<Msg> items)
        {
            if (items.Select(m => m.Key).SequenceEqual(Items.Select(m => m.Key))) return;
            Items = items;
            hover = -1;
            AccessibleDescription = string.Join("；", items.Select(m => m.Text));
            Invalidate();
            var h = Changed; if (h != null) h();
        }

        static int RowH { get { return Theme.Px(24); } }
        Rectangle RowRect(int i) { return new Rectangle(0, Theme.Px(4) + i * RowH, Width, RowH); }
        int At(Point p) { int i = (p.Y - Theme.Px(4)) / RowH; return p.Y >= Theme.Px(4) && i < Items.Count ? i : -1; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = At(e.Location);
            if (i != hover) { hover = i; Invalidate(); }
            Cursor = i >= 0 && Items[i].Stage >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = At(e.Location);
            if (e.Button == MouseButtons.Left && i >= 0) Pick(i);
        }

        void Pick(int i) { var h = Picked; if (h != null) h(Items[i]); }

        /// <summary>测试用：点第 i 条。</summary>
        internal void ClickForTest(int i) { Pick(i); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            const TextFormatFlags measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;   // 量宽度不能带 EndEllipsis（按 0 宽省略）
            const TextFormatFlags f = measure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            if (Items.Count == 0) { TextRenderer.DrawText(g, "没有消息", Theme.Body, ClientRectangle, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter); return; }
            for (int i = 0; i < Items.Count; i++)
            {
                Msg m = Items[i];
                Rectangle r = RowRect(i);
                if (r.Top > Height) break;
                if (i == hover && m.Stage >= 0)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var p = Theme.Round(Rectangle.FromLTRB(Theme.Px(2), r.Top + 1, Width - Theme.Px(2), r.Bottom - 1), Theme.CtlRadius)) using (var b = new SolidBrush(Theme.Fill)) g.FillPath(b, p);
                }
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float d = Theme.Px(7);
                using (var b = new SolidBrush(m.Level == Failure ? Theme.Red : m.Level == Warning ? Theme.Orange : Theme.Line)) g.FillEllipse(b, Theme.Px(10), r.Y + (RowH - d) / 2f, d, d);
                g.SmoothingMode = SmoothingMode.None;
                int ww = m.Where.Length > 0 ? TextRenderer.MeasureText(g, m.Where + " ›", Theme.Small, Size.Empty, measure).Width + Theme.Px(14) : 0;
                TextRenderer.DrawText(g, m.Text, Theme.Body, new Rectangle(Theme.Px(26), r.Y, Width - Theme.Px(26) - ww - Theme.Px(8), RowH), m.Level == Info ? Theme.Axis : Theme.Text, f);
                if (ww > 0) TextRenderer.DrawText(g, m.Where + " ›", Theme.Small, new Rectangle(Width - ww, r.Y, ww - Theme.Px(10), RowH), Theme.Muted, f);
            }
        }
    }
}
