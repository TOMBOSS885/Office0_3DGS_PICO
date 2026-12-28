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
        var r=new LiveMapPipe.Report{protocol=1,id="fixture",captured=14,step=13,mapped=13,updates=1,count=1,total=100,state="running"};
        int bytes=LiveMapPacket.ByteCount(1);
        LiveMapPipe.Validate(r,r.id,100,0,bytes);
        LiveMapPipe.Validate(r,r.id,100,13,0);
        Reject(r,"other",0,bytes);Reject(r,r.id,0,bytes-1);Reject(r,r.id,14,bytes);
        Reject(r,r.id,13,bytes);r.state="done";Reject(r,r.id,0,bytes);
        r.state="running";
        var prev=new LiveMapPipe.Report{protocol=1,id="fixture",captured=14,step=13,mapped=13,updates=1,count=1,total=100,state="running"};
        void InvalidChange(){
            try{LiveMapPipe.Validate(r,r.id,100,13,r.mapped==13?0:bytes,false,prev);}
            catch(InvalidDataException){return;}
            throw new Exception("Accepted a non-monotone report");
        }
        r.updates=2;InvalidChange();r.updates=1;
        r.count=2;InvalidChange();r.count=1;
        r.captured=13;InvalidChange();r.captured=14;
        r.mapped=r.step=14;InvalidChange();
        r.updates=2;LiveMapPipe.Validate(r,r.id,100,13,bytes,false,prev);
        Flow();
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
        if(result.id=="cpu-wire"){
            var stats=c.Stats;
            Check(stats.decoded==3 && stats.received==3 && stats.failed==0 && stats.overwritten==0 &&
                  stats.bytes==LiveMapPacket.ByteCount(257)+LiveMapPacket.ByteCount(4097)+LiveMapPacket.ByteCount(1025),
                  "Python/C# receipt mismatch");
            Console.WriteLine($"PASS cpu-wire received={stats.received} bytes={stats.bytes} receiveMs={stats.receiveMs:F2} decodeMs={stats.decodeMs:F2}");
        }
        if(result.id=="fixture"){
            Check(result.message=="synthetic 98304 uint8","wrong default memory arguments");
            using var custom=new LiveMapPipe(args[0],args[1],"office0_100",10,"quick",262144,"float32");
            Check(Run(custom).message=="synthetic 262144 float32","wrong custom memory arguments");
            Synthetic(args);
        }
        return 0;
    }
    static void Flow(){
        var saved=new StaticMapState<object>();
        var original=new object();
        foreach(bool cancel in new[]{true,false}){
            object cloud=original;bool frame=true,import=false,draw=true;
            saved.Enter(ref cloud,ref frame,ref import,ref draw);
            Check(cloud==null && !frame && !import && !draw,"static state not isolated");
            if(!cancel)cloud=new object();
            saved.Restore(ref cloud,ref frame,ref import,ref draw);
            saved.Restore(ref cloud,ref frame,ref import,ref draw);
            Check(cloud==original && frame && !import && draw,"live-to-static state leak");
        }
        Console.WriteLine("PASS static/live/static reference and flags after cancellation and normal exit");
        var f=new LiveMapFlow(100,true);
        f.SetEditorPause(true);f.ToggleManual();f.SetEditorPause(false);
        Check(f.Pause && f.ManualPause,"editor resumed a manually paused input");
        f.ToggleManual();Check(!f.Pause,"manual resume");
        f.Apply("x",13);f.Submit(1,13,30);
        Check(!f.Post(2,true,100,out _),"old render frame");
        f.Submit(2,13,0);Check(!f.Post(2,true,100,out _),"invisible");
        f.Submit(2,13,30);Check(!f.Post(2,false,100,out _),"missing stereo");
        Check(f.Post(2,true,100,out _) && !f.Post(2,true,100,out _),"draw/duplicate eye pass");
        f.Tick(110,false,13);f.Tick(1340,true,49);
        Check(f.Recovering && f.CanReplace,"focus recovery");
        f.Submit(3,13,15);f.Post(3,true,1350,out var old);
        Check(!old && f.Recovering,"recovery credited old map");
        f.Replaced();Check(!f.CanReplace && f.Superseded==1,"starvation protection");
        f.Apply("x",49);f.Submit(4,49,10);
        Check(f.Post(4,true,1430,out var recovered) && recovered && f.RecoveryMs==90,"recovery delay");
        f.Recover("input",1500,49);
        f.Submit(5,49,1);f.Post(5,true,1510,out old);
        Check(!old && f.Recovering,"input resume must wait for new data");
        f.Apply("x",73);
        Check(!f.CanReplace,"stale recovery should not preempt the next upload");
        foreach(var bad in new[]{("x",73),("x",49),("foreign",100)}){
            try{f.Apply(bad.Item1,bad.Item2);throw new Exception("stale session or version");}
            catch(InvalidOperationException){}
        }
        f.Submit(6,73,4);f.Apply("x",100);
        var done=new LiveMapPipe.Report{id="x",state="done",captured=100,step=100,total=100,mapped=100};
        Check(!f.Post(6,true,1540,out _) && !f.Verified(done),"previous submit or apply-only final");
        f.Submit(7,100,0);Check(!f.Post(7,true,1560,out _) && !f.Verified(done),"offscreen final");
        f.Submit(8,100,12);Check(f.Post(8,true,1600,out _) && f.Verified(done),"visible final");
        done.id="other";Check(!f.Verified(done),"foreign done");
        done.id="x";done.state="running";Check(!f.Verified(done),"uncommitted export");
        Check(f.DrawCount==3 && f.Undrawn==1 && f.Applied==4,"undrawn update tally");
        var fresh=new LiveMapFlow(100,false);
        Check(fresh.Drawn==0 && fresh.Current==0 && fresh.Session==null && !fresh.Pause && !fresh.Verified(done),"session isolation");
        fresh.Apply("new",13);fresh.Submit(1,13,1);
        Check(fresh.Post(1,false,0,out _),"desktop camera");
        fresh.Tick(1,true,13);
        Check(fresh.Tick(1501,true,73)==1500 && fresh.CanReplace && fresh.RecoveryReason=="tick","main-thread stall");
        fresh.Apply("new",73);fresh.Submit(2,73,4);
        Check(fresh.Post(2,false,1535,out recovered) && recovered && fresh.RecoveryMs==34,"catch up without focus event");
        Console.WriteLine("PASS pause ownership, recovery, isolation, duplicate eyes, visible stereo post-render and final delivery");
    }
    static void WaitFor(Func<bool> ready,string why){
        var end=DateTime.UtcNow.AddSeconds(6);
        while(!ready()){
            if(DateTime.UtcNow>end)throw new TimeoutException(why);
            Thread.Sleep(5);
        }
    }
    static void Synthetic(string[] args){
        string previous=Environment.GetEnvironmentVariable("ROOMXR_SYNTHETIC");
        LiveMapPipe Start(string name,Func<long,bool> guard=null){
            Environment.SetEnvironmentVariable("ROOMXR_SYNTHETIC",name);
            return new LiveMapPipe(args[0],args[1],"office0_100",10,"quick",canAllocate:guard);
        }
        try{
            using(var slow=Start("slow")){
                WaitFor(()=>slow.Latest?.state=="done" || slow.Error!=null,"latest only");
                var s=slow.Stats;
                var last=slow.Take();
                Check(slow.Error==null && slow.Latest.updates==8 && s.upstream==3 && s.received==5 &&
                    s.decoded==5 && s.overwritten==4 && s.failed==0 && last?.report.mapped==100 &&
                    slow.Take()==null && last.packet.Count==1,"bounded mailbox and final retention: "+slow.Error);
                slow.Recycle(last.packet);
                WaitFor(()=>slow.RetainedPackets==0,"terminal scratch retained");
                Console.WriteLine($"PASS slow consumer produced=8 upstream={s.upstream} received={s.received} decoded={s.decoded} overwritten={s.overwritten} final={last.report.mapped}");
            }
            using(var recovery=Start("slow")){
                WaitFor(()=>recovery.Latest?.mapped==13,"first snapshot");
                var partial=recovery.Take();
                Check(partial!=null && partial.report.mapped==13,"staging ownership");
                WaitFor(()=>recovery.Latest?.mapped>=25,"new intermediate");
                Check(recovery.Take(true)==null,"normal uploads should finish under load");
                WaitFor(()=>recovery.Latest?.state=="done","latest final");
                double startResume=LiveMapPipe.NowMs;
                var nextMap=recovery.Take(true);
                Check(nextMap?.report.mapped==100 && partial.packet!=nextMap.packet && partial.packet.Count==1 &&
                      recovery.Stats.overwritten==3,"final must replace obsolete upload without modifying it");
                recovery.Recycle(partial.packet);recovery.Recycle(nextMap.packet);
                Console.WriteLine($"PASS retained front and newest final, mailbox dequeue on resume ms={LiveMapPipe.NowMs-startResume:F3} (no render)");
            }
            using(var c=Start("control-final")){
                c.PauseRequested=true;
                WaitFor(()=>c.Latest?.state=="done" || c.Error!=null,"control raced terminal");
                Check(c.Error==null && c.Take()?.report.mapped==100 && c.Stats.decoded==2,"done acknowledgement lost payload");
            }
            foreach(var scenario in new[]{"cut","nan","allocation","control-foreign"}){
                using var c=Start(scenario,n=>scenario!="allocation");
                if(scenario=="control-foreign")c.PauseRequested=true;
                WaitFor(()=>c.Error!=null,scenario);
                Check(c.Stats.failed==1 && c.Take()==null && c.Latest?.state!="done","failure leaked partial geometry: "+scenario);
                if(scenario=="nan")Check(c.Stats.received==1 && c.Stats.decoded==0,"invalid payload metrics");
                if(scenario=="allocation")Check(c.Error.Contains("内存不足") && c.Stats.received==0,"allocation guard");
                if(scenario=="control-foreign")Check(c.Error.Contains("会话"),"foreign control acknowledgement");
            }
            var during=Start("stall");
            Thread.Sleep(350);
            var start=DateTime.UtcNow;
            during.Dispose();during.Dispose();
            Check((DateTime.UtcNow-start).TotalSeconds<3 && during.Take()==null && during.RetainedPackets==0 && during.Error==null,"cancel stalled load");
            using var next=Start("slow");
            WaitFor(()=>next.Latest?.state=="done" || next.Error!=null,"restart");
            Check(next.Error==null && next.Take()?.report.mapped==100,"cancel leaked into new session");
            Console.WriteLine("PASS done during pause, truncated stream, NaN, low memory, foreign control, cancellation and restart");
        }finally{Environment.SetEnvironmentVariable("ROOMXR_SYNTHETIC",previous);}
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
