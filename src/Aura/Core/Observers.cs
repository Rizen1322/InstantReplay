using System.Runtime.CompilerServices;
using Aura.Core.Logging;

namespace Aura.Core;

/// <summary>Оповещение об уже выполненном действии. Ошибка одной подписки не отменяет остальные.</summary>
internal static class Observers
{
    internal static void Notify<T>(string category, T? handlers, Action<T> invoke,
        [CallerArgumentExpression(nameof(handlers))] string? name = null) where T : Delegate
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { invoke(handler); }
            catch (Exception ex) { Log.Warn(category, $"Обработчик {name}: {ex.Message}"); }
        }
    }
}
