namespace Aura.Core.Audio;

/// <summary>PID может быть использован повторно. Время запуска входит в идентичность источника.</summary>
internal readonly record struct AudioProcess(int Id, int ParentId, long? Started, string Name);

internal static class ProcessAudioPlan
{
    /// <summary>
    /// WASAPI захватывает дерево целиком. Берём все независимые экземпляры выбранных программ,
    /// исключая потомков даже за промежуточным процессом с другим именем.
    /// </summary>
    public static AudioProcess[] Select(IEnumerable<AudioProcess> processes, IReadOnlySet<string> names)
    {
        var all = processes.ToDictionary(process => process.Id);
        return all.Values.Where(p => CanCapture(p) && !IncludedByParent(p))
            .OrderBy(p => p.Id).ToArray();

        bool CanCapture(AudioProcess p) => p.Started.HasValue && names.Contains(p.Name);

        bool IncludedByParent(AudioProcess process)
        {
            var seen = new HashSet<int> { process.Id };
            long? latestStart = process.Started;
            while (all.TryGetValue(process.ParentId, out var parent))
            {
                // Запрет чтения времени запуска не удаляет промежуточную связь из снимка.
                // Следующего известного предка сверяем с ближайшим проверенным потомком.
                if (!seen.Add(parent.Id) || parent.Started > latestStart) break;
                if (CanCapture(parent)) return true;
                latestStart = parent.Started ?? latestStart;
                process = parent;
            }
            return false;
        }
    }

    public static void Read(AudioTimeline[] sources, long position, Span<float> stereo, Span<float> scratch)
    {
        if (sources.Length == 0) { stereo.Clear(); return; }
        sources[0].Read(position, stereo, stereo.Length / 2);
        for (int i = 1; i < sources.Length; i++)
        {
            sources[i].Read(position, scratch, stereo.Length / 2);
            for (int j = 0; j < stereo.Length; j++) stereo[j] += scratch[j];
        }
    }
}
