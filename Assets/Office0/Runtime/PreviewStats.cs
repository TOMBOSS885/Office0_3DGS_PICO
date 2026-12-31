#if UNITY_EDITOR_WIN
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Management;
using System.Collections.Generic;
namespace RoomXR
{
    public sealed class PreviewStats : MonoBehaviour
    {
        GaussianCloud reduced,source;
        // Deterministic opacity-weighted sampling. For alpha a < t retain
        // with probability a/t and use alpha t. Keep all other attributes.
        public static GaussianCloud Prepare(GaussianViewer v){
            v.previewPass=true;
            var input=v.cloud;
            float t=v.previewOpacity;
            v.fastPreview=v.lodActive=false;
            v.lodPressure=.35f;v.focusRay=Vector3.forward;v.usesEyeGaze=false;
            // A SceneView may already have bound the desktop shader before
            // Start. Rebind even when retaining every source splat.
            if(input.Count<500000||t<=0||t>.5f){
                v.Load(input,false);
                Debug.Log($"LIVE_FULL source={input.Count} reason={(t<=0?"reference":input.Count<500000?"small-cloud":"invalid-threshold")} degrees={v.focusDegrees} opacity={t}");
                return null;
            }
            if(v.dynamicLod && input.Count<=PreviewLod.MaxCount){
                v.lodActive=true;
                v.Load(input,false);
                Debug.Log($"LIVE_LOD source={input.Count} degrees={v.focusDegrees} adaptive={v.adaptiveLod} opacity={t}");
                return null;
            }
            bool Keep(int i){
                uint x=unchecked((uint)i+1u);
                unchecked{
                    x=(x^(x>>16))*0x7feb352du;
                    x=(x^(x>>15))*0x846ca68bu;
                    x^=x>>16;
                }
                float a=input.Centers[i].w;
                return a>=v.opacityCutoff && a>t*((x>>8)*(1f/16777216));
            }
            int n=0;
            for(int i=0;i<input.Count;i++)if(Keep(i))n++;
            if(n==0||n==input.Count){v.Load(input,false);return null;}
            var centers=new Vector4[n];
            int stride=input.Words*4;
            var packed=new byte[checked(stride*n)];
            for(int i=0,j=0;i<input.Count;i++){
                if(!Keep(i))continue;
                var p=input.Centers[i];
                p.w=Mathf.Max(t,p.w);
                centers[j]=p;
                System.Buffer.BlockCopy(input.Packed,i*stride,packed,j*stride,stride);
                j++;
            }
            var result=ScriptableObject.CreateInstance<GaussianCloud>();
            result.name=input.name+"-preview";
            result.Init(centers,packed,input.Degree,input.Words,input.Bounds);
            bool staged=v.stagedCloud==input;
            if(staged)v.stagedCloud=result;
            v.fastPreview=true;
            v.Load(result,false);
            Debug.Log($"LIVE_SAMPLE from={input.Count} to={n} SH={input.Degree} target={t}");
            return result;
        }
        readonly List<XRDisplaySubsystem> displays=new List<XRDisplaySubsystem>();
        GaussianViewer viewer;
        Camera head;
        float start,warmupUntil;
        int frames,late;
        readonly float[] intervals=new float[2048];
        int samples,windows,defaultPace;
        int oldTarget,oldQueue,oldSync,oldAA;
        bool oldBackground,oldSceneView,configured,liveSession;
        readonly float[] drawn=new float[2048];
        int postCount,postLate,postFrame=-1,turnFrames;
        double lastPost;
        Quaternion lastLook;
        // Count one post-render callback per Unity frame, including multipass stereo.
        // This is a CPU timestamp, independent of headset video decoder statistics.
        void OnPostRender(){
            if(!head || !head.stereoEnabled || Time.frameCount==postFrame)return;
            postFrame=Time.frameCount;
            double now=Time.realtimeSinceStartupAsDouble;
            if(lastPost>0 && postCount<drawn.Length){
                float ms=(float)((now-lastPost)*1000);
                drawn[postCount++]=ms;
                if(ms>21f)postLate++;
                if(viewer && viewer.lodActive && viewer.adaptiveLod && now>=warmupUntil)feedback.Render(ms,pace);
                if(Quaternion.Angle(lastLook,head.transform.rotation)>.1f)turnFrames++;
            }
            lastPost=now;lastLook=head.transform.rotation;
        }
        bool measure;
        double last;
        int pace;
        double due;
        readonly List<InputDevice> trackers=new List<InputDevice>();
        float nextScan;
        PreviewFeedback feedback;
        Quaternion lastHead;
        bool havePose;
        PreviewPointing pointing;
        static bool ValidDirection(Vector3 v)=>v.sqrMagnitude>1e-6f && v.sqrMagnitude<1e8f && v.normalized.z>.25f;
        bool TryGaze(out Vector3 ray){
            ray=Vector3.forward;
            if(!viewer.preferEyeGaze)return false;
            var hmd=InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if(!hmd.TryGetFeatureValue(CommonUsages.isTracked,out bool tracked)||!tracked)return false;
            if(viewer.requireTrackedEyes){
                if(!viewer.usbEyes || !viewer.usbEyes.TryGetEyeDirection(out var usb) || !ValidDirection(usb))return false;
                ray=usb;
                return true;
            }
            if(viewer.eyeSource && viewer.eyeSource.isActiveAndEnabled && viewer.eyeSource is IPreviewEyeSource eyeSource){
                try{
                    if(eyeSource.TryGetEyeDirection(out var sample) && ValidDirection(sample)){
                        ray=sample.normalized;
                        return true;
                    }
                }catch(System.Exception ex){
                    Debug.LogException(ex,viewer.eyeSource);
                    viewer.eyeSource=null;
                }
            }
            if(Time.unscaledTime>=nextScan){
                nextScan=Time.unscaledTime+2f;
                InputDevices.GetDevicesWithCharacteristics(InputDeviceCharacteristics.EyeTracking,trackers);
            }
            // A stereo camera transform alone never qualifies as eye tracking.
            for(int j=-1;j<trackers.Count;j++){
                var device=j<0?hmd:trackers[j];
                if(!device.isValid || (device.TryGetFeatureValue(CommonUsages.isTracked,out bool valid) && !valid))continue;
                if(device.TryGetFeatureValue(Unity.XR.PXR.PXR_Usages.combineEyeVector,out var eyesDir) &&
                   ValidDirection(eyesDir) && (!device.TryGetFeatureValue(Unity.XR.PXR.PXR_Usages.combinedEyePoseStatus,out uint status) || status!=0)){
                    ray=eyesDir.normalized;return true;
                }
                if(!device.TryGetFeatureValue(CommonUsages.eyesData,out Eyes eyes)||
                    !eyes.TryGetFixationPoint(out var fixation))continue;
                if(!hmd.TryGetFeatureValue(CommonUsages.centerEyePosition,out Vector3 origin)||
                   !hmd.TryGetFeatureValue(CommonUsages.centerEyeRotation,out Quaternion rotation))continue;
                Vector3 dir=Quaternion.Inverse(rotation)*(fixation-origin);
                if(!ValidDirection(dir))continue;
                ray=dir.normalized;return true;
            }
            return false;
        }
        void UpdateDetail(float ms){
            bool gaze=TryGaze(out var ray);
            viewer.MeasuredEyes=gaze?ray:default;
            viewer.EyeTimeNs=gaze && viewer.usbEyes?viewer.usbEyes.SourceNs:0;
            // Filter only the detail region. Never delay or rotate the XR camera.
            viewer.focusRay=gaze && viewer.usesEyeGaze
                ? Vector3.Slerp(viewer.focusRay,ray,1f-Mathf.Exp(-ms*.055f)) : ray;
            viewer.usesEyeGaze=gaze;
            if(!viewer.lodActive||!viewer.adaptiveLod||pace<30||ms<=0f)return;
            var pose=head.transform.rotation;
            float speed=havePose && ms<100f?Quaternion.Angle(lastHead,pose)*1000f/ms:0;
            lastHead=pose;havePose=true;
            if(Time.realtimeSinceStartup>=warmupUntil)
                viewer.lodPressure=feedback.Tick(ms,pace,speed,viewer.lodPressure);
        }
        void SetGate(int hz){
            pace=hz;
            due=0;
            Debug.Log($"LIVE_GATE hz={hz} window={windows}");
        }
        // Only pace the preview host. No interpolation or filtering of tracked poses.
        void Update(){
            if(pace<30)return;
            double now=Time.realtimeSinceStartupAsDouble;
            if(due>now && due-now<.035){
                while(due-now>.002){
                    System.Threading.Thread.Sleep(1);
                    now=Time.realtimeSinceStartupAsDouble;
                }
                while(now<due){
                    System.Threading.Thread.SpinWait(15);
                    now=Time.realtimeSinceStartupAsDouble;
                }
            }
            due=System.Math.Max(now-.00025,due)+1.0/pace;
        }
        // Compare pacing under the same connected headset. Never drive the camera.
        void SetPacing(int fps,int depth){
            Application.targetFrameRate=fps;
            QualitySettings.maxQueuedFrames=depth;
            Debug.Log($"LIVE_TEST target={fps} queued={depth} window={windows}");
        }
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Attach(){
            var camera=Camera.main;
            if(!camera || camera.TryGetComponent<PreviewStats>(out _))return;
            var viewer=FindFirstObjectByType<GaussianViewer>();
            bool live=LiveGaussianSource.Selected(viewer) && !UsbGazeCheck.Requested;
            if(!viewer || (!viewer.cloud && !live) || viewer.mobilePass)return;
            var loader=XRGeneralSettings.Instance?.Manager?.activeLoader;
            bool pico=loader && loader.GetType().FullName=="Unity.XR.PICO.LivePreview.PXR_PTLoader";
            if(!pico)return;
            if(UsbGazeCheck.Requested){
                viewer.enabled=false;
                var nav=FindFirstObjectByType<RoomNavigation>();
                if(nav)nav.enabled=false;
                camera.gameObject.AddComponent<UsbGazeCheck>();
                return;
            }
            camera.gameObject.AddComponent<PreviewStats>();
        }
        void Start(){
            head=GetComponent<Camera>();viewer=FindFirstObjectByType<GaussianViewer>();
            if(!viewer || (!viewer.cloud && !viewer.IsLive)){enabled=false;return;}
            if(!viewer.IsLive && !PreviewMemory.Check("串流初始化",(long)viewer.cloud.Count*(16+viewer.cloud.Words*4+48))){
                viewer.SuspendForMemory();
                enabled=false;
                UnityEditor.EditorApplication.isPlaying=false;
                return;
            }
            oldTarget=Application.targetFrameRate;oldQueue=QualitySettings.maxQueuedFrames;
            oldSync=QualitySettings.vSyncCount;oldAA=QualitySettings.antiAliasing;
            oldBackground=Application.runInBackground;oldSceneView=viewer.drawInSceneView;
            liveSession=viewer.IsLive;
            configured=true;
            Application.runInBackground=true;
            QualitySettings.vSyncCount=0;QualitySettings.antiAliasing=0;
            viewer.drawInSceneView=false;
            source=viewer.cloud;
            if(!viewer.IsLive)reduced=Prepare(viewer);
            viewer.requireTrackedEyes=UsbGazeSource.Enabled;
            if(viewer.requireTrackedEyes && viewer.preferEyeGaze && !viewer.eyeSource)
                viewer.usbEyes=gameObject.AddComponent<UsbGazeSource>();
            Debug.Log($"LIVE_INPUT usbEyes={viewer.requireTrackedEyes} pointReceiver={(bool)viewer.pointReceiver}");
            pointing=gameObject.AddComponent<PreviewPointing>();
            pointing.Initialize(viewer,head);
            // Only the optional diagnostic workspace supplies session overrides.
            int requested=UnityEditor.SessionState.GetInt("RoomXR.Preview.Target",-1);
            int queued=UnityEditor.SessionState.GetInt("RoomXR.Preview.Queue",1);
            measure=UnityEditor.SessionState.GetBool("RoomXR.Preview.Measure",false);
            SubsystemManager.GetSubsystems(displays);
            foreach(var d in displays)if(d.running)
                d.SetPreferredMirrorBlitMode(viewer.previewMirror?XRMirrorViewBlitMode.LeftEye:XRMirrorViewBlitMode.None);
            SetPacing(requested,queued);
            defaultPace=viewer.previewHz;
            SetGate(measure?0:defaultPace);
            last=Time.realtimeSinceStartupAsDouble;
            Debug.Log($"LIVE_HOST batch={Application.isBatchMode} camera={head.enabled} active={Application.isFocused}");
            Debug.Log($"LIVE_TEST fast={viewer.fastPreview}");
            start=Time.realtimeSinceStartup;
            warmupUntil=start+2f;
            Debug.Log($"LIVE_PLAY gpu={SystemInfo.graphicsDeviceName} cloud={(viewer.cloud?viewer.cloud.Count:0)} SH={Mathf.Min(viewer.cloud?viewer.cloud.Degree:2,viewer.shDegree)} mobile={viewer.mobilePass} mirror={viewer.previewMirror} degrees={viewer.focusDegrees} opacity={viewer.previewOpacity} previewHz={viewer.previewHz} lodHz={viewer.lodRefreshHz}");
        }
        void OnDestroy(){
            if(pointing){pointing.enabled=false;Destroy(pointing);}
            if(!configured)return;
            Application.targetFrameRate=oldTarget;QualitySettings.maxQueuedFrames=oldQueue;
            QualitySettings.vSyncCount=oldSync;QualitySettings.antiAliasing=oldAA;
            Application.runInBackground=oldBackground;
            if(viewer){
                if(viewer.usbEyes){viewer.usbEyes.enabled=false;Destroy(viewer.usbEyes);viewer.usbEyes=null;}
                viewer.requireTrackedEyes=false;
                viewer.previewPass=false;viewer.fastPreview=false;viewer.lodActive=false;
                // LiveGaussianSource restores this before or after OnDestroy, depending
                // on the Play transition. Never overwrite its saved static flag.
                if(!liveSession)viewer.drawInSceneView=oldSceneView;
            }
            if(!reduced)return;
            if(viewer && viewer.stagedCloud==reduced)viewer.stagedCloud=source;
            if(viewer && viewer.cloud==reduced)viewer.Load(source,false);
            Destroy(reduced);
        }
        void LateUpdate(){
            if(!viewer || !head)return;
            double now=Time.realtimeSinceStartupAsDouble;
            float ms=(float)((now-last)*1000);
            last=now;
            if(viewer.lodActive || viewer.pointInteraction)UpdateDetail(ms);
            if(samples<intervals.Length)intervals[samples++]=ms;
            frames++;
            if(ms>21f)late++;
            float t=Time.realtimeSinceStartup;
            if(t-start<3f)return;
            displays.Clear();SubsystemManager.GetSubsystems(displays);
            int passes=0;float hz=0;
            foreach(var d in displays)if(d.running){passes=d.GetRenderPassCount();d.TryGetDisplayRefreshRate(out hz);break;}
            var h=InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if(viewer.usbEyes)Debug.Log("LIVE_USB "+viewer.usbEyes.Summary);
            if(viewer.lodActive)Debug.Log($"LIVE_LOD focus={(viewer.usesEyeGaze?"eyes":"head")} eyeDevices={trackers.Count} core={viewer.FocusCount} visible={viewer.VisibleCount} load={viewer.lodPressure:F3} updates={viewer.LodUpdates} deferred={viewer.LodDeferred} hz={viewer.lodRefreshHz}");
            h.TryGetFeatureValue(CommonUsages.isTracked,out bool tracked);
            float ipd=head.stereoEnabled?Vector3.Distance(head.GetStereoViewMatrix(Camera.StereoscopicEye.Left).inverse.GetColumn(3),head.GetStereoViewMatrix(Camera.StereoscopicEye.Right).inverse.GetColumn(3)):0;
            Debug.Log($"LIVE_XR fps={frames/(t-start):F1} stereo={head.stereoEnabled} twoEyeViews={ipd>.01f} passes={passes} size={XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight} headTracked={tracked} controllerL={InputDevices.GetDeviceAtXRNode(XRNode.LeftHand).isValid} controllerR={InputDevices.GetDeviceAtXRNode(XRNode.RightHand).isValid} visible={viewer.VisibleCount} late={late}/{frames}");
            System.Array.Sort(intervals,0,samples);
            Debug.Log($"LIVE_TIMING {System.DateTime.Now:HH:mm:ss.fff} hz={hz:F1} target={Application.targetFrameRate} queue={QualitySettings.maxQueuedFrames} p10={intervals[samples/10]:F2} p50={intervals[samples/2]:F2} p95={intervals[samples*95/100]:F2} p99={intervals[samples*99/100]:F2} max={intervals[samples-1]:F2} ms");
            if(postCount>0){
                System.Array.Sort(drawn,0,postCount);
                Debug.Log($"LIVE_RENDER gate={pace} p50={drawn[postCount/2]:F2} p95={drawn[postCount*95/100]:F2} p99={drawn[postCount*99/100]:F2} ms late={postLate}/{postCount} turning={turnFrames}");
            }
            postCount=postLate=turnFrames=0;
            frames=late=samples=0;start=t;windows++;
            if(measure)switch(windows){
                case 4:SetGate(defaultPace);break;
                case 8:viewer.fastPreview=false;Debug.Log("LIVE_TEST fast=false");break;
                case 12:viewer.fastPreview=reduced!=null;Debug.Log("LIVE_TEST fast="+viewer.fastPreview);break;
            }
        }
    }
}
#endif
