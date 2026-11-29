// 工作台的三维场景（结果区的副视图，外壳见 WeldForm.cs）：工件（焊缝两块板 + 坡口面 / 平板 / 锻件圆柱，剖切时只留探头截面后面那半块）、
// 楔块和阵元、主声线、聚焦点、缺陷、当前扫查截面框，以及截面成像贴图；探头的移动把手（建模软件那种：x / y 箭头 + xy 方块，画在最上面）。
// 洋红高亮只标局部：选中的那条缺陷、自定义的成像范围（选中「工件」「探头」节点本身不标）；输入框有焦点时换成那个框管的东西（工件外形、坡口、楔块、聚焦声线…），离开后回到节点的。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Media.Media3D;

namespace UndtSim
{
    partial class WeldForm
    {
        internal int hot = -1;                // 正在洋红标出的东西（Hot* 之一；HotFlaw + 缺陷下标）；−1 = 不标
        int fieldHot = -1, hotCount;          // 有焦点的输入框标的（−1：没有）；Enter 计数，Leave 后等下一个框先换过去
        internal const int HotPlate = 0, HotGroove = 1, HotProbe = 2, HotPos = 3, HotFocus = 4, HotArea = 5, HotFlaw = 100;
        static readonly Color SteelColor = Color.FromArgb(0xB4, 0xBE, 0xCA), EdgeColor = Color.FromArgb(0x5A, 0x6E, 0x82),
            WedgeColor = Color.FromArgb(0xD8, 0xC8, 0x9A), WedgeEdge = Color.FromArgb(0xA0, 0x8C, 0x5A), FlawColor = Color.FromArgb(0xE8, 0x5D, 0x04);

        /// <summary>三维、截面里洋红标出 tag 管的东西（HotPlate … / HotFlaw + 缺陷序号；−1 = 不标）。</summary>
        internal void Hot(int tag)
        {
            if (tag == hot) return;
            hot = tag;
            view.HotFlaw = tag >= HotFlaw ? tag - HotFlaw : -1;
            view.HotSurface = tag == HotPlate;
            view.HotGroove = tag == HotGroove;
            view.HotWedge = tag == HotProbe || tag == HotPos;
            view.HotRay = tag == HotFocus;
            view.HotArea = tag == HotArea;
            view.Invalidate();
            BuildScene();
        }

        // 输入框拿到焦点：标它管的东西
        void FieldEnter(int tag) { hotCount++; fieldHot = tag; Hot(tag); }

