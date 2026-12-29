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
2. **鼠标悬浮应用图标导致常驻条消失**：鼠标移到任务栏应用图标弹出缩略图预览（`TaskListThumbnailWnd`）时，Windows 会将预览窗及其 Owner（`Shell_TrayWnd`）整体抬升到 `TopMost` 顶部，压住普通 `TopMost` 浮窗。**此过程不会切换前台窗口**，仅订阅 `EVENT_SYSTEM_FOREGROUND` 根本捕获不到。
3. **跨 DPI 多屏漂移**：多显示器不同缩放比下，WPF `Window.Left` / `Top` 易按主屏 DPI 换算产生偏移。

## 当前方案与边界

- **非侵入透明置顶窗 + 物理像素定位**：常驻条设置 `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`，统一用目标屏物理像素与有效 DPI 通过 `SetWindowPos` 定位；靠右停靠时读取 `TrayNotifyWnd`（副屏回退 `ClockButton` 或预留 84 DIP）左缘并在 `SizeChanged` 时即时重算。
- **精准订阅 `explorer.exe` 窗口事件**：从 `Shell_TrayWnd` 取得 `explorerPid`，仅对该进程挂 `SetWinEventHook(EVENT_OBJECT_SHOW..EVENT_OBJECT_REORDER)`（过滤 `OBJID_WINDOW`）。收到信号时立即调用 `EnsureAboveTaskbar`，并启动 75 ms 防抖定时器补校一次，覆盖 Win11 缩略图淡入动画末帧的二次抬升。
- **定向插回而非盲目强顶**：仅当向上遍历 `GW_HWNDPREV` 确认任务栏已跑到本窗口上方时才调整 Z-order；优先插在任务栏前驱窗口正后方（位于缩略图预览与开始菜单下方、任务栏正上方），仅因跨 Z-order band 未越过任务栏时才回退 `HWND_TOPMOST`。
- **Explorer 重启自愈**：窗口 `WndProc` 监听 `RegisterWindowMessage("TaskbarCreated")`，自动重绑新 `explorerPid` 的事件钩子并重新贴合。
- **同屏全屏避让**：`IsFullscreenAppActiveOnMonitor` 仅比较与常驻条同属一块显示器的前景窗口，排除桌面、任务栏、自身与详情浮层句柄，避免副屏全屏误伤主屏任务栏。

## 验收入口与重评条件

- 验收见[验证手册](../engineering/verification.md#1-基础渲染与交互验收)的“悬浮缩略图保活”与“左右停靠”项。
- **重评条件**：若未来微软开放官方 Windows 11 任务栏自定义常驻条 API，或程序改为拆出普通权限 UI 进程且确认新系统版本稳定支持原生承载，可重新评估承载方式。
