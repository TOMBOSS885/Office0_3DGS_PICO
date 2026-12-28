#if UNITY_EDITOR_WIN
using UnityEngine;
using UnityEngine.XR;
using Keyboard=UnityEngine.InputSystem.Keyboard;

namespace RoomXR
{
    internal struct PreviewHand
    {
        public bool tracked,trigger,look,clear,grip;
        public Pose pose;
        public Vector2 stick;
        // A stick held off-centre when the grip is released must not
        // instantly move the player or snap-turn the entire room.
        public static Vector2 NavigationAxis(Vector2 axis,bool grip,ref bool blocked){
            blocked=grip || (blocked && axis.sqrMagnitude>.0001f);
            return blocked?Vector2.zero:axis;
        }
        public static bool Grip(InputDevice device)=>device.isValid &&
            ((device.TryGetFeatureValue(CommonUsages.gripButton,out bool held) && held) ||
             (device.TryGetFeatureValue(CommonUsages.grip,out float value) && value>.55f));

        public static PreviewHand Read(XRNode node,Transform space,bool wasPressed){
            var d=InputDevices.GetDeviceAtXRNode(node);
            if(!d.isValid || (d.characteristics&InputDeviceCharacteristics.Controller)==0 ||
               (d.characteristics&InputDeviceCharacteristics.HandTracking)!=0 ||
               (d.TryGetFeatureValue(CommonUsages.isTracked,out bool tracked) && !tracked) ||
               !d.TryGetFeatureValue(CommonUsages.devicePosition,out var p) ||
               !d.TryGetFeatureValue(CommonUsages.deviceRotation,out var q) ||
               !(p.sqrMagnitude<1e8f) || !(Quaternion.Dot(q,q)>.5f && Quaternion.Dot(q,q)<1.5f))return default;
            d.TryGetFeatureValue(CommonUsages.triggerButton,out bool trigger);
            d.TryGetFeatureValue(CommonUsages.trigger,out float analog);
            d.TryGetFeatureValue(CommonUsages.primary2DAxis,out var stick);
            d.TryGetFeatureValue(CommonUsages.secondaryButton,out bool look);
            d.TryGetFeatureValue(CommonUsages.primaryButton,out bool primary);
            return new PreviewHand{tracked=true,trigger=trigger || analog>(wasPressed ? .35f : .7f),
                look=look,clear=node==XRNode.LeftHand && primary,stick=stick,grip=Grip(d),
                pose=new Pose(space.TransformPoint(p),space.rotation*q.normalized)};
        }
    }

