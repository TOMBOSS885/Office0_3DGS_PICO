using System;
using System.Text;
using System.Diagnostics;
using System.Threading;
using System.Net;
using System.Net.Sockets;
using System.IO;
using RoomXR;

static class UsbGazeChecks
{
    const string Id="0011223344556677";
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);}
    static void Test(){
        var d=new UsbGazeClient.Decoder(Id,0);
        void Ack(string id,int epoch,int enabled,double now){
            var bytes=Encoding.ASCII.GetBytes($"PXR_GAZE_ACK id={id} epoch={epoch:x16} enabled={enabled}");
            d.Accept(bytes,bytes.Length,now);
        }
        void Sample(int epoch,long stamp,bool valid,double now,float x=.2f,int len=83){
            byte[] b=new byte[83];b[0]=(byte)'E';b[1]=1;
            BitConverter.GetBytes((long)epoch).CopyTo(b,3);
            BitConverter.GetBytes(stamp).CopyTo(b,11);
            b[27]=(byte)(valid?2:0);
            BitConverter.GetBytes(x).CopyTo(b,55);
            BitConverter.GetBytes(.1f).CopyTo(b,59);
            BitConverter.GetBytes(-1f).CopyTo(b,63);
            d.Accept(b,len,now);
        }
        Ack("ffffffffffffffff",1,1,1);Sample(1,1,true,1);
        Check(d.Read(1).received==0,"wrong ID");
        Ack(Id,1,1,2);Sample(1,2000000,true,2);
        var s=d.Read(3);
        Check(s.sourceNs==2000000,"original headset clock preserved");
        Check(s.state==UsbGazeClient.Link.Live && s.z>0 && Math.Abs(s.x/s.z-.2f)<1e-5f && s.y>0,"head-relative conversion");
        Sample(1,1000000,true,40);Sample(1,2000000,true,90);
        Ack(Id,1,1,105);
        Check(d.Read(106).state==UsbGazeClient.Link.Stale && d.Read(106).received==1,"replay and expiry");
        Sample(1,109000000,false,109);
        Check(d.Read(110).state==UsbGazeClient.Link.Invalid && d.Read(110).z==0,"invalid sample");
        Sample(1,112000000,true,112,float.NaN);
        Check(d.Read(112).state==UsbGazeClient.Link.Invalid && d.Read(112).untracked==1 &&
              d.Read(112).invalidDirection==1,"native invalidation vs nan");
        Ack(Id,2,1,115);Ack(Id,1,1,116);Sample(1,116000000,true,116);
        Sample(2,118000000,true,118,.2f,82);
        Check(d.Read(118).state==UsbGazeClient.Link.Waiting,"epoch rollback or malformed length");
        Sample(2,119000000,true,119);Sample(2,120000000,true,270);
        Check(d.Read(270).state==UsbGazeClient.Link.Stale,"backlog");
        Ack(Id,3,0,290);Sample(3,290000000,true,290);
        Check(d.Read(290).state==UsbGazeClient.Link.Disabled,"bridge disabled");
        Ack(Id,4,1,300);Sample(4,3301000000,true,3301);
        Check(d.Read(3301).state==UsbGazeClient.Link.Stale,"ack expired");
        Ack(Id,4,1,3302);Sample(4,3303000000,true,3303);
        Check(d.Read(3303).state==UsbGazeClient.Link.Stale,"late ack cannot revive expired lease");
        Console.WriteLine("PASS USB decoder: valid direction, no stale/invalid/malformed/foreign samples");
    }
    static void CheckStream(){
        var server=new TcpListener(IPAddress.Loopback,0);
        server.Start();
        try{
            using var c=new UsbGazeClient(((IPEndPoint)server.LocalEndpoint).Port);
            string prior=null;
            for(int round=0;round<2;round++){
                Check(SpinWait.SpinUntil(server.Pending,4000),"reconnect");
                using var peer=server.AcceptTcpClient();
                peer.ReceiveTimeout=3000;
                var stream=peer.GetStream();
                var input=new BinaryReader(stream);
                string Read()=>Encoding.ASCII.GetString(input.ReadBytes(input.ReadUInt16()));
                string message=Read();
                Check(message.StartsWith("PXR_GAZE_SUB id=")&&message!=prior,"unique subscription");
                prior=message;
                var id=message.Substring(message.Length-16);
                var ack=Encoding.ASCII.GetBytes("PXR_GAZE_ACK id="+id+" epoch=0000000000000001 enabled=1");
                var b=new byte[83];b[0]=(byte)'E';b[1]=1;b[3]=1;b[11]=1;b[27]=2;
                BitConverter.GetBytes(-1f).CopyTo(b,63);
                // Split header, followed by two coalesced frames.
                stream.WriteByte((byte)ack.Length);Thread.Sleep(6);
                stream.WriteByte(0);stream.Write(ack,0,ack.Length);
                stream.WriteByte(83);stream.WriteByte(0);stream.Write(b,0,83);
                Check(SpinWait.SpinUntil(()=>c.Read().state==UsbGazeClient.Link.Live,1000),"framed E");
                Thread.Sleep(125);
                Check(c.Read().state==UsbGazeClient.Link.Stale,"expiry without traffic");
                if(round==0){
                    Check(Read()==message,"lease renewal");
                    stream.WriteByte(255);stream.WriteByte(255);
                }else{
                    c.Dispose();
                    Check(Read()=="PXR_GAZE_STOP id="+id,"graceful teardown");
                }
            }
            Console.WriteLine("PASS loopback: split frames, expiry, renewal, reconnect and clean unsubscribe");
        }finally{server.Stop();}
    }
    static int Main(string[] args){
        Test();
        CheckStream();
        if(args.Length==0)return 0;
        using var c=new UsbGazeClient(args[0]);
        var clock=Stopwatch.StartNew();
        int next=0,live=0,changes=0;
        UsbGazeClient.Snapshot prev=default;
        while(clock.Elapsed.TotalSeconds<10){
            var s=c.Read();
            if(s.state==UsbGazeClient.Link.Live){
                if(prev.state==UsbGazeClient.Link.Live &&
                   (Math.Abs(s.x-prev.x)+Math.Abs(s.y-prev.y))>.001f)changes++;
                live++;
            }
            if(clock.Elapsed.TotalSeconds>=next)
                Console.WriteLine($"second={next++} state={s.state} received={s.received} valid={s.valid} untracked={s.untracked} badDirection={s.invalidDirection}");
            prev=s;Thread.Sleep(10);
        }
        Console.WriteLine($"USB_ONLY livePolls={live} changes={changes} packets={prev.received} valid={prev.valid} untracked={prev.untracked} badDirection={prev.invalidDirection}");
        return live>0?0:2;
    }
}
