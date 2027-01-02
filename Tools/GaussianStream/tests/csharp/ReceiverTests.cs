#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using RoomXR;

// Deliberately independent wire writer: no calls to the decoder to construct
// fixtures. Only loopback on ephemeral ports, even for the retry tests.
internal static class ReceiverTests
{
    const string A = "0123456789abcdef0123456789abcdef", B = "fedcba9876543210fedcba9876543210";
    static readonly float[] Pose = { 1, 2, 3, 0, 0, 1, 0, 1, 0, 4, 5, 6, 0, -.5f, 1 };
    static int rejected;

    static void Check(bool ok, string why)
    {
        if (!ok) throw new Exception(why);
    }

    static void Wait(Func<bool> done, string why, int ms = 4000)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > ms) throw new TimeoutException(why);
            Thread.Sleep(2);
        }
    }

    static byte[] Packet(string session, int kind, int revision, int tag = 0,
                         params (uint id, int count, float x)[] blocks)
    {
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write(new byte[] { 71, 83, 80, 49 });
        w.Write((ushort)kind);
        w.Write((ushort)tag);
        for (int i = 0; i < 32; i += 2) w.Write(Convert.ToByte(session.Substring(i, 2), 16));
        w.Write(revision);
        w.Write(kind == 1 ? 0 : kind == 2 ? revision - 1 : revision);
        w.Write(blocks.Length);
        w.Write(0);
        if (kind == 1) foreach (var v in Pose) w.Write(v);
        foreach (var b in blocks)
        {
            w.Write(b.id);
            w.Write(b.count);
            for (int i = 0; i < b.count; i++)
            {
                w.Write(b.x + i); w.Write(-b.x); w.Write(-3f); w.Write(.25f);
            }
            for (int i = 0; i < b.count; i++)
            {
                foreach (ushort half in new ushort[] { 0x3c00, 0xb400, 0, 0x3a00, 0, 0x3800 }) w.Write(half);
                for (int k = 0; k < 27; k++) w.Write((ushort)(0x3600 + i + k));
                w.Write((ushort)0); w.Write((ushort)0x4000); w.Write((ushort)0);
            }
        }
        s.Position = 36;
        w.Write((int)s.Length - 40);
        return s.ToArray();
    }

    static byte[] Set(byte[] source, int offset, int value)
    {
        var copy = (byte[])source.Clone();
        Buffer.BlockCopy(BitConverter.GetBytes(value), 0, copy, offset, 4);
        return copy;
    }

    static GaussianProtocol.Map Decode(GaussianProtocol decoder, byte[] raw, GaussianProtocol.Map map = null)
    {
        using var stream = new MemoryStream(raw);
        var h = decoder.ReadHeader(stream);
        var result = decoder.ReadUpdate(stream, h, map);
        Check(stream.Position == raw.Length, "not all bytes consumed");
        return result;
    }

    static void Range(GaussianFrame frame, int slot, uint id, int at, int n, int changed)
    {
        var b = frame.Ranges[slot];
        Check(slot < frame.BlockCount && b.Id == id && b.Start == at && b.Count == n && b.Revision == changed,
              $"wrong range {slot} at revision {frame.Revision}");
    }

    static void DecodeCases()
    {
        var p = new GaussianProtocol(4, null, () => false);
        var snap = Packet(A, 1, 5, 0, (uint.MaxValue, 2, 2), (0, 1, -8));
        var m = Decode(p, snap);
        var f = p.Flatten(m, null);
        Check(f.Session == A && f.Count == 3 && f.BlockCount == 2 && f.Revision == 5 && f.Tag == 0 &&
              f.Centers[0] == -8 && f.Centers[5] == -2 && f.Centers[8] == 3 && f.Centers[11] == .25f &&
              f.Min[0] == -8 && f.Max[0] == 3 && f.Min[1] == -2 && f.Max[1] == 8 && f.Max[2] == -3,
              "UUID order, stride, orientation or bounds");
        for (int i = 0; i < 15; i++) Check(f.Pose[i] == Pose[i], "pose order");
        for (int i = 0; i < 144; i++) Check(f.Packed[72 + i] == snap[140 + i], "packed bytes changed");
        Range(f, 0, 0, 0, 1, 5);
        Range(f, 1, uint.MaxValue, 1, 2, 5);
        f.Pose[0] = 100;
        f.Centers[4] = 200;
        var edit = Decode(p, Packet(A, 2, 6, 1, (4, 2, 6), (0, 0, 0)), m);
        var g = p.Flatten(edit, f);
        Range(g, 0, 4, 0, 2, 6);
        Range(g, 1, uint.MaxValue, 2, 2, 5);
        Check(g == f && g.Pose[0] == 1 && g.Centers[8] == 2 && g.Max[0] == 7 && g.Min[0] == 2,
              "recycled bounds or packet alias");
        var next = Decode(p, Packet(A, 2, 7, 2, (4, 1, -1)), edit);
        g = p.Flatten(next, g);
        Range(g, 0, 4, 0, 1, 7);
        Range(g, 1, uint.MaxValue, 1, 2, 5);
        Check(g.Count == 3 && g.Max[0] == 3 && g.Min[0] == -1, "stale extrema");
        g = p.Flatten(Decode(p, Packet(A, 1, 11, 0, (4, 1, 0)), next), g);
        Range(g, 0, 4, 0, 1, 11);
        Check(g.Count == 1 && g.BlockCount == 1, "snapshot failed to replace all blocks");
        Console.WriteLine("PASS UUID, raw SH2, pose, bounds, range offsets/revisions, add/delete/replace and snapshot reset");

        void Reject(byte[] data)
        {
            try { Decode(p, data, m); }
            catch (InvalidDataException) { rejected++; return; }
            catch (EndOfStreamException) { rejected++; return; }
            throw new Exception("accepted bad packet #" + (rejected + 1));
        }
        foreach (int length in new[] { 0, 19, 39, 40, 50, 102, 108, 139, snap.Length - 1 })
            Reject(snap.AsSpan(0, length).ToArray());
        var one = Packet(A, 1, 5, 0, (1, 1, 1));
        foreach (var (off, bad) in new[] {
            (0, 0), (4, 5), (4, 1 | (4 << 16)), (24, 0), (24, -1), (28, 1),
            (32, -1), (32, 0), (32, 65537), (36, -1), (36, 155), (36, 244),
            (40, 0x7f800000), (60, 0), (96, 0x7fc00000), (96, 0), (104, -1), (104, 0), (104, int.MaxValue),
            (108, 0x7f800000), (120, 0x7fc00000), (120, 0x40000000), (124, 0xbc00),
            (126, 0x7c00), (136, 0x7e00), (190, 1), (192, 0xfc00), (192, 0x10000) })
            Reject(Set(one, off, bad));
        Reject(Packet(new string('0', 32), 1, 1, 0, (1, 1, 1)));
        Reject(Packet(A, 1, 6, 0, (2, 1, 2), (2, 1, 3)));
        Reject(Packet(A, 1, 6, 0, (2, 0, 2), (1, 2, 3)));
        Reject(Packet(A, 1, 6, 0, (2, 5, 2)));
        Reject(Packet(B, 2, 6, 1, (2, 1, 4)));
        Reject(Packet(A, 2, 7, 1, (2, 1, 4)));
        Reject(Packet(A, 2, 6));
        Reject(Packet(A, 2, 6, 0, (0, 0, 0), (uint.MaxValue, 0, 0)));
        Reject(Packet(A, 2, 6, 0, (0, 1, 4), (0, 0, 0)));
        Reject(Packet(A, 2, 6, 0, (0, 1, 4), (7, 0, 0)));
        Reject(Packet(A, 2, 6, 0, (2, 2, 4)));
        Reject(Set(Packet(A, 2, 6, 1, (1, 1, 1)), 28, 1));
        void BadControl(byte[] packet)
        {
            using var stream = new MemoryStream(packet);
            try { p.ReadHeader(stream); }
            catch (InvalidDataException) { rejected++; return; }
            throw new Exception("accepted invalid control");
        }
        foreach (int kind in new[] { 3, 4 })
        {
            BadControl(Set(Packet(A, kind, 5), 28, 0));
            BadControl(Set(Packet(A, kind, 5), 32, 1));
            BadControl(Set(Packet(A, kind, 5), 36, 1));
        }
        BadControl(Packet(A, 3, 5, 1));
        BadControl(V2(Packet(A, 3, 5, 2), 5));
        BadControl(V2(Packet(A, 4, 5, 1), 5));
        var original = p.Flatten(m, null);
        Range(original, 1, uint.MaxValue, 1, 2, 5);
        Check(original.Count == 3 && original.Centers[0] == -8, "failed transaction mutated base");
        Console.WriteLine($"PASS {rejected} malformed, truncated or invalid transactions rejected atomically");

        long requested = 0;
        var capped = new GaussianProtocol(4_000_000, n => { requested = n; return false; }, () => false);
        var limit = Set(one, 36, 68 + 88 * 4_000_000);
        try { Decode(capped, limit); throw new Exception("guard bypassed"); }
        catch (InvalidOperationException) { Check(requested >= 352000000, "underbudgeted allocation"); }
        requested = 0;
        try { Decode(capped, Set(limit, 36, 68 + 88 * 4_000_001)); throw new Exception("limit bypassed"); }
        catch (InvalidDataException) { Check(requested == 0, "oversized header reached allocator"); }
        Console.WriteLine("PASS 4,000,000-point header guard and over-limit rejection without large allocations");
    }

    static void Growth()
    {
        int checks = 0;
        var decoder = new GaussianProtocol(1000, n => { checks++; return true; }, () => false);
        GaussianFrame f = null;
        int rev = 0;
        foreach (var (count, capacity) in new[] { (256, 256), (257, 384), (380, 384), (385, 576),
                                                  (577, 864), (901, 1000), (1000, 1000), (1, 1000) })
        {
            var m = Decode(decoder, Packet(A, 1, ++rev, 0, (42, count, -4)));
            f = decoder.Flatten(m, f);
            Check(f.Packed.Length == capacity * 72 && f.Centers.Length == capacity * 4 &&
                  f.Count == count && f.Min[0] == -4 && f.Max[0] == count - 5, "invalid capped growth");
        }
        Check(checks == 13, "unexpected buffer allocations");
        Console.WriteLine("PASS 8 map sizes, 5 geometry allocations, capacity=256/384/576/864/1000, reused after shrink");
    }

    sealed class Peer : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly List<string> logs = new List<string>();
        readonly int main = Thread.CurrentThread.ManagedThreadId;
        TcpClient server;
        public readonly GaussianReceiver Rx;
        public long Sent;
        public bool WrongThread;

        public Peer(Func<long, bool> guard = null)
        {
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Rx = new GaussianReceiver("127.0.0.1", port, 1_000_000, guard, line => {
                lock (logs)
                {
                    if (Thread.CurrentThread.ManagedThreadId == main) WrongThread = true;
                    logs.Add(line);
                }
            });
            Accept();
        }

        public int Lines(string fragment)
        {
            lock (logs) return logs.FindAll(s => s.Contains(fragment)).Count;
        }

        public void Until(Func<bool> condition, string why)
        {
            Wait(() => condition() || Rx.Error != null, why);
            Check(Rx.Error == null, why + " " + Rx.Error);
        }

        public void Accept()
        {
            server?.Close();
            Until(listener.Pending, "accept");
            server = listener.AcceptTcpClient();
            server.NoDelay = true;
            server.SendTimeout = 2000;
        }

        public void Drop() => server.Close();

        public void Send(byte[] packet, int fragment = int.MaxValue)
        {
            for (int pos = 0; pos < packet.Length;)
            {
                int n = Math.Min(fragment, packet.Length - pos);
                server.GetStream().Write(packet, pos, n);
                Sent += n;
                pos += n;
            }
        }

        public GaussianFrame Take()
        {
            GaussianFrame f = null;
            Until(() => (f = Rx.Take()) != null, "no complete frame");
            Check(f.ReadyMs > 0 && f.ReadyMs <= GaussianProtocol.NowMs, "wrong timestamp units");
            return f;
        }

        public void Dispose()
        {
            Rx.Dispose();
            server?.Close();
            listener.Stop();
        }
    }

    static void SlowConsumer()
    {
        int guards = 0;
        using var s = new Peer(n => { Interlocked.Increment(ref guards); return n > 0 && n < 1_000_000; });
        var r = s.Rx;
        s.Send(Packet(A, 1, 1, 0, (5, 1, -2)), 3);
        s.Send(Packet(A, 4, 1));
        s.Send(Packet(A, 2, 2, 1, (6, 1, 2)));
        s.Send(Packet(A, 2, 2, 3, (6, 1, 999))); // replay with different contents
        s.Send(Packet(A, 1, 1, 0, (7, 1, 999)));
        s.Send(Packet(A, 2, 3, 2, (5, 2, 3)));
        s.Send(Packet(A, 2, 4, 3, (6, 0, 0), (1, 1, 8)));
        s.Until(() => r.Revision == 4, "paused consumer");
        Check(guards == 4 && s.Lines("flatten ") == 0 && r.Received == 4 && r.Coalesced == 3 &&
              !r.Complete && r.Session == A && r.Bytes == s.Sent && s.Lines("reason=stale") == 2,
              "unrequested flatten, stale packet or control counted");
        var first = s.Take();
        Range(first, 0, 1, 0, 1, 4);
        Range(first, 1, 5, 1, 2, 3);
        Check(first.Tag == 3 && first.Count == 3 && first.Centers[0] == 8 && first.Centers[8] == 4,
              "coalescing lost a delta dependency");
        s.Send(Packet(A, 2, 5, 1, (8, 1, 3)));
        var second = s.Take();
        Check(first != second && first.Revision == 4 && second.Revision == 5 && first.Count == 3,
              "outstanding consumer buffer overwritten");
        var packed = first.Packed;
        var centers = first.Centers;
        var ranges = first.Ranges;
        r.Recycle(first); r.Recycle(first); r.Recycle(null);
        int before = guards;
        s.Send(Packet(A, 2, 6, 3, (1, 1, -3)));
        var third = s.Take();
        Check(third.Packed == packed && third.Centers == centers && third.Ranges == ranges &&
              third.Centers[0] == -3 && second.Centers[0] == 8 && guards == before + 1,
              "return did not reuse geometry and range arrays or corrupted a held frame");
        r.Recycle(second);
        r.Recycle(third);
        for (int rev = 7; rev <= 38; rev++) s.Send(Packet(A, 2, rev, 2, ((uint)rev + 100, 1, rev)));
        s.Send(Packet(A, 3, 38));
        s.Until(() => r.Complete, "completed while paused");
        var final = r.Take();
        Check(final != null && final.Revision == 38 && final.Count == 36 && final.BlockCount == 35 &&
              r.Received == 38 && r.Coalesced == 34 && r.Bytes == s.Sent && r.Take() == null &&
              !s.WrongThread && s.Lines("flatten ") == 4 && s.Lines("revision=4 base=3 tag=3") == 1,
              "final retention, accounting or log mismatch");
        Range(final, 1, 5, 1, 2, 3);
        Range(final, 34, 138, 35, 1, 38);
        r.Recycle(final);
        Console.WriteLine($"PASS fragmented TCP, stale/heartbeat, slow consumer, reuse, received={r.Received} " +
                          $"coalesced={r.Coalesced} flattened=4 final={r.Revision} bytes={r.Bytes}");
    }

    static void Recovery()
    {
        using var s = new Peer();
        var r = s.Rx;
        s.Send(Packet(A, 1, 4, 0, (2, 1, 2), (3, 1, 3)));
        var original = s.Take();
        byte[] torn = Packet(A, 2, 5, 1, (2, 1, 12), (3, 1, 13));
        s.Send(torn.AsSpan(0, torn.Length - 1).ToArray());
        s.Drop();
        s.Until(() => s.Lines("GSP retry=") == 1, "read did not notice EOF");
        Check(r.Revision == 4 && r.Received == 1 && r.Session == A && r.Take() == null &&
              original.Centers[0] == 2 && original.Centers[4] == 3 && r.Bytes == s.Sent, "torn delta escaped");
        s.Accept();
        s.Send(Packet(A, 1, 4, 0, (1, 1, 40))); // equal cursor, retain the committed map
        s.Send(Packet(A, 2, 5, 2, (3, 1, -5)));
        var recovered = s.Take();
        Check(recovered.Revision == 5 && recovered.Centers[0] == 2 && recovered.Centers[4] == -5 &&
              r.Received == 2 && r.Coalesced == 0, "equal snapshot reset base or was counted twice");
        Range(recovered, 0, 2, 0, 1, 4);
        Range(recovered, 1, 3, 1, 1, 5);
        r.Recycle(recovered);

        // A missing revision must cause a reconnect. The new connection must
        // start with a snapshot even if a delta has the expected base.
        s.Send(Packet(A, 2, 7, 1, (5, 1, 0)));
        s.Until(() => s.Lines("delta gap") == 1, "gap did not request resync");
        s.Accept();
        s.Send(Packet(A, 2, 6, 1, (3, 1, 6)));
        s.Until(() => s.Lines("snapshot required") == 1, "new TCP stream inherited cursor");
        s.Accept();
        s.Send(Packet(A, 1, 9, 0, (10, 1, 9)));
        s.Until(() => r.Revision == 9, "gap recovery snapshot");
        s.Send(Packet(B, 2, 10, 1, (1, 1, 10)));
        s.Until(() => s.Lines("snapshot required") == 2, "foreign incremental data");
        Check(r.Session == A && r.Revision == 9 && r.Received == 3 && !r.Complete,
              "foreign stream changed committed session");
        s.Accept();
        var fresh = Set(Packet(B, 1, 1, 0, (11, 1, -9)), 40, BitConverter.SingleToInt32Bits(7f));
        long before = r.Bytes;
        s.Send(fresh.AsSpan(0, fresh.Length - 1).ToArray());
        s.Until(() => r.Bytes == before + fresh.Length - 1, "snapshot in flight");
        Check(r.Session == A && r.Revision == 9, "partial snapshot published");
        s.Send(new[] { fresh[fresh.Length - 1] });
        s.Until(() => r.Session == B && r.Revision == 1, "new session");
        s.Send(Packet(A, 1, 10, 0, (9, 1, 90)));
        s.Until(() => s.Lines("retired session") == 1, "old session admitted");
        s.Accept();
        s.Send(Packet(B, 1, 1, 0, (11, 1, -9)));
        s.Send(Packet(B, 3, 1));
        s.Until(() => r.Complete, "second session did not finish");
        var final = r.Take();
        Check(final != null && final.Session == B && final.Revision == 1 && final.Count == 1 &&
              final.Pose[0] == 7 && final.Centers[0] == -9 && r.Received == 4 && r.Coalesced == 1 &&
              original.Session == A && original.Centers[0] == 2 && s.Lines("upstreamSkipped=3") == 1,
              "retired map, mixed pose, missing merge or mutation");
        r.Recycle(original);
        r.Recycle(final);
        Console.WriteLine($"PASS EOF mid-edit, reconnect, equal snapshot, gap, foreign delta, retired session, final session={r.Session} v={r.Revision}");
    }

    static void Pressure()
    {
        using var busy = new ManualResetEvent(false);
        using var release = new ManualResetEvent(false);
        int allocations = 0;
        long building = 0, overlapping = 0;
        using var s = new Peer(n => {
            int call = Interlocked.Increment(ref allocations);
            if (call == 2)
            {
                building = n;
                busy.Set();
                return release.WaitOne(4000);
            }
            if (call == 3) overlapping = n;
            return true;
        });
        var r = s.Rx;
        s.Send(Packet(A, 1, 1, 0, (1, 1, 1)));
        s.Until(() => r.Revision == 1, "pressure seed");
        Check(r.Take() == null && busy.WaitOne(2000), "worker did not begin requested build");
        try
        {
            for (int i = 2; i <= 8; i++) s.Send(Packet(A, 2, i, 1, ((uint)i, 1, i)));
            s.Until(() => r.Revision == 8, "updates blocked behind requested frame");
            Check(r.Take() == null, "exposed unbuilt frame");
            Check(building > 0 && overlapping >= building + 88, "concurrent reservations both spent the same headroom");
        }
        finally { release.Set(); }
        s.Until(() => s.Lines("flatten ") >= 1, "blocked build failed");
        s.Send(Packet(A, 2, 9, 1, (9, 1, 9)));
        s.Until(() => r.Revision == 9, "fast update after build");
        var first = r.Take();
        Check(first != null && first.Revision == 1 && first.Count == 1 && r.Coalesced == 7,
              "requested same-session frame starved by newer arrivals");
        r.Recycle(first);

        // A sender outruns every consumer poll, both during and after flatten.
        for (int rev = 9; rev <= 16; rev++)
        {
            Check(r.Take() == null, "unexpected unrequested frame");
            int expected = rev - 7;
            s.Until(() => s.Lines("flatten ") == expected, "requested build");
            s.Send(Packet(A, 2, rev + 1, 1, ((uint)rev + 1, 1, rev + 1)));
            s.Until(() => r.Revision == rev + 1, "ready slot under pressure");
            var f = r.Take();
            Check(f != null && f.Revision == rev && f.Count == rev, "starved at " + rev);
            r.Recycle(f);
        }
        Check(r.Take() == null, "expected lazy v17");
        s.Until(() => s.Lines("flatten ") == 10, "build before pause");
        for (int i = 18; i <= 21; i++) s.Send(Packet(A, 2, i, 1, ((uint)i, 1, i)));
        s.Until(() => r.Revision == 21, "paused consumer");
        Thread.Sleep(330);
        var resumed = s.Take();
        Check(resumed.Revision == 21 && resumed.Count == 21 && s.Lines("flatten ") <= 11,
              "resume delivered stale ready frame or rebuilt while paused");
        r.Recycle(resumed);
        s.Send(Packet(A, 2, 22, 2, (1, 1, -22)));
        Check(r.Take() == null, "expected lazy v22");
        s.Until(() => s.Lines("flatten ") == 12, "build before terminal");
        s.Send(Packet(A, 2, 23, 3, (1, 1, -23)));
        s.Send(Packet(A, 3, 23));
        s.Until(() => r.Complete, "pressure completion");
        var last = r.Take();
        Check(last != null && last.Revision == 23 && last.Centers[0] == -23 && r.Received == 23 &&
              r.Coalesced == 12 && r.Take() == null, "stale ready beat final or counts diverged");
        r.Recycle(last);
        Console.WriteLine("PASS high pressure received=23 delivered=11 coalesced=12 resume=21 final=23");
    }

    static void RacingBuild(bool switchSession)
    {
        using var blocked = new ManualResetEvent(false);
        using var release = new ManualResetEvent(false);
        int allocations = 0;
        using var s = new Peer(n => {
            if (Interlocked.Increment(ref allocations) == 2)
            {
                blocked.Set();
                if (!release.WaitOne(4000)) return false;
            }
            return true;
        });
        var r = s.Rx;
        s.Send(Packet(A, 1, 1, 0, (1, 1, 4)));
        s.Until(() => r.Revision == 1, "first map");
        Check(r.Take() == null && blocked.WaitOne(2000), "lazy flatten not dispatched");
        try
        {
            if (switchSession) s.Send(Packet(B, 1, 1, 0, (4, 1, 9)));
            string session = switchSession ? B : A;
            s.Send(Packet(session, 2, 2, 2, (1, 1, -6)));
            s.Send(Packet(session, 3, 2));
            s.Until(() => s.Lines("GSP complete ") == 1, "reader blocked by builder");
            Check(r.Take() == null && r.Session == session && r.Revision == 2, "staging buffer leaked");
        }
        finally { release.Set(); }
        s.Until(() => r.Complete, "race final");
        var f = r.Take();
        Check(f != null && f.Session == (switchSession ? B : A) && f.Count == (switchSession ? 2 : 1) &&
              f.Revision == 2 && f.Centers[0] == -6 && (!switchSession || f.Centers[4] == 9) &&
              r.Take() == null && r.Coalesced == r.Received - 1 && s.Lines("current=False") == 1,
              "old in-flight build superseded final");
        r.Recycle(f);
        Console.WriteLine($"PASS completion while an old background build was stalled, switchSession={switchSession}");
    }

    static void SessionWhileReady()
    {
        using var s = new Peer();
        var r = s.Rx;
        s.Send(Packet(A, 1, 25, 0, (42, 1, 25)));
        Check(r.Take() == null, "unexpected initial frame");
        s.Until(() => s.Lines("flatten ") == 1, "awaiting first ready slot");
        s.Send(Packet(A, 2, 26, 1, (43, 1, 26)));
        s.Send(Packet(B, 1, 1, 0, (42, 1, 1)));
        s.Until(() => r.Session == B && r.Revision == 1, "live session change");
        var fresh = s.Take();
        Check(fresh.Session == B && fresh.Revision == 1 && fresh.Count == 1 && fresh.Centers[0] == 1 &&
              r.Coalesced == 2 && !r.Complete, "stale ready or pending map survived session change");
        Range(fresh, 0, 42, 0, 1, 1);
        r.Recycle(fresh);
        s.Send(Packet(B, 3, 2));
        s.Until(() => s.Lines("control revision mismatch") == 1, "completion cursor not checked");
        Check(!r.Complete && r.Session == B && r.Revision == 1, "wrong final revision acknowledged");
        s.Accept();
        s.Send(Packet(B, 1, 1, 0, (42, 1, 1)));
        s.Send(Packet(B, 3, 1));
        s.Until(() => r.Complete, "correct terminal cursor");
        Check(r.Received == 3 && r.Take() == null, "already handed-off final was repeated");
        Console.WriteLine("PASS session reset drops ready and pending maps, wrong completion resyncs without duplicate delivery");
    }

    static void SlowPoll()
    {
        using var s = new Peer();
        var r = s.Rx;
        s.Send(Packet(A, 1, 1, 0, (1, 1, 1)));
        Check(r.Take() == null, "expected lazy initial request");
        s.Until(() => s.Lines("flatten ") == 1, "initial build");
        s.Send(Packet(A, 2, 2, 2, (2, 1, 2)));
        s.Until(() => r.Revision == 2, "resume target");
        Thread.Sleep(310);
        Check(r.Take() == null, "resume returned old v1");
        s.Until(() => s.Lines("flatten ") == 2, "resume build");
        s.Send(Packet(A, 2, 3, 3, (3, 1, 3)));
        s.Until(() => r.Revision == 3, "newer update");
        Thread.Sleep(310);
        var f = r.Take();
        Check(f != null && f.Revision == 2 && f.Count == 2 && r.Coalesced == 1,
              "slow polling repeatedly cancelled its own catch-up request");
        r.Recycle(f);
        s.Send(Packet(A, 3, 3));
        s.Until(() => r.Complete, "last poll");
        Check(r.Take()?.Revision == 3 && r.Take() == null, "last update lost");
        Console.WriteLine("PASS slow polling across consecutive 310 ms gaps still delivers requested catch-up and final");
    }

    static void Failures()
    {
        foreach (int deny in new[] { 1, 2 })
        {
            int calls = 0;
            using var s = new Peer(n => Interlocked.Increment(ref calls) != deny);
            s.Send(Packet(A, 1, 1, 0, (1, 1, 0)));
            if (deny == 2) s.Rx.Take();
            Wait(() => s.Rx.Error != null, "guard rejection");
            Check(s.Rx.Error.Contains("内存不足") && s.Rx.Received == deny - 1 && !s.Rx.Complete &&
                  s.Rx.Take() == null && calls == deny && (deny != 1 || s.Rx.Bytes == 40),
                  "memory denial leaked frame or retried");
        }
        using (var s = new Peer())
        {
            s.Send(Packet(A, 1, 1, 0, (2, 1, 7)));
            var first = s.Take();
            s.Send(Packet(A, 2, 2, 3, (2, 1, 6), (2, 1, 8)));
            Wait(() => s.Rx.Error != null, "duplicate ID over TCP");
            Check(!s.Rx.Complete && s.Rx.Revision == 1 && s.Rx.Take() == null && first.Centers[0] == 7,
                  "damaged update modified held frame");
        }
        Console.WriteLine("PASS block and frame memory denial, fatal malformed update, retained last consumer frame");
    }

    static void Cancel()
    {
        long worst = 0;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            for (int i = 0; i < 12; i++)
            {
                using var connecting = new GaussianReceiver("127.0.0.1", port, 32, null, null);
                if (i % 3 == 1) Thread.Yield();
                if (i % 3 == 2) Thread.Sleep(1);
                var elapsed = Stopwatch.StartNew();
                connecting.Dispose();
                worst = Math.Max(worst, elapsed.ElapsedMilliseconds);
                Check(connecting.Error == null && !connecting.Complete && connecting.Take() == null,
                      "disposal raced connection startup");
            }
        }
        finally { listener.Stop(); }
        foreach (int cut in new[] { 0, 20, 130, -1 })
        {
            using var s = new Peer();
            if (cut < 0)
            {
                s.Drop();
                s.Until(() => s.Lines("GSP retry=") == 1, "retry delay");
            }
            else
            {
                s.Send(Packet(A, 1, 1, 0, (1, 1, 1)).AsSpan(0, cut).ToArray());
                s.Until(() => s.Lines("connected ") == 1 && s.Rx.Bytes == cut, "partial packet");
            }
            var clock = Stopwatch.StartNew();
            s.Rx.Dispose();
            s.Rx.Dispose();
            worst = Math.Max(worst, clock.ElapsedMilliseconds);
            Check(s.Rx.Error == null && s.Rx.Take() == null && !s.Rx.Complete && worst < 650, "cancel blocked");
        }
        Console.WriteLine($"PASS cancel connect/idle/header/payload/backoff and dispose twice, worst={worst}ms");
    }

    static void Exhaust()
    {
        using var s = new Peer();
        s.Drop();
        for (int i = 0; i < 5; i++)
        {
            s.Accept();
            s.Drop();
        }
        Wait(() => s.Rx.Error != null, "unbounded reconnect");
        Check(s.Lines("GSP retry=") == 5 && s.Rx.Received == 0 && !s.Rx.Complete &&
              s.Rx.Error.Contains("重连"), "wrong retry count");
        Console.WriteLine("PASS repeated EOF stops after 5 retries without progress");
    }

    static void CameraBeforeMap()
    {
        using var s = new Peer();
        s.Send(Packet(A, 4, 0));
        s.Until(() => s.Rx.VideoSession == A, "missing camera session");
        Check(s.Rx.Revision == 0 && s.Rx.Received == 0 && s.Rx.Take() == null, "heartbeat became geometry");
        s.Send(Packet(A, 1, 1, 0, (1, 2, 1)));
        s.Send(Packet(A, 3, 1));
        s.Until(() => s.Rx.Complete, "first map after camera timeout");
        Check(s.Rx.FinalSourceFrame == ulong.MaxValue, "GSP1 has no source ID");
        var first = s.Take();
        Check(first.Session == s.Rx.VideoSession && first.Count == 2, "image/map session mismatch");
        s.Rx.Recycle(first);
        Console.WriteLine("PASS session announcement, video before first pose, matching first map");
    }

    static void ConfiguredLimit()
    {
        var decoder = new GaussianProtocol(3, null, () => false);
        var first = Decode(decoder, Packet(A, 1, 1, 0, (1, 3, 5)));
        Check(first.Count == 3, "equal limit");
        foreach (var raw in new[] { Packet(A, 1, 2, 0, (1, 4, 5)), Packet(A, 2, 2, 1, (2, 1, 2)) })
        {
            try { Decode(decoder, raw, first); throw new Exception("accepted more than the chosen point limit"); }
            catch (InvalidDataException e) { Check(e.Message.Contains("上限"), "limit error not actionable"); }
            Check(first.Count == 3 && first.Header.Revision == 1, "over-limit packet mutated previous version");
        }
        var fixedMap = Decode(decoder, Packet(A, 2, 2, 3, (1, 2, 6), (2, 1, 8)), first);
        Check(fixedMap.Count == 3, "atomic replacement counted temporary duplicates");
        Console.WriteLine("PASS configured point limit, exact fit, oversized snapshot/delta and atomic replacement");
    }

    // Independent v2 fixture writer. Input uses the original full 88-byte
    // layout. Selected blocks have only their constant color transmitted.
    static byte[] V2(byte[] v1, int from, params uint[] compact)
    {
        int kind = BitConverter.ToUInt16(v1, 4), count = BitConverter.ToInt32(v1, 32);
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write(v1, 0, 40);
        int pos = 40, points = 0;
        if (count != 0)
        {
            w.Write(1234UL); w.Write(9876543210UL); w.Write(0);
            if (kind == 1) { w.Write(v1, pos, 60); pos += 60; }
        }
        for (int i = 0; i < count; ++i)
        {
            uint id = BitConverter.ToUInt32(v1, pos);
            int n = BitConverter.ToInt32(v1, pos+4);
            points += n;
            bool dc = Array.IndexOf(compact, id) >= 0;
            w.Write(id); w.Write(dc ? n | int.MinValue : n);
            pos += 8;
            w.Write(v1, pos, n*16);
            pos += n*16;
            for (int k = 0; k < n; k++, pos += 72)
            {
                w.Write(v1, pos, dc ? 18 : 72);
                if (dc)
                {
                    w.Write(v1, pos+68, 2);
                    Array.Clear(v1, pos+18, 50);
                }
            }
        }
        s.Position = 3; w.Write((byte)'2');
        s.Position = 28; w.Write(from);
        s.Position = 36; w.Write((int)s.Length - 40);
        if (count > 0) { s.Position = 56; w.Write(points); }
        return s.ToArray();
    }

    static byte[] WithSource(byte[] packet, ulong id, ulong stamp)
    {
        Buffer.BlockCopy(BitConverter.GetBytes(id), 0, packet, 40, 8);
        Buffer.BlockCopy(BitConverter.GetBytes(stamp), 0, packet, 48, 8);
        return packet;
    }

    static void SourceCursor()
    {
        var decoder = new GaussianProtocol(4, null, () => false);
        byte[] Snapshot(string session, int rev, ulong id, ulong stamp) =>
            WithSource(V2(Packet(session, 1, rev, 0, (1, 1, 2)), 0), id, stamp);
        var map = Decode(decoder, Snapshot(A, 1, 10, 500));
        map = Decode(decoder, WithSource(V2(Packet(A, 2, 2, 3, (1, 1, 3)), 1), 10, 500), map);
        map = Decode(decoder, Snapshot(A, 3, ulong.MaxValue, ulong.MaxValue), map);
        Check(map.Header.SourceFrame == ulong.MaxValue, "invented unknown frame");
        foreach (var bad in new[] {
            Snapshot(A, 4, 9, 600), Snapshot(A, 4, 11, 500), Snapshot(A, 4, 10, 600),
            WithSource(V2(Packet(A, 2, 4, 3, (1, 1, 4)), 3), 11, 400),
            Set(Snapshot(A, 4, 11, 600), 60, BitConverter.SingleToInt32Bits(9f)) })
        {
            try { Decode(decoder, bad, map); throw new Exception("inconsistent source accepted"); }
            catch (IOException e) { Check(e.Message.Contains("GSP"), "unexpected read error"); }
        }
        Check(Decode(decoder, Snapshot(A, 4, 13, 600), map).Header.SourceFrame == 13, "valid progress");
        Check(Decode(decoder, Snapshot(B, 1, 0, 0), map).Header.SourceFrame == 0, "fresh clock");
        Console.WriteLine("PASS GSP2 source order, refinements, unknown source, fixed alignment and session reset");
    }

    static void ReconnectCamera()
    {
        using var s = new Peer();
        byte[] first = WithSource(V2(Packet(A, 1, 1, 0, (1, 1, 2)), 0), 10, 500);
        s.Send(first);
        s.Rx.Recycle(s.Take());
        s.Send(WithSource(V2(Packet(A, 2, 2, 1, (1, 1, 3)), 1), 11, 490));
        s.Until(() => s.Lines("source regressed") == 1, "no resync on clock regression");
        Check(s.Rx.Revision == 1 && s.Rx.Received == 1, "regression escaped");
        s.Accept();
        s.Send(V2(Packet(B, 4, 0), 0));
        s.Until(() => s.Rx.VideoSession == B, "camera announcement");
        s.Drop();
        s.Accept();
        s.Send(first);
        s.Send(V2(Packet(A, 3, 1), 1));
        s.Until(() => s.Rx.Complete, "equal snapshot did not resume");
        Check(s.Rx.Session == A && s.Rx.VideoSession == A && s.Rx.Received == 1 &&
              s.Rx.FinalSourceFrame == 10, "stale preview session or duplicate after reconnect");
        Console.WriteLine("PASS clock resync and equal-snapshot reconnect restores matching RGB-D session");
    }

    static void RejectNonfiniteColorChannels()
    {
        var decoder = new GaussianProtocol(4, null, () => false);
        foreach (bool compact in new[] { false, true })
        {
            byte[] full = Packet(A, 1, 1, 0, (1, 2, 1));
            byte[] raw = compact ? V2(full, 0, 1) : V2(full, 0);
            const int packedStart = 40 + 20 + 60 + 8 + 2 * 16;
            int stride = compact ? 10 : 36;
            int channels = compact ? 3 : 27;
            for (int i = 0; i < 2; i++)
            for (int channel = 0; channel < channels; channel++)
            {
                var invalid = (byte[])raw.Clone();
                int at = packedStart + (i * stride + 6 + channel) * 2;
                ushort value = i == 0 ? (ushort)0xfc00 : (ushort)0x7e01;
                Buffer.BlockCopy(BitConverter.GetBytes(value), 0, invalid, at, 2);
                try { Decode(decoder, invalid); throw new Exception("accepted invalid SH channel " + channel); }
                catch (InvalidDataException e) { Check(e.Message.Contains("non-finite SH"), "wrong channel check"); }
            }
        }
        Console.WriteLine("PASS all RGB channels in compact and full blocks reject infinity and NaN");
    }

    static void CompactCases(bool offline)
    {
        var decoder = new GaussianProtocol(4, null, () => false);
        byte[] full = Packet(A, 1, 1, 0, (1, 2, 8), (2, 1, 31));
        var snap = V2(full, 0, 1);
        var expected = decoder.Flatten(Decode(decoder, full), null);
        var first = Decode(decoder, snap);
        var dirty = decoder.Flatten(Decode(decoder, Packet(B, 1, 2, 0, (9, 3, 12))), null);
        var got = decoder.Flatten(first, dirty);
        Check(got.Packed.AsSpan().SequenceEqual(expected.Packed) &&
              got.Centers.AsSpan().SequenceEqual(expected.Centers) && got.SourceFrame == 1234 &&
              got.SourceUs == 9876543210UL, "lossless mixed SH data or source mismatch");
        var change = V2(Packet(A, 2, 6, 3, (1, 0, 0), (3, 2, 10)), 1, 3);
        var changed = decoder.Flatten(Decode(decoder, change, first), null);
        Check(changed.Count == 3 && changed.Centers[0] == 31 && changed.Centers[4] == 10, "merged edit");
        Range(changed, 0, 2, 0, 1, 1);
        Range(changed, 1, 3, 1, 2, 6);
        foreach (var bad in new[] {
            Set(snap, 56, 4), Set(snap, 56, -1), Set(snap, 56, int.MaxValue),
            Set(snap, 124, 2), Set(snap, 124, int.MinValue), Set(snap, 36, 16),
            Set(snap, 176, 0x7c000000), Set(snap, 160, 0x7c00),
            Set(change, 28, 2), Set(change, 28, 6), Set(change, 64, int.MinValue),
            change.AsSpan(0, change.Length-1).ToArray() })
        {
            try { Decode(decoder, bad, first); throw new Exception("accepted bad GSP2"); }
            catch (InvalidDataException) { }
            catch (EndOfStreamException) { }
        }
        Check(first.Header.Revision == 1 && first.Count == 3, "bad GSP2 mutated base");
        if (offline)
        {
            Console.WriteLine("PASS GSP2 in-memory mixed blocks, reuse, source time and cumulative edits");
            return;
        }
        using var peer = new Peer();
        peer.Send(snap, 3);
        var f = peer.Take();
        peer.Rx.Recycle(f);
        peer.Send(snap, 5);
        peer.Send(change, 7);
        var latest = peer.Take();
        Check(latest.Revision == 6 && latest.Count == 3 && latest.SourceFrame == 1234, "skip stale GSP2");
        peer.Rx.Recycle(latest);
        peer.Send(change.AsSpan(0, 64).ToArray());
        peer.Drop();
        peer.Accept();
        peer.Send(V2(Packet(A, 1, 9, 0, (44, 1, 71)), 0, 44), 4);
        peer.Send(V2(Packet(A, 3, 9, 1), 9));
        var final = peer.Take();
        peer.Until(() => peer.Rx.Complete, "GSP2 complete");
        Check(peer.Rx.FinalSourceFrame == final.SourceFrame && peer.Rx.FinalSourceFrame == 1234,
              "final preview target after reconnect");
        Check(peer.Rx.Partial && final.Revision == 9 && final.Count == 1 && final.Centers[0] == 71 && peer.Rx.Received == 3,
              "GSP2 reconnect final");
        peer.Rx.Recycle(final);
        Console.WriteLine("PASS GSP2 mixed DC/SH2 exact bytes, cleared reuse, source time, malformed sizes, cumulative edits, stale and reconnect");
    }

    static void VideoCompletion()
    {
        const ulong id = 4_294_967_296UL;
        string info = $"CLOSED shown=5 last={id} session={A} timestampUs=123 result=";
        var result = RgbdCompletion.Parse(info + "drained");
        Check(result.Matches(A, id, 123), "64-bit source id");
        Check(!result.Matches(B, id, 123) && !result.Matches(A, id, 122) &&
              !result.Matches(A, id-1, 123), "wrong preview identity");
        foreach (var line in new[] {info+"timeout",info+"cancelled","CLOSED shown=5 last=47",
                     $"CLOSED last=-1 session={A} timestampUs=123 result=drained"})
            Check(!RgbdCompletion.Parse(line).Matches(A,id,123), "spurious preview completion");
        Console.WriteLine("PASS video receipt, source frame, clock, session, timeout and manual close");
    }

    static int Main(string[] args)
    {
        try
        {
            VideoCompletion();
            DecodeCases();
            ConfiguredLimit();
            SourceCursor();
            RejectNonfiniteColorChannels();
            bool offline = Array.IndexOf(args, "--offline") >= 0;
            CompactCases(offline);
            Growth();
            if (offline) return 0;
            CameraBeforeMap();
            ReconnectCamera();
            SlowConsumer();
            Pressure();
            SlowPoll();
            SessionWhileReady();
            Recovery();
            RacingBuild(false);
            RacingBuild(true);
            Failures();
            Cancel();
            Exhaust();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
#endif
