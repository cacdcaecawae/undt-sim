// 数值输入框：只认数字，回车或离开时提交；没打字离开不改值。
using System;
using System.Globalization;
using System.Windows.Forms;

namespace UndtSim
{
    /// <summary>数值输入框（对应 MATLAB numeric uieditfield）：回车或离开时生效，非数字或超出范围退回原值。数字一律按「.」小数点读写，不跟系统地区设置。</summary>
    class NumBox : TextBox
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        double val;
        internal double Min = double.MinValue, Max = double.MaxValue;
        internal bool Integer;
        /// <summary>&gt; 0：悬停滚轮、有焦点时 ↑ / ↓ 按这个步长改、马上生效（只给发 tx / 收 rx / 动态范围这种高频框；属性页的不开：滚属性面板时不误改板厚、角度）。</summary>
        internal double WheelStep;
        internal event EventHandler ValueChanged;

        internal NumBox(double v)
        {
            TextAlign = HorizontalAlignment.Right;
            Value = v;
        }

        /// <summary>NaN = 空着（向导里描述实物的尺寸不给编的默认值，没填外壳描红边）。</summary>
        internal double Value
        {
            get { return val; }
            set { val = value; Text = Shown(value); }
        }

        static string Shown(double v) { return double.IsNaN(v) ? "" : v.ToString("G6", Inv); }

        /// <summary>打了字还没回车/离开（外壳描蓝边提示）。</summary>
        internal bool Typing { get { return Text != Shown(val); } }

        internal void Commit()
        {
            // 没打字就不读回：框里只显示 6 位有效数字，读回来会把模板的 1.1799999475479126 改成 1.18（点进去再点出来就「已改」）
            if (!Typing) { if (Parent != null) Parent.Invalidate(); return; }
            double v;
            if (!double.TryParse(Text, NumberStyles.Float, Inv, out v) || double.IsNaN(v) || double.IsInfinity(v) || v < Min || v > Max) v = val;   // NaN 和上下限比较都是 false，要单独挡
            if (Integer) v = Math.Round(v);
            bool changed = v != val;
            Value = v;
            if (Parent != null) Parent.Invalidate();   // 文字没变（"1.2" 回车）不触发 TextChanged，外壳的蓝边要手动刷掉
            if (changed && ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        // 按 WheelStep 走一步（夹在 Min ~ Max；打了字没提交的先提交）
        void Step(int dir)
        {
            Commit();
            double v = Math.Max(Min, Math.Min(Max, val + dir * WheelStep));
            if (Integer) v = Math.Round(v);
            if (v == val) return;
            Value = v;
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (WheelStep <= 0 || e.Delta == 0) { base.OnMouseWheel(e); return; }
            Step(Math.Sign(e.Delta));
            var h = e as HandledMouseEventArgs;
            if (h != null) h.Handled = true;   // 不往外传：外面的面板不跟着滚
        }

        protected override bool IsInputKey(Keys k) { return WheelStep > 0 && (k == Keys.Up || k == Keys.Down) || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { Commit(); e.SuppressKeyPress = true; }
            else if (WheelStep > 0 && (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down)) { Step(e.KeyCode == Keys.Up ? 1 : -1); e.Handled = e.SuppressKeyPress = true; return; }
            base.OnKeyDown(e);
        }

        /// <summary>测试用：悬停滚一格（delta = ±120）、按一个键，走和鼠标键盘一样的路。</summary>
        internal void WheelForTest(int delta) { OnMouseWheel(new HandledMouseEventArgs(MouseButtons.None, 0, 1, 1, delta)); }
        internal void KeyForTest(Keys k) { OnKeyDown(new KeyEventArgs(k)); }

        protected override void OnLeave(EventArgs e)
        {
            Commit();
            base.OnLeave(e);
        }
    }
}
