using System;
using System.IO;
using System.Threading;
using RoomXR;

// Inject a deliberately stalled sink. No Unity, network or real participant data.
internal static class InteractionWriterChecks
{
    sealed class StalledMirror : IInteractionMirror
    {
        internal readonly ManualResetEventSlim Entered = new ManualResetEventSlim();
        internal readonly ManualResetEventSlim Resume = new ManualResetEventSlim();
        public bool Disposed { get; private set; }

        public void Send(string json)
        {
            Entered.Set();
            if (!Resume.Wait(3000)) throw new TimeoutException();
            throw new IOException("test mirror unavailable");
        }

        public void Dispose()
        {
            Entered.Dispose();
            Resume.Dispose();
            Disposed = true;
        }
    }

    static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    public static void Main()
    {
        string path = Path.Combine(Path.GetTempPath(), "roomxr-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var mirror = new StalledMirror();
            using (var writer = new InteractionWriter(path, mirror))
            {
                writer.Submit("start", true);
                Check(mirror.Entered.Wait(2000), "worker did not start");
                try
                {
                    for (int i = 0; i < 500; i++) writer.Submit("sample", false);
                    Check(writer.Dropped > 0, "queue grew without bound");
                    writer.Submit("select", true);
                    for (int i = 0; i < 100; i++) writer.Submit("change", true);
                }
                finally { mirror.Resume.Set(); }
                writer.Finish("end");
                writer.Finish("duplicate");
                var rows = File.ReadAllLines(path);
                Check(rows[0] == "start" && Array.IndexOf(rows, "select") > 0 &&
                      rows[rows.Length - 1] == "end", "event and terminal reservations");
                Check(writer.Error == null && writer.Dropped + writer.Written == 603, "queue accounting");
                Check(writer.Written == rows.Length && writer.Failed == writer.Written &&
                      writer.Sent == 0 && mirror.Disposed, "mirror failure broke local capture");
                Console.WriteLine($"PASS bounded writer: rows={rows.Length} dropped={writer.Dropped} mirrorFailures={writer.Failed}");
            }
            using (var conflict = new InteractionWriter(path, null))
            {
                conflict.Submit("start", true);
                conflict.Finish("end");
                Check(conflict.Error != null && conflict.Written == 0, "file conflict not reported");
                Check(File.ReadAllLines(path).Length > 2, "previous file overwritten");
            }
            Console.WriteLine("PASS file conflict, no overwrite and idempotent finish");
        }
        finally { File.Delete(path); }
    }
}
