# TaskbarMonitor

Windows 11 任务栏左下角硬件监控常驻条，面向单屏或多屏办公场景，支持 CPU 与核显、独显双 GPU 同屏展示。

## 特性

- **紧凑四项指标**：横向分列 2×2 等宽数字排版，实时显示温度、功耗、频率与占用率，高温自动局部变色。
- **双 GPU 采集与防唤醒**：
  - CPU 与 Intel 核显：使用 `LibreHardwareMonitorLib 0.9.6`（内置 PawnIO 签名驱动与 IGCL、D3D 采集）。
  - NVIDIA 独显：直调驱动自带 `nvml.dll`，原生支持 RTX 40 和 50 系列。
  - 每次轮询 GPU 前先通过 `cfgmgr32.dll` 检查设备电源状态，处于 D3 休眠时直接显示 `休眠` 与 `0W` 并跳过查询，防止唤醒笔记本 Optimus 独显或未接线的桌面核显。
- **Win11 任务栏融合**：透明无边框窗口透出原生任务栏材质，随系统深浅主题切换文字配色，支持全屏避让、多屏切换、右键解锁微调位置、Explorer 重启自动恢复，以及基于任务计划程序的静默提权自启。
- **本地排障日志**：零依赖滚动日志写入 `%LocalAppData%\TaskbarMonitor\logs\app.log`，自动限制单文件 512 KB。

## 目录结构

```text
TaskbarMonitor/
├── Directory.Build.props            # 统一版本、严格警告与确定性构建配置
├── TaskbarMonitor.sln               # 解决方案文件
├── assets/
│   ├── logo.svg                     # 棱镜芯片矢量 Logo 源文件
│   └── app.ico                      # 8 尺寸多帧高清图标（嵌入 EXE 与托盘）
├── scripts/
│   ├── generate-icon.ps1            # 矢量图标生成脚本
│   ├── install-deps.cmd             # 新机依赖（PawnIO 与 .NET 10）一键安装
│   └── publish.ps1                  # 一键测试与 Release 便携包打包脚本
├── src/TaskbarMonitor/              # WPF 主程序
│   ├── Formatting/                  # 显卡简称、品牌色分类与指标格式化
│   ├── Infrastructure/              # 滚动日志
│   ├── Models/                      # 配置与快照模型
│   ├── Sensors/                     # 电源态检测、NVML、LHM 采集与聚合
│   ├── Taskbar/                     # Win32 互操作、任务栏追踪、原生菜单与计划任务自启
│   └── UI/                          # 左下角样式 4 等宽常驻条窗口
└── tests/TaskbarMonitor.Tests/      # xUnit 单元测试
```

## 环境要求

- Windows 11 (x64)
- [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)（开发编译需 .NET 10 SDK）
- [PawnIO 驱动](https://github.com/namazso/PawnIO.Setup)：运行 `winget install -e --id namazso.PawnIO` 安装（用于读取 CPU 封装温度与功耗）

## 开发与打包

```powershell
# 运行测试
dotnet test TaskbarMonitor.sln -c Release

# 一键测试并发布框架依赖绿色版（约 4.5 MB，输出到 publish\）
.\scripts\publish.ps1

# 如目标机未装 .NET 10 Runtime，可发布独立运行版
.\scripts\publish.ps1 -SelfContained
```

## 配置文件与日志路径

- 配置：`%LocalAppData%\TaskbarMonitor\config.json`
- 日志：`%LocalAppData%\TaskbarMonitor\logs\app.log`
