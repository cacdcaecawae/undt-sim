// 实验标定向导（标定 ▾ → 新建实验标定向导…，M3）：四步和现场操作卡一一对应——① 系统体检 → ② 参考试块 → ③ 目标件材料 → ④ 留出盲测与体检单。
// 采集走隔离的小进程 bin\TpacGrab.exe（直连 TPAC / 模拟 / 导入已有文件夹，同一个适配器；TPAC SDK 不进本程序），
// 数据写成契约 v2 的 .undtset.json，求解调离线 CLI python -m undt.expcal fit → validate → publish，出来的 .undtcal.json 可以直接应用到当前工程。
// 通用：试块表现场增删（预设只是快捷填入），延迟窗按设备最大点数自动算，门、护栏线、读数都是通用机制，没有为哪套试块写的分支。
// 界面只按名义声速给几何提示（到时、门、最早侧壁波护栏线）；削波只在门内判；声速标定前「到时差」只是提示灯，不拦下一步。
// 版式：按内容定大小（≤ 1360 × 880，大屏不铺满）；白色标题栏（居中的四步条）| 浅灰底正文 | 白色底栏。正文左栏定宽 548 的白卡片
// （任务行带编号圆点，探头示意放在它管的那张卡片顶上、左栏有空就长高，读回灯在设备卡片里），右栏白色面板：实时 A 扫 + 一排信号灯，第 ④ 步求解完换成体检单。
// 行距两档：放得下用宽裕的，窄屏（1366×768）放不下用紧凑的。
// 圆点里的数字 / ✓ / ! 按墨迹居中（Theme.Badge）。每页只有一个蓝色主按钮——当下最该点的那个（Sync 里按各动作的状态算）。
// 状态：每组采集冻结它依赖的参数（采集源、设备、探头、试块几何、目标件参数……，CalAcq.Key），之后改了就作废那几组、提示重采；
// 求解结果绑在清单指纹上，再重采、改参数就过期（保存 / 应用变灰）。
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
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.Panel);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(c)) e.Graphics.FillEllipse(b, Theme.Px(2), Height / 2f - Theme.Px(4), Theme.Px(8), Theme.Px(8));
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(Theme.Px(14), 0, Width - Theme.Px(14), Height), state == 0 ? Theme.Muted : Theme.Text,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        }
    }

    /// <summary>一组状态灯：Cols > 0 排成等宽的列（最宽那盏放不下就少一列），Cols = 0 从左往右挨着排、放不下换行——不随面板宽度散开。
    /// 灯的字变了（实时预览改读数）自己重排；行数变了发 Grew，让窗口重新排版。</summary>
    sealed class LampGrid : Panel
    {
        public int Cols;
        public Lamp[] Shown;                     // null = 全部
        public event Action Grew;
        int width;
        public LampGrid(params Lamp[] lamps)
        {
            BackColor = Theme.Panel;
            Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(4));
            Controls.AddRange(lamps);
            foreach (Lamp l in lamps) l.Resize += (s, e) => { if (width <= 0) return; int h = Height; Fit(width); if (Height != h && Grew != null) Grew(); };
        }
        public int Fit(int w)
        {
            width = w;
            Lamp[] on = Shown ?? Controls.Cast<Lamp>().ToArray();
            foreach (Control c in Controls) c.Visible = on.Contains(c);
            int rh = Theme.Px(22), h = 0;
            if (on.Length > 0 && Cols > 0)
            {
                int cols = Math.Min(Cols, on.Length);
                while (cols > 1 && on.Max(l => l.Width) > w / cols - Theme.Px(6)) cols--;
                for (int i = 0; i < on.Length; i++) on[i].Location = new Point(i % cols * (w / cols), i / cols * rh + Theme.Px(1));
                h = (on.Length + cols - 1) / cols * rh;
            }
            else if (on.Length > 0)
            {
                int x = 0, y = 0;
                foreach (Lamp l in on)
                {
                    if (x > 0 && x + l.Width > w) { x = 0; y += rh; }
                    l.Location = new Point(x, y + Theme.Px(1));
                    x += l.Width + Theme.Px(22);
                }
                h = y + rh;
            }
            Size = new Size(w, h);
            return h;
        }
    }

    /// <summary>右栏的白底浅边圆角面板（实时 A 扫 + 状态灯，或体检单）；Rule > 0 时在这个高度画一道分隔细线。</summary>
    sealed class Surface : Panel
    {
        public int Rule;
        public Surface() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); BackColor = Theme.Panel; }
        protected override void OnPaint(PaintEventArgs e)
        {
            Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.PanelRadius, Theme.Panel, Theme.Border);
            if (Rule > 0) using (var p = new Pen(Theme.Idle)) e.Graphics.DrawLine(p, Theme.Px(14), Rule, Width - Theme.Px(14), Rule);
        }
    }

    /// <summary>四步进度条：圆点 + 名字，整条居中；四段名字按粗体量宽（换步时不跳），三段连线一样长。
    /// 做完的绿底 ✓、当前的蓝底白字、没到的白底灰边灰字；连线走过的绿。点已经到过的步可以回去看。</summary>
    sealed class WizardSteps : Control
    {
        internal static readonly string[] Names = { "系统体检", "参考试块", "目标件材料", "盲测与体检单" };
        int current, reached;
        readonly RectangleF[] hit = new RectangleF[Names.Length];
        public event Action<int> Picked;
        public WizardSteps() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Height = Theme.Px(34); BackColor = Theme.Panel; }
        public int Current { get { return current; } set { current = value; reached = Math.Max(reached, value); Invalidate(); } }
        int At(Point p) { for (int k = 0; k <= reached && k < hit.Length; k++) if (hit[k].Contains(p)) return k; return -1; }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Cursor = At(e.Location) >= 0 ? Cursors.Hand : Cursors.Default; }
        protected override void OnMouseClick(MouseEventArgs e) { base.OnMouseClick(e); int k = At(e.Location); if (k >= 0 && Picked != null) Picked(k); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            int n = Names.Length;
            float d = Theme.Px(22), gap = Theme.Px(8), sp = Theme.Px(12), cy = Height / 2f;
            float[] w = Names.Select(s => d + gap + TextRenderer.MeasureText(g, s, Theme.Bold, Size.Empty, one).Width).ToArray();
            float link = Math.Max(Theme.Px(16), Math.Min(Theme.Px(96), (Width - w.Sum()) / (n - 1) - 2 * sp));
            float x = Math.Max(0, (Width - w.Sum() - (n - 1) * (link + 2 * sp)) / 2);
            for (int k = 0; k < n; k++)
            {
                if (k > 0)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var p = new Pen(k <= current ? Theme.Green : Theme.Line, Theme.Px(2)) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, x + sp, cy, x + sp + link, cy);
                    x += link + 2 * sp;
                }
                bool done = k < current, now = k == current;
                Theme.Badge(g, x + d / 2, cy, d, done ? Theme.Green : now ? Theme.Accent : Theme.Panel, done || now ? Color.Empty : Theme.Line, done ? "✓" : (k + 1).ToString(), done || now ? Color.White : Theme.Muted);
                TextRenderer.DrawText(g, Names[k], now ? Theme.Bold : Theme.Body, new Rectangle((int)(x + d + gap), 0, (int)(w[k] - d - gap) + 2, Height), now || done ? Theme.Text : Theme.Muted, one);
                hit[k] = new RectangleF(x - Theme.Px(4), 0, w[k] + Theme.Px(8), Height);
                x += w[k];
            }
        }
    }

    /// <summary>实时 A 扫：纵轴固定按满刻度（不自动缩放，才看得出离削波多远）；±20–80 % 浅绿安全区、±98 % 红线；淡蓝时间门（一组可以有几个门）、橙色虚线最早侧壁波护栏线。
    /// 门里的波形深色，门外的浅灰细线（视线落在门内：门外后方的台阶面 / 底波削波是正常的）。</summary>
    sealed class WizardScope : Control
    {
        int[] trace;
        double t0, dt, full = 8192;
        public double GateFrom = double.NaN, GateTo = double.NaN, Guard = double.NaN;
        public readonly List<double[]> Extra = new List<double[]>();   // 第 0 个门之外的门（台阶面那组的底面门）
        public string Caption = "";
        static readonly Color Faint = Color.FromArgb(0xB8, 0xB8, 0xC0);
        public WizardScope() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); BackColor = Theme.Panel; }
        internal int[] Trace { get { return trace; } }
        public void Set(int[] a, double start, double step, double fullScale) { trace = a; t0 = start; dt = step; full = fullScale; Invalidate(); }
        public void Clear() { trace = null; GateFrom = GateTo = Guard = double.NaN; Extra.Clear(); Invalidate(); }
        Rectangle Plot { get { return Rectangle.FromLTRB(Theme.Px(44), Theme.Px(34), Width - Theme.Px(2), Height - Theme.Px(30)); } }
        IEnumerable<double[]> Gates() { if (!double.IsNaN(GateFrom)) yield return new[] { GateFrom, GateTo }; foreach (double[] g in Extra) yield return g; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Rectangle p = Plot;
            if (p.Width < 20 || p.Height < 20) return;
            Theme.FillRound(g, this, Rectangle.Inflate(p, Theme.Px(1), Theme.Px(1)), Theme.CtlRadius, Theme.Panel, Theme.Border);
            // 标题行：粗体「实时 A 扫」+ 灰字看的是什么；右边门的起止（有门时）
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            var head = new Rectangle(0, 0, Width, Theme.Px(22));
            int tw = TextRenderer.MeasureText(g, "实时 A 扫", Theme.Bold, Size.Empty, one).Width;
            TextRenderer.DrawText(g, "实时 A 扫", Theme.Bold, head, Theme.Text, one);
            string gate = double.IsNaN(GateFrom) ? "" : "门 " + Theme.Num(GateFrom * 1e6, "0.00") + " – " + Theme.Num(GateTo * 1e6, "0.00") + " µs";
            int gw = gate.Length == 0 ? 0 : TextRenderer.MeasureText(g, gate, Theme.Small, Size.Empty, one).Width;
            if (gw > 0) TextRenderer.DrawText(g, gate, Theme.Small, new Rectangle(Width - gw, 0, gw, head.Height), Theme.Accent, one);
            TextRenderer.DrawText(g, Caption, Theme.Small, new Rectangle(tw + Theme.Px(10), 0, Math.Max(0, Width - tw - gw - Theme.Px(24)), head.Height), Theme.Muted, one | TextFormatFlags.EndEllipsis);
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
            if (trace == null || trace.Length < 2)
            {
                TextRenderer.DrawText(g, "实时 A 扫（连接后显示）", Theme.Body, p, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            double t1 = t0 + (trace.Length - 1) * dt;
            Func<double, float> x = t => p.Left + (float)((t - t0) / (t1 - t0) * p.Width);
            g.SetClip(p);
            foreach (double[] gt in Gates())
            {
                using (var b = new SolidBrush(Color.FromArgb(36, Theme.Accent))) g.FillRectangle(b, x(gt[0]), p.Top, Math.Max(1, x(gt[1]) - x(gt[0])), p.Height);
                using (var pen = new Pen(Theme.Accent, 1)) { g.DrawLine(pen, x(gt[0]), p.Top, x(gt[0]), p.Bottom); g.DrawLine(pen, x(gt[1]), p.Top, x(gt[1]), p.Bottom); }
            }
            if (!double.IsNaN(Guard))
                using (var pen = new Pen(Theme.Orange, Math.Max(1.5f, 1.5f * Theme.K)) { DashStyle = DashStyle.Dash }) g.DrawLine(pen, x(Guard), p.Top, x(Guard), p.Bottom);
            // 先整条画浅灰，再在每个门里（裁剪）用深色重画一遍；没有门时整条深色
            bool gated = Gates().Any();
            DrawTrace(g, p, x, y, gated ? Faint : Theme.Text);
            foreach (double[] gt in Gates())
            {
                var r = RectangleF.Intersect(p, new RectangleF(x(gt[0]), p.Top, x(gt[1]) - x(gt[0]) + 1, p.Height));
                if (r.Width <= 0) continue;
                g.SetClip(r);
                DrawTrace(g, p, x, y, Theme.Text);
            }
            g.ResetClip();
            if (!double.IsNaN(Guard) && Guard >= t0 && Guard <= t1)
            {
                // 「最早侧壁波」放在半透明白底小胶囊里：压在密集的波形上也看得清
                const string label = "最早侧壁波";
                Size ls = TextRenderer.MeasureText(label, Theme.Tick, Size.Empty, TextFormatFlags.NoPadding);
                int pw = ls.Width + Theme.Px(10), ph = ls.Height + Theme.Px(4);
                int lx = x(Guard) + pw + Theme.Px(6) > p.Right ? (int)x(Guard) - pw - Theme.Px(4) : (int)x(Guard) + Theme.Px(4), ly = p.Top + Theme.Px(8);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Theme.Round(new RectangleF(lx, ly, pw, ph), ph / 2f)) using (var b = new SolidBrush(Color.FromArgb(225, 255, 255, 255))) g.FillPath(b, path);
                g.SmoothingMode = SmoothingMode.None;
                TextRenderer.DrawText(g, label, Theme.Tick, new Point(lx + Theme.Px(5), ly + Theme.Px(2)), Theme.Orange, TextFormatFlags.NoPadding);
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

        // 点数比像素多：每列画最小 – 最大的竖线（几千点压到几百像素时回波不丢）；点数少：连线
        void DrawTrace(Graphics g, Rectangle p, Func<double, float> x, Func<double, float> y, Color c)
        {
            using (var pen = new Pen(c, 1))
            {
                int n = trace.Length;
                if (n <= p.Width)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawLines(pen, Enumerable.Range(0, n).Select(i => new PointF(x(t0 + i * dt), y(trace[i]))).ToArray());
                    g.SmoothingMode = SmoothingMode.None;
                    return;
                }
                for (int col = 0; col < p.Width; col++)
                {
                    int a = (int)((long)col * n / p.Width), b = Math.Max(a + 1, (int)((long)(col + 1) * n / p.Width));
                    int lo = int.MaxValue, hi = int.MinValue;
                    for (int i = a; i < b && i < n; i++) { if (trace[i] < lo) lo = trace[i]; if (trace[i] > hi) hi = trace[i]; }
                    g.DrawLine(pen, p.Left + col, y(hi), p.Left + col, y(lo) + 1);
                }
            }
        }
    }

    /// <summary>引导示意（GDI+ 矢量，40 ms 一帧）：Hold 探头按住不动；Center 探头在试块上左右微调找最大回波；Remount 抬起探头、涂耦合剂、放回；
    /// Ring 俯视的圆盘上一圈采集位置；Line 平板上横向平移的一排位置（采过的绿、选中的蓝；点圆点选要采 / 重采的那一处）。
    /// 高度由页面给（左栏有空就长高），整幅按底块比例画。</summary>
    sealed class WizardGuide : Control
    {
        public enum Kind { Hold, Center, Remount, Ring, Line }
        Kind mode;
        int count = 8, sel;
        bool[] got = new bool[0];
        string caption = "";
        float phase;
        readonly List<PointF> dots = new List<PointF>();
        readonly Timer timer = new Timer { Interval = 40 };
        public event Action<int> PickedPos;
        public WizardGuide()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            timer.Tick += (s, e) => { phase = (phase + 0.012f) % 1; Invalidate(); };
            VisibleChanged += (s, e) => timer.Enabled = Visible && !DesignMode;
        }
        internal Kind Mode { get { return mode; } }
        internal int Done { get { return got.Count(b => b); } }
        internal int Sel { get { return sel; } }
        public void Show(Kind k, string text, int n = 8, bool[] acquired = null, int selected = -1)
        {
            mode = k; caption = text; count = Math.Max(1, n); got = acquired ?? new bool[0]; sel = selected; Cursor = k == Kind.Ring || k == Kind.Line ? Cursors.Hand : Cursors.Default; Invalidate();
        }
        protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            for (int k = 0; k < dots.Count; k++)
                if (Math.Abs(dots[k].X - e.X) < Theme.Px(12) && Math.Abs(dots[k].Y - e.Y) < Theme.Px(12)) { if (PickedPos != null) PickedPos(k); return; }
        }
        /// <summary>示意画在左边的浅灰圆角底块里；右边是灰字小标题 + 说明（折行），采集位置图再加一行图例；字块竖直居中。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            dots.Clear();
            bool pick = mode == Kind.Ring || mode == Kind.Line;
            int tw = mode == Kind.Line ? Width * 55 / 100 : mode == Kind.Ring ? Height : Math.Min(Height * 16 / 10, Width * 45 / 100);   // 右边留够一行说明（宽 512 时 280）
            if (tw < Theme.Px(60) || Height < Theme.Px(48)) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var tile = Theme.Round(new RectangleF(0, 0, tw, Height), Theme.PanelRadius)) using (var b = new SolidBrush(Theme.Back)) g.FillPath(b, tile);

            const TextFormatFlags wrap = TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
            int tx = tw + Theme.Px(14), aw = Math.Max(10, Width - tx);
            string head = pick ? "采集位置" : mode == Kind.Remount ? "重新耦合" : "现场操作";
            int hh = TextRenderer.MeasureText(g, head, Theme.Small, new Size(aw, 0), wrap).Height, ch = TextRenderer.MeasureText(g, caption, Theme.Body, new Size(aw, 0), wrap).Height;
            int ty = Math.Max(0, (Height - hh - Theme.Px(4) - ch - (pick ? Theme.Px(26) : 0)) / 2);
            TextRenderer.DrawText(g, head, Theme.Small, new Rectangle(tx, ty, aw, hh), Theme.Muted, wrap);
            TextRenderer.DrawText(g, caption, Theme.Body, new Rectangle(tx, ty + hh + Theme.Px(4), aw, ch), Theme.Text, wrap);
            if (pick)
            {
                float lx = tx, ly = ty + hh + Theme.Px(4) + ch + Theme.Px(16);
                foreach (var it in new[] { Tuple.Create(Theme.Green, Color.Empty, "已采"), Tuple.Create(Theme.Accent, Color.Empty, "选中"), Tuple.Create(Theme.Panel, Theme.Line, "未采") })
                {
                    Theme.Badge(g, lx + Theme.Px(5), ly, Theme.Px(10), it.Item1, it.Item2, "", Color.Empty);
                    int w = TextRenderer.MeasureText(g, it.Item3, Theme.Small, Size.Empty, TextFormatFlags.NoPadding).Width;
                    TextRenderer.DrawText(g, it.Item3, Theme.Small, new Rectangle((int)lx + Theme.Px(14), (int)ly - Theme.Px(10), w + 2, Theme.Px(20)), Theme.Muted, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
                    lx += Theme.Px(14) + w + Theme.Px(16);
                }
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * phase));   // 0 → 1 → 0，一来一回
            var r = new RectangleF(Theme.Px(10), Theme.Px(8), tw - Theme.Px(20), Height - Theme.Px(16));
            using (var steel = new SolidBrush(Color.FromArgb(0xD5, 0xDC, 0xE5)))
            using (var edge = new Pen(Theme.Axis, 1))
            using (var probe = new SolidBrush(Theme.Accent))
            using (var beam = new SolidBrush(Color.FromArgb(48, Theme.Orange)))
            {
                if (pick)
                {
                    float d = Math.Min(r.Width, r.Height), cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f, dd = Theme.Px(18);
                    if (mode == Kind.Ring) { g.FillEllipse(steel, cx - d / 2, cy - d / 2, d, d); g.DrawEllipse(edge, cx - d / 2, cy - d / 2, d, d); }
                    else { g.FillRectangle(steel, r.Left, cy - d / 4, r.Width, d / 2); g.DrawRectangle(edge, r.Left, cy - d / 4, r.Width, d / 2); }
                    for (int k = 0; k < count; k++)
                    {
                        double a = 2 * Math.PI * k / count - Math.PI / 2;
                        float px = mode == Kind.Ring ? cx + (float)Math.Cos(a) * d * 0.31f : r.Left + Theme.Px(16) + (r.Width - Theme.Px(32)) * (count == 1 ? 0.5f : k / (float)(count - 1));
                        float py = mode == Kind.Ring ? cy + (float)Math.Sin(a) * d * 0.31f : cy;
                        dots.Add(new PointF(px, py));
                        bool done = k < got.Length && got[k], on = k == sel;
                        if (on)   // 选中的那一处：外面一圈一呼一吸的光晕（数字本身不缩放）；采过的再套一道绿圈
                        {
                            float halo = dd + Theme.Px(6) + s * Theme.Px(4);
                            using (var b = new SolidBrush(Color.FromArgb(56, Theme.Accent))) g.FillEllipse(b, px - halo / 2, py - halo / 2, halo, halo);
                            if (done) using (var ring = new Pen(Theme.Green, Math.Max(2f, 2 * Theme.K))) g.DrawEllipse(ring, px - dd / 2 - Theme.Px(2), py - dd / 2 - Theme.Px(2), dd + Theme.Px(4), dd + Theme.Px(4));
                        }
                        Theme.Badge(g, px, py, dd, on ? Theme.Accent : done ? Theme.Green : Theme.Panel, on || done ? Color.Empty : Theme.Line, (k + 1).ToString(), on || done ? Color.White : Theme.Muted);
                    }
                    return;
                }
                // 侧视：试块 + 孔 + 探头（深灰壳、蓝色晶片面、线缆）+ 声束里一来一回的脉冲。尺寸都按底块比例：底块长高时整幅一起放大（不是试块变大、探头还那么小）
                var block = new RectangleF(r.Left + r.Width * 0.12f, r.Top + r.Height * 0.44f, r.Width * 0.76f, r.Height * 0.56f);
                g.FillRectangle(steel, block);
                g.DrawRectangle(edge, block.X, block.Y, block.Width, block.Height);
                float hx = block.Left + block.Width / 2, pw = block.Width * 0.26f, ph = Math.Max(Theme.Px(10), r.Height * 0.16f);
                float hw = Math.Max(Theme.Px(3), block.Width * 0.022f), holeTop = block.Bottom - block.Height * 0.38f;
                using (var hole = new SolidBrush(Theme.Back)) g.FillRectangle(hole, hx - hw / 2, holeTop, hw, block.Bottom - holeTop);
                g.DrawRectangle(edge, hx - hw / 2, holeTop, hw, block.Bottom - holeTop);
                float dx = mode == Kind.Center ? (s - 0.5f) * block.Width * 0.3f : 0, lift = mode == Kind.Remount ? (float)Math.Sin(Math.PI * Math.Min(1, phase * 2)) * (block.Top - r.Top - ph) : 0;
                float fx = hx + dx, half = pw * 0.42f, top = block.Top - ph - lift;
                if (lift < 1)
                {
                    g.FillPolygon(beam, new[] { new PointF(fx - half, block.Top), new PointF(fx + half, block.Top), new PointF(hx + hw * 1.5f, holeTop), new PointF(hx - hw * 1.5f, holeTop) });
                    float q = phase * 4 % 1, u = q < 0.5f ? 2 * q : 2 - 2 * q, wx = fx + (hx - fx) * u, wh = half + (hw * 1.5f - half) * u, wy = block.Top + u * (holeTop - block.Top);
                    if (wh > Theme.Px(4))   // 下去的弧向下凸、回来的向上凸
                        using (var wave = new Pen(Color.FromArgb(210, Theme.Orange), Math.Max(1.5f, 2 * Theme.K)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(wave, wx - wh, wy - Theme.Px(4), 2 * wh, Theme.Px(8), q < 0.5f ? 25 : 205, 130);
                }
                if (mode == Kind.Remount && phase > 0.2f && phase < 0.55f)
                    using (var drop = new SolidBrush(Color.FromArgb(160, Theme.Accent))) g.FillEllipse(drop, hx - pw * 0.3f, block.Top - Theme.Px(3), pw * 0.6f, Theme.Px(5));
                using (var cable = new Pen(Theme.Axis, Math.Max(1.5f, 1.6f * Theme.K)))
                    g.DrawBezier(cable, fx, top, fx, top - (top - r.Top) / 2, fx + pw * 0.7f, r.Top + (top - r.Top) / 2, fx + pw * 0.7f, 0);
                using (var shell = Theme.Round(new RectangleF(fx - pw / 2, top, pw, ph), Theme.Px(3))) using (var b = new SolidBrush(Theme.Axis)) g.FillPath(b, shell);
                float fh = Math.Max(Theme.Px(3), ph * 0.24f);
                g.FillRectangle(probe, fx - pw / 2 + 1, top + ph - fh, pw - 2, fh);
                if (mode == Kind.Center) Theme.Arrow(g, fx + (s > 0.5f ? pw / 2 + Theme.Px(10) : -pw / 2 - Theme.Px(10)), top + ph / 2, Theme.Accent, s <= 0.5f);
            }
        }
    }

    /// <summary>左栏的浅边圆角卡片：粗体标题 + 右侧灰字副标题 + 自上而下的内容。宽度由页面给，高度跟内容走（Fit）。</summary>
    sealed class WizCard : Panel
    {
        public readonly FlowLayoutPanel Body = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Theme.Panel, Margin = Padding.Empty, Padding = Padding.Empty };
        readonly Label head = new Label { AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text }, sub = new Label { AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted };
        public WizCard(string title, params Control[] content)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            head.Text = title;
            Body.Controls.AddRange(content);
            Controls.AddRange(new Control[] { head, sub, Body });
        }
        public string Title { get { return head.Text; } set { head.Text = value; } }
        public string Sub { get { return sub.Text; } set { sub.Text = value; } }
        /// <summary>roomy：左栏放得下时用宽裕的行距；窄屏（1366×768）放不下就用紧凑的。</summary>
        public int Fit(int width, bool roomy)
        {
            int px = Theme.Px(18), py = Theme.Px(roomy ? 16 : 12);
            Width = width;
            head.Location = new Point(px, py);
            sub.Location = new Point(Math.Max(head.Right + Theme.Px(8), width - px - sub.Width), py + (head.Height - sub.Height) / 2);
            int w = width - 2 * px;
            Body.MaximumSize = new Size(w, 0);
            foreach (Control c in Body.Controls)
            {
                if (c is TaskRow) ((TaskRow)c).Fit(w, roomy);
                else if (c is BlockTable) ((BlockTable)c).Fit(w);
                else if (c is LampGrid) ((LampGrid)c).Fit(w);
                else if (c is WizardGuide) c.Width = w;
                else if (c is FlowLayoutPanel && ((FlowLayoutPanel)c).FlowDirection == FlowDirection.LeftToRight) c.Margin = new Padding(0, Theme.Px(roomy ? 2 : 1), 0, Theme.Px(roomy ? 6 : 3));   // Row() 的一行
            }
            Body.PerformLayout();
            Body.Location = new Point(px, head.Bottom + Theme.Px(roomy ? 12 : 8));
            Control last = Body.Controls.Cast<Control>().LastOrDefault(c => c.Visible);   // 最后一行的下边距不算：卡片上下留白一样（窗口还没显示时都不可见，按整个 Body 算）
            Height = (last != null ? Body.Top + last.Bottom : Body.Bottom) + py;
            return Height;
        }
        protected override void OnPaint(PaintEventArgs e) { Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.PanelRadius, Theme.Panel, Theme.Border); }
    }

    /// <summary>卡片里的一项任务：编号圆点（灰 = 没做、蓝 = 该做这个、绿 ✓ = 做完、橙 ! = 提示、红 ! = 不合格）+ 名字 + 状态字；下一行缩进放这项的输入框和按钮。</summary>
    sealed class TaskRow : Panel
    {
        public readonly FlowLayoutPanel Tools = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Theme.Panel, Margin = Padding.Empty, Padding = Padding.Empty };
        readonly int number;
        readonly string title;
        int state;
        string status = "";
        public TaskRow(int number, string title, params Control[] tools)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            this.number = number; this.title = title;
            Tools.Controls.AddRange(tools);
            Controls.Add(Tools);
        }
        internal int State { get { return state; } }
        internal string Status { get { return status; } }
        /// <summary>0 没做、1 当前、2 做完、3 不合格、4 提示。</summary>
        public void Set(int s, string text) { if (s == state && (text ?? "") == status) return; state = s; status = text ?? ""; Invalidate(); }
        public int Fit(int width, bool roomy)
        {
            Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(roomy ? 14 : 8));
            Tools.Location = new Point(Theme.Px(30), Theme.Px(24));
            Tools.PerformLayout();
            Size = new Size(width, Tools.Bottom + Theme.Px(2));
            return Height;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            int d = Theme.Px(20), y = Theme.Px(1);
            Color c = state == 1 ? Theme.Accent : state == 2 ? Theme.Green : state == 3 ? Theme.Red : state == 4 ? Theme.Orange : Theme.Panel;
            Theme.Badge(g, d / 2f, y + d / 2f, d, c, state == 0 ? Theme.Line : Color.Empty, state == 2 ? "✓" : state == 3 || state == 4 ? "!" : number.ToString(), state == 0 ? Theme.Muted : Color.White);
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            int tx = Theme.Px(30), tw = TextRenderer.MeasureText(g, title, Theme.Body, Size.Empty, one).Width;
            TextRenderer.DrawText(g, title, Theme.Body, new Rectangle(tx, y, tw + 2, d), Theme.Text, one);
            Color sc = state == 2 ? Theme.Green : state == 3 ? Theme.Red : state == 4 ? Theme.Orange : Theme.Muted;
            TextRenderer.DrawText(g, status, Theme.Small, new Rectangle(tx + tw + Theme.Px(10), y, Math.Max(0, Width - tx - tw - Theme.Px(10)), d), sc, one | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>试块清单：只读的五列表（名称 | 孔深 B | 孔径 Φ | 总厚 C | 进度），点一行选中（↑ / ↓ 也行），选中那行在表下面的编辑行里改。</summary>
    sealed class BlockTable : Control
    {
        internal readonly List<CalBlock> Rows;
        int sel;
        public Func<CalBlock, string> Progress = b => "";
        public event Action Picked;
        static readonly string[] Heads = { "名称", "孔深 B", "孔径 Φ", "总厚 C", "进度" };
        static readonly float[] Cols = { 0.20f, 0.14f, 0.14f, 0.14f, 0.38f };
        public BlockTable(List<CalBlock> rows)
        {
            Rows = rows;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Panel;
            TabStop = true;
            Margin = new Padding(0, Theme.Px(4), 0, Theme.Px(6));
        }
        static int RowH { get { return Theme.Px(26); } }
        static int HeadH { get { return Theme.Px(24); } }
        public int Selected
        {
            get { return Math.Min(sel, Math.Max(0, Rows.Count - 1)); }
            set { sel = Math.Max(0, Math.Min(Rows.Count - 1, value)); Invalidate(); if (Picked != null) Picked(); }
        }
        public void Fit(int width) { Size = new Size(width, HeadH + Math.Max(1, Rows.Count) * RowH + 1); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Focus(); int k = (e.Y - HeadH) / RowH; if (e.Y > HeadH && k < Rows.Count) Selected = k; }
        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Up) Selected = Selected - 1; else if (e.KeyCode == Keys.Down) Selected = Selected + 1; base.OnKeyDown(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            int x = 0, pad = Theme.Px(6);
            var xs = new int[Cols.Length + 1];
            for (int c = 0; c < Cols.Length; c++) { xs[c] = x; x += (int)(Cols[c] * Width); }
            xs[Cols.Length] = Width;
            for (int c = 0; c < Heads.Length; c++) TextRenderer.DrawText(g, Heads[c], Theme.Small, new Rectangle(xs[c] + pad, 0, xs[c + 1] - xs[c] - pad, HeadH), Theme.Muted, one);
            using (var line = new Pen(Theme.Border)) g.DrawLine(line, 0, HeadH - 1, Width, HeadH - 1);
            for (int k = 0; k < Rows.Count; k++)
            {
                CalBlock b = Rows[k];
                int y = HeadH + k * RowH;
                if (k == Selected) using (var s = new SolidBrush(Theme.Select)) g.FillRectangle(s, 0, y, Width, RowH);
                bool hole = b.Kind != "plane";
                string prog = Progress(b);
                string[] v = { b.Id, hole ? Theme.Num(b.Depth, "0.##") : "—", hole ? (b.Kind == "sdh" ? "⌀" : "Φ") + Theme.Num(b.Dia, "0.##") : "—", Theme.Num(b.Height, "0.##"), prog };
                for (int c = 0; c < v.Length; c++)
                    TextRenderer.DrawText(g, v[c], c == 4 ? Theme.Small : Theme.Body, new Rectangle(xs[c] + pad, y, xs[c + 1] - xs[c] - pad, RowH),
                        c == 4 ? (prog.StartsWith("✓") ? Theme.Green : Theme.Muted) : Theme.Text, one);
                using (var line = new Pen(Theme.Grid)) g.DrawLine(line, 0, y + RowH - 1, Width, y + RowH - 1);
            }
            if (Focused) using (var p = new Pen(Theme.Accent)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }

    sealed class CalibWizard : Form
    {
        internal readonly CalibSession S = new CalibSession();
        internal readonly GrabClient Grab = new GrabClient();
        internal readonly WizardSteps Steps = new WizardSteps();
        internal readonly WizardScope Scope = new WizardScope();
        internal readonly WizardGuide Guide = new WizardGuide(), Ring = new WizardGuide();   // Ring：第 ③ 步母材卡片里的位置图
        internal readonly Panel[] Pages = new Panel[4];
        readonly List<Control>[] pageCards = { new List<Control>(), new List<Control>(), new List<Control>(), new List<Control>() };
        internal readonly Label Status = new Label { AutoSize = false, AutoEllipsis = true, Font = Theme.Small, ForeColor = Theme.Muted, TextAlign = ContentAlignment.MiddleLeft };
        internal readonly RButton Back = new RButton { Text = "上一步" }, Next = new RButton { Text = "下一步" };
        internal readonly RButton SaveButton = new RButton { Text = "保存标定档案 (.undtcal)…", Visible = false };
        internal readonly RButton ApplyButton = new RButton { Text = "立即应用到当前仿真", Visible = false };
        internal readonly RButton RateButton = new RButton { Text = "切到 25 MHz（重新配置）", Visible = false };
        // 灯（测试看状态）：第 ① 步只显示设备读回；体检三项的结果在任务行里（这几盏灯不上屏，只存状态）
        internal readonly Lamp LConn = new Lamp("未连接"), LTgc = new Lamp("TGC / DAC 关"), LAvg = new Lamp("检波 / 平均关"), LRaw = new Lamp("原始 RF"), LTx = new Lamp("CTFM 单阵元发射"), LAper = new Lamp("接收孔径");
        internal readonly Lamp LLin = new Lamp("增益步进"), LTim = new Lamp("延迟窗对时"), LNoise = new Lamp("电子噪底"), LGhost = new Lamp("PRF 鬼波");
        internal readonly Lamp LClip = new Lamp("门内不削波"), LLevel = new Lamp("幅值 20–80 %"), LRemount = new Lamp("重耦合极差"), LArrive = new Lamp("到时差 < 1 %（提示）");
        internal readonly Lamp LBgNoise = new Lamp("帧间噪底 / 散斑 RMS"), LBgCount = new Lamp("已采位置");
        // 第 1 步
        internal Segmented Source;                              // 0 直连 TPAC / 1 模拟 / 2 导入文件夹
        TextBox address, probeId, matName;
        Dropdown hardware;
        internal NumBox nEl, pitch, width, f0, bw, elev, first, cl, ct, rho, baseGain, noiseFrames, digitalGain;
        internal Segmented rate;
        Label summary;
        RButton editToggle;
        Control editArea, addressRow, digitalRow;
        internal OnOff logGain;
        internal TaskRow TLin, TTim, TNoise;
        // 第 2 步
        internal BlockTable Table;
        Dropdown preset, bKind;
        internal TextBox bName;
        internal NumBox bDepth, bDia, bHeight, bSide, bStep, hiGain, loGain, holeFrames;
        OnOff bBack;
        WizCard blockCard;
        internal TaskRow THole, TPlane;
        static readonly string[] KindKeys = { "fbh", "sdh", "plane" };
        // 第 3 步
        internal Segmented Batch;
        internal NumBox tgtT, tgtSide, tgtGain, bgN, bgFrames, roi0, roi1, bgGain;
        WizCard bwCard;
        internal TaskRow TBw;
        Label bgLabel;
        // 第 4 步
        Dropdown holdKind;
        internal NumBox holdDepth, holdDia, holdGain, holdFrames;
        internal TaskRow THold;
        TableLayoutPanel sumTable;
        internal AScanView Overlay = new AScanView { EmptyText = "留出盲测：仿真预测 vs 实测（求解后显示）" };
        readonly Label overlayCaption = new Label { Text = "留出盲测波形", AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text },
            overlayLegend = new Label { Text = "实测 黑 · 仿真预测 橙 · 各收发对按预测到时对齐相加", AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted };
        internal FlowLayoutPanel Report = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Panel };
        internal string CalPath;                                // 求解出来的 .undtcal.json
        internal Dictionary<string, object> Doc, Validation;
        string solvedPrint, writtenPrint;                       // 求解时 / 最近写出的清单指纹（#15）
        int manifestVersion, solvedVersion;
        DateTime writtenAt;
        // 采集状态
        readonly Timer live = new Timer { Interval = 300 };
        bool busy, previewing, connected, sceneDirty = true, building = true, solving, closeAfter, bgMode, loadingBlock;
        Dictionary<string, object> target;                      // 预览用的请求（增益、窗、门、mock 位置）
        int page, bwMount, holdMount, bgSel;
        string device = "";                                     // 连上的设备（型号 + 序列号 / mock / import）：进采集的冻结键
        string serial = "";                                     // 真机连上时读到的序列号：写进清单的仪器标识（#5：同型号的两台不能混用一份系统谱）
        readonly Dictionary<CalBlock, int> mounts = new Dictionary<CalBlock, int>();
        // 版面：白色标题栏 | 浅灰底的正文（左栏定宽卡片 + 右栏白色 A 扫面板）| 白色底栏
        readonly Panel body = new Panel { BackColor = Theme.Back }, left = new Panel { BackColor = Theme.Back };
        readonly Surface right = new Surface();
        readonly LampGrid footLamps, readGrid;                  // A 扫下面一排信号灯；设备卡片里的读回灯
        WizCard checkCard;                                      // 第 ① 步「系统体检」：探头示意放它顶上（第 ② 步放「当前试块」顶上）
        readonly CircleButton close = new CircleButton();
        readonly Label title = new Label { Text = "实验标定向导", AutoSize = true, Font = Theme.Head, ForeColor = Theme.Text };
        readonly Action<string> apply;
        /// <summary>导入模式选文件：默认弹文件框；测试换成直接给路径。</summary>
        internal Func<string, string[]> PickFiles;
        /// <summary>模拟模式的真值（null = TpacGrab 的默认）：测试用它造不合格用例。</summary>
        internal Dictionary<string, object> MockTruth = null;
        /// <summary>模拟模式强制某几项读回状态（{"tgc_off": "mismatch"}）：测试读回不符时拦不拦。</summary>
        internal Dictionary<string, object> MockChecks = null;

        // ---------------- 动作和主按钮 ----------------

        /// <summary>页上的一个动作按钮：可见、轮到了（Ready）、做完了（Done）由状态算；每页第一个「可见、轮到、没做完」的是唯一的蓝色主按钮。
        /// 做完的换成柔和浅灰「✓ …」（还能点：重采），其余白底描边。Helper（自动增益、填入、删行……）永远是描边次按钮。</summary>
        sealed class Act
        {
            public RButton B;
            public int Page;
            public Func<string> Text, DoneText;
            public Func<bool> Show, Ready, Done;
            public bool Helper;
        }
        readonly List<Act> acts = new List<Act>();

        RButton MakeAct(int page, Func<string> text, Func<Task> run, Func<bool> done = null, Func<string> doneText = null, Func<bool> ready = null, Func<bool> show = null, bool helper = false)
        {
            var a = new Act { B = new RButton(), Page = page, Text = text, DoneText = doneText ?? (() => "✓ 重采"), Show = show ?? (() => true), Ready = ready ?? (() => true), Done = done ?? (() => false), Helper = helper };
            a.B.Click += async (s, e) => await Do(run);
            acts.Add(a);
            PaintAct(a, 0);
            return a.B;
        }

        RButton Helper(int page, string text, Func<Task> run) { return MakeAct(page, () => text, run, helper: true); }

        static void Style(RButton b, int kind)   // 0 描边次按钮、1 主按钮、2 做完（柔和浅灰）
        {
            b.FillColor = kind == 1 ? Theme.Accent : kind == 2 ? Theme.Fill : Theme.Panel;
            b.TextColor = kind == 1 ? Color.White : kind == 2 ? Theme.Muted : Theme.Text;
            b.BorderColor = kind == 0 ? Theme.Edge : Color.Empty;
            b.Invalidate();
        }

        void PaintAct(Act a, int kind)
        {
            bool done = !a.Helper && a.Done();
            string t = done ? a.DoneText() : a.Text();
            if (a.B.Text != t) { a.B.Text = t; a.B.Size = a.B.GetPreferredSize(Size.Empty); }
            Style(a.B, done ? 2 : kind);
            a.B.Visible = a.Show();
        }

        bool Import { get { return Source.Selected == 2; } }
        int Mount(CalBlock b) { int m; return b != null && mounts.TryGetValue(b, out m) ? m : 0; }
        internal CalBlock Current { get { return S.Blocks.Count == 0 ? null : S.Blocks[Table.Selected]; } }
        string DatasetId { get { return "wizard-" + Path.GetFileName(S.Dir); } }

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
            // 按内容定大小：左栏定宽卡片 + 右栏 A 扫，宽 1360、高 880 就够；大屏上不跟着主窗口铺满（再大只是空白），窄屏贴着主窗口留 24 px 边
            Size = new Size(Math.Max(Theme.Px(1000), Math.Min(Theme.Px(1360), o.Width - Theme.Px(48))), Math.Max(Theme.Px(600), Math.Min(Theme.Px(880), o.Height - Theme.Px(48))));
            Location = new Point(o.Left + (o.Width - Width) / 2, o.Top + (o.Height - Height) / 2);
            S.Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UndtSim", "calib", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            PickFiles = what =>
            {
                using (var d = new OpenFileDialog { Filter = "FMC 单帧 (*.npy;*.mat)|*.npy;*.mat", Multiselect = true, Title = "选「" + what + "」的 .npy / .mat 文件（原地重复帧多选）" })
                    return d.ShowDialog(this) == DialogResult.OK ? d.FileNames : null;
            };
            Controls.AddRange(new Control[] { title, Steps, close, body, Status, Back, Next, SaveButton, ApplyButton, RateButton });
            body.Controls.AddRange(new Control[] { left, right });
            foreach (Control c in new Control[] { this, title }) c.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left && e.Y < Theme.Px(56)) Ios.Drag(this); };
            close.Click += (s, e) => Close();
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
            Steps.Picked += k => Go(k);
            Back.Click += (s, e) => Go(page - 1);
            Next.Click += (s, e) => Go(page + 1);
            SaveButton.Click += (s, e) => SaveAs();
            ApplyButton.Click += (s, e) => Apply();
            RateButton.Click += async (s, e) => await Do(SwitchRate);
            footLamps = new LampGrid(LClip, LLevel, LRemount, LArrive, LBgNoise, LBgCount);
            readGrid = new LampGrid(LTgc, LAvg, LRaw, LTx, LAper) { Cols = 3 };
            footLamps.Grew += Arrange;
            readGrid.Grew += Arrange;
            right.Controls.AddRange(new Control[] { Scope, footLamps, overlayCaption, overlayLegend, Overlay, Report });
            foreach (CalBlock b in Preset(0)) S.Blocks.Add(b);
            Pages[0] = Page1(); Pages[1] = Page2(); Pages[2] = Page3(); Pages[3] = Page4();
            left.Controls.AddRange(Pages);
            Ring.PickedPos += k => { bgSel = k; bgMode = true; Changed(); if (connected && !Import) BeginInvoke(new Action(async () => await Do(() => AimBackground(bgSel)))); };
            live.Tick += async (s, e) => await Preview();
            Resize += (s, e) => Arrange();
            building = false;
            LoadBlock();
            Go(0);
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Ios.RoundWindow(Handle); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); Arrange(); }   // 没显示前子控件的 Visible 都是 false，按钮排不了位
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var p = new Pen(Theme.Border)) { e.Graphics.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1); e.Graphics.DrawLine(p, 0, Theme.Px(56), Width, Theme.Px(56)); e.Graphics.DrawLine(p, 0, Height - Theme.Px(52), Width, Height - Theme.Px(52)); }
        }

        /// <summary>关窗：在采的那组先取消（采集程序帧间停下、关发射），它返回后再关，不中途杀进程；Python 在求解就等它算完（数据都在盘上）。</summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                if (solving) Say("正在求解（Python）：等它算完再关；数据和清单都在 " + S.Dir, Theme.Orange);
                else { closeAfter = true; live.Stop(); Grab.Cancel(); Say("正在停止采集（关发射）…", Theme.Orange); }
            }
            base.OnFormClosing(e);
        }
        protected override void OnFormClosed(FormClosedEventArgs e) { live.Stop(); Grab.Dispose(); base.OnFormClosed(e); }

        // ---------------- 布局 ----------------

        /// <summary>左栏定宽：476 时编辑行挤到卡片边、示意图只有缩略图大，A 扫却占了 830 宽；548 两边都够（右栏 1360 窗口 764、1366×768 窄屏 722）。</summary>
        internal static int LeftWidth { get { return Theme.Px(548); } }

        void Arrange()
        {
            int pad = Theme.Px(16), top = Theme.Px(56), foot = Theme.Px(52), sp = Theme.Px(14), lw = LeftWidth;
            title.Location = new Point(Theme.Px(20), (top - title.Height) / 2);
            close.Location = new Point(Width - pad - close.Width, (top - close.Height) / 2);
            int m = Math.Max(title.Right, Width - close.Left) + Theme.Px(24);   // 步骤条两边留一样宽：整条在窗口正中
            Steps.Bounds = new Rectangle(m, (top - Steps.Height) / 2, Math.Max(10, Width - 2 * m), Steps.Height);
            body.Bounds = new Rectangle(1, top + 1, Width - 2, Height - top - foot - 1);
            int h = body.Height - 2 * pad;
            left.Bounds = new Rectangle(pad, pad, lw, h);
            right.Bounds = new Rectangle(2 * pad + lw, pad, body.Width - 3 * pad - lw, h);
            foreach (Panel p in Pages) p.Bounds = new Rectangle(0, 0, lw, h);
            LayoutPage(page, lw, h);
            // 右栏：第 ④ 步求解完（结果对应现在的清单）是体检单；其余是实时 A 扫 + 一排信号灯（第 ① 步的读回灯在设备卡片里）
            bool report = page == 3 && Fresh;
            Scope.Visible = !report;
            Overlay.Visible = Report.Visible = overlayCaption.Visible = overlayLegend.Visible = report;
            int rw = right.Width - 2 * sp;
            // 体检单的位置不管显不显示都排好：求解完 ShowReport 按 Report 的宽度切两张卡片，那时还没轮到它显示
            overlayCaption.Location = new Point(sp, sp);
            overlayLegend.Location = new Point(right.Width - sp - overlayLegend.Width, overlayCaption.Bottom - overlayLegend.Height);
            Overlay.Bounds = new Rectangle(sp, overlayCaption.Bottom + Theme.Px(8), rw, Math.Min(Theme.Px(220), h * 36 / 100));
            Report.Bounds = new Rectangle(sp, Overlay.Bottom + Theme.Px(14), rw, right.Height - sp - Overlay.Bottom - Theme.Px(14));
            if (report)
            {
                footLamps.Visible = false;
                right.Rule = 0;
            }
            else
            {
                footLamps.Shown = FootLamps();
                int lh = footLamps.Fit(rw);
                footLamps.Visible = lh > 0;
                footLamps.Location = new Point(sp, right.Height - sp - lh);
                right.Rule = lh > 0 ? footLamps.Top - Theme.Px(10) : 0;
                Scope.Bounds = new Rectangle(sp, sp, rw, (lh > 0 ? right.Rule - Theme.Px(10) : right.Height - sp) - sp);
            }
            right.Invalidate();
            int by = Height - foot + (foot - Theme.CtlH) / 2, x = Width - pad;
            foreach (RButton b in new[] { Next, Back, ApplyButton, SaveButton, RateButton })
            {
                b.Size = b.GetPreferredSize(Size.Empty);
                if (!b.Visible) continue;
                x -= b.Width;
                b.Location = new Point(x, by);
                x -= Theme.Px(8);
            }
            Status.Bounds = new Rectangle(Theme.Px(20), Height - foot + 1, Math.Max(10, x - Theme.Px(28)), foot - 2);   // 上下各让 1 px：不盖住底栏的分隔线和窗口边框
        }

        /// <summary>一页的卡片自上而下排：先按宽裕的间距；放不下（窄屏）换紧凑的；还放不下（要出竖向滚动条）就按扣掉滚动条的宽度再排。
        /// 排完还空着就让这页的示意图（探头侧视 92 → 168、采集位置图 128 → 228）长高把空白吃掉：卡片不挤在上面、下面空一大块。返回占了多高。</summary>
        int LayoutPage(int k, int w, int h)
        {
            Panel p = Pages[k];
            bool roomy = true;
            Func<int, int> place = cw =>
            {
                int y = 0, gap = Theme.Px(roomy ? 16 : 12);
                foreach (Control c in pageCards[k])
                {
                    var card = c as WizCard;
                    if (card != null && !Listed(card)) continue;
                    int ch = card != null ? card.Fit(cw, roomy) : c.GetPreferredSize(Size.Empty).Height;
                    c.Location = new Point(0, y - p.VerticalScroll.Value);
                    y += ch + gap;
                }
                return y - gap;
            };
            WizardGuide g = k == 2 ? Ring : k < 2 ? Guide : null;
            var host = g != null && g.Parent != null ? g.Parent.Parent as WizCard : null;
            if (host == null || !pageCards[k].Contains(host) || !Listed(host)) g = null;
            int g0 = Theme.Px(g == Ring ? 128 : 92), gMax = Theme.Px(g == Ring ? 228 : 168);
            if (g != null) g.Height = g0;
            p.SuspendLayout();
            int used = place(w);
            if (used > h) { roomy = false; used = place(w); }
            if (used > h) used = place(w - SystemInformation.VerticalScrollBarWidth - Theme.Px(4));
            else if (g != null && used < h) { g.Height = Math.Min(gMax, g0 + h - used); used = place(w); }
            p.ResumeLayout();
            return used;
        }

        readonly HashSet<WizCard> hidden = new HashSet<WizCard>();
        bool Listed(WizCard c) { return !hidden.Contains(c); }
        void ShowCard(WizCard c, bool on) { if (on) hidden.Remove(c); else hidden.Add(c); c.Visible = on; }

        /// <summary>A 扫下面的信号灯：只放这一步看得懂的。第 ① 步没有（读回灯在设备卡片里、体检结果在任务行里）；母材只看削波、噪底 / 散斑、已采位置。</summary>
        Lamp[] FootLamps()
        {
            if (page == 0) return new Lamp[0];
            if (page == 2 && bgMode) return new[] { LClip, LBgNoise, LBgCount };
            if (page == 3) return new[] { LClip, LLevel };
            return new[] { LClip, LLevel, LRemount, LArrive };
        }

        internal void Go(int k)
        {
            if (k < 0 || k > 3) return;
            page = k;
            Steps.Current = k;
            for (int i = 0; i < 4; i++) Pages[i].Visible = i == k;
            target = null;
            Scope.Clear();
            Scope.Caption = k == 0 ? "第 1 行试块的底面 / 台阶面" : "";
            LClip.Set(0, "门内不削波"); LLevel.Set(0, "幅值 20–80 %"); LArrive.Set(0, "到时差 < 1 %（提示）");   // 上一步留下的读数不带过来
            // 探头示意只有一个：第 ① 步在「系统体检」卡片顶上，第 ② 步在「当前试块」卡片顶上
            WizCard host = k == 0 ? checkCard : k == 1 ? blockCard : null;
            if (host != null && Guide.Parent != host.Body) { host.Body.Controls.Add(Guide); host.Body.Controls.SetChildIndex(Guide, 0); }
            if (k == 0) Guide.Show(WizardGuide.Kind.Hold, "探头按在任一试块的强回波上不动，约 2 分钟");
            if (k == 1) ShowBlock();
            if (k == 2) ShowTarget();
            if (k == 3) ShowHoldout();
            Say(k == 0 ? "选采集源并连接，然后做 3 项体检" : k == 1 ? "逐块采集：高增益采孔，低增益采台阶面 / 底波，各重耦合 3 次" :
                k == 2 ? "目标件：同批沿用参考块，不同批独立标定（底波 + 母材多位置）" : "可选：采留出缺陷；然后开始求解", Theme.Muted);
            Sync();
        }

        void Say(string text, Color c) { Status.Text = text; Status.ForeColor = c; }

        // 行：灰字名字 + 控件 + 单位
        static Control Row(params object[] items)
        {
            var r = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, Theme.Px(1), 0, Theme.Px(3)), BackColor = Theme.Panel };   // GrowOnly（默认）缩不到 200×100 以下，任务行之间会空出一大截
            foreach (object o in items)
            {
                Control c = o as Control ?? new Label { Text = (string)o, AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(6), Theme.Px(6), 0) };   // 雅黑的汉字在行框里偏上：下移到和输入框里的数字同一条中线（放大截图量过）
                if (o is Control && !(c is Label)) c.Margin = c is Tip ? new Padding(0, Theme.Px(5), Theme.Px(8), 0) : c is OnOff ? new Padding(0, Theme.Px(4), Theme.Px(10), 0)   // Label（Text2）保留自己的下移
                    : c is Lamp ? new Padding(Theme.Px(4), (Theme.CtlH - c.Height) / 2, Theme.Px(8), 0) : new Padding(0, 0, Theme.Px(8), 0);
                r.Controls.Add(c);
            }
            return r;
        }
        static Control Box(TextBox b, int w) { return new Field(b) { Width = Theme.Px(w), Height = Theme.CtlH }; }
        NumBox Num(double v, double min, double max, bool integer = false)
        {
            var n = new NumBox(v) { Min = min, Max = max, Integer = integer };
            n.ValueChanged += (s, e) => Changed();
            return n;
        }
        static Label Text2(string t, Color c, Font f = null) { return new Label { Text = t, AutoSize = true, Font = f ?? Theme.Body, ForeColor = c, Margin = new Padding(0, Theme.Px(6), Theme.Px(8), 0) }; }
        static Panel Wrap() { return new Panel { BackColor = Theme.Back, AutoScroll = true }; }

        void AddCards(int k, params Control[] cards) { pageCards[k].AddRange(cards); Pages[k].Controls.AddRange(cards); }

        /// <summary>跑一个采集 / 求解动作：期间暂停预览；失败在状态条写红字（采集程序、Python 给的原因原样显示），不弹窗、不崩。</summary>
        internal async Task<bool> Do(Func<Task> act)
        {
            if (busy) return false;
            busy = true;
            foreach (NumBox n in AllNum()) n.Commit();
            try { await act(); return true; }
            // 和外部进程（采集程序、Python）打交道的边界：它们的任何失败——报错、超时、被取消、进程没了——都变成状态条上的一行红字，向导不崩
            catch (Exception e)
            { Say(e.Message.Split('\n')[0], Theme.Red); AppendError(e.Message); return false; }
            finally
            {
                busy = false;
                if (!IsDisposed) Changed();
                if (closeAfter && !IsDisposed) BeginInvoke(new Action(Close));
            }
        }

        internal string LastError = "";
        internal bool Busy { get { return busy; } }
        void AppendError(string m) { LastError = m; }
        IEnumerable<NumBox> AllNum() { return new[] { nEl, pitch, width, f0, bw, elev, first, cl, ct, rho, baseGain, noiseFrames, digitalGain, bDepth, bDia, bHeight, bSide, bStep, hiGain, loGain, holeFrames, tgtT, tgtSide, tgtGain, bgN, bgFrames, roi0, roi1, bgGain, holdDepth, holdDia, holdGain, holdFrames }.Where(n => n != null); }

        // ---------------- 状态：读界面、作废、刷新 ----------------

        /// <summary>界面上任何参数变了：读进数据集 → 依赖变了的采集组作废 → 刷新状态和主按钮。</summary>
        void Changed()
        {
            if (building || IsDisposed) return;
            ReadSetup();
            ReadTarget();
            Expire();
            Sync();
        }

        static string N(double v) { return CalibPython.Num(v); }

        /// <summary>一组采集依赖的参数（现在的值）。采集时冻结在 a.Key 里；对不上就是之后改过（#5）。</summary>
        string KeyOf(CalAcq a)
        {
            string sys = string.Join("|", Source.Selected, S.Instrument, device, S.ProbeId, S.Elements, S.FirstElement, N(S.Pitch), N(S.Width), N(S.F0), N(S.Bw), N(S.Elevation));   // 探头 ID 也在内（#5：同规格换一只探头，旧组作废）
            switch (a.Purpose)
            {
                case "tgt-bw": return sys + "|" + N(S.TargetT) + "|" + N(S.TargetSide) + "|" + S.SameBatch;
                case "bg": return sys + "|" + N(S.RoiZ0) + "|" + N(S.RoiZ1) + "|" + S.SameBatch;
                case "hold": return sys + "|" + S.Holdout.Geometry + "|" + N(S.TargetT) + "|" + N(S.TargetSide) + "|" + S.SameBatch;
                default: return sys + "|" + (S.Blocks.Contains(a.Block) ? a.Block.Geometry : "（这一行删了）");
            }
        }

        void Expire()
        {
            List<CalAcq> gone = S.Acqs.Where(a => KeyOf(a) != a.Key).ToList();
            if (gone.Count == 0) return;
            foreach (CalAcq a in gone) S.Remove(a.Group);
            Say("参数改了：" + gone.Count + " 组采集作废（" + string.Join("、", gone.Take(3).Select(a => a.Group)) + (gone.Count > 3 ? " …" : "") + "），要重采；原文件还在数据目录里", Theme.Orange);
        }

        /// <summary>刷新各页的状态字、任务行、主按钮、保存 / 应用（求解结果过期就变灰）。</summary>
        void Sync()
        {
            if (building || IsDisposed) return;
            summary.Text = S.ProbeId + " · " + S.Elements + " 阵元 · " + Theme.Num(S.F0 / 1e6, "0.##") + " MHz · " + (rate.Selected == 0 ? "50" : "25") + " MHz 采样 · " + S.MaterialName;
            addressRow.Visible = Source.Selected == 0;
            digitalRow.Visible = Import;
            digitalGain.Enabled = logGain.On;
            Func<Lamp, int> st = l => l.State == 1 ? 2 : l.State == 2 ? 4 : l.State == 3 ? 3 : 0;
            TLin.Set(st(LLin), LLin.State == 0 ? "" : LLin.Text);
            TTim.Set(st(LTim), LTim.State == 0 ? "" : LTim.Text);
            int nz = LNoise.State == 0 ? 0 : LGhost.State == 0 ? (LNoise.State == 3 ? 3 : 1) : Math.Max(st(LNoise), st(LGhost)) == 3 ? 3 : Math.Max(st(LNoise), st(LGhost));
            TNoise.Set(nz, LNoise.State == 0 ? "" : LNoise.Text + (LGhost.State == 0 ? "" : " · " + LGhost.Text));
            SyncBlock();
            SyncTarget();
            SyncSolve();
            Emphasize();
            Arrange();
        }

        void Emphasize()
        {
            Act primary = acts.FirstOrDefault(a => a.Page == page && !a.Helper && a.Show() && a.Ready() && !a.Done());
            foreach (Act a in acts) PaintAct(a, a == primary ? 1 : 0);
            bool fresh = Fresh;
            Style(Next, primary == null && page < 3 ? 1 : 0);
            Style(Back, 0);
            Style(SaveButton, 0);
            Style(ApplyButton, page == 3 && fresh ? 1 : 0);
            Style(RateButton, 0);
            Back.Visible = page > 0;
            Next.Visible = page < 3;
            SaveButton.Visible = ApplyButton.Visible = page == 3 && CalPath != null;
            SaveButton.Enabled = ApplyButton.Enabled = fresh;
        }

        /// <summary>排版自查（UiSmokeTest 在各页、各尺寸调）：左栏 / 右栏 / 底栏里看得见的控件没有横向出界（出界就是被截断），
        /// 状态条不压按钮，屏上最多一个蓝色主按钮。没问题返回 null。</summary>
        internal string LayoutCheck()
        {
            Application.DoEvents();
            Func<Control, string> walk = null;
            walk = c =>
            {
                foreach (Control k in c.Controls)
                {
                    if (!k.Visible) continue;
                    int room = c.ClientSize.Width;   // 自动大小的流式行会长到装下孩子：它自己出没出界在上一层查
                    if (k.Right > room + 1 && !(c is FlowLayoutPanel && ((FlowLayoutPanel)c).AutoSize)) return (k.Name.Length > 0 ? k.Name : k.GetType().Name + "「" + k.Text + "」") + " 出界 " + (k.Right - room) + " px（在 " + c.GetType().Name + "「" + c.Text + "」里）";
                    if (k is TaskRow && k.Height > Theme.Px(24) + Theme.CtlH + Theme.Px(12)) return "任务行比两行内容高 " + k.Height + " px（流式面板没贴紧内容）";
                    string r = walk(k);
                    if (r != null) return r;
                }
                return null;
            };
            foreach (Control root in new Control[] { left, right })
            {
                string r = walk(root);
                if (r != null) return r;
            }
            foreach (Control c in Pages.Where(p => p.Visible).SelectMany(p => p.Controls.Cast<Control>()))
                if (c.Visible && c.Right > Pages[page].ClientSize.Width + 1) return c.GetType().Name + " 比左栏宽 " + (c.Right - Pages[page].ClientSize.Width) + " px";
            if (Pages[page].HorizontalScroll.Visible) return "左栏出了横向滚动条";
            foreach (RButton b in new[] { Next, Back, ApplyButton, SaveButton, RateButton }) if (b.Visible && b.Left < Status.Right) return "状态条压到按钮「" + b.Text + "」";
            var blue = new List<string>();
            Action<Control> scan = null;
            scan = c => { foreach (Control k in c.Controls) { if (!k.Visible) continue; var b = k as RButton; if (b != null && b.FillColor == Theme.Accent) blue.Add(b.Text); scan(k); } };
            scan(this);
            if (blue.Count > 1) return "屏上有 " + blue.Count + " 个蓝色主按钮：" + string.Join("、", blue);
            return null;
        }

        /// <summary>屏上的蓝色主按钮（没有返回 null）。</summary>
        internal RButton Primary
        {
            get
            {
                RButton found = null;
                Action<Control> scan = null;
                scan = c => { foreach (Control k in c.Controls) { if (!k.Visible) continue; var b = k as RButton; if (b != null && b.FillColor == Theme.Accent) found = b; scan(k); } };
                scan(this);
                return found;
            }
        }

        internal bool Connected { get { return connected; } }

        /// <summary>求解结果还对应现在的数据集（清单指纹没变）。</summary>
        internal bool Fresh { get { return CalPath != null && solvedPrint != null && solvedPrint == S.Fingerprint(DatasetId); } }

        // ---------------- 第 1 步：连接 + 系统体检 ----------------

        Panel Page1()
        {
            Panel p = Wrap();
            Pages[0] = p;
            Source = new Segmented("直连 TPAC", "模拟", "导入文件夹");
            Source.Changed += k => { Disconnect(); Changed(); };
            address = new TextBox { Text = "192.168.1.11:5001" };
            hardware = new Dropdown(new[] { "OEMPAmini", "OEMPAmax", "OEMPA1", "OEMPA2" }, 0);
            hardware.Changed += k => Changed();
            probeId = new TextBox { Text = "probe" };
            probeId.LostFocus += (s, e) => Changed();
            nEl = Num(16, 1, 128, true); first = Num(0, 0, 127, true); pitch = Num(0.6, 0.05, 5); width = Num(0.5, 0.05, 5); f0 = Num(5, 0.2, 25); bw = Num(70, 10, 150); elev = Num(10, 0.5, 50);
            rate = new Segmented("50 MHz", "25 MHz");
            rate.Changed += k => Changed();
            matName = new TextBox { Text = "steel" };
            matName.LostFocus += (s, e) => Changed();
            cl = Num(5900, 1000, 12000); ct = Num(3230, 0, 8000); rho = Num(7850, 500, 25000);
            baseGain = Num(20, -20, 100); noiseFrames = Num(32, 2, 1000, true); digitalGain = Num(0, -40, 80);
            summary = Text2("", Theme.Text);
            editArea = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Theme.Panel, Margin = new Padding(0, 0, 0, Theme.Px(4)), Visible = false };
            editArea.Controls.AddRange(new[]
            {
                Row("编号", Box(probeId, 92), "阵元数", Box(nEl, 40), "起始阵元", Box(first, 40)),
                Row("间距", Box(pitch, 44), "阵元宽", Box(width, 44), "阵元长", Box(elev, 44), "mm"),
                Row("中心频率", Box(f0, 44), "MHz", "带宽", Box(bw, 40), "%", "采样", rate),
                Row("材料", Box(matName, 64), "cL", Box(cl, 50), "cT", Box(ct, 50), "ρ", Box(rho, 50)),
            });
            editToggle = new RButton { Text = "修改参数…" };
            Style(editToggle, 0);
            editToggle.Size = editToggle.GetPreferredSize(Size.Empty);
            editToggle.Click += (s, e) => { editArea.Visible = !editArea.Visible; editToggle.Text = editArea.Visible ? "收起参数" : "修改参数…"; editToggle.Size = editToggle.GetPreferredSize(Size.Empty); Arrange(); };
            addressRow = Row("地址", Box(address, 130), "型号", hardware);
            logGain = new OnOff();
            logGain.Changed += Sync;
            digitalRow = Row("按记录填增益", logGain, "数字", Box(digitalGain, 44), "dB", new Tip(() => "关着：增益只认文件头，没记增益的文件拒收。\n打开：文件头没记的按操作记录填，模拟增益取每一步的增益框、数字增益取这里，记为 operator_log（不冒充文件头）"));
            var readHead = Text2("设备读回", Theme.Muted, Theme.Small);
            readHead.Margin = new Padding(0, Theme.Px(6), 0, Theme.Px(2));
            var card1 = new WizCard("设备连接",
                Row(Source), addressRow, digitalRow,
                Row(summary, editToggle), editArea,
                Row(MakeAct(0, () => "连接并锁定", Connect, () => connected, () => "✓ 重新连接"), LConn),
                readHead, readGrid);
            card1.Sub = "接触式纵波";
            TLin = new TaskRow(1, "增益线性", Text2("起始增益", Theme.Muted, Theme.Small), Box(baseGain, 44), Text2("dB", Theme.Muted, Theme.Small),
                MakeAct(0, () => "采 3 档（各差 6 dB）", CheckLinearity, () => LLin.State == 1 || LLin.State == 2, ready: () => connected));
            TTim = new TaskRow(2, "延迟窗对时", MakeAct(0, () => "采 2 次（起点差 10 µs）", CheckTiming, () => LTim.State == 1 || LTim.State == 2, ready: () => connected));
            TNoise = new TaskRow(3, "电子噪底与鬼波", Text2("帧数", Theme.Muted, Theme.Small), Box(noiseFrames, 44),
                MakeAct(0, () => "原地连采", CheckNoise, () => LNoise.State == 1 || LNoise.State == 2, ready: () => connected),
                MakeAct(0, () => "PRF 减半检查", CheckGhost, () => LGhost.State == 1 || LGhost.State == 2, () => "✓ 重查", () => connected));
            Guide.Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(12));   // 高度在 LayoutPage 里按左栏的空给
            checkCard = new WizCard("系统体检", Guide, TLin, TTim, TNoise) { Sub = "3 项 · 增益、对时、噪底" };
            AddCards(0, card1, checkCard);
            return p;
        }

        void ReadSetup()
        {
            S.Elements = (int)nEl.Value; S.FirstElement = (int)first.Value; S.Pitch = pitch.Value / 1e3; S.Width = width.Value / 1e3; S.F0 = f0.Value * 1e6; S.Bw = bw.Value / 100; S.Elevation = elev.Value / 1e3;
            S.ProbeId = probeId.Text.Trim().Length > 0 ? probeId.Text.Trim() : "probe";
            S.MaterialName = matName.Text.Trim().Length > 0 ? matName.Text.Trim() : "steel";
            S.Cl = cl.Value; S.Ct = ct.Value; S.Rho = rho.Value;
            S.Instrument = Source.Selected == 1 ? "TpacGrab mock" : "TPAC " + hardware.Item(hardware.Selected) + (serial.Length > 0 ? " SN " + serial : "");
        }

        /// <summary>换采集源：断开（下次重新连接）、解锁探头参数。</summary>
        void Disconnect()
        {
            live.Stop();
            connected = false;
            target = null;
            serial = "";
            Grab.Dispose();
            foreach (Control c in new Control[] { address, hardware, probeId, nEl, first, pitch, width, f0, bw, elev, rate }) c.Enabled = true;
            foreach (Lamp l in new[] { LTgc, LAvg, LRaw, LTx, LAper }) l.Set(0);
            LConn.Set(0, "未连接");
        }

        Dictionary<string, object> ProbeReq(int pointFactor)
        {
            return new Dictionary<string, object>
            {
                { "probe", new Dictionary<string, object> { { "n_el", S.Elements }, { "pitch", S.Pitch }, { "width", S.Width }, { "f0", S.F0 }, { "bw", S.Bw }, { "elevation", S.Elevation }, { "first_element", S.FirstElement } } },
                { "point_factor", pointFactor },
            };
        }

        internal async Task Connect()
        {
            ReadSetup();
            connected = false;
            Directory.CreateDirectory(S.Dir);
            Grab.Start(Source.Selected == 1);
            if (Import)
            {
                device = "import";
                LConn.Set(1, "导入文件夹（不连设备）");
                foreach (Lamp l in new[] { LTgc, LAvg, LRaw, LTx, LAper }) l.Set(2);   // 没法读回：由文件头和操作记录保证
                connected = true;
                Say("导入模式：每一步点采集时选对应的 .npy / .mat 文件；数据拷进 " + S.Dir, Theme.Muted);
                return;
            }
            await Precheck();
            sceneDirty = true;
            await SyncScene();
            var info = await Grab.Send("connect", new Dictionary<string, object> { { "address", address.Text.Trim() }, { "hardware", hardware.Item(hardware.Selected) } });
            device = Grab.Mock ? "mock" : UndtJson.Str(info, "hardware") + " " + UndtJson.Str(info, "serial");
            serial = Grab.Mock ? "" : UndtJson.Str(info, "serial") ?? "";
            ReadSetup();
            await Grab.Send("configure", ProbeReq(rate.Selected + 1));
            await ReadBack();
            LConn.Set(1, (Grab.Mock ? "模拟设备" : UndtJson.Str(info, "hardware") + " " + UndtJson.Str(info, "serial")) + " 已连接");
            connected = true;
            foreach (Control c in new Control[] { address, hardware, probeId, nEl, first, pitch, width, f0, bw, elev, rate }) c.Enabled = false;   // 锁死非增益参数
            await Aim(S.Blocks[0], S.Blocks[0].Height, baseGain.Value);
            live.Start();
            Say("已连接并锁定探头、采样率、CTFM 单阵元发射；只允许改增益和采集窗", Theme.Green);
        }

        /// <summary>设备读回三态（#1）：confirmed 绿、unsupported（设备没有读回接口）橙、mismatch（读回和设置明确不符）红——有红的就不算连上、不许正式采集。</summary>
        async Task ReadBack()
        {
            var st = await Grab.Send("status");
            object ck = UndtJson.Get(st, "checks");
            var bad = new List<string>();
            Action<Lamp, string, string> one = (l, key, name) =>
            {
                object c = UndtJson.Get(ck, key);
                string s = UndtJson.Str(c, "state"), note = UndtJson.Str(c, "note");
                l.Set(s == "confirmed" ? 1 : s == "mismatch" ? 3 : 2, name + (s == "confirmed" ? "" : s == "mismatch" ? "（读回不符）" : s == "unsupported" ? "（不能读回）" : "（没读回）"));
                if (s == "mismatch") bad.Add(name + (string.IsNullOrEmpty(note) ? "" : "：" + note));
            };
            one(LTgc, "tgc_off", "TGC / DAC 关"); one(LAvg, "averaging_off", "检波 / 平均关"); one(LRaw, "raw_rf", "原始 RF"); one(LTx, "ctfm_tx1", "CTFM 单阵元发射"); one(LAper, "rx_aperture", "接收孔径");
            var lit = new[] { "tgc_off", "averaging_off", "raw_rf", "ctfm_tx1", "rx_aperture" };   // 没灯的（采集窗、高压……）不符也拦
            foreach (var kv in (ck as Dictionary<string, object>) ?? new Dictionary<string, object>())
                if (!lit.Contains(kv.Key) && UndtJson.Str(kv.Value, "state") == "mismatch") bad.Add(kv.Key + (UndtJson.Str(kv.Value, "note") is string n && n.Length > 0 ? "：" + n : ""));
            if (bad.Count > 0)
            {
                connected = false;
                live.Stop();
                LConn.Set(3, "读回不符：不能采集");
                throw new InvalidOperationException("设备读回和设置不符，不能正式采集：" + string.Join("；", bad));
            }
        }

        /// <summary>连接前预检（#2）：每种要采的回波（各试块、目标件底波、留出孔、母材背景框）各自一个采集窗，按现在的采样率装不装得下；
        /// 50 MHz 装不下、25 MHz 装得下就先改成 25 MHz（连上之后采样率锁死）。</summary>
        async Task Precheck()
        {
            ReadTarget();
            var spans = S.Blocks.Select(b => new[] { b.Kind == "plane" ? b.Height : b.Depth, Math.Max(b.Height, b.Step) }).ToList();
            spans.Add(new[] { S.TargetT, S.TargetT });
            spans.Add(new[] { S.Holdout.Depth, S.TargetT });
            spans.Add(new[] { S.RoiZ0, S.RoiZ1 });
            bool need25 = false;
            string tooLong = null;
            foreach (double[] z in spans)
            {
                double a = Math.Max(0, S.Time(z[0]) - 6e-6), b = S.Time(z[1]) + 6e-6;
                var w = await Grab.Send("window", new Dictionary<string, object> { { "t_s", new[] { a, b } }, { "margin_s", 0.0 }, { "point_factor", rate.Selected + 1 } });
                if ((bool)w["fits"]) continue;
                if (UndtJson.Get(w, "suggest_point_factor") != null) need25 = true;
                else tooLong = Theme.Num(z[0], "0.#") + "–" + Theme.Num(z[1], "0.#") + " mm";
            }
            if (need25 && rate.Selected == 0)
            {
                rate.Selected = 1;
                Say("最深的回波 50 MHz 一个采集窗装不下：连接前已改成 25 MHz", Theme.Orange);
            }
            if (tooLong != null) Say("深度 " + tooLong + " 25 MHz 也装不下一个采集窗：到那一步要缩小范围分两次采", Theme.Orange);
        }

        /// <summary>已连接时受控切到 25 MHz（#2）：停发射、按 25 MHz 重新配置并读回核对；已采的数据照样有效（记录里各带自己的采样率）。</summary>
        internal async Task SwitchRate()
        {
            live.Stop();
            await Grab.Send("stop");
            await Grab.Send("configure", ProbeReq(2));
            await ReadBack();
            rate.Set(1);
            RateButton.Visible = false;
            connected = true;
            Say("已切到 25 MHz（设备重新配置并读回核对）；之前 50 MHz 采的数据照样有效", Theme.Green);
            if (page == 1 && Current != null) await AimBlock(Current); else if (page == 2) await AimTarget();
            live.Start();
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
            var scene = new Dictionary<string, object>
            {
                { "truth", MockTruth ?? new Dictionary<string, object> { { "f0_scale", 0.93 }, { "bw", 0.6 }, { "delay_s", 3e-7 }, { "ripple", 0.2 }, { "counts_per_unit", 3e6 }, { "noise_input_rms", 0.03 }, { "adc_noise_rms", 0.4 }, { "coupling_sd_db", 0.3 }, { "seed", 1 } } },
                { "materials", new Dictionary<string, object> { { "ref", mat(S.Cl * 0.997, 0.02, 0.02, 0.997) }, { "target", mat(S.Cl * 0.99, 0.03, 0.04, 0.99) } } },
                { "specimens", sp },
            };
            if (MockChecks != null) scene["checks"] = MockChecks;
            await Grab.Send("scene", scene);
            sceneDirty = false;
        }

        static Dictionary<string, object> Place(string specimen, double xMm = 0, double yMm = 0, int mount = 0)
        {
            return new Dictionary<string, object> { { "specimen", specimen }, { "x_m", xMm / 1e3 }, { "y_m", yMm / 1e3 }, { "mount", mount } };
        }

        /// <summary>按要看的深度范围算延迟窗（设备最大点数由采集程序给）。装不下：50 MHz 下能靠 25 MHz 装下就亮出「切到 25 MHz」按钮（受控重新配置），否则让缩小范围。</summary>
        Task<double[]> Window(double zFromMm, double zToMm, double marginS = 6e-6)
        {
            return WindowT(S.Time(zFromMm), S.Time(zToMm), marginS, "深度 " + Theme.Num(zFromMm, "0.#") + "–" + Theme.Num(zToMm, "0.#") + " mm 的回波");
        }

        /// <summary>按到时范围 t0 ~ t1（s）前后各留 marginS 开延迟窗。</summary>
        async Task<double[]> WindowT(double t0, double t1, double marginS, string what)
        {
            double a = Math.Max(0, t0 - marginS), b = t1 + marginS;
            if (Import) return new[] { a, b - a };
            var w = await Grab.Send("window", new Dictionary<string, object> { { "t_s", new[] { a, b } }, { "margin_s", 0.0 } });
            if (!(bool)w["fits"])
            {
                bool can25 = UndtJson.Get(w, "suggest_point_factor") != null && rate.Selected == 0;
                if (can25) { RateButton.Visible = true; Arrange(); }
                throw new InvalidOperationException(what + "一个采集窗装不下（设备最多 " + UndtJson.Num(w, "points").ToString("0") + " 点）：" +
                    (can25 ? "点右下「切到 25 MHz」重新配置（已采的数据照样有效）" : "缩小深度范围，分两次采"));
            }
            return new[] { UndtJson.Num(w, "start_s"), UndtJson.Num(w, "range_s") };
        }

        /// <summary>门的后沿（#13）：峰后 2.5 µs，但不越过最早侧壁波的护栏线；护栏线内连一个脉冲（1 / 带宽）都装不下，这个位置就不能做定量（不再硬留 0.4 µs 放行）。</summary>
        double GateEnd(double te, double side)
        {
            if (double.IsInfinity(side)) return te + 2.5e-6;
            double avail = side - 0.3e-6, need = 1 / (S.Bw * S.F0);   // 回波起跳约在峰前 0.3 µs，护栏线 = 起跳 + side
            if (avail < need)
                throw new InvalidOperationException("侧壁太近：最早侧壁波只比回波晚 " + Theme.Num(avail * 1e6, "0.00") + " µs，门里装不下一个完整脉冲（要 ≥ " + Theme.Num(need * 1e6, "0.00") + " µs）：这个位置不能用于定量（换离侧壁远的位置或更宽的试块）");
            return te + Math.Min(2.5e-6, avail);
        }

        /// <summary>按名义声速的预测到时定的门：前后各放 3 %（手册声速的误差）再留 1.5 / 2.5 µs，不越过护栏线。导入模式、和同一窗里第二个特征（底面）用它。</summary>
        double[] NominalGate(double depthMm, double sideMm)
        {
            double tp = S.Time(depthMm), side = S.SideDelay(depthMm, sideMm);
            double end = double.IsInfinity(side) ? tp + 0.03 * tp + 2.5e-6 : Math.Min(tp + 0.03 * tp + 2.5e-6, GateEnd(tp, side));
            return new[] { 0.97 * tp - 1.5e-6, end };
        }

        /// <summary>把预览对准一块试块上某个深度的回波：算窗，预览一帧，在预测到时 ±3 %（至少 ±1 µs）里找峰，门 = 峰前 1.5 µs 到 GateEnd；
        /// more：同一窗里另外要验收的特征（台阶面那组的底面），按名义到时加门。</summary>
        async Task Aim(CalBlock b, double depthMm, double gain, string specimen = null, double zTo = double.NaN, double sideMm = double.NaN, int mount = 0, double[] more = null)
        {
            if (!connected) throw new InvalidOperationException("先在第 ① 步连接（或选导入文件夹）");   // 读回不符没连上时，对准这一步就拦（不等到采集）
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
            Scope.Clear();
            Scope.Guard = double.IsInfinity(side) ? double.NaN : te - 0.3e-6 + side;   // 先画护栏线：门放不下时也看得到为什么
            var gates = new List<double[]> { new[] { te - 1.5e-6, GateEnd(te, side) } };
            if (more != null) gates.Add(more);
            target["gate_s"] = gates[0];
            if (gates.Count > 1) target["gates_s"] = gates.Skip(1).ToList();   // 只放附加的门（#11：首门再传一遍，采集程序就多攒一份门内数据）
            target["_te"] = te; target["_tp"] = tp;
            Scope.GateFrom = gates[0][0]; Scope.GateTo = gates[0][1];
            Scope.Extra.AddRange(gates.Skip(1));
            Show(r);
        }

        double[] AimGate { get { return target == null ? null : (double[])target["gate_s"]; } }

        /// <summary>采到的窗盖不住验收用的门时说明原因（#2：缺的样点求解端当零，结果照样出来，看不出错）；盖得住返回 null。窗 = t0 起 ascan 那么多点。</summary>
        static string Uncovered(Dictionary<string, object> r, List<double[]> gates)
        {
            int n = (UndtJson.Arr(r, "ascan") ?? new object[0]).Length;
            double t0 = UndtJson.Num(r, "t0_s"), dt = UndtJson.Num(r, "dt_s"), t1 = t0 + (n - 1) * dt;
            Func<double, string> us = t => Theme.Num(t * 1e6, "0.00");
            foreach (double[] g in gates)
                if (n > 1 && (g[0] < t0 - dt / 2 || g[1] > t1 + dt / 2))
                    return "采到的窗 " + us(t0) + "–" + us(t1) + " µs 盖不住要的 " + us(g[0]) + "–" + us(g[1]) + " µs（缺的部分没采到）";
            return null;
        }

        static bool Clipped(Dictionary<string, object> r)
        {
            object m = UndtJson.Get(r, "metrics") ?? r;
            if (UndtJson.Num(m, "clip_gate", 0) > 0) return true;
            foreach (object g in UndtJson.Arr(r, "metrics_by_gate") ?? new object[0]) if (UndtJson.Num(g, "clip_gate", 0) > 0) return true;
            foreach (object c in UndtJson.Arr(r, "clip_gate_by_gate") ?? new object[0]) if (Convert.ToDouble(c) > 0) return true;
            return false;
        }

        void Show(Dictionary<string, object> r)
        {
            Scope.Set(UndtJson.Arr(r, "ascan").Select(v => Convert.ToInt32(v)).ToArray(), UndtJson.Num(r, "t0_s"), UndtJson.Num(r, "dt_s"), UndtJson.Num(r, "full_scale"));
            object m = UndtJson.Get(r, "metrics") ?? r;
            double peak = UndtJson.Num(m, "peak_gate", 0), fs = UndtJson.Num(r, "full_scale", 8192);
            bool clip = Clipped(r);
            LClip.Set(clip ? 3 : 1, clip ? "门内削波" : "门内不削波");               // 只看门内：门外后方的台阶面 / 底波削波是正常的
            if (bgMode && page == 2)
            {
                double n = UndtJson.Num(m, "noise_rms"), rms = UndtJson.Num(m, "rms_gate");
                LBgNoise.Set(double.IsNaN(n) && double.IsNaN(rms) ? 0 : 1, (double.IsNaN(n) ? "帧间噪底 —" : "帧间噪底 σ " + Theme.Num(n, "0.0#")) + " · " + (double.IsNaN(rms) ? "散斑 RMS —" : "散斑 RMS " + Theme.Num(rms, "0.#")) + " 计数");
                return;
            }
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

        /// <summary>导入的 .mat / .bin 先用离线工具转成 TpacGrab 单帧格式（.npy + .txt；本程序不解 .mat，回放照样不要 Python），再和 .npy 一起走 import。</summary>
        async Task<string[]> ConvertMat(string[] files, string name)
        {
            if (!files.Any(f => !f.EndsWith(".npy", StringComparison.OrdinalIgnoreCase))) return files;
            string py = CalibPython.Find();
            if (py == null) throw new InvalidOperationException("导入 .mat 要 Python 标定环境（仓库根的 .venv 或环境变量 UNDT_PYTHON）；.npy 不用");
            string dir = Path.Combine(S.Dir, "converted");
            Directory.CreateDirectory(dir);
            var args = new List<string> { "to-npy" };
            args.AddRange(files.Where(f => !f.EndsWith(".npy", StringComparison.OrdinalIgnoreCase)));
            args.AddRange(new[] { "-o", dir, "--name", name + "_" + DateTime.Now.ToString("HHmmssfff") });
            string outp = await CalibPython.RunModule(py, "undt.pastudio", args.ToArray());
            object[] made = UndtJson.Arr(UndtJson.Read(outp.Trim().Split('\n').Last()) as Dictionary<string, object>, "files") ?? new object[0];
            return files.Where(f => f.EndsWith(".npy", StringComparison.OrdinalIgnoreCase)).Concat(made.Cast<string>()).ToArray();
        }

        /// <summary>采一组（直连 / 模拟：grab；导入：选文件 → import），验收合格才登记到数据集（#4：采集程序按批次号写新文件、不覆盖；
        /// 不合格的这一批当场删掉，上一份已接受的不动）。冻结这组的几何和依赖（#5），各个门原样随观测写进清单（#6）。</summary>
        async Task<Dictionary<string, object>> Acquire(CalAcq a, int frames, string specimen, string material, string what, Dictionary<string, object> over = null, bool rejectClip = true)
        {
            if (!connected) throw new InvalidOperationException("先在第 ① 步连接（或选导入文件夹）");
            if (a.Snap == null && a.Block != null) a.Snap = a.Block.Copy();
            a.Key = KeyOf(a);
            Dictionary<string, object> r;
            if (Import)
            {
                string[] files = PickFiles(what);
                if (files == null || files.Length == 0) throw new InvalidOperationException("没有选文件：" + what);
                files = await ConvertMat(files, a.Group);
                var q = new Dictionary<string, object> { { "files", files }, { "dir", S.Dir }, { "name", a.Group } };
                if (logGain.On) { q["gain_analog_db"] = a.Gain; q["gain_digital_db"] = digitalGain.Value; }   // #14：不给就只认文件头，默认值不冒充实际增益
                if (a.Gates.Count > 0) q["gate_s"] = a.Gate;
                if (a.Gates.Count > 1) q["gates_s"] = a.Gates.Skip(1).ToList();
                try { r = await Grab.Send("import", q); }
                catch (InvalidOperationException e) when (!logGain.On && e.Message.Contains("文件头没记 gain_"))
                { throw new InvalidOperationException(what + "：文件头没记增益。在第 ① 步打开「按记录填增益」，填实际的数字增益（模拟增益取这一步的增益框）", e); }
                a.Gain = UndtJson.Num(r, "gain_analog_db") + UndtJson.Num(r, "gain_digital_db", 0);
            }
            else
            {
                if (target == null) throw new InvalidOperationException("还没有对准回波");
                var q = Request();
                q["gain_analog_db"] = a.Gain; q["frames"] = frames; q["dir"] = S.Dir; q["name"] = a.Group;
                q.Remove("gate_s"); q.Remove("gates_s");
                if (a.Gates.Count > 0) q["gate_s"] = a.Gate;
                if (a.Gates.Count > 1) q["gates_s"] = a.Gates.Skip(1).ToList();
                if (over != null) foreach (var kv in over) q[kv.Key] = kv.Value;
                r = await Grab.Send("grab", q);
            }
            if (rejectClip && Clipped(r))
            {
                Show(r);
                S.DeleteFiles(CalibSession.RecordFiles(r));
                throw new InvalidOperationException(what + "：门内削波了，降增益重采（这一批没有存进数据集，文件已删；之前接受的那份不动）");
            }
            string miss = Uncovered(r, a.Gates);
            if (miss != null)
            {
                Show(r);
                S.DeleteFiles(CalibSession.RecordFiles(r));
                throw new InvalidOperationException(what + "：" + miss + "（这一批没有存进数据集，文件已删；之前接受的那份不动）");
            }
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
                var r = await Acquire(new CalAcq { Group = "lin-" + k, Purpose = "lin", Block = b, Gain = g + 6 * k, Gate = Import ? NominalGate(b.Height, 0) : AimGate }, 1, b.Name, CalibSession.RefMat, "增益线性 第 " + (k + 1) + " 档");
                peaks.Add(UndtJson.Num(UndtJson.Get(r, "metrics"), "peak_gate"));
            }
            double d1 = 20 * Math.Log10(peaks[1] / peaks[0]), d2 = 20 * Math.Log10(peaks[2] / peaks[1]);
            bool ok = Math.Abs(d1 - 6) <= 0.5 && Math.Abs(d2 - 6) <= 0.5;
            LLin.Set(ok ? 1 : 3, "步进 " + Theme.Num(d1, "0.0") + " / " + Theme.Num(d2, "0.0") + " dB");
            Say(ok ? "增益线性合格（6.0 ± 0.5 dB）" : "增益步进偏出 6.0 ± 0.5 dB：跨增益档的幅值不能直接比，查仪器增益设置", ok ? Theme.Green : Theme.Red);
        }

        internal async Task CheckTiming()
        {
            CalBlock b = S.Blocks[0];
            if (Import)
            {
                foreach (string k in new[] { "a", "b" }) await Acquire(new CalAcq { Group = "tim-" + k, Purpose = "tim", Block = b, Gain = baseGain.Value, Gate = NominalGate(b.Height, 0) }, 1, b.Name, CalibSession.RefMat, "延迟窗对时 窗 " + k);
                LTim.Set(2, "求解时核对");
                return;
            }
            await Aim(b, b.Height, baseGain.Value);
            baseGain.Value = await FitGain(0.5);
            double[] gate = AimGate;
            double fsHz = 50e6 / (rate.Selected + 1), s0 = Math.Max(0, Math.Floor((gate[0] - 14e-6) * fsHz) / fsHz), shift = Math.Min(10e-6, Math.Floor((gate[0] - 1e-6 - s0) * fsHz) / fsHz);
            if (shift < 2e-6) throw new InvalidOperationException("体检回波太浅（" + Theme.Num(gate[0] * 1e6, "0.#") + " µs），起点没法错开：把第 1 行换成更高的试块");
            var at = new List<double>();
            for (int k = 0; k < 2; k++)
            {
                double start = s0 + k * shift, range = gate[1] + 4e-6 - start;
                var r = await Acquire(new CalAcq { Group = k == 0 ? "tim-a" : "tim-b", Purpose = "tim", Block = b, Gain = baseGain.Value, Gate = gate }, 1, b.Name, CalibSession.RefMat, "延迟窗对时",
                    new Dictionary<string, object> { { "start_s", start }, { "range_s", range } });
                int[] a = UndtJson.Arr(r, "ascan").Select(v => System.Convert.ToInt32(v)).ToArray();
                double t0 = UndtJson.Num(r, "t0_s"), dt = UndtJson.Num(r, "dt_s");
                int km = Math.Max(0, (int)((gate[0] - t0) / dt));
                for (int i = km; i < a.Length && t0 + i * dt <= gate[1]; i++) if (Math.Abs(a[i]) > Math.Abs(a[km])) km = i;
                at.Add(t0 + km * dt);
            }
            double off = (at[1] - at[0]) * fsHz;
            LTim.Set(Math.Abs(off) <= 1 ? 1 : 3, "差 " + Theme.Num(off, "+0.0;-0.0;0") + " 采样");
            Say(Math.Abs(off) <= 1 ? "两个采集窗起点（差 " + Theme.Num(shift * 1e6, "0.#") + " µs）的绝对时间一致" : "两个窗起点的绝对时间差 " + Theme.Num(off, "0.0") + " 采样：声速、零点都不可信，先查采集窗起点的设置", Math.Abs(off) <= 1 ? Theme.Green : Theme.Red);
        }

        internal async Task CheckNoise()
        {
            CalBlock b = S.Blocks[0];
            double g = hiGain.Value;
            await Aim(b, b.Kind == "plane" ? b.Height : b.Depth, g);
            // 噪底用帧间差分，回波削不削波都不影响（削波的样点不算）：门放在窗开头的安静段，免得「门内削波」把它拒了
            double[] quiet = Import ? null : new[] { (double)target["start_s"], (double)target["start_s"] + 2e-6 };
            var r = await Acquire(new CalAcq { Group = "noise-hi", Purpose = "noise", Block = b, Gain = g, Gate = quiet }, Math.Max(2, (int)noiseFrames.Value), b.Name, CalibSession.RefMat, "噪底（原地连采）", null, false);
            if (S.Acqs.Last().Gate == null) S.Acqs.Last().Gate = new[] { UndtJson.Num(r, "t0_s"), UndtJson.Num(r, "t0_s") + 2e-6 };   // 导入模式：门取文件窗的开头
            double n = UndtJson.Num(UndtJson.Get(r, "metrics"), "noise_rms");
            LNoise.Set(double.IsNaN(n) ? 3 : 1, "σ_n " + Theme.Num(n, "0.0#") + " 计数 @ " + Theme.Num(g, "0.#") + " dB");
            Say("电子噪底（" + (int)noiseFrames.Value + " 帧帧间差分）：" + Theme.Num(n, "0.0#") + " 计数", Theme.Green);
        }

        internal async Task CheckGhost()
        {
            if (Import) { LGhost.Set(2, "鬼波（导入不查）"); return; }
            if (target == null) await Aim(S.Blocks[0], S.Blocks[0].Height, baseGain.Value);
            var q = Request();
            int[] a = UndtJson.Arr(await Grab.Send("preview", q), "ascan").Select(v => System.Convert.ToInt32(v)).ToArray();
            q["prf_scale"] = 0.5;
            int[] h = UndtJson.Arr(await Grab.Send("preview", q), "ascan").Select(v => System.Convert.ToInt32(v)).ToArray();
            double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++) { sab += (double)a[i] * h[i]; saa += (double)a[i] * a[i]; sbb += (double)h[i] * h[i]; }
            double c = sab / Math.Sqrt(Math.Max(saa * sbb, 1e-300));
            LGhost.Set(c > 0.95 ? 1 : 3, c > 0.95 ? "PRF 减半无鬼波" : "PRF 减半后回波变了");
            Say(c > 0.95 ? "PRF 减半前后波形一致（相关 " + Theme.Num(c, "0.000") + "）：没有上一个周期的鬼波" : "PRF 减半后波形变了（相关 " + Theme.Num(c, "0.00") + "）：有鬼波，降低重复频率", c > 0.95 ? Theme.Green : Theme.Red);
        }

        // ---------------- 第 2 步：参考试块 ----------------

        static List<CalBlock> Preset(int k)
        {
            List<CalBlock> l;
            if (k == 1) l = new[] { 10.0, 20, 40 }.Select(z => new CalBlock { Id = "孔" + z, Kind = "sdh", Depth = z, Dia = 2, Height = 50, Side = 0, Step = 0 }).ToList();   // 多孔标准块：一块上不同深度的横通孔
            else if (k == 2) l = new[] { 20.0, 40, 60, 80 }.Select(t => new CalBlock { Id = "台阶" + t, Kind = "plane", Depth = t, Dia = 0, Height = t, Side = 0, Step = 0 }).ToList();   // 阶梯厚度块：只有底面
            else l = new[] { 25.0, 50, 75 }.Select(z => new CalBlock { Id = "块" + z, Kind = "fbh", Depth = z, Dia = 3, Height = z + 20, Side = 25, Step = z + 15 }).ToList();   // 独立圆柱平底孔块组：孔后 15 mm 台阶面
            foreach (CalBlock b in l) b.Tag = b.Id;
            return l;
        }

        /// <summary>试块一行的采集组名：固定标识 + 用途 + 第几次耦合（同一行同一用途同一次耦合重采就替换这一组）。</summary>
        internal static string GroupOf(CalBlock b, string purpose, int mount) { return b.Name + "-" + purpose + "-m" + mount; }

        /// <summary>新加一行的默认名：「块 n」里第一个没被现有行的名字和固定标识用过的（#12：按行数编号，删了中间一行再加会和最后一行重名）。</summary>
        internal string NewRowName()
        {
            for (int i = S.Blocks.Count + 1; ; i++)
                if (!S.Blocks.Any(o => o.Id == "块" + i || o.Tag == "块" + i)) return "块" + i;
        }

        Panel Page2()
        {
            Panel p = Wrap();
            Pages[1] = p;
            preset = new Dropdown(new[] { "独立圆柱平底孔块组", "多孔标准块", "阶梯厚度块" }, 0);
            Table = new BlockTable(S.Blocks) { Progress = Progress };
            Table.Picked += () => { LoadBlock(); if (page == 1) ShowBlock(); Sync(); };
            bName = new TextBox();
            bName.LostFocus += (s, e) => ReadBlock();
            bKind = new Dropdown(new[] { "平底孔", "横通孔", "只有底面" }, 0);
            bKind.Changed += k => ReadBlock();
            bDepth = Num(25, 0, 2000); bDia = Num(3, 0, 100); bHeight = Num(45, 1, 2000); bSide = Num(25, 0, 2000); bStep = Num(40, 0, 2000);
            foreach (NumBox n in new[] { bDepth, bDia, bHeight, bSide, bStep }) n.ValueChanged += (s, e) => ReadBlock();
            bBack = new OnOff { On = true };
            bBack.Changed += ReadBlock;
            hiGain = Num(40, -20, 100); loGain = Num(10, -20, 100); holeFrames = Num(4, 1, 1000, true);
            var card1 = new WizCard("试块清单",
                Row("预设", preset, Helper(1, "填入", () => { S.Blocks.Clear(); S.Blocks.AddRange(Preset(preset.Selected)); mounts.Clear(); sceneDirty = true; Table.Selected = 0; Changed(); return Task.CompletedTask; }),
                    Helper(1, "＋ 一行", () => { string id = NewRowName(); S.Blocks.Add(new CalBlock { Id = id, Tag = id }); sceneDirty = true; Table.Selected = S.Blocks.Count - 1; Changed(); return Task.CompletedTask; }),
                    Helper(1, "－ 删这行", () => { if (S.Blocks.Count > 1 && Current != null) { S.Blocks.Remove(Current); sceneDirty = true; Table.Selected = Table.Selected; Changed(); } return Task.CompletedTask; })),
                Table,
                Row("名称", Box(bName, 64), "类型", bKind, "孔深 B", Box(bDepth, 44), "孔径 Φ", Box(bDia, 40)),
                Row("总厚 C", Box(bHeight, 44), "侧壁距 e", new Tip(() => "声轴到最近侧壁的距离（圆柱块 = 外径的一半），用来画最早侧壁波护栏线、收门；0 = 很宽"), Box(bSide, 44),
                    "台阶深", new Tip(() => "孔后台阶面的深度（低增益采它的到时）；0 = 没有"), Box(bStep, 44), "底波", bBack));
            card1.Sub = "mm · 第 1 个有孔的行是参考孔";
            THole = new TaskRow(1, "高增益采孔", Text2("增益", Theme.Muted, Theme.Small), Box(hiGain, 44), Text2("dB", Theme.Muted, Theme.Small), Helper(1, "自动增益", AutoGain),
                Text2("帧数", Theme.Muted, Theme.Small), Box(holeFrames, 36),
                MakeAct(1, () => "采孔", GrabHole, () => Has("hole", Current, Mount(Current)), () => "✓ 重采孔", show: () => Current != null && Current.Kind != "plane"));
            TPlane = new TaskRow(2, "低增益采台阶面 / 底波", Text2("增益", Theme.Muted, Theme.Small), Box(loGain, 44), Text2("dB", Theme.Muted, Theme.Small),
                MakeAct(1, () => "采台阶面 / 底波", GrabPlane, () => Has("plane", Current, Mount(Current)), () => "✓ 重采", show: () => Current != null && (Current.Step > 0 || Current.Backwall)));
            blockCard = new WizCard("当前试块", THole, TPlane,
                Row(MakeAct(1, () => "下一次耦合（抬起、重涂耦合剂、放回）", NextMount, () => Couplings(Current) >= 3, () => "✓ 已耦合 3 次", () => MountDone(Current, Mount(Current)) && Mount(Current) < 9),
                    MakeAct(1, () => "下一块 →", NextBlock, ready: () => Couplings(Current) >= 1, show: () => S.Blocks.Any(b => b != Current && Couplings(b) < 3))));
            AddCards(1, card1, blockCard);
            return p;
        }

        bool Has(string purpose, CalBlock b, int m) { return b != null && S.Acqs.Any(q => q.Purpose == purpose && q.Block == b && q.Mount == m); }
        bool MountDone(CalBlock b, int m) { return b != null && (b.Kind == "plane" || Has("hole", b, m)) && (!(b.Step > 0 || b.Backwall) || Has("plane", b, m)); }
        int Couplings(CalBlock b) { return b == null ? 0 : Enumerable.Range(0, 10).Count(m => MountDone(b, m)); }
        string Progress(CalBlock b)
        {
            int n = Couplings(b), any = S.Acqs.Count(q => q.Block == b && (q.Purpose == "hole" || q.Purpose == "plane"));
            return n >= 3 ? "✓ " + n + " 次耦合" : any == 0 ? "未采" : "已采 " + n + " / 3 次耦合";
        }

        /// <summary>选中的那一行 → 编辑行。</summary>
        void LoadBlock()
        {
            CalBlock b = Current;
            if (b == null) return;
            loadingBlock = true;
            bName.Text = b.Id;
            bKind.Selected = Math.Max(0, Array.IndexOf(KindKeys, b.Kind));
            bDepth.Value = b.Depth; bDia.Value = b.Dia; bHeight.Value = b.Height; bSide.Value = b.Side; bStep.Value = b.Step; bBack.On = b.Backwall;
            loadingBlock = false;
        }

        /// <summary>编辑行 → 选中的那一行；几何变了，这块之前的采集作废（Changed 里按冻结键查）。</summary>
        internal void ReadBlock()
        {
            CalBlock b = Current;
            if (b == null || loadingBlock || building) return;
            string id = bName.Text.Trim();
            if (id.Length > 0 && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !S.Blocks.Any(o => o != b && (o.Id == id || o.Tag == id))) b.Id = id; else bName.Text = b.Id;
            b.Kind = KindKeys[bKind.Selected];
            b.Depth = bDepth.Value; b.Dia = bDia.Value; b.Height = Math.Max(bHeight.Value, b.Depth); b.Side = bSide.Value; b.Step = bStep.Value; b.Backwall = bBack.On;
            sceneDirty = true;
            Changed();
            if (page == 1) ShowBlock();
        }

        void SyncBlock()
        {
            CalBlock b = Current;
            Table.Invalidate();
            if (b == null) return;
            int m = Mount(b);
            blockCard.Title = b.Id + " · 第 " + (m + 1) + " / 3 次耦合";
            blockCard.Sub = b == S.Blocks.FirstOrDefault(o => o.Kind != "plane") ? "参考孔" : b.Kind == "plane" ? "只有底面" : "";
            Func<string, string> got = what => { CalAcq q = S.Acqs.LastOrDefault(x => x.Purpose == what && x.Block == b && x.Mount == m); return q == null ? "" : "已采 · " + Theme.Num(q.Gain, "0.#") + " dB"; };
            THole.Set(Has("hole", b, m) ? 2 : 1, got("hole"));
            TPlane.Set(Has("plane", b, m) ? 2 : b.Kind == "plane" || Has("hole", b, m) ? 1 : 0, got("plane"));
            THole.Visible = b.Kind != "plane";
            TPlane.Visible = b.Step > 0 || b.Backwall;
        }

        async void ShowBlock()
        {
            CalBlock b = Current;
            if (b == null) return;
            int m = Mount(b);
            bool fresh = m > 0 && S.Acqs.All(q => q.Block != b || q.Mount != m);
            Guide.Show(fresh ? WizardGuide.Kind.Remount : WizardGuide.Kind.Center, fresh ? "抬起探头，重新涂耦合剂，再放回 " + b.Id + " 正中" : "探头放在 " + b.Id + " 正中，微调找最大回波");
            Scope.Caption = b.Id + (b.Kind == "plane" ? " 底面 " + Theme.Num(b.Height, "0.#") + " mm" : (b.Kind == "sdh" ? " 横通孔 ⌀" : " 平底孔 Φ") + Theme.Num(b.Dia, "0.#") + " 深 " + Theme.Num(b.Depth, "0.#") + " mm");
            var peaks = S.Acqs.Where(q => q.Block == b && q.Purpose == (b.Kind == "plane" ? "plane" : "hole") && q.Peak > 0).Select(q => 20 * Math.Log10(q.Peak) - q.Gain).ToList();
            if (peaks.Count >= 2) LRemount.Set(peaks.Max() - peaks.Min() <= 2 ? 1 : 2, "重耦合极差 " + Theme.Num(peaks.Max() - peaks.Min(), "0.0") + " dB"); else LRemount.Set(0, "重耦合极差");
            if (connected && !Import && !busy) await Do(() => AimBlock(b));
        }

        Task AimBlock(CalBlock b) { return Aim(b, b.Kind == "plane" ? b.Height : b.Depth, b.Kind == "plane" ? loGain.Value : hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, Mount(b)); }

        Dictionary<string, object> Request() { return target.Where(kv => !kv.Key.StartsWith("_")).ToDictionary(kv => kv.Key, kv => kv.Value); }

        /// <summary>找一个让门内峰值落在满刻度 frac 的增益（整 dB）：预览一帧按峰值折算；这一帧门内削波时峰值不可信，先降 20 dB 再看。</summary>
        async Task<double> FitGain(double frac)
        {
            double g = (double)target["gain_analog_db"];
            for (int k = 0; k < 6; k++)
            {
                target["gain_analog_db"] = g;
                var r = await Grab.Send("preview", Request());
                if (Clipped(r)) { g -= 20; continue; }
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
            else if (page == 2) { ReadTarget(); await AimBackground(bgSel); bgGain.Value = await FitGain(0.5); }
            else if (page == 3) { ReadTarget(); await AimHoldout(); holdGain.Value = await FitGain(0.5); }
        }

        internal async Task GrabHole()
        {
            CalBlock b = Current;
            if (b == null || b.Kind == "plane") throw new InvalidOperationException("这一行没有孔（只有底面）：用「采台阶面 / 底波」");
            int m = Mount(b);
            if (!Import) await Aim(b, b.Depth, hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, m);
            await Acquire(new CalAcq { Group = GroupOf(b, "hole", m), Purpose = "hole", Block = b, Mount = m, Gain = hiGain.Value, Gate = Import ? NominalGate(b.Depth, b.Side) : AimGate }, m == 0 ? (int)holeFrames.Value : 1, b.Name, CalibSession.RefMat, b.Id + " 孔（高增益）");
            ShowBlock();
            Say(b.Id + " 的孔已采（第 " + (m + 1) + " 次耦合）", Theme.Green);
        }

        /// <summary>低增益一窗采台阶面和底面：两个特征各一个门（台阶面在前），验收、写清单都按各自的门。</summary>
        internal async Task GrabPlane()
        {
            CalBlock b = Current;
            if (b == null || !(b.Step > 0 || b.Backwall)) throw new InvalidOperationException("这一行既没有台阶面也没有完整底面");
            int m = Mount(b);
            double z = b.Step > 0 ? b.Step : b.Height;
            double[] bwGate = b.Step > 0 && b.Backwall ? NominalGate(b.Height, b.Side) : null;
            if (!Import) await Aim(b, z, loGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, m, bwGate);
            var a = new CalAcq { Group = GroupOf(b, "plane", m), Purpose = "plane", Block = b, Mount = m, Gain = loGain.Value };
            double[] g0 = Import ? NominalGate(z, b.Side) : AimGate;
            if (bwGate != null)
            {
                // 台阶面和底面在同一窗里（块25：40 / 45 mm，差 1.7 µs）：两个门各按自己的规则开会重叠 3 µs，台阶面的门里混进底面回波（#6）。
                // 在两个回波到时的正中切开：前一个门收在正中之前，后一个从正中之后开始（门是闭区间，两边各让 1 ns）
                double mid = ((Import ? S.Time(z) : (double)target["_te"]) + S.Time(b.Height)) / 2;
                g0[1] = Math.Min(g0[1], mid - 1e-9);
                bwGate[0] = Math.Max(bwGate[0], mid + 1e-9);
                if (!Import) { Scope.GateTo = g0[1]; Scope.Invalidate(); }
            }
            a.Gates.Add(g0);
            if (bwGate != null) a.Gates.Add(bwGate);
            await Acquire(a, 1, b.Name, CalibSession.RefMat, b.Id + " 台阶面 / 底波（低增益）");
            ShowBlock();
            Say(b.Id + " 的台阶面 / 底波已采（第 " + (m + 1) + " 次耦合）", Theme.Green);
        }

        internal Task NextMount()
        {
            CalBlock b = Current;
            if (b != null) { mounts[b] = Mount(b) + 1; ShowBlock(); }
            return Task.CompletedTask;
        }

        Task NextBlock()
        {
            int k = S.Blocks.FindIndex(b => b != Current && Couplings(b) < 3);
            if (k >= 0) Table.Selected = k;
            return Task.CompletedTask;
        }

        // ---------------- 第 3 步：目标件材料 ----------------

        Panel Page3()
        {
            Panel p = Wrap();
            Pages[2] = p;
            Batch = new Segmented("与参考块同批", "不同批 / 不确定");
            Batch.Changed += k => { S.SameBatch = k == 0; sceneDirty = true; bgMode = S.SameBatch; Changed(); if (page == 2) ShowTarget(); };
            tgtT = Num(120, 1, 2000); tgtSide = Num(40, 0, 2000); tgtGain = Num(10, -20, 100);
            bgN = Num(8, 1, 64, true); bgFrames = Num(32, 2, 1000, true); roi0 = Num(40, 1, 2000); roi1 = Num(80, 2, 2000); bgGain = Num(40, -20, 100);
            TBw = new TaskRow(1, "低增益采底波", Text2("增益", Theme.Muted, Theme.Small), Box(tgtGain, 44), Text2("dB", Theme.Muted, Theme.Small),
                MakeAct(2, () => "采底波", GrabTargetBackwall, () => HasAt("tgt-bw", bwMount), () => "✓ 重采本次", show: () => !S.SameBatch),
                MakeAct(2, () => "下一次耦合", NextBwMount, () => bwMount >= 2 && HasAt("tgt-bw", bwMount), () => "✓ 已耦合 3 次", () => HasAt("tgt-bw", bwMount) && bwMount < 2, () => !S.SameBatch));
            // 同批 / 厚度 / 侧壁距在「目标件」卡片里；选「同批」时底波卡片整张隐藏，不灰着占位
            var head = new WizCard("目标件", Row(Batch),
                Row("厚度 T", Box(tgtT, 52), "mm", "声轴到侧壁 e", new Tip(() => "护栏线：底波之后最早的侧壁转换波；门收在它之前。0 = 很宽"), Box(tgtSide, 52), "mm")) { Sub = "和参考块是不是同一批材料" };
            bwCard = new WizCard("底波 → 声速与衰减", TBw);
            Ring.Margin = new Padding(0, Theme.Px(4), 0, Theme.Px(10));
            bgLabel = Text2("", Theme.Muted, Theme.Small);
            var card2 = new WizCard("母材多位置 → η_eff",
                Row("位置数", Box(bgN, 40), "每处帧数", Box(bgFrames, 44), "背景框", Box(roi0, 44), "–", Box(roi1, 44), "mm"),
                Ring,
                Row("高增益", Box(bgGain, 44), "dB", Helper(2, "自动增益", AutoGain),
                    MakeAct(2, () => (BgGot(bgSel) ? "重采第 " : "采第 ") + (bgSel + 1) + " 处", GrabBackground, () => BgCount() >= (int)bgN.Value, () => "重采第 " + (bgSel + 1) + " 处"), bgLabel));
            card2.Sub = "无缺陷母材，每处原地连采";
            AddCards(2, head, bwCard, card2);
            return p;
        }

        bool HasAt(string purpose, int m) { return S.Acqs.Any(q => q.Purpose == purpose && q.Mount == m); }
        bool BgGot(int k) { return S.Acqs.Any(q => q.Purpose == "bg" && q.Position == k + 1); }
        int BgCount() { return Enumerable.Range(0, (int)bgN.Value).Count(BgGot); }

        void ReadTarget()
        {
            double t = tgtT.Value, e = tgtSide.Value, z0 = Math.Min(roi0.Value, roi1.Value), z1 = Math.Max(roi0.Value, roi1.Value);
            string hk = holdKind.Selected == 1 ? "sdh" : "fbh";
            if (t != S.TargetT || e != S.TargetSide || z0 != S.RoiZ0 || z1 != S.RoiZ1 || hk != S.Holdout.Kind || holdDepth.Value != S.Holdout.Depth || holdDia.Value != S.Holdout.Dia) sceneDirty = true;
            S.TargetT = t; S.TargetSide = e; S.RoiZ0 = z0; S.RoiZ1 = z1;
            S.Holdout.Kind = hk; S.Holdout.Depth = holdDepth.Value; S.Holdout.Dia = holdDia.Value; S.Holdout.Side = e; S.Holdout.Height = t;
            bgSel = Math.Max(0, Math.Min((int)bgN.Value - 1, bgSel));
        }

        void SyncTarget()
        {
            ShowCard(bwCard, !S.SameBatch);
            bwCard.Sub = "第 " + (bwMount + 1) + " / 3 次耦合 · 居中、低增益";
            CalAcq last = S.Acqs.LastOrDefault(q => q.Purpose == "tgt-bw" && q.Mount == bwMount);
            TBw.Set(last != null ? 2 : 1, last != null ? "已采 " + S.Count("tgt-bw") + " 次耦合" : S.Count("tgt-bw") > 0 ? "已采 " + S.Count("tgt-bw") + " 次耦合" : "");
            int n = (int)bgN.Value, got = BgCount();
            bool[] mask = Enumerable.Range(0, n).Select(BgGot).ToArray();
            Ring.Show(S.TargetSide > 0 ? WizardGuide.Kind.Ring : WizardGuide.Kind.Line,
                got >= n ? "都采完了：点圆点选要重采的那一处" : "第 " + (bgSel + 1) + " 处：无缺陷母材，探头不动连采（点圆点换位置）", n, mask, bgSel);
            bgLabel.Text = "已采 " + got + " / " + n + " 处";
            LBgCount.Set(got >= n ? 1 : got > 0 ? 2 : 0, "已采位置 " + got + " / " + n);
        }

        /// <summary>进第 ③ 步：同批 → 直接看母材；不同批 → 先对准底波。</summary>
        void ShowTarget()
        {
            bgMode = S.SameBatch || bwMount >= 2 && HasAt("tgt-bw", bwMount);
            Scope.Caption = "目标件 T = " + Theme.Num(tgtT.Value, "0.#") + " mm";
            if (connected && !Import && !busy && IsHandleCreated) BeginInvoke(new Action(async () => await Do(AimTarget)));
        }

        Task AimTarget() { return bgMode ? AimBackground(bgSel) : AimBackwall(); }

        Task AimBackwall() { bgMode = false; return Aim(null, S.TargetT, tgtGain.Value, "target", double.NaN, S.TargetSide, bwMount); }

        internal async Task GrabTargetBackwall()
        {
            if (S.SameBatch) throw new InvalidOperationException("选了同批材料：不用采目标件底波（切到「不同批」再采）");
            ReadTarget();
            int m = bwMount;
            if (!Import) await AimBackwall();
            // 侧壁距进门（护栏线前收门）和观测（#13）：装不下一个脉冲时 NominalGate / Aim 已经报「不能用于定量」
            var a = new CalAcq { Group = "tgt-bw-m" + m, Purpose = "tgt-bw", Mount = m, Gain = tgtGain.Value, Snap = new CalBlock { Kind = "plane", Depth = S.TargetT, Height = S.TargetT, Side = S.TargetSide, Dia = 0 } };
            a.Gate = Import ? NominalGate(S.TargetT, S.TargetSide) : AimGate;
            await Acquire(a, 1, "target", CalibSession.TargetMat, "目标件底波（低增益）");
            Say("目标件底波已采（第 " + (m + 1) + " 次耦合）：抬起重涂耦合剂后点「下一次耦合」", Theme.Green);
        }

        /// <summary>目标件底波的重耦合要显式确认（#18）：点了才进下一次，重采同一次不会多出一组。</summary>
        internal Task NextBwMount() { if (HasAt("tgt-bw", bwMount) && bwMount < 2) bwMount++; return Task.CompletedTask; }

        /// <summary>第 k 处母材：圆柱件（给了侧壁距）在半径 27.5 mm 的中圈上等分，平板件横向每 30 mm 一处；窗和门盖住背景框的深度范围。</summary>
        async Task AimBackground(int k)
        {
            bgMode = true;
            int n = (int)bgN.Value;
            double ang = 2 * Math.PI * k / n, x = S.TargetSide > 0 ? 27.5 * Math.Cos(ang) : 30.0 * (k + 1), y = S.TargetSide > 0 ? 27.5 * Math.Sin(ang) : 0;
            await SyncScene();
            double[] g = S.BackgroundGate(S.RoiZ0, S.RoiZ1);
            double[] w = await WindowT(g[0], g[1], 4e-6, "背景框（全孔径，到 " + Theme.Num(g[1] * 1e6, "0.0") + " µs）");
            target = new Dictionary<string, object> { { "gain_analog_db", bgGain.Value }, { "start_s", w[0] }, { "range_s", w[1] }, { "mock", Place("target", x, y, 100 + k) }, { "gate_s", g } };
            Scope.Clear();
            Scope.GateFrom = g[0]; Scope.GateTo = g[1];
        }

        /// <summary>采选中的那一处（#18）：没采过的是新位置，采过的是重采同一处（同一个 position_id，不会绕回第 1 处多出第 N + 1 处）；采完自动选下一个没采的。</summary>
        internal async Task GrabBackground()
        {
            ReadTarget();
            int k = bgSel;
            if (!Import) await AimBackground(k);
            var a = new CalAcq { Group = "bg-p" + (k + 1), Purpose = "bg", Mount = 100 + k, Position = k + 1, Gain = bgGain.Value, Roi = new[] { S.RoiZ0, S.RoiZ1 }, Gate = S.BackgroundGate(S.RoiZ0, S.RoiZ1) };
            await Acquire(a, Math.Max(2, (int)bgFrames.Value), "target", S.SameBatch ? CalibSession.RefMat : CalibSession.TargetMat, "母材第 " + (k + 1) + " 处（原地连采）");
            int nxt = Enumerable.Range(0, (int)bgN.Value).Select(i => (k + 1 + i) % (int)bgN.Value).Where(i => !BgGot(i)).DefaultIfEmpty(k).First();
            bgSel = nxt;
            Say("母材第 " + (k + 1) + " 处已采", Theme.Green);
            if (!Import && nxt != k) await AimBackground(nxt);
        }

        // ---------------- 第 4 步：留出盲测、求解、体检单 ----------------

        Panel Page4()
        {
            Panel p = Wrap();
            Pages[3] = p;
            holdKind = new Dropdown(new[] { "平底孔", "横通孔" }, 0);
            holdKind.Changed += k => Changed();
            holdDepth = Num(100, 1, 2000); holdDia = Num(2, 0.1, 50); holdGain = Num(46, -20, 100); holdFrames = Num(32, 1, 1000, true);
            THold = new TaskRow(1, "高增益采留出缺陷", Text2("增益", Theme.Muted, Theme.Small), Box(holdGain, 44), Text2("dB", Theme.Muted, Theme.Small), Helper(3, "自动增益", AutoGain),
                Text2("帧数", Theme.Muted, Theme.Small), Box(holdFrames, 40));
            THold.Tools.Controls.Add(MakeAct(3, () => "采留出缺陷", GrabHoldout, () => HasAt("hold", holdMount), () => "✓ 重采本次"));
            var card1 = new WizCard("留出缺陷",
                Row("类型", holdKind, "深度", Box(holdDepth, 52), "孔径", Box(holdDia, 44), "mm", new Tip(() => "只当考卷，不参与拟合。肉眼看不见孔也照常采：验证真实信噪比本身就是目的。只查门内削波，门外的底波削不削波都不管")),
                THold,
                Row(Helper(3, "下一次耦合", NextHoldMount), Text2("可选：重耦合再采，验证耦合起伏", Theme.Muted, Theme.Small)));
            card1.Sub = "可选 · 只当考卷";
            sumTable = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, Theme.Px(6)) };
            sumTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.Px(86)));
            sumTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var card2 = new WizCard("求解与清单", sumTable,
                Row(MakeAct(3, () => "开始求解与盲测验证", Solve, () => Fresh, () => "✓ 重新求解", () => S.Acqs.Any(q => q.Purpose == "hole"))));
            card2.Sub = "fit → validate → publish";
            AddCards(3, card1, card2);
            return p;
        }

        Task AimHoldout() { return Aim(null, S.Holdout.Depth, holdGain.Value, "target", S.TargetT, S.TargetSide, 200 + holdMount); }

        /// <summary>进第 ④ 步：右栏先是对准留出缺陷的实时 A 扫（采它要看门和削波），求解完换成体检单。</summary>
        void ShowHoldout()
        {
            ReadTarget();
            Scope.Caption = "留出缺陷 " + (S.Holdout.Kind == "sdh" ? "横通孔 ⌀" : "平底孔 Φ") + Theme.Num(S.Holdout.Dia, "0.#") + " 深 " + Theme.Num(S.Holdout.Depth, "0.#") + " mm";
            if (connected && !Import && !busy && IsHandleCreated) BeginInvoke(new Action(async () => await Do(AimHoldout)));
        }

        internal async Task GrabHoldout()
        {
            ReadTarget();
            int m = holdMount;
            if (!Import) await AimHoldout();
            var a = new CalAcq { Group = "hold-m" + m, Purpose = "hold", Mount = m, Gain = holdGain.Value, Snap = S.Holdout.Copy() };
            a.Gate = Import ? NominalGate(S.Holdout.Depth, S.TargetSide) : AimGate;
            await Acquire(a, m == 0 ? (int)holdFrames.Value : 1, "target", S.SameBatch ? CalibSession.RefMat : CalibSession.TargetMat, "留出缺陷");
            Say("留出缺陷已采（第 " + (m + 1) + " 次耦合）", Theme.Green);
        }

        internal Task NextHoldMount() { if (HasAt("hold", holdMount)) holdMount++; return Task.CompletedTask; }

        void SyncSolve()
        {
            CalAcq hold = S.Acqs.LastOrDefault(q => q.Purpose == "hold" && q.Mount == holdMount);
            THold.Set(hold != null ? 2 : 1, hold != null ? "已采 " + S.Count("hold") + " 次耦合" : S.Count("hold") > 0 ? "已采 " + S.Count("hold") + " 次耦合，这是第 " + (holdMount + 1) + " 次" : "");
            int checks = new[] { LLin, LTim, LNoise, LGhost }.Count(l => l.State == 1 || l.State == 2);
            int blocks = S.Acqs.Count(q => q.Purpose == "hole" || q.Purpose == "plane"), n = (int)bgN.Value;
            var rows = new List<string[]>
            {
                new[] { "① 系统体检", checks + " / 4 项" },
                new[] { "② 参考试块", blocks == 0 ? "还没采" : blocks + " 组 · 参考孔 " + S.Acqs.Count(q => q.Purpose == "hole" && q.Block == S.Blocks.FirstOrDefault(b => b.Kind != "plane")) + " 次耦合" },
                new[] { "③ 目标件", (S.SameBatch ? "同批（沿用参考块）" : "底波 " + S.Count("tgt-bw") + " / 3") + " · 母材 " + BgCount() + " / " + n + " 处" },
                new[] { "④ 留出缺陷", S.Count("hold") == 0 ? "没采（档案将是研究用）" : S.Count("hold") + " 次耦合" },
                new[] { "清单", writtenPrint == null ? "还没写出" : "v" + manifestVersion + " · " + writtenAt.ToString("HH:mm:ss") + (writtenPrint == S.Fingerprint(DatasetId) ? "" : " · 之后又改过") },
                new[] { "求解结果", CalPath == null ? "还没求解" : Fresh ? "对应清单 v" + solvedVersion : "已过期（清单 v" + solvedVersion + " 之后改过）：重新求解" },
            };
            sumTable.SuspendLayout();
            if (sumTable.Controls.Count != rows.Count * 2)
            {
                sumTable.Controls.Clear();
                for (int i = 0; i < rows.Count; i++)
                {
                    sumTable.Controls.Add(new Label { AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(3), Theme.Px(6), Theme.Px(2)) }, 0, i);
                    sumTable.Controls.Add(new Label { AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(2)) }, 1, i);
                }
            }
            for (int i = 0; i < rows.Count; i++)
            {
                sumTable.GetControlFromPosition(0, i).Text = rows[i][0];
                Control v = sumTable.GetControlFromPosition(1, i);
                v.Text = rows[i][1];
                v.ForeColor = i == 5 && CalPath != null && !Fresh ? Theme.Orange : Theme.Text;
            }
            sumTable.ResumeLayout();
        }

        /// <summary>写清单 → fit → validate（有留出观测时）→ publish → 体检单（#15）：清单先原子写出，再找 Python——没有 Python 也能把数据目录整个拷到别的机器上求解；
        /// 结果绑在这一版清单的指纹上，之后重采、改参数就过期。</summary>
        internal async Task Solve()
        {
            ReadSetup(); ReadTarget();
            if (!S.Acqs.Any(q => q.Purpose == "hole" && q.Block == S.Blocks.FirstOrDefault(b => b.Kind != "plane")))
                throw new InvalidOperationException("还没采参考孔：第 ② 步第 1 个有孔的试块至少采一次高增益");
            string id = DatasetId, man = Path.Combine(S.Dir, id + ".undtset.json"), snap = Path.Combine(S.Dir, "snapshot.json"), val = Path.Combine(S.Dir, "validation.json"), cal = Path.Combine(S.Dir, id + ".undtcal.json");
            string print = S.Fingerprint(id);
            S.WriteManifest(man, id);
            if (print != writtenPrint) { manifestVersion++; writtenPrint = print; }
            writtenAt = DateTime.Now;
            Sync();
            string py = CalibPython.Find();
            if (py == null) throw new InvalidOperationException("清单已写出（" + man + "），但没找到 Python 标定环境（仓库根的 .venv，或环境变量 UNDT_PYTHON）：把整个数据目录拷到装了环境的机器上，运行 python -m undt.expcal fit");
            bool hold = S.Count("hold") > 0;
            solving = true;
            try
            {
                Say("求解 1 / 3：拟合系统量和材料量…", Theme.Accent);
                await CalibPython.Run(py, "fit", man, "-o", snap);
                if (hold) { Say("求解 2 / 3：冻结参数预测留出缺陷…", Theme.Accent); await CalibPython.Run(py, "validate", snap, man, "-o", val); }
                Say("求解 3 / 3：写标定档案…", Theme.Accent);
                if (hold) await CalibPython.Run(py, "publish", snap, val, "-o", cal); else await CalibPython.Run(py, "publish", snap, "-o", cal);
            }
            finally { solving = false; }
            Doc = (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(cal, Encoding.UTF8));
            Validation = hold ? (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(val, Encoding.UTF8)) : null;
            CalPath = cal;
            solvedPrint = print;
            solvedVersion = manifestVersion;
            ShowReport();
            Say("标定完成：" + (UndtJson.Str(UndtJson.Get(Doc, "identity"), "status") == "validated" ? "已验证（留出盲测在门限里）" : "研究用（没做留出盲测、没通过或体检有不合格项）") + " · " + cal, Theme.Green);
        }

        static string StatusOf(object node) { return CalibrationProfile.StatusName(UndtJson.Str(node, "status")); }
        static Color Light(string s) { return s == "identified" || s == "validated" ? Theme.Green : s == "apparent_only" || s == "below_detection" || s == "research_only" ? Theme.Orange : s == "clutter_contaminated" ? Theme.Red : Theme.Muted; }

        /// <summary>体检单的一张浅灰底圆角卡片：圆点 + 标题 + 状态，下面「灰字名 值」两列。</summary>
        sealed class SheetCard : Panel
        {
            public SheetCard(string title, string status, int width, params string[] kv)
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = Theme.Back;
                Width = width;
                Margin = new Padding(0, 0, Theme.Px(10), Theme.Px(10));
                int px = Theme.Px(12), y = Theme.Px(10), kw = Theme.Px(70);
                for (int i = 0; i + 1 < kv.Length; i += 2) kw = Math.Max(kw, TextRenderer.MeasureText(kv[i], Theme.Small).Width + Theme.Px(8));   // 灰字名最长的那个也不压到值
                var dot = new Label { Text = "●", AutoSize = true, Font = Theme.Small, ForeColor = Light(status), Location = new Point(px, y + Theme.Px(1)), BackColor = Theme.Back };
                var head = new Label { Text = title, AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text, BackColor = Theme.Back };
                var st = new Label { Text = CalibrationProfile.StatusName(status), AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, BackColor = Theme.Back };
                Controls.AddRange(new Control[] { dot, head, st });
                head.Location = new Point(dot.Right + Theme.Px(2), y);
                st.Location = new Point(head.Right + Theme.Px(6), y + Theme.Px(1));
                y = head.Bottom + Theme.Px(6);
                for (int i = 0; i + 1 < kv.Length; i += 2)
                {
                    var k = new Label { Text = kv[i], AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, BackColor = Theme.Back, Location = new Point(px, y + Theme.Px(1)) };
                    var v = new Label { Text = kv[i + 1], AutoSize = true, MaximumSize = new Size(width - px * 2 - kw, 0), ForeColor = Theme.Text, BackColor = Theme.Back, Location = new Point(px + kw, y) };
                    Controls.AddRange(new Control[] { k, v });
                    y = Math.Max(k.Bottom, v.Bottom) + Theme.Px(3);
                }
                Height = y + Theme.Px(8);
            }
            protected override void OnPaint(PaintEventArgs e) { Theme.FillRound(e.Graphics, this, ClientRectangle, Theme.PanelRadius, Theme.Back, Color.Empty); }
        }

        /// <summary>体检单：上面叠画留出盲测「仿真预测（橙）vs 实测（黑）」；下面 system、material 两张对称卡片、盲测核心徽章和对照表。</summary>
        void ShowReport()
        {
            Func<double, string, string> n = (v, f) => double.IsNaN(v) ? "—" : Theme.Num(v, f);
            object sys = UndtJson.Get(Doc, "system"), mat = UndtJson.Get(Doc, "material"), se = UndtJson.Get(Doc, "scope_evidence");
            object acq = UndtJson.Get(sys, "acquisition"), ch = UndtJson.Get(sys, "chain_response"), nz = UndtJson.Get(sys, "noise"), ck = UndtJson.Get(sys, "checks");
            object[] band = UndtJson.Arr(ch, "band_hz");
            string noise = string.Join("；", (UndtJson.Arr(nz, "by_gain") ?? new object[0]).Select(r => n(UndtJson.Num(r, "rms"), "0.0#") + " @ " + n(UndtJson.Num(r, "gain_db"), "0.#") + " dB"));
            Func<string, string> chk = k => { object c = UndtJson.Get(ck, k); return c == null ? "没做" : (bool)UndtJson.Get(c, "passed") ? "合格" : "不合格"; };
            object vL = UndtJson.Get(UndtJson.Get(mat, "velocity"), "L"), mL = UndtJson.Get(UndtJson.Get(mat, "modes"), "L"), al = UndtJson.Get(mL, "alpha_ref_np_per_m"), eta = UndtJson.Get(mat, "eta_eff_per_m"), cmp = UndtJson.Get(mat, "batch_comparison");
            string verdict = cmp == null ? "同批（一步标定）" : UndtJson.Str(cmp, "verdict") == "different" ? "不同批" : UndtJson.Str(cmp, "verdict") == "consistent" ? "一致（可视为同批）" : "比不出来";
            Report.SuspendLayout();
            Report.Controls.Clear();
            int cw = (Report.Width - Theme.Px(30)) / 2;
            var cards = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            cards.Controls.Add(new SheetCard("system 系统", UndtJson.Str(sys, "status"), cw,
                "编号", UndtJson.Str(sys, "system_id"), "SHA-256", UndtJson.Str(sys, "sha256").Substring(0, 16) + "…",
                "整链谱", n(System.Convert.ToDouble(band[0]) / 1e6, "0.##") + "–" + n(System.Convert.ToDouble(band[1]) / 1e6, "0.##") + " MHz",
                "系统零点", UndtJson.Get(UndtJson.Get(acq, "t_zero_s"), "value_used") == null ? "没标" : n(UndtJson.Num(UndtJson.Get(acq, "t_zero_s"), "value_used") * 1e6, "0.000") + " µs",
                "噪底 σ_n", noise.Length > 0 ? noise : "没有重复帧", "增益线性", chk("gain_linearity"), "延迟窗对时", chk("window_timing")));
            var mrows = new List<string>
            {
                "编号", UndtJson.Str(mat, "material_id") + " · " + UndtJson.Str(mat, "material_batch"), "SHA-256", UndtJson.Str(mat, "sha256").Substring(0, 16) + "…",
                "纵波声速", n(UndtJson.Num(vL, "value_used"), "0.0") + " m/s（" + (UndtJson.Str(vL, "source") == "fit" ? "实测" : "手册") + "）",
                "纵波衰减", n(UndtJson.Num(al, "value_used") * 8.685889638 / 1e3, "0.0000") + " dB/mm（" + StatusOf(al) + "）",
                "η_eff", (UndtJson.Get(eta, "value_used") == null ? "无" : n(UndtJson.Num(eta, "value_used"), "0.000") + " /m") + "（" + StatusOf(eta) + "）",
                "批次对比", verdict,
            };
            if (cmp != null && UndtJson.Str(cmp, "verdict") == "different")
                mrows.AddRange(new[] { "批次差", "声速 " + n(100 * UndtJson.Num(cmp, "delta_c_rel"), "+0.00;-0.00") + " % · 衰减 " + n(100 * UndtJson.Num(cmp, "delta_alpha_rel"), "+0;-0") + " %" });
            cards.Controls.Add(new SheetCard("material 材料", UndtJson.Str(mat, "status"), cw, mrows.ToArray()));
            Report.Controls.Add(cards);
            object[] rows = UndtJson.Arr(se, "results") ?? new object[0];
            object first = rows.FirstOrDefault(r => UndtJson.Str(r, "quantity") == "hole_amplitude");
            if (first != null)
            {
                // 核心徽章：留出孔的本方案误差 vs 手册基线误差
                object pass = UndtJson.Get(first, "passed");
                bool ok = pass is bool && (bool)pass;
                var badge = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Theme.Panel, Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(8)) };
                badge.Controls.Add(new Label { Text = (ok ? "✓ 盲测 " : "✗ 盲测 ") + n(UndtJson.Num(first, "error_db"), "+0.00;-0.00") + " dB", AutoSize = true, Font = Theme.Head, ForeColor = Color.White, BackColor = ok ? Theme.Green : Theme.Red, Padding = new Padding(Theme.Px(8), Theme.Px(3), Theme.Px(8), Theme.Px(3)), Margin = new Padding(0, 0, Theme.Px(10), 0) });
                badge.Controls.Add(new Label { Text = "手册基线 " + (UndtJson.Get(first, "baseline_error_db") == null ? "—" : n(UndtJson.Num(first, "baseline_error_db"), "+0.00;-0.00") + " dB") + " · 门限 ±" + n(UndtJson.Num(first, "tolerance_db"), "0.0#") + " dB", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(6), 0, 0) });
                Report.Controls.Add(badge);
            }
            Report.Controls.Add(new Label { Text = "留出盲测（冻结参数后预测，和手册基线同一读法对照）", AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(4)) });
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
                Overlay.SetTrace(UndtJson.Arr(w, "measured").Select(v => System.Convert.ToSingle(v)).ToArray(), UndtJson.Num(w, "t_first_s") * 1e6, UndtJson.Num(w, "dt_s") * 1e6, false, UndtJson.Arr(w, "predicted").Select(v => System.Convert.ToSingle(v)).ToArray());
            else Overlay.SetTrace(null, 0, 1, false);
        }

        void SaveAs()
        {
            if (!Fresh) { Say("求解结果已过期（之后重采或改过参数）：先重新求解", Theme.Orange); return; }
            using (var d = new SaveFileDialog { Filter = "UNDT 标定档案 (*.undtcal.json)|*.undtcal.json", FileName = Path.GetFileName(CalPath), Title = "保存标定档案" })
                if (d.ShowDialog(this) == DialogResult.OK) { File.Copy(CalPath, d.FileName, true); Say("已保存 " + d.FileName, Theme.Green); }
        }

        /// <summary>应用到当前仿真：主窗口导入这份档案（同「导入标定配置」），然后关掉向导。结果过期（之后重采、改参数）不许应用。</summary>
        internal void Apply()
        {
            if (!Fresh) { Say("求解结果已过期（之后重采或改过参数）：先重新求解", Theme.Orange); return; }
            apply(CalPath);
            Close();
        }
    }
}
