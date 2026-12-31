#if UNITY_EDITOR_WIN
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.XR.Hands;
using UnityEngine.XR.Management;

namespace RoomXR
{
    // One dynamic XR Hands update per game frame. Never act on the Input
    // System's last aim pose alone: it can survive tracking loss.
    internal sealed class HandGestureInput : System.IDisposable
    {
        XRHandSubsystem provider;
        int updatedFrame = -1;
        readonly PicoAim leftAim = new PicoAim(CommonUsages.LeftHand);
        readonly PicoAim rightAim = new PicoAim(CommonUsages.RightHand);

        public bool Running => provider != null && provider.running;

        void Updated(XRHandSubsystem sender, XRHandSubsystem.UpdateSuccessFlags success,
            XRHandSubsystem.UpdateType type)
        {
            if (type == XRHandSubsystem.UpdateType.Dynamic)
                updatedFrame = Time.frameCount;
        }

        public void Dispose()
        {
            if (provider != null) provider.updatedHands -= Updated;
            provider = null;
            updatedFrame = -1;
            leftAim.Reset();
            rightAim.Reset();
        }

        public void Read(Transform space, out GestureHand left, out GestureHand right)
        {
            left = right = default;
            if (!Running)
            {
                Dispose();
                var loader = XRGeneralSettings.Instance?.Manager?.activeLoader;
                provider = loader ? loader.GetLoadedSubsystem<XRHandSubsystem>() : null;
                if (provider != null) provider.updatedHands += Updated;
                return;
            }
            if (updatedFrame != Time.frameCount) return;

            left = GestureHand.FromJoints(provider.leftHand, space);
            right = GestureHand.FromJoints(provider.rightHand, space);
            leftAim.Apply(space, ref left);
            rightAim.Apply(space, ref right);
        }

        // Optional PICO controls are looked up by layout. XR Hands joints
        // remain usable on machines without the Live Preview package.
        sealed class PicoAim
        {
            readonly UnityEngine.InputSystem.Utilities.InternedString side;
            TrackedDevice device;
            IntegerControl flags;
            ButtonControl pressed;
            public PicoAim(UnityEngine.InputSystem.Utilities.InternedString side) => this.side = side;
            public void Reset() { device = null; flags = null; pressed = null; }

            public void Apply(Transform space, ref GestureHand hand)
            {
                if (!hand.Sample.Tracked) return;
                if (device == null || !device.added)
                {
                    Reset();
                    foreach (var candidate in InputSystem.devices)
                    {
                        if (candidate is not TrackedDevice tracked || candidate.layout != "PicoAimHand" ||
                            candidate.usages.Count == 0 || candidate.usages[0] != side) continue;
                        device = tracked;
                        flags = device.TryGetChildControl<IntegerControl>("aimFlags");
                        pressed = device.TryGetChildControl<ButtonControl>("indexPressed");
                        break;
                    }
                }
                const int computed = 1, rayValid = 2, indexPinching = 4;
                if (flags == null || !device.isTracked.isPressed ||
                    Time.realtimeSinceStartupAsDouble - device.lastUpdateTime > .1) return;
                int aim = flags.ReadValue();
                if ((aim & computed) == 0) return;
                if ((aim & indexPinching) != 0 || pressed?.isPressed == true)
                    hand.Sample = new FingerSample(hand.Sample.Index, hand.Sample.Middle, true);
                if ((aim & rayValid) == 0) return;
                var p = device.devicePosition.ReadValue();
                var q = device.deviceRotation.ReadValue();
                float norm = Quaternion.Dot(q, q);
                if (!(p.sqrMagnitude < 1e6f && norm > .5f && norm < 1.5f)) return;
                hand.Aim = new Ray(space.TransformPoint(p), space.TransformDirection(q.normalized * Vector3.forward));
            }
        }
    }

    internal struct GestureHand
    {
        public FingerSample Sample;
        // Borrowed from XR Hands for this frame only.
        public XRHand Joints;
        public Transform Space;
        public Vector3 Wrist, Index;
        public Ray Aim;

        static bool Joint(XRHand hand, XRHandJointID id, out Vector3 p)
        {
            bool valid = hand.GetJoint(id).TryGetPose(out var pose);
            p = pose.position;
            return valid && p.sqrMagnitude < 1e6f;
        }

        public static GestureHand FromJoints(XRHand hand, Transform space)
        {
            if (!hand.isTracked ||
                !Joint(hand, XRHandJointID.Wrist, out var wrist) ||
                !Joint(hand, XRHandJointID.IndexProximal, out var knuckle) ||
                !Joint(hand, XRHandJointID.ThumbTip, out var thumb) ||
                !Joint(hand, XRHandJointID.IndexTip, out var index) ||
                !Joint(hand, XRHandJointID.MiddleTip, out var middle)) return default;
            // Wrist to knuckle is stable while the fingertip curls into a pinch.
            var axis = knuckle - wrist;
            if (!(axis.sqrMagnitude > .001f && axis.sqrMagnitude < .09f)) return default;
            var origin = space.TransformPoint(knuckle);
            return new GestureHand {
                Sample = new FingerSample(Vector3.Distance(thumb, index), Vector3.Distance(thumb, middle)),
                Joints = hand, Space = space,
                Wrist = space.TransformPoint(wrist), Index = space.TransformPoint(index),
                Aim = new Ray(origin, space.TransformDirection(axis))
            };
        }
    }
}
#endif
