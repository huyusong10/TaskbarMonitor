using System.Windows.Forms;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 纯 Win32 原生右键菜单（CreatePopupMenu + TrackPopupMenuEx + uxtheme 深浅主题同步）。
/// 彻底替代 WinForms 老式自绘 ContextMenuStrip，使常驻条右键与系统托盘右键呈现真正的 Windows 11 原生圆角与阴影风格。
/// </summary>
internal sealed class NativeContextMenu : IDisposable
{
    private readonly MenuHostWindow _hostWindow = new();
    private bool _isOpen;

    private sealed class MenuHostWindow : NativeWindow, IDisposable
    {
        public MenuHostWindow()
        {
            // 创建独立隐藏消息窗（不带 WS_EX_NOACTIVATE），保证 TrackPopupMenuEx 获焦与点外部自动收起
            CreateHandle(new CreateParams
            {
                Caption = "TaskbarMonitor_MenuHost",
                X = -32000,
                Y = -32000,
                Width = 0,
                Height = 0,
                Style = unchecked((int)0x80000000), // WS_POPUP
                ExStyle = 0x00000080                // WS_EX_TOOLWINDOW
            });
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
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

        public void AddItem(string text, Action onClick, bool isChecked = false)
        {
            uint id = _nextId++;
            uint flags = NativeMethods.MF_STRING | (isChecked ? NativeMethods.MF_CHECKED : 0);
            _ = NativeMethods.AppendMenu(_hMenu, flags, id, text);
            _actions[id] = onClick;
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

    public void ShowAt(System.Drawing.Point screenPoint, Action<MenuBuilder> buildMenu)
    {
        if (_isOpen || _hostWindow.Handle == IntPtr.Zero) return;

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

            // MSDN 规范：TrackPopupMenuEx 前置 SetForegroundWindow，结束后投递 WM_NULL，确保点外部立即收起
            _ = NativeMethods.SetForegroundWindow(_hostWindow.Handle);
            uint selectedId = NativeMethods.TrackPopupMenuEx(
                hRoot,
                NativeMethods.TPM_LEFTALIGN | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY,
                screenPoint.X,
                screenPoint.Y,
                _hostWindow.Handle,
                IntPtr.Zero);
            _ = NativeMethods.PostMessage(_hostWindow.Handle, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);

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
        _hostWindow.Dispose();
    }
}
