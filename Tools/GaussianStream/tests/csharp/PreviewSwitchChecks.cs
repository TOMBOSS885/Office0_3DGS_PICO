// Exercise the real preview process owner with a delayed, headless stand-in.
// No camera, sockets, Unity assemblies or user data.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using RoomXR;

internal static class PreviewSwitchChecks
{
    static void Wait(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.ElapsedMilliseconds > 4000) throw new TimeoutException("preview transition");
            Thread.Sleep(5);
        }
    }

    public static void Main(string[] args)
    {
        string root = Path.Combine(Path.GetTempPath(), "preview " + Guid.NewGuid().ToString("N"));
        string scripts = Path.Combine(root, "Tools", "GaussianStream");
        Directory.CreateDirectory(scripts);
        try
        {
            File.WriteAllText(Path.Combine(scripts, "rgbd_preview.py"), @"
import sys, time
session = sys.argv[sys.argv.index('--session') + 1]
print('STATE', session, flush=True)
command = sys.stdin.readline()
if not command:
    time.sleep(.42)
    print('CLOSED session=' + session + ' last=25 timestampUs=10 result=cancelled')
else:
    print('CLOSED session=' + session + ' last=' + command.split()[1] + ' timestampUs=5000 result=drained')
");
            LiveGaussianSource.Python = args[0];
            using var preview = new RgbdPreview(new LiveGaussianSource(), root, new StreamLog());
            string a = new string('a',32), b = new string('b',32), c = new string('c',32);
            preview.Update(null, a);
            Wait(() => preview.Status == a);
            var timer = Stopwatch.StartNew();
            bool ready = preview.Update(null, b);
            timer.Stop();
            if (ready) throw new Exception("waited for the old preview instead of returning to rendering");
            Wait(() => preview.Update(null, c));
            // COMPLETE can arrive before the newest child has read stdin.
            preview.Complete(79);
            Wait(() => preview.Result != null);
            if (!preview.Result.Matches(c, 79, 5000))
                throw new Exception("stale receipt or completion sent to wrong child");
            Console.WriteLine($"PASS preview switch: first call {timer.Elapsed.TotalMilliseconds:F2} ms, delayed exit, newest session received final frame");
        }
        finally { Directory.Delete(root, true); }
    }
}

namespace RoomXR
{
    internal sealed class StreamLog { public void Video(string text) { } }
    internal sealed class LiveGaussianSource
    {
        public enum Source { Office0, TcpServer, RealSense }
        public Source source = Source.TcpServer;
        public string host = "127.0.0.1", previewHost = "";
        public int port = 47652, previewPort = 47653, previewFps = 12;
        public static string Python;
    }
}
