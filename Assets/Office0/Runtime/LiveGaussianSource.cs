using UnityEngine;
#if UNITY_EDITOR_WIN
using System;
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
        public enum Source { LocalSimulation, TcpServer }
        public Source source;
        public string host = "127.0.0.1";
        [Range(1, 65535)] public int port = 47652;
        [Min(1)] public int maxPoints = 1000000;
        public string simulationPly = "Assets/Office0/Data/office0.ply";
        public string simulationPose = "Tools/ExamplePose.json";
        [Min(50)] public int intervalMs = 600;

#if UNITY_EDITOR_WIN
        static string PythonKey => "RoomXR.Stream.Python." + Application.dataPath;
        public static string Python
        {
            get => EditorPrefs.GetString(PythonKey, "");
            set => EditorPrefs.SetString(PythonKey, value);
        }

        public static bool Selected(GaussianViewer viewer) =>
            viewer && !viewer.mobilePass && viewer.TryGetComponent<LiveGaussianSource>(out var source) && source.isActiveAndEnabled;

        GaussianStreamSession session;
        public string Status => session?.Status ?? "等待播放";
        public string Folder => session?.Folder;
        public bool Paused => session?.Paused ?? false;
        public bool CanPause => session != null && !session.Finished && session.Error == null;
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
                session = new GaussianStreamSession(viewer, camera, nav, stereo);
                session.Connect(this);
                AssemblyReloadEvents.beforeAssemblyReload += Stop;
                EditorApplication.playModeStateChanged += Transition;
                EditorApplication.update += WatchMemory;
            }
            catch (Exception e)
            {
                Stop();
                Debug.LogError("地图输入启动失败。"+e.Message, this);
                EditorApplication.ExitPlaymode();
            }
        }

        double checkAt;
        void WatchMemory()
        {
            if (EditorApplication.timeSinceStartup < checkAt) return;
            checkAt = EditorApplication.timeSinceStartup + .5;
            if (PreviewMemory.Read(out var commit, out var ram) && PreviewMemory.Enough(commit, ram, 256UL << 20))
                return;
            Debug.LogWarning("LIVE_RX safety=low_memory");
            Stop();
            EditorApplication.ExitPlaymode();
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
        }
#endif
    }
}
