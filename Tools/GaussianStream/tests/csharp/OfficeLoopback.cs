#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using RoomXR;

// Exercise the same managed child, Office0 RGB-D, socket and two GPU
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
        bool train = args.Length == 3;
        var backend = train ? LocalMapper.GpsSlam(args[2], "quick", 0, 98304, false) : LocalMapper.Fusion(9, 20, false);
        using var sender = new LocalMapServer(root, args[0], args[1], Send, 400000, train ? 12 : 20,
            train ? 12 : 4, backend, 0, train ? 38 : 60);
        while (sender.Port == 0) { sender.Check(); Thread.Sleep(10); }
        using var client = new GaussianReceiver("127.0.0.1", sender.Port, 400000, n => n <= 64000000, Receive);
        var buffers = new[] { new BufferImage(), new BufferImage() };
        int v = 0, count = 0, applied = 0, total = 0, copied = 0;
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
            ulong expected = train ? (ulong)Math.Min(37, 12 * frame.Revision) :
                frame.Revision == 1 ? 0 : (ulong)(4 * (frame.Revision-1) - 1);
            if (frame.SourceFrame != expected || frame.SourceUs == ulong.MaxValue)
                throw new Exception("mapping source does not match the RGB-D sequence");
            v = frame.Revision;
            count = frame.Count;
            total += count;
            copied += buffers[applied++ % 2].Apply(frame);
            Receive($"apply={v} tag={frame.Tag} count={count} input={frame.SourceFrame} timestampUs={frame.SourceUs}");
            client.Recycle(frame);
            if (!train && !paused && v >= 4)
            {
                paused = true;
                Thread.Sleep(950);
            }
        }
        if (!client.Complete || client.Partial || v != client.Revision || count < 1000 || copied > total ||
            (train ? v != 4 || applied < 2 : !paused || v != 16 || client.Coalesced == 0))
            throw new Exception($"final state invalid v={v} count={count} merged={client.Coalesced}");
        Console.WriteLine($"PASS Office0 {backend.Name} TCP revision={v} count={count} bytes={client.Bytes} received={client.Received} applied={applied} merged={client.Coalesced} copies={copied}/{total} verified all active bytes after every swap. Logs: {dir}");
    }
}
#endif
