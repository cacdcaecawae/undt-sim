// 标定详情（顶栏标定胶囊、标定 ▾ → 当前标定详情…）：档案按 system / material 两节分两栏（各带编号、节 SHA-256、状态灯），
// 左栏系统（采集、整链响应、噪底、幅值参考、体检），右栏材料（声速、衰减、η_eff、批次对比）、验证域、身份；
// 下面是当前工况的可信状态（外推 / 未验证逐条）、留出盲测对照表和参考孔自回放；可以在这里解除标定。只读：档案是工程里的不可变快照，界面上不改它。
// 两栏排：1366×768 上整张约 710 px 高放得下（任务栏以上 728 px；一栏排要 ~1100 px）。
using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    sealed class CalibrationSheet : Sheet
    {
        internal readonly RButton UnbindButton;
        internal readonly TableLayoutPanel Table;      // 盲测对照表 + 参考孔自回放（测试看行）
        internal readonly Label State;                 // 当前工况那几行（测试看字）

        public CalibrationSheet(CalibrationState c, Action unbind) : base("标定详情", Theme.Px(700))
        {
            CalibrationProfile p = c.Profile;
            HeadLeft.Controls.Add(new Label { Text = p.Id, AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(Theme.Px(8), Theme.Px(3), 0, 0) });

            int cw = (W - Theme.Px(24)) / 2;
            var cols = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, cw + Theme.Px(24)));
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, cw));
            string mhz(double hz) { return Num(hz / 1e6) + " MHz"; }
            string st(string s) { return CalibrationProfile.StatusName(s); }
            string src(string s) { return s == "fit" ? "实测" : s == "handbook" ? "手册" : s == "fixed_prior" ? "先验" : s ?? ""; }

            // ---- 左栏：system（随探头和仪器走）
            string kind = p.RefKind == null ? null : Array.IndexOf(WeldFlaw.Kinds, p.RefKind) >= 0 ? WeldFlaw.KindNames[Array.IndexOf(WeldFlaw.Kinds, p.RefKind)] : p.RefKind;
            bool checkBad = new[] { p.Linearity, p.Timing }.Any(k => k != null && !k.Passed), checkNone = p.Linearity == null && p.Timing == null;
            cols.Controls.Add(Stack(
                Section("系统 system", p.SysStatus, p.SystemId, p.SystemSha),
                Group(cw, "采集", Light(p.AcqStatus), st(p.AcqStatus),
                    "探头", p.ProbeId,
                    "阵列", p.Elements + " 阵元 × " + Num(p.Pitch * 1e3) + " mm · " + (p.HasWedge ? (p.WedgeName.Length > 0 ? p.WedgeName : "cL " + Num(p.WedgeCl) + " m/s") + " " + Num(p.WedgeDeg) + "°" : "接触式"),
                    "名义 f0", mhz(p.F0) + " · 带宽 " + Num(p.Bw * 100) + " %",
                    "采样 / 增益", mhz(p.Fs) + " · 参考增益 " + Num(p.RefGainDb) + " dB · 平均 " + p.Averaging + " 帧" + (p.BadChannels > 0 ? " · 坏收发对 " + p.BadChannels : ""),
                    "系统零点", p.TZero != null ? Num(Math.Round(p.TZero.Value * 1e9, 1)) + " ns" + (p.TZeroSigma != null ? " ± " + Num(Math.Round(p.TZeroSigma.Value * 1e9, 1)) : "") + "（已在 S_cal 相位里）" : "没标（" + st(p.TZeroStatus) + "）"),
                Group(cw, "整链响应 S_cal", Light(p.ChainStatus), st(p.ChainStatus),
                    "频点", p.F.Length + " 个，" + Num(p.F[0] / 1e6) + " ~ " + mhz(p.F[p.F.Length - 1]),
                    "验证频带", Num(Math.Round(p.Band[0] / 1e6, 2)) + " ~ " + Num(Math.Round(p.Band[1] / 1e6, 2)) + " MHz · 插值延时 " + Num(Math.Round(p.Delay * 1e6, 3)) + " µs"),
                Group(cw, "噪底", Light(p.NoiseStatus), st(p.NoiseStatus),
                    "等效 rms", (p.NoiseRms != null ? Num(Math.Round(p.NoiseRms.Value, 3)) + " 计数" : "无") + "（参考增益下" + (p.EquivGainDb != null ? "，估自 " + Num(p.EquivGainDb.Value) + " dB 档" : "") + "）",
                    "各增益档", p.NoiseGains.Length == 0 ? "没有原地重复帧" : string.Join(" · ", p.NoiseGains.Select((g, i) => Num(g) + " dB " + Num(Math.Round(p.NoiseByGain[i], 3)))) + " 计数"),
                Group(cw, "幅值参考", Light(p.RefStatus), st(p.RefStatus),
                    "实测参考孔", p.RefId + " = " + Num(p.Amplitude) + " 计数（0 dB）",
                    "反射体", kind == null ? "档案没带几何" : kind + " Φ" + Num(p.RefSize * 1e3) + " mm" + (p.RefCenter != null ? "，深 " + Num(p.RefCenter[1] * 1e3) + " mm" : "") + (p.RefMaterialId.Length > 0 ? " · 材料 " + p.RefMaterialId : ""),
                    "读法", p.ReadingOperator + " · " + p.ReadingView,
                    "%FSH", p.HasFsh ? "档案带映射，本版不显示（映射格式未定）" : "没有台架实测映射，不显示"),
                Group(cw, "体检", checkBad ? Theme.Red : checkNone ? Theme.Muted : Theme.Green, checkBad ? "有不合格项" : checkNone ? "没做" : "合格",
                    "增益线性", p.Linearity == null ? "没做" : p.Linearity.Text,
                    "延迟窗对时", p.Timing == null ? "没做" : p.Timing.Text)), 0, 0);

            // ---- 右栏：material（随工件走）、验证域、身份
            CalibrationProfile.ModeAtt l, t;
            p.Modes.TryGetValue("L", out l);
            p.Modes.TryGetValue("T", out t);
            Func<CalibrationProfile.ModeAtt, string> att = m => m == null ? "—" : Num(Math.Round(m.AlphaNp, 3)) + " Np/m @ " + mhz(m.FRef) + "（" + st(m.AlphaStatus) + " · " + CalibrationProfile.MethodName(m.Method) + "）";
            Func<string, string> vel = w =>
            {
                CalibrationProfile.Velocity v;
                return !p.Velocities.TryGetValue(w, out v) ? "—" : Num(Math.Round(v.Value, 1)) + (v.Sigma != null ? " ± " + Num(Math.Round(v.Sigma.Value, 1)) : "") + " m/s（" + src(v.Source) + "）";
            };
            CalibrationProfile.ModeAtt main = p.ScopeMode == "T" ? t : l;
            string batch = p.BatchVerdict == null ? "同批一步标定（参考试块就是这批材料）"
                : (p.BatchVerdict == "different" ? "和参考试块 " + p.BatchRef + " 不同批" : p.BatchVerdict == "consistent" ? "和参考试块 " + p.BatchRef + " 一致" : "和参考试块 " + p.BatchRef + " 比不出来")
                  + (p.BatchDc != null ? "（声速 " + Pct(p.BatchDc.Value) + (p.BatchDa != null ? "、衰减 " + Pct(p.BatchDa.Value) : "") + "）" : "");
            cols.Controls.Add(Stack(
                Section("材料 material", p.MbStatus, p.MaterialId, p.MaterialSha),
                Group(cw, "材料参数", Light(p.MbStatus), st(p.MbStatus),
                    "名称 / 批次", (p.MaterialName.Length > 0 ? p.MaterialName + " · " : "") + p.Batch,
                    "纵波声速", vel("L"),
                    "横波声速", vel("T"),
                    "纵波 α", att(l),
                    "横波 α", att(t),
                    "频率指数 n", main == null ? "—" : Num(main.N) + "（" + st(main.NStatus) + "）",
                    "η_eff", (p.EtaUsed != null ? Num(p.EtaUsed.Value) + " /m" : "无") + "（" + st(p.EtaStatus) + "）",
                    "批次对比", batch),
                Group(cw, "验证域", Light(p.Release), st(p.Release),
                    "波型 · 读法", p.ScopeMode + " 波 · " + p.ImagingKind.ToUpperInvariant() + " " + p.ImagingView,
                    "往返声程", Num(Math.Round(p.PathM[0] * 1e3, 1)) + " ~ " + Num(Math.Round(p.PathM[1] * 1e3, 1)) + " mm · 折射角 " + Num(Math.Round(p.AnglesDeg[0], 1)) + "° ~ " + Num(Math.Round(p.AnglesDeg[1], 1)) + "°",
                    "反射体", string.Join("、", p.FlawTypes.Select(k => k == "backwall" ? "底面" : Array.IndexOf(WeldFlaw.Kinds, k) >= 0 ? WeldFlaw.KindNames[Array.IndexOf(WeldFlaw.Kinds, k)] : k))
                        + (p.FlawSize != null ? " · 孔径 Φ" + Num(p.FlawSize[0] * 1e3) + " ~ " + Num(p.FlawSize[1] * 1e3) + " mm" : ""),
                    "门限", "孔 ±" + Num(p.HoleTol) + " · 背景 ±" + Num(p.BgTol) + " dB（" + (p.RemountSd != null ? "重耦合散差 " + Num(Math.Round(p.RemountSd.Value, 2)) + " dB" : "下限") + "）"),
                Group(cw, "身份", Light(p.Release), st(p.Release),
                    "发布", p.Release == "validated" ? "已验证（留出盲测在门限里、体检合格）" : "研究用（盲测没全过或没做，或体检不合格）",
                    "工具 / 契约", p.Tool + " · " + p.Contract,
                    "SHA-256", p.Sha256.Substring(0, 16) + "…")), 1, 0);
            Add(cols, Theme.Px(6));

            // 当前工况：在验证域里就一句；不然逐条写外推 / 未验证（最多 4 条，其余在消息抽屉）
            var notes = c.Notes.Where(n => n.Level >= 1).Select(n => n.Text).ToList();
            State = new Label { AutoSize = true, MaximumSize = new Size(W, 0), ForeColor = c.Quantitative ? Theme.Label : Theme.Orange, Margin = Padding.Empty };
            State.Text = c.Block != null ? "不能按标定算：" + c.Block.Text
                : notes.Count == 0 ? "在验证域里：读数是定量结果（相对实测参考孔 dB）"
                : string.Join("\n", notes.Take(4).Select(n => "● " + n)) + (notes.Count > 4 ? "\n（另有 " + (notes.Count - 4) + " 条，见「消息」）" : "");
            if (c.Block != null) State.ForeColor = Theme.Red;
            Add(Title("当前工况 · " + c.Chip), Theme.Px(2));
            Add(State, Theme.Px(4));

            Add(Title("留出盲测与参考孔自回放（冻结参数后，和简单基线同一读法对照）"), Theme.Px(8));
            Table = Results(p);
            Add(Table, Theme.Px(4));

            var close = new RButton { Text = "关闭", FillColor = Theme.Accent, DialogResult = DialogResult.OK };
            UnbindButton = new RButton { Text = "解除标定", FillColor = Theme.Fill, TextColor = Theme.Red };
            UnbindButton.Click += (s, e) => { Close(); unbind(); };   // 先关窗再重算，工作台不在模态框后面刷
            AddButtons(close, UnbindButton);
            AcceptButton = CancelButton = close;
        }

        static string Num(double v) { return Theme.Num(v, "0.###"); }
        static string Pct(double v) { return Theme.Num(v * 100, "+0.##;-0.##") + " %"; }

        static Label Title(string text) { return new Label { Text = text, AutoSize = true, Font = Theme.Bold, ForeColor = Theme.Text, Margin = Padding.Empty }; }

        // 状态灯：已辨识 / 已验证绿，表观值 / 低于检出 / 研究用橙，杂波污染红，先验 / 未辨识灰
        static Color Light(string status)
        {
            switch (status)
            {
                case "identified": case "validated": return Theme.Green;
                case "apparent_only": case "below_detection": case "research_only": return Theme.Orange;
                case "clutter_contaminated": return Theme.Red;
                default: return Theme.Muted;
            }
        }

        static Control Stack(params Control[] groups)
        {
            var s = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            s.Controls.AddRange(groups);
            return s;
        }

        // 一节的抬头：「● 系统 system 状态」+ 下一行灰字「编号 · 节 SHA-256 前 16 位」（节哈希只显示：按 Python 规范化 JSON 算，C# 不重算，见 CalibrationProfile）
        static Control Section(string title, string status, string id, string sha)
        {
            var s = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, Theme.Px(6)) };
            var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            head.Controls.Add(new Label { Text = "●", AutoSize = true, Font = Theme.Small, ForeColor = Light(status), Margin = new Padding(0, Theme.Px(2), Theme.Px(3), 0) });
            head.Controls.Add(new Label { Text = title, AutoSize = true, Font = Theme.Head, ForeColor = Theme.Text, Margin = Padding.Empty });
            head.Controls.Add(new Label { Text = CalibrationProfile.StatusName(status), AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(Theme.Px(6), Theme.Px(2), 0, 0) });
            s.Controls.Add(head);
            s.Controls.Add(new Label { Text = id + " · " + (sha.Length >= 16 ? sha.Substring(0, 16) + "…" : sha), AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(1), 0, 0) });
            return s;
        }

        // 一组：「● 标题 状态」+ 名字（灰）| 值 两列，值太长折行
        static Control Group(int width, string title, Color light, string label, params string[] kv)
        {
            int nameW = Theme.Px(84);
            var g = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, Theme.Px(6)) };
            g.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, nameW));
            g.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, Theme.Px(2)) };
            head.Controls.Add(new Label { Text = "●", AutoSize = true, Font = Theme.Small, ForeColor = light, Margin = new Padding(0, Theme.Px(1), Theme.Px(3), 0) });
            head.Controls.Add(Title(title));
            head.Controls.Add(new Label { Text = label, AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(Theme.Px(6), Theme.Px(1), 0, 0) });
            g.Controls.Add(head, 0, 0);
            g.SetColumnSpan(head, 2);
            for (int i = 0; i + 1 < kv.Length; i += 2)
            {
                g.Controls.Add(new Label { Text = kv[i], AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(2), Theme.Px(6), 0) }, 0, i / 2 + 1);
                g.Controls.Add(new Label { Text = kv[i + 1], AutoSize = true, MaximumSize = new Size(width - nameW, 0), ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(1), 0, 0) }, 1, i / 2 + 1);
            }
            return g;
        }

        // 对照表：留出观测（盲孔、盲背景、合成信噪比）+ 拟合集里参考孔的自回放（应在 0 dB 附近；没有基线）。
        // 列：观测、量、实测、预测、本方案误差、基线误差、门限、通过（✓ 绿 / ✗ 红 / — 不判）
        static TableLayoutPanel Results(CalibrationProfile p)
        {
            string[] head = { "观测", "量", "实测", "预测", "本方案误差", "基线误差", "门限", "" };
            var t = new TableLayoutPanel { ColumnCount = head.Length, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            for (int k = 0; k < head.Length; k++) t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Action<int, int, string, Color, Font> cell = (row, col, text, color, font) =>
                t.Controls.Add(new Label { Text = text, AutoSize = true, ForeColor = color, Font = font, Margin = new Padding(0, Theme.Px(2), Theme.Px(14), Theme.Px(2)) }, col, row);
            for (int k = 0; k < head.Length; k++) cell(0, k, head[k], Theme.Muted, Theme.Small);
            Func<double?, string> v = x => x == null ? "—" : Theme.Num(x.Value, Math.Abs(x.Value) >= 1000 ? "0" : "0.###");
            Func<double, string> db = x => double.IsNaN(x) ? "—" : Theme.Num(x, "+0.00;-0.00") + " dB";
            int r = 1;
            foreach (var x in p.Results.Select(x => new { x, self = false }).Concat(p.FitResults.Where(x => x.Id == p.RefId).Select(x => new { x, self = true })))
            {
                string q = x.x.Quantity == "hole_amplitude" ? "孔幅值" : x.x.Quantity == "background_power" ? "背景功率" : "信噪比";
                cell(r, 0, x.x.Id + (x.self ? "（参考孔自回放）" : ""), Theme.Text, Theme.Body);
                cell(r, 1, q, Theme.Text, Theme.Body);
                cell(r, 2, v(x.x.Measured), Theme.Text, Theme.Body);
                cell(r, 3, v(x.x.Predicted), Theme.Text, Theme.Body);
                cell(r, 4, db(x.x.Error), Theme.Text, Theme.Body);
                cell(r, 5, db(x.x.BaselineError), Theme.Muted, Theme.Body);
                cell(r, 6, x.x.Tolerance == null ? "—" : "±" + Theme.Num(x.x.Tolerance.Value, "0.0#") + " dB", Theme.Muted, Theme.Body);
                cell(r, 7, x.x.Passed == null ? "—" : x.x.Passed.Value ? "✓" : "✗", x.x.Passed == null ? Theme.Muted : x.x.Passed.Value ? Theme.Green : Theme.Red, Theme.Bold);
                r++;
            }
            if (p.Results.Count == 0) cell(r, 0, "档案里没有留出盲测结果", Theme.Muted, Theme.Body);
            return t;
        }
    }
}
