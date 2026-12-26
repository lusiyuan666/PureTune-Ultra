// Native-pixel Gaussian lighting. Position and sigma are in the same 1160x740
// design space as the ambient storyboard. All colours remain floats until output.
float3 Base : register(c0);
float3 Colour0 : register(c1);
float3 Colour1 : register(c2);
float3 Colour2 : register(c3);
float3 Colour3 : register(c4);
float3 Spot0 : register(c5);
float3 Spot1 : register(c6);
float3 Spot2 : register(c7);
float3 Spot3 : register(c8);
float2 Extent : register(c9);
float2 Pixels : register(c10);

float falloff(float2 p, float3 spot)
{
    float2 diff = (p - spot.xy) * spot.z;
    return exp2(-0.72134752 * dot(diff, diff));
}

float3 tileHash(float2 tile)
{
    float3 h = frac(tile.xyx * float3(0.1031, 0.1030, 0.0973));
    return h + dot(h, h.yzx + 33.33);
}

// Use the same threshold for all channels. Screen coordinates keep the pattern
// stationary as the lighting moves. Shuffle the 4 strata in each 2x2 group,
// then stagger the groups so each 4x4 area samples all 16 strata exactly once.
float threshold(float2 pixel, float3 glow)
{
    float2 cell = floor(pixel * 0.5);
    float3 h = tileHash(cell);
    float2 flip = floor(2.0 * frac((h.xx + h.yz) * h.zy));
    float2 lane = frac((pixel + flip) * 0.5);
    float rank = frac(lane.x + lane.y) + 0.5 * lane.y;

    // Mix both coordinates before choosing the 4x4 offset. A near-periodic
    // row seed used to give long runs of tiles the same two-row bias.
    float3 j = tileHash(floor(cell * 0.5));
    float jitter = frac((j.x + j.y) * j.z);
    float2 sub = frac(cell * 0.5);
    float u = rank + 0.25 * frac(frac(sub.x + sub.y) + 0.5 * sub.x + jitter);

    // Uniform rounding loses all texture near integer levels, revealing bands
    // in slow dark ramps. Inverse CDF of U[0,1] + U[-.36,.36] when lit.
    // Keep an unlit solid fill exact and fade the extra spread in smoothly.
    float tail = max(0.0, 0.6 - sqrt(min(u, 1.0 - u)));
    float lit = saturate(dot(abs(glow), float3(0.5, 0.5, 0.5)));
    return u + sign(u - 0.5) * tail * tail * lit;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = (uv - 0.5) * Extent + float2(580, 370);
    float3 glow = Colour0 * falloff(p, Spot0) + Colour1 * falloff(p, Spot1)
                + Colour2 * falloff(p, Spot2) + Colour3 * falloff(p, Spot3);
    float light = saturate((dot(Base, float3(1,1,1)) - 384.0) / 381.0);
    float v = p.y / 740.0 - 0.46;
    float shade = (1 - light) * (0.16 + 0.17 * v * v);
    float3 rgb = lerp(Base + glow, float3(7, 9, 15), shade);
    float noise = threshold(floor(uv * Pixels), glow);
    return float4(saturate(floor(rgb + noise) / 255.0), 1.0);
}
