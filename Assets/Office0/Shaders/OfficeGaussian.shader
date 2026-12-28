Shader "Office0/Stereo Gaussian"
{
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "DisableBatching"="True" }
        Pass
        {
            Name "SPLATS"
            Blend One OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Off
            CGPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ ROOM_MOBILE ROOM_PREVIEW ROOM_LOD
            #include "UnityCG.cginc"

            StructuredBuffer<float4> _Centers;
            StructuredBuffer<uint> _Data;
            StructuredBuffer<uint> _Order;
            float4x4 _CloudToWorld, _WorldToCloud;
            float _Bands, _Footprint, _Radius;
            uint _Words;
            #if defined(ROOM_LOD) || defined(ROOM_PREVIEW)
            #define ROOM_BLOCKS 1
            uint _OrderCount, _BlockSize;
            struct InVertex { uint vid : SV_VertexID; uint instanceID : SV_InstanceID; };
            #else
            struct InVertex { uint vid : SV_VertexID; UNITY_VERTEX_INPUT_INSTANCE_ID };
            #endif
            struct Pixels {
                float4 vertex : SV_POSITION;
                float2 uv : TEXCOORD0;
                float4 color : TEXCOORD1;
                #if defined(ROOM_LOD)
                nointerpolation float fade : TEXCOORD2;
                #endif
                UNITY_VERTEX_OUTPUT_STEREO
            };
            float2 Pair(uint i) {
                uint h=_Data[i];
                return float2(f16tof32(h & 65535u),f16tof32(h >> 16u));
            }
            float3 Triple(uint start, uint offset) {
                uint k=start+(offset>>1u);
                float2 a=Pair(k),b=Pair(k+1);
                return ((offset & 1u)!=0u) ? float3(a.y,b) : float3(a,b.x);
            }
            float3 SH(uint baseIndex, float3 direction) {
                float3 d=normalize(mul((float3x3)_WorldToCloud,direction));
                float x=d.x,y=d.y,z=d.z;
                float3 col=0.5+0.282094792*Triple(baseIndex,6);
                if(_Bands>=1) col+=0.488602512*(-y*Triple(baseIndex,9)+z*Triple(baseIndex,12)-x*Triple(baseIndex,15));
                if(_Bands>=2) {
                    col+=1.09254843*(x*y*Triple(baseIndex,18)-y*z*Triple(baseIndex,21)-z*x*Triple(baseIndex,27));
                    col+=(0.946174696*z*z-0.315391565)*Triple(baseIndex,24)+0.546274215*(x*x-y*y)*Triple(baseIndex,30);
                }
                if(_Bands>=3){
                    col+=-.59004359*y*(3*x*x-y*y)*Triple(baseIndex,33)
                      +2.89061144*x*y*z*Triple(baseIndex,36)
                      -.4570458*y*(5*z*z-1)*Triple(baseIndex,39)
                      +.37317633*z*(5*z*z-3)*Triple(baseIndex,42)
                      -.4570458*x*(5*z*z-1)*Triple(baseIndex,45)
                      +1.44530572*z*(x*x-y*y)*Triple(baseIndex,48)
                      -.59004359*x*(x*x-3*y*y)*Triple(baseIndex,51);
                }
                return max(col,0.);
            }
            Pixels Vert(InVertex input) {
                Pixels o;
                #if !defined(ROOM_BLOCKS) || defined(UNITY_STEREO_INSTANCING_ENABLED)
                UNITY_SETUP_INSTANCE_ID(input);
                #endif
                UNITY_INITIALIZE_OUTPUT(Pixels,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                #if defined(ROOM_BLOCKS)
                uint block=input.instanceID;
                #if defined(UNITY_STEREO_INSTANCING_ENABLED)
                block>>=1u;
                #endif
                uint slot=block*_BlockSize+(input.vid>>2u);
                if(slot>=_OrderCount){o.vertex=float4(2,2,2,1);return o;}
                uint entry=_Order[slot];
                #if defined(ROOM_LOD)
                uint id=entry&0x3fffffu;
                uint alphaCode=(entry>>22u)&127u;
                float fade=float(entry>>29u)*(1./7.);
                #else
                uint id=entry;
                #endif
                #elif defined(ROOM_MOBILE)
                uint id=_Order[input.vid>>2u];
                #else
                uint id=_Order[input.vid/6u];
                #endif
                uint b=id*_Words;
                float4 center=_Centers[id];
                #if defined(ROOM_LOD)
                if(alphaCode!=0u)center.w=float(alphaCode)*(1./255.);
                o.fade=fade;
                #endif
                center.xyz=mul(_CloudToWorld,float4(center.xyz,1)).xyz;
                float4 p=mul(UNITY_MATRIX_VP,float4(center.xyz,1));
                o.vertex=float4(2,2,2,1);
                if (p.w<max(.015,_ProjectionParams.y) || any(abs(p.xy)>1.5*p.w)) return o;
                // Per-eye perspective Jacobian, including asymmetric frusta and flipped GPU projection.
                float2 halfScreen=0.5*_ScreenParams.xy;
                float2 ndc=p.xy/p.w;
                float scale=Pair(b+_Words-1).x;
                float3 jx=mul(UNITY_MATRIX_VP[0].xyz-ndc.x*UNITY_MATRIX_VP[3].xyz,(float3x3)_CloudToWorld)*(scale*halfScreen.x/p.w);
                float3 jy=mul(UNITY_MATRIX_VP[1].xyz-ndc.y*UNITY_MATRIX_VP[3].xyz,(float3x3)_CloudToWorld)*(scale*halfScreen.y/p.w);
                float2 v0=Pair(b),v1=Pair(b+1),v2=Pair(b+2);
                float3x3 C=float3x3(v0.x,v0.y,v1.x,v0.y,v1.y,v2.x,v1.x,v2.x,v2.y);
                float3 cx=mul(C,jx),cy=mul(C,jy);
                float xx=dot(jx,cx)+.3,xy=dot(jx,cy),yy=dot(jy,cy)+.3;
                float tr=.5*(xx+yy),gap=length(float2(.5*(xx-yy),xy));
                float2 radii=min(float2(310,310),sqrt(max(float2(.3,.3),float2(tr+gap,tr-gap))))*_Footprint;
                float2 axis=abs(xy)<1.e-6 ? (xx>=yy?float2(1,0):float2(0,1)) : normalize(float2(xy,tr+gap-xx));
                #if defined(ROOM_MOBILE)
                // Bound fragment work of near-camera floaters in both eyes.
                radii=min(radii,float2(54.,54.));
                float2 uv=(float2(input.vid&1u,(input.vid>>1u)&1u)*2.-1.)*_Radius;
                #else
                #if defined(ROOM_PREVIEW) || defined(ROOM_LOD)
                float2 uv=float2(input.vid&1u,(input.vid>>1u)&1u)*2.-1.;
                #else
                uint k=input.vid%6u;
                float2 uv=float2(k==1||k==4||k==5?1:-1,k==2||k==3||k==5?1:-1);
                #endif
                #if defined(ROOM_LOD)
                // Identical to the full reference inside the focus cone.
                float cutoff=min(3.2,sqrt(max(0.01,2.*log(max(1.001,255.*center.w)))));
                // In the periphery, widen thin projections slightly before
                // truncation. Preserve their integrated contribution.
                float extent=lerp(cutoff,min(cutoff,1.68),fade);
                radii=min(radii,lerp(310.,55.,fade));
                float2 widened=sqrt(radii*radii+fade*float2(.45,1.15));
                center.w*=(radii.x*radii.y)/(widened.x*widened.y);
                radii=widened;
                if(any(abs(ndc)>1.+extent*(radii.x+radii.y)/halfScreen))return o;
                uv*=extent;
                #else
                #if defined(ROOM_PREVIEW)
                // Shrink transparent tails in the sampled preview. The full
                // reference path below keeps the original alpha cutoff.
                if(_Radius>0.){
                    radii=min(radii,float2(80.,80.));
                    if(any(abs(p.xy/p.w)>1.+_Radius*radii.x/halfScreen))return o;
                    uv*=_Radius;
                }else
                #endif
                uv*=min(3.2,sqrt(max(0.01,2.*log(max(1.001,255.*center.w)))));
                #endif
                #endif
                p.xy+=p.w*(axis*uv.x*radii.x+float2(-axis.y,axis.x)*uv.y*radii.y)/halfScreen;
                o.vertex=p;
                o.uv=uv;
                #if defined(ROOM_MOBILE)
                o.color=float4(saturate(.5+.282094792*Triple(b,6)),center.w);
                #else
                o.color=float4(SH(b,center.xyz-_WorldSpaceCameraPos.xyz),center.w);
                #endif
                return o;
            }
            half4 Frag(Pixels i) : SV_Target {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                #if defined(ROOM_MOBILE)
                half2 t=(half2)i.uv;
                half a=saturate((half)i.color.a*(1.105h*exp2(-.721348h*dot(t,t))-.062h));
                #else
                float a=min(.999,i.color.a*exp(-.5*dot(i.uv,i.uv)));
                #if defined(ROOM_LOD)
                a=saturate(a*(1.+.19*i.fade))*step(.00392157,a);
                #else
                #if defined(ROOM_PREVIEW)
                // Approximate the missing mass after truncating at 1.95 sigma.
                if(_Radius>0.)a=saturate(a*1.08);
                else
                #endif
                clip(a-.00392157);
                #endif
                #endif
                #if !defined(UNITY_COLORSPACE_GAMMA)
                    return half4(GammaToLinearSpace(i.color.rgb)*a,a);
                #else
                    return half4(i.color.rgb*a,a);
                #endif
            }
            ENDCG
        }
    }
}
