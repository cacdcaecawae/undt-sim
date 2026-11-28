// 实验标定向导（标定 ▾ → 新建实验标定向导…，M3）：四步和现场操作卡一一对应——① 系统体检 → ② 参考试块 → ③ 目标件材料 → ④ 留出盲测与体检单。
// 采集走隔离的小进程 bin\TpacGrab.exe（直连 TPAC / 模拟 / 导入已有文件夹，同一个适配器；TPAC SDK 不进本程序），
// 数据写成契约 v2 的 .undtset.json，求解调离线 CLI python -m undt.expcal fit → validate → publish，出来的 .undtcal.json 可以直接应用到当前工程。
// 通用：试块表现场增删（预设只是快捷填入），延迟窗按设备最大点数自动算，门、护栏线、读数都是通用机制，没有为哪套试块写的分支。
// 界面只按名义声速给几何提示（到时、门、最早侧壁波护栏线）；削波只在门内判；声速标定前「到时差」只是提示灯，不拦下一步。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UndtSim
{
    /// <summary>状态灯：灰 = 还没做，绿 = 合格，橙 = 提示，红 = 不合格。</summary>
    sealed class Lamp : Control
    {
        int state;
        public Lamp(string text) { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Text = text; Font = Theme.Small; Fit(); }
        public int State { get { return state; } }
        public void Set(int s, string text = null) { state = s; if (text != null) Text = text; Fit(); Invalidate(); }
        void Fit() { Size = new Size(TextRenderer.MeasureText(Text, Font).Width + Theme.Px(18), Theme.Px(20)); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Color c = state == 1 ? Theme.Green : state == 2 ? Theme.Orange : state == 3 ? Theme.Red : Theme.Line;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(c)) e.Graphics.FillEllipse(b, Theme.Px(2), (Height - Theme.Px(8)) / 2f, Theme.Px(8), Theme.Px(8));
            TextRenderer.DrawText(e.Graphics, Text, Font, new Point(Theme.Px(14), (Height - Font.Height) / 2), state == 0 ? Theme.Muted : Theme.Text, TextFormatFlags.NoPadding);
        }
    }

    /// <summary>四步进度条：圆点 + 名字，做完的绿、当前的蓝、没到的灰；点已经到过的步可以回去看。</summary>
    sealed class WizardSteps : Control
    {
        internal static readonly string[] Names = { "系统体检", "参考试块", "目标件材料", "盲测与体检单" };
        int current, reached;
        public event Action<int> Picked;
        public WizardSteps() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Height = Theme.Px(34); }
        public int Current { get { return current; } set { current = value; reached = Math.Max(reached, value); Invalidate(); } }
        protected override void OnMouseClick(MouseEventArgs e) { int k = e.X * Names.Length / Math.Max(1, Width); if (k <= reached && Picked != null) Picked(k); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Width / Names.Length, r = Theme.Px(11);
            for (int k = 0; k < Names.Length; k++)
            {
                Color c = k < current ? Theme.Green : k == current ? Theme.Accent : Theme.Line;
                int x = k * w + Theme.Px(6), cy = Height / 2;
                if (k > 0) using (var p = new Pen(k <= current ? Theme.Green : Theme.Border, Theme.Px(2))) g.DrawLine(p, x - Theme.Px(6) - w + r * 2 + TextRenderer.MeasureText(Names[k - 1], Theme.Bold).Width + Theme.Px(22), cy, x - Theme.Px(6), cy);
                using (var b = new SolidBrush(c)) g.FillEllipse(b, x, cy - r, 2 * r, 2 * r);
                TextRenderer.DrawText(g, k < current ? "✓" : (k + 1).ToString(), Theme.Bold, new Rectangle(x, cy - r, 2 * r, 2 * r), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                TextRenderer.DrawText(g, Names[k], k == current ? Theme.Bold : Theme.Body, new Point(x + 2 * r + Theme.Px(6), cy - Theme.Body.Height / 2), k == current ? Theme.Text : Theme.Muted, TextFormatFlags.NoPadding);
            }
        }
    }

    /// <summary>实时 A 扫：纵轴固定按满刻度（不自动缩放，才看得出离削波多远）；±20–80 % 浅绿安全区、±98 % 红线；淡蓝时间门、橙色虚线最早侧壁波护栏线。</summary>
    sealed class WizardScope : Control
    {
        int[] trace;
        double t0, dt, full = 8192;
        public double GateFrom = double.NaN, GateTo = double.NaN, Guard = double.NaN;
        public string Caption = "";
        public WizardScope() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); BackColor = Theme.Panel; }
        internal int[] Trace { get { return trace; } }
        public void Set(int[] a, double start, double step, double fullScale) { trace = a; t0 = start; dt = step; full = fullScale; Invalidate(); }
        public void Clear() { trace = null; GateFrom = GateTo = Guard = double.NaN; Invalidate(); }
        Rectangle Plot { get { return Rectangle.FromLTRB(Theme.Px(44), Theme.Px(22), Width - Theme.Px(12), Height - Theme.Px(28)); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Rectangle p = Plot;
            if (p.Width < 20 || p.Height < 20) return;
            Theme.FillRound(g, this, Rectangle.Inflate(p, Theme.Px(1), Theme.Px(1)), Theme.PanelRadius, Theme.Panel, Theme.Border);
            float mid = p.Top + p.Height / 2f;
            Func<double, float> y = v => mid - (float)(v / full) * p.Height / 2f;
            using (var safe = new SolidBrush(Color.FromArgb(28, Theme.Green)))
            {
                g.FillRectangle(safe, p.Left, y(0.8 * full), p.Width, y(0.2 * full) - y(0.8 * full));
                g.FillRectangle(safe, p.Left, y(-0.2 * full), p.Width, y(-0.8 * full) - y(-0.2 * full));
            }
            using (var red = new Pen(Theme.Red, 1)) { g.DrawLine(red, p.Left, y(0.98 * full), p.Right, y(0.98 * full)); g.DrawLine(red, p.Left, y(-0.98 * full), p.Right, y(-0.98 * full)); }
            using (var ax = new Pen(Theme.Grid, 1)) g.DrawLine(ax, p.Left, mid, p.Right, mid);
            TextRenderer.DrawText(g, "+98 %", Theme.Tick, new Point(Theme.Px(4), (int)y(0.98 * full) - Theme.Tick.Height / 2), Theme.Red, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, "80 %", Theme.Tick, new Point(Theme.Px(10), (int)y(0.8 * full) - Theme.Tick.Height / 2), Theme.Muted, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, "20 %", Theme.Tick, new Point(Theme.Px(10), (int)y(0.2 * full) - Theme.Tick.Height / 2), Theme.Muted, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, Caption, Theme.Small, new Point(p.Left, Theme.Px(3)), Theme.Muted, TextFormatFlags.NoPadding);
            if (trace == null || trace.Length < 2)
            {
                TextRenderer.DrawText(g, "实时 A 扫（连接后显示）", Theme.Body, p, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            double t1 = t0 + (trace.Length - 1) * dt;
            Func<double, float> x = t => p.Left + (float)((t - t0) / (t1 - t0) * p.Width);
            g.SetClip(p);
            if (!double.IsNaN(GateFrom))
            {
                using (var b = new SolidBrush(Color.FromArgb(36, Theme.Accent))) g.FillRectangle(b, x(GateFrom), p.Top, Math.Max(1, x(GateTo) - x(GateFrom)), p.Height);
                using (var pen = new Pen(Theme.Accent, 1)) { g.DrawLine(pen, x(GateFrom), p.Top, x(GateFrom), p.Bottom); g.DrawLine(pen, x(GateTo), p.Top, x(GateTo), p.Bottom); }
            }
            if (!double.IsNaN(Guard))
                using (var pen = new Pen(Theme.Orange, Math.Max(1.5f, 1.5f * Theme.K)) { DashStyle = DashStyle.Dash }) g.DrawLine(pen, x(Guard), p.Top, x(Guard), p.Bottom);
            // 点数比像素多：每列画最小 – 最大的竖线（几千点压到几百像素时回波不丢）；点数少：连线
            using (var pen = new Pen(Theme.Text, 1))
            {
                int n = trace.Length;
                if (n <= p.Width)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawLines(pen, Enumerable.Range(0, n).Select(i => new PointF(x(t0 + i * dt), y(trace[i]))).ToArray());
                    g.SmoothingMode = SmoothingMode.None;
                }
                else
                    for (int c = 0; c < p.Width; c++)
                    {
                        int a = (int)((long)c * n / p.Width), b = Math.Max(a + 1, (int)((long)(c + 1) * n / p.Width));
                        int lo = int.MaxValue, hi = int.MinValue;
                        for (int i = a; i < b && i < n; i++) { if (trace[i] < lo) lo = trace[i]; if (trace[i] > hi) hi = trace[i]; }
                        g.DrawLine(pen, p.Left + c, y(hi), p.Left + c, y(lo) + 1);
                    }
            }
            g.ResetClip();
            if (!double.IsNaN(Guard) && Guard >= t0 && Guard <= t1) 
            {
                int lw = TextRenderer.MeasureText("最早侧壁波", Theme.Tick).Width;   // 靠右边时字放到线的左边，不出图框
                TextRenderer.DrawText(g, "最早侧壁波", Theme.Tick, new Point(x(Guard) + lw + Theme.Px(6) > p.Right ? (int)x(Guard) - lw - Theme.Px(3) : (int)x(Guard) + Theme.Px(3), p.Top + Theme.Px(10)), Theme.Orange, TextFormatFlags.NoPadding);
            }
            for (int k = 0; k <= 4; k++)
            {
                double t = t0 + (t1 - t0) * k / 4;
                string s = Theme.Num(t * 1e6, "0.#");
                int w = TextRenderer.MeasureText(s, Theme.Tick).Width;
                TextRenderer.DrawText(g, s, Theme.Tick, new Point((int)x(t) - (k == 0 ? 0 : k == 4 ? w : w / 2), p.Bottom + Theme.Px(4)), Theme.Axis, TextFormatFlags.NoPadding);
            }
            TextRenderer.DrawText(g, "时间 (µs)", Theme.Tick, new Point(p.Right - Theme.Px(52), p.Bottom + Theme.Px(15)), Theme.Muted, TextFormatFlags.NoPadding);
        }
    }

    /// <summary>引导示意（GDI+ 矢量，40 ms 一帧）：Center 探头在试块上左右微调找最大回波；Remount 抬起探头、涂耦合剂、放回；
    /// Ring 俯视的圆盘上一圈采集位置（做完的绿、当前的蓝）；Line 平板上横向平移的一排位置。</summary>
    sealed class WizardGuide : Control
    {
        public enum Kind { Center, Remount, Ring, Line }
        Kind mode;
        int count = 8, done;
        string caption = "";
        float phase;
        readonly Timer timer = new Timer { Interval = 40 };
        public WizardGuide()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            timer.Tick += (s, e) => { phase = (phase + 0.012f) % 1; Invalidate(); };
            VisibleChanged += (s, e) => timer.Enabled = Visible && !DesignMode;
        }
        internal Kind Mode { get { return mode; } }
        internal int Done { get { return done; } }
        public void Show(Kind k, string text, int n = 8, int finished = 0) { mode = k; caption = text; count = Math.Max(1, n); done = finished; Invalidate(); }
        protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = Rectangle.FromLTRB(Theme.Px(8), Theme.Px(6), Width - Theme.Px(8), Height - Theme.Px(24));
            TextRenderer.DrawText(g, caption, Theme.Small, new Rectangle(0, Height - Theme.Px(22), Width, Theme.Px(20)), Theme.Label, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (r.Width < 60 || r.Height < 40) return;
            float s = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * phase));   // 0 → 1 → 0，一来一回
            using (var steel = new SolidBrush(Color.FromArgb(0xDD, 0xE3, 0xEA)))
            using (var edge = new Pen(Theme.Axis, 1))
            using (var probe = new SolidBrush(Theme.Accent))
            using (var beam = new SolidBrush(Color.FromArgb(40, Theme.Orange)))
            {
                if (mode == Kind.Ring || mode == Kind.Line)
                {
                    float d = Math.Min(r.Width, r.Height) - Theme.Px(6), cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f;
                    if (mode == Kind.Ring) { g.FillEllipse(steel, cx - d / 2, cy - d / 2, d, d); g.DrawEllipse(edge, cx - d / 2, cy - d / 2, d, d); }
                    else { g.FillRectangle(steel, r.Left + Theme.Px(6), cy - d / 4, r.Width - Theme.Px(12), d / 2); g.DrawRectangle(edge, r.Left + Theme.Px(6), cy - d / 4, r.Width - Theme.Px(12), d / 2); }
                    for (int k = 0; k < count; k++)
                    {
                        double a = 2 * Math.PI * k / count - Math.PI / 2;
                        float px = mode == Kind.Ring ? cx + (float)Math.Cos(a) * d * 0.3f : r.Left + Theme.Px(24) + (r.Width - Theme.Px(48)) * (count == 1 ? 0.5f : k / (float)(count - 1));
                        float py = mode == Kind.Ring ? cy + (float)Math.Sin(a) * d * 0.3f : cy;
                        float rad = Theme.Px(k == done ? 7 : 5) + (k == done ? s * Theme.Px(2) : 0);
                        using (var b = new SolidBrush(k < done ? Theme.Green : k == done ? Theme.Accent : Theme.Line)) g.FillEllipse(b, px - rad, py - rad, 2 * rad, 2 * rad);
                        TextRenderer.DrawText(g, (k + 1).ToString(), Theme.Tick, new Rectangle((int)(px - rad), (int)(py - rad), (int)(2 * rad), (int)(2 * rad)), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    }
                    return;
                }
                // 侧视：试块 + 孔 + 探头
                var block = new RectangleF(r.Left + r.Width * 0.3f, r.Top + r.Height * 0.3f, r.Width * 0.4f, r.Height * 0.68f);
                g.FillRectangle(steel, block);
                g.DrawRectangle(edge, block.X, block.Y, block.Width, block.Height);
                float hx = block.Left + block.Width / 2, pw = Theme.Px(34), ph = Theme.Px(12);
                using (var hole = new SolidBrush(Theme.Panel)) g.FillRectangle(hole, hx - Theme.Px(3), block.Bottom - block.Height * 0.3f, Theme.Px(6), block.Height * 0.3f);
                float dx = mode == Kind.Center ? (s - 0.5f) * block.Width * 0.3f : 0, lift = mode == Kind.Remount ? (float)Math.Sin(Math.PI * Math.Min(1, phase * 2)) * r.Height * 0.2f : 0;
                if (lift < 1) g.FillPolygon(beam, new[] { new PointF(hx + dx - pw / 2, block.Top), new PointF(hx + dx + pw / 2, block.Top), new PointF(hx + Theme.Px(5), block.Bottom - block.Height * 0.3f), new PointF(hx - Theme.Px(5), block.Bottom - block.Height * 0.3f) });
                if (mode == Kind.Remount && phase > 0.2f && phase < 0.55f)
                    using (var drop = new SolidBrush(Color.FromArgb(160, Theme.Accent))) g.FillEllipse(drop, hx - Theme.Px(10), block.Top - Theme.Px(3), Theme.Px(20), Theme.Px(5));
                g.FillRectangle(probe, hx + dx - pw / 2, block.Top - ph - lift, pw, ph);
                if (mode == Kind.Center) Theme.Arrow(g, hx + dx + (s > 0.5f ? pw / 2 + Theme.Px(8) : -pw / 2 - Theme.Px(8)), block.Top - ph / 2, Theme.Accent, s <= 0.5f);
            }
        }
    }

    sealed class CalibWizard : Form
    {
        internal readonly CalibSession S = new CalibSession();
        internal readonly GrabClient Grab = new GrabClient();
        internal readonly WizardSteps Steps = new WizardSteps();
        internal readonly WizardScope Scope = new WizardScope();
        internal readonly WizardGuide Guide = new WizardGuide();
        internal readonly Panel[] Pages = new Panel[4];
        internal readonly Label Status = new Label { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted, TextAlign = ContentAlignment.MiddleLeft };
        internal readonly RButton Back = new RButton { Text = "上一步", FillColor = Theme.Fill, TextColor = Theme.Text }, Next = new RButton { Text = "下一步" };
        internal readonly RButton SaveButton = new RButton { Text = "保存标定档案 (.undtcal)…", FillColor = Theme.Fill, TextColor = Theme.Text, Visible = false };
        internal readonly RButton ApplyButton = new RButton { Text = "立即应用到当前仿真", Visible = false };
        // 灯（测试看状态）
        internal readonly Lamp LConn = new Lamp("未连接"), LTgc = new Lamp("TGC 已关"), LAvg = new Lamp("检波 / 平均已关"), LRaw = new Lamp("原始 RF"), LTx = new Lamp("CTFM 单阵元发射");
        internal readonly Lamp LLin = new Lamp("增益步进"), LTim = new Lamp("延迟窗对时"), LNoise = new Lamp("电子噪底"), LGhost = new Lamp("PRF 鬼波");
        internal readonly Lamp LClip = new Lamp("门内不削波"), LLevel = new Lamp("幅值 20–80 %"), LRemount = new Lamp("重耦合极差"), LArrive = new Lamp("到时差 < 1 %（提示）");
        // 第 1 步
        internal Segmented Source;                              // 0 直连 TPAC / 1 模拟 / 2 导入文件夹
        TextBox address, probeId, matName;
        Dropdown hardware;
        internal NumBox nEl, pitch, width, f0, bw, elev, first, cl, ct, rho, baseGain, noiseFrames;
        internal Segmented rate;
        // 第 2 步
        internal DataGridView Table;
        Dropdown preset;
        internal NumBox hiGain, loGain, holeFrames;
        Label mountLabel;
        // 第 3 步
        internal Segmented Batch;
        internal NumBox tgtT, tgtSide, tgtGain, bgN, bgFrames, roi0, roi1, bgGain;
        Label bwLabel, bgLabel;
        // 第 4 步
        Dropdown holdKind;
        internal NumBox holdDepth, holdDia, holdGain, holdFrames;
        Label holdLabel;
        internal AScanView Overlay = new AScanView { EmptyText = "留出盲测：仿真预测 vs 实测（求解后显示）" };
        readonly Label overlayCaption = new Label { Text = "留出盲测波形（各收发对按预测到时对齐相加）：实测 黑 · 仿真预测 橙", AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted };
        internal FlowLayoutPanel Report = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Panel };
        internal string CalPath;                                // 求解出来的 .undtcal.json
        internal Dictionary<string, object> Doc, Validation;
        // 采集状态
        readonly Timer live = new Timer { Interval = 300 };
        bool busy, previewing, connected, sceneDirty = true;   // busy：采集 / 求解动作在跑（这时不让关窗）；previewing：一帧预览在路上（不拦关窗）
        Dictionary<string, object> target;                      // 预览用的请求（增益、窗、门、mock 位置）
        int page, bwMount, bgPos, holdMount;
        readonly Dictionary<CalBlock, int> mounts = new Dictionary<CalBlock, int>();
        readonly Panel left = new Panel { BackColor = Theme.Panel }, right = new Panel { BackColor = Theme.Panel };
        readonly FlowLayoutPanel lamps = new FlowLayoutPanel { WrapContents = true, BackColor = Theme.Panel };
        readonly CircleButton close = new CircleButton();
        readonly Label title = new Label { Text = "实验标定向导", AutoSize = true, Font = Theme.Head, ForeColor = Theme.Text };
        readonly Action<string> apply;
        /// <summary>导入模式选文件：默认弹文件框；测试换成直接给路径。</summary>
        internal Func<string, string[]> PickFiles;
        /// <summary>模拟模式的真值（null = TpacGrab 的默认）：测试用它造不合格用例。</summary>
        internal Dictionary<string, object> MockTruth = null;

        bool Import { get { return Source.Selected == 2; } }
        int Mount(CalBlock b) { int m; return mounts.TryGetValue(b, out m) ? m : 0; }
        internal CalBlock Current { get { int k = Table.CurrentCell == null ? 0 : Table.CurrentCell.RowIndex; return k >= 0 && k < S.Blocks.Count ? S.Blocks[k] : null; } }

        public CalibWizard(Form owner, Action<string> apply)
        {
            this.apply = apply;
            Text = "实验标定向导";
            Font = Theme.Body;
            BackColor = Theme.Panel;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            Rectangle o = owner != null ? owner.Bounds : Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Max(Theme.Px(1040), o.Width * 85 / 100), Math.Max(Theme.Px(640), o.Height * 85 / 100));
            Location = new Point(o.Left + (o.Width - Width) / 2, o.Top + (o.Height - Height) / 2);
            S.Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "calib", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            PickFiles = what =>
            {
                using (var d = new OpenFileDialog { Filter = "FMC 单帧 (*.npy)|*.npy", Multiselect = true, Title = "选「" + what + "」的 .npy 文件（原地重复帧多选）" })
                    return d.ShowDialog(this) == DialogResult.OK ? d.FileNames : null;
            };
            Controls.AddRange(new Control[] { title, Steps, close, left, right, Status, Back, Next, SaveButton, ApplyButton });
            foreach (Control c in new Control[] { this, title }) c.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left && e.Y < Theme.Px(56)) Ios.Drag(this); };
            close.Click += (s, e) => Close();
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
            Steps.Picked += k => Go(k);
            Back.Click += (s, e) => Go(page - 1);
            Next.Click += (s, e) => Go(page + 1);
            SaveButton.Click += (s, e) => SaveAs();
            ApplyButton.Click += (s, e) => Apply();
            lamps.Controls.AddRange(new Control[] { LConn, LTgc, LAvg, LRaw, LTx, LLin, LTim, LNoise, LGhost, LClip, LLevel, LRemount, LArrive });
            right.Controls.AddRange(new Control[] { Scope, lamps, overlayCaption, Overlay, Report });
            Pages[0] = Page1(); Pages[1] = Page2(); Pages[2] = Page3(); Pages[3] = Page4();
            left.Controls.AddRange(Pages);
            left.Controls.Add(Guide);
            foreach (CalBlock b in Preset(0)) S.Blocks.Add(b);
            FillTable();
            live.Tick += async (s, e) => await Preview();
            Resize += (s, e) => Arrange();
            Go(0);
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Ios.RoundWindow(Handle); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); Arrange(); }   // 没显示前子控件的 Visible 都是 false，按钮排不了位
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var p = new Pen(Theme.Border)) { e.Graphics.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1); e.Graphics.DrawLine(p, 0, Theme.Px(56), Width, Theme.Px(56)); e.Graphics.DrawLine(p, 0, Height - Theme.Px(52), Width, Height - Theme.Px(52)); }
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 正在采的那一组采完再关：中途杀采集程序的话真机来不及关发射
            if (busy && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Say("正在采集 / 求解，等这一步做完再关", Theme.Orange); }
            base.OnFormClosing(e);
        }
        protected override void OnFormClosed(FormClosedEventArgs e) { live.Stop(); Grab.Dispose(); base.OnFormClosed(e); }

        // ---------------- 布局 ----------------

        void Arrange()
        {
            int pad = Theme.Px(16), top = Theme.Px(56), foot = Theme.Px(52), lw = (Width - 3 * pad) * 44 / 100, h = Height - top - foot - 2 * pad;
            title.Location = new Point(pad, (top - title.Height) / 2);
            close.Location = new Point(Width - pad - close.Width, (top - close.Height) / 2);
            Steps.Bounds = new Rectangle(title.Right + Theme.Px(28), (top - Steps.Height) / 2, close.Left - title.Right - Theme.Px(56), Steps.Height);
            left.Bounds = new Rectangle(pad, top + pad, lw, h);
            right.Bounds = new Rectangle(2 * pad + lw, top + pad, Width - 3 * pad - lw, h);
            int gh = page == 3 ? 0 : Math.Min(Theme.Px(170), h / 4);
            foreach (Panel p in Pages) p.Bounds = new Rectangle(0, 0, lw, h - gh);
            Guide.Bounds = new Rectangle(0, h - gh, lw, gh);
            Guide.Visible = gh > 0;
            if (page == 3)
            {
                overlayCaption.Location = Point.Empty;
                Overlay.Bounds = new Rectangle(0, Theme.Px(18), right.Width, Math.Min(Theme.Px(230), h * 2 / 5));
                Report.Bounds = new Rectangle(0, Overlay.Bottom + Theme.Px(8), right.Width, h - Overlay.Bottom - Theme.Px(8));
            }
            else
            {
                lamps.Bounds = new Rectangle(0, h - Theme.Px(52), right.Width, Theme.Px(52));
                Scope.Bounds = new Rectangle(0, 0, right.Width, lamps.Top - Theme.Px(6));
            }
            int by = Height - foot + (foot - Theme.CtlH) / 2, x = Width - pad;
            foreach (RButton b in new[] { Next, Back, ApplyButton, SaveButton })
            {
                b.Size = b.GetPreferredSize(Size.Empty);
                if (!b.Visible) continue;
                x -= b.Width;
                b.Location = new Point(x, by);
                x -= Theme.Px(8);
            }
            Status.Bounds = new Rectangle(pad, Height - foot, Math.Max(10, x - pad), foot);
        }

        internal void Go(int k)
        {
            if (k < 0 || k > 3) return;
            page = k;
            Steps.Current = k;
            for (int i = 0; i < 4; i++) Pages[i].Visible = i == k;
            Scope.Visible = lamps.Visible = k < 3;
            Overlay.Visible = Report.Visible = overlayCaption.Visible = k == 3;
            Lamp[] step1 = { LConn, LTgc, LAvg, LRaw, LTx, LLin, LTim, LNoise, LGhost }, step2 = { LClip, LLevel, LRemount, LArrive };
            foreach (Lamp l in step1) l.Visible = k == 0;
            foreach (Lamp l in step2) l.Visible = k == 1 || k == 2;
            Back.Visible = k > 0;
            Next.Visible = k < 3;
            SaveButton.Visible = ApplyButton.Visible = k == 3 && CalPath != null;
            target = null;
            Scope.Clear();
            Scope.Caption = k == 0 ? "体检回波：第 1 行试块的底面 / 台阶面" : "";
            if (k == 0) Guide.Show(WizardGuide.Kind.Center, "探头按在任一试块的强回波上不动");
            if (k == 1) ShowBlock();
            if (k == 2) ShowTarget();
            if (k == 3) holdLabel.Text = "已采 " + S.Count("hold") + " 次耦合";
            Arrange();
            Say(k == 0 ? "选采集源并连接，然后做 3 项体检" : k == 1 ? "逐块采集：高增益采孔，低增益采台阶面 / 底波，各重耦合 3 次" :
                k == 2 ? "目标件：同批沿用或独立标定（底波 + 母材多位置）" : "可选：采留出缺陷；然后开始求解", Theme.Muted);
        }

        void Say(string text, Color c) { Status.Text = text; Status.ForeColor = c; }

        // 一页：自上而下排行。Row：灰字名字 + 控件 + 单位
        static FlowLayoutPanel Flow() { return new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Panel, Padding = new Padding(0, 0, Theme.Px(6), 0) }; }
        static Control Head(string text) { return new Label { Text = text, AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(10), 0, Theme.Px(4)) }; }
        static Control Note(string text) { return new Label { Text = text, AutoSize = true, MaximumSize = new Size(Theme.Px(420), 0), Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(2)) }; }
        static Control Row(params object[] items)
        {
            var r = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, Theme.Px(1), 0, Theme.Px(1)), BackColor = Theme.Panel };
            foreach (object o in items)
            {
                Control c = o as Control ?? new Label { Text = (string)o, AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(5), Theme.Px(6), 0) };
                if (o is Control) c.Margin = new Padding(0, 0, Theme.Px(10), 0);
                r.Controls.Add(c);
            }
            return r;
        }
        static Control Box(TextBox b, int w) { return new Field(b) { Width = Theme.Px(w), Height = Theme.CtlH }; }
        NumBox Num(double v, double min, double max, bool integer = false) { return new NumBox(v) { Min = min, Max = max, Integer = integer }; }
        RButton Btn(string text, Func<Task> act, bool primary = true)
        {
            var b = new RButton { Text = text, FillColor = primary ? Theme.Accent : Theme.Fill, TextColor = primary ? Color.White : Theme.Text };
            b.Size = b.GetPreferredSize(Size.Empty);
            b.Click += async (s, e) => await Do(act);
            return b;
        }

        /// <summary>跑一个采集 / 求解动作：期间暂停预览；失败在状态条写红字（采集程序、Python 给的原因原样显示），不弹窗、不崩。</summary>
        internal async Task<bool> Do(Func<Task> act)
        {
            if (busy) return false;
            busy = true;
            foreach (NumBox n in AllNum()) n.Commit();
            try { await act(); return true; }
            // 和外部进程（采集程序、Python）打交道的边界：它们的任何失败——报错、响应格式不对、进程没了——都变成状态条上的一行红字，向导不崩
            catch (Exception e)
            { Say(e.Message.Split('\n')[0], Theme.Red); AppendError(e.Message); return false; }
            finally { busy = false; }
        }

        internal string LastError = "";
        internal bool Busy { get { return busy; } }
        void AppendError(string m) { LastError = m; }
        IEnumerable<NumBox> AllNum() { return new[] { nEl, pitch, width, f0, bw, elev, first, cl, ct, rho, baseGain, noiseFrames, hiGain, loGain, holeFrames, tgtT, tgtSide, tgtGain, bgN, bgFrames, roi0, roi1, bgGain, holdDepth, holdDia, holdGain, holdFrames }.Where(n => n != null); }

        // ---------------- 第 1 步：连接 + 系统体检 ----------------

        Panel Page1()
        {
            FlowLayoutPanel p = Flow();
            Source = new Segmented("直连 TPAC 仪器", "模拟 (mock)", "导入文件夹");
            address = new TextBox { Text = "192.168.1.11:5001" };
            hardware = new Dropdown(new[] { "OEMPAmini", "OEMPAmax", "OEMPA1", "OEMPA2" }, 0);
            probeId = new TextBox { Text = "probe" };
            nEl = Num(16, 1, 128, true); first = Num(0, 0, 127, true); pitch = Num(0.6, 0.05, 5); width = Num(0.5, 0.05, 5); f0 = Num(5, 0.2, 25); bw = Num(70, 10, 150); elev = Num(10, 0.5, 50);
            rate = new Segmented("50 MHz", "25 MHz");
            matName = new TextBox { Text = "steel" };
            cl = Num(5900, 1000, 12000); ct = Num(3230, 0, 8000); rho = Num(7850, 500, 25000);
            baseGain = Num(20, -20, 100); noiseFrames = Num(32, 2, 1000, true);
            p.Controls.AddRange(new[]
            {
                Head("采集源"), Row(Source),
                Row("地址", Box(address, 130), "型号", hardware),
                Head("探头（接触式纵波；之后全程锁定，只允许改增益和采集窗）"),
                Row("编号", Box(probeId, 100), "阵元数", Box(nEl, 40), "起始阵元", Box(first, 40)),
                Row("间距", Box(pitch, 44), "mm", "阵元宽", Box(width, 44), "mm", "阵元长", Box(elev, 44), "mm"),
                Row("中心频率", Box(f0, 44), "MHz", "带宽", Box(bw, 44), "%", "采样率", rate),
                Head("手册名义材料（声速只是初值，标定会给实测值）"),
                Row("名称", Box(matName, 90), "cL", Box(cl, 52), "cT", Box(ct, 52), "m/s", "ρ", Box(rho, 52)),
                Row(Btn("连接并锁定", Connect)),
                Head("体检（探头按在强回波上不动，共约 2 分钟）"),
                Row("① 增益线性：起始增益", Box(baseGain, 44), "dB", Btn("采 3 档（各差 6 dB）", CheckLinearity)),
                Row("② 延迟窗对时：采集窗起点差 10 µs", Btn("采 2 次", CheckTiming)),
                Row("③ 噪底：小信号增益档原地连采", Box(noiseFrames, 44), "帧", Btn("连采", CheckNoise), Btn("PRF 减半检查", CheckGhost, false)),
            });
            return Wrap(p);
        }

        static Panel Wrap(FlowLayoutPanel f) { var p = new Panel { BackColor = Theme.Panel }; f.Dock = DockStyle.Fill; p.Controls.Add(f); return p; }

        void ReadSetup()
        {
            S.Elements = (int)nEl.Value; S.FirstElement = (int)first.Value; S.Pitch = pitch.Value / 1e3; S.Width = width.Value / 1e3; S.F0 = f0.Value * 1e6; S.Bw = bw.Value / 100; S.Elevation = elev.Value / 1e3;
            S.ProbeId = probeId.Text.Trim().Length > 0 ? probeId.Text.Trim() : "probe";
            S.MaterialName = matName.Text.Trim().Length > 0 ? matName.Text.Trim() : "steel";
            S.Cl = cl.Value; S.Ct = ct.Value; S.Rho = rho.Value;
            S.Instrument = Source.Selected == 1 ? "TpacGrab mock" : "TPAC " + hardware.Item(hardware.Selected);
        }

        internal async Task Connect()
        {
            ReadSetup();
            connected = false;
            Directory.CreateDirectory(S.Dir);
            Grab.Start(Source.Selected == 1);
            if (Import)
            {
                LConn.Set(1, "导入文件夹（不连设备）");
                foreach (Lamp l in new[] { LTgc, LAvg, LRaw, LTx }) l.Set(2);   // 没法读回：由文件头和操作记录保证
                connected = true;
                Say("导入模式：每一步点采集时选对应的 .npy 文件；数据拷进 " + S.Dir, Theme.Muted);
                return;
            }
            sceneDirty = true;
            await SyncScene();
            var info = await Grab.Send("connect", new Dictionary<string, object> { { "address", address.Text.Trim() }, { "hardware", hardware.Item(hardware.Selected) } });
            await Grab.Send("configure", new Dictionary<string, object>
            {
                { "probe", new Dictionary<string, object> { { "n_el", S.Elements }, { "pitch", S.Pitch }, { "width", S.Width }, { "f0", S.F0 }, { "bw", S.Bw }, { "elevation", S.Elevation }, { "first_element", S.FirstElement } } },
                { "point_factor", rate.Selected + 1 },
            });
            var st = await Grab.Send("status");
            object ck = UndtJson.Get(st, "checks");
            Func<string, int> ok = k => UndtJson.Get(UndtJson.Get(ck, k), "ok") is bool && (bool)UndtJson.Get(UndtJson.Get(ck, k), "ok") ? 1 : 3;
            LConn.Set(1, (Grab.Mock ? "模拟设备" : UndtJson.Str(info, "hardware") + " " + UndtJson.Str(info, "serial")) + " 已连接");
            LTgc.Set(ok("tgc_off")); LAvg.Set(ok("averaging_off")); LRaw.Set(ok("raw_rf")); LTx.Set(ok("ctfm_tx1"));
            connected = true;
            foreach (Control c in new Control[] { address, hardware, probeId, nEl, first, pitch, width, f0, bw, elev, rate }) c.Enabled = false;   // 锁死非增益参数
            await Aim(S.Blocks[0], S.Blocks[0].Height, baseGain.Value);
            live.Start();
            Say("已连接并锁定探头、采样率、CTFM 单阵元发射；只允许改增益和采集窗", Theme.Green);
        }

        /// <summary>模拟模式：把试块表和目标件告诉采集程序（mock 的「真机」就有这些试块）；真值材料故意和手册值差一点。</summary>
        async Task SyncScene()
        {
            if (!Grab.Mock || !sceneDirty) return;
            Func<double, double, double, double, Dictionary<string, object>> mat = (c, a, eta, k) => new Dictionary<string, object>
                { { "rho", S.Rho }, { "cl", c }, { "ct", S.Ct * k }, { "att_l", a }, { "att_t", 0.0 }, { "f_ref", S.F0 }, { "att_n", 2.0 }, { "eta", eta } };
            Func<CalBlock, object> hole = b => b.Kind == "sdh"
                ? new Dictionary<string, object> { { "kind", "sdh" }, { "x_m", 0.0 }, { "z_m", b.Depth / 1e3 }, { "radius_m", b.Dia / 2e3 } }
                : new Dictionary<string, object> { { "kind", "fbh" }, { "x_m", 0.0 }, { "z_m", b.Depth / 1e3 }, { "diameter_m", b.Dia / 1e3 } };
            var sp = new Dictionary<string, object>();
            foreach (CalBlock b in S.Blocks)
            {
                var fl = new List<object>();
                if (b.Kind != "plane") fl.Add(hole(b));
                if (b.Step > 0) fl.Add(new Dictionary<string, object> { { "kind", "fbh" }, { "x_m", 0.0 }, { "z_m", b.Step / 1e3 }, { "diameter_m", 0.015 } });
                sp[b.Id] = new Dictionary<string, object> { { "material", "ref" }, { "thickness_m", b.Height / 1e3 }, { "backwall", b.Backwall }, { "sidewall_e_m", b.Side > 0 ? (object)(b.Side / 1e3) : null }, { "flaws", fl } };
            }
            sp["target"] = new Dictionary<string, object> { { "material", S.SameBatch ? "ref" : "target" }, { "thickness_m", S.TargetT / 1e3 }, { "backwall", true }, { "sidewall_e_m", S.TargetSide > 0 ? (object)(S.TargetSide / 1e3) : null }, { "flaws", new List<object> { hole(S.Holdout) } } };
            await Grab.Send("scene", new Dictionary<string, object>
            {
                { "truth", MockTruth ?? new Dictionary<string, object> { { "f0_scale", 0.93 }, { "bw", 0.6 }, { "delay_s", 3e-7 }, { "ripple", 0.2 }, { "counts_per_unit", 3e6 }, { "noise_input_rms", 0.03 }, { "adc_noise_rms", 0.4 }, { "coupling_sd_db", 0.3 }, { "seed", 1 } } },
                { "materials", new Dictionary<string, object> { { "ref", mat(S.Cl * 0.997, 0.02, 0.02, 0.997) }, { "target", mat(S.Cl * 0.99, 0.03, 0.04, 0.99) } } },
                { "specimens", sp },
            });
            sceneDirty = false;
        }

        static Dictionary<string, object> Place(string specimen, double xMm = 0, double yMm = 0, int mount = 0)
        {
            return new Dictionary<string, object> { { "specimen", specimen }, { "x_m", xMm / 1e3 }, { "y_m", yMm / 1e3 }, { "mount", mount } };
        }

        /// <summary>按要看的深度范围算延迟窗（设备最大点数由采集程序给），装不下就报出来（换 25 MHz 或缩小范围）。</summary>
        async Task<double[]> Window(double zFromMm, double zToMm, double marginS = 6e-6)
        {
            double a = Math.Max(0, S.Time(zFromMm) - marginS), b = S.Time(zToMm) + marginS;
            if (Import) return new[] { a, b - a };
            var w = await Grab.Send("window", new Dictionary<string, object> { { "t_s", new[] { a, b } }, { "margin_s", 0.0 } });
            if (!(bool)w["fits"]) throw new InvalidOperationException("深度 " + Theme.Num(zFromMm, "0.#") + "–" + Theme.Num(zToMm, "0.#") + " mm 的回波一个采集窗装不下（设备最多 " + UndtJson.Num(w, "points").ToString("0") + " 点）：" +
                (UndtJson.Get(w, "suggest_point_factor") != null ? "把采样率换成 25 MHz" : "缩小深度范围，分两次采"));
            return new[] { UndtJson.Num(w, "start_s"), UndtJson.Num(w, "range_s") };
        }

        /// <summary>把预览对准一块试块上某个深度的回波：算窗，预览一帧，在预测到时 ±3 %（至少 ±1 µs）里找峰，门 = 峰前 1.5 µs 到峰后 2.5 µs（不越过护栏线）。</summary>
        async Task Aim(CalBlock b, double depthMm, double gain, string specimen = null, double zTo = double.NaN, double sideMm = double.NaN, int mount = 0)
        {
            if (Import) { target = null; return; }
            await SyncScene();
            double[] w = await Window(depthMm, double.IsNaN(zTo) ? depthMm : zTo);
            target = new Dictionary<string, object> { { "gain_analog_db", gain }, { "start_s", w[0] }, { "range_s", w[1] }, { "mock", Place(specimen ?? b.Id, 0, 0, mount) } };
            var r = await Grab.Send("preview", target);
            int[] a = UndtJson.Arr(r, "ascan").Select(v => Convert.ToInt32(v)).ToArray();
            double t0 = UndtJson.Num(r, "t0_s"), dt = UndtJson.Num(r, "dt_s"), tp = S.Time(depthMm), tol = Math.Max(1e-6, 0.03 * tp);
            int k0 = Math.Max(0, (int)((tp - tol - t0) / dt)), k1 = Math.Min(a.Length - 1, (int)((tp + tol - t0) / dt)), km = k0;
            for (int k = k0; k <= k1; k++) if (Math.Abs(a[k]) > Math.Abs(a[km])) km = k;
            double te = t0 + km * dt, side = S.SideDelay(depthMm, double.IsNaN(sideMm) ? (b == null ? 0 : b.Side) : sideMm);
            target["gate_s"] = new[] { te - 1.5e-6, te + Math.Min(2.5e-6, Math.Max(0.4e-6, side - 0.3e-6)) };
            target["_te"] = te; target["_tp"] = tp;
            Scope.GateFrom = te - 1.5e-6; Scope.GateTo = ((double[])target["gate_s"])[1];
            Scope.Guard = double.IsInfinity(side) ? double.NaN : te - 0.3e-6 + side;   // 回波起跳约在包络峰前 0.3 µs
            Show(r);
        }

        /// <summary>导入模式没有预览可找峰：门按名义声速的预测到时定，前后各放 3 %（手册声速的误差）再留 1.5 / 2.5 µs，不越过护栏线。</summary>
        double[] NominalGate(double depthMm, double sideMm)
        {
            double tp = S.Time(depthMm), side = S.SideDelay(depthMm, sideMm);
            return new[] { 0.97 * tp - 1.5e-6, tp + Math.Min(0.03 * tp + 2.5e-6, Math.Max(0.4e-6, side - 0.3e-6)) };
        }

        void Show(Dictionary<string, object> r)
        {
            Scope.Set(UndtJson.Arr(r, "ascan").Select(v => Convert.ToInt32(v)).ToArray(), UndtJson.Num(r, "t0_s"), UndtJson.Num(r, "dt_s"), UndtJson.Num(r, "full_scale"));
            object m = UndtJson.Get(r, "metrics") ?? r;
            double clip = UndtJson.Num(m, "clip_gate", 0), peak = UndtJson.Num(m, "peak_gate", 0), fs = UndtJson.Num(r, "full_scale", 8192);
            LClip.Set(clip > 0 ? 3 : 1, clip > 0 ? "门内削波" : "门内不削波");               // 只看门内：门外后方的台阶面 / 底波削波是正常的
            LLevel.Set(peak >= 0.2 * fs && peak <= 0.8 * fs ? 1 : 2, "幅值 " + Theme.Num(100 * peak / fs, "0") + " %（20–80 % 合适）");
            if (target != null && target.ContainsKey("_te"))
            {
                double te = (double)target["_te"], tp = (double)target["_tp"];
                LArrive.Set(Math.Abs(te / tp - 1) < 0.01 ? 1 : 2, "到时差 " + Theme.Num(100 * (te / tp - 1), "+0.0;-0.0") + " %（提示）");
            }
        }

        async Task Preview()
        {
            if (busy || previewing || !connected || Import || target == null || !Visible) return;
            previewing = true;
            try
            {
                var r = await Grab.Send("preview", Request());
                if (!busy && !IsDisposed) Show(r);      // 等预览的工夫开始了一个采集动作：这帧旧的不画
            }
            catch (Exception e) { live.Stop(); if (!IsDisposed) Say(e.Message.Split('\n')[0], Theme.Red); }   // 预览断了就停（同上：外部进程的边界）；窗已经关了就不写
            finally { previewing = false; }
        }

        /// <summary>采一组（直连 / 模拟：grab；导入：选文件 → import），登记到数据集。同一个适配器：两条路回同样的记录和门内指标。</summary>
        async Task<Dictionary<string, object>> Acquire(CalAcq a, int frames, string specimen, string material, string what, Dictionary<string, object> over = null, bool rejectClip = true)
        {
            if (!connected) throw new InvalidOperationException("先在第 ① 步连接（或选导入文件夹）");
            Dictionary<string, object> r;
            if (Import)
            {
                string[] files = PickFiles(what);
                if (files == null || files.Length == 0) throw new InvalidOperationException("没有选文件：" + what);
                var q = new Dictionary<string, object> { { "files", files }, { "dir", S.Dir }, { "name", a.Group }, { "gain_analog_db", a.Gain } };
                if (a.Gate != null) q["gate_s"] = a.Gate;
                r = await Grab.Send("import", q);
                a.Gain = UndtJson.Num(r, "gain_analog_db") + UndtJson.Num(r, "gain_digital_db", 0);
            }
            else
            {
                if (target == null) throw new InvalidOperationException("还没有对准回波");
                var q = Request();
                q["gain_analog_db"] = a.Gain; q["frames"] = frames; q["dir"] = S.Dir; q["name"] = a.Group;
                if (over != null) foreach (var kv in over) q[kv.Key] = kv.Value;
                a.Gate = q.ContainsKey("gate_s") ? (double[])q["gate_s"] : null;
                r = await Grab.Send("grab", q);
            }
            if (rejectClip && UndtJson.Num(UndtJson.Get(r, "metrics"), "clip_gate", 0) > 0) { Show(r); throw new InvalidOperationException(what + "：门内削波了，降增益重采（这次没有存进数据集）"); }
            S.Add(r, a, specimen, material);
            Show(r);
            return r;
        }

        internal async Task CheckLinearity()
        {
            CalBlock b = S.Blocks[0];
            double g = baseGain.Value;
            await Aim(b, b.Height, g);
            if (!Import) baseGain.Value = g = await FitGain(0.6) - 12;   // 最高一档（+12 dB）落在满刻度 60 %：三档都不削波
            var peaks = new List<double>();
            for (int k = 0; k < 3; k++)
            {
                var r = await Acquire(new CalAcq { Group = "lin-" + k, Purpose = "lin", Block = b, Gain = g + 6 * k, Mount = 0, Position = 0, Gate = Import ? NominalGate(b.Height, 0) : (double[])target["gate_s"] }, 1, b.Id, CalibSession.RefMat, "增益线性 第 " + (k + 1) + " 档");
                peaks.Add(UndtJson.Num(UndtJson.Get(r, "metrics"), "peak_gate"));
            }
            double d1 = 20 * Math.Log10(peaks[1] / peaks[0]), d2 = 20 * Math.Log10(peaks[2] / peaks[1]);
            bool ok = Math.Abs(d1 - 6) <= 0.5 && Math.Abs(d2 - 6) <= 0.5;
            LLin.Set(ok ? 1 : 3, "增益步进 " + Theme.Num(d1, "0.0") + " / " + Theme.Num(d2, "0.0") + " dB");
            Say(ok ? "增益线性合格（6.0 ± 0.5 dB）" : "增益步进偏出 6.0 ± 0.5 dB：跨增益档的幅值不能直接比，查仪器增益设置", ok ? Theme.Green : Theme.Red);
        }

        internal async Task CheckTiming()
        {
            CalBlock b = S.Blocks[0];
            if (Import)
            {
                foreach (string k in new[] { "a", "b" }) await Acquire(new CalAcq { Group = "tim-" + k, Purpose = "tim", Block = b, Gain = baseGain.Value, Gate = NominalGate(b.Height, 0) }, 1, b.Id, CalibSession.RefMat, "延迟窗对时 窗 " + k);
                LTim.Set(2, "延迟窗对时（求解时核对）");
                return;
            }
            await Aim(b, b.Height, baseGain.Value);
            baseGain.Value = await FitGain(0.5);
            double[] gate = (double[])target["gate_s"];
            double fsHz = 50e6 / (rate.Selected + 1), s0 = Math.Max(0, Math.Floor((gate[0] - 14e-6) * fsHz) / fsHz), shift = Math.Min(10e-6, Math.Floor((gate[0] - 1e-6 - s0) * fsHz) / fsHz);
            if (shift < 2e-6) throw new InvalidOperationException("体检回波太浅（" + Theme.Num(gate[0] * 1e6, "0.#") + " µs），起点没法错开：把第 1 行换成更高的试块");
            var at = new List<double>();
            for (int k = 0; k < 2; k++)
            {
                double start = s0 + k * shift, range = gate[1] + 4e-6 - start;
                var r = await Acquire(new CalAcq { Group = k == 0 ? "tim-a" : "tim-b", Purpose = "tim", Block = b, Gain = baseGain.Value }, 1, b.Id, CalibSession.RefMat, "延迟窗对时",
                    new Dictionary<string, object> { { "start_s", start }, { "range_s", range } });
                int[] a = UndtJson.Arr(r, "ascan").Select(v => Convert.ToInt32(v)).ToArray();
                double t0 = UndtJson.Num(r, "t0_s"), dt = UndtJson.Num(r, "dt_s");
                int km = Math.Max(0, (int)((gate[0] - t0) / dt));
                for (int i = km; i < a.Length && t0 + i * dt <= gate[1]; i++) if (Math.Abs(a[i]) > Math.Abs(a[km])) km = i;
                at.Add(t0 + km * dt);
            }
            double off = (at[1] - at[0]) * fsHz;
            LTim.Set(Math.Abs(off) <= 1 ? 1 : 3, "延迟窗对时 " + Theme.Num(off, "+0.0;-0.0;0") + " 采样");
            Say(Math.Abs(off) <= 1 ? "两个采集窗起点（差 " + Theme.Num(shift * 1e6, "0.#") + " µs）的绝对时间一致" : "两个窗起点的绝对时间差 " + Theme.Num(off, "0.0") + " 采样：声速、零点都不可信，先查采集窗起点的设置", Math.Abs(off) <= 1 ? Theme.Green : Theme.Red);
        }

        internal async Task CheckNoise()
        {
            CalBlock b = S.Blocks[0];
            double g = hiGain.Value;
            await Aim(b, b.Kind == "plane" ? b.Height : b.Depth, g);
            // 噪底用帧间差分，回波削不削波都不影响（削波的样点不算）：门放在窗开头的安静段，免得「门内削波」把它拒了
            double[] quiet = Import ? null : new[] { (double)target["start_s"], (double)target["start_s"] + 2e-6 };
            var r = await Acquire(new CalAcq { Group = "noise-hi", Purpose = "noise", Block = b, Gain = g, Gate = quiet }, Math.Max(2, (int)noiseFrames.Value), b.Id, CalibSession.RefMat, "噪底（原地连采）",
                quiet == null ? null : new Dictionary<string, object> { { "gate_s", quiet } }, false);   // 帧间差分不怕削波：这一组不按削波拒收
            if (S.Acqs.Last().Gate == null) S.Acqs.Last().Gate = new[] { UndtJson.Num(r, "t0_s"), UndtJson.Num(r, "t0_s") + 2e-6 };   // 导入模式：门取文件窗的开头
            double n = UndtJson.Num(UndtJson.Get(r, "metrics"), "noise_rms");
            LNoise.Set(double.IsNaN(n) ? 3 : 1, "σ_n " + Theme.Num(n, "0.0#") + " 计数 @ " + Theme.Num(g, "0.#") + " dB");
            Say("电子噪底（" + (int)noiseFrames.Value + " 帧帧间差分）：" + Theme.Num(n, "0.0#") + " 计数", Theme.Green);
        }

        internal async Task CheckGhost()
        {
            if (Import) { LGhost.Set(2, "PRF 鬼波（导入模式不查）"); return; }
            if (target == null) await Aim(S.Blocks[0], S.Blocks[0].Height, baseGain.Value);
            var q = Request();
            int[] a = UndtJson.Arr(await Grab.Send("preview", q), "ascan").Select(v => Convert.ToInt32(v)).ToArray();
            q["prf_scale"] = 0.5;
            int[] h = UndtJson.Arr(await Grab.Send("preview", q), "ascan").Select(v => Convert.ToInt32(v)).ToArray();
            double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++) { sab += (double)a[i] * h[i]; saa += (double)a[i] * a[i]; sbb += (double)h[i] * h[i]; }
            double c = sab / Math.Sqrt(Math.Max(saa * sbb, 1e-300));
            LGhost.Set(c > 0.95 ? 1 : 3, c > 0.95 ? "PRF 减半无移动回波" : "PRF 减半后回波变了");
            Say(c > 0.95 ? "PRF 减半前后波形一致（相关 " + Theme.Num(c, "0.000") + "）：没有上一个周期的鬼波" : "PRF 减半后波形变了（相关 " + Theme.Num(c, "0.00") + "）：有鬼波，降低重复频率", c > 0.95 ? Theme.Green : Theme.Red);
        }

        // ---------------- 第 2 步：参考试块 ----------------

        static List<CalBlock> Preset(int k)
        {
            if (k == 1) return new[] { 10.0, 20, 40 }.Select(z => new CalBlock { Id = "孔" + z, Kind = "sdh", Depth = z, Dia = 2, Height = 50, Side = 0, Step = 0 }).ToList();   // 多孔标准块：一块上不同深度的横通孔
            if (k == 2) return new[] { 20.0, 40, 60, 80 }.Select(t => new CalBlock { Id = "台阶" + t, Kind = "plane", Depth = t, Dia = 0, Height = t, Side = 0, Step = 0 }).ToList();   // 阶梯厚度块：只有底面
            return new[] { 25.0, 50, 75 }.Select(z => new CalBlock { Id = "块" + z, Kind = "fbh", Depth = z, Dia = 3, Height = z + 20, Side = 25, Step = z + 15 }).ToList();   // 独立圆柱平底孔块组：孔后 15 mm 台阶面
        }

        Panel Page2()
        {
            FlowLayoutPanel p = Flow();
            preset = new Dropdown(new[] { "独立圆柱平底孔块组", "多孔标准块", "阶梯厚度块" }, 0);
            Table = new DataGridView
            {
                AllowUserToAddRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false, BackgroundColor = Theme.Panel, BorderStyle = BorderStyle.FixedSingle, GridColor = Theme.Border,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, Font = Theme.Body, EnableHeadersVisualStyles = false, Size = new Size(Theme.Px(438), Theme.Px(132)), ScrollBars = ScrollBars.Vertical,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing, ColumnHeadersHeight = Theme.Px(24), Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(4)),
            };
            Table.ColumnHeadersDefaultCellStyle.BackColor = Theme.Back; Table.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Muted; Table.ColumnHeadersDefaultCellStyle.Font = Theme.Small;
            Table.RowTemplate.Height = Theme.Px(22);
            Table.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "名称", Width = Theme.Px(64) });
            Table.Columns.Add(new DataGridViewComboBoxColumn { HeaderText = "类型", Width = Theme.Px(62), DataSource = new[] { "fbh", "sdh", "plane" }, FlatStyle = FlatStyle.Flat });
            foreach (string h in new[] { "孔深 B", "孔径 Φ", "高度 C", "侧壁距 e", "台阶深" }) Table.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = h, Width = Theme.Px(54) });
            Table.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "底波", Width = Theme.Px(36) });
            Table.CellEndEdit += (s, e) => { ReadTable(); if (page == 1) ShowBlock(); };
            Table.CurrentCellDirtyStateChanged += (s, e) => { if (Table.IsCurrentCellDirty && !(Table.CurrentCell is DataGridViewTextBoxCell)) Table.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            Table.SelectionChanged += (s, e) => { if (page == 1) ShowBlock(); };
            Table.DataError += (s, e) => e.ThrowException = false;
            hiGain = Num(40, -20, 100); loGain = Num(10, -20, 100); holeFrames = Num(4, 1, 1000, true);
            mountLabel = new Label { AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(5), Theme.Px(10), 0) };
            p.Controls.AddRange(new[]
            {
                Head("试块清单（mm；现场有几块填几行，第 1 个有孔的行是参考孔）"),
                Row("预设", preset, Btn("填入", () => { S.Blocks.Clear(); S.Blocks.AddRange(Preset(preset.Selected)); mounts.Clear(); FillTable(); return Task.CompletedTask; }, false),
                    Btn("＋ 加一行", () => { S.Blocks.Add(new CalBlock { Id = "块" + (S.Blocks.Count + 1) }); FillTable(); return Task.CompletedTask; }, false),
                    Btn("－ 删这行", () => { if (S.Blocks.Count > 1 && Current != null) { S.Blocks.Remove(Current); FillTable(); } return Task.CompletedTask; }, false)),
                Table,
                Note("侧壁距 e：声轴到最近侧壁的距离（圆柱块 = 外径的一半），用来画最早侧壁波护栏线；0 = 很宽。台阶深：孔后台阶面的深度，0 = 没有。"),
                Head("采集当前选中的这一行（探头对中、找到最大回波）"),
                Row("高增益", Box(hiGain, 44), "dB", Btn("自动增益", AutoGain, false), "原地帧数", Box(holeFrames, 40), Btn("采孔（高增益）", GrabHole)),
                Row("低增益", Box(loGain, 44), "dB", Btn("采台阶面 / 底波（低增益）", GrabPlane)),
                Row(mountLabel),
                Row(Btn("抬起重涂耦合剂 → 下一次耦合", NextMount, false)),
            });
            return Wrap(p);
        }

        void FillTable()
        {
            Table.Rows.Clear();
            foreach (CalBlock b in S.Blocks) Table.Rows.Add(b.Id, b.Kind, b.Depth, b.Dia, b.Height, b.Side, b.Step, b.Backwall);
            sceneDirty = true;
        }

        void ReadTable()
        {
            for (int k = 0; k < Table.Rows.Count && k < S.Blocks.Count; k++)
            {
                DataGridViewCellCollection c = Table.Rows[k].Cells;
                CalBlock b = S.Blocks[k];
                Func<int, double, double> num = (i, old) => { double v; return double.TryParse(Convert.ToString(c[i].Value), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) && v >= 0 ? v : old; };
                string id = Convert.ToString(c[0].Value).Trim();
                if (id.Length > 0 && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !S.Blocks.Any(o => o != b && o.Id == id)) b.Id = id;
                b.Kind = Convert.ToString(c[1].Value);
                b.Depth = num(2, b.Depth); b.Dia = num(3, b.Dia); b.Height = Math.Max(num(4, b.Height), b.Depth); b.Side = num(5, b.Side); b.Step = num(6, b.Step);
                b.Backwall = c[7].Value is bool && (bool)c[7].Value;
            }
            sceneDirty = true;
        }

        async void ShowBlock()
        {
            CalBlock b = Current;
            if (b == null) return;
            int m = Mount(b);
            mountLabel.Text = b.Id + "：第 " + (m + 1) + " 次耦合（建议 3 次）· 已采孔 " + S.Count("hole", b) + "、台阶面 / 底波 " + S.Count("plane", b);
            Guide.Show(m > 0 && S.Acqs.All(q => q.Block != b || q.Mount != m) ? WizardGuide.Kind.Remount : WizardGuide.Kind.Center,
                m > 0 && S.Acqs.All(q => q.Block != b || q.Mount != m) ? "抬起探头，重新涂耦合剂，再放回 " + b.Id + " 正中" : "探头放在 " + b.Id + " 正中，微调找最大回波");
            Scope.Caption = b.Id + (b.Kind == "plane" ? " 底面 " + Theme.Num(b.Height, "0.#") + " mm" : (b.Kind == "sdh" ? " 横通孔 Φ" : " 平底孔 Φ") + Theme.Num(b.Dia, "0.#") + " 深 " + Theme.Num(b.Depth, "0.#") + " mm");
            var peaks = S.Acqs.Where(q => q.Block == b && q.Purpose == (b.Kind == "plane" ? "plane" : "hole") && q.Peak > 0).Select(q => 20 * Math.Log10(q.Peak) - q.Gain).ToList();
            if (peaks.Count >= 2) LRemount.Set(peaks.Max() - peaks.Min() <= 2 ? 1 : 2, "重耦合极差 " + Theme.Num(peaks.Max() - peaks.Min(), "0.0") + " dB"); else LRemount.Set(0, "重耦合极差");
            if (connected && !Import && !busy) await Do(() => Aim(b, b.Kind == "plane" ? b.Height : b.Depth, b.Kind == "plane" ? loGain.Value : hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, m));
        }

        Dictionary<string, object> Request() { return target.Where(kv => !kv.Key.StartsWith("_")).ToDictionary(kv => kv.Key, kv => kv.Value); }

        /// <summary>找一个让门内峰值落在满刻度 frac 的增益（整 dB）：预览一帧按峰值折算；这一帧门内削波时峰值不可信，先降 20 dB 再看。</summary>
        async Task<double> FitGain(double frac)
        {
            double g = (double)target["gain_analog_db"];
            for (int k = 0; k < 6; k++)
            {
                target["gain_analog_db"] = g;
                var r = await Grab.Send("preview", Request());
                if (UndtJson.Num(r, "clip_gate", 0) > 0) { g -= 20; continue; }
                g = Math.Round(Math.Max(-20, Math.Min(80, g + 20 * Math.Log10(frac * UndtJson.Num(r, "full_scale") / Math.Max(1, UndtJson.Num(r, "peak_gate"))))));
                break;
            }
            target["gain_analog_db"] = g;
            Show(await Grab.Send("preview", Request()));
            return g;
        }

        /// <summary>自动增益：对准当前这一步要采的回波，让门内峰值落在满刻度的 50 %。</summary>
        internal async Task AutoGain()
        {
            if (Import) return;
            if (page == 1)
            {
                CalBlock b = Current;
                if (b == null || b.Kind == "plane") return;
                await Aim(b, b.Depth, hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, Mount(b));
                hiGain.Value = await FitGain(0.5);
            }
            else if (page == 2) { ReadTarget(); await AimBackground(S.Count("bg")); bgGain.Value = await FitGain(0.5); }
            else if (page == 3) { ReadTarget(); await Aim(null, S.Holdout.Depth, holdGain.Value, "target", S.TargetT, S.TargetSide, 200 + S.Count("hold")); holdGain.Value = await FitGain(0.5); }
        }

        internal async Task GrabHole()
        {
            CalBlock b = Current;
            if (b == null || b.Kind == "plane") throw new InvalidOperationException("这一行没有孔（只有底面）：用「采台阶面 / 底波」");
            int m = Mount(b);
            await Aim(b, b.Depth, hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, m);
            await Acquire(new CalAcq { Group = b.Id + "-hole-m" + m, Purpose = "hole", Block = b, Mount = m, Gain = hiGain.Value, Gate = NominalGate(b.Depth, b.Side) }, m == 0 ? (int)holeFrames.Value : 1, b.Id, CalibSession.RefMat, b.Id + " 孔（高增益）");
            if (b == S.Blocks.FirstOrDefault(o => o.Kind != "plane") && m == 0) S.RefGainDb = S.Acqs.Last().Gain;
            ShowBlock();
            Say(b.Id + " 的孔已采（第 " + (m + 1) + " 次耦合）", Theme.Green);
        }

        internal async Task GrabPlane()
        {
            CalBlock b = Current;
            if (b == null || !(b.Step > 0 || b.Backwall)) throw new InvalidOperationException("这一行既没有台阶面也没有完整底面");
            int m = Mount(b);
            double z = b.Step > 0 ? b.Step : b.Height;
            await Aim(b, z, loGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, m);
            await Acquire(new CalAcq { Group = b.Id + "-plane-m" + m, Purpose = "plane", Block = b, Mount = m, Gain = loGain.Value, Gate = NominalGate(z, b.Side) }, 1, b.Id, CalibSession.RefMat, b.Id + " 台阶面 / 底波（低增益）");
            ShowBlock();
            Say(b.Id + " 的台阶面 / 底波已采（第 " + (m + 1) + " 次耦合）", Theme.Green);
        }

        internal Task NextMount()
        {
            CalBlock b = Current;
            if (b != null) { mounts[b] = Mount(b) + 1; ShowBlock(); }
            return Task.CompletedTask;
        }

        // ---------------- 第 3 步：目标件材料 ----------------

        Panel Page3()
        {
            FlowLayoutPanel p = Flow();
            Batch = new Segmented("与参考块同批材料", "不同批 / 不确定（独立标定目标件）");
            Batch.Changed += k => { S.SameBatch = k == 0; sceneDirty = true; if (S.SameBatch) foreach (CalAcq a in S.Acqs.Where(q => q.Purpose == "tgt-bw").ToList()) S.Remove(a.Group); ShowTarget(); };
            tgtT = Num(120, 1, 2000); tgtSide = Num(40, 0, 2000); tgtGain = Num(10, -20, 100);
            bgN = Num(8, 1, 64, true); bgFrames = Num(32, 2, 1000, true); roi0 = Num(40, 1, 2000); roi1 = Num(80, 2, 2000); bgGain = Num(40, -20, 100);
            bwLabel = new Label { AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(5), 0, 0) };
            bgLabel = new Label { AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(5), 0, 0) };
            p.Controls.AddRange(new[]
            {
                Head("目标件和参考试块是不是同一批材料"), Row(Batch),
                Row("厚度 T", Box(tgtT, 52), "mm", "声轴到侧壁 e", Box(tgtSide, 52), "mm（0 = 很宽）"),
                Head("A  底波 → 目标件的声速与衰减（不同批时采；居中、低增益、重耦合 3 次）"),
                Row("低增益", Box(tgtGain, 44), "dB", Btn("采底波", GrabTargetBackwall), bwLabel),
                Note("门自动卡在底波起跳后 2.5 µs 以内（之后是底面边缘波和侧壁转换波，不建模）。"),
                Head("B  母材多位置 → 晶粒散斑 η_eff（无缺陷的干净母材，每处原地连采）"),
                Row("位置数", Box(bgN, 40), "每处帧数", Box(bgFrames, 44), "背景框深度", Box(roi0, 48), "–", Box(roi1, 48), "mm"),
                Row("高增益", Box(bgGain, 44), "dB", Btn("自动增益", AutoGain, false), Btn("采这一处", GrabBackground), bgLabel),
                Note("圆柱件：探头放在半径 25–30 mm 的中圈上每隔一格的位置；平板件：横向平移。背景框要避开底面和已知缺陷。"),
            });
            return Wrap(p);
        }

        void ReadTarget()
        {
            S.TargetT = tgtT.Value; S.TargetSide = tgtSide.Value; S.RoiZ0 = Math.Min(roi0.Value, roi1.Value); S.RoiZ1 = Math.Max(roi0.Value, roi1.Value);
            S.Holdout.Kind = holdKind.Selected == 1 ? "sdh" : "fbh"; S.Holdout.Depth = holdDepth.Value; S.Holdout.Dia = holdDia.Value;
            sceneDirty = true;
        }

        void ShowTarget()
        {
            bwMount = S.Count("tgt-bw"); bgPos = S.Count("bg");
            bwLabel.Text = S.SameBatch ? "同批：沿用参考块的声速和衰减，不用采" : "已采 " + bwMount + " / 3 次耦合";
            bgLabel.Text = "已采 " + bgPos + " / " + (int)bgN.Value + " 处";
            Guide.Show(S.TargetSide > 0 ? WizardGuide.Kind.Ring : WizardGuide.Kind.Line, bgPos >= (int)bgN.Value ? "母材位置都采完了" : "第 " + (bgPos + 1) + " 处：无缺陷母材，探头不动连采", (int)bgN.Value, bgPos);
            Scope.Caption = "目标件 T = " + Theme.Num(tgtT.Value, "0.#") + " mm";
        }

        internal async Task GrabTargetBackwall()
        {
            if (S.SameBatch) throw new InvalidOperationException("选了同批材料：不用采目标件底波（切到「不同批」再采）");
            ReadTarget();
            int m = S.Count("tgt-bw");
            await Aim(null, S.TargetT, tgtGain.Value, "target", double.NaN, 0, m);
            await Acquire(new CalAcq { Group = "tgt-bw-m" + m, Purpose = "tgt-bw", Mount = m, Gain = tgtGain.Value, Gate = NominalGate(S.TargetT, 0) }, 1, "target", CalibSession.TargetMat, "目标件底波（低增益）");
            ShowTarget();
            Say("目标件底波已采（第 " + (m + 1) + " 次耦合）", Theme.Green);
        }

        /// <summary>第 k 处母材：圆柱件（给了侧壁距）在半径 27.5 mm 的中圈上等分，平板件横向每 30 mm 一处；窗和门盖住背景框的深度范围。</summary>
        async Task AimBackground(int k)
        {
            int n = (int)bgN.Value;
            double ang = 2 * Math.PI * k / n, x = S.TargetSide > 0 ? 27.5 * Math.Cos(ang) : 30.0 * (k + 1), y = S.TargetSide > 0 ? 27.5 * Math.Sin(ang) : 0;
            await SyncScene();
            double[] w = await Window(S.RoiZ0, S.RoiZ1, 4e-6);
            target = new Dictionary<string, object> { { "gain_analog_db", bgGain.Value }, { "start_s", w[0] }, { "range_s", w[1] }, { "mock", Place("target", x, y, 100 + k) }, { "gate_s", new[] { S.Time(S.RoiZ0), S.Time(S.RoiZ1) } } };
            Scope.GateFrom = S.Time(S.RoiZ0); Scope.GateTo = S.Time(S.RoiZ1); Scope.Guard = double.NaN;
        }

        internal async Task GrabBackground()
        {
            ReadTarget();
            int k = S.Count("bg");
            if (!Import) await AimBackground(k);
            await Acquire(new CalAcq { Group = "bg-p" + k, Purpose = "bg", Mount = 100 + k, Position = k + 1, Gain = bgGain.Value, Gate = new[] { S.Time(S.RoiZ0), S.Time(S.RoiZ1) } }, Math.Max(2, (int)bgFrames.Value),
                "target", S.SameBatch ? CalibSession.RefMat : CalibSession.TargetMat, "母材第 " + (k + 1) + " 处（原地连采）");
            ShowTarget();
            Say("母材第 " + (k + 1) + " 处已采", Theme.Green);
        }

        // ---------------- 第 4 步：留出盲测、求解、体检单 ----------------

        Panel Page4()
        {
            FlowLayoutPanel p = Flow();
            holdKind = new Dropdown(new[] { "平底孔", "横通孔" }, 0);
            holdDepth = Num(100, 1, 2000); holdDia = Num(2, 0.1, 50); holdGain = Num(46, -20, 100); holdFrames = Num(32, 1, 1000, true);
            holdLabel = new Label { AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(5), 0, 0) };
            p.Controls.AddRange(new[]
            {
                Head("留出缺陷（可选；只当考卷，不参与拟合）"),
                Row("类型", holdKind, "深度", Box(holdDepth, 52), "mm", "孔径", Box(holdDia, 44), "mm"),
                Row("高增益", Box(holdGain, 44), "dB", Btn("自动增益", AutoGain, false), "原地帧数", Box(holdFrames, 44)),
                Row(Btn("采留出缺陷", GrabHoldout), Btn("下一次耦合", () => { holdMount = S.Count("hold"); return Task.CompletedTask; }, false), holdLabel),
                Note("肉眼看不见孔也照常采：验证真实信噪比本身就是目的。只查门内削波，门外的底波削不削波都不管。"),
                Head("求解"),
                Row(Btn("开始求解与盲测验证", Solve)),
                Note("冻结 ①–③ 步的系统量和材料量 → 用冻结参数预测留出缺陷 → 写出 .undtcal.json。需要仓库里的 Python 环境（.venv），回放不需要。"),
            });
            return Wrap(p);
        }

        internal async Task GrabHoldout()
        {
            ReadTarget();
            int m = S.Count("hold");
            await Aim(null, S.Holdout.Depth, holdGain.Value, "target", S.TargetT, S.TargetSide, 200 + m);
            await Acquire(new CalAcq { Group = "hold-m" + m, Purpose = "hold", Mount = m, Gain = holdGain.Value, Gate = NominalGate(S.Holdout.Depth, S.TargetSide) }, m == 0 ? (int)holdFrames.Value : 1, "target",
                S.SameBatch ? CalibSession.RefMat : CalibSession.TargetMat, "留出缺陷");
            holdLabel.Text = "已采 " + S.Count("hold") + " 次耦合";
            Say("留出缺陷已采（第 " + (m + 1) + " 次耦合）", Theme.Green);
        }

        /// <summary>写清单 → fit → validate（有留出观测时）→ publish → 体检单。</summary>
        internal async Task Solve()
        {
            if (double.IsNaN(S.RefGainDb)) throw new InvalidOperationException("还没采参考孔：第 ② 步第 1 个有孔的试块至少采一次高增益");
            string py = CalibPython.Find();
            if (py == null) throw new InvalidOperationException("没找到 Python 标定环境（仓库根的 .venv，或环境变量 UNDT_PYTHON）：数据已存在 " + S.Dir + "，可以在装了环境的机器上运行 python -m undt.expcal");
            ReadSetup(); ReadTarget();
            string id = "wizard-" + Path.GetFileName(S.Dir), man = Path.Combine(S.Dir, id + ".undtset.json"), snap = Path.Combine(S.Dir, "snapshot.json"), val = Path.Combine(S.Dir, "validation.json"), cal = Path.Combine(S.Dir, id + ".undtcal.json");
            File.WriteAllText(man, UndtJson.Write(S.Manifest(id)), new UTF8Encoding(false));
            bool hold = S.Count("hold") > 0;
            Say("求解 1 / 3：拟合系统量和材料量…", Theme.Accent);
            await CalibPython.Run(py, "fit", man, "-o", snap);
            if (hold) { Say("求解 2 / 3：冻结参数预测留出缺陷…", Theme.Accent); await CalibPython.Run(py, "validate", snap, man, "-o", val); }
            Say("求解 3 / 3：写标定档案…", Theme.Accent);
            if (hold) await CalibPython.Run(py, "publish", snap, val, "-o", cal); else await CalibPython.Run(py, "publish", snap, "-o", cal);
            Doc = (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(cal, Encoding.UTF8));
            Validation = hold ? (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(val, Encoding.UTF8)) : null;
            CalPath = cal;
            ShowReport();
            SaveButton.Visible = ApplyButton.Visible = true;
            Arrange();
            Say("标定完成：" + (UndtJson.Str(UndtJson.Get(Doc, "identity"), "status") == "validated" ? "已验证（留出盲测在门限里）" : "研究用（没做留出盲测、没通过或体检有不合格项）") + " · " + cal, Theme.Green);
        }

        static string StatusOf(object node) { return CalibrationProfile.StatusName(UndtJson.Str(node, "status")); }
        static Color Light(string s) { return s == "identified" || s == "validated" ? Theme.Green : s == "apparent_only" || s == "below_detection" || s == "research_only" ? Theme.Orange : s == "clutter_contaminated" ? Theme.Red : Theme.Muted; }

        Control Card(string titleText, string status, params string[] kv)
        {
            var g = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, Theme.Px(18), Theme.Px(10)) };
            g.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.Px(74)));
            g.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, Theme.Px(3)) };
            head.Controls.Add(new Label { Text = "●", AutoSize = true, Font = Theme.Small, ForeColor = Light(status), Margin = new Padding(0, Theme.Px(1), Theme.Px(3), 0) });
            head.Controls.Add(new Label { Text = titleText, AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text, Margin = Padding.Empty });
            head.Controls.Add(new Label { Text = CalibrationProfile.StatusName(status), AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(Theme.Px(6), Theme.Px(1), 0, 0) });
            g.Controls.Add(head, 0, 0);
            g.SetColumnSpan(head, 2);
            for (int i = 0; i + 1 < kv.Length; i += 2)
            {
                g.Controls.Add(new Label { Text = kv[i], AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(2), Theme.Px(6), Theme.Px(1)) }, 0, i / 2 + 1);
                g.Controls.Add(new Label { Text = kv[i + 1], AutoSize = true, MaximumSize = new Size(Math.Max(Theme.Px(160), (Report.Width - Theme.Px(60)) / 2 - Theme.Px(80)), 0), ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(1), 0, Theme.Px(1)) }, 1, i / 2 + 1);
            }
            return g;
        }

        /// <summary>体检单：左上叠画留出盲测「仿真预测（橙）vs 实测（黑）」；右边 system、material 两张卡片和留出盲测对照表。</summary>
        void ShowReport()
        {
            Func<double, string, string> n = (v, f) => double.IsNaN(v) ? "—" : Theme.Num(v, f);
            object sys = UndtJson.Get(Doc, "system"), mat = UndtJson.Get(Doc, "material"), se = UndtJson.Get(Doc, "scope_evidence");
            object acq = UndtJson.Get(sys, "acquisition"), ch = UndtJson.Get(sys, "chain_response"), nz = UndtJson.Get(sys, "noise"), ck = UndtJson.Get(sys, "checks");
            object[] band = UndtJson.Arr(ch, "band_hz");
            string noise = string.Join("；", (UndtJson.Arr(nz, "by_gain") ?? new object[0]).Select(r => n(UndtJson.Num(r, "rms"), "0.0#") + " @ " + n(UndtJson.Num(r, "gain_db"), "0.#") + " dB"));
            Func<string, string> chk = k => { object c = UndtJson.Get(ck, k); return c == null ? "没做" : (bool)UndtJson.Get(c, "passed") ? "合格" : "不合格"; };
            object vL = UndtJson.Get(UndtJson.Get(mat, "velocity"), "L"), mL = UndtJson.Get(UndtJson.Get(mat, "modes"), "L"), al = UndtJson.Get(mL, "alpha_ref_np_per_m"), eta = UndtJson.Get(mat, "eta_eff_per_m"), cmp = UndtJson.Get(mat, "batch_comparison");
            string verdict = cmp == null ? "与参考块同批（一步标定）" : UndtJson.Str(cmp, "verdict") == "different" ? "和参考块不是同一批（声速差 " + n(100 * UndtJson.Num(cmp, "delta_c_rel"), "+0.00;-0.00") + " %，衰减差 " + n(100 * UndtJson.Num(cmp, "delta_alpha_rel"), "+0;-0") + " %）"
                : UndtJson.Str(cmp, "verdict") == "consistent" ? "和参考块一致（可视为同批）" : "和参考块比不出来（声速或衰减没标出）";
            Report.SuspendLayout();
            Report.Controls.Clear();
            var cards = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            cards.Controls.Add(Card("system 系统", UndtJson.Str(sys, "status"),
                "编号", UndtJson.Str(sys, "system_id"), "SHA-256", UndtJson.Str(sys, "sha256").Substring(0, 16) + "…",
                "整链谱", "验证频带 " + n(Convert.ToDouble(band[0]) / 1e6, "0.##") + "–" + n(Convert.ToDouble(band[1]) / 1e6, "0.##") + " MHz",
                "系统零点", UndtJson.Get(UndtJson.Get(acq, "t_zero_s"), "value_used") == null ? "没标（到时观测不够）" : n(UndtJson.Num(UndtJson.Get(acq, "t_zero_s"), "value_used") * 1e6, "0.000") + " µs",
                "噪底 σ_n", noise.Length > 0 ? noise + "（计数）" : "没有重复帧", "增益线性", chk("gain_linearity"), "延迟窗对时", chk("window_timing")));
            cards.Controls.Add(Card("material 材料", UndtJson.Str(mat, "status"),
                "编号", UndtJson.Str(mat, "material_id") + " · " + UndtJson.Str(mat, "material_batch"), "SHA-256", UndtJson.Str(mat, "sha256").Substring(0, 16) + "…",
                "纵波声速", n(UndtJson.Num(vL, "value_used"), "0.0") + " m/s（" + (UndtJson.Str(vL, "source") == "fit" ? "实测" : "手册") + "）",
                "纵波衰减", n(UndtJson.Num(al, "value_used") * 8.685889638 / 1e3, "0.0000") + " dB/mm @ " + n(UndtJson.Num(mL, "f_ref_hz") / 1e6, "0.##") + " MHz（" + StatusOf(al) + "）",
                "η_eff", (UndtJson.Get(eta, "value_used") == null ? "无" : n(UndtJson.Num(eta, "value_used"), "0.000") + " /m") + "（" + StatusOf(eta) + "）",
                "批次对比", verdict));
            Report.Controls.Add(cards);
            Report.Controls.Add(new Label { Text = "留出盲测（冻结参数后预测，和手册基线同一读法对照）", AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(4), 0, Theme.Px(4)) });
            object[] rows = UndtJson.Arr(se, "results") ?? new object[0];
            var t = new TableLayoutPanel { ColumnCount = 6, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            Action<int, int, string, Color> cell = (row, col, text, color) => t.Controls.Add(new Label { Text = text, AutoSize = true, ForeColor = color, Font = row == 0 ? Theme.Small : Theme.Body, Margin = new Padding(0, Theme.Px(2), Theme.Px(14), Theme.Px(2)) }, col, row);
            string[] hd = { "留出观测", "量", "本方案误差", "基线误差", "门限", "" };
            for (int k = 0; k < hd.Length; k++) cell(0, k, hd[k], Theme.Muted);
            int ri = 1;
            foreach (object r in rows)
            {
                string q = UndtJson.Str(r, "quantity");
                object pass = UndtJson.Get(r, "passed");
                cell(ri, 0, UndtJson.Str(r, "observation_id"), Theme.Text);
                cell(ri, 1, q == "hole_amplitude" ? "孔幅值" : q == "background_power" ? "背景功率" : "信噪比", Theme.Text);
                cell(ri, 2, n(UndtJson.Num(r, "error_db"), "+0.00;-0.00") + " dB", Theme.Text);
                cell(ri, 3, UndtJson.Get(r, "baseline_error_db") == null ? "—" : n(UndtJson.Num(r, "baseline_error_db"), "+0.00;-0.00") + " dB", Theme.Muted);
                cell(ri, 4, UndtJson.Get(r, "tolerance_db") == null ? "—" : "±" + n(UndtJson.Num(r, "tolerance_db"), "0.0#") + " dB", Theme.Muted);
                cell(ri, 5, pass == null ? "—" : (bool)pass ? "✓" : "✗", pass == null ? Theme.Muted : (bool)pass ? Theme.Green : Theme.Red);
                ri++;
            }
            if (ri == 1) cell(1, 0, "没有采留出缺陷：档案是研究用（research_only）", Theme.Muted);
            Report.Controls.Add(t);
            Report.ResumeLayout();
            // 叠画：第一条留出孔的对齐相加波形（实测黑、预测橙），同一纵轴
            object w = Validation == null ? null : (UndtJson.Arr(Validation, "rows") ?? new object[0]).Select(r => UndtJson.Get(r, "waveform")).FirstOrDefault(x => x != null);
            if (w != null)
                Overlay.SetTrace(UndtJson.Arr(w, "measured").Select(v => Convert.ToSingle(v)).ToArray(), UndtJson.Num(w, "t_first_s") * 1e6, UndtJson.Num(w, "dt_s") * 1e6, false, UndtJson.Arr(w, "predicted").Select(v => Convert.ToSingle(v)).ToArray());
            else Overlay.SetTrace(null, 0, 1, false);
        }

        void SaveAs()
        {
            if (CalPath == null) return;
            using (var d = new SaveFileDialog { Filter = "UNDT 标定档案 (*.undtcal.json)|*.undtcal.json", FileName = Path.GetFileName(CalPath), Title = "保存标定档案" })
                if (d.ShowDialog(this) == DialogResult.OK) { File.Copy(CalPath, d.FileName, true); Say("已保存 " + d.FileName, Theme.Green); }
        }

        /// <summary>应用到当前仿真：主窗口导入这份档案（同「导入标定配置」），然后关掉向导。</summary>
        internal void Apply()
        {
            if (CalPath == null) return;
            apply(CalPath);
            Close();
        }
    }
}
