using System;
using UnityEngine;

namespace RoomXR
{
    public enum PointSource { LeftRay, RightRay, Eyes, HeadForward, RightHandRay }

    // A snapshot taken only on confirmation. ModelPosition is in native
    // PLY units, before axis conversion and the calibrated scene transform.
    public readonly struct ScenePoint
    {
        public readonly Vector3 WorldPosition, ModelPosition;
        public readonly PointSource Source;
        // A pinch can confirm the same gaze target as a B/Y press.
        public readonly bool ByGesture;
        public readonly string Model;
        // Empty and zero for the static control. Never infer a live ID from a PLY slot.
        public readonly string MapId;
        public readonly int MapFrame;
        public readonly long UnixMilliseconds;
        public ScenePoint(Vector3 world,Vector3 model,PointSource source,string name,string mapId="",int mapFrame=0,bool byGesture=false){
            ByGesture=byGesture;
            MapId=mapId;MapFrame=mapFrame;
            WorldPosition=world;ModelPosition=model;Source=source;Model=name;
            UnixMilliseconds=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    // Main-thread callbacks. A future transport should enqueue and return.
    public interface IScenePointSink
    {
        void OnPointSelected(ScenePoint point);
    }

    // Optional adapter for a permissioned eye tracker. Return false for
    // stale, untracked or uncalibrated samples. +Z is camera forward.
    public interface IPreviewEyeSource
    {
        bool TryGetEyeDirection(out Vector3 cameraLocalDirection);
    }
}