        // 失去焦点：等下一个框的 Enter 先换过去（框之间跳，三维不闪）；没有框接着拿到焦点才回到选中节点的高亮；焦点到了三维视图（转过去看标记）先留着
        void FieldLeave()
        {
            int n = hotCount;
            if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => { if (hotCount == n && fieldHot >= 0 && !scene.ContainsFocus) { fieldHot = -1; Hot(nodeHot); } }));
        }

        // 对准探头：焊缝（T ≤ 30）就是原来的 x − 30 ~ 40、y − 45 ~ y + 15；厚件（锻件）按厚度放大
        void FrameProbe()
        {
            WeldSetup s = setup;
            double m = Math.Max(30, s.T);
            scene.Frame(s.X - m, Math.Max(40, s.X + m), s.Y - 1.5 * m, s.Y + m / 2, -s.WedgeHeight - 10, s.T + 3);
        }

        // 改聚焦、缺陷时标记在钢板里面：着色显示时钢板、楔块临时变透明（显示方式按钮不动），离开就换回来
        bool Ghost { get { return (hot == HotFocus || hot >= HotFlaw) && (look == LookShadedEdges || look == LookShaded); } }

        void BuildScene() { BuildPlate(); BuildProbe(); BuildFlaws(); }

        // ---- 探头的移动把手（建模软件那种，怎么画见 Scene3D.SetGizmo）：原点在探头正中，x 红、y 绿两根箭头 + 中间半透明的 xy 方块。
        // 按住箭头拖，探头只沿那根轴走；按住方块（或原点小圆）在上表面里随便挪。和截面里拖楔块同一条路（拖着就发，上一帧慢时先看纯单波型，松手补一帧）；
        // x 夹在焊趾 ~ 工件边，y 夹在 YMin ~ YMax。探头图层关掉时一起藏、也不能拖；按下没落在把手上照旧转视角
        internal double[] gizmoO;                        // 把手原点（内核坐标 x, y, z）：楔块（接触式是探头壳）外框的正中
        internal int gizmoHover = -1, gizmoDrag = -1;    // 悬停 / 拖着的那部分（Scene3D.GizmoX / GizmoY / GizmoXY）
        double[] gizmoAt0, gizmoXY0, gizmoP0;            // 按下时：原点（轴线、平面按它算）、探头 (x, y)、鼠标在轴上的位置（[0]）或在平面上的 (x, y)

        /// <summary>视图里的点 p 落在把手哪一部分（Scene3D.GizmoX / GizmoY / GizmoXY），都不在 −1。探头图层关着时都不算。</summary>
        internal int GizmoAt(System.Windows.Point p) { return gizmoO != null && layerBar.IsOn(1) ? scene.GizmoHit(p) : -1; }

        // 鼠标按在 a 那部分上：箭头 → 轴上的位置（一个数），方块 → 原点所在水平面上的 (x, y)；拿不稳（视线顺着轴、贴着平面）时 null
        double[] GizmoGrab(System.Windows.Point p, double[] o, int a)
        {
            if (a == Scene3D.GizmoXY) return scene.OnPlane(p, o[2]);
            double? s = scene.AlongLine(p, o[0], o[1], o[2], a == Scene3D.GizmoX ? 1 : 0, a == Scene3D.GizmoY ? 1 : 0, 0);
            return s == null ? null : new[] { s.Value };
        }

        internal bool GizmoPress(System.Windows.Point p)
        {
            int a = GizmoAt(p);
            double[] q = a < 0 ? null : GizmoGrab(p, gizmoO, a);
            if (q == null) return false;
            gizmoDrag = a;
            gizmoAt0 = (double[])gizmoO.Clone();
            gizmoXY0 = new[] { setup.X, setup.Y };
            gizmoP0 = q;
            scene.SetGizmo(gizmoO, a, true);
            return true;
        }

        internal void GizmoMove(System.Windows.Point p)
        {
            if (gizmoDrag < 0) return;
            double[] q = GizmoGrab(p, gizmoAt0, gizmoDrag);
            if (q == null) return;   // 视线几乎顺着这根轴 / 贴着上表面：这一下不动
            double x = gizmoXY0[0], y = gizmoXY0[1];
            if (gizmoDrag == Scene3D.GizmoY) y += q[0] - gizmoP0[0]; else x += q[0] - gizmoP0[0];
            if (gizmoDrag == Scene3D.GizmoXY) y += q[1] - gizmoP0[1];
            double x0 = setup.X, y0 = setup.Y, ny = Math.Max(setup.YMin, Math.Min(setup.YMax, Math.Round(y, 1)));
            setup.Y = ny;   // 先定 y：锻件的 x 范围跟着 y 处的弦长变
            double nx = setup.ClampX(Math.Round(x, 1));
            if (nx == x0 && ny == y0) return;
            setup.X = nx;
            if (nx != x0) SetBox(xBox, nx);
            if (ny != y0) SetBox(yBox, ny);
            Touch(WeldSetup.StageProbe);
            if (ny != y0) BuildScene(); else BuildProbe();   // 换了 y：截面框、剖切面跟着走
            view.Invalidate();
            MarkStale();
            Request();
        }

        internal void GizmoRelease()
        {
            int a = gizmoDrag;
            if (a < 0) return;
            gizmoDrag = -1;
            gizmoHover = a;   // 鼠标还在刚拖的那部分上，下次移动再按实际位置判
            scene.SetGizmo(gizmoO, a, false);
            if (setup.Y != gizmoXY0[1]) { Changed(); if (manual) Request(); }   // 换了截面：哪些缺陷在截面里、外推消息重判（实时时 Changed 里已经发了）
            else if (previewed) { MarkStale(); Request(); }                    // 拖动中是纯单波型预览：松手按用户设置补一帧
        }

        internal bool GizmoHover(System.Windows.Point? p)
        {
            int a = p == null ? -1 : GizmoAt(p.Value);
            if (a != gizmoHover) { gizmoHover = a; scene.SetGizmo(gizmoO, a, false); }   // 只重画把手，三维不重新渲染
            return a >= 0;
        }

        static double[] Flat(double[][] pts) { return pts.SelectMany(p => p).ToArray(); }

        /// <summary>截面折线 / 多边形（mm）在 y0 ~ y1 拉伸体的轮廓线：两头各一圈，沿 y 的棱画在每个顶点（allEdges = false：只画首尾两个）。</summary>
        static MeshGeometry3D Outline(double[][] pts, bool closed, double y0, double y1, bool allEdges = true, double r = 0.12)
        {
            var m = new MeshGeometry3D();
            int n = pts.Length;
            for (int i = 0; i < (closed ? n : n - 1); i++)
            {
                double[] a = pts[i], b = pts[(i + 1) % n];
                foreach (double y in new[] { y0, y1 }) Scene3D.Bar(a[0], y, a[1], b[0], y, b[1], r, m);
            }
            for (int i = 0; i < n; i++) if (allEdges || i == 0 || i == n - 1) Scene3D.Bar(pts[i][0], y0, pts[i][1], pts[i][0], y1, pts[i][1], r, m);
            return m;
        }

        // 工件：焊缝是坡口两侧两块（截面多边形沿 y 拉伸）、坡口面橙色半透明；平板是整块长方体；锻件是竖直圆柱。边线、当前扫查截面框（蓝；选中成像范围时洋红）。
        // 剖切：只留 y 小于探头截面的那部分（锻件切成弓形柱，切面就是截面）
        void BuildPlate()
        {
            WeldSetup s = setup;
            double T = s.T, yEnd = look == LookSection ? Math.Max(s.YMin + 1, s.Y - 0.3) : s.YMax;
            var solid = new MeshGeometry3D();
            var outlines = new List<MeshGeometry3D>();
            if (s.IsForging)
            {
                // 圆周上 y ≤ yEnd 的那段 + 弦：θ 从 π − α 到 2π + α，sin α = yEnd / R
                double R = s.R, al = Math.Asin(Math.Max(-1, Math.Min(1, yEnd / R)));
                double[][] ring = Enumerable.Range(0, 97).Select(k => { double th = Math.PI - al + (Math.PI + 2 * al) * k / 96; return new[] { R * Math.Cos(th), R * Math.Sin(th) }; }).ToArray();
                Scene3D.Slab(Flat(ring), 0, T, solid);
                var o = new MeshGeometry3D();
                foreach (double z in new[] { 0, T })
                    for (int i = 0; i < ring.Length; i++) { double[] a = ring[i], b = ring[(i + 1) % ring.Length]; Scene3D.Bar(a[0], a[1], z, b[0], b[1], z, 0.12, o); }
                if (al < Math.PI / 2 - 1e-9) foreach (double[] p in new[] { ring[0], ring[ring.Length - 1] }) Scene3D.Bar(p[0], p[1], 0, p[0], p[1], T, 0.12, o);
                outlines.Add(o);
            }
            else if (!s.IsWeld)
            {
                double W = s.BlockW / 2;
                double[][] box = { new[] { -W, 0.0 }, new[] { W, 0.0 }, new[] { W, T }, new[] { -W, T } };
                Scene3D.Prism(Flat(box), 0, yEnd, solid);
                outlines.Add(Outline(box, true, 0, yEnd));
            }
            else
            {
                double t = s.ToeX, gp = s.Gap / 2, W = WeldSetup.PlateHalf;
                double[][] left = { new[] { -W, 0.0 }, new[] { -t, 0.0 }, new[] { -gp, T - s.Land }, new[] { -gp, T }, new[] { -W, T } };
                double[][] right = { new[] { t, 0.0 }, new[] { W, 0.0 }, new[] { W, T }, new[] { gp, T }, new[] { gp, T - s.Land } };
                Scene3D.Prism(Flat(left), 0, yEnd, solid);
                Scene3D.Prism(Flat(right), 0, yEnd, solid);
                outlines.Add(Outline(left, true, 0, yEnd));
                outlines.Add(Outline(right, true, 0, yEnd));
            }
            var faces = new Model3DGroup();
            if (look != LookWire)
            {
                faces.Children.Add(Scene3D.Model(solid, Scene3D.Solid(SteelColor, look == LookXRay || Ghost ? 0.2 : 1)));
                if (s.IsWeld)
                {
                    var gm = new MeshGeometry3D();
                    double[][] gr = s.Groove();
                    for (int i = 0; i + 1 < gr.Length; i++) Scene3D.Wall(gr[i][0], gr[i][1], gr[i + 1][0], gr[i + 1][1], 0, yEnd, gm);
                    faces.Children.Add(Scene3D.Model(gm, Scene3D.Solid(Theme.Orange, 0.35)));
                }
            }
            scene.SetLayer(Scene3D.Specimen, faces);
            var edges = new Model3DGroup();
            if (look != LookShaded || hot == HotPlate || hot == HotGroove)
            {
                foreach (MeshGeometry3D o in outlines) edges.Children.Add(Scene3D.Model(o, Scene3D.Solid(hot == HotPlate ? Theme.Mark : EdgeColor)));
                if (s.IsWeld) edges.Children.Add(Scene3D.Model(Outline(s.Groove(), false, 0, yEnd), Scene3D.Solid(hot == HotGroove ? Theme.Mark : Theme.Orange)));
            }
            var frame = new MeshGeometry3D();   // 扫查截面框：探头所在的 y，成像范围的 x（夹到工件上）、上表面到底面
            double[] g = s.Area, sp = s.Span(s.Y);
            double fx0 = Math.Max(g[0], sp[0]), fx1 = Math.Min(g[1], sp[1]);
            double[][] box2 = { new[] { fx0, 0.0 }, new[] { fx1, 0.0 }, new[] { fx1, T }, new[] { fx0, T } };
            for (int i = 0; i < 4; i++) Scene3D.Bar(box2[i][0], s.Y, box2[i][1], box2[(i + 1) % 4][0], s.Y, box2[(i + 1) % 4][1], hot == HotArea ? 0.25 : 0.12, frame);
            edges.Children.Add(Scene3D.Model(frame, Scene3D.Solid(hot == HotArea ? Theme.Mark : Theme.Accent)));
            scene.SetLayer(Scene3D.Edges, edges);
        }

        // 楔块（截面多边形沿 y 拉伸）、阵元、主声线（入射点 → 底面 → 上表面，一次、二次波）、聚焦点
        void BuildProbe()
        {
            WeldSetup s = setup;
            double y = s.Y, x = s.X, ww = Math.Max(s.Length + 6, 24), T = s.T;
            double[][] wp = s.WedgeAt(x);
            var wg = new Model3DGroup();
            if (look != LookWire)
            {
                var wm = new MeshGeometry3D();
                Scene3D.Prism(Flat(wp), y - ww / 2, y + ww / 2, wm);
                wg.Children.Add(Scene3D.Model(wm, Scene3D.Solid(WedgeColor, look == LookXRay || Ghost ? 0.45 : 1)));
            }
            bool hotProbe = hot == HotProbe || hot == HotPos;
            wg.Children.Add(Scene3D.Model(Outline(wp, true, y - ww / 2, y + ww / 2), Scene3D.Solid(hotProbe ? Theme.Mark : WedgeEdge)));
            scene.SetLayer(Scene3D.Wedge, wg);
            var g = new Model3DGroup();
            var el = new MeshGeometry3D();
            double ew = Math.Max(s.Length, 10) / 2;
            foreach (double[] e in s.ElementsAt(x)) Scene3D.Bar(e[0], y - ew, e[1], e[0], y + ew, e[1], 0.22, el);
            g.Children.Add(Scene3D.Model(el, Scene3D.Solid(Theme.Accent)));
            double xe = s.ExitX(s.Angle, x), tn = Math.Tan(s.Angle * Math.PI / 180);
            var beam = new MeshGeometry3D();
            Scene3D.Bar(x, y, s.ElementsAt(x).Average(p => p[1]), xe, y, 0, 0.15, beam);   // 接触式长度 0，Bar 自己跳过
            // 一次、二次波：碰到工件侧边（锻件弦端、平板边）就停，厚件斜声线不伸出工件
            double[] sp = s.Span(y);
            double[][] path = { new[] { xe, 0.0 }, new[] { xe + T * tn, T }, new[] { xe + 2 * T * tn, 0.0 } };
            for (int i = 0; i + 1 < path.Length; i++)
            {
                double[] a = path[i], b = path[i + 1];
                double xc = Math.Max(sp[0], Math.Min(sp[1], b[0])), u = b[0] == a[0] ? 1 : (xc - a[0]) / (b[0] - a[0]);
                if (u <= 0) break;   // 入射点已经在工件外
                Scene3D.Bar(a[0], y, a[1], xc, y, a[1] + (b[1] - a[1]) * u, 0.15, beam);
                if (u < 1) break;
            }
            g.Children.Add(Scene3D.Model(beam, Scene3D.Solid(hot == HotFocus ? Theme.Mark : Theme.Orange)));
            double fz = s.Focus <= T ? s.Focus : 2 * T - Math.Min(s.Focus, 2 * T);   // 聚焦深度是展开坐标：过了底面折回去
            g.Children.Add(Scene3D.Model(Scene3D.Sphere(xe + Math.Min(s.Focus, 2 * T) * tn, y, fz, hot == HotFocus ? 1.2 : 0.8), Scene3D.Solid(hot == HotFocus ? Theme.Mark : Theme.Red)));
            scene.SetLayer(Scene3D.Probe, g);
            // 移动把手的原点：楔块（接触式是探头壳）外框的正中，把手画在最上面、不会被楔块挡
            gizmoO = new[] { (wp.Min(p => p[0]) + wp.Max(p => p[0])) / 2, y, (wp.Min(p => p[1]) + wp.Max(p => p[1])) / 2 };
            scene.SetGizmo(gizmoO, gizmoDrag >= 0 ? gizmoDrag : gizmoHover, gizmoDrag >= 0);
        }

        // 缺陷：裂纹 / 折线是沿 y 拉伸的薄片，横通孔、刻槽是棱柱，气孔是球，平底孔是圆盘；截面里的红色，别的橙色，正在改的洋红（加粗轮廓线）
        void BuildFlaws()
        {
            WeldSetup s = setup;
            var g = new Model3DGroup();
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                bool hotF = hot == HotFlaw + k;
                if (!f.On && !hotF) continue;
                Color c = hotF ? Theme.Mark : view.InSectionAt(k) ? Theme.Red : FlawColor;   // 有当前帧时按内核的 in_section
                double[][] o = f.Outline(s.T, f.Y0);
                if (o.Length < 2 && f.Type != "pore") continue;
                MeshGeometry3D m;
                if (f.Type == "pore") m = Scene3D.Sphere(f.X, f.Y0, f.Z, f.Size);
                else if (f.Type == "fbh") m = Scene3D.Disc(f.X, f.Y0, f.Z, f.Size / 2, f.Angle * Math.PI / 180);
                else
                {
                    m = new MeshGeometry3D();
                    if (f.Closed) Scene3D.Prism(Flat(o), f.YFrom, f.YTo, m);
                    else for (int i = 0; i + 1 < o.Length; i++) Scene3D.Wall(o[i][0], o[i][1], o[i + 1][0], o[i + 1][1], f.YFrom, f.YTo, m);
                }
                g.Children.Add(Scene3D.Model(m, Scene3D.Solid(c, f.On ? 1 : 0.4)));
                if (hotF && !f.Point) g.Children.Add(Scene3D.Model(Outline(o, f.Closed, f.YFrom, f.YTo, f.Type != "sdh", 0.25), Scene3D.Solid(Theme.Mark)));
            }
            scene.SetLayer(Scene3D.Defect, g);
        }

        /// <summary>三维里的截面贴图：当前显示的图像，二次波展开区折回真实深度后和直射区取大；低于动态范围下限透明，过期的画成半透明的灰。
        /// 每个像素是以网格点为中心的小格子（和二维一样），贴图向外扩半个像素，在上表面、底面处裁掉伸出去的部分。</summary>
        void SetSection()
        {
            UndtResult r = result;
            if (r == null) { scene.SetLayer(Scene3D.Result, null); return; }
            double T = r.T * 1e3, reference = GainRef(r);
            double refv = !double.IsNaN(reference) ? reference : Math.Max(1e-30, r.MaxAbs), top = topDb, range = rangeBox.Value;   // 和主图、色标、剖线同一个色窗
            int rows = 0;
            while (rows < r.NZ && (r.Z0 + rows * r.DZ) * 1e3 <= T + 1e-9) rows++;
            double zs = r.Z0 * 1e3;   // 贴图第一行的真实深度（mm）
            if (rows < 2)   // 成像范围只框了二次波展开区（z > T）：按真实深度 2T − z 折回 [0, T]，最后一行在最浅处
            {
                zs = 2 * T - (r.Z0 + (r.NZ - 1) * r.DZ) * 1e3;
                rows = r.NZ - rows;
            }
            if (rows < 2) { scene.SetLayer(Scene3D.Result, null); return; }
            var px = new byte[r.NX * rows * 4];
            double[] span = setup.Span(r.Y * 1e3);   // 工件外（锻件弦外）透明：内核按无限宽平板算
            for (int k = 0; k < rows; k++)
            {
                double z = zs + k * r.DZ * 1e3;
                int i = (int)Math.Round((z / 1e3 - r.Z0) / r.DZ), j = (int)Math.Round(((2 * T - z) / 1e3 - r.Z0) / r.DZ);   // 同一真实深度在直射区、二次波展开区的那一行（不在网格里 At 给 NaN）
                for (int ix = 0; ix < r.NX; ix++)
                {
                    double xm = (r.X0 + ix * r.DX) * 1e3;
                    if (xm < span[0] || xm > span[1]) continue;
                    double a = Math.Abs(r.At(i, ix)), b = Math.Abs(r.At(j, ix)), v = double.IsNaN(a) ? b : double.IsNaN(b) ? a : Math.Max(a, b);
                    double t = WeldView.Level(v, false, refv, top, range);
                    if (double.IsNaN(t) || t <= 0) continue;
                    Color c = Scene3D.Palette(t);
                    double alpha = Math.Min(1, t / 0.15) * (stale ? 0.35 : 0.92);
                    if (stale) { int gr = (c.R * 3 + c.G * 6 + c.B) / 10; c = Color.FromArgb(gr, gr, gr); }   // 和 Scene3D.Image 的过期画法一样
                    int o = (k * r.NX + ix) * 4;   // Pbgra32：颜色预乘 alpha
                    px[o] = (byte)(c.B * alpha); px[o + 1] = (byte)(c.G * alpha); px[o + 2] = (byte)(c.R * alpha); px[o + 3] = (byte)(255 * alpha);
                }
            }
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(r.NX, rows, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null, px, r.NX * 4);
            bmp.Freeze();
            double h = r.DX * 1e3 / 2, x0 = r.X0 * 1e3 - h, x1 = (r.X0 + (r.NX - 1) * r.DX) * 1e3 + h;
            double up = zs - h, down = zs + (rows - 1) * r.DZ * 1e3 + h, zt = Math.Max(0, up), zb = Math.Min(T, down);
            scene.SetLayer(Scene3D.Result, Scene3D.Section(x0, x1, r.Y * 1e3, zt, zb, bmp, 0, (zt - up) / (down - up), (zb - up) / (down - up)));
        }
    }
}
