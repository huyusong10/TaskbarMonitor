---
kind: trap
group: sensors
summary: "改实时网速统计、网卡筛选条件或排查网速虚高翻倍时必读，记录企业 NDIS 过滤驱动与 TUN 代理导致的流量三倍累加陷阱。"
---

# 企业网络过滤驱动与 TUN 代理防双算

## 触发条件

修改 [NetworkSensorProvider.cs](../../src/TaskbarMonitor/Sensors/NetworkSensorProvider.cs) 的网卡过滤逻辑、增加多网卡展示或排查网速读数与任务管理器不一致。

## 容易误判的原因与实测依据

在 Windows 上仅排除 `Loopback` 与 `Tunnel` 并累加 `OperationalStatus == Up` 的 `Ethernet` 网卡，会导致严重虚高。本机实测 `NetworkInterface.GetAllNetworkInterfaces()` 返回 23 个在线接口，其中：

- 真正上网的物理网卡 `以太网`（`Intel I219-LM`）`Rx = 5189 MB`，**默认网关数 `Gw = 1`**。
- 挂载在其上的企业安全/抓包过滤驱动 `以太网-Tnfcap Packet Driver (TNFCAP)-0000`、`以太网-TPacket7 Driver-0000`、`以太网-WFP...`、`以太网-QoS...` 全部以 `Ethernet` 类型暴露，**共享同一份 `Rx = 5189 MB`，但默认网关数均为 `Gw = 0`**。
- 若同时运行 `Mihomo`（`Meta Tunnel`）等 TUN 代理，其流量与物理网卡叠加会进一步翻倍。

未过滤上述 NDIS LWF 过滤层前，实测网速被重复累加了 3 倍。

## 当前方案与边界

采用三级筛选与自动降级：

1. **第一优先级（默认）**：仅统计“属于 `Ethernet`/`Wireless80211`、不含 `-000` NDIS 过滤层后缀、不含虚拟/TUN/过滤驱动关键词、且 `GatewayAddresses.Count > 0`”的物理出口网卡。
2. **第二优先级（无默认网关纯内网）**：降级统计所有排除过滤层与虚拟关键词的物理网卡。
3. **第三优先级（纯虚拟机无物理网卡）**：降级统计排除 `-000` 过滤层后缀的在线非回环接口（同样优先有默认网关者）。
4. **基线防尖峰**：监控当前选中接口集合的 ID 签名；一旦网卡切换或计数器归零，重置差分基线并输出 0，避免单帧出现虚假大尖峰。

## 验收入口与重评条件

- 在详情面板底栏核对活动网卡名（正常办公机应仅显示单一物理网卡如 `以太网` 或 `WLAN`），并与 Windows 任务管理器“性能 -> 以太网/WLAN”实时吞吐对比。
- **重评条件**：若出现双有线/无线同时配默认网关且用户希望手动指定监测某一张网卡，可在右键菜单增加网卡手动锁定项，默认仍保留当前自动筛选策略。
