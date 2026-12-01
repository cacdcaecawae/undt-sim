// 实验标定向导（标定 ▾ → 新建实验标定向导…，M3）：四步和现场操作卡一一对应——① 系统体检 → ② 参考试块 → ③ 目标件材料 → ④ 留出盲测与体检单。
// 采集走隔离的小进程 bin\TpacGrab.exe（直连 TPAC / 模拟 / 导入已有文件夹，同一个适配器；TPAC SDK 不进本程序），
// 数据写成契约 v2 的 .undtset.json，求解调离线 CLI python -m undt.expcal fit → validate → publish，出来的 .undtcal.json 可以直接应用到当前工程。
// 通用：试块表从试块库（BlockSheet，选用的那几块）来、现场还能增删，延迟窗按设备最大点数自动算，门、护栏线、读数都是通用机制，没有为哪套试块写的分支。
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
        /// <summary>主门（第 0 个）能用鼠标拖：两边的竖线改起止，门里面整体平移；松手发 GateMoved。母材背景框的门是按孔径算的，不让拖。</summary>
        public bool Draggable;
        public event Action GateMoved;
        int drag;                     // 0 没拖、1 拖起点、2 拖止点、3 整体平移
        double grabT, from0, to0;
        public WizardScope() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); BackColor = Theme.Panel; }
        internal int[] Trace { get { return trace; } }
        internal double T0 { get { return t0; } }
        internal double Dt { get { return dt; } }
        internal double Full { get { return full; } }
        double hold;                 // 合成 A 扫的纵轴：这次对准以来见过的最大峰（Clear 清零）
        /// <summary>画的是合成 A 扫（全部发收对对齐相加）：不是哪一道的 ADC 计数，满刻度 % 没有意义，不画 20–80 % 和削波线；纵轴按这次对准以来见过的最大峰定（峰在 80 %）、只涨不缩——
        /// 以前每帧都按这一帧的峰缩放，挪探头找最大回波时屏上的峰永远一样高，看不出变大变小（GPT 审查 #8）。</summary>
        internal bool Synth { get; private set; }
        public void Set(int[] a, double start, double step, double fullScale, bool synth = false)
        {
            trace = a; t0 = start; dt = step; Synth = synth;
            if (synth) hold = Math.Max(hold, Math.Max(1, a.Length == 0 ? 0 : a.Max(v => Math.Abs((double)v))) / 0.8);
            full = synth ? hold : fullScale;
            Invalidate();
        }
        public void Clear() { trace = null; hold = 0; GateFrom = GateTo = Guard = double.NaN; Extra.Clear(); Draggable = false; Invalidate(); }
        Rectangle Plot { get { return Rectangle.FromLTRB(Theme.Px(44), Theme.Px(34), Width - Theme.Px(2), Height - Theme.Px(30)); } }
        double T1 { get { return trace == null ? t0 : t0 + (trace.Length - 1) * dt; } }
        double V0 { get { return t0; } }   // 画整个采集窗（窗是按试块建议或自己设的，不再满窗）
        double V1 { get { return Math.Max(t0 + dt, T1); } }
        internal double[] Shown { get { return new[] { V0, V1 }; } }
        float X(double t) { Rectangle p = Plot; return p.Left + (float)((t - V0) / Math.Max(1e-12, V1 - V0) * p.Width); }
        double TimeAt(int px) { Rectangle p = Plot; return V0 + (px - p.Left) / (double)Math.Max(1, p.Width) * (V1 - V0); }
        bool CanDrag { get { return Draggable && trace != null && trace.Length > 1 && !double.IsNaN(GateFrom); } }

        /// <summary>把主门改成 [from, to]（拖动和测试都走这里）：夹在采到的窗里，至少宽 4 个采样；发 GateMoved。
        /// 可以拖过护栏线：它只是孔径最外那一对最早的侧壁波，侧壁波进门的对求解端逐对去掉。以前夹在护栏线上，宽孔径时门尾收在峰后 0.3 µs、把孔自己的回波截掉（2026-12-01 用户：「为啥一直阻挡我」）。</summary>
        internal void MoveGate(double from, double to)
        {
            double lo = t0, hi = T1, w = 4 * dt;
            to = Math.Max(lo + w, Math.Min(hi, to));
            from = Math.Max(lo, Math.Min(to - w, from));
            GateFrom = from; GateTo = to;
            Invalidate();
            if (GateMoved != null) GateMoved();
        }

        int Hit(int x)
        {
            int tol = Theme.Px(5);
            if (Math.Abs(x - X(GateFrom)) <= tol) return 1;
            if (Math.Abs(x - X(GateTo)) <= tol) return 2;
            return x > X(GateFrom) && x < X(GateTo) ? 3 : 0;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !CanDrag || !Plot.Contains(e.Location)) return;
            drag = Hit(e.X);
            grabT = TimeAt(e.X); from0 = GateFrom; to0 = GateTo;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (drag == 0)
            {
                int h = CanDrag && Plot.Contains(e.Location) ? Hit(e.X) : 0;
                Cursor = h == 1 || h == 2 ? Cursors.SizeWE : h == 3 ? Cursors.SizeAll : Cursors.Default;
                return;
            }
            double d = TimeAt(e.X) - grabT;
            GateFrom = drag == 2 ? from0 : from0 + d;
            GateTo = drag == 1 ? to0 : to0 + d;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (drag == 0) return;
            drag = 0;
            MoveGate(Math.Min(GateFrom, GateTo), Math.Max(GateFrom, GateTo));
        }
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
            using (var ax = new Pen(Theme.Grid, 1)) g.DrawLine(ax, p.Left, mid, p.Right, mid);
            if (Synth && trace != null)
                TextRenderer.DrawText(g, "全部发收对对齐相加 · 纵轴按这次对准见过的最大峰", Theme.Tick, new Point(p.Left + Theme.Px(6), p.Top + Theme.Px(4)), Theme.Muted, TextFormatFlags.NoPadding);
            else
            {
                using (var safe = new SolidBrush(Color.FromArgb(28, Theme.Green)))
                {
                    g.FillRectangle(safe, p.Left, y(0.8 * full), p.Width, y(0.2 * full) - y(0.8 * full));
                    g.FillRectangle(safe, p.Left, y(-0.2 * full), p.Width, y(-0.8 * full) - y(-0.2 * full));
                }
                using (var red = new Pen(Theme.Red, 1)) { g.DrawLine(red, p.Left, y(0.98 * full), p.Right, y(0.98 * full)); g.DrawLine(red, p.Left, y(-0.98 * full), p.Right, y(-0.98 * full)); }
                TextRenderer.DrawText(g, "+98 %", Theme.Tick, new Point(Theme.Px(4), (int)y(0.98 * full) - Theme.Tick.Height / 2), Theme.Red, TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, "80 %", Theme.Tick, new Point(Theme.Px(10), (int)y(0.8 * full) - Theme.Tick.Height / 2), Theme.Muted, TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, "20 %", Theme.Tick, new Point(Theme.Px(10), (int)y(0.2 * full) - Theme.Tick.Height / 2), Theme.Muted, TextFormatFlags.NoPadding);
            }
            if (trace == null || trace.Length < 2)
            {
                TextRenderer.DrawText(g, "实时 A 扫（连接后显示）", Theme.Body, p, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            double v0 = V0, t1 = V1;
            Func<double, float> x = t => p.Left + (float)((t - v0) / (t1 - v0) * p.Width);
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
            if (!double.IsNaN(Guard) && Guard >= v0 && Guard <= t1)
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
                double t = v0 + (t1 - v0) * k / 4;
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
                // 只画显示段里的样点（前后各多一个，连线到边上）
                int i0 = Math.Max(0, (int)Math.Floor((V0 - t0) / dt)), i1 = Math.Min(trace.Length - 1, (int)Math.Ceiling((V1 - t0) / dt)), n = i1 - i0 + 1;
                if (n <= p.Width)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    if (n >= 2) g.DrawLines(pen, Enumerable.Range(i0, n).Select(i => new PointF(x(t0 + i * dt), y(trace[i]))).ToArray());
                    g.SmoothingMode = SmoothingMode.None;
                    return;
                }
                for (int col = 0; col < p.Width; col++)
                {
                    int a = i0 + (int)((long)col * n / p.Width), b = Math.Max(a + 1, i0 + (int)((long)(col + 1) * n / p.Width));
                    int lo = int.MaxValue, hi = int.MinValue;
                    // 从上一列最后一个样点算起：相邻两列的竖线首尾相接（以前各算各的，回波那段陡、两列之间空一截，A 扫看着断断续续）
                    for (int i = Math.Max(i0, a - 1); i < b && i <= i1; i++) { if (trace[i] < lo) lo = trace[i]; if (trace[i] > hi) hi = trace[i]; }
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
        /// <summary>Ring：采集位置离圆心 / 圆盘直径、阵列长 / 圆盘直径（按实物比例画，选中的那一处画出沿圆周摆的阵列；0 = 不画阵列）。
        /// 以前位置画在 0.31 倍直径（Φ160 上像离中心 50 mm），真机上照着画把 102 mm 的阵列摆到了边上。</summary>
        public float RingFrac { get; set; } = 0.31f;
        public float ArrayFrac { get; set; }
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
                        float px = mode == Kind.Ring ? cx + (float)Math.Cos(a) * d * RingFrac : r.Left + Theme.Px(16) + (r.Width - Theme.Px(32)) * (count == 1 ? 0.5f : k / (float)(count - 1));
                        float py = mode == Kind.Ring ? cy + (float)Math.Sin(a) * d * RingFrac : cy;
                        dots.Add(new PointF(px, py));
                        bool done = k < got.Length && got[k], on = k == sel;
                        if (on && mode == Kind.Ring && ArrayFrac > 0)   // 选中的那一处：阵列沿圆周（切向）摆，两头离边最远
                        {
                            float arrX = -(float)Math.Sin(a) * d * ArrayFrac / 2, arrY = (float)Math.Cos(a) * d * ArrayFrac / 2;
                            using (var bar = new Pen(Color.FromArgb(150, Theme.Accent), Math.Max(4f, 4 * Theme.K)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                                g.DrawLine(bar, px - arrX, py - arrY, px + arrX, py + arrY);
                        }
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

    /// <summary>试块清单：只读的六列表（名称 | 孔深 B | 孔径 Φ | 直径 D | 总厚 C | 进度），点一行选中（↑ / ↓ 也行）。
    /// 直径 D 单列出来（2026-11-30 用户：参数里没有直径）：探头孔径比试块宽多少、侧壁护栏线都看它；侧壁距 e = D / 2（试块都是圆柱、探头在端面正中）。</summary>
    sealed class BlockTable : Control
    {
        internal readonly List<CalBlock> Rows;
        int sel;
        public Func<CalBlock, string> Progress = b => "";
        public string LastHead = "进度";   // 试块库里这一列是「选用」
        public event Action Picked;
        static readonly string[] Heads = { "名称", "孔深 B", "孔径 Φ", "直径 D", "总厚 C", "进度" };
        static readonly float[] Cols = { 0.22f, 0.13f, 0.13f, 0.13f, 0.13f, 0.26f };
        const int Last = 5;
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
            for (int c = 0; c < Heads.Length; c++) TextRenderer.DrawText(g, c == Last ? LastHead : Heads[c], Theme.Small, new Rectangle(xs[c] + pad, 0, xs[c + 1] - xs[c] - pad, HeadH), Theme.Muted, one);
            using (var line = new Pen(Theme.Border)) g.DrawLine(line, 0, HeadH - 1, Width, HeadH - 1);
            for (int k = 0; k < Rows.Count; k++)
            {
                CalBlock b = Rows[k];
                int y = HeadH + k * RowH;
                if (k == Selected) using (var s = new SolidBrush(Theme.Select)) g.FillRectangle(s, 0, y, Width, RowH);
                bool hole = b.Kind != "plane";
                string prog = Progress(b);
                string[] v = { b.Id, hole ? Theme.Num(b.Depth, "0.##") : "—", hole ? (b.Kind == "sdh" ? "⌀" : "Φ") + Theme.Num(b.Dia, "0.##") : "—", b.Side > 0 ? Theme.Num(2 * b.Side, "0.##") : "—", Theme.Num(b.Height, "0.##"), prog };
                for (int c = 0; c < v.Length; c++)
                    TextRenderer.DrawText(g, v[c], c == Last ? Theme.Small : Theme.Body, new Rectangle(xs[c] + pad, y, xs[c + 1] - xs[c] - pad, RowH),
                        c == Last ? (prog.StartsWith("✓") ? Theme.Green : Theme.Muted) : Theme.Text, one);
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
        internal readonly Label Est = new Label { AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted, TextAlign = ContentAlignment.MiddleRight };   // 底栏：这一步约多少数据、最长按住多久、数据盘剩多少
        internal readonly Lamp LConn = new Lamp("未连接"), LTgc = new Lamp("TGC / DAC 关"), LAvg = new Lamp("检波 / 平均关"), LRaw = new Lamp("原始 RF"), LTx = new Lamp("发射阵元"), LAper = new Lamp("接收孔径");
        internal readonly Lamp LLin = new Lamp("增益步进"), LTim = new Lamp("延迟窗对时"), LNoise = new Lamp("电子噪底"), LGhost = new Lamp("PRF 鬼波");
        internal readonly Lamp LClip = new Lamp("门内不削波"), LLevel = new Lamp("幅值 20–80 %"), LRemount = new Lamp("重耦合极差"), LArrive = new Lamp("到时差 < 1 %（提示）");
        internal readonly Lamp LBgNoise = new Lamp("帧间噪底 / 散斑 RMS"), LBgCount = new Lamp("已采位置");
        // 第 1 步
        internal Segmented Source;                              // 0 直连 TPAC / 1 模拟 / 2 导入文件夹
        TextBox address, probeId, matName;
        Dropdown hardware;
        internal Dropdown qcPick;      // 第 ① 步的体检样件：试块库里任一块，最后一项「其他工件」填厚度（qcT）
        List<LibBlock> qcLib;
        Control qcTRow;
        internal NumBox nEl, pitch, width, f0, bw, elev, first, cl, ct, rho, baseGain, noiseFrames, digitalGain, qcT;
        internal Segmented rate;
        static readonly string[] Hardware = { "OEMPAmini", "OEMPAmax", "OEMPA1", "OEMPA2" };
        internal string DataRoot;                               // 数据文件夹（这次标定在它下面按开始时间建一个子目录；记住上次选的）
        internal Label summary;
        internal Label apertureNote, depthNote;   // 第 ① 步：探头孔径比试块 / 工件宽、侧壁太近（建议用中间几个阵元）；第 ② 步：试块的反射体都在一个深度
        Label dataLabel;
        RButton editToggle;
        Control editArea, addressRow, digitalRow;
        internal OnOff logGain;
        internal TaskRow TLin, TTim, TNoise;
        // 第 2 步
        internal BlockTable Table;
        Dropdown bKind;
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
        internal NumBox holdDepth, holdDia, holdGain, holdFrames, txCount, txStep;
        internal Segmented holdTx;                              // 留出缺陷的发法：0 单阵元全矩阵 / 1 CTFM（一组 txCount 个同时发、往后挪 txStep 个）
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
        readonly Dictionary<object, double> scales = new Dictionary<object, double>();      // 试块（CalBlock）/ 目标件（"target"）按自己的底面定的到时比例；NaN = 定不出来
        internal readonly Dictionary<string, double[]> manualGates = new Dictionary<string, double[]>();   // A 扫上拖过的门：按回波（试块几何 + 深度）记，之后对准同一个回波照用
        internal readonly Dictionary<string, double[]> manualWindows = new Dictionary<string, double[]>(); // 自己设的采集窗 [起点, 范围]（s）：同上按回波记；没设就用按试块算的建议窗
        internal readonly NumBox winFrom = new NumBox(double.NaN) { Min = 0, Max = 20000 }, winLen = new NumBox(double.NaN) { Min = 0.1, Max = 1000 };   // 起点、范围（µs），同 PaStudio 的「A 扫起点 / 范围」
        internal readonly Label winInfo = Text2("", Theme.Muted, Theme.Small);
        readonly RButton winApply = new RButton { Text = "应用" }, winSuggest = new RButton { Text = "按试块建议" };
        Control winRow;
        bool winOn;                                             // A 扫下面的采集窗行显示着（对准了一个回波、不是导入）
        double[] winShown;                                      // 框里上次写进去的窗 [起点, 范围]（µs）：只在窗本身变了时重写框，实时预览每来一帧都重写会把打了一半的字盖掉
        int maxPoints = 4095;                                   // 设备一条 A 扫最多几个点（连上时读）：采集窗不能比它长
        /// <summary>传输：td-test-2 的 mini 设 100 MB/s 实测约 50（TPAC software DEVLOG 2026-11-19：一帧 16 MB 约 3.1 帧/s），TpacGrab 也按 50 MB/s 排时隙。</summary>
        const double Throughput = 50e6;
        /// <summary>一次采集请求里传帧以外的时间（下发设置、逐 cycle 读回、扔掉切换后的第一帧、等新帧、写盘）：第一次采完按实测记，没采过 NaN。
        /// td-test-2 实测 128 阵元满窗（4095 点）单帧一次约 20 s（传帧约 2.7 s，其余约 17 s，2026-11-30）。</summary>
        double reqOverhead = double.NaN;
        // 进行中的动作：状态条写「这一步 · 在做什么 … N s」每秒走秒（真机一个动作要几十秒到几分钟，以前点了状态条一声不吭）
        System.Diagnostics.Stopwatch busyWatch;
        string phase, ticked;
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
        /// <summary>测试：换模拟设备的「真值」（现场条件：低频干扰、ADC 零点、噪声大小），下一次对准前同步过去。</summary>
        internal void SetMockTruth(Dictionary<string, object> t) { MockTruth = t; sceneDirty = true; }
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
            a.B.Click += async (s, e) => await Do(run, a.Text());
            acts.Add(a);
            PaintAct(a, 0);
            return a.B;
        }

        RButton Helper(int page, string text, Func<Task> run) { return MakeAct(page, () => text, run, helper: true); }

        internal static void Style(RButton b, int kind)   // 0 描边次按钮、1 主按钮、2 做完（柔和浅灰）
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

        public CalibWizard(Form owner, Action<string> apply, WeldSetup project = null)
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
            Dictionary<string, string> prefs = WizardPrefs.Load();
            string root;
            DataRoot = prefs.TryGetValue("data_dir", out root) && root.Length > 0 ? root : WizardPrefs.DefaultRoot;
            S.Dir = Path.Combine(DataRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            PickFiles = what =>
            {
                using (var d = new OpenFileDialog { Filter = "FMC 单帧 (*.npy;*.mat)|*.npy;*.mat", Multiselect = true, Title = "选「" + what + "」的 .npy / .mat 文件（原地重复帧多选）" })
                    return d.ShowDialog(this) == DialogResult.OK ? d.FileNames : null;
            };
            Controls.AddRange(new Control[] { title, Steps, close, body, Status, Est, Back, Next, SaveButton, ApplyButton, RateButton });
            Scope.GateMoved += GateMoved;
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
            // 改完起点、范围点「应用」才生效（同 PaStudio）：边打边生效的话，先改起点时窗会短暂盖不住门、被退回
            Style(winApply, 0); Style(winSuggest, 0);
            winApply.Click += (s, e) => { winFrom.Commit(); winLen.Commit(); ApplyWindow(); };
            foreach (NumBox n in new[] { winFrom, winLen })
            {
                n.TextChanged += (s, e) => ShowWindow();                                      // 一打字就标「已改，未应用」
                n.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) ApplyWindow(); };       // 回车 = 「应用」（NumBox 先提交了框里的数）
            }
            winSuggest.Click += (s, e) => SuggestWindow();
            winRow = Row("采集窗 起点", Box(winFrom, 64), "µs · 范围", Box(winLen, 52), "µs", winApply, winInfo, winSuggest);
            right.Controls.AddRange(new Control[] { Scope, winRow, footLamps, overlayCaption, overlayLegend, Overlay, Report });
            // 试块清单 = 试块库里选用的（按孔深排）；一块都没选用时留一行让人填
            S.Blocks.AddRange(BlockLibrary.Rows(BlockLibrary.Load()));
            if (S.Blocks.Count == 0) S.Blocks.Add(new CalBlock { Id = "块1", Tag = "块1" });
            Pages[0] = Page1(); Pages[1] = Page2(); Pages[2] = Page3(); Pages[3] = Page4();
            ApplyPrefs(prefs);
            if (project != null && !project.HasWedge) FromProject(project);
            ReadSetup();   // 代码里改框不触发 Changed：不读进来，「probe · 16 阵元」那行摘要还是 S 的初值
            left.Controls.AddRange(Pages);
            Ring.PickedPos += k => { bgSel = k; bgMode = true; Changed(); if (connected && !Import && Missing(TargetBoxes()) == null) BeginInvoke(new Action(async () => await Do(() => AimBackground(bgSel)))); };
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
        protected override void OnFormClosed(FormClosedEventArgs e) { live.Stop(); Grab.Dispose(); foreach (NumBox n in AllNum()) n.Commit(); SavePrefs(); SaveManifest(); base.OnFormClosed(e); }   // 只在「修改参数」里改了、没连接就关窗：也记住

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
                footLamps.Visible = winRow.Visible = false;
                right.Rule = 0;
            }
            else
            {
                footLamps.Shown = FootLamps();
                int lh = footLamps.Fit(rw);
                footLamps.Visible = lh > 0;
                footLamps.Location = new Point(sp, right.Height - sp - lh);
                right.Rule = lh > 0 ? footLamps.Top - Theme.Px(10) : 0;
                int bottom = lh > 0 ? right.Rule - Theme.Px(10) : right.Height - sp;
                winRow.Visible = winOn;
                if (winOn) { winRow.Location = new Point(sp, bottom - winRow.Height); bottom = winRow.Top - Theme.Px(6); }
                Scope.Bounds = new Rectangle(sp, sp, rw, bottom - sp);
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
            int ew = Est.Text.Length == 0 ? 0 : TextRenderer.MeasureText(Est.Text, Est.Font).Width + Theme.Px(4);
            Est.Bounds = new Rectangle(x - ew, Height - foot + 1, ew, foot - 2);
            if (ew > 0) x -= ew + Theme.Px(16);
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
            if (page == 3) return new[] { LClip, LLevel, LArrive };
            return new[] { LClip, LLevel, LRemount, LArrive };
        }

        internal void Go(int k)
        {
            if (k < 0 || k > 3) return;
            page = k;
            Steps.Current = k;
            for (int i = 0; i < 4; i++) Pages[i].Visible = i == k;
            target = null;
            ShowWindow();
            Scope.Clear();
            Scope.Caption = k == 0 ? QcCaption : "";
            LClip.Set(0, "门内不削波"); LLevel.Set(0, "幅值 20–80 %"); LArrive.Set(0, "到时差 < 1 %（提示）");   // 上一步留下的读数不带过来
            // 探头示意只有一个：第 ① 步在「系统体检」卡片顶上，第 ② 步在「当前试块」卡片顶上
            WizCard host = k == 0 ? checkCard : k == 1 ? blockCard : null;
            if (host != null && Guide.Parent != host.Body) { host.Body.Controls.Add(Guide); host.Body.Controls.SetChildIndex(Guide, k == 0 ? 1 : 0); }   // 第 ① 步排在「体检样件」那行下面
            if (k == 0) Guide.Show(WizardGuide.Kind.Hold, QcHint);
            if (k == 1) { shownBlock = null; ShowBlock(); }   // 换页进来：屏上是别的页的帧
            Say(k == 0 ? "选采集源并连接，然后做 3 项体检" : k == 1 ? "逐块采集：先低增益看一眼底面定声速比例（自动），再高增益采孔、低增益采台阶面 / 底波，各重耦合 3 次" :
                k == 2 ? "目标件：同批沿用参考块，不同批独立标定（底波 + 母材多位置）" : "可选：采留出缺陷；然后开始求解", Theme.Muted);
            Sync();
            if (k == 2) ShowTarget();   // 尺寸没填时的提示在 Sync 之后写（Sync 不改状态条）
            if (k == 3) ShowHoldout();
        }

        void Say(string text, Color c) { Status.Text = text; Status.ForeColor = c; }

        /// <summary>进行中的动作换到下一个阶段（对准、调增益、采第几档……）：状态条马上改写并接着走秒；没有动作在跑（换页时自动对准）只记下不写。</summary>
        void Phase(string text) { phase = text; Tick(); }
        void Tick() { if (busyWatch == null) return; ticked = phase + " … " + (int)busyWatch.Elapsed.TotalSeconds + " s" + (voidNote == null ? "" : " · " + voidNote); Say(ticked, Theme.Muted); }

        // 作废的提示带到下一个动作做完：改了尺寸马上自动重新对准，「处理中」和对准结果会把「N 组作废」盖掉，人就不知道要重采（td-test-2：底波作废了没人发现）
        string voidNote;

        // 行：灰字名字 + 控件 + 单位
        internal static Control Row(params object[] items)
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
        internal static Control Box(TextBox b, int w) { return new Field(b) { Width = Theme.Px(w), Height = Theme.CtlH }; }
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
        internal async Task<bool> Do(Func<Task> act, string label = null)
        {
            if (busy) return false;
            busy = true;
            foreach (NumBox n in AllNum()) n.Commit();
            // 采集窗框里改了还没应用：先按框里的数应用；不合格（盖不住门、超过点数）就不做这个动作，红字说原因（以前一对准就被建议窗盖回去，改的数悄悄没了）
            if (WinPending && !ApplyWindow()) { LastError = Status.Text; busy = false; Changed(); return false; }
            // 走秒：动作中间有人另写了状态（橙字提醒、阶段结果）就不盖掉它，下一个 Phase 再接着走
            busyWatch = System.Diagnostics.Stopwatch.StartNew();
            Phase(label ?? "处理中");
            var tick = new Timer { Interval = 1000 };
            tick.Tick += (s, e) => { if (Status.Text == ticked) Tick(); };
            tick.Start();
            try
            {
                await act();
                if (!IsDisposed && Status.Text == ticked) Say((label ?? "处理") + " 完成 · " + (int)busyWatch.Elapsed.TotalSeconds + " s", Theme.Green);   // 动作自己没写结果：至少说一声做完了
                return true;
            }
            // 和外部进程（采集程序、Python）打交道的边界：它们的任何失败——报错、超时、被取消、进程没了——都变成状态条上的一行红字，向导不崩
            catch (Exception e)
            { Say(e.Message.Split('\n')[0], Theme.Red); AppendError(e.Message); return false; }
            finally
            {
                tick.Dispose();
                busyWatch = null;
                busy = false;
                if (voidNote != null && !IsDisposed) Say(Status.Text + " · " + voidNote, Status.ForeColor == Theme.Red ? Theme.Red : Theme.Orange);
                voidNote = null;
                if (!IsDisposed) Changed();
                if (closeAfter && !IsDisposed) BeginInvoke(new Action(Close));
                else if (reaim != null && !IsDisposed) { Func<Task> f = reaim; reaim = null; BeginInvoke(new Action(async () => await Do(f, "对准"))); }
            }
        }

        internal string LastError = "";
        internal bool Busy { get { return busy; } }
        void AppendError(string m) { LastError = m; }
        IEnumerable<NumBox> AllNum() { return new[] { nEl, pitch, width, f0, bw, elev, first, cl, ct, rho, baseGain, noiseFrames, digitalGain, bDepth, bDia, bHeight, bSide, bStep, hiGain, loGain, holeFrames, tgtT, tgtSide, tgtGain, bgN, bgFrames, roi0, roi1, bgGain, holdDepth, holdDia, holdGain, holdFrames, txCount, txStep, winFrom, winLen }.Where(n => n != null); }

        // ---------------- 状态：读界面、作废、刷新 ----------------

        /// <summary>界面上任何参数变了：读进数据集 → 依赖变了的采集组作废 → 刷新状态和主按钮。</summary>
        void Changed()
        {
            if (building || IsDisposed) return;
            ReadSetup();
            ReadTarget();
            Expire();
            SaveManifest();
            Sync();
        }

        /// <summary>清单跟着采集组走：登记、重采、作废之后（Changed，每个动作做完都走）内容一变就原子重写一次。以前只在点「开始求解」时写：
        /// td-test-2 上求解 64 分钟，不想等就只能不求解关向导——原始帧还在，但哪个文件是哪块试块哪次耦合、门、几何都只在内存里，关窗就没了。
        /// 还没采过不写；写不出来（盘满、没权限）橙字说，不拦采集，下次再写。</summary>
        void SaveManifest()
        {
            if (S.Acqs.Count == 0 && writtenPrint == null || !Directory.Exists(S.Dir)) return;
            string id = DatasetId, print = S.Fingerprint(id);
            if (print == writtenPrint) return;
            try { S.WriteManifest(Path.Combine(S.Dir, id + ".undtset.json"), id); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            { Say("清单没写出（" + e.Message + "）：采到的帧还在 " + S.Dir + "，下次采完再写", Theme.Orange); return; }
            manifestVersion++; writtenPrint = print; writtenAt = DateTime.Now;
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
                case "hold": return sys + "|" + S.Holdout.Geometry + "|" + N(S.TargetT) + "|" + N(S.TargetSide) + "|" + S.SameBatch + "|" + (a.Tx == null ? "fmc" : a.Tx[0] + "/" + a.Tx[1]);
                case "lin": case "tim": case "noise": return sys;   // 体检查的是仪器，不依赖试块表：改试块不作废它们
                default: return sys + "|" + (S.Blocks.Contains(a.Block) ? a.Block.Geometry : "（这一行删了）");
            }
        }

        void Expire()
        {
            List<CalAcq> gone = S.Acqs.Where(a => KeyOf(a) != a.Key).ToList();
            if (gone.Count == 0) return;
            foreach (CalAcq a in gone) S.Remove(a.Group);
            // 作废了的耦合从第一次缺的补起：计数停在原处时只补采最后一次、却显示「✓ 已耦合 3 次」（td-test-2：底波 3 组作废后只补了 1 / 3）
            int Rewind(int at, Func<int, bool> has) { return Enumerable.Range(0, at + 1).Where(m => !has(m)).DefaultIfEmpty(at).First(); }
            bwMount = Rewind(bwMount, m => HasAt("tgt-bw", m));
            holdMount = Rewind(holdMount, m => HasAt("hold", m));
            foreach (CalBlock b in mounts.Keys.ToList()) mounts[b] = Rewind(mounts[b], m => MountDone(b, m));
            voidNote = "参数改了，" + gone.Count + " 组采集作废、要重采";
            Say("参数改了：" + gone.Count + " 组采集作废（" + string.Join("、", gone.Take(3).Select(a => a.Group)) + (gone.Count > 3 ? " …" : "") + "），要重采；原文件挪进了数据目录的 " + CalibSession.Superseded + "\\", Theme.Orange);
        }

        /// <summary>刷新各页的状态字、任务行、主按钮、保存 / 应用（求解结果过期就变灰）。</summary>
        void Sync()
        {
            if (building || IsDisposed) return;
            summary.Text = S.ProbeId + " · " + S.Elements + " 阵元 · " + Theme.Num(S.F0 / 1e6, "0.##") + " MHz · " + (rate.Selected == 0 ? "50" : "25") + " MHz 采样 · " + S.MaterialName;
            apertureNote.Text = ApertureAdvice() ?? "";   // 只是提示（照样能采），不拦
            apertureNote.Visible = apertureNote.Text.Length > 0;
            depthNote.Text = DepthAdvice() ?? "";
            depthNote.Visible = depthNote.Text.Length > 0;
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
            double free = FreeBytes();
            dataLabel.Text = DataRoot + (double.IsNaN(free) ? "" : " · 剩 " + Bytes(free));
            bool tight;
            Est.Text = Estimate(free, out tight);
            Est.ForeColor = tight ? Theme.Red : Theme.Muted;
            txCount.Enabled = txStep.Enabled = holdTx.Selected == 1;
            Emphasize();
            Arrange();
        }

        // ---------------- 探头孔径、试块深度：采之前就能看出来标不准的 ----------------

        /// <summary>求解时要按幅值用、会逐对去掉侧壁对的反射体（名字、深 mm、侧壁距 e mm、是不是平面）：试块清单的孔、只有底面的阶梯块的底面、
        /// 量衰减的目标件底面（不同批）、留出缺陷；没有侧壁（e = 0）的不列。体检样件（门画在合成 A 扫上，不去掉对）、有孔试块的台阶面 / 底面（只当到时）不算。</summary>
        IEnumerable<Tuple<string, double, double, bool>> SideFeatures()
        {
            foreach (CalBlock b in S.Blocks.Where(b => b.Side > 0))
            {
                if (b.Kind != "plane") yield return Tuple.Create(b.Id + " 的孔", b.Depth, b.Side, false);
                else if (b.Backwall) yield return Tuple.Create(b.Id + " 的底面", b.Height, b.Side, true);
            }
            if (!double.IsNaN(S.TargetT) && S.TargetSide > 0)
            {
                if (!S.SameBatch) yield return Tuple.Create("目标件底面", S.TargetT, S.TargetSide, true);
                if (!double.IsNaN(S.Holdout.Depth)) yield return Tuple.Create("留出缺陷", S.Holdout.Depth, S.TargetSide, false);
            }
        }

        /// <summary>探头孔径对哪块试块 / 工件偏宽到不划算：照样能采——侧壁波进门、回波被门截断、伸出端面的收发对求解时逐对去掉（Clean，同 undtcal._sidewall_keep），
        /// 档案照样是全孔径的；剩下的不到三成时在第 ① 步橙字说（S、幅值只靠这一点对，噪声大），并按同一个量算出用中间几个阵元就都过三成（二分，Sync 里算得快）。
        /// 以前侧壁一近就红字、对准时拦，宽孔径只能少用阵元，档案就不是全孔径的（2026-11-30 用户：128 阵元在 F13-380 上采、仿真要全部阵元）。
        /// 几何推算（128 阵元 0.8 mm、2.25 MHz 70 %，门按 GateEnd）：F13-5-380（Φ125）的孔还剩 82 %、F13-5-255（Φ100）52 %、Φ160 × 420 的孔 100 %、它的底面 66 %；
        /// Φ50 的 F13（5 MHz）只剩 3–8 %。</summary>
        internal string ApertureAdvice()
        {
            var feats = SideFeatures().ToList();
            Func<int, Tuple<string, double, double, bool>, double> use = (k, f) =>
                S.Clean(f.Item2, f.Item3, f.Item4, GateEnd(0, S.SideDelay(f.Item2, f.Item3, k, f.Item4), f.Item4), out _, k);
            var worst = feats.Select(f => Tuple.Create(f, use(S.Elements, f))).OrderBy(p => p.Item2).FirstOrDefault();
            if (worst == null || worst.Item2 >= 0.3) return null;
            Func<int, bool> fits = k => feats.All(f => use(k, f) >= 0.3);
            int lo = 8, hi = S.Elements - 1, best = 0;   // 阵元越少剩得越多（大体单调）：二分找最多的那个
            while (lo <= hi) { int k = (lo + hi) / 2; if (fits(k)) { best = k; lo = k + 1; } else hi = k - 1; }
            var bad = worst.Item1;
            return "探头孔径 " + Theme.Num((S.Elements - 1) * S.Pitch * 1e3, "0.#") + " mm（" + S.Elements + " 阵元）对 " + bad.Item1 + "（直径 " + Theme.Num(2 * bad.Item3, "0.#")
                + " mm）太宽：照样能采，但侧壁波进门、伸出端面的收发对求解时要去掉，只剩 " + Theme.Num(100 * worst.Item2, "0") + " %，S、幅值只靠这些对"
                + (best > 0 ? "。用中间 " + best + " 个阵元（起始阵元 " + (S.FirstElement + (S.Elements - best) / 2) + "，「修改参数」里改；已连接的先断开）就都过三成" : "。换更宽的试块");
        }

        /// <summary>试块清单的孔、台阶面 / 底面是不是都挤在一个深度（同类声程差 &lt; 10 %，同求解端）：那样声速和零点分不开，求解沿用手册声速，衰减也标不准。
        /// td-test-2（2026-11-30）只放了 F13-5-380-2：孔 380、台阶面 395、底面 400 mm，声速没标出来。</summary>
        internal string DepthAdvice()
        {
            if (S.Blocks.Count == 0) return null;
            var holes = S.Blocks.Where(b => b.Kind != "plane").Select(b => b.Depth).ToList();
            var planes = S.Blocks.SelectMany(b => new[] { b.Step > 0 ? b.Step : double.NaN, b.Backwall ? b.Height : double.NaN }).Where(z => !double.IsNaN(z)).ToList();
            Func<List<double>, bool> narrow = l => l.Count < 2 || l.Max() - l.Min() < 0.1 * l.Max();
            if (!narrow(holes) || !narrow(planes)) return null;
            Func<List<double>, string> span = l => l.Count == 0 ? "—" : l.Min() == l.Max() ? Theme.Num(l.Min(), "0.#") : Theme.Num(l.Min(), "0.#") + "–" + Theme.Num(l.Max(), "0.#");
            return "反射体都在差不多一个深度（孔 " + span(holes) + "、台阶面 / 底面 " + span(planes) + " mm）：声速和零点分不开（求解沿用手册声速），衰减也标不准。再选一块深度差得多的（如 25 / 50 mm 的）";
        }

        // ---------------- 数据量、数据盘 ----------------

        /// <summary>预计数据量的前提：按试块建议的窗（Span；自己改了窗看 A 扫下面那行）、发射次数 × 阵元 × 点数 × 2 字节一帧、传输 50 MB/s。</summary>
        double Fs { get { return 50e6 / (rate.Selected + 1); } }
        double FramePoints(double[] span) { return Math.Min(maxPoints, Math.Ceiling((span[1] - span[0]) * Fs) + 1); }
        static string Us(double s) { return Theme.Num(s * 1e6, "0.00"); }
        double FrameBytes(double points, int shots) { return (double)shots * S.Elements * points * 2; }
        int HoldShots { get { return holdTx.Selected == 1 ? CalibSession.Shots(S.Elements, (int)txCount.Value, (int)txStep.Value) : S.Elements; } }

        double FreeBytes()
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(DataRoot))).AvailableFreeSpace; }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException || e is NotSupportedException) { return double.NaN; }
        }

        static string Bytes(double b) { return b >= 1e9 ? Theme.Num(b / 1e9, "0.0") + " GB" : Theme.Num(Math.Max(1, b / 1e6), "0") + " MB"; }
        static string Secs(double s) { return s >= 60 ? (int)(s / 60) + " 分 " + Theme.Num(s % 60, "0") + " s" : Theme.Num(Math.Max(0.1, s), s < 10 ? "0.0" : "0") + " s"; }

        /// <summary>这一步按现在的设置大约写多少（各次采集的帧数 × 每帧字节）、最长一次要按住多久（一组连采的帧数 × 每帧传输时间）、
        /// 数据盘还剩多少；不够了 tight（底栏红字，采集前还会再查一次）。描述实物的尺寸没填时不估。</summary>
        string Estimate(double free, out bool tight)
        {
            tight = false;
            double total = 0, hold = 0;
            // 一次采集请求按住的时间 = 传帧 + 请求本身的开销（下发设置、读回、扔帧；第一次采完按实测，见 reqOverhead）
            Action<double, double, int> acq = (frames, points, shots) => { double b = frames * FrameBytes(points, shots); total += b; hold = Math.Max(hold, b / Throughput + (double.IsNaN(reqOverhead) ? 0 : reqOverhead)); };
            int n = S.Elements;
            if (page == 0)
            {
                CalBlock q = QcPicked;   // 体检样件（「其他工件」没填厚度就先不算这 5 帧）
                if (q != null) { double tq = S.Time(q.Height); for (int k = 0; k < 5; k++) acq(1, FramePoints(Span(tq, tq)), n); }   // 增益线性 3 档、对时 2 次：单帧
                acq(Math.Max(2, noiseFrames.Value), FramePoints(Span(QuietFrom, QuietFrom + 2e-6)), n);   // 噪底：连采、只开安静段
            }
            else if (page == 1)
                foreach (CalBlock b in S.Blocks)
                {
                    double tEnd = S.Time(Math.Max(b.Height, b.Step)), ph = FramePoints(Span(S.Time(b.Depth), tEnd)), pw = FramePoints(Span(S.Time(b.Step > 0 ? b.Step : b.Height), tEnd));
                    if (b.Kind != "plane") { acq(holeFrames.Value, ph, n); acq(2, ph, n); }   // 孔（孔底到底面）：第 1 次耦合 holeFrames 帧，后两次各 1 帧
                    if (b.Step > 0 || b.Backwall) acq(3, pw, n);
                }
            else if (page == 2)
            {
                if (double.IsNaN(S.TargetT) || double.IsNaN(S.RoiZ0) || double.IsNaN(S.RoiZ1)) return "填好目标件尺寸后估算数据量";
                if (!S.SameBatch) acq(3, FramePoints(Span(S.Time(S.TargetT), S.Time(S.TargetT))), n);
                double[] g = S.BackgroundGate(S.RoiZ0, S.RoiZ1);
                for (int k = 0; k < (int)bgN.Value; k++) acq(Math.Max(2, bgFrames.Value), FramePoints(Span(g[0], g[1])), n);
            }
            else if (page == 3)
            {
                if (double.IsNaN(S.TargetT) || double.IsNaN(S.Holdout.Depth)) return "填好留出缺陷后估算数据量";
                int shots = HoldShots;
                if (shots < 1) return "";
                acq(holdFrames.Value, FramePoints(Span(S.Time(S.Holdout.Depth), S.Time(S.TargetT))), shots);
            }
            if (total <= 0) return "";
            tight = !double.IsNaN(free) && total > free;
            return "本步约 " + Bytes(total) + " · 最长一次按住" + (double.IsNaN(reqOverhead) ? " ≥ " : "约 ") + Secs(hold) + (double.IsNaN(free) ? "" : " · 数据盘剩 " + Bytes(free));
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
            hardware = new Dropdown(Hardware, 0);
            hardware.Changed += k => Changed();
            probeId = new TextBox { Text = "probe" };
            probeId.LostFocus += (s, e) => Changed();
            nEl = Num(16, 1, 128, true); first = Num(0, 0, 127, true); pitch = Num(0.6, 0.05, 5); width = Num(0.5, 0.05, 5); f0 = Num(5, 0.2, 25); bw = Num(70, 10, 150); elev = Num(10, 0.5, 50);
            rate = new Segmented("50 MHz", "25 MHz");
            rate.Changed += k => Changed();
            matName = new TextBox { Text = "steel" };
            matName.LostFocus += (s, e) => Changed();
            cl = Num(5900, 1000, 12000); ct = Num(3230, 0, 8000); rho = Num(7850, 500, 25000);
            // 噪底 8 帧和 32 帧差 ≤ 0.1 %（16 / 32 / 128 阵元模拟）；8 是帧间独立性检查（到 lag 4）够用的最少帧数
            baseGain = Num(20, -20, 100); noiseFrames = Num(8, 2, 1000, true); digitalGain = Num(0, -40, 80);
            summary = Text2("", Theme.Text);
            apertureNote = Text2("", Theme.Orange, Theme.Small);
            apertureNote.MaximumSize = new Size(Theme.Px(500), 0);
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
            dataLabel = new Label { AutoSize = false, AutoEllipsis = true, Width = Theme.Px(330), Height = Theme.CtlH, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.Text, UseMnemonic = false, Margin = new Padding(0, 0, Theme.Px(8), 0) };
            var card1 = new WizCard("设备连接",
                Row(Source), addressRow, digitalRow,
                Row("数据", dataLabel, Helper(0, "选择…", PickDataRoot)),
                Row(summary, editToggle), apertureNote, editArea,
                Row(MakeAct(0, () => "连接并锁定", Connect, () => connected, () => "✓ 重新连接"), LConn),
                readHead, readGrid);
            card1.Sub = "接触式纵波";
            TLin = new TaskRow(1, "增益线性", Text2("起始增益", Theme.Muted, Theme.Small), Box(baseGain, 44), Text2("dB", Theme.Muted, Theme.Small),
                MakeAct(0, () => "采 3 档（各差 6 dB）", CheckLinearity, () => LLin.State == 1 || LLin.State == 2, ready: () => connected));
            TTim = new TaskRow(2, "延迟窗对时", MakeAct(0, () => "采 2 次（起点差 10 µs）", CheckTiming, () => LTim.State == 1 || LTim.State == 2, ready: () => connected));
            TNoise = new TaskRow(3, "电子噪底与鬼波", Text2("帧数", Theme.Muted, Theme.Small), Box(noiseFrames, 44),
                MakeAct(0, () => "原地连采", CheckNoise, () => LNoise.State == 1 || LNoise.State == 2, ready: () => connected),
                MakeAct(0, () => "PRF 减半检查", CheckGhost, () => LGhost.State == 1 || LGhost.State == 2, () => "✓ 重查", () => connected));
            // 体检样件：第 ① 步自己选（不看第 ② 步的试块清单），按它的底面深度开延迟窗——任何厚度都在 50 MHz 一条 A 扫里，不用为体检换采样率
            // 下拉按试块库列（第 ② 步关了试块库就重列，见 ReloadQcLib）
            qcLib = BlockLibrary.Load().Where(b => b.Check() == null).ToList();
            qcPick = new Dropdown(qcLib.Select(b => b.Name.Trim()).Concat(new[] { "其他工件（填厚度）" }).ToArray(), 0);
            qcT = Num(double.NaN, 15, 2000);   // ≥ 15 mm：噪底安静段（2.5–4.5 µs）里不进底波，对时的两个窗起点错得开
            qcTRow = Row("厚度", Box(qcT, 50), "mm");
            qcTRow.Visible = false;
            qcPick.Changed += async k => { qcTRow.Visible = k == qcLib.Count; sceneDirty = true; if (page == 0) Guide.Show(WizardGuide.Kind.Hold, QcHint); Changed(); Arrange(); await QcChanged(); };
            qcT.ValueChanged += async (s, e) => { sceneDirty = true; if (page == 0) Guide.Show(WizardGuide.Kind.Hold, QcHint); if (qcPick.Selected == qcLib.Count) await QcChanged(); };
            Guide.Margin = new Padding(0, Theme.Px(2), 0, Theme.Px(12));   // 高度在 LayoutPage 里按左栏的空给
            checkCard = new WizCard("系统体检", Row("体检样件", qcPick, qcTRow), Guide, TLin, TTim, TNoise) { Sub = "3 项 · 增益、对时、噪底" };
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

        /// <summary>上次填的探头、名义材料、设备地址（WizardPrefs）填回去；读不出来的、超出范围的照旧用框里的。</summary>
        void ApplyPrefs(Dictionary<string, string> p)
        {
            Func<string, string> s = k => { string v; return p.TryGetValue(k, out v) && v.Length > 0 ? v : null; };
            Action<NumBox, string> n = (b, k) =>
            {
                double v;
                if (s(k) != null && double.TryParse(s(k), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) && v >= b.Min && v <= b.Max) b.Value = b.Integer ? Math.Round(v) : v;
            };
            if (s("probe_id") != null) probeId.Text = s("probe_id");
            if (s("material") != null) matName.Text = s("material");
            if (s("address") != null) address.Text = s("address");
            if (s("hardware") != null && Array.IndexOf(Hardware, s("hardware")) >= 0) hardware.Selected = Array.IndexOf(Hardware, s("hardware"));
            n(nEl, "n_el"); n(first, "first_element"); n(pitch, "pitch_mm"); n(width, "width_mm"); n(elev, "elevation_mm"); n(f0, "f0_mhz"); n(bw, "bw_pct");
            n(cl, "cl"); n(ct, "ct"); n(rho, "rho");
        }

        /// <summary>当前工程是接触式探头：用它的阵元数、间距、阵元宽 / 长、中心频率、带宽，盖过上次记住的——标定的就是工程里这支探头，两边各填一份会对不上
        /// （用户在工作台改成 128 阵元，向导还是 16）。楔块探头不用：向导只标接触式，默认焊缝工程的示例探头会顶掉记住的真探头。超出框范围的照旧。</summary>
        void FromProject(WeldSetup p)
        {
            Action<NumBox, double> n = (b, v) => { if (v >= b.Min && v <= b.Max) b.Value = b.Integer ? Math.Round(v) : v; };
            n(nEl, p.Elements); n(pitch, p.Pitch); n(width, p.ElemWidth); n(elev, p.Length); n(f0, p.Freq); n(bw, p.Band);
        }

        void SavePrefs()
        {
            Func<NumBox, string> v = b => CalibPython.Num(b.Value);
            WizardPrefs.Save(new Dictionary<string, string>
            {
                { "probe_id", probeId.Text.Trim() }, { "material", matName.Text.Trim() }, { "address", address.Text.Trim() }, { "hardware", hardware.Item(hardware.Selected) },
                { "n_el", v(nEl) }, { "first_element", v(first) }, { "pitch_mm", v(pitch) }, { "width_mm", v(width) }, { "elevation_mm", v(elev) }, { "f0_mhz", v(f0) }, { "bw_pct", v(bw) },
                { "cl", v(cl) }, { "ct", v(ct) }, { "rho", v(rho) },
            });
        }

        /// <summary>选数据文件夹：这次标定的原始帧、清单、档案都写在它下面按开始时间建的子目录里（这个子目录就是归档）。采了数据以后不能换。</summary>
        internal Task PickDataRoot()
        {
            if (connected || S.Acqs.Count > 0) throw new InvalidOperationException("已经连接 / 采了数据：这次标定的数据都在 " + S.Dir + "，不能中途换文件夹（关掉向导重开再选）");
            using (var d = new FolderBrowserDialog { Description = "选标定数据文件夹（原始 FMC 很大：128 阵元一次标定几 GB 到十几 GB）", SelectedPath = Directory.Exists(DataRoot) ? DataRoot : "" })
                if (d.ShowDialog(this) == DialogResult.OK) SetDataRoot(d.SelectedPath);
            return Task.CompletedTask;
        }

        internal void SetDataRoot(string root)
        {
            DataRoot = root;
            S.Dir = Path.Combine(root, Path.GetFileName(S.Dir));
            WizardPrefs.Save(new Dictionary<string, string> { { "data_dir", root } });
            Changed();
        }

        /// <summary>换采集源：断开（下次重新连接）、解锁探头参数。</summary>
        void Disconnect()
        {
            live.Stop();
            connected = false;
            target = null;
            ShowWindow();
            serial = "";
            scales.Clear();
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
            SavePrefs();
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
            // 真机连接有时要等一两分钟（设备刚被别的程序放开）：状态条走秒（Do），别让人以为卡死；没连上时第一行就写清怎么办（状态条只显示第一行）
            string addr = address.Text.Trim();
            Phase("正在连接 " + addr + "（设备刚被别的程序用过时，要 1–2 分钟才放开连接）");
            Dictionary<string, object> info;
            try { info = await Grab.Send("connect", new Dictionary<string, object> { { "address", addr }, { "hardware", hardware.Item(hardware.Selected) } }); }
            catch (Exception e) when (!Grab.Mock && (e is InvalidOperationException || e is TimeoutException))
            {
                throw new InvalidOperationException("没连上设备（" + e.Message.Split('\n')[0] + "）：设备同一时间只接一个连接，PaStudio 等程序刚断开时要 1–2 分钟才放开——确认没有别的程序连着，稍后再点「连接并锁定」", e);
            }
            device = Grab.Mock ? "mock" : UndtJson.Str(info, "hardware") + " " + UndtJson.Str(info, "serial");
            serial = Grab.Mock ? "" : UndtJson.Str(info, "serial") ?? "";
            maxPoints = (int)UndtJson.Num(info, "max_points", 4095);
            ReadSetup();
            Phase("下发探头配置、逐 cycle 读回核对");
            await Grab.Send("configure", ProbeReq(rate.Selected + 1));
            await ReadBack();
            LConn.Set(1, (Grab.Mock ? "模拟设备" : UndtJson.Str(info, "hardware") + " " + UndtJson.Str(info, "serial")) + " 已连接");
            connected = true;
            foreach (Control c in new Control[] { address, hardware, probeId, nEl, first, pitch, width, f0, bw, elev, rate }) c.Enabled = false;   // 锁死非增益参数
            string aimErr = null;
            try { await AimQc(baseGain.Value); }
            catch (InvalidOperationException e) { aimErr = e.Message; }   // 体检工件厚度还没填：连上照算，点体检时再拦
            live.Start();
            Say(aimErr != null ? "已连接；" + aimErr : "已连接并锁定探头、采样率；只允许改增益、采集窗和留出缺陷的发法", aimErr != null ? Theme.Orange : Theme.Green);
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
            one(LTgc, "tgc_off", "TGC / DAC 关"); one(LAvg, "averaging_off", "检波 / 平均关"); one(LRaw, "raw_rf", "原始 RF"); one(LTx, "tx_plan", "发射阵元"); one(LAper, "rx_aperture", "接收孔径");
            var lit = new[] { "tgc_off", "averaging_off", "raw_rf", "tx_plan", "rx_aperture" };   // 没灯的（采集窗、高压……）不符也拦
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
            foreach (double[] z in spans.Where(z => !double.IsNaN(z[0]) && !double.IsNaN(z[1])))   // 目标件、留出缺陷还没填的到那一步再查
            {
                double[] s = Span(S.Time(z[0]), S.Time(z[1]));
                var w = await Grab.Send("window", new Dictionary<string, object> { { "t_s", s }, { "margin_s", 0.0 }, { "point_factor", rate.Selected + 1 } });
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
            if (page == 0) await AimQc(baseGain.Value); else if (page == 1 && Current != null) await AimBlock(Current); else if (page == 2) await AimTarget();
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
            var blocks = S.Blocks.ToList();
            CalBlock qb = QcPicked;   // 体检样件不一定在第 ② 步的清单里
            if (qb != null && blocks.All(b => b.Id != qb.Id)) blocks.Add(qb);
            foreach (CalBlock b in blocks)
            {
                var fl = new List<object>();
                if (b.Kind != "plane") fl.Add(hole(b));
                if (b.Step > 0) fl.Add(new Dictionary<string, object> { { "kind", "fbh" }, { "x_m", 0.0 }, { "z_m", b.Step / 1e3 }, { "diameter_m", 0.015 } });
                sp[b.Id] = new Dictionary<string, object> { { "material", "ref" }, { "thickness_m", b.Height / 1e3 }, { "backwall", b.Backwall }, { "sidewall_e_m", b.Side > 0 ? (object)(b.Side / 1e3) : null }, { "flaws", fl } };
            }
            if (!double.IsNaN(S.TargetT))   // 目标件、留出缺陷还没填：模拟的「真机」上暂时没有它们
                sp["target"] = new Dictionary<string, object> { { "material", S.SameBatch ? "ref" : "target" }, { "thickness_m", S.TargetT / 1e3 }, { "backwall", true }, { "sidewall_e_m", S.TargetSide > 0 ? (object)(S.TargetSide / 1e3) : null },
                    { "flaws", double.IsNaN(S.Holdout.Depth) || double.IsNaN(S.Holdout.Dia) ? new List<object>() : new List<object> { hole(S.Holdout) } } };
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

        /// <summary>要看的到时范围 t0 ~ t1（s）前后各留到时的 10 %（至少 6 µs）：手册声速差几 % 回波也还在窗里
        /// （原来固定 ±6 µs：F13-380 / Φ160 × 420 的底波 135–142 µs，只容得下声速差 4 %）。</summary>
        static double[] Span(double t0, double t1) { return new[] { Math.Max(0, t0 - Math.Max(6e-6, 0.1 * t0)), t1 + Math.Max(6e-6, 0.1 * t1) }; }

        /// <summary>按到时范围开延迟窗（Span，设备最大点数由采集程序给）= 按试块算的建议窗；采集窗行里可以自己改（manualWindows）。
        /// 不再满窗：td-test-2 上 128 阵元满窗（4095 点）一帧 134 MB，实时 A 扫 3–5 s 才刷一次、一次采集约 20 s，用户的 PaStudio 开 20 µs 很顺（2026-11-30）；
        /// 多录的点本来就不进计算（求解只看门内）。装不下：50 MHz 下能靠 25 MHz 装下就亮出「切到 25 MHz」按钮（受控重新配置），否则让缩小范围。</summary>
        async Task<double[]> WindowT(double t0, double t1, string what)
        {
            double[] s = Span(t0, t1);
            if (Import) return new[] { s[0], s[1] - s[0] };
            var w = await Grab.Send("window", new Dictionary<string, object> { { "t_s", s }, { "margin_s", 0.0 } });
            if (!(bool)w["fits"])
            {
                bool can25 = UndtJson.Get(w, "suggest_point_factor") != null && rate.Selected == 0;
                if (can25) { RateButton.Visible = true; Arrange(); }
                throw new InvalidOperationException(what + "一个采集窗装不下（设备最多 " + UndtJson.Num(w, "points").ToString("0") + " 点）：" +
                    (can25 ? "点右下「切到 25 MHz」重新配置（已采的数据照样有效）" : "缩小深度范围，分两次采"));
            }
            return new[] { UndtJson.Num(w, "start_s"), UndtJson.Num(w, "range_s") };
        }

        /// <summary>门的后沿（#13）：峰后 2.5 µs，但不越过最早侧壁波的护栏线。护栏线内连一个脉冲（1 / 带宽）都装不下时不拦：孔、平面都收在峰后一个脉冲 + Lead，
        /// 侧壁波进了门的那几对求解端逐对去掉（undtcal._sidewall_keep，CalibSession.Clean 算还剩多少）。以前孔在这里就拦「侧壁太近」，宽孔径只能少用阵元、档案就不是全孔径的
        /// （2026-11-30 用户：128 阵元在 F13-380 上采、仿真要全部阵元）。峰后一个脉冲 + Lead（2.25 MHz 70 % 是 0.95 µs）按几何试过：F13-5-380（Φ125）配 128 阵元 0.8 mm，
        /// 门尾在峰后 0.95 µs 时还剩 82 % 的对，1.5 µs 剩 54 %、2.5 µs 剩 5 %（侧壁波进来）；再早就截掉外侧一半多的对自己的回波。</summary>
        double GateEnd(double te, double side, bool plane = false)
        {
            if (double.IsInfinity(side)) return te + 2.5e-6;
            double avail = side - S.Lead, need = 1 / (S.Bw * S.F0);   // 回波起跳在峰前 Lead，护栏线 = 起跳 + side
            if (avail < need) return te + need + S.Lead;   // 平面也留 Lead：只留一个脉冲时 5 MHz 的门尾早于「峰 + Lead」，求解端会把几乎每一对都当成回波被截断去掉
            return te + Math.Min(2.5e-6, avail);
        }

        /// <summary>按名义声速的预测到时定的门：前后各放 3 %（手册声速的误差）再留 1.5 / 2.5 µs，不越过护栏线。导入模式、和同一窗里第二个特征（底面）用它。
        /// k：这块按底面定的到时比例（没定就是 1）。</summary>
        internal double[] NominalGate(double depthMm, double sideMm, double k = 1, bool plane = false)
        {
            double tp = S.Time(depthMm) * k, side = S.SideDelay(depthMm, sideMm, 0, plane);
            // 平面和侧壁波分不开时 GateEnd 只留一个脉冲：名义到时后面照样留手册声速的 3 %，不然声速差 1 % 时深的底波整个落在门外
            // （GPT 审查 2026-11-30：导入 Φ160 × 420、实际 5850 m/s，底波峰 143.59 µs，门止于 143.01 µs，照样登记）
            bool mixed = plane && !double.IsInfinity(side) && side - S.Lead < 1 / (S.Bw * S.F0);
            double end = double.IsInfinity(side) ? tp + 0.03 * tp + 2.5e-6 : Math.Min(tp + 0.03 * tp + 2.5e-6, GateEnd(mixed ? 1.03 * tp : tp, side, plane));
            return new[] { 0.97 * tp - 1.5e-6, end };
        }

        /// <summary>把预览对准一块试块（b）或目标件（b = null，specimen "target"）上某个深度的回波：算窗（按试块建议，自己设过这个回波的窗就用自己的），预览一帧，在预测到时附近找峰，门 = 峰前 1.5 µs 到 GateEnd。
        /// 找峰：对准底面本身时按手册声速 ±10 %（底面是窗里最强的，顺手记下这块的到时比例）；试块的孔按手册声速 ±3 %（不够到台阶面），找到了记下比例；
        /// 台阶面按比例（孔定的，没有就按底面定，Scale）预测 × 比例 ±0.5 %（至少 3 个脉冲长，不够到相邻回波，SearchTol）——深块上孔底、沉孔底、底面只差 1–4 %，手册声速 ±3 % 会锁到更强的那个。
        /// 范围里还有一个差不多高（≥ 70 %）的回波就记下 _amb（到时差灯变橙、请人在 A 扫上拖门确认）；拖过的门（manualGates）照用。</summary>
        async Task Aim(CalBlock b, double depthMm, double gain, string specimen = null, double zTo = double.NaN, double sideMm = double.NaN, int mount = 0, string caption = null)
        {
            if (!connected) throw new InvalidOperationException("先在第 ① 步连接（或选导入文件夹）");   // 读回不符没连上时，对准这一步就拦（不等到采集）
            if (Import) { target = null; return; }
            await SyncScene();
            double wall = b != null ? b.Height : S.TargetT;
            bool atWall = Math.Abs(depthMm - wall) < 1e-6;
            bool plane = atWall || b != null && b.Step > 0 && Math.Abs(depthMm - b.Step) < 1e-6;   // 底面、台阶面按平面对齐，孔按一个点
            // 试块上的孔按手册声速找（±3 %，不够到相邻回波），找到的孔定这块的到时比例，台阶面、底面再按它找。以前孔也先按底面定比例（WallPeak）：
            // 128 阵元放在 F13-380 上，底面后面 1.64 µs 的侧壁角反射让比例认成 1.030 / 1.084（对的 1.016），孔的门框到了底面上（td-test-2 2026-12-01）；
            // 2026-11-30 那次比例没定出来、退回手册声速 ±3 %，孔反倒找对了。孔是一个点，后面没有角反射，用它定比例不会认错配对
            bool blockHole = b != null && !plane;
            double k = atWall || blockHole ? double.NaN : await Scale(b, specimen, mount), kk = double.IsNaN(k) ? 1 : k;
            double tp = S.Time(depthMm) * kk;
            string key = EchoKey(b, depthMm);
            double[] sug = await WindowT(tp, S.Time(double.IsNaN(zTo) ? depthMm : zTo) * kk, "深度 " + Theme.Num(depthMm, "0.#") + "–" + Theme.Num(double.IsNaN(zTo) ? depthMm : zTo, "0.#") + " mm 的回波"), mine;
            double[] w = manualWindows.TryGetValue(key, out mine) ? mine : sug;   // 自己设过这个回波的窗就用自己的
            double pulse = 1 / (S.Bw * S.F0);
            double tol = atWall ? Math.Max(1e-6, 0.1 * tp) : double.IsNaN(k) ? SearchTol(S, b, depthMm, 1, Math.Max(1e-6, 0.03 * tp)) : SearchTol(S, b, depthMm, kk, Math.Max(3 * pulse, 0.005 * tp));
            double[] manual;
            bool hand = manualGates.TryGetValue(key, out manual);
            double lo = hand ? manual[0] : tp - tol, hi = hand ? manual[1] : tp + tol;
            // 标题、属于哪块哪次耦合跟着这个对准走：屏上画的是哪一帧，标题就说哪一帧（GPT 审查 #4：以前「下一块」先改标题，预览、门还停在上一块）
            target = new Dictionary<string, object> { { "gain_analog_db", gain }, { "start_s", w[0] }, { "range_s", w[1] }, { "mock", Place(specimen ?? b.Id, 0, 0, mount) }, { "sum", SumAt(depthMm, plane) }, { "_sug", sug },
                                                      { "_caption", caption ?? Scope.Caption }, { "_block", b }, { "_mount", mount } };
            if (b == null && page == 3 && holdTx.Selected == 1) target["tx_plan"] = TxPlan();
            // 这一帧带上找峰范围当门：「没找到回波」只在这一段没削波时才下结论。以前看整窗的 clip_any：窗里后面的底面一削波，就把找峰范围里的噪声当成孔（GPT 审查 #2）
            double slo = Math.Max(lo, w[0]), shi = Math.Min(hi, w[0] + w[1]);
            if (slo < shi) target["gate_s"] = new[] { slo, shi };
            Phase("对准 " + Theme.Num(depthMm, "0.#") + " mm 的回波 · 预览一帧");
            var r = await Grab.Send("preview", Request());   // _ 开头的是向导自己的记号，不发给采集程序
            int[] a = Echo(r);   // 合成 A 扫：单道在深、粗晶的工件上只比噪声高一点（Φ160 × 420 底波 3 倍），对齐相加 75 倍
            double t0 = UndtJson.Num(r, "t0_s"), dt = UndtJson.Num(r, "dt_s"), floor = EchoFloor(r, a);
            int k0 = Math.Max(0, (int)Math.Ceiling((lo - t0) / dt)), k1 = Math.Min(a.Length - 1, (int)((hi - t0) / dt)), km = k0 <= k1 ? k0 : -1;   // -1：找峰范围不在采集窗里（窗自己改过）
            for (int i = k0; i <= k1; i++) if (Math.Abs(a[i]) > Math.Abs(a[km])) km = i;
            double tStep = b != null && b.Step > 0 && b.Step < wall ? S.Time(b.Step) : 0;
            int kw = atWall && !hand ? WallPeak(a, t0, dt, tp, tStep, pulse, floor) : -1;
            if (kw >= 0) km = kw;
            // 找峰范围里只有噪声：门放在预测到时、照样画出来让人看，这一次不做（不调增益去追噪声：td-test-2 上就这样把增益加到 55 dB、量了噪声的线性）；
            // 人在 A 扫上把门拖到回波上（手动门）之后不再查。找峰范围里有削波时回波被削平、噪声被放大，比值不可信：不下这个结论，交给门内削波的验收
            double peakX = km < 0 ? 0 : Math.Abs(a[km]);
            bool none = !hand && (km < 0 || peakX <= floor && !Clipped(r));
            bool amb = !hand && km >= 0 && !(kw >= 0 && tStep > 0) && TwoPeaks(a, k0, k1, km, (int)Math.Ceiling(2 * pulse / dt), floor);   // 台阶面已经按位置认开了，不算「两个差不多高」
            double sideAt = double.IsNaN(sideMm) ? (b == null ? 0 : b.Side) : sideMm;
            double te = none || km < 0 ? tp : t0 + km * dt, side = S.SideDelay(depthMm, sideAt, 0, plane);
            if ((atWall || blockHole) && !none) KeepScale(b, te / tp);   // 对准底面本身、试块的孔（含拖过的门）：记下这块的到时比例
            Scope.Clear();
            Scope.Guard = double.IsInfinity(side) ? double.NaN : te - S.Lead + side;   // 先画护栏线：门越过它时也看得到为什么
            double[] gate = hand ? (double[])manual.Clone() : new[] { te - 1.5e-6, GateEnd(te, side, plane) };
            target["gate_s"] = gate;
            target["_te"] = te; target["_tp"] = S.Time(depthMm); target["_amb"] = amb; target["_key"] = key; target["_side"] = side;   // _tp：按手册声速（到时差提示灯比的是它）
            target["_geom"] = new[] { depthMm, sideAt, plane ? 1.0 : 0.0 };   // 拖门后重算还剩多少对（GateMoved）
            Scope.GateFrom = gate[0]; Scope.GateTo = gate[1];
            Scope.Draggable = true;
            // A 扫画整个采集窗：窗是自己选的（或按试块建议的），看到的就是采下来的。这一帧是按找峰范围（不是最后的门）统计的：门内削波、幅值灯等下一帧再亮（GPT 审查 #2）
            Show(r, false);
            // 门是按原始时间套在每一道上的：孔径两头的回波晚到门外的，验收和求解都不用（GPT 审查 #1）。浅孔配宽孔径时大半个孔径在门外，屏上的合成 A 扫却像全框住了
            bool ctfm = target.ContainsKey("tx_plan");   // 留出缺陷按 CTFM 采：按这次的发法算盖住多少收发对
            double cov = S.Coverage(depthMm, plane, te, gate, ctfm ? (int)txCount.Value : 1, ctfm ? (int)txStep.Value : 1), half = (S.Elements - 1) * S.Pitch / 2, late = 2 * (Math.Sqrt(depthMm * depthMm / 1e6 + half * half) - depthMm / 1e3) / S.Cl;
            target["_cov"] = cov;
            // 侧壁波进了门（宽孔径放在细试块上）：照样采，求解端逐对去掉侧壁波进门、回波被门截断、阵元伸出端面的收发对，只用剩下的标 S、读幅值（Clean，同 undtcal._sidewall_keep）
            bool walls = false;
            double use = sideAt > 0 ? S.Clean(depthMm, sideAt, plane, gate[1] - te, out walls) : 1;
            target["_use"] = walls ? use : double.NaN;
            if (!none && walls)
                Say("最外几个阵元的侧壁波进了门：照样采，求解时去掉这几对，门盖住、又不混侧壁波的收发对还剩 " + Theme.Num(100 * use, "0") + " %（S、幅值只用它们，档案照样是全孔径的）", Theme.Orange);
            else if (!none && cov < 0.9)
                Say("门只盖住 " + Theme.Num(100 * cov, "0") + " % 的收发对：孔径两头的回波比中间最多晚 " + Theme.Num(late * 1e6, "0.0") + " µs 到、落在门外，验收和求解都不用它们（屏上的合成 A 扫是对齐后的）。要用全孔径就用中间一段阵元", Theme.Orange);
            if (gate[0] < w[0] || gate[1] > w[0] + w[1]) Say("采集窗（" + Us(w[0]) + " – " + Us(w[0] + w[1]) + " µs）没盖住门（" + Us(gate[0]) + " – " + Us(gate[1]) + " µs）：放宽 A 扫下面的采集窗，或点「按试块建议」", Theme.Orange);
            if (amb) Say("预测到时附近有两个差不多高的回波：在右边 A 扫上把门拖到要的那个上（拖过的门之后照用）", Theme.Orange);
            if (none)
                throw new InvalidOperationException("预测到时（" + Us(tp) + " µs）附近没找到回波：" + (km < 0 ? "它不在采集窗里" : Synth(r) ? "合成 A 扫里最高只有噪声的 " + Theme.Num(EchoTimes * peakX / Math.Max(1e-9, floor), "0.0") + " 倍（要 > " + EchoTimes + " 倍）" : "门内不到满刻度 5 %")
                    + "。查耦合、探头位置、采集窗；A 扫上看得到回波就把门拖到它上面再点");
        }

        double[] AimGate { get { return target == null ? null : (double[])target["gate_s"]; } }
        internal double[] CurrentGate { get { return AimGate; } }
        /// <summary>这次对准求解时还用得上的收发对占多少（Clean）；没有因为侧壁去掉的对是 NaN。</summary>
        internal double CurrentUse { get { object u; return target != null && target.TryGetValue("_use", out u) ? (double)u : double.NaN; } }
        internal double ScaleOf(CalBlock b) { return Known(b); }

        /// <summary>找峰范围 [k0, k1] 里除了主峰 km，离它 skip 个采样（两个脉冲长：同一个回波的副瓣不算）以外还有没有差不多高（≥ 70 %）的；
        /// 主峰本身不过 floor（只有噪声，见 EchoFloor）不算。</summary>
        internal static bool TwoPeaks(int[] a, int k0, int k1, int km, int skip, double floor)
        {
            if (a.Length == 0 || Math.Abs(a[km]) <= floor) return false;
            int second = 0;
            for (int i = k0; i <= k1; i++) if (Math.Abs(i - km) > skip) second = Math.Max(second, Math.Abs(a[i]));
            return second >= 0.7 * Math.Abs(a[km]);
        }

        /// <summary>拖过的门按「哪个回波」记：试块的固定标识 + 几何（改了尺寸就不认）+ 深度；目标件按厚度、侧壁距、留出缺陷几何。</summary>
        internal string EchoKey(CalBlock b, double depthMm)
        {
            return (b != null ? b.Name + "|" + b.Geometry : "target|" + N(S.TargetT) + "|" + N(S.TargetSide) + "|" + S.Holdout.Geometry) + "|" + N(depthMm);
        }

        /// <summary>A 扫上拖完门：这一次对准就用它（预览、采集、写清单都是这个门），也记下来——之后对准同一个回波（下一次耦合、重采）照用。</summary>
        void GateMoved()
        {
            if (target == null || !Scope.Draggable) return;
            var g = new[] { Scope.GateFrom, Scope.GateTo };
            target["gate_s"] = g;
            target["_amb"] = false;
            Retime();
            ShowArrive();
            if (target.ContainsKey("_key")) manualGates[(string)target["_key"]] = g;
            string range = Theme.Num(g[0] * 1e6, "0.00") + " – " + Theme.Num(g[1] * 1e6, "0.00") + " µs", tail = "";
            // 门尾变了，侧壁波进门、回波被门截断的对跟着变：按拖过的门重算求解还用得上多少（同 Aim 里的 Clean）
            object geo, te;
            bool walls = false;
            if (target.TryGetValue("_geom", out geo) && target.TryGetValue("_te", out te) && !double.IsNaN((double)te) && ((double[])geo)[1] > 0)
            {
                double[] q = (double[])geo;
                double use = S.Clean(q[0], q[1], q[2] > 0, g[1] - (double)te, out walls);
                target["_use"] = walls ? use : double.NaN;
                if (walls) tail = "；侧壁波进门的对求解时去掉，还剩 " + Theme.Num(100 * use, "0") + " %";
            }
            Say(Equals(target.ContainsKey("_key") ? target["_key"] : null, NoiseKey) ? "噪底门改为 " + range + "：再点「原地连采」按它重采" : "门改为 " + range + "（手动：这个回波之后都用它，改了尺寸作废）" + tail, Theme.Accent);
        }

        /// <summary>这块试块（b）或目标件（b = null）按自己的底面定的到时比例 = 实测 / 手册声速预测：低增益预览一帧，底面是窗里最强、最好认的回波（一整面，
        /// 比孔、沉孔底那一圈都大），在预测 ±10 % 里找峰。比例把声速误差和系统延时一起吸收了，同一块上的孔、台阶面按它预测，差在 0.1 % 量级（推测，没实测）。
        /// 没有完整底面、底波太弱（&lt; 5 % 满刻度）、比例出了 0.9–1.1：NaN（照旧按手册声速），也记下（不每次对准都多预览一帧），下一次耦合再试。</summary>
        async Task<double> Scale(CalBlock b, string specimen, int mount)
        {
            object key = (object)b ?? "target";
            double k;
            if (scales.TryGetValue(key, out k)) return k;
            double h = b != null ? b.Height : S.TargetT;
            if (b != null && !b.Backwall || double.IsNaN(h)) return double.NaN;
            double tp = S.Time(h);
            double[] w = await WindowT(tp, tp, "底面 " + Theme.Num(h, "0.#") + " mm");
            Phase("看 " + Theme.Num(h, "0.#") + " mm 底面定到时比例 · 预览一帧");
            var r = await Grab.Send("preview", new Dictionary<string, object> { { "gain_analog_db", b != null ? loGain.Value : tgtGain.Value }, { "start_s", w[0] }, { "range_s", w[1] }, { "mock", Place(specimen ?? b.Id, 0, 0, mount) }, { "sum", SumAt(h, true) } });
            int[] a = Echo(r);
            double t0 = UndtJson.Num(r, "t0_s"), dt = UndtJson.Num(r, "dt_s");
            int km = WallPeak(a, t0, dt, tp, b != null && b.Step > 0 ? S.Time(b.Step) : 0, 1 / (S.Bw * S.F0), EchoFloor(r, a));
            scales[key] = double.NaN;
            if (km >= 0) KeepScale(b, (t0 + km * dt) / tp);
            return scales[key];
        }

        void KeepScale(CalBlock b, double k) { scales[(object)b ?? "target"] = k >= 0.9 && k <= 1.1 ? k : double.NaN; }

        /// <summary>认底面：在 0.9–1.1 倍预测到时里找比例 k，让底面（tWall）和台阶面（tStep，0 = 没有）的预测 k·t 都落在回波上，
        /// 分数 = 两处各自 ±¼ 个脉冲长里的 |a| 最大值之和；定了 k 再在底面 ±1 个脉冲长里取最高的那半周返回，底面不过 floor（只有噪声，见 EchoFloor）返回 -1。
        /// 不能只取「范围里最强的」：沉孔底那一圈离底面只差 5 mm（F13-5/25 差 11 %、F13-380 只差 1.25 %），低增益下两个一样强甚至都削波，
        /// 模拟器里块25 就锁到了台阶面（比例 0.9125 = 台阶面实测 / 底面预测）。错配的 k 把台阶面预测推到没有回波的地方，分数只有一半。
        /// 打分的窗不能开到 ±1 个脉冲：F13-380 两处预测只差 1.7 µs，比例 0.974 时两处都够得着 4 % 前的孔底回波（都削波、分数一样高、先扫到的赢）。</summary>
        internal static int WallPeak(int[] a, double t0, double dt, double tWall, double tStep, double pulse, double floor)
        {
            if (a.Length == 0) return -1;
            int h = Math.Max(1, (int)Math.Ceiling(pulse / dt)), q = Math.Max(1, (int)Math.Ceiling(pulse / 4 / dt));
            Func<double, int, int> peak = (t, w) =>
            {
                int c = (int)Math.Round((t - t0) / dt), best = -1;
                for (int i = Math.Max(0, c - w); i <= Math.Min(a.Length - 1, c + w); i++)
                    if (best < 0 || Math.Abs(a[i]) > Math.Abs(a[best]) || Math.Abs(a[i]) == Math.Abs(a[best]) && Math.Abs(i - c) < Math.Abs(best - c)) best = i;   // 一样高（削波）取离中心近的
                return best;
            };
            Func<int, int> amp = i => i < 0 ? 0 : Math.Abs(a[i]);
            double dk = dt / tWall, k1 = double.NaN, k2 = double.NaN;
            int bestScore = -1;
            bool flat = false;
            for (double k = 0.9; k <= 1.1; k += dk)
            {
                int sw = amp(peak(k * tWall, q)), ss = tStep > 0 ? amp(peak(k * tStep, q)) : 0, s = sw + ss;
                // 「台阶面」那处比「底面」那处强得多的 k 不算：沉孔底那一圈比整个底面小，削波时一样高。宽孔径放在细试块上，底面后面跟着侧壁、底面夹角的角反射
                // （中间的阵元晚 2·(√(e² + z²) − z)/c，F13-380 是 1.64 µs，和台阶面到底面的 1.69 µs 几乎一样）：k 偏大 1.2 % 时台阶面落在底面上、底面落在角反射上，
                // 分数比对的还高（td-test-2 2026-12-01，128 阵元：比例认成 1.030、对的是 1.018，孔、台阶面、底面的门全跟着偏后，孔的门框到了底面上）
                if (ss > sw + sw / 4) { flat = false; continue; }
                if (s > bestScore) { bestScore = s; k1 = k2 = k; flat = true; }
                else if (s == bestScore && flat) k2 = k;
                else flat = false;
            }
            int km = peak((k1 + k2) / 2 * tWall, h);   // 削波、宽回波时分数在一段 k 上一样高：取这一段的中间，不取边
            return km >= 0 && Math.Abs(a[km]) > floor ? km : -1;
        }

        /// <summary>在这块上找某个回波的半宽：tol（比例定了是 ± 0.5 %、至少 3 个脉冲长；没定是手册声速 ± 3 %），但不超过到这块上最近的另一个回波（孔、台阶面、底面）的一半。
        /// 3 个脉冲（2.25 MHz 70 % 是 1.9 µs）比 F13-380 台阶面到底面的 1.69 µs 还宽：比例认对了，找台阶面也会框到比它强 4 倍的底面上
        /// （td-test-2 2026-11-30 台阶面的门 136.22–137.73 µs 就在台阶面峰 136.06 µs 之后）。按手册声速找 F13-380 的孔：±2.55 µs（到台阶面一半），实测慢 2 % 以内找得到。</summary>
        internal static double SearchTol(CalibSession s, CalBlock b, double depthMm, double k, double tol)
        {
            if (b != null)
                foreach (double f in new[] { b.Kind == "plane" ? 0 : b.Depth, b.Step, b.Backwall ? b.Height : 0 })
                    if (f > 0 && Math.Abs(f - depthMm) > 1e-6) tol = Math.Min(tol, Math.Abs(s.Time(f) - s.Time(depthMm)) * k / 2);
            return tol;
        }

        /// <summary>已经定了的到时比例（没定、定不出来都是 1）：同一窗里第二个特征（底面）的名义门跟着它。</summary>
        double Known(CalBlock b) { double k; return scales.TryGetValue((object)b ?? "target", out k) && !double.IsNaN(k) ? k : 1; }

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

        /// <summary>看回波用的 A 扫：请求带了 sum（对准回波时）用合成的 ascan_sum，没带（导入、噪底、母材背景框）用单道 ascan。</summary>
        static int[] Echo(Dictionary<string, object> r) { return (UndtJson.Arr(r, Synth(r) ? "ascan_sum" : "ascan") ?? new object[0]).Select(v => Convert.ToInt32(v)).ToArray(); }

        static bool Synth(Dictionary<string, object> r) { return UndtJson.Get(r, "ascan_sum") != null; }

        /// <summary>噪声 σ：窗切成 64 个采样一段（短窗至少 8 段），每段算 RMS，取最安静的四分之一那段（下四分位）：回波连成片占到窗的一半多也拉不动它。
        /// 按全部样点的分位数不行：深块底面后面拖一长串侧壁波（F13-380 那一帧 120–180 µs 里占四成多），中位数估的噪声是回波前那段的 2 倍、
        /// 下四分位数也有 1.7 倍，孔就判成「没找到」。</summary>
        internal static double NoiseOf(int[] a)
        {
            if (a.Length == 0) return 0;
            int len = Math.Max(1, Math.Min(64, a.Length / 8)), n = a.Length / len;
            var rms = new double[n];
            for (int b = 0; b < n; b++)
            {
                double s = 0;
                for (int i = b * len; i < (b + 1) * len; i++) s += (double)a[i] * a[i];
                rms[b] = Math.Sqrt(s / len);
            }
            Array.Sort(rms);
            return rms[n / 4];
        }

        /// <summary>「有回波」的门槛：合成 A 扫（带通后）过噪声的 5 倍；单道（导入）照旧满刻度 5 %。
        /// 带通后的纯噪声在找峰范围里最高约 3 倍；td-test-2 上 F13-380 的 Φ2 孔（PaStudio 存的一帧）探头偏 0 / −4 / +2 mm 时是 6.8 / 7.4 / 4.4 倍，
        /// 原来要 6 倍，稍一偏就判成没找到。</summary>
        const int EchoTimes = 5;
        static double EchoFloor(Dictionary<string, object> r, int[] a) { return Synth(r) ? EchoTimes * NoiseOf(a) : 0.05 * UndtJson.Num(r, "full_scale", 8192); }

        /// <summary>门内 |A 扫| 的最大值（看回波用的那条，见 Echo）。</summary>
        static double GatePeak(Dictionary<string, object> r, double[] gate)
        {
            int[] a = Echo(r);
            double t0 = UndtJson.Num(r, "t0_s"), dt = UndtJson.Num(r, "dt_s"), p = 0;
            for (int i = 0; i < a.Length; i++) if (t0 + i * dt >= gate[0] && t0 + i * dt <= gate[1]) p = Math.Max(p, Math.Abs(a[i]));
            return p;
        }

        /// <summary>合成 A 扫按哪个回波对齐（采集程序的 sum）：底面、台阶面按平面，孔按探头正中下方的一个点；名义声速（差几 % 对齐几乎不变，见 grab 的 SumSpec）。</summary>
        Dictionary<string, object> SumAt(double depthMm, bool plane)
        {
            return new Dictionary<string, object> { { "kind", plane ? "plane" : "point" }, { "z_m", depthMm / 1e3 }, { "x_m", 0.0 }, { "c_mps", S.Cl } };
        }

        static bool Clipped(Dictionary<string, object> r)
        {
            object m = UndtJson.Get(r, "metrics") ?? r;
            if (UndtJson.Num(m, "clip_gate", 0) > 0) return true;
            foreach (object g in UndtJson.Arr(r, "metrics_by_gate") ?? new object[0]) if (UndtJson.Num(g, "clip_gate", 0) > 0) return true;
            foreach (object c in UndtJson.Arr(r, "clip_gate_by_gate") ?? new object[0]) if (Convert.ToDouble(c) > 0) return true;
            return false;
        }

        // ---------------- 采集窗：按试块建议，自己可改 ----------------

        // 对准的是一个回波：只有 Aim 写 _sug（噪底、母材背景框的窗按区域算，不在这里改；噪底有 _key 好记拖过的门）；_key 是 Aim 预览完才写的
        bool WinTarget { get { return target != null && target.ContainsKey("_sug") && target.ContainsKey("_key") && !Import; } }

        /// <summary>框里的数（打了字没提交的也算）和正在用的窗不一样：改了还没应用。</summary>
        internal bool WinPending
        {
            get { return WinTarget && winShown != null && (winFrom.Typing || winLen.Typing || winFrom.Value != winShown[0] || winLen.Value != winShown[1]); }
        }

        bool winWriting;

        /// <summary>A 扫下面的采集窗行：起止、点数、每帧多大、传多久；是自己设的还是按试块建议的；框里改了没应用就橙字、「应用」变橙。
        /// 框只在窗本身变了时重写（对准、应用、按试块建议）：实时预览每来一帧都调这里，以前每帧都重写，真机上打了一半的起点被下一帧盖掉。</summary>
        void ShowWindow()
        {
            if (winWriting) return;
            bool on = WinTarget;
            if (on)
            {
                double a = Convert.ToDouble(target["start_s"]), r = Convert.ToDouble(target["range_s"]);
                double[] now = { Math.Round(a * 1e6, 2), Math.Round(r * 1e6, 2) };
                if (winShown == null || winShown[0] != now[0] || winShown[1] != now[1])
                {
                    winWriting = true;
                    winFrom.Value = now[0]; winLen.Value = now[1];
                    winWriting = false;
                    winShown = now;
                }
                bool pending = WinPending;
                double pts = Math.Round(r * Fs) + 1, bytes = FrameBytes(pts, target.ContainsKey("tx_plan") ? HoldShots : S.Elements);
                bool mine = manualWindows.ContainsKey((string)target["_key"]);
                winInfo.Text = pending ? "已改，未应用（点「应用」或回车）"
                    : pts.ToString("0") + " 点 · 每帧 " + Bytes(bytes) + "，传约 " + Secs(bytes / Throughput) + (mine ? " · 自己设的" : " · 按试块建议");
                winInfo.ForeColor = pending ? Theme.Orange : Theme.Muted;
                winApply.FillColor = pending ? Theme.Orange : Theme.Panel;
                winApply.TextColor = pending ? Color.White : Theme.Text;
                winApply.BorderColor = pending ? Color.Empty : Theme.Edge;
                winApply.Invalidate();
                winSuggest.Visible = mine && !pending;
            }
            else winShown = null;
            if (on != winOn) { winOn = on; Arrange(); }
        }

        /// <summary>点「应用」（或回车）：按框里的起点、范围开窗，落在采样格上（同 TpacGrab 的 window），不超过设备一条 A 扫的点数、要盖住门；按回波记下，之后对准同一个回波照用。
        /// 应用了实时预览下一帧就按新窗采（live 每 300 ms 按 target 预览一次）。不合格红字说原因、框里退回，返回 false。</summary>
        internal bool ApplyWindow()
        {
            if (!WinTarget) return true;
            double a = winFrom.Value * 1e-6, z = a + winLen.Value * 1e-6;
            double start = Math.Floor(a * Fs + 1e-9) / Fs, range = Math.Ceiling((z - start) * Fs - 1e-9) / Fs;
            double[] g = AimGate;
            string bad = double.IsNaN(a) || double.IsNaN(z) || z <= a ? "采集窗的起点、范围要填"
                : range * Fs + 1 > maxPoints ? "采集窗太长：" + Theme.Num(Fs / 1e6, "0") + " MHz 下一条 A 扫最多 " + maxPoints + " 点（" + Theme.Num((maxPoints - 1) / Fs * 1e6, "0.0") + " µs）"
                : g != null && (g[0] < start || g[1] > start + range) ? "采集窗要盖住门（" + Us(g[0]) + " – " + Us(g[1]) + " µs）：门里缺了就采不成"
                : null;
            winShown = null;   // 下面的 ShowWindow 一定重写框：不合格退回原来的窗，合格写落到采样格上的值
            if (bad != null) { Say(bad, Theme.Red); ShowWindow(); return false; }
            manualWindows[(string)target["_key"]] = new[] { start, range };
            target["start_s"] = start; target["range_s"] = range;
            ShowWindow();
            Say("采集窗改为 " + Us(start) + " – " + Us(start + range) + " µs：这个回波之后都用它（下一次耦合、重采），「按试块建议」恢复", Theme.Accent);
            return true;
        }

        internal void SuggestWindow()
        {
            if (!WinTarget || !target.ContainsKey("_sug")) return;
            manualWindows.Remove((string)target["_key"]);
            var w = (double[])target["_sug"];
            target["start_s"] = w[0]; target["range_s"] = w[1];
            winShown = null;   // 框里打了字没应用也一并丢掉：点的就是「恢复建议」
            ShowWindow();
            Say("采集窗按试块建议：" + Us(w[0]) + " – " + Us(w[0] + w[1]) + " µs（要看的回波前后各留到时的 10 %，至少 6 µs）", Theme.Accent);
        }

        /// <summary>画一帧、刷新灯。lamps = false：这一帧的门内统计不是按现在的门算的（对准时按找峰范围），门内削波、幅值灯先灰着等下一帧。
        /// 标题按这一帧的对准（target 的 _caption）写：屏上画的是什么，标题就写什么。</summary>
        internal void Show(Dictionary<string, object> r, bool lamps = true)   // 测试直接喂一帧
        {
            int[] a = Echo(r);
            Scope.Set(a, UndtJson.Num(r, "t0_s"), UndtJson.Num(r, "dt_s"), UndtJson.Num(r, "full_scale"), Synth(r));
            object cap;
            if (target != null && target.TryGetValue("_caption", out cap) && cap is string) Scope.Caption = (string)cap;
            lastFloor = EchoFloor(r, a);
            ShowWindow();
            object m = UndtJson.Get(r, "metrics") ?? r;
            double peak = UndtJson.Num(m, "peak_gate", 0), fs = UndtJson.Num(r, "full_scale", 8192);
            bool clip = Clipped(r);
            if (lamps) LClip.Set(clip ? 3 : 1, clip ? "门内削波" : "门内不削波");               // 只看门内：门外后方的台阶面 / 底波削波是正常的
            else LClip.Set(0, "门内削波（等下一帧）");
            if (bgMode && page == 2)
            {
                double n = UndtJson.Num(m, "noise_rms"), rms = UndtJson.Num(m, "rms_gate");
                LBgNoise.Set(double.IsNaN(n) && double.IsNaN(rms) ? 0 : 1, (double.IsNaN(n) ? "帧间噪底 —" : "帧间噪底 σ " + Theme.Num(n, "0.0#")) + " · " + (double.IsNaN(rms) ? "散斑 RMS —" : "散斑 RMS " + Theme.Num(rms, "0.#")) + " 计数");
                return;
            }
            // 原始通道（单道）门内最大的那个点占满刻度多少：调增益看它（ADC 是每道各自的）；合成 A 扫的纵轴是另一回事（见 WizardScope.Synth，GPT 审查 #8）
            if (lamps) LLevel.Set(peak >= 0.2 * fs && peak <= 0.8 * fs ? 1 : 2, "单道峰 " + Theme.Num(100 * peak / fs, "0") + " % 满刻度（20–80 % 合适）");
            else LLevel.Set(0, "单道峰（等下一帧）");
            if (lamps) Retime();   // 每来一帧按这一帧在门里重找峰：挪探头、耦合没了，回波丢了灯就不能还按对准时的峰亮绿（GPT 审查 2026-11-30）
            ShowArrive();
        }

        void ShowArrive()
        {
            if (target == null || !target.ContainsKey("_te")) return;
            double te = (double)target["_te"], tp = (double)target["_tp"];
            if (double.IsNaN(te)) LArrive.Set(2, "到时待确认：门里没认出回波");   // 先看这一帧丢没丢回波：丢了就不再说「两个回波差不多高」
            else if ((bool)target["_amb"]) LArrive.Set(2, "两个回波差不多高：拖门确认");
            else LArrive.Set(Math.Abs(te / tp - 1) < 0.01 ? 1 : 2, "到时差 " + Theme.Num(100 * (te / tp - 1), "+0.0;-0.0") + " %（提示）");
        }

        double lastFloor;   // 屏上这一帧「有回波」的门槛（EchoFloor）：拖门后在门里重找峰用

        /// <summary>拖完门、实时预览每来一帧：按屏上这一帧在门里重找峰，到时差灯、侧壁护栏线跟着它（以前拖门只存了门，灯和护栏线还指着第一次对准的峰，GPT 审查 #5；
        /// 预览来了新帧也不重找，回波丢了灯照样绿，GPT 审查 2026-11-30）。门里只有噪声：到时待确认，跟着峰画的护栏线撤掉。</summary>
        void Retime()
        {
            int[] a = Scope.Trace;
            double[] g = AimGate;
            if (target == null || !target.ContainsKey("_te") || a == null || a.Length == 0 || g == null) return;
            double t0 = Scope.T0, dt = Scope.Dt;
            int k0 = Math.Max(0, (int)Math.Ceiling((g[0] - t0) / dt)), k1 = Math.Min(a.Length - 1, (int)Math.Floor((g[1] - t0) / dt)), km = k0;
            for (int i = k0; i <= k1; i++) if (Math.Abs(a[i]) > Math.Abs(a[km])) km = i;
            if (k0 > k1 || Math.Abs(a[km]) <= lastFloor) { target["_te"] = double.NaN; Scope.Guard = double.NaN; Scope.Invalidate(); return; }
            double te = t0 + km * dt;
            target["_te"] = te;
            object side;
            if (target.TryGetValue("_side", out side) && !double.IsInfinity((double)side)) { Scope.Guard = te - S.Lead + (double)side; Scope.Invalidate(); }
        }

        internal async Task Preview()   // 实时预览一帧（live 每 300 ms 一次；测试直接调）
        {
            if (busy || previewing || !connected || Import || target == null || !Visible) return;
            previewing = true;
            try
            {
                var t = target;
                var r = await Grab.Send("preview", Request());
                if (!busy && !IsDisposed && t == target) Show(r);      // 等预览的工夫开始了一个采集动作、或者换了对准：这帧旧的不画（不拿上一块的帧配新块的标题）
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

        internal string FailGroupForTest;   // 测试：采到这一组时当它失败（演「采到一半出错」），用一次就清

        /// <summary>采一组（直连 / 模拟：grab；导入：选文件 → import），验收合格才登记到数据集（#4：采集程序按批次号写新文件、不覆盖；
        /// 不合格的这一批当场删掉，上一份已接受的不动）。冻结这组的几何和依赖（#5），各个门原样随观测写进清单（#6）。
        /// register = false：验收合格也先不登记（不替换上一份），几组都采成了再一起登记（AcquireAll）。</summary>
        async Task<Dictionary<string, object>> Acquire(CalAcq a, int frames, string specimen, string material, string what, Dictionary<string, object> over = null, bool rejectClip = true, bool register = true)
        {
            if (!connected) throw new InvalidOperationException("先在第 ① 步连接（或选导入文件夹）");
            if (FailGroupForTest != null && a.Group == FailGroupForTest) { FailGroupForTest = null; throw new InvalidOperationException("测试：这一组采集失败（" + a.Group + "）"); }
            if (a.Snap == null && a.Block != null) a.Snap = a.Block.Copy();
            a.Key = KeyOf(a);
            Dictionary<string, object> r;
            if (Import)
            {
                string[] files = PickFiles(what);
                if (files == null || files.Length == 0) throw new InvalidOperationException("没有选文件：" + what);
                Phase(what + " · 导入 " + files.Length + " 个文件");
                files = await ConvertMat(files, a.Group);
                var q = new Dictionary<string, object> { { "files", files }, { "dir", S.Dir }, { "name", a.Group } };
                if (logGain.On) { q["gain_analog_db"] = a.Gain; q["gain_digital_db"] = digitalGain.Value; }   // #14：不给就只认文件头，默认值不冒充实际增益
                if (a.Gates.Count > 0) q["gate_s"] = a.Gate;
                if (a.Gates.Count > 1) q["gates_s"] = a.Gates.Skip(1).ToList();
                try { r = await Grab.Send("import", q); }
                catch (InvalidOperationException e) when (!logGain.On && e.Message.Contains("文件头没记 gain_"))
                { throw new InvalidOperationException(what + "：文件头没记增益。在第 ① 步打开「按记录填增益」，填实际的数字增益（模拟增益取这一步的增益框）", e); }
                a.Gain = UndtJson.Num(r, "gain_analog_db") + UndtJson.Num(r, "gain_digital_db", 0);
                // 导入没有对准这一步：屏上画这次实际用的门、写这是哪一组（以前算了门不画，GPT 审查 #7）
                Scope.Clear();
                Scope.Caption = what;
                if (a.Gates.Count > 0) { Scope.GateFrom = a.Gate[0]; Scope.GateTo = a.Gate[1]; foreach (double[] gx in a.Gates.Skip(1)) Scope.Extra.Add(gx); }
            }
            else
            {
                if (target == null) throw new InvalidOperationException("还没有对准回波");
                double pts = Math.Round(Convert.ToDouble(target["range_s"]) * Fs) + 1, need = frames * FrameBytes(pts, a.Tx == null ? S.Elements : CalibSession.Shots(S.Elements, a.Tx[0], a.Tx[1])), free = FreeBytes();
                if (!double.IsNaN(free) && need * 1.05 > free)   // 写到一半盘满：这一批作废还占着地方
                    throw new InvalidOperationException(what + "：要写约 " + Bytes(need) + "，数据盘只剩 " + Bytes(free) + "：换个数据文件夹（第 ① 步）或腾出空间");
                var q = Request();
                q["gain_analog_db"] = a.Gain; q["frames"] = frames; q["dir"] = S.Dir; q["name"] = a.Group;
                q.Remove("gate_s"); q.Remove("gates_s");
                if (a.Gates.Count > 0) q["gate_s"] = a.Gate;
                if (a.Gates.Count > 1) q["gates_s"] = a.Gates.Skip(1).ToList();
                if (over != null) foreach (var kv in over) q[kv.Key] = kv.Value;
                double expect = reqOverhead + need / Throughput;   // 还没采过（NaN）就不报，不拿只算传帧的 2.7 s 骗人
                Phase(what + " · 采 " + frames + " 帧" + (double.IsNaN(expect) ? "" : "，约 " + Secs(expect)) + "，探头别动");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                r = await Grab.Send("grab", q);
                reqOverhead = Math.Max(0, sw.Elapsed.TotalSeconds - need / Throughput);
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
            if (register) S.Add(r, a, specimen, material);
            Show(r);
            return r;
        }

        /// <summary>几组一起采（体检三档、两次对时）：都验收合格了才一起登记、换掉上一轮；中途哪一组失败，已经采成的这几组删掉，上一轮的组和灯原样留着。
        /// 以前一组一组替换：第二档失败时第一档已经换成新的、后两档还是旧的，灯还亮着上一轮的绿（GPT 审查 #3）。</summary>
        async Task<List<Dictionary<string, object>>> AcquireAll(Lamp lamp, IEnumerable<Func<Task<Tuple<CalAcq, Dictionary<string, object>>>>> steps)
        {
            var done = new List<Tuple<CalAcq, Dictionary<string, object>>>();
            int was = lamp.State;
            string wasText = lamp.Text;
            lamp.Set(0, "采集中");
            try { foreach (var step in steps) done.Add(await step()); }
            catch
            {
                foreach (var d in done) S.DeleteFiles(CalibSession.RecordFiles(d.Item2));
                lamp.Set(was, wasText);
                throw;
            }
            foreach (var d in done) S.Add(d.Item2, d.Item1, QcSpecimen, CalibSession.RefMat);
            return done.Select(d => d.Item2).ToList();
        }

        // ---------------- 第 ① 步体检：自己选体检样件，不看第 ② 步的试块清单 ----------------
        // 体检查的是仪器（增益步进、采集窗起点、噪底、鬼波），用的是体检样件的底面：知道它多深，延迟窗就开到底波附近（任何厚度 50 MHz 一条 A 扫装得下），
        // 门按位置找（沉孔底和底面按位置认开，见 Aim）；采集组不挂试块行、标签 qc-echo，改试块表不作废它们。

        const string QcSpecimen = "qc-echo";   // 体检采集组的试块标签
        /// <summary>导入噪底的门：从主声脉冲之后 2.5 µs 起（文件窗晚于它就从窗的开头起）取 2 µs；文件装不下完整的 2 µs 返回 null（不收，上一组照旧）。</summary>
        internal static double[] ImportNoiseGate(double t0, double end)
        {
            double a = Math.Max(t0, QuietFrom);
            return end - a < 2e-6 - 1e-9 ? null : new[] { a, a + 2e-6 };
        }

        const double QuietFrom = 2.5e-6;       // 噪底安静段默认从主声脉冲之后这里起算（钢里 7 mm）；在 A 扫上拖过就按拖的（NoiseKey）
        internal const string NoiseKey = "qc-noise";

        /// <summary>选中的体检样件做成一块只看底面的 CalBlock；「其他工件」厚度没填返回 null。</summary>
        internal CalBlock QcPicked
        {
            get
            {
                if (qcPick.Selected < qcLib.Count) return qcLib[qcPick.Selected].ToCalBlock();
                return double.IsNaN(qcT.Value) ? null : new CalBlock { Id = "qc-part", Tag = "qc-part", Kind = "plane", Height = qcT.Value, Side = 0, Backwall = true };
            }
        }

        CalBlock QcBlock { get { CalBlock b = QcPicked; if (b == null) throw new InvalidOperationException("先填体检工件的厚度（≥ 15 mm）"); return b; } }

        string QcHint
        {
            get
            {
                if (qcPick.Selected < qcLib.Count) return "探头放在 " + qcPick.Item(qcPick.Selected) + " 上端面正中、对着底面按住不动，约 2 分钟";
                return double.IsNaN(qcT.Value) ? "先填体检工件的厚度；探头放在它平整的端面上、对着底面按住不动" : "探头放在工件平整的端面上、对着 " + Theme.Num(qcT.Value, "0.#") + " mm 的底面按住不动，约 2 分钟";
            }
        }

        /// <summary>对准体检样件的底面（按名义声速 ±10 % 开窗、找、拖过的门照用，见 Aim）。导入模式 Aim 直接返回，门用 NominalGate。</summary>
        Task AimQc(double gain) { CalBlock b = QcBlock; Scope.Caption = QcCaption; return Aim(b, b.Height, gain); }

        /// <summary>换了体检样件（或改了「其他工件」的厚度）：上一块的对准（采集窗、门、实时预览）作废，连着设备就马上按新的那块对准一次（只预览、不采），
        /// 窗、门、A 扫都换成它的。以前不重新对准：实时预览还在看上一块的窗，自己去改窗又被「要盖住门」（上一块的门）退回，改不回来（td-test-2，2026-11-30）。
        /// 正在做别的动作时不动（那个动作开头已经按当时的样件对准了，做完下一个动作会再对准）。</summary>
        async Task QcChanged()
        {
            if (page != 0 || Import || busy) return;
            target = null;
            ShowWindow();
            Scope.Clear();
            Scope.Caption = QcCaption;
            if (connected && QcPicked != null) await Do(() => AimQc(baseGain.Value), "对准体检样件的底面");
        }

        // 第 ① 步 A 扫上写的是哪一段：噪底那一窗紧挨着主声脉冲、看单道（以前标题还写「体检回波」，采完噪底像是底波变了样）
        const string QcCaption = "体检回波：体检样件的底面（可拖门）", NoiseCaption = "噪底：主声脉冲之后的安静段（单道：中间阵元自发自收，可拖门）";

        double[] QcImportGate { get { CalBlock b = QcBlock; return NominalGate(b.Height, b.Side, 1, true); } }

        internal async Task CheckLinearity()
        {
            double g = baseGain.Value;
            await AimQc(g);
            if (!Import) baseGain.Value = g = await FitGain(0.6) - 12;   // 最高一档（+12 dB）落在满刻度 60 %：三档都不削波
            double g0 = g;
            var rs = await AcquireAll(LLin, Enumerable.Range(0, 3).Select(k => (Func<Task<Tuple<CalAcq, Dictionary<string, object>>>>)(async () =>
            {
                var a = new CalAcq { Group = "lin-" + k, Purpose = "lin", Gain = g0 + 6 * k, Gate = Import ? QcImportGate : AimGate };
                return Tuple.Create(a, await Acquire(a, 1, QcSpecimen, CalibSession.RefMat, "增益线性 第 " + (k + 1) + " 档", register: false));
            })));
            // 按合成 A 扫门内的峰量（回波本身）；单道里最强的那一道可能是噪声或别的东西（td-test-2 上量到 145.6 µs 一个只在几道里强的点，步进 6.7 / 4.7 dB）
            var peaks = rs.Select(r => Synth(r) ? GatePeak(r, AimGate) : UndtJson.Num(UndtJson.Get(r, "metrics"), "peak_gate")).ToList();
            double d1 = 20 * Math.Log10(peaks[1] / peaks[0]), d2 = 20 * Math.Log10(peaks[2] / peaks[1]);
            bool ok = Math.Abs(d1 - 6) <= 0.5 && Math.Abs(d2 - 6) <= 0.5;
            LLin.Set(ok ? 1 : 3, "步进 " + Theme.Num(d1, "0.0") + " / " + Theme.Num(d2, "0.0") + " dB");
            Say(ok ? "增益线性合格（6.0 ± 0.5 dB）" : "增益步进偏出 6.0 ± 0.5 dB：跨增益档的幅值不能直接比，查仪器增益设置", ok ? Theme.Green : Theme.Red);
        }

        internal async Task CheckTiming()
        {
            if (Import)
            {
                double[] ig = QcImportGate;
                await AcquireAll(LTim, new[] { "a", "b" }.Select(k => (Func<Task<Tuple<CalAcq, Dictionary<string, object>>>>)(async () =>
                {
                    var a = new CalAcq { Group = "tim-" + k, Purpose = "tim", Gain = baseGain.Value, Gate = ig };
                    return Tuple.Create(a, await Acquire(a, 1, QcSpecimen, CalibSession.RefMat, "延迟窗对时 窗 " + k, register: false));
                })));
                LTim.Set(2, "求解时核对");
                return;
            }
            await AimQc(baseGain.Value);
            baseGain.Value = await FitGain(0.5);
            double[] gate = AimGate;
            double fsHz = 50e6 / (rate.Selected + 1), s0 = Math.Max(0, Math.Floor((gate[0] - 14e-6) * fsHz) / fsHz), shift = Math.Min(10e-6, Math.Floor((gate[0] - 1e-6 - s0) * fsHz) / fsHz);
            if (shift < 2e-6) throw new InvalidOperationException("体检回波太浅（" + Theme.Num(gate[0] * 1e6, "0.#") + " µs），两个窗的起点没法错开：换厚一点的体检样件");
            var at = new List<double>();
            var rs = await AcquireAll(LTim, Enumerable.Range(0, 2).Select(k => (Func<Task<Tuple<CalAcq, Dictionary<string, object>>>>)(async () =>
            {
                double start = s0 + k * shift, range = gate[1] + 4e-6 - start;
                var acq = new CalAcq { Group = k == 0 ? "tim-a" : "tim-b", Purpose = "tim", Gain = baseGain.Value, Gate = gate };
                return Tuple.Create(acq, await Acquire(acq, 1, QcSpecimen, CalibSession.RefMat, "延迟窗对时", new Dictionary<string, object> { { "start_s", start }, { "range_s", range } }, register: false));
            })));
            foreach (var r in rs)
            {
                int[] a = Echo(r);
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
            double g = hiGain.Value;
            double[] quiet = null;
            if (!Import)
            {
                if (!connected) throw new InvalidOperationException("先在第 ① 步连接（或选导入文件夹）");
                // 噪底不要回波：帧间差分（相干回波本来就抵消，削波的样点求解端不算），门放在主声脉冲之后、通常任何反射体之前的安静段；连采按需开窗
                // 默认 2.5–4.5 µs（钢里 7–13 mm）；真机主声脉冲拖得比 2.5 µs 长时这段被拖尾占着：采完在 A 扫上把门拖到拖尾后面（窗是门前后各 6 µs，看得到主声脉冲），
                // 拖过的门记下来（键 qc-noise），再点「原地连采」就按它采
                double[] manual;
                quiet = manualGates.TryGetValue(NoiseKey, out manual) ? (double[])manual.Clone() : new[] { QuietFrom, QuietFrom + 2e-6 };
                string at = QcBlock.Id;   // 体检工件没填厚度就先拦（探头在哪只有模拟要知道）
                await SyncScene();
                double[] w = await WindowT(quiet[0], quiet[1], "噪底");
                target = new Dictionary<string, object> { { "gain_analog_db", g }, { "start_s", w[0] }, { "range_s", w[1] }, { "mock", Place(at) }, { "gate_s", quiet }, { "_key", NoiseKey }, { "_caption", NoiseCaption } };
                Scope.Clear();
                Scope.Caption = NoiseCaption;
                Scope.GateFrom = quiet[0]; Scope.GateTo = quiet[1];
                Scope.Draggable = true;
            }
            var acq = new CalAcq { Group = "noise-hi", Purpose = "noise", Gain = g, Gate = quiet };
            var r = await Acquire(acq, Math.Max(2, (int)noiseFrames.Value), QcSpecimen, CalibSession.RefMat, "噪底（原地连采）", null, false, !Import);
            if (Import)
            {
                // 导入：门在文件读进来以后才定得下（文件的窗不一定从 0 开始）——同直连，从主声脉冲之后 2.5 µs 起取 2 µs，窗晚于它就从窗的开头起取。
                // 采集程序这一遍没有门、算的是整窗的 σ：不显示它，求解时按这个门重算（以前显示整窗的数、清单记窗开头 2 µs，两个范围对不上，GPT 审查 #7）。
                // 文件装不下完整的 2 µs 就不收、上一组照旧（以前 0–3 µs 的文件把门退到 1–3 µs、压在主声脉冲上，还先换掉了上一组合格的，GPT 审查 2026-11-30）
                double t0 = UndtJson.Num(r, "t0_s"), end = t0 + (Echo(r).Length - 1) * UndtJson.Num(r, "dt_s");
                quiet = ImportNoiseGate(t0, end);
                if (quiet == null)
                {
                    S.DeleteFiles(CalibSession.RecordFiles(r));
                    throw new InvalidOperationException("噪底文件的窗（" + Us(t0) + "–" + Us(end) + " µs）从 " + Us(Math.Max(t0, QuietFrom)) + " µs（主声脉冲之后）起装不下 2 µs 的安静段：没收，上一组照旧；换一个从 0 采到 5 µs 以上的文件");
                }
                acq.Gate = quiet;
                S.Add(r, acq, QcSpecimen, CalibSession.RefMat);
                Scope.Caption = NoiseCaption; Scope.GateFrom = quiet[0]; Scope.GateTo = quiet[1]; Scope.Invalidate();
                LNoise.Set(2, "σ_n 求解时按 " + Us(quiet[0]) + "–" + Us(quiet[1]) + " µs 算");
                Say("噪底已导入：门 " + Us(quiet[0]) + "–" + Us(quiet[1]) + " µs，σ_n 求解时按这个门算", Theme.Green);
                return;
            }
            double n = UndtJson.Num(UndtJson.Get(r, "metrics"), "noise_rms");
            LNoise.Set(double.IsNaN(n) ? 3 : 1, "σ_n " + Theme.Num(n, "0.0#") + " 计数 @ " + Theme.Num(g, "0.#") + " dB");
            Say("电子噪底（" + (int)noiseFrames.Value + " 帧帧间差分）：" + Theme.Num(n, "0.0#") + " 计数 · 门里有主声脉冲拖尾就把门往后拖、再采", Theme.Green);
        }

        internal async Task CheckGhost()
        {
            if (Import) { LGhost.Set(2, "鬼波（导入不查）"); return; }
            await AimQc(baseGain.Value);   // 体检回波那一窗、带着体检回波比（噪底那一窗只有噪声，相关系数本来就低）
            var q = Request();
            int[] a = Echo(await Grab.Send("preview", q));   // 合成 A 扫：单道噪声大时两帧的相关本来就低，会误报鬼波
            q["prf_scale"] = 0.5;
            int[] h = Echo(await Grab.Send("preview", q));
            double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++) { sab += (double)a[i] * h[i]; saa += (double)a[i] * a[i]; sbb += (double)h[i] * h[i]; }
            double c = sab / Math.Sqrt(Math.Max(saa * sbb, 1e-300));
            LGhost.Set(c > 0.95 ? 1 : 3, c > 0.95 ? "PRF 减半无鬼波" : "PRF 减半后回波变了");
            Say(c > 0.95 ? "PRF 减半前后波形一致（相关 " + Theme.Num(c, "0.000") + "）：没有上一个周期的鬼波" : "PRF 减半后波形变了（相关 " + Theme.Num(c, "0.00") + "）：有鬼波，降低重复频率", c > 0.95 ? Theme.Green : Theme.Red);
        }

        // ---------------- 第 2 步：参考试块 ----------------

        /// <summary>选试块（试块库的只选模式，截面照画）：点「放进试块清单」就用选用的几块换掉现在的清单（按孔深排，最浅的孔是参考孔；之前的采集按冻结键作废）。
        /// 加、改、删在主窗口「标定 ▾ → 试块库…」。</summary>
        internal Task OpenLibrary()
        {
            using (var d = new BlockSheet(true))
            {
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    S.Blocks.Clear(); S.Blocks.AddRange(d.Chosen); mounts.Clear(); scales.Clear(); sceneDirty = true; Table.Selected = 0; Changed();
                }
                ReloadQcLib();   // 关窗就存库（取消也存）：第 ① 步的体检样件跟着重列
            }
            return Task.CompletedTask;
        }

        /// <summary>按试块库重列第 ① 步的「体检样件」：原来选的那块还在就还选它（按名字），删了就选第一块；选的是「其他工件」照旧。</summary>
        internal void ReloadQcLib()
        {
            string was = qcPick.Selected < qcLib.Count ? qcLib[qcPick.Selected].Name.Trim() : null;
            qcLib = BlockLibrary.Load().Where(b => b.Check() == null).ToList();
            int k = was == null ? qcLib.Count : Math.Max(0, qcLib.FindIndex(b => b.Name.Trim() == was));
            qcPick.SetItems(qcLib.Select(b => b.Name.Trim()).Concat(new[] { "其他工件（填厚度）" }).ToArray(), k);
            qcTRow.Visible = k == qcLib.Count;
            sceneDirty = true;
            Arrange();
        }

        /// <summary>试块一行的采集组名：固定标识 + 用途 + 第几次耦合（同一行同一用途同一次耦合重采就替换这一组）。</summary>
        internal static string GroupOf(CalBlock b, string purpose, int mount) { return b.Name + "-" + purpose + "-m" + mount; }

        Panel Page2()
        {
            Panel p = Wrap();
            Pages[1] = p;
            Table = new BlockTable(S.Blocks) { Progress = Progress };
            Table.Picked += () => { LoadBlock(); if (page == 1) ShowBlock(); Sync(); };
            bName = new TextBox();
            bName.LostFocus += (s, e) => ReadBlock();
            bKind = new Dropdown(new[] { "平底孔", "横通孔", "只有底面" }, 0);
            bKind.Changed += k => ReadBlock();
            bDepth = Num(25, 0, 2000); bDia = Num(3, 0, 100); bHeight = Num(45, 1, 2000); bSide = Num(50, 0, 4000); bStep = Num(40, 0, 2000);   // bSide 显示直径 D（= 2e）
            foreach (NumBox n in new[] { bDepth, bDia, bHeight, bSide, bStep }) n.ValueChanged += (s, e) => ReadBlock();
            bBack = new OnOff { On = true };
            bBack.Changed += ReadBlock;
            hiGain = Num(40, -20, 100); loGain = Num(10, -20, 100); holeFrames = Num(4, 1, 1000, true);
            // 向导里只选、不改：试块的尺寸只在「标定 ▾ → 试块库…」里录、改（2026-11-30 用户：标定窗口里再套一层试块库编辑很乱）。下面两行只读，显示选中那块的尺寸
            depthNote = Text2("", Theme.Orange, Theme.Small);
            depthNote.MaximumSize = new Size(Theme.Px(500), 0);
            var card1 = new WizCard("试块清单",
                Row(Helper(1, "选试块…", OpenLibrary),
                    Helper(1, "－ 删这行", () => { if (S.Blocks.Count > 1 && Current != null) { S.Blocks.Remove(Current); sceneDirty = true; Table.Selected = Table.Selected; Changed(); } return Task.CompletedTask; })),
                Table,
                Row("名称", Box(bName, 64), "类型", bKind, "孔深 B", Box(bDepth, 44), "孔径 Φ", Box(bDia, 40)),
                Row("总厚 C", Box(bHeight, 44), "直径 D", new Tip(() => "试块外径（圆柱，探头在端面正中）：侧壁护栏线按它和探头孔径算；0 = 很宽"), Box(bSide, 44),
                    "台阶深", new Tip(() => "孔后台阶面的深度（低增益采它的到时）；0 = 没有"), Box(bStep, 44), "底波", bBack),
                depthNote);
            foreach (Control c in new Control[] { bName, bKind, bDepth, bDia, bHeight, bSide, bStep, bBack }) c.Enabled = false;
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
            bDepth.Value = b.Depth; bDia.Value = b.Dia; bHeight.Value = b.Height; bSide.Value = 2 * b.Side; bStep.Value = b.Step; bBack.On = b.Backwall;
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
            string geo = b.Geometry;
            b.Depth = bDepth.Value; b.Dia = bDia.Value; b.Height = Math.Max(bHeight.Value, b.Depth); b.Side = bSide.Value / 2; b.Step = bStep.Value; b.Backwall = bBack.On;
            if (b.Geometry != geo) { scales.Remove(b); if (target != null && target.ContainsKey("_block") && target["_block"] == b) target = null; }   // 底面深度变了：到时比例重新定、按新几何重新对准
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
            var peaks = S.Acqs.Where(q => q.Block == b && q.Purpose == (b.Kind == "plane" ? "plane" : "hole") && q.Peak > 0).Select(q => 20 * Math.Log10(q.Peak) - q.Gain).ToList();
            if (peaks.Count >= 2) LRemount.Set(peaks.Max() - peaks.Min() <= 2 ? 1 : 2, "重耦合极差 " + Theme.Num(peaks.Max() - peaks.Min(), "0.0") + " dB"); else LRemount.Set(0, "重耦合极差");
            // 屏上还是这块、这次耦合的帧（刚采完孔 / 台阶面）：不动，标题照旧说屏上那一帧（以前采完台阶面就把标题改回「平底孔」，GPT 审查 #4）
            object tb, tm;
            if (target != null && target.TryGetValue("_block", out tb) && tb == b && target.TryGetValue("_mount", out tm) && (int)tm == m) return;
            // 导入没有对准（target 总是空的）：采完刷新时同一块、同一次耦合不清屏——以前刚画上的这次导入的 A 扫和门马上被当成「换了块」清掉（GPT 审查 2026-11-30）
            if (Import && b == shownBlock && m == shownMount) return;
            shownBlock = b; shownMount = m;
            // 换了块或换了耦合：上一块的窗、门、实时预览作废，对准了新的才一起换上波形、门和标题
            target = null;
            ShowWindow();
            Scope.Clear();
            Scope.Caption = BlockCaption(b, b.Kind == "plane") + (connected && !Import ? " · 对准中…" : "");
            if (!connected || Import) return;
            // 「下一块」「下一次耦合」本身就是一个动作（busy）：做完再对准——以前这时直接跳过，预览一直停在上一块上、拖门改的也是上一块的门（GPT 审查 #4）
            if (busy) { reaim = () => page == 1 && Current == b ? AimBlock(b) : Task.CompletedTask; return; }   // 做完前换了页 / 又换了块：不对准这块
            await Do(() => AimBlock(b));
        }

        Func<Task> reaim;   // 动作做完要接着做的对准（Do 的 finally 里发）
        CalBlock shownBlock; int shownMount = -1;   // 屏上是哪块、第几次耦合（导入模式没有 target，靠它认「没换块」）

        static string BlockCaption(CalBlock b, bool plane)
        {
            if (plane) return b.Id + (b.Step > 0 ? " 台阶面 " + Theme.Num(b.Step, "0.#") + " mm" + (b.Backwall ? " / 底面 " + Theme.Num(b.Height, "0.#") + " mm" : "") : " 底面 " + Theme.Num(b.Height, "0.#") + " mm") + "（低增益）";
            return b.Id + (b.Kind == "sdh" ? " 横通孔 ⌀" : " 平底孔 Φ") + Theme.Num(b.Dia, "0.#") + " 深 " + Theme.Num(b.Depth, "0.#") + " mm";
        }

        internal Task AimBlock(CalBlock b) { bool pl = b.Kind == "plane"; return Aim(b, pl ? b.Height : b.Depth, pl ? loGain.Value : hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, Mount(b), BlockCaption(b, pl)); }

        Dictionary<string, object> Request() { return target.Where(kv => !kv.Key.StartsWith("_")).ToDictionary(kv => kv.Key, kv => kv.Value); }

        /// <summary>找一个让门内峰值落在满刻度 frac 的增益（整 dB）：预览一帧按峰值折算；这一帧门内削波时峰值不可信，先降 20 dB 再看。</summary>
        async Task<double> FitGain(double frac)
        {
            double g = (double)target["gain_analog_db"];
            for (int k = 0; k < 6; k++)
            {
                Phase("调增益（门内峰值到满刻度 " + Theme.Num(100 * frac, "0") + " %）· 预览 " + Theme.Num(g, "0.#") + " dB");
                target["gain_analog_db"] = g;
                var r = await Grab.Send("preview", Request());
                if (Clipped(r)) { g -= 20; continue; }
                g = Math.Round(Math.Max(-20, Math.Min(80, g + 20 * Math.Log10(frac * UndtJson.Num(r, "full_scale") / Math.Max(1, UndtJson.Num(r, "peak_gate"))))));
                break;
            }
            target["gain_analog_db"] = g;
            Phase("调增益 · 按 " + Theme.Num(g, "0.#") + " dB 再看一帧");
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
                await Aim(b, b.Depth, hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, Mount(b), BlockCaption(b, false));
                hiGain.Value = await FitGain(0.5);
            }
            else if (page == 2) { Need(TargetBoxes()); ReadTarget(); await AimBackground(bgSel); bgGain.Value = await FitGain(0.5); }
            else if (page == 3) { Need(HoldBoxes()); ReadTarget(); await AimHoldout(); holdGain.Value = await FitGain(0.5); }
        }

        internal async Task GrabHole()
        {
            CalBlock b = Current;
            if (b == null || b.Kind == "plane") throw new InvalidOperationException("这一行没有孔（只有底面）：用「采台阶面 / 底波」");
            int m = Mount(b);
            if (!Import) await Aim(b, b.Depth, hiGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, m, BlockCaption(b, false));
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
            if (!Import) await Aim(b, z, loGain.Value, null, Math.Max(b.Height, b.Step), double.NaN, m, BlockCaption(b, true));
            double kb = Known(b);   // 对准台阶面时已按底面定了比例：底面的名义门跟着它
            double[] bwGate = b.Step > 0 && b.Backwall ? NominalGate(b.Height, b.Side, kb, true) : null;
            var a = new CalAcq { Group = GroupOf(b, "plane", m), Purpose = "plane", Block = b, Mount = m, Gain = loGain.Value };
            double[] g0 = Import ? NominalGate(z, b.Side, 1, true) : (double[])AimGate.Clone();
            if (bwGate != null)
            {
                // 台阶面和底面在同一窗里（块25：40 / 45 mm，差 1.7 µs）：两个门各按自己的规则开会重叠 3 µs，台阶面的门里混进底面回波（#6）。
                // 在两个回波到时的正中切开：前一个门收在正中之前，后一个从正中之后开始（门是闭区间，两边各让 1 ns）
                double mid = ((Import ? S.Time(z) : (double)target["_te"]) + S.Time(b.Height) * kb) / 2;
                g0[1] = Math.Min(g0[1], mid - 1e-9);
                bwGate[0] = Math.Max(bwGate[0], mid + 1e-9);
                if (!Import)
                {
                    target["gate_s"] = g0;
                    target["gates_s"] = new List<double[]> { bwGate };   // 只放附加的门（#11：首门再传一遍，采集程序就多攒一份门内数据）
                    Scope.GateTo = g0[1]; Scope.Extra.Add(bwGate); Scope.Invalidate();
                }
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
            double k;
            if (b != null && scales.TryGetValue(b, out k) && double.IsNaN(k)) scales.Remove(b);   // 上次底波太弱定不出比例：重新耦合后再试
            if (b != null) { mounts[b] = Mount(b) + 1; ShowBlock(); }
            return Task.CompletedTask;
        }

        internal Task NextBlock()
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
            // 厚度、侧壁距、背景框是这件目标件的实物尺寸：空着（描红），填了才能采；增益、位置数、帧数是采集设置，有默认值
            tgtT = Num(double.NaN, 1, 2000); tgtSide = Num(double.NaN, 0, 4000); tgtGain = Num(10, -20, 100);   // tgtSide 填直径 D
            // η_eff：晶粒比单帧噪声弱 ≤ 12 dB 时 8 帧和 32 帧一样；弱 24 dB 时 8 帧有 10–30 % 掉成 below_detection、16 帧全认出
            bgN = Num(8, 1, 64, true); bgFrames = Num(16, 2, 1000, true); roi0 = Num(double.NaN, 1, 2000); roi1 = Num(double.NaN, 2, 2000); bgGain = Num(40, -20, 100);
            TBw = new TaskRow(1, "低增益采底波", Text2("增益", Theme.Muted, Theme.Small), Box(tgtGain, 44), Text2("dB", Theme.Muted, Theme.Small),
                MakeAct(2, () => "采底波", GrabTargetBackwall, () => HasAt("tgt-bw", bwMount), () => "✓ 重采本次", show: () => !S.SameBatch),
                MakeAct(2, () => "下一次耦合", NextBwMount, () => bwMount >= 2 && HasAt("tgt-bw", bwMount), () => "✓ 已耦合 3 次", () => HasAt("tgt-bw", bwMount) && bwMount < 2, () => !S.SameBatch));
            // 同批 / 厚度 / 侧壁距在「目标件」卡片里；选「同批」时底波卡片整张隐藏，不灰着占位
            var head = new WizCard("目标件", Row(Batch),
                Row("厚度 T", Box(tgtT, 52), "mm", "直径 D", new Tip(() => "圆柱件的外径（探头放在端面正中）：最早侧壁波的护栏线按它和探头孔径算，门收在它之前；母材位置排成一圈。平板件填 0（= 很宽）"), Box(tgtSide, 52), "mm")) { Sub = "和参考块是不是同一批材料" };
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
            // 框里填的是直径 D（圆柱件，探头在端面正中）：侧壁距 e = D / 2；平板填 0（= 很宽）。以前让人填 e，现场要人先算 D / 2（2026-11-30 用户：参数里没有直径）
            double t = tgtT.Value, e = tgtSide.Value / 2, z0 = Math.Min(roi0.Value, roi1.Value), z1 = Math.Max(roi0.Value, roi1.Value);   // 任一个空着（NaN）就是 NaN
            string hk = holdKind.Selected == 1 ? "sdh" : "fbh";
            Func<double, double, bool> same = (x, y) => x == y || double.IsNaN(x) && double.IsNaN(y);
            if (!same(t, S.TargetT)) scales.Remove("target");
            if (!same(t, S.TargetT) || !same(e, S.TargetSide) || !same(z0, S.RoiZ0) || !same(z1, S.RoiZ1) || hk != S.Holdout.Kind || !same(holdDepth.Value, S.Holdout.Depth) || !same(holdDia.Value, S.Holdout.Dia)) sceneDirty = true;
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
            bool ring = S.TargetSide > 0;
            double arr = (S.Elements - 1) * S.Pitch * 1e3;   // 阵列长（mm）
            Ring.RingFrac = ring ? (float)(RingR / (2 * S.TargetSide)) : 0.31f;
            Ring.ArrayFrac = ring ? (float)(arr / (2 * S.TargetSide)) : 0;
            // 圆柱件：探头中心离端面中心 RingR、阵列沿圆周方向——两头离侧壁最远（Φ160、102 mm 阵列：沿圆周 22 mm，沿半径只剩 2 mm）
            string where = ring ? "探头中心离端面中心约 " + Theme.Num(RingR, "0.#") + " mm，阵列沿圆周方向摆（两头离边约 " + Theme.Num(S.TargetSide - Math.Sqrt(RingR * RingR + arr * arr / 4), "0") + " mm）；" : "";
            Ring.Show(ring ? WizardGuide.Kind.Ring : WizardGuide.Kind.Line,
                got >= n ? "都采完了：点圆点选要重采的那一处" : "第 " + (bgSel + 1) + " 处：" + where + "无缺陷母材，探头不动连采（点圆点换位置）", n, mask, bgSel);
            bgLabel.Text = "已采 " + got + " / " + n + " 处";
            LBgCount.Set(got >= n ? 1 : got > 0 ? 2 : 0, "已采位置 " + got + " / " + n);
        }

        /// <summary>进第 ③ 步：同批 → 直接看母材；不同批 → 先对准底波。</summary>
        void ShowTarget()
        {
            bgMode = S.SameBatch || bwMount >= 2 && HasAt("tgt-bw", bwMount);
            Scope.Caption = "目标件 T = " + Mm(tgtT.Value);
            if (Missing(TargetBoxes()) != null) { Say("先填目标件的厚度 T、直径 D、背景框（描红的框）", Theme.Orange); return; }
            if (connected && !Import && !busy && IsHandleCreated) BeginInvoke(new Action(async () => await Do(AimTarget)));
        }

        static string Mm(double v) { return double.IsNaN(v) ? "—" : Theme.Num(v, "0.#") + " mm"; }

        object[] TargetBoxes() { return new object[] { tgtT, "目标件厚度 T", tgtSide, "直径 D", roi0, "背景框起", roi1, "背景框止" }; }
        object[] HoldBoxes() { return new object[] { tgtT, "目标件厚度 T（第 ③ 步）", tgtSide, "直径 D（第 ③ 步）", holdDepth, "留出缺陷深度", holdDia, "孔径" }; }

        /// <summary>描述实物的框里哪些还空着（成对给：框、名字）；都填了返回 null。</summary>
        static string Missing(object[] pairs)
        {
            var miss = new List<string>();
            for (int i = 0; i < pairs.Length; i += 2) if (double.IsNaN(((NumBox)pairs[i]).Value)) miss.Add((string)pairs[i + 1]);
            return miss.Count == 0 ? null : string.Join("、", miss);
        }

        /// <summary>采之前：实物尺寸没填就不采（不按编的尺寸开窗、放门、写清单）。</summary>
        static void Need(object[] pairs)
        {
            string m = Missing(pairs);
            if (m != null) throw new InvalidOperationException("先填：" + m + "（描红的框）");
        }

        Task AimTarget() { return bgMode ? AimBackground(bgSel) : AimBackwall(); }

        Task AimBackwall() { bgMode = false; Scope.Caption = "目标件底面 T = " + Mm(S.TargetT); return Aim(null, S.TargetT, tgtGain.Value, "target", double.NaN, S.TargetSide, bwMount); }

        internal async Task GrabTargetBackwall()
        {
            if (S.SameBatch) throw new InvalidOperationException("选了同批材料：不用采目标件底波（切到「不同批」再采）");
            Need(TargetBoxes().Take(4).ToArray());   // 底波只要厚度、侧壁距
            ReadTarget();
            int m = bwMount;
            if (!Import) await AimBackwall();
            // 侧壁距进门（护栏线前收门）和观测（#13）：装不下一个脉冲时照样采，侧壁波进门的收发对求解端逐对去掉（GateEnd）
            var a = new CalAcq { Group = "tgt-bw-m" + m, Purpose = "tgt-bw", Mount = m, Gain = tgtGain.Value, Snap = new CalBlock { Kind = "plane", Depth = S.TargetT, Height = S.TargetT, Side = S.TargetSide, Dia = 0 } };
            a.Gate = Import ? NominalGate(S.TargetT, S.TargetSide, 1, true) : AimGate;
            await Acquire(a, 1, "target", CalibSession.TargetMat, "目标件底波（低增益）");
            Say("目标件底波已采（第 " + (m + 1) + " 次耦合）：抬起重涂耦合剂后点「下一次耦合」", Theme.Green);
        }

        /// <summary>目标件底波的重耦合要显式确认（#18）：点了才进下一次，重采同一次不会多出一组。</summary>
        internal Task NextBwMount() { if (HasAt("tgt-bw", bwMount) && bwMount < 2) bwMount++; return Task.CompletedTask; }

        const double RingR = 27.5;   // 圆柱件母材采集位置离端面中心（mm）

        /// <summary>第 k 处母材：圆柱件（给了侧壁距）在半径 27.5 mm 的中圈上等分，平板件横向每 30 mm 一处；窗和门盖住背景框的深度范围。
        /// keep：采完一处自动换到下一处时留着刚采的那条 A 扫（各处的窗、门一样），等实时预览刷新——以前清空，一帧 99 MB 要几秒，像是 A 扫坏了（td-test-2）。</summary>
        async Task AimBackground(int k, bool keep = false)
        {
            bgMode = true;
            int n = (int)bgN.Value;
            double ang = 2 * Math.PI * k / n, x = S.TargetSide > 0 ? RingR * Math.Cos(ang) : 30.0 * (k + 1), y = S.TargetSide > 0 ? RingR * Math.Sin(ang) : 0;
            await SyncScene();
            double[] g = S.BackgroundGate(S.RoiZ0, S.RoiZ1);
            double[] w = await WindowT(g[0], g[1], "背景框（全孔径，到 " + Theme.Num(g[1] * 1e6, "0.0") + " µs）");   // 连采：按需开窗
            string cap = BgCaption(k);
            target = new Dictionary<string, object> { { "gain_analog_db", bgGain.Value }, { "start_s", w[0] }, { "range_s", w[1] }, { "mock", Place("target", x, y, 100 + k) }, { "gate_s", g }, { "_caption", cap } };
            // 留着刚采的那条时标题照旧写它是哪一处（「第 1 处 · 刚采」）：下一处的第一帧来了，Show 才换成「第 2 处」（以前马上写第 2 处，屏上却是第 1 处的帧，GPT 审查 #4）
            if (keep) { Scope.Guard = double.NaN; Scope.Extra.Clear(); Scope.Draggable = false; }
            else { Scope.Clear(); Scope.Caption = cap; }
            Scope.GateFrom = g[0]; Scope.GateTo = g[1];
        }

        /// <summary>采选中的那一处（#18）：没采过的是新位置，采过的是重采同一处（同一个 position_id，不会绕回第 1 处多出第 N + 1 处）；采完自动选下一个没采的。</summary>
        internal async Task GrabBackground()
        {
            Need(TargetBoxes());
            ReadTarget();
            int k = bgSel;
            if (!Import) await AimBackground(k);
            var a = new CalAcq { Group = "bg-p" + (k + 1), Purpose = "bg", Mount = 100 + k, Position = k + 1, Gain = bgGain.Value, Roi = new[] { S.RoiZ0, S.RoiZ1 }, Gate = S.BackgroundGate(S.RoiZ0, S.RoiZ1) };
            await Acquire(a, Math.Max(2, (int)bgFrames.Value), "target", S.SameBatch ? CalibSession.RefMat : CalibSession.TargetMat, "母材第 " + (k + 1) + " 处（原地连采）");
            int nxt = Enumerable.Range(0, (int)bgN.Value).Select(i => (k + 1 + i) % (int)bgN.Value).Where(i => !BgGot(i)).DefaultIfEmpty(k).First();
            bgSel = nxt;
            Say("母材第 " + (k + 1) + " 处已采" + (nxt != k ? "：探头挪到第 " + (nxt + 1) + " 处" : ""), Theme.Green);
            if (!Import && nxt != k) { Scope.Caption = BgCaption(k) + " · 刚采"; await AimBackground(nxt, true); }
        }

        string BgCaption(int k) { return "母材第 " + (k + 1) + " 处 · 背景框 " + Theme.Num(S.RoiZ0, "0.#") + "–" + Theme.Num(S.RoiZ1, "0.#") + " mm（单道）"; }

        // ---------------- 第 4 步：留出盲测、求解、体检单 ----------------

        Panel Page4()
        {
            Panel p = Wrap();
            Pages[3] = p;
            holdKind = new Dropdown(new[] { "平底孔", "横通孔" }, 0);
            holdKind.Changed += k => Changed();
            // 孔比单帧噪声高 20 dB 时 8 帧平均剩约 0.22 dB（公式估，没模拟），门限 1 dB
            holdDepth = Num(double.NaN, 1, 2000); holdDia = Num(double.NaN, 0.1, 50); holdGain = Num(46, -20, 100); holdFrames = Num(8, 1, 1000, true);
            // 发法：单阵元全矩阵（和 ①②③ 一样），或现场真用的 CTFM（一组几个同时发、往后挪几个，默认 32 / 1 = 用户采集软件真机那次的 97 次发射）——
            // 用单阵元标出来的结果按分组相加去预测 CTFM，考的是阵元一致性和多阵元同时打时高压掉不掉，这两样单阵元标定看不出来
            holdTx = new Segmented("单阵元 FMC", "CTFM");
            holdTx.Changed += k => Changed();
            txCount = Num(32, 1, 64, true); txStep = Num(1, 1, 64, true);
            THold = new TaskRow(1, "高增益采留出缺陷", Text2("增益", Theme.Muted, Theme.Small), Box(holdGain, 44), Text2("dB", Theme.Muted, Theme.Small), Helper(3, "自动增益", AutoGain),
                Text2("帧数", Theme.Muted, Theme.Small), Box(holdFrames, 40));
            THold.Tools.Controls.Add(MakeAct(3, () => "采留出缺陷", GrabHoldout, () => HasAt("hold", holdMount), () => "✓ 重采本次"));
            var card1 = new WizCard("留出缺陷",
                Row("类型", holdKind, "深度", Box(holdDepth, 52), "孔径", Box(holdDia, 44), "mm", new Tip(() => "只当考卷，不参与拟合。肉眼看不见孔也照常采：验证真实信噪比本身就是目的。只查门内削波，门外的底波削不削波都不管")),
                Row("发射", holdTx, "一组", Box(txCount, 36), "间隔", Box(txStep, 32), new Tip(() => "CTFM：每次一组相邻阵元同时发（延时 0），往后挪「间隔」个再发，每次全部阵元收。\n档案记下用哪种发法考过；仿真用没考过的发法，结果标「未验证」")),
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

        // 标题每次对准时按填好的写（以前只在进第 ④ 步时写一次，那时还空着，填了、采了还是「Φ— 深 —」）
        string HoldCaption() { return "留出缺陷 " + (S.Holdout.Kind == "sdh" ? "横通孔 ⌀" : "平底孔 Φ") + (double.IsNaN(S.Holdout.Dia) ? "—" : Theme.Num(S.Holdout.Dia, "0.#")) + " 深 " + Mm(S.Holdout.Depth); }
        Task AimHoldout() { Scope.Caption = HoldCaption(); return Aim(null, S.Holdout.Depth, holdGain.Value, "target", S.TargetT, S.TargetSide, 200 + holdMount); }   // 第一次耦合连采（默认 8 帧）：按需开窗

        /// <summary>CTFM 发法（采集程序的 tx_plan）：从 0 号起，一组 txCount 个、间隔 txStep；一组比探头多、超过设备一次 64 个就拦。</summary>
        Dictionary<string, object> TxPlan()
        {
            int c = (int)txCount.Value, s = (int)txStep.Value;
            if (CalibSession.Shots(S.Elements, c, s) < 1) throw new InvalidOperationException("CTFM 一组 " + c + " 个：要 ≤ 探头的 " + S.Elements + " 个阵元、≤ 设备一次 64 个，间隔 ≥ 1");
            return new Dictionary<string, object> { { "first", 0 }, { "count", c }, { "step", s } };
        }

        /// <summary>进第 ④ 步：右栏先是对准留出缺陷的实时 A 扫（采它要看门和削波），求解完换成体检单。</summary>
        void ShowHoldout()
        {
            ReadTarget();
            Scope.Caption = HoldCaption();
            if (Missing(HoldBoxes()) != null) { Say("可选：填好留出缺陷（类型、深度、孔径）再采；然后开始求解", Theme.Muted); return; }
            if (connected && !Import && !busy && IsHandleCreated) BeginInvoke(new Action(async () => await Do(AimHoldout)));
        }

        internal async Task GrabHoldout()
        {
            Need(HoldBoxes());
            ReadTarget();
            int m = holdMount;
            Dictionary<string, object> plan = holdTx.Selected == 1 ? TxPlan() : null;
            if (!Import) await AimHoldout();
            var a = new CalAcq { Group = "hold-m" + m, Purpose = "hold", Mount = m, Gain = holdGain.Value, Snap = S.Holdout.Copy(), Tx = plan == null ? null : new[] { (int)plan["count"], (int)plan["step"] } };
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
                Phase("求解 1 / 3：拟合系统量和材料量");
                await CalibPython.Run(py, "fit", man, "-o", snap);
                if (hold) { Phase("求解 2 / 3：冻结参数预测留出缺陷"); await CalibPython.Run(py, "validate", snap, man, "-o", val); }
                Phase("求解 3 / 3：写标定档案");
                if (hold) await CalibPython.Run(py, "publish", snap, val, "-o", cal); else await CalibPython.Run(py, "publish", snap, "-o", cal);
            }
            finally { solving = false; }
            // 归档：这个数据目录就是这次标定的全部（原始帧、清单、快照、盲测报告、档案）；SHA256SUMS.txt 列出清单引用的每个文件，挪到别处也核得了
            Say("写归档校验（SHA256SUMS.txt）…", Theme.Accent);
            await Task.Run(() => S.WriteChecksums(new[] { man, snap, hold ? val : null, cal }));
            Doc = (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(cal, Encoding.UTF8));
            Validation = hold ? (Dictionary<string, object>)UndtJson.Read(File.ReadAllText(val, Encoding.UTF8)) : null;
            CalPath = cal;
            solvedPrint = print;
            solvedVersion = manifestVersion;
            ShowReport();
            string verdictHead;
            List<string> reasons = Verdict(out verdictHead);
            Say("标定完成 · " + verdictHead + (reasons.Count > 0 ? "（" + reasons[0] + (reasons.Count > 1 ? " 等 " + reasons.Count + " 项" : "") + "）" : "") + " · " + cal, reasons.Count == 0 ? Theme.Green : Theme.Orange);
        }

        static string StatusOf(object node) { return CalibrationProfile.StatusName(UndtJson.Str(node, "status")); }

        /// <summary>体检单第一行：能不能用 + 为什么不是「已验证」/ 哪几样没标准（从档案的状态字段读，不另算）。没有要说的返回空表。</summary>
        internal List<string> Verdict(out string head)
        {
            object sys = UndtJson.Get(Doc, "system"), mat = UndtJson.Get(Doc, "material"), se = UndtJson.Get(Doc, "scope_evidence"), ck = UndtJson.Get(sys, "checks");
            bool validated = UndtJson.Str(UndtJson.Get(Doc, "identity"), "status") == "validated";
            var why = new List<string>();
            object[] res = (UndtJson.Arr(se, "results") ?? new object[0]).Where(r => UndtJson.Str(r, "quantity") == "hole_amplitude").ToArray();
            if (res.Length == 0) why.Add("没采留出缺陷（没有盲测）");
            else if (res.Any(r => UndtJson.Get(r, "passed") is bool && !(bool)UndtJson.Get(r, "passed"))) why.Add("留出盲测没通过");
            foreach (var c in new[] { Tuple.Create("gain_linearity", "增益线性"), Tuple.Create("window_timing", "延迟窗对时") })
            {
                object x = UndtJson.Get(ck, c.Item1);
                if (x != null && UndtJson.Get(x, "passed") is bool && !(bool)UndtJson.Get(x, "passed")) why.Add(c.Item2 + "不合格");
            }
            object[] fr = UndtJson.Arr(se, "fit_results") ?? new object[0];
            int bad = fr.Count(r => UndtJson.Get(r, "passed") is bool && !(bool)UndtJson.Get(r, "passed"));
            if (bad > 0) why.Add("参考孔用自己标出来的参数回放，" + bad + " / " + fr.Length + " 次超出门限（最大偏 " + Theme.Num(fr.Max(r => Math.Abs(UndtJson.Num(r, "error_db", 0))), "0.0") + " dB）：幅值不准");
            object vL = UndtJson.Get(UndtJson.Get(mat, "velocity"), "L"), al = UndtJson.Get(UndtJson.Get(UndtJson.Get(mat, "modes"), "L"), "alpha_ref_np_per_m"), eta = UndtJson.Get(mat, "eta_eff_per_m");
            if (UndtJson.Str(vL, "source") != "fit") why.Add("声速没标出来（用手册值）");
            if (UndtJson.Str(al, "status") != "identified") why.Add("衰减：" + StatusOf(al));
            if (UndtJson.Str(eta, "status") != "identified") why.Add("晶粒噪声 η：" + StatusOf(eta));
            head = validated ? (why.Count == 0 ? "可以用：已验证（盲测在门限里，各项都标出来了）" : "可以用：已验证（盲测在门限里），但下面几项没标准")
                             : "只能研究用：看效果可以，不能定量";
            return why;
        }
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
            // 第一行先说能不能用、为什么（td-test-2 第一次求解完，体检单上全是状态灯，人还得问「参数确定了吗、能用了吗」）
            string head;
            List<string> why = Verdict(out head);
            Report.Controls.Add(new Label { Text = head, AutoSize = true, Font = Theme.Head, ForeColor = why.Count == 0 ? Theme.Green : Theme.Orange, Margin = new Padding(0, 0, 0, Theme.Px(2)) });
            if (why.Count > 0)
                Report.Controls.Add(new Label { Text = string.Join("；", why), AutoSize = true, MaximumSize = new Size(Report.Width - Theme.Px(20), 0), ForeColor = Theme.Text, Margin = new Padding(0, 0, 0, Theme.Px(8)) });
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
