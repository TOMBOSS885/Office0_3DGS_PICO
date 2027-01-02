#if UNITY_EDITOR_WIN
using System;
using System.IO;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace RoomXR
{
    // One session per Play. Networking never touches Unity objects. Only a
    // complete CPU view can enter staging and only a ready GPU view is published.
    internal sealed class GaussianStreamSession : IDisposable
    {
        readonly GaussianViewer viewer;
        readonly Camera camera;
        readonly RoomNavigation nav;
        readonly bool requireStereo;
        StreamRig rig;
        StreamLog log;
        LocalMapServer server;
        RgbdPreview preview;
        string previewIssue, summary;
        string appliedSource;
        double stopServerAt;
        GaussianReceiver receiver;
        GaussianFrame pending;
        MapPlacement placement;
        int limit, applied, drawn, superseded;
        double readyAt, uploadAt, resumeAt, lastTick;
        bool disposed, waitingForView;
        bool catchUp;
        long uploaded, full;
        static double Now => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);

        public string Folder => log?.Folder;
        public string CameraStatus => preview?.Status ?? previewIssue ?? "已关闭";
        public bool CanReopenPreview => preview?.CanReopen == true;
        public string Summary => summary ?? $"已应用 {applied}  ·  已绘制 {drawn}  ·  合并 {(receiver?.Coalesced ?? 0)+superseded}  ·  {(receiver?.Bytes ?? 0)/1048576d:F1} MiB";
        public void ReopenPreview() => UpdateVideo(true);
        public string Progress => server?.Progress;
        string partial;
        public string Partial => partial ?? server?.Partial;
        public int DrawnVersion { get; private set; }
        internal RgbdCompletion VideoResult => preview?.Result;
        internal ulong AppliedSourceFrame { get; private set; } = ulong.MaxValue;
        internal ulong AppliedSourceUs { get; private set; } = ulong.MaxValue;
        public bool Paused { get; private set; }
        public bool Finished { get; private set; }
        public string Error { get; private set; }
        public string Status
        {
            get
            {
                if (Error != null) return Error;
                if (Partial != null) return Partial;
                if (Finished) return $"已绘制最终版 v{DrawnVersion}，可继续探索";
                if (waitingForView) return "最终版已加载，等待相机看到地图。按 A 或 R 复位。";
                if (receiver == null) return "正在启动 RGB-D 建图端";
                string state = Paused ? "暂停显示，后台继续接收" : receiver.Status;
                return $"{state}    接收 v{receiver.Revision}    显示 v{DrawnVersion}    合并 {receiver.Coalesced + superseded}";
            }
        }

        public GaussianStreamSession(GaussianViewer viewer, Camera camera, RoomNavigation nav, bool stereo)
        {
            this.viewer = viewer;
            this.camera = camera;
            this.nav = nav;
            requireStereo = stereo;
        }

        public void Connect(LiveGaussianSource input, int testFrames = 0)
        {
            string root = Path.GetDirectoryName(Application.dataPath);
            bool local = input.source != LiveGaussianSource.Source.TcpServer;
            log = new StreamLog(root, local);
            log.Receive($"启动 source={input.source} mode={input.ModeName} stereo={requireStereo} logs={Folder}");
            log.FlushConsole();
            PreviewMemory.Check("实时地图", 1L << 30);
            if (input.maxPoints < 1 || input.maxPoints > 4000000)
                throw new ArgumentOutOfRangeException(nameof(input.maxPoints), "点数上限应在 1 至 400 万之间");
            limit = input.maxPoints;
            viewer.BeginLive(camera);
            rig = new StreamRig(nav, camera);
            Camera.onPostRender += PostRender;
            if (input.showRgbd && (Application.isPlaying || testFrames > 0))
            {
                try { preview = new RgbdPreview(input, root, log); }
                catch (Exception e) { VideoFailed(e); }
            }
            if (local)
            {
                PreviewMemory.Check("本机 RGB-D 建图", limit * 350L + (256L << 20));
                server = new LocalMapServer(root, LiveGaussianSource.Python, LiveGaussianSource.RgbdDirectory,
                    log.Send, limit, input.captureFps, input.publishEvery, input.LocalBackend(),
                    preview == null ? 0 : input.previewFps, testFrames > 0 ? testFrames : input.frameLimit,
                    input.source == LiveGaussianSource.Source.RealSense ? input.cameraSerial ?? "" : null);
            }
            else ConnectReceiver(input.host.Trim(), input.port);
        }

        void VideoFailed(Exception error)
        {
            previewIssue = error.Message;
            log.Video("WAIT " + previewIssue);
            preview?.Dispose();
            preview = null;
        }

        void UpdateVideo(bool reopen = false)
        {
            try
            {
                // Read completion before the session ID. After the receiver is
                // released the drawn map retains the final UUID for a delayed switch.
                bool ending = Finished || receiver?.Complete == true;
                string videoSession = Finished ? viewer.LiveId : receiver?.VideoSession;
                if (preview != null && !preview.Update(server, videoSession, reopen)) return;
                if (stopServerAt == 0 && ending)
                {
                    preview?.Complete(receiver?.FinalSourceFrame ?? AppliedSourceFrame);
                    stopServerAt = Now + 4000;
                }
                // Leave the video server available during a bounded drain.
                // Poll without blocking the render thread on a window or socket.
                if (stopServerAt > 0 && (preview == null || preview.Result != null || Now >= stopServerAt))
                {
                    server?.RequestStop();
                    stopServerAt = -1;
                }
            }
            catch (Exception e) { VideoFailed(e); }
        }

        void ConnectReceiver(string host, int port)
        {
            if (string.IsNullOrEmpty(host) || port < 1 || port > 65535)
                throw new ArgumentException("请填写有效的发送端地址和端口");
            log.Receive($"连接 {host}:{port} limit={limit}");
            receiver = new GaussianReceiver(host, port, limit, CanAllocate, log.Receive);
        }

        static bool CanAllocate(long bytes)
        {
            PreviewMemory.Check("接收地图", bytes + (256L << 20));
            return true; // GSP also supports callers with a hard allocation budget.
        }

        public void TogglePause()
        {
            if (Finished || Error != null) return;
            Paused = !Paused;
            if (!Paused) { catchUp = true; resumeAt = Now; }
            log.Receive(Paused ? "暂停应用，继续合并增量" : "恢复应用");
        }

        public void Tick()
        {
            if (disposed) return;
            log.FlushConsole();
            UpdateVideo();
            if (Finished || Error != null) return;
            try
            {
                server?.Check();
                if (receiver == null)
                {
                    if (server.Port > 0) ConnectReceiver("127.0.0.1", server.Port);
                    return;
                }
                if (receiver.Error != null) throw new IOException(receiver.Error);
                if (Paused) return;
                double now = Now;
                if (lastTick > 0 && now - lastTick > 250) catchUp = true;
                lastTick = now;
                bool changed = pending != null && pending.Session != receiver.Session;
                bool newer = pending != null && pending.Revision < receiver.Revision;
                if (pending == null || changed || (newer && (catchUp || receiver.Complete)))
                {
                    var next = receiver.Take();
                    if (next != null)
                    {
                        if (pending != null) { receiver.Recycle(pending); superseded++; }
                        catchUp = false;
                        pending = next;
                        uploadAt = now;
                        if (viewer.LiveId != next.Session)
                        {
                            placement = new MapPlacement(next.Pose);
                            if (viewer.LiveFrame == 0) rig.Place(placement.Spawn);
                        }
                        viewer.StageLive(next, placement.ToWorld);
                    }
                }
                if (pending != null && pending.Session == receiver.Session)
                {
                    bool newMap = viewer.LiveId.Length > 0 && pending.Session != viewer.LiveId;
                    if (viewer.PumpLive(pending, camera))
                    {
                        if (newMap) { rig.Place(placement.Spawn); DrawnVersion = 0; }
                        readyAt = pending.ReadyMs;
                        AppliedSourceFrame = pending.SourceFrame;
                        AppliedSourceUs = pending.SourceUs;
                        appliedSource = $"session={pending.Session} " + GaussianProtocol.Trace(pending.SourceFrame, pending.SourceUs);
                        applied++;
                        uploaded += viewer.UploadedPoints;
                        full += pending.Count;
                        log.Receive(FormattableString.Invariant($"apply={pending.Revision} tag={pending.Tag} count={pending.Count} gpuPoints={viewer.UploadedPoints} uploadMs={Now-uploadAt:F1} {appliedSource}"));
                        receiver.Recycle(pending);
                        pending = null;
                    }
                }
                if (receiver.Complete && pending == null && viewer.LiveId == receiver.Session &&
                    viewer.LiveFrame == receiver.Revision)
                {
                    if (DrawnVersion != receiver.Revision)
                    {
                        if (!waitingForView && now - readyAt > 2000)
                        {
                            waitingForView = true;
                            log.Receive($"waitingForDraw={viewer.LiveFrame} visible={viewer.VisibleCount}");
                        }
                        return;
                    }
                    if (receiver.Partial)
                        partial = (server?.Partial ?? "建图提前中断。") + $" 已绘制最后有效版 v{DrawnVersion}，可继续探索。";
                    Finished = true;
                    ReleaseInput(receiver.Partial ? "partial" : "complete");
                    viewer.ReleaseLiveBuffers();
                }
            }
            catch (Exception e)
            {
                Error = e.Message;
                log.Receive("error=" + Error);
                Debug.LogWarning("实时地图已停止，保留上一完整版本。" + Error);
                ReleaseInput("error");
                viewer.ReleaseLiveBuffers();
            }
        }

        void PostRender(Camera target)
        {
            if (disposed || Finished || Error != null || target != camera ||
                (requireStereo && !target.stereoEnabled) || !viewer.WasSubmitted(Time.frameCount) ||
                DrawnVersion == viewer.LiveFrame) return;
            DrawnVersion = viewer.LiveFrame;
            drawn++;
            double now = Now;
            log.Receive(FormattableString.Invariant($"drawn={DrawnVersion} visible={viewer.VisibleCount} stereo={target.stereoEnabled} readyToDrawMs={now-readyAt:F1} {appliedSource}"));
            if (resumeAt > 0)
            {
                log.Receive(FormattableString.Invariant($"resumeMs={now-resumeAt:F1}"));
                resumeAt = 0;
            }
        }

        void ReleaseInput(string reason)
        {
            if (receiver != null)
            {
                summary = Summary;
                receiver.Dispose();
                log.Receive($"end={reason} received={receiver.Received} revision={receiver.Revision} bytes={receiver.Bytes} merged={receiver.Coalesced} superseded={superseded} applied={applied} rendered={drawn} lastDrawn={DrawnVersion} gpuPoints={uploaded} fullPoints={full}");
                receiver = null;
            }
            pending = null;
            // The final valid map stays interactive after tracking loss too.
            // Let the preview drain and the local sender stop via UpdateVideo.
            if (reason != "complete" && reason != "partial")
            {
                preview?.Dispose();
                preview = null;
                server?.Dispose();
                server = null;
            }
            log?.FlushConsole(128);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Camera.onPostRender -= PostRender;
            ReleaseInput("stop");
            rig?.Dispose();
            if (viewer) viewer.EndLive();
            log?.Dispose();
        }
    }
}
#endif
