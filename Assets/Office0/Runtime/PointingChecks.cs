#if UNITY_EDITOR_WIN
using System;
using System.IO;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Object=UnityEngine.Object;

namespace RoomXR
{
    // User-invoked edit-mode checks. No Play transition, XR input, added
    // assets, real event listeners, scene saves or external point transport.
    static class PointingChecks
    {
        const string Menu="3DGS/验证选点（模拟手柄）";
        const string HandMenu="3DGS/验证手势选点（无需头显）";
        const string TrialMenu="3DGS/验证本机实验回传（模拟输入）";
        static void Check(bool ok,string label){
            if(!ok)throw new InvalidOperationException("Point test: "+label);
        }

        static void Geometry(){
            using var data=new NativeArray<float4>(7,Allocator.Persistent);
            var points=data;
            points[0]=new float4(0,0,.4f,.02f);
            points[1]=new float4(-.002f,0,1.5f,.5f);
            points[2]=new float4(.002f,0,1.501f,.7f);
            points[3]=new float4(0,0,3f,1);
            points[4]=new float4(0,.001f,3.01f,1);
            points[5]=new float4(-1,0,1,.9f);
            points[6]=new float4(0,-1,1,.9f);
            using var grid=new GaussianSurfaceIndex(points,new Bounds(new Vector3(0,0,1.5f),new Vector3(2,2,4)));
            grid.Complete();
            var m=Matrix4x4.TRS(new Vector3(3,-1,6),Quaternion.Euler(9,115,3),new Vector3(2,-1,.8f));
            bool Cast(Vector3 origin,Vector3 direction,float far,out Vector3 p)=>grid.Cast(
                new Ray(m.MultiplyPoint3x4(origin),m.MultiplyVector(direction)),m,.06f,far,.004f,.012f,out p);
            Check(Cast(Vector3.zero,Vector3.forward,8,out var p) &&
                Vector3.Distance(m.inverse.MultiplyPoint3x4(p),Vector3.forward*1.5f)<.003f,"front, scale and Flip Y");
            Check(!Cast(Vector3.zero,Vector3.forward,1,out _),"finite range");
            Check(!Cast(Vector3.zero,Vector3.back,8,out _),"empty");
            Check(Cast(Vector3.forward*5,Vector3.back,8,out p) && m.inverse.MultiplyPoint3x4(p).z>2.99f,"back");
            Check(Cast(Vector3.forward,Vector3.left,8,out _) && Cast(Vector3.forward,Vector3.down,8,out _),"X / Y");
            Check(!grid.Cast(new Ray(Vector3.zero,Vector3.forward),Matrix4x4.zero,0,10,0,.01f,out _),"singular");
            bool blocked=false;
            Check(PreviewHand.NavigationAxis(Vector2.right,true,ref blocked)==Vector2.zero &&
                PreviewHand.NavigationAxis(Vector2.right,false,ref blocked)==Vector2.zero &&
                PreviewHand.NavigationAxis(Vector2.zero,false,ref blocked)==Vector2.zero &&
                PreviewHand.NavigationAxis(Vector2.right,false,ref blocked)==Vector2.right,"stick interlock");
            Debug.Log("POINT_CHECK geometry=PASS");
        }

        [MenuItem(TrialMenu,true)]
        [MenuItem(HandMenu,true)]
        [MenuItem(Menu,true)]
        static bool CanCheck()=>!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;

