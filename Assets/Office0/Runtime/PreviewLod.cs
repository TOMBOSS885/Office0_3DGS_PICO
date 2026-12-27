#if UNITY_EDITOR_WIN
using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace RoomXR
{
    // One deterministic, binocular list. Each worker owns a contiguous range
    // of source IDs and a private histogram. Prefix sums preserve depth ties.
    internal sealed class PreviewLod : IDisposable
    {
        public const int MaxCount=1<<22;
        const int BinCount=16384;
        readonly int blocks;
        NativeArray<float2> attributes; // local sigma proxy, stable sampling rank
        NativeArray<int> hist,focus;
        public int FocusCount=>focus[0];

        public PreviewLod(GaussianCloud cloud){
            blocks=math.clamp((cloud.Count+131071)/131072,1,32);
            hist=new NativeArray<int>(blocks*BinCount,Allocator.Persistent);
            focus=new NativeArray<int>(blocks,Allocator.Persistent);
            attributes=new NativeArray<float2>(cloud.Count,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            int stride=cloud.Words*4;
            var bytes=cloud.Packed;
            for(int i=0;i<cloud.Count;i++){
                int k=(i+1)*stride-4;
                float sigma=Mathf.HalfToFloat((ushort)(bytes[k]|(bytes[k+1]<<8)));
                uint r=(uint)i+1;
                unchecked{
                    r=(r^(r>>16))*0x7feb352du;
                    r=(r^(r>>15))*0x846ca68bu;
                    r^=r>>16;
                }
                attributes[i]=new float2(sigma,(r>>8)*(1f/16777216));
            }
        }
        public void Dispose(){
            if(attributes.IsCreated)attributes.Dispose();
            if(hist.IsCreated)hist.Dispose();
            if(focus.IsCreated)focus.Dispose();
        }

        public JobHandle Schedule(NativeArray<float4> xyz,NativeArray<int> keys,NativeArray<int> counts,NativeArray<uint> result,
            Matrix4x4 view,Vector4 frustum,Vector2 depth,float cutoff,int budget,Vector3 ray,Vector4 options){
            int span=(xyz.Length+blocks-1)/blocks;
            float pressure=math.saturate(options.w);
            float inner=math.tan(math.radians(options.y));
            float band=math.lerp(.40f,.135f,pressure);
            var classify=new Classify{
                xyz=xyz,attrs=attributes,keys=keys,hist=hist,focus=focus,span=span,
                x=(float4)view.GetRow(0),y=(float4)view.GetRow(1),z=-(float4)view.GetRow(2),
                frustum=frustum,depth=depth,cutoff=cutoff,
                axis=new float2(ray.x,ray.y)/math.max(.25f,ray.z),
                inner=inner,invBand=1f/band,pixels=math.max(options.x,1f),
                worldScale=math.max(view.GetColumn(0).magnitude,math.max(view.GetColumn(1).magnitude,view.GetColumn(2).magnitude)),
                outer=math.clamp(.052f+options.z*.48f+pressure*.28f,.06f,.39f)
            }.Schedule(blocks,1);
            var prefix=new Prefix{hist=hist,focus=focus,counts=counts}.Schedule(classify);
            var scatter=new Scatter{keys=keys,hist=hist,result=result,span=span}.Schedule(blocks,1,prefix);
            if(budget<=0)return scatter;
            return new Limit{result=result,counts=counts,budget=budget}.Schedule(scatter);
        }

        [BurstCompile(FloatMode=FloatMode.Fast)]
        struct Classify:IJobParallelFor
        {
            [ReadOnly] public NativeArray<float4> xyz;
            [ReadOnly] public NativeArray<float2> attrs;
            [NativeDisableParallelForRestriction] public NativeArray<int> keys,hist;
            public NativeArray<int> focus;
            public int span;
            public float4 x,y,z,frustum;
            public float2 axis,depth;
            public float cutoff,inner,invBand,pixels,outer,worldScale;
            public void Execute(int block){
                int first=block*span,end=math.min(first+span,xyz.Length),baseBin=block*BinCount;
                for(int j=0;j<BinCount;j++)hist[baseBin+j]=0;
                int core=0;
                for(int i=first;i<end;i++){
                    keys[i]=-1;
                    float4 a=xyz[i],p=new float4(a.xyz,1);
                    float d=math.dot(p,z);
                    if(a.w<cutoff || d<frustum.z || d>frustum.w)continue;
                    float2 xy=new float2(math.dot(p,x),math.dot(p,y));
                    if(math.any(math.abs(xy)>frustum.xy*d+.22f))continue;
                    float2 data=attrs[i];
                    float inv=1f/d;
                    float px=data.x*pixels*inv;
                    // Protect splats overlapping the inner cone, including the
                    // two eyes' lateral offsets. Use the same selection in both eyes.
                    float dist=math.length(xy*inv-axis)-math.min(.09f,(1.6f*data.x*worldScale+.033f)*inv);
                    float fade=math.saturate((dist-inner)*invBand);
                    fade=fade*fade*(3f-2f*fade);
                    int meta=0;
                    if(fade==0f)core++;
                    else{
                        // Large projected details retain more samples. Very small,
                        // faint peripheral splats get a higher sampling threshold.
                        float importance=math.saturate(px*.23f);
                        float t=math.min(.48f,outer*fade*(1.23f-.26f*importance));
                        if(a.w<t){
                            float prob=a.w/t;
                            float width=math.min(.14f*prob,1f-prob);
                            if(data.y>=prob+width)continue;
                            float weight=math.saturate(.5f+(prob-data.y)/math.max(2f*width,1e-7f));
                            int alpha=(int)math.round(t*weight*255f);
                            if(alpha==0)continue;
                            meta=alpha;
                        }
                        meta|=((int)math.round(fade*7f))<<7;
                    }
                    int key=math.clamp((int)(depth.x-d*depth.y),0,BinCount-1);
                    keys[i]=(key<<10)|meta;
                    hist[baseBin+key]++;
                }
                focus[block]=core;
            }
        }

        [BurstCompile]
        struct Prefix:IJob
        {
            public NativeArray<int> hist,focus,counts;
            public void Execute(){
                int sum=0;
                for(int j=0;j<BinCount;j++)
                    for(int i=j;i<hist.Length;i+=BinCount){
                        int n=hist[i];hist[i]=sum;sum+=n;
                    }
                counts[0]=sum;
                for(int i=1;i<focus.Length;i++)focus[0]+=focus[i];
            }
        }

        [BurstCompile]
        struct Scatter:IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> keys;
            [NativeDisableParallelForRestriction] public NativeArray<int> hist;
            [NativeDisableParallelForRestriction] public NativeArray<uint> result;
            public int span;
            public void Execute(int block){
                int first=block*span,end=math.min(first+span,keys.Length);
                for(int i=first;i<end;i++){
                    int key=keys[i];
                    if(key<0)continue;
                    int slot=block*BinCount+(key>>10);
                    // 22-bit ID, 7-bit compensated opacity (zero = original), 3-bit fade.
                    result[hist[slot]++]=(uint)i|((uint)(key&1023)<<22);
                }
            }
        }

        [BurstCompile]
        struct Limit:IJob
        {
            public NativeArray<uint> result;
            public NativeArray<int> counts;
            public int budget;
            public void Execute(){
                int n=counts[0];
                if(n<=budget)return;
                // Explicit user caps still take precedence over automatic quality.
                for(int i=0;i<budget;i++)result[i]=result[(int)((long)i*n/budget)];
                counts[0]=budget;
            }
        }
    }
}
#endif
