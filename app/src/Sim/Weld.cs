// 金属结构检测（平板试块 / 平板单 V 坡口对接焊缝 / 圆柱锻件端面；斜楔块线阵横波 / 纵波，或接触式纵波）：界面上的参数、缺陷表、
// 几何（工件外形、坡口、楔块外形、入射点、焊趾防碰撞）和发给 undt.dll 的作业。参数按界面单位存（mm、MHz、°、%、µm），作业里换成 SI。
// 焊缝配置文件（.utweld）就是这个类的 JSON（类名、扩展名沿用焊缝时期的）。
// 坐标和内核一样：x 沿截面（焊缝 0 = 焊缝中心线、探头在左边；平板 / 锻件 0 = 工件中心），z 向下（0 = 上表面，T = 底面），
// y 沿焊缝 / 试块长度（锻件：端面圆心 y = 0，截面 y 处弦宽 2√(R² − y²)）。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;

namespace UndtSim
{
    /// <summary>一个缺陷。各类型用到的字段不同（见 Kinds）；X、Z 是中心（刻槽：槽中心 x），Y0 ~ Y1 是沿焊缝的范围（气孔：Y0 = 球心 y；平底孔：Y0 = 圆盘中心 y）。</summary>
    class WeldFlaw
    {
        public string Id = "", Type = "crack";
        public bool On = true;
        public double X, Z, Size = 2, Angle, Width = 0.5, Y0 = 100, Y1 = 200;   // Size：横通孔 / 气孔半径、裂纹长度、刻槽深度、平底孔直径（mm）；Angle：裂纹方向角、平底孔倾角（°，z 向下为正）
        public bool Tip = false, Bottom = false;   // 尖端衍射；刻槽开口在底面（否则在上表面）。显式初值：只编 src\Sim 的测试里没人赋值，不写会报 CS0649
        public string Vertices = "";  // 折线裂纹 / 多边形空腔的顶点「x,z; x,z; …」（mm）

        public static readonly string[] Kinds = { "sdh", "crack", "polyline", "notch", "pore", "fbh", "polygon" };
        public static readonly string[] KindNames = { "横通孔", "裂纹", "折线裂纹", "开口刻槽", "气孔", "平底孔", "多边形空腔" };
        [ScriptIgnore] public string KindName { get { int k = Array.IndexOf(Kinds, Type); return k < 0 ? Type : KindNames[k]; } }

        /// <summary>点状缺陷（气孔、平底孔）：出平面按点目标衰减，要阵元长度 > 0（SPEC §3）。</summary>
        [ScriptIgnore] public bool Point { get { return Type == "pore" || Type == "fbh"; } }

