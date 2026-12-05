using System.Text.Json;
using System.Text.Json.Serialization;

namespace MI2Notifications;

public enum NotificationStyle
{
    MelvorOverlay,
    MelvorOverlayDark
}

public enum NotificationPosition
{
    BottomRight,
    BottomLeft,
    BottomCenter,
    TopRight,
    TopLeft,
    TopCenter
}

public enum NotificationCategory
{
    SkillLevelUp,
    Announcements,
    NewItemFound,
    QuestStepCompleted,
    QuestGoalCompleted,
    MasteryTaskCompleted,
    PlayerDied,
    ActionStoppedIdle,
    BankFull,
    LowBankSpace,
    LowFood,
    OutOfFood,
    OutOfRunesOrAmmo,
    ItemGained,
    CurrencyGained,
    MusicTrackChanged
}

public sealed class NotificationSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // General
    public bool Enabled { get; set; } = true;
    public NotificationStyle Style { get; set; } = NotificationStyle.MelvorOverlayDark;
    public NotificationPosition Position { get; set; } = NotificationPosition.BottomRight;
    public int MonitorIndex { get; set; } = -1; // -1 = Primary Monitor
    public bool OnlyWhenUnfocused { get; set; } = true;
    public bool PlaySound { get; set; } = true;
    public bool FlashTaskbar { get; set; } = true;
    public bool ShowIcons { get; set; } = true;
    public bool IncludeCharacterName { get; set; } = true;
    public double NotificationDurationSeconds { get; set; } = 5.0;
    public int OpacityPercent { get; set; } = 100;

    // Rate limiting
    public double GlobalCooldownSeconds { get; set; } = 2.0;
    public double CategoryCooldownSeconds { get; set; } = 6.0;
    public bool BypassRateLimitForCritical { get; set; } = true;

    // High-signal categories (on by default)
    public bool NotifySkillLevelUp { get; set; } = true;
    public bool NotifyAnnouncements { get; set; } = true;
    public bool NotifyNewItemFound { get; set; } = true;
    public bool NotifyQuestStepCompleted { get; set; } = true;
    public bool NotifyMasteryTaskCompleted { get; set; } = true;
    public bool NotifyPlayerDied { get; set; } = true;
    public bool NotifyActionStoppedIdle { get; set; } = true;

    // Bank & Combat Supply Alerts (on by default)
    public bool NotifyBankFull { get; set; } = true;
    public bool NotifyLowBankSpace { get; set; } = true;
    public bool NotifyLowFood { get; set; } = true;
    public int LowFoodThreshold { get; set; } = 10;
    public bool NotifyOutOfFood { get; set; } = true;
    public bool NotifyOutOfRunesOrAmmo { get; set; } = true;

    // Optional / high-frequency categories
    public bool NotifyQuestGoalCompleted { get; set; } = true;
    public bool NotifyItemGained { get; set; } = false;
    public bool NotifyCurrencyGained { get; set; } = false;
    public bool NotifyMusicTrackChanged { get; set; } = false;

    public bool IsCategoryEnabled(NotificationCategory category) => category switch
    {
        NotificationCategory.SkillLevelUp => NotifySkillLevelUp,
        NotificationCategory.Announcements => NotifyAnnouncements,
        NotificationCategory.NewItemFound => NotifyNewItemFound,
        NotificationCategory.QuestStepCompleted => NotifyQuestStepCompleted,
        NotificationCategory.QuestGoalCompleted => NotifyQuestGoalCompleted,
        NotificationCategory.MasteryTaskCompleted => NotifyMasteryTaskCompleted,
        NotificationCategory.PlayerDied => NotifyPlayerDied,
        NotificationCategory.ActionStoppedIdle => NotifyActionStoppedIdle,
        NotificationCategory.BankFull => NotifyBankFull,
        NotificationCategory.LowBankSpace => NotifyLowBankSpace,
        NotificationCategory.LowFood => NotifyLowFood,
        NotificationCategory.OutOfFood => NotifyOutOfFood,
        NotificationCategory.OutOfRunesOrAmmo => NotifyOutOfRunesOrAmmo,
        NotificationCategory.ItemGained => NotifyItemGained,
        NotificationCategory.CurrencyGained => NotifyCurrencyGained,
        NotificationCategory.MusicTrackChanged => NotifyMusicTrackChanged,
        _ => false
    };

    public bool IsCriticalCategory(NotificationCategory category) =>
        category is NotificationCategory.PlayerDied
            or NotificationCategory.ActionStoppedIdle
            or NotificationCategory.SkillLevelUp
            or NotificationCategory.BankFull
            or NotificationCategory.OutOfFood
            or NotificationCategory.OutOfRunesOrAmmo;

    public static NotificationSettings Load(string filePath, Action<string> log)
    {
        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath);
                var loaded = JsonSerializer.Deserialize<NotificationSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            log($"Failed to load settings from '{filePath}': {ex.Message}. Using defaults.");
        }

        return new NotificationSettings();
    }

    public bool Save(string filePath, Action<string> log)
    {
        try
        {
            Clamp();
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(filePath, json);
            return true;
        }
        catch (Exception ex)
        {
            log($"Failed to save settings to '{filePath}': {ex.Message}");
            return false;
        }
    }

    public void Clamp()
    {
        if (MonitorIndex < -1)
            MonitorIndex = -1;
        NotificationDurationSeconds = Math.Clamp(NotificationDurationSeconds, 1.0, 30.0);
        OpacityPercent = Math.Clamp(OpacityPercent, 20, 100);
        GlobalCooldownSeconds = Math.Clamp(GlobalCooldownSeconds, 0.0, 300.0);
        CategoryCooldownSeconds = Math.Clamp(CategoryCooldownSeconds, 0.0, 300.0);
        LowFoodThreshold = Math.Clamp(LowFoodThreshold, 1, 500);
    }

    public void ResetDefaults()
    {
        var defaults = new NotificationSettings();
        Enabled = defaults.Enabled;
        Style = defaults.Style;
        Position = defaults.Position;
        MonitorIndex = defaults.MonitorIndex;
        OnlyWhenUnfocused = defaults.OnlyWhenUnfocused;
        PlaySound = defaults.PlaySound;
        FlashTaskbar = defaults.FlashTaskbar;
        ShowIcons = defaults.ShowIcons;
        IncludeCharacterName = defaults.IncludeCharacterName;
        NotificationDurationSeconds = defaults.NotificationDurationSeconds;
        OpacityPercent = defaults.OpacityPercent;

        GlobalCooldownSeconds = defaults.GlobalCooldownSeconds;
        CategoryCooldownSeconds = defaults.CategoryCooldownSeconds;
        BypassRateLimitForCritical = defaults.BypassRateLimitForCritical;

        NotifySkillLevelUp = defaults.NotifySkillLevelUp;
        NotifyAnnouncements = defaults.NotifyAnnouncements;
        NotifyNewItemFound = defaults.NotifyNewItemFound;
        NotifyQuestStepCompleted = defaults.NotifyQuestStepCompleted;
        NotifyMasteryTaskCompleted = defaults.NotifyMasteryTaskCompleted;
        NotifyPlayerDied = defaults.NotifyPlayerDied;
        NotifyActionStoppedIdle = defaults.NotifyActionStoppedIdle;

        NotifyBankFull = defaults.NotifyBankFull;
        NotifyLowBankSpace = defaults.NotifyLowBankSpace;
        NotifyLowFood = defaults.NotifyLowFood;
        LowFoodThreshold = defaults.LowFoodThreshold;
        NotifyOutOfFood = defaults.NotifyOutOfFood;
        NotifyOutOfRunesOrAmmo = defaults.NotifyOutOfRunesOrAmmo;

        NotifyQuestGoalCompleted = defaults.NotifyQuestGoalCompleted;
        NotifyItemGained = defaults.NotifyItemGained;
        NotifyCurrencyGained = defaults.NotifyCurrencyGained;
        NotifyMusicTrackChanged = defaults.NotifyMusicTrackChanged;
    }
}
