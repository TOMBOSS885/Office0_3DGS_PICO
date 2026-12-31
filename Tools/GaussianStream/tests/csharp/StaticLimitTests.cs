// Standalone Mono tests. Compile the real source, cloud and PLY reader with
// small Unity substitutes. No Unity project, GPU, importer or scene is opened.
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using RoomXR;
using UnityEngine;

internal static class StaticLimitTests
{
    static int checks;
    static void Check(bool ok, string description)
    {
        if (!ok) throw new Exception(description);
        checks++;
    }

    static void Reject(Action load, string expected)
    {
        try { load(); }
        catch (InvalidOperationException e)
        {
            Check(e.Message.Contains(expected), e.Message);
            return;
        }
        throw new Exception("Accepted invalid input: " + expected);
    }

    static GaussianCloud Cached(int count)
    {
        // The metadata path supplies Count without allocating millions of splats.
        var cloud = new GaussianCloud();
        cloud.DescribeStream(count, default);
        return cloud;
    }

    static void Invoke(StaticGaussianSource source, string callback) =>
        typeof(StaticGaussianSource).GetMethod(callback, BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(source, null);

    static void Write(string path, int count, int rows = 0, bool binary = false)
    {
        string format = binary ? "binary_little_endian" : "ascii";
        var text = new StringBuilder($"ply\nformat {format} 1.0\ncomment test\nelement vertex {count}\n");
        foreach (var field in "x y z f_dc_0 f_dc_1 f_dc_2 opacity scale_0 scale_1 scale_2 rot_0 rot_1 rot_2 rot_3".Split(' '))
            text.AppendLine("property float " + field);
        text.AppendLine("end_header");
        for (int i = 0; i < rows; i++) text.AppendLine($"{i} 2 3 0 0 0 0 -3 -3 -3 1 0 0 0");
        File.WriteAllText(path, text.ToString(), Encoding.ASCII);
    }

    public static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string path = Path.Combine(Path.GetTempPath(), "StaticLimit-" + Guid.NewGuid().ToString("N") + ".ply");
        try { Run(path); }
        finally { File.Delete(path); }
        Console.WriteLine($"STATIC_LIMIT PASS checks={checks} maxDecodedPoints=2");
    }

