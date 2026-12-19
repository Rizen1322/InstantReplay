using System.IO;
using System.Text.Json;
using System.Windows;

namespace InstantReplaySetup;

public partial class App : Application
{
    public const string Source = "d929c0075db2309cb43d82af5ac445db94110479";
    public const string NameTag = "Aura Test d929c007";
    public static string? Layout { get; private set; }

    internal static Stream Payload() =>
        typeof(App).Assembly.GetManifestResourceStream("test-payload.zip") ?? throw new InvalidDataException("Нет данных установки.");

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is ["--verify-payload", "3.0.5.0", string path])
        {
            try
            {
                using (var data = Payload())
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(file, InstallerPayloadVerification.Verify(data, "3.0.5.0"));
                Environment.Exit(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.Exit(1); }
            return;
        }
        if (e.Args is ["--snapshot", string fileName]) Layout = fileName;
        else if (e.Args.Length != 0) { Environment.Exit(2); return; }
        base.OnStartup(e);
    }
}
