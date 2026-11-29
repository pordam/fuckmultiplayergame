// UI/CRTitleTilt -- Balatro-style pseudo-3D tilt for uGUI, TILT ONLY.
// Ported from the card game's UI/DanteCardTilt: same vertex-pass projection
// (rotation rows + pinhole w + back-face cull), with the entire burn/dissolve
// system stripped. Used by TitleTiltDriver on the Crumb Rumble title logo.
// Assumes an orthographic Screen Space (Overlay/Camera) canvas and plain
// uGUI Graphics (Image/RawImage/sliced sprites) -- NOT TMP text.
Shader "UI/CRTitleTilt"
{
    Properties
    {
        [PerRendererData] _MainTex ("Sprite", 2D) = "white" {}
        _Dist ("Camera Distance (px)", Float) = 250
        _MaxStretch ("Max Corner Stretch (1.2 = +20%)", Float) = 1.2
        _CullBack ("Cull Back Faces", Float) = 1
        _PivotShift ("Pivot Shift (rect centre in pivot space)", Vector) = (0, 0, 0, 0)
        _StencilComp ("Stencil Comparison", Float) = 8
        _Stencil ("Stencil ID", Float) = 0
        _StencilOp ("Stencil Operation", Float) = 0
        _StencilWriteMask ("Stencil Write Mask", Float) = 255
        _StencilReadMask ("Stencil Read Mask", Float) = 255
        _ColorMask ("Color Mask", Float) = 15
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
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest [unity_GUIZTestMode]
        Blend SrcAlpha OneMinusSrcAlpha
        ColorMask [_ColorMask]

        Stencil
        {
            Ref [_Stencil]
            Comp [_StencilComp]
            Pass [_StencilOp]
            ReadMask [_StencilReadMask]
            WriteMask [_StencilWriteMask]
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            float _Dist, _CullBack, _MaxStretch;
            sampler2D _MainTex;
            float4 _R0, _R1, _R2;      // rotation rows (plane -> camera), incl. spin wobble
            float4 _ChildMat0;         // canvas-root -> rect-space affine, row 0 (driver computes from the REAL transform chain)
            float4 _ChildMat1;         // canvas-root -> rect-space affine, row 1
            float4 _ChildInv0;         // rect-space -> canvas-root affine (inverse), row 0
            float4 _ChildInv1;         // rect-space -> canvas-root affine (inverse), row 1
            float2 _PivotShift;        // rect CENTRE in pivot space: (pivot - 0.5) * size. Rotation assumes centre space; any pivot works through this.

            struct appdata_t
            {
                float4 vertex   : POSITION;
                fixed4 color    : COLOR;
                float2 texcoord : TEXCOORD0;
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                fixed4 color  : COLOR;
                float2 uv     : TEXCOORD0;
                float  zr     : TEXCOORD1;   // rotated plane z, interpolated per-fragment
            };

            v2f vert(appdata_t v)
            {
                v2f o;
                // canvas-root -> rect-space px through the driver-pushed affine.
                // uGUI bakes batched meshes in CANVAS-ROOT space, so v.vertex
                // already carries the rect's position on screen.
                float2 bodyPos = float2(
                    v.vertex.x * _ChildMat0.x + v.vertex.y * _ChildMat0.y + _ChildMat0.w,
                    v.vertex.x * _ChildMat1.x + v.vertex.y * _ChildMat1.y + _ChildMat1.w);
                // plane point, rect-space px about the rect CENTRE
                float3 pb = float3(bodyPos + _PivotShift, 0.0);
                float3x3 R = float3x3(_R0.xyz, _R1.xyz, _R2.xyz);
                float3 p3 = mul(R, pb);
                // HARD STRETCH CAP: corner magnification is _Dist/w, driven by
                // p3.z. Clamping the depth caps how far any pixel can magnify.
                float maxPush = _Dist - _Dist / max(_MaxStretch, 0.01f);
                p3.z = clamp(p3.z, -maxPush, maxPush);
                // pinhole projection, virtual camera on the plane normal at _Dist
                float w = max(_Dist - p3.z, 0.1);
                float2 off2D = _Dist * p3.xy / w;
                // re-enter the transform chain: compute the tilt DISPLACEMENT in
                // rect space and map just that vector (linear part of the
                // inverse, translation cancels) back to canvas-root space.
                float2 deltaBody = off2D - pb.xy;
                float2 deltaCanvas = float2(
                    _ChildInv0.x * deltaBody.x + _ChildInv0.y * deltaBody.y,
                    _ChildInv1.x * deltaBody.x + _ChildInv1.y * deltaBody.y);
                float4 cp = UnityObjectToClipPos(float4(v.vertex.xy + deltaCanvas, 0.0, 1.0));
                // premultiply by w: NDC stays at the intended position while the
                // varying w makes the GPU interpolate UVs perspective-correctly
                o.vertex = float4(cp.x * w, cp.y * w, cp.z * w, w);
                o.uv = v.texcoord;
                o.color = v.color;
                // rotated plane depth; the virtual camera sits _Dist px in front
                // of the rest plane, so culling compares against _Dist
                o.zr = p3.z;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                if (_CullBack > 0.5 && i.zr >= _Dist) discard;   // past the virtual camera = face flipped away
                return tex2D(_MainTex, i.uv) * i.color;
            }
            ENDCG
        }
    }
}
