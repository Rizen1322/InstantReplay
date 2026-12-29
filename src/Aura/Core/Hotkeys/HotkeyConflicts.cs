using Aura.Core.Settings;

namespace Aura.Core.Hotkeys;

/// <summary>Одно назначение: действие, его человекочитаемое имя и сочетание из настроек.</summary>
public sealed record HotkeyBinding(HotkeyAction Action, string Title, string Combo);

/// <summary>
/// Проверка назначений горячих клавиш.
///
/// Зачем: хук перехватывает сочетание ДО игры и возвращает 1 — то есть клавиша не
/// доходит ни до игры, ни до любой другой программы. Поэтому одно и то же сочетание
/// на двух действиях означает, что одно из них молча никогда не сработает, а бинд
/// без модификатора (просто «S») превращает эту букву в мёртвую во всей системе.
/// Раньше приложение об этом не предупреждало.
///
/// Класс чистый (только настройки + парсер) — покрыт тестами.
/// </summary>
public static class HotkeyConflicts
{
    /// <summary>Все назначения в порядке, в котором они показаны на вкладке «Клавиши».</summary>
    public static List<HotkeyBinding> Bindings(AppSettings s) =>
    [
        new(HotkeyAction.SaveReplay, Loc.Text("Сохранить повтор", "Save replay"), s.HotkeySaveReplay),
        new(HotkeyAction.SaveLast30, Loc.Text("Сохранить последние 30 сек", "Save last 30 seconds"), s.HotkeySaveLast30),
        // «Включить повтор», а не «Мгновенный повтор»: в списке клавиш все строки —
        // действия, и существительное среди глаголов читалось как заголовок раздела.
        new(HotkeyAction.ToggleInstantReplay, Loc.Text("Включить повтор", "Enable replay"), s.HotkeyToggleInstantReplay),
        new(HotkeyAction.StartRecording, Loc.Text("Начать запись", "Start recording"), s.HotkeyStartRecording),
        new(HotkeyAction.StopRecording, Loc.Text("Остановить запись", "Stop recording"), s.HotkeyStopRecording),
        new(HotkeyAction.Screenshot, Loc.Text("Скриншот экрана", "Capture screen"), s.HotkeyScreenshot),
        new(HotkeyAction.ScreenshotRegion, Loc.Text("Скриншот области", "Capture region"), s.HotkeyScreenshotRegion),
        new(HotkeyAction.OpenFolder, Loc.Text("Открыть папку записей", "Open recordings folder"), s.HotkeyOpenFolder),
        new(HotkeyAction.PushToTalk, Loc.Text("Микрофон, пока держишь", "Push to talk"), s.HotkeyPushToTalk ?? ""),
    ];

    /// <summary>
    /// Действия, чьё сочетание занято другим действием: действие → имя конфликтующего.
    /// Пустые бинды и неразбираемые строки не участвуют.
    /// </summary>
    public static Dictionary<HotkeyAction, string> FindDuplicates(IEnumerable<HotkeyBinding> bindings)
    {
        var byCombo = new Dictionary<string, List<HotkeyBinding>>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in bindings)
        {
            string key = HotkeyParser.Normalize(binding.Combo);
            if (key.Length == 0) continue; // пусто или мусор — не конфликт
            if (!byCombo.TryGetValue(key, out var list)) byCombo[key] = list = [];
            list.Add(binding);
        }

