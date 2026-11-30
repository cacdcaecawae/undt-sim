// 可选 VTK 渲染（预编译的 utsim3d.dll + VTK 运行库，手动放在仓库根 ext\vtk\，不入库）：Scene3D 有它时用它画，没有时用 WPF。
// 场景数据还是 Scene3D 那套 WPF 网格（Model3D），这里拆成顶点 / 三角形 / 颜色 / 贴图数组交给 DLL。
// 画面走普通窗口绘制：VTK 的 OpenGL 子窗口一直藏着，只在里面渲染；每帧读回（ut3d_snapshot）成 BGRA，三维面板在 WM_PAINT 里和把手在内存里拼好、一次 StretchDIBits 贴上去
// （前台 1902×796 转视角一帧 23–31 → 9 ms，贴那一步 14–18 → 0.9 ms；原来 GDI+ 先贴帧、再另画把手，转视角时把手一闪一闪）。
// 原来直接显示 OpenGL 子窗口：显卡驱动把它当单独一层合成，和窗口其余部分不同步——拉窗边时三维跟不上、发抖，开整窗双缓冲（WS_EX_COMPOSITED）时狂闪。
// 读回的代价（RTX 4070，含渲染）：381×513 一帧 4.1 ms，1888×693 一帧 9.8 ms；拖动中每步还要改窗口大小，1920×1040 下实测每帧 12–18 ms，所以拖分隔条
// 的过程中不画，贴上一帧（按水平视场角摆，见 Paint），松手补画一帧；拉窗边每步照样当场画（见 Preview）。藏着的窗口照样渲染：和显示时逐像素一样（0 个像素不同，改大小后也是）。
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
        [DllImport("gdi32")] static extern int StretchDIBits(IntPtr hdc, int x, int y, int w, int h, int sx, int sy, int sw, int sh, IntPtr bits, ref Bmi bmi, int usage, int rop);
        [StructLayout(LayoutKind.Sequential)] struct Bmi { public int Size, Width, Height; public short Planes, Bits; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant; }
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
        byte[] rgba;                 // 最近一帧的 BGRA（和 frame 一样；ut3d_snapshot 失败时什么都不写）
        Bitmap frame;                // 最近一帧（拖分隔条时按比例贴它）
        IntPtr back;                 // 上屏用的：一帧 + 把手在这里拼好，一次 StretchDIBits 贴上去
        Bitmap backBmp;              // 包着 back，给 GDI+ 画把手
        System.Drawing.Size size;    // 面板多大（Resize 记下，VTK 窗口在 Flush 里改成这个大小再画）
        readonly System.Drawing.Color top, bottom;            // VTK 背景渐变（上、下）：拖动中露出来的地方补它
        readonly Timer settle = new Timer { Interval = 80 };   // 拖完（整窗双缓冲关掉）补一帧原大小的

        // 拖分隔条、拉窗边的过程中不画 VTK：每画一帧（改窗口大小 + 8 倍多重采样渲染 + vtkWindowToImageFilter 读回）固定要 ~12 ms，
        // 和大小几乎无关（1625×480 缩到 20 万像素画也是 12 ms，实测），加上截面、底部面板，1920×1040 拖一步 35–45 ms，手跟不上。
        // 拖动中按 VTK 相机的规矩摆上一帧（水平视场角固定，见 utsim3d.cpp UseHorizontalViewAngleOn：画面随宽度等比缩放、上下居中），松手补画一帧

        /// <summary>显卡和 OpenGL（「NVIDIA GeForce … | 4.5.0 …」），测试和日志用。</summary>
        public string Renderer { get; private set; }

        VtkView(IntPtr v, Control host, System.Drawing.Color bottom, System.Drawing.Color top)
        {
            this.v = v;
            this.host = host;
            this.top = top;
            this.bottom = bottom;
            size = host.ClientSize;
            settle.Tick += (s, e) => { if (Preview) return; settle.Stop(); host.Invalidate(); };   // 下一次 WM_PAINT 里 Flush 见到帧比面板小就按原大小重画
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
            return p == IntPtr.Zero ? null : new VtkView(p, host, bottom, top);
        }

        /// <summary>要重画：标脏、让面板重画。一次改动里换几层、改几次相机只画一帧（WM_PAINT 合并）；面板藏着时不画，显示出来时画；
        /// 排版时（WM_SETREDRAW 关着）等排完那次整窗重画，按最终大小画。</summary>
        public void Render()
        {
            if (v == IntPtr.Zero) return;
            dirty = true;
            host.Invalidate();
        }

        /// <summary>面板的 WM_PAINT：有没画的先按现在的大小画，再贴这一帧，overlay（探头的把手）画在上面。拖动中贴上一帧（按宽度缩放、上下居中，露出来的补背景），拖完补画一帧。</summary>
        public void Paint(Graphics g, Action<Graphics> overlay)
        {
            Flush();
            if (frame == null) return;
            if (frame.Size == size)
            {
                // 一帧和把手先在内存里拼好，再一次 GDI 贴上屏。原来 GDI+ DrawImageUnscaled 直接往窗口贴（1902×796 中位 14–18 ms），把手再另画一笔：
                // 两笔之间屏幕上会露出没有把手的那一帧，转视角时把手一闪一闪（前台抓屏 327 次有 75 次红箭头不见了）
                Marshal.Copy(rgba, 0, back, rgba.Length);
                if (overlay != null) using (var bg = Graphics.FromImage(backBmp)) overlay(bg);
                var bi = new Bmi { Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, Bits = 32 };   // 高为负 = 行自上而下
                IntPtr hdc = g.GetHdc();
                try { StretchDIBits(hdc, 0, 0, size.Width, size.Height, 0, 0, size.Width, size.Height, back, ref bi, 0, 0xCC0020); }   // DIB_RGB_COLORS, SRCCOPY：同大小不缩放
                finally { g.ReleaseHdc(hdc); }
            }
            else
            {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;   // 帧是不透明的：不用混合
                int h = (int)Math.Round(frame.Height * (double)size.Width / frame.Width), y = (size.Height - h) / 2;
                if (y > 0)
                    using (var b = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, size.Width, size.Height), top, bottom, 90f))
                    {
                        g.FillRectangle(b, 0, 0, size.Width, y);
                        g.FillRectangle(b, 0, y + h, size.Width, size.Height - y - h);
                    }
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;   // 只在拖的那一下看到，取快的
                if (frame.Width == size.Width) g.DrawImageUnscaled(frame, 0, y);
                else g.DrawImage(frame, new Rectangle(0, y, size.Width, h));
                // 左下角坐标轴在自己的视口里（utsim3d.cpp：corner SetViewport(0, 0, 0.13, 0.19)），贴着窗口左下角、不跟画面居中：单独按左下角贴，变矮时不被上下居中裁掉
                int cw = (int)(frame.Width * 0.13), ch = (int)(frame.Height * 0.19), nw = (int)(size.Width * 0.13), nh = (int)(size.Height * 0.19);
                g.DrawImage(frame, new Rectangle(0, size.Height - nh, nw, nh), new Rectangle(0, frame.Height - ch, cw, ch), GraphicsUnit.Pixel);
                if (overlay != null) overlay(g);   // 只在拖分隔条时：整窗双缓冲开着，分两笔画不闪
            }
            if (dirty || frame.Size != size) settle.Start();   // 拖动中攒下的（变了大小、来了新结果）：拖完补画
        }

        void FreeBack()
        {
            if (backBmp != null) { backBmp.Dispose(); backBmp = null; }
            if (back != IntPtr.Zero) { Marshal.FreeHGlobal(back); back = IntPtr.Zero; }
        }

        /// <summary>拖分隔条的过程中：每一步贴上一帧、不画 VTK（一帧 12–18 ms，跟不上鼠标），松手补画。
        /// 拉窗边不算：系统的拖动循环本来就一步一停，每步当场按新大小画（三维和窗口边同一步上屏、不拉伸变糊），整窗双缓冲照样开着。</summary>
        bool Preview { get { return SoftSplit.Dragging; } }

        /// <summary>有没画的马上画进位图（不上屏，上屏是面板的 WM_PAINT）。拖动中不画（标着脏，拖完补画）；帧和面板大小不一样也要画（拖完那一帧）。</summary>
        public void Flush()
        {
            System.Drawing.Size s = size;
            if (v == IntPtr.Zero || s.Width < 1 || s.Height < 1) return;
            if (frame != null && (Preview || !dirty && frame.Size == s)) return;
            dirty = false;
            if (WindowSize != s) ut3d_resize(v, s.Width, s.Height);
            if (frame == null || frame.Size != s)
            {
                if (frame != null) frame.Dispose();
                frame = new Bitmap(s.Width, s.Height, PixelFormat.Format32bppPArgb);
                rgba = new byte[s.Width * s.Height * 4];
                FreeBack();
                back = Marshal.AllocHGlobal(rgba.Length);
                backBmp = new Bitmap(s.Width, s.Height, s.Width * 4, PixelFormat.Format32bppPArgb, back);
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
            size = new System.Drawing.Size(w, h);   // VTK 窗口在 Flush 里按这一帧该画的大小改（拖动中比面板小）
            dirty = true;
            host.Invalidate();
            // 拉窗边：这一步当场按新大小画好贴上（拖分隔条时贴摆好的上一帧），和窗口别的部分同一步上屏。批量排版（WM_SETREDRAW 关着，窗口暂时不可见）时不贴，排完那次重画再贴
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
            if (WindowSize != new System.Drawing.Size(w, h)) { ut3d_resize(v, w, h); dirty = true; }   // 刚拖完、还没补原大小那帧时 VTK 窗口是缩小的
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
            settle.Dispose();
            ut3d_destroy(v);
            v = IntPtr.Zero;
            if (frame != null) { frame.Dispose(); frame = null; }
            FreeBack();
        }
    }
}
