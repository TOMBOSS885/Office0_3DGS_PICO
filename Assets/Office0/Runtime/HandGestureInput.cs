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
        TrackedDevice aimDevice;
        IntegerControl flags;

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
            aimDevice = null;
            flags = null;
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
            if (right.Sample.Tracked && TryAim(space, out var ray))
                right.Aim = ray;
        }

        // PicoAimHand is registered by the optional Live Preview package.
        // Query its controls without making a clean checkout depend on that package.
        bool TryAim(Transform space, out Ray ray)
        {
            ray = default;
            if (aimDevice == null || !aimDevice.added)
            {
                aimDevice = null;
                flags = null;
                foreach (var device in InputSystem.devices)
                {
                    if (device is not TrackedDevice tracked || device.layout != "PicoAimHand" ||
                        device.usages.Count == 0 || device.usages[0] != CommonUsages.RightHand) continue;
                    aimDevice = tracked;
                    flags = tracked.TryGetChildControl<IntegerControl>("aimFlags");
                    break;
                }
            }
            const int computedAndValid = 1 | 2; // PICO HandAimStatus.AimComputed | AimRayValid
            if (flags == null || !aimDevice.isTracked.isPressed ||
                (flags.ReadValue() & computedAndValid) != computedAndValid) return false;
            var p = aimDevice.devicePosition.ReadValue();
            var q = aimDevice.deviceRotation.ReadValue();
            float norm = Quaternion.Dot(q, q);
            if (!(p.sqrMagnitude < 1e6f && norm > .5f && norm < 1.5f)) return false;
            ray = new Ray(space.TransformPoint(p), space.TransformDirection(q.normalized * Vector3.forward));
            return true;
        }
    }

    internal struct GestureHand
    {
        public FingerSample Sample;
        public Vector3 Wrist, Knuckle, Thumb, Index, Middle;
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
                Wrist = space.TransformPoint(wrist), Knuckle = origin,
                Thumb = space.TransformPoint(thumb), Index = space.TransformPoint(index),
                Middle = space.TransformPoint(middle),
                Aim = new Ray(origin, space.TransformDirection(axis))
            };
        }
    }
}
#endif
