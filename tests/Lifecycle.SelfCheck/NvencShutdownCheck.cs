using System.Reflection;
using Aura.Core.Encoding;

/// <summary>Exercises VideoEncoder shutdown and init rollback without an NVIDIA device.</summary>
public static class NvencShutdownCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo SessionField = typeof(VideoEncoder).GetField("_nvenc", Private)!;
    private static readonly FieldInfo InputsField = typeof(VideoEncoder).GetField("_nvencInputs", Private)!;
    private static readonly MethodInfo Rollback = typeof(VideoEncoder).GetMethod("RollbackInProcessNvenc", Private)!;
    private static readonly PropertyInfo Abandoned = typeof(VideoEncoder).GetProperty("ResourcesAbandoned", Private)!;

    public static void Check()
    {
        bool oldDisabled = VideoEncoder.DirectNvencDisabled;
        try
        {
            CheckCleanShutdown();
            CheckFailedRelease();
            CheckInitRollback(blockDestroy: false);
            CheckInitRollback(blockDestroy: true);
            foreach (string phase in new[] { "EndOfStream", "TryGet", "Dispose" })
            {
                CheckTimedOutShutdown(phase);
                CheckTimedOutShutdown(phase, abandonEarly: true);
            }
            Console.WriteLine("PASS: owner abandonment stops the next driver call even before the worker clock expires");
        }
        finally { VideoEncoder.DirectNvencDisabled = oldDisabled; }
        Console.WriteLine("PASS: NVENC shutdown preserves clean tail output and abandons blocked EOS/drain/destroy; init rollback skips draining and rejects unsafe fallback");
    }

    private static void CheckFailedRelease()
    {
        VideoEncoder.DirectNvencDisabled = false;
        using var encoder = CreateEncoder(out var session);
        session.FailRelease = true;
        int delivered = 0;
        encoder.FrameEncoded += _ => Interlocked.Increment(ref delivered);
        var running = typeof(VideoEncoder).GetField("_running", Private)!;
        var loop = typeof(VideoEncoder).GetMethod("NvencLoop", Private)!;
        running.SetValue(encoder, true);
        var thread = new Thread(() => loop.Invoke(encoder, null)) { IsBackground = true };
        thread.Start();
        try
        {
            Require(session.Entered.Wait(4000), "Release failure did not stop submission");
            Require(VideoEncoder.DirectNvencDisabled && delivered == 1, "The intact output should still be delivered once");
        }
        finally
        {
            running.SetValue(encoder, false);
            Require(thread.Join(4000), "Encoder loop did not exit");
        }
        Require(session.PollsAfterFailure == 0, "Encoder tried to reuse a failed session after releasing its output");
        Console.WriteLine("PASS: release failure preserves the copied packet and prevents another input on the failed session");
    }

    private static void CheckCleanShutdown()
    {
        VideoEncoder.DirectNvencDisabled = false;
        var encoder = CreateEncoder(out var session);
        var outputs = new List<(byte Data, long Pts, int Thread)>();
        encoder.FrameEncoded += frame => outputs.Add((frame.Data[frame.Offset], frame.PtsTicks, Environment.CurrentManagedThreadId));
        int caller = Environment.CurrentManagedThreadId;
        encoder.Dispose();
        encoder.Dispose();
        Require(!IsAbandoned(encoder) && !VideoEncoder.DirectNvencDisabled, "Clean shutdown abandoned NVENC");
        Require(session.DestroyCalls == 1, "Clean shutdown did not destroy the session exactly once");
        Require(outputs.SequenceEqual(new[] { ((byte)1, 100L, caller), ((byte)2, 200L, caller) }),
            "Tail packets must be copied and delivered in order on the shutdown caller");
    }

    private static void CheckTimedOutShutdown(string phase, bool abandonEarly = false)
    {
        VideoEncoder.DirectNvencDisabled = false;
        var encoder = CreateEncoder(out var session);
        session.BlockedCall = phase;
        int callbacks = 0;
        encoder.FrameEncoded += _ => Interlocked.Increment(ref callbacks);
        encoder.Failed += _ => Interlocked.Increment(ref callbacks);
        var inputs = Array.CreateInstance(InputsField.FieldType.GetElementType()!, 0);
        InputsField.SetValue(encoder, inputs);

        var stop = Task.Run(encoder.Dispose);
        try
        {
            Require(session.Entered.Wait(TimeSpan.FromSeconds(8)), $"Did not reach NVENC {phase}");
            if (abandonEarly)
            {
                // Deterministic version of a Join timeout observed just before the
                // worker's Stopwatch expires. The original real-time test still runs.
                Abandoned.SetValue(encoder, true);
                session.Resume.Set();
            }
            Require(stop.Wait(TimeSpan.FromSeconds(8)), $"NVENC {phase} wedged Dispose");
            Require(IsAbandoned(encoder) && VideoEncoder.DirectNvencDisabled,
                $"Timed-out NVENC {phase} must abandon resources and disable direct NVENC");
            Require(ReferenceEquals(InputsField.GetValue(encoder), inputs), $"Released NVENC inputs under {phase}");
            encoder.Dispose();
        }
        finally
        {
            session.Resume.Set();
            if (session.BlockedThread is { } worker)
                Require(worker.Join(4000), $"The released NVENC {phase} worker did not exit");
        }
        Require(Volatile.Read(ref callbacks) == 0, $"Timed-out NVENC {phase} published a callback");
        Require(session.DestroyCalls == (phase == "Dispose" ? 1 : 0), $"Retried or continued into destroy after {phase} timed out");
        Require(session.DrainCalls == (phase == "EndOfStream" ? 1 : phase == "TryGet" ? 2 : 3),
            $"Continued draining after {phase} timed out");
    }

    private static void CheckInitRollback(bool blockDestroy)
    {
        VideoEncoder.DirectNvencDisabled = false;
        var encoder = CreateEncoder(out var session);
        SessionField.SetValue(encoder, null); // Setup failed before the session was published.
        if (blockDestroy) session.BlockedCall = "Dispose";
        var inputs = Array.CreateInstance(InputsField.FieldType.GetElementType()!, 2); // Partially filled array.
        InputsField.SetValue(encoder, inputs);
        var setupError = new InvalidOperationException("Input allocation failed");
        var rollback = Task.Run(() =>
        {
            try
            {
                Rollback.Invoke(encoder, new object[] { session, setupError });
                return (Exception?)null;
            }
            catch (TargetInvocationException ex) { return ex.InnerException; }
        });
        try
        {
            Require(rollback.Wait(TimeSpan.FromSeconds(8)), "NVENC destroy wedged init rollback");
            Require(!encoder.DirectNvenc && session.DestroyCalls == 1 && session.DrainCalls == 0,
                "Init rollback must destroy exactly once without publishing or draining the session");
            if (blockDestroy)
                Require(rollback.Result is InvalidOperationException ex && ReferenceEquals(ex.InnerException, setupError),
                    "Blocked init rollback must throw instead of falling back, preserving the setup error");
            else
                Require(rollback.Result is null, "Clean init rollback must allow fallback");
            encoder.Dispose();
            Require(IsAbandoned(encoder) == blockDestroy && VideoEncoder.DirectNvencDisabled == blockDestroy,
                "Init rollback must preserve the abandonment marker through teardown only after blocked destroy");
            Require(ReferenceEquals(InputsField.GetValue(encoder), inputs) == blockDestroy,
                "Init rollback must retain partial inputs only when destroy is blocked");
        }
        finally
        {
            session.Resume.Set();
            if (session.BlockedThread is { } worker)
                Require(worker.Join(4000), "The released rollback worker did not exit");
        }
    }

    private static bool IsAbandoned(VideoEncoder encoder) => (bool)Abandoned.GetValue(encoder)!;

    private static VideoEncoder CreateEncoder(out ShutdownSessionProxy session)
    {
        // The field's internal interface is implemented dynamically for this harness only.
        object fake = DispatchProxy.Create(SessionField.FieldType, typeof(ShutdownSessionProxy));
        session = (ShutdownSessionProxy)fake;
        var encoder = new VideoEncoder();
        SessionField.SetValue(encoder, fake);
        return encoder;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public class ShutdownSessionProxy : DispatchProxy
    {
        public string? BlockedCall;
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Resume = new();
        public Thread? BlockedThread;
        public int DestroyCalls;
        public int DrainCalls;
        public bool FailRelease;
        public int PollsAfterFailure;
        private int _outputCount;
        private readonly byte[] _reusedBuffer = new byte[1];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            string name = targetMethod!.Name;
            if (name == "Dispose") DestroyCalls++;
            if (name is "EndOfStream" or "TryGet") DrainCalls++;
            if (name == BlockedCall)
            {
                BlockedThread = Thread.CurrentThread;
                Entered.Set();
                Resume.Wait();
            }
            switch (name)
            {
                case "EndOfStream": return null;
                case "get_Settings":
                    var settings = Activator.CreateInstance(targetMethod.ReturnType)!;
                    targetMethod.ReturnType.GetField("BufferCount")!.SetValue(settings, 4);
                    return settings;
                case "get_ReleaseFailed": return FailRelease && _outputCount > 0;
                case "SequenceHeader": return null;
                case "Trace":
                    if (FailRelease) Entered.Set();
                    return "simulated NVENC session";
                case "get_PendingCount":
                    if (FailRelease && _outputCount > 0)
                    {
                        PollsAfterFailure++;
                        return 0;
                    }
                    return 2 - _outputCount;
                case "TryGet":
                    _reusedBuffer[0] = (byte)++_outputCount;
                    return (new ArraySegment<byte>(_reusedBuffer), 100L * _outputCount, 3);
                case "Dispose":
                    _reusedBuffer[0] = 0;
                    return null;
                default: throw new InvalidOperationException($"Unexpected NVENC call: {name}");
            }
        }
    }
}
