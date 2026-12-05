using System.Text.Json;
using System.Text.Json.Serialization;

namespace OSNotifications;

public enum NotificationCategory
{
    SkillLevelUp,
    Announcements,
    NewItemFound,
    QuestStepCompleted,
    QuestGoalCompleted,
    MasteryTaskCompleted,
    MasteryTaskProgressed,
    PlayerDied,
    ActionStoppedIdle,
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
    public bool OnlyWhenUnfocused { get; set; } = true;
    public bool PlaySound { get; set; } = true;
    public bool FlashTaskbar { get; set; } = true;
    public bool ShowIcons { get; set; } = true;
    public bool IncludeCharacterName { get; set; } = true;

    // Rate limiting
    public double GlobalCooldownSeconds { get; set; } = 2.0;
    public double CategoryCooldownSeconds { get; set; } = 5.0;
    public bool BypassRateLimitForCritical { get; set; } = true;

    // High-signal categories (on by default)
    public bool NotifySkillLevelUp { get; set; } = true;
    public bool NotifyAnnouncements { get; set; } = true;
    public bool NotifyNewItemFound { get; set; } = true;
    public bool NotifyQuestStepCompleted { get; set; } = true;
    public bool NotifyMasteryTaskCompleted { get; set; } = true;
    public bool NotifyPlayerDied { get; set; } = true;
    public bool NotifyActionStoppedIdle { get; set; } = true;

    // Optional / high-frequency categories (off by default)
    public bool NotifyQuestGoalCompleted { get; set; } = false;
    public bool NotifyMasteryTaskProgressed { get; set; } = false;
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
        NotificationCategory.MasteryTaskProgressed => NotifyMasteryTaskProgressed,
        NotificationCategory.PlayerDied => NotifyPlayerDied,
        NotificationCategory.ActionStoppedIdle => NotifyActionStoppedIdle,
        NotificationCategory.ItemGained => NotifyItemGained,
        NotificationCategory.CurrencyGained => NotifyCurrencyGained,
        NotificationCategory.MusicTrackChanged => NotifyMusicTrackChanged,
        _ => false
    };

    public bool IsCriticalCategory(NotificationCategory category) =>
        category is NotificationCategory.PlayerDied
            or NotificationCategory.ActionStoppedIdle
            or NotificationCategory.SkillLevelUp;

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

    public void Save(string filePath, Action<string> log)
    {
        try
        {
            Clamp();
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(filePath, json);
        }
        catch (Exception ex)
        {
            log($"Failed to save settings to '{filePath}': {ex.Message}");
        }
    }

    public void Clamp()
    {
        GlobalCooldownSeconds = Math.Clamp(GlobalCooldownSeconds, 0.0, 300.0);
        CategoryCooldownSeconds = Math.Clamp(CategoryCooldownSeconds, 0.0, 300.0);
    }

    public void ResetDefaults()
    {
        var defaults = new NotificationSettings();
        Enabled = defaults.Enabled;
        OnlyWhenUnfocused = defaults.OnlyWhenUnfocused;
        PlaySound = defaults.PlaySound;
        FlashTaskbar = defaults.FlashTaskbar;
        ShowIcons = defaults.ShowIcons;
        IncludeCharacterName = defaults.IncludeCharacterName;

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

        NotifyQuestGoalCompleted = defaults.NotifyQuestGoalCompleted;
        NotifyMasteryTaskProgressed = defaults.NotifyMasteryTaskProgressed;
        NotifyItemGained = defaults.NotifyItemGained;
        NotifyCurrencyGained = defaults.NotifyCurrencyGained;
        NotifyMusicTrackChanged = defaults.NotifyMusicTrackChanged;
    }
}
