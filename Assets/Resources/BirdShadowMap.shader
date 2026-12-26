Shader "Hidden/Boids/BirdShadowMap"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            Cull Off
            ZWrite On
            ColorMask 0

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            StructuredBuffer<uint> shadowDepth;
            float4 shadowRect;
            float shadowTile, farBias;
            float4 _ShadowBias;

            float4 vert(uint id : SV_VertexID) : SV_POSITION
            {
                if (abs(_ShadowBias.x - farBias) > 1e-6) return float4(0, 0, 0, 1);
                float2 corner = float2(id == 1 || id == 2 || id == 4, id == 2 || id == 4 || id == 5);
                float2 texel = fmod(shadowRect.xy, shadowTile) + corner * shadowRect.zw;
                return float4(texel.x * 2 / shadowTile - 1, 1 - texel.y * 2 / shadowTile, 0.5, 1);
            }

            float frag(float4 pos : SV_POSITION) : SV_Depth
            {
                uint2 texel = uint2(pos.xy - shadowRect.xy);
                return asfloat(shadowDepth[texel.y * (uint)shadowRect.z + texel.x]);
            }
            ENDHLSL
        }
    }
}
