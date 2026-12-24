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
            public float sum,transparency;
            public Vector3 mean,col,diag,cross;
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
            }
        }
        public static GaussianCloud Bake(GaussianCloud input,float cellSize,float discard,float spread)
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
                var diag=new Vector3(Val(b),Val(b+3),Val(b+5))*(scale*scale);
                var off=new Vector3(Val(b+1),Val(b+2),Val(b+4))*(scale*scale);
                float area=Mathf.Sqrt(Mathf.Max(1e-16f,diag.x*diag.y+diag.x*diag.z+diag.y*diag.z-off.sqrMagnitude));
                Vector3 p=a;
                var key=Vector3Int.FloorToInt(p/cellSize);
                bin.TryGetValue(key,out var cell);
                cell.Add(p,new Vector3(Val(b+6),Val(b+7),Val(b+8)),diag,off,a.w,a.w*area);
                bin[key]=cell;
            }
            if(bin.Count<1)throw new ArgumentException("No splats passed the opacity threshold");
            var centers=new Vector4[bin.Count];
            // Degree zero, six covariance coefficients and three SH coefficients + scale.
            var packed=new ushort[bin.Count*12];
            int j=0;
            foreach(var pair in bin)
            {
                var cell=pair.Value;
                var mean=cell.mean;
                var c=cell.col/cell.sum;
                var d=cell.diag/cell.sum;var o=cell.cross/cell.sum;
                float norm=Mathf.Max(1e-14f,Mathf.Max(d.x,Mathf.Max(d.y,d.z)));
                float unit=Mathf.Sqrt(norm)*spread;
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
            var bytes=new byte[packed.Length*2];Buffer.BlockCopy(packed,0,bytes,0,bytes.Length);
            var output=ScriptableObject.CreateInstance<GaussianCloud>();
            output.Init(centers,bytes,0,6,input.Bounds);output.name=input.name+"-mobile";
            return output;
        }
    }
}
