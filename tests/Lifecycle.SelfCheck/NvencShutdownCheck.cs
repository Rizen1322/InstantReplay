using System.Reflection;
using Aura.Core.Encoding;

/// <summary>Exercises the real VideoEncoder.Dispose path without an NVIDIA device.</summary>
public static class NvencShutdownCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo SessionField = typeof(VideoEncoder).GetField("_nvenc", Private)!;
    private static readonly FieldInfo InputsField = typeof(VideoEncoder).GetField("_nvencInputs", Private)!;
    private static readonly PropertyInfo Abandoned = typeof(VideoEncoder).GetProperty("ResourcesAbandoned", Private)!;

    public static void Check()
    {
        bool oldDisabled = VideoEncoder.DirectNvencDisabled;
        try
        {
            CheckCleanShutdown();
            foreach (string phase in new[] { "EndOfStream", "TryGet", "Dispose" })
                CheckTimedOutShutdown(phase);
        }
        finally { VideoEncoder.DirectNvencDisabled = oldDisabled; }
        Console.WriteLine("PASS: NVENC shutdown preserves clean tail output and abandons blocked EOS/drain/destroy");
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

    private static void CheckTimedOutShutdown(string phase)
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
        private int _outputCount;
        private readonly byte[] _reusedBuffer = new byte[1];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            string name = targetMethod!.Name;
            if (name == "Dispose") DestroyCalls++;
            if (name == BlockedCall)
            {
                BlockedThread = Thread.CurrentThread;
                Entered.Set();
                Resume.Wait();
            }
            switch (name)
            {
                case "EndOfStream": return null;
                case "get_PendingCount": return 2 - _outputCount;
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
