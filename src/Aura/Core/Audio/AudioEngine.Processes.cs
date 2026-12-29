using Aura.Core.Logging;
using Aura.Core.Settings;

namespace Aura.Core.Audio;

public sealed partial class AudioMixerEngine
{
    private readonly object _processSync = new();
    private string[] _gameProcesses = [];
    private ProcessSlot[] _slots = [];
    private AudioTimeline[] _processLines = [];
    private System.Threading.Timer? _processWatch;
    private const long ProcessRetryMs = 30_000;
    private bool ProcessMode => _gameProcesses.Length > 0;
    private volatile string _processTargets = "";
    internal string ProcessTargets => _processTargets;

    private sealed class ProcessSlot(AudioProcess target)
    {
        public AudioProcess Target { get; } = target;
        public string Label { get; } = $"{target.Name} (PID {target.Id})";
        public AudioTimeline? Line;
        public WasapiSource? Source;
        public long RetryAfter;
        public int Failures;
    }

    // Активация WASAPI может ждать несколько секунд. Микшер сразу ведёт дорожку,
    // пока не откроется выбранная программа, на её месте остаётся тишина.
    private void WatchProcesses(int generation)
    {
        var names = _gameProcesses;
        _processWatch = new System.Threading.Timer(_ => SyncGameProcesses(generation, names), null,
            TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    private void SyncGameProcesses(int generation, string[] names)
    {
        if (!Monitor.TryEnter(_processSync)) return;
        try
        {
            if (!_running || generation != Generation) return;
            var targets = ProcessLoopback.Targets(names);
            ProcessSlot[] active, retired;
            lock (_sync)
            {
                if (!_running || generation != _generation) return;
                var previous = _slots.ToDictionary(slot => slot.Target);
                active = targets.Select(target => previous.Remove(target, out var slot)
                    ? slot : new ProcessSlot(target)).ToArray();
                retired = previous.Values.ToArray();
                _slots = active;
                if (retired.Length > 0) RefreshProcessInputs();
            }
            foreach (var slot in retired) slot.Source?.Dispose();
            foreach (var slot in active)
            {
                lock (_sync)
                {
                    if (!_running || generation != _generation) return;
                    if (slot.Source != null || Environment.TickCount64 < slot.RetryAfter) continue;
                }
                OpenProcess(slot, generation);
            }
        }
        catch (Exception ex) { Log.Warn("Audio", $"Слежение за программами: {ex.Message}"); }
        finally { Monitor.Exit(_processSync); }
    }

    private void OpenProcess(ProcessSlot slot, int generation)
    {
        WasapiSource? candidate = null;
        bool published = false;
        try
        {
            var line = new AudioTimeline(StartedAtTicks, 2);
            if (!ProcessLoopback.StillRunning(slot.Target)) return;
            candidate = new WasapiSource(slot.Target.Id, slot.Target.Name, line);
            if (!ProcessLoopback.StillRunning(slot.Target)) return;
            candidate.Failed += _ => DropProcess(slot, candidate);
            lock (_sync)
            {
                if (!_running || generation != _generation) return;
                if (candidate.HasFailed) throw new IOException("Источнику не удалось начать захват");
                slot.Source = candidate;
                slot.Line = line;
                slot.Failures = 0;
                RefreshProcessInputs();
                published = true;
            }
            Log.Info("Audio", $"Подключён звук {slot.Label}");
        }
        catch (Exception ex)
        {
            if (!_running || generation != Generation) return;
            slot.RetryAfter = Environment.TickCount64 + ProcessRetryMs;
            if (++slot.Failures is 1 or 2 or 10 or 100)
                Log.Warn("Audio", $"Звук {slot.Label} не открылся, повтор через 30 с: {ex.Message}");
            if (slot.Failures == 1)
                Warning?.Invoke(Loc.English ? $"Audio from {slot.Label} is unavailable. Aura will retry automatically."
                    : $"Звук {slot.Label} недоступен. Aura повторит попытку автоматически");
        }
        finally { if (!published) candidate?.Dispose(); }
    }

    private void DropProcess(ProcessSlot slot, WasapiSource source)
    {
        lock (_sync)
        {
            if (slot.Source != source || !_slots.Contains(slot)) return;
            slot.Source = null;
            slot.Line = null;
            RefreshProcessInputs();
        }
        Log.Warn("Audio", $"Источник {slot.Label} отказал, подключу заново");
        _ = Task.Run(source.Dispose);
    }

    // Вызывается под _sync, поэтому один блок всегда читает целый набор
    // непересекающихся деревьев. При исчезновении последнего PID очищается и UI.
    private void RefreshProcessInputs()
    {
        _processLines = _slots.Where(s => s.Line != null).Select(s => s.Line!).ToArray();
        _processTargets = string.Join(", ", _slots.Where(s => s.Source != null).Select(s => s.Label));
    }
}
