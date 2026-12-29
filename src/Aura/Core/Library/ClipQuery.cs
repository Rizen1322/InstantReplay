namespace Aura.Core.Library;

public enum ClipTypeFilter
{
    All = 0,
    Clips = 1,
    Screenshots = 2,
    Protected = 3
}

public enum ClipDateFilter
{
    All = 0,
    Today = 1,
    Last7Days = 2,
    Last30Days = 3,
    LastYear = 4
}

public enum ClipDurationFilter
{
    All = 0,
    UpTo30s = 1,
    From30sTo2m = 2,
    Over2m = 3
}

public enum ClipSizeFilter
{
    All = 0,
    UpTo10Mb = 1,
    From10To100Mb = 2,
    From100To500Mb = 3,
    Over500Mb = 4
}

public enum ClipSortOrder
{
    NewestFirst = 0,
    OldestFirst = 1,
    LargestFirst = 2,
    ByTitle = 3
}

public sealed record ClipFilter(
    ClipTypeFilter Type = ClipTypeFilter.All,
    string? Game = null,
    string Query = "",
    ClipDateFilter Date = ClipDateFilter.All,
    ClipDurationFilter Duration = ClipDurationFilter.All,
    ClipSizeFilter Size = ClipSizeFilter.All,
    ClipSortOrder Sort = ClipSortOrder.NewestFirst)
{
    public bool HasActiveFilters =>
        Type != ClipTypeFilter.All
        || !string.IsNullOrEmpty(Game)
        || Query.Trim().Length > 0
        || Date != ClipDateFilter.All
        || Duration != ClipDurationFilter.All
        || Size != ClipSizeFilter.All;
}

public readonly record struct ClipQueryFields(
    string Title,
    string Game,
    string FileName,
    DateTime Created,
    long SizeBytes,
    bool IsScreenshot,
    bool IsProtected,
    TimeSpan? Duration,
    string? Resolution,
    bool IsGif = false);

/// <summary>Фильтрация и сортировка библиотеки клипов без зависимостей от WPF.</summary>
public static class ClipQuery
{
    private const long Mb = 1024L * 1024L;

    internal static bool MayMatchResolution(string text)
    {
        var query = text.Trim();
        return query.Any(char.IsAsciiDigit) &&
            query.All(c => char.IsAsciiDigit(c) || c is 'x' or 'X' or '×' or 'p' or 'P' or 'х' or 'Х' or ' ');
    }

    public static List<T> Apply<T>(IEnumerable<T> source, ClipFilter filter, Func<T, ClipQueryFields> selector, DateTime? today = null)
    {
        DateTime localToday = (today ?? DateTime.Today).Date;
        string query = filter.Query.Trim();
        string resolution = query.ToLowerInvariant().Replace('x', '×').Replace('х', '×').Replace(" ", "");
        bool height = resolution.EndsWith('p') && int.TryParse(resolution.AsSpan(0, resolution.Length - 1), out _);
        if (height) resolution = "×" + resolution[..^1];

        var filtered = source.Select(item => (Item: item, F: selector(item))).Where(entry =>
        {
            var f = entry.F;

            bool typeOk = filter.Type switch
            {
                ClipTypeFilter.Clips => !f.IsScreenshot,
                ClipTypeFilter.Screenshots => f.IsScreenshot,
                ClipTypeFilter.Protected => f.IsProtected,
                _ => true
            };
            if (!typeOk) return false;

            if (!string.IsNullOrEmpty(filter.Game) && !string.Equals(f.Game, filter.Game, StringComparison.Ordinal))
                return false;

            bool dateOk = filter.Date switch
            {
                ClipDateFilter.Today => f.Created.Date >= localToday,
                ClipDateFilter.Last7Days => f.Created.Date >= localToday.AddDays(-6),
                ClipDateFilter.Last30Days => f.Created.Date >= localToday.AddDays(-29),
                ClipDateFilter.LastYear => f.Created.Date >= localToday.AddDays(-364),
                _ => true
            };
            if (!dateOk) return false;

            bool sizeOk = filter.Size switch
            {
                ClipSizeFilter.UpTo10Mb => f.SizeBytes <= 10 * Mb,
                ClipSizeFilter.From10To100Mb => f.SizeBytes > 10 * Mb && f.SizeBytes <= 100 * Mb,
                ClipSizeFilter.From100To500Mb => f.SizeBytes > 100 * Mb && f.SizeBytes <= 500 * Mb,
                ClipSizeFilter.Over500Mb => f.SizeBytes > 500 * Mb,
                _ => true
            };
            if (!sizeOk) return false;

            if (filter.Duration != ClipDurationFilter.All)
            {
                if (f.IsScreenshot || f.IsGif) return false;
                if (f.Duration is TimeSpan d)
                {
                    bool durationOk = filter.Duration switch
                    {
                        ClipDurationFilter.UpTo30s => d <= TimeSpan.FromSeconds(30),
                        ClipDurationFilter.From30sTo2m => d > TimeSpan.FromSeconds(30) && d <= TimeSpan.FromMinutes(2),
                        ClipDurationFilter.Over2m => d > TimeSpan.FromMinutes(2),
                        _ => true
                    };
                    if (!durationOk) return false;
                }
            }

            if (query.Length > 0)
            {
                bool match =
                    f.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    f.Game.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    f.FileName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    (f.Resolution is { Length: > 0 } res && (height
                        ? res.EndsWith(resolution, StringComparison.Ordinal)
                        : res.Contains(resolution, StringComparison.OrdinalIgnoreCase)));
                if (!match) return false;
            }

            return true;
        });

        filtered = filter.Sort switch
        {
            ClipSortOrder.OldestFirst => filtered.OrderBy(e => e.F.Created),
            ClipSortOrder.LargestFirst => filtered.OrderByDescending(e => e.F.SizeBytes),
            ClipSortOrder.ByTitle => filtered.OrderBy(e => e.F.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => filtered.OrderByDescending(e => e.F.Created)
        };

        return filtered.Select(e => e.Item).ToList();
    }
}
