using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Characters;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Combat;
using GamesByMalcs.Melvor2.Entities.Quests;
using GamesByMalcs.Melvor2.GameMenus;
using GamesByMalcs.Melvor2.Notifications;
using Godot;
using MelvorModLoader;

namespace OSNotifications;

/// <summary>
/// Hooks Melvor Idle 2's NotificationRequestor, CombatEntity (player death), and ActiveActionManager
/// (idle detection), applies focus &amp; rate-limit rules on the main thread, and dispatches to Win32.
/// </summary>
public sealed partial class NotificationBridge : IDisposable
{
    private sealed record PendingNotification(
        NotificationCategory Category,
        string Title,
        string Body,
        Texture2D? IconTexture,
        bool IgnoreFocusCheck = false,
        bool IgnoreRateLimit = false);

    private const double IdleConfirmDelaySeconds = 1.5;

    private readonly NotificationSettings _settings;
    private readonly Win32ToastBackend _backend;
    private readonly IconExtractor _iconExtractor;
    private readonly Action<string> _log;

    private readonly ConcurrentQueue<PendingNotification> _pending = new();
    private readonly Dictionary<NotificationCategory, DateTime> _lastCategorySentUtc = new();
    private DateTime _lastGlobalSentUtc = DateTime.MinValue;

    private Game? _boundGame;
    private GameView? _boundGameView;
    private NotificationRequestor? _boundRequestor;
    private PlayerComponent? _boundPlayer;
    private CombatEntity? _boundCombat;
    private ActiveActionManager? _boundActionManager;

    private DateTime? _pendingIdleCheckUtc;
    private string? _lastStoppedActionName;
    private Texture2D? _lastStoppedActionIcon;
    private int _rebindCheckFrames;

    [GeneratedRegex(@"\[/?[a-zA-Z0-9_=,#\s\.-]+\]", RegexOptions.Compiled)]
    private static partial Regex BbCodeRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    public NotificationBridge(
        NotificationSettings settings,
        Win32ToastBackend backend,
        IconExtractor iconExtractor,
        Action<string> log)
    {
        _settings = settings;
        _backend = backend;
        _iconExtractor = iconExtractor;
        _log = log;
    }

    /// <summary>
    /// Called once per rendered frame on Godot's main thread (never called while computing offline progress).
    /// </summary>
    public void OnFrame()
    {
        if (++_rebindCheckFrames >= 30)
        {
            _rebindCheckFrames = 0;
            SyncBindings();
        }

        CheckPendingIdle();
        DrainPendingOnMainThread();
    }

    public void SendTestNotification()
    {
        Texture2D? testIcon = null;
        Game? game = GameAccess.CurrentGame;
        if (game is { IsSaveLoaded: true })
        {
            testIcon = game.LeveledEntities.FirstOrDefault()?.Icon
                ?? (_boundCombat?.Icon);
        }

        _pending.Enqueue(new PendingNotification(
            NotificationCategory.Announcements,
            "OS Notifications Active",
            "Windows 10/11 notifications are working! Click this toast to focus Melvor Idle 2.",
            testIcon,
            IgnoreFocusCheck: true,
            IgnoreRateLimit: true));
    }

    public void Dispose()
    {
        UnbindAll();
    }

    private void SyncBindings()
    {
        Game? game = GameAccess.CurrentGame;
        GameView? view = GameAccess.FindGameView();

        if (game is not { IsSaveLoaded: true })
        {
            if (_boundGame != null || _boundGameView != null)
                UnbindAll();
            return;
        }

        if (!ReferenceEquals(game, _boundGame))
        {
            UnbindGame();
            BindGame(game);
        }

        if (!ReferenceEquals(view, _boundGameView) || (view != null && !GodotObject.IsInstanceValid(view)))
        {
            UnbindGameView();
            if (view != null && GodotObject.IsInstanceValid(view))
                BindGameView(view);
        }
    }

