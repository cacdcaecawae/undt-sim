// 结果的二维显示（样式照仿真内核自带的界面）：
//   BScanView：横轴序列号、纵轴时间（朝下），jet 色表（深蓝 → 蓝 → 青 → 黄 → 红），图像四角圆，白色十字光标 + 深色药丸读数
//   AScanView：光标所在序列的 A 扫，横轴时间、纵轴幅值；竖线光标跟着 B 扫的时间
// 光标照内核界面的操作：拖线，不是点哪跳哪。鼠标移到横线上变 ↕（只改时间），竖线上变 ↔（只改序列），交点上变 ✥（两个一起改）
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UndtSim
{
    static class Jet
    {
        /// <summary>v ∈ [0, 1] → 深蓝 (0,0,130) → 蓝 → 青 → 黄 → 红 → 暗红。</summary>
        public static Color At(double v)
        {
            v = Math.Max(0, Math.Min(1, v));
            Func<double, int> ch = x => (int)Math.Round(255 * Math.Max(0, Math.Min(1, x)));
            return Color.FromArgb(ch(1.5 - Math.Abs(4 * v - 3)), ch(1.5 - Math.Abs(4 * v - 2)), ch(1.5 - Math.Abs(4 * v - 1)));
        }
    }

    /// <summary>两个视图共用：时间范围、光标时刻、拖线、刻度取整、白底读数框。</summary>
    abstract class ScanViewBase : Control
    {
        protected static Font AxisFont { get { return Theme.Tick; } }   // 跟着界面字号走（测试模拟高 DPI 时也一起放大）
        public event Action CursorMoved;
        protected const int Grab = 5;    // 离光标线几个像素以内算抓住了线
        protected bool dragX, dragY;     // 正在拖竖线 / 横线

        protected ScanViewBase()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
        }

        public double T0 { get; set; }   // 时间轴范围 µs
        public double T1 { get; set; }
        public double CursorTime { get; set; } = double.NaN;
        public bool Stale { get; set; }   // 结果过期：画灰

        protected abstract Rectangle Plot { get; }
        protected abstract bool HasData { get; }
        protected abstract PointF CursorAt { get; }               // 光标交点（只有竖线的视图 Y 给 NaN）
        protected abstract void DragTo(Point p, bool x, bool y);  // 按住的线跟着鼠标走

        protected void RaiseCursor() { if (CursorMoved != null) CursorMoved(); }

        /// <summary>拖到 p：马上重画自己（Update，不等 WM_PAINT 排队），再通知联动的视图。测试也走这里。</summary>
        internal void Drag(Point p, bool x, bool y)
        {
            DragTo(p, x, y);
            Invalidate();
            Update();
            RaiseCursor();
        }

        /// <summary>正在拖光标线（按下到松开）。</summary>
        internal bool Dragging { get { return dragX || dragY; } }

        /// <summary>光标交点在控件里的位置（测试用）。</summary>
        internal PointF CursorPoint { get { return CursorAt; } }

        void Hit(Point p, out bool x, out bool y)
        {
            x = y = false;
            if (!HasData || !Plot.Contains(p)) return;
            PointF c = CursorAt;
            x = Math.Abs(p.X - c.X) <= Grab;
            y = !float.IsNaN(c.Y) && Math.Abs(p.Y - c.Y) <= Grab;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) Hit(e.Location, out dragX, out dragY);
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragX = dragY = false; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragX || dragY) { Drag(e.Location, dragX, dragY); return; }
            bool x, y;
            Hit(e.Location, out x, out y);
            Cursor = x && y ? Cursors.SizeAll : y ? Cursors.SizeNS : x ? Cursors.SizeWE : Cursors.Default;
        }

        internal static double NiceStep(double raw)
        {
            if (raw <= 0 || double.IsNaN(raw)) return 1;
            double e = Math.Pow(10, Math.Floor(Math.Log10(raw))), f = raw / e;
            return (f < 1.5 ? 1 : f < 3 ? 2 : f < 7 ? 5 : 10) * e;
        }

        /// <summary>光标读数：深色药丸 + 白字。</summary>
        protected static void Badge(Graphics g, string text, float x, float y)
        {
            const TextFormatFlags f = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            Size s = TextRenderer.MeasureText(text, AxisFont, Size.Empty, f);
            float h = s.Height + Theme.Px(4);
            var r = new RectangleF(x, y, s.Width + Theme.Px(12), h);
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Theme.Round(r, h / 2)) using (var b = new SolidBrush(Color.FromArgb(217, Theme.Text))) g.FillPath(b, path);
            g.SmoothingMode = old;
            TextRenderer.DrawText(g, text, AxisFont, Rectangle.Round(r), Color.White, f);
        }

        /// <summary>下边横轴的轴名：写在刻度那一行的最右头（灰色），返回它的左边（再往右的刻度不写，免得重叠）。</summary>
        internal static int AxisName(Graphics g, string text, Rectangle p)
        {
            Size ts = TextRenderer.MeasureText(text, AxisFont);
            int x = p.Right - ts.Width + Theme.Px(6);   // MeasureText 两边带一点空白，往右挪一点和绘图区右边对齐
            TextRenderer.DrawText(g, text, AxisFont, new Point(x, p.Bottom + Theme.Px(5)), Theme.Muted);
            return x - Theme.Px(4);
        }

        protected void Empty(Graphics g, string text)
        {
            TextRenderer.DrawText(g, text, Theme.Body, ClientRectangle, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    class AScanView : ScanViewBase
    {
        float[] trace, trace2;   // trace2：第二条（声场「分开」时的横波，橙色），和第一条共用纵轴
        double t0, dt, peak = 1;
        bool positive;   // 全是非负的（声场剖面）：底线在下边，不在中间
        public string AxisLabel = "时间 (µs)", EmptyText = "A 扫";   // 声场剖面：x (mm) / 深度 (mm)
        public double ViewT0 = double.NaN, ViewT1 = double.NaN;   // 只看这一段（B 扫放大时跟着）；NaN = 整条
        public double GateFrom = double.NaN, GateTo = double.NaN;  // 闸门起止：画两条橙色竖线；NaN 不画
        // 看的范围夹在这条的时间窗里；夹完是空的（按深度放大时换算出的时间落在窗外）就看整条，免得除以 0
        bool ViewOk { get { return !double.IsNaN(ViewT0) && !double.IsNaN(ViewT1) && Math.Min(T1, ViewT1) - Math.Max(T0, ViewT0) > 1e-9; } }
        double V0 { get { return ViewOk ? Math.Max(T0, ViewT0) : T0; } }
        double V1 { get { return ViewOk ? Math.Min(T1, ViewT1) : T1; } }

        protected override Rectangle Plot
        {
            get { return Rectangle.FromLTRB(Theme.Px(14), Theme.Px(18), Width - Theme.Px(14), Height - Theme.Px(30)); }
        }

        protected override bool HasData { get { return trace != null; } }
        /// <summary>正在画的那条（null = 没有）：抽屉缩略图看有没有，测试核对内容。</summary>
        internal float[] Trace { get { return trace; } }
        protected override PointF CursorAt { get { return new PointF(double.IsNaN(CursorTime) ? -1000 : XOf(CursorTime), float.NaN); } }
        protected override void DragTo(Point p, bool x, bool y) { if (x) CursorTime = TimeAt(p.X); }

        double TimeAt(int x) { Rectangle p = Plot; return V0 + (V1 - V0) * Math.Max(0, Math.Min(1, (x - p.Left) / (double)Math.Max(1, p.Width))); }
        float XOf(double t) { Rectangle p = Plot; return p.Left + (float)((t - V0) / (V1 - V0) * p.Width); }

        /// <summary>一条 A 扫；纵轴按这条的峰值自动缩放（弱回波也看得清）；时间轴范围和 B 扫一致。second：同一轴上再画一条（橙色），纵轴按两条一起的峰值。</summary>
        public void SetTrace(float[] a, double start, double step, bool stale, float[] second = null)
        {
            trace = a;
            trace2 = a == null ? null : second;
            t0 = start; dt = step;
            T0 = start;
            T1 = a == null ? start + 1 : start + (a.Length - 1) * step;
            peak = 1e-12;
            positive = a != null;
            foreach (float[] tr in new[] { a, trace2 })
                if (tr != null) foreach (float v in tr) { peak = Math.Max(peak, Math.Abs(v)); if (v < 0) positive = false; }
            Stale = stale;
            Invalidate();
        }

        /// <summary>A 扫缩略（底部抽屉收起时那一行里）：整条波形每列取最大最小、光标竖线；没有波形不画。</summary>
        internal void DrawMini(Graphics g, Rectangle r)
        {
            float mid = r.Top + r.Height / 2f;
            if (trace == null || r.Width < 8 || T1 <= T0) return;
            float half = (positive ? r.Height : r.Height / 2f) * 0.9f, base0 = positive ? r.Bottom : mid;
            var his = new PointF[r.Width];
            var los = new PointF[r.Width];
            for (int c = 0; c < r.Width; c++)
            {
                int i0 = (int)((double)c / r.Width * trace.Length), i1 = Math.Max(i0 + 1, (int)((double)(c + 1) / r.Width * trace.Length));
                float lo = 0, hi = 0;
                for (int i = i0; i < Math.Min(trace.Length, i1); i++) { lo = Math.Min(lo, trace[i]); hi = Math.Max(hi, trace[i]); }
                his[c] = new PointF(r.Left + c, base0 - (float)(hi / peak) * half);
                los[c] = new PointF(r.Left + c, base0 - (float)(lo / peak) * half);
            }
            using (var pen = new Pen(Stale ? Theme.Line : Theme.Axis, Math.Max(1f, Theme.K)))
            {
                g.DrawLines(pen, his);
                if (!positive) g.DrawLines(pen, los);
            }
            if (!double.IsNaN(CursorTime) && CursorTime >= T0 && CursorTime <= T1)
            {
                float cx = r.Left + (float)((CursorTime - T0) / (T1 - T0) * r.Width);
                using (var pen = new Pen(Theme.Accent)) g.DrawLine(pen, cx, r.Top, cx, r.Bottom);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (trace == null) { Empty(g, EmptyText); return; }
            Rectangle p = Plot;
            float mid = positive ? p.Bottom : p.Top + p.Height / 2f, half = positive ? p.Height * 0.95f : p.Height / 2f * 0.95f;
            // 不画方框：只有底下的时间轴和中间的零线
            if (!positive) using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, p.Left, mid, p.Right, mid);
            using (var pen = new Pen(Theme.Line)) g.DrawLine(pen, p.Left, p.Bottom, p.Right, p.Bottom);
            // 下边：时间轴，刻度按大约 70 px 一格取整；轴名写在刻度那一行的右头，挡着的刻度不写
            int lx = AxisName(g, AxisLabel, p);
            double step = NiceStep((V1 - V0) * Theme.Px(70) / Math.Max(1, p.Width));
            using (var pen = new Pen(Theme.Line))
                for (double t = Math.Ceiling(V0 / step - 1e-9) * step; t <= V1 + 1e-9; t += step)
                {
                    float x = XOf(t);
                    g.DrawLine(pen, x, p.Bottom, x, p.Bottom + Theme.Px(4));
                    string s = Theme.Num(t, step < 1 ? "0.0" : "0");
                    Size sz = TextRenderer.MeasureText(s, AxisFont);
                    if (x + sz.Width / 2 < lx) TextRenderer.DrawText(g, s, AxisFont, new Point((int)x - sz.Width / 2, p.Bottom + Theme.Px(5)), Theme.Axis);
                }
            // 闸门：起止两条橙色竖线（光标那个序列的）
            using (var pen = new Pen(Theme.Orange, 2f * Theme.K))
                foreach (double gt in new[] { GateFrom, GateTo })
                    if (gt >= V0 && gt <= V1) g.DrawLine(pen, XOf(gt), p.Top, XOf(gt), p.Bottom);
            // 采样点多：每个像素列取这一段的最大最小值画竖线，几千个采样点也画得快、不丢尖峰；采样点比像素少（声场剖面、放大后）：直接连点
            int cols = Math.Max(2, p.Width);
            Region clip = g.Clip;   // 下面 g.Clip = clip 还原后就放掉
            g.SetClip(new Rectangle(p.Left, 0, p.Width + 1, Height));   // 放大时两头伸出去的点不画到外面
            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (float[] tr in new[] { trace, trace2 })
            {
                if (tr == null) continue;
                using (var pen = new Pen(Stale ? Theme.Line : tr == trace ? Theme.Text : Theme.Orange, 1.2f * Theme.K))
                {
                    if ((V1 - V0) / dt < cols)
                    {
                        var pts = new PointF[tr.Length];
                        for (int i = 0; i < tr.Length; i++) pts[i] = new PointF(XOf(t0 + i * dt), mid - (float)(tr[i] / peak) * half);
                        if (pts.Length > 1) g.DrawLines(pen, pts);
                        continue;
                    }
                    PointF[] his = new PointF[cols], los = new PointF[cols];
                    for (int c = 0; c < cols; c++)
                    {
                        int i0 = (int)((TimeAt(p.Left + c) - t0) / dt), i1 = Math.Max(i0 + 1, (int)((TimeAt(p.Left + c + 1) - t0) / dt));
                        float lo = 0, hi = 0;
                        for (int i = Math.Max(0, i0); i < Math.Min(tr.Length, i1); i++) { lo = Math.Min(lo, tr[i]); hi = Math.Max(hi, tr[i]); }
                        his[c] = new PointF(p.Left + c, mid - (float)(hi / peak) * half);
                        los[c] = new PointF(p.Left + c, mid - (float)(lo / peak) * half);
                    }
                    g.DrawLines(pen, his);
                    if (!positive) g.DrawLines(pen, los);
                }
            }
            g.SmoothingMode = SmoothingMode.None;
            g.Clip = clip;
            clip.Dispose();
            if (!double.IsNaN(CursorTime))
            {
                float cx = XOf(CursorTime);
                using (var pen = new Pen(Theme.Accent)) g.DrawLine(pen, cx, p.Top, cx, p.Bottom);
                Badge(g, Theme.Num(CursorTime, "F2"), cx + 2, p.Top + 2);
            }
        }
    }

    /// <summary>剖线（底部抽屉「剖线」页，横 / 竖各一张）：截面图里过十字光标的一行或一列，和主图同一套 dB 刻度（上沿 = 主图色标上沿，跨度 = 动态范围），
    /// 光标那一点一条细蓝竖线。NaN（扇区外、多视图 z > T）处断开，低于下沿的贴在下沿；射频按 |v| 取 dB。Raw 是主图像素原值，不调内核。</summary>
    class ProfileView : Control
    {
        internal float[] Raw;
        double x0, dx = 1, reference = 1, top, range = 40, marker = double.NaN;
        string title = "", axis = "";
        public string EmptyText = "剖线";
        public bool Stale;

        public ProfileView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
        }

        public string Title { get { return title; } }
        /// <summary>纵轴上沿（dB，和主图色窗一致；测试用）。</summary>
        internal double DbTop { get { return top; } }

        /// <summary>换数据（raw = null 清空）：横轴 start + i·step（mm），reference = 0 dB 的幅值，纵轴 [top − range, top] dB，marker = 光标在横轴上的位置（mm）。</summary>
        public void Set(string title, string axis, float[] raw, double start, double step, double reference, double top, double range, double marker, bool stale)
        {
            this.title = title; this.axis = axis; Raw = raw;
            x0 = start; dx = step; this.reference = reference > 0 ? reference : 1; this.top = top; this.range = Math.Max(1, range); this.marker = marker;
            Stale = stale;
            Invalidate();
        }

        // 上面留标题一行（顶上那格刻度不碰「dB」），下面留横轴刻度
        Rectangle Plot { get { return Rectangle.FromLTRB(Theme.Px(36), Theme.Px(28), Width - Theme.Px(10), Height - Theme.Px(22)); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            Rectangle p = Plot;
            if (Raw == null || Raw.Length < 2 || p.Width < 20 || p.Height < 10)
            {
                TextRenderer.DrawText(g, EmptyText, Theme.Body, ClientRectangle, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            double lo = top - range, x1 = x0 + (Raw.Length - 1) * dx;
            Func<double, float> X = v => p.Left + (float)((v - x0) / (x1 - x0) * p.Width);
            Func<double, float> Y = db => p.Bottom - (float)((Math.Max(lo, Math.Min(top, db)) - lo) / range * p.Height);
            TextRenderer.DrawText(g, title, Theme.Small, new Point(p.Left - Theme.Px(2), Theme.Px(3)), Theme.Label);
            Size du = TextRenderer.MeasureText("dB", Theme.Tick);
            TextRenderer.DrawText(g, "dB", Theme.Tick, new Point(p.Left - du.Width - Theme.Px(4), Theme.Px(4)), Theme.Muted);
            // 纵轴：10 dB 一格（动态范围超过 60 dB 时 20），横线很淡；横轴：刻度约 70 px 一格，轴名写在右头
            int ds = range > 60 ? 20 : 10;
            using (var grid = new Pen(Theme.Grid))
                for (double d = Math.Floor(top / ds) * ds; d >= lo - 1e-9; d -= ds)
                {
                    float y = Y(d);
                    g.DrawLine(grid, p.Left, y, p.Right, y);
                    string s = Theme.Num(d, "+0;-0;0");   // 和截面图的色标一样写正号
                    Size sz = TextRenderer.MeasureText(s, Theme.Tick);
                    int ty = Math.Min((int)y - sz.Height / 2, p.Bottom - sz.Height + Theme.Px(2));   // 贴底那格往上收，不压横轴第一个刻度
                    TextRenderer.DrawText(g, s, Theme.Tick, new Point(p.Left - sz.Width - Theme.Px(2), ty), Theme.Axis);
                }
            using (var pen = new Pen(Theme.Line))
            {
                g.DrawLine(pen, p.Left, p.Bottom, p.Right, p.Bottom);
                int lx = ScanViewBase.AxisName(g, axis, p);
                double step = ScanViewBase.NiceStep((x1 - x0) * Theme.Px(70) / p.Width);
                for (double t = Math.Ceiling(Math.Min(x0, x1) / step - 1e-9) * step; t <= Math.Max(x0, x1) + 1e-9; t += step)
                {
                    float x = X(t);
                    g.DrawLine(pen, x, p.Bottom, x, p.Bottom + Theme.Px(4));
                    string s = Theme.Num(t, step < 1 ? "0.0" : "0");
                    Size sz = TextRenderer.MeasureText(s, Theme.Tick);
                    if (x + sz.Width / 2 < lx) TextRenderer.DrawText(g, s, Theme.Tick, new Point((int)x - sz.Width / 2, p.Bottom + Theme.Px(5)), Theme.Axis);
                }
            }
            // 曲线：连续的有效点连成一段，NaN 断开；孤立的一点画个小方块
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Stale ? Theme.Line : Theme.Text, 1.2f * Theme.K))
            using (var dot = new SolidBrush(pen.Color))
            {
                var run = new System.Collections.Generic.List<PointF>();
                for (int i = 0; i <= Raw.Length; i++)
                {
                    float v = i < Raw.Length ? Raw[i] : float.NaN;
                    if (!float.IsNaN(v)) { run.Add(new PointF(X(x0 + i * dx), Y(20 * Math.Log10(Math.Max(1e-30, Math.Abs(v)) / reference)))); continue; }
                    if (run.Count > 1) g.DrawLines(pen, run.ToArray());
                    else if (run.Count == 1) g.FillRectangle(dot, run[0].X - 1, run[0].Y - 1, 2, 2);
                    run.Clear();
                }
            }
            g.SmoothingMode = SmoothingMode.None;
            if (!double.IsNaN(marker) && marker >= Math.Min(x0, x1) && marker <= Math.Max(x0, x1))
                using (var pen = new Pen(Theme.Accent)) g.DrawLine(pen, X(marker), p.Top, X(marker), p.Bottom);
        }
    }
}
