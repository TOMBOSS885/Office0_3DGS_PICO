using System;

namespace RoomXR
{
    public enum TunnelingLevel { Off = 0, Low = 1, High = 2 }

    // Only software locomotion reports motion. The camera pose can change
    // because of tracking, a spawn or a new map without moving the player.
    internal struct TunnelingPolicy
    {
        internal const float FadeIn = .15f, FadeOut = .30f;
        int motionFrame, sampledFrame;
        bool moving, sampled;
        float amount;

        public void Translation(int frame, float distanceSquared, float seconds)
        {
            // Ignore sub-centimetre/second noise when pushing against a boundary.
            float minimum = .01f * seconds;
            if (seconds > 0 && distanceSquared > minimum * minimum && distanceSquared < float.PositiveInfinity)
                Mark(frame);
        }

        public void Turn(int frame, RoomTurnMode mode, float yaw)
        {
            if (mode == RoomTurnMode.Smooth && Math.Abs(yaw) > 0)
                Mark(frame);
        }

        void Mark(int frame)
        {
            moving = true;
            motionFrame = frame;
        }

        public float Sample(int frame, float seconds, TunnelingLevel level)
        {
            if ((level != TunnelingLevel.Low && level != TunnelingLevel.High) ||
                !(seconds > 0 && seconds < float.PositiveInfinity))
            {
                this = default;
                return 0;
            }
            // Multiple stereo callbacks must share one envelope per Unity frame.
            if (!sampled || sampledFrame != frame)
            {
                bool active = moving && motionFrame == frame;
                float dt = Math.Min(seconds, .05f);
                amount = active ? Math.Min(1, amount + dt / FadeIn) : Math.Max(0, amount - dt / FadeOut);
                sampledFrame = frame;
                sampled = true;
                moving = false;
            }
            return amount * amount * (3 - 2 * amount);
        }
    }
}
