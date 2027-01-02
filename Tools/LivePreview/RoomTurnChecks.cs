using System;
using RoomXR;

static class RoomTurnChecks
{
    const float Dt=1f/90f;
    static void Check(bool ok,string label){
        if(!ok)throw new InvalidOperationException(label);
    }
    static void Near(float actual,float expected,string label){
        if(!(Math.Abs(actual-expected)<.0002f))
            throw new InvalidOperationException($"{label}: got {actual:R}, expected {expected:R}");
    }
    static float Smooth(ref RoomTurnPolicy turn,float x,float dt=Dt,float speed=RoomTurnPolicy.DefaultSpeed,
                        float ease=RoomTurnPolicy.DefaultEase)=>
        turn.Step(x,0,dt,RoomTurnMode.Smooth,speed,ease,30,true,out _);
    static float Snap(ref RoomTurnPolicy turn,float x,float degrees=30)=>
        turn.Step(x,0,Dt,RoomTurnMode.Snap,60,.08f,degrees,true,out _);

    static void DefaultSnap(){
        Check(RoomTurnPolicy.DefaultMode==RoomTurnMode.Snap,"snap by default");
        foreach(int hz in new[]{30,60,72,90,120}){
            var turn=new RoomTurnPolicy();
            float Push(float x,float y=0) => turn.Step(x,y,1f/hz,RoomTurnPolicy.DefaultMode,
                RoomTurnPolicy.DefaultSpeed,RoomTurnPolicy.DefaultEase,RoomTurnPolicy.DefaultSnapDegrees,true,out _);
            Near(Push(1),30,"one right step");
            for(int i=0;i<2*hz;i++)Near(Push(1),0,"held does not repeat");
            Near(Push(0,1),0,"vertical");
            Near(Push(-1),0,"moving around rim does not rearm");
            Near(Push(0),0,"center");
            Near(Push(.705f,.708f),0,"vertical-dominant diagonal");
            Near(Push(-1),-30,"one left step");
            turn.Cancel();
            Near(Push(1),0,"focus or tracking recovery requires center");
            Near(Push(0),0,"center after interruption");
            Near(Push(1),30,"next deliberate push");
        }
        Console.WriteLine("PASS default snap +/-30 deg at 30/60/72/90/120 Hz, hold, rim, lift, release, interruption");
    }
    static void Timing(){
        foreach(int hz in new[]{30,60,72,90,120}){
            var turn=new RoomTurnPolicy();
            double degrees=0;
            for(int i=0;i<hz;i++){
                float step=Smooth(ref turn,1,1f/hz);
                Check(step>0 && step<=60f/hz+.00001f,"per-frame speed");
                degrees+=step;
            }
            Near((float)degrees,57.6f,"1s from rest with 80ms ramp");
            Near(Smooth(ref turn,1,1f/hz)*hz,60,"steady speed");
            Near(Smooth(ref turn,1,1.5f),2,"hitch cap");
            Near(Smooth(ref turn,1)*90,60,"no catch-up");
            Console.WriteLine($"PASS {hz} Hz, 1s from rest={degrees:F3} deg, steady=60 deg/s, hitch<=2 deg");
        }
        var other=new RoomTurnPolicy();
        Near(Smooth(ref other,-1,Dt,45,0),-.5f,"custom speed, no ease");
        Near(Smooth(ref other,1,.01f,100,.1f),.05f,"custom ease");
        var uneven=new RoomTurnPolicy();
        double total=0;
        // 25 * (8 + 13 + 19) ms. The ramp ends inside a frame when ease is 75 ms.
        for(int i=0;i<25;i++){
            total+=Smooth(ref uneven,-1,.008f,60,.075f);
            total+=Smooth(ref uneven,-1,.013f,60,.075f);
            total+=Smooth(ref uneven,-1,.019f,60,.075f);
        }
        Near((float)total,-57.75f,"uneven frame integration");
        Console.WriteLine($"PASS uneven 8/13/19 ms, 75 ms ramp, 1s left={total:F3} deg");
    }
    static void Analog(){
        var turn=new RoomTurnPolicy();
        float first=Smooth(ref turn,1),last=first;
        Check(first>0 && first<60*Dt*.1f,"gentle start");
        for(int i=1;i<10;i++){
            float delta=Smooth(ref turn,1);
            Check(delta>=last && delta<=60*Dt,"monotone ramp");
            last=delta;
        }
        Near(Smooth(ref turn,.5f)/Dt,18.75f,"immediate reduction");
        Near(Smooth(ref turn,.2f)/Dt,4.8f,"fine control");
        Near(Smooth(ref turn,0),0,"release");
        Near(Smooth(ref turn,1),first,"restart");
        Near(Smooth(ref turn,-1),-first,"reverse");
        for(int i=0;i<20;i++)Smooth(ref turn,-1);
        Near(Smooth(ref turn,0),0,"release at full speed");
        Near(Smooth(ref turn,0),0,"no drift");
        Console.WriteLine("PASS analog response, acceleration, immediate stop and reversal");
    }
    static void MovementRecovery()
    {
        var movement = new StickReleaseGate();
        var turn = new RoomTurnPolicy();
        Check(movement.Accept(true, 0, 1), "ordinary walking");
        movement.Cancel(); // focus loss, reset or pause
        Check(!movement.Accept(true, 0, 1), "held on focus regain");
        Check(!movement.Accept(false, 0, 0), "missing input");
        Check(!movement.Accept(true, 1, 0), "missing sample rearmed walking");
        Near(Snap(ref turn, 1), 30, "left stick does not block right turn");
        Check(!movement.Accept(true, 0, 0) && movement.Accept(true, 0, -1), "walk after recenter");
        Check(!movement.Accept(false, 0, -1) && !movement.Accept(true, 0, -1), "grip or tracking loss");
        Check(!movement.Accept(true, float.NaN, 0) && !movement.Accept(true, 0, 1), "invalid axes");
        movement.Accept(true, 0, 0);
        turn.Cancel();
        Check(movement.Accept(true, 1, 0), "right grip does not block left movement");
        Console.WriteLine("PASS independent re-centering after focus loss, reset, invalid axes and grip");
    }

