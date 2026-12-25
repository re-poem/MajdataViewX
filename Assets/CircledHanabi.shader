Shader "Custom/CircledHanabi"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Saturation ("Saturation", Range(0,1)) = 1
        _Brightness ("Brightness", Range(0,1)) = 1
        _Alpha ("Alpha", Range(0,1)) = 0.5
        _Speed ("Speed", Range(0.1, 10)) = 1
        // 径向环带：以内圈淡入、外圈淡出形成一圈彩虹
        _InnerLB ("Inner Lower Bound", Range(0, 1)) = 0
        _InnerUB ("Inner Upper Bound", Range(0.0001, 1)) = 0.0001
        _OuterLB ("Outer Lower Bound", Range(0, 0.9999)) = 0.9999
        _OuterUB ("Outer Upper Bound", Range(0, 1)) = 1

        _Center ("Center (World XY)", Vector) = (0,0,0,0)
        _Radius ("Radius", Float) = 2.0
    }

    SubShader
    {
        Tags
        {
            "Queue" = "Transparent"
            "IgnoreProjector" = "True"
            "RenderType" = "Transparent"
            "PreviewType" = "Plane"
            "CanUseSpriteAtlas" = "True"
            "RenderPipeline" = "UniversalPipeline"
        }

        Cull Off
        ZWrite Off
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "SRPDefaultUnlit"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 worldPos : TEXCOORD1;
            };

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                half _Alpha;
                half _Speed;
                float _Saturation;
                float _Brightness;
                float _InnerLB;
                float _InnerUB;
                float _OuterLB;
                float _OuterUB;
                float4 _Center;
                float _Radius;
            CBUFFER_END

            float3 hsb2rgb(float3 c) {
                float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0.0, 4.0, 2.0), 6) - 3.0) - 1.0, 0, 1);
                rgb = rgb * rgb * (3.0 - 2.0 * rgb);
                return c.z * lerp(float3(1, 1, 1), rgb, c.y);
            }

            v2f vert(appdata v)
            {
                v2f o;
                o.vertex = TransformObjectToHClip(v.vertex.xyz);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldPos = TransformObjectToWorld(v.vertex.xyz);
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                // 圆形裁剪：与 Custom/CircledSpriteDefault 一致，超出世界空间圆的部分直接丢弃
                if (distance(i.worldPos.xy, _Center.xy) > _Radius)
                    discard;

                half4 col = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv);

                float2 centered = i.uv - 0.5;
                float radius = saturate(dot(centered, centered) * 4) * _Alpha;

                // 内圈淡入 * 外圈淡出
                float band = saturate((radius - _InnerLB) / (_InnerUB - _InnerLB))
                           * saturate((_OuterUB - radius) / (_OuterUB - _OuterLB));

                // 按角度切成 6 段彩虹，随时间逐段翻转
                float angle = frac(atan2(centered.y, centered.x) * INV_TWO_PI);
                float hsb_h = ceil(frac(angle * 3 + ceil(_Time.y * _Speed * 5) * 0.2) * 5) * 0.2;

                float3 color = hsb2rgb(float3(hsb_h, _Saturation, _Brightness));

                return half4(col.rgb * color, col.a * band * _Alpha);
            }
            ENDHLSL
        }
    }
}
