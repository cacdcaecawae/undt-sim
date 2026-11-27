// 程序入口：打开仿真工作台窗口，先到窗口里的启动页（新建空白 / 打开和最近 / 示例）。命令行给了工程文件（.undt / 旧 .utweld）就直接打开它进工作台，打不开停在启动页、写原因。
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UndtSim
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            // 按系统 DPI 画（字清楚）；不设的话 125% 缩放下整个窗口被拉伸，字是糊的。界面尺寸见 Theme.Px
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(WeldForm.Launch(args.Length > 0 ? args[0] : null));
        }
    }
}
