#if UNITY_EDITOR_WIN
using System;
using UnityEngine;

namespace RoomXR
{
    // Source coordinates are metric, +X right, +Y down, +Z forward.
    // The pose is fixed for the session, independent of temporary bounds.
    internal readonly struct MapPlacement
    {
        public readonly Matrix4x4 ToWorld;
        public readonly Pose Spawn;

        public MapPlacement(float[] values)
        {
            Vector3 V(int index) => new Vector3(values[index], values[index+1], values[index+2]);
            Vector3 forward = V(3), up = V(6), look = V(12);
            if (Vector3.Cross(forward.normalized, up.normalized).sqrMagnitude < 1e-10f ||
                Vector3.ProjectOnPlane(look.normalized, Vector3.up).sqrMagnitude < 1e-10f)
                throw new ArgumentException("地图朝向或出生点无效");
            ToWorld = Matrix4x4.TRS(V(0), Quaternion.LookRotation(forward, up), new Vector3(1,-1,1));
            Spawn = new Pose(V(9), Quaternion.LookRotation(look, Vector3.up));
        }
    }

    internal sealed class StreamRig : IDisposable
    {
        readonly RoomNavigation nav;
        readonly Transform original, temporary;
        readonly bool anchor, limits;
        readonly Camera camera;
        readonly Color color;
        readonly CameraClearFlags clear;

        public StreamRig(RoomNavigation navigation, Camera camera)
        {
            nav = navigation;
            this.camera = camera;
            color = camera.backgroundColor;
            clear = camera.clearFlags;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.025f,.043f,.068f);
            if (!nav) return;
            original = nav.spawn;
            anchor = nav.anchorAtSpawn;
            limits = nav.useRoomLimits;
            temporary = new GameObject("Live map spawn") { hideFlags = HideFlags.HideAndDontSave }.transform;
            temporary.SetPositionAndRotation(camera.transform.position, camera.transform.rotation);
            nav.anchorAtSpawn = true;
            nav.useRoomLimits = false;
            nav.spawn = temporary;
        }

        public void Place(Pose pose)
        {
            if (nav)
            {
                temporary.SetPositionAndRotation(pose.position, pose.rotation);
                nav.ResetView();
            }
            else camera.transform.SetPositionAndRotation(pose.position, pose.rotation);
        }

        public void Dispose()
        {
            if (nav)
            {
                nav.spawn = original;
                nav.anchorAtSpawn = anchor;
                nav.useRoomLimits = limits;
            }
            if (camera)
            {
                camera.clearFlags = clear;
                camera.backgroundColor = color;
            }
            if (temporary) UnityEngine.Object.Destroy(temporary.gameObject);
        }
    }
}
#endif
