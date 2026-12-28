using Aura.Core.Settings;

namespace Aura.Core.Library;

/// <summary>
/// Заголовки секций панорамы: «Сегодня», «Вчера», «14 июля», «14 июля 2025».
/// Отдельно от <see cref="ClipLibrary"/>, потому что тут нет ни файлов, ни UI —
/// чистая функция от даты, покрытая тестами.
/// </summary>
public static class ClipGrouping
{
    public static string DateTitle(DateTime when, DateTime today)
    {
        var day = when.Date;
        today = today.Date;

        if (day == today) return Loc.Text("Сегодня", "Today");
        if (day == today.AddDays(-1)) return Loc.Text("Вчера", "Yesterday");
        bool sameYear = day.Year == today.Year;
        return Loc.English
            ? day.ToString(sameYear ? "MMMM d" : "MMMM d, yyyy", Loc.Culture)
            : day.ToString(sameYear ? "d MMMM" : "d MMMM yyyy", Loc.Culture);
    }
}
