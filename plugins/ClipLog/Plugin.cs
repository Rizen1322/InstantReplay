using System.IO;
using Aura.PluginSdk;

// Пример без оверлея. Журнал остаётся на компьютере.
public sealed class ClipLog : IAuraPlugin
{
    public string Name => _aura.Language == "en" ? "Clip log" : "Журнал клипов";
    public string Description => _aura.Language == "en" ? "Logs new video paths to a local text file." : "Записывает пути новых видео в локальный текстовый файл.";
    private IAuraContext _aura = null!;
    private string Journal => Path.Combine(_aura.DataDirectory, "clips.txt");

    public void Start(IAuraContext aura)
    {
        _aura = aura;
        aura.AddCommand("Где журнал?", "Log location", () => aura.Notify(Name, Journal));
        aura.AddClipCommand("Добавить в журнал", "Add to log", path => Append("Manual", path));
    }

    public void OnEvent(AuraEvent message)
    {
        if (message.Path is { } path && message.Kind is EventKind.ReplaySaved
            or EventKind.RecordingSaved or EventKind.VideoExported)
            Append(message.Kind.ToString(), path);
    }

    private void Append(string kind, string path) =>
        File.AppendAllText(Journal, $"{DateTimeOffset.Now:O}\t{kind}\t{path}{Environment.NewLine}");

    public void Dispose() { }
}
