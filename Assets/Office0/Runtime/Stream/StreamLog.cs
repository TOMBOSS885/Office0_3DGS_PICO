#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace RoomXR
{
    // Disk logs stay independent of the Unity console and of whether XR is active.
    // The main thread mirrors a bounded tail into the existing Play monitor.
    internal sealed class StreamLog : IDisposable
    {
        readonly object gate = new object();
        readonly Queue<string> tail = new Queue<string>();
        StreamWriter tx, rx, video;
        bool closed;
        public string Folder { get; }

        public StreamLog(string root, bool local)
        {
            Folder = Path.Combine(root, "Logs", "GaussianStreams",
                DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            try
            {
                Directory.CreateDirectory(Folder);
                rx = Open("receiver.log");
                if (local) tx = Open("sender.log");
            }
            catch (Exception e) { Debug.LogWarning("地图日志文件不可写，继续输出到 Console。"+e.Message); }
        }

        StreamWriter Open(string name) =>
            new StreamWriter(Path.Combine(Folder, name), false, new UTF8Encoding(false)) { AutoFlush = true };

        public void Send(string message) => Write("LIVE_TX ", message);
        public void Receive(string message) => Write("LIVE_RX ", message);
        public void Video(string message) => Write("LIVE_VIDEO ", message);

        void Write(string prefix, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            lock (gate)
            {
                if (closed) return;
                text = text.Replace('\r', ' ').Replace('\n', ' ');
                try
                {
                    if (prefix == "LIVE_VIDEO " && video == null && rx != null) video = Open("video.log");
                    var writer = prefix == "LIVE_TX " ? tx : prefix == "LIVE_RX " ? rx : video;
                    writer?.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + text);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                if (tail.Count >= 128) tail.Dequeue();
                if (text.Length > 440) text = text.Substring(0, 440);
                tail.Enqueue(prefix + text);
            }
        }

        public void FlushConsole(int budget = 8)
        {
            while (budget-- > 0)
            {
                string line;
                lock (gate)
                {
                    if (tail.Count == 0) return;
                    line = tail.Dequeue();
                }
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", line);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                try { tx?.Dispose(); } catch (IOException) { }
                try { rx?.Dispose(); } catch (IOException) { }
                try { video?.Dispose(); } catch (IOException) { }
            }
            FlushConsole(128);
        }
    }
}
#endif
