using Aura.Core.Engine;
using Aura.Core.Hotkeys;
using Aura.Core.Notifications;
using Aura.Core.Settings;
using Aura.Core.SystemIntegration;
using Aura.PluginSdk;

namespace Aura;

public partial class App
{
    private bool _replayWasActive;

    private void WireEvents()
    {
        Services.Activity.SessionUnlocked += Services.Engine.NotifySessionUnlocked;
        Services.Hotkeys.PushToTalkChanged += Services.Engine.SetPushToTalk;
        Services.Hotkeys.HotkeyPressed += OnHotkey;

        var engine = Services.Engine;
        engine.StateChanged += OnEngineStateChanged;
        engine.RecordingChanged += OnRecordingChanged;
        engine.ReplayCaptureStarted += OnReplayCaptureStarted;
        engine.ReplayCaptureSaved += OnReplayCaptureSaved;
        engine.ReplayCaptureFailed += Services.Notifications.FailSaving;
        engine.ReplaySaved += OnReplaySaved;
        engine.SaveRejected += OnSaveRejected;
        engine.Warning += OnEngineWarning;
        engine.SaveFailed += OnSaveFailed;
        engine.RecordingPartSaved += OnRecordingPartSaved;
        engine.RecordingPartiallySaved += NotifyRecordingFile;
        engine.RecordingSaved += OnRecordingSaved;

        Views.RegionCaptureWindow.Saved += OnRegionSaved;
        Views.RegionCaptureWindow.Failed += OnRegionFailed;
        Services.Settings.RecordingFolderRestored += OnRecordingFolderRestored;
        Services.Settings.PersistenceChanged += OnPersistenceChanged;
        Services.Settings.Changed += OnSettingsChanged;
    }

    // В начале выхода отменяем только новые команды. Завершившиеся сохранения
    // ещё должны попасть в журнал плагинов, даже если окно уже выключено.
    private static void DisconnectCommands()
    {
        Services.Activity.SessionUnlocked -= Services.Engine.NotifySessionUnlocked;
        Services.Hotkeys.PushToTalkChanged -= Services.Engine.SetPushToTalk;
        Services.Hotkeys.HotkeyPressed -= OnHotkey;
    }

    private void DisconnectObservers()
    {
        var engine = Services.Engine;
        engine.StateChanged -= OnEngineStateChanged;
        engine.RecordingChanged -= OnRecordingChanged;
        engine.ReplayCaptureStarted -= OnReplayCaptureStarted;
        engine.ReplayCaptureSaved -= OnReplayCaptureSaved;
        engine.ReplayCaptureFailed -= Services.Notifications.FailSaving;
        engine.ReplaySaved -= OnReplaySaved;
        engine.SaveRejected -= OnSaveRejected;
        engine.Warning -= OnEngineWarning;
        engine.SaveFailed -= OnSaveFailed;
        engine.RecordingPartSaved -= OnRecordingPartSaved;
        engine.RecordingPartiallySaved -= NotifyRecordingFile;
        engine.RecordingSaved -= OnRecordingSaved;

        Views.RegionCaptureWindow.Saved -= OnRegionSaved;
        Views.RegionCaptureWindow.Failed -= OnRegionFailed;
        Services.Settings.RecordingFolderRestored -= OnRecordingFolderRestored;
        Services.Settings.PersistenceChanged -= OnPersistenceChanged;
        Services.Settings.Changed -= OnSettingsChanged;
    }

