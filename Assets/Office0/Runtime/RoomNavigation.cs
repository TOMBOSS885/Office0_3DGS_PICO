using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;
using System.Collections.Generic;
using XRDevice=UnityEngine.XR.InputDevice;
using XRInputs=UnityEngine.XR.CommonUsages;

namespace RoomXR
{
    [DisallowMultipleComponent]
    public sealed class RoomNavigation : MonoBehaviour
    {
        public Camera head;
        public Transform offset;
        public Transform spawn;
        public GaussianViewer viewer;
        [Min(.05f)] public float walkSpeed=1.1f;
        [Range(10,90)] public float snapDegrees=30;
        [Range(.05f,.6f)] public float stickDeadzone=.18f;
        [Min(.1f)] public float mouseSensitivity=.15f;
        [Tooltip("Clamps only software motion. Never clamps the tracked HMD.")]
        public bool useRoomLimits=true;
        public Bounds roomLimits=new Bounds(Vector3.up*1.5f,new Vector3(4,3,4));
        public bool allowVerticalMotion=true;
        [Tooltip("Place the tracked viewer at the authored eye pose on startup and reset. Keeps headset pitch and roll live.")]
        public bool anchorAtSpawn;
        bool anchored;
        int validTrackingFrames;
        [Tooltip("In the optional PICO hand mode, hold index pinch to move. Release to stop.")]
        public bool allowHandMovement=true;
        [Range(.2f,1f)] public float pinchHoldSeconds=.45f;
        float pinchTimer;
        int previousPinch;
        bool handInputEnabled;
        [Tooltip("Ignore the sample room limits for newly imported models.")] public bool freeForImportedFiles=true;
        public bool desktopOverlay=true;
        public bool IsXR {get; private set;}
        readonly List<XRDisplaySubsystem> displays=new List<XRDisplaySubsystem>();
        XRDevice left,right;
        bool snapReady=true,resetHeld;
#if UNITY_EDITOR_WIN
        bool blockLeftStick,blockRightStick;
#endif
        Vector3 initialLocal;

