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
            public int ageMs=-1;
            public string id,state,message;
            public float fps;
            public bool paused;
            public float[] up,pose;
#pragma warning restore 0649
        }
        internal sealed class Frame {
            public Report report;
            public LiveMapPacket packet;
            public double receiveMs,decodeMs,readyAt;
        }
        internal struct Counters {
            public int received,decoded,upstream,overwritten,cancelled,failed;
            public long bytes;
            public double receiveMs,decodeMs;
        }
        Counters counters;
        public Counters Stats {get{lock(gate)return counters;}}
        public static double NowMs=>Stopwatch.GetTimestamp()*(1000.0/Stopwatch.Frequency);
        readonly object gate=new object();
        readonly string exe,folder,arguments;
        readonly int total;
        readonly Thread reader;
        readonly AutoResetEvent signal;
        readonly Func<long,bool> canAllocate;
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
        public bool PauseRequested {get=>paused;set{
            if(stopping || paused==value)return;
            paused=value;signal.Set();
        }}
        internal const int DefaultVoxelBlocks=98304;
        internal const string DefaultKeyframeRgb="uint8";
        internal static int NormalizeVoxelBlocks(int blocks){
            int bounded=Math.Max(16384,Math.Min(262144,blocks));
            return (bounded+8)/16*16;
        }
        public LiveMapPipe(string python,string root,string dataset,int fps,string preset,
                           int voxelBlocks=DefaultVoxelBlocks,string keyframeRgb=DefaultKeyframeRgb,
                           Func<long,bool> canAllocate=null){
            this.canAllocate=canAllocate;
            folder=root;exe=python;total=dataset=="office0_100"?100:2000;
            if((dataset!="office0_100" && dataset!="office0_2000") ||
               (preset!="quick" && preset!="balanced") || (fps!=5 && fps!=10 && fps!=12 && fps!=15) ||
               voxelBlocks!=NormalizeVoxelBlocks(voxelBlocks) || (keyframeRgb!="uint8" && keyframeRgb!="float32"))
                throw new ArgumentException("无效的回放配置");
            arguments=$"-B -u -X utf8 studio/vr_replay.py --set {dataset} --fps {fps} --preset {preset}"+
                      $" --voxel-blocks {voxelBlocks} --keyframe-rgb {keyframeRgb}";
            signal=new AutoResetEvent(false);
            progress=Stopwatch.GetTimestamp();
            reader=new Thread(Run){Name="Office0 map receiver",IsBackground=true,Priority=ThreadPriority.BelowNormal};
            reader.Start();
        }
        public Frame Take(bool finalOnly=false){
            lock(gate){
                if(stopping || error!=null || (finalOnly && waiting?.report.mapped!=total))return null;
                var f=waiting;waiting=null;return f;
            }
        }
        public void Recycle(LiveMapPacket data){
            lock(gate){
                if(!stopping && latest?.state!="done" &&
                   (scratch==null || scratch.Packed.Length<data.Packed.Length))scratch=data;
            }
        }
        internal int RetainedPackets {get{lock(gate)return (scratch==null?0:1)+(waiting==null?0:1);}}
        internal static void Validate(Report r,string id,int total,int last,int size,bool control=false,Report previous=null){
            if(r==null || r.protocol!=1)throw new InvalidDataException("GPS-SLAM 协议版本不匹配");
            if(id!=null && r.id!=id)throw new InvalidDataException("GPS-SLAM 会话发生变化");
            if(r.state=="failed" || r.state=="cancelled")throw new InvalidDataException(r.message??"GPS-SLAM 已停止");
            if(string.IsNullOrEmpty(r.id) || r.id.Length>80 ||
               (r.state!="running" && r.state!="done") || r.total!=total ||
               r.captured<0 || r.captured>total || r.step<r.mapped || r.step>r.captured ||
               r.mapped<last || r.mapped>total || (r.state=="done" && r.mapped!=total) ||
               r.count<0 || r.count>1000000 || (r.mapped==0)!=(r.count==0) ||
               r.updates<0 || r.updates>r.mapped || (r.updates==0)!=(r.mapped==0) ||
               size!=(control || r.mapped==last?0:LiveMapPacket.ByteCount(r.count)))
                throw new InvalidDataException("地图帧号、会话或数据包长度异常");
            if(previous!=null && ((previous.state=="done" && r.state!="done") ||
                r.captured<previous.captured || r.step<previous.step ||
                r.mapped<previous.mapped || (r.mapped==previous.mapped
                    ? r.count!=previous.count || r.updates!=previous.updates
                    : r.updates<=previous.updates || r.updates-previous.updates>r.mapped-previous.mapped)))
                throw new InvalidDataException("建图进度回退，或同一地图版本的内容发生变化");
        }
        void Pump(Process p){
            using var input=p.StandardInput;
            input.NewLine="\n";input.AutoFlush=true;
            var stream=p.StandardOutput.BaseStream;
            byte[] header=new byte[8],json=new byte[8192],slab=new byte[LiveMapPacket.TransferBytes];
            string session=null;int last=0,lastUpdate=0;
            Report previous=null;
            bool acknowledged=false,canControl=false;
            while(!stopping){
                bool request=paused;
                bool control=canControl && request!=acknowledged;
                input.WriteLine(control?(request?"pause":"resume"):"next "+last);
                LiveMapPacket.ReadAll(stream,header,8);
                int metadata=BitConverter.ToInt32(header,0),bytes=BitConverter.ToInt32(header,4);
                if(metadata<=0 || metadata>json.Length || bytes<0)throw new InvalidDataException("无效的 GPS-SLAM 帧头");
                LiveMapPacket.ReadAll(stream,json,metadata);
                var r=JsonConvert.DeserializeObject<Report>(Encoding.UTF8.GetString(json,0,metadata));
                Validate(r,session,total,last,bytes,control,previous);
                previous=r;
                acknowledged=r.paused;session=r.id;canControl=r.state=="running" && r.captured<total;
                if(control){
                    // Even a done acknowledgement can refer to an unseen final payload.
                    // Only next advances last, publishes Latest or ends the reader.
                    canControl=false;continue;
                }
                if(bytes>0){
                    LiveMapPacket reuse;
                    lock(gate){reuse=scratch;scratch=null;}
                    long growth=LiveMapPacket.Allocation(r.count,reuse);
                    if(growth>0 && canAllocate!=null && !canAllocate(growth))
                        throw new InvalidOperationException("系统内存不足，停止接收地图并保留已显示版本");
                    double start=NowMs;
                    var packet=LiveMapPacket.Receive(stream,bytes,r.count,slab,reuse);
                    double received=NowMs;
                    lock(gate){
                        counters.received++;counters.bytes+=bytes;counters.receiveMs+=received-start;
                        counters.upstream+=r.updates-lastUpdate-1;
                    }
                    if(stopping)break;
                    packet.Normalize(r.count);
                    double ready=NowMs;
                    var next=new Frame{report=r,packet=packet,receiveMs=received-start,decodeMs=ready-received,readyAt=ready};
                    lock(gate){
                        counters.decoded++;counters.decodeMs+=next.decodeMs;
                        if(stopping){counters.cancelled++;break;}
                        if(waiting!=null){scratch=waiting.packet;counters.overwritten++;}
                        waiting=next;
                        latest=r;
                    }
                    last=r.mapped;lastUpdate=r.updates;
                }else latest=r;
                Interlocked.Exchange(ref progress,Stopwatch.GetTimestamp());
                if(r.state=="done"){
                    // Retain the pending final map, but no decoder scratch for an
                    // unlimited exploration session after the source has ended.
                    lock(gate)scratch=null;
                    return;
                }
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
                if(!stopping){
                    lock(gate){counters.failed++;error=e.Message;}
                }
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
            lock(gate){
                if(waiting!=null)counters.cancelled++;
                waiting=null;scratch=null;
            }
        }

    }
}
#endif
