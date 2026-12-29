using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LuMemo.App.Win32;

namespace LuMemo.App.Shell;

/// <summary>
/// Pure Win32 Shell_NotifyIcon tray manager (zero WinForms / GDI+ dependency).
/// Keeps resident memory minimal while providing crisp native tray icon, menu, and balloon tips.
/// </summary>
public sealed class TrayManager : IDisposable
{
    private const uint WM_TRAYICON = 0x8000 + 42;
    private const uint TRAY_UID = 1001;

    private const uint CMD_OVERVIEW = 1;
    private const uint CMD_TOGGLE_DOCK = 2;
    private const uint CMD_QUICK_DRAFT = 3;
    private const uint CMD_CAPTURE = 4;
    private const uint CMD_MANAGER = 5;
    private const uint CMD_SETTINGS = 6;
    private const uint CMD_OPEN_WORKSPACE = 7;
    private const uint CMD_EXIT = 8;

    private readonly HwndSource _hwndSource;
    private readonly IntPtr _hIcon;
    private readonly Action _onOpenOverview;
    private readonly Action _onToggleDock;
    private readonly Action _onQuickDraft;
    private readonly Action _onContinuousCapture;
    private readonly Action _onOpenManager;
    private readonly Action _onOpenSettings;
    private readonly Action _onOpenWorkspaceFolder;
    private readonly Action _onExit;
    private readonly Func<(string ToggleDock, string QuickDraft, string Overview, string Capture)> _hotkeyLabelsProvider;
    private bool _disposed;