    // Sample after locomotion, room anchoring and the shared gaze/LOD update.
    // The trigger commits the very same query used for its visible tip.
    [DefaultExecutionOrder(1100),DisallowMultipleComponent]
    public sealed class PreviewPointing : MonoBehaviour
    {
        struct Buttons
        {
            public bool tracked,held,look,clear;
            public Vector2 trim;
            public bool Poll(PreviewHand state,float dt,out bool gazeDown,out bool clearDown){
                gazeDown=clearDown=false;
                if(!state.tracked){this=default;return false;}
                // Require a release after focus regain or hot-plug with a
                // held button. Reconnecting must never send a point.
                bool trigger=tracked && state.trigger && !held;
                gazeDown=tracked && state.look && !look;
                clearDown=tracked && state.clear && !clear;
                held=state.trigger;look=state.look;clear=state.clear;tracked=true;
                if(!state.grip)trim=Vector2.zero;
                else if(state.stick.magnitude>.18f)
                    trim=Vector2.ClampMagnitude(trim+state.stick*(Mathf.Min(.05f,dt)*12f),12f);
                return trigger;
            }
        }
        GaussianViewer viewer;
        Camera head;
        Transform tracking;
        PreviewPointVisuals graphics;
        Buttons left,right;
        GaussianSurfaceIndex index;
        float selectedAt,reportAt;
        bool wasReady,hadEyes;
        GaussianCloud cloud;
        int records,eyePicks,leftPicks,rightPicks,headPicks;
        const string SummaryKey="RoomXR.LastPointingSummary";
        public static string LastSummary=>UnityEditor.SessionState.GetString(SummaryKey,"");
        public void Initialize(GaussianViewer v,Camera camera){
            viewer=v;head=camera;tracking=camera.transform.parent;
            if(Application.isPlaying)UnityEditor.SessionState.EraseString(SummaryKey);
        }
        internal bool HasModels=>graphics!=null && graphics.ModelsLoaded;
        internal void Cleanup(){
            graphics?.Dispose();graphics=null;
        }
        void ResetInput(){
            left=right=default;
            wasReady=false;hadEyes=false;
            graphics?.Visible(false);
        }
        void OnApplicationFocus(bool focused){if(!focused)ResetInput();}
        void OnApplicationPause(bool paused){if(paused)ResetInput();}
        void OnDisable(){
            ResetInput();
            Cleanup();
            if(viewer)viewer.ClearPoint();
        }
        void LateUpdate(){
            if(!viewer || !viewer.isActiveAndEnabled || !viewer.cloud || !viewer.previewPass ||
               !viewer.pointInteraction || !head || !tracking || !head.stereoEnabled || !Application.isFocused){
                ResetInput();return;
            }
            var hmd=InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if(!hmd.isValid || !hmd.TryGetFeatureValue(CommonUsages.isTracked,out bool tracked) || !tracked){
                ResetInput();return;
            }
            var keyboard=Keyboard.current;
            var l=PreviewHand.Read(XRNode.LeftHand,tracking,left.held);
            var r=PreviewHand.Read(XRNode.RightHand,tracking,right.held);
            Step(l,r,!l.tracked && !r.tracked && keyboard!=null && keyboard.spaceKey.wasPressedThisFrame,
                keyboard!=null && keyboard.backspaceKey.wasPressedThisFrame,Time.unscaledDeltaTime);
        }
        internal void Step(PreviewHand l,PreviewHand r,bool keyLook,bool keyClear,float dt){
            var surface=viewer.GetSurface();
            if(surface!=index || cloud!=viewer.cloud){
                if(!viewer.IsLive || cloud!=viewer.cloud){
                    ResetInput();viewer.ClearPoint();
                }
                index=surface;cloud=viewer.cloud;
            }
            if(surface==null){ResetInput();return;}
            bool ready=surface.Ready;
            if(graphics==null){
                graphics=new PreviewPointVisuals(head.transform);
                Debug.Log($"{(Application.isPlaying?"LIVE_POINTING":"TEST_POINTING")} models={graphics.ModelsLoaded} bytes={surface.Bytes}");
            }
            graphics.Visible(true);
            Matrix4x4 toWorld=viewer.CloudToWorld;
            bool leftDown=left.Poll(l,dt,out bool y,out bool x);
            bool rightDown=right.Poll(r,dt,out bool b,out _);
            bool lHit=Aim(true,l,left.trim,toWorld,out var lPoint);
            bool rHit=Aim(false,r,right.trim,toWorld,out var rPoint);
            bool eyes=viewer.usesEyeGaze;
            bool show=eyes || (viewer.allowHeadPointer && !viewer.requireTrackedEyes);
            var gaze=new Ray(head.transform.position,head.transform.TransformDirection(eyes?viewer.focusRay:Vector3.forward));
            Vector3 center=default;
            bool gHit=show && Cast(gaze,toWorld,out center);
            if(!gHit)center=gaze.GetPoint(Mathf.Min(viewer.pointerReach,2f));
            graphics.Gaze(show,eyes,center,gHit);
            if(Application.isPlaying && (leftDown || rightDown || b || y || keyLook || x || keyClear))
                Debug.Log($"LIVE_BUTTON LT={leftDown} RT={rightDown} B={b} Y={y} space={keyLook} clear={x||keyClear} ready={ready&&wasReady} hitL={lHit} hitR={rHit} hitGaze={gHit}");
            if(x || keyClear){
                viewer.ClearPoint();
                Debug.Log(Application.isPlaying?"LIVE_POINT cleared":"TEST_POINT cleared");
            }
            else if(ready && wasReady){
                // One confirmation per frame. An explicit trigger press
                // wins over a simultaneous B/Y, even if its own ray misses.
                if(rightDown || leftDown){
                    if(rightDown && rHit)Confirm(rPoint,toWorld,PointSource.RightRay);
                    else if(leftDown && lHit)Confirm(lPoint,toWorld,PointSource.LeftRay);
                    else if(Application.isPlaying)Debug.Log("LIVE_POINT skipped=no-surface");
                }else if(y || b || keyLook){
                    // A missing eye sample must never become a head selection.
                    if(gHit && eyes==hadEyes)Confirm(center,toWorld,eyes?PointSource.Eyes:PointSource.HeadForward);
                    else if(Application.isPlaying)Debug.Log("LIVE_POINT skipped=unavailable-or-unstable-gaze");
                }
            }
            hadEyes=eyes;wasReady=ready;
            var last=viewer.LastPoint;
            graphics.Selection(last?.Source,last.HasValue?toWorld.MultiplyPoint3x4(last.Value.ModelPosition):default,
                Mathf.Clamp01(1-(Time.unscaledTime-selectedAt)*3));
            if(Application.isPlaying && Time.unscaledTime>=reportAt){
                reportAt=Time.unscaledTime+3f;
                Debug.Log($"LIVE_POINTER ready={ready} source={(eyes?"eyes":show?"head":"none")} center={gHit} left={l.tracked}/{lHit} right={r.tracked}/{rHit} confirmed={records}");
            }
        }
        bool Cast(Ray ray,Matrix4x4 matrix,out Vector3 hit)=>index.Cast(ray,matrix,
            Mathf.Max(.06f,head.nearClipPlane),Mathf.Min(viewer.pointerReach,head.farClipPlane),
            viewer.opacityCutoff,viewer.pickRadius,out hit);
        bool Aim(bool isLeft,PreviewHand hand,Vector2 trim,Matrix4x4 matrix,out Vector3 point){
            point=default;
            if(!hand.tracked){
                graphics.Hand(isLeft,false,default,default,default,false,false);return false;
            }
            Quaternion aim=hand.pose.rotation*Quaternion.Euler(viewer.pointerEuler)*Quaternion.Euler(-trim.y,trim.x,0);
            Vector3 direction=aim*Vector3.forward;
            var ray=new Ray(hand.pose.position+direction*.065f,direction);
            bool hit=Cast(ray,matrix,out point);
            graphics.Hand(isLeft,true,hand.pose,ray,hit?point:ray.GetPoint(Mathf.Min(3,viewer.pointerReach)),hit,hand.grip);
            return hit;
        }
        void Confirm(Vector3 point,Matrix4x4 matrix,PointSource source){
            var result=new ScenePoint(point,matrix.inverse.MultiplyPoint3x4(point),source,cloud.name,
                viewer.LiveId,viewer.LiveFrame);
            selectedAt=Time.unscaledTime;
            switch(source){
                case PointSource.Eyes:eyePicks++;break;
                case PointSource.LeftRay:leftPicks++;break;
                case PointSource.RightRay:rightPicks++;break;
                case PointSource.HeadForward:headPicks++;break;
            }
            if(Application.isPlaying)
                UnityEditor.SessionState.SetString(SummaryKey,
                    $"眼动 {eyePicks}   左手 {leftPicks}   右手 {rightPicks}   头向 {headPicks}");
            viewer.ConfirmPoint(result);
            Debug.Log($"{(Application.isPlaying?"LIVE_POINT":"TEST_POINT")} source={source} confirmed={++records} mapFrame={result.MapFrame}");
        }
    }
}
#endif
