using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace MI2Notifications;

public sealed record DisplayMonitorInfo(int Index, string Label, bool IsPrimary, int Width, int Height);

/// <summary>
/// Custom native Win32 layered-window toast overlay styled with Melvor Idle 2's actual
/// weathered frame, parchment paper plaque, and red close button sprites.
/// Works identically on Windows 10 &amp; 11 with zero external dependencies, zero registry/Start Menu
/// edits, true 1-30s exact duration, smooth fade/stacking, hover-to-pause, click-to-focus,
/// and truly persistent (non-repopping) Idle alerts.
/// </summary>
public sealed class MelvorOverlayToastBackend : IDisposable
{
    private sealed record OverlayRequest(
        string Title,
        string Body,
        bool PlaySound,
        IconBitmapData? Icon,
        MelvorToastSkin? Skin,
        double DurationSeconds,
        bool Sticky,
        bool DarkTheme,
        NotificationPosition Position,
        int MonitorIndex,
        double Opacity);

    private sealed class ActiveToast
    {
        public nint Hwnd;
        public OverlayRequest Request = null!;
        public byte[] PremulBgra = null!;
        public int X;
        public int CurrentY;
        public int TargetY;
        public double Alpha; // 0..1
        public double RemainingSeconds;
        public bool IsHovered;
        public bool IsFadingOut;
    }

    private const int ToastWidth = 384;
    private const int ToastHeight = 86;
    private const int ScreenMargin = 16;
    private const int StackGap = 10;
    private const int MaxVisibleToasts = 4;

    private const int CloseBtnSize = 22;
    private const int CloseBtnX = ToastWidth - 34;
    private const int CloseBtnY = 12;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_APP = 0x8000;
    private const uint WM_APP_ENQUEUE = WM_APP + 10;
    private const uint WM_APP_CLEAR_STICKY = WM_APP + 11;
    private const uint WM_APP_SHUTDOWN = WM_APP + 12;

    private const nint MA_NOACTIVATE = 3;
    private static readonly nint TIMER_ANIM = new(101);
    private const uint AnimIntervalMs = 33;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const uint ASFW_ANY = 0xFFFFFFFF;
    private const uint FLASHW_STOP = 0x00000000;
    private const uint FLASHW_ALL = 0x00000003;
    private const uint FLASHW_TIMERNOFG = 0x0000000C;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint HWND_NOTOPMOST = new(-2);
    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint SPI_GETWORKAREA = 0x0030;
    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const uint TME_LEAVE = 0x00000002;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int TRANSPARENT = 1;
    private const uint DT_LEFT = 0x00000000;
    private const uint DT_CENTER = 0x00000001;
    private const uint DT_VCENTER = 0x00000004;
    private const uint DT_WORDBREAK = 0x00000010;
    private const uint DT_SINGLELINE = 0x00000020;
    private const uint DT_CALCRECT = 0x00000400;
    private const uint DT_NOPREFIX = 0x00000800;
    private const uint DT_END_ELLIPSIS = 0x00008000;
    private const uint ANTIALIASED_QUALITY = 4;
    private const uint SND_ALIAS = 0x00010000;
    private const uint SND_ASYNC = 0x00000001;
    private const uint SND_NODEFAULT = 0x00000002;

    private readonly Func<nint> _getGameWindowHandle;
    private readonly Action<string> _log;
    private readonly ConcurrentQueue<OverlayRequest> _queue = new();
    private readonly List<ActiveToast> _toasts = new();
    private readonly ManualResetEventSlim _readyEvent = new(false);

    private Thread? _thread;
    private WndProcDelegate? _ctrlWndProc;
    private WndProcDelegate? _toastWndProc;
    private nint _hInstance;
    private nint _ctrlHwnd;
    private string? _ctrlClassName;
    private string? _toastClassName;
    private bool _animTimerRunning;
    private bool _disposed;
    private NotificationPosition _activePosition = NotificationPosition.BottomRight;
    private int _activeMonitorIndex = -1;

    public bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// Enumerates connected Windows displays sorted left-to-right (then top-to-bottom) for the monitor picker.
    /// </summary>
    public static List<DisplayMonitorInfo> GetMonitors()
    {
        var result = new List<DisplayMonitorInfo>();
        if (!OperatingSystem.IsWindows())
            return result;

        List<(RECT Monitor, RECT Work, bool Primary)> raw = EnumerateMonitorRects();
        for (int i = 0; i < raw.Count; i++)
        {
            var m = raw[i];
            int w = m.Monitor.Right - m.Monitor.Left;
            int h = m.Monitor.Bottom - m.Monitor.Top;
            string suffix = m.Primary ? " (Primary)" : string.Empty;
            result.Add(new DisplayMonitorInfo(i, $"Monitor {i + 1} - {w}x{h}{suffix}", m.Primary, w, h));
        }
        return result;
    }

