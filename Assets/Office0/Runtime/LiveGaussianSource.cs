using UnityEngine;
#if UNITY_EDITOR_WIN
using System;
using System.IO;
using UnityEditor;
using UnityEngine.InputSystem;
using UnityEngine.XR.Management;
#endif

namespace RoomXR
{
    [ExecuteAlways, DefaultExecutionOrder(800), DisallowMultipleComponent, RequireComponent(typeof(GaussianViewer))]
    [AddComponentMenu("3DGS/Live Gaussian Source")]
    public sealed class LiveGaussianSource : MonoBehaviour
    {
        public enum Source { Office0, TcpServer, RealSense }
        public enum Mapper { Fusion = 0, GpsSlam = 1 }
        public enum GpsPreset { Quick, Balanced, Detail }
        public Source source;
        public Mapper mapper;
        public GpsPreset gpsPreset;
        [Min(0)] public int gpsDevice;
        public int gpsBlocks = 98304;
        public bool gpsFloatRgb;
        public string host = "127.0.0.1";
        [Range(1, 65535)] public int port = 47652;
        [Min(1)] public int maxPoints = 1000000;
        [Range(1,30)] public int captureFps = 12;
        [Range(1,60)] public int publishEvery = 12;
        [Range(3,24)] public int sampleStride = 7;
        [Range(10,80)] public int voxelMm = 16;
        [Min(0)] public int frameLimit;
        public bool showRgbd = true;
        [Range(1, 30)] public int previewFps = 12;
        [Min(1)] public int previewPort = 47653;
        public string previewHost = "";
        public bool estimatePose;
        public string cameraSerial = "";

#if UNITY_EDITOR_WIN
        internal bool UsesLocalTrainer => source != Source.TcpServer && mapper == Mapper.GpsSlam;
        public string ModeName => source == Source.TcpServer ? "实时地图 · 外部 TCP" :
            (source == Source.RealSense ? "RealSense" : "Office0") + " · " +
            (mapper == Mapper.GpsSlam ? $"GPS-SLAM GPU / {gpsPreset}" :
            (source == Source.RealSense || estimatePose ? "轻量融合 / RGB-D 里程计" : "轻量融合 / 数据集位姿"));

        internal LocalMapper LocalBackend()
        {
            switch (mapper)
            {
                case Mapper.Fusion:
                    return LocalMapper.Fusion(sampleStride, voxelMm, source == Source.RealSense || estimatePose);
                case Mapper.GpsSlam:
                    if (!PreviewMemory.CanStartMapping(out var commit, out var ram))
                        throw new InvalidOperationException($"GPS-SLAM 需要可用提交 10 GiB、RAM 6 GiB。当前 {commit>>20} / {ram>>20} MiB。");
                    return LocalMapper.GpsSlam(GpsRoot, gpsPreset.ToString().ToLowerInvariant(), gpsDevice, gpsBlocks, gpsFloatRgb);
                default: throw new InvalidOperationException("未知建图算法，请重新选择。");
            }
        }

        static string PythonKey => "RoomXR.Stream.Python." + Application.dataPath;
        public static string Python
        {
            get => EditorPrefs.GetString(PythonKey, "");
            set => EditorPrefs.SetString(PythonKey, value);
        }

        // Local paths belong to this checkout, never to a scene or prefab.
        sealed class LocalDirectory
        {
            readonly string file, variable;
            string cached;
            public LocalDirectory(string filename, string environment)
            {
                file = Path.Combine(Path.GetDirectoryName(Application.dataPath), "UserSettings", filename);
                variable = environment;
            }
            public string Value
            {
                get
                {
                    if (cached != null) return cached;
                    try { if (File.Exists(file)) return cached = File.ReadAllText(file).Trim(); }
                    catch (Exception e) { Debug.LogWarning("无法读取路径配置。" + e.Message); }
                    return cached = Environment.GetEnvironmentVariable(variable) ?? "";
                }
                set
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.WriteAllText(file, value.Trim());
                    cached = value.Trim();
                }
            }
        }

        static LocalDirectory dataset, trainer;
        static LocalDirectory Dataset => dataset ??= new LocalDirectory("Office0Rgbd.txt", "ROOMXR_OFFICE_RGBD");
        static LocalDirectory Trainer => trainer ??= new LocalDirectory("GpsSlamRoot.txt", "GPS_SLAM_ROOT");
        public static string RgbdDirectory { get => Dataset.Value; set => Dataset.Value = value; }
        public static string GpsRoot { get => Trainer.Value; set => Trainer.Value = value; }

