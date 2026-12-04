using Godot;
using MelvorModLoader;

namespace OSNotifications;

/// <summary>
/// Godot 4 settings panel for OS Notifications, accessible via the MelvorModLoader Mods menu (F1).
/// </summary>
public sealed class SettingsWindow
{
    private readonly ModContext _ctx;
    private readonly ModWindow _modWindow;
    private readonly NotificationSettings _settings;
    private readonly string _settingsPath;
    private readonly Action _onTestNotification;

    private CanvasLayer? _layer;
    private Button? _closeButton;
    private Label? _statusLabel;

    public SettingsWindow(
        ModContext ctx,
        ModWindow modWindow,
        NotificationSettings settings,
        string settingsPath,
        Action onTestNotification)
    {
        _ctx = ctx;
        _modWindow = modWindow;
        _settings = settings;
        _settingsPath = settingsPath;
        _onTestNotification = onTestNotification;

        _modWindow.Changed += UpdateCloseLabel;
    }

    public void Toggle()
    {
        if (_layer == null)
            BuildPanel();

        _layer!.Visible = !_layer.Visible;
        if (_layer.Visible)
        {
            UpdateCloseLabel();
            SetStatus(string.Empty);
        }
    }

    private void UpdateCloseLabel()
    {
        if (_closeButton == null)
            return;

        _closeButton.Text = string.IsNullOrEmpty(_modWindow.KeyLabel)
            ? "Close"
            : $"Close ({_modWindow.KeyLabel})";
    }

    private void SaveSettings()
    {
        _settings.Save(_settingsPath, _ctx.Log);
        SetStatus("Saved.");
    }

    private void SetStatus(string text)
    {
        if (_statusLabel != null)
            _statusLabel.Text = text;
    }