    public MelvorOverlayToastBackend(Func<nint> getGameWindowHandle, Action<string> log)
    {
        _getGameWindowHandle = getGameWindowHandle;
        _log = log;

        if (!IsSupported)
            return;

        _thread = new Thread(MessageLoopThread)
        {
            Name = "MI2Notifications.OverlayToasts",
            IsBackground = true
        };
        _thread.Start();
        _readyEvent.Wait(TimeSpan.FromSeconds(3));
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

    /// <summary>
    /// Stops any active orange taskbar flash on the Melvor Idle 2 window.
    /// </summary>
    public void StopFlashingTaskbar()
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
            dwFlags = FLASHW_STOP,
            uCount = 0,
            dwTimeout = 0
        };
        FlashWindowEx(ref info);
    }

    public void BringGameToForeground()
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

    public void ShowToast(
        string title,
        string body,
        bool playSound,
        IconBitmapData? icon,
        MelvorToastSkin? skin,
        double durationSeconds,
        bool sticky,
        bool darkTheme = false,
        NotificationPosition position = NotificationPosition.BottomRight,
        int monitorIndex = -1,
        double opacity = 1.0)
    {
        if (_disposed || !IsSupported || _ctrlHwnd == nint.Zero)
            return;

        _queue.Enqueue(new OverlayRequest(
            title,
            body,
            playSound,
            icon,
            skin,
            Math.Clamp(durationSeconds, 1.0, 60.0),
            sticky,
            darkTheme,
            position,
            monitorIndex,
            Math.Clamp(opacity, 0.2, 1.0)));

        PostMessageW(_ctrlHwnd, WM_APP_ENQUEUE, nint.Zero, nint.Zero);
    }

    public void ClearStickyToasts()
    {
        if (_disposed || !IsSupported || _ctrlHwnd == nint.Zero)
            return;

        PostMessageW(_ctrlHwnd, WM_APP_CLEAR_STICKY, nint.Zero, nint.Zero);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_ctrlHwnd != nint.Zero)
        {
            PostMessageW(_ctrlHwnd, WM_APP_SHUTDOWN, nint.Zero, nint.Zero);
            _thread?.Join(TimeSpan.FromSeconds(2));
        }

        _readyEvent.Dispose();
    }

    private void MessageLoopThread()
    {
        try
        {
            _hInstance = GetModuleHandleW(null);
            string suffix = $"{Environment.ProcessId}_{Guid.NewGuid():N}";
            _ctrlClassName = $"Melvor2OverlayCtrl_{suffix}";
            _toastClassName = $"Melvor2OverlayToast_{suffix}";
            _ctrlWndProc = ControlWindowProc;
            _toastWndProc = ToastWindowProc;

            var ctrlWc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _ctrlWndProc,
                hInstance = _hInstance,
                lpszClassName = _ctrlClassName
            };
            var toastWc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _toastWndProc,
                hInstance = _hInstance,
                hCursor = LoadCursorW(nint.Zero, new nint(32649)), // IDC_HAND
                lpszClassName = _toastClassName
            };

            if (RegisterClassExW(ref ctrlWc) == 0 || RegisterClassExW(ref toastWc) == 0)
            {
                _log("MelvorOverlayToastBackend: RegisterClassExW failed.");
                _readyEvent.Set();
                return;
            }

            _ctrlHwnd = CreateWindowExW(
                0, _ctrlClassName, "MelvorOverlayCtrl", 0,
                0, 0, 0, 0, nint.Zero, nint.Zero, _hInstance, nint.Zero);

            _readyEvent.Set();

            if (_ctrlHwnd == nint.Zero)
                return;

            while (GetMessageW(out MSG msg, nint.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            Cleanup();
        }
        catch (Exception ex)
        {
            _log($"Overlay toast thread error: {ex.Message}");
            _readyEvent.Set();
        }
    }

    private nint ControlWindowProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_APP_ENQUEUE:
                DrainQueue();
                return nint.Zero;

            case WM_APP_CLEAR_STICKY:
                foreach (ActiveToast t in _toasts)
                {
                    if (t.Request.Sticky)
                        t.IsFadingOut = true;
                }
                EnsureAnimTimer();
                return nint.Zero;

            case WM_TIMER:
                if (wParam == TIMER_ANIM)
                    TickAnimations();
                return nint.Zero;

            case WM_APP_SHUTDOWN:
                StopAnimTimer();
                foreach (ActiveToast t in _toasts)
                {
                    if (t.Hwnd != nint.Zero)
                        DestroyWindow(t.Hwnd);
                }
                _toasts.Clear();
                DestroyWindow(hwnd);
                return nint.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return nint.Zero;

            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private nint ToastWindowProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return MA_NOACTIVATE;

            case WM_MOUSEMOVE:
            {
                ActiveToast? toast = FindToast(hwnd);
                if (toast != null && !toast.IsHovered)
                {
                    toast.IsHovered = true;
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                        dwFlags = TME_LEAVE,
                        hwndTrack = hwnd
                    };
                    TrackMouseEvent(ref tme);
                }
                return nint.Zero;
            }

            case WM_MOUSELEAVE:
            {
                ActiveToast? toast = FindToast(hwnd);
                if (toast != null)
                    toast.IsHovered = false;
                return nint.Zero;
            }

            case WM_LBUTTONUP:
            {
                int x = (short)(lParam.ToInt64() & 0xFFFF);
                int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                bool hitClose = x >= CloseBtnX - 4 && x <= CloseBtnX + CloseBtnSize + 4
                             && y >= CloseBtnY - 4 && y <= CloseBtnY + CloseBtnSize + 4;

                ActiveToast? toast = FindToast(hwnd);
                if (toast != null)
                {
                    toast.IsFadingOut = true;
                    EnsureAnimTimer();
                }

                if (hitClose)
                {
                    if (!_toasts.Any(t => !t.IsFadingOut))
                        StopFlashingTaskbar();
                }
                else
                {
                    BringGameToForeground();
                }

                return nint.Zero;
            }

            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void DrainQueue()
    {
        while (_queue.TryDequeue(out OverlayRequest? req))
        {
            // Replace existing sticky idle toast if another sticky toast arrives
            if (req.Sticky)
            {
                foreach (ActiveToast existing in _toasts)
                {
                    if (existing.Request.Sticky)
                        existing.IsFadingOut = true;
                }
            }

            // Cap visible stack (fade out oldest non-sticky toast if over limit)
            int activeCount = _toasts.Count(t => !t.IsFadingOut);
            if (activeCount >= MaxVisibleToasts)
            {
                ActiveToast? oldest = _toasts.FirstOrDefault(t => !t.IsFadingOut && !t.Request.Sticky)
                    ?? _toasts.FirstOrDefault(t => !t.IsFadingOut);
                if (oldest != null)
                    oldest.IsFadingOut = true;
            }

            SpawnToast(req);
        }
    }

    private void SpawnToast(OverlayRequest req)
    {
        _activePosition = req.Position;
        _activeMonitorIndex = req.MonitorIndex;

        RECT workArea = GetWorkArea(_activeMonitorIndex);
        int x = ComputeToastX(workArea, _activePosition);
        bool isTop = IsTopPosition(_activePosition);
        int anchorY = isTop
            ? workArea.Top + ScreenMargin
            : workArea.Bottom - ToastHeight - ScreenMargin;

        nint hwnd = CreateWindowExW(
            WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            _toastClassName!,
            string.Empty,
            WS_POPUP,
            x, anchorY, ToastWidth, ToastHeight,
            nint.Zero, nint.Zero, _hInstance, nint.Zero);

        if (hwnd == nint.Zero)
            return;

        byte[] bitmap = RenderToastBitmap(req);
        var toast = new ActiveToast
        {
            Hwnd = hwnd,
            Request = req,
            PremulBgra = bitmap,
            X = x,
            CurrentY = isTop ? anchorY - 14 : anchorY + 14, // subtle slide entry from edge
            TargetY = anchorY,
            Alpha = 0.01,
            RemainingSeconds = req.DurationSeconds
        };

        _toasts.Add(toast);
        RecomputeTargetPositions();
        UpdateLayeredVisual(toast);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        if (req.PlaySound)
            PlaySoundW("Notification.Default", nint.Zero, SND_ALIAS | SND_ASYNC | SND_NODEFAULT);

        EnsureAnimTimer();
    }

    private void RecomputeTargetPositions()
    {
        RECT workArea = GetWorkArea(_activeMonitorIndex);
        int x = ComputeToastX(workArea, _activePosition);
        bool isTop = IsTopPosition(_activePosition);

        if (isTop)
        {
            // Newest toast at the top, older toasts stacked downwards
            int cursorY = workArea.Top + ScreenMargin;
            for (int i = _toasts.Count - 1; i >= 0; i--)
            {
                ActiveToast t = _toasts[i];
                if (t.IsFadingOut)
                    continue;

                t.X = x;
                t.TargetY = cursorY;
                cursorY += ToastHeight + StackGap;
            }
        }
        else
        {
            // Newest toast at the bottom, older toasts stacked upwards
            int cursorY = workArea.Bottom - ScreenMargin;
            for (int i = _toasts.Count - 1; i >= 0; i--)
            {
                ActiveToast t = _toasts[i];
                if (t.IsFadingOut)
                    continue;

                cursorY -= ToastHeight;
                t.X = x;
                t.TargetY = cursorY;
                cursorY -= StackGap;
            }
        }
    }

    private void TickAnimations()
    {
        if (_toasts.Count == 0)
        {
            StopAnimTimer();
            return;
        }

        const double dt = AnimIntervalMs / 1000.0;
        bool needRelayout = false;

        for (int i = _toasts.Count - 1; i >= 0; i--)
        {
            ActiveToast t = _toasts[i];
            bool dirty = false;

            if (t.IsFadingOut)
            {
                t.Alpha = Math.Max(0.0, t.Alpha - dt / 0.22);
                dirty = true;
                if (t.Alpha <= 0.001)
                {
                    DestroyWindow(t.Hwnd);
                    _toasts.RemoveAt(i);
                    needRelayout = true;
                    continue;
                }
            }
            else
            {
                if (t.Alpha < 1.0)
                {
                    t.Alpha = Math.Min(1.0, t.Alpha + dt / 0.16);
                    dirty = true;
                }

                if (!t.Request.Sticky && !t.IsHovered)
                {
                    t.RemainingSeconds -= dt;
                    if (t.RemainingSeconds <= 0.0)
                    {
                        t.IsFadingOut = true;
                        needRelayout = true;
                    }
                }
            }

            if (t.CurrentY != t.TargetY)
            {
                int diff = t.TargetY - t.CurrentY;
                int step = Math.Abs(diff) <= 2 ? diff : (int)Math.Round(diff * 0.35);
                if (step == 0) step = Math.Sign(diff);
                t.CurrentY += step;
                dirty = true;
            }

            if (dirty)
                UpdateLayeredVisual(t);
        }

        if (needRelayout)
            RecomputeTargetPositions();

        if (_toasts.Count == 0)
            StopAnimTimer();
    }

    private void UpdateLayeredVisual(ActiveToast toast)
    {
        nint screenDc = GetDC(nint.Zero);
        nint memDc = CreateCompatibleDC(screenDc);
        nint hBitmap = nint.Zero;
        nint oldBitmap = nint.Zero;
        try
        {
            var bmi = CreateTopDownBmi(ToastWidth, ToastHeight);
            hBitmap = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
            if (hBitmap == nint.Zero || bitsPtr == nint.Zero)
                return;

            Marshal.Copy(toast.PremulBgra, 0, bitsPtr, toast.PremulBgra.Length);
            oldBitmap = SelectObject(memDc, hBitmap);

            var ptDst = new POINT { x = toast.X, y = toast.CurrentY };
            var sz = new SIZE { cx = ToastWidth, cy = ToastHeight };
            var ptSrc = new POINT { x = 0, y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = (byte)Math.Clamp((int)Math.Round(toast.Alpha * toast.Request.Opacity * 255.0), 0, 255),
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(toast.Hwnd, screenDc, ref ptDst, ref sz, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != nint.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != nint.Zero) DeleteObject(hBitmap);
            if (memDc != nint.Zero) DeleteDC(memDc);
            if (screenDc != nint.Zero) ReleaseDC(nint.Zero, screenDc);
        }
    }

    private static bool IsTopPosition(NotificationPosition position) =>
        position is NotificationPosition.TopLeft or NotificationPosition.TopCenter or NotificationPosition.TopRight;

    private static int ComputeToastX(RECT workArea, NotificationPosition position) => position switch
    {
        NotificationPosition.BottomLeft or NotificationPosition.TopLeft =>
            workArea.Left + ScreenMargin,
        NotificationPosition.BottomCenter or NotificationPosition.TopCenter =>
            workArea.Left + (workArea.Right - workArea.Left - ToastWidth) / 2,
        _ =>
            workArea.Right - ToastWidth - ScreenMargin
    };

    // --- Software Compositing (Melvor 9-slice parchment + icon + alpha-safe text) ---

    private static byte[] RenderToastBitmap(OverlayRequest req)
    {
        // Working canvas in straight RGBA8 (converted to premultiplied BGRA at the end)
        byte[] canvas = new byte[ToastWidth * ToastHeight * 4];
        MelvorToastSkin? skin = req.Skin;

        const int pad = 4; // room for soft drop shadow
        int cardX = pad;
        int cardY = pad;
        int cardW = ToastWidth - pad * 2;
        int cardH = ToastHeight - pad * 2;

        // 1. Soft drop shadow
        FillRoundedRect(canvas, cardX + 2, cardY + 3, cardW, cardH, 6, 0, 0, 0, 95);

        // 2. Single clean Melvor sprite card (no outer double-border)
        int innerX = cardX;
        int innerY = cardY;
        int innerW = cardW;
        int innerH = cardH;

        if (req.DarkTheme)
        {
            if (skin?.OuterFrame != null)
                BlitNineSlice(canvas, ToastWidth, ToastHeight, skin.OuterFrame, cardX, cardY, cardW, cardH);
            else
                FillRoundedRect(canvas, cardX, cardY, cardW, cardH, 6, 42, 36, 31, 250);
        }
        else
        {
            if (skin?.ParchmentPanel != null)
                BlitNineSlice(canvas, ToastWidth, ToastHeight, skin.ParchmentPanel, cardX, cardY, cardW, cardH);
            else
                FillRoundedRect(canvas, cardX, cardY, cardW, cardH, 6, 226, 211, 177, 250);
        }

        // 3. Melvor skill/item icon (clean borderless icon on both Parchment and Dark)
        int badgeX = innerX + 11;
        const int badgeSize = 54;
        int badgeY = innerY + (innerH - badgeSize) / 2;

        if (req.Icon != null)
            BlitBgraBilinear(canvas, ToastWidth, ToastHeight, req.Icon, badgeX + 2, badgeY + 2, 50, 50);

        // 4. Red ribbon Close button (top-right, centered crisp glyph)
        if (skin?.CloseButton != null)
        {
            BlitNineSlice(canvas, ToastWidth, ToastHeight, skin.CloseButton, CloseBtnX, CloseBtnY, CloseBtnSize, CloseBtnSize);
        }
        else
        {
            FillRoundedRect(canvas, CloseBtnX, CloseBtnY, CloseBtnSize, CloseBtnSize, 3, 158, 46, 43, 240);
            StrokeRect(canvas, CloseBtnX, CloseBtnY, CloseBtnSize, CloseBtnSize, 1, 98, 26, 24, 255);
        }
        DrawCenteredSupersampledText(
            canvas, "×", CloseBtnX, CloseBtnY - 1, CloseBtnSize, CloseBtnSize,
            fontSizePx: 16, bold: true, r: 248, g: 240, b: 224);

        // 5. Crisp 2x supersampled typography, vertically centered inside the card
        int textX = badgeX + badgeSize + 12;
        int titleW = Math.Max(60, CloseBtnX - 8 - textX);
        int bodyW = Math.Max(60, innerX + innerW - 12 - textX);

        byte titleR = req.DarkTheme ? (byte)0xF4 : (skin?.TitleR ?? (byte)0x22);
        byte titleG = req.DarkTheme ? (byte)0xEB : (skin?.TitleG ?? (byte)0x16);
        byte titleB = req.DarkTheme ? (byte)0xDA : (skin?.TitleB ?? (byte)0x0C);

        byte bodyR = req.DarkTheme ? (byte)0xCF : (byte)0x3A;
        byte bodyG = req.DarkTheme ? (byte)0xC3 : (byte)0x2A;
        byte bodyB = req.DarkTheme ? (byte)0xB0 : (byte)0x1A;

        const int titleHeight = 22;
        const int titleBodyGap = 2;

        const int maxBodyH = 40;
        int measuredBodyH = MeasureTextHeight(req.Body, bodyW, fontSizePx: 14, bold: false);
        int bodyH = Math.Clamp(measuredBodyH, 18, maxBodyH);

        int totalTextH = titleHeight + titleBodyGap + bodyH;
        int textStartY = innerY + Math.Max(6, (innerH - totalTextH) / 2);

        DrawSupersampledText(
            canvas,
            req.Title,
            textX,
            textStartY,
            titleW,
            titleHeight,
            fontSizePx: 16,
            bold: true,
            r: titleR, g: titleG, b: titleB,
            singleLine: true);

        DrawSupersampledText(
            canvas,
            req.Body,
            textX,
            textStartY + titleHeight + titleBodyGap,
            bodyW,
            bodyH,
            fontSizePx: 14,
            bold: false,
            r: bodyR, g: bodyG, b: bodyB,
            singleLine: false);

        // Convert straight RGBA -> premultiplied BGRA for UpdateLayeredWindow
        byte[] premulBgra = new byte[canvas.Length];
        for (int i = 0; i < canvas.Length; i += 4)
        {
            byte r = canvas[i];
            byte g = canvas[i + 1];
            byte b = canvas[i + 2];
            byte a = canvas[i + 3];
            premulBgra[i] = (byte)((b * a + 127) / 255);
            premulBgra[i + 1] = (byte)((g * a + 127) / 255);
            premulBgra[i + 2] = (byte)((r * a + 127) / 255);
            premulBgra[i + 3] = a;
        }
        return premulBgra;
    }

    private static int MeasureTextHeight(string text, int width, int fontSizePx, bool bold)
    {
        if (string.IsNullOrWhiteSpace(text) || width <= 0)
            return fontSizePx + 4;

        nint screenDc = GetDC(nint.Zero);
        nint memDc = CreateCompatibleDC(screenDc);
        nint hFont = nint.Zero;
        nint oldFont = nint.Zero;
        try
        {
            hFont = CreateFontW(
                -fontSizePx * 2, 0, 0, 0,
                bold ? 700 : 400,
                0, 0, 0, 1, 0, 0,
                ANTIALIASED_QUALITY, 0, "Segoe UI");
            oldFont = SelectObject(memDc, hFont);

            var rect = new RECT { Left = 0, Top = 0, Right = width * 2, Bottom = 0 };
            DrawTextW(memDc, text, text.Length, ref rect, DT_LEFT | DT_NOPREFIX | DT_WORDBREAK | DT_CALCRECT);
            return (rect.Bottom + 1) / 2;
        }
        finally
        {
            if (oldFont != nint.Zero) SelectObject(memDc, oldFont);
            if (hFont != nint.Zero) DeleteObject(hFont);
            if (memDc != nint.Zero) DeleteDC(memDc);
            if (screenDc != nint.Zero) ReleaseDC(nint.Zero, screenDc);
        }
    }

    private static void DrawCenteredSupersampledText(
        byte[] canvas,
        string text,
        int x,
        int y,
        int width,
        int height,
        int fontSizePx,
        bool bold,
        byte r,
        byte g,
        byte b)
    {
        DrawSupersampledTextCore(
            canvas, text, x, y, width, height, fontSizePx, bold, r, g, b,
            DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
    }

    private static void DrawSupersampledText(
        byte[] canvas,
        string text,
        int x,
        int y,
        int width,
        int height,
        int fontSizePx,
        bool bold,
        byte r,
        byte g,
        byte b,
        bool singleLine)
    {
        uint flags = DT_LEFT | DT_NOPREFIX | DT_END_ELLIPSIS | (singleLine ? DT_SINGLELINE : DT_WORDBREAK);
        DrawSupersampledTextCore(canvas, text, x, y, width, height, fontSizePx, bold, r, g, b, flags);
    }

    /// <summary>
    /// Renders white text on a black 2x supersampled DIB and downsamples 2x2 blocks to produce
    /// crisp, smooth anti-aliased glyph coverage with exact per-pixel alpha.
    /// </summary>
    private static void DrawSupersampledTextCore(
        byte[] canvas,
        string text,
        int x,
        int y,
        int width,
        int height,
        int fontSizePx,
        bool bold,
        byte r,
        byte g,
        byte b,
        uint drawFlags)
    {
        if (string.IsNullOrWhiteSpace(text) || width <= 0 || height <= 0)
            return;

        int sw = width * 2;
        int sh = height * 2;

        nint screenDc = GetDC(nint.Zero);
        nint memDc = CreateCompatibleDC(screenDc);
        nint hBitmap = nint.Zero;
        nint oldBitmap = nint.Zero;
        nint hFont = nint.Zero;
        nint oldFont = nint.Zero;
        try
        {
            var bmi = CreateTopDownBmi(sw, sh);
            hBitmap = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
            if (hBitmap == nint.Zero || bitsPtr == nint.Zero)
                return;

            oldBitmap = SelectObject(memDc, hBitmap);
            hFont = CreateFontW(
                -fontSizePx * 2, 0, 0, 0,
                bold ? 700 : 400,
                0, 0, 0, 1, 0, 0,
                ANTIALIASED_QUALITY, 0, "Segoe UI");
            oldFont = SelectObject(memDc, hFont);

            SetBkMode(memDc, TRANSPARENT);
            SetTextColor(memDc, 0x00FFFFFF);

            var rect = new RECT { Left = 0, Top = 0, Right = sw, Bottom = sh };
            DrawTextW(memDc, text, text.Length, ref rect, drawFlags);

            byte[] mask = new byte[sw * sh * 4];
            Marshal.Copy(bitsPtr, mask, 0, mask.Length);

            int stride = sw * 4;
            for (int py = 0; py < height; py++)
            {
                int dy = y + py;
                if ((uint)dy >= ToastHeight)
                    continue;

                int row0 = (py * 2) * stride;
                int row1 = (py * 2 + 1) * stride;
                int dstRow = dy * ToastWidth * 4;

                for (int px = 0; px < width; px++)
                {
                    int dx = x + px;
                    if ((uint)dx >= ToastWidth)
                        continue;

                    int sx0 = px * 8;
                    int sx1 = sx0 + 4;
                    int sum = mask[row0 + sx0] + mask[row0 + sx1] + mask[row1 + sx0] + mask[row1 + sx1];
                    if (sum == 0)
                        continue;

                    byte cov = (byte)((sum + 2) >> 2);
                    BlendPixel(canvas, dstRow + dx * 4, r, g, b, cov);
                }
            }
        }
        finally
        {
            if (oldFont != nint.Zero) SelectObject(memDc, oldFont);
            if (hFont != nint.Zero) DeleteObject(hFont);
            if (oldBitmap != nint.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != nint.Zero) DeleteObject(hBitmap);
            if (memDc != nint.Zero) DeleteDC(memDc);
            if (screenDc != nint.Zero) ReleaseDC(nint.Zero, screenDc);
        }
    }

    private static void BlitNineSlice(
        byte[] dst, int dstW, int dstH, NineSliceSprite src, int x, int y, int w, int h)
    {
        int ml = Math.Min(src.MarginLeft, Math.Min(w / 2, src.Width / 2));
        int mr = Math.Min(src.MarginRight, Math.Min(w / 2, src.Width / 2));
        int mt = Math.Min(src.MarginTop, Math.Min(h / 2, src.Height / 2));
        int mb = Math.Min(src.MarginBottom, Math.Min(h / 2, src.Height / 2));

        int srcMidW = Math.Max(1, src.Width - ml - mr);
        int srcMidH = Math.Max(1, src.Height - mt - mb);
        int dstMidW = Math.Max(1, w - ml - mr);
        int dstMidH = Math.Max(1, h - mt - mb);

        for (int py = 0; py < h; py++)
        {
            int dy = y + py;
            if ((uint)dy >= (uint)dstH)
                continue;

            int sy;
            if (py < mt) sy = py;
            else if (py >= h - mb) sy = src.Height - (h - py);
            else sy = mt + (int)((long)(py - mt) * srcMidH / dstMidH);
            sy = Math.Clamp(sy, 0, src.Height - 1);

            int dstRow = dy * dstW * 4;
            int srcRow = sy * src.Width * 4;

            for (int px = 0; px < w; px++)
            {
                int dx = x + px;
                if ((uint)dx >= (uint)dstW)
                    continue;

                int sx;
                if (px < ml) sx = px;
                else if (px >= w - mr) sx = src.Width - (w - px);
                else sx = ml + (int)((long)(px - ml) * srcMidW / dstMidW);
                sx = Math.Clamp(sx, 0, src.Width - 1);

                int si = srcRow + sx * 4;
                byte sr = (byte)Math.Clamp((int)(src.RgbaPixels[si] * src.ModR), 0, 255);
                byte sg = (byte)Math.Clamp((int)(src.RgbaPixels[si + 1] * src.ModG), 0, 255);
                byte sb = (byte)Math.Clamp((int)(src.RgbaPixels[si + 2] * src.ModB), 0, 255);
                byte sa = (byte)Math.Clamp((int)(src.RgbaPixels[si + 3] * src.ModA), 0, 255);
                if (sa == 0)
                    continue;

                BlendPixel(dst, dstRow + dx * 4, sr, sg, sb, sa);
            }
        }
    }

    private static void BlitBgraBilinear(
        byte[] dst, int dstW, int dstH, IconBitmapData icon, int x, int y, int w, int h)
    {
        int iw = icon.Width;
        int ih = icon.Height;
        byte[] src = icon.BgraPixels;

        for (int py = 0; py < h; py++)
        {
            int dy = y + py;
            if ((uint)dy >= (uint)dstH)
                continue;

            float fy = (py + 0.5f) * ih / h - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, ih - 1);
            int y1 = Math.Clamp(y0 + 1, 0, ih - 1);
            float wy = Math.Clamp(fy - y0, 0f, 1f);
            float wy0 = 1f - wy;

            int dstRow = dy * dstW * 4;
            int row0 = y0 * iw * 4;
            int row1 = y1 * iw * 4;

            for (int px = 0; px < w; px++)
            {
                int dx = x + px;
                if ((uint)dx >= (uint)dstW)
                    continue;

                float fx = (px + 0.5f) * iw / w - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, iw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, iw - 1);
                float wx = Math.Clamp(fx - x0, 0f, 1f);
                float wx0 = 1f - wx;

                int i00 = row0 + x0 * 4;
                int i10 = row0 + x1 * 4;
                int i01 = row1 + x0 * 4;
                int i11 = row1 + x1 * 4;

                float w00 = wx0 * wy0;
                float w10 = wx * wy0;
                float w01 = wx0 * wy;
                float w11 = wx * wy;

                float a = src[i00 + 3] * w00 + src[i10 + 3] * w10 + src[i01 + 3] * w01 + src[i11 + 3] * w11;
                if (a < 0.5f)
                    continue;

                // Premultiplied bilinear interpolation to avoid dark fringes on transparent edges
                float r = (src[i00 + 2] * src[i00 + 3] * w00 + src[i10 + 2] * src[i10 + 3] * w10 +
                           src[i01 + 2] * src[i01 + 3] * w01 + src[i11 + 2] * src[i11 + 3] * w11) / a;
                float g = (src[i00 + 1] * src[i00 + 3] * w00 + src[i10 + 1] * src[i10 + 3] * w10 +
                           src[i01 + 1] * src[i01 + 3] * w01 + src[i11 + 1] * src[i11 + 3] * w11) / a;
                float b = (src[i00 + 0] * src[i00 + 3] * w00 + src[i10 + 0] * src[i10 + 3] * w10 +
                           src[i01 + 0] * src[i01 + 3] * w01 + src[i11 + 0] * src[i11 + 3] * w11) / a;

                BlendPixel(
                    dst,
                    dstRow + dx * 4,
                    (byte)Math.Clamp((int)MathF.Round(r), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round(g), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round(b), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round(a), 0, 255));
            }
        }
    }

    private static void FillRect(byte[] canvas, int x, int y, int w, int h, byte r, byte g, byte b, byte a)
    {
        for (int py = y; py < y + h; py++)
        {
            if ((uint)py >= ToastHeight) continue;
            int row = py * ToastWidth * 4;
            for (int px = x; px < x + w; px++)
            {
                if ((uint)px >= ToastWidth) continue;
                BlendPixel(canvas, row + px * 4, r, g, b, a);
            }
        }
    }

    private static void FillRoundedRect(byte[] canvas, int x, int y, int w, int h, int radius, byte r, byte g, byte b, byte a)
    {
        int r2 = radius * radius;
        for (int py = 0; py < h; py++)
        {
            int dy = y + py;
            if ((uint)dy >= ToastHeight) continue;
            int row = dy * ToastWidth * 4;
            for (int px = 0; px < w; px++)
            {
                int dx = x + px;
                if ((uint)dx >= ToastWidth) continue;

                int cx = px < radius ? radius - px : (px >= w - radius ? px - (w - radius - 1) : 0);
                int cy = py < radius ? radius - py : (py >= h - radius ? py - (h - radius - 1) : 0);
                if (cx > 0 && cy > 0 && cx * cx + cy * cy > r2)
                    continue;

                BlendPixel(canvas, row + dx * 4, r, g, b, a);
            }
        }
    }

    private static void StrokeRect(byte[] canvas, int x, int y, int w, int h, int thickness, byte r, byte g, byte b, byte a)
    {
        FillRect(canvas, x, y, w, thickness, r, g, b, a);
        FillRect(canvas, x, y + h - thickness, w, thickness, r, g, b, a);
        FillRect(canvas, x, y + thickness, thickness, h - thickness * 2, r, g, b, a);
        FillRect(canvas, x + w - thickness, y + thickness, thickness, h - thickness * 2, r, g, b, a);
    }

    private static void BlendPixel(byte[] canvas, int idx, byte sr, byte sg, byte sb, byte sa)
    {
        if (sa == 255)
        {
            canvas[idx] = sr;
            canvas[idx + 1] = sg;
            canvas[idx + 2] = sb;
            canvas[idx + 3] = 255;
            return;
        }

        byte da = canvas[idx + 3];
        if (da == 0)
        {
            canvas[idx] = sr;
            canvas[idx + 1] = sg;
            canvas[idx + 2] = sb;
            canvas[idx + 3] = sa;
            return;
        }

        int invSa = 255 - sa;
        int outA = sa + (da * invSa + 127) / 255;
        if (outA == 0)
            return;

        int numR = sr * sa * 255 + canvas[idx] * da * invSa;
        int numG = sg * sa * 255 + canvas[idx + 1] * da * invSa;
        int numB = sb * sa * 255 + canvas[idx + 2] * da * invSa;
        int den = outA * 255;

        canvas[idx] = (byte)Math.Clamp(numR / den, 0, 255);
        canvas[idx + 1] = (byte)Math.Clamp(numG / den, 0, 255);
        canvas[idx + 2] = (byte)Math.Clamp(numB / den, 0, 255);
        canvas[idx + 3] = (byte)Math.Clamp(outA, 0, 255);
    }

    private ActiveToast? FindToast(nint hwnd)
    {
        foreach (ActiveToast t in _toasts)
        {
            if (t.Hwnd == hwnd)
                return t;
        }
        return null;
    }

    private void EnsureAnimTimer()
    {
        if (!_animTimerRunning && _ctrlHwnd != nint.Zero)
        {
            SetTimer(_ctrlHwnd, TIMER_ANIM, AnimIntervalMs, nint.Zero);
            _animTimerRunning = true;
        }
    }

    private void StopAnimTimer()
    {
        if (_animTimerRunning && _ctrlHwnd != nint.Zero)
        {
            KillTimer(_ctrlHwnd, TIMER_ANIM);
            _animTimerRunning = false;
        }
    }

    private void Cleanup()
    {
        StopAnimTimer();
        foreach (ActiveToast t in _toasts)
        {
            if (t.Hwnd != nint.Zero)
                DestroyWindow(t.Hwnd);
        }
        _toasts.Clear();

        if (!string.IsNullOrEmpty(_toastClassName))
            UnregisterClassW(_toastClassName, _hInstance);
        if (!string.IsNullOrEmpty(_ctrlClassName))
            UnregisterClassW(_ctrlClassName, _hInstance);

        _ctrlHwnd = nint.Zero;
    }

    private static List<(RECT Monitor, RECT Work, bool Primary)> EnumerateMonitorRects()
    {
        var list = new List<(RECT Monitor, RECT Work, bool Primary)>();
        EnumDisplayMonitors(nint.Zero, nint.Zero, (nint hMon, nint _, ref RECT _, nint _) =>
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref mi))
                list.Add((mi.rcMonitor, mi.rcWork, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0));
            return true;
        }, nint.Zero);

        list.Sort((a, b) =>
        {
            int cmpX = a.Monitor.Left.CompareTo(b.Monitor.Left);
            return cmpX != 0 ? cmpX : a.Monitor.Top.CompareTo(b.Monitor.Top);
        });
        return list;
    }

    private static RECT GetWorkArea(int monitorIndex)
    {
        if (monitorIndex >= 0)
        {
            List<(RECT Monitor, RECT Work, bool Primary)> monitors = EnumerateMonitorRects();
            if (monitorIndex < monitors.Count)
                return monitors[monitorIndex].Work;
        }

        RECT rect = default;
        if (SystemParametersInfoW(SPI_GETWORKAREA, 0, ref rect, 0))
            return rect;

        return new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
    }

    private static BITMAPINFO CreateTopDownBmi(int width, int height) => new()
    {
        bmiHeader = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI_RGB
        }
    };

    // --- Win32 P/Invoke ---

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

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
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public nint hwndTrack;
        public uint dwHoverTime;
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
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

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
    private static extern nint LoadCursorW(nint hInstance, nint lpCursorName);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize,
        nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(nint hdc, string lpchText, int cchText, ref RECT lprc, uint format);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(
        nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision,
        uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(nint hdc, uint color);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundW(string pszSound, nint hmod, uint fdwSound);
}