        [MenuItem(TrialMenu)]
        public static void TrialCheck()=>HandCheck(true);
        [MenuItem(HandMenu)]
        static void CheckHands()=>HandCheck(false);
        static void HandCheck(bool trial){
            if(!CanCheck())return;
            Geometry();
            var temp=new GameObject("Hand selection check"){hideFlags=HideFlags.HideAndDontSave,layer=31};
            var data=ScriptableObject.CreateInstance<GaussianCloud>();
            var target=new RenderTexture(64,64,16);
            var old=RenderTexture.active;
            try{
                // Only this tiny test cloud is visible to the temporary camera.
                var viewer=temp.AddComponent<GaussianViewer>();
                viewer.previewPass=true;
                viewer.shader=Shader.Find("Office0/Stereo Gaussian");
                var xyz=new[]{new Vector4(0,0,1,.95f),new Vector4(0,0,1.001f,.8f),
                    new Vector4(.2f,0,1,.95f),new Vector4(.2f,0,1.001f,.8f)};
                var packed=new byte[xyz.Length*72];
                for(int i=0;i<xyz.Length;i++){
                    void Half(int slot,float value){
                        var h=math.f32tof16(value);
                        packed[i*72+slot*2]=(byte)h;
                        packed[i*72+slot*2+1]=(byte)(h>>8);
                    }
                    Half(0,1);Half(3,1);Half(5,1);Half(34,.015f);
                }
                data.Init(xyz,packed,2,18,new Bounds(Vector3.forward,Vector3.one));
                viewer.Load(data,false);
                var cam=temp.AddComponent<Camera>();
                cam.enabled=false;cam.cullingMask=1<<temp.layer;cam.nearClipPlane=.03f;
                cam.stereoTargetEye=StereoTargetEyeMask.None;cam.targetTexture=target;
                cam.Render();
                var grid=viewer.GetSurface();
                Check(grid!=null,"small cloud binding");grid.Complete();
                var pointer=temp.AddComponent<PreviewPointing>();
                pointer.Initialize(viewer,cam);
                if(trial)pointer.BeginSimulatedTrial();
                int calls=0;
                viewer.TestPointSelected+=p=>calls++;
                int external=0;
                viewer.PointSelected+=p=>external++;
                var straight=new Ray(Vector3.zero,Vector3.forward);
                var right=new Ray(Vector3.zero,new Vector3(.2f,0,1));
                GestureHand Sample(bool closed,Ray aim)=>new GestureHand{
                    Sample=new FingerSample(closed ? .018f : .07f,.06f),Aim=aim,
                    Wrist=new Vector3(.1f,-.1f,.3f),Index=new Vector3(.09f,-.1f,.43f)};
                void Frames(int count,bool l=false,bool r=false,bool controller=false){
                    for(int i=0;i<count;i++)pointer.Step(new PreviewHand{tracked=controller,pose=Pose.identity},
                        default,false,false,1f/90,Sample(l,straight),Sample(r,r?right:straight));
                }
                viewer.requireTrackedEyes=true;
                Frames(55);
                Check(pointer.HandsLoaded,"left and right skinned hands");
                Frames(14,r:true);Frames(3);
                Check(calls==1 && viewer.LastPoint?.Source==PointSource.RightHandRay &&
                    viewer.LastPoint.Value.ByGesture && viewer.LastPoint.Value.WorldPosition.x>.15f,"fixed ray on release");
                Frames(12,l:true);Frames(4);Check(calls==1,"USB missing");
                viewer.usesEyeGaze=true;
                viewer.MeasuredEyes=Vector3.forward;
                Frames(12,l:true);Frames(3);
                Check(calls==2 && viewer.LastPoint?.Source==PointSource.Eyes &&
                    viewer.LastPoint.Value.ByGesture && viewer.LastPoint.Value.WorldPosition.x<.02f,"gaze hand");
                Frames(55,true,true);Frames(5);Check(calls==2 && viewer.LastPoint==null,"clear chord");
                Frames(12,r:true);Frames(2,controller:true);Frames(50,r:true);Frames(5);
                Check(calls==2 && viewer.LastPoint==null,"controller preemption");
                if(trial){
                    viewer.usesEyeGaze=false;
                    var controller=new PreviewHand{tracked=true,pose=Pose.identity,stick=new Vector2(.1f,.2f)};
                    pointer.Step(controller,default,false,false,1f/90);
                    controller.trigger=true;controller.triggerValue=.9f;
                    pointer.Step(controller,default,false,false,1f/90);
                    Check(calls==3 && viewer.LastPoint?.Source==PointSource.LeftRay,"controller trial");
                    pointer.SendMessage("OnApplicationFocus",false);
                    pointer.Step(controller,default,false,false,1f/90);
                    Check(calls==3,"held trigger after refocus");
                    controller.trigger=false;controller.triggerValue=0;
                    controller.pose=new Pose(Vector3.up*10,Quaternion.identity);
                    pointer.Step(controller,default,false,false,1f/90);
                    controller.trigger=true;
                    pointer.Step(controller,default,false,false,1f/90);
                    Check(calls==3,"miss after refocus");
                    pointer.StopExperiment();
                }
                Check(external==0,"test reached external listener");
                Debug.Log($"HAND_POINT_CHECK PASS simulated=true events={calls} skins=true ray=true gaze=true clear=true reconnect=true");
            }finally{
                RenderTexture.active=old;
                if(temp.TryGetComponent<PreviewPointing>(out var pointer))pointer.Cleanup();
                Object.DestroyImmediate(temp);Object.DestroyImmediate(data);
                target.Release();Object.DestroyImmediate(target);
            }
        }
        [MenuItem(Menu)]
        static void Run(){
            if(!CanCheck())return;
            PreviewMemory.Check("选点验证",1L<<30);
            Geometry();
            var v=Object.FindFirstObjectByType<GaussianViewer>();
            var nav=Object.FindFirstObjectByType<RoomNavigation>();
            Check(v && v.cloud && nav && nav.head && nav.spawn && !v.mobilePass && !v.previewPass,"room");
            Check(v.LastPoint==null,"exit Play before simulation");
            bool draw=v.drawInSceneView,allow=v.allowHeadPointer,eyes=v.usesEyeGaze;
            bool usb=v.requireTrackedEyes;
            var direction=v.focusRay;
            var original=v.cloud;
            float pressure=v.lodPressure;
            var tmp=new GameObject("Point validation"){hideFlags=HideFlags.HideAndDontSave};
            var rt=new RenderTexture(1200,680,24,RenderTextureFormat.ARGB32);
            var tex=new Texture2D(rt.width,rt.height,TextureFormat.RGB24,false);
            var active=RenderTexture.active;
            string dir="Evidence/Points-"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            Directory.CreateDirectory(dir);
            int calls=0;
            void Count(ScenePoint point)=>calls++;
            try{
                v.requireTrackedEyes=false;
                v.drawInSceneView=false;v.allowHeadPointer=true;v.usesEyeGaze=false;v.focusRay=Vector3.forward;
                v.previewPass=true;v.lodActive=v.dynamicLod && v.previewOpacity>0 && v.cloud.Count>=500000 && v.cloud.Count<=PreviewLod.MaxCount;
                v.Load(original,false);
                var camera=tmp.AddComponent<Camera>();
                camera.CopyFrom(nav.head);camera.enabled=false;camera.stereoTargetEye=StereoTargetEyeMask.None;
                camera.transform.SetPositionAndRotation(nav.spawn.position,nav.spawn.rotation);
                camera.targetTexture=rt;camera.aspect=1200f/680f;
                void Capture(string name){
                    camera.Render();RenderTexture.active=rt;
                    tex.ReadPixels(new Rect(0,0,rt.width,rt.height),0,0,false);
                    File.WriteAllBytes(dir+"/"+name+".png",tex.EncodeToPNG());
                    RenderTexture.active=active;
                }
                Capture("base");
                var grid=v.GetSurface();
                Check(grid!=null,"bound");grid.Complete();
                var point=tmp.AddComponent<PreviewPointing>();
                point.Initialize(v,camera);
                var t=camera.transform;
                var world=v.CloudToWorld;
                bool Cast(Ray ray,out Vector3 p)=>grid.Cast(ray,world,.06f,v.pointerReach,v.opacityCutoff,v.pickRadius,out p);
                Ray aim=default;
                int hits=0;
                var watch=System.Diagnostics.Stopwatch.StartNew();
                for(int j=0;j<225;j++){
                    var ray=new Ray(t.position,t.TransformDirection(new Vector3((j%15-7)*.055f,(j/15-7)*.035f,1)));
                    if(Cast(ray,out _)){hits++;aim=ray;}
                }
                watch.Stop();
                Debug.Log($"POINT_CHECK rays=225 hits={hits} ms={watch.Elapsed.TotalMilliseconds:F3} indexBytes={grid.Bytes}");
                Check(hits>0,"spawn looks away from cloud");
                if(!Cast(new Ray(t.position,t.forward),out _))t.rotation=Quaternion.LookRotation(aim.direction,t.up);
                Check(Cast(new Ray(t.position,t.forward),out var target),"gaze");
                PreviewHand Hand(float side){
                    var pos=t.TransformPoint(side*.21f,-.155f,.48f);
                    Vector3 aimAt=target+t.right*side*.17f-t.up*.10f;
                    Quaternion rotation=Quaternion.LookRotation(aimAt-pos,t.up);
                    if(!Cast(new Ray(pos+rotation*Vector3.forward*.065f,rotation*Vector3.forward),out _))
                        rotation=Quaternion.LookRotation(target-pos,t.up);
                    return new PreviewHand{tracked=true,pose=new Pose(pos,rotation*Quaternion.Inverse(Quaternion.Euler(v.pointerEuler)))};
                }
                var l=Hand(-1);var r=Hand(1);
                void Frame(bool space=false)=>point.Step(l,r,space,false,1f/90);
                v.TestPointSelected+=Count;
                Frame();Frame();Check(point.HasModels,"PICO models");
                Capture("head");
                r.trigger=true;Frame();Frame();
                Check(calls==1 && v.LastPoint?.Source==PointSource.RightRay,"right edge");
                var pick=v.LastPoint.Value;
                Check(Vector3.Distance(world.MultiplyPoint3x4(pick.ModelPosition),pick.WorldPosition)<.001f,"world / model");
                r.tracked=false;Frame();r.tracked=true;Frame();
                Check(calls==1,"held on reconnect");
                r.trigger=false;l.trigger=true;Frame();
                Check(calls==2 && v.LastPoint?.Source==PointSource.LeftRay,"left trigger");
                l.trigger=false;l.clear=true;Frame();Check(v.LastPoint==null,"clear");
                l.clear=false;r.look=true;Frame();Frame();
                Check(calls==3 && v.LastPoint?.Source==PointSource.HeadForward,"B");
                r.look=false;v.usesEyeGaze=true;
                var testDirection=new Vector3(.085f,0,1).normalized;
                if(Cast(new Ray(t.position,t.TransformDirection(testDirection)),out _))v.focusRay=testDirection;
                else v.focusRay=t.InverseTransformDirection(aim.direction);
                Debug.Log($"POINT_CHECK injectedEyeOffset={Vector3.Angle(v.focusRay,Vector3.forward):F2}");
                Frame();
                l.look=true;Frame();Check(calls==4 && v.LastPoint?.Source==PointSource.Eyes,"Y");
                Check(Vector3.Angle(v.LastPoint.Value.WorldPosition-t.position,t.TransformDirection(v.focusRay))<.1f,"gaze axis");
                Capture("selection");
                l.look=false;v.usesEyeGaze=false;v.allowHeadPointer=false;Frame();
                r.look=true;Frame();Check(calls==4,"eye only");
                v.allowHeadPointer=true;v.focusRay=Vector3.forward;l=r=default;Frame();Frame(true);
                Check(calls==5 && v.LastPoint?.Source==PointSource.HeadForward,"no hands");
                v.requireTrackedEyes=true;
                l=Hand(-1);r=Hand(1);Frame();Frame();
                r.look=true;Frame();Frame();
                Check(calls==5,"USB lost, head fallback blocked");
                r.look=false;l.trigger=true;Frame();
                Check(calls==6 && v.LastPoint?.Source==PointSource.LeftRay,"left ray without USB");
                l.trigger=false;l.look=true;v.usesEyeGaze=true;Frame();Frame();
                Check(calls==6,"held on eye reacquisition");
                l.look=false;Frame();r.look=true;r.trigger=true;Frame();Frame();
                Check(calls==7 && v.LastPoint?.Source==PointSource.RightRay,"right trigger and B, exactly one ray");
                r.look=false;r.trigger=false;Frame();
                r.pose.position=t.position+Vector3.up*10000;
                r.look=true;r.trigger=true;Frame();Frame();
                Check(calls==7,"trigger miss cannot submit gaze");
                r=Hand(1);Frame();l.look=true;Frame();Frame();
                Check(calls==8 && v.LastPoint?.Source==PointSource.Eyes,"USB gaze with controllers");
                l.look=false;l.trigger=true;Frame();Frame();
                Check(calls==9 && v.LastPoint?.Source==PointSource.LeftRay,"left trigger overrides live gaze");
                Debug.Log("POINT_CHECK usb=PASS noFallback=true reconnect=true simultaneous=true miss=true");
                v.Load(original,false);Check(v.LastPoint==null,"reload");
                Debug.Log($"POINT_CHECK PASS simulated=true events={calls} dir={dir}");
            }finally{
                v.TestPointSelected-=Count;
                RenderTexture.active=active;
                if(tmp.TryGetComponent<PreviewPointing>(out var pointer))pointer.Cleanup();
                Object.DestroyImmediate(tmp);rt.Release();Object.DestroyImmediate(rt);Object.DestroyImmediate(tex);
                v.previewPass=v.lodActive=false;v.usesEyeGaze=eyes;v.focusRay=direction;v.lodPressure=pressure;
                v.drawInSceneView=draw;v.allowHeadPointer=allow;v.requireTrackedEyes=usb;v.Load(original,false);
                SceneView.RepaintAll();
            }
        }
    }
}
#endif
