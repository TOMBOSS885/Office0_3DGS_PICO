#if UNITY_EDITOR_WIN
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using UnityEditor;
using UnityEngine;

namespace RoomXR
{
    // The operator arms one trial for the next preview. Settings never touch scenes.
    public static class InteractionExperiment
    {
        const string Key = "RoomXR.Experiment.";
        public static bool Armed { get => SessionState.GetBool(Key+"armed",false); set => SessionState.SetBool(Key+"armed",value); }
        public static bool Mirror { get => SessionState.GetBool(Key+"udp",false); set => SessionState.SetBool(Key+"udp",value); }
        public static string Address { get => SessionState.GetString(Key+"address","127.0.0.1"); set => SessionState.SetString(Key+"address",value); }
        public static int Port { get => SessionState.GetInt(Key+"port",47654); set => SessionState.SetInt(Key+"port",value); }
        public static int Rate { get => SessionState.GetInt(Key+"rate",30); set => SessionState.SetInt(Key+"rate",Mathf.Clamp(value,1,90)); }
        public static string Folder => Path.Combine(Directory.GetParent(Application.dataPath).FullName,"Recordings","Interaction");
        public static string LastFile {
            get => SessionState.GetString(Key+"lastFile","");
            internal set => SessionState.SetString(Key+"lastFile",value);
        }
        public static string LastResult {
            get => SessionState.GetString(Key+"lastResult","");
            internal set => SessionState.SetString(Key+"lastResult",value);
        }
        public static bool ValidAddress => IPAddress.TryParse(Address,out var ip) && ip.AddressFamily==AddressFamily.InterNetwork &&
            ip.GetAddressBytes()[0] is > 0 and < 224 && Port>=1 && Port<=65535;

        internal static IInteractionMirror CreateMirror()
        {
            if (!Mirror) return null;
            if (!ValidAddress) throw new ArgumentException("请核对接收端 IPv4 和端口。");
            return new UdpInteractionMirror(new IPEndPoint(IPAddress.Parse(Address), Port));
        }
    }

    [Serializable]
    internal struct PointerObservation
    {
        public bool tracked, trigger, primary, secondary, grip, hit;
        public float triggerValue;
        public Vector2 stick;
        public Vector3 position, target, rayOrigin, rayDirection;
        public Quaternion rotation;
        public static PointerObservation Read(PreviewHand input, PointerHit point) =>
            !input.tracked ? default : new PointerObservation {
                tracked=true, trigger=input.trigger, triggerValue=input.triggerValue,
                primary=input.primary, secondary=input.look, grip=input.grip, stick=input.stick,
                position=input.pose.position, rotation=input.pose.rotation, hit=point.hit,
                rayOrigin=point.ray.origin, rayDirection=point.ray.direction, target=point.target
            };
    }

    internal readonly struct PointerHit
    {
        public readonly Ray ray;
        public readonly bool hit;
        public readonly Vector3 target;
        public PointerHit(Ray ray, bool hit, Vector3 point)
        {
            this.ray=ray;
            this.hit=hit;
            target=hit?point:default;
        }
    }

    [Serializable]
    internal struct GestureObservation
    {
        public bool tracked, nativeIndex, held;
        public float indexM, middleM;
        public Vector3 wrist, index;
        public static GestureObservation Read(in GestureHand hand, bool held) =>
            !hand.Sample.Tracked ? default : new GestureObservation {
                tracked=true, nativeIndex=hand.Sample.NativeIndex, held=held,
                indexM=hand.Sample.Index, middleM=hand.Sample.Middle, wrist=hand.Wrist, index=hand.Index
            };
    }

    [Serializable]
    internal struct InteractionFrame
    {
        public string schema, trial, kind, map, gesture, source, gazeMode;
        public int seq, frame, revision, dropped, rateHz;
        public long timeUs, utcMs, inputFrame, inputUs, eyeNs;
        public bool live, ready, gazeHit, gestureHit, byGesture, simulated;
        public Vector3 head, eyesLocal, focusWorld, gazeTarget, handRayOrigin, handRayDirection, handTarget;
        public Vector3 selectedWorld, selectedModel;
        public Matrix4x4 worldToModel;
        public Quaternion orientation;
        public PointerObservation left, right;
        public GestureObservation leftHand, rightHand;
    }

}
#endif
