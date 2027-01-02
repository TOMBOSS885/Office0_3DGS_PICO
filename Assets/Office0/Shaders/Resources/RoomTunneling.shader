Shader "Hidden/RoomXR/Tunneling"
{
    SubShader
    {
        // After the Gaussian scene (3000), before hand skins (3050) and pointers (3100).
        Tags { "Queue"="Transparent+10" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always
            ColorMask RGB
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            float4 _ComfortMask;

            struct Input
            {
                uint vertexID : SV_VertexID;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 slope : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Input v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Varyings, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                // One oversized triangle. Invert the eye-specific projection
                // at view z = -1 so an asymmetric frustum keeps its optical centre.
                float2 ndc = float2(v.vertexID == 1 ? 3 : -1, v.vertexID == 2 ? 3 : -1);
                o.position = float4(ndc, 0.5, 1);
                float4x4 p = UNITY_MATRIX_P;
                o.slope = (ndc + float2(p._m02, p._m12)) / float2(p._m00, p._m11);
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float edge = smoothstep(_ComfortMask.x, _ComfortMask.y, length(i.slope));
                return half4(0, 0, 0, edge * _ComfortMask.z);
            }
            ENDCG
        }
    }
}
