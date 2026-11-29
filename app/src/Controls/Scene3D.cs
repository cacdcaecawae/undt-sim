// 三维视图：装了 VTK（ext\vtk，见 VtkView.cs）就用 VTK 画；没有时 WinForms 里通过 ElementHost 嵌一个 WPF Viewport3D（.NET 自带）。
// 两种都用这里的网格（WPF 的 Model3D）和相机算法；VTK 只是换了画法：显卡多重采样抗锯齿、深度剥离（半透明前后顺序对）。
// 坐标用内核的约定（x 沿截面、y 沿拉伸、z 朝下，mm），进 WPF 时换成 (x, −z, y)：WPF 的 Y 朝上。
// 操作：左键拖动旋转，右键拖动平移，滚轮缩放；双击交给外面（工作台拿来放大 / 还原这块视图）；左键按在外面认领的东西上（探头的移动把手，见 Press）交给外面拖。流畅的做法：网格建好就 Freeze，转动只改相机，不碰模型。
// 左下角一个 XYZ 坐标轴指示（照仿真内核自带界面：X 红、Y 绿、Z 蓝），跟着视角转。
// 抗锯齿：WPF 在这台机器上（纯 WPF 窗口也一样）不开显卡多重采样，三维边缘是硬锯齿。所以动的时候直接显示显卡渲染的画面（流畅），
//   停下 0.15 s 后用 RenderTargetBitmap 按 2~3 倍分辨率软件渲染一帧、缩小后盖在上面（不锯齿）。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using W = System.Windows;
using WC = System.Windows.Controls;
using WI = System.Windows.Input;
using WS = System.Windows.Shapes;

namespace UndtSim
{
    class Scene3D : System.Windows.Forms.UserControl
    {
        // 图层按绘制顺序：先画不透明的，再画半透明的（WPF 不会给透明物体排序）
        public const int Probe = 0, Defect = 1, Edges = 2, Result = 3, Wedge = 4, Specimen = 5;   // 楔块半透明，排在结果后面，免得挡住剖面
        readonly WC.Viewport3D view = new WC.Viewport3D { ClipToBounds = true };
        readonly WC.Image still = new WC.Image { IsHitTestVisible = false, Stretch = Stretch.Fill, Visibility = W.Visibility.Hidden };   // 超采样的静止画面
        readonly System.Windows.Threading.DispatcherTimer idle = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        readonly Color back;
        WC.Border root;
        VtkView vtk;          // 有 VTK 时用它画（见 VtkView.cs），WPF 那套只留相机、网格这些数据
        VtkHost vhost;        // VTK 子窗口的父面板：收鼠标，圆角裁剪
        readonly PerspectiveCamera cam = new PerspectiveCamera { FieldOfView = 35, NearPlaneDistance = 1, FarPlaneDistance = 10000 };
        readonly DirectionalLight headlight = new DirectionalLight(Color.FromRgb(115, 115, 115), new Vector3D(0, 0, -1));
        readonly ModelVisual3D[] layers = new ModelVisual3D[6];
        readonly Model3D[] contents = new Model3D[6];
        readonly bool[] shown = { true, true, true, true, true, true };
        Point3D target, homeTarget;
        double az, el, dist;
        W.Point last;
        bool rotating, panning;

        // 左下角的坐标轴指示：内核的 x、y、z 在 WPF 坐标里的方向（P 的映射）、颜色（探头上的移动把手用同样的颜色）
        static readonly Vector3D[] AxisDirs = { new Vector3D(1, 0, 0), new Vector3D(0, 0, 1), new Vector3D(0, -1, 0) };
        internal static readonly Color[] AxisColors = { Color.FromRgb(0xE0, 0x3E, 0x36), Color.FromRgb(0x2F, 0xA8, 0x4F), Color.FromRgb(0x1F, 0x5F, 0xD6) };
        static readonly string[] AxisNames = { "X", "Y", "Z" };
        readonly WC.Canvas axes = new WC.Canvas { Width = 88, Height = 88, IsHitTestVisible = false, HorizontalAlignment = W.HorizontalAlignment.Left, VerticalAlignment = W.VerticalAlignment.Bottom, Margin = new W.Thickness(8, 0, 0, 6) };

        public event Action DoubleClicked;

        // 鼠标交给外面（探头的移动把手）：左键按下先问 Press，返回 true 就由外面接管这一次拖动（不转视角），移动给 Moved、松开给 Released；
        // 没按键时移动给 Hover（null = 鼠标离开），返回 true 时光标变手。坐标是这个视图里的像素（VTK 是设备像素、WPF 是逻辑像素，和 ToScreen 同一套）
        internal Func<W.Point, bool> Press;
        internal Action<W.Point> Moved;
        internal Action Released;
        internal Func<W.Point?, bool> Hover;
        bool grabbed;
        WC.Border wpfHost;

