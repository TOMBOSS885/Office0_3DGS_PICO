using System;
using UnityEngine;

namespace RoomXR
{
    // All coordinates, quaternions and SH stay in the source coordinate frame.
    // The scene transform and axis conversion are applied by the renderer.
    [PreferBinarySerialization]
    public sealed class GaussianCloud : ScriptableObject
    {
        [SerializeField, HideInInspector] Vector4[] centers;
        [SerializeField, HideInInspector] byte[] packed;
        [SerializeField] Bounds bounds;
        [SerializeField] int degree;
        [SerializeField] int words;
        public int Count => centers?.Length ?? streamedCount;
        [NonSerialized] int streamedCount;
#if UNITY_EDITOR_WIN
        // The live renderer owns the NativeArrays and buffers, never the serialized PLY asset.
        internal void DescribeStream(int count,Bounds box){
            streamedCount=count;bounds=box;degree=2;words=18;
        }
#endif
        public Bounds Bounds => bounds;
        public int Degree => degree;
        public int Words => words;
        public Vector4[] Centers => centers;
        public byte[] Packed => packed;
        internal void Init(Vector4[] xyz, byte[] values, int shDegree, int stride, Bounds box)
        {
            centers=xyz; packed=values; degree=shDegree; words=stride; bounds=box;
        }
    }
}
