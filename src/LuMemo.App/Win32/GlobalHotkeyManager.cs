using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace LuMemo.App.Win32;

public sealed class GlobalHotkeyManager : IDisposable
{
    private readonly HwndSource _hwndSource;
    private readonly Dictionary<int, Action> _callbacks = [];
    private int _nextId = 9100;

    public GlobalHotkeyManager()
    {
        var parameters = new HwndSourceParameters("LuMemoHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public List<string> Conflicts { get; } = [];

    public bool TryRegister(string gestureText, Action callback)
    {
        if (!TryParseGesture(gestureText, out uint modifiers, out uint vk))
            return false;

        int id = _nextId++;
        bool ok = NativeMethods.RegisterHotKey(_hwndSource.Handle, id, modifiers | NativeMethods.MOD_NOREPEAT, vk);
        if (ok)
        {
            _callbacks[id] = callback;
            return true;
        }

        Conflicts.Add(gestureText);
        return false;
    }

    public void UnregisterAll()
    {
        foreach (int id in _callbacks.Keys)
            NativeMethods.UnregisterHotKey(_hwndSource.Handle, id);
        _callbacks.Clear();
        Conflicts.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (_callbacks.TryGetValue(id, out var action))
            {
                handled = true;
                // Marshal out of WndProc before opening modal windows (e.g. ScreenCaptureOverlay)
                Application.Current?.Dispatcher.BeginInvoke(action);
            }
        }
        return IntPtr.Zero;
    }

    private static bool TryParseGesture(string gesture, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(gesture))
            return false;

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= NativeMethods.MOD_CONTROL;
                    break;
                case "ALT":
                    modifiers |= NativeMethods.MOD_ALT;
                    break;
                case "SHIFT":
                    modifiers |= NativeMethods.MOD_SHIFT;
                    break;
                case "WIN":
                    modifiers |= NativeMethods.MOD_WIN;
                    break;
                default:
                    if (Enum.TryParse<Key>(part, ignoreCase: true, out var key))
                        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                    break;
            }
        }

        return vk != 0;
    }

    public void Dispose()
    {
        UnregisterAll();
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
