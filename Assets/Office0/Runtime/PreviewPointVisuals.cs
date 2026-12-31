#if UNITY_EDITOR_WIN
using System;
using UnityEngine;
using UnityEngine.Rendering;
using Object=UnityEngine.Object;

namespace RoomXR
{
    // All indicators are world renderers seen by the XR camera. No OnGUI,
    // mirror texture, extra camera, colliders or screen-space overlay.
    internal sealed class PreviewPointVisuals : IDisposable
    {
        internal static readonly Color Eye=new Color(.12f,1f,.88f);
        internal static readonly Color Head=new Color(1f,.67f,.12f);
        internal static readonly Color Left=new Color(.38f,.76f,1f);
        internal static readonly Color Right=new Color(1f,.51f,.83f);
        readonly Material ink;
        readonly Mesh quad;
        readonly MaterialPropertyBlock props=new MaterialPropertyBlock();
        readonly GameObject root;
        readonly Transform eye;
        readonly Renderer cursor,marker;
        readonly HandView left,right;
        public bool ModelsLoaded=>left.Model && right.Model;

        static GameObject Child(Transform parent,string name){
            var go=new GameObject(name){hideFlags=HideFlags.DontSave};
            go.transform.SetParent(parent,false);
            return go;
        }
        static void Configure(Renderer renderer,Material mat){
            renderer.sharedMaterial=mat;
            renderer.shadowCastingMode=ShadowCastingMode.Off;
            renderer.receiveShadows=false;
            renderer.lightProbeUsage=LightProbeUsage.Off;
            renderer.reflectionProbeUsage=ReflectionProbeUsage.Off;
        }
        Renderer Ring(string name){
            var go=Child(root.transform,name);
            go.AddComponent<MeshFilter>().sharedMesh=quad;
            var r=go.AddComponent<MeshRenderer>();
            Configure(r,ink);r.enabled=false;
            return r;
        }
        void Style(Renderer r,Color color,float shape,bool hit){
            props.SetColor("_Tint",color);
            props.SetFloat("_Shape",shape);
            props.SetFloat("_Solid",hit?1:0);
            r.SetPropertyBlock(props);
        }
        void Place(Renderer ring,Vector3 position,Color color,float size,bool hit,bool selected=false){
            float distance=Vector3.Distance(position,eye.position);
            ring.enabled=distance>.055f;
            ring.transform.SetPositionAndRotation(position,eye.rotation);
            ring.transform.localScale=Vector3.one*(Mathf.Max(distance,.25f)*size);
            Style(ring,color,selected?2:1,hit);
        }
        sealed class HandView
        {
            public readonly GameObject Model;
            public readonly LineRenderer Beam;
            public readonly Renderer Tip;
            readonly GameObject group;
            readonly PreviewPointVisuals owner;
            readonly Color color;
            LineRenderer fingers;
            Renderer thumb,index,middle;
            public HandView(PreviewPointVisuals owner,bool left){
                this.owner=owner;color=left?Left:Right;
                group=Child(owner.root.transform,left?"Left controller":"Right controller");
                group.SetActive(false);
                // Use the SDK's PICO 4 models directly. ControllerLoader's
                // editor simulation can default to a different device family.
                var prefab=Resources.Load<GameObject>(left?"Controller/PICO 4 L":"Controller/PICO 4 R");
                if(prefab){
                    Model=Object.Instantiate(prefab,group.transform,false);
                    Model.SetActive(true);
                }else Debug.LogWarning("PICO 4 手柄预制体不可用，保留射线和落点。");
                Beam=Child(group.transform,"Pointer ray").AddComponent<LineRenderer>();
                Configure(Beam,owner.ink);
                Beam.useWorldSpace=true;Beam.positionCount=2;
                Beam.alignment=LineAlignment.View;Beam.textureMode=LineTextureMode.Stretch;
                Tip=owner.Ring(left?"Left hit":"Right hit");
                Tip.transform.SetParent(group.transform,false);
            }
            void ShowInput(bool tracked,bool gesture){
                if(group.activeSelf!=tracked)group.SetActive(tracked);
                if(!tracked)return;
                if(Model && Model.activeSelf==gesture)Model.SetActive(!gesture);
                if(fingers && fingers.gameObject.activeSelf!=gesture)fingers.gameObject.SetActive(gesture);
            }
            public void Show(bool tracked,Pose pose,Ray ray,Vector3 end,bool hit,bool trim){
                ShowInput(tracked,false);
                if(!tracked)return;
                if(Model)Model.transform.SetPositionAndRotation(pose.position,pose.rotation);
                ShowRay(ray,end,hit,trim);
            }
            public void ShowFingers(GestureHand hand,bool held,bool drawRay,Vector3 end,bool hit){
                ShowInput(hand.Sample.Tracked,true);
                if(!hand.Sample.Tracked)return;
                if(!fingers){
                    fingers=Child(group.transform,"Tracked fingertips").AddComponent<LineRenderer>();
                    Configure(fingers,owner.ink);
                    fingers.useWorldSpace=true;fingers.positionCount=6;
                    fingers.widthMultiplier=.006f;
                    thumb=owner.Ring("Thumb");index=owner.Ring("Index");middle=owner.Ring("Middle");
                    foreach(var tip in new[]{thumb,index,middle})tip.transform.SetParent(fingers.transform,false);
                }
                Color tint=held?Color.white:color;
                owner.Style(fingers,tint,0,true);
                fingers.SetPosition(0,hand.Thumb);fingers.SetPosition(1,hand.Wrist);
                fingers.SetPosition(2,hand.Knuckle);fingers.SetPosition(3,hand.Index);
                fingers.SetPosition(4,hand.Knuckle);fingers.SetPosition(5,hand.Middle);
                owner.Place(thumb,hand.Thumb,tint,.042f,true);
                owner.Place(index,hand.Index,tint,.042f,true);
                owner.Place(middle,hand.Middle,tint,.032f,true);
                if(drawRay)ShowRay(hand.Aim,end,hit,held);
                else Beam.enabled=Tip.enabled=false;
            }
            void ShowRay(Ray ray,Vector3 end,bool hit,bool trim){
                Beam.enabled=true;
                Color c=trim?Color.white:color;
                if(!hit)c.a=.45f;
                float d=Vector3.Distance(end,owner.eye.position);
                Beam.startWidth=.0035f;Beam.endWidth=Mathf.Clamp(d*.0045f,.0035f,.03f);
                Beam.SetPosition(0,ray.origin);Beam.SetPosition(1,end);
                owner.Style(Beam,c,0,hit);
                if(hit)owner.Place(Tip,end,c,.018f,true);
                else Tip.enabled=false;
            }
        }
        public PreviewPointVisuals(Transform eye){
            this.eye=eye;
            var shader=Shader.Find("Office0/Point Indicator");
            if(!shader || !shader.isSupported)throw new InvalidOperationException("Point Indicator shader unavailable");
            ink=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
            quad=new Mesh{name="Point cursor",hideFlags=HideFlags.HideAndDontSave};
            quad.vertices=new[]{new Vector3(-.5f,-.5f),new Vector3(-.5f,.5f),new Vector3(.5f,.5f),new Vector3(.5f,-.5f)};
            quad.uv=new[]{Vector2.zero,Vector2.up,Vector2.one,Vector2.right};
            quad.triangles=new[]{0,1,2,2,3,0};
            root=Child(null,"PICO · Scene pointing");
            root.SetActive(false);
            cursor=Ring("Gaze");marker=Ring("Selected point");
            left=new HandView(this,true);right=new HandView(this,false);
        }
        public void Visible(bool value){if(root && root.activeSelf!=value)root.SetActive(value);}
        public void Hand(bool isLeft,bool tracked,Pose pose,Ray ray,Vector3 end,bool hit,bool trim){
            (isLeft?left:right).Show(tracked,pose,ray,end,hit,trim);
        }
        public void Gestures(HandGestureController hands,Vector3 end,bool hit){
            left.ShowFingers(hands.Left,hands.LeftHeld,false,default,false);
            right.ShowFingers(hands.Right,hands.RightHeld,true,end,hit);
        }
        public void Gaze(bool enabled,bool eyes,Vector3 position,bool hit){
            if(!enabled){cursor.enabled=false;return;}
            var color=eyes?Eye:Head;
            if(!hit)color.a=.72f;
            Place(cursor,position,color,.030f,hit);
        }
        public void Selection(PointSource? source,Vector3 position,float pulse){
            if(!source.HasValue){marker.enabled=false;return;}
            Color color=source.Value switch {
                PointSource.LeftRay=>Left,PointSource.RightRay or PointSource.RightHandRay=>Right,
                PointSource.Eyes=>Eye,_=>Head
            };
            Place(marker,position,color,.048f+.018f*pulse,true,true);
        }
        static void Remove(Object obj){
            if(!obj)return;
            if(Application.isPlaying)Object.Destroy(obj);else Object.DestroyImmediate(obj);
        }
        public void Dispose(){
            Visible(false);
            Remove(root);Remove(ink);Remove(quad);
        }
    }
}
#endif
