using Godot;
using MelvorModLoader;

namespace OSNotifications;

/// <summary>
/// Melvor Idle 2 mod that forwards in-game notifications and idle/combat alerts
/// to native Windows 10/11 OS notifications with game icons, focus filtering, and rate limiting.
/// </summary>
public sealed class OSNotificationsMod : IMod
{
    private const string ModVersion = "1.0.0";

    private ModContext _ctx = null!;
    private NotificationSettings _settings = null!;
    private Win32ToastBackend _nativeBackend = null!;
    private MelvorOverlayToastBackend _overlayBackend = null!;
    private NotificationBridge _bridge = null!;
    private SettingsWindow _settingsWindow = null!;
    private nint _gameWindowHandle;

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _gameWindowHandle = CaptureGameWindowHandle();

        string settingsPath = Path.Combine(ctx.Directory, "settings.json");
        _settings = NotificationSettings.Load(settingsPath, ctx.Log);

        _nativeBackend = new Win32ToastBackend(() => _gameWindowHandle, ctx.Log);
        _overlayBackend = new MelvorOverlayToastBackend(_nativeBackend.BringGameToForeground, ctx.Log);
        var iconExtractor = new IconExtractor();
        var skinExtractor = new MelvorUiSpriteExtractor(ctx.Log);
        _bridge = new NotificationBridge(_settings, _nativeBackend, _overlayBackend, iconExtractor, skinExtractor, ctx.Log);

        ModWindow modWindow = ctx.AddWindow("OS Notifications", ToggleSettings);
        _settingsWindow = new SettingsWindow(ctx, modWindow, _settings, settingsPath);

        ctx.Frame += OnFrame;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        ctx.Log($"OSNotifications v{ModVersion} loaded. Open 'OS Notifications' from the Mods menu (F1) to configure.");
    }

    private void OnFrame()
    {
        if (_gameWindowHandle == nint.Zero)
            _gameWindowHandle = CaptureGameWindowHandle();

        _bridge.OnFrame();
    }

    private void ToggleSettings()
    {
        _settingsWindow.Toggle();
    }

    private static nint CaptureGameWindowHandle()
    {
        try
        {
            long handle = DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle);
            return new nint(handle);
        }
        catch
        {
            return nint.Zero;
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        _bridge?.Dispose();
        _overlayBackend?.Dispose();
        _nativeBackend?.Dispose();
    }
}
