using System;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.Collections;
using Unity.Burst;
using Unity.Jobs;
using Unity.Mathematics;

namespace RoomXR
{
    [ExecuteAlways,DisallowMultipleComponent]
    public sealed partial class GaussianViewer : MonoBehaviour
    {
        public enum Handedness { None,FlipX,FlipY,FlipZ }
        [Tooltip("Drop an imported 3DGS PLY here.")] public GaussianCloud cloud;
        public Shader shader;
        public Handedness axis=Handedness.FlipY;
        [Range(0,3)] public int shDegree=3;
        [Range(.5f,2.0f)] public float footprint=1;
        [Range(0,.1f)] public float opacityCutoff=.004f;
        [Tooltip("0 renders all available splats. A positive value caps the visible set.")]
        [Min(0)] public int splatBudget;
        public bool drawInSceneView=true;
        public bool autoLoadSingleImport=true;
        public bool autoFrameNewFiles=true;
        [Header("Standalone headset")]
        [Tooltip("Build-time spatial merge width, in model units. 0 keeps the source cloud.")]
        [Min(0)] public float mobileCellWidth=.047f;
        [Range(.45f,1.15f)] public float mobileEyeScale=.90f;
        [Range(.02f,.45f)] public float mobileDiscard=.115f;
        [Tooltip("Keep high-contrast cells unmerged. 0 disables this detail pass.")]
        [Range(0,.3f)] public float detailThreshold=.067f;
        [Tooltip("Limit the extra splats used by high-contrast cells. 0 keeps all eligible cells.")]
        [Min(0)] public int detailBudget;
        [Range(1f,1.4f)] public float mergedSpread=1.09f;
        [Tooltip("Limit oversized Gaussian axes before merging. 0 keeps the original size.")]
        [Min(0)] public float mobileScaleLimit;
        [HideInInspector] public bool mobilePass;
        // Transient flags. Only the editor preview enables this render path.
        [System.NonSerialized] public bool previewPass;
        [System.NonSerialized] public bool fastPreview;
        [Range(1.6f,2.7f)] public float renderRadius=2.05f;
        [Tooltip("Only this asset uses Example Alignment and the sample spawn. Assign your own asset here after calibration.")]
        public GaussianCloud stagedCloud;
        [Tooltip("Optional registration used only by the example asset. Other files use this object's Transform.")]
        public Transform exampleAlignment;
#if UNITY_EDITOR_WIN
        [Header("PICO Live Preview · 电脑串流")]
        [Tooltip("0 保留原画。动态模式下控制过渡区的采样强度，固定模式下沿用全局阈值。")]
        [Range(0f,.5f)] public float previewOpacity=.16f;
        [Tooltip("按头显接收端刷新率设置。0 关闭额外节奏控制。")]
        [Range(0,120)] public int previewHz=90;
        [Tooltip("在 Game 窗口镜像头显画面。关闭时优先给头显留出渲染时间。")]
        public bool previewMirror=true;
        [Header("动态细节 · 仅限电脑串流")]
        [Tooltip("保留完整源数据。根据注视方向、投影大小和帧耗时选择可见高斯。关闭后恢复原固定抽样。")]
        public bool dynamicLod=true;
        [Tooltip("只使用有效的 XR 眼动注视点。不可用时自动使用头部前向。")]
        public bool preferEyeGaze=true;
        [Tooltip("中心原画区的半角（度）。提高会增加显卡负载。")]
        [Range(3f,16f)] public float focusDegrees=8f;
        [Tooltip("根据渲染耗时调整外围采样。中心原画区不参与降级。")]
        public bool adaptiveLod=true;
        [Tooltip("注视区域可见列表的最高更新频率。头显仍按 Preview Hz 渲染，较低值可减少外围筛选开销。")]
        [Range(30,120)] public int lodRefreshHz=60;
        [Header("串流选点 · 仅限电脑串流")]
        [Tooltip("左右扳机选射线位置，B / Y 选圆圈，侧握加摇杆微调，X 清除。")]
        public bool pointInteraction=true;
        [Tooltip("关闭时，仅真实眼动可用时才显示注视圈并允许注视选点。")]
        public bool allowHeadPointer=true;
        [Range(.5f,50f)] public float pointerReach=15f;
        [Tooltip("射线附近搜索高斯中心的基础半径，单位为 Unity 世界单位。")]
        [Range(.003f,.08f)] public float pickRadius=.012f;
        [Tooltip("在手柄的本地坐标系中校正射线朝向（度）。")]
        public Vector3 pointerEuler;
        [Tooltip("可选。实现 IPreviewEyeSource 的组件，返回相机局部坐标系下的真实眼动方向。")]
        public MonoBehaviour eyeSource;
        [NonSerialized] public UsbGazeSource usbEyes;
        [NonSerialized] public bool requireTrackedEyes;
        [Tooltip("可选。实现 IScenePointSink 的组件，仅在用户确认选点时回调。默认不联网。")]
        public MonoBehaviour pointReceiver;
        public event Action<ScenePoint> PointSelected;
        public ScenePoint? LastPoint { get; private set; }
        internal void ClearPoint()=>LastPoint=null;
        internal void ConfirmPoint(ScenePoint point){
            LastPoint=point;
            // Simulated checks use a separate event and cannot reach any
            // user code that sends a selected coordinate off the PC.
            if(!Application.isPlaying){TestPointSelected?.Invoke(point);return;}
            try{PointSelected?.Invoke(point);}catch(Exception e){Debug.LogException(e,this);}
            if(pointReceiver && pointReceiver.isActiveAndEnabled && pointReceiver is IScenePointSink sink){
                try{sink.OnPointSelected(point);}catch(Exception e){Debug.LogException(e,pointReceiver);}
            }
        }
        internal event Action<ScenePoint> TestPointSelected;
        GaussianSurfaceIndex surface;
        internal GaussianSurfaceIndex GetSurface(){
            if(!cloud || bound!=cloud || !previewPass || !mat || !xyz.IsCreated)return null;
            if(surface==null && PreviewMemory.Check("选点索引",GaussianSurfaceIndex.EstimateBytes(cloud.Count)))
                surface=new GaussianSurfaceIndex(xyz,cloud.Bounds);
            return surface;
        }
        [System.NonSerialized] public bool lodActive;
        [System.NonSerialized] public Vector3 focusRay=Vector3.forward;
        [System.NonSerialized] public float lodPressure=.35f;
        [System.NonSerialized] public bool usesEyeGaze;
        [System.NonSerialized] internal Vector3 MeasuredEyes;
        [System.NonSerialized] internal long EyeTimeNs;
        PreviewLod lod;
        // 4096 quads fit a 16-bit index buffer. Shader maps instances to
        // consecutive slices of the same back-to-front order.
        const int QuadsPerBlock=PreviewPolicy.BlockSize;
        double retryBindAt;
        double nextLodAt;
        internal void ReleaseEditView(){
            // Editor cameras no longer need desktop buffers during the Play
            // transition. The XR pass creates its own material and order.
            Release();
        }
        internal void SuspendForMemory(){
            Release();
            retryBindAt=UnityEditor.EditorApplication.timeSinceStartup+10;
            Status="3DGS · 内存不足，暂停绘制";
        }
        public int FocusCount { get; private set; }
        public int LodUpdates { get; private set; }
        public int LodDeferred { get; private set; }
#endif
        public int VisibleCount { get; private set; }
        public string Status { get; private set; }="Waiting for PLY";
        GaussianCloud bound;
        Material mat;
        GraphicsBuffer centers,packed,quadIndices;
        NativeArray<float4> xyz;
        NativeArray<int> bins,keys;
        sealed class View : IDisposable {
            public GraphicsBuffer sorted;
            public NativeArray<uint> indices;
            public MaterialPropertyBlock props=new MaterialPropertyBlock();
            public int count;
            public Matrix4x4 last;
            public float cutoff;
            public int budget;
            public bool pending;
            public JobHandle job;
            public Vector3 lastFocus;
            public Vector4 lastLod;
            public void Publish(NativeArray<int> bins){
                if(pending){job.Complete();pending=false;}
                count=bins[0];
                if(count>0)sorted.SetData(indices,0,0,count);
            }
            public View(int size){
                sorted=new GraphicsBuffer(GraphicsBuffer.Target.Structured,size,4);
                indices=new NativeArray<uint>(size,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            }
            public void Dispose(){
                if(pending)job.Complete();
                sorted?.Dispose(); if(indices.IsCreated)indices.Dispose();
            }
        }
        View game,editor;
        public Matrix4x4 CloudToWorld {
            get {
#if UNITY_EDITOR_WIN
                if(IsLive)return liveTransform;
#endif
                Vector3 v=Vector3.one;
                if(axis!=Handedness.None)v[(int)axis-1]=-1;
                var placement=cloud==stagedCloud && exampleAlignment ? exampleAlignment:transform;
                return placement.localToWorldMatrix*Matrix4x4.Scale(v);
            }
        }
        public Bounds SceneBounds{
            get {
                if(!cloud)return new Bounds(transform.position,Vector3.one);
                var m=CloudToWorld;var b=cloud.Bounds;
                Vector3 e=b.extents;
                var r=new Bounds(m.MultiplyPoint3x4(b.center),Vector3.zero);
                for(int i=0;i<8;i++)r.Encapsulate(m.MultiplyPoint3x4(b.center+new Vector3((i&1)==0?-e.x:e.x,(i&2)==0?-e.y:e.y,(i&4)==0?-e.z:e.z)));
                return r;
            }
        }
        public void Load(GaussianCloud data,bool frame){
#if UNITY_EDITOR_WIN
            if(IsLive)throw new InvalidOperationException("请先切回静态 PLY 再加载文件。");
#endif
            if(data && !StaticGaussianSource.CanLoad(this,data.Count,out var reason))
                throw new InvalidOperationException(reason);
            cloud=data; Release();
            if(frame && cloud)Frame();
        }
        public void Frame(){
            var walk=FindFirstObjectByType<RoomNavigation>();
            if(walk && cloud)walk.Frame(SceneBounds);
        }
        void OnEnable(){
            Camera.onPreCull-=BeforeCamera;Camera.onPreCull+=BeforeCamera;
#if UNITY_ANDROID && !UNITY_EDITOR
            if(mobilePass)UnityEngine.XR.XRSettings.eyeTextureResolutionScale=mobileEyeScale;
#endif
        }
        void OnDisable(){Camera.onPreCull-=BeforeCamera;Release();}
        static void DisposeOwned(UnityEngine.Object o){
            if(Application.isPlaying)Destroy(o);else DestroyImmediate(o);
        }
        void Release(){
#if UNITY_EDITOR_WIN
            if(IsLive)ReleaseLiveBuffers();
#endif
            game?.Dispose();editor?.Dispose();game=editor=null;
#if UNITY_EDITOR_WIN
            surface?.Dispose();surface=null;ClearPoint();
            lod?.Dispose();lod=null;FocusCount=LodUpdates=LodDeferred=0;nextLodAt=0;
#endif
            centers?.Dispose();packed?.Dispose();centers=packed=null;
            quadIndices?.Dispose();quadIndices=null;
            if(xyz.IsCreated)xyz.Dispose();
            if(keys.IsCreated)keys.Dispose();
            if(bins.IsCreated)bins.Dispose();
            if(mat)DisposeOwned(mat);
            mat=null;bound=null;VisibleCount=0;Status="Waiting for PLY";
        }
        void Bind(){
            Release();
#if UNITY_EDITOR_WIN
            long uploadBytes=(long)cloud.Count*(cloud.Words*4+16+48);
            if(!PreviewMemory.Check("上传",uploadBytes)){
                SuspendForMemory();
                if(Application.isBatchMode)throw new InvalidOperationException(Status);
                return;
            }
#endif
            try{BindBuffers();}
            catch{
                Release();
#if UNITY_EDITOR_WIN
                retryBindAt=UnityEditor.EditorApplication.timeSinceStartup+10;
#endif
                throw;
            }
        }
        void BindBuffers(){
            bound=cloud;
            if(!shader||!shader.isSupported){Status="Shader not supported";Debug.LogError(Status,this);return;}
            int n=cloud.Count;
            xyz=new NativeArray<float4>(n,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            var positions=cloud.Centers;
            xyz.Reinterpret<Vector4>(16).CopyFrom(positions);
            keys=new NativeArray<int>(n,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            bins=new NativeArray<int>(16384,Allocator.Persistent);
            centers=new GraphicsBuffer(GraphicsBuffer.Target.Structured,n,16);
            centers.SetData(positions);
            int wordCount=checked(n*cloud.Words);
            packed=new GraphicsBuffer(GraphicsBuffer.Target.Structured,wordCount,4);
            // Avoid a second full-size managed copy of the packed model at startup.
            var scratch=new uint[Math.Min(wordCount,1<<20)];
            for(int offset=0;offset<wordCount;offset+=scratch.Length){
                int length=Math.Min(wordCount-offset,scratch.Length);
                Buffer.BlockCopy(cloud.Packed,offset*4,scratch,0,length*4);
                packed.SetData(scratch,0,offset,length);
            }
            CreateMaterial(n);
            if(mobilePass){
                mat.EnableKeyword("ROOM_MOBILE");
                quadIndices=new GraphicsBuffer(GraphicsBuffer.Target.Index,checked(n*6),4);
                var ids=scratch.Length>=6?scratch:new uint[6];
                for(int first=0;first<n;first+=ids.Length/6){
                    int count=Math.Min(ids.Length/6,n-first);
                    for(int i=0;i<count;++i){
                        int k=6*i;uint b=(uint)(first+i)*4;
                        ids[k]=b;ids[k+1]=b+1;ids[k+2]=b+2;
                        ids[k+3]=b+2;ids[k+4]=b+1;ids[k+5]=b+3;
                    }
                    quadIndices.SetData(ids,0,first*6,count*6);
                }
            }
            Status=$"{cloud.name} / {n:N0} splats";
        }
        void CreateMaterial(int n){
            mat=new Material(shader){hideFlags=HideFlags.HideAndDontSave,enableInstancing=true};
            mat.SetBuffer("_Centers",centers);mat.SetBuffer("_Data",packed);mat.SetInt("_Words",cloud.Words);
#if UNITY_EDITOR_WIN
            if(previewPass && !mobilePass){
                if(lodActive && n<=PreviewLod.MaxCount){
                    if(!IsLive)lod=new PreviewLod(cloud);
                    mat.EnableKeyword("ROOM_LOD");
                }else mat.EnableKeyword("ROOM_PREVIEW");
                // The full-resolution and fixed paths use plain 32-bit IDs,
                // but can reuse the same 16-bit quad topology as dynamic LOD.
                var block=new ushort[QuadsPerBlock*6];
                for(int i=0;i<QuadsPerBlock;i++){
                    int k=6*i,b=4*i;
                    block[k]=(ushort)b;block[k+1]=(ushort)(b+1);block[k+2]=(ushort)(b+2);
                    block[k+3]=(ushort)(b+2);block[k+4]=(ushort)(b+1);block[k+5]=(ushort)(b+3);
                }
                quadIndices=new GraphicsBuffer(GraphicsBuffer.Target.Index,block.Length,2);
                quadIndices.SetData(block);
                mat.SetInt("_BlockSize",QuadsPerBlock);
                Debug.Log($"LIVE_BUFFERS quadIndexBytes={block.Length*2} lodAttributeBytes={lod?.AttributeBytes??0}");
            }
#endif
        }
        [BurstCompile(FloatMode=FloatMode.Fast)]
        struct Sort : IJob
        {
            [ReadOnly] public NativeArray<float4> xyz;
            public NativeArray<int> keys,bins;
            public NativeArray<uint> result;
            public float4 x,y,z;
            public float near,far,maxX,maxY,offset,scale,cutoff;
            public int budget;
            public void Execute(){
                for(int j=0;j<bins.Length;j++)bins[j]=0;
                int visible=0;
                for(int i=0;i<xyz.Length;i++){
                    var a=xyz[i];var p=new float4(a.xyz,1);
                    float d=math.dot(p,z);
                    if(a.w<cutoff||d<near||d>far||math.abs(math.dot(p,x))>maxX*d+.22f||math.abs(math.dot(p,y))>maxY*d+.22f){
                        keys[i]=-1;continue;
                    }
                    int key=math.clamp((int)(offset-d*scale),0,bins.Length-1);
                    keys[i]=key;bins[key]++;visible++;
                }
                int sum=0;
                for(int i=0;i<bins.Length;i++){int v=bins[i];bins[i]=sum;sum+=v;}
                for(int i=0;i<xyz.Length;i++)if(keys[i]>=0)result[bins[keys[i]]++]=(uint)i;
                if(budget>0 && budget<visible){
                    for(int i=0;i<budget;i++)result[i]=result[(int)((long)i*visible/budget)];
                    visible=budget;
                }
                bins[0]=visible;
            }
        }
        static float4 Row(Matrix4x4 m,int row){
            var a=m.GetRow(row);return new float4(a.x,a.y,a.z,a.w);
        }
        void BeforeCamera(Camera cam){
            bool scene=cam.cameraType==CameraType.SceneView;
            if(!isActiveAndEnabled || (!scene && cam.cameraType!=CameraType.Game) || (scene&&!drawInSceneView))return;
            if((cam.cullingMask&(1<<gameObject.layer))==0)return;
#if UNITY_EDITOR_WIN
            if(!IsLive && !StaticGaussianSource.Selected(this))return;
#endif
            if(!cloud){if(bound)Release();return;}
            // Scene deserialization and direct assignments can bypass Load.
            // Check before allocating or drawing, including an already bound cloud.
#if UNITY_EDITOR_WIN
            if(!IsLive)
#endif
            {
                if(!StaticGaussianSource.CanLoad(this,cloud.Count,out var reason)){
                    if(bound)Release();
                    if(Status!=reason)Debug.LogWarning(reason,this);
                    Status=reason;
                    return;
                }
            }
#if UNITY_EDITOR_WIN
            if(UnityEditor.EditorApplication.timeSinceStartup<retryBindAt || !PreviewMemory.CanRender(this))return;
            if(IsLive && (scene || cam!=liveCamera || !mat || bound!=cloud || mat.shader!=shader))return;
#endif
            if(bound!=cloud|| (mat&&mat.shader!=shader))Bind();
            if(!mat)return;
            var view=scene?(editor??=new View(cloud.Count)):(game??=new View(cloud.Count));
            // Both cameras share the scratch bins. A preview sort writes only
            // CPU memory until complete. The last GPU order stays drawable.
            if(game!=null && game.pending && (scene||game.job.IsCompleted)){
                game.Publish(bins);
#if UNITY_EDITOR_WIN
                if(lod!=null){FocusCount=lod.FocusCount;LodUpdates++;}
#endif
            }
            var m=CloudToWorld;
            var wc=cam.worldToCameraMatrix*m;
            var proj=cam.projectionMatrix;
            float mx=cam.stereoEnabled?2.45f:1.23f/Mathf.Abs(proj.m00);
            float my=cam.stereoEnabled?2.45f:1.23f/Mathf.Abs(proj.m11);
            if(cam.stereoEnabled && (mobilePass||previewPass)){
                var l=cam.GetStereoProjectionMatrix(Camera.StereoscopicEye.Left);
                var r=cam.GetStereoProjectionMatrix(Camera.StereoscopicEye.Right);
                mx=Mathf.Clamp(Mathf.Max((1+Mathf.Abs(l.m02))/Mathf.Abs(l.m00),(1+Mathf.Abs(r.m02))/Mathf.Abs(r.m00))+.06f,.9f,2.4f);
                my=Mathf.Clamp(Mathf.Max((1+Mathf.Abs(l.m12))/Mathf.Abs(l.m11),(1+Mathf.Abs(r.m12))/Mathf.Abs(r.m11))+.06f,.9f,2.4f);
            }
            var b=SceneBounds;float span=b.extents.magnitude+.01f;
            float mid=Vector3.Dot(b.center-cam.transform.position,cam.transform.forward);
            var state=wc;state.SetRow(3,new Vector4(mx,my,cam.nearClipPlane,cam.farClipPlane));
            // Tiny head movements still use the current stereo matrices. The order
            // depends only on direction. Keep a frustum margin for small translations.
            bool reuse=(mobilePass||previewPass) && view.count>0 && view.last.GetRow(3)==state.GetRow(3)
                && ((Vector3)view.last.GetRow(2)-(Vector3)state.GetRow(2)).sqrMagnitude<0.00005f
                && ((Vector3)view.last.GetRow(0)-(Vector3)state.GetRow(0)).sqrMagnitude<0.00005f
                && ((Vector3)view.last.GetColumn(3)-(Vector3)state.GetColumn(3)).sqrMagnitude<0.0001f;
            bool lodChanged=false;
            bool lodDue=true;
#if UNITY_EDITOR_WIN
            Vector4 lodState=default;
            if(lod!=null && !scene){
                var eye=cam.stereoEnabled?cam.GetStereoProjectionMatrix(Camera.StereoscopicEye.Left):proj;
                float height=cam.stereoEnabled?UnityEngine.XR.XRSettings.eyeTextureHeight:cam.pixelHeight;
                float pixels=.5f*height*Mathf.Abs(eye.m11)*footprint;
                float size=Mathf.Max(Mathf.Max(m.GetColumn(0).magnitude,m.GetColumn(1).magnitude),m.GetColumn(2).magnitude);
                lodState=new Vector4(pixels*size,focusDegrees,previewOpacity,lodPressure);
                lodChanged=(view.lastFocus-focusRay).sqrMagnitude>.000075f || view.lastLod!=lodState;
                lodDue=Time.realtimeSinceStartupAsDouble>=nextLodAt || view.count==0 || view.lastLod==default;
            }
#endif
            bool viewChanged=!reuse && !state.Equals(view.last);
            bool needsSort=lodChanged||viewChanged||view.budget!=splatBudget||view.cutoff!=opacityCutoff;
            // A small eye tremor should not launch a full-map classification on
            // every 90 Hz frame. Keep the last complete order until the refresh
            // slot, then classify with the latest gaze and stereo pose.
            bool budgetChanged=view.budget!=splatBudget || view.cutoff!=opacityCutoff;
            bool gatedLod=lod!=null && !scene && !lodDue && (lodChanged || viewChanged) && !budgetChanged;
            if(gatedLod && !view.pending)LodDeferred++;
            if(!view.pending && needsSort && !gatedLod){
                float scale=(bins.Length-1)/(2*span);
#if UNITY_EDITOR_WIN
                if(lod!=null && !scene){
                    view.job=lod.Schedule(xyz,keys,bins,view.indices,wc,state.GetRow(3),new Vector2((mid+span)*scale,scale),
                        opacityCutoff,splatBudget,focusRay,lodState);
                    view.pending=true;view.lastFocus=focusRay;view.lastLod=lodState;
                    nextLodAt=Time.realtimeSinceStartupAsDouble+1.0/Mathf.Clamp(lodRefreshHz,30,120);
                    if(view.count==0 || !Application.isPlaying){
                        view.Publish(bins);FocusCount=lod.FocusCount;LodUpdates++;
                    }else JobHandle.ScheduleBatchedJobs();
                }else
#endif
                {
                    var sort=new Sort{xyz=xyz,keys=keys,bins=bins,result=view.indices,
                        x=Row(wc,0),y=Row(wc,1),z=-Row(wc,2),near=cam.nearClipPlane,far=cam.farClipPlane,
                        maxX=mx,maxY=my,offset=(mid+span)*scale,scale=scale,cutoff=opacityCutoff,budget=splatBudget};
                    bool background=previewPass && !scene && view.count>0;
                    if(background){
                        view.job=sort.Schedule();
                        view.pending=true;
                        JobHandle.ScheduleBatchedJobs();
                    }else{
                        sort.Run();
                        view.Publish(bins);
                    }
                }
                view.last=state;view.budget=splatBudget;view.cutoff=opacityCutoff;
            }
            if(!scene)VisibleCount=view.count;
            if(view.count==0)return;
            var props=view.props;
#if UNITY_EDITOR_WIN
            if(IsLive){
                props.SetBuffer("_Centers",centers);props.SetBuffer("_Data",packed);
            }
#endif
            props.SetMatrix("_CloudToWorld",m);props.SetMatrix("_WorldToCloud",m.inverse);
            props.SetFloat("_Bands",Mathf.Min(shDegree,cloud.Degree));
            props.SetFloat("_Footprint",footprint);props.SetBuffer("_Order",view.sorted);
            props.SetFloat("_Radius",previewPass ? (fastPreview ? 1.95f : 0f) : renderRadius);
            b.Expand(.5f);
            var rp=new RenderParams(mat){camera=cam,worldBounds=b,matProps=props,layer=gameObject.layer,
                 shadowCastingMode=ShadowCastingMode.Off,receiveShadows=false,lightProbeUsage=LightProbeUsage.Off};
#if UNITY_EDITOR_WIN
            if(previewPass && !mobilePass && quadIndices!=null){
                props.SetInt("_OrderCount",view.count);
                int instances=PreviewPolicy.Instances(view.count);
                Graphics.RenderPrimitivesIndexed(rp,MeshTopology.Triangles,quadIndices,QuadsPerBlock*6,0,instances);
            }else
#endif
            if(quadIndices!=null)Graphics.RenderPrimitivesIndexed(rp,MeshTopology.Triangles,quadIndices,view.count*6,0,1);
            else Graphics.RenderPrimitives(rp,MeshTopology.Triangles,view.count*6,1);
#if UNITY_EDITOR_WIN
            // Only acknowledge the intended camera, after the draw call returned.
            if(IsLive && cam==liveCamera)liveSubmittedAt=Time.frameCount;
#endif
        }
        void OnDrawGizmosSelected(){if(cloud){Gizmos.color=new Color(.2f,.9f,.8f,.55f);Gizmos.DrawWireCube(SceneBounds.center,SceneBounds.size);}}
    }
}
