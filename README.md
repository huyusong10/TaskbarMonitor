# TaskbarMonitor

Windows 11 任务栏硬件监控常驻条，面向单屏或多屏办公场景，支持 CPU、内存（物理占用与提交页）、核显、独显与实时网速同屏常驻，以及左键展开详尽监测面板。

## 核心特性

- **通透融入 Win11 任务栏**：约 32% 柔光半透明玻璃槽与 1px 微高光过渡，随系统浅深色自动切换配色；支持右键一键切换停靠在**任务栏左下角**或**系统托盘左侧**，每列固定等宽、休眠不抖动。
- **全项常驻与自由开关**：
  - **CPU**：温度、封装功耗、最高核心频率、总负载与迷你负载条。
  - **RAM**：物理实际占用、占用率、已提交页（Commit Charge）与双层迷你进度条。
  - **双 GPU**：自动发现所有物理核显与独显（过滤虚拟屏），NVIDIA 走原生 `nvml.dll`，Intel 走 LHM IGCL/D3D；处于 D3 休眠时保持同宽灰调显示 `休眠 / 0W` 且不唤醒。
  - **NET**：物理网卡优先统计实时下载与上传速度，自动排除 TUN/Clash/虚拟桥接网卡防止双算。
  - 以上所有项目均可在右键原生菜单中按需勾选开关。
- **左键点击展开详情面板**：展示 CPU 大小核频率与 60 秒温度功耗双线走势图、内存物理占用/可用/缓存/提交页/页面文件/内核池、各物理 GPU 显存/风扇/频率/视频引擎详情、实时网速及笔记本电池状态（台式机自动隐藏），收起时零额外采集开销。
- **零托盘极简设计**：无系统托盘图标，直接右键常驻条弹出 Win11 原生系统菜单配置；禁止隐藏最后一项，且再次双击 `TaskbarMonitor.exe` 自动唤出并复位已有实例。
- **全链路优雅降级**：缺独显、缺核显、缺物理网卡、缺 PawnIO 驱动或单个传感器缺失时自动降级展示（无 PawnIO 时仍由 Win32 原生接口保障 CPU 频率与负载正常显示），永不崩不留空框。

## 目录结构

```text
TaskbarMonitor/
├── Directory.Build.props            # 统一版本、严格警告与确定性构建配置
├── TaskbarMonitor.sln               # 解决方案文件
├── assets/
│   ├── logo.svg                     # 棱镜芯片矢量 Logo 源文件
│   └── app.ico                      # 8 尺寸多帧高清图标（嵌入便携版 EXE）
├── scripts/
│   ├── generate-icon.ps1            # 矢量图标生成脚本
│   ├── install-deps.cmd             # 新机依赖（PawnIO 与 .NET 10）一键安装
│   └── publish.ps1                  # 一键测试与 Release 便携包打包脚本
├── src/TaskbarMonitor/              # WPF 主程序
│   ├── Formatting/                  # 显卡简称、品牌色分类与全套指标格式化
│   ├── Infrastructure/              # 滚动日志
│   ├── Models/                      # 配置与快照模型
│   ├── Sensors/                     # CPU/GPU/内存/网速/电池与降级采集层
│   ├── Taskbar/                     # Win32 互操作、左右锚定、原生菜单与计划任务自启
│   └── UI/                          # 任务栏常驻条与点击展开详情浮层
└── tests/TaskbarMonitor.Tests/      # xUnit 单元测试
```

## 环境要求

- Windows 11 (x64)
- [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)（开发编译需 .NET 10 SDK）
- [PawnIO 驱动](https://github.com/namazso/PawnIO.Setup)：运行 `winget install -e --id namazso.PawnIO` 安装（未安装时仅 CPU 温度与功耗降级，其余全部正常）

## 构建与发布

```powershell
# 一键运行单元测试并打包便携版（输出到 publish\ 与 dist\）
.\scripts\publish.ps1

# 发布免装 .NET Runtime 的独立版
.\scripts\publish.ps1 -SelfContained
```

## 配置文件与日志路径

- 配置：`%LocalAppData%\TaskbarMonitor\config.json`
- 日志：`%LocalAppData%\TaskbarMonitor\logs\app.log`
