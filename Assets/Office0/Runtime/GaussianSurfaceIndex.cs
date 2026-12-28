#if UNITY_EDITOR_WIN
using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace RoomXR
{
    // Gaussian splats have no physics mesh. Index the source centres (not
    // the changing LOD list) once, then look for the first supported depth
    // cluster in a narrow tube around each pointing ray.
    internal sealed class GaussianSurfaceIndex : IDisposable
    {
        const int MaxCells=4*1024*1024, MaxAxis=512, Slots=2048;
        const float Bin=.025f;
        readonly NativeArray<float4> points; // borrowed until GaussianViewer.Release
        NativeArray<int> starts,ids;
        NativeArray<float3> bins;
        NativeArray<float> hit;
        readonly Grid grid;
        JobHandle building;
        bool pending;
        public static long EstimateBytes(int n)=>4L*(MaxCells+1+n)+Slots*12+4096;
        public long Bytes=>4L*(starts.Length+ids.Length+1)+bins.Length*12;

        struct Grid
        {
            public int3 size;
            public float3 lower;
            public float cell;
            public int3 At(float3 p)=>math.clamp((int3)math.floor((p-lower)/cell),0,size-1);
            public int Index(int3 p)=>p.x+size.x*(p.y+p.z*size.y);
        }
        public GaussianSurfaceIndex(NativeArray<float4> source,Bounds bounds){
            points=source;
            float3 extent=bounds.size;
            float cell=math.max(.055f,math.cmax(extent)/(MaxAxis-1));
            int3 dims=1+(int3)math.floor(extent/cell);
            while(dims.x*dims.y*dims.z>MaxCells){
                cell*=1.08f;
                dims=1+(int3)math.floor(extent/cell);
            }
            grid=new Grid{size=dims,lower=bounds.min,cell=cell};
            try{
                starts=new NativeArray<int>(dims.x*dims.y*dims.z+1,Allocator.Persistent);
                ids=new NativeArray<int>(source.Length,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
                bins=new NativeArray<float3>(Slots,Allocator.Persistent);
                hit=new NativeArray<float>(1,Allocator.Persistent);
                building=new Build{points=points,grid=grid,starts=starts,ids=ids}.Schedule();
                pending=true;
                JobHandle.ScheduleBatchedJobs();
            }catch{Dispose();throw;}
        }
        public bool Ready {
            get{
                if(!pending)return starts.IsCreated;
                if(!building.IsCompleted)return false;
                Complete();return true;
            }
        }
        internal void Complete(){
            if(pending){building.Complete();pending=false;}
        }
        public void Dispose(){
            Complete();
            if(starts.IsCreated)starts.Dispose();
            if(ids.IsCreated)ids.Dispose();
            if(bins.IsCreated)bins.Dispose();
            if(hit.IsCreated)hit.Dispose();
        }
        [BurstCompile(CompileSynchronously=true)]
        struct Build : IJob
        {
            [ReadOnly] public NativeArray<float4> points;
            public Grid grid;
            public NativeArray<int> starts,ids;
            public void Execute(){
                for(int i=0;i<points.Length;i++)starts[grid.Index(grid.At(points[i].xyz))]++;
                int sum=0;
                for(int i=0;i<starts.Length;i++){sum+=starts[i];starts[i]=sum;}
                for(int i=points.Length-1;i>=0;i--){
                    int slot=grid.Index(grid.At(points[i].xyz));
                    ids[--starts[slot]]=i;
                }
            }
        }
        public bool Cast(Ray ray,Matrix4x4 toWorld,float near,float far,float cutoff,float tolerance,out Vector3 point){
            point=default;
            if(!Ready || !(ray.direction.sqrMagnitude>.99f) || !(far>near) || Mathf.Abs(toWorld.determinant)<1e-12f)return false;
            Matrix4x4 inv=toWorld.inverse;
            float3 o=inv.MultiplyPoint3x4(ray.origin),d=inv.MultiplyVector(ray.direction);
            if(!math.all(math.isfinite(o)) || !math.all(math.isfinite(d)) || math.lengthsq(d)<1e-16f)return false;
            float3 radius=new float3(((Vector3)inv.GetRow(0)).magnitude,((Vector3)inv.GetRow(1)).magnitude,((Vector3)inv.GetRow(2)).magnitude);
            new Query{points=points,grid=grid,starts=starts,ids=ids,bins=bins,hit=hit,
                origin=o,dir=d,forward=ray.direction,localRadius=radius,
                linear=new float3x3((Vector3)toWorld.GetColumn(0),(Vector3)toWorld.GetColumn(1),(Vector3)toWorld.GetColumn(2)),
                near=math.max(.02f,near),far=math.min(far,50f),cutoff=cutoff,
                baseRadius=math.clamp(tolerance,.003f,.08f)}.Run();
            if(!(hit[0]>0))return false;
            point=ray.GetPoint(hit[0]);return true;
        }

        [BurstCompile(CompileSynchronously=true,FloatMode=FloatMode.Fast)]
        struct Query : IJob
        {
            [ReadOnly] public NativeArray<float4> points;
            [ReadOnly] public NativeArray<int> starts,ids;
            public NativeArray<float3> bins;
            public NativeArray<float> hit;
            public Grid grid;
            public float3 origin,dir,forward,localRadius;
            public float3x3 linear;
            public float near,far,cutoff,baseRadius;
            float Radius(float t)=>baseRadius+math.min(.02f,t*.004f);
            public void Execute(){
                hit[0]=0;
                int end=(int)math.ceil(far/Bin)+1;
                for(int j=0;j<=end;j++)bins[j]=0;
                // Parameter t remains in world units, including mirrored or
                // non-uniformly scaled files. No cell is visited twice.
                float3 mag=math.abs(dir);
                int axis=mag.x>mag.y?0:1;
                if(mag.z>mag[axis])axis=2;
                int u=(axis+1)%3,v=(axis+2)%3;
                float3 pad=localRadius*Radius(far);
                float3 lo=grid.lower-pad,hi=grid.lower+(float3)grid.size*grid.cell+pad;
                float enter=near,exit=far;
                for(int k=0;k<3;k++){
                    if(math.abs(dir[k])<1e-10f){
                        if(origin[k]<lo[k]||origin[k]>hi[k])return;
                    }else{
                        float a=(lo[k]-origin[k])/dir[k],b=(hi[k]-origin[k])/dir[k];
                        enter=math.max(enter,math.min(a,b));exit=math.min(exit,math.max(a,b));
                    }
                }
                if(exit<enter)return;
                int step=dir[axis]>0?1:-1;
                int first=grid.At(origin+dir*enter-step*pad)[axis];
                int last=grid.At(origin+dir*exit+step*pad)[axis];
                int visits=0;
                for(int s=first;s!=last+step;s+=step){
                    float face=grid.lower[axis]+s*grid.cell;
                    float a=(face-pad[axis]-origin[axis])/dir[axis];
                    float b=(face+grid.cell+pad[axis]-origin[axis])/dir[axis];
                    float3 p=origin+dir*math.max(enter,math.min(a,b));
                    float3 q=origin+dir*math.min(exit,math.max(a,b));
                    int3 min=grid.At(math.min(p,q)-pad),max=grid.At(math.max(p,q)+pad);
                    int3 cell=0;cell[axis]=s;
                    for(int j=min[u];j<=max[u];j++){
                        cell[u]=j;
                        for(int k=min[v];k<=max[v];k++){
                            cell[v]=k;
                            int slot=grid.Index(cell);
                            int start=starts[slot],stop=starts[slot+1];
                            // Bound pathological inputs. Never confirm a
                            // partially searched ray as a valid surface.
                            visits+=1+stop-start;
                            if(visits>300000)return;
                            for(int m=start;m<stop;m++){
                                float4 point=points[ids[m]];
                                if(point.w<cutoff)continue;
                                float3 delta=math.mul(linear,point.xyz-origin);
                                float t=math.dot(forward,delta);
                                if(t<near||t>far)continue;
                                float radius=Radius(t);
                                float w=point.w*(1-math.lengthsq(delta-forward*t)/(radius*radius));
                                if(w<.0039f)continue;
                                int z=(int)(t/Bin);
                                bins[z]+=new float3(w,w*t,1);
                            }
                        }
                    }
                }
                // Ignore isolated transparent floaters. Select the first
                // local peak, not a weighted average through multiple walls.
                for(int i=0;i<end;i++){
                    float3 mid=bins[i];
                    float3 prev=i>0?bins[i-1]:float3.zero;
                    if(mid.x==0 || mid.x<prev.x || mid.x<bins[i+1].x)continue;
                    float3 total=prev+mid+bins[i+1];
                    if(total.x<.24f || (total.z<2 && total.x<.65f))continue;
                    hit[0]=total.y/total.x;
                    return;
                }
            }
        }
    }
}
#endif
