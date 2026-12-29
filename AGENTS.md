# TaskbarMonitor 仓库协作与工程红线

动工前先读[全局架构](docs/architecture.md)，按任务查[仓库导航](docs/engineering/repository-map.md)，改动后按[验证手册](docs/engineering/verification.md)回归。涉及底层机制与历史踩坑先查[经验知识库](docs/knowledge/README.md)。

## 工程红线

1. **严禁高权限进程直接 `SetParent` 挂载到任务栏**：`explorer.exe` 运行在普通权限（Medium IL），禁止将高权限（High IL）窗口跨 UIPI 边界挂载到 `Shell_TrayWnd`。采用单 EXE 双进程隔离架构（`app.manifest` 声明 `asInvoker`）：普通权限 UI 进程以纯 Win32 `WS_CHILD | WS_CLIPSIBLINGS | WS_EX_LAYERED` 挂载为任务栏子窗（禁止对 WPF `AllowsTransparency` 顶层窗硬调 `SetParent`），高权限采集代理（`--sensor`）无头独立运行并通过限当前用户 SID 的 Medium IL 命名管道通信（见[任务栏层级与悬浮](docs/knowledge/taskbar-zorder-and-hover.md)）。
2. **严禁唤醒 D3 休眠 GPU**：严禁对 LHM 中的 `HardwareType.GpuNvidia` 调用 `Update()`；所有物理 GPU 轮询前必须先通过 `cfgmgr32.dll` 校验 `DEVPKEY_Device_PowerData`，处于 D3 态时跳过采集并输出休眠快照（见[GPU 休眠与降级](docs/knowledge/gpu-d3-sleep-and-fallback.md)）。
3. **常驻条等宽不抖动**：计算槽（CPU/GPU）、内存槽与网速槽均锁定固定宽度，任意硬件在活跃与休眠态切换、数值增减位数时总宽与相邻列位置必须零位移；数值统一开启表格等宽数字 `FontNumeralAlignment.Tabular`。
4. **收起零额外开销**：`DetailPopoverWindow` 收起期间不得渲染仪表盘与走势图，也不得轮询显存、风扇、电池或 D3D 细分引擎等扩展字段；仅由采集代理维护轻量 60 点环形缓冲（含网速序列）。
5. **原生系统右键菜单与零托盘兜底**：禁用 WinForms 自绘 `ContextMenuStrip`，统一走 Win32 `TrackPopupMenuEx` 配 `uxtheme` 深浅色同步；无托盘架构下禁止隐藏最后 1 个常驻项，且必须保留命名事件二次启动唤出机制（见[原生菜单与浮层焦点](docs/knowledge/native-menu-and-popover-focus.md)）。
6. **网速防多倍统计**：优先仅统计配置了默认网关且排除 NDIS 过滤层（`-000x`）与虚拟/TUN 关键词的物理网卡，无物理网卡时再逐级降级（见[网速防重复统计](docs/knowledge/network-filter-driver-double-count.md)）。
7. **单一真相源与编译零警告**：版本号与 `TreatWarningsAsErrors`、`AnalysisLevel` 统一归 [Directory.Build.props](Directory.Build.props)；显卡简称与指标格式化统一归 [HardwareFormatter.cs](src/TaskbarMonitor/Formatting/HardwareFormatter.cs)；EXE 图标与矢量源保持一致。
8. **注释与表达规范**：关键常量、驱动特判与执行顺序用中文注释标明依据；全仓（含代码、文档、界面文案）严禁使用间隔号 `U+00B7`。

## 测试与发布纪律

- 新增或修改格式化、配置校验等纯逻辑，同步补入 [tests/TaskbarMonitor.Tests/](tests/TaskbarMonitor.Tests/) 对应域测试文件；严禁新建 `*-regressions` 杂烩文件，严禁放宽断言或关闭生产代码告警。
- 发布前统一走 `.\scripts\publish.ps1` 执行全量测试与 Release 打包；`bin/`、`obj/`、`publish/`、`dist/` 不入库。

## 文档与知识维护

- 只维护长期约束、架构边界、使用与验证入口、高试错成本的避坑经验。同一事实只在一处完整说明，其他入口用相对链接指向。
- 禁止在文档中手抄目录树、文件数、用例数、包体积 MB 等动态统计，也禁止记录阶段进度和临时排障流水账（历史查 Git）。
- 新增或修改知识卡前先查[知识库索引](docs/knowledge/README.md)能否合并进已有卡片；常规缺陷优先靠单元测试防复发。
