#if UNITY_EDITOR_WIN
using Unity.Mathematics;

namespace RoomXR
{
    // Pure policy, shared between the Burst jobs, runtime controller and
    // low-memory checks that run without launching the Unity Editor.
    internal static class PreviewPolicy
    {
        public const int BlockSize=4096;
        public const int MaxCount=1<<22;
        public const ulong GiB=1UL<<30;
        public const ulong MappingCommit = 10*GiB, MappingRam = 6*GiB;
        public static bool MappingRecommended(ulong commit,ulong ram) =>
            commit >= MappingCommit && ram >= MappingRam;
        public static bool Enough(ulong commit,ulong ram,ulong extra){
            return commit>=4*GiB && ram>=2*GiB && commit-4*GiB>=extra && ram-2*GiB>=extra;
        }
        public static int Instances(int n)=>(n+BlockSize-1)/BlockSize;
        public static int LiveBlockEnd(int first,int span,int count)=>math.min(first+span,count);
        public static uint Pack(int id,int key)=>(uint)id|((uint)(key&1023)<<22);

        // Negative rejects a splat. Zero draws with the unmodified source alpha.
        public static int Alpha(int id,float opacity,float threshold){
            if(opacity>=threshold)return 0;
            uint r=(uint)id+1;
            unchecked{
                r=(r^(r>>16))*0x7feb352du;
                r=(r^(r>>15))*0x846ca68bu;
                r^=r>>16;
            }
            float rank=(r>>8)*(1f/16777216);
            // A conservative early-out handles the common peripheral rejects.
            // In the transition band preserve the original rounding order.
            if(rank*threshold>1.141f*opacity)return -1;
            float prob=opacity/threshold;
            float width=math.min(.14f*prob,1f-prob);
            if(rank>=prob+width)return -1;
            float weight=math.saturate(.5f+(prob-rank)/math.max(2f*width,1e-7f));
            int alpha=(int)math.round(threshold*weight*255f);
            return alpha==0?-1:alpha;
        }
    }

    // Timing statistics run in a separate clock domain from the 3s log window.
    internal struct PreviewFeedback
    {
        int frames,stable,slow,slowRenders;
        float elapsed,motionReserve;
        public void Render(float ms,int hz){
            if(hz>=30 && ms>1500f/hz && ms<=100f)slowRenders++;
        }
        public float Tick(float ms,int hz,float speed,float pressure){
            if(hz<30 || !(ms>0 && ms<=100))return pressure;
            float reserve=.68f*math.smoothstep(10f,55f,speed);
            float step=(reserve>motionReserve ? .006f : .00045f)*ms;
            motionReserve+=math.clamp(reserve-motionReserve,-step,step);
            if(motionReserve>pressure+.04f)pressure=math.min(motionReserve,pressure+.06f);
            float target=1000f/hz;
            elapsed+=ms;frames++;
            if(ms>target*1.5f)slow++;
            if(elapsed<250f)return pressure;
            float ratio=elapsed/(target*frames);
            if(ratio>1.04f || slow>=2 || slowRenders>=3){
                stable=0;
                pressure+=ratio>1.15f ? .12f : .06f;
            }else if(ratio<1.008f && slow==0 && slowRenders==0){
                if(++stable>=5){pressure=math.max(motionReserve,pressure-.035f);stable=0;}
            }else stable=0;
            elapsed=0;frames=slow=slowRenders=0;
            return math.saturate(pressure);
        }
    }
}
#endif
