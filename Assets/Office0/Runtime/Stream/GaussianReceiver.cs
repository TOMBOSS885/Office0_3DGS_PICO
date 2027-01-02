#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using static RoomXR.GaussianProtocol;

namespace RoomXR
{
    internal sealed class GaussianReceiver : IDisposable
    {
        const int MaxRetries = 5;
        const int ResumeGapMs = 250; // GaussianStreamSession.Tick uses the same polling gap.
        readonly string host;
        readonly int port;
        readonly GaussianProtocol protocol;
        readonly Action<string> log;
        readonly object gate = new object(), logGate = new object(), owner = new object();
        readonly Thread reader, builder;
        readonly HashSet<string> retired = new HashSet<string>();
        TcpClient client;
        volatile bool stopping;
        volatile string error, status = "正在连接";
        volatile bool complete;
        volatile bool partial;
        volatile string session, videoSession;
        volatile int revision, received, coalesced;
        // pending = latest has yet to be claimed. A request reserves at most
        // one other revision, either building or ready. No queue of deltas.
        Map latest, building;
        GaussianFrame ready, scratch;
        bool pending, requested, catchingUp, finished;
        double lastPoll;

        public string Error => error;
        public string Status => status;
        public string Session => session;
        public string VideoSession => videoSession;
        public int Revision => revision;
        public int Received => received;
        public int Coalesced => coalesced;
        public long Bytes => protocol.Bytes;
        public bool Complete => complete;
        // Written before the volatile completion flag. The last *received*
        // source can be ahead of the visible map during pause or GPU upload.
        public ulong FinalSourceFrame { get; private set; } = ulong.MaxValue;
        public bool Partial => partial;

        public GaussianReceiver(string host, int port, int maxPoints, Func<long, bool> canAllocate, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException(nameof(host));
            if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            this.host = host;
            this.port = port;
            this.log = log;
            protocol = new GaussianProtocol(maxPoints, canAllocate, () => stopping || error != null);
            builder = Worker(Build, "GSP flatten");
            reader = Worker(Run, "GSP TCP");
            builder.Start();
            try { reader.Start(); }
            catch { Dispose(); throw; }
        }

        static Thread Worker(ThreadStart run, string name) =>
            new Thread(run) { Name = name, IsBackground = true, Priority = ThreadPriority.BelowNormal };

        // A null return requests a background build. An active poller gets
        // its requested revision even if the producer outruns every build.
        // After a pause, replace a stale request with the latest map instead.
        public GaussianFrame Take()
        {
            lock (gate)
            {
                if (stopping || error != null) return null;
                double now = NowMs;
                // Only one preemption per handoff. A continuously slow caller
                // must not repeatedly cancel its own catch-up request.
                if (!catchingUp && pending && now - lastPoll > ResumeGapMs)
                    catchingUp = DropRequest();
                lastPoll = now;
                if (ready == null)
                {
                    if (!finished && !requested && building == null)
                    {
                        requested = true;
                        Monitor.PulseAll(gate);
                    }
                    return null;
                }
                var f = ready;
                ready = null;
                catchingUp = false;
                f.Lease = owner;
                return f;
            }
        }

        void Cache(GaussianFrame frame)
        {
            if (frame != null && (scratch == null || scratch.Packed.Length < frame.Packed.Length))
                scratch = frame;
        }

        // Called only under gate. Nulling building also invalidates a result
        // already in flight; its buffers remain private until Flatten exits.
        bool DropRequest()
        {
            if (ready == null && building == null) return false;
            coalesced++;
            Cache(ready);
            ready = null;
            building = null;
            return true;
        }

        public void Recycle(GaussianFrame frame)
        {
            lock (gate)
            {
                if (frame == null || frame.Lease != owner) return;
                frame.Lease = null;
                if (!stopping && !finished && error == null) Cache(frame);
            }
        }

        void Log(string text)
        {
            if (log == null || stopping) return;
            lock (logGate)
            {
                try { if (!stopping) log("GSP " + text); }
                catch (Exception) { /* A logging sink cannot terminate a receive thread. */ }
            }
        }

