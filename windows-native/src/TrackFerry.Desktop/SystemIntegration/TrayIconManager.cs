using System.Runtime.InteropServices;
using TrackFerry.CoreBridge.State;
using TrackFerry.Desktop.Services;
using Windows.UI.StartScreen;

namespace TrackFerry.Desktop.SystemIntegration;

/// <summary>
/// Windows 11 系统托盘图标、Win32 右键弹出菜单、最小化到托盘与任务栏跳转列表 (JumpList) 管理器。
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private const uint TrayIconId = 1001;
    private static readonly UIntPtr SubclassId = new(0x5446_0002);

    private const uint CmdShowMain = 40001;
    private const uint CmdPlayPause = 40002;
    private const uint CmdPrev = 40003;
    private const uint CmdNext = 40004;
    private const uint CmdMiniPlayer = 40005;
    private const uint CmdDesktopLyrics = 40006;
    private const uint CmdDesktopLyricsLock = 40007;
    private const uint CmdExit = 40009;

    private readonly IntPtr _hwnd;
    private readonly PlaybackStore _store;
    private readonly Action _showMainWindow;
    private readonly Action _toggleMiniPlayer;
    private readonly Action _toggleDesktopLyrics;
    private readonly Action _toggleDesktopLyricsLock;
    private readonly Action _exitApplication;
    private readonly Win32Interop.SubclassProc _subclassProc;
    private IntPtr _trayIconHandle;
    private bool _ownsTrayIconHandle;
    private bool _iconAdded;
    private bool _disposed;

    public bool IsDesktopLyricsVisible { get; set; }
    public bool IsDesktopLyricsLocked { get; set; }

    public TrayIconManager(
        IntPtr hwnd,
        PlaybackStore store,
        Action showMainWindow,
        Action toggleMiniPlayer,
        Action toggleDesktopLyrics,
        Action toggleDesktopLyricsLock,
        Action exitApplication)
    {
        _hwnd = hwnd;
        _store = store;
        _showMainWindow = showMainWindow;
        _toggleMiniPlayer = toggleMiniPlayer;
        _toggleDesktopLyrics = toggleDesktopLyrics;
        _toggleDesktopLyricsLock = toggleDesktopLyricsLock;
        _exitApplication = exitApplication;
        _subclassProc = TraySubclassProc;

        Win32Interop.SetWindowSubclass(_hwnd, _subclassProc, SubclassId, UIntPtr.Zero);
        AddTrayIcon();
        _ = ConfigureJumpListAsync();
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_iconAdded || _disposed) return;
        var data = CreateIconData(tooltip);
        Win32Interop.Shell_NotifyIconW(Win32Interop.NIM_MODIFY, ref data);
    }

    public void MinimizeToTray()
    {
        Win32Interop.ShowWindow(_hwnd, Win32Interop.SW_HIDE);
    }

    public void RestoreFromTray()
    {
        Win32Interop.ShowWindow(_hwnd, Win32Interop.SW_RESTORE);
        Win32Interop.ShowWindow(_hwnd, Win32Interop.SW_SHOW);
        Win32Interop.SetForegroundWindow(_hwnd);
    }

    private void AddTrayIcon()
    {
        var data = CreateIconData("TrackFerry · 发烧级桌面音乐客户端");
        _iconAdded = Win32Interop.Shell_NotifyIconW(Win32Interop.NIM_ADD, ref data);
    }

    private IntPtr EnsureTrayIconHandle()
    {
        if (_trayIconHandle != IntPtr.Zero) return _trayIconHandle;

        var iconPath = BrandAssets.AppIconPath;
        if (File.Exists(iconPath))
        {
            var cx = Math.Max(16, Win32Interop.GetSystemMetrics(Win32Interop.SM_CXSMICON));
            var cy = Math.Max(16, Win32Interop.GetSystemMetrics(Win32Interop.SM_CYSMICON));
            var loaded = Win32Interop.LoadImageW(
                IntPtr.Zero, iconPath, Win32Interop.IMAGE_ICON, cx, cy, Win32Interop.LR_LOADFROMFILE);
            if (loaded != IntPtr.Zero)
            {
                _trayIconHandle = loaded;
                _ownsTrayIconHandle = true;
                return _trayIconHandle;
            }
        }

        _trayIconHandle = Win32Interop.LoadIconW(IntPtr.Zero, new IntPtr(32512));
        _ownsTrayIconHandle = false;
        return _trayIconHandle;
    }

    private Win32Interop.NOTIFYICONDATAW CreateIconData(string tip)
    {
        return new Win32Interop.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<Win32Interop.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = Win32Interop.NIF_MESSAGE | Win32Interop.NIF_ICON | Win32Interop.NIF_TIP,
            uCallbackMessage = Win32Interop.WM_TRAYICON,
            hIcon = EnsureTrayIconHandle(),
            szTip = tip.Length > 120 ? tip[..120] : tip,
        };
    }

    private IntPtr TraySubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (uMsg == Win32Interop.WM_TRAYICON)
        {
            var mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == Win32Interop.WM_LBUTTONDBLCLK)
            {
                _showMainWindow();
                return IntPtr.Zero;
            }
            if (mouseMsg == Win32Interop.WM_RBUTTONUP)
            {
                ShowContextMenu();
                return IntPtr.Zero;
            }
        }
        return Win32Interop.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var hMenu = Win32Interop.CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            var playLabel = _store.IsPlaying ? "暂停播放" : "继续播放";
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_STRING, new UIntPtr(CmdShowMain), "打开 TrackFerry 主窗口");
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_STRING, new UIntPtr(CmdPlayPause), playLabel);
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_STRING, new UIntPtr(CmdPrev), "上一首");
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_STRING, new UIntPtr(CmdNext), "下一首");
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_STRING, new UIntPtr(CmdMiniPlayer), "迷你播放器");
            Win32Interop.AppendMenuW(
                hMenu,
                Win32Interop.MF_STRING | (IsDesktopLyricsVisible ? Win32Interop.MF_CHECKED : 0),
                new UIntPtr(CmdDesktopLyrics),
                "桌面歌词浮窗");
            Win32Interop.AppendMenuW(
                hMenu,
                Win32Interop.MF_STRING,
                new UIntPtr(CmdDesktopLyricsLock),
                IsDesktopLyricsLocked ? "解锁桌面歌词 (Ctrl+Alt+Shift+L)" : "锁定桌面歌词穿透");
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32Interop.AppendMenuW(hMenu, Win32Interop.MF_STRING, new UIntPtr(CmdExit), "退出 TrackFerry");

            Win32Interop.GetCursorPos(out var pt);
            Win32Interop.SetForegroundWindow(_hwnd);
            var cmd = Win32Interop.TrackPopupMenuEx(
                hMenu,
                Win32Interop.TPM_RIGHTBUTTON | Win32Interop.TPM_RETURNCMD,
                pt.X, pt.Y, _hwnd, IntPtr.Zero);

            DispatchTrayCommand(cmd);
        }
        finally
        {
            Win32Interop.DestroyMenu(hMenu);
        }
    }

    private void DispatchTrayCommand(uint cmd)
    {
        switch (cmd)
        {
            case CmdShowMain:
                _showMainWindow();
                break;
            case CmdPlayPause:
                _ = _store.TogglePlayPauseAsync();
                break;
            case CmdPrev:
                _ = _store.PreviousAsync();
                break;
            case CmdNext:
                _ = _store.NextAsync();
                break;
            case CmdMiniPlayer:
                _toggleMiniPlayer();
                break;
            case CmdDesktopLyrics:
                _toggleDesktopLyrics();
                break;
            case CmdDesktopLyricsLock:
                _toggleDesktopLyricsLock();
                break;
            case CmdExit:
                _exitApplication();
                break;
        }
    }

    private static async Task ConfigureJumpListAsync()
    {
        try
        {
            if (!JumpList.IsSupported()) return;
            var jumpList = await JumpList.LoadCurrentAsync();
            jumpList.Items.Clear();

            var resumeItem = JumpListItem.CreateWithArguments("--action=playpause", "播放 / 暂停");
            resumeItem.GroupName = "快速控制";
            var immersiveItem = JumpListItem.CreateWithArguments("--action=immersive", "打开全屏沉浸水面舞台");
            immersiveItem.GroupName = "快速控制";

            jumpList.Items.Add(resumeItem);
            jumpList.Items.Add(immersiveItem);
            await jumpList.SaveAsync();
        }
        catch
        {
            // 非 MSIX 打包模式在部分系统版本下 JumpList 可能不可用，静默忽略
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_iconAdded)
        {
            var data = CreateIconData(string.Empty);
            Win32Interop.Shell_NotifyIconW(Win32Interop.NIM_DELETE, ref data);
            _iconAdded = false;
        }
        if (_ownsTrayIconHandle && _trayIconHandle != IntPtr.Zero)
        {
            Win32Interop.DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
            _ownsTrayIconHandle = false;
        }
        Win32Interop.RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
    }
}
