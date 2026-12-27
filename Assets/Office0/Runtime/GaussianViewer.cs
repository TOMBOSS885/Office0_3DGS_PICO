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
    public sealed class GaussianViewer : MonoBehaviour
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
        [Tooltip("小于 50 万个高斯不抽样。0 保留原画，调高可减轻独显负载。")]
        [Range(0f,.5f)] public float previewOpacity=.16f;
        [Tooltip("按头显接收端刷新率设置。0 关闭额外节奏控制。")]
        [Range(0,120)] public int previewHz=90;
        [Tooltip("在 Game 窗口镜像头显画面。关闭时优先给头显留出渲染时间。")]
        public bool previewMirror=true;
#endif
        public int VisibleCount { get; private set; }
        public string Status { get; private set; }="Waiting for PLY";
        GaussianCloud bound,owned;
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
        public void OpenFile(string path){
            var data=GaussianPly.Load(path);
            if(owned)DisposeOwned(owned);
            owned=data;
            Load(data,autoFrameNewFiles);
        }
        public void Load(GaussianCloud data,bool frame){
            cloud=data; Release();
            if(owned && data!=owned){DisposeOwned(owned);owned=null;}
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
        void OnDestroy(){if(owned)DisposeOwned(owned);}
        static void DisposeOwned(UnityEngine.Object o){
            if(Application.isPlaying)Destroy(o);else DestroyImmediate(o);
        }
        void Release(){
            game?.Dispose();editor?.Dispose();game=editor=null;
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
            bound=cloud;
            if(!shader||!shader.isSupported){Status="Shader not supported";Debug.LogError(Status,this);return;}
            int n=cloud.Count;
            xyz=new NativeArray<float4>(n,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            var positions=cloud.Centers;
            for(int i=0;i<n;++i){var p=positions[i];xyz[i]=new float4(p.x,p.y,p.z,p.w);}
            keys=new NativeArray<int>(n,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            bins=new NativeArray<int>(16384,Allocator.Persistent);
            centers=new GraphicsBuffer(GraphicsBuffer.Target.Structured,n,16);
            centers.SetData(positions);
            uint[] words=new uint[n*cloud.Words];
            Buffer.BlockCopy(cloud.Packed,0,words,0,cloud.Packed.Length);
            packed=new GraphicsBuffer(GraphicsBuffer.Target.Structured,words.Length,4);
            packed.SetData(words);
            mat=new Material(shader){hideFlags=HideFlags.HideAndDontSave,enableInstancing=true};
            mat.SetBuffer("_Centers",centers);mat.SetBuffer("_Data",packed);mat.SetInt("_Words",cloud.Words);
            if(mobilePass)mat.EnableKeyword("ROOM_MOBILE");
            if(mobilePass||previewPass){
                if(previewPass)mat.EnableKeyword("ROOM_PREVIEW");
                var ids=new uint[n*6];
                for(int i=0;i<n;++i){
                    int k=6*i;uint b=(uint)i*4;
                    ids[k]=b;ids[k+1]=b+1;ids[k+2]=b+2;
                    ids[k+3]=b+2;ids[k+4]=b+1;ids[k+5]=b+3;
                }
                quadIndices=new GraphicsBuffer(GraphicsBuffer.Target.Index,ids.Length,4);
                quadIndices.SetData(ids);
            }
            Status=$"{cloud.name} / {n:N0} splats";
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
            if(!cloud){if(bound)Release();return;}
            if(bound!=cloud|| (mat&&mat.shader!=shader))Bind();
            if(!mat)return;
            var view=scene?(editor??=new View(cloud.Count)):(game??=new View(cloud.Count));
            // Both cameras share the scratch bins. A preview sort writes only
            // CPU memory until complete. The last GPU order stays drawable.
            if(game!=null && game.pending && (scene||game.job.IsCompleted))game.Publish(bins);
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
            if(!view.pending && ((!reuse && !state.Equals(view.last))||view.budget!=splatBudget||view.cutoff!=opacityCutoff)){
                float scale=(bins.Length-1)/(2*span);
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
                view.last=state;view.budget=splatBudget;view.cutoff=opacityCutoff;
            }
            if(!scene)VisibleCount=view.count;
            if(view.count==0)return;
            var props=view.props;
            props.SetMatrix("_CloudToWorld",m);props.SetMatrix("_WorldToCloud",m.inverse);
            props.SetFloat("_Bands",Mathf.Min(shDegree,cloud.Degree));
            props.SetFloat("_Footprint",footprint);props.SetBuffer("_Order",view.sorted);
            props.SetFloat("_Radius",previewPass ? (fastPreview ? 1.95f : 0f) : renderRadius);
            b.Expand(.5f);
            var rp=new RenderParams(mat){camera=cam,worldBounds=b,matProps=props,layer=gameObject.layer,
                 shadowCastingMode=ShadowCastingMode.Off,receiveShadows=false,lightProbeUsage=LightProbeUsage.Off};
            if(quadIndices!=null)Graphics.RenderPrimitivesIndexed(rp,MeshTopology.Triangles,quadIndices,view.count*6,0,1);
            else Graphics.RenderPrimitives(rp,MeshTopology.Triangles,view.count*6,1);
        }
        void OnDrawGizmosSelected(){if(cloud){Gizmos.color=new Color(.2f,.9f,.8f,.55f);Gizmos.DrawWireCube(SceneBounds.center,SceneBounds.size);}}
    }
}
