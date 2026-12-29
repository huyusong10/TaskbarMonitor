---
kind: decision
group: sensors
summary: "改 CPU/GPU 传感器采集、LHM 开关、NVML 调用、核显负载口径或无 PawnIO 降级时必读，防止唤醒 D3 休眠独显/核显与读数缺失。"
---

# 双 GPU D3 休眠防唤醒与采集降级

## 触发条件

修改 `src/TaskbarMonitor/Sensors/` 下任一硬件采集器、升级 `LibreHardwareMonitorLib` 版本或调整 CPU/GPU 传感器筛选口径。

## 容易误判的原因与实测依据

1. **直接轮询 GPU 会唤醒 D3 休眠卡**：在本机 14900K + UHD 770 + RTX 5060 Ti 探针实测中，未接显示器的 UHD 770 默认处于 `PowerDeviceD3`，执行一次 LHM `Update()` 后立刻被唤醒至 `PowerDeviceD0`。同理，笔记本（125H + RTX 4050）在办公切核显时，每秒调用 LHM `NvidiaGpu.Update()` 会反复唤醒 4050，造成无谓功耗、风扇起飞与微卡顿。
2. **`DEVPKEY_Device_PowerData` 属性键易写错**：WDK `devpkey.h` 中该属性键为 `{a45c254e-df1c-4efd-8020-67d146a850e0}`、PID `32`（而非网传错误 GUID），返回 56 字节 `CM_POWER_DATA`，偏移 4 字节处的 `uint` 即 `PD_MostRecentPowerState`（`1 = D0`，`4 = D3`）。该调用仅读内核缓存，零硬件唤醒。
3. **Intel 核显没有 `GPU Core` 负载传感器**：实测 `LibreHardwareMonitorLib 0.9.6` 对 UHD 770 仅暴露多个 `D3D *` 引擎负载（3D、Video Decode、Copy 等）且无独立核显温度传感器；只查 `GPU Core` Load 会导致占用率恒为空。
4. **WinRing0 驱动已被拦截**：旧版监控常用 `WinRing0` 会被 Windows Defender 与游戏反作弊拦截；`LibreHardwareMonitorLib 0.9.6` 已原生切至签名驱动 `PawnIO`。
5. **虚拟显示器混入枚举**：本机安装 ToDesk、USB 虚拟屏等驱动会出现在显示适配器类中（实例 ID 为 `ROOT\DISPLAY\...`）。

## 当前方案与边界

- **物理显卡白名单 + 零唤醒前置判定**：[DevicePowerMonitor.cs](../../src/TaskbarMonitor/Sensors/DevicePowerMonitor.cs) 仅保留 `PCI\` 开头的物理显示适配器；任何 GPU 轮询前先判 `IsSleeping`（`>= D3`），休眠时直接输出等宽灰调休眠快照，绝不触发驱动调用。
- **NVIDIA 独显完全绕过 LHM 轮询且 ID 跨休眠稳定**：[LhmHardwareProvider.cs](../../src/TaskbarMonitor/Sensors/LhmHardwareProvider.cs) 严禁对 `HardwareType.GpuNvidia` 调用 `Update()`；NVIDIA 统一由 [NvidiaGpuProvider.cs](../../src/TaskbarMonitor/Sensors/NvidiaGpuProvider.cs) 直调系统驱动自带 `nvml.dll`（天然兼容 RTX 40/50 系，全部 N 卡均处于 D3 时连 `nvmlInit_v2` 也延迟到唤醒后再初始化，初始化失败带 15 秒退避防日志风暴）。休眠态与唤醒态统一使用 `nv:{PnP InstanceId}` 作为稳定标识，确保用户隐藏显卡配置跨 D3/D0 不失效。
- **按需延迟启用 LHM 显卡组**：`Computer` 启动期仅开启 `IsCpuEnabled = true`，关闭 `IsGpuEnabled` 与主板/硬盘/网卡/内存/控制器扫描。处于 D3 休眠的 Intel/AMD 显卡直接依据 `DevicePowerMonitor` 输出休眠槽位；仅当检测到至少一块活跃（D0）Intel/AMD 物理卡时才动态置 `IsGpuEnabled = true`，避免在核显休眠台式机或纯 N 卡主机上白载 ~125 MB Intel Level Zero/IGC 与 NVAPI 驱动模块并防止启动唤醒休眠卡。
- **异构 CPU 与 Intel 核显口径**：CPU 频率排除 `Bus Speed` 后取所有核心最大值（反映 P 核真实睿频，避免 E 核拉低均值）；Intel 核显占用率在缺失 `GPU Core` Load 时取所有 `D3D*` 负载最大值（与任务管理器一致）。
- **全链路降级**：无 PawnIO 或 LHM 异常时，[Win32CpuFallback.cs](../../src/TaskbarMonitor/Sensors/Win32CpuFallback.cs) 用 `GetSystemTimes` 和 `CallNtPowerInformation` 接管 CPU 负载与频率；详情面板按需隐藏缺失字段，无物理卡时自动减少列数与卡片。

## 验收入口与重评条件

- 验收见[验证手册](../engineering/verification.md#2-双目标机与降级场景验收)。
- **重评条件**：若未来 `LibreHardwareMonitorLib` 提供按厂商拆分的 GPU 开关（可彻底关闭 `NvidiaGroup` 启动期枚举），应优先启用以进一步降低初始化瞬间对笔记本独显的触碰。
