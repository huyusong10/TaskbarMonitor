---
kind: trap
group: taskbar
summary: "改 Win11 任务栏贴合、悬浮缩略图保活、靠右托盘锚定或全屏隐藏时必读，明确禁用 SetParent 的依据与 explorer.exe 钩子定向插回机制。"
---

# 任务栏层级、悬浮缩略图与禁用 SetParent

## 触发条件

修改 [TaskbarTracker.cs](../../src/TaskbarMonitor/Taskbar/TaskbarTracker.cs)、[NativeMethods.cs](../../src/TaskbarMonitor/Taskbar/NativeMethods.cs) 或 [OverlayBarWindow.xaml.cs](../../src/TaskbarMonitor/UI/OverlayBarWindow.xaml.cs) 中的窗口样式、定位坐标、Z-order 纠偏或全屏检测逻辑。

## 容易误判的原因与实测依据

1. **DeskBand 与 `SetParent` 均不可用**：Windows 11 重写任务栏后已移除传统 `IDeskBand` 扩展接口。若改用 `SetParent` 将子窗硬插进 `Shell_TrayWnd`，因为本程序以管理员权限（High IL）运行读取 CPU MSR，而 `explorer.exe` 为普通权限（Medium IL），跨 UIPI 边界挂接极易导致输入队列死锁或 Explorer 假死，且 XAML 合成层重绘会覆盖 Win32 子窗。
2. **切窗口与悬浮任务栏导致消失或闪烁的根因**：
   - 鼠标悬浮任务栏应用图标弹缩略图（`TaskListThumbnailWnd` / `Xaml_WindowedPopupClass`）或点击任务栏图标切窗时，Windows 会将 `Shell_TrayWnd` 抬升到 `TopMost` 顶部压住独立浮窗。
   - 若将常驻条插在 `GetWindow(Shell_TrayWnd, GW_HWNDPREV)` 后方，实测该句柄常是 `Shell_TrayWnd` 拥有的 `tooltips_class32` 或 `Xaml_WindowedPopupClass`，把常驻条夹进 owner 组内部后，Explorer 每次刷新提示框或任务栏状态都会把 `Shell_TrayWnd` 重新顶回常驻条上方。
   - 若仅按 `DispatcherPriority.Background` 排队处理 `EVENT_SYSTEM_FOREGROUND`，或在 `explorer.exe` 钩子里加 80 ms 硬节流丢事件，且全屏检测未排除 `XamlExplorerHostIslandWindow`、`Windows.UI.Core.CoreWindow`、`WS_EX_TOOLWINDOW` 与 DWM Cloaked 窗口，切窗与 Alt+Tab 都会产生明显的数十至数百毫秒闪烁。
   - 对 `Shell_TrayWnd` 执行纯 `SetWindowPos` 重排时 Windows 不发任何 WinEvent，缺少极轻量巡检兜底时常驻条会等到下一次 1 秒采样才恢复。
3. **跨 DPI 多屏漂移**：多显示器不同缩放比下，WPF `Window.Left` / `Top` 易按主屏 DPI 换算产生偏移。

## 当前方案与边界

- **非侵入透明置顶窗 + 物理像素定位**：常驻条设置 `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`，统一用目标屏物理像素与有效 DPI 通过 `SetWindowPos` 定位并缓存上次坐标（未变时跳过调用）；靠右停靠时读取 `TrayNotifyWnd`（副屏回退 `ClockButton` 或预留 84 DIP）左缘并在 `SizeChanged` 时即时重算。
- **UI 线程同步微秒级纠偏 + 事件全覆盖**：`WINEVENT_OUTOFCONTEXT` 回调本就在 UI 线程运行，订阅全局 `EVENT_SYSTEM_FOREGROUND`、`EVENT_SYSTEM_SWITCHSTART..MINIMIZEEND` 以及 `explorer.exe` 进程上的 `EVENT_SYSTEM_CAPTURESTART..CAPTUREEND` 与 `EVENT_OBJECT_SHOW..FOCUS`，去掉丢事件的 80 ms 节流，回调里直接同步调用 `EnsureAboveTaskbar`（未被压住时仅走一次 `GetWindow` 链巡检即返回，零 `SetWindowPos` 开销），随后启动 6 拍 20 ms 短脉冲补校覆盖动画尾帧，并辅以 200 ms 后台巡检兜住无 WinEvent 的静默重排。右键原生菜单打开期间暂停自动置顶，防止反压菜单。
- **单次无拷贝置顶**：确认 `Shell_TrayWnd` 跑到上方后，单次调用 `SetWindowPos(HWND_TOPMOST, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOCOPYBITS | SWP_NOSENDCHANGING)`，既避免夹进 `Shell_TrayWnd` 的 owner 组，又消除位图拷贝闪屏；Win11 开始菜单、搜索与控制中心位于更高系统 Z-order band，不会被普通 `HWND_TOPMOST` 遮挡。
- **Explorer 重启自愈**：窗口 `WndProc` 监听 `RegisterWindowMessage("TaskbarCreated")`，自动重绑新 `explorerPid` 的事件钩子并重置坐标缓存。
- **同屏真实全屏避让**：`IsFullscreenAppActiveOnMonitor` 仅比较同屏前景窗口，并排除桌面、任务栏、Alt+Tab 切换器、开始/搜索/输入体验壳层类名、`WS_EX_TOOLWINDOW` 与 DWM Cloaked 窗口，杜绝切窗与副屏全屏误隐藏。
- **平台硬边界**：在不注入 `explorer.exe` 且禁用跨权限 `SetParent` 的前提下，直接点击任务栏时 `win32k` 先抬升 `Shell_TrayWnd`、`WINEVENT_OUTOFCONTEXT` 异步抵达之间仍存在约 0.3~2 ms 的内核竞态窗口；高刷屏若恰逢垂直同步落入该窗口，偶发 1 帧极短暂微闪属于非注入浮窗架构的 OS 上限。

## 验收入口与重评条件

- 验收见[验证手册](../engineering/verification.md#1-基础渲染与交互验收)的“悬浮缩略图保活”与“左右停靠”项。
- **重评条件**：若未来微软开放官方 Windows 11 任务栏自定义常驻条 API，或程序改为拆出普通权限 UI 进程且确认新系统版本稳定支持原生承载，可重新评估承载方式。