        // All deltas are applied on the reader. Coalescing only supersedes
        // presentation work; even a never-flattened map is a valid delta base.
        void Accept(Map map, double elapsed, double readMs)
        {
            var h = map.Header;
            int superseded;
            int gap = session == h.Session ? h.Revision - revision - 1 : 0;
            if (session != null && session != h.Session)
            {
                if (retired.Count >= 1024) throw new InvalidDataException("GSP session limit");
                retired.Add(session);
            }
            lock (gate)
            {
                if (stopping || error != null) return;
                int previous = coalesced;
                if (pending) coalesced++;
                if (session != h.Session)
                {
                    if (DropRequest()) requested = true;
                    catchingUp = false;
                }
                superseded = coalesced - previous;
                latest = map;
                pending = true;
                session = h.Session;
                videoSession = h.Session;
                revision = h.Revision;
                received++;
                status = "接收中";
                if (requested) Monitor.PulseAll(gate);
            }
            Log($"receive {h} points={map.Count} mapBlocks={map.Blocks.Length} received={received} " +
                $"upstreamSkipped={gap} superseded={superseded} coalesced={coalesced} " +
                $"payloadReadMs={readMs:F2} decodeMs={Math.Max(0,elapsed-readMs):F2} payloadDecodeMs={elapsed:F2}");
        }

        void Build()
        {
            try
            {
                while (true)
                {
                    Map map;
                    GaussianFrame reuse;
                    lock (gate)
                    {
                        while (!stopping && error == null && !finished && !(requested && pending && ready == null))
                            Monitor.Wait(gate);
                        if (stopping || error != null) return;
                        if (finished && !pending)
                        {
                            FinalSourceFrame = latest.Header.SourceFrame;
                            latest = null;
                            scratch = null;
                            status = "接收完成";
                            complete = true;
                            return;
                        }
                        requested = pending = false;
                        building = map = latest;
                        reuse = scratch;
                        scratch = null;
                    }

                    double start = NowMs;
                    var frame = protocol.Flatten(map, reuse);
                    bool current, deliver;
                    lock (gate)
                    {
                        if (stopping || error != null) return;
                        current = latest == map;
                        deliver = building == map;
                        building = null;
                        if (deliver) ready = frame;
                        else Cache(frame);
                    }
                    Log($"flatten session={frame.Session} revision={frame.Revision} tag={frame.Tag} {Trace(frame.SourceFrame,frame.SourceUs)} " +
                        $"points={frame.Count} blocks={frame.BlockCount} current={current} deliver={deliver} " +
                        $"coalesced={coalesced} ms={frame.ReadyMs - start:F2}");
                }
            }
            catch (Exception ex) { Fail(ex); }
        }

        void Pump(TcpClient tcp)
        {
            using var stream = tcp.GetStream();
            bool synced = false;
            bool? version2 = null;
            while (!stopping && error == null)
            {
                Header h = protocol.ReadHeader(stream);
                if (version2.HasValue && version2.Value != h.V2)
                    throw new InvalidDataException("GSP version changed within one connection");
                version2 = h.V2;
                if (retired.Contains(h.Session))
                    throw new IOException("retired session " + h);
                // A camera may produce RGB-D before it has enough features
                // for a pose. Version zero authorizes preview, never a delta.
                if (!synced && h.Kind == Kind.Heartbeat && h.Revision == 0)
                {
                    if (videoSession != h.Session) Log($"camera ready session={h.Session}");
                    videoSession = h.Session;
                    status = "已取得会话，等待有效地图";
                    continue;
                }
                bool same = h.Session == session;
                if (h.Kind != Kind.Snapshot && (!synced || !same))
                    throw new IOException("snapshot required " + h);

                if (h.Kind == Kind.Complete || h.Kind == Kind.Heartbeat)
                {
                    if (h.Revision != revision) throw new IOException("control revision mismatch " + h);
                    if (h.Kind == Kind.Heartbeat) continue;
                    lock (gate)
                    {
                        if (stopping || error != null) return;
                        if (pending) DropRequest();
                        partial = h.V2 && h.Tag == 1;
                        finished = true;
                        Monitor.PulseAll(gate);
                    }
                    Log($"complete {h} received={received} coalesced={coalesced} totalBytes={Bytes}");
                    return;
                }
                if (same && h.Revision <= revision)
                {
                    protocol.Discard(stream, h);
                    // An equal reconnect snapshot establishes the cursor without
                    // replacing data or changing the per-block revision stamps.
                    if (h.Kind == Kind.Snapshot && h.Revision == revision)
                    {
                        // A failed prior connection may have announced a
                        // different camera without publishing its first map.
                        videoSession = h.Session;
                        synced = true;
                        status = "接收中";
                    }
                    Log($"discard reason=stale {h} current={revision}");
                    continue;
                }
                if (h.Kind == Kind.Delta && h.BaseRevision != revision)
                    throw new IOException("delta gap " + h);
                double start = NowMs, beforeRead = protocol.SocketReadMs;
                Map map;
                try { map = protocol.ReadUpdate(stream, h, latest); }
                catch (InvalidDataException ex) { throw new InvalidDataException($"{ex.Message} {h}", ex); }
                catch (IOException ex) { throw new IOException($"{ex.Message} {h}", ex); }
                Accept(map, NowMs - start, protocol.SocketReadMs - beforeRead);
                synced = true;
            }
        }

