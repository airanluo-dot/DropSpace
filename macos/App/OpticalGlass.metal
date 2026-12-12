#include <metal_stdlib>
using namespace metal;

// DropSpace's LiquidGlass.hlsl lens adapted to Metal. All four vectors use
// physical pixels, with top-left crop coordinates supplied by ScreenCaptureKit.
struct OpticalUniforms {
    float4 size;      // drawable width/height, capture width/height
    float4 shape;     // radius, backing scale, blur sigma, lens reach
    float4 optics;    // refraction, dispersion, shade, ink orientation
    float4 crop;      // island origin in capture, horizontal pass, reserved half-width
};
struct OpticalVertex { float4 position [[position]]; float2 uv; };

vertex OpticalVertex opticalVertex(uint index [[vertex_id]]) {
    float2 uv = float2((index << 1u) & 2u, index & 2u);
    return {float4(uv * float2(2, -2) + float2(-1, 1), 0, 1), uv};
}

constexpr sampler opticalClamp(coord::normalized, address::clamp_to_edge, filter::linear);

// The parent panel spans both wings in one texture. Constrain the full
// bilinear footprint of every tap, including both intermediate blur passes.
// Return an empty interval for the system-owned center of the capsule.
inline float2 opticalBounds(float x, constant OpticalUniforms &u) {
    if (u.crop.w <= 0) return float2(0, 1);
    float center = u.crop.x + u.size.x * 0.5f;
    float left = floor(center - u.crop.w) - 0.5f;
    float right = ceil(center + u.crop.w) + 0.5f;
    if (x <= left) return float2(0, left / u.size.z);
    if (x >= right) return float2(right / u.size.z, 1);
    return float2(1, 0);
}

inline float3 opticalSample(texture2d<float> source, float2 uv, float2 bounds) {
    uv.x = clamp(uv.x, bounds.x, bounds.y);
    return source.sample(opticalClamp, uv).rgb;
}

fragment float4 opticalBlur(OpticalVertex vertexIn [[stage_in]], texture2d<float> source [[texture(0)]],
                            constant OpticalUniforms &u [[buffer(0)]]) {
    float2 bounds = opticalBounds(vertexIn.position.x, u);
    if (bounds.x > bounds.y) return float4(0, 0, 0, 1);
    float2 step = float2(u.crop.z, 1 - u.crop.z) * max(u.shape.z * 0.25f, 0.25f) / u.size.zw;
    float3 color = 0;
    float total = 0;
    for (int tap = -12; tap <= 12; tap++) {
        float weight = exp(-float(tap * tap) / 32.0f);
        color += opticalSample(source, vertexIn.uv + step * float(tap), bounds) * weight;
        total += weight;
    }
    return float4(color / total, 1);
}

fragment float4 opticalLens(OpticalVertex vertexIn [[stage_in]], texture2d<float> source [[texture(0)]],
                            constant OpticalUniforms &u [[buffer(0)]]) {
    float2 pixel = vertexIn.uv * u.size.xy;
    float2 halfSize = u.size.xy * 0.5f;
    float2 local = pixel - halfSize;
    float radius = clamp(u.shape.x, 0.0f, min(halfSize.x, halfSize.y));
    float2 q = abs(local) - halfSize + radius;
    float2 outer = max(q, 0.0f);
    float distance = length(outer) + min(max(q.x, q.y), 0.0f) - radius;
    float alpha = saturate(0.5f - distance);
    if (alpha <= 0) return float4(0);
    float2 bounds = opticalBounds(pixel.x + u.crop.x, u);
    if (bounds.x > bounds.y) return float4(0, 0, 0, alpha);

    float2 direction = length(outer) > 0.0001f ? normalize(outer) * sign(local) :
        (q.x > q.y ? float2(sign(local.x), 0) : float2(0, sign(local.y)));
    float depth = max(-distance, 0.0f);
    float side = min(u.size.x, u.size.y);
    float bevel = max(1.0f, min(20.0f * u.shape.y, side * 0.32f));
    float reach = max(1.0f, min(bevel * u.shape.w, side * 0.5f));
    float shoulder = 1 - saturate(depth / reach);
    float3 normal = normalize(float3(direction * (shoulder * shoulder * 2.8f), 1));
    float3 ray = refract(float3(0, 0, -1), normal, 1.0f / 1.46f);
    float2 offset = ray.xy * (bevel * 0.8f * u.optics.x / max(0.01f, -ray.z)) / u.size.zw;
    float spread = u.optics.y * 0.5f;
    float2 base = (pixel + u.crop.xy) / u.size.zw;
    float3 color = float3(opticalSample(source, base + offset * (1 + spread), bounds).r,
                          opticalSample(source, base + offset, bounds).g,
                          opticalSample(source, base + offset * (1 - spread), bounds).b);
    constexpr float3 weights = float3(0.2126f, 0.7152f, 0.0722f);
    float luminance = dot(color, weights);
    // Dark glass always carries white labels. Compress bright sRGB backdrops
    // without clipping the color channels or flattening the refraction.
    color *= rsqrt(4.0f + 16.0f * dot(color * color, weights));
    float shade = saturate((0.37f + 0.32f * smoothstep(0.35f, 0.95f, luminance)) * u.optics.z);
    color = mix(color, float3(0.039f, 0.043f, 0.059f), shade);
    float inkY = u.optics.w < 0 ? 1 - vertexIn.uv.y : vertexIn.uv.y;
    color *= 1 - (1 - smoothstep(0.15f, 0.85f, inkY)) * abs(u.optics.w);
    float shine = pow(saturate(dot(direction, normalize(float2(-1, -1)))), 3.0f)
                + 0.42f * pow(saturate(dot(direction, normalize(float2(1, 1)))), 3.0f);
    color += shine * (1 - smoothstep(0.0f, 1.5f * u.shape.y, depth)) * 0.55f;
    return float4(saturate(color) * alpha, alpha);
}
