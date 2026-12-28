using System;
using System.IO;
using System.Threading;
using RoomXR;

static class LiveMapPipeChecks {
    static void Check(bool ok,string message){
        if(!ok)throw new InvalidDataException(message);
    }
    static void Reject(LiveMapPipe.Report r,string id,int previous,int bytes){
        try{LiveMapPipe.Validate(r,id,100,previous,bytes);}
        catch(InvalidDataException){return;}
        throw new Exception("Accepted mismatched map");
    }
    static void RejectMemory(int blocks,string rgb){
        try{using var pipe=new LiveMapPipe("","","office0_100",10,"quick",blocks,rgb);}
        catch(ArgumentException){return;}
        throw new Exception("Accepted invalid memory settings");
    }
    static int Main(string[] args){
        var r=new LiveMapPipe.Report{protocol=1,id="fixture",captured=14,step=13,mapped=13,count=1,total=100,state="running"};
        int bytes=LiveMapPacket.ByteCount(1);
        LiveMapPipe.Validate(r,r.id,100,0,bytes);
        LiveMapPipe.Validate(r,r.id,100,13,0);
        Reject(r,"other",0,bytes);Reject(r,r.id,0,bytes-1);Reject(r,r.id,14,bytes);
        Reject(r,r.id,13,bytes);r.state="done";Reject(r,r.id,0,bytes);
        Console.WriteLine("PASS strict session ID, monotonic map versions, payload length and final frame");
        Check(LiveMapPipe.NormalizeVoxelBlocks(int.MinValue)==16384 &&
              LiveMapPipe.NormalizeVoxelBlocks(int.MaxValue)==262144 &&
              LiveMapPipe.NormalizeVoxelBlocks(98311)==98304 &&
              LiveMapPipe.NormalizeVoxelBlocks(98312)==98320,"TSDF range or rounding");
        RejectMemory(16368,"uint8");RejectMemory(262160,"uint8");
        RejectMemory(98305,"uint8");RejectMemory(98304,"float16");
        Console.WriteLine("PASS TSDF bounds, 16-block alignment and RGB validation");
        using var c=new LiveMapPipe(args[0],args[1],"office0_100",10,"quick");
        var result=Run(c);
        if(result.id=="fixture"){
            Check(result.message=="synthetic 98304 uint8","wrong default memory arguments");
            using var custom=new LiveMapPipe(args[0],args[1],"office0_100",10,"quick",262144,"float32");
            Check(Run(custom).message=="synthetic 262144 float32","wrong custom memory arguments");
        }
        return 0;
    }
    static LiveMapPipe.Report Run(LiveMapPipe c){
        bool suspend=false,resumed=false;
        int seen=0,last=0;
        var end=DateTime.UtcNow.AddSeconds(90);
        while(DateTime.UtcNow<end){
            if(c.Error!=null)throw new Exception(c.Error);
            var f=c.Take();
            if(f!=null){
                Check(f.report.mapped>last && f.packet.Count==f.report.count,"wrong handoff");
                last=f.report.mapped;seen++;
                Console.WriteLine($"map={last} points={f.packet.Count} decodeMs={f.decodeMs:F2}");
                c.Recycle(f.packet);
                if(!suspend){suspend=true;c.PauseRequested=true;}
            }
            var t=c.Latest;
            if(t!=null && t.paused && !resumed){
                Thread.Sleep(500);
                c.PauseRequested=false;resumed=true;
            }
            if(t!=null && t.state=="done" && last==100){
                Check(seen>1 && resumed,"missing updates or pause");
                Console.WriteLine($"PASS pipe, pause/resume, received={seen}, produced={t.updates}, output={t.message}");
                return t;
            }
            Thread.Sleep(15);
        }
        throw new TimeoutException();
    }
}
