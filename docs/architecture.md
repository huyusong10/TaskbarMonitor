# TaskbarMonitor 全局架构

TaskbarMonitor 采用单可执行文件双进程隔离架构（.NET 10）：普通权限 UI 进程与 `explorer.exe` 同权将纯 Win32 分层子窗直接嵌入 Windows 11 任务栏并按需展开图形化仪表盘，高权限无头采集代理（`--sensor`）经命名管道推送硬件遥测。按任务找源码见[仓库导航](engineering/repository-map.md)，验证流程见[验证手册](engineering/verification.md)，安装与操作见 [README](../README.md)。

## 模块依赖方向

依赖严格单向流动：模型与格式化层不依赖采集或 UI；采集层与任务栏互操作层互不依赖；`Ipc/` 封装双进程权限边界与命名管道协议；[Program.cs](../src/TaskbarMonitor/Program.cs) 按运行身份路由至无头采集代理或 WPF UI 入口 [App.xaml.cs](../src/TaskbarMonitor/App.xaml.cs)。

```mermaid
flowchart LR
  M["Models / Infrastructure"] --> F["Formatting"]
  M --> S["Sensors"]
  F --> S
  S --> I["Ipc (Agent & Pipe Client)"]
  M --> T["Taskbar (Win32 Child & Menu)"]
  M --> U["UI (Renderer & Dashboard)"]
  F --> U
  T --> U
  I --> A["Program / App 编排入口"]
  T --> A
  U --> A
```

- **模型与基础设施**（[AppConfig.cs](../src/TaskbarMonitor/Models/AppConfig.cs)、[HardwareSnapshot.cs](../src/TaskbarMonitor/Models/HardwareSnapshot.cs)、[AppLogger.cs](../src/TaskbarMonitor/Infrastructure/AppLogger.cs)）：定义不可变快照、配置原子写入（临时文件替换）与越界参数钳位，以及上限 512 KB 的零依赖本地滚动日志。
- **格式化层**（[HardwareFormatter.cs](../src/TaskbarMonitor/Formatting/HardwareFormatter.cs)）：显卡型号压缩、硬件品牌色分类、温控分级与四类指标格式化（含数值与单位拆分）的单一真相源，与 UI 彻底解耦以便纯内存单元测试。
- **采集层**（`src/TaskbarMonitor/Sensors/`）：通过 [HardwareMonitorService.cs](../src/TaskbarMonitor/Sensors/HardwareMonitorService.cs) 采用“单一主时钟 + 节拍分频 + 按区按需详采”调度（每 1 拍采 CPU/GPU/快路径网速与会话累计流量、每 2 拍采内存、每 5 拍且仅 CPU 详情展开时采电池 WMI、每 10 拍重扫物理显卡与物理网卡列表缓存）；[SystemProcessSampler.cs](../src/TaskbarMonitor/Sensors/SystemProcessSampler.cs) 与 NVML 进程查询仅在对应分区详情展开时按 `DetailSectionKind` 触发（每核负载、CPU/RAM/显存/活跃 TCP Top 5 进程），收起期间零历史数组拷贝与零额外采样。
- **双进程隔离与管道层**（`src/TaskbarMonitor/Ipc/`）：[ProcessElevationHelper.cs](../src/TaskbarMonitor/Ipc/ProcessElevationHelper.cs) 负责借用 `explorer.exe` 令牌降权拉起普通权限 UI 或按需 `runas` 提权启动采集代理；[SensorPipeProtocol.cs](../src/TaskbarMonitor/Ipc/SensorPipeProtocol.cs) 以限当前用户 SID + Medium 强制完整性标签（SDDL）构造安全命名管道；[SensorAgentHost.cs](../src/TaskbarMonitor/Ipc/SensorAgentHost.cs) 以零 WPF 无头模式承载高权限采样与自启任务操作并监听父 UI 存活；[SensorPipeClient.cs](../src/TaskbarMonitor/Ipc/SensorPipeClient.cs) 在用户拒绝 UAC 时无缝降级至同进程非管理员采样。
- **任务栏与系统壳层**（`src/TaskbarMonitor/Taskbar/`）：零 WinForms 依赖；[TaskbarChildHost.cs](../src/TaskbarMonitor/Taskbar/TaskbarChildHost.cs) 在普通权限下直接于 `Shell_TrayWnd` 内创建 `WS_CHILD | WS_CLIPSIBLINGS | WS_EX_LAYERED` 子窗，经 `UpdateLayeredWindow` 贴 32 位透明位图并同步承接鼠标点击与解锁拖动；同时封装多屏追踪、Win32 原生右键菜单与计划任务静默提权自启。
- **界面层**（`src/TaskbarMonitor/UI/`）：UI 进程启用 `RenderMode.SoftwareOnly` 降低内存并避免占用笔记本 GPU 上下文；[BarThemePalette.cs](../src/TaskbarMonitor/UI/BarThemePalette.cs) 冻结 4 套配色色板；[TaskbarBarRenderer.cs](../src/TaskbarMonitor/UI/TaskbarBarRenderer.cs) 以脏值对比 + `RenderTargetBitmap` 离屏光栅化常驻条，并导出各槽位无缝命中区间与激活底部指示条；[DetailPopoverWindow.xaml.cs](../src/TaskbarMonitor/UI/DetailPopoverWindow.xaml.cs) 按点击槽位原地无闪烁切换 CPU / GPU / RAM / NET 独立图形化详情卡片并锚定至对应槽位正上方。

