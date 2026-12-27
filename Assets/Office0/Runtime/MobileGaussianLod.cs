using System;
using System.Collections.Generic;
using UnityEngine;

namespace RoomXR
{
    // One static level per build. Aggregate area/opacity weighted second moments, including
    // the spread of centres, instead of randomly discarding transparent primitives.
    public static class MobileGaussianLod
    {
        struct Cell
        {
            public float sum,transparency,colourSecondMoment;
            public int count;
            public Vector3 mean,col,diag,cross;
            public bool Detailed(float threshold){
                if(count<2 || threshold<=0)return false;
                float variance=Mathf.Max(0,colourSecondMoment/sum-(col/sum).sqrMagnitude);
                return variance*.282094792f*.282094792f>3f*threshold*threshold;
            }
            public void Add(Vector3 p,Vector3 c,Vector3 d,Vector3 off,float a,float w)
            {
                if(sum==0)transparency=1;
                transparency*=1-a;
                var delta=p-mean;
                sum+=w;
                mean+=delta*(w/sum);
                var after=p-mean;
                diag+=(d+Vector3.Scale(delta,after))*w;
                cross+=(off+new Vector3(delta.x*after.y,delta.x*after.z,delta.y*after.z))*w;
                col+=c*w;
                colourSecondMoment+=Vector3.Dot(c,c)*w;
                ++count;
            }
        }
        public static GaussianCloud Bake(GaussianCloud input,float cellSize,float discard,float spread,float detailThreshold,float scaleLimit=0,int detailBudget=0)
        {
            if(!input || cellSize<=0)throw new ArgumentException("Expected cloud and positive cell width");
            var bin=new Dictionary<Vector3Int,Cell>();
            var halves=new ushort[input.Packed.Length/2];
            Buffer.BlockCopy(input.Packed,0,halves,0,input.Packed.Length);
            float Val(int k)=>Mathf.HalfToFloat(halves[k]);
            for(int i=0;i<input.Count;i++)
            {
                var a=input.Centers[i];
                if(a.w<discard)continue;
                int b=i*input.Words*2;
                float scale=Val(b+input.Words*2-2);
                // One large outlier can otherwise smear every neighbour in the same cell.
                if(scaleLimit>0)scale=Mathf.Min(scale,scaleLimit);
                var diag=new Vector3(Val(b),Val(b+3),Val(b+5))*(scale*scale);
                var off=new Vector3(Val(b+1),Val(b+2),Val(b+4))*(scale*scale);
                float area=Mathf.Sqrt(Mathf.Max(1e-16f,diag.x*diag.y+diag.x*diag.z+diag.y*diag.z-off.sqrMagnitude));
                Vector3 p=a;
                var key=Vector3Int.FloorToInt(p/cellSize);
                bin.TryGetValue(key,out var cell);
                float weight=a.w*Mathf.Clamp(area,.012f*cellSize*cellSize,.38f*cellSize*cellSize);
                cell.Add(p,new Vector3(Val(b+6),Val(b+7),Val(b+8)),diag,off,a.w,weight);
                bin[key]=cell;
            }
            if(bin.Count<1)throw new ArgumentException("No splats passed the opacity threshold");
            // Keep individual splats in high-contrast cells (e.g. text, chair edges,
            // screen textures). The allocation and the final pass use identical keys.
            int total=bin.Count;
            var detail=new HashSet<Vector3Int>();
            var candidates=new List<Vector3Int>();
            foreach(var pair in bin)if(pair.Value.Detailed(detailThreshold))candidates.Add(pair.Key);
            if(detailBudget>0){
                // Spend the detail budget on distinctive edges first. Do not
                // expand huge noisy cells at the expense of every other region.
                float Score(Cell cell)=>Mathf.Max(0,cell.colourSecondMoment/cell.sum-(cell.col/cell.sum).sqrMagnitude)
                    *(1-cell.transparency)/Mathf.Sqrt(cell.count);
                candidates.Sort((a,b)=>Score(bin[b]).CompareTo(Score(bin[a])));
            }
            foreach(var key in candidates){
                int extra=bin[key].count-1;
                if(detailBudget>0 && total-bin.Count+extra>detailBudget)continue;
                total+=extra;detail.Add(key);
            }
            var centers=new Vector4[total];
            // Degree zero, six covariance coefficients and three SH coefficients + scale.
            var packed=new ushort[total*12];
            int j=0;
            foreach(var pair in bin)
            {
                if(detail.Contains(pair.Key))continue;
                var cell=pair.Value;
                var mean=cell.mean;
                var c=cell.col/cell.sum;
                var d=cell.diag/cell.sum;var o=cell.cross/cell.sum;
                float norm=Mathf.Max(1e-14f,Mathf.Max(d.x,Mathf.Max(d.y,d.z)));
                float unit=Mathf.Sqrt(norm)*(cell.count==1?1.01f:spread);
                d/=norm;o/=norm;
                centers[j]=new Vector4(mean.x,mean.y,mean.z,Mathf.Min(.998f,(1-cell.transparency)*1.12f));
                int b=j*12;
                packed[b]=Mathf.FloatToHalf(d.x);packed[b+1]=Mathf.FloatToHalf(o.x);
                packed[b+2]=Mathf.FloatToHalf(o.y);packed[b+3]=Mathf.FloatToHalf(d.y);
                packed[b+4]=Mathf.FloatToHalf(o.z);packed[b+5]=Mathf.FloatToHalf(d.z);
                packed[b+6]=Mathf.FloatToHalf(c.x);packed[b+7]=Mathf.FloatToHalf(c.y);
                packed[b+8]=Mathf.FloatToHalf(c.z);packed[b+10]=Mathf.FloatToHalf(unit);
                j++;
            }
            for(int i=0;i<input.Count && detail.Count>0;i++){
                Vector4 a=input.Centers[i];
                if(a.w<discard||!detail.Contains(Vector3Int.FloorToInt((Vector3)a/cellSize)))continue;
                centers[j]=a;
                int src=i*input.Words*2;
                Array.Copy(halves,src,packed,j*12,9);
                packed[j*12+10]=scaleLimit>0
                    ? Mathf.FloatToHalf(Mathf.Min(Val(src+input.Words*2-2),scaleLimit))
                    : halves[src+input.Words*2-2];
                j++;
            }
            if(j!=total)throw new InvalidOperationException("LOD count mismatch");
            Debug.Log($"ROOM_LOD cells={bin.Count} detailCells={detail.Count} unmerged={j-bin.Count+detail.Count}");
            var bytes=new byte[packed.Length*2];Buffer.BlockCopy(packed,0,bytes,0,bytes.Length);
            var output=ScriptableObject.CreateInstance<GaussianCloud>();
            output.Init(centers,bytes,0,6,input.Bounds);output.name=input.name+"-mobile";
            return output;
        }
    }
}
