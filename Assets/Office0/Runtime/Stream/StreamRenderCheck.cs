#if UNITY_EDITOR_WIN
using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace RoomXR
{
    // Real TCP, Unity graphics buffers, shader and pixel readback. The preview
    // scene owns all temporary objects. No Play transition or XR loader needed.
    internal static class StreamRenderCheck
    {
        const string Menu = "3DGS/验证本机收发与渲染（不启动头显）";
        const string UsbMenu = "3DGS/验证 RealSense 收发与渲染（不保存画面）";
        const string GpsOfficeMenu = "3DGS/GPS-SLAM 验证/Office0（48 帧）";
        const string GpsUsbMenu = "3DGS/GPS-SLAM 验证/RealSense（48 帧，不保存画面）";
        static Scene scene;
        static GaussianViewer viewer;
        static GaussianStreamSession session;
        static GaussianCloud source;
        static Camera cam;
        static RenderTexture target;
        static double deadline, next, videoDeadline;
        static int draws, initialCount;
        static int? previousWorkers;
        static bool started;
        static LiveGaussianSource.Source input;
        static LiveGaussianSource.Mapper mapper;
        static bool IsOffice => input == LiveGaussianSource.Source.Office0;
        const int Frames = 48;
        static ulong minCommit, minRam;

        [MenuItem(Menu, true)]
        [MenuItem(UsbMenu, true)]
        [MenuItem(GpsOfficeMenu, true)]
        [MenuItem(GpsUsbMenu, true)]
        static bool Ready() => !started && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;

        [MenuItem(Menu)]
        public static void Run() => StartCheck(LiveGaussianSource.Source.Office0);

        [MenuItem(UsbMenu)]
        public static void RunRealSense() => StartCheck(LiveGaussianSource.Source.RealSense);

        [MenuItem(GpsOfficeMenu)]
        public static void RunGpsOffice() => StartCheck(LiveGaussianSource.Source.Office0, LiveGaussianSource.Mapper.GpsSlam);

        [MenuItem(GpsUsbMenu)]
        public static void RunGpsUsb() => StartCheck(LiveGaussianSource.Source.RealSense, LiveGaussianSource.Mapper.GpsSlam);

        // For finite external GSP2 streams. Like the USB check, never save images.
        public static void RunTcp() => StartCheck(LiveGaussianSource.Source.TcpServer);

        static int Port(string key, int fallback)
        {
            string value = Environment.GetEnvironmentVariable(key);
            if (string.IsNullOrEmpty(value)) return fallback;
            if (int.TryParse(value, out int port) && port > 0 && port <= 65535) return port;
            throw new ArgumentException("Invalid TCP port in " + key);
        }

        static void StartCheck(LiveGaussianSource.Source requested, LiveGaussianSource.Mapper algorithm = LiveGaussianSource.Mapper.Fusion)
        {
            if (!Ready() || !PreviewMemory.CanStartMapping(out minCommit, out minRam))
            {
                Debug.LogWarning("STREAM_CHECK preflight=blocked");
                if (Application.isBatchMode) EditorApplication.Exit(2);
                return;
            }
            started = true;
            input = requested;
            mapper = algorithm;
            initialCount = draws = 0;
            next = videoDeadline = 0;
            try
            {
                // Batch startup can launch four idle asset workers just as CUDA
                // allocates its first training window. Imports have finished.
                if (Application.isBatchMode && mapper == LiveGaussianSource.Mapper.GpsSlam)
                {
                    previousWorkers = AssetDatabase.DesiredWorkerCount;
                    AssetDatabase.DesiredWorkerCount = 0;
                    if (AssetDatabase.DesiredWorkerCount == 0) AssetDatabase.ForceToDesiredWorkerCount();
                }
                scene = EditorSceneManager.OpenPreviewScene("Assets/Scenes/Office0Stream.unity");
                foreach (var root in scene.GetRootGameObjects())
                {
                    if (root.TryGetComponent<GaussianViewer>(out var v)) viewer = v;
                    if (root.TryGetComponent<RoomNavigation>(out var rig)) cam = rig.head;
                }
                if (!viewer || !cam || !viewer.shader || !viewer.shader.isSupported)
                    throw new Exception("Missing sample camera, renderer or shader");
                var file = viewer.GetComponent<StaticGaussianSource>();
                var live = viewer.GetComponent<LiveGaussianSource>();
                if (!file || file.enabled || !LiveGaussianSource.Selected(viewer))
                    throw new Exception("Live source unavailable");
                // Configure only the isolated preview scene, never the active one.
                live.source = input;
                live.mapper = mapper;
                if (input == LiveGaussianSource.Source.TcpServer)
                {
                    live.host = Environment.GetEnvironmentVariable("ROOMXR_CHECK_HOST") ?? "127.0.0.1";
                    live.previewHost = live.host;
                    live.port = Port("ROOMXR_CHECK_PORT", live.port);
                    live.previewPort = Port("ROOMXR_CHECK_VIDEO_PORT", live.previewPort);
                }
                live.showRgbd = true;
                viewer.cloud = null;
                viewer.gameObject.layer = 30;
                viewer.drawInSceneView = false;
                cam.enabled = false;
                cam.cullingMask = 1 << viewer.gameObject.layer;
                cam.stereoTargetEye = StereoTargetEyeMask.None;
                cam.nearClipPlane = .04f;
                cam.fieldOfView = 62;
                cam.allowHDR = cam.allowMSAA = false;
                cam.targetTexture = target = new RenderTexture(960, 540, 24, RenderTextureFormat.ARGB32);
                cam.aspect = target.width / (float)target.height;
                session = new GaussianStreamSession(viewer, cam, null, false);
                session.Connect(live, Frames);
                deadline = EditorApplication.timeSinceStartup + 75;
                EditorApplication.update += Tick;
                EditorApplication.quitting += Stop;
                AssemblyReloadEvents.beforeAssemblyReload += Stop;
                Debug.Log($"STREAM_CHECK start={session.Folder} gpu={SystemInfo.graphicsDeviceName}");
            }
            catch (Exception e) { Failed(e); }
        }

        static void Failed(Exception error)
        {
            Stop();
            Debug.LogException(error);
            if (Application.isBatchMode) EditorApplication.Exit(1);
        }

        static void Tick()
        {
            try
            {
                double now = EditorApplication.timeSinceStartup;
                if (now < next) return;
                next = now + .012;
                if (EditorApplication.isPlayingOrWillChangePlaymode || now > deadline)
                    throw new OperationCanceledException("Stream check cancelled, timed out or memory low");
                PreviewMemory.Read(out var commit, out var ram);
                PreviewMemory.Check("验证运行", 1L << 30);
                minCommit = Math.Min(minCommit, commit);
                minRam = Math.Min(minRam, ram);
                session.Tick();
                if (session.Error != null) throw new Exception(session.Error);
                if (session.Partial != null) throw new InvalidDataException(session.Partial);
                if (viewer.LiveFrame > 0 && viewer.LiveFrame != session.DrawnVersion)
                {
                    cam.Render();
                    if (viewer.LiveFrame == session.DrawnVersion)
                    {
                        draws++;
                        if (draws == 1)
                        {
                            initialCount = viewer.cloud.Count;
                            if (IsOffice) ReadPixels("first-input");
                        }
                    }
                }
                if (!session.Finished) return;
                if (!session.VideoClosed)
                {
                    if (videoDeadline == 0) videoDeadline = now + 5;
                    if (now < videoDeadline) return;
                    throw new InvalidDataException($"RGB-D preview did not close at the end of the session. {session.CameraStatus}");
                }
                if (session.LastVideoFrame < 0 || (ulong)session.LastVideoFrame != session.AppliedSourceFrame)
                {
                    if (videoDeadline == 0) videoDeadline = now + 1;
                    if (now < videoDeadline) return;
                    throw new InvalidDataException($"RGB-D frame {session.LastVideoFrame} differs from map source {session.AppliedSourceFrame}. {session.CameraStatus}");
                }
                Finish();
            }
            catch (Exception e) { Failed(e); }
        }

        static Color32[] ReadPixels(string name)
        {
            cam.Render();
            var active = RenderTexture.active;
            var image = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
            try
            {
                RenderTexture.active = target;
                image.ReadPixels(new Rect(0,0,target.width,target.height),0,0);
                if (IsOffice) File.WriteAllBytes(Path.Combine(session.Folder, name + ".png"), image.EncodeToPNG());
                return image.GetPixels32();
            }
            finally { RenderTexture.active = active; Object.DestroyImmediate(image); }
        }

        static void Finish()
        {
            if (draws < 2 || viewer.VisibleCount < 1 || (IsOffice && viewer.cloud.Count <= initialCount))
                throw new InvalidDataException("RGB-D fusion did not produce visible geometry");
            if ((input != LiveGaussianSource.Source.TcpServer && session.AppliedSourceFrame != Frames-1) ||
                session.DrawnVersion != viewer.LiveFrame)
                throw new InvalidDataException($"Last map uses frame {session.AppliedSourceFrame}, expected {Frames-1}. Check tracking and depth in sender.log.");
            int videoFrame = session.LastVideoFrame;
            int revision = viewer.LiveFrame, visible = viewer.VisibleCount, count = viewer.cloud.Count;
            var surface = viewer.GetSurface();
            bool hit = surface != null && surface.Ready && surface.Cast(new Ray(cam.transform.position,cam.transform.forward),
                    viewer.CloudToWorld, .06f, 15, viewer.opacityCutoff, viewer.pickRadius, out _);
            // USB cameras can legitimately have holes at the centre pixel.
            if (IsOffice && !hit)
                throw new Exception("No live surface at the center ray");
            var pixels = ReadPixels("rgbd-map");
            int lit = 0;
            foreach (var c in pixels) if (c.r>40 || c.g>40 || c.b>40) lit++;
            if (lit < 1000) throw new Exception("RGB-D map contains no visible pixels");
            // Hold the final map still and move only the observer in this
            // disposable scene. The RGB-D source never drives this transform.
            cam.transform.Translate(.12f, 0, 0, Space.Self);
            cam.transform.Rotate(0, 12, 0, Space.World);
            cam.Render();
            var other = ReadPixels("free-view");
            int different = 0;
            for (int i = 0; i < pixels.Length; ++i)
                if (Math.Abs(pixels[i].g - other[i].g) > 10) ++different;
            if (viewer.VisibleCount < 1 || different < pixels.Length / 50 || viewer.LiveFrame != revision)
                throw new Exception("Could not verify an independent view of the same map");
            session.Dispose();
            var file = viewer.GetComponent<StaticGaussianSource>();
            source = file.model;
            file.enabled = true;
            if (viewer.IsLive || !source || viewer.cloud != source ||
                viewer.GetComponent<LiveGaussianSource>().enabled || !StaticGaussianSource.Selected(viewer))
                throw new InvalidOperationException("Static source was not restored");
            int previous = file.maxPoints;
            file.maxPoints = source.Count - 1;
            if (StaticGaussianSource.CheckPlayLimit(viewer, out _)) throw new Exception("Static limit was ignored");
            file.maxPoints = source.Count;
            if (!StaticGaussianSource.CheckPlayLimit(viewer, out _)) throw new Exception("Exact-limit static model rejected");
            file.maxPoints = previous;
            string backend = input == LiveGaussianSource.Source.TcpServer ? "remote" : mapper.ToString();
            string result = $"STREAM_CHECK PASS input={input} mapper={backend} staticLimit=true centerHit={hit} draws={draws} revision={revision} sourceFrame={session.AppliedSourceFrame} videoFrame={videoFrame} count={count} visible={visible} lit={lit} changedPixels={different} minCommitMiB={minCommit>>20} minRamMiB={minRam>>20}";
            File.WriteAllText(Path.Combine(session.Folder, "check.txt"), result);
            Debug.Log(result);
            Stop();
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }

        static void Stop()
        {
            if (previousWorkers.HasValue)
            {
                AssetDatabase.DesiredWorkerCount = previousWorkers.Value;
                previousWorkers = null;
            }
            EditorApplication.update -= Tick;
            EditorApplication.quitting -= Stop;
            AssemblyReloadEvents.beforeAssemblyReload -= Stop;
            session?.Dispose();
            session = null;
            if (cam) cam.targetTexture = null;
            if (target) { target.Release(); Object.DestroyImmediate(target); }
            if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
            viewer = null;
            source = null;
            cam = null;
            started = false;
        }
    }
}
#endif