        /// <summary>折线裂纹 / 多边形空腔的顶点（mm）；写错返回 null，error 写原因。多边形：末点照抄首点（手动「闭合」）的那个去掉；
        /// 相邻顶点不能重合 —— 内核对闭合多边形不查这个，零长边的法向是 0 / 0（NaN）。</summary>
        public double[][] Polyline(out string error)
        {
            error = null;
            var pts = new List<double[]>();
            foreach (string raw in (Vertices ?? "").Split(new[] { ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))   // 分号或换行（顶点框是多行的）
            {
                string part = raw.Trim();
                if (part.Length == 0) continue;   // 「9,11;」后面换行，中间只剩空格
                string[] xz = part.Split(new[] { ',', '，' });
                double x, z;
                if (xz.Length != 2 || !double.TryParse(xz[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out x) || !double.TryParse(xz[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out z))
                { error = "顶点写成「x,z; x,z; …」"; return null; }
                if (!WeldSetup.Finite(x) || !WeldSetup.Finite(z)) { error = "顶点坐标不能是 NaN / 无穷大"; return null; }   // TryParse 认 "NaN"、"Infinity"
                pts.Add(new[] { x, z });
            }
            bool closed = Type == "polygon";
            Func<double[], double[], bool> same = (p, q) => p[0] == q[0] && p[1] == q[1];
            if (closed && pts.Count > 1 && same(pts[0], pts[pts.Count - 1])) pts.RemoveAt(pts.Count - 1);
            if (pts.Count < (closed ? 3 : 2)) { error = closed ? "至少三个顶点" : "至少两个顶点"; return null; }
            if (closed && pts.Where((p, i) => same(p, pts[(i + 1) % pts.Count])).Any()) { error = "相邻顶点不能重合"; return null; }
            return pts.ToArray();
        }

        /// <summary>闭合多边形围不成一个简单的面：边自相交（顶点顺序绕成「8」字）、顶点落在不相邻的边上、或面积为 0（全在一条线上）。
        /// 内核按有向面积定外法向、按边算散射，自相交的多边形没有一致的内外，照算会出假回波；所以拦计算（模型树 ⚠），截面和三维照样画出来好让人看清哪儿绕错了。</summary>
        internal static string PolygonFault(double[][] p)
        {
            int n = p.Length;
            Func<double[], double[], double[], double> cross = (a, b, c) => (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);
            Func<double[], double[], double[], bool> on = (a, b, c) => Math.Min(a[0], b[0]) <= c[0] && c[0] <= Math.Max(a[0], b[0]) && Math.Min(a[1], b[1]) <= c[1] && c[1] <= Math.Max(a[1], b[1]);
            for (int i = 0; i < n; i++)
                for (int j = i + 2; j < n; j++)
                {
                    if (i == 0 && j == n - 1) continue;   // 首尾两条边本来就共用第 0 个顶点
                    double[] a = p[i], b = p[(i + 1) % n], c = p[j], d = p[(j + 1) % n];
                    double d1 = cross(c, d, a), d2 = cross(c, d, b), d3 = cross(a, b, c), d4 = cross(a, b, d);
                    bool hit = (d1 > 0 && d2 < 0 || d1 < 0 && d2 > 0) && (d3 > 0 && d4 < 0 || d3 < 0 && d4 > 0)
                        || d1 == 0 && on(c, d, a) || d2 == 0 && on(c, d, b) || d3 == 0 && on(a, b, c) || d4 == 0 && on(a, b, d);
                    if (hit) return "顶点 " + (i + 1) + "–" + (i + 2) + " 的边和顶点 " + (j + 1) + "–" + ((j + 1) % n + 1) + " 的边相交：多边形不能自相交，按外轮廓一圈的顺序排顶点";
                }
            // 先查相交再查面积：对称的「8」字有向面积正好是 0，先查面积会误报成「在一条线上」
            double area = 0;
            for (int i = 0; i < n; i++) area += p[i][0] * p[(i + 1) % n][1] - p[(i + 1) % n][0] * p[i][1];
            double span = p.Max(q => Math.Max(Math.Abs(q[0]), Math.Abs(q[1]))) + 1;
            if (Math.Abs(area) / 2 <= 1e-9 * span * span) return "顶点都在一条线上，围不成面积";
            return null;
        }

        /// <summary>截面上的轮廓（mm）：线段型（裂纹、折线、平底孔圆盘在截面上的弦）是顶点序列，闭合型（孔、刻槽、多边形空腔）是多边形，供截面图和三维用。</summary>
        public double[][] Outline(double T, double y)
        {
            string e;
            double a = Angle * Math.PI / 180, h;
            switch (Type)
            {
                case "crack":
                    h = Size / 2;
                    return new[] { new[] { X - h * Math.Cos(a), Z - h * Math.Sin(a) }, new[] { X + h * Math.Cos(a), Z + h * Math.Sin(a) } };
                case "fbh":
                    h = Math.Sqrt(Math.Max(0, Size * Size / 4 - (y - Y0) * (y - Y0)));
                    return new[] { new[] { X - h * Math.Cos(a), Z - h * Math.Sin(a) }, new[] { X + h * Math.Cos(a), Z + h * Math.Sin(a) } };
                case "polyline":
                case "polygon": return Polyline(out e) ?? new double[0][];
                case "notch":
                    double m = Bottom ? T : 0, tip = Bottom ? T - Size : Size, w = Width / 2;
                    return new[] { new[] { X - w, m }, new[] { X - w, tip }, new[] { X + w, tip }, new[] { X + w, m } };
                default:
                    double r = Radius(y);
                    return Enumerable.Range(0, 24).Select(k => new[] { X + r * Math.Cos(k * Math.PI / 12), Z + r * Math.Sin(k * Math.PI / 12) }).ToArray();
            }
        }

        [ScriptIgnore] public bool Closed { get { return Type == "sdh" || Type == "pore" || Type == "notch" || Type == "polygon"; } }

        /// <summary>整个缺陷（不按探头截面切）的深度范围 [z 最浅, z 最深]（mm）：孔 / 气孔按半径，平底孔按整个圆盘，其余（裂纹、折线、刻槽口和底）按截面轮廓的全部顶点。</summary>
        public double[] ZRange(double T)
        {
            if (Type == "sdh" || Type == "pore") return new[] { Z - Size, Z + Size };
            double[][] o = Outline(T, Type == "fbh" ? Y0 : 0);   // 平底孔在圆盘中心那个截面上是整个直径
            return o.Length == 0 ? new[] { Z, Z } : new[] { o.Min(p => p[1]), o.Max(p => p[1]) };
        }

        /// <summary>截面 y 上的半径：横通孔就是 Size；气孔是球在截面上的圆。</summary>
        public double Radius(double y) { return Type == "pore" ? Math.Sqrt(Math.Max(0, Size * Size - (y - Y0) * (y - Y0))) : Size; }

        /// <summary>沿焊缝的半宽（点状缺陷）：气孔半径、平底孔直径的一半。</summary>
        double HalfY { get { return Type == "pore" ? Size : Size / 2; } }

        /// <summary>探头在 y（mm）时这个缺陷在不在截面里（判据同 SPEC §3）。只在还没有当前帧结果时用来画几何；有结果时以内核返回的 in_section 为准。</summary>
        public bool InSection(double y) { return On && (Point ? Math.Abs(y - Y0) < HalfY : Y0 <= y && y <= Y1); }

        /// <summary>沿焊缝的范围（三维用）。</summary>
        [ScriptIgnore] public double YFrom { get { return Point ? Y0 - HalfY : Y0; } }
        [ScriptIgnore] public double YTo { get { return Point ? Y0 + HalfY : Y1; } }

        public WeldFlaw Copy() { return (WeldFlaw)MemberwiseClone(); }
    }

    /// <summary>一条参数问题：该去改的节点（WeldSetup.Stage*）、缺陷下标（不是缺陷为 −1）、原因。</summary>
    sealed class Problem
    {
        public readonly int Stage, Flaw;
        public readonly string Text;
        public Problem(int stage, int flaw, string text) { Stage = stage; Flaw = flaw; Text = text; }
    }

    class WeldSetup
    {
        // 工件
        public string Piece = "weld";                                   // plate 平板试块 / weld 对接焊缝 / forging 圆柱锻件（只做端面扫查）；旧文件没有 = 对接焊缝
        public double T = 19.05, Bevel = 30, Gap = 2, Land = 1.5;      // 板厚 / 锻件高度 mm、坡口半角 °
        public double BlockW = 200, BlockL = 400, D = 150;              // 平板试块宽（x）、长（y）；锻件外径（mm，默认 Ø150 细长轴）
        public int Material = 1, Speckle = 2;                           // 细晶钢 / 碳钢 / 粗晶钢 / 铝合金；无 / 低 / 中 / 高
        public bool Backwall = true, AllModes = true;
        public double Roughness = 0;                                    // 底面粗糙度 µm（均方根）
        public bool Reverb, Noise;
        public double ReverbDb = -30, SnrDb = 40;
        // 成像范围（mm）：AutoGrid 时按工件自动（Area），否则用这几个值
        public bool AutoGrid = true;
        public double GridX0 = -80, GridX1 = 50, GridZ0 = 0.25, GridZ1 = 38.1, GridStep = 0.25;
        // 多视图配置。零掩码跟随主波型，单看时保留勾选集合以便切回。
        public uint FusionMask = 0;
        public int SingleView = -1;
        internal static readonly string[] Paths = { "L", "T", "LL", "LT", "TL", "TT" };
        internal static readonly string[] ViewNames = Paths.SelectMany((a, i) => Paths.Skip(i).Select(b => a + "-" + b)).ToArray();
        internal const uint DefaultT = (1u << 6) | (1u << 10) | (1u << 20), DefaultL = 1u | (1u << 2) | (1u << 11);
        internal const uint CornerT = DefaultT | (1u << 9), AllViews = (1u << 21) - 1;
        /// <summary>能成像的视图：有楔块 21 个；接触式只有 L-L、L-LL、LL-LL（SPEC §10.1），存着的勾选里其余的先不管，切回有楔块时还在。</summary>
        internal uint LegalViews { get { return HasWedge ? AllViews : DefaultL; } }
        internal uint FusionViews { get { uint m = FusionMask & LegalViews; return m != 0 ? m : WaveIn == "T" ? DefaultT : DefaultL; } }
        /// <summary>单看的视图位号（接触式下不合法的不算）；−1 = 融合。</summary>
        internal int Single { get { return SingleView >= 0 && SingleView < 21 && (LegalViews & (1u << SingleView)) != 0 ? SingleView : -1; } }
        internal uint ActiveViews { get { return Single >= 0 ? 1u << Single : FusionViews; } }
        internal string ViewSummary
        {
            get
            {
                if (Single >= 0) return ViewNames[Single];
                uint m = FusionViews;
                Func<uint, int> count = v => Enumerable.Range(0, 21).Count(i => (v & (1u << i)) != 0);
                string n = m == LegalViews ? "全 " + count(m) : m == DefaultT || m == DefaultL ? "4" : m == CornerT ? "6" : count(m).ToString();
                return "融合 (" + n + ")";
            }
        }
        // 探头
        public int Elements = 16;
        public double Freq = 2.25, Band = 60, Pitch = 0.75, ElemWidth = 0.65, Length = 10;   // MHz、−6 dB 带宽 %、mm；Length = 阵元长度（0 = 纯 2D；气孔、平底孔是点状缺陷，要 > 0）
        public string Wave = "T";                                       // 有楔块时工件里的主波型（聚焦法则、成像、参考孔）："T" 横波 / "L" 纵波；楔块里始终是纵波。接触式不看它（WaveIn）
        public bool HasWedge = true;                                    // 无楔块 = 接触式：阵元贴 z = 0，只有纵波
        public int WedgeShape = 0, WedgeMat = 0;                        // 外形：切角块 / 直角梯形 / 前斜梯形 / 平顶直块；材料：Rexolite / 有机玻璃 / 水
        public double WedgeAngle = 36, WedgeHeight = 15;
        public double WedgeFront = 4, WedgeBack = 3;                    // 前端距（楔块入射点 → 前壁）、后端距（阵列面后端 → 后壁），mm
        public double X = -30, Y = 220;                                 // 阵列中心 x、沿焊缝 y（mm）
        public double A0 = 35, A1 = 75, AStep = 1, Focus = 15, Angle = 60;   // 扇扫角度范围、聚焦深度（mm，沿主声线）、选中的 A 扫角度
        // TFM / 多视图的发法：1 / 1 = 单阵元全矩阵；CTFM = 每次一组 TxCount 个相邻阵元同时发（延时 0）、往后挪 TxStep 个，每次全收（同用户采集软件 PwSetup.Tfm）。
        // S 扫、声场照旧按相控阵聚焦法则 / 名义发射（内核 v5 只让 TFM、多视图用分组）。旧工程没这两个键 = 1 / 1，结果不变
        public int TxCount = 1, TxStep = 1;
        [ScriptIgnore] public bool Ctfm { get { return TxCount > 1 || TxStep > 1; } }
        public List<WeldFlaw> Flaws = DefaultFlaws(19.05, 30, 2, 1.5);
        // 绑定的真机标定档案：.undtcal.json 原始 UTF-8 字节的 Base64 快照 + 它的 SHA-256（现场不用再找原文件，不受 JSON 重排影响）；没绑为空。
        // MinReader：打开这个工程至少要几版的读取器（标定工程 = 3）；读取器版本低于它就拒收，不静默按名义模型打开
        public string Calibration = "", CalibrationSha256 = "";
        public int MinReader;
        internal CalibrationProfile Cal;   // 解开的档案（不存盘：Calibration 才是存盘的）；快照坏了为 null、CalError 写原因
        internal string CalError;
        /// <summary>本程序的工程读取器版本：2 起认标定快照（M2，undtcal/1）；3 起快照是契约 v2 的档案（undtcal/2，旧程序读不了）。2 以前的版本不认 MinReader 字段，挡不住，见提交说明。</summary>
        public const int ReaderVersion = 3;

        public static readonly string[] PieceKeys = { "plate", "weld", "forging" }, PieceNames = { "平板试块", "对接焊缝", "圆柱锻件" };
        public static readonly string[] MaterialNames = { "细晶钢", "碳钢", "粗晶钢", "铝合金" };
        public static readonly string[] MaterialKeys = { "fine_steel", "carbon_steel", "coarse_steel", "aluminium" };
        static readonly double[] Ct = { 3250, 3230, 3200, 3130 };       // 横波声速 m/s，和内核的预设材料一致（undt.materials）
        static readonly double[] Cl = { 5920, 5900, 5850, 6320 };       // 纵波声速 m/s
        public static readonly string[] SpeckleNames = { "无", "低", "中", "高" };
        static readonly string[] SpeckleKeys = { "none", "low", "medium", "high" };
        public static readonly string[] ShapeNames = { "切角块", "直角梯形", "前斜梯形", "平顶直块" };
        public static readonly string[] WedgeNames = { "Rexolite", "有机玻璃", "水" };   // 有机玻璃 = PMMA
        internal static readonly string[] WedgeKeys = { "rexolite", "pmma", "water" };
        internal static readonly double[] WedgeCl = { 2330, 2730, 1480 };   // 楔块纵波声速 m/s（undt_material_preset：rexolite、pmma、water）
        public const double PlateHalf = 100, PlateLength = 400;         // 对接焊缝的钢板宽 200、长 400（mm）
        const double ProbeBody = 12;                                    // 接触式探头外壳高（mm，只画图用）

        /// <summary>演示用的 4 个典型焊缝缺陷（和 undt 的 examples\weld_ui.py 一样）：远侧坡口面未熔合、根部未焊透、焊趾裂纹、气孔。</summary>
        public static List<WeldFlaw> DefaultFlaws(double T, double bevel, double gap, double land)
        {
            double tb = Math.Tan(bevel * Math.PI / 180), toe = gap / 2 + (T - land) * tb, zl = 12.6;
            return new List<WeldFlaw>
            {
                new WeldFlaw { Id = "#1 未熔合", Type = "crack", X = Math.Round(gap / 2 + (T - land - zl) * tb, 2), Z = zl, Size = 4, Angle = 120, Y0 = 180, Y1 = 260 },
                new WeldFlaw { Id = "#2 未焊透", Type = "crack", X = -gap / 2, Z = T - 1, Size = 2, Angle = 90, Y0 = 60, Y1 = 150 },
                new WeldFlaw { Id = "#3 焊趾裂纹", Type = "crack", X = Math.Round(-toe - 0.3, 2), Z = 1.5, Size = 3, Angle = 80, Tip = true, Y0 = 290, Y1 = 340 },
                new WeldFlaw { Id = "#4 气孔", Type = "pore", X = -2, Z = 10, Size = 1, Y0 = 220 },
            };
        }

        /// <summary>有 / 无楔块：接触式扇扫换成对称 −45° ~ 45°、A 扫 0°；换回有楔块恢复 35° ~ 75°、60°。</summary>
        public void SetWedge(bool on)
        {
            var d = new WeldSetup();
            HasWedge = on;
            A0 = on ? d.A0 : -45; A1 = on ? d.A1 : 45; Angle = on ? d.Angle : 0;
        }

        /// <summary>换工件类型：板厚 / 高度、缺陷、探头 y、聚焦深度换成这种工件的默认值（对接焊缝 = 19.05 mm 板和 4 个典型缺陷、楔块横波、探头回默认位置；
        /// 平板 25 mm + 通长 Φ2 横通孔；锻件高 400 + Φ3 平底孔和气孔、接触式纵波、探头在圆心），其余探头参数保留，探头 x 夹回工件上。
        /// 锻件默认接触式：挂着横波楔块时 200 mm 深参考孔的双程衰减 + 扩散把固定增益抬高约 40 dB，浅层散斑整片饱和。</summary>
        public void ApplyPiece(string piece)
        {
            Piece = piece;
            var d = new WeldSetup();
            switch (piece)
            {
                case "plate":
                    T = 25; Y = BlockL / 2; Focus = d.Focus;
                    Flaws = new List<WeldFlaw> { new WeldFlaw { Id = "#1 横通孔", Type = "sdh", X = 0, Z = 12.5, Size = 1, Y0 = 0, Y1 = BlockL } };
                    break;
                case "forging":
                    T = 400; Y = 0; Focus = 200; X = 0;
                    SetWedge(false);
                    Flaws = new List<WeldFlaw>
                    {
                        new WeldFlaw { Id = "#1 平底孔", Type = "fbh", X = 0, Z = 200, Size = 3, Angle = 0, Y0 = 0 },
                        new WeldFlaw { Id = "#2 气孔", Type = "pore", X = 30, Z = 100, Size = 1, Y0 = 0 },
                    };
                    break;
                default:
                    T = d.T; Y = d.Y; Focus = d.Focus; X = d.X; Wave = d.Wave;
                    SetWedge(true);
                    Flaws = DefaultFlaws(T, Bevel, Gap, Land);
                    break;
            }
            X = ClampX(X);
        }

        public WeldSetup Copy()
        {
            var s = (WeldSetup)MemberwiseClone();
            s.Flaws = Flaws.Select(f => f.Copy()).ToList();
            return s;
        }

        [ScriptIgnore] public bool IsWeld { get { return Piece == "weld"; } }
        [ScriptIgnore] public bool IsForging { get { return Piece == "forging"; } }
        [ScriptIgnore] public double R { get { return D / 2; } }
        // 工件声速：绑了标定档案用它 material 节的（实测声速；档案没有横波时留预设），否则材料预设。聚焦法则、声程 / 折射角、临界角提示都从这里取，
        // 和发给内核的 job.part.cl / ct（Job 里同一个值）是同一套声速
        [ScriptIgnore] public double CT { get { return Cal != null && Cal.Ct > 0 ? Cal.Ct : Ct[Math.Max(0, Math.Min(Ct.Length - 1, Material))]; } }
        [ScriptIgnore] public double CL { get { return Cal != null && Cal.Cl > 0 ? Cal.Cl : Cl[Math.Max(0, Math.Min(Cl.Length - 1, Material))]; } }
        /// <summary>工件里实际的主波型：接触式只有纵波。</summary>
        [ScriptIgnore] public string WaveIn { get { return HasWedge ? Wave : "L"; } }
        /// <summary>所选主波型在工件里的声速。</summary>
        [ScriptIgnore] public double CW { get { return WaveIn == "L" ? CL : CT; } }
        /// <summary>楔块纵波声速。</summary>
        [ScriptIgnore] public double WC { get { return WedgeCl[Math.Max(0, Math.Min(WedgeCl.Length - 1, WedgeMat))]; } }
        // 阵列面倾角、阵列中心高度：接触式都是 0
        double Tilt { get { return HasWedge ? WedgeAngle : 0; } }
        double Lift { get { return HasWedge ? WedgeHeight : 0; } }
        [ScriptIgnore] public double ToeX { get { return Gap / 2 + (T - Land) * Math.Tan(Bevel * Math.PI / 180); } }

        /// <summary>截面 y（mm）上工件的 x 范围：焊缝钢板 ±100，平板 ±宽 / 2，锻件 ±√(R² − y²)。</summary>
        public double[] Span(double y)
        {
            double h = IsForging ? Math.Sqrt(Math.Max(0, R * R - y * y)) : Piece == "plate" ? BlockW / 2 : PlateHalf;
            return new[] { -h, h };
        }

        /// <summary>探头 y 能放的范围：焊缝 0 ~ 400，平板 0 ~ 长，锻件 −R ~ R。</summary>
        [ScriptIgnore] public double YMin { get { return IsForging ? -R : 0; } }
        [ScriptIgnore] public double YMax { get { return IsForging ? R : Piece == "plate" ? BlockL : PlateLength; } }

        /// <summary>成像网格（mm）：x0, x1, z0, z1, 步长（展开坐标）。自动：焊缝 x −80 ~ 50（拖探头时画面不跳），平板全宽，锻件全直径；
        /// z 从一个步长到 2T（锻件到 T，只看直射）；步长 T / 400 夹到 0.25 ~ 1 mm、取整到 0.05（19 mm 焊缝 0.25，400 mm 锻件 1.0）。</summary>
        [ScriptIgnore] public double[] Area
        {
            get
            {
                if (!AutoGrid) return new[] { GridX0, GridX1, GridZ0, GridZ1, GridStep };
                double step = Math.Round(Math.Max(0.25, Math.Min(1.0, T / 400)) * 20) / 20, h = IsForging ? R : BlockW / 2;
                return IsWeld ? new[] { -80.0, 50, step, 2 * T, step } : new[] { -h, h, step, IsForging ? T : 2 * T, step };
            }
        }

        /// <summary>单 V 坡口（mm）：左焊趾 → 左钝边上沿 → 左根部 → 右根部 → 右钝边上沿 → 右焊趾。</summary>
        public double[][] Groove()
        {
            double t = ToeX, g = Gap / 2;
            return new[] { new[] { -t, 0.0 }, new[] { -g, T - Land }, new[] { -g, T }, new[] { g, T }, new[] { g, T - Land }, new[] { t, 0.0 } };
        }

        /// <summary>阵元中心（mm，z &lt; 0 在楔块里），阵列中心在 x。阵列面和工件表面成 WedgeAngle，往前（+x）升高。接触式贴在 z = 0。</summary>
        public double[][] ElementsAt(double x)
        {
            double a = Tilt * Math.PI / 180, h = Lift;
            return Enumerable.Range(0, Elements).Select(k => { double s = (k - (Elements - 1) / 2.0) * Pitch; return new[] { x + s * Math.Cos(a), -h - s * Math.Sin(a) }; }).ToArray();
        }

        /// <summary>阵列中心发出、所选波型折射角 angle 的主声线的入射点 x（mm）。和内核 physics.exit_point 同一公式；接触式就是阵列中心 x（SPEC §10.2）。</summary>
        public double ExitX(double angle, double x)
        {
            double s = WC / CW * Math.Sin(angle * Math.PI / 180);
            return x + Lift * s / Math.Sqrt(Math.Max(1e-12, 1 - s * s));
        }

        /// <summary>楔块倾角下面那行灰字：第一临界角（纵波）、第二临界角（横波）、所选波型 0 延时（不偏转）时的自然折射角。</summary>
        public string CriticalNote()
        {
            Func<double, string> deg = r => (r * 180 / Math.PI).ToString("0.0", CultureInfo.InvariantCulture) + "°";
            double s = CW / WC * Math.Sin(WedgeAngle * Math.PI / 180);
            string w = WaveIn == "L" ? "纵波" : "横波";
            return "第一临界角 " + deg(Math.Asin(Math.Min(1, WC / CL))) + " · 第二临界角 " + deg(Math.Asin(Math.Min(1, WC / CT))) + " · "
                + (s < 1 ? w + "自然折射角 " + deg(Math.Asin(s)) : w + "法向超临界，靠偏转 / 柱面波激发");
        }

        /// <summary>楔块截面（mm，闭合，从后壁底角起）。阵列面两端各留 间距 / 2 + 1 mm（p0 后端、p1 前端），后壁在 p0 后 WedgeBack，
        /// 前壁在 max(p1, 楔块入射点) 前 WedgeFront（楔块入射点 = 阵列中心沿阵列面法线打到底面的点，x + H·tanα）：
        /// 切角块 = 矩形斜切掉装探头的左上角（后壁 → 阵列面 → p1 → 平顶 → 前壁，5 边形）；直角梯形 = 阵列面直通前壁顶，没有平顶；
        /// 前斜梯形 = 切角块再把前顶角斜切成矮前鼻（前壁高 1/3）；平顶直块 = 顶面在阵列最高点的矩形（0° 延迟块）。
        /// 楔块不随扇扫终止角拉长（入射点出了前壁只在 Hint 里提示）。接触式：探头外壳（阵列两端各宽出 间距 / 2 + 1 mm、高 12 mm，贴 z = 0）。</summary>
        public double[][] WedgeAt(double x)
        {
            double[][] el = ElementsAt(x);
            double m = Pitch / 2 + 1;
            if (!HasWedge)
            {
                double l = el[0][0] - m, r = el[el.Length - 1][0] + m;
                return new[] { new[] { l, 0.0 }, new[] { l, -ProbeBody }, new[] { r, -ProbeBody }, new[] { r, 0.0 } };
            }
            double a = WedgeAngle * Math.PI / 180, tn = Math.Tan(a);
            double[] p0 = { el[0][0] - Math.Cos(a) * m, el[0][1] + Math.Sin(a) * m }, p1 = { el[el.Length - 1][0] + Math.Cos(a) * m, el[el.Length - 1][1] - Math.Sin(a) * m };
            double xf = Math.Max(p1[0], x + WedgeHeight * tn) + WedgeFront, xb = p0[0] - WedgeBack;
            if (WedgeShape == 3) { double top = Math.Min(p0[1], p1[1]); return new[] { new[] { xb, 0.0 }, new[] { xb, top }, new[] { xf, top }, new[] { xf, 0.0 } }; }
            double zb = p0[1] + WedgeBack * tn;   // 阵列面延长到后壁
            var pts = new List<double[]> { new[] { xb, 0.0 } };
            if (zb < 0) pts.Add(new[] { xb, zb });
            else pts[0] = new[] { p0[0] + p0[1] / tn, 0.0 };   // 后端距太大：阵列面的延长线先碰到底面，后壁没了
            if (WedgeShape == 1) pts.Add(new[] { xf, p0[1] - (xf - p0[0]) * tn });
            else
            {
                pts.Add(p1);
                if (WedgeShape == 2) { pts.Add(new[] { (p1[0] + xf) / 2, p1[1] }); pts.Add(new[] { xf, p1[1] / 3 }); }
                else pts.Add(new[] { xf, p1[1] });
            }
            pts.Add(new[] { xf, 0.0 });
            return pts.ToArray();
        }

        /// <summary>探头 x 能放的范围，只认工件本身：焊缝楔块前端不压过焊趾、后端不出钢板边；平板 / 锻件整个探头在工件上表面（锻件按截面弦宽）。
        /// 和成像范围无关：局部成像（探头在焊缝左边 −30、只框焊缝附近 10 ~ 50）时探头本来就在范围外；原来下限挂在成像范围左沿上，范围一缩探头就被夹过焊缝。</summary>
        [ScriptIgnore] public double MaxX { get { return (IsWeld ? -ToeX : Span(Y)[1]) - WedgeAt(0).Max(p => p[0]); } }
        [ScriptIgnore] public double MinX { get { return Span(Y)[0] - WedgeAt(0).Min(p => p[0]); } }
        public double ClampX(double x) { return Math.Max(MinX, Math.Min(MaxX, x)); }

        /// <summary>展开坐标 (x, z)（mm）→ 过入射点打到它的折射角（0.1° 取整）。和内核 sscan_grid 同一判据（SPEC §1.4）：
        /// g(θ) = 入射点(θ) + z·tanθ − x 在 [A0, A1] 里单调增，界内二分 60 次，界外取最近的端点。</summary>
        public double AngleTo(double x, double z)
        {
            Func<double, double> g = a => ExitX(a, X) + z * Math.Tan(a * Math.PI / 180) - x;
            double lo = A0, hi = A1;
            if (g(lo) >= 0) return Math.Round(lo, 1);
            if (g(hi) <= 0) return Math.Round(hi, 1);
            for (int k = 0; k < 60; k++) { double m = (lo + hi) / 2; if (g(m) > 0) hi = m; else lo = m; }
            return Math.Round((lo + hi) / 2, 1);
        }

        internal static bool Finite(double v) { return !double.IsNaN(v) && !double.IsInfinity(v); }

        /// <summary>结构上不成立的配置（导入时直接拒收，界面上标红）：工件类型、楔块外形 / 材料、阵元数 1 ~ 128、全部数值有限、有楔块时所有阵元端点在楔块里（z &lt; 0）。null = 没问题；否则指出字段。</summary>
        public string Validate()
        {
            if (Array.IndexOf(PieceKeys, Piece) < 0) return "Piece 要是 plate / weld / forging（工件类型）";
            if (WedgeShape < 0 || WedgeShape >= ShapeNames.Length || WedgeMat < 0 || WedgeMat >= WedgeKeys.Length) return "WedgeShape / WedgeMat 超出范围（楔块外形、材料）";
            if (FusionMask > AllViews || SingleView < -1 || SingleView >= ViewNames.Length) return "多视图选择超出 21 个互易视图范围";
            if (Elements < 1 || Elements > 128) return "阵元数要在 1 ~ 128 之间（Elements = " + Elements + "）";
            if (TxCount < 1 || TxCount > 64 || TxStep < 1) return "CTFM 一组 1 ~ 64 个、间隔 ≥ 1（TxCount = " + TxCount + "，TxStep = " + TxStep + "）";
            foreach (FieldInfo f in typeof(WeldSetup).GetFields().Where(k => k.FieldType == typeof(double)))
                if (!Finite((double)f.GetValue(this))) return f.Name + " 不能是 NaN / 无穷大";
            for (int k = 0; k < Flaws.Count; k++)
                foreach (FieldInfo f in typeof(WeldFlaw).GetFields().Where(i => i.FieldType == typeof(double)))
                    if (!Finite((double)f.GetValue(Flaws[k]))) return (Flaws[k].Id.Length > 0 ? Flaws[k].Id : "缺陷 " + (k + 1)) + "：" + f.Name + " 不能是 NaN / 无穷大";
            if (!HasWedge) return null;   // 接触式阵元就在 z = 0
            // 阵元中心 ± 宽度 / 2 沿阵列方向：后端那个阵元的后沿最深
            double a = WedgeAngle * Math.PI / 180, deep = ElementsAt(X).Max(e => Math.Max(e[1] + ElemWidth / 2 * Math.Sin(a), e[1] - ElemWidth / 2 * Math.Sin(a)));
            if (!(deep < 0)) return "阵元伸进钢板了（最深的阵元端点 z = " + deep.ToString("0.###", CultureInfo.InvariantCulture) + " mm）：加大楔块高度或减小倾角";
            return null;
        }

        // 模型树的五个阶段（CIVA 的工艺顺序）；Problem.Stage 用它指回该去改的节点
        internal const int StagePiece = 0, StageProbe = 1, StageFlaws = 2, StageEnv = 3, StageArea = 4;

        /// <summary>参数不合理的原因（null = 没问题）：标红、不发给内核。</summary>
        public string Check() { Problem p = Diagnose(); return p == null ? null : p.Text; }

        /// <summary>同 Check，另外指出该去改哪个节点（模型树标 ⚠，消息抽屉点一下跳过去）。跨阶段的判据记在最常去改的那个节点上。</summary>
        internal Problem Diagnose()
        {
            const int P = StagePiece, B = StageProbe, A = StageArea;
            string v = Validate();
            if (v != null) return new Problem(B, -1, v);   // 界面上只会是「阵元伸进钢板」：数值框挡了 NaN 和越界，读文件时 Validate 不过已经拒收
            if (!(T > 0 && Freq > 0 && Band > 0 && Pitch > 0 && ElemWidth > 0 && AStep > 0 && (!HasWedge || WedgeHeight > 0))) return new Problem(B, -1, "板厚、频率、带宽、阵元间距和宽度、角度步长、楔块高度都要大于 0");
            if (T > (IsWeld ? 100 : 600)) return new Problem(P, -1, (IsForging ? "高度" : "板厚") + "不能超过 " + (IsWeld ? 100 : 600) + " mm");
            if (IsWeld && Land >= T) return new Problem(P, -1, "钝边要小于板厚");
            if (IsForging && !(D >= 20 && D <= 1200)) return new Problem(P, -1, "外径要在 20 ~ 1200 mm 之间");
            if (Piece == "plate" && !(BlockW >= 20 && BlockW <= 1000 && BlockL >= 20 && BlockL <= 2000)) return new Problem(P, -1, "试块宽要在 20 ~ 1000 mm、长在 20 ~ 2000 mm 之间");
            if (HasWedge ? !(A0 >= 0 && A1 <= 89) : !(A0 >= -89 && A1 <= 89)) return new Problem(B, -1, HasWedge ? "扇扫角度要在 0° ~ 89° 之间" : "扇扫角度要在 −89° ~ 89° 之间");
            if (!(A0 < A1)) return new Problem(B, -1, "扇扫起始角要小于终止角");
            if (AStep > A1 - A0) return new Problem(B, -1, "扇扫角度步长太大");
            if (HasWedge && WC / CW * Math.Sin(A1 * Math.PI / 180) >= 1) return new Problem(B, -1, "终止角太大：楔块里超过临界角");   // 只拦楔块内超临界；楔角过第一临界角时偏转 / 柱面波仍能激发折射纵波
            if (!(WedgeFront >= 0 && WedgeBack >= 0)) return new Problem(B, -1, "楔块前端距、后端距不能小于 0");
            if (!(Y >= YMin && Y <= YMax)) return new Problem(B, -1, "探头 y 要在工件上（" + YMin + " ~ " + YMax + " mm）");
            if (MinX > MaxX) return new Problem(B, -1, IsWeld ? "探头放不下：楔块比焊趾到钢板边还宽" : "探头放不下：比工件这个截面还宽");
            if (Elements * Pitch > 120) return new Problem(B, -1, "阵列太长");
            if (ElemWidth > Pitch) return new Problem(B, -1, "阵元宽度不能大于间距");
            if (Ctfm && TxCount > Elements) return new Problem(B, -1, "CTFM 一组 " + TxCount + " 个比探头的 " + Elements + " 个阵元多");
            double[] g = Area;
            if (!(g[0] < g[1] && g[2] >= 0 && g[2] < g[3] && g[3] <= 2 * T + 1e-9)) return new Problem(A, -1, "成像范围：x 起点要小于终点，z 在 0 ~ 2T 之间、起点小于终点");
            if (!(g[4] >= 0.05 && g[4] <= 5)) return new Problem(A, -1, "成像网格步长要在 0.05 ~ 5 mm 之间");
            if (((g[1] - g[0]) / g[4] + 1) * ((g[3] - g[2]) / g[4] + 1) > 4e6) return new Problem(A, -1, "成像网格太密（超过 400 万像素）：加大步长或缩小范围");
            for (int k = 0; k < Flaws.Count; k++)
            {
                WeldFlaw f = Flaws[k];
                if (!f.On) continue;
                string e;
                if ((f.Type == "polyline" || f.Type == "polygon") && f.Polyline(out e) == null) return new Problem(StageFlaws, k, f.Id + "：" + e);
                double[][] pg;
                if (f.Type == "polygon" && (pg = f.Polyline(out e)) != null && (e = WeldFlaw.PolygonFault(pg)) != null) return new Problem(StageFlaws, k, f.Id + "：" + e);
                if (!f.Point && f.Y1 < f.Y0) return new Problem(StageFlaws, k, f.Id + "：沿焊缝范围起点大于终点");
                if (f.Type == "notch" && f.Size >= T) return new Problem(StageFlaws, k, f.Id + "：刻槽深度要小于板厚");
                if (f.Point && !(Length > 0)) return new Problem(StageFlaws, k, f.Id + "：" + f.KindName + "是点状缺陷，探头阵元长度要大于 0");
                double[] zr = f.ZRange(T);
                if (zr[0] < -1e-9 || zr[1] > T + 1e-9)   // 内核按无限大平板算：伸出上表面 / 底面的缺陷照样有回波，图上会出板内的假指示
                    return new Problem(StageFlaws, k, f.Id + "：伸出工件了（z " + zr[0].ToString("0.##", CultureInfo.InvariantCulture) + " ~ " + zr[1].ToString("0.##", CultureInfo.InvariantCulture) + " mm，" + (IsForging ? "高度" : "板厚") + " " + T.ToString("0.##", CultureInfo.InvariantCulture) + " mm）");
            }
            return CalibrationResolver.Block(this);   // 绑了标定档案：快照坏了、探头和档案对不上都不算（不把旧实测谱挪到别的探头上）
        }

        // ---------------- 真机标定档案（CalibrationProfile.cs）：绑定、解除 ----------------

        /// <summary>绑定一份档案：探头换成档案里的（阵元、间距、宽度、长度、名义 f0 / bw、有无楔块、楔块倾角 / 高度 / 材料，有楔块时主波型 = 档案的波型），
        /// 工程里存原始字节的 Base64 快照和 SHA-256，最低读取器版本记成本版。探头位置、工件、缺陷不动。</summary>
        internal void Bind(CalibrationProfile p)
        {
            Cal = p;
            CalError = null;
            Calibration = Convert.ToBase64String(p.Bytes);
            CalibrationSha256 = p.Sha256;
            MinReader = ReaderVersion;
            Elements = p.Elements; Pitch = p.Pitch * 1e3; ElemWidth = p.Width * 1e3; Length = p.Elevation * 1e3;
            Freq = p.F0 / 1e6; Band = p.Bw * 100;
            if (HasWedge != p.HasWedge) SetWedge(p.HasWedge);
            if (p.HasWedge)
            {
                WedgeAngle = p.WedgeDeg; WedgeHeight = p.Height * 1e3; Wave = p.ScopeMode;
                int k = p.WedgePreset(WedgeKeys, WedgeCl);
                if (k >= 0) WedgeMat = k;   // 预设里没有这种楔块：留着，Block 写原因
            }
            // TFM 发法跟着档案盲测考过的走（现场单阵元标、CTFM 考，回放就该是那个 CTFM）：当前的考过就留着；档案一个都没考过就不动（照算、标未验证）
            if (p.TxPlans.Length > 0 && !p.TxPlans.Any(t => t[0] == TxCount && t[1] == TxStep)) { TxCount = p.TxPlans[0][0]; TxStep = p.TxPlans[0][1]; }
            X = ClampX(X);
        }

        /// <summary>解除绑定：回名义仿真（高斯谱、虚拟 Φ2 参考孔、散斑档位、信噪比开关），探头参数留着。</summary>
        internal void Unbind() { Cal = null; CalError = null; Calibration = CalibrationSha256 = ""; MinReader = 0; }

        /// <summary>读工程后解开标定快照：Base64 → 原始字节，SHA-256 和记录的一致、档案合格才绑上；不然工程照常打开，CalError 写原因（不能按标定算，可以解除）。</summary>
        void OpenSnapshot()
        {
            Calibration = Calibration ?? "";
            CalibrationSha256 = CalibrationSha256 ?? "";
            if (Calibration.Length == 0) return;
            byte[] b;
            try { b = Convert.FromBase64String(Calibration); }
            catch (FormatException) { CalError = "工程里的标定快照不是 Base64"; return; }
            if (CalibrationProfile.Hash(b) != CalibrationSha256) { CalError = "工程里的标定快照和记录的 SHA-256 不符（文件被改过）"; return; }
            string why;
            Cal = CalibrationProfile.Parse(b, out why);
            if (Cal == null) CalError = "工程里的标定快照不合格：" + why;
        }

        // ---------------- 缺陷表的编辑（模型树：新增 / 复制；属性面板：换类型） ----------------

        /// <summary>下一个缺陷编号：现有「#n …」里最大的 n + 1。</summary>
        int NextFlawNumber() { return Flaws.Select(x => { int v; return int.TryParse(x.Id.TrimStart('#').Split(' ')[0], out v) ? v : 0; }).DefaultIfEmpty(0).Max() + 1; }

        /// <summary>新增一个缺陷（kind = WeldFlaw.Kinds 下标），加在最后：x = 0、半板厚，沿焊缝以探头 y 为中心 ±20 mm（点状缺陷中心就在探头 y，正好在截面里）。</summary>
        internal WeldFlaw AddFlaw(int kind)
        {
            var f = new WeldFlaw { Id = "#" + NextFlawNumber() + " " + WeldFlaw.KindNames[kind], X = 0, Z = Math.Round(T / 2, 1), Width = 0.5, Bottom = true, Vertices = "-1,8; 0,10; 0.5,12" };
            Shape(f, kind, Y, false);
            Flaws.Add(f);
            return f;
        }

        /// <summary>复制第 k 个缺陷（参数一样，编号接着最大的），加在最后。</summary>
        internal WeldFlaw CopyFlaw(int k)
        {
            WeldFlaw f = Flaws[k].Copy();
            int sp = f.Id.IndexOf(' ');
            f.Id = "#" + NextFlawNumber() + (f.Id.StartsWith("#") && sp > 0 ? f.Id.Substring(sp) : " " + f.Id);
            Flaws.Add(f);
            return f;
        }

        /// <summary>换缺陷类型（属性面板「类型」下拉）：编号、位置不变，尺寸、角度换成这种缺陷的默认；点状 ↔ 线状时沿焊缝范围换算（点状取原范围中点，线状取中心 ±20 mm）。
        /// 名字是自动起的（「#5 横通孔」）跟着改，用户起的（「#1 未熔合」）不动。</summary>
        internal void Retype(WeldFlaw f, int kind)
        {
            if (f.Type == WeldFlaw.Kinds[kind]) return;
            string old = f.KindName;
            Shape(f, kind, f.Point ? f.Y0 : (f.Y0 + f.Y1) / 2, !f.Point);
            if (f.Id.EndsWith(" " + old)) f.Id = f.Id.Substring(0, f.Id.Length - old.Length) + WeldFlaw.KindNames[kind];
        }

        // 类型和这种缺陷的默认尺寸、角度；沿焊缝范围按中心 y 定（keepRange：原来就是线状，范围不动）。
        // 多边形空腔：从折线换过来、顶点又围得成多边形就沿用，否则在 (X, Z) 周围给一个约 3 × 2.7 mm 的五边形
        void Shape(WeldFlaw f, int kind, double y, bool keepRange)
        {
            string type = WeldFlaw.Kinds[kind], old = f.Type, e;
            f.Type = type;
            f.Size = type == "crack" || type == "fbh" ? 3 : type == "notch" ? 2 : 1;
            f.Angle = type == "fbh" ? 0 : 90;
            if (f.Point) { f.Y0 = y; f.Y1 = Math.Min(YMax, y + 20); }   // 点状只用 Y0（中心）
            else if (!keepRange) { f.Y0 = Math.Max(YMin, y - 20); f.Y1 = Math.Min(YMax, y + 20); }
            if (type != "polygon" || old == "polyline" && f.Polyline(out e) != null) return;
            double[] dx = { -1.5, 0.3, 1.5, 0.9, -1.1 }, dz = { -0.8, -1.4, -0.3, 1.3, 1.0 };
            Func<double, string> mm = v => Math.Round(v, 2).ToString(CultureInfo.InvariantCulture);
            f.Vertices = string.Join("; ", dx.Select((d, i) => mm(f.X + d) + "," + mm(f.Z + dz[i])));
        }

        /// <summary>不拦仿真的提示（橙字）：扇扫终止角那条主声线的入射点出了楔块底面前端（楔块不跟着拉长）。null = 没有。</summary>
        public string Hint()
        {
            if (!HasWedge) return null;
            double over = ExitX(A1, X) - WedgeAt(X).Max(p => p[0]);
            return over > 0.05 ? "终止角 " + A1.ToString("0.#", CultureInfo.InvariantCulture) + "° 的入射点在楔块前端外 " + over.ToString("0.0", CultureInfo.InvariantCulture) + " mm" : null;
        }

        // ---------------- 内核作业（SI，undt_api.h） ----------------

        static readonly string[] ModeKeys = { "sscan", "tfm", "multiview_tfm", "beam_field" };

        UndtFlaw FlawJob(WeldFlaw f, out double[] vertices)
        {
            vertices = null;
            var d = new UndtFlaw { x = f.X / 1e3, z = f.Z / 1e3, y0 = f.Y0 / 1e3, y1 = f.Y1 / 1e3, tip_diffraction = f.Tip ? 1 : 0 };
            string e;
            switch (f.Type)
            {
                case "sdh": d.type = UndtNative.FlawSdh; d.radius = f.Size / 1e3; break;
                case "pore": d.type = UndtNative.FlawPore; d.radius = f.Size / 1e3; d.y1 = d.y0; break;   // y0 = 球心 y
                case "fbh": d.type = UndtNative.FlawFbh; d.length = f.Size / 1e3; d.angle_deg = f.Angle; d.y1 = d.y0; break;   // length = 直径，y0 = 圆盘中心 y
                case "crack": d.type = UndtNative.FlawCrack; d.length = f.Size / 1e3; d.angle_deg = f.Angle; break;   // n_pts = 0：内核按 c_wave / f0 / 16 定面元
                case "polyline":
                case "polygon":   // 内核按有向面积自己定外法向，顶点顺逆时针都行
                    d.type = f.Type == "polygon" ? UndtNative.FlawPolygon : UndtNative.FlawPolyline;
                    vertices = f.Polyline(out e).SelectMany(p => new[] { p[0] / 1e3, p[1] / 1e3 }).ToArray();
                    d.n_vertices = vertices.Length / 2;
                    break;
                case "notch":
                    double mouth = f.Bottom ? T : 0;
                    d.type = UndtNative.FlawNotch; d.z_mouth = mouth / 1e3; d.z_tip = (f.Bottom ? mouth - f.Size : f.Size) / 1e3; d.width = f.Width / 1e3; break;
            }
            return d;
        }

        /// <summary>发给内核的作业。mode：sscan / tfm / multiview_tfm / beam_field；display：envelope / rf（只有 sscan）。网格按 Area（自动时声场步长至少 0.5 mm）。
        /// 采样率给 0（内核按探头频带自动选，SPEC §5）、采集窗起点给 −1（自动裁掉最早回波之前那段，SPEC §10.3）；电子噪声的 noise_rms 要等参考孔算完才知道，后台填。</summary>
        public UndtRequest Job(string mode, string display = "envelope")
        {
            double[] g = Area;
            double step = mode == "beam_field" && AutoGrid ? Math.Max(0.5, g[4]) : g[4], z0 = AutoGrid ? step : g[2];
            int[] on = Enumerable.Range(0, Flaws.Count).Where(k => Flaws[k].On).ToArray();
            var q = new UndtRequest { Mode = mode, Part = MaterialKeys[Material], Wedge = WedgeKeys[WedgeMat], Speckle = SpeckleKeys[Speckle], Index = on, Ids = on.Select(k => Flaws[k].Id).ToArray() };
            q.Flaws = new UndtFlaw[on.Length];
            q.Vertices = new double[on.Length][];
            for (int i = 0; i < on.Length; i++) q.Flaws[i] = FlawJob(Flaws[on[i]], out q.Vertices[i]);
            q.Job = new UndtJob
            {
                mode = Array.IndexOf(ModeKeys, mode), display = display == "rf" ? 1 : 0, wave = WaveIn == "L" ? 0 : 1, all_modes = AllModes ? 1 : 0,
                view_mask = mode == "multiview_tfm" ? (Single < 0 ? FusionMask & LegalViews : ActiveViews) : 0,
                backwall = Backwall ? 1 : 0, has_wedge = HasWedge ? 1 : 0, has_reverb = HasWedge && Reverb ? 1 : 0, has_ascan = 1, has_focus = 1,
                probe = new UndtProbe
                {
                    n_el = Elements, n_seg = 1, miller_pursey = 1, pitch = Pitch / 1e3, width = ElemWidth / 1e3, f0 = Freq * 1e6, bw = Band / 100,
                    wedge_deg = Tilt, height = Lift / 1e3, x_center = X / 1e3, elevation = Length / 1e3, y = Y / 1e3,
                },
                T = T / 1e3, roughness = Roughness / 1e6, reverb_db = ReverbDb, fs = 0, t0 = -1,
                grid_x0 = g[0] / 1e3, grid_x1 = g[1] / 1e3, grid_z0 = z0 / 1e3, grid_z1 = g[3] / 1e3, grid_step = step / 1e3,
                ang0 = A0, ang1 = A1, dang = AStep, focus_depth = Focus / 1e3, ascan_angle = Angle,
            };
            // 绑了标定档案（声场除外：S_cal 是双程整链响应，没有单程发射谱，声场照旧按名义谱）：内核走 v4 标定模式 —— 档案的采样率、连续衰减和 η_eff
            // （Compute 查完预设再覆盖）、档案的等效噪底直接注入一次（不按参考孔缩放）、不加楔块混响（档案没标定混响）；子线源数、P 波指向性同档案
            if (Cal != null) { q.Cl = Cal.Cl; q.Ct = Cal.Ct; q.Rho = Cal.Rho; }   // 工件声速、密度是材料量：声场（名义谱）也用档案的，和 CL / CT 同一套
            CalibrationState cal = Cal != null && mode != "beam_field" ? CalibrationResolver.Resolve(this, mode) : null;
            if (cal != null && cal.Block == null)
            {
                q.Cal = cal;
                q.Job.fs = cal.Fs;
                q.Job.has_reverb = 0;
                q.Job.has_noise = cal.NoiseRms > 0 ? 1 : 0;
                q.Job.noise_rms = cal.NoiseRms;
                q.Job.probe.n_seg = Cal.NSeg;
                q.Job.probe.miller_pursey = Cal.MillerPursey ? 1 : 0;
            }
            else if (Noise) q.SnrDb = SnrDb;
            if (Ctfm && (mode == "tfm" || mode == "multiview_tfm")) { q.TxCount = TxCount; q.TxStep = TxStep; }
            return q;
        }

        /// <summary>固定增益的参考（0 dB）：探头放在原点（局部坐标，和探头 x / y 无关），所选波型 60° 声线（接触式 0°，都夹进扇扫范围）上深 min(聚焦深度, 0.8T) 的 Φ2 横通孔；
        /// 网格只取孔周 ±3 mm（以孔为中心、步长同主网格），纯单波型，无散斑、底面、粗糙度、噪声、混响。
        /// 参考件厚取 max(T, 2·深 + 10)：缺陷经底面的半跨回波（L → LL）在 0° 直射图上落在 z ≈ T，T = 19.05、孔深 15 时比孔本身还强 7 dB、正好进了 ±3 mm 窗口
        /// （实测接触式 TFM 峰在窗口下沿 18 mm）；斜楔块的参考值实测只变 ≤ 0.03 dB。</summary>
        public UndtRequest ReferenceJob(string mode)
        {
            var s = Copy();
            s.Unbind();   // 虚拟参考孔只属于名义模式（标定模式的 0 dB 是档案里冻结的实测参考幅值，不算它）
            s.AllModes = s.Backwall = s.Reverb = s.Noise = false;
            s.Speckle = 0;
            s.Roughness = 0;
            s.X = s.Y = 0;
            // 各模态共用主波型默认融合图上的参考孔峰值；接触式只用直射 L-L：探头正下方 L-LL 视图各深度同一时刻（竖成一条），没有深度峰
            s.FusionMask = 0; s.SingleView = HasWedge ? -1 : 0;
            // 内核实际扫到的最后一个角是 np.arange(A0, A1 + 步长/2, 步长) 的末项（A1 ± 半步），不一定是 A1；参考声线夹进 [A0, 末项] 并离两端 1e-6°
            // （正好在扇区边上的像素会被舍入判到扇区外：59.8° ~ 60.2° 这种窄扇扫里扇区内只有孔心那一个像素）
            double aEnd = A0 + (Math.Ceiling((A1 + AStep / 2 - A0) / AStep) - 1) * AStep;   // 同 engine np_arange 的个数 ceil((stop − start) / step)
            double a = Math.Max(A0 + 1e-6, Math.Min(aEnd - 1e-6, HasWedge ? 60 : 0)), d = Math.Min(Focus, 0.8 * T), hx = s.ExitX(a, 0) + d * Math.Tan(a * Math.PI / 180);
            s.T = Math.Max(T, 2 * d + 10);
            s.AutoGrid = false; s.GridStep = Area[4];   // 步长同主网格（加厚后自动步长会变）；范围下面另给
            s.Angle = a;
            s.Flaws = new List<WeldFlaw> { new WeldFlaw { Id = "参考孔", Type = "sdh", X = hx, Z = d, Size = 1, Y0 = -1, Y1 = 1 } };
            UndtRequest q = s.Job(mode);
            // 孔心（在标定声线上）一定是网格点：±3 mm 放宽到步长的整数倍。原来 hx ± 3 在 2 mm 步长下是 hx − 3、−1、+1、+3，孔心不在网格上，
            // 窄扇扫时扇区里一个像素都没有（内核报「网格与成像区域没有交集」，固定增益和电子噪声就悄悄没了）。步长整除 3 mm、孔深 ≥ 3 mm 时（默认 0.25 mm、15 mm）网格和原来一样
            double st = s.GridStep;
            int nx = Math.Max(1, (int)Math.Ceiling(3 / st - 1e-9)), nz = Math.Min(nx, (int)Math.Floor(d / st + 1e-9));
            q.Job.grid_x0 = (hx - nx * st) / 1e3; q.Job.grid_x1 = (hx + nx * st) / 1e3;
            q.Job.grid_z0 = (d - nz * st) / 1e3; q.Job.grid_z1 = (d + nx * st) / 1e3;
            return q;
        }

        /// <summary>参考值的缓存键：参考作业里发给内核的全部数值（探头已放在原点，不含 x / y）+ 工件、楔块材料。</summary>
        public string ReferenceKey(string mode)
        {
            UndtRequest q = ReferenceJob(mode);
            return q.Mode + " " + q.Part + " " + q.Wedge + " " + Fields(q.Job) + " " + Fields(q.Flaws[0]) + " tx " + q.TxCount + "/" + q.TxStep;   // 参考孔按同样的发法算
        }

        static string Fields(object o)
        {
            // GetFields 的顺序不保证（别处先按名字取过字段后会变，实测 Marshal.OffsetOf 之后就换了）：按声明顺序排
            return string.Join(",", o.GetType().GetFields().OrderBy(f => f.MetadataToken).Select(f =>
                f.FieldType.IsValueType && !f.FieldType.IsPrimitive ? Fields(f.GetValue(o)) : Convert.ToString(f.GetValue(o), CultureInfo.InvariantCulture)));
        }

        // ---------------- 焊缝配置文件（.utweld，JSON） ----------------

        // 工程文件：.undt（JSON，就是 WeldSetup）；旧版桌面端存的 .utweld 是同一格式，直接能读
        public const string Ext = ".undt", LegacyExt = ".utweld";

        /// <summary>某种工件（plate / weld / forging）的示例工程：默认参数 + 演示缺陷（焊缝 4 个典型缺陷、平板横通孔、锻件平底孔和气孔）。</summary>
        public static WeldSetup New(string piece)
        {
            var s = new WeldSetup();
            s.ApplyPiece(piece);
            return s;
        }

        /// <summary>空白工程：同 New 的工件、探头和其余默认参数，没有缺陷（用户自己在模型树上 ＋）、没有晶粒散斑。</summary>
        public static WeldSetup NewBlank(string piece)
        {
            WeldSetup s = New(piece);
            s.Flaws.Clear();
            s.Speckle = 0;   // 空白工程从干净的截面起手（只有底面回波）；示例工程照旧「中」档散斑
            return s;
        }

        [ScriptIgnore] public string PieceName { get { int i = Array.IndexOf(PieceKeys, Piece); return i >= 0 ? PieceNames[i] : Piece; } }

        public void Save(string path) { File.WriteAllText(path, UndtJson.Write(this), new System.Text.UTF8Encoding(false)); }

        /// <summary>读工程；不抛异常：成功返回 null 并给出 s，失败返回原因（s 为 null）。</summary>
        public static string TryLoad(string path, out WeldSetup s)
        {
            s = null;
            try { s = Load(path); return null; }
            catch (InvalidDataException ex) { return ex.Message; }
            catch (IOException ex) { return "读不了：" + ex.Message; }
            catch (UnauthorizedAccessException ex) { return "读不了：" + ex.Message; }
        }

        /// <summary>读工程；文件里没有的字段用默认值（旧 .utweld：对接焊缝、有楔块、切角块、Rexolite、自动成像范围）。格式不对、结构上不成立（Validate）抛 InvalidDataException（原因指出字段），调用方保留原工程。</summary>
        public static WeldSetup Load(string path)
        {
            WeldSetup s;
            try { s = UndtJson.Read<WeldSetup>(File.ReadAllText(path)); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            { throw new InvalidDataException("不是 UNDT 工程文件：" + ex.Message); }   // 1e400 这种数解析时溢出
            if (s != null && s.MinReader > ReaderVersion)
                throw new InvalidDataException("这个工程要新版 UNDT Sim 才能打开（要求工程读取器 ≥ " + s.MinReader + "，本程序是 " + ReaderVersion + "）");
            if (s == null || s.Flaws == null || s.Flaws.Any(f => f == null || Array.IndexOf(WeldFlaw.Kinds, f.Type) < 0)) throw new InvalidDataException("不是 UNDT 工程文件");
            if (s.Wave != "T" && s.Wave != "L") throw new InvalidDataException("工程参数不对：Wave 要是 \"T\" 或 \"L\"");
            foreach (WeldFlaw f in s.Flaws) { f.Id = f.Id ?? ""; f.Vertices = f.Vertices ?? ""; }
            string bad = s.Validate();
            if (bad != null) throw new InvalidDataException("工程参数不对：" + bad);
            s.Material = Math.Max(0, Math.Min(MaterialKeys.Length - 1, s.Material));
            s.Speckle = Math.Max(0, Math.Min(SpeckleKeys.Length - 1, s.Speckle));
            s.OpenSnapshot();
            return s;
        }
    }
}
