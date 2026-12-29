using Aura.Core.Logging;
using Xunit;

namespace InstantReplay.Tests;

/// <summary>
/// Регрессия на потерянные предсмертные сообщения.
///
/// Log.Fatal писал через File.AppendAllText, пока фоновый писатель держал тот же
/// файл открытым. Оба открывали его с FileShare.Read — второй получал отказ в
/// доступе, а пустой catch его глотал. В результате все три глобальных обработчика
/// падений писали в пустоту, и разбирать краши было не по чему.
///
/// Тест сначала ДОЖИДАЕТСЯ, пока фоновый писатель реально откроет файл: без этого
/// проверка проходила бы и на сломанном коде.
///
/// Log — статический на процесс, поэтому класс не должен идти параллельно другим:
/// собственная коллекция xUnit это и обеспечивает.
/// </summary>
[Collection("Log")]
public class LogTests
{
    [Fact]
    public void Shutdown_flushes_nine_trailing_repeats_to_the_original_session_only()
    {
        string first = NewLogDir(), next = NewLogDir();
        const string message = "warning before exit";
        try
        {
            Log.Init(first);
            for (int i = 0; i < 10; i++) Log.Warn("Counting", message);
            Log.Shutdown();
            Log.Init(next);
            Log.Warn("Counting", "fresh session");
            Log.Shutdown();

            string[] oldLines = Directory.GetFiles(first, "app-*.log").SelectMany(File.ReadLines).ToArray();
            Assert.Single(oldLines, line => line.Contains(message));
            Assert.Single(oldLines, line => line.Contains("то же сообщение ещё 9 раз"));
            string newText = string.Join("\n", Directory.GetFiles(next, "app-*.log").SelectMany(File.ReadLines));
            Assert.Contains("fresh session", newText);
            Assert.DoesNotContain(message, newText);
            Assert.DoesNotContain("то же сообщение", newText);
        }
        finally
        {
            Log.Shutdown();
            if (Directory.Exists(first)) Directory.Delete(first, true);
            if (Directory.Exists(next)) Directory.Delete(next, true);
        }
    }

