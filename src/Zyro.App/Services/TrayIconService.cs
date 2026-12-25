using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Zyro.App.Services;

public sealed class TrayIconService : IDisposable
{
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;

    private const int WmTrayIcon = 0x8001;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo iconInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, byte[] lpvBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    private readonly IntPtr _hwnd;
    private readonly HwndSource _hwndSource;
    private readonly ContextMenu _contextMenu;
    private readonly Action _onOpen;
    private IntPtr _hIcon;
    private bool _added;
    private bool _disposed;

    public TrayIconService(Window window, Color accentColor, Action onOpen, Action onTogglePlayback, Action onExit)
    {
        _onOpen = onOpen;
        _hwnd = new WindowInteropHelper(window).Handle;
        _hwndSource = HwndSource.FromHwnd(_hwnd)
            ?? throw new InvalidOperationException("Window handle is not initialized.");
        _hwndSource.AddHook(WndProc);

        _hIcon = CreateZyroIcon(accentColor);

        _contextMenu = new ContextMenu();
        var openItem = new MenuItem { Header = "Open Zyro", FontWeight = FontWeights.SemiBold };
        openItem.Click += (_, _) => _onOpen();

        var toggleItem = new MenuItem { Header = "Start / Stop Audio" };
        toggleItem.Click += (_, _) => onTogglePlayback();

        var exitItem = new MenuItem { Header = "Exit Zyro" };
        exitItem.Click += (_, _) => onExit();

        _contextMenu.Items.Add(openItem);
        _contextMenu.Items.Add(toggleItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(exitItem);

        var data = CreateBaseData("Zyro — Dual Bluetooth Audio");
        data.uFlags = NifMessage | NifIcon | NifTip;
        _added = Shell_NotifyIconW(NimAdd, ref data);
    }

    public void UpdateAccentColor(Color accentColor)
    {
        if (!_added || _disposed) return;

        IntPtr newIcon = CreateZyroIcon(accentColor);
        var data = CreateBaseData("Zyro — Dual Bluetooth Audio");
        data.uFlags = NifIcon;
        data.hIcon = newIcon;

        if (Shell_NotifyIconW(NimModify, ref data))
        {
            if (_hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
            _hIcon = newIcon;
        }
        else
        {
            DestroyIcon(newIcon);
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_added || _disposed) return;
        var data = CreateBaseData(tooltip.Length > 120 ? tooltip[..120] : tooltip);
        data.uFlags = NifTip;
        Shell_NotifyIconW(NimModify, ref data);
    }

    public void ShowNotification(string title, string message)
    {
        if (!_added || _disposed) return;
        var data = CreateBaseData("Zyro — Dual Bluetooth Audio");
        data.uFlags = NifInfo;
        data.szInfoTitle = title.Length > 60 ? title[..60] : title;
        data.szInfo = message.Length > 250 ? message[..250] : message;
        data.dwInfoFlags = NiifInfo;
        Shell_NotifyIconW(NimModify, ref data);
    }

    private NotifyIconData CreateBaseData(string tip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1001,
        uCallbackMessage = WmTrayIcon,
        hIcon = _hIcon,
        szTip = tip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayIcon)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg is WmLButtonUp or WmLButtonDblClk)
            {
                _onOpen();
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp)
            {
                SetForegroundWindow(_hwnd);
                _contextMenu.IsOpen = true;
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private static IntPtr CreateZyroIcon(Color accent)
    {
        const int size = 32;
        byte[] bgra = new byte[size * size * 4];
        byte[] mask = new byte[(size * size) / 8];

        double lum = (0.299 * accent.R + 0.587 * accent.G + 0.114 * accent.B) / 255.0;
        byte glyph = lum > 0.72 ? (byte)20 : (byte)255;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int idx = (y * size + x) * 4;

                int cx = Math.Clamp(x, 7, size - 8);
                int cy = Math.Clamp(y, 7, size - 8);
                double cornerDist = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (cornerDist > 7.2) continue;

                double t = y / (double)size;
                byte red = (byte)Math.Clamp(accent.R * (1.0 - 0.15 * t), 0, 255);
                byte green = (byte)Math.Clamp(accent.G * (1.0 - 0.15 * t), 0, 255);
                byte blue = (byte)Math.Clamp(accent.B * (1.0 - 0.15 * t), 0, 255);

                bool topBar = y is >= 8 and <= 11 && x is >= 8 and <= 23;
                bool bottomBar = y is >= 20 and <= 23 && x is >= 8 and <= 23;
                double diagDist = Math.Abs((x + y) - 31.0);
                bool diagonal = diagDist <= 2.3 && y is >= 10 and <= 21 && x is >= 8 and <= 23;

                if (topBar || bottomBar || diagonal)
                {
                    red = glyph; green = glyph; blue = glyph;
                }

                bgra[idx] = blue;
                bgra[idx + 1] = green;
                bgra[idx + 2] = red;
                bgra[idx + 3] = 255;
            }
        }

        IntPtr hColor = CreateBitmap(size, size, 1, 32, bgra);
        IntPtr hMask = CreateBitmap(size, size, 1, 1, mask);
        var info = new IconInfo { fIcon = true, hbmColor = hColor, hbmMask = hMask };
        IntPtr hIcon = CreateIconIndirect(ref info);
        DeleteObject(hColor);
        DeleteObject(hMask);
        return hIcon;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added)
        {
            var data = CreateBaseData(string.Empty);
            Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }

        _hwndSource.RemoveHook(WndProc);
        if (_hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
    }
}