using Godot;
using MelvorModLoader;

namespace MI2Notifications;

/// <summary>
/// Melvor Idle 2 mod (MI2 Notifications) that displays in-game notifications and idle/combat alerts
/// as Melvor-styled Windows 10/11 desktop toast overlays with icons, focus filtering, and rate limiting.
/// </summary>
public sealed class MI2NotificationsMod : IMod
{
    private const string ModVersion = "1.0.0";

    private ModContext _ctx = null!;
    private NotificationSettings _settings = null!;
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

        _overlayBackend = new MelvorOverlayToastBackend(() => _gameWindowHandle, ctx.Log);
        var iconExtractor = new IconExtractor();
        var skinExtractor = new MelvorUiSpriteExtractor(ctx.Log);
        _bridge = new NotificationBridge(_settings, _overlayBackend, iconExtractor, skinExtractor, ctx.Log);

        ModWindow modWindow = ctx.AddWindow("MI2 Notifications", ToggleSettings);
        _settingsWindow = new SettingsWindow(ctx, modWindow, _settings, settingsPath);

        ctx.Frame += OnFrame;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        ctx.Log($"MI2 Notifications v{ModVersion} loaded. Open 'MI2 Notifications' from the Mods menu (F1) to configure.");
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
    }
}
