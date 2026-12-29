# TaskbarMonitor 全局架构

TaskbarMonitor 由单进程 .NET 10 WPF 应用承载，按单一时钟周期采集本机硬件遥测并投射到 Windows 11 任务栏常驻条与按需展开的详情面板。按任务找源码见[仓库导航](engineering/repository-map.md)，验证流程见[验证手册](engineering/verification.md)，安装与操作见 [README](../README.md)。

## 模块依赖方向

依赖严格单向流动：模型与格式化层不依赖采集或 UI；采集层与任务栏互操作层互不依赖；只有应用入口 [App.xaml.cs](../src/TaskbarMonitor/App.xaml.cs) 负责编排采集周期、窗口联动与菜单命令。

```mermaid
flowchart LR
  M["Models / Infrastructure"] --> F["Formatting"]
  M --> S["Sensors"]
  F --> S
  M --> T["Taskbar (Win32)"]
  M --> U["UI (Bar & Popover)"]
  F --> U
  T --> U
  S --> A["App 编排入口"]
  T --> A
  U --> A
```

- **模型与基础设施**（[AppConfig.cs](../src/TaskbarMonitor/Models/AppConfig.cs)、[HardwareSnapshot.cs](../src/TaskbarMonitor/Models/HardwareSnapshot.cs)、[AppLogger.cs](../src/TaskbarMonitor/Infrastructure/AppLogger.cs)）：定义不可变快照、配置原子写入（临时文件替换）与越界参数钳位，以及上限 512 KB 的零依赖本地滚动日志。
- **格式化层**（[HardwareFormatter.cs](../src/TaskbarMonitor/Formatting/HardwareFormatter.cs)）：显卡型号压缩、硬件品牌色分类、温控分级与四类指标格式化（含数值与单位拆分）的单一真相源，与 UI 彻底解耦以便纯内存单元测试。
- **采集层**（`src/TaskbarMonitor/Sensors/`）：通过 [HardwareMonitorService.cs](../src/TaskbarMonitor/Sensors/HardwareMonitorService.cs) 采用“单一主时钟 + 节拍分频”调度（每 1 拍采 CPU/GPU/快路径网速、每 2 拍采内存、每 5 拍且仅展开面板时采电池 WMI、每 10 拍重扫物理显卡与物理网卡列表缓存），区分主节拍采样与按需展开补采，收起期间零历史数组拷贝与零诊断串拼接；单源异常隔离不阻断其他列刷新。
- **任务栏与系统壳层**（`src/TaskbarMonitor/Taskbar/`）：零 WinForms 依赖，封装 Win32 任务栏追踪、右侧托盘左缘锚定、全屏避让、同步 Z-order 维护、基于 WPF `HwndSource` 宿主的 Win32 原生右键菜单与任务计划程序静默提权自启。
- **界面层**（`src/TaskbarMonitor/UI/`）：启动期启用进程级软件渲染（`RenderMode.SoftwareOnly`）降低常驻内存并避免占用笔记本 GPU 上下文；[BarThemePalette.cs](../src/TaskbarMonitor/UI/BarThemePalette.cs) 冻结 4 套配色色板；[OverlayBarWindow.xaml.cs](../src/TaskbarMonitor/UI/OverlayBarWindow.xaml.cs) 负责脏值对比刷新与高 DPI 物理像素定位；[DetailPopoverWindow.xaml.cs](../src/TaskbarMonitor/UI/DetailPopoverWindow.xaml.cs) 负责按需渲染扩展指标与走势图。

## 多源采集与降级契约

采集采用“硬件原生接口优先、系统低开销接口兜底、缺件自动收口”策略：

