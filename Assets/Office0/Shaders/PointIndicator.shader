Shader "Office0/Point Indicator"
{
    Properties
    {
        _Tint ("Color", Color) = (1,1,1,1)
        _Shape ("Line, ring, selection", Float) = 0
        _Solid ("Hit", Float) = 1
    }
    SubShader
    {
        Tags { "Queue"="Transparent+100" "RenderType"="Transparent" "DisableBatching"="True" }
        Pass
        {
            Cull Off ZWrite Off ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            struct Input {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output {
                float4 vertex : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            float4 _Tint;
            float _Shape, _Solid;
            Output vert(Input v){
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex=UnityObjectToClipPos(v.vertex);
                o.uv=v.uv*2.-1.;
                return o;
            }
            half4 frag(Output i) : SV_Target {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float r=length(i.uv);
                float dist=abs(i.uv.y);
                if(_Shape>.5){
                    dist=abs(r-.72)*5.5;
                    if(_Solid>.5)dist=min(dist,r*4.8);
                    if(_Shape>1.5)dist=min(dist,abs(r-.40)*9.);
                }
                float aa=min(.5,max(.05,fwidth(dist)*.6));
                float inside=1.-smoothstep(.59-aa,.59+aa,dist);
                float alpha=1.-smoothstep(1.-aa,1.+aa,dist);
                // Selected points keep a green outer ring. The inner ring
                // retains the color of the input that actually confirmed.
                float3 color=(_Shape>1.5 && r>.54)?float3(.42,1.,.26):_Tint.rgb;
                return half4(lerp(float3(.018,.035,.055),color,inside),_Tint.a*alpha);
            }
            ENDCG
        }
    }
}
