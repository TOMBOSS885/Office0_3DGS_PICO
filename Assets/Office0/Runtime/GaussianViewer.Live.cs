#if UNITY_EDITOR_WIN
using System;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace RoomXR
{
    // Keep the displayed buffers, their sort order and their hit-test index
    // together until all parts of the next full snapshot are ready.
    public sealed partial class GaussianViewer
    {
        public bool IsLive {get; private set;}
        public string LiveId {get; private set;}="";
        public int LiveFrame {get; private set;}
        internal long LiveInputFrame {get; private set;}=-1;
        internal long LiveInputUs {get; private set;}=-1;
        Camera liveCamera;
        int liveSubmittedAt=-1;
        public int UploadedPoints {get; private set;}
        internal bool WasSubmitted(int frame)=>liveSubmittedAt==frame && LiveFrame!=0;
        StreamUploadPlan frontLayout;
        Matrix4x4 liveTransform;
        GaussianCloud description;
        GaussianCloud staticCloud;
        bool staticFrame,staticScene,staticImport;
        const int UploadPoints=24576,Words2=18;
        sealed class Back : IDisposable
        {
            public GraphicsBuffer centers,packed;
            public View view;
            public NativeArray<float4> xyz;
            public NativeArray<int> keys,bins;
            public GaussianSurfaceIndex surface;
            public PreviewLod lod;
            public Bounds bounds;
            public StreamUploadPlan layout=new StreamUploadPlan();
            public Matrix4x4 toWorld;
            public bool ordered;
            public void ResetGeometry(){
                if(view!=null && view.pending){view.job.Complete();view.pending=false;}
                surface?.Dispose();surface=null;
                lod?.Dispose();lod=null;
                if(xyz.IsCreated)xyz.Dispose();
                ordered=false;
            }
            public void Dispose(){
                ResetGeometry();
                layout.Invalidate();
                view?.Dispose();view=null;
                centers?.Dispose();centers=null;packed?.Dispose();packed=null;
                if(keys.IsCreated)keys.Dispose();
                if(bins.IsCreated)bins.Dispose();
            }
            public void Prepare(int n){
                ResetGeometry();
                if(centers==null || centers.count<n){
                    Dispose();
                    int capacity=Mathf.NextPowerOfTwo(Mathf.Max(16384,n));
                    centers=new GraphicsBuffer(GraphicsBuffer.Target.Structured,capacity,16);
                    packed=new GraphicsBuffer(GraphicsBuffer.Target.Structured,capacity*Words2,4);
                    keys=new NativeArray<int>(capacity,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
                    bins=new NativeArray<int>(16384,Allocator.Persistent);
                    view=new View(capacity);
                }
                xyz=new NativeArray<float4>(n,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            }
        }
        Back back;
        uint[] upload;
        internal void BeginLive(Camera target){
            if(IsLive || !shader || !shader.isSupported)throw new InvalidOperationException("缺少双目高斯着色器");
            Release();
            var slab=new uint[UploadPoints*Words2];
            description=ScriptableObject.CreateInstance<GaussianCloud>();
            description.name="Gaussian stream";
            description.hideFlags=HideFlags.DontSave;
            staticCloud=cloud;staticFrame=autoFrameNewFiles;staticScene=drawInSceneView;staticImport=autoLoadSingleImport;
            cloud=null;autoFrameNewFiles=autoLoadSingleImport=drawInSceneView=false;
            IsLive=true;liveTransform=Matrix4x4.identity;previewPass=true;
            frontLayout=new StreamUploadPlan();liveSubmittedAt=-1;
            fastPreview=lodActive=usesEyeGaze=false;focusRay=Vector3.forward;lodPressure=.35f;
            liveCamera=target;
            LiveId="";LiveFrame=0;
            LiveInputFrame=LiveInputUs=-1;
            back=new Back();upload=slab;
            Status="Waiting for map";
        }
        internal void EndLive(){
            if(!IsLive)return;
            Release();
            IsLive=false;
            cloud=staticCloud;autoFrameNewFiles=staticFrame;drawInSceneView=staticScene;autoLoadSingleImport=staticImport;
            staticCloud=null;frontLayout=null;
            if(description)DisposeOwned(description);
            description=null;LiveFrame=0;LiveId="";liveCamera=null;liveSubmittedAt=-1;
            lodActive=false;fastPreview=false;previewPass=false;
        }
        internal void ReleaseLiveBuffers(){
            back?.Dispose();back=null;upload=null;
        }
        internal void StageLive(GaussianFrame data,Matrix4x4 placement){
            if(!IsLive || back==null || (LiveId==data.Session && data.Revision<=LiveFrame))
                throw new InvalidOperationException("地图版本无效");
            if(!PreviewMemory.Check("实时地图上传",data.Count*180L+GaussianSurfaceIndex.EstimateBytes(data.Count)))
                throw new InvalidOperationException("内存不足，保留上一完整地图");
            back.Prepare(data.Count);
            var min=data.Min;var max=data.Max;
            back.bounds.SetMinMax(new Vector3(min[0],min[1],min[2]),new Vector3(max[0],max[1],max[2]));
            if(!(back.bounds.size.sqrMagnitude<1e10f))throw new InvalidOperationException("地图范围异常");
            NativeArray<float>.Copy(data.Centers,0,back.xyz.Reinterpret<float>(16),0,data.Count*4);
            back.toWorld=placement;
            back.layout.Prepare(data);
            if(pointInteraction)back.surface=new GaussianSurfaceIndex(back.xyz,back.bounds);
            if(dynamicLod && data.Count>=500000 && previewOpacity>0 && previewOpacity<=.5f)
                back.lod=new PreviewLod(data.Count,Words2,data.Packed);
        }
        // Called in LateUpdate before the pointing code, once per frame,
        // outside both eye passes. No visibility or pick query sees a partial upload.
        internal bool PumpLive(GaussianFrame data,Camera cam){
            var b=back;
            if(!IsLive || b==null || !b.xyz.IsCreated)return false;
            // Group adjacent blocks. Bound both bytes and draw-thread calls, even
            // if a remote mapper changes thousands of tiny non-adjacent blocks.
            int budget=UploadPoints;
            for(int i=0;i<16 && budget>0 && !b.layout.Done;i++){
                var (start,count)=b.layout.Next(budget);
                b.centers.SetData(b.xyz,start,start,count);
                Buffer.BlockCopy(data.Packed,start*Words2*4,upload,0,count*Words2*4);
                b.packed.SetData(upload,0,start*Words2,count*Words2);
                budget-=count;
            }
            if(!b.layout.Done)return false;
            // Pre-sort the incoming geometry using a conservative stereo frustum.
            // The normal preview pass refines this with the latest pose and LOD.
            var v=b.view;
            if(!b.ordered){
                Matrix4x4 wc=cam.worldToCameraMatrix*b.toWorld;
                var bounds=b.bounds;
                bounds.center=b.toWorld.MultiplyPoint3x4(bounds.center);
                float mid=Vector3.Dot(bounds.center-cam.transform.position,cam.transform.forward);
                float span=bounds.extents.magnitude+.01f;
                float scale=(b.bins.Length-1)/(2*span);
                var sort=new Sort{xyz=b.xyz,keys=b.keys,bins=b.bins,result=v.indices,
                    x=Row(wc,0),y=Row(wc,1),z=-Row(wc,2),near=cam.nearClipPlane,far=cam.farClipPlane,
                    maxX=2.45f,maxY=2.45f,offset=(mid+span)*scale,scale=scale,cutoff=opacityCutoff,budget=splatBudget};
                v.job=sort.Schedule();v.pending=true;b.ordered=true;JobHandle.ScheduleBatchedJobs();
                return false;
            }
            if(!v.job.IsCompleted || (b.surface!=null && !b.surface.Ready))return false;
            v.Publish(b.bins);
            v.last=Matrix4x4.zero;v.lastLod=default;v.lastFocus=default;
            nextLodAt=0;
            bool nextLod=b.lod!=null;
            b.layout.Commit(data);
            UploadedPoints=b.layout.Changed;
            (frontLayout,b.layout)=(b.layout,frontLayout);
            liveTransform=b.toWorld;
            // A sort belonging to the previous version can never publish over this one.
            (b.view,game)=(game,v);
            (b.centers,centers)=(centers,b.centers);
            (b.packed,packed)=(packed,b.packed);
            (b.xyz,xyz)=(xyz,b.xyz);
            (b.bins,bins)=(bins,b.bins);
            (b.keys,keys)=(keys,b.keys);
            (b.surface,surface)=(surface,b.surface);
            (b.lod,lod)=(lod,b.lod);
            cloud=bound=description;
            description.DescribeStream(data.Count,b.bounds);
            if(!mat){
                lodActive=nextLod;
                CreateMaterial(data.Count);
            }else{
                mat.SetBuffer("_Centers",centers);mat.SetBuffer("_Data",packed);
                if(lodActive!=nextLod){
                    mat.DisableKeyword(lodActive?"ROOM_LOD":"ROOM_PREVIEW");
                    mat.EnableKeyword(nextLod?"ROOM_LOD":"ROOM_PREVIEW");
                    lodActive=nextLod;
                }
            }
            if(LiveId!=data.Session)ClearPoint();
            LiveFrame=data.Revision;LiveId=data.Session;liveSubmittedAt=-1;
            LiveInputFrame=data.SourceFrame>long.MaxValue?-1:(long)data.SourceFrame;
            LiveInputUs=data.SourceUs>long.MaxValue?-1:(long)data.SourceUs;
            Status=$"Live / v{LiveFrame} / {data.Count:N0} splats";
            return true;
        }
    }
}
#endif
