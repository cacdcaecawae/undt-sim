// 可选 VTK 渲染（预编译的 utsim3d.dll + VTK 运行库，手动放在仓库根 ext\vtk\，不入库）：Scene3D 有它时用它画，没有时用 WPF。
// 场景数据还是 Scene3D 那套 WPF 网格（Model3D），这里拆成顶点 / 三角形 / 颜色 / 贴图数组交给 DLL。
// 画面走普通窗口绘制：VTK 的 OpenGL 子窗口一直藏着，只在里面渲染；每帧读回（ut3d_snapshot）成位图，三维面板在 WM_PAINT 里贴上去。
// 原来直接显示 OpenGL 子窗口：显卡驱动把它当单独一层合成，和窗口其余部分不同步——拉窗边时三维跟不上、发抖，开整窗双缓冲（WS_EX_COMPOSITED）时狂闪。
// 读回的代价（RTX 4070，含渲染）：381×513 一帧 4.1 ms，1888×693 一帧 9.8 ms。藏着的窗口照样渲染：和显示时逐像素一样（0 个像素不同，改大小后也是）。
// 鼠标直接落在三维面板上（子窗口藏着），旋转、平移、缩放还是 Scene3D 自己算相机。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using ImageBrush = System.Windows.Media.ImageBrush;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace UndtSim
{
    sealed class VtkView : IDisposable
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetDllDirectory(string dir);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibrary(string path);
        [DllImport("user32")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32")] static extern bool GetClientRect(IntPtr hwnd, out Rect r);
        [StructLayout(LayoutKind.Sequential)] struct Rect { public int L, T, R, B; }
        [DllImport("utsim3d.dll")] static extern IntPtr ut3d_create(IntPtr parent, int w, int h, int samples, double[] bottom, double[] top);
        [DllImport("utsim3d.dll")] static extern IntPtr ut3d_hwnd(IntPtr v);
        [DllImport("utsim3d.dll")] static extern void ut3d_resize(IntPtr v, int w, int h);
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
        readonly IntPtr gl;          // VTK 的 OpenGL 子窗口（藏着）
        readonly Control host;
        bool dirty = true;
        byte[] rgba;
        Bitmap frame;                // 最近一帧（面板 WM_PAINT 贴它）

        /// <summary>显卡和 OpenGL（「NVIDIA GeForce … | 4.5.0 …」），测试和日志用。</summary>
        public string Renderer { get; private set; }

        VtkView(IntPtr v, Control host)
        {
            this.v = v;
            this.host = host;
            gl = ut3d_hwnd(v);
            ShowWindow(gl, 0);   // SW_HIDE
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

        /// <summary>要重画：标脏、让面板重画。一次改动里换几层、改几次相机只画一帧（WM_PAINT 合并）；面板藏着时不画，显示出来时画；
        /// 排版时（WM_SETREDRAW 关着）等排完那次整窗重画，按最终大小画。</summary>
        public void Render()
        {
            if (v == IntPtr.Zero) return;
            dirty = true;
            host.Invalidate();
        }

        /// <summary>面板的 WM_PAINT：有没画的先按现在的大小画，再贴这一帧。</summary>
        public void Paint(Graphics g)
        {
            Flush();
            if (frame != null) g.DrawImageUnscaled(frame, 0, 0);
        }

        /// <summary>有没画的马上画进位图（不上屏，上屏是面板的 WM_PAINT）。</summary>
        public void Flush()
        {
            System.Drawing.Size s = WindowSize;
            if (!dirty || v == IntPtr.Zero || s.Width < 1 || s.Height < 1) return;
            dirty = false;
            if (frame == null || frame.Size != s)
            {
                if (frame != null) frame.Dispose();
                frame = new Bitmap(s.Width, s.Height, PixelFormat.Format32bppPArgb);
                rgba = new byte[s.Width * s.Height * 4];
            }
            Renders++;
            if (ut3d_snapshot(v, rgba, s.Width, s.Height) != 0) return;
            for (int i = 0; i < rgba.Length; i += 4) { byte t = rgba[i]; rgba[i] = rgba[i + 2]; rgba[i + 2] = t; rgba[i + 3] = 255; }   // RGBA → BGRA，不透明
            BitmapData bd = frame.LockBits(new Rectangle(0, 0, s.Width, s.Height), ImageLockMode.WriteOnly, frame.PixelFormat);
            Marshal.Copy(rgba, 0, bd.Scan0, rgba.Length);
            frame.UnlockBits(bd);
            RenderedSize = s;
        }

        /// <summary>画了几帧（测试看改一次布局 / 参数是不是只画一次）。</summary>
        public int Renders { get; private set; }
        /// <summary>VTK 窗口现在多大、最近一帧是按多大画的（测试看改完布局画的是不是最终大小）。</summary>
        public System.Drawing.Size WindowSize { get { Rect r; return v != IntPtr.Zero && GetClientRect(gl, out r) ? new System.Drawing.Size(r.R - r.L, r.B - r.T) : System.Drawing.Size.Empty; } }
        public System.Drawing.Size RenderedSize { get; private set; }
        /// <summary>OpenGL 子窗口是不是藏着（测试核对：三维只走普通窗口绘制）。</summary>
        public bool GlHidden { get { return !IsWindowVisible(gl); } }

        public void Resize(int w, int h)
        {
            if (v == IntPtr.Zero || w <= 0 || h <= 0) return;
            ut3d_resize(v, w, h);
            dirty = true;
            host.Invalidate();
            // 拉窗边：这一步当场按新大小画完贴上，和窗口别的部分同一步上屏。批量排版（WM_SETREDRAW 关着，窗口暂时不可见）时不画，排完那次整窗重画再画
            if (host.IsHandleCreated && IsWindowVisible(host.Handle)) host.Update();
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
            byte[] px2 = null;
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
                px2 = new byte[px.Length];
                for (int i = 0; i < px.Length; i += 4)   // 预乘的 BGRA → 不预乘的 RGBA
                {
                    int al = px[i + 3];
                    if (al == 0) continue;
                    px2[i] = (byte)Math.Min(255, px[i + 2] * 255 / al); px2[i + 1] = (byte)Math.Min(255, px[i + 1] * 255 / al); px2[i + 2] = (byte)Math.Min(255, px[i] * 255 / al); px2[i + 3] = (byte)al;
                }
                uv = new double[n * 2];
                for (int i = 0; i < n; i++) { System.Windows.Point t = mesh.TextureCoordinates[i]; uv[2 * i] = t.X; uv[2 * i + 1] = t.Y; }
            }
            ut3d_mesh(v, layer, xyz, n, tri, tri.Length / 3, nrm, r, g, b, a, uv, px2, tw, th);
        }

        public Bitmap Snapshot(int w, int h)
        {
            var buf = new byte[w * h * 4];
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            if (ut3d_snapshot(v, buf, w, h) != 0) return bmp;
            for (int i = 0; i < buf.Length; i += 4) { byte t = buf[i]; buf[i] = buf[i + 2]; buf[i + 2] = t; buf[i + 3] = 255; }   // RGBA → BGRA
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, bmp.PixelFormat);
            Marshal.Copy(buf, 0, bd.Scan0, buf.Length);
            bmp.UnlockBits(bd);
            return bmp;
        }

        public void Dispose()
        {
            if (v == IntPtr.Zero) return;
            ut3d_destroy(v);
            v = IntPtr.Zero;
            if (frame != null) { frame.Dispose(); frame = null; }
        }
    }
}
