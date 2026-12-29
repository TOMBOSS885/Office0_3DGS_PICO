#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace RoomXR
{
    // Only the local demo needs Python. Remote receivers know nothing about
    // the producer, its interpreter, filesystem, or reconstruction method.
    internal sealed class OfficeSimulation : IDisposable
    {
        readonly Process child;
        readonly Action<string> log;
        readonly Stopwatch clock = Stopwatch.StartNew();
        volatile int port;
        volatile string lastError;
        bool stopping;
        public int Port => port;

        public static string DefaultPython
        {
            get
            {
                string launcher = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Python", "Launcher", "py.exe");
                return File.Exists(launcher) ? launcher : "py.exe";
            }
        }

        public OfficeSimulation(string root, string python, string ply, string pose, int interval, Action<string> output)
        {
            log = output;
            if (string.IsNullOrWhiteSpace(python)) python = DefaultPython;
            string script = Resolve(root, "Tools/GaussianStream/office_sender.py");
            ply = Resolve(root, ply);
            pose = Resolve(root, pose);
            string prefix = string.Equals(Path.GetFileName(python), "py.exe", StringComparison.OrdinalIgnoreCase) ? "-3.12 " : "";
            var info = new ProcessStartInfo(python, prefix + $"-B -u -X utf8 \"{script}\" --managed --bind 127.0.0.1 --port 0 " +
                $"--ply \"{ply}\" --pose \"{pose}\" --interval-ms {interval}")
            {
                WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.EnvironmentVariables["OPENBLAS_NUM_THREADS"] = "1";
            info.EnvironmentVariables["OMP_NUM_THREADS"] = "1";
            child = new Process { StartInfo = info };
            child.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                if (e.Data.StartsWith("READY ", StringComparison.Ordinal) &&
                    int.TryParse(e.Data.Substring(6), out int value) && value > 0 && value <= 65535)
                    port = value;
                log(e.Data);
            };
            child.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lastError = e.Data;
                log("stderr " + e.Data);
            };
            log($"启动本机模拟 model={Path.GetFileName(ply)} intervalMs={interval}");
            try
            {
                child.Start();
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
            }
            catch { Dispose(); throw; }
        }

        static string Resolve(string root, string path)
        {
            string file = Path.GetFullPath(Path.Combine(root, path));
            if (!File.Exists(file)) throw new FileNotFoundException("找不到模拟文件 " + file);
            return file;
        }

        public void Check()
        {
            if (!stopping && child.HasExited)
                throw new IOException("模拟端已退出，请检查 Python 和 NumPy。 " + lastError);
            if (port == 0 && clock.Elapsed.TotalSeconds > 30)
                throw new TimeoutException("模拟端启动超时，请查看 sender.log。");
        }

        // After COMPLETE release the sender without blocking Unity's render
        // thread on Python or the listener's shutdown timeout.
        public void RequestStop()
        {
            if (stopping) return;
            stopping = true;
            try { child.StandardInput.Close(); }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }

        public void Dispose()
        {
            try
            {
                if (!child.HasExited)
                {
                    RequestStop();
                    if (!child.WaitForExit(1500)) child.Kill();
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception e) { log("停止模拟端 " + e.Message); }
            finally { child.Dispose(); }
        }
    }
}
#endif
