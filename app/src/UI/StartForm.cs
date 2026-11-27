// 起始画面：新建（平板试块 / 对接焊缝 / 圆柱锻件）或打开工程（.undt，兼容旧 .utweld），选好就关窗，Program 再开仿真工作台。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace UndtSim
{
    class StartForm : Form
    {
        internal WeldSetup Setup;    // 选好的工程；null = 用户直接关了
        internal string File;        // 打开的工程文件；新建为 null
        internal readonly PieceCard[] cards;
        internal readonly Label error = new Label { ForeColor = Theme.Red, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Theme.Px(12), 0, 0, 0) };

        static readonly string[] Notes = { "25 mm 平板 · Φ2 横通孔\n楔块横波，探头全宽自由拖动", "19.05 mm 单 V 坡口\n未熔合 · 未焊透 · 焊趾裂纹 · 气孔", "Ø150 × 400 细长轴端面\n接触式纵波 · Φ3 平底孔" };
        static readonly Action<Graphics, RectangleF>[] Pictures = { DrawPlate, DrawWeld, DrawForging };

        public StartForm()
        {
            Text = "UNDT Sim";
            Font = Theme.Body;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(Theme.Px(860), Theme.Px(520));
            Ios.Caption(this);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(Theme.Px(36), Theme.Px(28), Theme.Px(36), Theme.Px(20)) };
            root.Controls.Add(new Label { Text = "UNDT Sim", Font = Theme.Big, ForeColor = Theme.Text, AutoSize = true, Margin = Padding.Empty });
            root.Controls.Add(new Label { Text = "超声相控阵半解析仿真 · 选一种工件新建模型，或打开已有工程", ForeColor = Theme.Muted, AutoSize = true, Margin = new Padding(0, Theme.Px(4), 0, Theme.Px(22)) });
            root.Controls.Add(new Label { Text = "新建", Font = Theme.Bold, ForeColor = Theme.Label, AutoSize = true, Margin = new Padding(0, 0, 0, Theme.Px(8)) });

            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            cards = new PieceCard[WeldSetup.PieceKeys.Length];
            for (int i = 0; i < cards.Length; i++)
            {
                string key = WeldSetup.PieceKeys[i];
                cards[i] = new PieceCard(WeldSetup.PieceNames[i], Notes[i], Pictures[i]) { Margin = new Padding(0, 0, Theme.Px(16), 0) };
                cards[i].Click += (s, e) => Choose(key);
                row.Controls.Add(cards[i]);
            }
            root.Controls.Add(row);

            var open = new RButton { Text = "打开工程…", FillColor = Theme.Panel, TextColor = Theme.Accent, AutoSize = true, Anchor = AnchorStyles.Left };
            open.Click += (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = WeldForm.OpenFilter, Title = "打开工程" })
                    if (d.ShowDialog(this) == DialogResult.OK) Open(d.FileName);
            };
            var tail = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, Theme.Px(22), 0, 0) };
            tail.Controls.Add(open);
            tail.Controls.Add(error);
            root.Controls.Add(tail);

            string engine = UndtEngine.Check();
            root.RowCount = root.Controls.Count + 1;
            var foot = new Label { Text = engine ?? "仿真引擎 undt.dll 就绪（有 NVIDIA 显卡时自动用 GPU）", ForeColor = engine == null ? Theme.Muted : Theme.Orange, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Bottom, Margin = Padding.Empty };
            root.Controls.Add(foot);
            for (int k = 0; k < root.RowCount; k++) root.RowStyles.Add(k == root.RowCount - 1 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            Controls.Add(root);
        }

        internal void Choose(string piece)
        {
            Setup = WeldSetup.New(piece);
            File = null;
            Close();
        }

        /// <summary>打开工程：成功关窗；读不了在按钮旁红字写原因。</summary>
        internal void Open(string path)
        {
            WeldSetup s;
            string why = WeldSetup.TryLoad(path, out s);
            if (why != null) { error.Text = why; return; }
            Setup = s;
            File = path;
            Close();
        }

        // ---------------- 卡片上的示意图：浅灰蓝工件 + 橙色坡口 / 缺陷，和三维视图同一套颜色 ----------------

        static readonly Color TopFace = Color.FromArgb(214, 222, 232), Front = Color.FromArgb(184, 196, 210), Side = Color.FromArgb(160, 174, 192), Edge = Color.FromArgb(120, 134, 152);

        static void Face(Graphics g, Color fill, params PointF[] p)
        {
            using (var b = new SolidBrush(fill)) g.FillPolygon(b, p);
            using (var pen = new Pen(Edge, 1.2f * Theme.K)) g.DrawPolygon(pen, p);
        }

        // 斜二测长方体：前面 (x, y, w, h)，往右上退 d
        static void Box(Graphics g, float x, float y, float w, float h, float d)
        {
            Face(g, TopFace, new PointF(x, y), new PointF(x + d, y - d * 0.6f), new PointF(x + w + d, y - d * 0.6f), new PointF(x + w, y));
            Face(g, Side, new PointF(x + w, y), new PointF(x + w + d, y - d * 0.6f), new PointF(x + w + d, y + h - d * 0.6f), new PointF(x + w, y + h));
            Face(g, Front, new PointF(x, y), new PointF(x + w, y), new PointF(x + w, y + h), new PointF(x, y + h));
        }

        static void DrawPlate(Graphics g, RectangleF r)
        {
            float w = r.Width * 0.62f, h = r.Height * 0.28f, d = r.Width * 0.2f, x = r.X + (r.Width - w - d) / 2, y = r.Y + r.Height * 0.42f;
            Box(g, x, y, w, h, d);
            using (var pen = new Pen(Theme.Orange, 1.6f * Theme.K)) g.DrawEllipse(pen, x + w * 0.45f, y + h * 0.35f, h * 0.3f, h * 0.3f);   // 横通孔
        }

        static void DrawWeld(Graphics g, RectangleF r)
        {
            float w = r.Width * 0.3f, h = r.Height * 0.26f, d = r.Width * 0.18f, gap = r.Width * 0.08f, y = r.Y + r.Height * 0.44f;
            float x0 = r.X + (r.Width - 2 * w - gap - d) / 2, x1 = x0 + w + gap;
            Box(g, x1, y, w, h, d);
            Box(g, x0, y, w, h, d);
            // 单 V 坡口：两块板中间的焊缝截面，坡口面橙色
            var v = new[] { new PointF(x0 + w - gap * 0.6f, y), new PointF(x1 + gap * 0.6f, y), new PointF(x1, y + h), new PointF(x0 + w, y + h) };
            using (var b = new SolidBrush(Color.FromArgb(70, Theme.Orange))) g.FillPolygon(b, v);
            using (var pen = new Pen(Theme.Orange, 1.6f * Theme.K)) { g.DrawLine(pen, v[0], v[3]); g.DrawLine(pen, v[1], v[2]); }
        }

        static void DrawForging(Graphics g, RectangleF r)
        {
            float w = r.Width * 0.26f, h = r.Height * 0.66f, e = w * 0.32f, x = r.X + (r.Width - w) / 2, y = r.Y + r.Height * 0.18f;
            using (var body = new GraphicsPath())
            {
                body.AddArc(x, y + h - e / 2, w, e, 0, 180);
                body.AddLine(x, y + h, x, y + e / 2);
                body.AddArc(x, y, w, e, 180, -180);
                body.CloseFigure();
                using (var b = new LinearGradientBrush(new RectangleF(x, y, w, h), Side, TopFace, LinearGradientMode.Horizontal)) g.FillPath(b, body);
                using (var pen = new Pen(Edge, 1.2f * Theme.K)) g.DrawPath(pen, body);
            }
            using (var b = new SolidBrush(TopFace)) g.FillEllipse(b, x, y, w, e);
            using (var pen = new Pen(Edge, 1.2f * Theme.K)) g.DrawEllipse(pen, x, y, w, e);
            using (var pen = new Pen(Theme.Orange, 2f * Theme.K)) g.DrawLine(pen, x + w * 0.38f, y + h * 0.5f, x + w * 0.62f, y + h * 0.5f);   // 平底孔
        }
    }

    /// <summary>起始画面上的一张新建卡片：示意图 + 名字 + 两行说明；悬停描蓝边，点了触发 Click。</summary>
    class PieceCard : Control
    {
        readonly string title, note;
        readonly Action<Graphics, RectangleF> picture;
        bool hover;

        public PieceCard(string title, string note, Action<Graphics, RectangleF> picture)
        {
            this.title = title;
            this.note = note;
            this.picture = picture;
            Text = title;
            Size = new Size(Theme.Px(248), Theme.Px(250));
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Theme.FillRound(g, this, r, Theme.Px(14), Theme.Panel, hover ? Theme.Accent : Theme.Border);
            int pad = Theme.Px(16);
            var pic = new RectangleF(pad, pad, Width - 2 * pad, Height * 0.5f);
            using (var path = Theme.Round(pic, Theme.Px(10))) using (var b = new SolidBrush(Theme.Fill)) g.FillPath(b, path);
            picture(g, pic);
            int y = (int)pic.Bottom + Theme.Px(12);
            TextRenderer.DrawText(g, title, Theme.Bold, new Point(pad, y), Theme.Text, TextFormatFlags.NoPadding);
            y += TextRenderer.MeasureText(title, Theme.Bold).Height + Theme.Px(2);
            TextRenderer.DrawText(g, note, Theme.Small, new Rectangle(pad, y, Width - 2 * pad, Height - y - pad), Theme.Muted, TextFormatFlags.NoPadding | TextFormatFlags.WordBreak);
        }
    }
}
