// 工作台的模型树和消息（外壳见 WeldForm.cs）：
//   模型树的行：工件 / 探头 / 缺陷 (n) + 每条缺陷 / 环境 / 成像范围，各带灰色短摘要和状态点（✓ 最新、● 改过还没算、⚠ 参数不合理、○ 缺陷关闭）；
//   选中节点 → 属性面板换页、三维和截面洋红标出对应几何；缺陷的新增（7 种）/ 复制 / 启用关闭 / 删除（右键、行尾 ＋、Delete 键、属性页按钮）。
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
            tree.Selected += () => { nodeHot = HotOf(tree.Stage, tree.Flaw); fieldHot = -1; Hot(nodeHot); ShowProps(); };
            tree.Picked += () => FoldProps(false);   // 属性面板收着：点模型树任一节点（包括已选中的那个）就展开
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

        static int HotOf(int stage, int flaw)
        {
            switch (stage)
            {
                case WeldSetup.StagePiece: return HotPlate;
                case WeldSetup.StageProbe: return HotProbe;
                case WeldSetup.StageFlaws: return flaw >= 0 ? HotFlaw + flaw : -1;
                case WeldSetup.StageArea: return HotArea;
                default: return -1;
            }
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
            var rows = new List<ModelTree.Row>
            {
                TreeRow(WeldSetup.StagePiece, -1, "工件", s.PieceName + " · " + WeldSetup.MaterialNames[Math.Max(0, Math.Min(3, s.Material))]),
                TreeRow(WeldSetup.StageProbe, -1, "探头", s.Elements + " 阵元 · " + (s.HasWedge ? WeldSetup.ShapeNames[s.WedgeShape].Substring(0, 2) + " " + Theme.Num(s.WedgeAngle, "0.#") + "°" : "接触式")),
                TreeRow(WeldSetup.StageFlaws, -1, "缺陷 (" + s.Flaws.Count + ")", ""),
            };
            for (int k = 0; k < s.Flaws.Count; k++)
            {
                WeldFlaw f = s.Flaws[k];
                ModelTree.Row r = TreeRow(WeldSetup.StageFlaws, k, f.Id.Length > 0 ? f.Id : "缺陷 " + (k + 1), f.Id.Contains(f.KindName) ? "" : f.KindName);
                r.On = f.On;
                rows.Add(r);
            }
            rows.Add(TreeRow(WeldSetup.StageEnv, -1, "环境", "散斑 " + WeldSetup.SpeckleNames[Math.Max(0, Math.Min(3, s.Speckle))]));
            rows.Add(TreeRow(WeldSetup.StageArea, -1, "成像范围", s.AutoGrid ? "自动" : "自定义"));   // 200 px 的树放不下步长（「自定义 0.2 mm」会被截断），步长在属性页
            tree.SetRows(rows);
        }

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
            if (setup.HasWedge) add(MessageList.Info, setup.CriticalNote(), WeldSetup.StageProbe, -1);
            if (fsText != null) add(MessageList.Info, fsText, WeldSetup.StageProbe, -1);
            drawer.Messages.Set(list);
        }
    }
}