        float lastCheck=-10;
        bool externalFrame;
        void Awake(){
            if(!head)return;
            initialLocal=head.transform.localPosition;
#if UNITY_ANDROID && !UNITY_EDITOR
            handInputEnabled=Unity.XR.PXR.PXR_ProjectSetting.GetProjectConfig().handTracking;
#endif
            InspectXR();
        }
        void Start(){
            if(!head)return;
            if(viewer && viewer.cloud && viewer.autoFrameNewFiles && viewer.stagedCloud!=viewer.cloud)
                Frame(viewer.SceneBounds);
            else if(!IsXR)ResetView();
        }
        void InspectXR(){
            displays.Clear();SubsystemManager.GetSubsystems(displays);
            IsXR=displays.Exists(d=>d.running);
#if UNITY_EDITOR
            // With no HMD, a pose driver can otherwise reset mouse look at BeforeRender.
            if(head && head.TryGetComponent<UnityEngine.InputSystem.XR.TrackedPoseDriver>(out var driver))
                driver.enabled=IsXR;
#endif
            lastCheck=Time.unscaledTime;
        }
        public void Frame(Bounds bounds){
            if(!head)return;
            externalFrame=true;
            var radius=Mathf.Max(.12f,bounds.extents.magnitude);
            head.farClipPlane=Mathf.Max(80,radius*12);
            head.nearClipPlane=Mathf.Clamp(radius*.008f,.003f,.04f);
            float half=Mathf.Atan(Mathf.Tan(head.fieldOfView*Mathf.Deg2Rad*.5f)*Mathf.Min(1,head.aspect));
            float dist=radius/Mathf.Max(.1f,Mathf.Sin(half))*1.05f;
            Vector3 eye=bounds.center-Vector3.forward*dist;
            transform.rotation=Quaternion.identity;
            if(!(Application.isPlaying && IsXR)){
                head.transform.localRotation=Quaternion.identity;
                head.transform.localPosition=Vector3.zero;
            }
            transform.position+=eye-head.transform.position;
        }
        public void ResetView(){
            if(viewer && viewer.autoFrameNewFiles && viewer.cloud && viewer.cloud!=viewer.stagedCloud){Frame(viewer.SceneBounds);return;}
            externalFrame=false;
            if(!spawn||!head)return;
            Vector3 pos=spawn.position;
            if(IsXR){
                Vector3 look=Vector3.ProjectOnPlane(head.transform.forward,Vector3.up);
                if(look.sqrMagnitude>.001f)
                    transform.RotateAround(head.transform.position,Vector3.up,Vector3.SignedAngle(look,Vector3.ProjectOnPlane(spawn.forward,Vector3.up),Vector3.up));
                if(!anchorAtSpawn)pos.y=head.transform.position.y;
                anchored=true;
            }else{
                transform.rotation=Quaternion.Euler(0,spawn.eulerAngles.y,0);
                head.transform.localPosition=initialLocal;
                head.transform.rotation=spawn.rotation;
            }
            transform.position+=pos-head.transform.position;
        }
        void LateUpdate(){
            if(!anchorAtSpawn || anchored || !IsXR || !head || !spawn || !Application.isFocused)return;
            var hmd=InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if(!hmd.TryGetFeatureValue(XRInputs.isTracked,out bool tracked) || !tracked){
                validTrackingFrames=0;
                return;
            }
            if(++validTrackingFrames<6)return;
            ResetView();
            Debug.Log("ROOM_ANCHORED tracked spawn aligned");
        }
        Vector2 Axis(XRDevice device){
            if(!device.isValid||!device.TryGetFeatureValue(XRInputs.primary2DAxis,out var a))return Vector2.zero;
            return a.normalized*Mathf.Clamp01((a.magnitude-stickDeadzone)/(1-stickDeadzone));
        }
        void OnApplicationFocus(bool focused){
            pinchTimer=0;previousPinch=0;
        }
#if UNITY_ANDROID && !UNITY_EDITOR
        static bool Pinch(Unity.XR.PXR.HandType side){
            var aim=new Unity.XR.PXR.HandAimState();
            if(!Unity.XR.PXR.PXR_HandTracking.GetAimState(side,ref aim))return false;
            const Unity.XR.PXR.HandAimStatus required=Unity.XR.PXR.HandAimStatus.AimComputed |
                Unity.XR.PXR.HandAimStatus.AimRayValid | Unity.XR.PXR.HandAimStatus.AimIndexPinching;
            return (aim.aimStatus&required)==required;
        }
#endif
        void Update(){
            if(!head)return;
            if(Time.unscaledTime-lastCheck>1)InspectXR();
            float dt=Mathf.Min(.055f,Time.unscaledDeltaTime);
            var view=head.transform;
            Vector2 move=Vector2.zero;float vertical=0,speed=walkSpeed;
            if(IsXR){
#if UNITY_ANDROID && !UNITY_EDITOR
                if(!Application.isFocused)return;
                if(handInputEnabled && Unity.XR.PXR.PXR_HandTracking.GetActiveInputDevice()==Unity.XR.PXR.ActiveInputDevice.HandTrackingActive){
                    if(!allowHandMovement)return;
                    int dir=(Pinch(Unity.XR.PXR.HandType.HandRight)?1:0)-(Pinch(Unity.XR.PXR.HandType.HandLeft)?1:0);
                    if(dir==0 || dir!=previousPinch)pinchTimer=0;
                    previousPinch=dir;
                    if(dir!=0)pinchTimer+=dt;
                    if(pinchTimer>=pinchHoldSeconds){
                        var forwardHand=Vector3.ProjectOnPlane(view.forward,Vector3.up).normalized;
                        Translate(forwardHand*(dir*Mathf.Min(.55f,walkSpeed)*dt));
                    }
                    return;
                }
                previousPinch=0;pinchTimer=0;
#endif
                if(!left.isValid)left=InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
                if(!right.isValid)right=InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
                move=Axis(left);var r=Axis(right);
#if UNITY_EDITOR_WIN
                // While aiming, reserve only the held controller's stick.
                if(viewer && viewer.previewPass && viewer.pointInteraction){
                    if(!Application.isFocused)return;
                    move=PreviewHand.NavigationAxis(move,PreviewHand.Grip(left),ref blockLeftStick);
                    r=PreviewHand.NavigationAxis(r,PreviewHand.Grip(right),ref blockRightStick);
                }
#endif
                if(Mathf.Abs(r.x)<.28f)snapReady=true;
                if(snapReady&&Mathf.Abs(r.x)>.70f){
                    transform.RotateAround(view.position,Vector3.up,Mathf.Sign(r.x)*snapDegrees);snapReady=false;
                }
                if(allowVerticalMotion && Mathf.Abs(r.x)<.35f && Mathf.Abs(r.y)>.25f)vertical=r.y*.65f;
                bool reset=right.isValid&&right.TryGetFeatureValue(XRInputs.primaryButton,out bool a)&&a;
                if(reset&&!resetHeld)ResetView();
                resetHeld=reset;
            }else{
                var k=Keyboard.current;var m=Mouse.current;
                if(k!=null){
                    if(k.rKey.wasPressedThisFrame)ResetView();
                    if(k.fKey.wasPressedThisFrame && viewer&&viewer.cloud)Frame(viewer.SceneBounds);
                    if(k.hKey.wasPressedThisFrame)desktopOverlay=!desktopOverlay;
                    move=new Vector2(k.dKey.ReadValue()-k.aKey.ReadValue(),k.wKey.ReadValue()-k.sKey.ReadValue());
                    vertical=k.eKey.ReadValue()-k.qKey.ReadValue();
                    if(k.shiftKey.isPressed)speed*=2;
                }
                if(m!=null){
                    if(m.rightButton.isPressed||m.leftButton.isPressed){
                        var delta=m.delta.ReadValue()*mouseSensitivity;
                        var angles=view.eulerAngles;
                        view.rotation=Quaternion.Euler(Mathf.Clamp(Mathf.DeltaAngle(0,angles.x)-delta.y,-88f,88f),angles.y+delta.x,0);
                    }
                    float wheel=m.scroll.ReadValue().y;
                    if(Mathf.Abs(wheel)>0)Translate(view.forward*Mathf.Clamp(wheel*.0015f,-.5f,.5f));
                }
            }
            var forward=Vector3.ProjectOnPlane(view.forward,Vector3.up).normalized;
            var motion=forward*move.y+Vector3.Cross(Vector3.up,forward)*move.x+Vector3.up*vertical;
            if(motion.sqrMagnitude>.00001f)Translate(Vector3.ClampMagnitude(motion,1)*speed*dt);
        }
        void Translate(Vector3 delta){
            if(useRoomLimits && !(freeForImportedFiles && (externalFrame|| (viewer && viewer.cloud!=viewer.stagedCloud)))){
                var pos=head.transform.position;
                var aim=roomLimits.ClosestPoint(pos+delta);
                if(IsXR && Mathf.Abs(delta.y)<.00001f)aim.y=pos.y;
                delta=aim-pos;
            }
            transform.position+=delta;
        }
        void OnGUI(){
            if(IsXR||!desktopOverlay||!viewer)return;
            float s=Mathf.Clamp(Screen.width/1250f,.84f,1.35f);
            GUI.matrix=Matrix4x4.Scale(new Vector3(s,s,1));
            float w=Screen.width/s,h=Screen.height/s;
            var old=GUI.color;
            var font=new GUIStyle(GUI.skin.label){fontSize=13,alignment=TextAnchor.MiddleLeft};
            font.normal.textColor=new Color(.91f,.95f,.97f);
            GUI.color=new Color(.02f,.06f,.10f,.83f);
            GUI.DrawTexture(new Rect(15,15,Mathf.Min(404,w-30),36),Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(15,h-46,Mathf.Min(550,w-30),31),Texture2D.whiteTexture);
            GUI.color=old;
            GUI.Label(new Rect(26,15,w-36,36),"3DGS   /   "+viewer.Status+"    ·    "+viewer.VisibleCount.ToString("N0")+" visible",font);
            GUI.Label(new Rect(26,h-46,w-36,31),"Drag: Look    WASD: Move    Q / E: Height    R: Reset    F: Fit    H: Hide",font);
            GUI.matrix=Matrix4x4.identity;
        }
    }
}