    [Fact]
    public void Rotation_preserves_unrelated_logs_and_other_sessions()
    {
        string dir = NewLogDir();
        Directory.CreateDirectory(dir);
        string[] paths = ["app-2000-01-01.log", "app-2000-01-01-123.log",
            "app-2000-01-01-project.log", "app-2000-01-01-dev.log"];
        foreach (string name in paths)
        {
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, "fixture");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));
        }
        try { Log.Init(dir); }
        finally { Log.Shutdown(); }
        Assert.All(paths.Take(2), name => Assert.False(File.Exists(Path.Combine(dir, name))));
        Assert.All(paths.Skip(2), name => Assert.Equal("fixture", File.ReadAllText(Path.Combine(dir, name))));
    }

    [Fact]
    public void Shutdown_has_one_deadline_and_a_stalled_flush_cannot_close_the_next_log()
    {
        using var flushing = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        long before = Log.Timeouts;
        try
        {
            Log.Init(NewLogDir(), "", _ => new BlockedFlush(flushing, resume, closed));
            Assert.True(flushing.Wait(5000));
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Log.Shutdown();
            Assert.InRange(elapsed.ElapsedMilliseconds, 1000, 1999);
            Assert.Equal(before + 1, Log.Timeouts);
            var dir = NewLogDir();
            Log.Init(dir);
            Log.Info("Test", "previous session still blocked");
            string path = Path.Combine(dir, $"app-{DateTime.Now:yyyy-MM-dd}.log");
            Assert.True(WaitForText(path, "previous session still blocked"));
            resume.Set();
            Assert.True(closed.Wait(5000));
            Log.Info("Test", "next session stays open");
            Log.Shutdown();
            Assert.Contains("next session stays open", ReadShared(path));
        }
        finally { resume.Set(); }
    }

    private sealed class BlockedFlush(ManualResetEventSlim flushing, ManualResetEventSlim resume,
        ManualResetEventSlim closed) : MemoryStream
    {
        public override void Flush()
        {
            flushing.Set();
            if (!resume.Wait(10000)) throw new TimeoutException();
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            closed.Set();
        }
    }

    [Fact]
    public void FatalПопадаетВФайлПокаПишетФоновыйПоток()
    {
        string dir = NewLogDir();
        Log.Init(dir);

        // Init кладёт в очередь стартовую строку — по появлению файла видно, что
        // писатель проснулся и ДЕРЖИТ дескриптор открытым.
        string path = Path.Combine(dir, $"app-{DateTime.Now:yyyy-MM-dd}.log");
        Assert.True(WaitForFile(path), "фоновый писатель не создал файл лога за 5 секунд");

        Log.Fatal("Test", "предсмертное сообщение");

        // Fatal пишет синхронно и сбрасывает на диск сам — ждать писателя не нужно
        Assert.Contains("предсмертное сообщение", ReadShared(path));
    }

    /// <summary>
    /// Строка, поставленная в очередь прямо перед падением, не теряется: её либо
    /// успевает забрать писатель, либо дописывает сам Fatal (см. FatalTailLines).
    ///
    /// Кто именно из двоих сработал — не проверяем: это гонка по своей природе, и
    /// требовать здесь строгий порядок значило бы написать мигающий тест. Важно,
    /// что при любом исходе строка оказывается на диске.
    /// </summary>
    [Fact]
    public void СтрокаИзОчередиНеТеряетсяПриПадении()
    {
        string dir = NewLogDir();
        Log.Init(dir);
        string path = Path.Combine(dir, $"app-{DateTime.Now:yyyy-MM-dd}.log");
        Assert.True(WaitForFile(path), "фоновый писатель не создал файл лога за 5 секунд");

        Log.Info("Test", "строка перед падением");
        Log.Fatal("Test", "упали");

        // Ждём с запасом: если строку забрал писатель, она доедет до диска своим ходом
        Assert.True(WaitForText(path, "строка перед падением"), "строка из очереди потерялась");
        Assert.True(WaitForText(path, "упали"), "предсмертное сообщение потерялось");
    }

    [Fact]
    public void ЛогЧитаетсяПокаПриложениеРаботает()
    {
        string dir = NewLogDir();
        Log.Init(dir);
        string path = Path.Combine(dir, $"app-{DateTime.Now:yyyy-MM-dd}.log");
        Assert.True(WaitForFile(path), "фоновый писатель не создал файл лога за 5 секунд");

        // FileShare.ReadWrite у писателя: иначе лог не открыть на чтение до выхода
        var ex = Record.Exception(() => ReadShared(path));
        Assert.Null(ex);
    }

    /// <summary>
    /// Штатный выход закрывает очередь лога насовсем (BlockingCollection не открыть
    /// повторно). Повторный Init в том же процессе — тесты, диагностический перезапуск —
    /// обязан завести новую очередь и нового писателя. Раньше он лишь выставлял
    /// признак «уже запущен», и лог после первого Shutdown молчал до конца процесса.
    /// </summary>
    [Fact]
    public void ПослеShutdownЛогСноваПишет()
    {
        string first = NewLogDir();
        Log.Init(first);
        string firstPath = Path.Combine(first, $"app-{DateTime.Now:yyyy-MM-dd}.log");
        Assert.True(WaitForFile(firstPath), "фоновый писатель не создал файл лога за 5 секунд");

        Log.Shutdown();

        string second = NewLogDir();
        Log.Init(second);
        string secondPath = Path.Combine(second, $"app-{DateTime.Now:yyyy-MM-dd}.log");
        Assert.True(WaitForFile(secondPath), "после Shutdown новый писатель не стартовал");

        Log.Info("Test", "строка после перезапуска");
        Assert.True(WaitForText(secondPath, "строка после перезапуска"),
                    "лог после повторного Init остался немым");
    }

    private static string NewLogDir() =>
        Path.Combine(Path.GetTempPath(), "AuraLogTests", Guid.NewGuid().ToString("N"));

    private static bool WaitForFile(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    private static bool WaitForText(string path, string needle)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path) && ReadShared(path).Contains(needle, StringComparison.Ordinal)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    /// <summary>Прочитать файл, который прямо сейчас открыт писателем на запись.</summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
