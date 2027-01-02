using System;

namespace RoomXR
{
    public enum RoomTurnMode { Smooth = 0, Snap = 1 }

    // Each stick re-arms independently. A missing input is not a neutral sample.
    internal struct StickReleaseGate
    {
        bool waiting;

        public void Cancel() => waiting = true;

        public bool Accept(bool available, float x, float y)
        {
            if (!available || !(Math.Abs(x) <= 1 && Math.Abs(y) <= 1))
            {
                Cancel();
                return false;
            }
            if (!waiting) return true;
            if (x*x + y*y <= .0001f) waiting = false;
            return false;
        }
    }

    // Both axes have already passed through the navigation stick's radial deadzone.
    internal struct RoomTurnPolicy
    {
        public const RoomTurnMode DefaultMode = RoomTurnMode.Snap;
        public const float DefaultSnapDegrees = 30f;
        public const float DefaultSpeed=60f, DefaultEase=.08f;
        const float MaxStep=1f/30f;
        float drive;
        StickReleaseGate stick;
        bool snapLatched;

        // A missing sample or an occupied stick cannot count as a neutral sample.
        public void Cancel(){
            drive=0;
            stick.Cancel();
            snapLatched=false;
        }

        // Returns signed world yaw in degrees for this frame, plus the lift axis.
        public float Step(float x,float y,float dt,RoomTurnMode mode,float speed,float easeSeconds,
                          float snapDegrees,bool allowVertical,out float vertical){
            vertical=0;
            if (!stick.Accept(dt > 0 && dt < float.PositiveInfinity, x, y))
            {
                drive = 0;
                snapLatched = false;
                return 0;
            }
            float ax=Math.Abs(x),ay=Math.Abs(y);
            // Rolling around the rim through the lift axis is not a second push.
            if(ax<.28f && ay<.28f)snapLatched=false;
            bool lift=ay>.25f && ax<.35f;
            if(lift && allowVertical)vertical=y*.65f;
            if(mode==RoomTurnMode.Snap){
                drive=0;
                if(snapLatched || ax<=.70f || ay>=ax)return 0;
                snapLatched=true;
                return Math.Sign(x)*snapDegrees;
            }
            // Avoid yaw from lateral drift during a vertical push.
            if(ax==0 || lift || ay>ax){
                drive=0;
                return 0;
            }

            dt=Math.Min(dt,MaxStep);
            float sign=Math.Sign(x);
            float target=ax*(.25f+.75f*ax);
            // Limit acceleration only. Reducing the input takes effect immediately,
            // and reversing starts at zero without coasting in the old direction.
            float start=Math.Max(0,Math.Min(target,sign*drive));
            float end=easeSeconds>0 ? Math.Min(target,start+dt/easeSeconds) : target;
            drive=sign*end;
            // Integrate the ramp and any remaining steady part of the same frame.
            float rise=(end-start)*Math.Max(0,easeSeconds);
            return sign*speed*(end*dt-.5f*(end-start)*rise);
        }
    }
}