    static void Run(string path)
    {
        var viewer = new GaussianViewer();
        var old = Cached(3_450_000);
        Check(StaticGaussianSource.LimitFor(viewer) == 4_000_000, "legacy limit");
        StaticGaussianSource.UseAsset(viewer, old);
        Check(viewer.cloud == old, "legacy cached model above default importer limit");
        var source = new StaticGaussianSource { viewer = viewer };
        viewer.source = source;
        source.ApplySettings();
        Check(source.model == old && source.maxPoints == 4_000_000, "adopt old model");
        foreach (int count in new[] { -1, 0, 1, 3_000_001, 3_450_000, 4_000_000, 4_000_001, int.MaxValue })
        {
            bool accepted = StaticGaussianSource.CanLoad(viewer, count, out var reason);
            Check(accepted == (count > 0 && count <= 4_000_000) && accepted == (reason == null), "boundary " + count);
        }
        foreach (int invalid in new[] { 0, -1, 4_000_001 })
        {
            source.maxPoints = invalid;
            Reject(() => StaticGaussianSource.UseAsset(viewer, Cached(1)), "无效");
            Check(source.model == old && viewer.cloud == old, "invalid limit changed the selection");
        }

        source.maxPoints = 2;
        source.ApplySettings();
        Check(!viewer.cloud && source.model == old, "detach over-limit model");
        Check(!StaticGaussianSource.CheckPlayLimit(viewer, out var why) && why.Contains("3,450,000"), "Play after detach");
        source.maxPoints = old.Count;
        source.ApplySettings();
        Check(viewer.cloud == old && StaticGaussianSource.CheckPlayLimit(viewer, out _), "recover at exact limit");
        int loads = viewer.loads;
        Reject(() => StaticGaussianSource.UseAsset(viewer, Cached(old.Count + 1)), "3,450,001");
        Check(viewer.cloud == old && source.model == old && viewer.loads == loads && old, "rejected replacement");
        source.maxPoints--;
        Invoke(source, "OnValidate");
        Check(viewer.loads == loads, "no viewer work on the validation thread");
        Invoke(source, "Update");
        Check(!viewer.cloud && source.model == old, "serialized edit suspends display");
        source.maxPoints++;
        Invoke(source, "OnValidate");
        Invoke(source, "Update");
        Invoke(source, "Update");
        Check(viewer.cloud == old && viewer.loads == loads + 2, "undo recovers only once");

        // A truncated binary payload distinguishes a valid >3M header from
        // the importer's default rejection without allocating a large model.
        Write(path, old.Count, binary: true);
        Check(GaussianPly.VertexCount(path) == old.Count, "header only");
        try { GaussianPly.Load(path); throw new Exception("default parser accepted >3M header"); }
        catch (InvalidDataException e) { Check(e.Message.Contains("3,000,000"), "default parser limit changed"); }
        try { source.OpenFile(path); throw new Exception("accepted missing payload"); }
        catch (InvalidDataException e) { Check(e.Message.Contains("Truncated"), "unexpected 3M cutoff"); }
        Write(path, 4_000_001);
        Reject(() => source.OpenFile(path), "最多支持 4,000,000");
        Check(PreviewMemory.calls == 0 && viewer.cloud == old, "over-limit before memory preflight");
        Write(path, 500_000);
        try { source.OpenFile(path); throw new Exception("accepted missing payload"); }
        catch (EndOfStreamException) { }
        Check(PreviewMemory.calls == 1 && viewer.cloud == old, "low memory warning did not replace the old model");

        source.maxPoints = 2;
        Write(path, 2, rows: 2);
        source.OpenFile(path);
        var opened = viewer.cloud;
        Check(opened.Count == 2 && opened.Centers[1].x == 1 && opened == source.model && old, "read two rows");
        Write(path, 3, binary: true);
        Reject(() => source.OpenFile(path), "上限 2");
        Check(viewer.cloud == opened && source.model == opened && opened, "failed open lost owned model");
        source.maxPoints = 1;
        source.ApplySettings();
        Check(!viewer.cloud && source.model == opened && opened, "suspend owned model");
        source.maxPoints = 2;
        source.ApplySettings();
        Check(viewer.cloud == opened && opened, "recover without reopening file");
        File.WriteAllText(path, "ply");
        try { source.OpenFile(path); throw new Exception("incomplete header accepted"); }
        catch (EndOfStreamException) { Check(viewer.cloud == opened && opened, "truncated header lost owned model"); }
        File.WriteAllText(path, "not a ply\n");
        try { source.OpenFile(path); throw new Exception("malformed file accepted"); }
        catch (InvalidDataException) { Check(viewer.cloud == opened && opened, "parse failure lost owned model"); }
        Write(path, 1, rows: 1);
        source.OpenFile(path);
        Check(!opened && viewer.cloud.Count == 1, "replace and release directly owned model");
        opened = viewer.cloud;
        var staged = source.stagedCloud = Cached(1);
        Check(!StaticGaussianSource.UseAsset(viewer, staged) && !opened && staged, "staged asset and ownership");
        viewer.mobilePass = true;
        viewer.cloud = Cached(1);
        source.model = old;
        source.ApplySettings();
        Check(viewer.cloud != old && StaticGaussianSource.CheckPlayLimit(viewer, out _), "keep baked mobile cloud");
        viewer.mobilePass = false;
        viewer.previewPass = true;
        Check(!StaticGaussianSource.CheckPlayLimit(viewer, out _), "sampling cannot hide an oversized input");
        viewer.IsLive = true;
        Reject(() => source.OpenFile(path), "静态 PLY");
        Reject(() => StaticGaussianSource.UseAsset(viewer, staged), "静态 PLY");
        viewer.IsLive = viewer.previewPass = false;
        viewer.live = new LiveGaussianSource();
        Reject(() => StaticGaussianSource.UseAsset(viewer, staged), "静态 PLY");
        viewer.live.enabled = false;
        source.enabled = false;
        Reject(() => StaticGaussianSource.UseAsset(viewer, staged), "静态 PLY");
        source.enabled = true;
        source.maxPoints = old.Count;
        Invoke(source, "OnEnable");
        Check(viewer.cloud == old && StaticGaussianSource.Selected(viewer), "re-enable restores static model");
        Check(old && staged && PreviewMemory.calls == 1, "assets must not be destroyed");
    }
}

