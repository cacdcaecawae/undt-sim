// --mock：用 bin\undt.dll 当「真机」的可编程合成源。确定性部分（缺陷、底面、晶粒散斑）调 undt_compute_v4 的标定线性幅值模式，
// 真谱 S(f) 当整链复谱句柄传进去，所以数据和 Python 黄金模型是同一套物理（标定拟合能在 mock 数据上闭环）；
// 逐帧只加噪声、量化、削波。CTFM（tx_plan 一组同时发、延时 0）= 这组单阵元发射的无噪声行相加（线性叠加），噪声每次发射只加一次（不把带噪的行相加）。
// 场景（真谱、材料、试块）可编程：scene 请求或 --scene 文件，不给时用 DefaultScene；
// 场景的 checks（{键: "mismatch"|"unsupported"}）强制读回检查的状态，向导和测试拿它演拒采；shot.mock.frame_time_s 模拟设备出帧的节拍（测取消用）。
// 场景的 device 模拟设备故障：fail_off（接下来几次关发射失败）、gain_step_db / gain_cycle_delta_db（增益读回量化 / 某个 cycle 不一样）。
// 现场条件（td-test-2 上真遇到、以前 mock 没有，测试测不出来）：truth.common_mode_rms（各道相位一致的低频干扰，输入端）、truth.dc_offset（每个通道的 ADC 零点）；
// 侧壁按每个阵元自己离墙多远算到时（宽孔径时边上的阵元早得多）。
// 关发射的状态机同真机（SdkSource）：关不掉记 offPending，不再开发射，stop / 空闲定时器重试。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TpacGrab
{
    sealed class MockSource : IGrabSource, IStoppable
    {
        /// <summary>内置默认场景：三块独立圆柱平底孔参考块（Φ3 孔 + 孔后 15 mm 的 Φ15 台阶面 + 再 5 mm 的底面，声轴离侧壁 25 mm）和一块
        /// 另一批材料的目标件（Φ2 孔）。counts_per_unit 实测定的：16 阵元 5 MHz 接触式探头下 ref-50 的 Φ3 孔在 40 dB 增益时约占满刻度的 40 %。</summary>
        public const string DefaultScene = @"{
 ""truth"": {""f0_scale"": 0.93, ""bw"": 0.6, ""delay_s"": 3e-7, ""ripple"": 0.2, ""counts_per_unit"": 3e6,
            ""noise_input_rms"": 0.03, ""adc_noise_rms"": 0.4, ""coupling_sd_db"": 0.3,
            ""gain_step_error_db"": 0, ""timing_error_samples"": 0, ""ghost"": false, ""seed"": 1},
 ""materials"": {
  ""ref"": {""rho"": 7850, ""cl"": 5900, ""ct"": 3230, ""att_l"": 0.02, ""att_t"": 0, ""f_ref"": 5e6, ""att_n"": 2, ""eta"": 0.02},
  ""target"": {""rho"": 7850, ""cl"": 5850, ""ct"": 3200, ""att_l"": 0.03, ""att_t"": 0, ""f_ref"": 5e6, ""att_n"": 2, ""eta"": 0.04}},
 ""specimens"": {
  ""ref-25"": {""material"": ""ref"", ""thickness_m"": 0.045, ""backwall"": true, ""sidewall_e_m"": 0.025,
              ""flaws"": [{""kind"": ""fbh"", ""x_m"": 0, ""z_m"": 0.025, ""diameter_m"": 0.003}, {""kind"": ""fbh"", ""x_m"": 0, ""z_m"": 0.040, ""diameter_m"": 0.015}]},
  ""ref-50"": {""material"": ""ref"", ""thickness_m"": 0.070, ""backwall"": true, ""sidewall_e_m"": 0.025,
              ""flaws"": [{""kind"": ""fbh"", ""x_m"": 0, ""z_m"": 0.050, ""diameter_m"": 0.003}, {""kind"": ""fbh"", ""x_m"": 0, ""z_m"": 0.065, ""diameter_m"": 0.015}]},
  ""ref-75"": {""material"": ""ref"", ""thickness_m"": 0.095, ""backwall"": true, ""sidewall_e_m"": 0.025,
              ""flaws"": [{""kind"": ""fbh"", ""x_m"": 0, ""z_m"": 0.075, ""diameter_m"": 0.003}, {""kind"": ""fbh"", ""x_m"": 0, ""z_m"": 0.090, ""diameter_m"": 0.015}]},
  ""target"": {""material"": ""target"", ""thickness_m"": 0.120, ""backwall"": true, ""sidewall_e_m"": 0.040,
              ""flaws"": [{""kind"": ""fbh"", ""x_m"": 0, ""z_m"": 0.100, ""diameter_m"": 0.002}]}}}";

        const int Max = 4095;                  // mini FMC 的 A 扫点数上限（td-test-2 实测）
        const double GrainMargin = 15e-3;      // 晶粒区比孔径左右各宽这么多（内核自己再各扩 5 mm）
        Dictionary<string, object> scene;
        GrabConfig cfg;
        IntPtr ctx, spec;
        readonly Dictionary<string, float[]> cache = new Dictionary<string, float[]>();
        long frameNo;
        double lastStart, lastRange = 20e-6;   // 「设备里」现在的窗：同真机，configure 写 0 / 20 µs，之后是最近一次采集的
        double lastGainA = 20, lastGainD;      // 「设备里」现在的增益：同真机，configure 写 20 + 0 dB
        TxPlan lastTx = new TxPlan();          // 「设备里」现在的发法：同真机，configure 写单阵元全矩阵
        // 发射：同真机，预览之间一直开着，5 s 没人取帧自己关；关不掉（device.fail_off）记 offPending，空闲定时器每秒重试
        readonly object gate = new object();
        readonly Timer idle;
        bool pulsing;
        volatile bool offPending;
        int failOff;

        public MockSource(string sceneJson)
        {
            if (Marshal.SizeOf(typeof(UndtJob)) != 456 || Marshal.SizeOf(typeof(UndtResultNative)) != 856 || Marshal.SizeOf(typeof(UndtFlaw)) != 112 || Marshal.SizeOf(typeof(UndtSpectrumDesc)) != 48)
                throw new InvalidOperationException("undt.dll 的结构体布局和 grab\\src\\Native.cs 不一致（照 engine\\undt_api.h 更新）");
            SetScene(Json.Read(sceneJson ?? DefaultScene));
            Marshal.Prelink(typeof(UndtNative).GetMethod("undt_compute_v4"));   // 缺 dll、缺 ABI 4 入口在这里就报，不等到第一次采集
            idle = new Timer(_ => { try { Stop(); } catch (Exception e) { Console.Error.WriteLine("TpacGrab（mock）：空闲关发射 " + e.Message); } });
        }

        public bool OffPending { get { return offPending; } }

        /// <summary>stop：同真机，每次都关一次（mock 一直「连着」）。</summary>
        public void Stop() { lock (gate) { offPending = true; StopLocked(); } }

        void StopLocked()
        {
            idle.Change(Timeout.Infinite, Timeout.Infinite);
            if (!pulsing && !offPending) return;
            pulsing = false;           // 同 PwCapture.Stop：先停拼帧再关
            offPending = true;
            if (failOff > 0)
            {
                failOff--;
                idle.Change(1000, Timeout.Infinite);
                throw Readback.OffUnconfirmed(new IOException("mock：场景让关发射失败（device.fail_off）"));
            }
            offPending = false;
        }

        public bool Connected { get { return true; } }
        public int MaxPoints { get { return Max; } }

        public Dictionary<string, object> Connect(string address, string hardware)
        {
            return new Dictionary<string, object> { { "hardware", "OEMPAmini" }, { "serial", "MOCK" }, { "elements", 128 }, { "aperture", PwSetup.MaxRx }, { "sdk_version", "mock (undt.dll)" }, { "simulated", true } };
        }

        /// <summary>换场景（scene 请求）：先整份校验，不合格报错、原场景不动。</summary>
        public void SetScene(Dictionary<string, object> s)
        {
            object truth = Json.Get(s, "truth"), mats = Json.Get(s, "materials"), sps = Json.Get(s, "specimens");
            if (!(truth is Dictionary<string, object>) || !(mats is Dictionary<string, object>) || !(sps is Dictionary<string, object> sp) || sp.Count == 0)
                throw new ArgumentException("场景要有 truth、materials、specimens（至少一块试块）");
            foreach (string k in new[] { "f0_scale", "bw", "counts_per_unit" }) if (!(Json.Need(truth, k) > 0)) throw new ArgumentException("truth." + k + " 要大于 0");
            foreach (var kv in sp)
            {
                if (!(Json.Need(kv.Value, "thickness_m") > 0)) throw new ArgumentException("试块 " + kv.Key + "：thickness_m 要大于 0");
                Material(mats, Json.Str(kv.Value, "material"));
                Flaws(kv.Value, kv.Key);
            }
            object ck = Json.Get(s, "checks");
            if (ck != null && !(ck is Dictionary<string, object> cd && cd.All(kv => Readback.Keys.Contains(kv.Key) && Readback.States.Contains(kv.Value as string))))
                throw new ArgumentException("场景的 checks：键只认 " + string.Join("、", Readback.Keys) + "，值只认 " + string.Join(" / ", Readback.States));
            object dev = Json.Get(s, "device");
            if (dev != null && !(dev is Dictionary<string, object> dd && dd.Keys.All(k => k == "fail_off" || k == "gain_step_db" || k == "gain_cycle_delta_db")))
                throw new ArgumentException("场景的 device：键只认 fail_off、gain_step_db、gain_cycle_delta_db");
            double fo = Json.Num(dev, "fail_off", 0), step = Json.Num(dev, "gain_step_db", 0);
            Json.Num(dev, "gain_cycle_delta_db", 0);   // 不是有限数就抛
            if (!(fo >= 0 && fo <= 1000 && fo == Math.Floor(fo)) || step < 0) throw new ArgumentException("场景的 device：fail_off 要是 0–1000 的整数，gain_step_db ≥ 0");
            scene = s;
            lock (gate) failOff = (int)fo;
            cache.Clear();
            if (cfg != null) BuildSpectrum(cfg);
        }

        public void Configure(GrabConfig c)
        {
            lock (gate) StopLocked();   // 同真机：已经配置过时先关发射再换
            cfg = null;
            cache.Clear();
            lastStart = 0; lastRange = 20e-6; lastGainA = 20; lastGainD = 0; lastTx = new TxPlan();
            BuildSpectrum(c);
            cfg = c;
        }

        /// <summary>同真机的七项、同样的 value / expected 形状；读回就是设置（confirmed、source = mock），场景的 checks 可以强制成 mismatch / unsupported。</summary>
        public Dictionary<string, object> Checks()
        {
            if (cfg == null) throw new InvalidOperationException("先 configure");
            var p = new PwSetup
            {
                Elements = cfg.NEl, ElementOffset = cfg.FirstElement, PointFactor = cfg.PointFactor, Start = lastStart, Range = lastRange,
                TxFirst = lastTx.First, TxCount = lastTx.Count, TfmStep = lastTx.Step,
            };
            int first, last;
            p.GroupRange(0, out first, out last);
            var want = new Dictionary<string, object>
            {
                { "tgc_off", false }, { "averaging_off", false },
                { "raw_rf", new Dictionary<string, object> { { "rectification", "csSigned" }, { "compression", "csDecimation" } } },
                { "tx_plan", Readback.Tx(true, p.CycleCount, 0, p.TxElements(0), new double[p.TxCount]) },
                { "rx_aperture", new Dictionary<string, object> { { "count", last - first + 1 }, { "first", cfg.FirstElement + first }, { "last", cfg.FirstElement + last }, { "aperture_max", PwSetup.MaxRx } } },
                { "window", Readback.Window(p.Start, p.Range, p.Points + 1, 2 * p.PointFactor) },
                { "high_voltage_v", cfg.VoltageV },
                { "gain", new Dictionary<string, object> { { "analog_db", lastGainA }, { "digital_db", lastGainD } } },
            };
            object forced = Json.Get(scene, "checks");
            Dictionary<string, object> r = want.ToDictionary(kv => kv.Key, kv =>
            {
                string st = Json.Str(forced, kv.Key) ?? "confirmed";
                return (object)Readback.Item(st, st == "confirmed" ? kv.Value : null, kv.Value, "mock", st == "confirmed" ? "mock：读回就是设置" : "mock：场景强制 " + st);
            });
            // 增益没强制时同真机逐 cycle 读：每个 cycle 按 device.gain_step_db 量化，最后一个 cycle 的模拟增益再多 gain_cycle_delta_db
            if (Json.Str(forced, "gain") == null)
            {
                object dev = Json.Get(scene, "device");
                double step = Json.Num(dev, "gain_step_db", 0), delta = Json.Num(dev, "gain_cycle_delta_db", 0);
                Func<double, double> q = v => step > 0 ? Math.Round(v / step) * step : v;
                int n = p.CycleCount;
                r["gain"] = Readback.Gain(Enumerable.Range(0, n).Select(c => (double?)(q(lastGainA) + (c == n - 1 ? delta : 0))).ToArray(),
                    Enumerable.Repeat((double?)q(lastGainD), n).ToArray(), lastGainA, lastGainD, "mock");
            }
            return r;
        }

        double Truth(string k, double dflt) { return Json.Num(Json.Get(scene, "truth"), k, dflt); }

        // 真谱 S(f) = counts_per_unit·exp(−(f − f0_true)²/2σ²)·(1 + ripple·cos(2πf/1.5 MHz))·e^{+i2πf·delay}（e^{-iωt} 约定：延时 ↔ 正相位）
        void BuildSpectrum(GrabConfig c)
        {
            double f0 = Truth("f0_scale", 1) * c.F0, sig = Truth("bw", c.Bw) * f0 / (2 * Math.Sqrt(2 * Math.Log(2)));
            double delay = Truth("delay_s", 0), ripple = Truth("ripple", 0), cpu = Truth("counts_per_unit", 1);
            int n = 1001;
            double[] f = new double[n], re = new double[n], im = new double[n];
            for (int k = 0; k < n; k++)
            {
                f[k] = k * 25e3;
                double a = cpu * Math.Exp(-(f[k] - f0) * (f[k] - f0) / (2 * sig * sig)) * (1 + ripple * Math.Cos(2 * Math.PI * f[k] / 1.5e6)), ph = 2 * Math.PI * f[k] * delay;
                re[k] = a * Math.Cos(ph);
                im[k] = a * Math.Sin(ph);
            }
            GCHandle hf = GCHandle.Alloc(f, GCHandleType.Pinned), hr = GCHandle.Alloc(re, GCHandleType.Pinned), hi = GCHandle.Alloc(im, GCHandleType.Pinned);
            try
            {
                var d = new UndtSpectrumDesc { struct_size = 48, kind = UndtNative.SpectrumFullChain, count = n, f_hz = hf.AddrOfPinnedObject(), re = hr.AddrOfPinnedObject(), im = hi.AddrOfPinnedObject(), interp_delay_s = delay };
                IntPtr h;
                if (UndtNative.undt_spectrum_create_v4(ref d, out h) != UndtNative.Ok || h == IntPtr.Zero) throw new InvalidOperationException("undt.dll 拒收了 mock 的真谱");
                if (spec != IntPtr.Zero) UndtNative.undt_spectrum_release_v4(spec);
                spec = h;
            }
            finally { hf.Free(); hr.Free(); hi.Free(); }
        }

        static UndtMaterial Material(object mats, string name)
        {
            object m = Json.Get(mats, name ?? "");
            if (m == null) throw new ArgumentException("场景里没有材料 " + name);
            var r = new UndtMaterial { rho = Json.Need(m, "rho"), cl = Json.Need(m, "cl"), ct = Json.Num(m, "ct", 0), att_l = Json.Num(m, "att_l", 0), att_t = Json.Num(m, "att_t", 0), f_ref = Json.Num(m, "f_ref", 5e6), att_n = Json.Num(m, "att_n", 2), dispersion = 1 };
            if (!(r.rho > 0 && r.cl > 0 && r.f_ref > 0 && r.att_n > 0) || r.ct < 0 || r.att_l < 0 || r.att_t < 0 || Json.Num(m, "eta", 0) < 0) throw new ArgumentException("材料 " + name + " 的参数不合理");
            return r;
        }

        static UndtFlaw[] Flaws(object sp, string id)
        {
            object[] a = Json.Get(sp, "flaws") as object[] ?? new object[0];
            return a.Select(o =>
            {
                string kind = Json.Str(o, "kind");
                var f = new UndtFlaw { x = Json.Num(o, "x_m", 0), z = Json.Need(o, "z_m") };
                if (kind == "fbh") { f.type = UndtNative.FlawFbh; f.length = Json.Need(o, "diameter_m"); f.angle_deg = Json.Num(o, "angle_deg", 0); f.y0 = Json.Num(o, "y_m", 0); }
                else if (kind == "sdh") { f.type = UndtNative.FlawSdh; f.radius = Json.Need(o, "radius_m"); f.y0 = -1e3; f.y1 = 1e3; }
                else throw new ArgumentException("试块 " + id + "：缺陷 kind 只认 fbh / sdh");
                return f;
            }).ToArray();
        }

        // 一个（试块、位置、窗、PRF 倍数、发法）的确定性 FMC 窗内切片（0 dB、耦合 1 下的计数，[接收][发射][采样]）：内核算一次，之后逐帧只加噪声
        float[] Deterministic(string id, object sp, double x, double y, int i0, int points, double prf, TxPlan plan)
        {
            string key = string.Join("|", new object[] { id, x, y, cfg.PointFactor, i0, points, prf }.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
            float[] hit;
            if (!plan.IsDefault)
            {
                // 一组同时发、延时 0 = 这组单阵元发射的线性叠加：无噪声的单阵元行相加（单阵元切片照旧缓存，换发法不再调内核）
                string gk = key + "|tx " + plan;
                if (cache.TryGetValue(gk, out hit)) return hit;
                float[] one = Deterministic(id, sp, x, y, i0, points, prf, new TxPlan());
                int ne = cfg.NEl, shots = plan.Shots(ne);
                var g = new float[ne * shots * points];
                Parallel.For(0, ne, rx =>
                {
                    for (int a = 0; a < shots; a++)
                        for (int j = 0, dst = (rx * shots + a) * points; j < plan.Count; j++)
                            for (int i = 0, src = (rx * ne + plan.FirstOf(a) + j) * points; i < points; i++) g[dst + i] += one[src + i];
                });
                if (cache.Count >= 64) cache.Clear();
                return cache[gk] = g;
            }
            if (cache.TryGetValue(key, out hit)) return hit;
            object mats = Json.Get(scene, "materials");
            UndtMaterial part = Material(mats, Json.Str(sp, "material"));
            double T = Json.Need(sp, "thickness_m"), fs = cfg.Fs, half = (cfg.NEl - 1) / 2.0 * cfg.Pitch + GrainMargin;
            // 成像网格只为了告诉内核晶粒区在哪（x：孔径外扩；z：这个窗对应的深度段，取整到 10 mm 让相邻的窗共用）；图像本身不用
            double z0 = Math.Min(Math.Max(0, Math.Floor((part.cl * i0 / fs / 2 - 5e-3) / 10e-3) * 10e-3), T - 2e-3);
            double z1 = Math.Max(z0 + 2e-3, Math.Min(T, Math.Ceiling((part.cl * (i0 + points) / fs / 2 + 5e-3) / 10e-3) * 10e-3));
            UndtFlaw[] flaws = Flaws(sp, id);
            object bw = Json.Get(sp, "backwall");
            var job = new UndtJob
            {
                mode = UndtNative.ModeTfm, backwall = bw is bool && !(bool)bw ? 0 : 1, n_flaws = flaws.Length,
                probe = new UndtProbe { n_el = cfg.NEl, n_seg = 1, miller_pursey = 1, pitch = cfg.Pitch, width = cfg.Width, f0 = cfg.F0, bw = cfg.Bw, x_center = x, elevation = cfg.Elevation, y = y },
                part = part, T = T, speckle_eta = Json.Num(Json.Get(mats, Json.Str(sp, "material")), "eta", 0), fs = fs,
                grid_x0 = x - half, grid_x1 = x + half, grid_z0 = z0, grid_z1 = z1, grid_step = 0.5e-3,
                ang0 = 0, ang1 = 1, dang = 1,     // 接触式的采集窗尾按扇扫角度的聚焦延时算（SPEC §10.2），给一组合法的小角度
            };
            double eta;
            UndtNative.undt_material_preset("rexolite", out job.wedge, out eta);   // 接触式不用楔块，填个合法材料
            if (ctx == IntPtr.Zero && (ctx = UndtNative.undt_create()) == IntPtr.Zero) throw new InvalidOperationException("undt.dll 起不来（undt_create 返回空）");
            GCHandle hf = GCHandle.Alloc(flaws, GCHandleType.Pinned);
            double[] full;
            int n = cfg.NEl, nt;
            try
            {
                job.flaws = flaws.Length > 0 ? hf.AddrOfPinnedObject() : IntPtr.Zero;
                UndtResultNative o;
                int rc = UndtNative.undt_compute_v4(ctx, ref job, UndtNative.AmpCalibrated, spec, out o);
                if (rc != UndtNative.Ok)
                {
                    byte[] e = o.error ?? new byte[0];
                    int z = Array.IndexOf(e, (byte)0);
                    throw new InvalidOperationException("mock 的内核报错：" + Encoding.UTF8.GetString(e, 0, z < 0 ? e.Length : z));
                }
                nt = o.n_t;
                full = new double[n * n * nt];
                Marshal.Copy(o.fmc, full, 0, full.Length);
            }
            finally { hf.Free(); }
            // 侧壁（只为到时，不是侧壁模型）：试块轴两边 ±e 各一面墙，每个阵元一条腿经墙（镜像）：这一对的确定性迹线晚 Δ = (镜像声程 − 直达声程)/c 再叠一份、各 −16 dB。
            // 按每个阵元自己离墙多远算——以前整份 FMC 一律晚中心声轴的 (√(z² + 4e²) − z)/c，宽孔径时边上的阵元其实早得多
            // （td-test-2：128 阵元 0.8 mm 放在 Φ125 上，380 mm 深的孔：中心 3.4 µs、最外的阵元 1.2 µs），测试测不出护栏线太乐观。鬼波：晚 20 µs / prf 倍数、−20 dB
            int dGhost = -1;
            int[][] dWall = null;   // [阵元][墙 +e / −e] 晚几个采样
            object e_m = Json.Get(sp, "sidewall_e_m");
            if (e_m != null)
            {
                double e = Json.Num(sp, "sidewall_e_m"), zf = flaws.Length > 0 ? flaws[0].z : T, xf = flaws.Length > 0 ? flaws[0].x : 0;
                dWall = Enumerable.Range(0, cfg.NEl).Select(el =>
                {
                    double xe = x + (el - (cfg.NEl - 1) / 2.0) * cfg.Pitch, direct = Math.Sqrt((xe - xf) * (xe - xf) + zf * zf);
                    return new[] { 2 * e - xf, -2 * e - xf }.Select(m => (int)Math.Round((Math.Sqrt((m - xe) * (m - xe) + zf * zf) - direct) / part.cl * fs)).ToArray();
                }).ToArray();
            }
            object gh = Json.Get(Json.Get(scene, "truth"), "ghost");
            if (gh is bool && (bool)gh) dGhost = (int)Math.Round(20e-6 / prf * fs);
            var s = new float[n * n * points];
            Parallel.For(0, n, rx =>
            {
                for (int tx = 0; tx < n; tx++)
                {
                    int src = (tx * n + rx) * nt, dst = (rx * n + tx) * points;
                    int[] walls = dWall == null ? null : new[] { dWall[tx][0], dWall[tx][1], dWall[rx][0], dWall[rx][1] };   // 这一对的四个侧壁延时：不在每个样点上新建（128 × 128 × 4095 个数组）
                    for (int i = 0; i < points; i++)
                    {
                        int k = i0 + i;
                        double v = k >= 0 && k < nt ? full[src + k] : 0;      // 内核窗外：没有回波，补 0
                        if (walls != null)
                            foreach (int d in walls)
                                if (k - d >= 0 && k - d < nt) v += 0.158 * full[src + k - d];
                        if (dGhost >= 0 && k - dGhost >= 0 && k - dGhost < nt) v += 0.1 * full[src + k - dGhost];
                        s[dst + i] = (float)v;
                    }
                }
            });
            if (cache.Count >= 64) cache.Clear();
            return cache[key] = s;
        }

        public void Acquire(GrabShot shot, int frames, Action<GrabFrame> sink)
        {
            if (cfg == null) throw new InvalidOperationException("先 configure");
            var sps = (Dictionary<string, object>)Json.Get(scene, "specimens");
            string id = Json.Str(shot.Mock, "specimen") ?? sps.Keys.First();
            if (!sps.ContainsKey(id)) throw new ArgumentException("场景里没有试块 " + id + "（有：" + string.Join("、", sps.Keys) + "）");
            double frameTime = Json.Num(shot.Mock, "frame_time_s", 0);
            if (!(frameTime >= 0 && frameTime <= 10)) throw new ArgumentException("mock.frame_time_s 要在 0–10 s");
            lock (gate)
            {
                idle.Change(Timeout.Infinite, Timeout.Infinite);
                try
                {
                    if (offPending) StopLocked();   // 同真机：上次关发射没确认时先重试，还关不掉就抛出去、不开发射
                    Frames(shot, frames, sink, id, sps[id], frameTime);
                }
                catch
                {
                    offPending = true;   // 同真机：出错 / 取消后不管开没开都关一次、读回确认
                    try { StopLocked(); } catch (Exception e) { Console.Error.WriteLine("TpacGrab（mock）：出错 / 取消后关发射 " + e.Message); }
                    throw;
                }
                idle.Change(5000, Timeout.Infinite);
            }
        }

        void Frames(GrabShot shot, int frames, Action<GrabFrame> sink, string id, object sp, double frameTime)
        {
            double fs = cfg.Fs;
            int points = (int)Math.Round(shot.Range * fs) + 1, k0 = (int)Math.Round(shot.Start * fs), n = cfg.NEl, shots = shot.Tx.Shots(n);
            int seed = (int)Truth("seed", 1);
            // 同真机：设置（含发法）「写进设备」、读回，有 mismatch 不开发射；增益按读回的记、按读回的合成（设备量化后实际用的是它）
            lastStart = shot.Start; lastRange = shot.Range; lastGainA = shot.GainAnalog; lastGainD = shot.GainDigital; lastTx = shot.Tx;
            Dictionary<string, object> checks = Checks();
            string bad = Readback.Mismatch(checks);
            if (bad != null) throw new InvalidOperationException("设备读回和设置不符，不开发射：" + bad);
            object gain = checks["gain"];
            bool gainRead = Json.Str(gain, "state") == "confirmed";
            double ga = gainRead ? Json.Num(Json.Get(gain, "value"), "analog_db") : shot.GainAnalog, gd = gainRead ? Json.Num(Json.Get(gain, "value"), "digital_db") : shot.GainDigital, G = ga + gd;
            pulsing = true;
            // 可编程的故障：延迟窗对时偏差（只在 start > 0 时）、增益步进误差（每 6 dB 多出这么多）
            int i0 = k0 + (k0 > 0 ? (int)Truth("timing_error_samples", 0) : 0);
            float[] det = Deterministic(id, sp, Json.Num(shot.Mock, "x_m", 0), Json.Num(shot.Mock, "y_m", 0), i0, points, shot.PrfScale, shot.Tx);
            object mount = Json.Get(shot.Mock, "mount");
            int mh = seed * 7919;
            foreach (char ch in Convert.ToString(mount ?? 0, CultureInfo.InvariantCulture)) mh = mh * 31 + ch;
            double coupling = Math.Pow(10, Truth("coupling_sd_db", 0) * Gauss(new Random(mh)) / 20);   // 同一次耦合（mount）原地重复帧相同
            double scale = Math.Pow(10, (G + Truth("gain_step_error_db", 0) * G / 6) / 20) * coupling;
            double sigma = Math.Sqrt(Math.Pow(Truth("noise_input_rms", 0) * Math.Pow(10, G / 20), 2) + Math.Pow(Truth("adc_noise_rms", 0), 2));
            // 真机上有、以前 mock 没有的两样（td-test-2，2026-11-30）：各道都有、相位一致、跟着触发走的低频干扰（输入端，随增益涨；0.2 + 0.37 MHz 两个正弦，rms = common_mode_rms），
            // 和每个接收通道一个 ADC 零点（计数，增益后）。单道里不显眼，全部收发对相加后和回波一样按道数涨——合成 A 扫不带通时 F13-380 的孔只有「噪声」的 1.7 倍。默认 0：老场景逐位不变
            double cmr = Truth("common_mode_rms", 0) * Math.Pow(10, G / 20), dc = Truth("dc_offset", 0);
            var crng = new Random(seed * 104729 + 17);
            double p1 = 2 * Math.PI * crng.NextDouble(), p2 = 2 * Math.PI * crng.NextDouble();
            double[] cm = cmr > 0 ? Enumerable.Range(0, points).Select(i => { double t = (k0 + i) / fs; return cmr * (Math.Sin(2 * Math.PI * 0.2e6 * t + p1) + Math.Sin(2 * Math.PI * 0.37e6 * t + p2)); }).ToArray() : null;
            double[] zero = dc != 0 ? Enumerable.Range(0, n).Select(r => dc * (1 + 0.5 * Gauss(crng))).ToArray() : null;
            for (int m = 0; m < frames; m++)
            {
                // 设备出帧的节拍：分成 ≤ 50 ms 的小段睡，每段看一次取消（同真机等帧时的 0.1 s）
                for (var sw = Stopwatch.StartNew(); ; )
                {
                    shot.ThrowIfCancelled();
                    double left = frameTime * 1e3 - sw.ElapsedMilliseconds;
                    if (left <= 0) break;
                    Thread.Sleep((int)Math.Min(50, Math.Ceiling(left)));
                }
                long no = ++frameNo;
                var data = new short[det.Length];
                Parallel.For(0, n, rx =>
                {
                    // 噪声按（接收、发射）每行加一次：一组同时发也只有一次接收噪声（单阵元时 shots = n，和原来逐位相同）
                    var rng = new Random(unchecked(seed * 1000003 + (int)no * 8191 + rx));
                    double z0 = zero == null ? 0 : zero[rx];
                    for (int i = rx * shots * points, e = i + shots * points; i < e; i += 2)
                    {
                        // Box–Muller 一次出两个
                        double u = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * sigma, a = 2 * Math.PI * rng.NextDouble();
                        int j = i % points;
                        data[i] = Count(det[i] * scale + u * Math.Cos(a) + (cm == null ? 0 : cm[j]) + z0);
                        if (i + 1 < e) data[i + 1] = Count(det[i + 1] * scale + u * Math.Sin(a) + (cm == null ? 0 : cm[(i + 1) % points]) + z0);   // 点数是奇数时下一个样点在下一行开头
                    }
                });
                sink(new GrabFrame
                {
                    N = n, Shots = shots, Tx = shot.Tx, Samples = points, T0 = k0 / fs, Dt = 1 / fs, GainAnalog = ga, GainDigital = gd, GainReadback = gainRead,
                    Data = data, Seq = no, Hardware = "OEMPAmini", Serial = "MOCK", Simulated = true, EffectiveBits = 14, Checks = checks,
                });
            }
        }

        static double Gauss(Random r) { return Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble()); }

        // 14 位 ADC：四舍五入、±8191 削波
        static short Count(double v) { return (short)Math.Max(-8191, Math.Min(8191, Math.Round(v))); }

        public void Dispose()
        {
            idle.Dispose();
            if (spec != IntPtr.Zero) UndtNative.undt_spectrum_release_v4(spec);
            if (ctx != IntPtr.Zero) UndtNative.undt_destroy(ctx);
            spec = ctx = IntPtr.Zero;
        }
    }
}