        public static bool Selected(GaussianViewer viewer) =>
            viewer && !viewer.mobilePass && viewer.TryGetComponent<LiveGaussianSource>(out var source) && source.isActiveAndEnabled;

        GaussianStreamSession session;
        bool restoreBackground, previousBackground;
        public string Status => session?.Status ?? "等待播放";
        public string Folder => session?.Folder;
        public bool Paused => session?.Paused ?? false;
        public bool CanPause => session != null && !session.Finished && session.Error == null;
        public string CameraStatus => session?.CameraStatus ?? "尚未启动";
        public bool CanReopenPreview => CanPause && session.CanReopenPreview;
        public string InputProgress => session?.Progress;
        public bool Finished => session?.Finished ?? false;
        public bool Failed => session?.Error != null;
        public bool Partial => session?.Partial != null;
        public string StreamSummary => session?.Summary ?? "等待输入";
        public void ReopenPreview() => session?.ReopenPreview();
        public void TogglePause() => session?.TogglePause();

        void OnEnable()
        {
            if (Application.isPlaying || !TryGetComponent<GaussianViewer>(out var viewer)) return;
            if (TryGetComponent<StaticGaussianSource>(out var file) && file.enabled) file.enabled = false;
            viewer.ReleaseEditView();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Attach()
        {
            if (UsbGazeCheck.Requested) return;
            var viewer = FindFirstObjectByType<GaussianViewer>();
            if (!Selected(viewer)) return;
            var camera = Camera.main;
            if (!camera)
            {
                Debug.LogError("实时高斯地图需要 MainCamera。");
                return;
            }
            var loader = XRGeneralSettings.Instance?.Manager?.activeLoader;
            bool stereo = loader && loader.GetType().FullName == "Unity.XR.PICO.LivePreview.PXR_PTLoader";
            viewer.GetComponent<LiveGaussianSource>().Begin(viewer, camera, stereo);
        }

        void Begin(GaussianViewer viewer, Camera camera, bool stereo)
        {
            if (session != null) return;
            try
            {
                var nav = camera.GetComponentInParent<RoomNavigation>();
                // Desktop has no PreviewStats owner. Keep consuming and drawing
                // maps while the operator interacts with the camera or logs.
                if (!stereo)
                {
                    previousBackground = Application.runInBackground;
                    Application.runInBackground = true;
                    restoreBackground = true;
                }
                session = new GaussianStreamSession(viewer, camera, nav, stereo);
                session.Connect(this);
                AssemblyReloadEvents.beforeAssemblyReload += Stop;
                EditorApplication.playModeStateChanged += Transition;
                EditorApplication.update += WatchMemory;
            }
            catch (Exception e)
            {
                Debug.LogWarning("LIVE_RX error=" + e.Message);
                Stop();
                Debug.LogError("地图输入启动失败。"+e.Message, this);
                EditorApplication.ExitPlaymode();
            }
        }

        double checkAt;
        double memoryWarningAt;
        void WatchMemory()
        {
            if (EditorApplication.timeSinceStartup < checkAt) return;
            checkAt = EditorApplication.timeSinceStartup + .5;
            if (PreviewMemory.Read(out var commit, out var ram) && PreviewMemory.Enough(commit, ram, 256UL << 20))
                return;
            if(EditorApplication.timeSinceStartup >= memoryWarningAt){
                memoryWarningAt=EditorApplication.timeSinceStartup+5;
                Debug.LogWarning("LIVE_RX safety=low_memory warning_only");
            }
        }

        void LateUpdate()
        {
            if (session == null) return;
            if (Application.isFocused && Keyboard.current?.pKey.wasPressedThisFrame == true) TogglePause();
            session.Tick();
        }

        void Transition(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode) Stop();
        }

        void OnDisable() => Stop();

        void Stop()
        {
            AssemblyReloadEvents.beforeAssemblyReload -= Stop;
            EditorApplication.playModeStateChanged -= Transition;
            EditorApplication.update -= WatchMemory;
            session?.Dispose();
            session = null;
            if (restoreBackground)
            {
                Application.runInBackground = previousBackground;
                restoreBackground = false;
            }
        }
#endif
    }
}
