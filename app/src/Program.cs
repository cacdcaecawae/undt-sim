// 程序入口：直接打开仿真工作台（默认对接焊缝模板；新建 / 打开都在顶栏「文件 ▾」里）。命令行给了工程文件（.undt / 旧 .utweld）就打开它，打不开照常开模板、写原因。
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
