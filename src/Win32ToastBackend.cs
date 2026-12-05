using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OSNotifications;

/// <summary>
/// Zero-dependency Windows 10 &amp; 11 notification backend built on Win32 Shell_NotifyIconW.
/// Runs a lightweight hidden message window on a dedicated background thread so it never
/// blocks Godot's main thread, renders custom Melvor 2 icons via hBalloonIcon, supports
/// custom display duration, persistent (sticky) idle notifications, taskbar flashing,
/// and reliable click-to-focus window activation.
/// </summary>
public sealed class Win32ToastBackend : IDisposable
{
    private sealed record ToastRequest(
        string Title,
        string Body,
        bool PlaySound,
        IconBitmapData? Icon,
        double DurationSeconds,
        bool Sticky);

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_APP = 0x8000;
    private const uint WM_APP_TRAY = WM_APP + 1;
    private const uint WM_APP_SHOW_TOAST = WM_APP + 2;
    private const uint WM_APP_CLEAR_STICKY = WM_APP + 3;
    private const uint WM_APP_SHUTDOWN = WM_APP + 4;

    private const uint NIN_BALLOONUSERCLICK = 0x0405;

    private static readonly nint TIMER_DISMISS = new(1);
    private static readonly nint TIMER_STICKY_REASSERT = new(2);
    private static readonly nint TIMER_TIMED_REASSERT = new(3);
    private const uint StickyReassertIntervalMs = 4500;
    private const uint TimedReassertIntervalMs = 4500;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIM_SETVERSION = 0x00000004;

    private const uint NOTIFYICON_VERSION_4 = 4;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_USER = 0x00000004;
    private const uint NIIF_NOSOUND = 0x00000010;
    private const uint NIIF_LARGE_ICON = 0x00000020;

    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const uint ASFW_ANY = 0xFFFFFFFF;
    private const uint FLASHW_TRAY = 0x00000002;
    private const uint FLASHW_ALL = 0x00000003;
    private const uint FLASHW_TIMERNOFG = 0x0000000C;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint HWND_NOTOPMOST = new(-2);
    private const int MaxCachedHIcons = 64;

    private readonly Action<string> _log;
    private readonly Func<nint> _getGameWindowHandle;
    private readonly ConcurrentQueue<ToastRequest> _queue = new();
    private readonly Dictionary<string, nint> _hiconCache = new(StringComparer.Ordinal);
    private readonly Queue<string> _hiconOrder = new();
    private readonly ManualResetEventSlim _readyEvent = new(false);

    private Thread? _thread;
    private WndProcDelegate? _wndProc; // Strong ref to prevent GC while window exists
    private nint _hwnd;
    private nint _defaultAppIcon;
    private bool _ownsDefaultAppIcon;
    private bool _trayAdded;
    private bool _disposed;
    private string? _windowClassName;

    private ToastRequest? _activeStickyToast;
    private ToastRequest? _activeTimedToast;
    private DateTime _timedToastExpiresUtc;

    public bool IsSupported => OperatingSystem.IsWindows();

    public Win32ToastBackend(Func<nint> getGameWindowHandle, Action<string> log)
    {
        _getGameWindowHandle = getGameWindowHandle;
        _log = log;

        if (!IsSupported)
        {
            _log("Win32ToastBackend disabled: non-Windows OS detected.");
            return;
        }

        _thread = new Thread(MessageLoopThread)
        {
            Name = "OSNotifications.Win32Tray",
            IsBackground = true
        };
        _thread.Start();
        _readyEvent.Wait(TimeSpan.FromSeconds(3));
    }

    public void ShowToast(
        string title,
        string body,
        bool playSound,
        IconBitmapData? icon,
        double durationSeconds = 5.0,
        bool sticky = false)
    {
        if (_disposed || !IsSupported || _hwnd == nint.Zero)
            return;

        _queue.Enqueue(new ToastRequest(
            Truncate(title, 63),
            Truncate(body, 255),
            playSound,
            icon,
            durationSeconds,
            sticky));

        PostMessageW(_hwnd, WM_APP_SHOW_TOAST, nint.Zero, nint.Zero);
    }

    /// <summary>
    /// Dismisses any active sticky (persistent) notification, e.g. once the user focuses Melvor Idle 2.
    /// </summary>
    public void ClearStickyToast()
    {
        if (_disposed || !IsSupported || _hwnd == nint.Zero)
            return;

        PostMessageW(_hwnd, WM_APP_CLEAR_STICKY, nint.Zero, nint.Zero);
    }