namespace RoomXR
{
    public sealed class GaussianViewer : MonoBehaviour
    {
        public enum Handedness { FlipY }
        public Handedness axis;
        public GaussianCloud cloud, stagedCloud;
        public Transform exampleAlignment;
        public bool mobilePass, previewPass, IsLive, drawInSceneView, autoLoadSingleImport, autoFrameNewFiles = true;
        public int loads;
        public void Load(GaussianCloud data, bool frame) { loads++; cloud = data; }
        public void ReleaseEditView() {}
    }
    public sealed class LiveGaussianSource : MonoBehaviour
    {
        public static bool Selected(GaussianViewer viewer) => viewer.live && viewer.live.enabled;
    }
    static class PreviewMemory
    {
        public static int calls;
        public static bool Check(string phase, long bytes) { calls++; return false; }
    }
}

namespace UnityEngine
{
    public class Object
    {
        bool destroyed;
        public string name;
        public static implicit operator bool(Object value) => value != null && !value.destroyed;
        protected static void Destroy(Object value) => value.destroyed = true;
        protected static void DestroyImmediate(Object value) => Destroy(value);
    }
    public class MonoBehaviour : Object
    {
        public bool enabled = true;
        public bool isActiveAndEnabled => enabled;
        public GaussianViewer viewer;
        public StaticGaussianSource source;
        public LiveGaussianSource live;
        protected T GetComponent<T>() where T : class => viewer as T;
        public bool TryGetComponent<T>(out T component) where T : class
        {
            component = source as T ?? viewer as T ?? live as T;
            return component != null;
        }
    }
    public class ScriptableObject : Object { public static T CreateInstance<T>() where T : new() => new T(); }
    public class Transform {}
    public static class Application { public static bool isPlaying => false; }
    public static class Debug { public static void LogWarning(string reason, Object context) {} }
    public class Min : Attribute { public Min(int n) {} }
    public class RequireComponent : Attribute { public RequireComponent(Type t) {} }
    public class AddComponentMenu : Attribute { public AddComponentMenu(string name) {} }
    public class ExecuteAlways : Attribute {}
    public class DisallowMultipleComponent : Attribute {}
    public class PreferBinarySerialization : Attribute {}
    public class SerializeField : Attribute {}
    public class HideInInspector : Attribute {}
    // Geometry math is outside these tests. Only Count and row order are asserted.
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 zero => default;
    }
    public struct Vector4
    {
        public float x;
        public Vector4(float x, float y, float z, float w) { this.x = x; }
    }
    public struct Bounds { public Bounds(Vector3 p, Vector3 s) {} public void Encapsulate(Vector3 p) {} }
    public struct Quaternion
    {
        public Quaternion(float x, float y, float z, float w) {}
        public Quaternion normalized => this;
        public static float Dot(Quaternion a, Quaternion b) => 1;
    }
    public struct Matrix4x4
    {
        public float m00, m01, m02, m11, m12, m22;
        public Matrix4x4 transpose => this;
        public static Matrix4x4 TRS(Vector3 p, Quaternion q, Vector3 s) => default;
        public static Matrix4x4 operator *(Matrix4x4 a, Matrix4x4 b) => a;
    }
    public static class Mathf
    {
        public static float Max(float x, float y) => Math.Max(x, y);
        public static float Exp(float x) => (float)Math.Exp(x);
        public static float Sqrt(float x) => (float)Math.Sqrt(x);
        public static float Clamp(float x, float min, float max) => x;
        public static ushort FloatToHalf(float n) => 0;
    }
}
