#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RoomXR
{
    // PicoFacialBridge v0.9.0, standalone gaze subscription. No Avatar
    // subscription, UDP listener, telemetry, raw packet log or sender.
    internal sealed class UsbGazeClient : IDisposable
    {
        internal enum Link { Connecting, NoUsb, NoService, Waiting, Disabled, Invalid, Stale, Live, Stopped }
        internal struct Snapshot {
            public Link state;
            public float x,y,z;
            public long sourceNs;
            public int received,valid,untracked,invalidDirection;
            public double ageMs;
        }
        internal sealed class Decoder {
            readonly object gate=new object();
            readonly string ack;
            long epoch,lastSource;
            double lastReceipt,leastOffset=double.PositiveInfinity;
            double excess;
            bool enabled;
            Snapshot latest;
            public double LastAck {get; private set;}
            public Decoder(string id,double now){
                ack="PXR_GAZE_ACK id="+id+" epoch=";
                LastAck=now;
                latest.state=Link.Waiting;
            }
            public void Accept(byte[] b,int length,double now){
                if(length<1 || length>b.Length || now-LastAck>=3000)return;
                if(b[0]=='P'){
                    string msg=Encoding.ASCII.GetString(b,0,length);
                    if(!msg.StartsWith(ack,StringComparison.Ordinal) || msg.Length!=ack.Length+26 ||
                       !(msg.EndsWith(" enabled=1",StringComparison.Ordinal)||msg.EndsWith(" enabled=0",StringComparison.Ordinal)) ||
                       !long.TryParse(msg.Substring(ack.Length,16),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out long next) ||
                       next<=0 || next<epoch)return;
                    lock(gate){
                        bool active=msg.EndsWith("1",StringComparison.Ordinal);
                        if(next!=epoch || active!=enabled){
                            epoch=next;lastSource=0;leastOffset=double.PositiveInfinity;
                            latest.state=active?Link.Waiting:Link.Disabled;
                        }
                        enabled=active;LastAck=now;
                    }
                    return;
                }
                if(!enabled || length!=83 || b[0]!='E' || b[1]!=1 || b[2]!=0 || BitConverter.ToInt64(b,3)!=epoch)return;
                long ns=BitConverter.ToInt64(b,11);
                if(ns<=lastSource)return;
                lastSource=ns;
                // Compare *changes* in transit time, never absolute timestamps
                // across independent headset and PC monotonic clocks.
                double offset=now-ns/1e6;
                leastOffset=Math.Min(leastOffset,offset);
                float x=BitConverter.ToSingle(b,55),y=BitConverter.ToSingle(b,59),z=-BitConverter.ToSingle(b,63);
                float norm=x*x+y*y+z*z;
                bool tracked=(BitConverter.ToUInt32(b,27)&2)!=0;
                bool ok=tracked && norm>.25f && norm<2.25f && z>0 && z*z>.0625f*norm;
                lock(gate){
                    latest.received++;
                    latest.sourceNs=ns;
                    lastReceipt=now;excess=offset-leastOffset;
                    latest.state=ok?Link.Live:Link.Invalid;
                    if(!ok){
                        if(tracked)latest.invalidDirection++;else latest.untracked++;
                        latest.x=latest.y=latest.z=0;return;
                    }
                    float inv=1f/(float)Math.Sqrt(norm);
                    latest.x=x*inv;latest.y=y*inv;latest.z=z*inv;latest.valid++;
                }
            }
            public Snapshot Read(double now){
                lock(gate){
                    var value=latest;
                    value.ageMs=Math.Max(0,now-lastReceipt)+excess;
                    if(now-LastAck>=3000 || (value.state==Link.Live && value.ageMs>100))value.state=Link.Stale;
                    if(value.state!=Link.Live)value.x=value.y=value.z=0;
                    return value;
                }
            }
        }

        static double Now=>Stopwatch.GetTimestamp()*(1000d/Stopwatch.Frequency);
        readonly string adb;
        readonly int remote;
#if ROOMXR_TESTS
        readonly int testLoopback;
#endif
        readonly Thread worker;
        readonly ManualResetEvent stopping=new ManualResetEvent(false);
        volatile Decoder current;
        volatile Link state=Link.Connecting;
        int disposed;
        public Snapshot Read(){
            var d=current;
            return d==null?new Snapshot{state=state}:d.Read(Now);
        }
        public UsbGazeClient(string adbPath,int remotePort=19030){
            if(!BitConverter.IsLittleEndian || remotePort<1024 || remotePort>65535 || !File.Exists(adbPath))
                throw new ArgumentException("ADB path, device port or host format invalid");
            adb=adbPath;remote=remotePort;
            worker=new Thread(Run){Name="RoomXR USB gaze",IsBackground=true};
            worker.Start();
        }
#if ROOMXR_TESTS
        internal UsbGazeClient(int port){
            testLoopback=port;
            worker=new Thread(Run){IsBackground=true};
            worker.Start();
        }
#endif
        string Adb(string args){
            var info=new ProcessStartInfo(adb,args){
                CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true
            };
            using var p=Process.Start(info);
            if(!p.WaitForExit(2500)){
                try{p.Kill();}catch(InvalidOperationException){}
                return "";
            }
            return p.ExitCode==0?p.StandardOutput.ReadToEnd().Trim():"";
        }
        int Forward(){
#if ROOMXR_TESTS
            if(testLoopback!=0)return testLoopback;
#endif
            // -d selects one USB device. tcp:0 avoids rebinding someone
            // else's port and makes cleanup local to this Play session.
            if(Adb("-d get-state")!="device" || stopping.WaitOne(0))return 0;
            return int.TryParse(Adb("-d forward tcp:0 tcp:"+remote),out int n)&&n>=1024&&n<=65535?n:0;
        }
        static void Send(NetworkStream stream,string command){
            byte[] data=Encoding.ASCII.GetBytes(command);
            byte[] frame=new byte[data.Length+2];
            frame[0]=(byte)data.Length;frame[1]=(byte)(data.Length>>8);
            Buffer.BlockCopy(data,0,frame,2,data.Length);
            stream.Write(frame,0,frame.Length);
        }
        void Receive(int port){
            using var client=new TcpClient(AddressFamily.InterNetwork){NoDelay=true,SendTimeout=350,ReceiveTimeout=350};
            client.Connect(IPAddress.Loopback,port);
            using var stream=client.GetStream();
            string id=Guid.NewGuid().ToString("N").Substring(0,16);
            var decoder=new Decoder(id,Now);
            var b=new byte[4096];int need=2,used=0;
            bool header=true;
            double renew=0;
            try{
                while(!stopping.WaitOne(0)){
                    double now=Now;
                    if(now-decoder.LastAck>=3000)break;
                    if(now>=renew){
                        Send(stream,"PXR_GAZE_SUB id="+id);renew=now+1000;
                    }
                    if(!client.Client.Poll(20000,SelectMode.SelectRead))continue;
                    int n=stream.Read(b,used,need-used);
                    if(n==0)break;
                    used+=n;if(used!=need)continue;
                    used=0;
                    if(header){
                        need=b[0]|(b[1]<<8);
                        if(need<1||need>b.Length)break;
                    }else{
                        double arrival=Now;
                        if(arrival-decoder.LastAck>=3000)break;
                        decoder.Accept(b,need,arrival);
                        Array.Clear(b,0,need);
                        current=decoder;need=2;
                    }
                    header=!header;
                }
            }finally{
                current=null;
                try{Send(stream,"PXR_GAZE_STOP id="+id);}catch(IOException){}
            }
        }
        void Run(){
            try{
                while(!stopping.WaitOne(0)){
                    int port=0;
                    try{
                        state=Link.NoUsb;
                        port=Forward();
                        if(port!=0 && !stopping.WaitOne(0)){
                            state=Link.NoService;
                            Receive(port);
                        }
                    }catch(Exception){state=port==0?Link.NoUsb:Link.NoService;}
                    finally{
                        current=null;
                        if(port!=0 && adb!=null)try{
                            string binding=" tcp:"+port+" tcp:"+remote;
                            foreach(var line in Adb("forward --list").Split('\n'))
                                if(line.TrimEnd().EndsWith(binding,StringComparison.Ordinal)){
                                    Adb("-d forward --remove tcp:"+port);break;
                                }
                        }catch(Exception){}
                    }
                    if(stopping.WaitOne(1400))break;
                }
            }finally{
                state=Link.Stopped;
                stopping.Dispose();
            }
        }
        public void Dispose(){
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            stopping.Set();
            // Socket and ADB cleanup remain on the worker, even if a USB
            // unplug or a slow adb server outlasts the short editor wait.
            worker.Join(650);
        }
    }
}
#endif
