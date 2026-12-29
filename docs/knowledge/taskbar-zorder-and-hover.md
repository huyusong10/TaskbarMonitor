---
kind: decision
group: taskbar
summary: "改 Win11 任务栏嵌入、双进程权限边界、分层子窗绘制或 Explorer 重启自愈时必读，说明为何从顶层浮窗迁移至双进程同权限 WS_CHILD 架构。"
---

# Win11 任务栏同权限分层子窗嵌入与零闪烁架构

## 触发条件

修改 [Program.cs](../../src/TaskbarMonitor/Program.cs)、[ProcessElevationHelper.cs](../../src/TaskbarMonitor/Ipc/ProcessElevationHelper.cs)、[TaskbarChildHost.cs](../../src/TaskbarMonitor/Taskbar/TaskbarChildHost.cs)、[TaskbarBarRenderer.cs](../../src/TaskbarMonitor/UI/TaskbarBarRenderer.cs) 或 [TaskbarTracker.cs](../../src/TaskbarMonitor/Taskbar/TaskbarTracker.cs)。

## 演进依据与本机实测事实

1. **独立 `HWND_TOPMOST` 浮窗无法实现 0 帧不闪**：早期单进程高权限浮窗与 `Shell_TrayWnd` 同处 `ZBID_DESKTOP` 置顶层，点击任务栏图标切窗或悬浮弹缩略图时内核原子抬升 `Shell_TrayWnd`，进程外异步 `SetWinEventHook` 始终存在 0.3~2 ms（静默重排达数十 ms）竞态窗口，高刷屏肉眼必闪。
2. **禁止高权限进程直挂 `SetParent`，也禁止把 WPF `AllowsTransparency` 顶层窗强转 `WS_CHILD`**：`explorer.exe` 为普通权限（Medium IL），高权限进程跨 UIPI 挂 `SetParent` 易致输入队列死锁；而 WPF 透明顶层 `Window` 强转子窗会出现黑底或透明失效。
3. **本机 Win11 23H2（Build `22631.3593`）任务栏子窗树实测**：`Shell_TrayWnd` 直接子窗中，XAML 渲染层 `Windows.UI.Composition.DesktopWindowContentBridge` 位于最底层（带 `WS_EX_NOREDIRECTIONBITMAP`）。普通权限进程直接以 `WS_CHILD | WS_CLIPSIBLINGS | WS_VISIBLE | WS_EX_LAYERED` 创建子窗并置顶（`HWND_TOP`），经 `UpdateLayeredWindow` 提交 32 位预乘 BGRA 位图可完美压在 XAML 层上方，切窗与抬升任务栏实测 0 丢帧。

## 当前方案与边界

- **单 EXE 双进程权限隔离**：`app.manifest` 声明 `asInvoker`。普通双击时 UI 在 Medium IL 运行，按需 `runas` 拉起无头高权限 `--sensor` 采集代理（拒绝 UAC 则透明回退本进程降级采集）；计划任务或管理员终端以 High IL 启动时，借 `explorer.exe` 令牌通过 `CreateProcessWithTokenW` 降权派生 `--ui` 进程，自身原地转入 `--sensor` 代理，全程零 UAC 弹窗。
- **安全命名管道 + 防孤儿进程**：高权限采集代理用 SDDL `D:(A;;GA;;;{当前用户SID})S:(ML;;NW;;;ME)` 创建命名管道，仅允许当前用户普通权限 UI 读写，并监听 `--parent-pid` 在 UI 退出或异常崩溃后自动释放退出。
- **纯 Win32 分层子窗 + 离屏光栅化**：[TaskbarBarRenderer.cs](../../src/TaskbarMonitor/UI/TaskbarBarRenderer.cs) 仅在数据、画刷、布局或 DPI 变化时以 `RenderTargetBitmap (Pbgra32)` 离屏渲染，写入 [TaskbarChildHost.cs](../../src/TaskbarMonitor/Taskbar/TaskbarChildHost.cs) 复用的 32 位 `DIBSection` 并以父窗客户区相对坐标调用 `UpdateLayeredWindow`。
- **零阻塞线程红线**：跨进程 `SetParent` 会隐式关联输入状态，UI 线程严禁同步采集、同步拉起子进程或长时间阻塞；所有硬件轮询与计划任务操作均隔离在无头 `--sensor` 进程执行。
- **Explorer 重启自愈**：独立隐藏顶层 `HwndSource` 监听 `TaskbarCreated` 广播，Explorer 重启后自动销毁旧句柄并在新 `Shell_TrayWnd` 中重建子窗与重绘。

## 验收入口与重评条件

- 验收见[验证手册](../engineering/verification.md#1-基础渲染与交互验收)。
- **重评条件**：若未来 Windows 11 大版本调整 `DesktopWindowContentBridge` 子窗层级或禁止 Win32 `WS_CHILD | WS_EX_LAYERED` 覆盖 XAML 合成层，优先评估调整子窗重挂策略或回退官方 `AppBar` 顶部独立停靠栏。
