#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using RoomXR;

// Exercise the same managed child, real Office0 file, socket and two GPU
// upload plans without opening Unity. Model the contents of both GPU buffers.
internal static class OfficeLoopback
{
    sealed class BufferImage
    {
        readonly StreamUploadPlan plan = new StreamUploadPlan();
        float[] centers = Array.Empty<float>();
        byte[] packed = Array.Empty<byte>();
        public int Apply(GaussianFrame frame)
        {
            if (centers.Length < frame.Count * 4)
            {
                int size = 16384;
                while (size < frame.Count) size *= 2;
                centers = new float[size * 4];
                packed = new byte[size * 72];
                plan.Invalidate();
            }
            plan.Prepare(frame);
            int copied = 0;
            while (!plan.Done)
            {
                var (at, count) = plan.Next(24576);
                if (count < 1 || count > 24576) throw new Exception("upload budget");
                Array.Copy(frame.Centers, at * 4, centers, at * 4, count * 4);
                Array.Copy(frame.Packed, at * 72, packed, at * 72, count * 72);
                copied += count;
            }
            if (copied != plan.Changed ||
                !centers.AsSpan(0, frame.Count*4).SequenceEqual(frame.Centers.AsSpan(0, frame.Count*4)) ||
                !packed.AsSpan(0, frame.Count*72).SequenceEqual(frame.Packed.AsSpan(0, frame.Count*72)))
                throw new Exception("incremental buffer diverged at " + frame.Revision);
            plan.Commit(frame);
            return copied;
        }
    }

    static void Main(string[] args)
    {
        string root = Directory.GetCurrentDirectory();
        string dir = Path.Combine(root, "Logs", "OfficeLoopback", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        using var tx = new StreamWriter(Path.Combine(dir, "sender.log")) { AutoFlush = true };
        using var rx = new StreamWriter(Path.Combine(dir, "receiver.log")) { AutoFlush = true };
        void Send(string msg) { lock (tx) tx.WriteLine(msg); }
        void Receive(string msg) { lock (rx) rx.WriteLine(msg); }
        var watch = Stopwatch.StartNew();
        using var sender = new OfficeSimulation(root, args[0], "Assets/Office0/Data/office0.ply",
            "Tools/ExamplePose.json", 150, Send);
        while (sender.Port == 0) { sender.Check(); Thread.Sleep(10); }
        using var client = new GaussianReceiver("127.0.0.1", sender.Port, 400000, n => n <= 64000000, Receive);
        var buffers = new[] { new BufferImage(), new BufferImage() };
        int v = 0, count = 0, applied = 0, mask = 0, total = 0, copied = 0;
        string run = null;
        bool paused = false;
        while (watch.Elapsed.TotalSeconds < 45)
        {
            sender.Check();
            if (client.Error != null) throw new Exception(client.Error);
            var frame = client.Take();
            if (frame == null)
            {
                if (client.Complete && v == client.Revision) break;
                Thread.Sleep(3);
                continue;
            }
            run ??= frame.Session;
            if (frame.Session != run || frame.Revision <= v) throw new Exception("revision or session regressed");
            v = frame.Revision;
            count = frame.Count;
            mask |= 1 << frame.Tag;
            total += count;
            copied += buffers[applied++ % 2].Apply(frame);
            Receive($"apply={v} tag={frame.Tag} count={count}");
            client.Recycle(frame);
            if (!paused && v >= 12)
            {
                paused = true;
                Thread.Sleep(950);
            }
        }
        if (!paused || !client.Complete || v != 33 || v != client.Revision || count != 327508 ||
            client.Coalesced == 0 || mask != 15 || copied >= total) throw new Exception($"final state invalid v={v} count={count} stages={mask} merged={client.Coalesced}");
        Console.WriteLine($"PASS Office0 TCP revision={v} count={count} bytes={client.Bytes} received={client.Received} applied={applied} merged={client.Coalesced} copies={copied}/{total} verified all active bytes after every swap. Logs: {dir}");
    }
}
#endif
