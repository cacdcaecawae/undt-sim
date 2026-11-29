// 工作台的模型树和消息（外壳见 WeldForm.cs）：
//   模型树的行：工件 / 探头 / 缺陷 (n) + 每条缺陷 / 环境 / 成像范围，各带灰色短摘要和状态点（● 改过还没算、⚠ 参数不合理、○ 缺陷关闭；最新不画）；
//   选中节点 → 属性面板换页；选中的缺陷、自定义的成像范围在三维和截面里洋红标出；缺陷的新增（7 种）/ 复制 / 启用关闭 / 删除（右键、行尾 ＋、Delete 键、属性页按钮）。
//   消息抽屉：参数错误（红）、提示（橙）、说明（灰：临界角、实际采样率），点一条跳到对应节点。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace UndtSim
{
    partial class WeldForm
    {
        const string MixedHint = "仿真波型是「仅主波」，当前视图包含其他波型";
        bool mixed;          // 多视图大图里有「仅主波」正演算不出来的视图（提示）
        int nodeHot = -1;    // 选中节点对应的洋红高亮（HotPlate …）

        void WireTree()
        {
            tree.Selected += () => { nodeHot = HotOf(tree.Stage, tree.Flaw); fieldHot = -1; Hot(nodeHot); ShowProps(); SyncRibbon(); };
            tree.Picked += () => { if (tree.Compact) FoldTree(false); };   // 左栏收成图标条时点一个阶段：展开左栏（属性页在图标条下面放不下）
            tree.Fold.Click += (s, e) => FoldTree(!tree.Compact);
            tree.AddFlaw += kind => BeginInvoke((Action)(() => AddFlaw(kind)));   // 菜单可能是属性页上「新增缺陷」弹的：等菜单关了再重建属性页
            tree.CopyFlaw += CopyFlaw;
            tree.ToggleFlaw += k =>
            {
                WeldFlaw f = setup.Flaws[k];
                f.On = !f.On;
                Edit(WeldSetup.StageFlaws, f);
                if (tree.Stage == WeldSetup.StageFlaws) ShowProps();   // 属性页上的开关跟着变
            };
            tree.DeleteFlaw += DeleteFlaw;
        }

        /// <summary>选回默认节点：有缺陷选第一条（最常改的），没有选工件。</summary>
        void SelectDefault() { tree.Select(setup.Flaws.Count > 0 ? WeldSetup.StageFlaws : WeldSetup.StagePiece, setup.Flaws.Count > 0 ? 0 : -1); }

        /// <summary>选中节点本身标不标洋红：只标局部的 —— 某条缺陷、自定义的成像范围。选「工件」「探头」不标（整块板子染成洋红太扎眼，
        /// 自动的成像范围就是整张图，标了等于没标）；具体输入框有焦点时照旧标那个框管的东西（FieldEnter）。</summary>
        int HotOf(int stage, int flaw)
        {
            if (stage == WeldSetup.StageFlaws) return flaw >= 0 ? HotFlaw + flaw : -1;
            return stage == WeldSetup.StageArea && !setup.AutoGrid ? HotArea : -1;
        }

        internal void AddFlaw(int kind)
        {
            setup.AddFlaw(kind);
            Touch(WeldSetup.StageFlaws);
            Changed();
            tree.Select(WeldSetup.StageFlaws, setup.Flaws.Count - 1);
        }

        internal void CopyFlaw(int k)
        {
            setup.CopyFlaw(k);
            Touch(WeldSetup.StageFlaws);
            Changed();
            tree.Select(WeldSetup.StageFlaws, setup.Flaws.Count - 1);
        }

        /// <summary>删第 k 个缺陷，选中挪到它后面那条（删的是最后一条就前面那条；一条不剩选「缺陷」）。</summary>
        internal void DeleteFlaw(int k)
        {
            if (k < 0 || k >= setup.Flaws.Count) return;
            setup.Flaws.RemoveAt(k);
            Touch(WeldSetup.StageFlaws);
            Changed();
            tree.Select(WeldSetup.StageFlaws, setup.Flaws.Count > 0 ? Math.Min(k, setup.Flaws.Count - 1) : -1);
        }

        /// <summary>按现在的参数、诊断和「改过」给模型树一套行（选中保持在同一节点）。</summary>
        void RefreshTree()
        {
            WeldSetup s = setup;
            CalibrationProfile cp = s.Cal;
            var rows = new List<ModelTree.Row>
            {
                // 184 px 的树摘要只有 88 px（约 7 个字）：工件类型写两个字（「对接焊缝 · 碳钢」91 px 放不下），探头不写楔块外形（「16 阵元 · 切角 36°」被截成「切角…」，丢的正是角度；外形在属性页），
                // 接触式写「接触」（「16 阵元 · 接触式」97 px）。shortcut: 128 阵元配两位数角（「128 阵元 · 37.5°」97 px）还会截，真要用再把阵元数挪进属性页
                // 绑了标定档案：工件写「实测α」（衰减用档案的）、探头写「实测谱」（系统谱是档案的整链响应）、环境写连续 η_eff（不吸附回四档）；数值和来源在属性页
                TreeRow(WeldSetup.StagePiece, -1, "工件", PieceShort(s) + " · " + (cp != null ? "实测α" : WeldSetup.MaterialNames[Math.Max(0, Math.Min(3, s.Material))])),
                TreeRow(WeldSetup.StageProbe, -1, "探头", (cp != null ? "实测谱" : s.Elements + " 阵元") + " · " + (s.HasWedge ? Theme.Num(s.WedgeAngle, "0.#") + "°" : "接触")),
                TreeRow(WeldSetup.StageFlaws, -1, "缺陷 (" + s.Flaws.Count + ")", ""),
            };
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                ModelTree.Row r = TreeRow(WeldSetup.StageFlaws, k, f.Id.Length > 0 ? f.Id : "缺陷 " + (k + 1), f.Id.Contains(f.KindName) ? "" : f.KindName);
                r.On = f.On;
                rows.Add(r);
            }
            rows.Add(TreeRow(WeldSetup.StageEnv, -1, "环境", cp != null ? "η " + (cp.EtaUsed != null ? Theme.Num(cp.EtaUsed.Value, "0.###") + " /m" : "未辨识") : "散斑 " + WeldSetup.SpeckleNames[Math.Max(0, Math.Min(3, s.Speckle))]));
            rows.Add(TreeRow(WeldSetup.StageArea, -1, "成像范围", s.AutoGrid ? "自动" : "自定义"));   // 200 px 的树放不下步长（「自定义 0.2 mm」会被截断），步长在属性页
            tree.SetRows(rows);
        }

        static string PieceShort(WeldSetup s) { int i = Array.IndexOf(WeldSetup.PieceKeys, s.Piece); return i >= 0 ? new[] { "平板", "焊缝", "锻件" }[i] : s.PieceName; }

        ModelTree.Row TreeRow(int stage, int flaw, string text, string summary) { return new ModelTree.Row { Stage = stage, Flaw = flaw, Text = text, Summary = summary, State = StateOf(stage, flaw) }; }

        // 状态点：⚠ 参数不合理（「缺陷」行跟着它下面出错的那条）> ○ 缺陷关闭 > ● 手动模式下改过还没算 > ✓
        int StateOf(int stage, int flaw)
        {
            Problem p = problem;
            if (p != null && p.Stage == stage && (flaw < 0 || p.Flaw == flaw)) return ModelTree.Error;
            if (flaw >= 0 && !setup.Flaws[flaw].On) return ModelTree.Off;
            bool dirty = flaw >= 0 ? dirtyFlaws.Contains(setup.Flaws[flaw]) : dirtyStage[stage] || stage == WeldSetup.StageFlaws && dirtyFlaws.Count > 0;
            return manual && dirty ? ModelTree.Pending : ModelTree.Ok;
        }

        /// <summary>节点名（消息右边那列、属性面板标题）：阶段名，缺陷用它的名字。</summary>
        string NodeName(int stage, int flaw) { return stage == WeldSetup.StageFlaws && flaw >= 0 && flaw < setup.Flaws.Count ? setup.Flaws[flaw].Id : ModelTree.Names[stage]; }

        /// <summary>消息抽屉：当前的参数错误、提示、说明（不是历史；历史在日志里）。</summary>
        void RefreshMessages()
        {
            var list = new List<MessageList.Msg>();
            Action<int, string, int, int> add = (level, text, stage, flaw) => list.Add(new MessageList.Msg { Level = level, Text = text, Stage = stage, Flaw = flaw, Where = stage < 0 ? "" : NodeName(stage, flaw) });
            if (engineError != null) add(MessageList.Failure, "仿真内核不可用：" + engineError, -1, -1);
            if (problem != null) add(MessageList.Failure, problem.Text, problem.Stage, problem.Flaw);
            if (computeError != null) add(MessageList.Failure, "仿真内核出错：" + computeError, -1, -1);
            if (refError != null) add(MessageList.Warning, "参考孔标定失败：" + refError + "。固定增益改按这一帧最大值归一" + (setup.Noise ? "，电子噪声没加" : ""), -1, -1);
            if (noticeLevel >= MessageList.Warning && notice.Length > 0) add(noticeLevel, notice, -1, -1);
            string hint = problem == null ? setup.Hint() : null;
            if (hint != null) add(MessageList.Warning, hint, WeldSetup.StageProbe, -1);
            if (mixed) add(MessageList.Warning, MixedHint, WeldSetup.StageEnv, -1);
            CalibrationState cs = problem == null ? CalibrationResolver.Resolve(setup, ModeKey) : null;   // 标定：外推、未验证（琥珀）和说明，点一条跳到超出的那个缺陷 / 节点
            if (cs != null) foreach (CalNote n in cs.Notes) add(n.Level, n.Text, n.Stage, n.Flaw);
            if (setup.HasWedge) add(MessageList.Info, setup.CriticalNote(), WeldSetup.StageProbe, -1);
            if (fsText != null) add(MessageList.Info, fsText, WeldSetup.StageProbe, -1);
            drawer.Messages.Set(list);
        }
    }
}
