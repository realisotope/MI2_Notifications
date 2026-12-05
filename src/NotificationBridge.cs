using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Characters;
using GamesByMalcs.Melvor2.Components.CombatFood;
using GamesByMalcs.Melvor2.Components.Equipment;
using GamesByMalcs.Melvor2.Components.MagicSpells;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Bank;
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
    private readonly Win32ToastBackend _nativeBackend;
    private readonly MelvorOverlayToastBackend _overlayBackend;
    private readonly IconExtractor _iconExtractor;
    private readonly MelvorUiSpriteExtractor _skinExtractor;
    private readonly Action<string> _log;

    private readonly ConcurrentQueue<PendingNotification> _pending = new();
    private readonly Dictionary<NotificationCategory, DateTime> _lastCategorySentUtc = new();
    private DateTime _lastGlobalSentUtc = DateTime.MinValue;

    private Game? _boundGame;
    private GameView? _boundGameView;
    private NotificationRequestor? _boundRequestor;
    private PlayerComponent? _boundPlayer;
    private CombatEntity? _boundCombat;
    private BankEntity? _boundBank;
    private CombatFoodComponent? _boundFood;
    private EquipmentComponent? _boundEquipment;
    private MagicSpellsComponent? _boundMagic;
    private ActiveActionManager? _boundActionManager;

    private DateTime? _pendingIdleCheckUtc;
    private string? _lastStoppedActionName;
    private Texture2D? _lastStoppedActionIcon;
    private int _rebindCheckFrames;

    // Alert latches so threshold alerts fire once per crossing and re-arm cleanly
    private bool _bankFullAlerted;
    private bool _bankLowAlerted;
    private string? _lowFoodAlertedItemId;
    private string? _outOfFoodAlertedItemId;
    private string? _outOfRunesAlertedKey;
    private bool _hasStickyIdleNotification;

    [GeneratedRegex(@"\[/?[a-zA-Z0-9_=,#\s\.-]+\]", RegexOptions.Compiled)]
    private static partial Regex BbCodeRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    public NotificationBridge(
        NotificationSettings settings,
        Win32ToastBackend nativeBackend,
        MelvorOverlayToastBackend overlayBackend,
        IconExtractor iconExtractor,
        MelvorUiSpriteExtractor skinExtractor,
        Action<string> log)
    {
        _settings = settings;
        _nativeBackend = nativeBackend;
        _overlayBackend = overlayBackend;
        _iconExtractor = iconExtractor;
        _skinExtractor = skinExtractor;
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

        if (_hasStickyIdleNotification && DisplayServer.WindowIsFocused())
        {
            _hasStickyIdleNotification = false;
            _nativeBackend.ClearStickyToast();
            _overlayBackend.ClearStickyToasts();
        }

        CheckPendingIdle();
        DrainPendingOnMainThread();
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

        if (game.Entities.TryGetObjectById("MelvorBase:Bank", out GameEntity? bankEntity) && bankEntity is BankEntity bank)
        {
            _boundBank = bank;
            int used = bank.Inventory.StackCount;
            int max = bank.Inventory.MaxStacks;
            _bankFullAlerted = max > 0 && used >= max;
            _bankLowAlerted = max > 0 && IsBankLow(used, max);
            bank.Inventory.StackCountChanged += OnBankStackCountChanged;
        }

        if (game.Entities.TryGetObjectById("MelvorBase:Combat", out GameEntity? entity) && entity is CombatEntity combat)
        {
            _boundCombat = combat;
            _boundPlayer = combat.Player;
            _boundPlayer.Died += OnPlayerDied;
            _boundPlayer.Attacked += OnPlayerAttacked;

            _boundFood = combat.Food;
            _boundFood.FoodEaten += OnFoodEaten;
            _boundFood.SelectedFoodChanged += OnSelectedFoodChanged;

            _boundEquipment = combat.Equipment;
            _boundEquipment.AmmoConsumed += OnAmmoConsumed;

            _boundMagic = combat.MagicSpells;
            _boundMagic.SelectedSpellChanged += OnSelectedSpellChanged;
        }

        _lowFoodAlertedItemId = null;
        _outOfFoodAlertedItemId = null;
        _outOfRunesAlertedKey = null;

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

        if (_boundBank != null)
        {
            _boundBank.Inventory.StackCountChanged -= OnBankStackCountChanged;
            _boundBank = null;
        }

        if (_boundPlayer != null)
        {
            _boundPlayer.Died -= OnPlayerDied;
            _boundPlayer.Attacked -= OnPlayerAttacked;
            _boundPlayer = null;
        }

        if (_boundFood != null)
        {
            _boundFood.FoodEaten -= OnFoodEaten;
            _boundFood.SelectedFoodChanged -= OnSelectedFoodChanged;
            _boundFood = null;
        }

        if (_boundEquipment != null)
        {
            _boundEquipment.AmmoConsumed -= OnAmmoConsumed;
            _boundEquipment = null;
        }

        if (_boundMagic != null)
        {
            _boundMagic.SelectedSpellChanged -= OnSelectedSpellChanged;
            _boundMagic = null;
        }

        _boundCombat = null;
        _boundGame = null;
        _pendingIdleCheckUtc = null;
        _bankFullAlerted = false;
        _bankLowAlerted = false;
        _lowFoodAlertedItemId = null;
        _outOfFoodAlertedItemId = null;
        _outOfRunesAlertedKey = null;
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
        if (_hasStickyIdleNotification)
        {
            _hasStickyIdleNotification = false;
            _nativeBackend.ClearStickyToast();
            _overlayBackend.ClearStickyToasts();
        }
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

    // --- Bank & Combat Supply Alerts ---

    private static bool IsBankLow(int used, int max)
    {
        if (max <= 0 || used >= max)
            return false;

        return (double)used / max >= 0.99 || used == max - 1;
    }

    private void OnBankStackCountChanged(object? sender, ValueChangedEventArgs<int> e)
    {
        if (_boundBank == null || GameAccess.IsComputingOffline || _boundGame is not { IsSaveLoaded: true })
            return;

        int used = e.NewValue;
        int max = _boundBank.Inventory.MaxStacks;
        if (max <= 0)
            return;

        bool isFull = used >= max;
        bool isLow = IsBankLow(used, max);

        if (!isFull)
            _bankFullAlerted = false;
        if (!isLow && !isFull)
            _bankLowAlerted = false;

        if (isFull)
        {
            if (!_bankFullAlerted)
            {
                _bankFullAlerted = true;
                if (!ShouldIgnoreEvent(NotificationCategory.BankFull))
                {
                    _pending.Enqueue(new PendingNotification(
                        NotificationCategory.BankFull,
                        "Bank Full!",
                        $"Your bank is full ({used:N0}/{max:N0} slots used).",
                        _boundBank.Icon));
                }
            }
            return;
        }

        if (isLow && !_bankLowAlerted)
        {
            _bankLowAlerted = true;
            if (!ShouldIgnoreEvent(NotificationCategory.LowBankSpace))
            {
                int remaining = max - used;
                double pct = (double)used / max * 100.0;
                string slotWord = remaining == 1 ? "slot" : "slots";
                _pending.Enqueue(new PendingNotification(
                    NotificationCategory.LowBankSpace,
                    "Low Bank Space!",
                    $"Bank is at {pct:0.#}% ({used:N0}/{max:N0} — {remaining:N0} {slotWord} left).",
                    _boundBank.Icon));
            }
        }
    }

    private void OnSelectedFoodChanged(object? sender, ValueChangedEventArgs<FoodItem?> e)
    {
        _lowFoodAlertedItemId = null;
        _outOfFoodAlertedItemId = null;
    }

    private void OnFoodEaten(object? sender, FoodEatenEventArgs e)
    {
        if (_boundBank == null || GameAccess.IsComputingOffline || _boundGame is not { IsSaveLoaded: true })
            return;

        Item foodItem = e.Food.Item;
        string itemKey = foodItem.Id;
        int remaining = _boundBank.Inventory.GetQuantity(foodItem);

        if (remaining <= 0)
        {
            if (_outOfFoodAlertedItemId != itemKey)
            {
                _outOfFoodAlertedItemId = itemKey;
                if (!ShouldIgnoreEvent(NotificationCategory.OutOfFood))
                {
                    string foodName = CleanText(foodItem.DisplayName.Singular);
                    _pending.Enqueue(new PendingNotification(
                        NotificationCategory.OutOfFood,
                        "Out of Food!",
                        $"You have run out of {foodName}!",
                        foodItem.Icon));
                }
            }
            return;
        }

        _outOfFoodAlertedItemId = null;

        if (remaining <= _settings.LowFoodThreshold)
        {
            if (_lowFoodAlertedItemId != itemKey)
            {
                _lowFoodAlertedItemId = itemKey;
                if (!ShouldIgnoreEvent(NotificationCategory.LowFood))
                {
                    string foodName = CleanText(foodItem.DisplayName.GetPluralText(remaining));
                    _pending.Enqueue(new PendingNotification(
                        NotificationCategory.LowFood,
                        "Low Food!",
                        $"Only {remaining:N0} {foodName} remaining.",
                        foodItem.Icon));
                }
            }
        }
        else if (_lowFoodAlertedItemId == itemKey)
        {
            _lowFoodAlertedItemId = null;
        }
    }

    private void OnAmmoConsumed(object? sender, AmmoConsumedEventArgs e)
    {
        if (ShouldIgnoreEvent(NotificationCategory.OutOfRunesOrAmmo))
            return;

        if (e.Slot.Quantity <= 0 || e.Slot.IsEmpty)
        {
            string ammoName = CleanText(e.Item.DisplayName.Singular);
            _pending.Enqueue(new PendingNotification(
                NotificationCategory.OutOfRunesOrAmmo,
                "Out of Ammo!",
                $"You have run out of {ammoName}!",
                e.Item.Icon));
        }
    }

    private void OnSelectedSpellChanged(object? sender, ValueChangedEventArgs<ActiveMagicSpell?> e)
    {
        _outOfRunesAlertedKey = null;
    }

    private void OnPlayerAttacked(object? sender, AttackEventArgs e)
    {
        if (_boundMagic == null || _boundBank == null || GameAccess.IsComputingOffline || _boundGame is not { IsSaveLoaded: true })
            return;

        if (!_boundMagic.CanUseSpells || _boundMagic.SelectedSpell == null)
            return;

        ActiveMagicSpell spell = _boundMagic.SelectedSpell;
        Item? missingRune = null;
        foreach (var costNode in spell.RuneStats.RuneCosts.Values)
        {
            ItemQuantity cost = costNode.Value;
            if (_boundBank.Inventory.GetQuantity(cost.Item) < cost.Quantity)
            {
                missingRune = cost.Item;
                break;
            }
        }

        if (missingRune == null)
        {
            _outOfRunesAlertedKey = null;
            return;
        }

        string alertKey = $"{spell.Data.Id}:{missingRune.Id}";
        if (_outOfRunesAlertedKey == alertKey)
            return;

        _outOfRunesAlertedKey = alertKey;
        if (ShouldIgnoreEvent(NotificationCategory.OutOfRunesOrAmmo))
            return;

        string runeName = CleanText(missingRune.DisplayName.Singular);
        string spellName = CleanText(spell.Data.DisplayName.Text);
        _pending.Enqueue(new PendingNotification(
            NotificationCategory.OutOfRunesOrAmmo,
            "Out of Runes!",
            $"Not enough {runeName} to cast {spellName}.",
            missingRune.Icon ?? spell.Data.Icon));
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

            bool isIdleSticky = item.Category == NotificationCategory.ActionStoppedIdle && !isFocused;
            if (isIdleSticky)
                _hasStickyIdleNotification = true;

            if (_settings.Style is NotificationStyle.MelvorOverlay or NotificationStyle.MelvorOverlayDark)
            {
                MelvorToastSkin? skin = _skinExtractor.TryExtract();
                _overlayBackend.ShowToast(
                    title,
                    item.Body,
                    _settings.PlaySound,
                    iconData,
                    skin,
                    durationSeconds: _settings.NotificationDurationSeconds,
                    sticky: isIdleSticky,
                    darkTheme: _settings.Style == NotificationStyle.MelvorOverlayDark);
            }
            else
            {
                _nativeBackend.ShowToast(
                    title,
                    item.Body,
                    _settings.PlaySound,
                    iconData,
                    durationSeconds: _settings.NotificationDurationSeconds,
                    sticky: isIdleSticky);
            }

            if ((isIdleSticky || _settings.FlashTaskbar) && !isFocused)
                _nativeBackend.FlashTaskbarUntilFocused();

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
