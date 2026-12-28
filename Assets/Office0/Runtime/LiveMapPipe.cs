#if UNITY_EDITOR_WIN
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Diagnostics;
using Newtonsoft.Json;

namespace RoomXR
{
    // One session owns its process and anonymous pipes. No global port,
    // shell, browser dependency or access to a user's Studio task.
    internal sealed class LiveMapPipe : IDisposable
    {
        [Serializable]
        internal sealed class Report
        {
#pragma warning disable 0649
            public int protocol,captured,step,mapped,count,total,updates;
            public string id,state,message;
            public float fps;
            public bool paused;
            public float[] up,pose;
#pragma warning restore 0649
        }
        internal sealed class Frame {
            public Report report;
            public LiveMapPacket packet;
            public double decodeMs;
        }
        readonly object gate=new object();
        readonly string exe,folder,arguments;
        readonly int total;
        readonly Thread reader;
        readonly ManualResetEvent signal=new ManualResetEvent(false);
        volatile bool stopping;
        volatile bool paused;
        volatile Report latest;
        volatile string error;
        volatile Process child;
        Frame waiting;
        LiveMapPacket scratch;
        int disposed;
        long progress;
        public Report Latest=>latest;
        public string Error=>error;
        public bool Stalled=>(Stopwatch.GetTimestamp()-Interlocked.Read(ref progress))/(double)Stopwatch.Frequency>20;
        public bool PauseRequested {get=>paused;set{paused=value;}}
        internal const int DefaultVoxelBlocks=98304;
        internal const string DefaultKeyframeRgb="uint8";
        internal static int NormalizeVoxelBlocks(int blocks){
            int bounded=Math.Max(16384,Math.Min(262144,blocks));
            return (bounded+8)/16*16;
        }
        public LiveMapPipe(string python,string root,string dataset,int fps,string preset,
                           int voxelBlocks=DefaultVoxelBlocks,string keyframeRgb=DefaultKeyframeRgb){
            folder=root;exe=python;total=dataset=="office0_100"?100:2000;
            if((dataset!="office0_100" && dataset!="office0_2000") ||
               (preset!="quick" && preset!="balanced") || (fps!=5 && fps!=10 && fps!=12 && fps!=15) ||
               voxelBlocks!=NormalizeVoxelBlocks(voxelBlocks) || (keyframeRgb!="uint8" && keyframeRgb!="float32"))
                throw new ArgumentException("无效的回放配置");
            arguments=$"-B -u -X utf8 studio/vr_replay.py --set {dataset} --fps {fps} --preset {preset}"+
                      $" --voxel-blocks {voxelBlocks} --keyframe-rgb {keyframeRgb}";
            progress=Stopwatch.GetTimestamp();
            reader=new Thread(Run){Name="Office0 map receiver",IsBackground=true,Priority=ThreadPriority.BelowNormal};
            reader.Start();
        }
        public Frame Take(){
            lock(gate){var f=waiting;waiting=null;return f;}
        }
        public void Recycle(LiveMapPacket data){
            lock(gate){if(scratch==null || scratch.Packed.Length<data.Packed.Length)scratch=data;}
        }
        static void ReadAll(Stream output,byte[] buffer,int size){
            for(int offset=0;offset<size;){
                int got=output.Read(buffer,offset,size-offset);
                if(got<=0)throw new EndOfStreamException("建图进程中断，请检查 Python、显存和本次运行日志");
                offset+=got;
            }
        }
        internal static void Validate(Report r,string id,int total,int last,int size){
            if(r==null || r.protocol!=1)throw new InvalidDataException("GPS-SLAM 协议版本不匹配");
            if(r.state=="failed" || r.state=="cancelled")throw new InvalidDataException(r.message??"GPS-SLAM 已停止");
            if(string.IsNullOrEmpty(r.id) || r.id.Length>80 || (id!=null && r.id!=id) ||
               (r.state!="running" && r.state!="done") || r.total!=total ||
               r.captured<0 || r.captured>total || r.step<r.mapped || r.step>r.captured ||
               r.mapped<last || r.mapped>total || (r.state=="done" && r.mapped!=total) ||
               r.count<0 || r.count>1000000 || (r.mapped==0)!=(r.count==0) ||
               size!=(r.mapped==last?0:LiveMapPacket.ByteCount(r.count)))
                throw new InvalidDataException("地图帧号、会话或数据包长度异常");
        }
        void Pump(Process p){
            using var input=p.StandardInput;
            input.NewLine="\n";input.AutoFlush=true;
            var stream=p.StandardOutput.BaseStream;
            byte[] header=new byte[8],json=new byte[8192],payload=Array.Empty<byte>();
            string session=null;int last=0;
            bool acknowledged=false,canControl=true;
            while(!stopping){
                bool request=paused;
                bool control=canControl && request!=acknowledged;
                input.WriteLine(control?(request?"pause":"resume"):"next "+last);
                ReadAll(stream,header,8);
                int metadata=BitConverter.ToInt32(header,0),bytes=BitConverter.ToInt32(header,4);
                if(metadata<=0 || metadata>json.Length || bytes<0)throw new InvalidDataException("无效的 GPS-SLAM 帧头");
                ReadAll(stream,json,metadata);
                var r=JsonConvert.DeserializeObject<Report>(Encoding.UTF8.GetString(json,0,metadata));
                if(control && bytes==0 && r!=null && r.protocol==1 && r.total==total && r.id==session &&
                    (r.state=="running" || r.state=="done")){
                    // Control replies carry progress only. A map may have advanced in flight.
                    acknowledged=r.paused;canControl=false;continue;
                }
                Validate(r,session,total,last,bytes);
                acknowledged=r.paused;session=r.id;canControl=r.state=="running" && r.captured<total;
                if(bytes>0){
                    if(payload.Length<bytes)payload=new byte[((bytes+2097151)/2097152)*2097152];
                    ReadAll(stream,payload,bytes);
                    if(stopping)break;
                    LiveMapPacket reuse;
                    lock(gate){reuse=scratch;scratch=null;}
                    var timer=Stopwatch.StartNew();
                    var packet=LiveMapPacket.DecodeBuffered(payload,bytes,r.count,reuse);
                    var next=new Frame{report=r,packet=packet,decodeMs=timer.Elapsed.TotalMilliseconds};
                    lock(gate){
                        if(waiting!=null)scratch=waiting.packet;
                        waiting=next;
                    }
                    last=r.mapped;
                }
                latest=r;
                Interlocked.Exchange(ref progress,Stopwatch.GetTimestamp());
                if(r.state=="done")return;
                signal.WaitOne(65);
            }
            if(!p.HasExited)input.WriteLine("stop");
        }
        // Resolve py.exe once. The VR Python entry point owns a Windows
        // kill-on-close job for the trainer. Keep the actual Python process
        // here so cancelling a blocked read cannot orphan the launcher.
        string ResolvePython(){
            if(!Path.GetFileName(exe).Equals("py.exe",StringComparison.OrdinalIgnoreCase))return exe;
            using var probe=Process.Start(new ProcessStartInfo(exe,"-3.12 -B -c \"import sys;print(sys.executable)\""){
                CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true
            });
            if(!probe.WaitForExit(3500)){probe.Kill();throw new TimeoutException("Python 启动器超时");}
            string binary=probe.StandardOutput.ReadToEnd().Trim();
            if(probe.ExitCode!=0 || !Path.IsPathRooted(binary) || !File.Exists(binary))
                throw new IOException("请在本机环境中指定 Python 3.12 的 python.exe");
            return binary;
        }
        void Run(){
            try{
                var info=new ProcessStartInfo(ResolvePython(),arguments){
                    WorkingDirectory=folder,CreateNoWindow=true,UseShellExecute=false,
                    RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
                    StandardErrorEncoding=Encoding.UTF8
                };
                info.EnvironmentVariables["PYTHONIOENCODING"]="utf-8";
                info.EnvironmentVariables["CUDA_MODULE_LOADING"]="LAZY";
                using var p=new Process{StartInfo=info};
                p.ErrorDataReceived+=(s,e)=>{ /* drain only, never copy paths or image data into logs */ };
                if(stopping)return;
                p.Start();child=p;
                try{
                    p.BeginErrorReadLine();
                    Pump(p);
                }finally{
                    try{p.StandardInput.Close();}catch(Exception){}
                    if(!p.WaitForExit(3500))try{p.Kill();}catch(Exception){}
                }
            }catch(Exception e){
                if(!stopping)error=e.Message;
            }finally{
                child=null;
            }
        }
        public void Dispose(){
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            stopping=true;signal.Set();
            try{child?.StandardInput.Close();}catch(Exception){}
            if(!reader.Join(1100)){
                try{child?.Kill();}catch(Exception){}
                reader.Join(700);
            }
            if(!reader.IsAlive)signal.Dispose();
            lock(gate){waiting=null;scratch=null;}
        }

    }
}
#endif
