using System.ComponentModel;
using System.Globalization;

namespace Aura.Core.Settings;

/// <summary>Выбор языка интерфейса и подписей Aura. Имена файлов и формат машинных данных не меняются.</summary>
public static class Loc
{
    // Сохраняем язык при первом запуске до подмены CurrentUICulture.
    private static readonly CultureInfo WindowsCulture = CultureInfo.CurrentUICulture;
    private static AppLanguage _lang = AppLanguage.Ru;

    public static AppLanguage Resolve(AppLanguage preference, CultureInfo windows) => preference switch
    {
        AppLanguage.Ru or AppLanguage.En => preference,
        _ => windows.TwoLetterISOLanguageName == "ru" ? AppLanguage.Ru : AppLanguage.En
    };

    public static AppLanguage Lang
    {
        get => _lang;
        set
        {
            var next = Resolve(value, WindowsCulture);
            bool changed = next != _lang;
            _lang = next;
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = Culture;
            if (changed) Source.Notify();
        }
    }

    public static CultureInfo Culture => CultureInfo.GetCultureInfo(English ? "en-US" : "ru-RU");
    public static bool English => Lang == AppLanguage.En;
    public static string Text(string ru, string en) => English ? en : ru;
    internal static LanguageSource Source { get; } = new();

    internal sealed class LanguageSource : INotifyPropertyChanged
    {
        public bool IsEnglish => English;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Notify() => PropertyChanged?.Invoke(this, new(nameof(IsEnglish)));
    }

    private static readonly Dictionary<string, (string ru, string en)> S = new()
    {
        ["replay_on"]      = ("Instant Replay включен", "Instant Replay is on"),
        ["replay_off"]     = ("Instant Replay выключен", "Instant Replay is off"),
        ["rec_stopped"]    = ("Запись остановлена", "Recording stopped"),
        ["saved"]          = ("Последние {0} сохранены", "Last {0} saved"),
        ["save_failed"]    = ("Не удалось сохранить повтор", "Failed to save replay"),
        ["low_space"]      = ("Мало места на диске", "Low disk space"),
        ["tray_open"]      = ("Открыть", "Open"),
        ["tray_toggle"]    = ("Вкл/выкл Instant Replay", "Toggle Instant Replay"),
        ["tray_turn_on"]   = ("Включить Instant Replay", "Turn Instant Replay on"),
        ["tray_turn_off"]  = ("Выключить Instant Replay", "Turn Instant Replay off"),
        ["tray_save"]      = ("Сохранить повтор", "Save replay"),
        ["tray_screenshot"]= ("Сделать скриншот", "Take screenshot"),
        ["tray_folder"]    = ("Открыть папку записей", "Open recordings folder"),
        ["tray_exit"]      = ("Выход", "Exit"),
        ["tip_recording"]  = ("Aura: идёт запись в файл", "Aura: recording to file"),
        ["tip_buffering"]  = ("Aura: повтор пишется", "Aura: buffering"),
        ["tip_off"]        = ("Aura: выключено", "Aura: off"),
        ["update_found"]   = ("Доступно обновление {0} в разделе «Приложение»",
                              "Update {0} available in the App section"),
        ["driver_found"]   = ("Вышел драйвер NVIDIA {0}, подробности в разделе «Система»",
                              "NVIDIA driver {0} is out, see the System section"),
        ["rec_started"]    = ("Идёт запись", "Recording started"),
        ["rec_saved"]      = ("Запись сохранена ({0})", "Recording saved ({0})"),
        ["shot_saved"]     = ("Скриншот сохранён", "Screenshot saved"),
        ["shot_failed"]    = ("Не удалось сделать скриншот", "Screenshot failed"),
        ["no_folder"]      = ("Без папки", "No folder"),
        ["yesterday"]      = ("вчера", "yesterday"),
        ["screenshot"]     = ("Скриншот", "Screenshot"),
        ["screenshot_note"]= ("скриншот", "screenshot"),
    };

    public static string T(string key, params object[] args)
    {
        if (!S.TryGetValue(key, out var v)) return key;
        var s = Lang == AppLanguage.Ru ? v.ru : v.en;
        return args.Length > 0 ? string.Format(s, args) : s;
    }

    /// <summary>"3 минуты" / "45 секунд" для уведомления о сохранении.</summary>
    public static string Duration(int seconds)
    {
        if (Lang == AppLanguage.En)
            return seconds >= 60 ? $"{seconds / 60} min {(seconds % 60 > 0 ? seconds % 60 + " sec" : "")}".Trim()
                                 : $"{seconds} sec";
        if (seconds < 60) return $"{seconds} сек.";
        int m = seconds / 60, s = seconds % 60;
        return s == 0 ? $"{m} мин." : $"{m} мин. {s} сек.";
    }
}
