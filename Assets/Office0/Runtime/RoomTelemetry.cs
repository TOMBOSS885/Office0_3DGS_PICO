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
        int frames;
        bool active;
        int phase;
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
            active=!paused;frames=0;start=Time.realtimeSinceStartup;
            Debug.Log("ROOM_PAUSE "+paused);
        }
        void LateUpdate(){
            if(!active||!head)return;
            ++frames;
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
            if(viewer && viewer.profileLevels){
                Debug.Log($"ROOM_PROFILE phase={phase} fps={frames/(t-start):F1} visible={viewer.VisibleCount} width={XRSettings.eyeTextureWidth} scale={XRSettings.renderViewportScale} radius={viewer.renderRadius}");
                if(++phase==3)viewer.renderRadius=1.6f;
                if(phase==5){viewer.renderRadius=2.1f;viewer.splatBudget=9000;}
                if(phase==7){viewer.splatBudget=0;XRSettings.renderViewportScale=.72f;}
                if(phase==9){XRSettings.renderViewportScale=1f;viewer.enabled=false;}
                if(phase==10){viewer.enabled=true;viewer.profileLevels=false;}
            }
            Debug.Log($"ROOM_XR fps={frames/(t-start):F1} refresh={hz:F0} stereo={head.stereoEnabled} twoEyeViews={ipd>.01f} passes={passes} size={XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight} headTracked={tracked} controllerL={l.isValid} controllerR={r.isValid} visible={(viewer?viewer.VisibleCount:0)} input={input}");
            frames=0;start=t;
        }
    }
}
#endif
