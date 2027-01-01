#if UNITY_EDITOR_WIN
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.XR;

namespace RoomXR
{
    // Test uses the exact same receiver and PDC session as normal Play.
    // No target confirmations are forwarded to a real application listener.
    [InitializeOnLoad,DisallowMultipleComponent]
    public sealed class UsbGazeCheck : MonoBehaviour
    {
        const string RunKey="RoomXR.UsbNinePoint",ResultKey=RunKey+".Result";
        const float Warmup=3.5f,Dwell=2.3f;
        static readonly Vector2[] Points={Vector2.zero,new(-12,0),new(12,0),new(0,8),new(0,-8),
            new(-12,8),new(12,-8),new(12,8),new(-12,-8)};
        static double timeout;
        static UsbGazeCheck(){EditorApplication.playModeStateChanged+=State;}
        public static string Result=>SessionState.GetString(ResultKey,"");
        public static bool Requested=>SessionState.GetBool(RunKey,false);
        public static void CancelPending()=>SessionState.EraseBool(RunKey);
        public static void Begin(){
            SessionState.SetString(ResultKey,"测试已中止或未能连接 PICO。");
            SessionState.SetBool(RunKey,true);
            EditorApplication.EnterPlaymode();
        }
        static void State(PlayModeStateChange state){
            if(!Requested)return;
            if(state==PlayModeStateChange.EnteredPlayMode){
                timeout=EditorApplication.timeSinceStartup+42;
                EditorApplication.update-=Watch;EditorApplication.update+=Watch;
            }
            if(state==PlayModeStateChange.ExitingPlayMode || state==PlayModeStateChange.EnteredEditMode){
                SessionState.EraseBool(RunKey);EditorApplication.update-=Watch;
            }
        }
        static double nextCheck;
        static void Watch(){
            double time=EditorApplication.timeSinceStartup;
            if(time<nextCheck)return;
            nextCheck=time+.5;
            PreviewMemory.Check("眼动验证");
            if(time>=timeout)EditorApplication.ExitPlaymode();
        }
        readonly int[] frames=new int[9],valid=new int[9],nearby=new int[9],still=new int[9],stillNear=new int[9];
        readonly Renderer[] targets=new Renderer[9];
        Camera cameraRig;
        UsbGazeSource eyes;
        Renderer cursor;
        Material idle,active,cyan;
        Quaternion startRotation;
        Vector3 last;
        float elapsed,started,nextLog;
        int samples,changes,buttons;
        bool havePose,pressed,finished;
        static Vector3 Position(Vector2 deg)=>new Vector3(Mathf.Tan(deg.x*Mathf.Deg2Rad)*2,Mathf.Tan(deg.y*Mathf.Deg2Rad)*2,2);
        Renderer Dot(string label,Material ink){
            var dot=GameObject.CreatePrimitive(PrimitiveType.Sphere);
            dot.name=label;dot.transform.SetParent(transform,false);
            Destroy(dot.GetComponent<Collider>());
            var r=dot.GetComponent<Renderer>();r.sharedMaterial=ink;return r;
        }
        void Start(){
            cameraRig=GetComponent<Camera>();cameraRig.clearFlags=CameraClearFlags.SolidColor;
            cameraRig.backgroundColor=new Color(.033f,.066f,.11f);
            started=Time.realtimeSinceStartup;
            var shader=Shader.Find("Unlit/Color");
            idle=new Material(shader){color=new Color(.35f,.48f,.64f)};
            active=new Material(shader){color=new Color(1,.6f,.1f)};
            cyan=new Material(shader){color=new Color(.1f,1,.86f)};
            for(int i=0;i<9;i++){
                targets[i]=Dot("Target "+(i+1),idle);
                targets[i].transform.localPosition=Position(Points[i]);
            }
            cursor=Dot("USB eyes",cyan);cursor.transform.localScale=Vector3.one*.015f;cursor.enabled=false;
            eyes=gameObject.AddComponent<UsbGazeSource>();
        }
        static bool Down(XRNode side){
            var d=InputDevices.GetDeviceAtXRNode(side);
            return d.isValid && d.TryGetFeatureValue(CommonUsages.secondaryButton,out bool b) && b;
        }
        void LateUpdate(){
            if(finished)return;
            float wall=Time.realtimeSinceStartup-started;
            var hmd=InputDevices.GetDeviceAtXRNode(XRNode.Head);
            bool ok=cameraRig.stereoEnabled && XRSettings.eyeTextureWidth>0 && hmd.isValid &&
                hmd.TryGetFeatureValue(CommonUsages.isTracked,out bool tracked) && tracked;
            Vector3 gaze=default;
            bool live=ok && eyes.TryGetEyeDirection(out gaze);
            if(ok && (live || elapsed>0)){
                elapsed+=Mathf.Min(.05f,Time.unscaledDeltaTime);
                if(!havePose || elapsed<Warmup){startRotation=transform.rotation;havePose=true;}
            }
            int stage=elapsed<Warmup?-1:Mathf.FloorToInt((elapsed-Warmup)/Dwell);
            for(int i=0;i<9;i++){
                bool selected=i==Mathf.Max(0,stage);
                targets[i].sharedMaterial=selected?active:idle;
                targets[i].transform.localScale=Vector3.one*(selected?.052f:.018f);
            }
            cursor.enabled=live;
            if(live){
                cursor.transform.localPosition=gaze*(1.93f/gaze.z);
                if(samples>0 && Vector3.Angle(last,gaze)>.025f)changes++;
                last=gaze;samples++;
            }
            bool down=Down(XRNode.LeftHand)||Down(XRNode.RightHand);
            if(down&&!pressed&&live)buttons++;
            pressed=down;
            if(ok&&stage>=0&&stage<9&&elapsed-Warmup-stage*Dwell>.75f){
                frames[stage]++;
                if(live){
                    valid[stage]++;
                    bool near=Vector3.Angle(gaze,Position(Points[stage]))<5;
                    if(near)nearby[stage]++;
                    // The targets are parented to the camera. Report the
                    // stationary-head subset separately, without fitting gaze.
                    if(Quaternion.Angle(startRotation,transform.rotation)<4){
                        still[stage]++;
                        if(near)stillNear[stage]++;
                    }
                }
            }
            if(wall>=nextLog){
                nextLog=wall+2;
                Debug.Log($"USB_CHECK display={ok} {eyes.Summary} liveFrames={samples} changes={changes} buttons={buttons}");
            }
            if(elapsed>=Warmup+9*Dwell+.5f || wall>=38){
                finished=true;int count=0,strict=0;
                for(int i=0;i<9;i++){
                    if(valid[i]>=15&&valid[i]*2>=frames[i]&&nearby[i]*2>valid[i])count++;
                    if(still[i]>=15&&still[i]*2>=frames[i]&&stillNear[i]*2>still[i])strict++;
                }
                bool pass=elapsed>=Warmup+9*Dwell && count>=7 && changes>=20;
                string text=pass?"眼动验证通过":samples==0?"未收到有效 USB 眼动":"已收到眼动，跟随测试未通过";
                SessionState.SetString(ResultKey,$"{text} · 跟随 {count}/9 · 含头稳要求 {strict}/9 · B/Y {buttons} 次");
                Debug.Log($"USB_CHECK_RESULT pass={pass} matched={count} strict={strict} liveFrames={samples} changes={changes} buttons={buttons} {eyes.Summary}");
                EditorApplication.ExitPlaymode();
            }
        }
        void OnDestroy(){
            if(idle)Destroy(idle);if(active)Destroy(active);if(cyan)Destroy(cyan);
        }
    }
}
#endif