        var result = new Dictionary<HotkeyAction, string>();
        foreach (var list in byCombo.Values)
        {
            if (list.Count < 2) continue;
            foreach (var binding in list)
            {
                var others = list.Where(b => b.Action != binding.Action).Select(b => b.Title);
                result[binding.Action] = string.Join(", ", others);
            }
        }
        return result;
    }

    /// <summary>Кто уже занял это сочетание, кроме указанного действия (null — свободно).</summary>
    public static HotkeyBinding? Occupant(AppSettings s, HotkeyAction action, string combo)
    {
        string key = HotkeyParser.Normalize(combo);
        if (key.Length == 0) return null;
        return Bindings(s).FirstOrDefault(b =>
            b.Action != action && HotkeyParser.Normalize(b.Combo).Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Проверяем до изменения настроек. Отмена не меняет ни одну привязку.</summary>
    public static Action<AppSettings>? PrepareAssignment(AppSettings settings, HotkeyAction action,
        string combo, Func<string, bool> confirm)
    {
        string key = HotkeyParser.Normalize(combo);
        if (key.Length == 0 && combo.Length != 0) return null;
        var occupied = Bindings(settings).Where(b => b.Action != action && key.Length != 0 &&
            HotkeyParser.Normalize(b.Combo).Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
        var warnings = new List<string>();
        if (action != HotkeyAction.PushToTalk && Risk(key) is { } risk) warnings.Add(risk);
        if (occupied.Length > 0)
            warnings.Add(Loc.Text("Сочетание будет снято с действий ", "This shortcut will be removed from ") +
                string.Join(", ", occupied.Select(b => b.Title)) + ".");
        if (occupied.Any(b => b.Action == HotkeyAction.PushToTalk) ||
            (action == HotkeyAction.PushToTalk && key.Length == 0 && settings.HasPushToTalk))
            warnings.Add(Loc.Text("Если микрофон включён, голос будет записываться без удержания клавиши.",
                "When the microphone is enabled, your voice will be recorded without holding a key."));
        if (warnings.Count != 0 && !confirm(string.Join("\n\n", warnings))) return null;
        return s =>
        {
            foreach (var binding in occupied) Assign(s, binding.Action, "");
            Assign(s, action, key);
        };
    }

    private static void Assign(AppSettings s, HotkeyAction action, string combo)
    {
        switch (action)
        {
            case HotkeyAction.SaveReplay: s.HotkeySaveReplay = combo; break;
            case HotkeyAction.SaveLast30: s.HotkeySaveLast30 = combo; break;
            case HotkeyAction.ToggleInstantReplay: s.HotkeyToggleInstantReplay = combo; break;
            case HotkeyAction.StartRecording: s.HotkeyStartRecording = combo; break;
            case HotkeyAction.StopRecording: s.HotkeyStopRecording = combo; break;
            case HotkeyAction.Screenshot: s.HotkeyScreenshot = combo; break;
            case HotkeyAction.ScreenshotRegion: s.HotkeyScreenshotRegion = combo; break;
            case HotkeyAction.OpenFolder: s.HotkeyOpenFolder = combo; break;
            case HotkeyAction.PushToTalk: s.HotkeyPushToTalk = combo; break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    /// <summary>
    /// Сочетания оверлея NVIDIA (GeForce Experience и NVIDIA App) по умолчанию.
    /// Оверлей ловит их своим хуком, а не регистрацией в системе, поэтому проверка
    /// через RegisterHotKey их не видит. Низкоуровневые хуки вызываются от
    /// последнего поставленного к первому: если оверлей запустился после Aura, он
    /// получает нажатие первым и может его съесть.
    /// </summary>
    private static readonly string[] NvidiaOverlayDefaults =
        ["Alt+Z", "Alt+F9", "Alt+F10", "Alt+Shift+F10", "Alt+F1", "Alt+R", "Ctrl+Alt+M"];

    /// <summary>Занято ли сочетание оверлеем NVIDIA по умолчанию.</summary>
    public static bool UsedByNvidiaOverlay(string combo)
    {
        string key = HotkeyParser.Normalize(combo);
        return key.Length > 0 && NvidiaOverlayDefaults.Any(d =>
            HotkeyParser.Normalize(d).Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Предупреждение о сочетании, которое лучше не назначать (null — всё в порядке).
    /// Это не запрет: пользователь может настоять, просто должен понимать последствия.
    /// </summary>
    public static string? Risk(string combo)
    {
        if (!HotkeyParser.TryParse(combo, out var key)) return null;
        bool anyModifier = key.ctrl || key.shift || key.alt || key.win;
        string name = HotkeyParser.KeyName(key.vk);

        // Без модификатора хук съедает клавишу во всех программах — печатать её нельзя
        if (!anyModifier && key.vk is >= 'A' and <= 'Z' or >= '0' and <= '9'
                             or 0x20 or 0x0D or 0x09 or 0x08 or 0x1B)
            return (Loc.English ? $"Using {name} alone will block that key in all apps. " : $"«{name}» без модификатора перестанет работать во всех программах — ") +
                   Loc.Text("добавь Ctrl, Alt или Shift", "Add Ctrl, Alt or Shift.");

        // Alt+F4 закрывает активное окно, и перехват ломает привычное поведение
        if (key.alt && !key.ctrl && !key.shift && key.vk == 0x73)
            return Loc.Text("Alt+F4 закрывает окна — игры и программы больше не закроются этим сочетанием", "Alt+F4 will no longer close games and apps.");

        if (key.vk == 0x09 && (key.alt || key.win))
            return Loc.Text("Переключение окон системы этим сочетанием перестанет работать", "This shortcut will no longer switch between windows.");

        if (key.win)
            return Loc.Text("Сочетания с Win в основном заняты системой — они могут не доходить до приложения", "Windows may intercept shortcuts that include the Win key.");

        // Ctrl+C/V/X/Z/A/S — базовые команды всех программ
        if (key.ctrl && !key.alt && !key.shift && key.vk is 'C' or 'V' or 'X' or 'Z' or 'A' or 'S')
            return (Loc.English ? $"Ctrl+{name} is a standard shortcut. This will override it in other apps." : $"Ctrl+{name} — стандартная команда программ, перехват сломает её везде");

        return null;
    }
}
