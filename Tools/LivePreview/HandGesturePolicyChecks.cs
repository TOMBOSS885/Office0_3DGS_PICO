using System;
using RoomXR;
using A = RoomXR.GestureAction;

static class HandGesturePolicyChecks
{
    static readonly FingerSample Open = new FingerSample(.07f,.06f);
    static readonly FingerSample Index = new FingerSample(.018f,.06f);
    static readonly FingerSample Middle = new FingerSample(.06f,.018f);
    static readonly FingerSample Fist = new FingerSample(.017f,.018f);
    static HandGesturePolicy state;
    static float dt;
    static int checks;
    static void Check(bool ok,string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        checks++;
    }

    static A Tick(FingerSample left,FingerSample right,bool controller=false,bool gaze=true,bool eyes=true) =>
        state.Step(controller,left,right,dt,gaze,eyes,.60f);

    static void Quiet(FingerSample l,FingerSample r,float seconds,string label,
        bool controller=false,bool gaze=true,bool eyes=true)
    {
        int count = (int)Math.Ceiling(seconds/dt);
        for (int i=0;i<count;i++)
            if (Tick(l,r,controller,gaze,eyes)!=A.None) throw new InvalidOperationException(label);
        checks++;
    }

    static void Arm()
    {
        state = default;
        Quiet(Open,Open,.55f,"open");
        Check(state.Active,"switch to hands");
    }

    static void Selection()
    {
        Arm();
        Quiet(Open,Index,.18f,"pending ray");
        Check(Tick(Open,new FingerSample(.031f,.06f))==A.None && state.RightHeld,"pinch hysteresis");
        Check(Tick(Open,Open)==A.Ray,"ray on release");
        Quiet(Open,Open,.15f,"one shot");
        Quiet(Index,Open,.25f,"pending gaze");
        Check(Tick(Open,Open)==A.Gaze,"gaze on release");
        Quiet(Open,Open,.15f,"neutral");
        Quiet(Index,Open,.12f,"gaze before dropout");
        Check(Tick(Index,Open,false,false,false)==A.None,"USB invalid");
        Check(Tick(Open,Open)==A.None,"no stale gaze after recovery");
        Quiet(Open,Open,.15f,"neutral");
        Quiet(Index,Open,.2f,"head mode",eyes:false);
        Check(Tick(Open,Open,eyes:false)==A.Gaze,"explicit head pointer");
        Quiet(Open,Open,.15f,"neutral");
        Quiet(Open,Index,.12f,"first half of clear");
        int clears=0;
        for(int i=0;i<1f/dt;i++)
        {
            A a=Tick(Index,Index);
            if(a==A.Clear)clears++;
            else if(a!=A.None)throw new InvalidOperationException("clear leaked selection");
        }
        Check(clears==1,"one clear");
        Quiet(Open,Index,.15f,"staggered release");
        Quiet(Open,Open,.15f,"no selection after clear");
        Quiet(Index,Open,.1f,"start without gaze",gaze:false);
        Quiet(Index,Index,.14f,"short chord");
        Quiet(Open,Open,.12f,"cancel short chord");
        Quiet(Fist,Fist,.8f,"no action from fist");
        Quiet(Open,Open,.25f,"release ambiguous");
        Quiet(Open,new FingerSample(.033f,.021f,true),.13f,"native pinch near middle finger");
        Check(Tick(Open,Open)==A.Ray,"native index signal");
        Quiet(Open,Open,.14f,"neutral");
        Quiet(Open,new FingerSample(.024f,.035f),.1f,"near pinch");
        Quiet(Open,new FingerSample(.021f,.020f),.1f,"middle curled during index pinch");
        Check(Tick(Open,Open)==A.Ray,"index keeps ownership");
    }

    static void Switching()
    {
        state=default;
        Quiet(Open,Index,.75f,"controller wins",controller:true);
        Check(!state.Active,"controller mode");
        Quiet(Open,Open,.23f,"brief controller dropout");
        Check(!state.Active,"grace period");
        Quiet(Open,Index,.55f,"reconnect already pinching");
        Quiet(Open,Open,.2f,"release to arm");
        Quiet(Open,Index,.14f,"partial click");
        Quiet(Open,Open,.1f,"controller interrupts click",controller:true);
        Quiet(Index,Open,.8f,"held at switch");
        Quiet(Open,Open,.2f,"release held at switch");
        Quiet(Open,Index,.12f,"pending before tracking loss");
        Quiet(Open,default,.1f,"missing right");
        Quiet(Open,Index,.5f,"restored clenched");
        Quiet(Open,Open,.2f,"no click after tracking loss");
        Quiet(Open,Index,.12f,"pending before hitch");
        Check(state.Step(false,Open,Open,.25f,true,true,.6f)==A.None && !state.Active,"hitch");
        Check(!new FingerSample(float.NaN,0).Tracked && !new FingerSample(.02f,float.PositiveInfinity).Tracked,"bad joints");
    }

    static void Walking()
    {
        Arm();
        Quiet(Open,Middle,.5f,"short middle pinch");
        for(int i=0;i<.25f/dt;i++) Tick(Open,Middle);
        Check(Tick(Open,Middle)==A.Forward,"forward");
        Check(Tick(Open,Open)==A.None,"release stops");
        Quiet(Open,Open,.2f,"idle");
        for(int i=0;i<.75f/dt;i++) Tick(Middle,Open);
        Check(Tick(Middle,Open)==A.Back,"back");
        Check(Tick(Middle,Open,true)==A.None && !state.Active,"return to controller");
        Quiet(Middle,Open,1.1f,"held on reconnection cannot start motion");
        Arm();
        Quiet(Middle,Middle,1.1f,"two middle fingers");
        Quiet(Open,Open,.2f,"reset");
        Quiet(Open,Index,.9f,"long index cannot walk");
        Check(Tick(Open,default)==A.None,"lost tracking cancels");
    }

    static void Main()
    {
        foreach(int hz in new[]{30,60,72,90,120})
        {
            dt = 1f/hz;
            Selection();
            Switching();
            Walking();
        }
        Console.WriteLine($"HAND_GESTURE_POLICY PASS checks={checks} rates=30/60/72/90/120");
    }
}
