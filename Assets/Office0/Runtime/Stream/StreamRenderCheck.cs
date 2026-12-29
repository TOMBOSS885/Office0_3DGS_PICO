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
        static Scene scene;
        static GaussianViewer viewer;
        static GaussianStreamSession session;
        static GaussianCloud source;
        static Camera cam;
        static RenderTexture target;
        static double deadline, next;
        static int capture, draws;
        static bool started;
        static ulong minCommit, minRam;
        static readonly string[] labels = { "initial", "growth", "rescan", "correction" };

        [MenuItem(Menu, true)]
        static bool Ready() => !started && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;

        [MenuItem(Menu)]
        public static void Run()
        {
            if (!Ready() || !PreviewMemory.Read(out minCommit, out minRam) ||
                minCommit < (10UL << 30) || minRam < (6UL << 30))
            {
                Debug.LogWarning("STREAM_CHECK preflight=blocked");
                return;
            }
            started = true;
            capture = draws = 0;
            next = 0;
            try
            {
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
                source = AssetDatabase.LoadAssetAtPath<GaussianCloud>("Assets/Office0/Data/office0.ply");
                if (!source || !file || file.model != source || file.enabled || !LiveGaussianSource.Selected(viewer) ||
                    live.source != LiveGaussianSource.Source.LocalSimulation)
                    throw new Exception("Office0 or live source unavailable");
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
                session.Connect(live);
                deadline = EditorApplication.timeSinceStartup + 75;
                EditorApplication.update += Tick;
                EditorApplication.quitting += Stop;
                AssemblyReloadEvents.beforeAssemblyReload += Stop;
                Debug.Log($"STREAM_CHECK start={session.Folder} gpu={SystemInfo.graphicsDeviceName}");
            }
            catch (Exception e) { Stop(); Debug.LogException(e); }
        }

        static void Tick()
        {
            try
            {
                double now = EditorApplication.timeSinceStartup;
                if (now < next) return;
                next = now + .012;
                if (EditorApplication.isPlayingOrWillChangePlaymode || now > deadline ||
                    !PreviewMemory.Read(out var commit, out var ram) || !PreviewMemory.Enough(commit, ram, 1UL << 30))
                    throw new OperationCanceledException("Stream check cancelled, timed out or memory low");
                minCommit = Math.Min(minCommit, commit);
                minRam = Math.Min(minRam, ram);
                session.Tick();
                if (session.Error != null) throw new Exception(session.Error);
                if (viewer.LiveFrame > 0 && viewer.LiveFrame != session.DrawnVersion)
                {
                    cam.Render();
                    if (viewer.LiveFrame == session.DrawnVersion)
                    {
                        draws++;
                        int tag = session.DisplayedTag;
                        if ((capture & (1 << tag)) == 0)
                        {
                            Save(labels[tag]);
                            capture |= 1 << tag;
                        }
                    }
                }
                if (!session.Finished) return;
                Compare();
            }
            catch (Exception e) { Stop(); Debug.LogException(e); }
        }

        static Color32[] Save(string name)
        {
            cam.Render();
            var active = RenderTexture.active;
            var image = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
            try
            {
                RenderTexture.active = target;
                image.ReadPixels(new Rect(0,0,target.width,target.height),0,0);
                File.WriteAllBytes(Path.Combine(session.Folder, name + ".png"), image.EncodeToPNG());
                return image.GetPixels32();
            }
            finally { RenderTexture.active = active; Object.DestroyImmediate(image); }
        }

        static void Compare()
        {
            if (viewer.cloud.Count != source.Count || viewer.VisibleCount < 1 || capture != 15)
                throw new InvalidDataException($"Missing points or stages, count={viewer.cloud.Count} stages={capture}");
            int revision = viewer.LiveFrame;
            int visible = viewer.VisibleCount;
            var live = Save("final");
            var surface = viewer.GetSurface();
            if (surface == null || !surface.Ready || !surface.Cast(new Ray(cam.transform.position,cam.transform.forward),
                    viewer.CloudToWorld, .06f, 15, viewer.opacityCutoff, viewer.pickRadius, out _))
                throw new Exception("No live surface at the center ray");
            session.Dispose();
            var file = viewer.GetComponent<StaticGaussianSource>();
            file.enabled = true;
            if (viewer.IsLive || viewer.cloud != source || file.model != source ||
                viewer.GetComponent<LiveGaussianSource>().enabled || !StaticGaussianSource.Selected(viewer))
                throw new InvalidOperationException("Static source was not restored");
            viewer.previewPass = true;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(.025f,.043f,.068f);
            StaticGaussianSource.UseAsset(viewer, source);
            var reference = Save("static");
            long difference = 0, lit = 0;
            for (int i = 0; i < reference.Length; i++)
            {
                Color32 a = live[i], b = reference[i];
                difference += Math.Abs(a.r-b.r) + Math.Abs(a.g-b.g) + Math.Abs(a.b-b.b);
                if (a.r>40 || a.g>40 || a.b>40) lit++;
            }
            double mae = difference / (3.0 * reference.Length);
            if (lit < 1000 || mae > 3) throw new Exception($"Render mismatch MAE={mae:F4}, lit={lit}");
            string result = FormattableString.Invariant($"STREAM_CHECK PASS sample=Office0Stream centerHit=true draws={draws} revision={revision} count={source.Count} visible={visible} lit={lit} rgbMAE={mae:F5} minCommitMiB={minCommit>>20} minRamMiB={minRam>>20}");
            File.WriteAllText(Path.Combine(session.Folder, "check.txt"), result);
            Debug.Log(result);
            Stop();
        }

        static void Stop()
        {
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
