Shader "ProjectHero/CombatAccents"
{
    SubShader
    {
        Tags { "Queue"="Transparent+20" "RenderType"="Transparent" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            ZWrite Off
            ZTest LEqual
            Cull Off
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            struct Output { float4 position : SV_POSITION; half4 color : COLOR; };
            Output Vert(float4 position : POSITION, half4 color : COLOR)
            {
                Output o;
                o.position = TransformObjectToHClip(position.xyz);
                o.color = color;
                return o;
            }
            half4 Frag(Output input) : SV_Target { return input.color; }
            ENDHLSL
        }
    }
}
