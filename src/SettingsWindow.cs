using Godot;
using MelvorModLoader;

namespace MI2Notifications;

/// <summary>
/// Draggable Melvor Idle 2-styled settings window for MI2 Notifications, matching ZenFishing's UI.
/// Uses MI2's warm charcoal-brown/parchment palette, compact CheckBox toggles, HSliders,
/// and native Melvor textured action/cancel buttons.
/// </summary>
public sealed class SettingsWindow
{
    private readonly ModContext _ctx;
    private readonly ModWindow _modWindow;
    private readonly NotificationSettings _settings;
    private readonly string _settingsPath;

    private readonly List<Action> _syncControls = new();

    private CanvasLayer? _layer;
    private PanelContainer? _panel;
    private Label? _titleLabel;
    private Button? _saveButton;
    private bool _isDragging;
    private Vector2 _dragOffset;

    public SettingsWindow(
        ModContext ctx,
        ModWindow modWindow,
        NotificationSettings settings,
        string settingsPath)
    {
        _ctx = ctx;
        _modWindow = modWindow;
        _settings = settings;
        _settingsPath = settingsPath;

        _modWindow.Changed += UpdateTitleLabel;
    }

    public void Toggle()
    {
        if (_panel != null && GodotObject.IsInstanceValid(_panel))
        {
            _panel.Visible = !_panel.Visible;
            if (_panel.Visible)
            {
                SyncControlsFromSettings();
                UpdateTitleLabel();
                MarkDirty();
            }
            return;
        }

        BuildPanel();
    }

    private void SyncControlsFromSettings()
    {
        foreach (Action sync in _syncControls)
        {
            sync();
        }
    }

    private void UpdateTitleLabel()
    {
        if (_titleLabel == null || !GodotObject.IsInstanceValid(_titleLabel))
            return;

        _titleLabel.Text = string.IsNullOrEmpty(_modWindow.KeyLabel)
            ? "MI2 Notifications"
            : $"MI2 Notifications ({_modWindow.KeyLabel})";
    }

    private void MarkDirty()
    {
        if (_saveButton != null && GodotObject.IsInstanceValid(_saveButton))
            _saveButton.Text = "Save Settings";
    }

