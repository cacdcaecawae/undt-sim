// 可选 VTK 渲染（预编译的 utsim3d.dll + VTK 运行库，手动放在仓库根 ext\vtk\，不入库）：Scene3D 有它时用它画，没有时用 WPF。
// 场景数据还是 Scene3D 那套 WPF 网格（Model3D），这里拆成顶点 / 三角形 / 颜色 / 贴图数组交给 DLL；
// VTK 的子窗口对鼠标透明（WM_NCHITTEST 回 HTTRANSPARENT），鼠标落到下面的面板上，旋转、平移、缩放还是 Scene3D 自己算相机。
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace UndtSim
{
    sealed class VtkView : IDisposable
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetDllDirectory(string dir);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibrary(string path);
        [DllImport("user32")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32")] static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);
        [DllImport("user32")] static extern bool GetUpdateRect(IntPtr hwnd, IntPtr rect, bool erase);
        [DllImport("user32")] static extern bool GetClientRect(IntPtr hwnd, out Rect r);
        [StructLayout(LayoutKind.Sequential)] struct Rect { public int L, T, R, B; }
        [DllImport("utsim3d.dll")] static extern IntPtr ut3d_create(IntPtr parent, int w, int h, int samples, double[] bottom, double[] top);
        [DllImport("utsim3d.dll")] static extern IntPtr ut3d_hwnd(IntPtr v);
        [DllImport("utsim3d.dll")] static extern void ut3d_resize(IntPtr v, int w, int h);
        [DllImport("utsim3d.dll")] static extern void ut3d_render(IntPtr v);
        [DllImport("utsim3d.dll")] static extern void ut3d_clear(IntPtr v, int layer);
        [DllImport("utsim3d.dll")] static extern void ut3d_mesh(IntPtr v, int layer, double[] xyz, int npts, int[] tri, int ntri, double[] nrm,
            double r, double g, double b, double a, double[] uv, byte[] rgba, int tw, int th);
        [DllImport("utsim3d.dll")] static extern void ut3d_lines(IntPtr v, int layer, double[] xyz, int nseg, double r, double g, double b, double a, double width);
        [DllImport("utsim3d.dll")] static extern void ut3d_show(IntPtr v, int layer, int show);
        [DllImport("utsim3d.dll")] static extern void ut3d_camera(IntPtr v, double[] pos, double[] focal, double[] up, double hfov);
        [DllImport("utsim3d.dll")] static extern int ut3d_snapshot(IntPtr v, byte[] rgba, int w, int h);
        [DllImport("utsim3d.dll")] static extern int ut3d_info(IntPtr v, byte[] buf, int n);
        [DllImport("utsim3d.dll")] static extern void ut3d_destroy(IntPtr v);

        // exe 在 bin\ 下，仓库根是它的上一级；可选的 VTK 渲染运行库手动放在根目录 ext\vtk\（不入库）
        public static string Dir
        {
            get
            {
                string exe = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                string root = Path.GetFileName(exe).Equals("bin", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(exe) : exe;
                return Path.Combine(root, "ext", "vtk");
            }
        }
        static bool? loaded;
        static int live;   // 现有几个 VTK 窗口：DLL 装上了但显卡不支持、退回 WPF 的，照样能开整窗双缓冲

        /// <summary>有 VTK 窗口（硬件 OpenGL 子窗口）在用：这时窗口不能开 WS_EX_COMPOSITED（GDI 离屏合成和 OpenGL 的 SwapBuffers 打架，三维狂闪）。</summary>
        public static bool Active { get { return live > 0; } }

        /// <summary>DLL 只加载一次；没装（ext\vtk 没有）、加载失败、或环境变量 UNDT_RENDERER=wpf 时返回 false，三维用 WPF。</summary>
        public static bool Load()
        {
            if (loaded.HasValue) return loaded.Value;
            string force = Environment.GetEnvironmentVariable("UNDT_RENDERER");
            if (string.Equals(force, "wpf", StringComparison.OrdinalIgnoreCase)) return false;
            string dll = Path.Combine(Dir, "utsim3d.dll");
            if (!File.Exists(dll)) return false;      // 还没放：不记下来，放好 ext\vtk 后下次打开工作台就用上
            loaded = false;
            SetDllDirectory(Dir);                     // 依赖的 VTK DLL 在同一个目录
            loaded = LoadLibrary(dll) != IntPtr.Zero;
            SetDllDirectory(null);
            return loaded.Value;
        }

        IntPtr v;
        readonly PassThrough pass;
        readonly Control host;
        bool queued, dirty;

        /// <summary>显卡和 OpenGL（「NVIDIA GeForce … | 4.5.0 …」），测试和日志用。</summary>
        public string Renderer { get; private set; }

        VtkView(IntPtr v, Control host)
        {
            this.v = v;
            this.host = host;
            pass = new PassThrough(this);
            pass.AssignHandle(ut3d_hwnd(v));
            live++;
            var buf = new byte[8192];
            int n = ut3d_info(v, buf, buf.Length);
            Renderer = "";
            foreach (string line in System.Text.Encoding.UTF8.GetString(buf, 0, Math.Min(n, buf.Length - 1)).Split('\n'))
                if (line.StartsWith("OpenGL renderer") || line.StartsWith("OpenGL version"))
                    Renderer += (Renderer.Length > 0 ? " | " : "") + line.Substring(line.IndexOf(':') + 1).Trim();
        }

        /// <summary>在 host（已有句柄）里建 VTK 窗口；显卡不支持（OpenGL 太老、远程桌面等）时返回 null。</summary>
        public static VtkView Create(Control host, System.Drawing.Color bottom, System.Drawing.Color top)
        {
            Func<System.Drawing.Color, double[]> rgb = c => new[] { c.R / 255.0, c.G / 255.0, c.B / 255.0 };
            IntPtr p = ut3d_create(host.Handle, Math.Max(1, host.ClientSize.Width), Math.Max(1, host.ClientSize.Height), 8, rgb(bottom), rgb(top));
            return p == IntPtr.Zero ? null : new VtkView(p, host);
        }

        /// <summary>要重画：排到这一轮消息处理完再画一帧。一次改动里换几层、改几次大小只画一次；原来每次当场画，
        /// 改参数时屏幕上会出现只换了一半的几帧，收起 / 展开各块时按中间的大小画出来（三维挤在一角、旁边空白）。</summary>
        public void Render()
        {
            if (v == IntPtr.Zero) return;
            dirty = true;
            if (queued) return;
            if (!host.IsHandleCreated) { Flush(); return; }
            queued = true;
            // 窗口自己有待画的区域（排完版整窗重画、刚显示出来）：WM_PAINT 紧跟着来、在那儿画，这里再画就是同一帧画两遍。
            // 藏着（三维收起，放大截面时先挤了一下三维再收起）：不画中间那个大小，留着 dirty，显示出来时 WM_PAINT 画
            host.BeginInvoke((Action)(() => { queued = false; if (v != IntPtr.Zero && IsWindowVisible(pass.Handle) && !GetUpdateRect(pass.Handle, IntPtr.Zero, false)) Flush(); }));
        }

        /// <summary>有没画的马上画（窗口要重画时、测试量耗时用）。</summary>
        public void Flush()
        {
            if (!dirty || v == IntPtr.Zero) return;
            dirty = false;
            Renders++;
            ut3d_render(v);
            RenderedSize = WindowSize;
        }

        /// <summary>画了几帧（测试看改一次布局 / 参数是不是只画一次）。</summary>
        public int Renders { get; private set; }
        /// <summary>VTK 窗口现在多大、最近一帧是按多大画的（测试看改完布局画的是不是最终大小）。</summary>
        public System.Drawing.Size WindowSize { get { Rect r; return v != IntPtr.Zero && GetClientRect(pass.Handle, out r) ? new System.Drawing.Size(r.R - r.L, r.B - r.T) : System.Drawing.Size.Empty; } }
        public System.Drawing.Size RenderedSize { get; private set; }

        public void Resize(int w, int h)
        {
            if (v == IntPtr.Zero || w <= 0 || h <= 0) return;
            ut3d_resize(v, w, h);
            dirty = true;
            // 批量排版（WM_SETREDRAW 关着，窗口暂时不可见）：只记下，排完那次整窗重画的 WM_PAINT 画一帧。
            // 拉窗边：当场画完（等 WM_PAINT 的话 DWM 可能先合成一帧，新露出来的那块是黑的），再把改大小带来的待画区域清掉，免得紧跟着的 WM_PAINT 又画一遍
            if (host.IsHandleCreated && IsWindowVisible(host.Handle)) { Flush(); ValidateRect(pass.Handle, IntPtr.Zero); }
            else Render();
        }
        public void Show(int layer, bool show) { ut3d_show(v, layer, show ? 1 : 0); }

        public void Camera(Point3D pos, Point3D focal, Vector3D up, double hfov)
        {
            ut3d_camera(v, new[] { pos.X, pos.Y, pos.Z }, new[] { focal.X, focal.Y, focal.Z }, new[] { up.X, up.Y, up.Z }, hfov);
        }

        /// <summary>整层换掉：Model3DGroup 一层层拆开，每个 GeometryModel3D 一块网格（纯色材质，或者剖面的贴图）。</summary>
        public void SetLayer(int layer, Model3D content)
        {
            ut3d_clear(v, layer);
            if (content != null) Add(layer, content);
        }

        void Add(int layer, Model3D m)
        {
            var group = m as Model3DGroup;
            if (group != null) { foreach (Model3D c in group.Children) Add(layer, c); return; }
            var gm = m as GeometryModel3D;
            var mesh = gm != null ? gm.Geometry as MeshGeometry3D : null;
            if (mesh == null || mesh.TriangleIndices.Count < 3) return;
            var ends = Scene3D.LineEnds(mesh);
            var lb = gm.Material is DiffuseMaterial ? ((DiffuseMaterial)gm.Material).Brush as SolidColorBrush : null;
            if (ends != null && lb != null)   // Bar 画的线：画成 1.5 像素的真线，不用细方条；标正在改的参数的洋红线 3 像素
            {
                var seg = new double[ends.Count * 3];
                for (int i = 0; i < ends.Count; i++) { seg[3 * i] = ends[i].X; seg[3 * i + 1] = ends[i].Y; seg[3 * i + 2] = ends[i].Z; }
                Color lc = lb.Color;
                ut3d_lines(v, layer, seg, ends.Count / 2, lc.R / 255.0, lc.G / 255.0, lc.B / 255.0, lc.A / 255.0, (lc.R == Theme.Mark.R && lc.G == Theme.Mark.G && lc.B == Theme.Mark.B ? 3 : 1.5) * Theme.K);
                return;
            }
            int n = mesh.Positions.Count;
            var xyz = new double[n * 3];
            for (int i = 0; i < n; i++) { Point3D p = mesh.Positions[i]; xyz[3 * i] = p.X; xyz[3 * i + 1] = p.Y; xyz[3 * i + 2] = p.Z; }
            var tri = new int[mesh.TriangleIndices.Count / 3 * 3];
            for (int i = 0; i < tri.Length; i++) tri[i] = mesh.TriangleIndices[i];
            double[] nrm = null;
            if (mesh.Normals.Count == n)
            {
                nrm = new double[n * 3];
                for (int i = 0; i < n; i++) { Vector3D q = mesh.Normals[i]; nrm[3 * i] = q.X; nrm[3 * i + 1] = q.Y; nrm[3 * i + 2] = q.Z; }
            }
            double r = 0.7, g = 0.7, b = 0.7, a = 1;
            double[] uv = null;
            byte[] rgba = null;
            int tw = 0, th = 0;
            var dm = gm.Material as DiffuseMaterial;
            var solid = dm != null ? dm.Brush as SolidColorBrush : null;
            var image = dm != null ? dm.Brush as ImageBrush : null;
            if (solid != null) { Color c = solid.Color; r = c.R / 255.0; g = c.G / 255.0; b = c.B / 255.0; a = c.A / 255.0 * solid.Opacity; }
            else if (image != null && image.ImageSource is BitmapSource && mesh.TextureCoordinates.Count == n)
            {
                var src = new FormatConvertedBitmap((BitmapSource)image.ImageSource, PixelFormats.Pbgra32, null, 0);
                tw = src.PixelWidth; th = src.PixelHeight;
                var px = new byte[tw * th * 4];
                src.CopyPixels(px, tw * 4, 0);
                rgba = new byte[px.Length];
                for (int i = 0; i < px.Length; i += 4)   // 预乘的 BGRA → 不预乘的 RGBA
                {
                    int al = px[i + 3];
                    if (al == 0) continue;
                    rgba[i] = (byte)Math.Min(255, px[i + 2] * 255 / al); rgba[i + 1] = (byte)Math.Min(255, px[i + 1] * 255 / al); rgba[i + 2] = (byte)Math.Min(255, px[i] * 255 / al); rgba[i + 3] = (byte)al;
                }
                uv = new double[n * 2];
                for (int i = 0; i < n; i++) { System.Windows.Point t = mesh.TextureCoordinates[i]; uv[2 * i] = t.X; uv[2 * i + 1] = t.Y; }
            }
            ut3d_mesh(v, layer, xyz, n, tri, tri.Length / 3, nrm, r, g, b, a, uv, rgba, tw, th);
        }

        public System.Drawing.Bitmap Snapshot(int w, int h)
        {
            var rgba = new byte[w * h * 4];
            var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            if (ut3d_snapshot(v, rgba, w, h) != 0) return bmp;
            for (int i = 0; i < rgba.Length; i += 4) { byte t = rgba[i]; rgba[i] = rgba[i + 2]; rgba[i + 2] = t; rgba[i + 3] = 255; }   // RGBA → BGRA
            var bd = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
            Marshal.Copy(rgba, 0, bd.Scan0, rgba.Length);
            bmp.UnlockBits(bd);
            return bmp;
        }

        public void Dispose()
        {
            if (v == IntPtr.Zero) return;
            pass.ReleaseHandle();
            ut3d_destroy(v);
            v = IntPtr.Zero;
            live--;
        }

        /// <summary>挂在 VTK 子窗口上：对鼠标透明（鼠标消息给下面的面板）；滚轮转给面板；要重画时直接渲染一帧。</summary>
        sealed class PassThrough : NativeWindow
        {
            [StructLayout(LayoutKind.Sequential)] struct PAINTSTRUCT { public IntPtr hdc; public int fErase; public int l, t, r, b; public int fRestore, fIncUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved; }
            [DllImport("user32")] static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);
            [DllImport("user32")] static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
            [DllImport("user32")] static extern IntPtr GetParent(IntPtr hwnd);
            [DllImport("user32")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
            readonly VtkView owner;
            public PassThrough(VtkView owner) { this.owner = owner; }

            protected override void WndProc(ref Message m)
            {
                switch (m.Msg)
                {
                    case 0x0084: m.Result = (IntPtr)(-1); return;                                   // WM_NCHITTEST → HTTRANSPARENT
                    case 0x020A: m.Result = SendMessage(GetParent(m.HWnd), m.Msg, m.WParam, m.LParam); return;   // WM_MOUSEWHEEL
                    case 0x0014: m.Result = (IntPtr)1; return;                                      // WM_ERASEBKGND：不擦，免得闪
                    case 0x000F:                                                                    // WM_PAINT
                        PAINTSTRUCT ps;
                        BeginPaint(m.HWnd, out ps);
                        EndPaint(m.HWnd, ref ps);
                        owner.dirty = true;
                        owner.Flush();   // 窗口要内容了（排完版、整窗重画时）：当场画，不排队
                        return;
                }
                base.WndProc(ref m);
            }
        }
    }
}
