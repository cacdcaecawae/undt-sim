// 标定详情（顶栏标定胶囊、标定 ▾ → 当前标定详情…）：档案六个分组的要点（各带状态灯）、当前工况的可信状态（外推 / 未验证逐条）、
// 首轮留出盲测对照表；可以在这里解除标定。只读：档案是工程里的不可变快照，界面上不改它。
// 两栏排六组：1366×768 上整张 ~660 px 高放得下（一栏排要 ~1000 px）。
using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    sealed class CalibrationSheet : Sheet
    {
        internal readonly RButton UnbindButton;
        internal readonly TableLayoutPanel Table;      // 盲测对照表（测试看行）
        internal readonly Label State;                 // 当前工况那几行（测试看字）

        public CalibrationSheet(CalibrationState c, Action unbind) : base("标定详情", Theme.Px(660))
        {
            CalibrationProfile p = c.Profile;
            HeadLeft.Controls.Add(new Label { Text = p.Id, AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(Theme.Px(8), Theme.Px(3), 0, 0) });

            int cw = (W - Theme.Px(24)) / 2;
            var cols = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, cw + Theme.Px(24)));
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, cw));
            string mhz(double hz) { return Num(hz / 1e6) + " MHz"; }
            cols.Controls.Add(Stack(
                Group(cw, "身份", p.Release,
                    "发布", p.Release == "validated" ? "已验证（首轮留出盲测全部在门限里）" : "研究用（留出盲测没有全部通过，或没做）",
                    "工具 / 契约", p.Tool + " · " + p.Contract,
                    "SHA-256", p.Sha256.Substring(0, 16) + "…"),
                Group(cw, "采集", p.AcqStatus,
                    "探头", p.ProbeId,
                    "阵列", p.Elements + " 阵元 × " + Num(p.Pitch * 1e3) + " mm · " + (p.HasWedge ? (p.WedgeName.Length > 0 ? p.WedgeName : "cL " + Num(p.WedgeCl) + " m/s") + " " + Num(p.WedgeDeg) + "°" : "接触式"),
                    "名义 f0", mhz(p.F0) + " · 带宽 " + Num(p.Bw * 100) + " %",
                    "采样 / 增益", mhz(p.Fs) + " · 参考增益 " + Num(p.RefGainDb) + " dB",
                    "平均", p.Averaging + " 帧" + (p.BadChannels > 0 ? " · 坏收发对 " + p.BadChannels : "")),
                Group(cw, "整链响应 S_cal", p.ChainStatus,
                    "频点", p.F.Length + " 个，" + Num(p.F[0] / 1e6) + " ~ " + mhz(p.F[p.F.Length - 1]),
                    "验证频带", Num(p.Band[0] / 1e6) + " ~ " + mhz(p.Band[1]),
                    "插值延时", Num(p.Delay * 1e6) + " µs（只用来去线性相位）")), 0, 0);
            CalibrationProfile.ModeAtt l, t;
            p.Modes.TryGetValue("L", out l);
            p.Modes.TryGetValue("T", out t);
            Func<CalibrationProfile.ModeAtt, string> att = m => m == null ? "—" : Num(m.AlphaNp) + " Np/m @ " + mhz(m.FRef) + "（" + CalibrationProfile.StatusName(m.AlphaStatus) + "）";
            CalibrationProfile.ModeAtt main = p.ScopeMode == "T" ? t : l;
            cols.Controls.Add(Stack(
                Group(cw, "材料与背景", p.MbStatus,
                    "批次", p.Batch,
                    "纵波 α", att(l),
                    "横波 α", att(t),
                    "频率指数 n", main == null ? "—" : Num(main.N) + "（" + CalibrationProfile.StatusName(main.NStatus) + "）",
                    "η_eff", (p.EtaUsed != null ? Num(p.EtaUsed.Value) + " /m" : "无") + "（" + CalibrationProfile.StatusName(p.EtaStatus) + "）",
                    "噪底 rms", (p.NoiseRms != null ? Num(p.NoiseRms.Value) + " 计数" : "无") + "（" + CalibrationProfile.StatusName(p.NoiseStatus) + "）"),
                Group(cw, "幅值参考", p.RefStatus,
                    "实测参考孔", p.RefId + " = " + Num(p.Amplitude) + " 计数（0 dB）",
                    "读法", p.ReadingOperator + " · " + p.ReadingView,
                    "%FSH", p.HasFsh ? "档案带映射，本版不显示（映射格式未定）" : "没有台架实测映射，不显示"),
                Group(cw, "验证域", p.Release,
                    "波型 · 读法", p.ScopeMode + " 波 · " + p.ImagingKind.ToUpperInvariant() + " " + p.ImagingView,
                    "往返声程", Num(p.PathM[0] * 1e3) + " ~ " + Num(p.PathM[1] * 1e3) + " mm",
                    "折射角", Num(p.AnglesDeg[0]) + "° ~ " + Num(p.AnglesDeg[1]) + "°",
                    "反射体", string.Join("、", p.FlawTypes.Select(k => k == "backwall" ? "底面" : Array.IndexOf(WeldFlaw.Kinds, k) >= 0 ? WeldFlaw.KindNames[Array.IndexOf(WeldFlaw.Kinds, k)] : k)))), 1, 0);
            Add(cols, Theme.Px(10));

            // 当前工况：在验证域里就一句；不然逐条写外推 / 未验证（最多 4 条，其余在消息抽屉）
            var notes = c.Notes.Where(n => n.Level >= 1).Select(n => n.Text).ToList();
            State = new Label { AutoSize = true, MaximumSize = new Size(W, 0), ForeColor = c.Quantitative ? Theme.Label : Theme.Orange, Margin = Padding.Empty };
            State.Text = c.Block != null ? "不能按标定算：" + c.Block.Text
                : notes.Count == 0 ? "在验证域里：读数是定量结果（相对实测参考孔 dB）"
                : string.Join("\n", notes.Take(4).Select(n => "● " + n)) + (notes.Count > 4 ? "\n（另有 " + (notes.Count - 4) + " 条，见「消息」）" : "");
            if (c.Block != null) State.ForeColor = Theme.Red;
            Add(Title("当前工况 · " + c.Chip), Theme.Px(4));
            Add(State, Theme.Px(4));

            Add(Title("首轮留出盲测（冻结参数后，和简单基线同一读法对照）"), Theme.Px(14));
            Table = Results(p);
            Add(Table, Theme.Px(4));

            var close = new RButton { Text = "关闭", FillColor = Theme.Accent, DialogResult = DialogResult.OK };
            UnbindButton = new RButton { Text = "解除标定", FillColor = Theme.Fill, TextColor = Theme.Red };
            UnbindButton.Click += (s, e) => { Close(); unbind(); };   // 先关窗再重算，工作台不在模态框后面刷
            AddButtons(close, UnbindButton);
            AcceptButton = CancelButton = close;
        }

        static string Num(double v) { return Theme.Num(v, "0.###"); }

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

        // 一组：「● 标题 状态」+ 名字（灰）| 值 两列，值太长折行
        static Control Group(int width, string title, string status, params string[] kv)
        {
            int nameW = Theme.Px(84);
            var g = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, Theme.Px(10)) };
            g.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, nameW));
            g.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, Theme.Px(3)) };
            head.Controls.Add(new Label { Text = "●", AutoSize = true, Font = Theme.Small, ForeColor = Light(status), Margin = new Padding(0, Theme.Px(1), Theme.Px(3), 0) });
            head.Controls.Add(Title(title));
            head.Controls.Add(new Label { Text = CalibrationProfile.StatusName(status), AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(Theme.Px(6), Theme.Px(1), 0, 0) });
            g.Controls.Add(head, 0, 0);
            g.SetColumnSpan(head, 2);
            for (int i = 0; i + 1 < kv.Length; i += 2)
            {
                g.Controls.Add(new Label { Text = kv[i], AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted, Margin = new Padding(0, Theme.Px(2), Theme.Px(6), Theme.Px(1)) }, 0, i / 2 + 1);
                g.Controls.Add(new Label { Text = kv[i + 1], AutoSize = true, MaximumSize = new Size(width - nameW, 0), ForeColor = Theme.Text, Margin = new Padding(0, Theme.Px(1), 0, Theme.Px(1)) }, 1, i / 2 + 1);
            }
            return g;
        }

        // 盲测对照表：留出观测、量、实测、预测、本方案误差、基线误差、门限、通过（✓ 绿 / ✗ 红 / — 不判）
        static TableLayoutPanel Results(CalibrationProfile p)
        {
            string[] head = { "留出观测", "量", "实测", "预测", "本方案误差", "基线误差", "门限", "" };
            var t = new TableLayoutPanel { ColumnCount = head.Length, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            for (int k = 0; k < head.Length; k++) t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Action<int, int, string, Color, Font> cell = (row, col, text, color, font) =>
                t.Controls.Add(new Label { Text = text, AutoSize = true, ForeColor = color, Font = font, Margin = new Padding(0, Theme.Px(2), Theme.Px(14), Theme.Px(2)) }, col, row);
            for (int k = 0; k < head.Length; k++) cell(0, k, head[k], Theme.Muted, Theme.Small);
            Func<double?, string> v = x => x == null ? "—" : Num(x.Value);
            Func<double, string> db = x => double.IsNaN(x) ? "—" : Theme.Num(x, "+0.00;-0.00") + " dB";
            int r = 1;
            foreach (CalibrationProfile.Result x in p.Results)
            {
                string q = x.Quantity == "hole_amplitude" ? "孔幅值" : x.Quantity == "background_power" ? "背景功率" : "信噪比";
                cell(r, 0, x.Id, Theme.Text, Theme.Body);
                cell(r, 1, q, Theme.Text, Theme.Body);
                cell(r, 2, v(x.Measured), Theme.Text, Theme.Body);
                cell(r, 3, v(x.Predicted), Theme.Text, Theme.Body);
                cell(r, 4, db(x.Error), Theme.Text, Theme.Body);
                cell(r, 5, db(x.BaselineError), Theme.Muted, Theme.Body);
                cell(r, 6, x.Tolerance == null ? "—" : "±" + Theme.Num(x.Tolerance.Value, "0.0#") + " dB", Theme.Muted, Theme.Body);
                cell(r, 7, x.Passed == null ? "—" : x.Passed.Value ? "✓" : "✗", x.Passed == null ? Theme.Muted : x.Passed.Value ? Theme.Green : Theme.Red, Theme.Bold);
                r++;
            }
            if (r == 1) cell(1, 0, "档案里没有留出盲测结果", Theme.Muted, Theme.Body);
            return t;
        }
    }
}
