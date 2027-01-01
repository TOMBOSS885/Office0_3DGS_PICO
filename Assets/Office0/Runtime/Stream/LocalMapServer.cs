#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace RoomXR
{
    // Both local inputs launch the remote mapping service. The optional RGB-D viewer and
    // remote map receiver have independent lifetimes.
    internal sealed class LocalMapServer : IDisposable
    {
        readonly Process child;
        readonly Action<string> log;
        readonly Stopwatch clock = Stopwatch.StartNew();
        volatile int port, videoPort;
        volatile string videoSession, failure, progress, partial;
        public string Progress => progress;
        public string Partial => partial;
        volatile string lastError;
        bool stopping;
        public int Port => port;
        public int VideoPort => videoPort;
        public string VideoSession => videoSession;

        public static string DefaultPython
        {
            get
            {
                string launcher = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Python", "Launcher", "py.exe");
                return File.Exists(launcher) ? launcher : "py.exe";
            }
        }

        public LocalMapServer(string root, string python, string rgbd, Action<string> output,
                                int maxPoints, int fps, int batch, LocalMapper mapper,
                                int videoFps, int frames = 0, string serial = null)
        {
            log = output;
            if (string.IsNullOrWhiteSpace(python)) python = DefaultPython;
            string script = Resolve(root, "Tools/GaussianStream/map_server.py");
            string source;
            if (serial != null)
            {
                if (serial.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(serial, "^[a-zA-Z0-9_-]+$"))
                    throw new ArgumentException("无效的相机序列号。");
                source = "--source realsense" + (serial.Length > 0 ? $" --serial {serial}" : "");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(rgbd) || !Directory.Exists(Path.Combine(rgbd,"camera")) ||
                    !Directory.Exists(Path.Combine(rgbd,"depth")))
                    throw new DirectoryNotFoundException("请选择含 camera 和 depth 的 RGB-D 目录。");
                source = $"--source office0 --rgbd-dir \"{Path.Combine(Path.GetFullPath(rgbd), ".")}\"";
            }
            string prefix = string.Equals(Path.GetFileName(python), "py.exe", StringComparison.OrdinalIgnoreCase) ? "-3.12 " : "";
            string video = videoFps > 0 ? $" --preview-port 0 --preview-fps {videoFps}" : " --no-preview";
            var info = new ProcessStartInfo(python, prefix + $"-B -u -X utf8 \"{script}\" --managed --bind 127.0.0.1 --port 0 " +
                $"{source} {mapper.Arguments} --fps {fps} --batch {batch} " +
                $"--max-points {maxPoints} --frames {frames}" + video)
            {
                WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.EnvironmentVariables["OPENBLAS_NUM_THREADS"] = "1";
            info.EnvironmentVariables["OMP_NUM_THREADS"] = "1";
            info.EnvironmentVariables["OPENCV_FOR_THREADS_NUM"] = "2";
            string runtime = Path.Combine(root, "UserSettings", "CameraRuntime");
            if (mapper.GpsRoot != null) info.EnvironmentVariables["GPS_SLAM_ROOT"] = mapper.GpsRoot;
            if ((serial != null || mapper.NeedsOpenCv) && Directory.Exists(runtime))
                info.EnvironmentVariables["PYTHONPATH"] = runtime + Path.PathSeparator + info.EnvironmentVariables["PYTHONPATH"];
            child = new Process { StartInfo = info };
            child.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                if (e.Data.StartsWith("READY ", StringComparison.Ordinal) &&
                    int.TryParse(e.Data.Substring(6), out int value) && value > 0 && value <= 65535)
                    port = value;
                if (e.Data.StartsWith("VIDEO_READY ", StringComparison.Ordinal))
                {
                    var fields = e.Data.Split(' ');
                    if (fields.Length == 3 && int.TryParse(fields[1], out int p) &&
                        p > 0 && p <= 65535 && Guid.TryParseExact(fields[2], "N", out var _session))
                    {
                        videoSession = fields[2];
                        videoPort = p;
                    }
                }
                var update = MapperProgress.Parse(e.Data);
                if (update.Partial) partial ??= update.Text;
                else if (update.Text != null) progress = update.Text;
                if (e.Data.Contains(" ERROR mapping failed:") ||
                    e.Data.StartsWith("ValueError:", StringComparison.Ordinal) ||
                    e.Data.StartsWith("FileNotFoundError:", StringComparison.Ordinal)) failure = e.Data;
                log(e.Data);
            };
            child.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lastError = e.Data;
                log("stderr " + e.Data);
            };
            log($"启动 RGB-D 建图 mapper={mapper.Name} fps={fps} batch={batch} limit={maxPoints}");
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
            if (!File.Exists(file)) throw new FileNotFoundException("找不到建图服务 " + file);
            return file;
        }

        public void Check()
        {
            if (!stopping && child.HasExited)
                throw new IOException("建图端已退出。" + (failure ?? lastError ?? "请检查发送日志和 Python 环境。"));
            if (port == 0 && clock.Elapsed.TotalSeconds > 30)
                throw new TimeoutException("建图端启动超时，请查看 sender.log。");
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
            catch (System.ComponentModel.Win32Exception e) { log("停止建图端 " + e.Message); }
            finally { child.Dispose(); }
        }
    }
}
#endif