        void Connect(TcpClient tcp)
        {
            var result = tcp.BeginConnect(host, port, null, null);
            using var wait = result.AsyncWaitHandle;
            for (int i = 0; !wait.WaitOne(100); i++)
            {
                if (stopping || error != null) throw new OperationCanceledException();
                if (i >= 39) throw new IOException("GSP connect timeout");
            }
            tcp.EndConnect(result);
            // A single map update can be several MiB. Keep a few 64 KiB reads
            // in flight even when the consumer is temporarily descheduled.
            if (tcp.ReceiveBufferSize < 1024 * 1024) tcp.ReceiveBufferSize = 1024 * 1024;
            tcp.ReceiveTimeout = 15000;
        }

        void Run()
        {
            int retries = 0;
            try
            {
                while (!stopping && error == null)
                {
                    int before = received;
                    try
                    {
                        var family = IPAddress.TryParse(host, out var ip) ? ip.AddressFamily : AddressFamily.InterNetwork;
                        using var tcp = new TcpClient(family);
                        lock (gate)
                        {
                            if (stopping || error != null) return;
                            client = tcp;
                        }
                        Connect(tcp);
                        status = "等待快照";
                        Log($"connected retry={retries} session={session} revision={revision}");
                        Pump(tcp);
                        return;
                    }
                    catch (Exception ex) when (ex is IOException || ex is SocketException)
                    {
                        if (stopping || error != null) return;
                        if (received != before) retries = 0;
                        if (++retries > MaxRetries) throw new IOException("GSP 重连次数已用尽 " + ex.Message);
                        int delay = Math.Min(2000, 200 << (retries - 1));
                        status = $"正在重连 {retries}/{MaxRetries}";
                        Log($"retry={retries} delayMs={delay} session={session} revision={revision} bytes={Bytes} reason={ex.Message}");
                        double until = NowMs + delay;
                        lock (gate)
                        {
                            while (!stopping && error == null && NowMs < until)
                                Monitor.Wait(gate, Math.Max(1, (int)(until - NowMs)));
                        }
                    }
                    finally { lock (gate) client = null; }
                }
            }
            catch (Exception ex) { Fail(ex); }
        }

        void Fail(Exception ex)
        {
            TcpClient tcp;
            lock (gate)
            {
                if (stopping || error != null) return;
                error = ex.Message;
                status = "接收失败";
                tcp = client;
                latest = building = null;
                ready = scratch = null;
                Monitor.PulseAll(gate);
            }
            tcp?.Close();
            Log($"error session={session} revision={revision} bytes={Bytes} reason={ex.Message}");
        }

        public void Dispose()
        {
            TcpClient tcp;
            lock (gate)
            {
                if (stopping) return;
                stopping = true;
                tcp = client;
                ready = scratch = null;
                latest = building = null;
                Monitor.PulseAll(gate);
            }
            tcp?.Close();
            if (reader.IsAlive && Thread.CurrentThread != reader) reader.Join(700);
            if (builder.IsAlive && Thread.CurrentThread != builder) builder.Join(700);
        }
    }
}
#endif
