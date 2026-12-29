# TaskbarMonitor 仓库导航

协作红线见[根规则](../../AGENTS.md)，模块分层见[全局架构](../architecture.md)，回归验收见[验证手册](verification.md)。

## 按研发任务找源码入口

| 研发任务 | 优先查看 |
| :--- | :--- |
| 统一版本号、严格告警与静态分析开关 | [Directory.Build.props](../../Directory.Build.props)、[TaskbarMonitor.csproj](../../src/TaskbarMonitor/TaskbarMonitor.csproj) |
| 显卡简称压缩、品牌色分类、指标与网速格式化 | [HardwareFormatter.cs](../../src/TaskbarMonitor/Formatting/HardwareFormatter.cs)、[HardwareFormatterTests.cs](../../tests/TaskbarMonitor.Tests/HardwareFormatterTests.cs) |
| 配置持久化、参数钳位与停靠模式定义 | [AppConfig.cs](../../src/TaskbarMonitor/Models/AppConfig.cs)、[AppConfigTests.cs](../../tests/TaskbarMonitor.Tests/AppConfigTests.cs) |
| 快照数据契约与 60 点历史结构 | [HardwareSnapshot.cs](../../src/TaskbarMonitor/Models/HardwareSnapshot.cs) |
| CPU、Intel 核显、AMD GPU 采集与 Win32 CPU 降级 | [LhmHardwareProvider.cs](../../src/TaskbarMonitor/Sensors/LhmHardwareProvider.cs)、[Win32CpuFallback.cs](../../src/TaskbarMonitor/Sensors/Win32CpuFallback.cs) |
| 物理显卡 D0/D3 电源态检测与虚拟屏过滤 | [DevicePowerMonitor.cs](../../src/TaskbarMonitor/Sensors/DevicePowerMonitor.cs) |
| NVIDIA 独显原生 NVML 采集与按需详情 | [NvidiaGpuProvider.cs](../../src/TaskbarMonitor/Sensors/NvidiaGpuProvider.cs)、[NvmlNative.cs](../../src/TaskbarMonitor/Sensors/NvmlNative.cs) |
| 内存物理占用、提交页、缓存与内核池采集 | [MemorySensorProvider.cs](../../src/TaskbarMonitor/Sensors/MemorySensorProvider.cs) |
| 物理网卡网速采集与过滤驱动防翻倍 | [NetworkSensorProvider.cs](../../src/TaskbarMonitor/Sensors/NetworkSensorProvider.cs)、[SensorAndThemeContractTests.cs](../../tests/TaskbarMonitor.Tests/SensorAndThemeContractTests.cs) |
| 笔记本电池电量、续航与充放电功率 | [BatterySensorProvider.cs](../../src/TaskbarMonitor/Sensors/BatterySensorProvider.cs) |
| 任务管理器同源 PDH 全核效能与大小核/超线程拓扑探测 | [PdhCpuUtilitySampler.cs](../../src/TaskbarMonitor/Sensors/PdhCpuUtilitySampler.cs)、[CpuTopologyProvider.cs](../../src/TaskbarMonitor/Sensors/CpuTopologyProvider.cs)、[SensorAndThemeContractTests.cs](../../tests/TaskbarMonitor.Tests/SensorAndThemeContractTests.cs) |
| 按需进程 CPU（CycleTime）、RAM 专用内存、WDDM 显存与活跃 TCP 排行 | [SystemProcessSampler.cs](../../src/TaskbarMonitor/Sensors/SystemProcessSampler.cs)、[SensorAndThemeContractTests.cs](../../tests/TaskbarMonitor.Tests/SensorAndThemeContractTests.cs) |
| 统一采样周期调度、按区历史缓冲与诊断摘要 | [HardwareMonitorService.cs](../../src/TaskbarMonitor/Sensors/HardwareMonitorService.cs) |
| 双进程权限隔离（降权拉起、提权代理、SDDL）与命名管道通信 | [Program.cs](../../src/TaskbarMonitor/Program.cs)、[ProcessElevationHelper.cs](../../src/TaskbarMonitor/Ipc/ProcessElevationHelper.cs)、[SensorPipeProtocol.cs](../../src/TaskbarMonitor/Ipc/SensorPipeProtocol.cs)、[SensorAgentHost.cs](../../src/TaskbarMonitor/Ipc/SensorAgentHost.cs)、[SensorPipeClient.cs](../../src/TaskbarMonitor/Ipc/SensorPipeClient.cs) |
| 纯 Win32 任务栏分层子窗嵌入、多屏追踪与托盘左缘锚定 | [TaskbarChildHost.cs](../../src/TaskbarMonitor/Taskbar/TaskbarChildHost.cs)、[TaskbarTracker.cs](../../src/TaskbarMonitor/Taskbar/TaskbarTracker.cs)、[NativeMethods.cs](../../src/TaskbarMonitor/Taskbar/NativeMethods.cs) |
| Windows 11 原生右键菜单与主题同步 | [NativeContextMenu.cs](../../src/TaskbarMonitor/Taskbar/NativeContextMenu.cs) |
| 计划任务静默提权开机自启 | [StartupManager.cs](../../src/TaskbarMonitor/Taskbar/StartupManager.cs) |
| 常驻条 4 套配色主题冻结色板与详情极性映射 | [BarThemePalette.cs](../../src/TaskbarMonitor/UI/BarThemePalette.cs)、[SensorAndThemeContractTests.cs](../../tests/TaskbarMonitor.Tests/SensorAndThemeContractTests.cs) |
| 常驻条三套版式离屏光栅化、无缝槽位命中区间与选中指示条 | [TaskbarBarRenderer.cs](../../src/TaskbarMonitor/UI/TaskbarBarRenderer.cs) |
| 按区精准图形化详情面板（CPU / GPU / RAM / NET 独立视图与槽位锚定切换） | [DetailPopoverWindow.xaml](../../src/TaskbarMonitor/UI/DetailPopoverWindow.xaml)、[DetailPopoverWindow.xaml.cs](../../src/TaskbarMonitor/UI/DetailPopoverWindow.xaml.cs) |
| 应用生命周期、全局异常兜底、零托盘二次唤出与菜单装配 | [App.xaml.cs](../../src/TaskbarMonitor/App.xaml.cs)、[AppLogger.cs](../../src/TaskbarMonitor/Infrastructure/AppLogger.cs) |
| 品牌矢量源与多尺寸可执行文件图标 | [logo.svg](../../assets/logo.svg)、[app.ico](../../assets/app.ico) |

## `scripts/` 脚本登记表

| 脚本路径 | 职责与调用方式 |
| :--- | :--- |
| [scripts/publish.ps1](../../scripts/publish.ps1) | 运行全量单元测试并将 `win-x64` Release 发布到 `publish\`，同步复制新机依赖脚本并生成 `dist\TaskbarMonitor-v<版本>-win-x64-<flavor>.zip`。支持 `-SelfContained`、`-SkipTests`、`-OutputDir`。 |
| [scripts/generate-icon.ps1](../../scripts/generate-icon.ps1) | 使用 WPF 矢量渲染引擎按 [logo.svg](../../assets/logo.svg) 的 64×64 坐标系生成 8 尺寸高清 PNG-in-ICO（[app.ico](../../assets/app.ico)）。 |
| [scripts/install-deps.cmd](../../scripts/install-deps.cmd) | 纯 ASCII 新机运行依赖一键安装批处理，自动检测并按本地离线包、`winget`、官方签名下载三级方式安装 PawnIO 驱动与 `.NET 10 Desktop Runtime (x64)`，由 `publish.ps1` 自动打包进便携目录。 |
