// 工作台的属性面板（外壳见 WeldForm.cs）：标题「属性 · 节点名」、模型树选中节点的参数页、底部一行原因（红字：参数不合理，不算；橙字：不拦计算的提示）。
// 参数页手排：行距 26（窄屏 24），名字靠左，值控件和单位靠右成一列，粗体分组标题（页顶不重复标题栏里的节点名）。临界角、实际采样率这类说明不占参数行，放在参数名后面的 ⓘ 里（消息抽屉里也有）。
// 选项控件：低频或 4 项以上的用下拉（工件类型、材料、楔块外形 / 材料、散斑档位、仿真波型、缺陷类型），2–3 项经常切换的用分段，开 / 关用开关。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace UndtSim
{
    partial class WeldForm
    {
        Panel propTitle, propHost;
        internal Label propNote;
        internal string propText = "";
        internal PropPage page;
        int pStage;                  // 正在建的页属于哪个节点（改了它记「改过」）
        WeldFlaw pFlaw;
        ContextMenuStrip addMenu;
        internal NumBox xBox, yBox, angleBox;
        internal NumBox[] gridBoxes = new NumBox[0];   // 成像范围 x0、x1、z0、z1、步长：自动适配时灰着、跟着显示自动值
        internal readonly List<NumBox> flawBoxes = new List<NumBox>();   // 缺陷页的输入框（测试拿来点焦点）
        internal Segmented waveSeg, wedgeSeg;
        internal Dropdown pieceDrop, materialDrop, shapeDrop, wedgeMatDrop, speckleDrop, typeDrop;
        internal OnOff autoSwitch, flawSwitch;

        int RowH { get { return Theme.Px(narrow ? 24 : 26); } }
        int CtlH { get { return Theme.Px(narrow ? 22 : 24); } }

        Control PropsPanel()
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel };
            propTitle = new Panel { Dock = DockStyle.Top, Height = ModelTree.TitleH, BackColor = Theme.Panel };
            propTitle.Paint += (s, e) =>
            {
                TextRenderer.DrawText(e.Graphics, propText, Theme.Head, new Rectangle(Theme.Px(12), 0, propTitle.Width - Theme.Px(24), propTitle.Height), Theme.Text,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                using (var pen = new Pen(Theme.Border)) e.Graphics.DrawLine(pen, 0, propTitle.Height - 1, propTitle.Width, propTitle.Height - 1);
            };
            propHost = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Panel };
            Ios.Modern(propHost);
            propNote = new Label { Dock = DockStyle.Bottom, AutoSize = false, Height = 0, ForeColor = Theme.Red, Padding = new Padding(Theme.Px(10), Theme.Px(7), Theme.Px(10), Theme.Px(8)) };
            propNote.Paint += (s, e) => { using (var pen = new Pen(Theme.Border)) e.Graphics.DrawLine(pen, 0, 0, propNote.Width, 0); };
            propNote.SizeChanged += (s, e) => FitNote();
            p.Controls.Add(propHost);
            p.Controls.Add(propNote);
            p.Controls.Add(propTitle);
            return p;
        }

        /// <summary>属性面板底部那行：参数不合理（红字；不管在哪一页都显示，不是本页的前面写节点名）；不拦计算的提示（橙字，只在探头页）。</summary>
        void ShowNote()
        {
            if (propNote == null) return;
            Problem p = problem;
            string t = "";
            Color c = Theme.Red;
            if (p != null)
            {
                bool here = p.Stage == pStage && (p.Flaw < 0 || pFlaw != null && setup.Flaws.IndexOf(pFlaw) == p.Flaw);
                t = (here || p.Flaw >= 0 ? "" : ModelTree.Names[p.Stage] + "：") + p.Text;   // 缺陷的原因里本来就有缺陷名
            }
            else if (pStage == WeldSetup.StageProbe && setup.Hint() != null) { t = setup.Hint(); c = Theme.Orange; }
            propNote.Text = t;
            propNote.ForeColor = c;
            FitNote();
        }

        void FitNote()
        {
            int w = propNote.Width - propNote.Padding.Horizontal, h = propNote.Text.Length == 0 || w < 20 ? 0
                : TextRenderer.MeasureText(propNote.Text, propNote.Font, new Size(w, 0), TextFormatFlags.WordBreak).Height + propNote.Padding.Vertical;
            if (propNote.Height != h) propNote.Height = h;
        }

        /// <summary>属性面板换成模型树选中节点的参数页（选中变了、会增减行的选项变了、窄屏切换行距时重建）。</summary>
        internal void ShowProps()
        {
            if (propHost == null) return;
            int st = tree.Stage, k = tree.Flaw;
            WeldFlaw f = st == WeldSetup.StageFlaws && k >= 0 && k < setup.Flaws.Count ? setup.Flaws[k] : null;
            if (propHost.ContainsFocus) ActiveControl = null;   // 正在打字的框先提交（离开时生效），再拆旧页
            xBox = yBox = angleBox = null;
            gridBoxes = new NumBox[0];
            flawBoxes.Clear();
            waveSeg = wedgeSeg = null;
            pieceDrop = materialDrop = shapeDrop = wedgeMatDrop = speckleDrop = typeDrop = null;
            autoSwitch = flawSwitch = null;
            page = new PropPage(RowH) { Dock = DockStyle.Top };
            pStage = st;
            pFlaw = f;
            switch (st)
            {
                case WeldSetup.StagePiece: PiecePage(); break;
                case WeldSetup.StageProbe: ProbePage(); break;
                case WeldSetup.StageFlaws: if (f != null) FlawPage(f, k); else FlawsPage(); break;
                case WeldSetup.StageEnv: EnvPage(); break;
                default: AreaPage(); break;
            }
            propHost.SuspendLayout();
            List<Control> old = propHost.Controls.Cast<Control>().ToList();
            propHost.Controls.Add(page);
            foreach (Control c in old) c.Dispose();
            propHost.ResumeLayout(true);
            propHost.AutoScrollPosition = Point.Empty;
            propText = "属性 · " + (f != null ? NodeName(st, k) : ModelTree.Names[st]);
            propTitle.Invalidate();
            ShowNote();
        }

        /// <summary>改了会增减参数行的选项（工件类型、有无楔块、缺陷类型、自动成像范围）：改 setup，下一轮消息再重建属性页（不在控件自己的事件里拆掉它）；
        /// reframe：三维视角对准新工件。Edit 由控件的事件接着调。</summary>
        void Restructure(Action change, bool reframe)
        {
            change();
            SyncTitle();   // 换工件类型时未命名工程的名字跟着变
            view.CursorX = view.CursorZ = double.NaN;   // 网格变了，光标回到下一帧的峰值上
            BeginInvoke((Action)(() => { ShowProps(); if (reframe) { FrameProbe(); scene.Home(); } }));
        }

        // ---------------- 一行一行建 ----------------

        static Label Lbl(string text) { return new Label { Text = text, AutoSize = true, ForeColor = Theme.Label, Margin = Padding.Empty }; }
        static Label Sep(string text) { return new Label { Text = text, AutoSize = true, ForeColor = Theme.Muted, Margin = Padding.Empty }; }
        // 单位一列等宽（值框右边对齐），按最宽的「MHz」量：8.5 pt 雅黑 35 px，Label 再加左右留白，放不下会把「z」折到第二行看不见
        static int UnitW { get { return TextRenderer.MeasureText("MHz", Theme.Small).Width + Theme.Px(4); } }
        Label Unit(string text) { return new Label { Text = text, AutoSize = false, Size = new Size(UnitW, RowH), TextAlign = ContentAlignment.MiddleLeft, Font = Theme.Small, ForeColor = Theme.Muted, Margin = Padding.Empty }; }

        static Control[] Named(string name, Func<string> tip) { return tip == null ? new Control[] { Lbl(name) } : new Control[] { Lbl(name), new Tip(tip) }; }

        void Head(string text) { page.AddFull(new GroupHeader(text, page.Empty ? Theme.Px(4) : Theme.Px(10))); }

        NumBox Num(double v, double min, double max, Action<double> set, bool integer = false)
        {
            var b = new NumBox(v) { Min = min, Max = max, Integer = integer };
            int st = pStage;
            WeldFlaw fl = pFlaw;
            b.ValueChanged += (s, e) => { set(b.Value); Edit(st, fl); };
            return b;
        }

        Field Box(NumBox b, int width, int tag)
        {
            if (tag >= 0) { b.Enter += (s, e) => FieldEnter(tag); b.Leave += (s, e) => FieldLeave(); }
            return new Field(b) { Width = Theme.Px(width), Height = CtlH };
        }

        NumBox Row(string name, string unit, double v, double min, double max, Action<double> set, int tag, bool integer = false, Func<string> tip = null)
        {
            NumBox b = Num(v, min, max, set, integer);
            b.AccessibleName = name;   // 读屏念名字；测试按它找框
            page.Add(Named(name, tip), new Control[] { Box(b, 88, tag), Unit(unit) });
            return b;
        }

        // 两项并排：「位置  x [ ] z [ ] mm」
        void Pair(string name, string first, NumBox a, string sep, NumBox b, string unit, int tag)
        {
            a.AccessibleName = (name + " " + first).Trim();
            b.AccessibleName = (name + " " + sep).Trim();
            var right = new List<Control>();
            if (first.Length > 0) right.Add(Sep(first));
            right.AddRange(new Control[] { Box(a, 50, tag), Sep(sep), Box(b, 50, tag), Unit(unit) });   // 256 px 的面板出滚动条时「位置 x [ ] z [ ] mm」最多放 50 宽（框里 40 px：5 位以内的数）
            page.Add(new Control[] { Lbl(name) }, right.ToArray());
        }

        Segmented Seg(string name, string[] items, int sel, Action<int> set, Func<string> tip = null)
        {
            var seg = new Segmented(items) { Height = CtlH };
            seg.Set(sel);
            int st = pStage;
            WeldFlaw fl = pFlaw;
            seg.Changed += i => { set(i); Edit(st, fl); };
            page.Add(Named(name, tip), new Control[] { seg, Unit("") });
            return seg;
        }

        Dropdown Drop(string name, string[] items, int sel, Action<int> set, Func<string> tip = null)
        {
            var d = new Dropdown(items, sel) { Height = CtlH };
            int st = pStage;
            WeldFlaw fl = pFlaw;
            d.Changed += i => { set(i); Edit(st, fl); };
            page.Add(Named(name, tip), new Control[] { d, Unit("") });
            return d;
        }

        // 开关，后面可以跟一个数值（关着时数值框灰掉）：「楔块混响  [开关] [−30] dB」
        OnOff Switch(string name, bool on, Action<bool> set, NumBox value = null, string unit = "", Func<string> tip = null)
        {
            var sw = new OnOff { On = on, AccessibleName = name };
            Field f = value != null ? Box(value, 56, -1) : null;
            if (f != null) f.Enabled = on;
            int st = pStage;
            WeldFlaw fl = pFlaw;
            sw.Changed += () => { set(sw.On); if (f != null) f.Enabled = sw.On; Edit(st, fl); };
            var right = new List<Control> { sw };
            if (f != null) right.Add(f);
            right.Add(Unit(unit));
            page.Add(Named(name, tip), right.ToArray());
            return sw;
        }

        void Plain(string name, string value, Func<string> tip = null) { page.Add(Named(name, tip), new Control[] { Sep(value), Unit("") }); }

        // 绑了标定档案时属性页里的读数：衰减、η_eff、噪底的值（灰字，不可改），来源和状态在 ⓘ 里
        static string Np(double v) { return Theme.Num(v, "0.###"); }
        static string Status(string s) { return CalibrationProfile.StatusName(s); }

        // ---------------- 各节点的页 ----------------

        // 页顶不再写一遍节点名（标题栏已经是「属性 · 工件」）；材料是工件本身的一项，跟在尺寸后面，不单独一组「材料 / 材料」
        void PiecePage()
        {
            WeldSetup s = setup;
            pieceDrop =Drop("类型", WeldSetup.PieceNames, Array.IndexOf(WeldSetup.PieceKeys, s.Piece), i => Restructure(() =>
            {
                s.ApplyPiece(WeldSetup.PieceKeys[i]);
                for (int k = 0; k < dirtyStage.Length; k++) dirtyStage[k] = true;   // 换工件连缺陷、探头位置一起换了
            }, true));
            if (s.Piece == "plate")
            {
                Row("宽", "mm", s.BlockW, 20, 1000, v => s.BlockW = v, HotPlate);
                Row("长", "mm", s.BlockL, 20, 2000, v => s.BlockL = v, HotPlate);
                Row("厚 T", "mm", s.T, 3, 600, v => s.T = v, HotPlate);
            }
            else if (s.IsForging)
            {
                Row("外径 D", "mm", s.D, 20, 1200, v => s.D = v, HotPlate);
                Row("高度 T", "mm", s.T, 3, 600, v => s.T = v, HotPlate);
            }
            else Row("板厚 T", "mm", s.T, 3, 100, v => s.T = v, HotPlate);
            CalibrationProfile cp = s.Cal;
            materialDrop = Drop("材料", WeldSetup.MaterialNames, s.Material, i => s.Material = i, cp == null ? null : (Func<string>)(() => "绑了标定档案：声速、密度、衰减都用档案 material 节的（见「标定材料」），这个预设解除标定后才起作用"));
            if (cp != null)
            {
                CalibrationState cs = CalibrationResolver.Resolve(s, ModeKey);
                Head("标定材料");
                foreach (string w in new[] { "L", "T" })
                {
                    CalibrationProfile.Velocity v;
                    if (cp.Velocities.TryGetValue(w, out v)) Plain(w == "L" ? "纵波声速" : "横波声速", Theme.Num(v.Value, "0.#") + " m/s", () => "材料「" + cp.MaterialId + "」"
                        + (v.Source == "fit" ? "实测声速（已知声程反射体的到时回归）" + (v.Sigma != null ? "，σ " + Np(v.Sigma.Value) + " m/s" : "") : "没标，手册值")
                        + "；聚焦法则、声程 / 折射角和内核都用它");
                }
                foreach (string w in new[] { "L", "T" })
                {
                    CalibrationProfile.ModeAtt a;
                    if (!cp.Modes.TryGetValue(w, out a)) continue;
                    double db = w == "L" ? cs.AttL : cs.AttT;
                    Plain(w == "L" ? "纵波 α" : "横波 α", Theme.Num(db, "0.0###") + " dB/mm", () => Np(a.AlphaNp) + " Np/m @ " + Np(a.FRef / 1e6) + " MHz，" + Status(a.AlphaStatus) + "（"
                        + CalibrationProfile.MethodName(a.Method) + "）" + (a.Reusable ? "，可入材料库" : "，不入材料库") + "；内核按 " + Np(cs.FRef / 1e6) + " MHz、n = " + Np(cs.AttN) + " 外推到各频点");
                }
                CalibrationProfile.ModeAtt m0;
                if (cp.Modes.TryGetValue(cp.ScopeMode, out m0)) Plain("频率指数 n", Np(m0.N), () => Status(m0.NStatus) + (m0.NStatus == "identified" ? "" : "：没辨识出来，用的是先验值"));
            }
            if (!s.IsWeld) return;
            Head("单 V 坡口");
            Row("坡口半角", "°", s.Bevel, 5, 60, v => s.Bevel = v, HotGroove);
            Row("根部间隙", "mm", s.Gap, 0, 10, v => s.Gap = v, HotGroove);
            Row("钝边", "mm", s.Land, 0, 20, v => s.Land = v, HotGroove);
        }

        void ProbePage()
        {
            WeldSetup s = setup;
            Head("阵元");
            Row("阵元数", "", s.Elements, 1, 128, v => s.Elements = (int)v, HotProbe, true);
            Row("间距", "mm", s.Pitch, 0.05, 10, v => s.Pitch = v, HotProbe);
            Row("宽度", "mm", s.ElemWidth, 0.05, 10, v => s.ElemWidth = v, HotProbe);
            Row("长度", "mm", s.Length, 0, 50, v => s.Length = v, HotProbe);
            Head("激励");
            CalibrationProfile cp = s.Cal;
            if (cp != null) Plain("系统谱", "已绑定实测谱", () => "档案「" + cp.Id + "」的整链复谱 S_cal：" + cp.F.Length + " 个频点、" + Np(cp.F[0] / 1e6) + " ~ " + Np(cp.F[cp.F.Length - 1] / 1e6)
                + " MHz，直接替换名义高斯谱、每收发对只乘一次；采样率锁在标定的 " + Np(cp.ChainFs / 1e6) + " MHz");
            // 绑了实测谱：名义 f0 / 带宽锁住（灰），不再当二次滤波器；换激励不能把旧谱平移过去，要换档案或解除
            Func<string> locked = cp == null ? null : (Func<string>)(() => "绑了实测谱：名义中心频率、带宽锁住，只用来定采集窗和裂纹面元，不再当滤波器。换探头或改激励请先「标定 ▾ → 解除标定」，或导入那只探头的档案");
            NumBox f0 = Row("中心频率", "MHz", s.Freq, 0.2, 20, v => s.Freq = v, -1, false, locked);
            NumBox bw = Row("带宽", "%", s.Band, 10, 150, v => s.Band = v, -1, false, locked ?? (Func<string>)(() => fsText ?? "采样率：内核按探头频带自动选，算完一帧后这里写实际值"));
            if (cp != null) f0.Parent.Enabled = bw.Parent.Enabled = false;
            // TFM / 多视图的发法（S 扫、声场照旧按聚焦法则）：CTFM 默认 32 个一组、间隔 1（用户采集软件真机那次：128 阵元 97 次发射）
            // 低频设置用下拉（88 px）：分段要 128 px，和「TFM 发法 ⓘ」挤在一行差 14 px
            Drop("TFM 发法", new[] { "单阵元", "CTFM" }, s.Ctfm ? 1 : 0, i => Restructure(() => { s.TxCount = i == 1 ? Math.Min(32, s.Elements) : 1; s.TxStep = 1; }, false),
                () => "只用于 TFM、多视图（S 扫、声场照旧按相控阵聚焦法则）。单阵元：每次一个阵元发、全部收（全矩阵）。CTFM：每次一组相邻阵元同时发（延时 0），"
                    + "往后挪「间隔」个再发，每次全部收；成像把每组当成孔径中心的一个点源（近场会散焦）。参考孔按同样的发法算");
            if (s.Ctfm)
            {
                Row("一组", "个", s.TxCount, 1, 64, v => s.TxCount = (int)v, -1, true);
                Row("间隔", "个", s.TxStep, 1, 64, v => s.TxStep = (int)v, -1, true);
            }
            Head("楔块");
            // 接触式：扇扫换成对称 −45° ~ 45°、A 扫 0°；换回有楔块恢复 35° ~ 75°、60°
            wedgeSeg = Seg("类型", new[] { "有楔块", "接触式" }, s.HasWedge ? 0 : 1, i => Restructure(() => s.SetWedge(i == 0), false));   // 组名已经是「楔块」
            if (s.HasWedge)
            {
                shapeDrop = Drop("外形", WeldSetup.ShapeNames, s.WedgeShape, i => s.WedgeShape = i);
                wedgeMatDrop = Drop("材料", WeldSetup.WedgeNames, s.WedgeMat, i => s.WedgeMat = i);
                waveSeg = Seg("主波型", new[] { "横波", "纵波" }, s.Wave == "L" ? 1 : 0, i => s.Wave = i == 1 ? "L" : "T");   // 楔块里始终纵波激励
                Row("倾角", "°", s.WedgeAngle, 0, 60, v => s.WedgeAngle = v, HotProbe, false, () => setup.CriticalNote());
                Row("高度", "mm", s.WedgeHeight, 2, 60, v => s.WedgeHeight = v, HotProbe);
                // 分两行：「端距 前 [ ] 后 [ ] mm」两个汉字小标签在 256 px 的面板里（出滚动条时）和「端距」挤到一起
                Row("前端距", "mm", s.WedgeFront, 0, 100, v => s.WedgeFront = v, HotProbe);
                Row("后端距", "mm", s.WedgeBack, 0, 100, v => s.WedgeBack = v, HotProbe);
            }
            else Plain("主波型", "纵波（接触式）");
            Head("位置");
            // 一行一个：夹在焊趾的「-26.04」宽 44 px，256 px 面板里「探头 x [ ] y [ ] mm」那种成对的框（最宽 50）装不下。
            // 不在框里夹上下限：超出时 Changed 夹到焊趾 / 工件边（锻件 y 夹到 −R ~ R），框里显示夹过的值
            xBox = Row("x", "mm", Math.Round(s.X, 2), -2000, 2000, v => s.X = v, HotPos);
            yBox = Row("y", "mm", Math.Round(s.Y, 2), -2000, 2000, v => s.Y = v, HotPos);
            xBox.AccessibleName = "探头 x";
            yBox.AccessibleName = "探头 y";
            Head("扇扫与聚焦");
            double amin = s.HasWedge ? 0 : -89;
            Pair("角度", "", Num(s.A0, amin, 89, v => s.A0 = v), "~", Num(s.A1, amin, 89, v => s.A1 = v), "°", HotFocus);
            Row("步长", "°", s.AStep, 0.1, 10, v => s.AStep = v, -1);
            Row("聚焦深度", "mm", s.Focus, 1, 1200, v => s.Focus = v, HotFocus);
            angleBox = Row("A 扫角度", "°", s.Angle, amin, 89, v => s.Angle = v, HotFocus);
        }

        // 「缺陷」节点：一条一行（开关 + 名字 + 类型），点名字看那一条的参数；最后「新增缺陷」（窄屏图标条上没有子项，从这里进）。标题栏就是「属性 · 缺陷」，不再加一行组名
        void FlawsPage()
        {
            WeldSetup s = setup;
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                int j = k;
                var sw = new OnOff { On = f.On, AccessibleName = f.Id };
                sw.Changed += () => { f.On = sw.On; Edit(WeldSetup.StageFlaws, f); };
                // 选中会重建属性页：下一轮消息再选，不在这个标签自己的 Click 里拆掉它
                EventHandler open = (o, e) => BeginInvoke((Action)(() => tree.Select(WeldSetup.StageFlaws, j)));
                var name = new Label { Text = f.Id, AutoSize = true, ForeColor = Theme.Text, Cursor = Cursors.Hand, Margin = Padding.Empty };
                name.Click += open;
                var kind = new Label { Text = (f.Id.Contains(f.KindName) ? "" : f.KindName + "  ") + "›", AutoSize = true, ForeColor = Theme.Muted, Cursor = Cursors.Hand, Margin = Padding.Empty };
                kind.Click += open;
                page.Add(new Control[] { sw, name }, new Control[] { kind });
            }
            var add = new RButton { Text = "新增缺陷", Icon = Icons.Plus, FillColor = Theme.Fill, TextColor = Theme.Accent, AutoSize = true };
            add.Click += (o, e) =>
            {
                if (addMenu != null) addMenu.Dispose();
                addMenu = tree.AddMenu();
                addMenu.Show(add, new Point(0, add.Height + Theme.Px(2)));
            };
            page.Add(new Control[] { add }, new Control[0], Theme.Px(40));
        }

        void FlawPage(WeldFlaw f, int k)
        {
            WeldSetup s = setup;
            int tag = HotFlaw + k;
            flawSwitch = Switch("启用", f.On, v => f.On = v);
            typeDrop = Drop("类型", WeldFlaw.KindNames, Array.IndexOf(WeldFlaw.Kinds, f.Type), i => Restructure(() => s.Retype(f, i), false));
            Head("截面");
            Func<double, double, double, Action<double>, NumBox> num = (v, min, max, set) => { NumBox b = Num(v, min, max, set); flawBoxes.Add(b); return b; };
            if (f.Type == "polyline" || f.Type == "polygon") Vertices(f, tag);
            else if (f.Type == "notch")
            {
                flawBoxes.Add(Row("位置 x", "mm", f.X, -600, 600, v => f.X = v, tag));
                Seg("槽口", new[] { "上表面", "底面" }, f.Bottom ? 1 : 0, i => f.Bottom = i == 1);
            }
            else Pair("位置", "x", num(f.X, -600, 600, v => f.X = v), "z", num(f.Z, 0, 1200, v => f.Z = v), "mm", tag);
            if (f.Type == "sdh" || f.Type == "pore") flawBoxes.Add(Row("半径", "mm", f.Size, 0.05, 20, v => f.Size = v, tag));
            if (f.Type == "fbh")
            {
                flawBoxes.Add(Row("直径", "mm", f.Size, 0.1, 50, v => f.Size = v, tag));
                flawBoxes.Add(Row("倾角", "°", f.Angle, -90, 90, v => f.Angle = v, tag));
            }
            if (f.Type == "crack")
            {
                flawBoxes.Add(Row("长度", "mm", f.Size, 0.1, 50, v => f.Size = v, tag));
                flawBoxes.Add(Row("方向角", "°", f.Angle, -180, 180, v => f.Angle = v, tag));
            }
            if (f.Type == "notch")
            {
                flawBoxes.Add(Row("深度", "mm", f.Size, 0.1, 50, v => f.Size = v, tag));
                flawBoxes.Add(Row("宽度", "mm", f.Width, 0.05, 20, v => f.Width = v, tag));
            }
            if (f.Type == "crack" || f.Type == "polyline") Switch("尖端衍射", f.Tip, v => f.Tip = v);
            Head(s.IsWeld ? "沿焊缝" : "沿长度");
            if (f.Point) flawBoxes.Add(Row(f.Type == "pore" ? "球心 y" : "中心 y", "mm", f.Y0, -600, 2000, v => f.Y0 = v, tag));
            else Pair("范围", "y", num(f.Y0, -600, 2000, v => f.Y0 = v), "~", num(f.Y1, -600, 2000, v => f.Y1 = v), "mm", tag);
            // 复制 / 删除都会重建属性页：下一轮消息再做，不在按钮自己的 Click 里拆掉它
            var copy = new RButton { Text = "复制", FillColor = Theme.Fill, TextColor = Theme.Text, AutoSize = true };
            copy.Click += (o, e) => BeginInvoke((Action)(() => CopyFlaw(k)));
            var del = new RButton { Text = "删除", FillColor = Theme.Fill, TextColor = Theme.Red, AutoSize = true };
            del.Click += (o, e) => BeginInvoke((Action)(() => DeleteFlaw(k)));
            page.Add(new Control[] { copy, del }, new Control[0], Theme.Px(44));
        }

        // 折线裂纹 / 多边形空腔的顶点「x,z; x,z; …」（mm，分号或换行隔开）：三行高、自动折行，五六个顶点也整个看得见（原来一行，第 4 个顶点起截成「12.!」）。
        // 回车或离开生效（和别的框一样），Ctrl+回车 / 粘贴可以换行；写错了底部红字、不发给内核
        void Vertices(WeldFlaw f, int tag)
        {
            var tb = new TextBox { Text = f.Vertices, Multiline = true, WordWrap = true, AcceptsReturn = false };
            var field = new Field(tb);
            field.Height = 3 * TextRenderer.MeasureText("0", Theme.Body).Height + Theme.Px(10);   // 三行：按画字的行高量（比 Font.Height 高 1 px，按它算第三行露不全）
            Action commit = () => { if (tb.Text != f.Vertices) { f.Vertices = tb.Text; Edit(WeldSetup.StageFlaws, f); } };
            tb.KeyDown += (s, e) => { if (e.KeyData == Keys.Enter) { commit(); e.SuppressKeyPress = true; } };
            tb.Leave += (s, e) => { commit(); FieldLeave(); };
            tb.Enter += (s, e) => FieldEnter(tag);
            page.AddFill(new Control[] { Lbl("顶点") }, field, new Control[] { Unit("mm") }, field.Height + Theme.Px(6));
        }

        void EnvPage()
        {
            WeldSetup s = setup;
            CalibrationProfile cp = s.Cal;
            Head("散射与回波");
            // 绑了标定档案：散斑强度是档案的连续 η_eff（不吸附回无 / 低 / 中 / 高四档），噪底是档案的等效 RF 噪声，都不可改；楔块混响不加（档案没标定混响）
            if (cp != null) Plain("晶粒 η_eff", cp.EtaUsed != null ? Np(cp.EtaUsed.Value) + " /m" : "无", () => "η_eff " + Status(cp.EtaStatus) + (cp.EtaStatus == "apparent_only" ? "，不入材料库" : "")
                + (cp.EtaCi != null && cp.EtaCi.Length == 2 ? "，" + Np(cp.EtaCi[0]) + " ~ " + Np(cp.EtaCi[1]) + " /m" : "") + (cp.EtaUpper != null ? "，近似单侧上界 " + Np(cp.EtaUpper.Value) + " /m" : "")
                + "；只对材料批次「" + cp.Batch + "」、" + cp.EtaMode + " 波、" + cp.EtaView + " 读法有意义" + (cp.EtaUsed == null ? "；没有点估计，仿真不加晶粒散斑" : "；仿真直接用这个连续值"));
            else speckleDrop = Drop("晶粒散斑", WeldSetup.SpeckleNames, s.Speckle, i => s.Speckle = i);
            Switch("底面回波", s.Backwall, v => s.Backwall = v);
            // 原来叫「波型」，和探头页的「主波型（横波 / 纵波）」混：这里管的是正演里算不算伴生波和 L↔T 转换，不是选横波还是纵波。
            // 低频（只排查伪像时切）：下拉，不用分段（256 px 的面板里「仿真波型 ⓘ [全波型 | 仅主波]」挤在一起）
            Drop("仿真波型", new[] { "全波型", "仅主波" }, s.AllModes ? 0 : 1, i => s.AllModes = i == 0,
                () => "探头的「主波型」决定聚焦法则和成像用哪种波速；这里的「仿真波型」决定 FMC 正演是否同时算伴生波和 L↔T 波型转换。「仅主波」只用来排查伪像、做对照");
            Row("底面粗糙度", "µm", s.Roughness, 0, 500, v => s.Roughness = v, -1);
            if (s.HasWedge && cp == null) Switch("楔块混响", s.Reverb, v => s.Reverb = v, Num(s.ReverbDb, -80, 0, v => s.ReverbDb = v), "dB");
            Head("电子噪声");
            if (cp != null) Plain("噪底 rms", cp.NoiseRms != null ? Np(cp.NoiseRms.Value) + " 计数" : "无", () => "档案的等效白噪声 RF 输入（参考增益 " + Np(cp.RefGainDb) + " dB 下的 ADC 计数，"
                + Status(cp.NoiseStatus) + "）：整链响应之后、成像之前逐样点注入一次，不按参考孔缩放，换缺陷、去掉缺陷噪底都不变" + (cp.NoiseRms == null ? "；档案没给，不加噪声" : ""));
            else Switch("信噪比", s.Noise, v => s.Noise = v, Num(s.SnrDb, 0, 80, v => s.SnrDb = v), "dB", () => "噪声 rms 按固定增益参考孔的 FMC 峰值定：信噪比 = 20·lg(参考峰 / 噪声 rms)");
        }

        // 成像范围：自动适配时灰着、显示自动值（Changed 里跟着刷新）；切到自定义从当前自动值开始改
        void AreaPage()
        {
            WeldSetup s = setup;
            autoSwitch = Switch("自动适配", s.AutoGrid, v => Restructure(() =>
            {
                double[] a = s.Area;
                s.AutoGrid = v;
                if (!v) { s.GridX0 = a[0]; s.GridX1 = a[1]; s.GridZ0 = a[2]; s.GridZ1 = a[3]; s.GridStep = a[4]; }
            }, false));
            double[] r = s.Area;
            gridBoxes = new[]
            {
                Num(r[0], -2000, 2000, v => s.GridX0 = v), Num(r[1], -2000, 2000, v => s.GridX1 = v),
                Num(r[2], 0, 1200, v => s.GridZ0 = v), Num(r[3], 0, 1200, v => s.GridZ1 = v),
            };
            Pair("x", "", gridBoxes[0], "~", gridBoxes[1], "mm", HotArea);
            Pair("z", "", gridBoxes[2], "~", gridBoxes[3], "mm", HotArea);
            gridBoxes = gridBoxes.Concat(new[] { Row("网格步长", "mm", r[4], 0.05, 5, v => s.GridStep = v, HotArea) }).ToArray();
            foreach (NumBox b in gridBoxes) b.Parent.Enabled = !s.AutoGrid;
        }
    }

    /// <summary>属性页：手排，不用 TableLayoutPanel —— 行距固定（26，窄屏 24），名字靠左、值控件和单位靠右成一列，跟着面板宽度走；
    /// 整行的控件（细线小标题）铺满；AddFill 的那个控件撑满名字和右边之间。页高 = 各行高之和（外面的面板负责滚动）。</summary>
    sealed class PropPage : Panel
    {
        sealed class Line { public Control[] Left, Right; public Control Fill; public int H; public bool Full; }
        readonly List<Line> lines = new List<Line>();
        readonly int rowH;

        public PropPage(int rowH)
        {
            this.rowH = rowH;
            BackColor = Theme.Panel;
        }

        public bool Empty { get { return lines.Count == 0; } }

        /// <summary>测试用：同一行左右两组挤到一起、或伸出面板的第一处（行首的名字）；都排得开返回 null。</summary>
        internal string Overlap()
        {
            foreach (Line l in lines)
            {
                if (l.Full) continue;
                int leftEnd = l.Left.Max(c => c.Right), rightStart = l.Right.Length > 0 ? l.Right.Min(c => c.Left) : ClientSize.Width;
                if (l.Fill != null && (l.Fill.Left < leftEnd || l.Fill.Right > rightStart)) return l.Left[0].Text + "（撑满的那格）";
                if (l.Fill == null && leftEnd > rightStart) return l.Left[0].Text;
                if (l.Right.Concat(l.Left).Any(c => c.Right > ClientSize.Width || c.Left < 0)) return l.Left[0].Text + "（出界）";
            }
            return null;
        }

        public void Add(Control[] left, Control[] right, int height = 0) { Put(new Line { Left = left, Right = right, H = height > 0 ? height : rowH }); }
        public void AddFill(Control[] left, Control fill, Control[] right, int height = 0) { Put(new Line { Left = left, Right = right, Fill = fill, H = height > 0 ? height : rowH }); }
        public void AddFull(Control c) { Put(new Line { Left = new[] { c }, Right = new Control[0], H = c.Height, Full = true }); }

        void Put(Line l)
        {
            foreach (Control c in l.Left.Concat(l.Right)) Controls.Add(c);
            if (l.Fill != null) Controls.Add(l.Fill);
            lines.Add(l);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int pad = Theme.Px(12), gap = Theme.Px(4), y = Theme.Px(4), w = ClientSize.Width;   // 页顶留 4：第一行不一定是分组标题，参数行不贴着标题栏的线
            foreach (Line l in lines)
            {
                if (l.Full) { l.Left[0].SetBounds(pad, y, Math.Max(10, w - 2 * pad), l.H); y += l.H; continue; }
                int x = pad;
                foreach (Control c in l.Left) { c.Location = new Point(x, y + (l.H - c.Height) / 2); x += c.Width + gap; }
                int r = w - pad;
                for (int i = l.Right.Length - 1; i >= 0; i--) { Control c = l.Right[i]; c.Location = new Point(r - c.Width, y + (l.H - c.Height) / 2); r -= c.Width + gap; }
                if (l.Fill != null) l.Fill.SetBounds(x, y + (l.H - l.Fill.Height) / 2, Math.Max(Theme.Px(30), r - x), l.Fill.Height);
                y += l.H;
            }
            int h = y + Theme.Px(10);
            if (Height != h) Height = h;
        }
    }
}
