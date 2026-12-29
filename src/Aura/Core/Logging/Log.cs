using System.Collections.Concurrent;

namespace Aura.Core.Logging;

/// <summary>У каждого сеанса своя очередь, файл и фоновый поток.</summary>
public static class Log
{
    private const int QueueCapacity = 4096;
    private const int ShutdownMs = 1500;
    private const int FatalTailLines = 500;
    private const int FatalLockTimeoutMs = 2000;
    private static readonly TimeSpan RepeatFlush = TimeSpan.FromSeconds(5);
    private static readonly object Lifecycle = new();
    private static volatile Session _current = new();
    private static long _logFailures, _timeouts;
    public static long Failures => Interlocked.Read(ref _logFailures);
    internal static long Timeouts => Interlocked.Read(ref _timeouts);

    public static void Init(string? directory = null, string fileSuffix = "") =>
        Init(directory, fileSuffix, path =>
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));

    internal static void Init(string? directory, string fileSuffix, Func<string, Stream> open)
    {
        string dir = directory ?? (Environment.GetEnvironmentVariable("AURA_LOG_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura", "logs"));
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.EnumerateFiles(dir, "app-*.log"))
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(f);
                if (IsSessionLog(name, fileSuffix) &&
                    File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7)) File.Delete(f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Ротация журнала: {ex.Message}");
            }
        }

        lock (Lifecycle)
        {
            var session = _current;
            if (session.Thread != null && !session.Queue.IsAddingCompleted &&
                session.Directory == dir && session.Suffix == fileSuffix) return;
            if (session.Thread != null) session.Queue.CompleteAdding();
            if (session.Queue.IsAddingCompleted) session = new Session();
            session.Start(dir, fileSuffix, open);
            _current = session;
        }
        Info("App", $"===== Instant Replay запущен, PID {Environment.ProcessId} =====");
    }

    private static bool IsSessionLog(string name, string suffix)
    {
        if (name.Length < 14 || !DateOnly.TryParseExact(name.AsSpan(4, 10), "yyyy-MM-dd", out _))
            return false;
        var tail = name.AsSpan(14);
        if (!tail.StartsWith(suffix, StringComparison.Ordinal)) return false;
        tail = tail[suffix.Length..];
        return tail.IsEmpty || tail[0] == '-' && int.TryParse(tail[1..],
            System.Globalization.NumberStyles.None, null, out int pid) && pid > 0;
    }

    /// <summary>Срок включает получение замка жизненного цикла, сброс и закрытие.</summary>
    public static void Shutdown()
    {
        long start = Environment.TickCount64;
        if (!Monitor.TryEnter(Lifecycle, ShutdownMs))
        {
            Interlocked.Increment(ref _timeouts);
            return;
        }
        Thread? writer;
        try
        {
            _current.Queue.CompleteAdding();
            writer = _current.Thread;
        }
        finally { Monitor.Exit(Lifecycle); }

        if (writer == null || writer == Thread.CurrentThread) return;
        int left = (int)Math.Max(0, ShutdownMs - (Environment.TickCount64 - start));
        if (!writer.Join(left))
        {
            Interlocked.Increment(ref _timeouts);
            System.Diagnostics.Debug.WriteLine("Журнал не успел закрыться, остановка продолжена");
        }
    }

    public static void Fatal(string tag, string msg) => _current.Fatal(tag, msg);
    public static void Info(string tag, string msg) => _current.Enqueue("INF", tag, msg);
    public static void Warn(string tag, string msg) => _current.Enqueue("WRN", tag, msg);
    public static void Error(string tag, string msg) => _current.Enqueue("ERR", tag, msg);
    public static void Error(string tag, Exception ex) => _current.Enqueue("ERR", tag, ex.ToString());

    private sealed class Session
    {
        internal readonly BlockingCollection<string> Queue = new(QueueCapacity);
        internal Thread? Thread { get; private set; }
        internal string Directory { get; private set; } = "";
        internal string Suffix { get; private set; } = "";
        private Func<string, Stream> _open = null!;
        private readonly object FileSync = new();
        private StreamWriter? _file;
        private string _openedFor = "";
        private string _lastBody = "";
        private int _repeats;
        private long _dropped;
        private DateTime _repeatSince = DateTime.MinValue;

        internal void Start(string directory, string suffix, Func<string, Stream> open)
        {
            Directory = directory;
            Suffix = suffix;
            _open = open;
            Thread = new Thread(() => Writer(Queue)) { IsBackground = true, Name = "LogWriter" };
            Thread.Start();
        }

        private void CloseFile()
        {
            var file = _file;
            _file = null;
            _openedFor = "";
            try
            {
                if (file != null) FlushRepeats(file);
            }
            catch (Exception ex) { ReportLogFailure(ex); }
            finally
            {
                // На новый день или сеанс не переносим даже счётчик, не записанный при отказе диска.
                _lastBody = "";
                _repeatSince = DateTime.MinValue;
                _repeats = 0;
                try { file?.Dispose(); }
                catch (Exception ex) { ReportLogFailure(ex); }
            }
        }

        internal void Fatal(string tag, string msg)
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff} [FTL] [{tag}] {msg}";
            System.Diagnostics.Debug.WriteLine(line);

            // Лок с таймаутом: писатель мог застрять на медленном диске, а мы в
            // предсмертном пути и ждать его бесконечно не имеем права.
            if (Queue.IsAddingCompleted || !Monitor.TryEnter(FileSync, FatalLockTimeoutMs)) { WriteAside(line); return; }
            try
            {
                var file = EnsureFile();
                if (file is null) { WriteAside(line); return; }

                // Берём очередь один раз: под нами её уже никто не подменит (Init после
                // Shutdown зовут не в предсмертном пути), а лок Lifecycle тут не нужен.
                var queue = Queue;
                for (int i = 0; i < FatalTailLines && queue.TryTake(out var pending); i++)
                    WriteCollapsed(file, pending);

                FlushRepeats(file);
                file.WriteLine(line);      // предсмертное сообщение не схлопываем никогда
                _lastBody = "";            // и не даём ему стать образцом для следующих
                file.Flush();
            }
            catch (Exception ex) { ReportLogFailure(ex); WriteAside(line); }
            finally { Monitor.Exit(FileSync); }
        }

        internal void Enqueue(string lvl, string tag, string msg)
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff} [{lvl}] [{tag}] {msg}";
            System.Diagnostics.Debug.WriteLine(line);
            // Очередь не бесконечна: при шторме лучше потерять строку, чем притормозить
            // поток захвата на ожидании места. После Shutdown она закрыта — TryAdd на
            // закрытой коллекции бросает, и это не повод падать на выходе.
            // Ссылку берём один раз: если между строкой и добавлением Init после
            // Shutdown успел подменить очередь, строка уйдёт в старую и потеряется —
            // это допустимо, главное не писать в закрытую и не ждать на логе.
            var queue = Queue;
            try
            {
                if (queue.TryAdd(line)) return;

                // Потеря строк молча означает лог с дырой, о которой никто не знает:
                // при разборе падения кажется, что события просто не было. Считаем
                // потери и докладываем о них степенями десятки, чтобы сам отчёт
                // не стал источником шторма.
                long lost = Interlocked.Increment(ref _dropped);
                if (lost is 1 or 100 or 10_000 or 1_000_000)
                    queue.TryAdd($"{DateTime.Now:HH:mm:ss.fff} [WRN] [Log] " +
                                 $"очередь лога переполнена, потеряно строк: {lost}");
            }
            catch (InvalidOperationException) when (queue.IsAddingCompleted) { /* Сеанс закрыт. */ }
        }

        private void Writer(BlockingCollection<string> queue)
        {
            try
            {
                // GetConsumingEnumerable ждёт на семафоре, а не крутит цикл: пока очередь
                // пуста, поток спит. После CompleteAdding он доразбирает хвост и выходит.
                foreach (var line in queue.GetConsumingEnumerable())
                    lock (FileSync)
                    {
                        try
                        {
                            var file = EnsureFile();
                            if (file is null) continue;
                            WriteCollapsed(file, line);
                            // Сбрасываем на диск, когда очередь опустела: под нагрузкой строки
                            // копятся в буфере, в покое лог всегда актуален.
                            if (queue.Count == 0) file.Flush();
                        }
                        catch (Exception ex)
                        {
                            // Не роняем приложение из-за лога — но и не молчим. Раньше здесь
                            // стоял пустой catch: если файл лога не открывался, приложение
                            // работало вообще без следов, и целый разбор пришлось вести
                            // вслепую. Строку кладём в аварийный файл, причину — туда же
                            // (не чаще раза в минуту, чтобы не залить диск).
                            WriteAside(line);
                            ReportLogFailure(ex);
                        }
                    }
            }
            finally { lock (FileSync) CloseFile(); }
        }

        private DateTime _lastLogFailureReportUtc = DateTime.MinValue;

        private void ReportLogFailure(Exception ex)
        {
            Interlocked.Increment(ref _logFailures);
            System.Diagnostics.Debug.WriteLine($"Лог не пишется: {ex.Message}");

            DateTime now = DateTime.UtcNow;
            if (now - _lastLogFailureReportUtc < TimeSpan.FromMinutes(1)) return;
            _lastLogFailureReportUtc = now;
            WriteAside($"{DateTime.Now:HH:mm:ss.fff} [ERR] [Log] лог не пишется " +
                       $"({ex.GetType().Name}): {ex.Message}");
        }

        /// <summary>
        /// Поток записи в сегодняшний файл; null — Init ещё не звали. Только под FileSync.
        ///
        /// FileShare.ReadWrite, а не Read по умолчанию: иначе лог нельзя открыть на
        /// чтение, пока приложение работает, — а разбирают его обычно именно так.
        /// </summary>
        private StreamWriter? EnsureFile()
        {
            if (Directory.Length == 0) return null;

            string today = DateTime.Now.ToString("yyyy-MM-dd");
            if (_file is not null && today == _openedFor) return _file;

            CloseFile();

            // Основной файл — общий. Если его не отдают (права, атрибут «только чтение»,
            // чужой эксклюзивный захват), пробуем СВОЙ файл с номером процесса: лог в
            // другом месте лучше, чем ни одного лога. Молчание здесь дорого стоит —
            // именно из-за него один раз не осталось ни одной строки о сбоях.
            Exception? firstError = null;
            foreach (string name in new[]
                     {
                         $"app-{today}{Suffix}.log",
                         $"app-{today}{Suffix}-{Environment.ProcessId}.log"
                     })
            {
                try
                {
                    var stream = _open(Path.Combine(Directory, name));
                    _file = new StreamWriter(stream, System.Text.Encoding.UTF8) { AutoFlush = false };
                    _openedFor = today;
                    return _file;
                }
                catch (Exception ex) { firstError ??= ex; }
            }

            throw new IOException($"ни один файл лога не открылся в «{Directory}»: {firstError?.Message}",
                                  firstError);
        }

        /// <summary>Строка в файл со схлопыванием повторов. Только под FileSync.</summary>
        private void WriteCollapsed(StreamWriter file, string line)
        {
            string body = Body(line);
            if (body == _lastBody)
            {
                _repeats++;
                if (DateTime.UtcNow - _repeatSince < RepeatFlush) return;
                FlushRepeats(file);
                _repeatSince = DateTime.UtcNow;
                return;
            }

            FlushRepeats(file);
            _lastBody = body;
            _repeatSince = DateTime.UtcNow;
            file.WriteLine(line);
        }

        private void FlushRepeats(StreamWriter file)
        {
            if (_repeats == 0) return;
            file.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [INF] [Log] ↑ то же сообщение ещё {_repeats} раз");
            _repeats = 0;
        }

        /// <summary>
        /// Запасной путь для предсмертного сообщения: отдельный файл, если основной
        /// занят или недоступен. Строка не в том файле лучше, чем потерянная строка.
        /// </summary>
        private void WriteAside(string line)
        {
            try
            {
                string dir = Directory;
                if (dir.Length == 0) return;
                File.AppendAllText(Path.Combine(dir, $"crash-{DateTime.Now:yyyy-MM-dd}{Suffix}.log"),
                                   line + Environment.NewLine);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Резервный журнал: {ex.Message}"); }
        }

        /// <summary>Строка без метки времени — по ней и сравниваем повторы.</summary>
        private string Body(string line) => line.Length > 13 ? line[13..] : line;
    }
}