    static void Interruptions(){
        var turn=new RoomTurnPolicy();
        float first=Smooth(ref turn,1);
        for(int i=0;i<20;i++)Smooth(ref turn,1);
        // Focus loss, tracking loss, reset and grip trim share this cancellation.
        turn.Cancel();
        Near(Smooth(ref turn,1),0,"still held after interruption");
        Near(turn.Step(0,-1,Dt,RoomTurnMode.Smooth,60,.08f,30,true,out float lift),0,"blocked yaw");
        Near(lift,0,"blocked lift");
        turn.Cancel();
        Near(Smooth(ref turn,float.NaN),0,"missing axis");
        Near(Smooth(ref turn,-1),0,"invalid sample cannot rearm");
        Near(Smooth(ref turn,0),0,"recenter");
        Near(Smooth(ref turn,1),first,"fresh ramp");
        foreach(float dt in new[]{0f,-1f,float.NaN,float.PositiveInfinity}){
            Near(Smooth(ref turn,1,dt),0,"invalid time");
            Smooth(ref turn,0);
            Near(Smooth(ref turn,1),first,"fresh ramp after invalid time");
        }
        Console.WriteLine("PASS cancellation, neutral interlock and invalid samples");
    }
    static void VerticalAndSnap(){
        var turn=new RoomTurnPolicy();
        foreach(var mode in new[]{RoomTurnMode.Smooth,RoomTurnMode.Snap}){
            foreach(float y in new[]{-.9f,.9f}){
                Near(turn.Step(.26f,y,Dt,mode,60,.08f,30,true,out float lift),0,"no yaw while lifting");
                Near(lift,.65f*y,"unchanged lift");
                Near(turn.Step(.26f,y,Dt,mode,60,.08f,30,false,out lift),0,"vertical drift");
                Near(lift,0,"lift disabled");
            }
        }
        Near(turn.Step(.4f,.9f,Dt,RoomTurnMode.Smooth,60,.08f,30,true,out _),0,"vertical dominant");
        Near(Snap(ref turn,.70f),0,"below trigger");
        Near(Snap(ref turn,.71f),30,"snap right");
        Near(Snap(ref turn,1),0,"held snap");
        Near(Snap(ref turn,.28f),0,"hysteresis");
        Near(Snap(ref turn,-1),0,"no snap until rearmed");
        Near(Snap(ref turn,.27f),0,"rearm");
        Near(Snap(ref turn,-1),-30,"snap left");
        turn.Cancel();
        Near(Snap(ref turn,1),0,"no snap on reconnect");
        Snap(ref turn,0);
        Near(Snap(ref turn,1,45),45,"custom snap");
        Console.WriteLine("PASS vertical separation, snap thresholds, hold and rearm");
    }
    static void Tunneling()
    {
        foreach (int hz in new[] {30, 60, 72, 90, 120})
        {
            float dt = 1f / hz;
            int frame = 0;
            var policy = new TunnelingPolicy();
            float previous = 0;
            foreach (var level in new[] {TunnelingLevel.Low, TunnelingLevel.High})
            {
                Near(policy.Sample(frame++, dt, level), 0, "stationary headset");
                policy.Turn(frame, RoomTurnMode.Snap, 30f);
                Near(policy.Sample(frame++, dt, level), 0, "snap alone");
                // A zero displacement at a room boundary must not activate it.
                policy.Translation(frame, 0, dt);
                Near(policy.Sample(frame++, dt, level), 0, "blocked translation");
                int enter = (int)Math.Ceiling(.15 * hz);
                for (int i = 0; i < enter; ++i)
                {
                    float distance = .55f * dt;
                    policy.Translation(frame, distance * distance, dt);
                    float fade = policy.Sample(frame, dt, level);
                    Check(fade >= previous && fade <= 1, "monotone entry");
                    Near(policy.Sample(frame++, dt, level), fade, "both eyes share one step");
                    previous = fade;
                }
                Near(previous, 1, "150ms fade in");
                policy.Turn(frame, RoomTurnMode.Smooth, -60 * dt);
                Near(policy.Sample(frame++, dt, level), 1, "walk to smooth turn");
                for (int i = 0; i < Math.Ceiling(.30 * hz); ++i)
                {
                    float fade = policy.Sample(frame++, dt, level);
                    Check(fade <= previous && fade >= 0, "monotone exit");
                    previous = fade;
                }
                Near(previous, 0, "300ms fade out");
            }
        }

        var v = new TunnelingPolicy();
        v.Turn(1, RoomTurnMode.Smooth, .2f);
        float start = v.Sample(1, Dt, TunnelingLevel.Low);
        Check(start > 0 && start < 1, "smooth yaw ramps up");
        float release = v.Sample(2, Dt, TunnelingLevel.Low);
        Check(release > 0 && release < start, "short push releases immediately");
        v.Translation(3, .001f, Dt);
        Check(v.Sample(3, Dt, TunnelingLevel.Low) > release, "resume during release");
        Near(v.Sample(4, Dt, TunnelingLevel.Off), 0, "off clears envelope");
        v.Translation(5, 1, Dt);
        Near(v.Sample(6, Dt, TunnelingLevel.Low), 0, "skipped render ignores old motion");
        v.Turn(7, RoomTurnMode.Smooth, 2);
        Near(v.Sample(7, 3f, TunnelingLevel.Low), 7f/27, "hitch cap");
        v = default;
        Near(v.Sample(8, Dt, TunnelingLevel.High), 0, "reset after focus loss");
        Console.WriteLine("PASS tunneling: Off/Low/High, stereo timing at 30/60/72/90/120 Hz, snap, boundary, pause and restart");
    }

    static void Allocations(){
        var turn=new RoomTurnPolicy();
        for(int i=0;i<20;i++)Smooth(ref turn,1);
        const int steps=100000;
        long start=GC.GetAllocatedBytesForCurrentThread();
        double total=0;
        for(int i=0;i<steps;i++)total+=Smooth(ref turn,1);
        long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        Check(Math.Abs(total-steps*60.0/90)<.01,"steady long run");
        Check(bytes==0,"turn step allocated");
        Console.WriteLine($"PASS {steps} warmed-up smooth steps, managed bytes={bytes}");
    }
    static void Main(){
        DefaultSnap();
        Timing();
        Analog();
        MovementRecovery();
        Interruptions();
        VerticalAndSnap();
        Tunneling();
        Allocations();
    }
}
