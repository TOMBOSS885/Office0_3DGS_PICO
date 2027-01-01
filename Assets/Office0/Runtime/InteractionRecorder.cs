#if UNITY_EDITOR_WIN
using System;
using System.IO;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace RoomXR
{
    internal sealed class InteractionRecorder : IDisposable
    {
        const string Schema = "roomxr.interaction.v1";
        readonly string trial = Guid.NewGuid().ToString("N");
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly InteractionWriter writer;
        readonly int hz;
        readonly bool simulated;
        int sequence, lastButtons = -1;
        double next;
        bool active, disposed;
        int observations;
        GestureAction lastGesture;
        string map;
        int revision;
        GaussianCloud cloud;
        public bool Warning => writer.Error != null || writer.Dropped != 0 || writer.Failed != 0 ||
                               (disposed && observations == 0);
        public string Status
        {
            get
            {
                string state = disposed ? (observations == 0 ? "已结束，无观测" : "已结束") :
                    active ? "记录中" : observations == 0 ? "等待输入" : "记录暂停";
                if (writer.Error != null) state = "文件写入异常 "+writer.Error;
                return $"{state}   本机 {writer.Written} 行   观测 {observations}   丢弃 {writer.Dropped}   UDP 已发 {writer.Sent}   失败 {writer.Failed}";
            }
        }

        public static InteractionRecorder Start(bool pointInteraction)
        {
            if (!InteractionExperiment.Armed) return null;
            InteractionExperiment.Armed = false;
            try
            {
                if (!pointInteraction) throw new InvalidOperationException("请开启 Point Interaction。");
                return new InteractionRecorder(InteractionExperiment.Folder, InteractionExperiment.CreateMirror(), InteractionExperiment.Rate);
            }
            catch (Exception ex) { Debug.LogWarning("实验采集未启动。"+ex.Message); return null; }
        }

        internal InteractionRecorder(string folder, IInteractionMirror mirror, int rate, bool simulated=false)
        {
            this.simulated = simulated;
            hz = rate;
            string path = Path.Combine(folder,trial+".jsonl");
            writer = new InteractionWriter(path, mirror);
            if (!simulated)
            {
                InteractionExperiment.LastFile = path;
                InteractionExperiment.LastResult = "";
            }
            Emit("start", default, true);
            Debug.Log($"LIVE_EXPERIMENT start trial={trial} rate={hz} mirror={mirror!=null} simulated={simulated}");
        }

        void Emit(string kind, InteractionFrame f, bool important)
        {
            f.schema=Schema; f.trial=trial; f.seq=++sequence; f.kind=kind;
            f.simulated=simulated;
            f.timeUs=(long)(clock.Elapsed.TotalMilliseconds*1000);
            f.utcMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); f.frame=Time.frameCount;
            f.dropped=writer.Dropped; f.rateHz=hz;
            string json = JsonUtility.ToJson(f);
            if (kind == "end") writer.Finish(json);
            else writer.Submit(json, important);
        }

        public void Pause()
        {
            if (!active || disposed) return;
            active=false;
            Emit("pause",default,true);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { Emit("end",default,true); }
            finally { writer.Dispose(); }
            if (!simulated) InteractionExperiment.LastResult = Status;
            if (Warning) Debug.LogWarning($"LIVE_EXPERIMENT end {Status}");
            else Debug.Log($"LIVE_EXPERIMENT end {Status}");
        }

        static int Buttons(PreviewHand h) => (h.tracked?1:0) | (h.trigger?2:0) |
            (h.primary?4:0) | (h.look?8:0) | (h.grip?16:0);

        public void Capture(GaussianViewer viewer, Transform head, PreviewHand left, PreviewHand right,
            HandGestureController hands, GestureAction gesture, bool ready, PointerHit gaze,
            PointerHit leftPoint, PointerHit rightPoint, bool attempt, bool clear,
            ScenePoint? selection)
        {
            if (disposed || writer.Error != null) return;
            int buttons = Buttons(left) | (Buttons(right)<<5) | (hands.LeftHeld?1024:0) |
                (hands.RightHeld?2048:0) | (viewer.usesEyeGaze?4096:0) |
                (hands.Left.Sample.Tracked?8192:0) | (hands.Right.Sample.Tracked?16384:0) | (ready?32768:0);
            bool change = !active || lastButtons != buttons || lastGesture != gesture ||
                viewer.LiveFrame != revision || cloud != viewer.cloud || (viewer.IsLive && viewer.LiveId != map);
            double now = clock.Elapsed.TotalSeconds;
            if (!change && !attempt && !clear && now < next) return;
            if (cloud != viewer.cloud || (viewer.IsLive && viewer.LiveId != map))
            {
                cloud = viewer.cloud;
                map = viewer.IsLive ? viewer.LiveId : cloud.name;
            }
            active = true;
            observations++;
            revision = viewer.LiveFrame;
            lastGesture = gesture;
            lastButtons = buttons;
            if (now >= next) next = Math.Max(next+1d/hz, now+.5/hz);
            bool eyes = viewer.usesEyeGaze;
            var hand = hands.Right;
            var f = new InteractionFrame {
                live=viewer.IsLive, map=map, revision=revision, ready=ready,
                inputFrame=viewer.IsLive ? viewer.LiveInputFrame : -1,
                inputUs=viewer.IsLive ? viewer.LiveInputUs : -1,
                head=head.position, orientation=head.rotation, worldToModel=viewer.CloudToWorld.inverse,
                gazeMode=eyes ? (viewer.usbEyes ? "usb" : "xr") :
                    (!viewer.requireTrackedEyes && viewer.allowHeadPointer ? "head" : "none"),
                eyesLocal=eyes ? viewer.MeasuredEyes : default, eyeNs=eyes ? viewer.EyeTimeNs : 0,
                focusWorld=gaze.ray.direction,
                gazeHit=gaze.hit, gazeTarget=gaze.target,
                left=PointerObservation.Read(left,leftPoint),
                right=PointerObservation.Read(right,rightPoint),
                leftHand=GestureObservation.Read(hands.Left,hands.LeftHeld),
                rightHand=GestureObservation.Read(hand,hands.RightHeld),
                handRayOrigin=hand.Aim.origin, handRayDirection=hand.Aim.direction,
                gestureHit=hand.Sample.Tracked && rightPoint.hit,
                handTarget=hand.Sample.Tracked ? rightPoint.target : default,
                gesture=gesture.ToString(), byGesture=gesture is GestureAction.Clear or GestureAction.Gaze or GestureAction.Ray
            };
            if (selection is ScenePoint p)
            {
                f.source=p.Source.ToString(); f.byGesture=p.ByGesture;
                f.selectedWorld=p.WorldPosition; f.selectedModel=p.ModelPosition;
            }
            string kind=clear?"clear":selection.HasValue?"select":attempt?"miss":change?"change":"sample";
            Emit(kind, f, kind!="sample");
        }
    }
}
#endif
