#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RoomXR
{
    // One writer per experiment. Local JSONL is authoritative. UDP mirrors
    // individual lines for a live observer, with no replies or robot commands.
    internal sealed class InteractionWriter : IDisposable
    {
        readonly Queue<string> queue = new Queue<string>();
        readonly Thread worker;
        readonly string file;
        readonly IPEndPoint observer;
        bool stopping;
        int dropped, sent, written, failed;
        volatile string error;
        public string Error => error;
        public int Dropped => Volatile.Read(ref dropped);
        public int Written => Volatile.Read(ref written);
        public int Sent => Volatile.Read(ref sent);
        public int Failed => Volatile.Read(ref failed);

        internal InteractionWriter(string file, IPEndPoint observer)
        {
            this.file = file;
            this.observer = observer;
            worker = new Thread(Write) { Name = "RoomXR interaction recorder", IsBackground = true };
            worker.Start();
        }

        public void Submit(string line, bool important)
        {
            lock (queue)
            {
                if (stopping || error != null || queue.Count >= (important ? 256 : 224))
                {
                    Interlocked.Increment(ref dropped);
                    return;
                }
                queue.Enqueue(line);
                Monitor.Pulse(queue);
            }
        }

        void Write()
        {
            UdpClient udp = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using var output = new StreamWriter(new FileStream(file, FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
                if (observer != null)
                {
                    try
                    {
                        udp = new UdpClient(observer.AddressFamily);
                        udp.Client.Blocking = false;
                    }
                    catch (SocketException) { udp?.Dispose(); udp = null; }
                }
                while (true)
                {
                    string line;
                    lock (queue)
                    {
                        while (queue.Count == 0 && !stopping) Monitor.Wait(queue);
                        if (queue.Count == 0) return;
                        line = queue.Dequeue();
                    }
                    output.WriteLine(line);
                    output.Flush();
                    Interlocked.Increment(ref written);
                    if (observer == null) continue;
                    if (udp == null) { Interlocked.Increment(ref failed); continue; }
                    try
                    {
                        // Keep typical samples below the path MTU. A lost
                        // datagram never invalidates the next sample.
                        using var packet = new MemoryStream(1200);
                        packet.WriteByte((byte)'I'); packet.WriteByte((byte)'X'); packet.WriteByte(1);
                        var bytes = Encoding.UTF8.GetBytes(line);
                        using (var stream = new DeflateStream(packet,CompressionLevel.Fastest,true))
                            stream.Write(bytes,0,bytes.Length);
                        udp.Send(packet.GetBuffer(),(int)packet.Length,observer);
                        Interlocked.Increment(ref sent);
                    }
                    catch (SocketException) { Interlocked.Increment(ref failed); }
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                lock (queue) { Interlocked.Add(ref dropped, queue.Count + 1); queue.Clear(); }
            }
            finally { udp?.Dispose(); }
        }

        public void Dispose()
        {
            lock (queue) { stopping = true; Monitor.Pulse(queue); }
            if (!worker.Join(750)) error = "WriterTimeout";
        }
    }
}
#endif
