# TaskbarMonitor

TaskbarMonitor 是面向 Windows 11 办公场景的任务栏硬件监控常驻条，支持 CPU、内存（实际占用与提交页）、核显、独显与实时网速同屏显示，并可左键展开详尽监测面板。

模块分层与降级边界见[全局架构](docs/architecture.md)，按任务定位源码见[仓库导航](docs/engineering/repository-map.md)，测试与双机验收见[验证手册](docs/engineering/verification.md)。

## 运行与上手

要求 Windows 11 (x64) 与 [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)。如需读取 CPU 封装温度与封装功耗，安装微软签名驱动 [PawnIO](https://github.com/namazso/PawnIO.Setup)：

```powershell
winget install -e --id namazso.PawnIO
```

未安装 PawnIO 时程序仍可正常启动，仅 CPU 温度与功耗降级为 `--`，CPU 频率、负载、内存、物理显卡与网速继续实时采集。新机可直接双击便携包内的 `首次使用-安装依赖.cmd` 一次补齐运行库与驱动。

直接运行便携程序 `TaskbarMonitor.exe`，不驻留系统托盘图标：

- **左键点击常驻条任意区域**：在被点槽位正上方展开对应的单区图形化详情面板（类似 iStat Menus），并在激活槽位底部显示细指示条。点 **CPU** 看 240° 温功环、P/E 核频率、60 秒趋势、每核实时负载柱阵、Top 5 进程与笔记本电池；点 **GPU** 看活跃显卡仪表、显存/引擎与显存 Top 5 进程（点击 D3 休眠显卡则仅展示零唤醒休眠卡）；点 **RAM** 看三段堆叠内存构成、提交页/内核池、60 秒趋势与专用内存 Top 5 进程；点 **NET** 看 60 秒大尺寸镜像双向波形、会话累计流量、活动网卡与活跃 TCP 连接 Top 5。面板开启时点击其他槽位或按 `← / →` 方向键可原地无闪烁切区，再次点击当前槽位、点外部空白或按 `Esc` 收起。
- **右键点击常驻条**：打开 Windows 11 原生设置菜单，按需开关显示项、自由组合外观样式（标准仪表槽、醒目大字、极简窄栏）与配色主题（实心彩标、墨曜深舱、全彩语义、赛博冷青），切换靠左（任务栏左下角）或靠右（系统托盘左侧）停靠、切换显示器、解锁拖动微调边距、设置高温阈值与开关计划任务静默提权自启。
- **二次启动唤出**：已运行时再次双击 `TaskbarMonitor.exe`，会将现有实例复位到默认安全边距并前置显示。

配置文件保存在 `%LocalAppData%\TaskbarMonitor\config.json`，本地滚动日志保存在 `%LocalAppData%\TaskbarMonitor\logs\app.log`。

## 构建与打包

本地开发与打包需安装 .NET 10 SDK，在仓库根目录运行：

```powershell
# 运行全量单元测试
dotnet test TaskbarMonitor.sln -c Release

# 一键执行测试并生成便携版目录（publish\）与便携压缩包（dist\）
.\scripts\publish.ps1

# 目标机未装 .NET 10 Desktop Runtime 时，可输出独立运行版
.\scripts\publish.ps1 -SelfContained
```

若调整了品牌矢量源 [assets/logo.svg](assets/logo.svg)，运行 `.\scripts\generate-icon.ps1` 重新生成多尺寸 [assets/app.ico](assets/app.ico) 后再打包。

## 文档地图

- **协作与架构**：[协作约束与红线](AGENTS.md)、[全局架构](docs/architecture.md)
- **工程手册**：[仓库导航](docs/engineering/repository-map.md)、[验证手册](docs/engineering/verification.md)
- **经验知识库**：[知识库索引](docs/knowledge/README.md)（任务栏层级、GPU 休眠防唤醒、网速防重复统计、原生菜单与浮层焦点）
