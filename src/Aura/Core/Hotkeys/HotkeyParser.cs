namespace Aura.Core.Hotkeys;

/// <summary>
/// Парсер строк вида "Ctrl+Alt+F10", "Shift+S", "F9" в (vk + модификаторы).
///
/// Живёт отдельным файлом без зависимостей: этим же кодом пользуются проверка
/// конфликтов и тесты (тест-проект компилирует файл напрямую, без WinUI).
/// </summary>
public static class HotkeyParser
{
    private static readonly Dictionary<string, uint> Special = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20, ["Enter"] = 0x0D, ["Tab"] = 0x09, ["Esc"] = 0x1B, ["Backspace"] = 0x08,
        ["Insert"] = 0x2D, ["Delete"] = 0x2E, ["Home"] = 0x24, ["End"] = 0x23,
        ["PageUp"] = 0x21, ["PageDown"] = 0x22, ["PrintScreen"] = 0x2C, ["Pause"] = 0x13,
        ["Up"] = 0x26, ["Down"] = 0x28, ["Left"] = 0x25, ["Right"] = 0x27,

        // Кнопки мыши. Коды настоящие (VK_MBUTTON/VK_XBUTTON1/VK_XBUTTON2), и это
        // удобно: клавиатурный хук их не выдаёт никогда, поэтому одна и та же карта
        // сочетаний обслуживает и клавиши, и мышь без всяких признаков-разделителей.
        //
        // Левой и правой в списке нет намеренно: назначить действие на них — значит
        // отобрать у человека мышь. Нумерация как в играх: 3 — колесо, 4 и 5 — боковые.
        ["Mouse3"] = 0x04, ["Mouse4"] = 0x05, ["Mouse5"] = 0x06,
    };

    /// <summary>Кнопка мыши, а не клавиша: по такому биндy нужен хук мыши.</summary>
    public static bool IsMouseButton(uint vk) => vk is 0x04 or 0x05 or 0x06;

    public static bool TryParse(string? combo, out (uint vk, bool ctrl, bool shift, bool alt, bool win) result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(combo)) return false;

        bool ctrl = false, shift = false, alt = false, win = false;
        uint vk = 0;

        foreach (var raw in combo.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control" when !ctrl: ctrl = true; break;
                case "shift" when !shift: shift = true; break;
                case "alt" when !alt: alt = true; break;
                case "win" or "windows" when !win: win = true; break;
                default:
                    if (vk != 0) return false;
                    if (raw.Length == 1 && char.IsAsciiLetterOrDigit(raw[0]))
                        vk = char.ToUpperInvariant(raw[0]);
                    else if (raw.Length is 2 or 3 && (raw[0] is 'F' or 'f') &&
                             raw[1..].All(char.IsAsciiDigit) && int.TryParse(raw[1..], out int f) && f is >= 1 and <= 24)
                        vk = (uint)(0x70 + f - 1); // VK_F1..F24
                    else if (Special.TryGetValue(raw, out var s))
                        vk = s;
                    else return false;
                    break;
            }
        }
        if (vk == 0) return false;
        result = (vk, ctrl, shift, alt, win);
        return true;
    }

    /// <summary>
    /// Нормализованная запись сочетания: "alt + shift+f10" и "Shift+Alt+F10" — одно и то же.
    /// Пустая строка, если разобрать не удалось.
    /// </summary>
    public static string Normalize(string? combo)
    {
        if (!TryParse(combo, out var key)) return "";
        var parts = new List<string>(4);
        if (key.ctrl) parts.Add("Ctrl");
        if (key.shift) parts.Add("Shift");
        if (key.alt) parts.Add("Alt");
        if (key.win) parts.Add("Win");
        parts.Add(KeyName(key.vk));
        return string.Join("+", parts);
    }

    /// <summary>Человекочитаемое имя клавиши по виртуальному коду.</summary>
    public static string KeyName(uint vk)
    {
        if (vk is >= 0x70 and <= 0x87) return $"F{vk - 0x70 + 1}";
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9') return ((char)vk).ToString();
        foreach (var (name, code) in Special)
            if (code == vk) return name;
        return $"0x{vk:X2}";
    }
}
