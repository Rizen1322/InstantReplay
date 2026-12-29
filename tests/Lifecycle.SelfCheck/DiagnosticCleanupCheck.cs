using System.IO;
using System.Reflection;
using Aura.Core.Diagnostics;

internal static class DiagnosticCleanupCheck
{
    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("aura-diagnostic-cleanup-");
        try
        {
            string[] old = ["stall-2025-03-01_11-23-44.dmp", "stall-2025-03-01_11-23-44.txt"];
            string[] keep = ["stall-2025-03-02_11-23-44.dmp", "stall-2025-03-03_11-23-44-1234567.dmp",
                "stall-notes.txt", "stall-user.dmp", "stall-2000-01-01_11-23-44.bin", "stall-2000-01-02_11-23-44.txt"];
            foreach (string name in old.Concat(keep))
            {
                string path = Path.Combine(folder.FullName, name);
                File.WriteAllText(path, "fixture");
                File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(keep.Contains(name) ? 2 : 1));
            }
            typeof(MemoryMap).Assembly.GetType("Aura.Core.Diagnostics.StallDump")!
                .GetMethod("CleanupOldDumps", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [folder.FullName]);
            if (!folder.GetFiles().Select(f => f.Name).Order().SequenceEqual(keep.Order()))
                throw new InvalidDataException("Stall dump rotation lost unrelated files or split a pair");
            var map = MemoryMap.Breakdown();
            if (map.Private <= 0 || map.Image <= 0 || map.PrivateRegions <= 0)
                throw new InvalidDataException("Committed memory counters returned empty results");
            Console.WriteLine("PASS: committed memory totals, dump-pair retention and unrelated files");
        }
        finally { folder.Delete(recursive: true); }
    }
}
