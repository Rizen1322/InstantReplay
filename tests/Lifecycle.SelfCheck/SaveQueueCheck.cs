using System.IO;
using System.Reflection;
using Aura.Core.Engine;
using Aura.Core.Settings;
using Aura.Core.Storage;

internal static class SaveQueueCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("Aura-queue-");
        try
        {
            using var settings = new SettingsManager();
            settings.Current.SaveRootPath = root.FullName;
            using var storage = new StorageManager(settings);
            using var queue = new ReplayEngine(settings, storage);
            await Check(queue);
        }
        finally { root.Delete(); }
    }

    // Второй снимок не должен ждать медленного диска. Публикация идёт в порядке приёма.
    private static async Task Check(ReplayEngine queue)
    {
        var enqueue = typeof(ReplayEngine).GetMethod("QueueSave", Private)!;
        int captures = 0;
        queue.ReplayCaptured += _ => throw new InvalidOperationException("Broken replay observer");
        queue.ReplayCaptured += _ => Interlocked.Increment(ref captures);
        int confirmed = 0;
        queue.ReplaySaved += (_, _) => throw new InvalidOperationException("Broken success observer");
        queue.ReplaySaved += (_, _) => Interlocked.Increment(ref confirmed);
        using var releaseDisk = new ManualResetEventSlim();
        using var prepared = new ManualResetEventSlim();
        var writes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var started = new List<long>();
        var outcomes = new List<(long Id, bool Ok)>();
        void Subscribe(string name, Delegate callback) =>
            typeof(ReplayEngine).GetEvent(name, Private)!.GetAddMethod(true)!.Invoke(queue, [callback]);
        Subscribe("ReplayCaptureStarted", new Action<long, int>((id, _) => started.Add(id)));
        Subscribe("ReplayCaptureSaved", new Action<long, string, int>((id, _, _) => outcomes.Add((id, true))));
        Subscribe("ReplayCaptureFailed", new Action<long, string>((id, _) => outcomes.Add((id, false))));
        void Submit(Func<Action<long>, Action> prepare)
        {
            Func<Action<long>, Func<(string, int)>> clip = account =>
            {
                var write = prepare(account);
                return () => { write(); return ("test.mp4", 10); };
            };
            enqueue.Invoke(queue, [10, clip, null, null, null]);
        }
        Submit(account => { account(10); return () => { releaseDisk.Wait(5000); writes.Enqueue(1); }; });
        Submit(account => { account(20); prepared.Set(); return () => writes.Enqueue(2); });
        var last = (Task)typeof(ReplayEngine).GetField("_saveTask", Private)!.GetValue(queue)!;
        try
        {
            Require(prepared.Wait(3000) && captures == 2, "Second clip waited for the disk before capture");
            Require(!last.IsCompleted && writes.IsEmpty, "Second publication bypassed the first");
        }
        finally { releaseDisk.Set(); }
        await last.WaitAsync(TimeSpan.FromSeconds(5));
        Require(writes.SequenceEqual([1, 2]), "Publication order or tail wait broken");
        Require((long)typeof(ReplayEngine).GetField("_queuedAudioBytes", Private)!.GetValue(queue)! == 0 &&
                (int)typeof(ReplayEngine).GetField("_saveCount", Private)!.GetValue(queue)! == 0, "Save queue leaked resources");
        int failures = 0;
        queue.SaveFailed += _ => throw new InvalidOperationException("Broken error observer");
        queue.SaveFailed += _ => Interlocked.Increment(ref failures);
        Submit(account => { account(10); account(20); throw new System.IO.IOException("Simulated preparation failure"); });
        Submit(account => () => throw new System.IO.IOException("Simulated disk failure"));
        Submit(account => () => writes.Enqueue(3));
        var tail = (Task)typeof(ReplayEngine).GetField("_saveTask", Private)!.GetValue(queue)!;
        await tail.WaitAsync(TimeSpan.FromSeconds(5));
        Require(started.SequenceEqual([1L, 2L, 3L, 4L, 5L]) &&
                outcomes.SequenceEqual([(1L, true), (2L, true), (3L, false), (4L, false), (5L, true)]),
            "Queued save completion did not match its own notification");
        Require(confirmed == 3 && failures == 2 && writes.SequenceEqual([1, 2, 3]), "A failed clip blocked the queue");
        Require((long)typeof(ReplayEngine).GetField("_queuedAudioBytes", Private)!.GetValue(queue)! == 0,
            "Failed preparation leaked audio accounting");
        Console.WriteLine("PASS: independent capture, FIFO writes, tail wait and queued audio accounting");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
