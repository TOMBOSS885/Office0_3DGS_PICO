using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace RoomXR
{
    /// <summary>Reads uncompressed Gsplat / Graphdeco PLY, order-independent scalar vertex properties.</summary>
    public static class GaussianPly
    {
        public static GaussianCloud Load(string path, int maxVertices=3000000)
        {
            using var f=File.OpenRead(path);
            var result=Read(f,maxVertices);
            result.name=Path.GetFileNameWithoutExtension(path);
            return result;
        }
        static string Line(Stream f)
        {
            var sb=new StringBuilder();
            for(int i=0;i<65536;i++)
            {
                int b=f.ReadByte();
                if (b<0) throw new EndOfStreamException("PLY file ended early.");
                if (b==10) return sb.ToString().Trim();
                if (b!=13) sb.Append((char)b);
            }
            throw new InvalidDataException("PLY line too long.");
        }
        static int Size(string t)
        {
            switch(t)
            {
                case "char": case "uchar": case "int8": case "uint8": return 1;
                case "short": case "ushort": case "int16": case "uint16": return 2;
                case "float": case "float32": case "int": case "uint": case "int32": case "uint32": return 4;
                case "double": case "float64": return 8;
                default:throw new InvalidDataException("Unsupported vertex property type: "+t);
            }
        }
        static float Scalar(byte[] b,int j,string t)
        {
            switch(t)
            {
                case "char": case "int8":return (sbyte)b[j];
                case "uchar": case "uint8":return b[j];
                case "short": case "int16":return BitConverter.ToInt16(b,j);
                case "ushort": case "uint16":return BitConverter.ToUInt16(b,j);
                case "double": case "float64":return (float)BitConverter.ToDouble(b,j);
                case "int": case "int32": return BitConverter.ToInt32(b,j);
                case "uint": case "uint32":return BitConverter.ToUInt32(b,j);
                default:return BitConverter.ToSingle(b,j);
            }
        }
        // Check a selection before copying, importing or materializing a cached asset.
        // Use the reader's bounded header parser, without decoding any vertices.
        public static int VertexCount(string path)
        {
            using var f=File.OpenRead(path);
            return ReadHeader(f,out _,out _,out _,out _,out _);
        }
        static int ReadHeader(Stream f,out bool ascii,out int stride,out Dictionary<string,int> names,
            out List<int> offsets,out List<string> types)
        {
            if(!BitConverter.IsLittleEndian)throw new PlatformNotSupportedException("Little endian CPU required");
            if(Line(f)!="ply")throw new InvalidDataException("Expected a PLY file");
            string format=null, element=null;
            int n=0;stride=0;
            names=new Dictionary<string,int>();
            offsets=new List<int>();types=new List<string>();
            for(int line=0; ;line++)
            {
                if(line>2048)throw new InvalidDataException("PLY header too long");
                var s=Line(f);
                if(s=="end_header")break;
                var w=s.Split((char[])null,StringSplitOptions.RemoveEmptyEntries);
                if(w.Length<2)continue;
                if(w[0]=="format")format=w[1];
                if(w[0]=="element"){
                    element=w[1];int m=int.Parse(w[2],CultureInfo.InvariantCulture);
                    if(element=="vertex"){if(n!=0)throw new InvalidDataException("Duplicate vertex");n=m;}
                    else if(n==0&&m>0)throw new InvalidDataException("Vertex data must come first. Compressed PLY is not supported.");
                }
                if(w[0]=="property"&&element=="vertex"){
                    if(w.Length!=3)throw new InvalidDataException("Unsupported vertex list");
                    names.Add(w[2],names.Count);types.Add(w[1]);offsets.Add(stride);stride+=Size(w[1]);
                }
            }
            ascii=format=="ascii";
            if(!ascii&&format!="binary_little_endian")throw new InvalidDataException("PLY must use ASCII or binary_little_endian");
            return n;
        }
        public static GaussianCloud Read(Stream f,int maxVertices=3000000)
        {
            int n=ReadHeader(f,out bool ascii,out int stride,out var names,out var offsets,out var types);
            if(n<1||n>maxVertices||stride<1)throw new InvalidDataException($"Invalid vertex count or exceeds import budget ({maxVertices:N0}): {n}");
            if(!ascii&&f.CanSeek&&f.Length-f.Position<(long)n*stride)throw new InvalidDataException("Truncated Gaussian PLY");
            int Field(string k)=>names.TryGetValue(k,out int j)?j:throw new InvalidDataException("Missing "+k+". This viewer expects 3D Gaussian splats, not a mesh or RGB point cloud.");
            int ix=Field("x"),iy=Field("y"),iz=Field("z"),alpha=Field("opacity");
            int sx=Field("scale_0"),sy=Field("scale_1"),sz=Field("scale_2");
            int qw=Field("rot_0"),qx=Field("rot_1"),qy=Field("rot_2"),qz=Field("rot_3");
            int rest=0;
            foreach(string k in names.Keys)if(k.StartsWith("f_rest_",StringComparison.Ordinal))rest++;
            int degree=rest==0?0:rest==9?1:rest==24?2:rest==45?3:-1;
            if(degree<0)throw new InvalidDataException("Expected SH degree 0, 1, 2 or 3.");
            int[] coeff=new int[rest+3];
            for(int ch=0;ch<3;ch++){
                coeff[ch]=Field("f_dc_"+ch);
                for(int k=0;k<rest/3;k++)coeff[3+k*3+ch]=Field("f_rest_"+(ch*rest/3+k));
            }
            int words=(6+coeff.Length+1)/2+1;
#if UNITY_EDITOR_WIN
            if(n>=500000 && !PreviewMemory.Check("导入",(long)n*(words*4+16)*2))
                throw new InvalidOperationException("Windows 可用内存不足，请释放内存后再导入。");
#endif
            var centers=new Vector4[n];
            var packed=new byte[checked(n*words*4)];
            var raw=new byte[stride];
            var row=new float[names.Count];
            int[] off=offsets.ToArray();string[] typ=types.ToArray();
            Bounds box=new Bounds();
            for(int j=0;j<n;j++)
            {
                if(ascii){
                    var tokens=Line(f).Split((char[])null,StringSplitOptions.RemoveEmptyEntries);
                    if(tokens.Length!=row.Length)throw new InvalidDataException("Wrong number of fields at vertex "+j);
                    for(int k=0;k<row.Length;k++)row[k]=float.Parse(tokens[k],CultureInfo.InvariantCulture);
                }else{
                    for(int r=0;r<stride;){
                        int got=f.Read(raw,r,stride-r);if(got<=0)throw new EndOfStreamException();r+=got;
                    }
                    for(int k=0;k<row.Length;k++)row[k]=Scalar(raw,off[k],typ[k]);
                }
                for(int k=0;k<row.Length;k++)if(float.IsNaN(row[k])||float.IsInfinity(row[k]))throw new InvalidDataException("Invalid value in vertex "+j);
                var p=new Vector3(row[ix],row[iy],row[iz]);
                centers[j]=new Vector4(p.x,p.y,p.z,1f/(1f+Mathf.Exp(-row[alpha])));
                if(j==0)box=new Bounds(p,Vector3.zero);else box.Encapsulate(p);
                var q=new Quaternion(row[qx],row[qy],row[qz],row[qw]);
                if(Quaternion.Dot(q,q)<1e-12f)throw new InvalidDataException("Degenerate orientation in vertex "+j);
                var m=Matrix4x4.TRS(Vector3.zero,q.normalized,new Vector3(Mathf.Exp(row[sx]),Mathf.Exp(row[sy]),Mathf.Exp(row[sz])));
                var cov=m*m.transpose;
                int a=j*words*4;
                // Normalize covariance by a per-splat scale to retain small splats at large scene scales.
                float norm=Mathf.Max(1e-20f,Mathf.Max(cov.m00,Mathf.Max(cov.m11,cov.m22)));
                if(float.IsInfinity(norm)||float.IsNaN(norm))throw new InvalidDataException("Invalid scale");
                float unit=Mathf.Sqrt(norm);
                int h=a;
                void Emit(float v){
                    ushort bits=Mathf.FloatToHalf(Mathf.Clamp(v,-65504,65504));
                    packed[h++]=(byte)bits; packed[h++]=(byte)(bits>>8);
                }
                Emit(cov.m00/norm);Emit(cov.m01/norm);Emit(cov.m02/norm);
                Emit(cov.m11/norm);Emit(cov.m12/norm);Emit(cov.m22/norm);
                for(int k=0;k<coeff.Length;k++)Emit(row[coeff[k]]);
                h=a+words*4-4;Emit(unit);
            }
            var cloud=ScriptableObject.CreateInstance<GaussianCloud>();
            cloud.Init(centers,packed,degree,words,box);
            return cloud;
        }
    }
}