| 采集域 | 主采集通道 | 降级与保护边界 | 深入依据 |
| :--- | :--- | :--- | :--- |
| CPU | `LibreHardwareMonitorLib 0.9.6`（内置 PawnIO 驱动） | 未装 PawnIO 或 LHM 缺失时由 [Win32CpuFallback.cs](../src/TaskbarMonitor/Sensors/Win32CpuFallback.cs)（`GetSystemTimes` 与 `CallNtPowerInformation`）接管频率与负载，仅温功耗显示 `--`；大小核频率取全核最高值 | [GPU 休眠与降级](knowledge/gpu-d3-sleep-and-fallback.md) |
| NVIDIA 独显 | 直调驱动自带 `nvml.dll`（[NvidiaGpuProvider.cs](../src/TaskbarMonitor/Sensors/NvidiaGpuProvider.cs)） | 轮询前先经 [DevicePowerMonitor.cs](../src/TaskbarMonitor/Sensors/DevicePowerMonitor.cs) 查 `DEVPKEY_Device_PowerData`，D3 休眠时延迟初始化并跳过查询；无 N 卡静默跳过 | [GPU 休眠与降级](knowledge/gpu-d3-sleep-and-fallback.md) |
| Intel 核显 / AMD GPU | LHM `GpuIntel`（IGCL/D3D）与 `GpuAmd` | 同样受 D3 休眠拦截；Intel 核显无 `GPU Core` 负载时按任务管理器口径取所有 `D3D*` 引擎最大值；无物理卡时不生成槽位 | [GPU 休眠与降级](knowledge/gpu-d3-sleep-and-fallback.md) |
| 内存 RAM | Win32 `GetPerformanceInfo`（[MemorySensorProvider.cs](../src/TaskbarMonitor/Sensors/MemorySensorProvider.cs)） | 免驱动零提权，一次调用获取物理占用、可用、缓存、提交页、提交上限/峰值与内核池 | 无外部驱动依赖 |
| 实时网速 NET | `NetworkInterface`（[NetworkSensorProvider.cs](../src/TaskbarMonitor/Sensors/NetworkSensorProvider.cs)） | 优先统计带默认网关且排除 `-000x` NDIS 过滤层与虚拟/TUN 关键词的物理网卡；无物理网卡时自动逐级降级 | [网速防重复统计](knowledge/network-filter-driver-double-count.md) |
| 笔记本电池 | `GetSystemPowerStatus` + 按需 WMI 功率（[BatterySensorProvider.cs](../src/TaskbarMonitor/Sensors/BatterySensorProvider.cs)） | 仅在详情面板展开时读取；无系统电池（台式机）直接返回 `null` 并自动隐藏电池区 | 按需采集，收起零开销 |

## 窗口层级、停靠与生命周期

- **物理像素精确定位**：常驻条通过 [TaskbarTracker.cs](../src/TaskbarMonitor/Taskbar/TaskbarTracker.cs) 读取目标显示器任务栏句柄（主屏 `Shell_TrayWnd`、副屏 `Shell_SecondaryTrayWnd`）、有效 DPI 与托盘左缘（`TrayNotifyWnd` / `ClockButton`），直接以 `SetWindowPos` 写入物理坐标，规避跨 DPI 多屏下 WPF 逻辑坐标偏移。
- **左右双锚点、版式与配色解耦**：靠左模式锚定任务栏左缘，靠右模式锚定托盘左缘并在 `SizeChanged` 时即时重算。外观版式（标准仪表槽 `118/122/68 DIP`、醒目大字 `98/106/74 DIP`、极简窄栏 `72/68/62 DIP`）与配色主题（实心彩标、墨曜深舱、全彩语义、赛博冷青）解耦自由组合；全部采用整数像素字号与高不透明实底，详情面板同步匹配深色主题极性，硬件休眠切换与数值跳变均不引起宽度位移。
- **零闪层级保活与全屏避让**：常驻条带 `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`，仅针对同屏非壳层、非工具窗、非 Cloaked 的真实全屏应用避让（排除 Alt+Tab 切换器、开始菜单、搜索与输入法覆盖层误判）。在 UI 线程同步响应前台切换、`Switch/Minimize` 与 `explorer.exe` 捕获/弹窗事件，直接单次 `SetWindowPos(HWND_TOPMOST, SWP_NOCOPYBITS | SWP_NOSENDCHANGING)` 拉回并辅以 20 ms 短脉冲补校与 200 ms 零开销巡检兜底，监听 `TaskbarCreated` 在 Explorer 重启后自动恢复（详规见[任务栏层级与悬浮](knowledge/taskbar-zorder-and-hover.md)）。
- **零托盘与按需展开**：右键统一调用 Win32 原生菜单 [NativeContextMenu.cs](../src/TaskbarMonitor/Taskbar/NativeContextMenu.cs)；左键点击唤起可激活的 `DetailPopoverWindow` 并立即补采一帧 `includeDetails: true` 扩展数据。无托盘状态下靠“禁止隐藏最后一项”与命名事件二次双击唤出保证永不失联（详规见[原生菜单与浮层焦点](knowledge/native-menu-and-popover-focus.md)）。
- **开机静默提权自启**：[StartupManager.cs](../src/TaskbarMonitor/Taskbar/StartupManager.cs) 通过 `schtasks.exe` 导入计划任务 XML（`HighestAvailable`、`DisallowStartIfOnBatteries=false`、`StopIfGoingOnBatteries=false`、`ExecutionTimeLimit=PT0S`、登录后延迟 5 秒），兼顾笔记本电池启动与无 UAC 静默自启。
