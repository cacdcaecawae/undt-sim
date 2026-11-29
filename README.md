# UNDT Sim

超声相控阵半解析仿真与成像桌面软件（Windows）。一个仓库里三层：

| 目录 | 内容 |
|---|---|
| `engine\` | 原生内核 `undt.dll`（C++17，CMake + MSVC，静态运行时，只依赖 KERNEL32；有 NVIDIA 显卡时运行时加载 `nvcuda.dll` + 内嵌 PTX 自动用 GPU）。C ABI 见 `undt_api.h`，和 Python 必须一致的规则见 `SPEC.md` |
| `python\` | Python 黄金基准库 `undt`（数学真值）、物理自检与 CPU / GPU / Python 三方对拍测试、示例 |
| `app\` | 桌面端 `UndtSim.exe`（C# 7.3 / .NET Framework 4.8 WinForms，P/Invoke 调 `undt.dll`）：平板试块 / 对接焊缝 / 圆柱锻件，S 扫 / TFM / 21 视图小图墙 / 声场 / A 扫 / 三维 |
| `grab\` | 采集小进程 `TpacGrab.exe`（C# 控制台，一行 JSON 请求 → 一行 JSON 响应）：TPAC OEMPA 真机 FMC 采集（SDK 运行库放 `ext\tpac\`，不入库；真机部分编成 `TpacGrabSdk.dll`，运行时才加载）、`--mock` 用 `undt.dll` 合成的可编程模拟源、导入已有 PaStudio / TpacGrab 文件。`UndtSim.exe` 不引用 TPAC SDK |
| `contracts\` | 标定数据契约 v2：`.undtset.json` / `.undtcal.json` 的 JSON Schema 和黄金样例（Python / C# 共用） |
| `docs\` | 算法与架构说明、引擎接口协议、CIVA 对比记录、界面风格与演进路线 |

## 新机器上从零开始

1. 装 **Visual Studio 2019 或 2022**（Community 或 Build Tools 都行），勾选工作负载「使用 C++ 的桌面开发」（含 MSVC 和 CMake）与「.NET 桌面开发」。`build.bat` 用 vswhere 自动找，不用改任何路径。
2. 克隆并构建、启动：

   ```bat
   git clone https://github.com/cacdcaecawae/undt-sim.git
   cd undt-sim
   build.bat        :: bin\undt.dll + bin\UndtSim.exe，零警告
   start.bat        :: 缺什么先构建，再打开软件
   ```

3. 双击打开（窗口最大化）先是启动页：「+ 新建工程」选工件类型（对接焊缝 / 平板试块 / 圆柱锻件；「包含示例缺陷」关着是空白工程，开着带演示缺陷）、「打开工程…」或点最近工程；`UndtSim.exe 工程.undt` 跳过启动页直接进工作台。
   工作台：顶部菜单行 + 功能区（工程 / 模型 / 计算 / 成像 / 色窗 / 视图 / 输出），左栏模型树（工件 → 探头 → 缺陷 → 环境 → 成像范围）在上、属性在下，
   右边图形区：三维、截面成像、底部面板（A 扫 / 剖线 / 原始 FMC / 消息 / 日志）。图形区两种布局，分隔条都能拖：「三维在上」（焊缝、平板默认）和「并排」（截面 | 三维，锻件默认），
   在「视图 ▾」或功能区「布局 ▾」里换；用的布局和分隔条位置下次打开照旧。新建 / 打开后先只有三维，按 `F5`（功能区 ▶ 计算）第一次计算后才出截面和底部面板。
   新建工程、打开（`.undt`，兼容旧版 `.utweld`）、保存、返回启动页都在「文件 ▾」（功能区「工程」组也有）：`Ctrl+O` 打开、`Ctrl+S` 保存、`Ctrl+Shift+S` 另存为。
   默认实时计算；功能区切到「手动」后改参数只标过期，`F5` 计算（一帧太慢时会自动转手动）。
   实验标定向导：「标定 ▾ → 新建实验标定向导…」四步（① 系统体检 → ② 参考试块 → ③ 目标件材料 → ④ 留出盲测与体检单），采集走 `TpacGrab.exe`
   （直连 TPAC / 模拟 / 导入文件夹），求解调 `python -m undt.expcal`（要仓库的 `.venv`），出来的 `.undtcal.json` 一键应用到当前工程。
   上真机三步：① 把 TPAC SDK 运行库目录（PaStudio 的 `bin\sdk\` 整个目录）拷成本仓库的 `ext\tpac\`；② 运行 `build.bat`（这时才会编出 `bin\TpacGrabSdk.dll`）；
   ③ 接好仪器，先在命令行试 `bin\TpacGrab.exe status --json "{\"address\":\"<仪器 IP:端口>\",\"hardware\":\"OEMPAmini\"}"`，通了再开向导选「直连 TPAC 仪器」。
   真机标定：「标定 ▾ → 导入标定配置」读离线工具（`python -m undt.expcal` fit → validate → publish）发布的 `.undtcal.json`，按实测整链谱、衰减、散斑和噪底回放，
   读数相对档案里的实测参考孔；档案存进工程文件，原档案删了也能打开。超出档案验证域的结果标「外推」/「未验证」。要 ABI 4 的 `undt.dll`（本仓库 `build.bat` 构建的就是）。

开发运行不需要任何许可证。有 NVIDIA 显卡时自动用 GPU（日志里写「焊缝仿真内核：CUDA: …」）；功能区「计算」组的 `GPU ▾` 菜单可换「仅 CPU 多线程」（或启动前设环境变量 `UNDT_BACKEND=cpu`）。

**可选的 VTK 三维渲染**：默认用系统自带的 WPF 三维。要用硬件 OpenGL 的 VTK 渲染，把预编译好的 `ext\vtk\`（`utsim3d.dll` + VTK 运行库）手动拷到仓库根目录即可；它不入库。`UNDT_RENDERER=wpf` 强制 WPF。

## 测试

```bat
test.bat         :: C#：UndtTests（ABI、工程文件、几何、实调引擎、GPU/CPU 对比）+ UiSmokeTest（启动页、模型树、两种布局、实时 / 手动、色标、底部面板、未保存提示、窄屏，截图 bin\ui_*.png）
test.bat py      :: 再加 Python 默认测试（约 15 s，不含对拍）
test.bat all     :: 再加 Python 全量（含对 bin\undt.dll 的 CPU / GPU / Python 三方对拍）
```

UiSmokeTest 的窗口开在屏幕外，只截自己的窗口；跑的时候别打开 `bin\UndtSim.exe`（会锁住 `bin\undt.dll`）。

## Python

需要 Python 3.11 和 [uv](https://docs.astral.sh/uv/)（没有 uv 也可以用 `py -3.11 -m venv .venv` 再 `pip install`）。国内网络加 `--index-url https://pypi.tuna.tsinghua.edu.cn/simple`。

```bat
uv venv .venv --python 3.11
uv pip install --python .venv\Scripts\python.exe -r python\pyproject.toml --extra dev --extra fast
build.bat py -q            :: 等于 cd python 后 ..\.venv\Scripts\python.exe -m pytest -q
build.bat py -m "" -q      :: 全量，含对拍
```

`numba` 是可选加速，没装时自动回退纯 NumPy。示例在 `python\examples\`（输出写到 `outputs\`，不入库）。

## 文档

- `AGENTS.md`：开发规范（物理铁律、五步算法自审、构建测试约定、跨语言契约）
- `engine\SPEC.md`：Python 与 C++ 必须逐条一致的规则；`engine\undt_api.h`：C ABI
- `docs\架构与算法说明.md`、`docs\引擎接口协议.md`、`docs\CIVA对比验证.md`、`docs\调研报告.md`
- `docs\界面风格与演进路线.md`：界面风格判断与后续里程碑（已拍板，M1 界面骨架已实施）
