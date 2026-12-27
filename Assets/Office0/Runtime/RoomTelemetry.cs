#if UNITY_ANDROID && !UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;
namespace RoomXR
{
    // Local Logcat only. Do not record user positions, controller coordinates or images.
    public sealed class RoomTelemetry : MonoBehaviour
    {
        readonly List<XRDisplaySubsystem> displays=new List<XRDisplaySubsystem>();
        GaussianViewer viewer;
        Camera head;
        float start;
        int frames,slowFrames;
        bool active;
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Attach(){
            var c=Camera.main;
            if(c && !c.TryGetComponent<RoomTelemetry>(out _))c.gameObject.AddComponent<RoomTelemetry>();
        }
        void Start(){
            head=GetComponent<Camera>();viewer=FindFirstObjectByType<GaussianViewer>();
            active=true;start=Time.realtimeSinceStartup;
            Debug.Log($"ROOM_BOOT version={Application.version} api={SystemInfo.graphicsDeviceType} gpu={SystemInfo.graphicsDeviceName} cloud={(viewer && viewer.cloud?viewer.cloud.Count:0)} supported={(viewer && viewer.shader && viewer.shader.isSupported)}");
        }
        void OnApplicationPause(bool paused){
            active=!paused;frames=slowFrames=0;start=Time.realtimeSinceStartup;
            Debug.Log("ROOM_PAUSE "+paused);
        }
        void LateUpdate(){
            if(!active||!head)return;
            ++frames;
            if(Time.unscaledDeltaTime>.021f)++slowFrames;
            float t=Time.realtimeSinceStartup;
            if(t-start<3f)return;
            displays.Clear();SubsystemManager.GetSubsystems(displays);
            float hz=0;int passes=0;
            foreach(var d in displays)if(d.running){d.TryGetDisplayRefreshRate(out hz);passes=d.GetRenderPassCount();break;}
            var h=InputDevices.GetDeviceAtXRNode(XRNode.Head);
            var l=InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            var r=InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            h.TryGetFeatureValue(CommonUsages.isTracked,out bool tracked);
            float ipd=head.stereoEnabled?Vector3.Distance(head.GetStereoViewMatrix(Camera.StereoscopicEye.Left).inverse.GetColumn(3),head.GetStereoViewMatrix(Camera.StereoscopicEye.Right).inverse.GetColumn(3)):0;
            var input=Unity.XR.PXR.PXR_HandTracking.GetActiveInputDevice();
            Debug.Log($"ROOM_XR fps={frames/(t-start):F1} refresh={hz:F0} stereo={head.stereoEnabled} twoEyeViews={ipd>.01f} passes={passes} size={XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight} headTracked={tracked} controllerL={l.isValid} controllerR={r.isValid} visible={(viewer?viewer.VisibleCount:0)} input={input} late={slowFrames}/{frames}");
            frames=slowFrames=0;start=t;
        }
    }
}
#endif
