#if UNITY_EDITOR_WIN
using UnityEditor;
using UnityEngine;
using UnityEngine.XR.Management;

namespace RoomXR
{
    // One explicit desktop Play. Override only the runtime settings instance
    // before XR Management's AfterAssembliesLoaded callback. No asset writes.
    [InitializeOnLoad]
    public static class DesktopStreamPreview
    {
        const string Key = "RoomXR.Stream.DesktopPlay";
        static XRGeneralSettings original, temporary;
        static double endAt;
        public static bool Requested => SessionState.GetBool(Key, false);

        static DesktopStreamPreview()
        {
            EditorApplication.playModeStateChanged += Transition;
            AssemblyReloadEvents.beforeAssemblyReload += Restore;
        }

        public static void StartPreview()
        {
            var viewer = Object.FindFirstObjectByType<GaussianViewer>();
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || !viewer ||
                (!LiveGaussianSource.Selected(viewer) && !(StaticGaussianSource.Selected(viewer) && viewer.cloud))) return;
            if (LiveGaussianSource.Selected(viewer) && viewer.GetComponent<LiveGaussianSource>().UsesLocalTrainer &&
                !PreviewMemory.CanStartMapping(out _, out _))
                PreviewMemory.RetireIdleWorkers();
            if (!PreviewMemory.CanStartMapping(out _, out _))
            {
                Debug.LogWarning("桌面验证需要 10 GiB 可用提交额度和 6 GiB 可用内存。");
                return;
            }
            SessionState.SetBool(Key, true);
            EditorApplication.EnterPlaymode();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void UseDesktop()
        {
            if (!Requested || temporary) return;
            original = XRGeneralSettings.Instance;
            temporary = ScriptableObject.CreateInstance<XRGeneralSettings>();
            temporary.hideFlags = HideFlags.HideAndDontSave;
            temporary.InitManagerOnStart = false;
            XRGeneralSettings.Instance = temporary;
        }

        static void Transition(PlayModeStateChange state)
        {
            if (!Requested) return;
            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                bool live = LiveGaussianSource.Selected(Object.FindFirstObjectByType<GaussianViewer>());
                if (!live)
                {
                    endAt = EditorApplication.timeSinceStartup + 40;
                    EditorApplication.update += Watch;
                }
                Debug.Log($"LIVE_DESKTOP xrLoader={XRGeneralSettings.Instance?.Manager?.activeLoader != null} limitSeconds={(live ? 0 : 40)}");
            }
            if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
                Cancel();
        }

        static void Watch()
        {
            if (EditorApplication.timeSinceStartup < endAt) return;
            EditorApplication.update -= Watch;
            EditorApplication.ExitPlaymode();
        }

        static void Restore()
        {
            EditorApplication.update -= Watch;
            if (!temporary) return;
            if (XRGeneralSettings.Instance == temporary) XRGeneralSettings.Instance = original;
            Object.DestroyImmediate(temporary);
            original = null;
        }

        public static void Cancel()
        {
            SessionState.EraseBool(Key);
            Restore();
        }
    }
}
#endif
