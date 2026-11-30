// 试块库：左边试块表 + 选中那块的尺寸，右边按尺寸实时画的截面（探头、平底孔、沉孔，三个回波的深度）。两种开法：
//   「标定 ▾ → 试块库…」（主窗口）：加、改、删试块；向导第 ② 步「选试块…」：只选（尺寸只读），「放进试块清单」用选用的几块换掉向导的清单。
//   以前只能在向导里打开、在那里加改删（2026-11-30 用户：标定窗口里再套一层试块库编辑很乱，标定时只要选）。
// 库存在 %LocalAppData%\UndtSim\blocks.json（BlockLibrary），关窗就存。
// 现在只有一种形式：圆柱 + 从底面钻的平底孔（沉孔可选），见 LibBlock。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    sealed class BlockSheet : Sheet
    {
        internal readonly List<LibBlock> Lib = BlockLibrary.Load();
        readonly List<CalBlock> view = new List<CalBlock>();   // 表里显示的（名字照原样，不换「/」）
        internal readonly BlockTable Table;
        internal readonly BlockSection Section = new BlockSection();
        internal readonly TextBox NameBox = new TextBox(), MatBox = new TextBox();
        internal readonly NumBox Dd = Box(50), Cc = Box(45), Dia = Box(3), Bb = Box(25), CbDia = Box(15), CbDepth = Box(5);
        internal readonly OnOff Use = new OnOff();
        internal readonly Label Note = new Label { AutoSize = true, Font = Theme.Small, ForeColor = Theme.Red, Margin = new Padding(0, Theme.Px(2), 0, 0) };
        internal readonly RButton Put = new RButton { Text = "放进试块清单" }, NewOne = new RButton { Text = "＋ 新试块" }, Delete = new RButton { Text = "删除" };
        readonly Panel scroll = new Panel { AutoScroll = true, Margin = Padding.Empty };
        readonly int tableW;
        int cur = -1;
        bool loading, warned;
        internal readonly bool PickOnly;   // 向导里开的：只选、不改

        public BlockSheet(bool pick = false) : base(pick ? "选试块" : "试块库", Theme.Px(850))
        {
            PickOnly = pick;
            HeadLeft.Controls.Add(new Label { Text = pick ? "只选（尺寸在主窗口「标定 ▾ → 试块库…」里改）· mm" : "圆柱 + 底面钻的平底孔（沉孔可选）· mm", AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(Theme.Px(8), Theme.Px(3), 0, 0) });
            int secW = Theme.Px(280), gap = Theme.Px(20);   // 截面下面「回波：孔底 380 · 沉孔底 395 · 底面 400 mm」要 ~260 px
            tableW = W - secW - gap;
            Table = pick ? new BlockTable(view) { LastHead = "选用", Progress = b => Lib[view.IndexOf(b)].Use ? "✓ 选用" : "" }
                         : new BlockTable(view) { LastHead = "材料", Progress = b => Lib[view.IndexOf(b)].Material };
            Table.Margin = Padding.Empty;
            scroll.Controls.Add(Table);
            var left = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            left.Controls.Add(scroll);
            Control first = CalibWizard.Row("名称", CalibWizard.Box(NameBox, 150), "材料", CalibWizard.Box(MatBox, 120));
            first.Margin = new Padding(0, Theme.Px(10), 0, Theme.Px(3));
            left.Controls.Add(first);
            left.Controls.Add(CalibWizard.Row("直径 D", CalibWizard.Box(Dd, 52), "高 C", CalibWizard.Box(Cc, 52), "孔径 ø", CalibWizard.Box(Dia, 44), "孔深 B", CalibWizard.Box(Bb, 52), "mm"));
            left.Controls.Add(CalibWizard.Row("沉孔 Φ", CalibWizard.Box(CbDia, 44), "深", CalibWizard.Box(CbDepth, 44), "mm", new Tip(() => "孔口的沉孔：它的底面那一圈就是台阶面（到时用，不当幅值基准）。\n没有沉孔两个都填 0")));
            if (pick)
            {
                left.Controls.Add(CalibWizard.Row("选用", Use));
                foreach (Control c in new Control[] { NameBox, MatBox, Dd, Cc, Dia, Bb, CbDia, CbDepth }) c.Enabled = false;
            }
            else left.Controls.Add(CalibWizard.Row(NewOne, Delete));
            left.Controls.Add(Note);
            Note.MaximumSize = new Size(tableW, 0);
            Section.Size = new Size(secW, Theme.Px(430));
            var cols = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, tableW + gap));
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, secW));
            cols.Controls.Add(left, 0, 0);
            cols.Controls.Add(Section, 1, 0);
            Add(cols, Theme.Px(10));

            foreach (NumBox n in new[] { Dd, Cc, Dia, Bb, CbDia, CbDepth }) n.ValueChanged += (s, e) => Read();
            NameBox.TextChanged += (s, e) => Read();
            MatBox.TextChanged += (s, e) => Read();
            Use.Changed += Read;
            Table.Picked += Pick;
            // 新试块照着选中的那块复制一份（尺寸往往只差一两个），名字另起、先不选用
            NewOne.Click += (s, e) =>
            {
                LibBlock b = cur >= 0 ? Lib[cur].Copy() : new LibBlock();
                b.Use = false;
                for (int i = 1; ; i++) if (!Lib.Any(o => o.Name == "新试块" + i)) { b.Name = "新试块" + i; break; }
                Lib.Add(b);
                Sync();   // 表先长出这一行，再选中它
                Table.Selected = Lib.Count - 1;
                NameBox.Focus();
                NameBox.SelectAll();
            };
            Delete.Click += (s, e) => { if (Lib.Count > 1 && cur >= 0) { int k = cur; Lib.RemoveAt(k); cur = -1; Sync(); Table.Selected = Math.Min(k, Lib.Count - 1); } };
            var close = new RButton { Text = "关闭", DialogResult = DialogResult.Cancel };
            CalibWizard.Style(Put, 1);
            foreach (RButton b in new[] { NewOne, Delete, close }) CalibWizard.Style(b, 0);   // 和向导一样：一个蓝色主按钮，其余描边
            Put.Click += (s, e) => { if (Problem() == null) { DialogResult = DialogResult.OK; Close(); } };
            if (pick) AddButtons(Put, close); else { close.Text = "完成"; CalibWizard.Style(close, 1); AddButtons(close); }
            CancelButton = close;
            Sync();
            Table.Selected = Math.Max(0, Lib.FindIndex(b => b.Use));
        }

        static NumBox Box(double v) { return new NumBox(v) { Min = 0, Max = 10000 }; }

        /// <summary>选用的那几块（放进向导清单的行，按孔深排）。</summary>
        internal List<CalBlock> Chosen { get { return BlockLibrary.Rows(Lib); } }

        /// <summary>选用的几块能不能放进清单：至少一块、尺寸都对、名字（换掉「/」后）不重。能返回 null。没选用的块尺寸不对也照样存（可能还在填）。</summary>
        internal string Problem()
        {
            var use = Lib.Where(b => b.Use).ToList();
            if (use.Count == 0) return "还没有选用的试块：选中一块，打开「选用」";
            string bad = use.Select(b => b.Check()).FirstOrDefault(x => x != null);
            if (bad != null) return bad;
            string dup = use.GroupBy(b => b.ToCalBlock().Id).Where(g => g.Count() > 1).Select(g => g.Key).FirstOrDefault();
            return dup == null ? null : "选用的试块名字重了：" + dup;
        }

        // 表里选中一块 → 尺寸框
        void Pick()
        {
            cur = Table.Selected < Lib.Count ? Table.Selected : -1;
            if (cur < 0) { Sync(); return; }
            LibBlock b = Lib[cur];
            loading = true;
            NameBox.Text = b.Name; MatBox.Text = b.Material;
            Dd.Value = b.D; Cc.Value = b.C; Dia.Value = b.Dia; Bb.Value = b.B; CbDia.Value = b.CbDia; CbDepth.Value = b.CbDepth; Use.On = b.Use;
            loading = false;
            Sync();
        }

        // 尺寸框 → 选中那块（输入框回车 / 离开时生效，名字边打边改）
        void Read()
        {
            if (loading || cur < 0) return;
            LibBlock b = Lib[cur];
            b.Name = NameBox.Text.Trim(); b.Material = MatBox.Text.Trim();
            b.D = Dd.Value; b.C = Cc.Value; b.Dia = Dia.Value; b.B = Bb.Value; b.CbDia = CbDia.Value; b.CbDepth = CbDepth.Value; b.Use = Use.On;
            Sync();
        }

        void Sync()
        {
            view.Clear();
            foreach (LibBlock b in Lib) { CalBlock c = b.ToCalBlock(); c.Id = b.Name; view.Add(c); }
            int cap = Theme.Px(24) + 10 * Theme.Px(26) + 1;   // 最多露 10 行，再多出滚动条
            Table.Fit(tableW);
            if (Table.Height > cap) Table.Fit(tableW - SystemInformation.VerticalScrollBarWidth);
            scroll.Size = new Size(tableW, Math.Min(Table.Height, cap));
            Section.Block = cur >= 0 ? Lib[cur] : null;
            Section.Invalidate();
            string own = cur >= 0 ? Lib[cur].Check() : null, all = PickOnly ? Problem() : null;   // 改库时不管选没选用（选在向导里）
            Note.Text = own ?? all ?? "";
            Put.Enabled = all == null;
            Delete.Enabled = Lib.Count > 1;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 改了什么都存（放进清单、直接关都存）；存不进去说一次原因，再关就不存了
            string err = BlockLibrary.Save(Lib);
            if (err != null && !warned) { warned = true; Note.Text = "试块库存不进去（" + err + "）：再关一次就不存了"; e.Cancel = true; DialogResult = DialogResult.None; }
            base.OnFormClosing(e);
        }
    }

    /// <summary>试块截面（真实比例）：探头在上端面正中，平底孔和沉孔从底面钻上来；左边标三个回波的深度（孔底、沉孔底面、底面），下面两行写出来。
    /// 孔太细时按最少 2 px 画（Φ1 在 Φ125 上不到 1 px），看得见在哪。</summary>
    sealed class BlockSection : Control
    {
        internal LibBlock Block;

        public BlockSection()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Margin = Padding.Empty;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            LibBlock b = Block;
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            if (b == null) return;
            if (b.Shape() != null) { TextRenderer.DrawText(g, "尺寸不对，画不出截面", Theme.Small, ClientRectangle, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter); return; }
            int lh = Theme.Tick.Height, foot = 2 * Theme.Small.Height + Theme.Px(16);
            var area = new Rectangle(Theme.Px(40), Theme.Px(26), Width - Theme.Px(52), Height - Theme.Px(26) - foot);
            float k = Math.Min(area.Width / (float)b.D, area.Height / (float)b.C);
            // 截面 + 下面两行字一起上下居中（矮胖的块不让字掉在最底下、离图一大截）
            float w = (float)b.D * k, h = (float)b.C * k, x0 = area.X + (area.Width - w) / 2, y0 = area.Y + (area.Height - h) / 2, cx = x0 + w / 2;
            Func<double, float> y = z => y0 + (float)z * k;
            bool cb = b.CbDepth > 0;
            float hw = Math.Max(Theme.Px(2), (float)b.Dia * k) / 2, cw = cb ? Math.Max(hw * 2 + Theme.Px(3), (float)b.CbDia * k) / 2 : hw;
            float yb = y(b.C), ycb = y(b.C - b.CbDepth), yh = y(b.B);
            // 截面轮廓：外形减掉沉孔和孔（一条折线，孔口在底边上断开）
            var pts = new List<PointF> { new PointF(x0, y0), new PointF(x0 + w, y0), new PointF(x0 + w, yb), new PointF(cx + cw, yb) };
            if (cb) { pts.Add(new PointF(cx + cw, ycb)); pts.Add(new PointF(cx + hw, ycb)); }
            pts.Add(new PointF(cx + hw, yh)); pts.Add(new PointF(cx - hw, yh));
            if (cb) { pts.Add(new PointF(cx - hw, ycb)); pts.Add(new PointF(cx - cw, ycb)); }
            pts.Add(new PointF(cx - cw, yb)); pts.Add(new PointF(x0, yb));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var fill = new SolidBrush(Theme.Fill)) g.FillPolygon(fill, pts.ToArray());
            using (var pen = new Pen(Theme.Axis, Theme.K)) g.DrawPolygon(pen, pts.ToArray());
            // 探头：上端面正中
            float pw = Math.Min(w * 0.6f, Theme.Px(36));
            using (var p = new SolidBrush(Theme.Axis)) g.FillRectangle(p, cx - pw / 2, y0 - Theme.Px(8), pw, Theme.Px(7));
            string dLabel = "Φ" + Theme.Num(b.D, "0.##");
            TextRenderer.DrawText(g, dLabel, Theme.Tick, new Point((int)(x0 + w) - TextRenderer.MeasureText(dLabel, Theme.Tick, Size.Empty, one).Width, (int)y0 - Theme.Px(8) - lh), Theme.Muted, one);
            // 三个回波的深度：左边短刻度 + 数（挨得太近的往下错开一行，不叠在一起）
            var marks = new List<double> { b.B };
            if (cb) marks.Add(b.C - b.CbDepth);
            marks.Add(b.C);
            float last = float.NegativeInfinity;
            using (var pen = new Pen(Theme.Muted, Theme.K) { DashStyle = DashStyle.Dash })
                foreach (double z in marks)
                {
                    float yz = y(z), ty = Math.Max(yz - lh / 2f, last);
                    g.DrawLine(pen, x0 - Theme.Px(10), yz, x0 - Theme.Px(1), yz);
                    string s = Theme.Num(z, "0.##");
                    int tw = TextRenderer.MeasureText(s, Theme.Tick, Size.Empty, one).Width;
                    TextRenderer.DrawText(g, s, Theme.Tick, new Point((int)(x0 - Theme.Px(12)) - tw, (int)ty), z == b.B ? Theme.Text : Theme.Muted, one);
                    last = ty + lh;
                }
            int fy = (int)yb + Theme.Px(10);
            string[] t = Foot(b);
            TextRenderer.DrawText(g, t[0], Theme.Small, new Rectangle(0, fy, Width, Theme.Small.Height + 2), Theme.Text, one | TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(g, t[1], Theme.Small, new Rectangle(0, fy + Theme.Small.Height + Theme.Px(2), Width, Theme.Small.Height + 2), Theme.Muted, one | TextFormatFlags.HorizontalCenter);
        }

        /// <summary>截面下面的两行：孔（和沉孔），三个回波的深度。</summary>
        internal static string[] Foot(LibBlock b)
        {
            bool cb = b.CbDepth > 0;
            return new[] { "平底孔 Φ" + Theme.Num(b.Dia, "0.##") + (cb ? " · 沉孔 Φ" + Theme.Num(b.CbDia, "0.##") + " × " + Theme.Num(b.CbDepth, "0.##") : " · 没有沉孔"),
                "回波：孔底 " + Theme.Num(b.B, "0.##") + (cb ? " · 沉孔底 " + Theme.Num(b.C - b.CbDepth, "0.##") : "") + " · 底面 " + Theme.Num(b.C, "0.##") + " mm" };
        }
    }
}
