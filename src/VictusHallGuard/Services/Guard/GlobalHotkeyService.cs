using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VictusHallGuard.Services.Guard;

/// <summary>
/// Registers system-wide Win32 hotkeys:
///   Ctrl + Alt + H -> Quick 5s cancellable Hibernate (S4)
///   Ctrl + Alt + M -> Turn off monitor immediately
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;

    private const int HotkeyHibernateId = 0x9001;
    private const int HotkeyMonitorOffId = 0x9002;

    private const uint VkH = 0x48;
    private const uint VkM = 0x4D;

    private readonly Action _onHibernateHotkey;
    private readonly Action _onMonitorOffHotkey;

    private HwndSource? _source;
    private nint _hwnd;
    private bool _registered;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    public GlobalHotkeyService(Action onHibernateHotkey, Action onMonitorOffHotkey)
    {
        _onHibernateHotkey = onHibernateHotkey;
        _onMonitorOffHotkey = onMonitorOffHotkey;
    }

    public void Attach(Window window, bool enabled)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        SetEnabled(enabled);
    }

    public void SetEnabled(bool enabled)
    {
        if (_hwnd == nint.Zero) return;

        if (enabled && !_registered)
        {
            uint mods = ModControl | ModAlt | ModNoRepeat;
            bool okH = RegisterHotKey(_hwnd, HotkeyHibernateId, mods, VkH);
            bool okM = RegisterHotKey(_hwnd, HotkeyMonitorOffId, mods, VkM);
            _registered = okH || okM;
        }
        else if (!enabled && _registered)
        {
            UnregisterAll();
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyHibernateId)
            {
                handled = true;
                _onHibernateHotkey();
            }
            else if (id == HotkeyMonitorOffId)
            {
                handled = true;
                _onMonitorOffHotkey();
            }
        }

        return nint.Zero;
    }

    private void UnregisterAll()
    {
        if (_hwnd != nint.Zero && _registered)
        {
            UnregisterHotKey(_hwnd, HotkeyHibernateId);
            UnregisterHotKey(_hwnd, HotkeyMonitorOffId);
            _registered = false;
        }
    }

    public void Dispose()
    {
        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source = null;
    }
}
