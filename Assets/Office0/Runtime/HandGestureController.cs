#if UNITY_EDITOR_WIN
using UnityEngine;

namespace RoomXR
{
    // One instance per streaming session. All actions still go through the
    // room's navigation and its existing Gaussian surface query.
    internal sealed class HandGestureController
    {
        readonly HandGestureInput input = new HandGestureInput();
        HandGesturePolicy policy;
        Ray heldRay;
        bool moving;

        public GestureHand Left { get; private set; }
        public GestureHand Right { get; private set; }
        public bool Active => policy.Active;
        public bool LeftHeld => policy.LeftHeld;
        public bool RightHeld => policy.RightHeld;
        public string Status { get; private set; } = "等待输入";

        public void Reset()
        {
            input.Dispose();
            policy = default;
            Left = Right = default;
            moving = false;
            Status = "等待输入";
        }

        public GestureAction Poll(bool controller, Transform tracking, RoomNavigation nav,
            bool canGaze, bool eyes, float dt)
        {
            GestureHand l = default, r = default;
            if (!controller) input.Read(tracking, out l, out r);
            bool wasLeft = LeftHeld, wasRight = RightHeld;
            var action = Step(controller, l, r, canGaze, eyes,
                nav ? Mathf.Clamp(nav.pinchHoldSeconds,.2f,1f) : .6f, dt);
            if (LeftHeld && !wasLeft) Debug.Log("LIVE_GESTURE action=LeftPinch");
            if (RightHeld && !wasRight) Debug.Log("LIVE_GESTURE action=RightPinch");
            if ((wasLeft || wasRight) && !LeftHeld && !RightHeld && action == GestureAction.None)
                Debug.Log("LIVE_GESTURE action=Cancel");
            bool walk = action == GestureAction.Forward || action == GestureAction.Back;
            if (walk && nav && nav.allowHandMovement)
            {
                nav.WalkByGesture(action == GestureAction.Forward ? 1 : -1, dt);
            }
            else if (walk) action = GestureAction.None;
            if (action != GestureAction.None && (!walk || !moving))
                Debug.Log($"LIVE_GESTURE action={action}");
            moving = walk;
            Status = controller ? "手柄优先" : !input.Running ? "等待 PICO LP Hands" :
                !Active ? "等待双手柄退出跟踪并张开手指" :
                Left.Sample.Tracked && Right.Sample.Tracked ? "双手跟踪" :
                Right.Sample.Tracked ? "右手跟踪" : "左手跟踪";
            return action;
        }

        internal GestureAction Step(bool controller, GestureHand l, GestureHand r, bool canGaze,
            bool eyes, float walkHold, float dt)
        {
            bool held = policy.RightHeld;
            var action = policy.Step(controller, l.Sample, r.Sample, dt, canGaze, eyes, walkHold);
            if (policy.RightHeld && !held) heldRay = r.Aim;
            if (policy.RightHeld || action == GestureAction.Ray) r.Aim = heldRay;
            Left = Active ? l : default;
            Right = Active ? r : default;
            return action;
        }
    }
}
#endif
