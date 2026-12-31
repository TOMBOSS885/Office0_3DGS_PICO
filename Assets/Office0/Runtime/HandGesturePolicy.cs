#if UNITY_EDITOR_WIN
namespace RoomXR
{
    // All distances are in tracking-space metres, before any scene scaling.
    internal readonly struct FingerSample
    {
        public readonly float Index, Middle;
        public readonly bool Tracked, NativeIndex;
        public FingerSample(float index, float middle, bool nativeIndex = false)
        {
            NativeIndex = nativeIndex;
            Index = index;
            Middle = middle;
            Tracked = index >= 0 && index < .3f && middle >= 0 && middle < .3f;
        }
    }

    internal enum GestureAction { None, Ray, Gaze, Clear, Forward, Back }

    // One owner for both hands. Never mix a controller action and a gesture.
    // Selections commit on release so a two-hand clear can't select first.
    internal struct HandGesturePolicy
    {
        const float Close = .026f, Open = .038f;
        const float SwitchDelay = .30f, NeutralTime = .08f;
        const float ClickTime = .05f, ClearTime = .45f;
        enum Pose { Missing, Waiting, Neutral, Index, Middle, Ambiguous }
        enum Phase { Idle, Ray, Gaze, Both, Forward, Back, Blocked }

        struct Finger
        {
            Pose last;
            float neutral;
            public Pose Update(FingerSample sample, float dt)
            {
                if (!sample.Tracked) { this = default; return Pose.Missing; }
                bool index = sample.NativeIndex || sample.Index <= (last == Pose.Index ? Open : Close);
                bool middle = sample.Middle <= (last == Pose.Middle ? Open : Close);
                if (last == Pose.Missing || last == Pose.Waiting)
                {
                    neutral = !index && sample.Index > Open && sample.Middle > Open ? neutral + dt : 0;
                    return last = neutral >= NeutralTime ? Pose.Neutral : Pose.Waiting;
                }
                // The middle finger often approaches the thumb during index
                // release. Keep a recognised pinch until it opens.
                if (index && (sample.NativeIndex || last == Pose.Index || sample.Index + .005f < sample.Middle))
                    middle = false;
                if (index && middle) { neutral = 0; return last = Pose.Ambiguous; }
                if (last == Pose.Ambiguous) return last = Pose.Waiting;
                return last = index ? Pose.Index : middle ? Pose.Middle : Pose.Neutral;
            }
        }

        Finger left, right;
        float noController, elapsed;
        Phase phase;
        bool gazeWasEyes, gazeValid;
        public bool Active { get; private set; }
        public bool RightHeld => phase == Phase.Ray || phase == Phase.Both;
        public bool LeftHeld => phase == Phase.Gaze || phase == Phase.Both;

        public GestureAction Step(bool controller, FingerSample l, FingerSample r, float dt,
            bool canGaze, bool eyes, float walkHold)
        {
            if (controller || !(dt > 0 && dt <= .15f))
            {
                this = default;
                return GestureAction.None;
            }
            if (noController < SwitchDelay)
            {
                noController += dt;
                return GestureAction.None;
            }
            var a = left.Update(l, dt);
            var b = right.Update(r, dt);
            Active = l.Tracked || r.Tracked;
            bool both = a == Pose.Index && b == Pose.Index;
            if (phase == Phase.Blocked)
            {
                if (a <= Pose.Neutral && b <= Pose.Neutral) phase = Phase.Idle;
                return GestureAction.None;
            }
            if (phase == Phase.Idle)
            {
                elapsed = 0;
                gazeWasEyes = eyes;
                gazeValid = canGaze;
                if (both) phase = Phase.Both;
                else if (a > Pose.Neutral && b > Pose.Neutral) phase = Phase.Blocked;
                else if (a == Pose.Ambiguous || b == Pose.Ambiguous) phase = Phase.Blocked;
                else if (b == Pose.Index) phase = Phase.Ray;
                else if (a == Pose.Index) phase = Phase.Gaze;
                else if (b == Pose.Middle) phase = Phase.Forward;
                else if (a == Pose.Middle) phase = Phase.Back;
                return GestureAction.None;
            }
            if (both && (phase == Phase.Ray || phase == Phase.Gaze))
            {
                phase = Phase.Both;
                elapsed = 0;
            }
            elapsed += dt;
            switch (phase)
            {
                case Phase.Both:
                    if (!both) break;
                    if (elapsed < ClearTime) return GestureAction.None;
                    phase = Phase.Blocked;
                    return GestureAction.Clear;
                case Phase.Ray:
                case Phase.Gaze:
                    bool gaze = phase == Phase.Gaze;
                    if ((gaze ? b : a) > Pose.Neutral) break;
                    if (gaze && (!canGaze || eyes != gazeWasEyes)) gazeValid = false;
                    var finger = gaze ? a : b;
                    if (finger == Pose.Index) return GestureAction.None;
                    if (finger != Pose.Neutral || elapsed < ClickTime || (gaze && !gazeValid)) break;
                    phase = Phase.Blocked;
                    return gaze ? GestureAction.Gaze : GestureAction.Ray;
                case Phase.Forward:
                case Phase.Back:
                    bool forward = phase == Phase.Forward;
                    if ((forward ? b : a) != Pose.Middle || (forward ? a : b) > Pose.Neutral) break;
                    if (elapsed < walkHold) return GestureAction.None;
                    return forward ? GestureAction.Forward : GestureAction.Back;
            }
            phase = Phase.Blocked;
            return GestureAction.None;
        }
    }
}
#endif
