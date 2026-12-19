using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Aura.Core.Tools;

namespace InstantReplaySetup;

public partial class MainWindow : Window
{
    // No configurable target. Never adopt a previous folder or remove a stock install.
    private static readonly string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string Root = Path.Combine(Programs, App.NameTag);
    private static readonly string Link = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), App.NameTag + ".lnk");
    private static string FileAt(string root, string relative)
    {
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Файл вне тестовой папки.");
        return path;
    }

    private bool _busy;
    private readonly bool _remove = Directory.Exists(Root);

    public MainWindow()
    {
        InitializeComponent();
        PathBox.Text = Root;
        SizeText.Text = "Ярлык в меню «Пуск»";
        DoneBtn.Content = "Готово";
        if (_remove)
        {
            Heading.Text = "Удалить Aura Test";
            TrialButton.Content = "Удалить тест";
            SubTitle.Text = "Заверши запись и выйди из Aura Test через значок в трее.";
            Info.Text = "Удалятся только файлы этой сборки и её ярлык. Настройки, клипы, снимки и логи останутся на месте.";
            ProgressTitle.Text = "Удаляю Aura Test";
        }
        Closing += (_, e) => e.Cancel = _busy;
        if (App.Layout is string path)
        {
            ShowActivated = ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Top = -32000;
            ContentRendered += (_, _) =>
            {
                var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96,
                    System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render((System.Windows.Media.Visual)Content);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    png.Save(output);
                Close();
            };
        }
    }

    private void TitleBar_Drag(object sender, MouseButtonEventArgs args)
    {
        if (args.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Done_Click(object sender, RoutedEventArgs e) => Close();

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || App.Layout != null) return;
        _busy = true;
        PageOptions.Visibility = Visibility.Collapsed;
        PageProgress.Visibility = Visibility.Visible;
        ProgressStatus.Text = "Проверяю файлы…";
        Progress.IsIndeterminate = true;
        try
        {
            await Task.Run(Apply);
            DoneTitle.Text = _remove ? "Aura Test удалена" : "Aura Test установлена";
            DoneText.Text = _remove ? "Клипы и профиль теста сохранены." :
                "Меню «Пуск» → " + App.NameTag + "\nЗапись и звук при первом запуске выключены.\nДля удаления снова открой этот установщик.";
        }
        catch (Exception ex)
        {
            DoneTitle.Text = "Операция не завершена";
            DoneGlyph.Text = "!";
            DoneText.Text = ex.GetBaseException().Message;
        }
        finally
        {
            _busy = false;
            PageProgress.Visibility = Visibility.Collapsed;
            PageDone.Visibility = Visibility.Visible;
        }
    }

    private void Apply()
    {
        using var gate = new Mutex(true, @"Global\Aura.Test.d929c007.Setup", out bool first);
        if (!first) throw new IOException("Другой установщик уже работает.");
        using var app = new Mutex(true, @"Global\Aura.SingleInstance", out bool idle);
        if (!idle) throw new IOException("Заверши запись и выйди из Aura через значок в трее. Потом снова открой установщик.");
        if (Programs.Length == 0 || !Path.IsPathFullyQualified(Link))
            throw new IOException("Системная папка недоступна.");
        InstallTransaction.RejectLinks(Root);
        InstallTransaction.RejectLinks(Path.GetDirectoryName(Link)!);
        using var payload = App.Payload();
        var report = InstallerPayloadVerification.Verify(payload, "3.0.5.0");
        if (_remove) RemoveTrial(report);
        else InstallTrial(report);
    }

    private static void InstallTrial(InstallerPayloadVerification.Report report)
    {
        if (Path.Exists(Root) || Path.Exists(Link)) throw new IOException("Папка или ярлык теста уже существуют. Файлы не заменены.");
        string stage = Path.Combine(Programs, App.NameTag + ".stage-" + Guid.NewGuid().ToString("N"));
        bool moved = false;
        Directory.CreateDirectory(stage);
        try
        {
            HardenDirectory(stage);
            using (var payload = App.Payload())
            using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
            foreach (var e in zip.Entries)
            {
                string name = e.FullName.Replace('\\', '/');
                if (name.EndsWith('/')) continue;
                string file = FileAt(stage, name);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var input = e.Open();
                using var dest = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(dest);
            }
            var owner = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            foreach (var entry in new DirectoryInfo(stage).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                if (entry is DirectoryInfo directory)
                {
                    var acl = new DirectorySecurity();
                    acl.SetOwner(owner);
                    directory.SetAccessControl(acl);
                }
                else if (entry is FileInfo info)
                {
                    var acl = new FileSecurity();
                    acl.SetOwner(owner);
                    info.SetAccessControl(acl);
                }
            }
            foreach (var pair in report.Files)
            {
                using var file = File.OpenRead(FileAt(stage, pair.Key));
                if (!Convert.ToHexString(SHA256.HashData(file)).Equals(pair.Value, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Не совпал хеш " + pair.Key);
            }
            foreach (var file in new[]{"AuraTest.exe","Aura.dll","Aura.Media64.dll","ffmpeg.exe"})
                if (!ExecutableTrust.IsProtected(Path.Combine(stage, file)))
                    throw new IOException("Установочная папка не защищена от записи.");
            Directory.Move(stage, Root);
            moved = true;
            CreateLink();
        }
        catch
        {
            // The only tree created by this attempt. Never remove a pre-existing path.
            Directory.Delete(moved ? Root : stage, true);
            throw;
        }
    }

    private static void CreateLink()
    {
        string tmp = Path.Combine(Path.GetDirectoryName(Link)!, Guid.NewGuid().ToString("N") + ".lnk");
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            dynamic link = shell.CreateShortcut(tmp);
            string exe = Path.Combine(Root, "AuraTest.exe");
            link.TargetPath = exe;
            link.WorkingDirectory = Root;
            link.Description = App.NameTag;
            link.IconLocation = exe + ",0";
            link.Save();
            File.Move(tmp, Link);
        }
        finally { File.Delete(tmp); }
    }

    private static void RemoveTrial(InstallerPayloadVerification.Report report)
    {
        string program = Path.Combine(Root, "AuraTest.exe");
        if (!ExecutableTrust.IsProtected(program) || File.ReadAllText(Path.Combine(Root, "source-commit.txt")).Trim() != App.Source)
            throw new IOException("Папка не принадлежит этой тестовой версии.");
        // Delete only known files, preserve foreign files and all user data.
        var files = new List<string>();
        foreach (var pair in report.Files)
        {
            string file = FileAt(Root, pair.Key);
            InstallTransaction.RejectLinks(Path.GetDirectoryName(file)!);
            if (!File.Exists(file)) continue;
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("Ссылка вместо файла.");
            using var stream = File.OpenRead(file);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(pair.Value, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Файл изменён. Удаление остановлено для защиты данных. " + pair.Key);
            files.Add(file);
        }
        bool ownLink = false;
        if (File.Exists(Link) && (File.GetAttributes(Link) & FileAttributes.ReparsePoint) == 0)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            dynamic link = shell.CreateShortcut(Link);
            ownLink = string.Equals((string)link.TargetPath, program, StringComparison.OrdinalIgnoreCase);
        }
        foreach (var file in files.OrderBy(f => f == program || f.EndsWith("source-commit.txt"))) File.Delete(file);
        if (ownLink) File.Delete(Link);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            for (var dir = Path.GetDirectoryName(file)!; dir.Length >= Root.Length; dir = Path.GetDirectoryName(dir)!) dirs.Add(dir);
        foreach (var dir in dirs.OrderByDescending(s => s.Length))
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    private static void HardenDirectory(string root)
    {
        try
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null));
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                          System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            var none = System.Security.AccessControl.PropagationFlags.None;
            var allow = System.Security.AccessControl.AccessControlType.Allow;
            void Add(System.Security.Principal.WellKnownSidType sid, System.Security.AccessControl.FileSystemRights rights) =>
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(sid, null), rights, inherit, none, allow));
            Add(System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.AccessControl.FileSystemRights.FullControl);
            Add(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, System.Security.AccessControl.FileSystemRights.FullControl);
            Add(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, System.Security.AccessControl.FileSystemRights.ReadAndExecute);
            // «Все пакеты приложений»: так же, как в Program Files, чтобы identity
            // Aura и системные компоненты могли читать внешнюю папку пакета
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier("S-1-15-2-1"),
                System.Security.AccessControl.FileSystemRights.ReadAndExecute, inherit, none, allow));
            new DirectoryInfo(root).SetAccessControl(security);
        }
        catch (Exception ex) { throw new IOException("Не удалось защитить папку установки.", ex); }
    }
}
