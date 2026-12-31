#if UNITY_EDITOR_WIN
using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR.Hands;
using Object = UnityEngine.Object;

namespace RoomXR
{
    // Use the SDK rig and skin, but drive it from the Live Preview provider.
    // The prefab's Android callback would fight the streaming pose and ray.
    internal sealed class HandGestureModel : IDisposable
    {
        readonly GameObject root;
        readonly Transform[] bones;
        readonly SkinnedMeshRenderer skin;
        readonly Material material;
        readonly MaterialPropertyBlock props = new MaterialPropertyBlock();
        readonly Color tint;
        public bool Ready => skin && skin.sharedMesh && material && material.shader.isSupported;
        Transform Wrist => bones[XRHandJointID.Wrist.ToIndex()];

        public HandGestureModel(Transform parent, bool left, Color color)
        {
            tint = color;
            var prefab = Resources.Load<GameObject>(left ? "Prefabs/HandLeft" : "Prefabs/HandRight");
            if (!prefab) { Debug.LogWarning("PICO 手模型资源缺失，请检查 Integration SDK。"); return; }
            root = Object.Instantiate(prefab, parent, false);
            root.SetActive(false);
            var rig = root.GetComponent<PXR_Hand>();
            if (!rig || rig.handJoints.Count != 26)
            {
                Debug.LogWarning("PICO 手模型缺少 26 关节绑定。");
                return;
            }
            rig.enabled = false;
            var defaultRay = root.transform.Find("RayPose");
            if (defaultRay) defaultRay.gameObject.SetActive(false);

            // PICO indices 0,1 are palm,wrist. XR Hands starts with wrist,palm.
            bones = rig.handJoints.ToArray();
            (bones[0], bones[1]) = (bones[1], bones[0]);
            foreach (var renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!renderer.sharedMesh || renderer.bones.Length == 0) continue;
                skin = renderer;
                break;
            }
            if (!skin || !skin.sharedMaterial || !Wrist || Array.Exists(bones, bone => !bone))
            {
                Debug.LogWarning("PICO 手模型缺少蒙皮或腕关节。");
                return;
            }
            // Draw after splats, before the pointer. Never modify the SDK asset.
            material = new Material(skin.sharedMaterial) { renderQueue = 3050, hideFlags = HideFlags.HideAndDontSave };
            skin.sharedMaterial = material;
            skin.shadowCastingMode = ShadowCastingMode.Off;
            skin.receiveShadows = false;
            skin.updateWhenOffscreen = true;
        }

        public void Hide()
        {
            if (root && root.activeSelf) root.SetActive(false);
        }

        public void Show(in GestureHand hand, bool held)
        {
            if (!Ready) return;
            if (!root.activeSelf) root.SetActive(true);
            // Joints are in tracking space. Apply tracking-to-world exactly once,
            // retain the mesh bind offsets and rotate parents before children.
            if (hand.Space)
            {
                var space = hand.Space;
                for (int i = 0; i < bones.Length; ++i)
                {
                    if (!bones[i] || !hand.Joints.GetJoint(XRHandJointIDUtility.FromIndex(i)).TryGetPose(out var pose))
                        continue;
                    float norm = Quaternion.Dot(pose.rotation, pose.rotation);
                    if (!(norm > .5f && norm < 1.5f)) continue;
                    var rotation = space.rotation * pose.rotation.normalized;
                    if (i == 0) Wrist.SetPositionAndRotation(hand.Wrist, rotation);
                    else bones[i].rotation = rotation;
                }
            }
            props.SetColor("_InnerColor", held ? Color.white : Color.Lerp(tint, Color.white, .4f));
            props.SetColor("_OutColor", held ? new Color(.35f, 1, .65f) : tint);
            props.SetFloat("_MainAlpha", .91f);
            props.SetFloat("_PressIntensity", held ? 1f : 0f);
            props.SetVector("_ClickPosition", hand.Index);
            skin.SetPropertyBlock(props);
        }

        public void Dispose()
        {
            Hide();
            if (!material) return;
            if (Application.isPlaying) Object.Destroy(material);
            else Object.DestroyImmediate(material);
        }
    }
}
#endif