    /// <summary>
    /// Flashes the Melvor Idle 2 taskbar button orange until the window is focused.
    /// </summary>
    public void FlashTaskbarUntilFocused()
    {
        if (_disposed || !IsSupported)
            return;

        nint gameHwnd = _getGameWindowHandle();
        if (gameHwnd == nint.Zero)
            return;

        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = gameHwnd,
            dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
            uCount = 0,
            dwTimeout = 0
        };
        FlashWindowEx(ref info);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_hwnd != nint.Zero)
        {
            PostMessageW(_hwnd, WM_APP_SHUTDOWN, nint.Zero, nint.Zero);
            _thread?.Join(TimeSpan.FromSeconds(2));
        }

        _readyEvent.Dispose();
    }

    private void MessageLoopThread()
    {
        try
        {
            nint hInstance = GetModuleHandleW(null);
            _windowClassName = $"Melvor2OSNotifications_{Environment.ProcessId}_{Guid.NewGuid():N}";
            _wndProc = WindowProc;

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProc,
                hInstance = hInstance,
                lpszClassName = _windowClassName
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                _log($"RegisterClassExW failed (Win32 error {Marshal.GetLastWin32Error()}).");
                _readyEvent.Set();
                return;
            }

            _hwnd = CreateWindowExW(
                0,
                _windowClassName,
                "Melvor Idle 2 OS Notifications",
                0,
                0, 0, 0, 0,
                nint.Zero,
                nint.Zero,
                hInstance,
                nint.Zero);

            if (_hwnd == nint.Zero)
            {
                _log($"CreateWindowExW failed (Win32 error {Marshal.GetLastWin32Error()}).");
                UnregisterClassW(_windowClassName, hInstance);
                _readyEvent.Set();
                return;
            }

            _defaultAppIcon = LoadDefaultAppIcon(out _ownsDefaultAppIcon);
            AddTrayIcon();
            _readyEvent.Set();

            while (GetMessageW(out MSG msg, nint.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            CleanupResources(hInstance);
        }
        catch (Exception ex)
        {
            _log($"Win32 notification thread error: {ex.Message}");
            _readyEvent.Set();
        }
    }

    private nint WindowProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_APP_SHOW_TOAST:
                DrainToastQueue();
                return nint.Zero;

            case WM_APP_CLEAR_STICKY:
                ClearStickyCore();
                return nint.Zero;

            case WM_TIMER:
                if (wParam == TIMER_DISMISS)
                {
                    ClearTimedCore();
                    if (_activeStickyToast == null)
                        DismissBalloonVisual();
                }
                else if (wParam == TIMER_TIMED_REASSERT)
                {
                    if (_activeTimedToast != null && _activeStickyToast == null && DateTime.UtcNow < _timedToastExpiresUtc)
                        DisplayToastNow(_activeTimedToast, playSoundOverride: false);
                    else
                        KillTimer(hwnd, TIMER_TIMED_REASSERT);
                }
                else if (wParam == TIMER_STICKY_REASSERT)
                {
                    if (_activeStickyToast != null)
                        DisplayToastNow(_activeStickyToast, playSoundOverride: false);
                    else
                        KillTimer(hwnd, TIMER_STICKY_REASSERT);
                }
                return nint.Zero;

            case WM_APP_TRAY:
            {
                uint trayEvent = (uint)(lParam.ToInt64() & 0xFFFF);
                if (trayEvent == NIN_BALLOONUSERCLICK || trayEvent == WM_LBUTTONDBLCLK)
                {
                    ClearTimedCore();
                    ClearStickyCore();
                    BringGameToForeground();
                }
                return nint.Zero;
            }

            case WM_APP_SHUTDOWN:
                KillTimer(hwnd, TIMER_DISMISS);
                KillTimer(hwnd, TIMER_TIMED_REASSERT);
                KillTimer(hwnd, TIMER_STICKY_REASSERT);
                DestroyWindow(hwnd);
                return nint.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return nint.Zero;

            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void AddTrayIcon()
    {
        var nid = CreateBaseNid();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        nid.uCallbackMessage = WM_APP_TRAY;
        nid.hIcon = _defaultAppIcon;
        nid.szTip = "Melvor Idle 2";

        if (Shell_NotifyIconW(NIM_ADD, ref nid))
        {
            _trayAdded = true;
            nid.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIconW(NIM_SETVERSION, ref nid);
        }
        else
        {
            _log("Shell_NotifyIconW(NIM_ADD) failed. OS notifications may not appear.");
        }
    }

    private void DrainToastQueue()
    {
        while (_queue.TryDequeue(out ToastRequest? req))
        {
            if (req.Sticky)
            {
                ClearTimedCore();
                _activeStickyToast = req;
                DisplayToastNow(req, playSoundOverride: req.PlaySound);
                SetTimer(_hwnd, TIMER_STICKY_REASSERT, StickyReassertIntervalMs, nint.Zero);
            }
            else
            {
                DisplayToastNow(req, playSoundOverride: req.PlaySound);

                // Only apply global auto-dismiss / keep-alive timers when no sticky idle toast is active
                if (_activeStickyToast == null && req.DurationSeconds > 0)
                {
                    double clampedSec = Math.Clamp(req.DurationSeconds, 0.5, 60.0);
                    _activeTimedToast = req;
                    _timedToastExpiresUtc = DateTime.UtcNow.AddSeconds(clampedSec);

                    uint dismissMs = (uint)(clampedSec * 1000.0);
                    SetTimer(_hwnd, TIMER_DISMISS, dismissMs, nint.Zero);

                    // Windows 10/11 auto-hides Shell_NotifyIcon banners after ~5s; silently keep alive for longer durations
                    if (clampedSec > 4.5)
                        SetTimer(_hwnd, TIMER_TIMED_REASSERT, TimedReassertIntervalMs, nint.Zero);
                    else
                        KillTimer(_hwnd, TIMER_TIMED_REASSERT);
                }
            }
        }
    }

    private void ClearTimedCore()
    {
        _activeTimedToast = null;
        if (_hwnd != nint.Zero)
        {
            KillTimer(_hwnd, TIMER_DISMISS);
            KillTimer(_hwnd, TIMER_TIMED_REASSERT);
        }
    }

    private void DisplayToastNow(ToastRequest req, bool playSoundOverride)
    {
        if (!_trayAdded)
            AddTrayIcon();
        if (!_trayAdded)
            return;

        nint balloonIcon = ResolveBalloonIcon(req.Icon);
        uint infoFlags = balloonIcon != nint.Zero
            ? (NIIF_USER | NIIF_LARGE_ICON)
            : NIIF_INFO;

        if (!playSoundOverride)
            infoFlags |= NIIF_NOSOUND;

        var nid = CreateBaseNid();
        nid.uFlags = NIF_INFO;
        nid.szInfoTitle = req.Title;
        nid.szInfo = req.Body;
        nid.dwInfoFlags = infoFlags;
        nid.hBalloonIcon = balloonIcon;

        if (!Shell_NotifyIconW(NIM_MODIFY, ref nid))
        {
            _trayAdded = false;
            AddTrayIcon();
            if (_trayAdded)
                Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }
    }

    private void ClearStickyCore()
    {
        if (_activeStickyToast == null)
            return;

        _activeStickyToast = null;
        KillTimer(_hwnd, TIMER_STICKY_REASSERT);
        DismissBalloonVisual();
    }

    private void DismissBalloonVisual()
    {
        if (!_trayAdded || _hwnd == nint.Zero)
            return;

        var nid = CreateBaseNid();
        nid.uFlags = NIF_INFO;
        nid.szInfoTitle = string.Empty;
        nid.szInfo = string.Empty;
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    private nint ResolveBalloonIcon(IconBitmapData? iconData)
    {
        if (iconData != null)
        {
            if (_hiconCache.TryGetValue(iconData.CacheKey, out nint cached) && cached != nint.Zero)
                return cached;

            nint created = CreateHIconFromBgra(iconData);
            if (created != nint.Zero)
            {
                if (_hiconCache.Count >= MaxCachedHIcons && _hiconOrder.Count > 0)
                {
                    string oldest = _hiconOrder.Dequeue();
                    if (_hiconCache.Remove(oldest, out nint oldIcon) && oldIcon != nint.Zero)
                        DestroyIcon(oldIcon);
                }

                _hiconCache[iconData.CacheKey] = created;
                _hiconOrder.Enqueue(iconData.CacheKey);
                return created;
            }
        }

        return _defaultAppIcon;
    }

    private void BringGameToForeground()
    {
        try
        {
            nint gameHwnd = _getGameWindowHandle();
            if (gameHwnd == nint.Zero)
                return;

            AllowSetForegroundWindow(ASFW_ANY);

            nint fgHwnd = GetForegroundWindow();
            uint fgThread = fgHwnd != nint.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;
            uint gameThread = GetWindowThreadProcessId(gameHwnd, out _);
            uint currentThread = GetCurrentThreadId();

            bool attachedFg = false;
            bool attachedGame = false;
            try
            {
                if (fgThread != 0 && fgThread != currentThread)
                    attachedFg = AttachThreadInput(currentThread, fgThread, true);
                if (gameThread != 0 && gameThread != currentThread)
                    attachedGame = AttachThreadInput(currentThread, gameThread, true);

                if (IsIconic(gameHwnd))
                    ShowWindow(gameHwnd, SW_RESTORE);
                else
                    ShowWindow(gameHwnd, SW_SHOW);

                BringWindowToTop(gameHwnd);
                if (!SetForegroundWindow(gameHwnd))
                {
                    // Gentle topmost toggle fallback if Windows foreground lock was active
                    SetWindowPos(gameHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                    SetWindowPos(gameHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                    SetForegroundWindow(gameHwnd);
                }
            }
            finally
            {
                if (attachedGame)
                    AttachThreadInput(currentThread, gameThread, false);
                if (attachedFg)
                    AttachThreadInput(currentThread, fgThread, false);
            }
        }
        catch
        {
            // Ignore focus-stealing restrictions gracefully
        }
    }

    private NOTIFYICONDATAW CreateBaseNid() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private void CleanupResources(nint hInstance)
    {
        if (_trayAdded && _hwnd != nint.Zero)
        {
            var nid = CreateBaseNid();
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _trayAdded = false;
        }

        foreach (nint icon in _hiconCache.Values)
        {
            if (icon != nint.Zero)
                DestroyIcon(icon);
        }
        _hiconCache.Clear();
        _hiconOrder.Clear();

        if (_ownsDefaultAppIcon && _defaultAppIcon != nint.Zero)
        {
            DestroyIcon(_defaultAppIcon);
            _defaultAppIcon = nint.Zero;
        }

        if (!string.IsNullOrEmpty(_windowClassName))
        {
            UnregisterClassW(_windowClassName, hInstance);
            _windowClassName = null;
        }

        _hwnd = nint.Zero;
    }

    private static nint LoadDefaultAppIcon(out bool ownsIcon)
    {
        ownsIcon = false;
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            nint[] largeIcons = new nint[1];
            uint extracted = ExtractIconExW(exePath, 0, largeIcons, null, 1);
            if (extracted > 0 && largeIcons[0] != nint.Zero)
            {
                ownsIcon = true;
                return largeIcons[0];
            }
        }

        return LoadIconW(nint.Zero, new nint(32512)); // IDI_APPLICATION
    }

    private static nint CreateHIconFromBgra(IconBitmapData data)
    {
        var bmi = new BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            bV5Width = data.Width,
            bV5Height = -data.Height, // top-down DIB
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = BI_RGB,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000
        };

        nint hdc = GetDC(nint.Zero);
        nint colorBitmap = nint.Zero;
        nint maskBitmap = nint.Zero;
        try
        {
            colorBitmap = CreateDIBSection(hdc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
            if (colorBitmap == nint.Zero || bitsPtr == nint.Zero)
                return nint.Zero;

            Marshal.Copy(data.BgraPixels, 0, bitsPtr, data.BgraPixels.Length);
            maskBitmap = CreateBitmap(data.Width, data.Height, 1, 1, nint.Zero);
            if (maskBitmap == nint.Zero)
                return nint.Zero;

            var iconInfo = new ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = maskBitmap,
                hbmColor = colorBitmap
            };

            return CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (colorBitmap != nint.Zero) DeleteObject(colorBitmap);
            if (maskBitmap != nint.Zero) DeleteObject(maskBitmap);
            if (hdc != nint.Zero) ReleaseDC(nint.Zero, hdc);
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.Length <= maxLength)
            return value;
        return value[..(maxLength - 1)] + "…";
    }

    // --- Win32 P/Invoke ---

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public nint hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint bV5Size;
        public int bV5Width;
        public int bV5Height;
        public ushort bV5Planes;
        public ushort bV5BitCount;
        public uint bV5Compression;
        public uint bV5SizeImage;
        public int bV5XPelsPerMeter;
        public int bV5YPelsPerMeter;
        public uint bV5ClrUsed;
        public uint bV5ClrImportant;
        public uint bV5RedMask;
        public uint bV5GreenMask;
        public uint bV5BlueMask;
        public uint bV5AlphaMask;
        public uint bV5CSType;
        public int bV5EndpointsRedX;
        public int bV5EndpointsRedY;
        public int bV5EndpointsRedZ;
        public int bV5EndpointsGreenX;
        public int bV5EndpointsGreenY;
        public int bV5EndpointsGreenZ;
        public int bV5EndpointsBlueX;
        public int bV5EndpointsBlueY;
        public int bV5EndpointsBlueZ;
        public uint bV5GammaRed;
        public uint bV5GammaGreen;
        public uint bV5GammaBlue;
        public uint bV5Intent;
        public uint bV5ProfileData;
        public uint bV5ProfileSize;
        public uint bV5Reserved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SetTimer(nint hWnd, nint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(nint hWnd, nint uIDEvent);

    [DllImport("user32.dll")]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern nint CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(
        nint hdc, ref BITMAPV5HEADER pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, nint lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(
        string lpszFile, int nIconIndex, nint[]? phiconLarge, nint[]? phiconSmall, uint nIcons);
}
