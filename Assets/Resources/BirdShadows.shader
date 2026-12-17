Shader "Hidden/Boids/BirdShadows"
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
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Editor/ShaderGraph/Includes/ShaderPass.hlsl"
            #define SHADERPASS SHADERPASS_SHADOWCASTER
            #define _BIRDS
            #define BATCHED_SHADOWS
            #include "../3DBoids/URP/BoidsBuffer.hlsl"

            float3 _LightDirection;
            float _Scale;
            StructuredBuffer<uint> gridOffsets;
            uint firstCell, endCell, numBoids, birdsPerBatch;

            float4 vert(uint vertexID : SV_VertexID, uint batch : SV_InstanceID) : SV_POSITION
            {
                uint vertex = (gridOffsets[firstCell] + batch * birdsPerBatch) * 9 + vertexID;
                uint end = endCell == 0 ? numBoids : gridOffsets[endCell];
                if (vertex >= end * 9) return float4(0, 0, 0, 1);
                float3 pos, normal;
                BoidVert_float(vertex, _Scale, pos, normal);
                return ApplyShadowClamping(TransformWorldToHClip(ApplyShadowBias(pos, normal, _LightDirection)));
            }

            half4 frag() : SV_Target { return 0; }
            ENDHLSL
        }
    }
}
