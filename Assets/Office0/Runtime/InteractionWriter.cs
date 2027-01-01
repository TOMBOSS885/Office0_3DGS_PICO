#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace RoomXR
{
    // One background writer owns both destinations. Only the local log
    // determines whether a row has been recorded.
    internal sealed class InteractionWriter : IDisposable
    {
        const int Capacity = 256, EventReserve = 32;
        readonly Queue<string> queue = new Queue<string>(Capacity);
        readonly Thread worker;
        readonly string file;
        readonly IInteractionMirror mirror;
        bool stopping;
        int dropped, sent, written, failed;
        volatile string error;
        public string Error => error;
        public int Dropped => Volatile.Read(ref dropped);
        public int Written => Volatile.Read(ref written);
        public int Sent => Volatile.Read(ref sent);
        public int Failed => Volatile.Read(ref failed);

        internal InteractionWriter(string file, IInteractionMirror mirror)
        {
            this.file = file;
            this.mirror = mirror;
            worker = new Thread(Write) { Name = "RoomXR interaction recorder", IsBackground = true };
            worker.Start();
        }

        public void Submit(string line, bool important)
        {
            lock (queue)
            {
                // One slot always belongs to the final record.
                int limit = important ? Capacity - 1 : Capacity - EventReserve;
                if (stopping || error != null || queue.Count >= limit)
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
            bool writing = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using var output = new StreamWriter(new FileStream(file, FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
                while (true)
                {
                    string line;
                    lock (queue)
                    {
                        while (queue.Count == 0 && !stopping) Monitor.Wait(queue);
                        if (queue.Count == 0) return;
                        line = queue.Dequeue();
                    }
                    writing = true;
                    output.WriteLine(line);
                    output.Flush();
                    Interlocked.Increment(ref written);
                    writing = false;
                    if (mirror == null) continue;
                    try
                    {
                        mirror.Send(line);
                        Interlocked.Increment(ref sent);
                    }
                    catch (Exception)
                    {
                        // A broken optional transport must not stop disk capture.
                        Interlocked.Increment(ref failed);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (queue)
                {
                    error = ex.GetType().Name;
                    Interlocked.Add(ref dropped, queue.Count + (writing ? 1 : 0));
                    queue.Clear();
                }
            }
            finally
            {
                try { mirror?.Dispose(); }
                catch (Exception) { Interlocked.Increment(ref failed); }
            }
        }

        public void Finish(string end)
        {
            lock (queue)
            {
                if (stopping) return;
                if (end != null && error == null) queue.Enqueue(end);
                stopping = true;
                Monitor.Pulse(queue);
            }
            if (!worker.Join(750)) error = "WriterTimeout";
        }

        public void Dispose() => Finish(null);
    }
}
#endif
