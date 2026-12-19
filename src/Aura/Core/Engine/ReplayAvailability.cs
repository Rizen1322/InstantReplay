using Aura.Core.Buffering;

namespace Aura.Core.Engine;

/// <summary>
/// Доступный интервал текущей арены и отдельный файл до смены формата.
/// Не складываем интервалы через разрыв и не считаем адресный резерв клипом.
/// </summary>
internal readonly record struct ReplayAvailability(
    TimeSpan Available, TimeSpan Limit, int RequestedSeconds, bool OnDisk,
    bool CurrentReady, bool WaitingForKey, int EarlierSeconds, long EarlierAge)
{
    public static ReplayAvailability From(ReplayVideoBuffer.Window ring, bool hasFormat, int requestedSeconds,
                                          int earlierSeconds = 0, long earlierAge = 0)
    {
        bool ready = ring.HasKey && hasFormat;
        long requested = TimeSpan.FromSeconds(requestedSeconds).Ticks;
        long limit = ring.Limit > 0 ? Math.Min(ring.Limit, requested) : requested;
        return new(TimeSpan.FromTicks(ready ? Math.Min(ring.Duration, limit) : 0),
            TimeSpan.FromTicks(limit), requestedSeconds, ring.OnDisk, ready,
            ring.WaitingForKey || !ready, earlierSeconds, earlierAge);
    }

    public static bool WithinWindow(long age, long window) => age <= window;
    public bool IncludesEarlier(int seconds) =>
        EarlierSeconds > 0 && WithinWindow(EarlierAge, TimeSpan.FromSeconds(seconds).Ticks);
    public bool CanSave(int seconds) => CurrentReady || IncludesEarlier(seconds);

    public string Details =>
        $"Видео {(OnDisk ? "на диске" : "в памяти")}. Выбрано {RequestedSeconds} с, лимит буфера {Limit.TotalSeconds:0} с." +
        (CurrentReady ? $"\nДоступно около {(int)Available.TotalSeconds} с. Начало файла выравнивается по ключевому кадру." : "") +
        (WaitingForKey ? "\nДля новых кадров нужен ключевой кадр и параметры кодека." : "") +
        (IncludesEarlier(RequestedSeconds) ? $"\nДо смены формата есть ещё около {EarlierSeconds} с отдельным файлом." : "");
}