    private void BindGame(Game game)
    {
        _boundGame = game;
        _boundActionManager = game.ActionManager;
        if (_boundActionManager != null)
        {
            _boundActionManager.ActionStopped += OnActionStopped;
            _boundActionManager.ActionStarted += OnActionStarted;
        }

        if (game.Entities.TryGetObjectById("MelvorBase:Combat", out GameEntity? entity) && entity is CombatEntity combat)
        {
            _boundCombat = combat;
            _boundPlayer = combat.Player;
            _boundPlayer.Died += OnPlayerDied;
        }

        _log($"Hooked game events for character '{game.CharacterName}'.");
    }

    private void BindGameView(GameView view)
    {
        _boundGameView = view;
        _boundRequestor = view.Notifications;
        if (_boundRequestor == null)
            return;

        _boundRequestor.SkillLevelUpAnnouncementRequested += OnSkillLevelUp;
        _boundRequestor.AnnouncementRequested += OnAnnouncement;
        _boundRequestor.NewItemFoundNotificationRequested += OnNewItemFound;
        _boundRequestor.QuestStepCompletedNotificationRequested += OnQuestStepCompleted;
        _boundRequestor.QuestTaskGoalCompletedNotificationRequested += OnQuestGoalCompleted;
        _boundRequestor.MasteryGuildTaskCompletedNotificationRequested += OnMasteryTaskCompleted;
        _boundRequestor.MasteryGuildTaskProgressedNotificationRequested += OnMasteryTaskProgressed;
        _boundRequestor.ItemNotificationRequested += OnItemNotification;
        _boundRequestor.CurrencyNotificationRequested += OnCurrencyNotification;
        _boundRequestor.MusicNotificationRequested += OnMusicNotification;

        _log("Hooked GameView.Notifications.");
    }

    private void UnbindGame()
    {
        if (_boundActionManager != null)
        {
            _boundActionManager.ActionStopped -= OnActionStopped;
            _boundActionManager.ActionStarted -= OnActionStarted;
            _boundActionManager = null;
        }

        if (_boundPlayer != null)
        {
            _boundPlayer.Died -= OnPlayerDied;
            _boundPlayer = null;
        }

        _boundCombat = null;
        _boundGame = null;
        _pendingIdleCheckUtc = null;
    }

    private void UnbindGameView()
    {
        if (_boundRequestor != null)
        {
            _boundRequestor.SkillLevelUpAnnouncementRequested -= OnSkillLevelUp;
            _boundRequestor.AnnouncementRequested -= OnAnnouncement;
            _boundRequestor.NewItemFoundNotificationRequested -= OnNewItemFound;
            _boundRequestor.QuestStepCompletedNotificationRequested -= OnQuestStepCompleted;
            _boundRequestor.QuestTaskGoalCompletedNotificationRequested -= OnQuestGoalCompleted;
            _boundRequestor.MasteryGuildTaskCompletedNotificationRequested -= OnMasteryTaskCompleted;
            _boundRequestor.MasteryGuildTaskProgressedNotificationRequested -= OnMasteryTaskProgressed;
            _boundRequestor.ItemNotificationRequested -= OnItemNotification;
            _boundRequestor.CurrencyNotificationRequested -= OnCurrencyNotification;
            _boundRequestor.MusicNotificationRequested -= OnMusicNotification;
            _boundRequestor = null;
        }

        _boundGameView = null;
    }

    private void UnbindAll()
    {
        UnbindGameView();
        UnbindGame();
    }

    private bool ShouldIgnoreEvent(NotificationCategory category)
    {
        if (!_settings.Enabled || !_settings.IsCategoryEnabled(category))
            return true;
        if (GameAccess.IsComputingOffline)
            return true;
        if (_boundGame is not { IsSaveLoaded: true })
            return true;
        return false;
    }

    // --- Melvor NotificationRequestor handlers ---