    public TrayManager(
        Action onOpenOverview,
        Action onToggleDock,
        Action onQuickDraft,
        Action onContinuousCapture,
        Action onOpenManager,
        Action onOpenSettings,
        Action onOpenWorkspaceFolder,
        Action onExit,
        Func<(string ToggleDock, string QuickDraft, string Overview, string Capture)> hotkeyLabelsProvider)
    {
        _onOpenOverview = onOpenOverview;
        _onToggleDock = onToggleDock;
        _onQuickDraft = onQuickDraft;
        _onContinuousCapture = onContinuousCapture;
        _onOpenManager = onOpenManager;
        _onOpenSettings = onOpenSettings;
        _onOpenWorkspaceFolder = onOpenWorkspaceFolder;
        _onExit = onExit;
        _hotkeyLabelsProvider = hotkeyLabelsProvider;

        _hwndSource = new HwndSource(new HwndSourceParameters("LuMemoTraySink") { Width = 0, Height = 0, WindowStyle = 0 });
        _hwndSource.AddHook(WndProc);

        _hIcon = LoadEmbeddedAppTrayIcon();
        if (_hIcon == IntPtr.Zero)
            _hIcon = CreateCrispNativeIcon32();

        var nid = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwndSource.Handle,
            uID = TRAY_UID,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = "Lu-memo · 轻量桌面工作便笺"
        };
        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref nid);
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed)
            return;

        var nid = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwndSource.Handle,
            uID = TRAY_UID,
            uFlags = NativeMethods.NIF_INFO,
            szInfoTitle = title.Length > 60 ? title[..60] : title,
            szInfo = message.Length > 240 ? message[..240] : message,
            dwInfoFlags = NativeMethods.NIIF_INFO
        };
        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref nid);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == NativeMethods.WM_LBUTTONUP)
            {
                handled = true;
                _onToggleDock();
            }
            else if (mouseMsg is NativeMethods.WM_RBUTTONUP or NativeMethods.WM_CONTEXTMENU)
            {
                handled = true;
                ShowNativeContextMenu();
            }
        }
        return IntPtr.Zero;
    }

    private void ShowNativeContextMenu()
    {
        IntPtr hMenu = NativeMethods.CreatePopupMenu();
        try
        {
            var hk = _hotkeyLabelsProvider();
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_OVERVIEW, $"打开总览 ({hk.Overview})");
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_TOGGLE_DOCK, $"显示 / 隐藏收纳条 ({hk.ToggleDock})");
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_QUICK_DRAFT, $"新建快速草稿 ({hk.QuickDraft})");
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_CAPTURE, $"内置连续截图 ({hk.Capture})");
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_SEPARATOR, 0, null);
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_MANAGER, "工作区管理（项目 / 归档 / 回收站 / 备份）...");
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_SETTINGS, "设置（主题 / 开机自启 / 快捷键）...");
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_OPEN_WORKSPACE, "打开本地工作区目录");
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_SEPARATOR, 0, null);
            NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, CMD_EXIT, "彻底退出 Lu-memo");

            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(_hwndSource.Handle);
            uint cmd = NativeMethods.TrackPopupMenuEx(
                hMenu,
                NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON,
                pt.X, pt.Y,
                _hwndSource.Handle,
                IntPtr.Zero);

            switch (cmd)
            {
                case CMD_OVERVIEW: _onOpenOverview(); break;
                case CMD_TOGGLE_DOCK: _onToggleDock(); break;
                case CMD_QUICK_DRAFT: _onQuickDraft(); break;
                case CMD_CAPTURE: _onContinuousCapture(); break;
                case CMD_MANAGER: _onOpenManager(); break;
                case CMD_SETTINGS: _onOpenSettings(); break;
                case CMD_OPEN_WORKSPACE: _onOpenWorkspaceFolder(); break;
                case CMD_EXIT: _onExit(); break;
            }
        }
        finally
        {
            NativeMethods.DestroyMenu(hMenu);
        }
    }

    private static IntPtr LoadEmbeddedAppTrayIcon()
    {
        try
        {
            var sri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/LuMemo.ico", UriKind.Absolute));
            if (sri?.Stream == null)
                return IntPtr.Zero;

            using var ms = new MemoryStream();
            sri.Stream.CopyTo(ms);
            byte[] ico = ms.ToArray();
            if (ico.Length < 22)
                return IntPtr.Zero;

            int count = BitConverter.ToUInt16(ico, 4);
            int desired = Math.Clamp(NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON), 16, 64);

            int bestOffset = -1;
            int bestSize = 0;
            int bestScore = int.MaxValue;

            for (int i = 0; i < count; i++)
            {
                int entryPos = 6 + i * 16;
                if (entryPos + 16 > ico.Length) break;

                int dim = ico[entryPos] == 0 ? 256 : ico[entryPos];
                int bytesInRes = BitConverter.ToInt32(ico, entryPos + 8);
                int imgOffset = BitConverter.ToInt32(ico, entryPos + 12);
                if (imgOffset <= 0 || bytesInRes <= 0 || imgOffset + bytesInRes > ico.Length)
                    continue;

                // Prefer exact match or smallest frame >= desired size so downscaling stays ultra-crisp
                int score = dim >= desired ? (dim - desired) : (desired - dim) + 500;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestOffset = imgOffset;
                    bestSize = bytesInRes;
                }
            }

            if (bestOffset < 0 || bestSize <= 0)
                return IntPtr.Zero;

            var frame = new byte[bestSize];
            Buffer.BlockCopy(ico, bestOffset, frame, 0, bestSize);
            return NativeMethods.CreateIconFromResourceEx(frame, (uint)frame.Length, fIcon: true, dwVer: 0x00030000, desired, desired, 0);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static IntPtr CreateCrispNativeIcon32()
    {
        const int size = 32;
        var bmi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = size,
                biHeight = -size, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr colorBmp = NativeMethods.CreateDIBSection(screenDc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
        IntPtr maskBmp = NativeMethods.CreateCompatibleBitmap(screenDc, size, size);
        NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);

        try
        {
            var pixels = new uint[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool inside = IsInsideRoundedRect(x, y, 2, 2, 29, 29, 6);
                    if (!inside)
                    {
                        pixels[y * size + x] = 0x00000000;
                        continue;
                    }

                    bool isLine =
                        (y is 10 or 11 && x >= 8 && x <= 23) ||
                        (y is 15 or 16 && x >= 8 && x <= 21) ||
                        (y is 20 or 21 && x >= 8 && x <= 17);

                    // BGRA premultiplied: White lines on #2563EB blue card
                    pixels[y * size + x] = isLine ? 0xFFFFFFFFu : 0xFF2563EBu;
                }
            }

            Marshal.Copy(Array.ConvertAll(pixels, p => unchecked((int)p)), 0, bitsPtr, pixels.Length);

            var iconInfo = new NativeMethods.ICONINFO
            {
                fIcon = true,
                hbmColor = colorBmp,
                hbmMask = maskBmp
            };
            return NativeMethods.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (colorBmp != IntPtr.Zero) NativeMethods.DeleteObject(colorBmp);
            if (maskBmp != IntPtr.Zero) NativeMethods.DeleteObject(maskBmp);
        }
    }

    private static bool IsInsideRoundedRect(int x, int y, int l, int t, int r, int b, int rad)
    {
        if (x < l || x > r || y < t || y > b) return false;
        if (x >= l + rad && x <= r - rad) return true;
        if (y >= t + rad && y <= b - rad) return true;

        int cx = x < l + rad ? l + rad : r - rad;
        int cy = y < t + rad ? t + rad : b - rad;
        int dx = x - cx, dy = y - cy;
        return dx * dx + dy * dy <= rad * rad;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var nid = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwndSource.Handle,
            uID = TRAY_UID
        };
        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref nid);

        if (_hIcon != IntPtr.Zero)
            NativeMethods.DestroyIcon(_hIcon);

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
