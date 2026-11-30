// 截面成像：深色截面（上表面、底面、底面以下展开的二次波镜像区、工件侧边、坡口实线 / 镜像虚线、截面内缺陷、楔块或接触式探头和阵元、所选角度的主声线）上
// 叠 undt.dll 算的成像矩阵（S 扫 / TFM / 多视图 / 声场；NaN = 没数据，透明），按真实尺寸比例画、双线性插值；参数变了、新帧还没回来时画成灰的（过期）。
// 画面包住成像范围和探头：局部成像时探头在范围外也看得见、拖得动，范围比画面里的工件窄时细虚线框出来。
// 右边一条竖色标（导出图片也带着）：dB 刻度、色窗上下两个拖柄（拖柄 / 平移 / 滚轮 / 双击复位，工作台重画，不调内核），射频是只读的 −1 ~ +1 色带。
// 操作：单击工件里一点 = 选过那点的折射角（重算；只在 S 扫、声场，和主声线一起）；按住楔块左右拖 = 挪探头（每动一下都发给内核，内核只算最新一帧）；
//       拖十字光标看读数（只在界面这边动，不重算，和下面的 A 扫时间光标联动）。光标靠拖线，不是点哪跳哪。
//       滚轮绕鼠标那一点放大 / 缩小（缩回适配就是原来的画面），放大后空白处按住左键或任意处按住中键拖动平移；「只看成像区」时适配只包住成像范围。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UndtSim
{
    class WeldView : Control
    {
        public WeldSetup Setup = new WeldSetup();
        UndtResult res;
        Bitmap bmp;
        public int HotFlaw = -1;                                  // 正在改的缺陷：洋红粗线
        public bool HotSurface, HotGroove, HotWedge, HotRay, HotArea;   // 正在改的工件外形 / 坡口 / 探头楔块 / 聚焦声线 / 成像范围：洋红（模型树选中的节点、有焦点的输入框）
        public double CursorX = double.NaN, CursorZ = double.NaN; // 十字光标（mm，展开坐标）
        public string EmptyText = "";
        public bool Stale;                                        // 参数 / 位置已经变了、新一帧还没回来：图像画成半透明的灰
        public bool ShowRay = true;                               // 所选角度的主声线、单击选角：只有 S 扫和声场有（TFM / 多视图不按角度扫，画了会误导）
        public int[] InSection;                                   // 截面内缺陷在 Setup.Flaws 里的下标（内核判的）；null = 还没有当前帧，按 WeldFlaw.InSection 估
        double dragX = double.NaN, grabX, grabSetupX;             // 正在拖的探头位置
        RectangleF? hold;                                         // 拖楔块时冻住画面范围：范围跟着楔块变，鼠标 → 世界坐标就边拖边变（楔块越拖越快）；松手再重排
        bool dragCX, dragCZ;                                      // 正在拖光标的竖线 / 横线
        Point down = new Point(-1, -1);
        // 放大：滚轮绕鼠标那一点缩放，放大后在空白处按住左键（或任意处按住中键）拖动平移，缩回到适配就回到原来的画面。
        // zoomK = 每 mm 多少像素（NaN = 适配），zoomC = 画面中心（mm）；只对放大时的那个工程有效（换工程回到适配，同一工程改参数不动）
        double zoomK = double.NaN;
        PointF zoomC, panC;
        WeldSetup zoomOf;
        Point panFrom = new Point(-1, -1);
        bool panning;
        /// <summary>只看成像区：适配时画面只包住成像范围（不管楔块在哪）；关着时包住成像范围和楔块。</summary>
        public bool AreaOnly;
        public event Action<double> AngleClicked, ProbeMoved;
        public event Action ProbeReleased, CursorMoved;
        static readonly Color Dark = Color.FromArgb(0x1C, 0x1C, 0x1E), Part = Color.FromArgb(0x2A, 0x2A, 0x2E), Geo = Color.FromArgb(0xD8, 0xD8, 0xDE),
            WedgeFill = Color.FromArgb(0x7F, 0xD3, 0xF0), WedgeLine = Color.FromArgb(0x2A, 0x7F, 0xA0);

        public WeldView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
        }

        /// <summary>正在拖探头（测试、窗体用）。</summary>
        internal bool Dragging { get { return !double.IsNaN(dragX) || dragCX || dragCZ; } }
        double ProbeX { get { return double.IsNaN(dragX) ? Setup.X : dragX; } }

        // ---------------- 画什么：结果 → 位图 ----------------

        /// <summary>换结果或显示方式：rf = 双极性射频；refValue = 固定增益的 0 dB（NaN = 按这一帧的最大值归一）；色窗 [topDb − rangeDb, topDb]（工作台给，色标拖柄改的就是它）。
        /// 包络：dB 映射到色窗，高于上沿画最高色（饱和），低于下沿画最底下的颜色，NaN 透明。色标总量程按这一帧的峰值定（拖着色标时不变）。</summary>
        public void SetResult(UndtResult r, bool rf, double refValue, double topDb, double rangeDb)
        {
            res = r;
            TopDb = topDb; RangeDb = rangeDb; rfBar = rf;
            if (r != null && !rf && barDrag == 0)
            {
                bool fixedGain = !double.IsNaN(refValue) && refValue > 0;
                double peakDb = fixedGain && r.PeakValue > 0 ? 20 * Math.Log10(r.PeakValue / refValue) : 0;
                barHi = fixedGain ? Math.Max(24, Math.Ceiling((peakDb + 6) / 10) * 10) : 0;
                barLo = fixedGain ? -60 : -80;
                barHi = Math.Max(barHi, Math.Ceiling(topDb));
                barLo = Math.Min(barLo, Math.Floor(topDb - rangeDb));
            }
            Bitmap old = bmp;
            bmp = r == null ? null : Render(r, rf, refValue, topDb, rangeDb);
            if (old != null) old.Dispose();
            Invalidate();
        }

        static readonly Color RfNeg = Color.FromArgb(0x5A, 0xC8, 0xFF), RfPos = Color.FromArgb(0xFF, 0x6A, 0x3A), RfMid = Color.FromArgb(0x08, 0x08, 0x0A);
        // 过期的图：灰度、不透明度 0.4（小图墙也用）
        internal static readonly ColorMatrix Grey = new ColorMatrix(new[]
        {
            new[] { 0.3f, 0.3f, 0.3f, 0, 0 }, new[] { 0.59f, 0.59f, 0.59f, 0, 0 }, new[] { 0.11f, 0.11f, 0.11f, 0, 0 }, new[] { 0, 0, 0, 0.4f, 0 }, new[] { 0, 0, 0, 0, 1f },
        });

        internal static Color Rf(double v)   // −1 蓝 … 0 黑 … +1 橙红
        {
            v = Math.Max(-1, Math.Min(1, v));
            Color a = v < 0 ? RfNeg : RfPos;
            double t = Math.Abs(v);
            return Color.FromArgb((int)(RfMid.R + (a.R - RfMid.R) * t), (int)(RfMid.G + (a.G - RfMid.G) * t), (int)(RfMid.B + (a.B - RfMid.B) * t));
        }

        /// <summary>像素值 → 0..1（包络 dB 的位置）或 −1..1（射频：v = reference 正满幅，和光标读数 1.00、色标 +1 一致）；NaN 原样。</summary>
        internal static double Level(double v, bool rf, double reference, double top, double rangeDb)
        {
            if (double.IsNaN(v)) return double.NaN;
            if (rf) return v / reference;
            double db = v > 0 ? 20 * Math.Log10(v / reference) : -999;
            return Math.Max(0, Math.Min(1, (db - (top - rangeDb)) / rangeDb));
        }

        static Bitmap Render(UndtResult r, bool rf, double refValue, double top, double rangeDb)
        {
            bool fixedGain = !double.IsNaN(refValue) && refValue > 0;
            double reference = fixedGain ? refValue : Math.Max(1e-30, r.MaxAbs);
            var px = new int[r.NX * r.NZ];
            for (int i = 0; i < px.Length; i++)
            {
                double t = Level(r.Image[i], rf, reference, top, rangeDb);
                px[i] = double.IsNaN(t) ? 0 : (rf ? Rf(t) : Scene3D.Palette(t)).ToArgb();
            }
            var b = new Bitmap(r.NX, r.NZ, PixelFormat.Format32bppArgb);
            BitmapData d = b.LockBits(new Rectangle(0, 0, r.NX, r.NZ), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { for (int iz = 0; iz < r.NZ; iz++) Marshal.Copy(px, iz * r.NX, d.Scan0 + iz * d.Stride, r.NX); }   // 32 位一行正好 4·NX 字节，Stride 也是
            finally { b.UnlockBits(d); }
            return b;
        }

        // ---------------- 坐标 ----------------

        const int Left0 = 30, Bottom0 = 24, Top0 = 6, Right0 = 8;   // 刻度留边（Px 之前）
        /// <summary>画的范围（mm）：放大时是放大的那一块（铺满整个绘图区）；适配时包住成像范围（Setup.Area，和内核网格、三维截面贴图同一个）和楔块 / 探头（楔块外留 4 mm），
        /// 只看成像区时只包住成像范围（四边留 1 mm）。</summary>
        internal RectangleF World
        {
            get
            {
                if (hold.HasValue) return hold.Value;
                if (!Zoomed) return FitWorld;
                Rectangle b = Box;
                float k = (float)zoomK;
                return new RectangleF(zoomC.X - b.Width / 2f / k, zoomC.Y - b.Height / 2f / k, b.Width / k, b.Height / k);
            }
        }

        RectangleF FitWorld
        {
            get
            {
                double[] a = Setup.Area;
                if (AreaOnly) return RectangleF.FromLTRB((float)a[0] - 1, (float)a[2] - 1, (float)a[1] + 1, (float)a[3] + 1);
                double[][] w = Setup.WedgeAt(Setup.X);
                return RectangleF.FromLTRB((float)Math.Min(a[0], w.Min(p => p[0]) - 4), (float)(w.Min(p => p[1]) - 4), (float)Math.Max(a[1], w.Max(p => p[0]) + 4), (float)(a[3] + 1));
            }
        }

        /// <summary>绘图区（像素）：刻度、色标之外的那一块。</summary>
        Rectangle Box { get { return Rectangle.FromLTRB(Theme.Px(Left0), Theme.Px(Top0), Width - Theme.Px(Right0 + BarSpace), Height - Theme.Px(Bottom0)); } }   // 右边一直留着色标的位置：第一帧回来时画面不跳

        internal bool Zoomed { get { return !double.IsNaN(zoomK) && zoomOf == Setup; } }
        double FitK { get { RectangleF w = FitWorld; Rectangle b = Box; return Math.Min(b.Width / w.Width, b.Height / w.Height); } }
        /// <summary>放大倍数（相对适配；1 = 没放大）。</summary>
        internal double ZoomFactor { get { return Zoomed ? zoomK / FitK : 1; } }

        /// <summary>回到适配（换「只看成像区」、恢复默认布局时）。</summary>
        internal void ResetZoom() { zoomK = double.NaN; panFrom = new Point(-1, -1); panning = false; Invalidate(); }

        /// <summary>绕控件上的点 p 缩放 factor 倍：p 下面那一点（mm）缩放后还在 p 下面。缩到不比适配大就回到适配；最大 40 像素 / mm（0.25 mm 网格一格 10 像素）。</summary>
        internal void ZoomAt(Point p, double factor)
        {
            if (Box.Width < 20 || Box.Height < 20) return;
            float k0, ox, oy;
            Map(out k0, out ox, out oy);
            PointF w = W(p);
            double fit = FitK, k = Math.Min(k0 * factor, Math.Max(fit, Theme.Px(40)));
            if (k <= fit * 1.001) { ResetZoom(); return; }
            Rectangle b = Box;
            zoomK = k;
            zoomOf = Setup;
            SetCenter((float)(w.X - (p.X - b.Left - b.Width / 2.0) / k), (float)(w.Y - (p.Y - b.Top - b.Height / 2.0) / k));
        }

        /// <summary>放大时的画面中心夹在适配画面里：平移不会把截面整个拖出去。</summary>
        void SetCenter(float x, float z)
        {
            RectangleF f = FitWorld;
            zoomC = new PointF(Math.Max(f.Left, Math.Min(f.Right, x)), Math.Max(f.Top, Math.Min(f.Bottom, z)));
            Invalidate();
        }

        /// <summary>第 k 个缺陷在不在当前截面里：有当前帧时以内核的 in_section 为准。</summary>
        internal bool InSectionAt(int k) { return InSection != null ? Array.IndexOf(InSection, k) >= 0 : k < Setup.Flaws.Count && Setup.Flaws[k].InSection(Setup.Y); }

        /// <summary>按真实比例：世界坐标 (mm) → 控件像素的缩放 k 和原点。</summary>
        void Map(out float k, out float ox, out float oy)
        {
            RectangleF w = World;
            Rectangle p = Box;
            k = Math.Max(1e-3f, Math.Min(p.Width / w.Width, p.Height / w.Height));
            ox = p.Left + (p.Width - w.Width * k) / 2 - w.Left * k;
            oy = p.Top + (p.Height - w.Height * k) / 2 - w.Top * k;
        }

        internal PointF S(double x, double z) { float k, ox, oy; Map(out k, out ox, out oy); return new PointF(ox + (float)x * k, oy + (float)z * k); }
        internal PointF W(Point p) { float k, ox, oy; Map(out k, out ox, out oy); return new PointF((p.X - ox) / k, (p.Y - oy) / k); }

        RectangleF ScreenRect(RectangleF w) { PointF a = S(w.Left, w.Top), b = S(w.Right, w.Bottom); return RectangleF.FromLTRB(a.X, a.Y, b.X, b.Y); }

        // ---------------- 画 ----------------

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            WeldSetup s = Setup;
            RectangleF world = World;
            double[] area = s.Area, span = s.Span(s.Y);
            double T = s.T, x0 = world.Left, x1 = world.Right, zb = area[3];   // x0 ~ x1：画面的左右边；zb：成像范围的下沿（展开坐标）
            float pl = (float)Math.Max(x0, span[0]), pr = (float)Math.Min(x1, span[1]);   // 工件在这个截面上（画面里）的左右边
            RectangleF plot = ScreenRect(world), part = ScreenRect(RectangleF.FromLTRB(pl, 0, pr, (float)Math.Min(zb, 2 * T)));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Theme.Round(plot, Theme.PanelRadius))
            {
                using (var br = new SolidBrush(Dark)) g.FillPath(br, path);
                g.SetClip(path);
            }
            using (var br = new SolidBrush(Part)) g.FillRectangle(br, part);
            if (bmp != null)   // 每个像素是以网格点为中心的小格子；边上用镜像取样，不往透明里渐隐。工件外（锻件弦外）不画：内核按无限宽平板算
            {
                g.SetClip(RectangleF.FromLTRB(part.Left, plot.Top, part.Right, plot.Bottom), CombineMode.Intersect);
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                RectangleF dst = ScreenRect(new RectangleF((float)((res.X0 - res.DX / 2) * 1e3), (float)((res.Z0 - res.DZ / 2) * 1e3), (float)(res.NX * res.DX * 1e3), (float)(res.NZ * res.DZ * 1e3)));
                using (var ia = new ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY);
                    if (Stale) ia.SetColorMatrix(Grey);
                    g.DrawImage(bmp, new[] { dst.Location, new PointF(dst.Right, dst.Top), new PointF(dst.Left, dst.Bottom) }, new RectangleF(0, 0, bmp.Width, bmp.Height), GraphicsUnit.Pixel, ia);
                }
                g.PixelOffsetMode = PixelOffsetMode.Default;
                using (var path = Theme.Round(plot, Theme.PanelRadius)) g.SetClip(path);
            }
            // 几何：上表面、底面实线，2T 虚线（成像范围到了才画）；工件侧边（平板、锻件弦端）；坡口直射区实线、二次波区镜像虚线。正在改的洋红加粗
            bool mirror = zb > T + 1e-9;
            using (var solid = new Pen(Geo, 1.2f * Theme.K)) using (var dash = new Pen(Color.FromArgb(150, Geo), 1f * Theme.K) { DashStyle = DashStyle.Dash })
            using (var mark = new Pen(Theme.Mark, 2.2f * Theme.K))
            {
                Pen surf = HotSurface ? mark : solid, groove = HotGroove || HotSurface ? mark : solid;
                foreach (double z in new[] { 0, T }) if (z <= zb) g.DrawLine(surf, S(pl, z), S(pr, z));
                if (zb >= 2 * T - 1e-9) g.DrawLine(dash, S(pl, 2 * T), S(pr, 2 * T));
                foreach (double xs in span.Where(v => v > x0 && v < x1))
                {
                    g.DrawLine(surf, S(xs, 0), S(xs, Math.Min(T, zb)));
                    if (mirror) g.DrawLine(dash, S(xs, T), S(xs, Math.Min(2 * T, zb)));
                }
                if (s.IsWeld)
                {
                    double[][] gr = s.Groove();
                    g.DrawLines(groove, gr.Select(p => S(p[0], p[1])).ToArray());
                    if (mirror) g.DrawLines(dash, gr.Select(p => S(p[0], 2 * T - p[1])).ToArray());
                }
            }
            float ty = S(0, T).Y + Theme.Px(2);   // 底面在成像范围最下沿（锻件）时写在线上面，不压刻度
            if (ty + Theme.Tick.Height > plot.Bottom) ty = S(0, T).Y - Theme.Tick.Height - Theme.Px(2);
            // 放大后底面在画面外：不写（文字不受裁剪）
            if (T <= zb + 1e-9 && ty >= plot.Top && ty + Theme.Tick.Height <= plot.Bottom) TextRenderer.DrawText(g, "底面 T = " + Theme.Num(T, "0.##") + " mm", Theme.Tick, Point.Round(new PointF(plot.Left + Theme.Px(6), ty)), Color.FromArgb(200, Geo));
            // 截面内的缺陷：直射区实线、镜像区虚线；正在改的洋红粗线
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                bool hot = k == HotFlaw;
                if (!InSectionAt(k) && !(hot && f.On)) continue;
                double[][] o = f.Outline(T, s.Y);
                if (o.Length < 2) continue;
                using (var pen = new Pen(hot ? Theme.Mark : Color.White, (hot ? 2.6f : 1.4f) * Theme.K))
                using (var mir = new Pen(hot ? Theme.Mark : Color.FromArgb(160, Color.White), 1f * Theme.K) { DashStyle = DashStyle.Dash })
                {
                    PointF[] a = o.Select(p => S(p[0], p[1])).ToArray(), m = o.Select(p => S(p[0], 2 * T - p[1])).ToArray();
                    if (f.Closed) { g.DrawPolygon(pen, a); if (mirror) g.DrawPolygon(mir, m); } else { g.DrawLines(pen, a); if (mirror) g.DrawLines(mir, m); }
                }
            }
            // 楔块（接触式是探头外壳）、阵元、所选角度的主声线（阵列中心 → 入射点 → 展开到成像范围下沿的直线）
            double x = ProbeX, xe = s.ExitX(s.Angle, x), tn = Math.Tan(s.Angle * Math.PI / 180), zc = s.ElementsAt(x).Average(p => p[1]);
            PointF[] wedge = s.WedgeAt(x).Select(p => S(p[0], p[1])).ToArray();
            using (var br = new SolidBrush(Color.FromArgb(225, WedgeFill))) g.FillPolygon(br, wedge);
            using (var pen = HotWedge ? new Pen(Theme.Mark, 2.2f * Theme.K) : new Pen(WedgeLine, 1.2f * Theme.K)) g.DrawPolygon(pen, wedge);
            float r = Math.Max(1.5f, 1.2f * Theme.K);
            using (var br = new SolidBrush(Dark)) foreach (double[] el in s.ElementsAt(x)) { PointF c = S(el[0], el[1]); g.FillEllipse(br, c.X - r, c.Y - r, 2 * r, 2 * r); }
            if (ShowRay)
                using (var pen = HotRay ? new Pen(Theme.Mark, 1.8f * Theme.K) : new Pen(Color.FromArgb(230, Color.White), 1.2f * Theme.K) { DashStyle = DashStyle.Dot })
                    g.DrawLines(pen, new[] { S(x, zc), S(xe, 0), S(xe + zb * tn, zb) });
            // 成像范围：比画面里的工件窄（局部成像、楔块拖到范围外）时细虚线框出来，选中「成像范围」节点时洋红；贴着画面边的那几条收进 1 px，不被圆角裁掉。
            // 用截面线条的浅灰：Theme.Accent 在深灰底和包络色标底端的蓝 (20, 40, 200) 上都看不清
            if (HotArea || area[0] > pl + 1e-3 || area[1] < pr - 1e-3)
            {
                RectangleF roi = RectangleF.Intersect(ScreenRect(RectangleF.FromLTRB((float)area[0], (float)area[2], (float)area[1], (float)area[3])), RectangleF.Inflate(plot, -1, -1));
                using (var pen = HotArea ? new Pen(Theme.Mark, 2.2f * Theme.K) : new Pen(Color.FromArgb(170, Geo), 1f * Theme.K) { DashStyle = DashStyle.Dash })
                    g.DrawRectangle(pen, roi.X, roi.Y, roi.Width, roi.Height);
            }
            // 十字光标 + 读数药丸
            if (!double.IsNaN(CursorX))
            {
                PointF c = S(CursorX, CursorZ);
                using (var pen = new Pen(Color.FromArgb(220, Color.White), 1f))
                {
                    g.SmoothingMode = SmoothingMode.None;
                    g.DrawLine(pen, plot.Left, c.Y, plot.Right, c.Y);
                    g.DrawLine(pen, c.X, plot.Top, c.X, plot.Bottom);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                }
                g.ResetClip();   // 读数药丸可以伸出画面：Ø150 锻件这类窄图里放不下
                if (plot.Contains(c)) Badge(g, Readout, c.X + Theme.Px(6), c.Y + Theme.Px(6), plot);   // 放大后光标在画面外：不画药丸
            }
            g.ResetClip();
            if (bmp == null && EmptyText.Length > 0)
                TextRenderer.DrawText(g, EmptyText, Theme.Body, Rectangle.Round(plot), Color.FromArgb(200, Geo), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            g.SmoothingMode = SmoothingMode.None;
            Axes(g, plot);
            if (bmp != null) ColorBar(g, plot);
        }

        /// <summary>光标读数：「x 3.8 · z 12.6 mm」，有图像时加上那一点的 dB（相对当前 0 dB）。</summary>
        internal string Readout
        {
            get
            {
                string s = "x " + Theme.Num(CursorX, "0.0") + " · z " + Theme.Num(CursorZ, "0.0") + " mm";
                double v = Value;
                if (!double.IsNaN(v)) s += " · " + (RfMode ? Theme.Num(v, "0.00") : Theme.Num(v, "0.0") + " dB");
                return s;
            }
        }

        // 光标处的值（窗体按显示方式算好放进来：包络 dB / 射频相对值）
        internal Func<double, double, double> ValueAtCursor;
        internal bool RfMode;
        double Value { get { return ValueAtCursor == null || double.IsNaN(CursorX) ? double.NaN : ValueAtCursor(CursorX, CursorZ); } }

        static void Badge(Graphics g, string text, float x, float y, RectangleF bounds)
        {
            const TextFormatFlags f = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            Size s = TextRenderer.MeasureText(text, Theme.Tick, Size.Empty, f);
            float w = s.Width + Theme.Px(12), h = s.Height + Theme.Px(4);
            if (x + w > bounds.Right - 2) x -= w + Theme.Px(12);
            if (y + h > bounds.Bottom - 2) y -= h + Theme.Px(12);
            x = Math.Max(x, bounds.Left + 2); y = Math.Max(y, bounds.Top + 2);   // 翻到左边仍放不下（图比药丸还窄）：贴图左沿往右伸
            var rr = new RectangleF(x, y, w, h);
            using (var path = Theme.Round(rr, h / 2)) using (var b = new SolidBrush(Color.FromArgb(217, Theme.Text))) g.FillPath(b, path);
            TextRenderer.DrawText(g, text, Theme.Tick, Rectangle.Round(rr), Color.White, f);
        }

        // 刻度：下边 x、左边 z（10 mm 一格；格子太密就 20、50、100、200、500），轴名写在刻度那一行的头上
        void Axes(Graphics g, RectangleF plot)
        {
            float k, ox, oy; Map(out k, out ox, out oy);
            int step = (Zoomed ? new[] { 1, 2, 5, 10, 20, 50, 100, 200 } : new[] { 10, 20, 50, 100, 200 }).FirstOrDefault(v => k * v >= Theme.Px(28));   // 放大后刻度跟着变细
            if (step == 0) step = 500;
            double[] a = Setup.Area;
            RectangleF w = World;
            using (var pen = new Pen(Theme.Line))
            {
                for (int x = (int)Math.Ceiling(w.Left / step) * step; x <= w.Right; x += step)
                {
                    PointF p = S(x, 0);
                    g.DrawLine(pen, p.X, plot.Bottom, p.X, plot.Bottom + Theme.Px(3));
                    string t = Theme.Num(x, "0");
                    Size sz = TextRenderer.MeasureText(t, Theme.Tick);
                    if (p.X + sz.Width < plot.Right - Theme.Px(40)) TextRenderer.DrawText(g, t, Theme.Tick, new Point((int)p.X - sz.Width / 2, (int)plot.Bottom + Theme.Px(3)), Theme.Axis);
                }
                TextRenderer.DrawText(g, "x (mm)", Theme.Tick, new Point((int)plot.Right - TextRenderer.MeasureText("x (mm)", Theme.Tick).Width + Theme.Px(4), (int)plot.Bottom + Theme.Px(3)), Theme.Muted);
                for (int z = 0; z <= a[3] + 0.01; z += step)
                {
                    PointF p = S(a[0], z);
                    if (p.Y < plot.Top - 1 || p.Y > plot.Bottom + 1) continue;   // 放大后画面外的深度不写
                    string t = Theme.Num(z, "0");
                    Size sz = TextRenderer.MeasureText(t, Theme.Tick);
                    if (p.Y - sz.Height / 2 < plot.Top + sz.Height) continue;   // 放大、只看成像区时 z = 0 贴着画面顶：别压轴名「z」
                    TextRenderer.DrawText(g, t, Theme.Tick, new Point((int)plot.Left - sz.Width, (int)p.Y - sz.Height / 2), Theme.Axis);
                }
                TextRenderer.DrawText(g, "z", Theme.Tick, new Point((int)plot.Left - Theme.Px(14), (int)plot.Top), Theme.Muted);
            }
        }

        // ---------------- 色标（截面图右边的竖条） ----------------
        // 包络 / 声场：色窗 [TopDb − RangeDb, TopDb] 画满色表，上沿以上是饱和区（最高色）、下沿以下是截断区（最低色），两个横向拖柄；
        // 拖上柄 / 下柄改上沿 / 下沿，拖中间平移整个色窗（拧增益），悬停滚轮 ±2 dB 平移，双击复位 —— 都只发事件、工作台重画，不调内核。
        // 射频：−1 ~ +1 的蓝-黑-橙色带，只读。总量程：固定增益 [−60, max(+24, 峰值 + 6 往上取整到 10)]，归一 [−80, 0]，色窗出界就扩到包住它。

        public double TopDb = 6, RangeDb = 40;
        double barLo = -60, barHi = 24;
        bool rfBar;
        int barDrag;                                              // 正在拖：1 上柄、2 下柄、3 中间
        double grabDb, grabTop, grabLow;
        Point lastDown;
        Bitmap barBmp;
        string barKey;
        const int BarSpace = 52;                                  // 色标占的宽（Px 之前）：离图 10、条 11、刻度字
        /// <summary>拖柄 / 平移 / 滚轮后新的色窗（上沿, 下沿），1 dB 取整。</summary>
        public event Action<double, double> ColorWindow;
        /// <summary>双击色标：复位默认色窗。</summary>
        public event Action ColorReset;
        /// <summary>拖色标松手（拖的过程中只重画主图、三维贴图、剖线，小图墙等这一下）。</summary>
        public event Action ColorReleased;
        internal bool BarDragging { get { return barDrag > 0; } }

        Rectangle BarRect(RectangleF plot) { return new Rectangle((int)plot.Right + Theme.Px(10), (int)plot.Top, Theme.Px(11), Math.Max(2, (int)plot.Height)); }
        float BarY(Rectangle b, double db) { return b.Top + (float)((barHi - db) / (barHi - barLo) * b.Height); }
        double BarDb(Rectangle b, int y) { return barHi - (y - b.Top) / (double)b.Height * (barHi - barLo); }
        Rectangle Bar { get { return BarRect(ScreenRect(World)); } }

        void ColorBar(Graphics g, RectangleF plot)
        {
            Rectangle b = BarRect(plot);
            string key = b.Height + "|" + rfBar + "|" + TopDb + "|" + RangeDb + "|" + barLo + "|" + barHi;
            if (key != barKey || barBmp == null)   // 色带按行算一次存着：拖十字光标时只贴图
            {
                if (barBmp != null) barBmp.Dispose();
                barBmp = new Bitmap(1, b.Height, PixelFormat.Format32bppArgb);
                for (int y = 0; y < b.Height; y++)
                    barBmp.SetPixel(0, y, rfBar ? Rf(1 - 2.0 * (y + 0.5) / b.Height) : Scene3D.Palette(Math.Max(0, Math.Min(1, (BarDb(b, b.Top + y) - (TopDb - RangeDb)) / RangeDb))));
                barKey = key;
            }
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(barBmp, b, new Rectangle(0, 0, 1, b.Height), GraphicsUnit.Pixel);
            g.PixelOffsetMode = PixelOffsetMode.Default;
            using (var pen = new Pen(Theme.Line)) g.DrawRectangle(pen, b.X, b.Y, b.Width - 1, b.Height - 1);
            const TextFormatFlags f = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
            int th = TextRenderer.MeasureText("0", Theme.Tick, Size.Empty, f).Height, lx = b.Right + Theme.Px(5);
            float bottom = b.Bottom - th + Theme.Px(1);   // 刻度字不伸进横轴刻度那一行（下面写「dB」）
            Action<string, float, Color> label = (s, y, c) => TextRenderer.DrawText(g, s, Theme.Tick, new Point(lx, (int)Math.Round(Math.Max(0, Math.Min(Height - th, y)))), c, f);
            if (rfBar)
            {
                foreach (int v in new[] { 1, 0, -1 }) label(Theme.Num(v, "+0;-0;0"), Math.Min(bottom, b.Top + (1 - v) / 2f * b.Height - th / 2f), Theme.Axis);
                return;
            }
            // 两个柄的读数先占位（挨得太近时下柄的往下让、贴底了上柄的往上让），普通刻度碰到它们就不写
            float yt = BarY(b, TopDb), yl = BarY(b, TopDb - RangeDb);
            float ll = Math.Min(bottom, Math.Max(yl - th / 2f, yt + th / 2f)), lt = Math.Min(yt - th / 2f, ll - th);
            double perDb = b.Height / (barHi - barLo);
            int step = new[] { 10, 20, 30, 50 }.FirstOrDefault(s => s * perDb >= th + Theme.Px(3));
            if (step == 0) step = 100;
            using (var pen = new Pen(Theme.Line))
                for (double d = Math.Ceiling(barLo / step) * step; d <= barHi + 1e-9; d += step)
                {
                    float y = BarY(b, d), ty = Math.Min(bottom, y - th / 2f);
                    g.DrawLine(pen, b.Right, y, b.Right + Theme.Px(3), y);
                    if (Math.Abs(ty - lt) >= th && Math.Abs(ty - ll) >= th) label(Theme.Num(d, "+0;-0;0"), ty, Theme.Axis);
                }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (float y in new[] { yt, yl })   // 拖柄：比色条宽出两边的白色圆角小块，深色描边
                using (var path = Theme.Round(new RectangleF(b.Left - Theme.Px(3), y - Theme.Px(3), b.Width + Theme.Px(6), Theme.Px(6)), Theme.Px(2)))
                using (var pen = new Pen(barDrag > 0 ? Theme.Accent : Theme.Text, Math.Max(1f, Theme.K)))
                {
                    g.FillPath(Brushes.White, path);
                    g.DrawPath(pen, path);
                }
            g.SmoothingMode = SmoothingMode.None;
            label(Theme.Num(TopDb, "+0;-0;0"), lt, Theme.Text);
            label(Theme.Num(TopDb - RangeDb, "+0;-0;0"), ll, Theme.Text);
            label("dB", plot.Bottom + Theme.Px(3), Theme.Muted);   // 和横轴刻度一行，在「x (mm)」右边隔开一截
        }

        /// <summary>点在截面图右边色标那一栏里（色条、刻度字、射频的只读色带都算）：这里的点击不是截面上的点，不选角、不放大。</summary>
        bool InBar(Point p) { return p.X >= Bar.Left - Theme.Px(4); }

        /// <summary>点在色标上的哪儿：0 不在（射频只读也算不在）、1 上柄、2 下柄、3 中间。热区包括右边的刻度字。</summary>
        int BarHit(Point p)
        {
            if (bmp == null || rfBar) return 0;
            Rectangle b = Bar;
            if (p.X < b.Left - Theme.Px(4) || p.Y < b.Top - Theme.Px(6) || p.Y > b.Bottom + Theme.Px(6)) return 0;
            float dt = Math.Abs(p.Y - BarY(b, TopDb)), dl = Math.Abs(p.Y - BarY(b, TopDb - RangeDb));
            int grab = Theme.Px(5);
            return Math.Min(dt, dl) > grab ? 3 : dt <= dl ? 1 : 2;
        }

        void BarMove(int y)
        {
            double d = BarDb(Bar, y) - grabDb, top = grabTop, low = grabLow;
            Func<double, double, double, double> clamp = (v, lo, hi) => Math.Max(lo, Math.Min(hi, v));
            if (barDrag == 1) top = clamp(Math.Round(grabTop + d), low + 6, Math.Min(barHi, low + 120));
            else if (barDrag == 2) low = clamp(Math.Round(grabLow + d), Math.Max(barLo, top - 120), top - 6);
            else { double s = clamp(Math.Round(d), barLo - grabLow, barHi - grabTop); top += s; low += s; }
            if ((top != TopDb || low != TopDb - RangeDb) && ColorWindow != null) ColorWindow(top, low);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Delta == 0) return;
            var h = e as HandledMouseEventArgs;
            if (BarHit(e.Location) == 0)
            {
                // 截面上滚轮：绕鼠标那一点放大 / 缩小，一格 1.25 倍（拖着楔块、光标、色标时不动）
                if (InBar(e.Location) || Dragging || barDrag > 0 || !Box.Contains(e.Location)) return;
                ZoomAt(e.Location, Math.Pow(1.25, e.Delta / 120.0));
                if (h != null) h.Handled = true;
                return;
            }
            double low = TopDb - RangeDb, s = Math.Max(barLo - low, Math.Min(barHi - TopDb, Math.Sign(e.Delta) * 2.0));
            if (s != 0 && ColorWindow != null) ColorWindow(TopDb + s, low + s);
            if (h != null) h.Handled = true;
        }

        // 双击色标复位色窗；双击别处照旧放大 / 还原截面图
        protected override void OnDoubleClick(EventArgs e)
        {
            if (InBar(lastDown)) { if (BarHit(lastDown) > 0 && ColorReset != null) ColorReset(); return; }
            base.OnDoubleClick(e);
        }

        // ---------------- 鼠标 ----------------

        static bool Inside(double[][] poly, double x, double z)
        {
            bool c = false;
            for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
                if ((poly[i][1] > z) != (poly[j][1] > z) && x < (poly[j][0] - poly[i][0]) * (z - poly[i][1]) / (poly[j][1] - poly[i][1]) + poly[i][0]) c = !c;
            return c;
        }

        void HitCursor(Point p, out bool cx, out bool cz)
        {
            cx = cz = false;
            if (double.IsNaN(CursorX)) return;
            PointF c = S(CursorX, CursorZ);
            int grab = Theme.Px(5);
            cx = Math.Abs(p.X - c.X) <= grab;
            cz = Math.Abs(p.Y - c.Y) <= grab;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            lastDown = e.Location;
            if (e.Button == MouseButtons.Middle && Zoomed && !InBar(e.Location)) { panFrom = e.Location; panC = zoomC; return; }   // 中键：哪儿都能拖着平移
            if (e.Button != MouseButtons.Left) return;
            if (InBar(e.Location))   // 色标在截面图外面，先判；射频只读色带上按下也不往下传（不然松手当成单击选角）
            {
                int bh = BarHit(e.Location);
                if (bh > 0) { barDrag = bh; grabDb = BarDb(Bar, e.Y); grabTop = TopDb; grabLow = TopDb - RangeDb; Invalidate(); }
                return;
            }
            PointF w = W(e.Location);
            HitCursor(e.Location, out dragCX, out dragCZ);
            if (dragCX || dragCZ) return;
            if (Inside(Setup.WedgeAt(Setup.X), w.X, w.Y)) { hold = World; dragX = Setup.X; grabX = w.X; grabSetupX = Setup.X; return; }
            down = e.Location;
            if (Zoomed) { panFrom = e.Location; panC = zoomC; }   // 放大着：空白处按住拖 = 平移（没挪动松手照旧是单击选角）
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (barDrag > 0) { BarMove(e.Y); return; }
            if (panFrom.X >= 0)
            {
                if ((e.Button & (MouseButtons.Left | MouseButtons.Middle)) == 0) { panFrom = new Point(-1, -1); panning = false; return; }   // 松在窗口外没收到松开
                if (panning || Math.Abs(e.X - panFrom.X) + Math.Abs(e.Y - panFrom.Y) >= Theme.Px(5))   // 挪过 5 像素才算拖（单击选角不带着画面动）
                {
                    panning = true;
                    Cursor = Cursors.SizeAll;
                    SetCenter(panC.X - (float)((e.X - panFrom.X) / zoomK), panC.Y - (float)((e.Y - panFrom.Y) / zoomK));
                    Update();
                }
                return;
            }
            int bh = BarHit(e.Location);
            if (bh > 0 && !Dragging) { Cursor = bh == 3 ? Cursors.Hand : Cursors.SizeNS; return; }
            if (!Dragging && InBar(e.Location)) { Cursor = Cursors.Default; return; }
            PointF w = W(e.Location);
            if (!double.IsNaN(dragX))
            {
                double nx = Math.Round(Setup.ClampX(grabSetupX + (w.X - grabX)), 1);
                if (nx != dragX) { dragX = nx; Invalidate(); Update(); if (ProbeMoved != null) ProbeMoved(nx); }
                return;
            }
            if (dragCX || dragCZ)
            {
                RectangleF wr = World;
                if (dragCX) CursorX = Math.Max(wr.Left, Math.Min(wr.Right, w.X));
                if (dragCZ) CursorZ = Math.Max(0, Math.Min(Setup.Area[3], w.Y));
                Invalidate(); Update();
                if (CursorMoved != null) CursorMoved();
                return;
            }
            bool cx, cz;
            HitCursor(e.Location, out cx, out cz);
            Cursor = cx && cz ? Cursors.SizeAll : cz ? Cursors.SizeNS : cx ? Cursors.SizeWE : Inside(Setup.WedgeAt(Setup.X), w.X, w.Y) ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (barDrag > 0) { barDrag = 0; Invalidate(); if (ColorReleased != null) ColorReleased(); return; }
            if (panFrom.X >= 0) { panFrom = new Point(-1, -1); panning = false; Cursor = Cursors.Default; }
            if (!double.IsNaN(dragX)) { dragX = double.NaN; hold = null; Invalidate(); if (ProbeReleased != null) ProbeReleased(); return; }
            if (dragCX || dragCZ) { dragCX = dragCZ = false; return; }
            if (down.X < 0) return;
            bool click = Math.Abs(e.X - down.X) + Math.Abs(e.Y - down.Y) < Theme.Px(5);
            down = new Point(-1, -1);
            PointF w = W(e.Location);
            if (click && ShowRay && w.Y > 0.5 && AngleClicked != null) AngleClicked(Setup.AngleTo(w.X, w.Y));
        }

        /// <summary>测试用：从 a 拖到 b（世界坐标 mm），走和鼠标一样的路。</summary>
        internal void DragForTest(PointF a, PointF b, int steps) { MouseForTest(Point.Round(S(a.X, a.Y)), Point.Round(S(b.X, b.Y)), steps); }

        /// <summary>测试用：按住从 a 拖到 b（控件像素）。</summary>
        internal void MouseForTest(Point a, Point b, int steps)
        {
            OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, a.X, a.Y, 0));
            for (int i = 1; i <= steps; i++) OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, a.X + (b.X - a.X) * i / steps, a.Y + (b.Y - a.Y) * i / steps, 0));
            OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, b.X, b.Y, 0));
        }

        /// <summary>测试用：色标上 db 那一点（色条中线）；在那儿滚一格（±120）、双击。</summary>
        internal Point BarPoint(double db) { Rectangle b = Bar; return new Point(b.Left + b.Width / 2, (int)Math.Round(BarY(b, db))); }
        internal void WheelForTest(Point p, int delta) { OnMouseWheel(new HandledMouseEventArgs(MouseButtons.None, 0, p.X, p.Y, delta)); }
        internal void DoubleClickForTest(Point p) { lastDown = p; OnDoubleClick(EventArgs.Empty); }
        /// <summary>测试用：色标的总量程 (下, 上) dB、色标和「x (mm)」轴名的位置（核对不重叠）。</summary>
        internal double[] BarScale { get { return new[] { barLo, barHi }; } }
        internal Rectangle BarBounds { get { return Bar; } }

        protected override void Dispose(bool disposing) { if (disposing) { if (bmp != null) bmp.Dispose(); if (barBmp != null) barBmp.Dispose(); } base.Dispose(disposing); }
    }
}
