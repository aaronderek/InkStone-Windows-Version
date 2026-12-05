#include "common.hlsli"

// --- composite ---
#ifdef ENTRY_COMPOSITE
cbuffer CompositeConstants : register(b0) {
    float4 params; // opacity, mode, atop, 0
};
RWTexture2D<float4> compDst : register(u0);
Texture2D<float4> compSrc : register(t0);
#ifdef INKSTONE_PINGPONG
Texture2D<float4> compDstSrc : register(t1);
#endif

float3 blendRGB(float3 d, float3 s, uint mode) {
    switch (mode) {
        case 1u:  return d * s;
        case 2u:  return d + s - d * s;
        case 3u:  return select(d > 0.5f, 1.0f - 2.0f * (1.0f - d) * (1.0f - s), 2.0f * d * s);
        case 4u: {
            float3 g = select(d > 0.25f, sqrt(max(d, 0.0f)), ((16.0f * d - 12.0f) * d + 4.0f) * d);
            return select(s > 0.5f, d + (2.0f * s - 1.0f) * (g - d), d - (1.0f - 2.0f * s) * d * (1.0f - d));
        }
        case 5u:  return select(s > 0.5f, 1.0f - 2.0f * (1.0f - d) * (1.0f - s), 2.0f * d * s);
        case 6u:  return min(d, s);
        case 7u:  return max(d, s);
        case 8u:  return select(d == 0.0f, (float3)0.0f, min((float3)1.0f, d / max(0.00001f, 1.0f - s)));
        case 9u:  return select(d == 1.0f, (float3)1.0f, 1.0f - min((float3)1.0f, (1.0f - d) / max(0.00001f, s)));
        case 10u: return abs(d - s);
        case 11u: return d + s - 2.0f * d * s;
        case 12u: return min((float3)1.0f, d + s);
        default:  return s;
    }
}

[numthreads(16, 8, 1)]
void composite(uint3 tid : SV_DispatchThreadID) {
    uint w, h;
    compDst.GetDimensions(w, h);
    if (tid.x >= w || tid.y >= h) return;
#ifdef INKSTONE_PINGPONG
    float4 d = compDstSrc.Load(int3(tid.xy, 0));
#else
    float4 d = compDst[tid.xy];
#endif
    float4 s = compSrc.Load(int3(tid.xy, 0)) * params.x;
    if (s.a <= 0.0f) {
#ifdef INKSTONE_PINGPONG
        compDst[tid.xy] = d;
#endif
        return;
    }
    float3 b = blendRGB(d.rgb / max(0.00001f, d.a), s.rgb / max(0.00001f, s.a), uint(params.y));
    if (params.z > 0.0f) {
        compDst[tid.xy] = float4(d.rgb * (1.0f - s.a) + b * (d.a * s.a), d.a);
        return;
    }
    float3 c = (1.0f - s.a) * d.rgb + (1.0f - d.a) * s.rgb + b * (s.a * d.a);
    compDst[tid.xy] = float4(c, s.a + d.a * (1.0f - s.a));
}
#endif

// --- bakeMergeBackdrop ---
#ifdef ENTRY_BAKE_MERGE_BACKDROP
RWTexture2D<float4> mergeLayer : register(u0);
Texture2D<float4> mergeBackdrop : register(t0);
Texture2D<float4> mergeAppearance : register(t1);
#ifdef INKSTONE_PINGPONG
Texture2D<float4> mergeLayerSrc : register(t2);
#endif

[numthreads(16, 8, 1)]
void bakeMergeBackdrop(uint3 tid : SV_DispatchThreadID) {
    uint w, h;
    mergeLayer.GetDimensions(w, h);
    if (tid.x >= w || tid.y >= h) return;
#ifdef INKSTONE_PINGPONG
    float4 orig = mergeLayerSrc.Load(int3(tid.xy, 0));
    float alpha = orig.a;
    if (alpha <= 0.0f) { mergeLayer[tid.xy] = orig; return; }
#else
    float alpha = mergeLayer[tid.xy].a;
    if (alpha <= 0.0f) return;
#endif
    // Recover the merged source color that reproduces the current composite with normal source-over.
    float3 paintColor = mergeAppearance.Load(int3(tid.xy, 0)).rgb - mergeBackdrop.Load(int3(tid.xy, 0)).rgb * (1.0f - alpha);
    mergeLayer[tid.xy] = float4(clamp(paintColor, 0.0f, alpha), alpha);
}
#endif

