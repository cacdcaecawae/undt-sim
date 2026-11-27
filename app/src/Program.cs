// 程序入口：起始画面（新建平板试块 / 对接焊缝 / 圆柱锻件，或打开工程）→ 仿真工作台。命令行给了工程文件就直接打开它。
using System;
using System.IO;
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
            var start = new StartForm();
            if (args.Length > 0 && File.Exists(args[0])) start.Open(args[0]);   // 读不了就照常显示起始画面，红字写原因
            if (start.Setup == null) Application.Run(start);
            if (start.Setup != null) Application.Run(new WeldForm(start.Setup, start.File));
        }
    }
}
