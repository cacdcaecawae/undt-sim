// 多视图小图墙（照 TPAC software\src\Controls\ScanViews.cs 的 ViewGrid）：21 个互易视图排 3 × 7 或 7 × 3（接触式 3 张横排），按真实比例放进格子后哪种小图大用哪种。
// 每张按自己的峰值画动态范围色图（色表同截面成像），上面一行写名字和峰值（相对最强那张的 dB）。参与融合的描蓝边、右上角蓝底 ✓，不参与的蒙白纱。
// 单击发 Toggled（勾上 / 去掉）；双击发 Picked（大图单看它）。双击的第一下也发了 Toggled，接的人自己撤回（同 TPAC MainForm）。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UndtSim
{
    class ViewGrid : Control
    {
        public event Action<int> Toggled, Picked;
        public bool Stale;                        // 参数变了、新帧还没回来：小图画成灰的
        Bitmap[] bms = new Bitmap[0];
        string[] names;
        double[] peakDb;
        bool[] on;
        double aspect = 1;                        // 一张图 高 / 宽（真实尺寸，像素是正方形）
        float[][] drawn;                          // 位图是按哪份分图、哪个动态范围画的：只换勾选时不重画 21 张（实测重画占单击的大半）
        double drawnDb;
        static readonly Color NoData = Color.FromArgb(0x2A, 0x2A, 0x2E);   // NaN（同截面成像的工件底色）

        public ViewGrid()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Cursor = Cursors.Hand;
        }

        /// <summary>views[视图][iz·nx + ix]（包络，没归一化；只画前 rows 行）；fused：哪些参与融合；rangeDb：动态范围。views 为 null 时清空。</summary>
        public void SetData(float[][] views, int nx, int rows, string[] viewNames, bool[] fused, double rangeDb)
        {
            int n = views == null || nx < 1 || rows < 1 ? 0 : views.Length, np = nx * rows;
            if (bms.Length != n || n > 0 && (bms[0].Width != nx || bms[0].Height != rows))
            {
                foreach (Bitmap b in bms) b.Dispose();
                bms = Enumerable.Range(0, n).Select(k => new Bitmap(nx, rows, PixelFormat.Format32bppArgb)).ToArray();
                drawn = null;   // 新位图是空的
            }
            names = viewNames;
            on = fused == null ? new bool[n] : (bool[])fused.Clone();
            aspect = (double)rows / Math.Max(1, nx);
            if (n > 0 && ReferenceEquals(views, drawn) && rangeDb == drawnDb && bms[0].Height == rows) { Invalidate(); return; }
            drawn = views;
            drawnDb = rangeDb;
            Renders++;
            var peaks = new float[n];
            for (int k = 0; k < n; k++) for (int p = 0; p < np; p++) if (views[k][p] > peaks[k]) peaks[k] = views[k][p];
            float top = n == 0 ? 0 : peaks.Max();
            peakDb = peaks.Select(pk => pk > 0 && top > 0 ? 20 * Math.Log10(pk / top) : double.NegativeInfinity).ToArray();
            var px = new int[np];
            int none = NoData.ToArgb();
            for (int k = 0; k < n; k++)
            {
                double peak = Math.Max(1e-30, peaks[k]);
                for (int p = 0; p < np; p++)
                {
                    double t = WeldView.Level(views[k][p], false, peak, 0, rangeDb);
                    px[p] = double.IsNaN(t) ? none : Scene3D.Palette(t).ToArgb();
                }
                BitmapData bd = bms[k].LockBits(new Rectangle(0, 0, nx, rows), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try { Marshal.Copy(px, 0, bd.Scan0, np); }   // 32 位一行正好 4·nx 字节，Stride 也是
                finally { bms[k].UnlockBits(bd); }
            }
            Describe();
            Invalidate();
        }

        /// <summary>小图张数。</summary>
        internal int Count { get { return bms.Length; } }
        /// <summary>测试用：真正重画了几次 21 张小图（数据或动态范围变了才画；拖色标期间不画）。</summary>
        internal int Renders;

        static int Gap { get { return Theme.Px(6); } }
        static int LabelH { get { return Theme.Tick.Height + Theme.Px(2); } }

        // 3 列 × 7 行还是 7 列 × 3 行（3 张时 3 列就是横排一行）：按真实比例放进格子后，小图大的那种
        void Grid(out int cols, out int cw, out int ch)
        {
            int n = bms.Length, best = -1;
            cols = 3; cw = ch = 0;
            foreach (int c in new[] { 3, 7 })
            {
                int rows = (n + c - 1) / c, w = Width / c, h = Height / Math.Max(1, rows);
                Size f = Fit(w, h);
                if (f.Width * f.Height > best) { best = f.Width * f.Height; cols = c; cw = w; ch = h; }
            }
        }

        Size Fit(int cw, int ch)
        {
            int w = cw - Gap, h = ch - Gap - LabelH;
            if (w <= 0 || h <= 0) return Size.Empty;
            return h > w * aspect ? new Size(w, Math.Max(1, (int)(w * aspect))) : new Size(Math.Max(1, (int)(h / aspect)), h);
        }

        // 窗口文字写排法：屏幕阅读器读它，测试按它核对
        void Describe()
        {
            int cols, cw, ch;
            Grid(out cols, out cw, out ch);
            string t = bms.Length + " 个视图 · " + cols + " 列 × " + (bms.Length + cols - 1) / cols + " 行";
            if (Text != t) Text = t;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Describe(); }

        /// <summary>第 k 张小图画在哪（测试也用它点）。</summary>
        internal Rectangle ImageRect(int k)
        {
            int cols, cw, ch;
            Grid(out cols, out cw, out ch);
            Size s = Fit(cw, ch);
            int x = k % cols * cw + (cw - s.Width) / 2, y = k / cols * ch + LabelH + Gap / 2 + (ch - Gap - LabelH - s.Height) / 2;
            return new Rectangle(x, y, s.Width, s.Height);
        }

        int At(Point p)
        {
            int cols, cw, ch;
            Grid(out cols, out cw, out ch);
            if (cw <= 0 || ch <= 0 || p.X < 0 || p.Y < 0) return -1;
            int c = p.X / cw, k = p.Y / ch * cols + c;
            return c < cols && k < bms.Length ? k : -1;
        }

        // 自己按「按下、在同一格松开」算单击 / 双击（同 TPAC）：WinForms 的 Click 要屏幕上那一点最上面的窗口是自己，窗口被挡着时就不算
        int downAt = -1, downClicks;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            downAt = e.Button == MouseButtons.Left ? At(e.Location) : -1;
            downClicks = e.Clicks;   // 双击的第二下按下是 2
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int k = At(e.Location);
            if (e.Button != MouseButtons.Left || k < 0 || k != downAt) return;
            downAt = -1;
            Action<int> h = downClicks >= 2 ? Picked : Toggled;
            if (h != null) h(k);
        }

        /// <summary>测试用：点第 k 张小图中心（clicks = 2 是双击的第二下），走和鼠标一样的路。</summary>
        internal void ClickForTest(int k, int clicks)
        {
            Rectangle r = ImageRect(k);
            var a = new MouseEventArgs(MouseButtons.Left, clicks, r.X + r.Width / 2, r.Y + r.Height / 2, 0);
            OnMouseDown(a);
            OnMouseUp(a);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (bms.Length == 0) return;
            int cols, cw, ch;
            Grid(out cols, out cw, out ch);
            const TextFormatFlags f = TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            int d = Theme.Px(14);   // 勾的圆点
            using (var grey = new ImageAttributes())
            {
                grey.SetColorMatrix(WeldView.Grey);
                for (int k = 0; k < bms.Length; k++)
                {
                    Rectangle r = ImageRect(k);
                    if (r.Width < 2 || r.Height < 2) continue;
                    bool used = on != null && k < on.Length && on[k];
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    if (Stale) g.DrawImage(bms[k], r, 0, 0, bms[k].Width, bms[k].Height, GraphicsUnit.Pixel, grey);
                    else g.DrawImage(bms[k], r);
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    Theme.RoundCorners(g, r, Theme.Px(4), BackColor);
                    if (!used) using (var b = new SolidBrush(Color.FromArgb(170, Color.White))) g.FillRectangle(b, r);
                    else
                    {
                        using (var pen = new Pen(Theme.Accent, Theme.Px(2))) g.DrawRectangle(pen, Rectangle.Inflate(r, 1, 1));
                        var dot = new Rectangle(r.Right - d - Theme.Px(2), r.Top + Theme.Px(2), d, d);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, dot);
                        g.SmoothingMode = SmoothingMode.None;
                        TextRenderer.DrawText(g, "✓", Theme.Tick, dot, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    }
                    // 名字写全（格子比图宽，往外占），放得下再写峰值
                    string name = names != null && k < names.Length ? names[k] : (k + 1).ToString();
                    string withDb = double.IsNegativeInfinity(peakDb[k]) ? name : name + "  " + Theme.Num(peakDb[k], "0") + " dB";
                    int left = k % cols * cw + Gap / 2, room = cw - Gap;
                    string text = TextRenderer.MeasureText(g, withDb, Theme.Tick, Size.Empty, f).Width <= room ? withDb : name;
                    int x = Math.Max(left, Math.Min(r.Left, left + room - TextRenderer.MeasureText(g, text, Theme.Tick, Size.Empty, f).Width));   // 和图左对齐；太长往左挪，不出格子
                    TextRenderer.DrawText(g, text, Theme.Tick, new Rectangle(x, r.Top - LabelH - Theme.Px(1), left + room - x, LabelH), used ? Theme.Accent : Theme.Muted, f);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) foreach (Bitmap b in bms) b.Dispose();
            base.Dispose(disposing);
        }
    }
}