// --- applyLayerMask ---
#ifdef ENTRY_APPLY_LAYER_MASK
RWTexture2D<float4> maskOut : register(u0);
Texture2D<float4> maskColor : register(t0);
Texture2D<float4> maskCoverage : register(t1);

[numthreads(16, 8, 1)]
void applyLayerMask(uint3 tid : SV_DispatchThreadID) {
    uint w, h;
    maskOut.GetDimensions(w, h);
    if (tid.x < w && tid.y < h) {
        int3 coord = int3(tid.xy, 0);
        maskOut[tid.xy] = maskColor.Load(coord) * maskCoverage.Load(coord).r;
    }
}
#endif

// --- invertLayerMask ---
#ifdef ENTRY_INVERT_LAYER_MASK
RWTexture2D<float4> invMaskOut : register(u0);
Texture2D<float4> invMaskSrc : register(t0);

[numthreads(16, 8, 1)]
void invertLayerMask(uint3 tid : SV_DispatchThreadID) {
    uint w, h;
    invMaskOut.GetDimensions(w, h);
    if (tid.x < w && tid.y < h) {
        float val = 1.0f - invMaskSrc.Load(int3(tid.xy, 0)).r;
        invMaskOut[tid.xy] = float4(val, val, val, 1.0f);
    }
}
#endif

// --- pasteLayerMask ---
#ifdef ENTRY_PASTE_LAYER_MASK
cbuffer PasteMaskConstants : register(b0) {
    int2 pasteOrigin;
    int2 _pastePad;
    int4 pasteMapping;
};
RWTexture2D<float4> pasteOut : register(u0);
Texture2D<float4> pasteOld : register(t0);
Texture2D<float4> pasteSrc : register(t1);
Texture2D<float> pasteSelection : register(t2);

[numthreads(16, 8, 1)]
void pasteLayerMask(uint3 tid : SV_DispatchThreadID) {
    uint w, h;
    pasteOut.GetDimensions(w, h);
    if (tid.x >= w || tid.y >= h) return;
    float coverage = selectedCoverage(pasteSelection, pasteMapping, pasteOrigin + int2(tid.xy));
    float4 ink = pasteSrc.Load(int3(tid.xy, 0));
    float gray = dot(ink.rgb, float3(0.2126f, 0.7152f, 0.0722f)) * coverage +
                 pasteOld.Load(int3(tid.xy, 0)).r * (1.0f - ink.a * coverage);
    pasteOut[tid.xy] = float4(gray, gray, gray, 1.0f);
}
#endif

// --- passThroughMix ---
#ifdef ENTRY_PASS_THROUGH_MIX
cbuffer PassThroughMixConstants : register(b0) {
    float4 mixParams; // x = opacity, y = hasMask (0 or 1), zw = 0
};
RWTexture2D<float4> mixOut : register(u0);
Texture2D<float4> mixBackdrop : register(t0);
Texture2D<float4> mixGroup : register(t1);
Texture2D<float4> mixMask : register(t2);

[numthreads(16, 8, 1)]
void passThroughMix(uint3 tid : SV_DispatchThreadID) {
    uint w, h;
    mixOut.GetDimensions(w, h);
    if (tid.x < w && tid.y < h) {
        int3 coord = int3(tid.xy, 0);
        float weight = mixParams.x;
        if (mixParams.y > 0.5f) {
            weight *= mixMask.Load(coord).r;
        }
        float4 b = mixBackdrop.Load(coord);
        float4 g = mixGroup.Load(coord);
        mixOut[tid.xy] = lerp(b, g, saturate(weight));
    }
}
#endif