    private void BuildPanel()
    {
        Window? root = _ctx.Tree.Root;
        if (root == null)
            return;

        _syncControls.Clear();

        _layer = new CanvasLayer { Layer = 100 };
        root.AddChild(_layer);

        _panel = new PanelContainer
        {
            CustomMinimumSize = new Vector2(400, 0),
            Position = new Vector2(110, 72)
        };

        // Melvor warm charcoal-brown card with bronze border
        var panelStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.14f, 0.12f, 0.10f, 0.97f),
            BorderColor = new Color(0.38f, 0.30f, 0.20f, 0.95f),
            ShadowColor = new Color(0f, 0f, 0f, 0.55f),
            ShadowSize = 10
        };
        panelStyle.SetBorderWidthAll(2);
        panelStyle.SetCornerRadiusAll(5);
        _panel.AddThemeStyleboxOverride("panel", panelStyle);
        _layer.AddChild(_panel);

        var outerVbox = new VBoxContainer();
        outerVbox.AddThemeConstantOverride("separation", 0);
        _panel.AddChild(outerVbox);

        // Draggable warm-wood header banner
        outerVbox.AddChild(BuildHeaderBanner());

        // Scrollable content area
        var scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(400, 520),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
        };
        outerVbox.AddChild(scroll);

        var contentMargin = new MarginContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        contentMargin.AddThemeConstantOverride("margin_left", 14);
        contentMargin.AddThemeConstantOverride("margin_right", 14);
        contentMargin.AddThemeConstantOverride("margin_top", 10);
        contentMargin.AddThemeConstantOverride("margin_bottom", 10);
        scroll.AddChild(contentMargin);

        var vbox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        vbox.AddThemeConstantOverride("separation", 6);
        contentMargin.AddChild(vbox);

        // Section 1: General
        vbox.AddChild(CreateSectionHeader("General"));
        vbox.AddChild(CreateToggleRow("Enable MI2 Notifications", () => _settings.Enabled, v => _settings.Enabled = v));
        vbox.AddChild(CreateStyleRow());
        vbox.AddChild(CreateMonitorRow());
        vbox.AddChild(CreatePositionRow());
        vbox.AddChild(CreateToggleRow("Only notify when unfocused", () => _settings.OnlyWhenUnfocused, v => _settings.OnlyWhenUnfocused = v));
        vbox.AddChild(CreateToggleRow("Play Windows notification sound", () => _settings.PlaySound, v => _settings.PlaySound = v));
        vbox.AddChild(CreateToggleRow("Flash taskbar icon when unfocused", () => _settings.FlashTaskbar, v => _settings.FlashTaskbar = v));
        vbox.AddChild(CreateToggleRow("Show Melvor icons in toasts", () => _settings.ShowIcons, v => _settings.ShowIcons = v));
        vbox.AddChild(CreateToggleRow("Include character name in title", () => _settings.IncludeCharacterName, v => _settings.IncludeCharacterName = v));
        vbox.AddChild(CreateSliderRow("Notification Duration (ignored for Idle)", "s", 1, 30, 0.5, () => _settings.NotificationDurationSeconds, v => _settings.NotificationDurationSeconds = v));
        vbox.AddChild(CreateSliderRow("Notification Opacity", "%", 20, 100, 5, () => _settings.OpacityPercent, v => _settings.OpacityPercent = (int)Math.Round(v)));

        // Section 2: Rate Limiting
        vbox.AddChild(new HSeparator());
        vbox.AddChild(CreateSectionHeader("Rate Limiting"));
        vbox.AddChild(CreateSliderRow("Global Cooldown", "s", 0, 60, 0.5, () => _settings.GlobalCooldownSeconds, v => _settings.GlobalCooldownSeconds = v));
        vbox.AddChild(CreateSliderRow("Per-Category Cooldown", "s", 0, 120, 1.0, () => _settings.CategoryCooldownSeconds, v => _settings.CategoryCooldownSeconds = v));
        vbox.AddChild(CreateToggleRow("Bypass cooldown for critical alerts", () => _settings.BypassRateLimitForCritical, v => _settings.BypassRateLimitForCritical = v));

        // Section 3: Bank & Combat Supplies
        vbox.AddChild(new HSeparator());
        vbox.AddChild(CreateSectionHeader("Bank & Combat Supplies"));
        vbox.AddChild(CreateToggleRow("Bank Full (100%)", () => _settings.NotifyBankFull, v => _settings.NotifyBankFull = v));
        vbox.AddChild(CreateToggleRow("Low Bank Space (99%+)", () => _settings.NotifyLowBankSpace, v => _settings.NotifyLowBankSpace = v));
        vbox.AddChild(CreateToggleRow("Low Food", () => _settings.NotifyLowFood, v => _settings.NotifyLowFood = v));
        vbox.AddChild(CreateSliderRow("Low Food Threshold", "", 1, 100, 1, () => _settings.LowFoodThreshold, v => _settings.LowFoodThreshold = (int)Math.Round(v)));
        vbox.AddChild(CreateToggleRow("Out of Food", () => _settings.NotifyOutOfFood, v => _settings.NotifyOutOfFood = v));
        vbox.AddChild(CreateToggleRow("Out of Runes or Ammo", () => _settings.NotifyOutOfRunesOrAmmo, v => _settings.NotifyOutOfRunesOrAmmo = v));

        // Section 4: High-Signal Alerts
        vbox.AddChild(new HSeparator());
        vbox.AddChild(CreateSectionHeader("High-Signal Alerts"));
        vbox.AddChild(CreateToggleRow("Skill Level Up", () => _settings.NotifySkillLevelUp, v => _settings.NotifySkillLevelUp = v));
        vbox.AddChild(CreateToggleRow("Announcements (Quests, Rank-Ups)", () => _settings.NotifyAnnouncements, v => _settings.NotifyAnnouncements = v));
        vbox.AddChild(CreateToggleRow("New Item Found", () => _settings.NotifyNewItemFound, v => _settings.NotifyNewItemFound = v));
        vbox.AddChild(CreateToggleRow("Quest Step Completed", () => _settings.NotifyQuestStepCompleted, v => _settings.NotifyQuestStepCompleted = v));
        vbox.AddChild(CreateToggleRow("Mastery Guild Task Completed", () => _settings.NotifyMasteryTaskCompleted, v => _settings.NotifyMasteryTaskCompleted = v));
        vbox.AddChild(CreateToggleRow("Player Died in Combat", () => _settings.NotifyPlayerDied, v => _settings.NotifyPlayerDied = v));
        vbox.AddChild(CreateToggleRow("Character Went Idle", () => _settings.NotifyActionStoppedIdle, v => _settings.NotifyActionStoppedIdle = v));

        // Section 5: Optional / High-Frequency Alerts
        vbox.AddChild(new HSeparator());
        vbox.AddChild(CreateSectionHeader("Optional / High-Frequency"));
        vbox.AddChild(CreateToggleRow("Quest Goal Completed", () => _settings.NotifyQuestGoalCompleted, v => _settings.NotifyQuestGoalCompleted = v));
        vbox.AddChild(CreateToggleRow("Item Gained (frequent)", () => _settings.NotifyItemGained, v => _settings.NotifyItemGained = v));
        vbox.AddChild(CreateToggleRow("Currency Gained (frequent)", () => _settings.NotifyCurrencyGained, v => _settings.NotifyCurrencyGained = v));
        vbox.AddChild(CreateToggleRow("Music Track Changed", () => _settings.NotifyMusicTrackChanged, v => _settings.NotifyMusicTrackChanged = v));

        // Footer action buttons (native MI2 textured button styles)
        var footerMargin = new MarginContainer();
        footerMargin.AddThemeConstantOverride("margin_left", 14);
        footerMargin.AddThemeConstantOverride("margin_right", 14);
        footerMargin.AddThemeConstantOverride("margin_top", 8);
        footerMargin.AddThemeConstantOverride("margin_bottom", 12);
        outerVbox.AddChild(footerMargin);

        var footerRow = new HBoxContainer();
        footerRow.AddThemeConstantOverride("separation", 10);
        footerMargin.AddChild(footerRow);

        _saveButton = new Button
        {
            Text = "Save Settings",
            ThemeTypeVariation = "TexturedActionButtonGreen8x",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 34)
        };
        _saveButton.Pressed += () =>
        {
            _saveButton.Text = _settings.Save(_settingsPath, _ctx.Log) ? "Saved!" : "Save Failed";
        };
        footerRow.AddChild(_saveButton);

        var resetBtn = new Button
        {
            Text = "Reset",
            ThemeTypeVariation = "TexturedButtonCancel8x",
            CustomMinimumSize = new Vector2(88, 34)
        };
        resetBtn.Pressed += () =>
        {
            _settings.ResetDefaults();
            SyncControlsFromSettings();
            MarkDirty();
        };
        footerRow.AddChild(resetBtn);

        UpdateTitleLabel();
    }

    private PanelContainer BuildHeaderBanner()
    {
        var headerBar = new PanelContainer
        {
            MouseDefaultCursorShape = Control.CursorShape.Move
        };
        var headerStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.24f, 0.19f, 0.14f, 0.98f),
            BorderColor = new Color(0.38f, 0.30f, 0.20f, 0.95f),
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4
        };
        headerStyle.SetContentMarginAll(10);
        headerBar.AddThemeStyleboxOverride("panel", headerStyle);

        headerBar.GuiInput += ev =>
        {
            if (_panel == null || !GodotObject.IsInstanceValid(_panel))
                return;

            if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
            {
                _isDragging = mb.Pressed;
                _dragOffset = mb.GlobalPosition - _panel.Position;
            }
            else if (ev is InputEventMouseMotion mm && _isDragging)
            {
                _panel.Position = mm.GlobalPosition - _dragOffset;
            }
        };

        var headerRow = new HBoxContainer();
        headerBar.AddChild(headerRow);

        _titleLabel = new Label
        {
            Text = "MI2 Notifications",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        _titleLabel.AddThemeColorOverride("font_color", new Color(0.95f, 0.90f, 0.78f));
        headerRow.AddChild(_titleLabel);

        var closeBtn = new Button
        {
            Text = "X",
            ThemeTypeVariation = "TexturedButtonCancel8x",
            CustomMinimumSize = new Vector2(30, 26)
        };
        closeBtn.Pressed += () =>
        {
            if (_panel != null && GodotObject.IsInstanceValid(_panel))
                _panel.Visible = false;
        };
        headerRow.AddChild(closeBtn);

        return headerBar;
    }

    private static Label CreateSectionHeader(string title)
    {
        var label = new Label { Text = title.ToUpperInvariant() };
        label.AddThemeColorOverride("font_color", new Color(0.86f, 0.74f, 0.48f));
        return label;
    }

    private HBoxContainer CreateStyleRow()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        row.AddChild(new Label
        {
            Text = "Notification Style",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        });

        var picker = new OptionButton
        {
            CustomMinimumSize = new Vector2(156, 26)
        };
        picker.AddItem("Parchment", (int)NotificationStyle.MelvorOverlay);
        picker.AddItem("Dark", (int)NotificationStyle.MelvorOverlayDark);
        picker.Selected = (int)_settings.Style;
        picker.ItemSelected += idx =>
        {
            _settings.Style = (NotificationStyle)idx;
            MarkDirty();
        };
        _syncControls.Add(() =>
        {
            if (GodotObject.IsInstanceValid(picker))
                picker.Selected = (int)_settings.Style;
        });

        row.AddChild(picker);
        return row;
    }

    private HBoxContainer CreateMonitorRow()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        row.AddChild(new Label
        {
            Text = "Display Monitor",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        });

        var picker = new OptionButton
        {
            CustomMinimumSize = new Vector2(180, 26)
        };

        void PopulateMonitors()
        {
            picker.Clear();
            picker.AddItem("Primary Monitor", 0);
            picker.SetItemMetadata(0, -1);

            List<DisplayMonitorInfo> monitors = MelvorOverlayToastBackend.GetMonitors();
            int selectedIdx = 0;
            for (int i = 0; i < monitors.Count; i++)
            {
                DisplayMonitorInfo mon = monitors[i];
                int itemIdx = i + 1;
                picker.AddItem(mon.Label, itemIdx);
                picker.SetItemMetadata(itemIdx, mon.Index);
                if (_settings.MonitorIndex == mon.Index)
                    selectedIdx = itemIdx;
            }

            picker.Selected = selectedIdx;
        }

        PopulateMonitors();
        picker.ItemSelected += idx =>
        {
            _settings.MonitorIndex = picker.GetItemMetadata((int)idx).AsInt32();
            MarkDirty();
        };
        _syncControls.Add(() =>
        {
            if (GodotObject.IsInstanceValid(picker))
                PopulateMonitors();
        });

        row.AddChild(picker);
        return row;
    }

    private HBoxContainer CreatePositionRow()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        row.AddChild(new Label
        {
            Text = "Notification Position",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        });

        var picker = new OptionButton
        {
            CustomMinimumSize = new Vector2(156, 26)
        };
        picker.AddItem("Bottom Right", (int)NotificationPosition.BottomRight);
        picker.AddItem("Bottom Left", (int)NotificationPosition.BottomLeft);
        picker.AddItem("Bottom Center", (int)NotificationPosition.BottomCenter);
        picker.AddItem("Top Right", (int)NotificationPosition.TopRight);
        picker.AddItem("Top Left", (int)NotificationPosition.TopLeft);
        picker.AddItem("Top Center", (int)NotificationPosition.TopCenter);
        picker.Selected = (int)_settings.Position;
        picker.ItemSelected += idx =>
        {
            _settings.Position = (NotificationPosition)idx;
            MarkDirty();
        };
        _syncControls.Add(() =>
        {
            if (GodotObject.IsInstanceValid(picker))
                picker.Selected = (int)_settings.Position;
        });

        row.AddChild(picker);
        return row;
    }

    private CheckBox CreateToggleRow(string labelText, Func<bool> getter, Action<bool> setter)
    {
        var toggle = new CheckBox
        {
            Text = labelText,
            ButtonPressed = getter(),
            CustomMinimumSize = new Vector2(0, 24)
        };
        toggle.Toggled += pressed =>
        {
            setter(pressed);
            MarkDirty();
        };
        _syncControls.Add(() =>
        {
            if (GodotObject.IsInstanceValid(toggle))
                toggle.SetPressedNoSignal(getter());
        });
        return toggle;
    }

    private VBoxContainer CreateSliderRow(
        string labelText,
        string unit,
        double min,
        double max,
        double step,
        Func<double> getter,
        Action<double> setter)
    {
        double initial = getter();
        var row = new VBoxContainer();
        row.AddThemeConstantOverride("separation", 1);

        var labelRow = new HBoxContainer();
        var nameLabel = new Label
        {
            Text = labelText,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        var valueLabel = new Label
        {
            Text = $"{initial:0.#}{unit}",
            HorizontalAlignment = HorizontalAlignment.Right
        };
        valueLabel.AddThemeColorOverride("font_color", new Color(0.90f, 0.84f, 0.68f));
        labelRow.AddChild(nameLabel);
        labelRow.AddChild(valueLabel);

        var slider = new HSlider
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            Value = initial,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 18)
        };
        slider.ValueChanged += val =>
        {
            valueLabel.Text = $"{val:0.#}{unit}";
            setter(val);
            MarkDirty();
        };
        _syncControls.Add(() =>
        {
            if (GodotObject.IsInstanceValid(slider) && GodotObject.IsInstanceValid(valueLabel))
            {
                double current = getter();
                slider.SetValueNoSignal(current);
                valueLabel.Text = $"{current:0.#}{unit}";
            }
        });

        row.AddChild(labelRow);
        row.AddChild(slider);
        return row;
    }
}
