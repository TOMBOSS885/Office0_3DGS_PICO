using System;
using UnityEngine;

namespace RoomXR
{
    // Own the authored PLY and its placement independently of the displayed GPU view.
    [ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(GaussianViewer))]
    [AddComponentMenu("3DGS/Static Gaussian Source")]
    public sealed class StaticGaussianSource : MonoBehaviour
    {
        public const int MaxPoints = 4_000_000;
        [Min(1)] public int maxPoints = MaxPoints;
        public GaussianCloud model;
        public GaussianViewer.Handedness axis = GaussianViewer.Handedness.FlipY;
        public bool drawInSceneView = true;
        public bool autoLoadSingleImport = true;
        public bool autoFrameNewFiles = true;
        public GaussianCloud stagedCloud;
        public Transform exampleAlignment;
        [SerializeField, HideInInspector] bool initialized;
        GaussianCloud owned;
        volatile bool settingsDirty;

        // Legacy viewers have no source component. The PLY importer's default
        // is not a limit on a previously imported cloud.
        public static int LimitFor(GaussianViewer viewer) =>
            viewer && viewer.TryGetComponent<StaticGaussianSource>(out var source) ? source.maxPoints : MaxPoints;

        public static bool CanLoad(GaussianViewer viewer, int count, out string reason) =>
            CheckCount(count, LimitFor(viewer), out reason);

        public static bool CheckCount(int count, int limit, out string reason)
        {
            if (limit < 1 || limit > MaxPoints)
                reason = $"静态加载上限 {limit:N0} 无效，请设置为 1 至 {MaxPoints:N0}。";
            else if (count < 1)
                reason = "静态模型没有有效的高斯点。";
            else if (count > limit)
                reason = $"静态模型有 {count:N0} 个高斯，超过静态加载上限 {limit:N0}。" +
                    (count > MaxPoints ? $"最多支持 {MaxPoints:N0} 个，请更换模型。" : "请提高上限或更换模型。");
            else
                reason = null;
            return reason == null;
        }

        // A suspended cloud can be absent from the viewer. Check the authored
        // source as well, before preview sampling or the Play memory estimate.
        public static bool CheckPlayLimit(GaussianViewer viewer, out string reason)
        {
            reason = null;
            if (!viewer)
            {
                reason = "未找到静态模型的 Gaussian Viewer。";
                return false;
            }
            if (!viewer.mobilePass && viewer.TryGetComponent<StaticGaussianSource>(out var source) &&
                source.enabled && source.model && !CanLoad(viewer, source.model.Count, out reason))
                return false;
            return !viewer.cloud || CanLoad(viewer, viewer.cloud.Count, out reason);
        }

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

        // Undo and serialized edits can run OnValidate off the main thread.
        // The inspector calls ApplySettings immediately on a committed edit.
        void OnValidate() => settingsDirty = true;

        void Update()
        {
            if (settingsDirty) ApplySettings();
        }

        public void ApplySettings() => ApplySettings(true);

        void ApplySettings(bool load)
        {
            settingsDirty = false;
            var viewer = GetComponent<GaussianViewer>();
            if (!initialized) Adopt(viewer);
            if (!Selected(viewer) || viewer.mobilePass || viewer.previewPass) return;
            viewer.axis = axis;
            viewer.drawInSceneView = drawInSceneView;
            viewer.autoLoadSingleImport = autoLoadSingleImport;
            viewer.autoFrameNewFiles = autoFrameNewFiles;
            viewer.stagedCloud = stagedCloud;
            viewer.exampleAlignment = exampleAlignment;
            if (!load) return;
            if (model && !CanLoad(viewer, model.Count, out var reason))
            {
                // Keep the source (including a directly opened file) for recovery.
                // Detach the display and release its GPU resources immediately.
                if (viewer.cloud) viewer.Load(null, false);
                Debug.LogWarning(reason, this);
                return;
            }
            if (viewer.cloud != model) viewer.Load(model, false);
            ReleaseReplaced();
        }

        public static bool Selected(GaussianViewer viewer)
        {
            if (!viewer) return false;
#if UNITY_EDITOR_WIN
            if (viewer.IsLive || LiveGaussianSource.Selected(viewer)) return false;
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
            int count = GaussianPly.VertexCount(path);
            if (!CanLoad(viewer, count, out var reason)) throw new InvalidOperationException(reason);
            // Enforce the budget again on the actual stream, before allocation.
            var data = GaussianPly.Load(path, maxPoints);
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
            if (!CanLoad(viewer, asset.Count, out var reason)) throw new InvalidOperationException(reason);
            if (viewer.TryGetComponent<StaticGaussianSource>(out var source))
                source.ApplySettings(false);
            bool frame = viewer.autoFrameNewFiles && asset != viewer.stagedCloud;
            viewer.Load(asset, frame);
            if (source)
            {
                source.model = asset;
                source.ReleaseReplaced();
            }
            return frame;
        }

        void ReleaseReplaced()
        {
            if (owned == model) return;
            Release(owned);
            owned = null;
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
