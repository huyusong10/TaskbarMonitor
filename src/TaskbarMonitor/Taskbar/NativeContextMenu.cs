using System.Windows.Interop;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 纯 Win32 原生右键菜单（CreatePopupMenu + TrackPopupMenuEx + uxtheme 深浅主题同步）。
/// 使用 WPF 原生 HwndSource 作为独立隐藏消息窗宿主，零 WinForms 依赖，
/// 确保常驻条右键呈现真正的 Windows 11 原生圆角阴影与系统深浅色风格。
/// </summary>
internal sealed class NativeContextMenu : IDisposable
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly HwndSource _hostSource;
    private bool _isOpen;
    private bool _disposed;

    public NativeContextMenu()
    {
        // 创建独立隐藏消息窗（不带 WS_EX_NOACTIVATE），保证 TrackPopupMenuEx 正常获焦与点外部自动收起
        var parameters = new HwndSourceParameters("TaskbarMonitor_MenuHost")
        {
            PositionX = -32000,
            PositionY = -32000,
            Width = 0,
            Height = 0,
            WindowStyle = WS_POPUP,
            ExtendedWindowStyle = WS_EX_TOOLWINDOW
        };
        _hostSource = new HwndSource(parameters);
    }

    internal sealed class MenuBuilder
    {
        private readonly IntPtr _hMenu;
        private readonly Dictionary<uint, Action> _actions;
        private readonly List<IntPtr> _subMenus;
        private uint _nextId;

        internal MenuBuilder(IntPtr hMenu, Dictionary<uint, Action> actions, List<IntPtr> subMenus, uint startId)
        {
            _hMenu = hMenu;
            _actions = actions;
            _subMenus = subMenus;
            _nextId = startId;
        }

        internal uint CurrentNextId => _nextId;

        public void AddItem(string text, Action onClick, bool isChecked = false, bool isEnabled = true)
        {
            uint id = _nextId++;
            uint flags = NativeMethods.MF_STRING
                | (isChecked ? NativeMethods.MF_CHECKED : 0)
                | (isEnabled ? 0 : NativeMethods.MF_GRAYED);
            _ = NativeMethods.AppendMenu(_hMenu, flags, id, text);
            if (isEnabled)
            {
                _actions[id] = onClick;
            }
        }

        public void AddSeparator()
        {
            _ = NativeMethods.AppendMenu(_hMenu, NativeMethods.MF_SEPARATOR, 0, null);
        }

        public void AddSubMenu(string text, Action<MenuBuilder> buildSubMenu)
        {
            IntPtr hSub = NativeMethods.CreatePopupMenu();
            if (hSub == IntPtr.Zero) return;

            _subMenus.Add(hSub);
            var subBuilder = new MenuBuilder(hSub, _actions, _subMenus, _nextId);
            buildSubMenu(subBuilder);
            _nextId = subBuilder.CurrentNextId;

            _ = NativeMethods.AppendMenu(_hMenu, NativeMethods.MF_POPUP, (nuint)(nint)hSub, text);
        }
    }

    /// <summary>
    /// 在应用启动阶段启用 Win11 原生深浅色菜单主题支持（AllowDark = 1）
    /// </summary>
    public static void EnableSystemThemeMenus()
    {
        try
        {
            _ = NativeMethods.SetPreferredAppMode(1); // PreferredAppMode.AllowDark
            NativeMethods.FlushMenuThemes();
        }
        catch
        {
            // 低版本或不兼容系统忽略，回退标准原生菜单
        }
    }

    public static void RefreshSystemTheme()
    {
        try
        {
            NativeMethods.FlushMenuThemes();
        }
        catch
        {
            // 忽略
        }
    }

    public void ShowAt(NativeMethods.POINT screenPoint, Action<MenuBuilder> buildMenu)
    {
        if (_disposed || _isOpen || _hostSource.Handle == IntPtr.Zero) return;

        _isOpen = true;
        IntPtr hRoot = NativeMethods.CreatePopupMenu();
        if (hRoot == IntPtr.Zero)
        {
            _isOpen = false;
            return;
        }

        var actions = new Dictionary<uint, Action>();
        var subMenus = new List<IntPtr>();
        try
        {
            RefreshSystemTheme();
            var builder = new MenuBuilder(hRoot, actions, subMenus, startId: 100);
            buildMenu(builder);

            // 多屏混合 DPI 适配：先将隐藏 0x0 宿主窗移至被右键点击的屏幕物理坐标，
            // 使 PerMonitorV2 下 TrackPopupMenuEx 按目标显示器缩放比例原生渲染菜单（而非主屏 DPI）
            _ = NativeMethods.SetWindowPos(
                _hostSource.Handle,
                IntPtr.Zero,
                screenPoint.X,
                screenPoint.Y,
                0,
                0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

            // MSDN 规范：TrackPopupMenuEx 前置 SetForegroundWindow，结束后投递 WM_NULL，确保点外部立即收起
            _ = NativeMethods.SetForegroundWindow(_hostSource.Handle);
            uint selectedId = NativeMethods.TrackPopupMenuEx(
                hRoot,
                NativeMethods.TPM_LEFTALIGN | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY,
                screenPoint.X,
                screenPoint.Y,
                _hostSource.Handle,
                IntPtr.Zero);
            _ = NativeMethods.PostMessage(_hostSource.Handle, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (selectedId != 0 && actions.TryGetValue(selectedId, out var callback))
            {
                callback();
            }
        }
        finally
        {
            // DestroyMenu 会递归释放已挂载到父菜单的子菜单，无需重复销毁 subMenus
            _ = NativeMethods.DestroyMenu(hRoot);
            _isOpen = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hostSource.Dispose();
    }
}
