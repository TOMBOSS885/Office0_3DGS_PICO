using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using RoomXR;

static class PreviewPolicyChecks
{
    static void Check(bool condition,string label){
        if(!condition)throw new Exception(label);
    }
    static int LegacyAlpha(int id,float a,float t){
        if(a>=t)return 0;
        uint r=(uint)id+1;
        unchecked{
            r=(r^(r>>16))*0x7feb352du;
            r=(r^(r>>15))*0x846ca68bu;
            r^=r>>16;
        }
        float rank=(r>>8)*(1f/16777216);
        float prob=a/t,width=Math.Min(.14f*prob,1f-prob);
        if(rank>=prob+width)return -1;
        float weight=Math.Min(1,Math.Max(0,.5f+(prob-rank)/Math.Max(2f*width,1e-7f)));
        // Use the same binary32 rounding as the original Burst job.
        int alpha=(int)Unity.Mathematics.math.round(t*weight*255f);
        return alpha==0?-1:alpha;
    }
    // Stream the binary float PLY, never allocate a second cloud. Exercise the
    // actual opacity distribution at several representative peripheral thresholds.
    static void CheckCloud(string path){
        using var stream=File.OpenRead(path);
        var properties=new List<string>();
        int n=0;
        bool vertex=false,binary=false;
        for(int line=0;line<2048;line++){
            var bytes=new StringBuilder();
            for(int j=0;j<65536;j++){
                int c=stream.ReadByte();
                if(c<0)throw new EndOfStreamException();
                if(c==10)break;
                bytes.Append((char)c);
            }
            string s=bytes.ToString().Trim();
            if(s=="end_header")break;
            if(s=="format binary_little_endian 1.0")binary=true;
            var fields=s.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
            if(s.StartsWith("element ")){
                vertex=fields[1]=="vertex";
                if(vertex)n=int.Parse(fields[2],CultureInfo.InvariantCulture);
                else Check(n>0,"Expected vertices first.");
            }
            if(vertex && s.StartsWith("property ")){
                Check(fields[1]=="float"||fields[1]=="float32","Expected float32 attributes.");
                properties.Add(fields[2]);
            }
        }
        int offset=properties.IndexOf("opacity")*4,stride=properties.Count*4;
        Check(binary && n>0 && n<=PreviewPolicy.MaxCount && offset>=0 && stride<=4096,"Unsupported PLY layout");
        int rows=Math.Min(8192,1048576/stride);
        byte[] chunk=new byte[rows*stride];
        float[] thresholds={.05f,.16f,.32f,.48f};
        int[] kept=new int[thresholds.Length];
        int delta=0;
        for(int first=0;first<n;first+=rows){
            int count=Math.Min(rows,n-first),size=count*stride;
            for(int b=0;b<size;){
                int received=stream.Read(chunk,b,size-b);
                if(received==0)throw new EndOfStreamException();
                b+=received;
            }
            for(int k=0;k<count;k++){
                float a=1f/(1f+(float)Math.Exp(-BitConverter.ToSingle(chunk,k*stride+offset)));
                if(a<.004f)continue;
                for(int t=0;t<thresholds.Length;t++){
                    int result=PreviewPolicy.Alpha(first+k,a,thresholds[t]);
                    if(result>=0)kept[t]++;
                    if(result!=LegacyAlpha(first+k,a,thresholds[t]))delta++;
                }
            }
        }
        Check(delta==0,"PLY alpha compensation changed");
        Console.WriteLine($"PASS streamed PLY vertices={n} chunkBytes={chunk.Length} thresholds={thresholds.Length} kept={string.Join(",",kept)} mismatches={delta}");
    }
    static void Main(string[] args){
        const ulong gb=PreviewPolicy.GiB;
        Check(!PreviewPolicy.Enough(13UL<<20,6*gb,0),"commit exhaustion");
        Check(!PreviewPolicy.Enough(10*gb,gb,0),"physical exhaustion");
        Check(!PreviewPolicy.Enough(5*gb,5*gb,2*gb),"reserve plus upload");
        Check(PreviewPolicy.Enough(6*gb,4*gb,2*gb),"valid headroom");
        Check(PreviewPolicy.MappingRecommended(10*gb,6*gb),"exact recommendation");
        Check(!PreviewPolicy.MappingRecommended(10*gb-1,6*gb),"commit recommendation");
        Check(!PreviewPolicy.MappingRecommended(10*gb,6*gb-1),"RAM recommendation");
        Check(!PreviewPolicy.Enough(10*gb,6*gb,ulong.MaxValue),"overflow");
        Console.WriteLine("PASS memory recommendations and warning boundaries");
        foreach(int count in new[]{500001,524287,524288,524289,750000,999999}){
            int blocks=(count+131071)/131072,span=(count+blocks-1)/blocks;
            int visited=0;
            for(int i=0;i<blocks;i++){
                int first=i*span;
                int end=PreviewPolicy.LiveBlockEnd(first,span,count);
                Check(first==visited && end<=count,"LOD padded tail");
                visited=end;
            }
            Check(visited==count,"LOD truncated prefix");
        }
        Console.WriteLine("PASS growing/shrinking live LOD buffers use active count only");
        foreach(int n in new[]{0,1,4095,4096,4097,3450000,PreviewPolicy.MaxCount}){
            int blocks=PreviewPolicy.Instances(n);
            Check(blocks*4096>=n && (blocks-1)*4096<n,"last partial block");
            for(int i=0;i<n;i++){
                int meta=i&1023;
                uint e=PreviewPolicy.Pack(i,(123<<10)|meta);
                Check((e&0x3fffffu)==i && (e>>22)==meta,"order encoding");
            }
        }
        Console.WriteLine("PASS index blocks and packed IDs");
        int changed=0,discardChanged=0;
        const int N=1000000;
        var random=new Random(7319);
        for(int i=0;i<N;i++){
            float a=.004f+(float)random.NextDouble()*.35f,t=(float)random.NextDouble()*.48f;
            int alpha=PreviewPolicy.Alpha(i,a,t),reference=LegacyAlpha(i,a,t);
            Check(PreviewPolicy.Alpha(i,a,0)==0 && alpha>=-1 && alpha<=127,"focus and bit range");
            Check(alpha==PreviewPolicy.Alpha(i,a,t),"repeatability");
            if(alpha!=reference){
                if(changed<3)Console.WriteLine($"id={i} opacity={a:R} threshold={t:R} result={alpha} reference={reference}");
                changed++;
            }
            if((alpha<0)!=(reference<0))discardChanged++;
        }
        Console.WriteLine($"PASS alpha samples={N} changed={changed} membershipChanged={discardChanged}");
        Check(changed==0 && discardChanged==0,"opacity mismatch");
        var control=new PreviewFeedback();
        float load=.35f;
        for(int i=0;i<270;i++)load=control.Tick(11.11111f,90,0,load);
        float stable=load;
        Check(stable<.35f,"idle recovery");
        for(int i=0;i<24;i++){
            control.Render(22,90);
            load=control.Tick(11.11111f,90,0,load);
        }
        Check(load>stable,"slow render with paced update");
        for(int i=0;i<18;i++)load=control.Tick(11.11111f,90,70,load);
        Check(load>.60f,"turn margin");
        for(int i=0;i<180;i++)load=control.Tick(18,90,50,load);
        Check(load==1,"saturate under sustained load");
        for(int i=0;i<1200;i++)load=control.Tick(11.11111f,90,0,load);
        Check(load<.85f,"return to detail");
        Check(control.Tick(180,90,100,load)==load,"pause");
        Check(control.Tick(12,0,50,load)==load,"pace off");
        Console.WriteLine("PASS frame controller and late-render feedback");
        if(args.Length>0)CheckCloud(args[0]);
    }
}