    private void OnSkillLevelUp(object? sender, SkillLevelUpAnnouncementEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.SkillLevelUp))
            return;

        string title = CleanText(e.Config.Title);
        string body = CleanText(e.Config.Body);
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.SkillLevelUp,
            string.IsNullOrEmpty(title) ? "Level Up!" : title,
            body,
            e.Config.Icon));
    }

    private void OnAnnouncement(object? sender, AnnouncementEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.Announcements))
            return;

        string title = CleanText(e.Config.Title);
        string body = CleanText(e.Config.Body);
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.Announcements,
            string.IsNullOrEmpty(title) ? "Announcement" : title,
            body,
            e.Config.Icon));
    }

    private void OnNewItemFound(object? sender, DictionaryValueChangedEventArgs<Item, double> e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.NewItemFound))
            return;

        Item item = e.Key;
        string name = CleanText(item.DisplayName.Singular);
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.NewItemFound,
            "New Item Found!",
            $"Discovered {name}",
            item.Icon));
    }

    private void OnQuestStepCompleted(object? sender, QuestStepCompletedEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.QuestStepCompleted))
            return;

        string questName = CleanText(e.Quest.DisplayName.Text);
        string stepDesc = CleanText(e.Step.Description.Text);
        string body = string.IsNullOrEmpty(stepDesc)
            ? $"Completed a step in {questName}."
            : $"{questName}: {stepDesc}";

        _pending.Enqueue(new PendingNotification(
            NotificationCategory.QuestStepCompleted,
            "Quest Step Completed",
            body,
            null));
    }

    private void OnQuestGoalCompleted(object? sender, QuestTaskGoalCompletedEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.QuestGoalCompleted))
            return;

        string questName = CleanText(e.Quest.DisplayName.Text);
        string goalDesc = CleanText(e.Goal.GetDescription());
        string body = string.IsNullOrEmpty(goalDesc)
            ? $"Completed a goal in {questName}."
            : $"{questName}: {goalDesc}";

        _pending.Enqueue(new PendingNotification(
            NotificationCategory.QuestGoalCompleted,
            "Quest Goal Completed",
            body,
            null));
    }

    private void OnMasteryTaskCompleted(object? sender, MasteryTaskCompletedNotificationEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.MasteryTaskCompleted))
            return;

        string desc = GetMasteryTaskDescription(e.Task);
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.MasteryTaskCompleted,
            "Mastery Guild Task Completed",
            desc,
            e.Task.Task.Media));
    }

    private void OnMasteryTaskProgressed(object? sender, MasteryTaskProgressedNotificationEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.MasteryTaskProgressed))
            return;

        string desc = GetMasteryTaskDescription(e.Task);
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.MasteryTaskProgressed,
            "Mastery Guild Task Progressed",
            desc,
            e.Task.Task.Media));
    }

    private void OnItemNotification(object? sender, ItemNotificationEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.ItemGained))
            return;

        string itemName = CleanText(e.Item.DisplayName.GetPluralText(Math.Abs(e.QuantityAdded)));
        string sign = e.QuantityAdded >= 0 ? "+" : "";
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.ItemGained,
            CleanText(e.Item.DisplayName.Singular),
            $"{sign}{e.QuantityAdded:N0} {itemName} (Bank: {e.InBankQuantity:N0})",
            e.Item.Icon));
    }

    private void OnCurrencyNotification(object? sender, CurrencyNotificationEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.CurrencyGained))
            return;

        string currencyName = CleanText(e.Currency.DisplayName.Text);
        string sign = e.QuantityChange >= 0 ? "+" : "";
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.CurrencyGained,
            currencyName,
            $"{sign}{e.QuantityChange:N0} {currencyName}",
            e.Currency.Icon));
    }

    private void OnMusicNotification(object? sender, MusicNotificationEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.MusicTrackChanged))
            return;

        string body = string.IsNullOrWhiteSpace(e.Track.AuthorName)
            ? e.Track.TrackName
            : $"{e.Track.TrackName} — {e.Track.AuthorName}";

        _pending.Enqueue(new PendingNotification(
            NotificationCategory.MusicTrackChanged,
            "Now Playing",
            CleanText(body),
            null));
    }

    // --- Extra high-value idle-game alerts ---

    private void OnPlayerDied(object? sender, EventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.PlayerDied))
            return;

        _pending.Enqueue(new PendingNotification(
            NotificationCategory.PlayerDied,
            "You Died in Combat!",
            "Your character was defeated in combat.",
            _boundCombat?.Icon));
    }

    private void OnActionStarted(object? sender, ActionStartedEventArgs e)
    {
        _pendingIdleCheckUtc = null;
    }

    private void OnActionStopped(object? sender, ActionStoppedEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.ActionStoppedIdle))
            return;

        if (_boundActionManager != null && !_boundActionManager.HasActiveAction)
        {
            _lastStoppedActionName = CleanText(e.Action.Entity?.DisplayName.Text ?? string.Empty);
            _lastStoppedActionIcon = e.Action.Entity?.Icon;
            _pendingIdleCheckUtc = DateTime.UtcNow.AddSeconds(IdleConfirmDelaySeconds);
        }
    }

    private void CheckPendingIdle()
    {
        if (_pendingIdleCheckUtc == null)
            return;
        if (DateTime.UtcNow < _pendingIdleCheckUtc.Value)
            return;

        _pendingIdleCheckUtc = null;

        if (ShouldIgnoreEvent(NotificationCategory.ActionStoppedIdle))
            return;

        if (_boundActionManager != null && !_boundActionManager.HasActiveAction)
        {
            string body = string.IsNullOrEmpty(_lastStoppedActionName)
                ? "All active actions have stopped. Your character is now idle."
                : $"{_lastStoppedActionName} stopped. Your character is now idle.";

            _pending.Enqueue(new PendingNotification(
                NotificationCategory.ActionStoppedIdle,
                "Character Idle",
                body,
                _lastStoppedActionIcon));
        }
    }

    // --- Main-thread filtering, rate limiting & dispatch ---

    private void DrainPendingOnMainThread()
    {
        if (_pending.IsEmpty)
            return;

        bool isFocused = DisplayServer.WindowIsFocused();
        DateTime now = DateTime.UtcNow;

        while (_pending.TryDequeue(out PendingNotification? item))
        {
            if (!_settings.Enabled && !item.IgnoreFocusCheck)
                continue;

            if (!item.IgnoreFocusCheck && _settings.OnlyWhenUnfocused && isFocused)
                continue;

            bool bypassRateLimit = item.IgnoreRateLimit
                || (_settings.BypassRateLimitForCritical && _settings.IsCriticalCategory(item.Category));

            if (!bypassRateLimit)
            {
                if (_settings.GlobalCooldownSeconds > 0
                    && (now - _lastGlobalSentUtc).TotalSeconds < _settings.GlobalCooldownSeconds)
                {
                    continue;
                }

                if (_settings.CategoryCooldownSeconds > 0
                    && _lastCategorySentUtc.TryGetValue(item.Category, out DateTime lastCat)
                    && (now - lastCat).TotalSeconds < _settings.CategoryCooldownSeconds)
                {
                    continue;
                }
            }

            string title = FormatTitle(item.Title);
            IconBitmapData? iconData = _settings.ShowIcons
                ? _iconExtractor.Extract(item.IconTexture)
                : null;

            _backend.ShowToast(title, item.Body, _settings.PlaySound, iconData);

            if (_settings.FlashTaskbar && !isFocused)
                DisplayServer.WindowRequestAttention();

            _lastGlobalSentUtc = now;
            _lastCategorySentUtc[item.Category] = now;
        }
    }

    private string FormatTitle(string rawTitle)
    {
        if (!_settings.IncludeCharacterName)
            return rawTitle;

        string? charName = _boundGame?.CharacterName;
        if (string.IsNullOrWhiteSpace(charName))
            return rawTitle;

        return $"{rawTitle} ({charName})";
    }

    private static string GetMasteryTaskDescription(GamesByMalcs.Melvor2.Components.MasteryGuild.ActiveMasteryGuildTask activeTask)
    {
        string? custom = activeTask.Task.CustomDescription?.Text;
        if (!string.IsNullOrWhiteSpace(custom))
            return CleanText(custom);

        string? goal = activeTask.ActiveGoal?.GetDescription();
        if (!string.IsNullOrWhiteSpace(goal))
            return CleanText(goal);

        return "Mastery Guild task updated.";
    }

    private static string CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        string stripped = BbCodeRegex().Replace(text, string.Empty);
        stripped = MultiSpaceRegex().Replace(stripped, " ");
        return stripped.Trim();
    }
}
