using TrackFerry.CoreBridge.State;

namespace TrackFerry.Desktop.SystemIntegration;

/// <summary>
/// Win32 全局快捷键与硬件多媒体键管理器 (`RegisterHotKey` + 窗口子类化消息钩子)。
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int HotkeyPlayPause = 0x7F01;
    private const int HotkeyPrev = 0x7F02;
    private const int HotkeyNext = 0x7F03;
    private const int HotkeyVolUp = 0x7F04;
    private const int HotkeyVolDown = 0x7F05;
    private const int HotkeyDesktopLyrics = 0x7F06;
    private const int HotkeyToggleLyricsLock = 0x7F07;
    private static readonly UIntPtr SubclassId = new(0x5446_0001);

    private readonly IntPtr _hwnd;
    private readonly PlaybackStore _store;
    private readonly Action _toggleDesktopLyrics;
    private readonly Action? _toggleDesktopLyricsLock;
    private readonly Win32Interop.SubclassProc _subclassProc;
    private bool _disposed;

    public GlobalHotkeyManager(
        IntPtr hwnd,
        PlaybackStore store,
        Action toggleDesktopLyrics,
        Action? toggleDesktopLyricsLock = null)
    {
        _hwnd = hwnd;
        _store = store;
        _toggleDesktopLyrics = toggleDesktopLyrics;
        _toggleDesktopLyricsLock = toggleDesktopLyricsLock;
        _subclassProc = WindowSubclassProc;

        Win32Interop.SetWindowSubclass(_hwnd, _subclassProc, SubclassId, UIntPtr.Zero);
        RegisterAll();
    }

    private void RegisterAll()
    {
        const uint mod = Win32Interop.MOD_CONTROL | Win32Interop.MOD_ALT | Win32Interop.MOD_NOREPEAT;
        Win32Interop.RegisterHotKey(_hwnd, HotkeyPlayPause, mod, Win32Interop.VK_SPACE);
        Win32Interop.RegisterHotKey(_hwnd, HotkeyPrev, mod, Win32Interop.VK_LEFT);
        Win32Interop.RegisterHotKey(_hwnd, HotkeyNext, mod, Win32Interop.VK_RIGHT);
        Win32Interop.RegisterHotKey(_hwnd, HotkeyVolUp, mod, Win32Interop.VK_UP);
        Win32Interop.RegisterHotKey(_hwnd, HotkeyVolDown, mod, Win32Interop.VK_DOWN);
        Win32Interop.RegisterHotKey(_hwnd, HotkeyDesktopLyrics, mod, Win32Interop.VK_L);
        Win32Interop.RegisterHotKey(_hwnd, HotkeyToggleLyricsLock, mod | Win32Interop.MOD_SHIFT, Win32Interop.VK_L);
    }

    private IntPtr WindowSubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (uMsg == Win32Interop.WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            _ = HandleHotkeyAsync(id);
            return IntPtr.Zero;
        }
        return Win32Interop.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private async Task HandleHotkeyAsync(int hotkeyId)
    {
        try
        {
            switch (hotkeyId)
            {
                case HotkeyPlayPause:
                    await _store.TogglePlayPauseAsync();
                    break;
                case HotkeyPrev:
                    await _store.PreviousAsync();
                    break;
                case HotkeyNext:
                    await _store.NextAsync();
                    break;
                case HotkeyVolUp:
                    _store.SetVolume(_store.Volume + 0.05f);
                    break;
                case HotkeyVolDown:
                    _store.SetVolume(_store.Volume - 0.05f);
                    break;
                case HotkeyDesktopLyrics:
                    _toggleDesktopLyrics();
                    break;
                case HotkeyToggleLyricsLock:
                    _toggleDesktopLyricsLock?.Invoke();
                    break;
            }
        }
        catch
        {
            // 忽略热键分发异常
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Win32Interop.UnregisterHotKey(_hwnd, HotkeyPlayPause);
        Win32Interop.UnregisterHotKey(_hwnd, HotkeyPrev);
        Win32Interop.UnregisterHotKey(_hwnd, HotkeyNext);
        Win32Interop.UnregisterHotKey(_hwnd, HotkeyVolUp);
        Win32Interop.UnregisterHotKey(_hwnd, HotkeyVolDown);
        Win32Interop.UnregisterHotKey(_hwnd, HotkeyDesktopLyrics);
        Win32Interop.UnregisterHotKey(_hwnd, HotkeyToggleLyricsLock);
        Win32Interop.RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
    }
}