    private static void OnHotkey(HotkeyAction action)
    {
        if (Installation.Closing) return;
        Services.Plugins.Publish(new(EventKind.Hotkey, Detail: action.ToString()));
        var engine = Services.Engine;
        // Срез берём в рабочем обработчике до очереди окна. Захват клавиш
        // продолжает работать в своём потоке и никогда не ждёт движок.
        if (action is HotkeyAction.SaveReplay or HotkeyAction.SaveLast30)
        {
            using var saving = Installation.TryBeginWrite();
            if (saving is null) return;
            try
            {
                var request = engine.CaptureSaveRequest(resetAfterSave: true);
                engine.SaveReplay(request, action == HotkeyAction.SaveLast30 ? 30 : null);
            }
            catch (Exception ex) { ShowEngineCommandFailure(Loc.Text("Не удалось сохранить повтор", "Could not save replay"), ex); }
            return;
        }
        var start = action == HotkeyAction.StartRecording ? engine.CaptureRecordingStart() : default;
        var stop = action == HotkeyAction.StopRecording ? engine.RequestRecordingStop() : default;
        Services.Ui.Enqueue(() =>
        {
            if (Installation.Closing) return;
            switch (action)
            {
                case HotkeyAction.StartRecording: QueueRecordingStart(start); break;
                case HotkeyAction.StopRecording: QueueRecordingStop(stop); break;
                case HotkeyAction.ToggleInstantReplay: ToggleEngine(); break;
                case HotkeyAction.Screenshot: _ = TakeScreenshotAsync(); break;
                case HotkeyAction.ScreenshotRegion: _ = TakeRegionScreenshotAsync(); break;
                case HotkeyAction.OpenFolder: OpenRecordingsFolder(); break;
            }
        });
    }

    private void OnEngineStateChanged(EngineState state)
    {
        Services.Plugins.Publish(new(EventKind.EngineState, Detail: state.ToString()));
        Services.Ui.Enqueue(UpdateTray);

        // Уведомляем о самом повторе, а не о конвейере: запись в файл без повтора
        // тоже поднимает конвейер, но «Повтор включён» при этом было бы враньём.
        // Терминальная блокировка — не «повтор выключен»: человека уже
        // предупреждает Warning с объяснением, что клип можно сохранить.
        if (state == EngineState.CaptureBlocked)
        {
            _replayWasActive = false;
            return;
        }
        bool buffering = Services.Engine.ReplayActive;
        bool active = buffering && state == EngineState.Running;
        if (active && !_replayWasActive)
            Services.Notifications.Show(NotificationKind.ReplayOn, Loc.Text("Повтор включён", "Replay on"));
        else if (!buffering && _replayWasActive)
            Services.Notifications.Show(NotificationKind.Stopped, Loc.Text("Повтор выключен", "Replay off"));
        if (active || !buffering) _replayWasActive = active;
    }

    private void OnRecordingChanged(bool active)
    {
        Services.Plugins.Publish(new(active ? EventKind.RecordingStarted : EventKind.RecordingStopped));
        Services.Ui.Enqueue(UpdateTray);
        if (active) Services.Notifications.Show(NotificationKind.Recording,
            Loc.Text("Запись началась", "Recording started"));
    }

    private static void OnEngineWarning(string message)
    {
        Services.Plugins.Publish(new(EventKind.Warning, Detail: message));
        Services.Notifications.Show(NotificationKind.Warning, message);
    }

    private static void OnSaveFailed(string message) =>
        Services.Plugins.Publish(new(EventKind.SaveFailed, Detail: message));

    private static void OnSaveRejected(string message) =>
        Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Не удалось сохранить", "Could not save"), message);

    // Один id связывает снимок буфера с записью именно этого клипа на диск.
    private static void OnReplayCaptureStarted(long id, int _) =>
        Services.Notifications.ShowSaving(id, Loc.Text("Момент зафиксирован · сохраняю…", "Moment captured · saving…"));

    private static void OnReplayCaptureSaved(long id, string file, int seconds)
    {
        int limit = Math.Max(2, Services.Settings.Current.AttachmentSizeMb);
        Services.Notifications.CompleteSaving(id, file, Loc.Text("Повтор сохранён", "Replay saved"),
            $"{Loc.Duration(seconds)} · {Describe(file)}", Loc.English ? $"To {limit} MB" : $"В {limit} МБ",
            () => Views.ClipCommands.CompressPath(file));
        Views.ClipCommands.NotifyClipAdded(file);
    }

    private static void OnReplaySaved(string file, int seconds) =>
        Services.Plugins.Publish(new(EventKind.ReplaySaved, file, seconds));

    private static void OnRecordingPartSaved(string file)
    {
        Services.Plugins.Publish(new(EventKind.RecordingPartSaved, file));
        NotifyRecordingFile(file);
    }

