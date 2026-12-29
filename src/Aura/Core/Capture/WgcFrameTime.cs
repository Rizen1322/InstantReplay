namespace Aura.Core.Capture;

internal static class WgcFrameTime
{
    // WGC иногда выдаёт готовую текстуру с меткой ближайшего представления
    // в будущем. Для выбора содержимого она доступна уже при получении.
    // Поздно доставленный кадр сохраняет исходную метку, включая возраст.
    internal static long ForCapture(long reportedTicks, long arrivalTicks) =>
        Math.Min(reportedTicks, arrivalTicks);
}
