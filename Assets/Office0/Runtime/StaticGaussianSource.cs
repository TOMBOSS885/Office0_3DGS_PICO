using System;
using UnityEngine;

namespace RoomXR
{
    // Own the authored PLY and its placement independently of the displayed GPU view.
    [ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(GaussianViewer))]
    [AddComponentMenu("3DGS/Static Gaussian Source")]
    public sealed class StaticGaussianSource : MonoBehaviour
    {
        public GaussianCloud model;
        public GaussianViewer.Handedness axis = GaussianViewer.Handedness.FlipY;
        public bool drawInSceneView = true;
        public bool autoLoadSingleImport = true;
        public bool autoFrameNewFiles = true;
        public GaussianCloud stagedCloud;
        public Transform exampleAlignment;
        [SerializeField, HideInInspector] bool initialized;
        GaussianCloud owned;

        // Existing scenes predate the two inputs. Adopt their settings once.
        void Reset() => Adopt(GetComponent<GaussianViewer>());

        void Adopt(GaussianViewer viewer)
        {
            model = viewer.cloud;
            axis = viewer.axis;
            drawInSceneView = viewer.drawInSceneView;
            autoLoadSingleImport = viewer.autoLoadSingleImport;
            autoFrameNewFiles = viewer.autoFrameNewFiles;
            stagedCloud = viewer.stagedCloud;
            exampleAlignment = viewer.exampleAlignment;
            initialized = true;
        }

        public void ApplySettings() => ApplySettings(true);

        void ApplySettings(bool load)
        {
            var viewer = GetComponent<GaussianViewer>();
            if (!initialized) Adopt(viewer);
            if (!Selected(viewer) || viewer.mobilePass || viewer.previewPass) return;
            viewer.axis = axis;
            viewer.drawInSceneView = drawInSceneView;
            viewer.autoLoadSingleImport = autoLoadSingleImport;
            viewer.autoFrameNewFiles = autoFrameNewFiles;
            viewer.stagedCloud = stagedCloud;
            viewer.exampleAlignment = exampleAlignment;
            if (load && viewer.cloud != model) viewer.Load(model, false);
        }

        public static bool Selected(GaussianViewer viewer)
        {
            if (!viewer) return false;
#if UNITY_EDITOR_WIN
            if (LiveGaussianSource.Selected(viewer)) return false;
#endif
            return !viewer.TryGetComponent<StaticGaussianSource>(out var source) || source.enabled;
        }

        void OnEnable()
        {
#if UNITY_EDITOR_WIN
            if (!Application.isPlaying && TryGetComponent<LiveGaussianSource>(out var live) && live.enabled)
                live.enabled = false;
#endif
            ApplySettings();
        }

        void OnDisable()
        {
#if UNITY_EDITOR_WIN
            if (!Application.isPlaying && TryGetComponent<GaussianViewer>(out var viewer))
                viewer.ReleaseEditView();
#endif
        }

        public void OpenFile(string path)
        {
            var viewer = GetComponent<GaussianViewer>();
            if (!isActiveAndEnabled || !Selected(viewer))
                throw new InvalidOperationException("请先选择静态 PLY 加载。");
            var data = GaussianPly.Load(path);
            try { viewer.Load(data, viewer.autoFrameNewFiles); }
            catch { Release(data); throw; }
            Release(owned);
            owned = data;
            model = data;
        }

        public static bool UseAsset(GaussianViewer viewer, GaussianCloud asset)
        {
            if (!asset || !Selected(viewer))
                throw new InvalidOperationException("请先选择静态 PLY 加载。");
            if (viewer.TryGetComponent<StaticGaussianSource>(out var source))
            {
                if (!source.initialized) source.Adopt(viewer);
                source.model = asset;
                source.ApplySettings(false);
            }
            bool frame = viewer.autoFrameNewFiles && asset != viewer.stagedCloud;
            viewer.Load(asset, frame);
            if (source && source.owned != asset)
            {
                Release(source.owned);
                source.owned = null;
            }
            return frame;
        }

        static void Release(GaussianCloud data)
        {
            if (!data) return;
            if (Application.isPlaying) Destroy(data);
            else DestroyImmediate(data);
        }

        void OnDestroy() => Release(owned);
    }
}
