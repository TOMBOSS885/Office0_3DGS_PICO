using UnityEngine;
using UnityEngine.Rendering;

namespace RoomXR
{
    // One material per navigation rig. The same draw works with static and live maps.
    internal sealed class RoomVignette
    {
        internal TunnelingPolicy Motion;
        Material material;
        bool unavailable;
        int maskId;

        // Inner and outer radii are tangents of the half angles from eye forward.
        static Vector3 Profile(float inner, float outer, float opacity) =>
            new Vector3(Mathf.Tan(inner * Mathf.Deg2Rad), Mathf.Tan(outer * Mathf.Deg2Rad), opacity);

        static readonly Vector3 Low = Profile(33, 50, .80f);
        static readonly Vector3 High = Profile(23, 42, .98f);

        public void Prepare()
        {
            if (material || unavailable) return;
            var shader = Resources.Load<Shader>("RoomTunneling");
            if (!shader || !shader.isSupported)
            {
                unavailable = true;
                Debug.LogWarning("VR 移动暗角着色器不可用，继续显示完整视野。");
                return;
            }
            material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave, enableInstancing = true };
            maskId = Shader.PropertyToID("_ComfortMask");
        }

        public void Draw(Camera camera, TunnelingLevel level)
        {
            float fade = Motion.Sample(Time.frameCount, Time.unscaledDeltaTime, level);
            if (fade <= 0) return;
            Prepare();
            if (!material) return;

            var profile = level == TunnelingLevel.High ? High : Low;
            material.SetVector(maskId, new Vector4(profile.x, profile.y, profile.z * fade, 0));
            var draw = new RenderParams(material)
            {
                camera = camera,
                layer = camera.gameObject.layer,
                worldBounds = new Bounds(camera.transform.position, Vector3.one * (camera.nearClipPlane + 1f) * 2f),
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off
            };
            Graphics.RenderPrimitives(draw, MeshTopology.Triangles, 3, 1);
        }

        public void Release()
        {
            Motion = default;
            if (material) Object.Destroy(material);
            material = null;
            unavailable = false;
        }
    }
}