## 多源采集与降级契约

采集采用“硬件原生接口优先、系统低开销接口兜底、缺件自动收口”策略：

| 采集域 | 主采集通道 | 降级与保护边界 | 深入依据 |
| :--- | :--- | :--- | :--- |
| CPU | `LibreHardwareMonitorLib 0.9.6`（内置 PawnIO 驱动）+ 原生 [PdhCpuUtilitySampler.cs](../src/TaskbarMonitor/Sensors/PdhCpuUtilitySampler.cs) | 温度、功耗与 P/E 核频率由 LHM 读取（未装 PawnIO 时由 [Win32CpuFallback.cs](../src/TaskbarMonitor/Sensors/Win32CpuFallback.cs) 兜底频率）；总负载与每逻辑核负载优先采任务管理器同源 `PDH % Processor Utility`，进程排行采硬件 `CycleTime` 差分，规避 Win11 VBS/异构核心下传统滴答仅在 Core 0 记账的缺陷 | [GPU 休眠与降级](knowledge/gpu-d3-sleep-and-fallback.md) |
| NVIDIA 独显 | 直调驱动自带 `nvml.dll`（[NvidiaGpuProvider.cs](../src/TaskbarMonitor/Sensors/NvidiaGpuProvider.cs)） | 轮询前先经 [DevicePowerMonitor.cs](../src/TaskbarMonitor/Sensors/DevicePowerMonitor.cs) 查 `DEVPKEY_Device_PowerData`，D3 休眠时延迟初始化并跳过查询；无 N 卡静默跳过 | [GPU 休眠与降级](knowledge/gpu-d3-sleep-and-fallback.md) |
| Intel 核显 / AMD GPU | LHM `GpuIntel`（IGCL/D3D）与 `GpuAmd` | 同样受 D3 休眠拦截；Intel 核显无 `GPU Core` 负载时按任务管理器口径取所有 `D3D*` 引擎最大值；无物理卡时不生成槽位 | [GPU 休眠与降级](knowledge/gpu-d3-sleep-and-fallback.md) |
| 内存 RAM | Win32 `GetPerformanceInfo`（[MemorySensorProvider.cs](../src/TaskbarMonitor/Sensors/MemorySensorProvider.cs)） | 免驱动零提权，一次调用获取物理占用、可用、缓存、提交页、提交上限/峰值与内核池 | 无外部驱动依赖 |
| 实时网速 NET | `NetworkInterface`（[NetworkSensorProvider.cs](../src/TaskbarMonitor/Sensors/NetworkSensorProvider.cs)） | 优先统计带默认网关且排除 `-000x` NDIS 过滤层与虚拟/TUN 关键词的物理网卡；无物理网卡时自动逐级降级 | [网速防重复统计](knowledge/network-filter-driver-double-count.md) |
| 笔记本电池 | `GetSystemPowerStatus` + 按需 WMI 功率（[BatterySensorProvider.cs](../src/TaskbarMonitor/Sensors/BatterySensorProvider.cs)） | 仅在详情面板展开时读取；无系统电池（台式机）直接返回 `null` 并自动隐藏电池区 | 按需采集，收起零开销 |

## 窗口层级、停靠与生命周期

- **同权限任务栏真子窗（绝对 0 闪烁）**：普通权限 UI 进程在目标任务栏（主屏 `Shell_TrayWnd`、副屏 `Shell_SecondaryTrayWnd`）内直接创建 `WS_CHILD | WS_CLIPSIBLINGS | WS_EX_LAYERED` 子窗，置顶于底层 XAML 渲染层 `DesktopWindowContentBridge` 上方；切应用、Alt+Tab、悬浮任务栏图标与全屏避让均随任务栏内核级一体同步，无需 Z-order 抢夺钩子；独立隐藏广播窗监听 `TaskbarCreated` 在 Explorer 重启后自动重挂（详规见[任务栏层级与悬浮](knowledge/taskbar-zorder-and-hover.md)）。
- **左右双锚点、版式与配色解耦**：靠左模式锚定任务栏左缘，靠右模式锚定托盘左缘（`TrayNotifyWnd` / `ClockButton`）。外观版式（标准仪表槽 `118/122/68 DIP`、醒目大字 `98/106/74 DIP`、极简窄栏 `72/68/62 DIP`）与配色主题（实心彩标、墨曜深舱、全彩语义、赛博冷青）解耦自由组合，数据不变时跳过光栅化与 `UpdateLayeredWindow`。
- **零托盘、按区详情卡片与静音自启**：右键同步调用 Win32 原生菜单 [NativeContextMenu.cs](../src/TaskbarMonitor/Taskbar/NativeContextMenu.cs)；左键在同步栈帧按点击坐标命中对应槽位，原地打开或无闪烁切换 `DetailPopoverWindow` 并向采集代理下发精确 `DetailScope` 补采（支持 `← / →` 切区）。开机计划任务由高权限代理执行（`HighestAvailable`），登录后静默启动高权限实例并自动借 `explorer.exe` 令牌降权拉起普通权限 UI，全程零 UAC 弹窗。
