#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace RoomXR
{
    // One optional desktop process. Only small status lines cross into Unity.
    // The camera payload never enters Unity's main thread or either eye pass.
    internal sealed class RgbdPreview : IDisposable
    {
        readonly string host, root, python;
        readonly int configuredPort, fps;
        readonly bool local, office;
        readonly StreamLog log;
        readonly object reportGate = new object();
        Process process;
        string startedFor;
        volatile string state;
        volatile RgbdCompletion result;
        bool attempted, complete;
        double nextPoll;

        public string Status => state;
        public bool CanReopen => attempted && !complete && process == null;
        internal RgbdCompletion Result => result;

        public RgbdPreview(LiveGaussianSource input, string root, StreamLog log)
        {
            this.log = log;
            this.root = root;
            local = input.source != LiveGaussianSource.Source.TcpServer;
            office = input.source == LiveGaussianSource.Source.Office0;
            host = local ? "127.0.0.1" :
                (string.IsNullOrWhiteSpace(input.previewHost) ? input.host : input.previewHost).Trim();
            configuredPort = input.previewPort;
            fps = Math.Clamp(input.previewFps, 1, 30);
            python = string.IsNullOrWhiteSpace(LiveGaussianSource.Python) ? LocalMapServer.DefaultPython : LiveGaussianSource.Python;
            if (!local && (Uri.CheckHostName(host) == UriHostNameType.Unknown || configuredPort < 1 ||
                     configuredPort > 65535 || (host == input.host.Trim() && configuredPort == input.port)))
                throw new ArgumentException("请检查视频地址，视频端口应与同机地图端口不同");
            Report("等待地图会话");
        }

        void Report(string text)
        {
            state = text;
            log.Video("STATE " + text);
        }

        public void Update(LocalMapServer sender, string session, bool reopen = false)
        {
            if (complete) return;
            int port = local ? sender?.VideoPort ?? 0 : configuredPort;
            if (string.IsNullOrEmpty(session)) return;
            if (port == 0)
            {
                if (state == "等待地图会话") Report("未发现视频通道，请检查发送日志");
                return;
            }
            if (local && sender.VideoSession != session)
                throw new InvalidDataException("相机图像与地图会话不匹配");
            if (session != startedFor)
            {
                Close();
                startedFor = session;
                attempted = false;
            }
            if (attempted && (reopen || GaussianProtocol.NowMs >= nextPoll))
            {
                nextPoll = GaussianProtocol.NowMs + 500;
                if (process != null && process.HasExited)
                {
                    bool ok = process.ExitCode == 0;
                    Close();
                    Report(ok ? "已关窗，地图继续" : "窗口启动失败，请检查 Python、Pillow 和 Tk");
                }
            }
            if (process != null || (attempted && !reopen)) return;
            attempted = true;
            var script = Path.Combine(root, "Tools", "GaussianStream", "rgbd_preview.py");
            if (!File.Exists(script)) throw new FileNotFoundException("缺少 rgbd_preview.py");
            string prefix = string.Equals(Path.GetFileName(python), "py.exe", StringComparison.OrdinalIgnoreCase) ? "-3.12 " : "";
            using var editor = Process.GetCurrentProcess();
            var info = new ProcessStartInfo(python, prefix + $"-B -u -X utf8 \"{script}\" --managed --editor-pid {editor.Id} " +
                $"--host \"{host}\" --port {port} --session {session} --fps {fps}" + (office ? " --office" : ""))
            {
                WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.EnvironmentVariables["OPENBLAS_NUM_THREADS"] = "1";
            info.EnvironmentVariables["OMP_NUM_THREADS"] = "1";
            lock (reportGate)
            {
                result = null;
                process = new Process { StartInfo = info };
            }
            process.OutputDataReceived += Output;
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) log.Video("stderr " + e.Data); };
            Report($"正在连接 {host}:{port}");
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        void Output(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (reportGate)
            {
                // Ignore delayed output after a reopen, even within the same session.
                if (sender != process) return;
                RecordLine(e.Data);
            }
        }

        void RecordLine(string line)
        {
            if (line.StartsWith("CLOSED ", StringComparison.Ordinal))
            {
                var receipt = RgbdCompletion.Parse(line);
                state = receipt.Outcome switch
                {
                    "drained" => $"预览正常结束，最后显示帧 {receipt.Frame}",
                    "timeout" => $"预览末帧等待超时，最后显示帧 {receipt.Frame?.ToString() ?? "无"}",
                    _ => "已关窗"
                };
                result = receipt;
            }
            if (line.StartsWith("STATE ", StringComparison.Ordinal)) state = line.Substring(6);
            else if (line.StartsWith("WAIT ", StringComparison.Ordinal)) state = line.Substring(5);
            log.Video(line);
        }

        public void Complete(ulong target)
        {
            if (complete) return;
            complete = true;
            try
            {
                if (process != null && !process.HasExited)
                {
                    process.StandardInput.WriteLine(target == ulong.MaxValue ? "complete" : $"complete {target}");
                    process.StandardInput.Flush();
                }
            }
            catch (Exception e) { log.Video("WAIT " + e.Message); }
        }

        void Close()
        {
            var child = process;
            if (child == null) return;
            try
            {
                if (!child.HasExited)
                {
                    try { child.StandardInput.Close(); } catch (IOException) { }
                    if (!child.WaitForExit(750)) child.Kill();
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception e) { log.Video("WAIT " + e.Message); }
            finally
            {
                lock (reportGate) process = null;
                child.Dispose();
            }
        }

        public void Dispose() => Close();
    }
}
#endif
