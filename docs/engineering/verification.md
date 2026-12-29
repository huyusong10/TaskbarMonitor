# 验证手册

所有代码改动在提交与分发前须按本手册完成静态编译、单元测试与实机核验。

## 自动化验证与编译门禁

[Directory.Build.props](../../Directory.Build.props) 开启 `TreatWarningsAsErrors=true` 与 `AnalysisLevel=latest-recommended`，编译本身即为静态分析门禁。

| 验证项 | 命令 | 覆盖范围 |
| :--- | :--- | :--- |
| 单元测试 | `dotnet test TaskbarMonitor.sln -c Release` | 覆盖 [HardwareFormatterTests.cs](../../tests/TaskbarMonitor.Tests/HardwareFormatterTests.cs)（显卡简称、温功频载、容量、网速、续航、硬件色类）与 [AppConfigTests.cs](../../tests/TaskbarMonitor.Tests/AppConfigTests.cs)（原子读写、越界钳位、损坏 JSON 回退） |
| 便携包全流程构建 | `.\scripts\publish.ps1` | 串联 `dotnet test`、`dotnet publish`（框架依赖）与 `dist\` 便携 zip 生成，验证 `app.ico` 正确嵌入 EXE |
| 独立版打包验证 | `.\scripts\publish.ps1 -SelfContained` | 仅在目标机不安装 `.NET 10 Desktop Runtime` 时验证独立包生成与启动 |

测试编写纪律：新逻辑按域归并至已有测试文件，严禁新建 `*-regressions` 杂烩文件，严禁关闭生产代码告警或放宽断言。

## 实机验收清单

发布新版本或改动采集层、任务栏层、界面层后，在真实 Windows 11 桌面逐项核对以下场景：

### 1. 基础渲染与交互验收

- **主题配色与等宽稳定**：逐一切换 4 套配色主题（实心彩标、墨曜深舱、全彩语义、赛博冷青）与 3 套外观样式（标准仪表槽、醒目大字、极简窄栏），核对浅深色 Win11 任务栏下文字锐度、`UHD770` 等长标签无截断，以及数值跳变和 GPU 休眠切换时零宽度抖动。
- **切窗口与悬浮保活**：连续进行普通窗口切换、Alt+Tab 切换、点击任务栏图标切窗及悬浮弹缩略图操作，确认常驻条不被误判全屏隐藏、不被任务栏压死，且不遮挡开始菜单与右键菜单。
- **原生右键菜单**：在常驻条上点右键，确认弹出 Win11 原生圆角阴影菜单、深浅主题与系统一致、二级子菜单展开正常、点击菜单外任意位置立即收起。
- **点击展开详情面板**：左键点击常驻条，确认详情面板对齐常驻条正上方弹出；核对 CPU 大小核频率、60 秒双线走势、RAM 物理与提交页、GPU 显存/风扇/休眠态、底部实时网速；点击面板外或按 `Esc` 立即收起，再次点击常驻条可稳定关闭不重弹。
- **左右停靠与零托盘唤出**：右键切换“靠右（系统托盘左侧）”确认紧贴托盘左缘不盖图标；切回靠左后，再次双击 `TaskbarMonitor.exe` 确认单实例互斥并复位前置。

### 2. 双目标机与降级场景验收

| 目标环境 | 必核要点 |
| :--- | :--- |
| 台式机（14900K + UHD 770 + RTX 5060 Ti） | CPU 封装温度/功耗/P 核与 E 核频率准确；未接线的 UHD 770 保持 D3 `休眠 / 0W` 不被唤醒；RTX 5060 Ti 走 NVML 读出温度/功耗/频率/占用/显存/上限；电池区自动隐藏；网速仅计入有默认网关的物理 `以太网`，不因过滤驱动或 TUN 代理翻倍 |
| 笔记本（125H + Intel Arc/Iris + RTX 4050） | 日常核显亮屏时 Arc/Iris 正常展示功耗、频率与 D3D 占用；RTX 4050 处于 D3 时保持 `休眠 / 0W` 且不触发间歇唤醒与风扇起飞；展开面板正常显示笔记本电池电量、充放电功率与预计续航；电池模式下开机计划任务可正常静默自启 |
| 降级环境（无 PawnIO / 缺独显 / 缺核显） | 卸载或未装 PawnIO 时程序正常启动，CPU 频率与负载走 Win32 兜底正常显示，展开面板顶部出现降级提示；缺物理 GPU 时自动缩减列数与卡片，不留空槽或报错弹窗 |
| 排障日志核验 | 通过右键“打开日志目录”检查 `%LocalAppData%\TaskbarMonitor\logs\app.log`，确认无未处理异常堆栈，且 `LHM`、`NVML` 状态记录清晰 |
