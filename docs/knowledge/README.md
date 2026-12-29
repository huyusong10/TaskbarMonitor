# 经验知识库

[根规则](../../AGENTS.md#文档与知识维护)决定哪些经验值得入库。架构说明分层和边界，工程手册说明导航与验证，知识卡只记录读完代码与架构仍容易判断错、试错成本高的真实陷阱和工程取舍。

## 卡片索引

| 卡片 | 类型 | 适用任务与核心触发点 |
| :--- | :--- | :--- |
| [任务栏层级、悬浮缩略图与禁用 SetParent](taskbar-zorder-and-hover.md) | `trap` | 改任务栏定位、Z-order 保活、全屏隐藏、靠右锚定或处理鼠标悬浮图标消失问题前必读 |
| [双 GPU D3 休眠防唤醒与采集降级](gpu-d3-sleep-and-fallback.md) | `decision` | 改 CPU/GPU 采集、LHM 开关、NVML 调用、核显负载口径或无 PawnIO 降级前必读 |
| [企业网络过滤驱动与 TUN 代理防双算](network-filter-driver-double-count.md) | `trap` | 改网速统计、网卡筛选条件或排查网速虚高翻倍问题前必读 |
| [Win32 原生菜单、浮层首次显示与零托盘兜底](native-menu-and-popover-focus.md) | `decision` | 改右键菜单、左键展开详情面板、焦点防抖或无托盘单实例唤出前必读 |

## 维护约定

- 新增前先确认能否合并进已有卡片；每张卡保留 frontmatter（`kind`、`group`、`summary`），正文给出触发条件、根因、当前取舍、验收入口与重评条件。
- 常规纯逻辑回归直接写进 `tests/TaskbarMonitor.Tests/`，不单建知识卡。