    private static void NotifyRecordingFile(string file) =>
        Services.Ui.Enqueue(() => Views.ClipCommands.NotifyClipAdded(file));

    private static void OnRecordingSaved(string file, int seconds)
    {
        Services.Plugins.Publish(new(EventKind.RecordingSaved, file, seconds));
        int limit = Math.Max(2, Services.Settings.Current.AttachmentSizeMb);
        Services.Notifications.Show(NotificationKind.Saved, Loc.Text("Запись сохранена", "Recording saved"),
            $"{Loc.Duration(seconds)} · {Describe(file)}", Loc.English ? $"To {limit} MB" : $"В {limit} МБ",
            () => Views.ClipCommands.CompressPath(file), thumbnailPath: file);
        Views.ClipCommands.NotifyClipAdded(file);
    }

    private static void OnRegionSaved(string? file, bool copied)
    {
        // Публикуем до возврата из Saved. На выходе очередь UI может не успеть
        // показать карточку до того, как завершится доставка событий плагинам.
        if (file is not null) Services.Plugins.Publish(new(EventKind.ScreenshotSaved, file));
        Services.Ui.Enqueue(() =>
        {
            Services.Notifications.Show(NotificationKind.Screenshot,
                file is null ? Loc.Text("Скриншот в буфере обмена", "Screenshot copied") : Loc.Text("Скриншот сохранён", "Screenshot saved"),
                file is null ? null : (copied ? Loc.Text("и скопирован", "and copied") : Describe(file)), thumbnailPath: file);
            if (file is not null) Views.ClipCommands.NotifyClipAdded(file);
        });
    }

    private static void OnRegionFailed(Exception ex) =>
        Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Не удалось сделать скриншот", "Screenshot failed"), ex.Message);

    private static void OnRecordingFolderRestored() =>
        Services.Notifications.Show(NotificationKind.Info,
            Loc.Text("Папка записей снова доступна", "Recording folder available again"),
            Services.Settings.Current.SaveRootPath);

    private void OnPersistenceChanged()
    {
        if (Services.Settings.LastWriteError is { } error)
            Services.Notifications.Show(NotificationKind.Warning,
                Loc.Text("Настройки не сохранены", "Settings not saved"), error,
                Loc.Text("Открыть Aura", "Open Aura"), ShowMainWindow);
    }

    private void OnSettingsChanged(string group)
    {
        string? failure = group is "" or "system" ? ReconcileStartup() : null;
        if (group is "" or "ui" or "language")
            Services.Ui.Enqueue(() => ApplyInterfaceSettings(group, Services.Settings.Current,
                Services.Plugins.Publish, RefreshLanguage));
        else Services.Plugins.Publish(new(EventKind.SettingsChanged, Detail: group));

        // Остальные подписчики по-прежнему должны получить сообщение о настройках.
        // SettingsManager запомнит отказ и предложит повторить применение.
        if (failure is not null) throw new InvalidOperationException(failure);
    }

    private static string? ReconcileStartup()
    {
        if (_devInstance || Services.Settings.WindowsStartupPreference is not bool wanted ||
            (wanted == StartupManager.Actual && StartupManager.Error is null))
            return null;

        StartupManager.Reconcile(wanted);
        if (StartupManager.Error is not { } reason) return null;
        Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Не удалось настроить автозапуск", "Startup change failed"), reason);
        return reason;
    }

    private void RefreshLanguage()
    {
        _main?.RefreshLanguage();
        UpdateTray();
    }

    internal static void ApplyInterfaceSettings(string group, AppSettings settings,
        Action<AuraEvent> publish, Action refreshLanguage)
    {
        var previous = Loc.Lang;
        if (group is "" or "language") Loc.Lang = settings.Language;
        if (group is "" or "ui") ApplyTheme(settings.Theme);
        bool changed = previous != Loc.Lang;
        if (changed) refreshLanguage();

        // Сброс сообщает о полном профиле. Плагинам, у которых переведены
        // названия, панели и кнопки, дополнительно нужен переход языка.
        if (group != "language") publish(new(EventKind.SettingsChanged, Detail: group));
        if (changed)
        {
            publish(new(EventKind.SettingsChanged, Detail: "language"));
        }
    }
}