    private void BuildPanel()
    {
        _layer = new CanvasLayer { Layer = 100, Visible = false };

        var backdrop = new ColorRect
        {
            Color = new Color(0f, 0f, 0f, 0.45f),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        backdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(backdrop);

        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(center);

        var panel = new PanelContainer
        {
            CustomMinimumSize = new Vector2(540, 560)
        };
        var box = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.09f, 0.12f, 0.98f),
            BorderColor = new Color(0.88f, 0.72f, 0.32f, 0.9f)
        };
        box.SetBorderWidthAll(1);
        box.SetCornerRadiusAll(8);
        box.SetContentMarginAll(18);
        panel.AddThemeStyleboxOverride("panel", box);
        center.AddChild(panel);

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 10);
        panel.AddChild(root);

        // Header
        var header = new HBoxContainer();
        var title = new Label
        {
            Text = "OS Notifications (Windows 10 / 11)",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        title.AddThemeFontSizeOverride("font_size", 18);
        title.AddThemeColorOverride("font_color", new Color(0.95f, 0.82f, 0.42f));
        header.AddChild(title);

        _closeButton = CreateStyledButton("Close", () => _layer.Visible = false);
        header.AddChild(_closeButton);
        root.AddChild(header);
        root.AddChild(new HSeparator());

        // Scrollable content
        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
        };
        root.AddChild(scroll);

        var body = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        body.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(body);

        // --- General ---
        AddSectionHeader(body, "General");
        AddToggle(body, "Enable OS Notifications", _settings.Enabled, v => _settings.Enabled = v);
        AddToggle(body, "Only notify when Melvor Idle 2 is not focused", _settings.OnlyWhenUnfocused, v => _settings.OnlyWhenUnfocused = v);
        AddToggle(body, "Play Windows notification sound", _settings.PlaySound, v => _settings.PlaySound = v);
        AddToggle(body, "Flash taskbar icon when unfocused", _settings.FlashTaskbar, v => _settings.FlashTaskbar = v);
        AddToggle(body, "Show Melvor skill & item icons in toasts", _settings.ShowIcons, v => _settings.ShowIcons = v);
        AddToggle(body, "Include character name in notification title", _settings.IncludeCharacterName, v => _settings.IncludeCharacterName = v);

        body.AddChild(new HSeparator());

        // --- Rate Limiting ---
        AddSectionHeader(body, "Rate Limiting");
        AddNumberInput(body, "Global cooldown (seconds)", _settings.GlobalCooldownSeconds, 0, 300, 0.5, v => _settings.GlobalCooldownSeconds = v);
        AddNumberInput(body, "Per-category cooldown (seconds)", _settings.CategoryCooldownSeconds, 0, 300, 0.5, v => _settings.CategoryCooldownSeconds = v);
        AddToggle(body, "Bypass rate limit for critical alerts (Death, Idle, Level Up)", _settings.BypassRateLimitForCritical, v => _settings.BypassRateLimitForCritical = v);

        body.AddChild(new HSeparator());

        // --- High-Signal Alerts ---
        AddSectionHeader(body, "High-Signal Alerts");
        AddToggle(body, "Skill Level Up", _settings.NotifySkillLevelUp, v => _settings.NotifySkillLevelUp = v);
        AddToggle(body, "Announcements (Quest Completed, Mastery Rank Up, etc.)", _settings.NotifyAnnouncements, v => _settings.NotifyAnnouncements = v);
        AddToggle(body, "New Item Found", _settings.NotifyNewItemFound, v => _settings.NotifyNewItemFound = v);
        AddToggle(body, "Quest Step Completed", _settings.NotifyQuestStepCompleted, v => _settings.NotifyQuestStepCompleted = v);
        AddToggle(body, "Mastery Guild Task Completed", _settings.NotifyMasteryTaskCompleted, v => _settings.NotifyMasteryTaskCompleted = v);
        AddToggle(body, "Player Died in Combat", _settings.NotifyPlayerDied, v => _settings.NotifyPlayerDied = v);
        AddToggle(body, "Character Went Idle (All Active Actions Stopped)", _settings.NotifyActionStoppedIdle, v => _settings.NotifyActionStoppedIdle = v);

        body.AddChild(new HSeparator());

        // --- Optional / High-Frequency ---
        AddSectionHeader(body, "Optional / High-Frequency Alerts");
        AddToggle(body, "Quest Goal Completed", _settings.NotifyQuestGoalCompleted, v => _settings.NotifyQuestGoalCompleted = v);
        AddToggle(body, "Mastery Guild Task Progressed", _settings.NotifyMasteryTaskProgressed, v => _settings.NotifyMasteryTaskProgressed = v);
        AddToggle(body, "Item Gained (can be very frequent)", _settings.NotifyItemGained, v => _settings.NotifyItemGained = v);
        AddToggle(body, "Currency Gained (can be very frequent)", _settings.NotifyCurrencyGained, v => _settings.NotifyCurrencyGained = v);
        AddToggle(body, "Music Track Changed", _settings.NotifyMusicTrackChanged, v => _settings.NotifyMusicTrackChanged = v);

        // Footer
        root.AddChild(new HSeparator());
        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 12);

        var testBtn = CreateStyledButton("Send Test Notification", () =>
        {
            _onTestNotification();
            SetStatus("Test notification sent!");
        });
        footer.AddChild(testBtn);

        _statusLabel = new Label
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _statusLabel.AddThemeColorOverride("font_color", new Color(0.65f, 0.85f, 0.65f));
        footer.AddChild(_statusLabel);
        root.AddChild(footer);

        _ctx.Tree.Root.AddChild(_layer);
        UpdateCloseLabel();
    }

    private static void AddSectionHeader(VBoxContainer parent, string text)
    {
        var label = new Label { Text = text };
        label.AddThemeFontSizeOverride("font_size", 15);
        label.AddThemeColorOverride("font_color", new Color(0.90f, 0.78f, 0.45f));
        parent.AddChild(label);
    }

    private void AddToggle(VBoxContainer parent, string labelText, bool initialValue, Action<bool> setter)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);

        var label = new Label
        {
            Text = labelText,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.AddThemeColorOverride("font_color", new Color(0.90f, 0.91f, 0.94f));
        row.AddChild(label);

        var btn = new Button
        {
            ToggleMode = true,
            ButtonPressed = initialValue,
            CustomMinimumSize = new Vector2(64, 28),
            Text = initialValue ? "ON" : "OFF"
        };
        ApplyToggleStyle(btn, initialValue);
        btn.Toggled += pressed =>
        {
            btn.Text = pressed ? "ON" : "OFF";
            ApplyToggleStyle(btn, pressed);
            setter(pressed);
            SaveSettings();
        };

        row.AddChild(btn);
        parent.AddChild(row);
    }

    private void AddNumberInput(
        VBoxContainer parent,
        string labelText,
        double initialValue,
        double min,
        double max,
        double step,
        Action<double> setter)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);

        var label = new Label
        {
            Text = labelText,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.AddThemeColorOverride("font_color", new Color(0.90f, 0.91f, 0.94f));
        row.AddChild(label);

        var spin = new SpinBox
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            Value = initialValue,
            CustomMinimumSize = new Vector2(96, 28)
        };
        spin.ValueChanged += value =>
        {
            setter(value);
            SaveSettings();
        };

        row.AddChild(spin);
        parent.AddChild(row);
    }

    private static Button CreateStyledButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(0, 30)
        };
        var normal = new StyleBoxFlat
        {
            BgColor = new Color(0.18f, 0.20f, 0.26f),
            BorderColor = new Color(0.55f, 0.58f, 0.68f)
        };
        normal.SetBorderWidthAll(1);
        normal.SetCornerRadiusAll(4);
        normal.SetContentMarginAll(6);
        btn.AddThemeStyleboxOverride("normal", normal);

        var hover = (StyleBoxFlat)normal.Duplicate();
        hover.BgColor = new Color(0.25f, 0.28f, 0.36f);
        btn.AddThemeStyleboxOverride("hover", hover);

        btn.Pressed += onClick;
        return btn;
    }

    private static void ApplyToggleStyle(Button btn, bool on)
    {
        var style = new StyleBoxFlat
        {
            BgColor = on ? new Color(0.18f, 0.45f, 0.26f) : new Color(0.22f, 0.22f, 0.26f),
            BorderColor = on ? new Color(0.35f, 0.78f, 0.46f) : new Color(0.45f, 0.45f, 0.52f)
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(4);
        btn.AddThemeStyleboxOverride("normal", style);
        btn.AddThemeStyleboxOverride("pressed", style);
        btn.AddThemeStyleboxOverride("hover", style);
    }
}
