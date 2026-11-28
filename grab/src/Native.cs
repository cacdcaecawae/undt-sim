// undt.dll 的 P/Invoke（只给 --mock 用）：结构体照抄 app\src\Sim\UndtEngine.cs（契约 engine\undt_api.h，x64 大小 material 64、probe 88、flaw 112、
// job 456、result 856、spectrum_desc 48；Mock 启动时用 Marshal.SizeOf 核对）。不直接编入 UndtEngine.cs：它连着 CalibrationProfile、WeldSetup 一整串界面类型。
using System;
using System.Runtime.InteropServices;

namespace TpacGrab
{
#pragma warning disable 0649, 0169
    [StructLayout(LayoutKind.Sequential)]
    struct UndtMaterial
    {
        public double rho, cl, ct;
        public double att_l, att_t;      // dB/mm @ f_ref
        public double f_ref, att_n;
        public int dispersion;
        int _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtProbe
    {
        public int n_el, n_seg, miller_pursey;
        int _pad;
        public double pitch, width, f0, bw, wedge_deg, height, x_center, elevation, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtFlaw
    {
        public int type, tip_diffraction, n_pts, n_vertices;
        public IntPtr vertices;
        public double x, z, radius, length, angle_deg, y0, y1, z_mouth, z_tip, width, step;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtJob
    {
        public int mode, display, wave, all_modes, backwall, has_wedge, has_reverb, has_noise, has_ascan, has_point, has_time, has_focus, n_flaws;
        public uint view_mask;
        public UndtProbe probe;
        public UndtMaterial wedge, part;
        public double T, roughness, speckle_eta, reverb_db, noise_rms, fs;
        public double grid_x0, grid_x1, grid_z0, grid_z1, grid_step;
        public double ang0, ang1, dang, focus_depth, ascan_angle, point_x, point_z, time;
        public IntPtr flaws, cancel;
        public int want_views;
        int _pad3;
        public double t0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtPeak
    {
        public double x, z, value, z_real;
        public int ix, iz, leg;
        int _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtResultNative
    {
        public int status, kind, nx, nz;
        public double x0, z0, step;
        public IntPtr image;
        public double max_abs;
        public UndtPeak envelope_peak, display_peak;
        public int n_in_section, n_ascan;
        public IntPtr in_section;
        public double ang0, ang1, dang, angle;
        public IntPtr ascan_rf, ascan_env;
        public double ascan_t0, ascan_dt, ray_exit_x, ray_tan;
        public IntPtr ray_t;
        public double point_value;
        public int point_ix, point_iz;
        public double fs, fmc_peak;
        public IntPtr fmc;                // n_el × n_el × n_t 行优先（发, 收, 时刻）
        public int n_t, n_el;
        public double fmc_ms, total_ms;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 512)] public byte[] error;   // UTF-8，0 结尾
        public double t0;
        public int n_views;
        public uint view_bits;
        public IntPtr view_images;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UndtSpectrumDesc
    {
        public int struct_size, kind, count, flags;
        public IntPtr f_hz, re, im;
        public double interp_delay_s;
    }
#pragma warning restore 0649, 0169

    static class UndtNative
    {
        public const int Ok = 0, ModeTfm = 1, FlawSdh = 0, FlawFbh = 5, AmpCalibrated = 1, SpectrumFullChain = 1;
        const string Dll = "undt.dll";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr undt_create();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void undt_destroy(IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_material_preset([MarshalAs(UnmanagedType.LPStr)] string name, out UndtMaterial m, out double typicalEta);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_spectrum_create_v4(ref UndtSpectrumDesc desc, out IntPtr handle);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void undt_spectrum_release_v4(IntPtr handle);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int undt_compute_v4(IntPtr ctx, ref UndtJob job, int amplitudeMode, IntPtr spectrum, out UndtResultNative res);
    }
}