        public Scene3D()
        {
            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(90, 90, 90)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(105, 105, 105), new Vector3D(-0.35, -1, -0.45)));   // 固定的顶光：顶面不会因为视角低就发黑
            lights.Children.Add(headlight);   // 跟着相机走的平行光：朝向屏幕的面总是亮的
            view.Children.Add(new ModelVisual3D { Content = lights });
            for (int i = 0; i < layers.Length; i++) view.Children.Add(layers[i] = new ModelVisual3D());
            view.Camera = cam;
            var t = Theme.Back;
            back = Color.FromRgb(t.R, t.G, t.B);
            BackColor = Theme.Panel;
            if (VtkView.Load()) BuildVtk(); else BuildWpf();
        }

        /// <summary>WPF 渲染：ElementHost 里一个 Viewport3D，超采样静止画面，WPF 画的坐标轴。</summary>
        void BuildWpf()
        {
            var grid = new WC.Grid();
            grid.Children.Add(view);
            grid.Children.Add(still);
            grid.Children.Add(gizmoCanvas);
            grid.Children.Add(axes);   // 在超采样画面上面，静止、转动时都看得到
            RenderOptions.SetBitmapScalingMode(still, BitmapScalingMode.HighQuality);   // 缩小时按面积平均，这一步就是抗锯齿
            // 视口是结果区面板里的一块浅灰圆角区域（面板圆角 6，WPF 自己裁圆角，边缘抗锯齿）；外面一圈是面板的白色
            var host = wpfHost = new WC.Border { Background = new SolidColorBrush(back), CornerRadius = new W.CornerRadius(6), Child = grid };   // 有背景才收得到鼠标
            var card = Theme.Panel;
            root = new WC.Border { Background = new SolidColorBrush(Color.FromRgb(card.R, card.G, card.B)), Child = host };
            host.SizeChanged += (s, e) => { grid.Clip = new RectangleGeometry(new W.Rect(0, 0, host.ActualWidth, host.ActualHeight), 6, 6); DrawGizmoWpf(); Dirty(); };
            idle.Tick += (s, e) => { idle.Stop(); if (!rotating && !panning) RenderStill(); else Dirty(); };
            host.MouseDown += (s, e) =>
            {
                if (e.ClickCount == 2) { if (DoubleClicked != null) DoubleClicked(); return; }
                last = e.GetPosition(host);
                host.CaptureMouse();
                PointerDown(last, e.ChangedButton == WI.MouseButton.Left, e.ChangedButton == WI.MouseButton.Right);
            };
            host.MouseUp += (s, e) => { host.ReleaseMouseCapture(); PointerEnd(); };
            host.LostMouseCapture += (s, e) => PointerEnd();   // Alt+Tab、弹窗抢走鼠标也算松手（VTK 那边是 MouseCaptureChanged）
            host.MouseMove += (s, e) =>
            {
                W.Point p = e.GetPosition(host);
                double dx = p.X - last.X, dy = p.Y - last.Y;
                last = p;
                bool? hand = PointerMove(p, e.LeftButton == WI.MouseButtonState.Pressed, dx, dy);
                if (hand != null) host.Cursor = hand.Value ? WI.Cursors.Hand : null;
            };
            host.MouseLeave += (s, e) => { if (!grabbed && Hover != null) Hover(null); };
            host.MouseWheel += (s, e) => Zoom(e.Delta);
            Controls.Add(new ElementHost { Dock = System.Windows.Forms.DockStyle.Fill, Child = root });
            for (int i = 0; i < layers.Length; i++) layers[i].Content = shown[i] ? contents[i] : null;
        }

        /// <summary>VTK 渲染：面板句柄有了再建 VTK 窗口（显卡不支持就退回 WPF），句柄没了就销毁；鼠标在面板上，和 WPF 一样的操作。</summary>
        void BuildVtk()
        {
            vhost = new VtkHost { Dock = System.Windows.Forms.DockStyle.Fill, BackColor = Theme.Back, Overlay = PaintGizmo };
            Controls.Add(vhost);
            vhost.HandleCreated += (s, e) =>
            {
                vtk = VtkView.Create(vhost, Theme.Fill, Theme.Panel);
                if (vtk == null)   // 显卡不支持：退回 WPF（等这次句柄事件过去再换控件）
                {
                    BeginInvoke((Action)(() => { var h = vhost; vhost = null; Controls.Remove(h); h.Dispose(); BuildWpf(); UpdateCamera(); }));
                    return;
                }
                vhost.View = vtk;
                vhost.ApplyRound();
                for (int i = 0; i < layers.Length; i++) { if (contents[i] != null) vtk.SetLayer(i, contents[i]); vtk.Show(i, shown[i]); }
                UpdateCamera();
            };
            vhost.HandleDestroyed += (s, e) => { vhost.View = null; if (vtk != null) { vtk.Dispose(); vtk = null; } };
            vhost.Resize += (s, e) =>
            {
                var r = vhost.ClientRectangle;
                if (r.Width < 2 || r.Height < 2) return;
                vhost.ApplyRound();
                if (vtk != null) vtk.Resize(r.Width, r.Height);
            };
            System.Drawing.Point lastPt = System.Drawing.Point.Empty;
            vhost.MouseDown += (s, e) =>
            {
                vhost.Focus();
                if (e.Clicks == 2) { if (DoubleClicked != null) DoubleClicked(); return; }
                lastPt = e.Location;
                vhost.Capture = true;
                PointerDown(new W.Point(e.X, e.Y), e.Button == System.Windows.Forms.MouseButtons.Left, e.Button == System.Windows.Forms.MouseButtons.Right);
            };
            vhost.MouseUp += (s, e) => { vhost.Capture = false; PointerEnd(); };
            vhost.MouseMove += (s, e) =>
            {
                double k = 96.0 / Math.Max(96, vhost.DeviceDpi);   // 和 WPF 一样按逻辑像素算，高 DPI 下手感不变
                double dx = (e.X - lastPt.X) * k, dy = (e.Y - lastPt.Y) * k;
                lastPt = e.Location;
                bool? hand = PointerMove(new W.Point(e.X, e.Y), (e.Button & System.Windows.Forms.MouseButtons.Left) != 0, dx, dy);
                if (hand != null) vhost.Cursor = hand.Value ? System.Windows.Forms.Cursors.Hand : System.Windows.Forms.Cursors.Default;
            };
            vhost.MouseLeave += (s, e) => { if (!grabbed && Hover != null) Hover(null); };
            vhost.MouseCaptureChanged += (s, e) => { if (!vhost.Capture) PointerEnd(); };   // 鼠标被弹窗、Alt+Tab 抢走也算松手
            vhost.MouseWheel += (s, e) => Zoom(e.Delta);
        }

        // ---- 鼠标的三步，WPF、VTK 两种画法的事件都走这里（测试也直接调） ----

        /// <summary>按下：左键先问外面（探头的移动把手）认不认领，认领了这次拖动归外面；否则左键转、右键平移。</summary>
        internal void PointerDown(W.Point p, bool left, bool right)
        {
            if (left && Press != null && Press(p)) { grabbed = true; return; }
            rotating = left;
            panning = right;
        }

        /// <summary>移动（left：左键现在还按着）。返回 null = 光标不用改，true / false = 悬停在 / 不在外面认领的东西上。
        /// 左键已经松了还当拖着（松在窗口外、Alt+Tab / 弹窗抢走鼠标没收到松开）：就地结束，回到窗口不按键移动不会再挪探头。</summary>
        internal bool? PointerMove(W.Point p, bool left, double dx, double dy)
        {
            if (!left) { rotating = false; Ungrab(); }
            if (grabbed) { if (Moved != null) Moved(p); return null; }
            bool? hand = !rotating && !panning && Hover != null ? Hover(p) : (bool?)null;
            Drag(dx, dy);
            return hand;
        }

        /// <summary>松开 / 丢了鼠标捕获：都只结束一次。</summary>
        internal void PointerEnd() { rotating = panning = false; Ungrab(); }

        void Ungrab()
        {
            if (!grabbed) return;
            grabbed = false;
            if (Released != null) Released();
        }

        /// <summary>左键拖：转；右键拖：平移（逻辑像素）。</summary>
        void Drag(double dx, double dy)
        {
            if (rotating) { az -= dx * 0.4; el = Math.Max(-89, Math.Min(89, el + dy * 0.4)); UpdateCamera(); }
            else if (panning)
            {
                Vector3D look = cam.LookDirection, right = Vector3D.CrossProduct(look, cam.UpDirection), up = Vector3D.CrossProduct(right, look);
                right.Normalize(); up.Normalize();
                double k = dist * 0.0015;
                target += -right * dx * k + up * dy * k;
                UpdateCamera();
            }
        }

        void Zoom(int delta) { dist = Math.Max(5, dist * Math.Pow(0.88, delta / 120.0)); UpdateCamera(); }

        // ---- 鼠标位置 ↔ 内核坐标（探头移动把手用）：和画面同一个相机（视场角是水平的；VTK 那边 UseHorizontalViewAngleOn，同一套投影） ----

        /// <summary>视图多大（和鼠标坐标同一套像素）。</summary>
        W.Size ViewSize { get { return vhost != null ? new W.Size(vhost.ClientSize.Width, vhost.ClientSize.Height) : wpfHost != null ? new W.Size(wpfHost.ActualWidth, wpfHost.ActualHeight) : new W.Size(Width, Height); } }

        /// <summary>逻辑像素换成鼠标坐标那套像素（VTK 是设备像素，WPF 就是逻辑像素）。</summary>
        internal double Px(double v) { return vhost != null ? v * vhost.DeviceDpi / 96.0 : v; }

        void Basis(out Vector3D look, out Vector3D right, out Vector3D up, out double f)
        {
            look = cam.LookDirection; look.Normalize();
            right = Vector3D.CrossProduct(look, cam.UpDirection); right.Normalize();
            up = Vector3D.CrossProduct(right, look); up.Normalize();
            f = ViewSize.Width / 2 / Math.Tan(cam.FieldOfView / 2 * Math.PI / 180);
        }

        /// <summary>内核坐标的点在视图里的位置；在相机后面返回 null。</summary>
        internal W.Point? ToScreen(double x, double y, double z)
        {
            Vector3D look, right, up; double f;
            Basis(out look, out right, out up, out f);
            Vector3D d = P(x, y, z) - cam.Position;
            double zc = Vector3D.DotProduct(d, look);
            if (zc < 1e-6) return null;
            W.Size s = ViewSize;
            return new W.Point(s.Width / 2 + f * Vector3D.DotProduct(d, right) / zc, s.Height / 2 - f * Vector3D.DotProduct(d, up) / zc);
        }

        /// <summary>鼠标在 p 时：过内核坐标 (x, y, z)、方向 (dx, dy, dz) 的直线上离鼠标射线最近的那一点，离 (x, y, z) 多远（mm，顺着方向为正）。
        /// 用最近点而不是射线和上表面的交点：正视、侧视（视线贴着上表面）时交点会飞到很远，最近点照样稳。射线和直线几乎平行（夹角 &lt; 2°）时 null。</summary>
        internal double? AlongLine(W.Point p, double x, double y, double z, double dx, double dy, double dz)
        {
            Vector3D look, right, up; double f;
            Basis(out look, out right, out up, out f);
            W.Size s = ViewSize;
            Vector3D r = look + right * ((p.X - s.Width / 2) / f) - up * ((p.Y - s.Height / 2) / f);
            Vector3D d = P(dx, dy, dz) - P(0, 0, 0);
            d.Normalize();
            Vector3D w0 = P(x, y, z) - cam.Position;
            double b = Vector3D.DotProduct(d, r), c = Vector3D.DotProduct(r, r), e = Vector3D.DotProduct(r, w0), den = c - b * b;
            if (den < 1.2e-3 * c) return null;
            return (b * e - c * Vector3D.DotProduct(d, w0)) / den;
        }

        /// <summary>鼠标射线和水平面 z = const（内核坐标）的交点 (x, y)；视线贴着这个面（夹角 &lt; 6°，交点会飞到很远）或交点在相机后面时 null。</summary>
        internal double[] OnPlane(W.Point p, double z)
        {
            Vector3D look, right, up; double f;
            Basis(out look, out right, out up, out f);
            W.Size s = ViewSize;
            Vector3D r = look + right * ((p.X - s.Width / 2) / f) - up * ((p.Y - s.Height / 2) / f);
            if (Math.Abs(r.Y) < 0.1 * r.Length) return null;
            double t = (-z - cam.Position.Y) / r.Y;   // WPF 的 Y = −z
            if (t <= 0) return null;
            Point3D q = cam.Position + r * t;
            return new[] { q.X, q.Z };
        }

        // ---- 探头的移动把手（建模软件那种）：原点在探头中间，x 红、y 绿两根箭头 + 两根之间一块半透明的 xy 小方块（蓝 = 和它垂直的 z 轴的颜色，按住在上表面里随便挪），
        // 原点一个小白圆（也算方块）。画在最上面（不被工件、楔块挡）、大小按屏幕固定（GizmoLen 逻辑像素，箭头朝着视线时按透视缩短）：
        // WPF 画在 Viewport 上面的 Canvas，VTK 画在面板贴好的那一帧上；悬停 / 拖着的那部分洋红，拖着时别的部分变淡。探头图层关着时不画。
        internal const int GizmoX = 0, GizmoY = 1, GizmoXY = 2;
        const double GizmoLen = 78;
        double[] gizmoAt;
        int gizmoHot = -1;
        bool gizmoDragging;
        readonly WC.Canvas gizmoCanvas = new WC.Canvas { IsHitTestVisible = false };

        /// <summary>把手放在内核坐标 o（null = 没有）；hot：悬停 / 拖着的那部分（GizmoX / GizmoY / GizmoXY，−1 = 没有）；dragging：正拖着 hot 那部分。</summary>
        internal void SetGizmo(double[] o, int hot, bool dragging)
        {
            gizmoAt = o;
            gizmoHot = hot;
            gizmoDragging = dragging;
            RedrawGizmo();
        }

        void RedrawGizmo()
        {
            if (vhost != null) vhost.Invalidate();   // VTK：WM_PAINT 里贴完那一帧接着画（VTK 没脏不重新渲染）
            else DrawGizmoWpf();
        }

        /// <summary>把手在视图里的样子（和鼠标同一套像素）：o 原点；tips[0 / 1] x / y 箭头尖（顺着视线、短到看不清时 null）；
        /// quad xy 方块四角（视线贴着上表面时 null，这时也不能按方块拖）。没有把手、探头图层关着、原点在相机后面时 false。</summary>
        internal bool GizmoShape(out W.Point o, out W.Point?[] tips, out W.Point[] quad)
        {
            o = default(W.Point);
            tips = new W.Point?[2];
            quad = null;
            if (gizmoAt == null || !shown[Probe]) return false;
            Vector3D look, right, up; double f;
            Basis(out look, out right, out up, out f);
            double[] g = gizmoAt;
            double zc = Vector3D.DotProduct(P(g[0], g[1], g[2]) - cam.Position, look);
            W.Point? oo = ToScreen(g[0], g[1], g[2]);
            if (zc < 1e-6 || oo == null) return false;
            o = oo.Value;
            double w = Px(GizmoLen) * zc / f;   // 原点处屏幕上 GizmoLen 像素合多少 mm
            for (int a = 0; a < 2; a++)
            {
                W.Point? t = ToScreen(g[0] + (a == 0 ? w : 0), g[1] + (a == 1 ? w : 0), g[2]);
                if (t != null && (t.Value - o).Length > Px(18)) tips[a] = t;
            }
            if (Math.Abs(look.Y) < 0.15) return true;   // 视线和上表面夹角不到 ~9°：方块压成一条线
            double[][] uv = { new[] { 0.14, 0.14 }, new[] { 0.46, 0.14 }, new[] { 0.46, 0.46 }, new[] { 0.14, 0.46 } };
            var q = uv.Select(c => ToScreen(g[0] + c[0] * w, g[1] + c[1] * w, g[2])).ToArray();
            if (q.All(c => c != null)) quad = q.Select(c => c.Value).ToArray();
            return true;
        }

        /// <summary>p 落在把手哪一部分：原点小圆、方块里 = GizmoXY（先判），离箭头 7 像素内 = GizmoX / GizmoY，都不在 = −1。</summary>
        internal int GizmoHit(W.Point p)
        {
            W.Point o; W.Point?[] tips; W.Point[] quad;
            if (!GizmoShape(out o, out tips, out quad)) return -1;
            if (quad != null && ((p - o).Length <= Px(7) || Inside(p, quad))) return GizmoXY;   // 方块在两根箭头之间，箭头的杆不穿过它
            int best = -1;
            double near = Px(7);
            for (int a = 0; a < 2; a++)
            {
                if (tips[a] == null) continue;
                double d = SegDist(p, o + (tips[a].Value - o) * 0.15, tips[a].Value);   // 原点附近留给小圆
                if (d < near) { near = d; best = a; }
            }
            return best;
        }

        static double SegDist(W.Point p, W.Point a, W.Point b)
        {
            W.Vector v = b - a;
            double l = v.LengthSquared, u = l < 1e-9 ? 0 : Math.Max(0, Math.Min(1, W.Vector.Multiply(p - a, v) / l));
            return (a + u * v - p).Length;
        }

        static bool Inside(W.Point p, W.Point[] poly)   // 凸多边形
        {
            int pos = 0, neg = 0;
            for (int i = 0; i < poly.Length; i++)
            {
                double c = W.Vector.CrossProduct(poly[(i + 1) % poly.Length] - poly[i], p - poly[i]);
                if (c > 0) pos++; else if (c < 0) neg++;
            }
            return pos == 0 || neg == 0;
        }

        /// <summary>把手的一笔：两个点是线（圆头），多个点是填充多边形 + 描边；颜色 alpha 0 = 不画那部分。WPF、VTK 两种画法共用。</summary>
        struct Ink { public W.Point[] Pts; public Color Fill, Line; public double Width; }

        static Color Alpha(Color c, double a) { return Color.FromArgb((byte)Math.Round(255 * Math.Max(0, Math.Min(1, a))), c.R, c.G, c.B); }

        List<Ink> GizmoInk()
        {
            var ink = new List<Ink>();
            W.Point o; W.Point?[] tips; W.Point[] quad;
            if (!GizmoShape(out o, out tips, out quad)) return ink;
            Color mark = Color.FromRgb(Theme.Mark.R, Theme.Mark.G, Theme.Mark.B), white = Colors.White;
            Func<int, double> fade = part => gizmoDragging && gizmoHot != part ? 0.3 : 1;
            if (quad != null)
            {
                bool on = gizmoHot == GizmoXY;
                Color c = on ? mark : AxisColors[2];
                ink.Add(new Ink { Pts = quad, Fill = Alpha(c, (on ? 0.5 : 0.32) * fade(GizmoXY)), Line = Alpha(c, 0.95 * fade(GizmoXY)), Width = Px(1.4) });
            }
            for (int a = 0; a < 2; a++)
            {
                if (tips[a] == null) continue;
                W.Point t = tips[a].Value;
                W.Vector d = t - o;
                double len = d.Length, k = fade(a), hl = Math.Min(Px(14), 0.4 * len), hw = Px(5.5);
                d /= len;
                var n = new W.Vector(-d.Y, d.X);
                W.Point s = o + d * Px(7), b = t - d * hl;
                Color c = gizmoHot == a ? mark : AxisColors[a];
                ink.Add(new Ink { Pts = new[] { s, b }, Line = Alpha(white, 0.8 * k), Width = Px(5) });   // 白边：灰钢板、深色剖面上都看得清
                ink.Add(new Ink { Pts = new[] { s, b }, Line = Alpha(c, k), Width = Px(gizmoHot == a ? 3.2 : 2.6) });
                ink.Add(new Ink { Pts = new[] { t, b + n * hw, b - n * hw }, Fill = Alpha(c, k), Line = Alpha(white, 0.8 * k), Width = Px(1) });
            }
            var ring = Enumerable.Range(0, 20).Select(i => o + new W.Vector(Math.Cos(i * Math.PI / 10), Math.Sin(i * Math.PI / 10)) * Px(4.5)).ToArray();
            ink.Add(new Ink { Pts = ring, Fill = Alpha(white, 0.95 * fade(GizmoXY)), Line = Alpha(gizmoHot == GizmoXY ? mark : Color.FromRgb(0x42, 0x42, 0x48), fade(GizmoXY)), Width = Px(1.5) });
            return ink;
        }

        void DrawGizmoWpf()
        {
            gizmoCanvas.Children.Clear();
            foreach (Ink k in GizmoInk())
            {
                var pts = new PointCollection(k.Pts);
                Brush line = k.Line.A > 0 ? new SolidColorBrush(k.Line) : null, fill = k.Fill.A > 0 ? new SolidColorBrush(k.Fill) : null;
                if (k.Pts.Length == 2) gizmoCanvas.Children.Add(new WS.Polyline { Points = pts, Stroke = line, StrokeThickness = k.Width, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                else gizmoCanvas.Children.Add(new WS.Polygon { Points = pts, Fill = fill, Stroke = line, StrokeThickness = k.Width, StrokeLineJoin = PenLineJoin.Round });
            }
        }

        void PaintGizmo(System.Drawing.Graphics g)
        {
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Func<Color, System.Drawing.Color> gdi = c => System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
            foreach (Ink k in GizmoInk())
            {
                var pts = k.Pts.Select(p => new System.Drawing.PointF((float)p.X, (float)p.Y)).ToArray();
                if (k.Fill.A > 0) using (var b = new System.Drawing.SolidBrush(gdi(k.Fill))) g.FillPolygon(b, pts);
                if (k.Line.A == 0) continue;
                using (var pen = new System.Drawing.Pen(gdi(k.Line), (float)k.Width) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round, LineJoin = System.Drawing.Drawing2D.LineJoin.Round })
                    if (pts.Length == 2) g.DrawLine(pen, pts[0], pts[1]); else g.DrawPolygon(pen, pts);
            }
        }

        /// <summary>现在用的渲染（测试、日志用）：「VTK：显卡 | OpenGL 版本」或「WPF」。</summary>
        public string Backend { get { return vtk != null ? "VTK：" + vtk.Renderer : "WPF"; } }

        /// <summary>VTK 画了几帧；OpenGL 子窗口藏着没有（测试用）。</summary>
        internal int Renders { get { return vtk != null ? vtk.Renders : 0; } }
        internal bool GlHidden { get { return vtk != null && vtk.GlHidden; } }
        /// <summary>测试用：贴 VTK 画面的三维面板；面板、VTK 窗口、最近一帧画的大小（改完布局三者该一样）。没有 VTK 时 null。</summary>
        internal System.Windows.Forms.Control VtkHostControl { get { return vtk != null ? vhost : null; } }
        internal System.Drawing.Size[] VtkSizes { get { return vtk != null ? new[] { vhost.ClientSize, vtk.WindowSize, vtk.RenderedSize } : null; } }

        protected override void Dispose(bool disposing)
        {
            if (disposing && vtk != null) { vtk.Dispose(); vtk = null; }
            base.Dispose(disposing);
        }

        protected override System.Windows.Forms.CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x02000000;   // WS_CLIPCHILDREN：不把白底刷到 VTK / WPF 子窗口上
                return cp;
            }
        }

        /// <summary>三维面板：能拿焦点（滚轮）；有 VTK 时 WM_PAINT 里贴 VTK 读回的那一帧（贴满，不擦背景）；圆角用 SetWindowRgn(..., false) 不触发重绘闪白。</summary>
        sealed class VtkHost : System.Windows.Forms.Panel
        {
            [DllImport("gdi32")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
            [DllImport("gdi32")] static extern bool DeleteObject(IntPtr h);
            [DllImport("user32")] static extern int SetWindowRgn(IntPtr hwnd, IntPtr rgn, bool redraw);
            public VtkView View;
            public Action<System.Drawing.Graphics> Overlay;   // 贴完 VTK 那一帧接着画的（探头的移动把手）
            System.Drawing.Size rounded;

            public VtkHost() { SetStyle(System.Windows.Forms.ControlStyles.Selectable, true); TabStop = false; }

            protected override System.Windows.Forms.CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.Style |= 0x02000000; return cp; }   // WS_CLIPCHILDREN
            }

            public void ApplyRound()
            {
                var sz = ClientSize;
                if (!IsHandleCreated || sz.Width < 2 || sz.Height < 2 || sz == rounded) return;
                rounded = sz;
                int d = 2 * Theme.PanelRadius;
                IntPtr rgn = CreateRoundRectRgn(0, 0, sz.Width + 1, sz.Height + 1, d, d);
                if (rgn != IntPtr.Zero && SetWindowRgn(Handle, rgn, false) == 0) DeleteObject(rgn);
            }

            protected override void OnPaintBackground(System.Windows.Forms.PaintEventArgs e) { if (View == null) base.OnPaintBackground(e); }
            protected override void OnPaint(System.Windows.Forms.PaintEventArgs e)
            {
                if (View == null) { base.OnPaint(e); return; }
                View.Paint(e.Graphics);
                if (Overlay != null) Overlay(e.Graphics);
            }
        }

        /// <summary>只截程序自己的窗口（不抓屏幕，用户在用电脑时也不会截到别的窗口）：WinForms 部分 DrawToBitmap，
        /// 三维部分 DrawToBitmap 画不出来，用 WPF 的 RenderTargetBitmap 单独渲染再贴上去。测试截图用。</summary>
        public static void SaveWindow(System.Windows.Forms.Form f, string path)
        {
            using (var bmp = new System.Drawing.Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, f.Width, f.Height));
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                    foreach (Scene3D s in All(f))
                    {
                        if (!s.Visible || s.Width < 2 || s.Height < 2) continue;
                        System.Drawing.Point at = s.PointToScreen(System.Drawing.Point.Empty);
                        using (var shot = s.Snapshot()) g.DrawImage(shot, at.X - f.Left, at.Y - f.Top, s.Width, s.Height);
                    }
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        static System.Collections.Generic.IEnumerable<Scene3D> All(System.Windows.Forms.Control c)
        {
            foreach (System.Windows.Forms.Control k in c.Controls)
            {
                var s = k as Scene3D;
                if (s != null) yield return s;
                foreach (Scene3D x in All(k)) yield return x;
            }
        }

        internal System.Drawing.Bitmap Snapshot()
        {
            if (vtk != null)
            {
                System.Drawing.Bitmap b = vtk.Snapshot(vhost.ClientSize.Width, vhost.ClientSize.Height);
                using (var g = System.Drawing.Graphics.FromImage(b)) PaintGizmo(g);
                return b;
            }
            if (root == null) return new System.Drawing.Bitmap(Math.Max(1, Width), Math.Max(1, Height));
            var host = root;
            var rtb = new RenderTargetBitmap(Math.Max(1, Width), Math.Max(1, Height), 96 * Width / Math.Max(1, host.ActualWidth), 96 * Height / Math.Max(1, host.ActualHeight), PixelFormats.Pbgra32);
            rtb.Render(host);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            var ms = new System.IO.MemoryStream();
            enc.Save(ms);
            ms.Position = 0;
            return new System.Drawing.Bitmap(ms);
        }

        /// <summary>画面变了：先显示显卡渲染的（流畅），停下来以后再换成超采样的。</summary>
        void Dirty()
        {
            if (vhost != null) { if (vtk != null) vtk.Render(); return; }   // VTK 自己抗锯齿，不用补超采样帧
            still.Visibility = W.Visibility.Hidden;
            idle.Stop();
            if (!hold) idle.Start();
        }

        /// <summary>拖光标期间设成 true：只用显卡渲染的画面，不排超采样那一帧（它在界面线程上要几十到一两百毫秒，会把 A 扫卡住）；放开再补。</summary>
        public bool Hold { get { return hold; } set { if (hold == value) return; hold = value; if (!hold) Dirty(); } }
        bool hold;

        // ponytail: 软件渲染，3 倍超采样一帧几十到一两百毫秒（锻件、大网格最慢），只在停下来以后渲一次；视口很大时降到 2 倍
        void RenderStill()
        {
            double w = view.ActualWidth, h = view.ActualHeight;
            if (w < 2 || h < 2) return;
            var src = W.PresentationSource.FromVisual(view);
            double dpi = src != null && src.CompositionTarget != null ? src.CompositionTarget.TransformToDevice.M11 : 1;
            int ss = w * h * dpi * dpi * 9 <= 3e6 ? 3 : 2;
            double k = dpi * ss;
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(w * k), (int)Math.Ceiling(h * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();   // 先铺底色：视口本身是透明的，不铺的话底下锯齿的那层会透上来
            using (DrawingContext dc = bg.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(back), null, new W.Rect(0, 0, w, h));
            rtb.Render(bg);
            rtb.Render(view);
            rtb.Freeze();
            still.Source = rtb;
            still.Visibility = W.Visibility.Visible;
        }

        /// <summary>按包围盒（内核坐标）定观察中心和距离，作为「复位」的位置。</summary>
        public void Frame(double x0, double x1, double y0, double y1, double z0, double z1)
        {
            homeTarget = P((x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2);
            homeSize = Math.Max(x1 - x0, Math.Max(y1 - y0, z1 - z0));
            Home();
        }

        double homeSize = 100;

        /// <summary>复位：距离按视口宽高比算（WPF 的视场角是水平的，视口又宽又矮时竖直方向放不下）。窗口显示出来、大小定了以后再调一次。</summary>
        public void Home() { Fit(); View(-30, 16); }

        /// <summary>按现在的视口大小重新定观察中心和距离，视角不变（视口大小变了以后用）。</summary>
        public void Fit()
        {
            double tanH = Math.Tan(cam.FieldOfView / 2 * Math.PI / 180), aspect = Height > 10 ? Width / (double)Height : 1.6;
            target = homeTarget;
            dist = 0.62 * homeSize / Math.Min(tanH, tanH / aspect);
            UpdateCamera();
        }

        /// <summary>预设视角：az = 0 从 +y 往回看（正视，就是扫查平面），el = 90 俯视。</summary>
        public void View(double azimuth, double elevation) { az = azimuth; el = elevation; UpdateCamera(); }

        void UpdateCamera()
        {
            double a = az * Math.PI / 180, e = el * Math.PI / 180;
            var dir = new Vector3D(Math.Cos(e) * Math.Sin(a), Math.Sin(e), Math.Cos(e) * Math.Cos(a));
            cam.Position = target + dir * dist;
            cam.LookDirection = -dir * dist;
            cam.UpDirection = Math.Abs(el) > 88.9 ? new Vector3D(-Math.Sin(a), 0, -Math.Cos(a)) : new Vector3D(0, 1, 0);
            headlight.Direction = -dir;
            if (vhost != null) { if (vtk != null) { vtk.Camera(cam.Position, target, cam.UpDirection, cam.FieldOfView); vtk.Render(); } return; }
            DrawAxes();
            DrawGizmoWpf();
            Dirty();
        }

        /// <summary>重画左下角的坐标轴：三个轴投影到屏幕上（相机的右、上方向），朝屏幕里的先画（被朝外的压住）。</summary>
        void DrawAxes()
        {
            Vector3D look = cam.LookDirection, right = Vector3D.CrossProduct(look, cam.UpDirection), up;
            right.Normalize();
            up = Vector3D.CrossProduct(right, look);
            up.Normalize();
            look.Normalize();
            axes.Children.Clear();
            double c = axes.Width / 2, len = 30;
            foreach (int i in Enumerable.Range(0, 3).OrderByDescending(k => Vector3D.DotProduct(AxisDirs[k], look)))
            {
                double sx = Vector3D.DotProduct(AxisDirs[i], right), sy = -Vector3D.DotProduct(AxisDirs[i], up), n = Math.Sqrt(sx * sx + sy * sy);
                var brush = new SolidColorBrush(AxisColors[i]);
                brush.Freeze();
                double ex = c + sx * len, ey = c + sy * len;
                axes.Children.Add(new WS.Line { X1 = c, Y1 = c, X2 = ex, Y2 = ey, Stroke = brush, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round });
                if (n > 0.15)   // 箭头：沿轴方向的小三角（轴几乎正对屏幕时不画）
                {
                    double ux = sx / n, uy = sy / n, h = 7, w = 3.5;
                    axes.Children.Add(new WS.Polygon { Fill = brush, Points = new PointCollection { new W.Point(ex + ux * 3, ey + uy * 3), new W.Point(ex - ux * h - uy * w, ey - uy * h + ux * w), new W.Point(ex - ux * h + uy * w, ey - uy * h - ux * w) } });
                }
                var label = new WC.TextBlock { Text = AxisNames[i], Foreground = brush, FontSize = 12, FontWeight = W.FontWeights.SemiBold };
                double lx = c + sx * (len + 11), ly = c + sy * (len + 11);
                WC.Canvas.SetLeft(label, lx - 4);
                WC.Canvas.SetTop(label, ly - 8);
                axes.Children.Add(label);
            }
            axes.Children.Add(new WS.Ellipse { Width = 5, Height = 5, Fill = Brushes.DimGray, Margin = new W.Thickness(c - 2.5, c - 2.5, 0, 0) });
        }

        public void SetLayer(int layer, Model3D content)
        {
            contents[layer] = content;
            if (vhost != null) { if (vtk != null) { vtk.SetLayer(layer, content); vtk.Render(); } return; }   // VTK 窗口还没建好时先记着，建好再一起交过去
            layers[layer].Content = shown[layer] ? content : null;
            Dirty();
        }

        /// <summary>某一层现在的模型（测试看三维里画了什么）。</summary>
        internal Model3D Content(int layer) { return contents[layer]; }

        public void ShowLayer(int layer, bool show)
        {
            shown[layer] = show;
            if (layer == Probe) RedrawGizmo();
            if (vhost != null) { if (vtk != null) { vtk.Show(layer, show); vtk.Render(); } return; }
            layers[layer].Content = show ? contents[layer] : null;
            Dirty();
        }

        // ---- 建模型的小工具（全部用内核坐标） ----

        public static Point3D P(double x, double y, double z) { return new Point3D(x, -z, y); }

        public static Material Solid(System.Drawing.Color c, double opacity = 1)
        {
            var m = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb((byte)Math.Round(opacity * 255), c.R, c.G, c.B)));
            m.Freeze();
            return m;
        }

        /// <summary>长方体网格（每个面单独 4 个顶点，面是平的）。</summary>
        public static MeshGeometry3D Box(double x0, double x1, double y0, double y1, double z0, double z1, MeshGeometry3D into = null)
        {
            var m = into ?? new MeshGeometry3D();
            // 换到 WPF 坐标：X = x，Y = −z，Z = y；每个面的 4 个点从外面看是逆时针
            double X0 = x0, X1 = x1, Y0 = -z1, Y1 = -z0, Z0 = y0, Z1 = y1;
            Quad(m, X1, Y0, Z1, X1, Y0, Z0, X1, Y1, Z0, X1, Y1, Z1);   // +X
            Quad(m, X0, Y0, Z0, X0, Y0, Z1, X0, Y1, Z1, X0, Y1, Z0);   // −X
            Quad(m, X0, Y1, Z1, X1, Y1, Z1, X1, Y1, Z0, X0, Y1, Z0);   // +Y（上）
            Quad(m, X0, Y0, Z0, X1, Y0, Z0, X1, Y0, Z1, X0, Y0, Z1);   // −Y
            Quad(m, X0, Y0, Z1, X1, Y0, Z1, X1, Y1, Z1, X0, Y1, Z1);   // +Z
            Quad(m, X1, Y0, Z0, X0, Y0, Z0, X0, Y1, Z0, X1, Y1, Z0);   // −Z
            return m;
        }

        static void Quad(MeshGeometry3D m, params double[] c)
        {
            int n = m.Positions.Count;
            for (int i = 0; i < 12; i += 3) m.Positions.Add(new Point3D(c[i], c[i + 1], c[i + 2]));
            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) m.TriangleIndices.Add(n + i);
        }

        /// <summary>壁面：截面里的一条线段 (x0,z0)–(x1,z1) 沿 y 从 y0 拉到 y1（试块轮廓、圆角分层都这么画；模型要两面都画）。</summary>
        public static void Wall(double x0, double z0, double x1, double z1, double y0, double y1, MeshGeometry3D m)
        {
            int n = m.Positions.Count;
            m.Positions.Add(P(x0, y0, z0)); m.Positions.Add(P(x1, y0, z1)); m.Positions.Add(P(x1, y1, z1)); m.Positions.Add(P(x0, y1, z0));
            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) m.TriangleIndices.Add(n + i);
        }

        /// <summary>竖直的壁面：板面里的一条线段 (x0,y0)–(x1,y1) 从 z0 到 z1（棱柱、平板的竖直侧面）。</summary>
        public static void VWall(double x0, double y0, double x1, double y1, double z0, double z1, MeshGeometry3D m)
        {
            int n = m.Positions.Count;
            m.Positions.Add(P(x0, y0, z0)); m.Positions.Add(P(x1, y1, z0)); m.Positions.Add(P(x1, y1, z1)); m.Positions.Add(P(x0, y0, z1));
            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) m.TriangleIndices.Add(n + i);
        }

        /// <summary>任意方向的细棱：内核坐标两点之间截面 2r × 2r 的长条（四个侧面；模型要两面都画）。</summary>
        // Bar 画的线（试块边线、声束中线、声场计算框）：WPF 下就是这些细方条；VTK 下按端点画成固定像素宽的真线，
        // 端点（WPF 坐标）按网格记在这里给 VtkView 用。一块网格全是 Bar 画的才当线（LineEnds）
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshGeometry3D, List<Point3D>> barEnds = new System.Runtime.CompilerServices.ConditionalWeakTable<MeshGeometry3D, List<Point3D>>();

        /// <summary>m 全部由 Bar 画成时返回各段端点（两两一段），否则 null。</summary>
        public static List<Point3D> LineEnds(MeshGeometry3D m)
        {
            List<Point3D> ends;
            return barEnds.TryGetValue(m, out ends) && ends.Count / 2 * 16 == m.Positions.Count ? ends : null;
        }

        public static void Bar(double xa, double ya, double za, double xb, double yb, double zb, double r, MeshGeometry3D m)
        {
            Point3D a = P(xa, ya, za), b = P(xb, yb, zb);
            Vector3D d = b - a;
            if (d.Length < 1e-9) return;
            var ends = barEnds.GetValue(m, k => new List<Point3D>());
            ends.Add(a); ends.Add(b);
            d.Normalize();
            Vector3D u = Vector3D.CrossProduct(d, Math.Abs(d.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0));
            u.Normalize();
            Vector3D v = Vector3D.CrossProduct(d, u);
            u *= r; v *= r;
            Point3D[] A = { a + u + v, a - u + v, a - u - v, a + u - v }, B = { b + u + v, b - u + v, b - u - v, b + u - v };
            for (int k = 0; k < 4; k++)
            {
                int n = m.Positions.Count, k2 = (k + 1) % 4;
                m.Positions.Add(A[k]); m.Positions.Add(A[k2]); m.Positions.Add(B[k2]); m.Positions.Add(B[k]);
                foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) m.TriangleIndices.Add(n + i);
            }
        }

        /// <summary>截面多边形（闭合折线 x0,z0,x1,z1,…，内核坐标）在 y 处的端盖：去掉重点和共线点后耳切法三角化（凹多边形也行，不支持带洞）。</summary>
        public static void Cap(double[] poly, double y, MeshGeometry3D m)
        {
            var pts = new List<W.Point>();
            for (int i = 0; i + 1 < poly.Length; i += 2)
            {
                var p = new W.Point(poly[i], poly[i + 1]);
                if (pts.Count == 0 || (pts[pts.Count - 1] - p).Length > 1e-9) pts.Add(p);
            }
            if (pts.Count > 1 && (pts[0] - pts[pts.Count - 1]).Length < 1e-9) pts.RemoveAt(pts.Count - 1);
            Func<W.Point, W.Point, W.Point, double> cross = (a, b, c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            for (bool again = true; again && pts.Count > 3;)
            {
                again = false;
                for (int i = 0; i < pts.Count && pts.Count > 3; i++)
                    if (Math.Abs(cross(pts[(i + pts.Count - 1) % pts.Count], pts[i], pts[(i + 1) % pts.Count])) < 1e-9) { pts.RemoveAt(i); again = true; i--; }
            }
            double area = 0;
            for (int i = 0; i < pts.Count; i++) { W.Point a = pts[i], b = pts[(i + 1) % pts.Count]; area += a.X * b.Y - b.X * a.Y; }
            if (area < 0) pts.Reverse();   // 统一成逆时针（x 右、z 下的坐标里）
            int n0 = m.Positions.Count;
            foreach (W.Point p in pts) m.Positions.Add(P(p.X, y, p.Y));
            var idx = Enumerable.Range(0, pts.Count).ToList();
            while (idx.Count > 3)
            {
                bool clipped = false;
                for (int i = 0; i < idx.Count && !clipped; i++)
                {
                    int a = idx[(i + idx.Count - 1) % idx.Count], b = idx[i], c = idx[(i + 1) % idx.Count];
                    if (cross(pts[a], pts[b], pts[c]) <= 1e-12) continue;   // 凹角不是耳朵
                    bool inside = idx.Any(j => j != a && j != b && j != c && cross(pts[a], pts[b], pts[j]) >= 0 && cross(pts[b], pts[c], pts[j]) >= 0 && cross(pts[c], pts[a], pts[j]) >= 0);
                    if (inside) continue;
                    m.TriangleIndices.Add(n0 + a); m.TriangleIndices.Add(n0 + b); m.TriangleIndices.Add(n0 + c);
                    idx.RemoveAt(i);
                    clipped = true;
                }
                if (!clipped) return;   // 自交之类的坏多边形：剩下的不补了
            }
            if (idx.Count == 3) foreach (int j in idx) m.TriangleIndices.Add(n0 + j);
        }

        /// <summary>棱柱：截面多边形（闭合折线 x0,z0,…，内核坐标）沿 y 从 y0 拉到 y1，侧面 + 两头端盖（模型要两面都画）。</summary>
        public static void Prism(double[] poly, double y0, double y1, MeshGeometry3D m)
        {
            int n = poly.Length / 2;
            for (int i = 0; i < n; i++) { int j = (i + 1) % n; Wall(poly[2 * i], poly[2 * i + 1], poly[2 * j], poly[2 * j + 1], y0, y1, m); }
            Cap(poly, y0, m);
            Cap(poly, y1, m);
        }

        /// <summary>竖直柱体：板面里的凸多边形（x0,y0,x1,y1,…，内核坐标）从 z0 拉到 z1，侧面 + 上下端盖（扇形三角化，只支持凸多边形；圆柱锻件用）。</summary>
        public static void Slab(double[] poly, double z0, double z1, MeshGeometry3D m)
        {
            int n = poly.Length / 2;
            for (int i = 0; i < n; i++) { int j = (i + 1) % n; VWall(poly[2 * i], poly[2 * i + 1], poly[2 * j], poly[2 * j + 1], z0, z1, m); }
            foreach (double z in new[] { z0, z1 })
            {
                int b = m.Positions.Count;
                for (int i = 0; i < n; i++) m.Positions.Add(P(poly[2 * i], poly[2 * i + 1], z));
                for (int i = 1; i + 1 < n; i++) { m.TriangleIndices.Add(b); m.TriangleIndices.Add(b + i); m.TriangleIndices.Add(b + i + 1); }
            }
        }

        /// <summary>圆盘（平底孔的反射面）：圆心 (x, y, z)，盘面含 y 轴和截面里的方向 (cos a, sin a)（a 弧度，z 向下为正），半径 r。</summary>
        public static MeshGeometry3D Disc(double x, double y, double z, double r, double a)
        {
            var m = new MeshGeometry3D();
            m.Positions.Add(P(x, y, z));
            for (int k = 0; k <= 32; k++)
            {
                double t = k * Math.PI / 16, u = r * Math.Cos(t);
                m.Positions.Add(P(x + u * Math.Cos(a), y + r * Math.Sin(t), z + u * Math.Sin(a)));
            }
            for (int k = 1; k <= 32; k++) { m.TriangleIndices.Add(0); m.TriangleIndices.Add(k); m.TriangleIndices.Add(k + 1); }
            return m;
        }

        /// <summary>小球（经纬网格）。</summary>
        public static MeshGeometry3D Sphere(double x, double y, double z, double r)
        {
            var m = new MeshGeometry3D();
            const int nLat = 10, nLon = 16;
            Point3D c = P(x, y, z);
            for (int i = 0; i <= nLat; i++)
                for (int j = 0; j <= nLon; j++)
                {
                    double th = Math.PI * i / nLat, ph = 2 * Math.PI * j / nLon;
                    var n = new Vector3D(Math.Sin(th) * Math.Cos(ph), Math.Cos(th), Math.Sin(th) * Math.Sin(ph));
                    m.Positions.Add(c + n * r);
                    m.Normals.Add(n);
                }
            for (int i = 0; i < nLat; i++)
                for (int j = 0; j < nLon; j++)
                {
                    int a = i * (nLon + 1) + j, b = a + nLon + 1;
                    foreach (int k in new[] { a, a + 1, b, a + 1, b + 1, b }) m.TriangleIndices.Add(k);
                }
            return m;
        }

        /// <summary>竖直的贴图剖面：在 y = yp 平面里，x ∈ [x0, x1]，z ∈ [zTop, zBottom]；贴图左上角对 (x0, zTop)，两面都画。</summary>
        /// <summary>竖直平面 y = yp 上的贴图剖面；shear：每往下 1 mm 横移多少（偏转角的 tanθ，剖面沿声束斜过去）。
        /// v0 ~ v1：只贴图像这一段高度（0 = 上沿、1 = 下沿），在物理表面处裁掉向外扩出去的半个像素用。</summary>
        public static GeometryModel3D Section(double x0, double x1, double yp, double zTop, double zBottom, BitmapSource image, double shear = 0, double v0 = 0, double v1 = 1)
        {
            var m = new MeshGeometry3D();
            double dx = (zBottom - zTop) * shear;
            m.Positions.Add(P(x0 + dx, yp, zBottom)); m.Positions.Add(P(x1 + dx, yp, zBottom)); m.Positions.Add(P(x1, yp, zTop)); m.Positions.Add(P(x0, yp, zTop));
            m.TextureCoordinates.Add(new W.Point(0, v1)); m.TextureCoordinates.Add(new W.Point(1, v1)); m.TextureCoordinates.Add(new W.Point(1, v0)); m.TextureCoordinates.Add(new W.Point(0, v0));
            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) m.TriangleIndices.Add(i);
            m.Freeze();
            // Absolute：WPF 默认把贴图撑满纹理坐标的外框，v0 / v1 就不起作用了；整张 0 ~ 1 时两种一样
            var brush = new ImageBrush(image) { Stretch = Stretch.Fill, ViewportUnits = BrushMappingMode.Absolute, Viewport = new W.Rect(0, 0, 1, 1) };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.Linear);
            brush.Freeze();
            var mat = new DiffuseMaterial(brush);
            mat.Freeze();
            return new GeometryModel3D(m, mat) { BackMaterial = mat };
        }

        static readonly int[,] Stops = { { 20, 40, 200 }, { 0, 150, 255 }, { 0, 200, 110 }, { 255, 215, 0 }, { 230, 30, 20 } };

        static int Channel(int i, int c, double f) { return (int)Math.Round(Stops[i, c] + (Stops[i + 1, c] - Stops[i, c]) * f); }

        /// <summary>色表：v ∈ [0, 1] → 蓝 → 青 → 绿 → 黄 → 红。逐像素调用，不分配。</summary>
        public static System.Drawing.Color Palette(double v)
        {
            v = Math.Max(0, Math.Min(1, v)) * 4;
            int i = Math.Min(3, (int)v);
            double f = v - i;
            return System.Drawing.Color.FromArgb(Channel(i, 0, f), Channel(i, 1, f), Channel(i, 2, f));
        }

        /// <summary>结果剖面的贴图：每列一个序列，每行一个采样点（i0..i1）；幅值按 dB 映射到 [lowDb, highDb]，低于 lowDb 透明。
        /// stale：参数改过、结果过期了，画成半透明的灰。</summary>
        public static BitmapSource Image(float[][] data, int i0, int i1, double max, double lowDb, double highDb, bool stale)
        {
            int w = data.Length, h = Math.Max(1, i1 - i0);
            var px = new byte[w * h * 4];
            for (int s = 0; s < w; s++)
                for (int r = 0; r < h; r++)
                {
                    double a = Math.Abs(data[s][i0 + r]) / max, db = a > 0 ? 20 * Math.Log10(a) : -999, v = (db - lowDb) / (highDb - lowDb);
                    if (v <= 0) continue;   // 透明
                    System.Drawing.Color c = Palette(v);
                    double alpha = Math.Min(1, v / 0.15) * (stale ? 0.35 : 0.92);
                    if (stale) { int g = (c.R * 3 + c.G * 6 + c.B) / 10; c = System.Drawing.Color.FromArgb(g, g, g); }
                    int o = (r * w + s) * 4;   // Pbgra32：颜色要预乘 alpha
                    px[o] = (byte)(c.B * alpha); px[o + 1] = (byte)(c.G * alpha); px[o + 2] = (byte)(c.R * alpha); px[o + 3] = (byte)(255 * alpha);
                }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4);
            bmp.Freeze();
            return bmp;
        }

        // 默认两面都画：Prism / Wall / Bar 拼出来的面朝向不统一，只画正面会剔掉一半（阵元曾因此只剩细线、底面和楔块顶面打架）
        public static GeometryModel3D Model(MeshGeometry3D mesh, Material mat, bool twoSided = true)
        {
            mesh.Freeze();
            var g = new GeometryModel3D(mesh, mat);
            if (twoSided) g.BackMaterial = mat;
            g.Freeze();
            return g;
        }
    }
}
