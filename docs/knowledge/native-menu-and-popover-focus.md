---
kind: decision
group: ui
summary: "改右键菜单、点击展开详情面板、窗口焦点收起防抖或无托盘单实例唤出机制时必读，避免旧式菜单风格与首次 Show() 未建句柄导致弹不出。"
---

# Win32 原生菜单、浮层首次显示与零托盘兜底

## 触发条件

修改 [NativeContextMenu.cs](../../src/TaskbarMonitor/Taskbar/NativeContextMenu.cs)、[DetailPopoverWindow.xaml.cs](../../src/TaskbarMonitor/UI/DetailPopoverWindow.xaml.cs)、[TaskbarChildHost.cs](../../src/TaskbarMonitor/Taskbar/TaskbarChildHost.cs) 的鼠标交互，或调整 [App.xaml.cs](../../src/TaskbarMonitor/App.xaml.cs) 的单实例启动逻辑。

## 容易误判的原因与实测依据

1. **WinForms `ContextMenuStrip` 风格割裂且焦点行为异常**：`ContextMenuStrip` 是老式自绘白底菜单，与 Win11 圆角阴影菜单观感冲突；在带 `WS_EX_NOACTIVATE` 的透明 WPF 窗口上直接弹菜单，常出现点击菜单外不自动收起。
2. **WPF 窗口从未 `Show()` 时设 `Visibility = Visible` 不会弹出**：实机截图验收中发现，新建 `DetailPopoverWindow` 后若首次仅赋 `Visibility = Visibility.Visible`，不会创建底层 Win32 `HWND` 也不触发 `SourceInitialized`，导致 `_hwnd == IntPtr.Zero`、定位跳过且面板不可见。
3. **点击常驻条收起详情面板时的“关了又开”竞态**：`DetailPopoverWindow` 靠 `Deactivated` 实现点外部自动收起。用户再次点击常驻条想关掉面板时，按下瞬间可能先触发 `Deactivated` 隐藏面板，松手时常驻条的 `MouseLeftButtonUp` 见面板已隐藏又把它重新打开；同时 `Show()` 刚结束若收到残留焦点切换也会瞬关。
4. **右键菜单阻塞与非激活窗丢点击**：在右键构建菜单时同步调用 `StartupManager.IsEnabled()`（内部拉起 `schtasks.exe /Query`）会把 UI 线程阻塞数百毫秒至 1 秒以上；此外在 `WS_EX_NOACTIVATE` 窗口上通过 WPF `MouseLeftButtonDown` 调用 `CaptureMouse()`，非前台态下容易丢掉配对 `MouseLeftButtonUp` 导致左键点击无反应。
5. **`PerMonitorV2` 下透明无边框浮层宽度塌缩**：当 `DetailPopoverWindow` 仅声明 `Width="406"` 与 `SizeToContent="Height"` 而内部外框无显式宽、且收起用 `Visibility = Collapsed` 时，在 `PerMonitorV2` DPI 感知下会出现底层 Win32 窗口宽度塌缩到 2 px、面板不可见的隐蔽缺陷。
6. **移除系统托盘图标后的失联风险**：没有托盘兜底时，若用户把全部监控项取消勾选或极端情况下窗口被遮挡，将无法右键调出菜单或退出程序。

## 当前方案与边界

- **纯 Win32 原生右键菜单（零 WinForms 依赖）+ 异步缓存自启状态**：[NativeContextMenu.cs](../../src/TaskbarMonitor/Taskbar/NativeContextMenu.cs) 使用 WPF 原生 `HwndSource` 独立隐藏弹窗（不带 `WS_EX_NOACTIVATE`）作为宿主，启动时调 `uxtheme.dll` 序数 `#135 SetPreferredAppMode(AllowDark)`，每次弹出前调 `#136 FlushMenuThemes()` 同步系统深浅色，按 MSDN 标准范式 `SetForegroundWindow -> TrackPopupMenuEx(TPM_RETURNCMD) -> PostMessage(WM_NULL)` 弹出。开机自启状态在启动时由后台线程预读缓存，右键菜单弹出零外部进程阻塞。
- **左键同步栈帧直弹与拖拽捕获得体**：任务栏条体已改为同权限纯 Win32 `WS_CHILD`（[TaskbarChildHost.cs](../../src/TaskbarMonitor/Taskbar/TaskbarChildHost.cs)），无上下透明穿透边距；`WM_LBUTTONDOWN/UP` 通过原生 `SetCapture/ReleaseCapture` 处理解锁拖动，未拖动时在 `WM_LBUTTONUP` 同步栈帧直接切换 `DetailPopoverWindow`，享有完整 Win32 前台激活权。右键菜单同样在 `WM_RBUTTONUP` 同步栈帧直弹 `TrackPopupMenuEx`，避免异步脱离输入消息队列导致菜单失灵。
- **详情面板统一固定几何、短等首帧直出与按区无闪烁切换**：[DetailPopoverWindow.xaml](../../src/TaskbarMonitor/UI/DetailPopoverWindow.xaml) 采用 `SizeToContent="Manual"`，活跃四区（CPU / 活跃 GPU / RAM / NET）严格锁定相同几何（总窗 `364 x 464 DIP`、外框 `344 x 444 DIP`、三卡片定高且 Top 5 排行锁死 5 行槽位），D3 休眠显卡采用精简定高 `364 x 168 DIP`，收起统一调用 `Hide()`，彻底消除 `PerMonitorV2` 宽度塌缩与运行期高度跳变。点击或切区时通过短等详采（上限 `80 ms`，实测 `10~15 ms`）拿到完整首帧再一次性呈现，且常驻每秒顺手维护 1.5 KB 每核轻基线确保 CPU 柱阵零等待。`OnDeactivated` 先检测鼠标是否正与任务栏常驻条交互（`TaskbarChildHost.IsPointerClickingOnBar()`）：点外部空白立即关闭；点在常驻条上时将决策交由 `WM_LBUTTONUP` 同步栈帧执行，点同一槽位关闭、点其他槽位则原地换内容并平移锚点。
- **零托盘双保险**：右键菜单禁止取消勾选最后 1 个显示项；单实例互斥检测到已有进程时，向命名 `EventWaitHandle`（`Local\TaskbarMonitor_ActivateEvent_v1`）发信号后退出，由现有实例执行 `ForceRevealAndReset()` 复位边距并前置显示。

## 验收入口与重评条件

- 验收见[验证手册](../engineering/verification.md#1-基础渲染与交互验收)的“原生右键菜单”、“点击展开详情面板”与“零托盘唤出”项。
- **重评条件**：`uxtheme.dll` 序数 `#135/#136` 属 Windows 未公开但长期稳定的暗黑菜单入口，已做异常捕获回退标准浅色原生菜单；若未来微软提供公开 Win32 菜单暗黑主题 API 或 Windows 版本改变序数行为，需及时替换该处 P/Invoke。
