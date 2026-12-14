// DropSpace liquid glass. Independently implemented for the existing island silhouette.
// All coordinates are physical pixels. The content visual is never sampled or filtered.
Texture2D Background : register(t0);
SamplerState LinearClamp : register(s0);
cbuffer Frame : register(b0)
{
    float4 Size;       // output width/height, source width/height
    float4 Shape;      // top radius, bottom radius, DPI, blur sigma
    float4 Optics;     // refraction multiplier, dispersion 0..1, dark multiplier, gradient
    float4 Crop;       // island origin in cropped background, blur direction
    float4 Lens;       // expanded refraction width multiplier; compact remains 1
    float4 TextureScale; // logical / backing extent, last logical texel center
    float4 SampleBounds;
};
struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };
Vertex VS(uint id : SV_VertexID)
{
    Vertex v;
    v.uv = float2((id << 1) & 2, id & 2);
    v.position = float4(v.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return v;
}
Texture2D Previous : register(t1);
// Only the one-bit result leaves the GPU. Each group reduces its own
// changes before touching the common flag.
RWTexture2D<uint> ChangeFlag : register(u0);
groupshared uint TileChanged;
[numthreads(16,16,1)]
void CheckStable(uint3 id : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    if (lane == 0) TileChanged = 0;
    GroupMemoryBarrierWithGroupSync();
    int3 address = int3(id.xy + uint2(SampleBounds.xy), 0);
    if (all(address.xy < int2(SampleBounds.zw)))
    {
        if (any(Background.Load(address) != Previous.Load(address)))
            InterlockedOr(TileChanged, 1u);
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane == 0 && TileChanged != 0) InterlockedOr(ChangeFlag[uint2(0, 0)], 1u);
}
float4 Changed(Vertex v) : SV_Target
{
    int3 address = int3(v.position.xy, 0);
    if (all(Background.Load(address) == Previous.Load(address))) discard;
    return 0;
}
float2 textureUV(float2 uv)
{
    return min(uv * TextureScale.xy, TextureScale.zw);
}
float4 sampleBlur(Vertex v, bool packed)
{
    if (Shape.w < 0.01) return Background.SampleLevel(LinearClamp, textureUV(v.uv), 0);
    float2 stepUV = Crop.zw * max(Shape.w / 4.0, 0.25) / Size.zw;
    float4 sum = 0;
    float weightSum = 0;
    [unroll] for (int i = -12; i <= 12; ++i)
    {
        float w = exp(-0.5 * i * i / 16.0);
        float2 uv = v.uv + stepUV * i;
        sum += Background.SampleLevel(LinearClamp, packed ? textureUV(uv) : uv, 0) * w;
        weightSum += w;
    }
    return sum / weightSum;
}
float4 Blur(Vertex v) : SV_Target { return sampleBlur(v, true); }
float4 BlurExact(Vertex v) : SV_Target { return sampleBlur(v, false); }
float distanceToEdge(float2 p, out float2 normal)
{
    float2 halfSize = Size.xy * 0.5;
    float2 local = p - halfSize;
    float radius = p.y < halfSize.y ? Shape.x : Shape.y;
    radius = clamp(radius, 0, min(halfSize.x, halfSize.y));
    float2 q = abs(local) - halfSize + radius;
    float2 positive = max(q, 0);
    normal = length(positive) > 0.0001 ? normalize(positive) * sign(local)
        : (q.x > q.y ? float2(sign(local.x), 0) : float2(0, sign(local.y)));
    return length(positive) + min(max(q.x, q.y), 0) - radius;
}
float3 sampleBackground(float2 p) { return Background.SampleLevel(LinearClamp, textureUV((p + Crop.xy) / Size.zw), 0).rgb; }
float4 Glass(Vertex v) : SV_Target
{
    float2 p = v.uv * Size.xy;
    float bevel = max(1, min(20 * Shape.z, min(Size.x, Size.y) * 0.32));
    // Width changes the inward reach of the lens shoulder, independently of
    // displacement strength. Preserve the original bevel in the offset below.
    float influenceWidth = max(1, min(bevel * Lens.x, min(Size.x, Size.y) * 0.5));
    // Fully inside the rounded shoulder the ray is normal to the surface:
    // all channels address the same texel and no edge highlight reaches it.
    float2 margin = min(p, Size.xy - p);
    float flat = max(max(Shape.x, Shape.y), max(influenceWidth, 1.5 * Shape.z));
    float alpha = 1, specular = 0;
    float3 rgb;
    [branch] if (min(margin.x, margin.y) >= flat)
    {
        rgb = sampleBackground(p);
    }
    else
    {
        float2 direction;
        float d = distanceToEdge(p, direction);
        alpha = saturate(0.5 - d);
        if (alpha <= 0) return 0;
        float depth = max(-d, 0);
        float t = saturate(depth / influenceWidth);
        float slope = (1 - t) * (1 - t) * 2.8;
        float3 normal = normalize(float3(direction * slope, 1));
        float3 ray = refract(float3(0, 0, -1), normal, 1.0 / 1.46);
        float2 offset = ray.xy / max(-ray.z, 0.01) * bevel * 0.8 * Optics.x;
        float spread = Optics.y * 0.5;
        rgb = float3(sampleBackground(p + offset * (1 + spread)).r,
                     sampleBackground(p + offset).g,
                     sampleBackground(p + offset * (1 - spread)).b);
        float highlight = pow(saturate(dot(direction, normalize(float2(-1, -1)))), 3)
                        + 0.42 * pow(saturate(dot(direction, normalize(float2(1, 1)))), 3);
        specular = highlight * (1 - smoothstep(0, 1.5 * Shape.z, depth)) * 0.55;
    }
    float luminance = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    float shade = saturate((0.37 + 0.32 * smoothstep(0.35, 0.95, luminance)) * Optics.z);
    rgb = lerp(rgb, float3(0.039, 0.043, 0.059), shade);
    float tintY = Optics.w < 0 ? 1 - v.uv.y : v.uv.y;
    float black = 1 - smoothstep(0.15, 0.85, tintY);
    rgb *= 1 - black * abs(Optics.w);
    rgb += specular;
    return float4(saturate(rgb) * alpha, alpha);
}
