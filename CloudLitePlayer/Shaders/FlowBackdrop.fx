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

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = (uv - 0.5) * Extent + float2(580, 370);
    float3 glow = Colour0 * falloff(p, Spot0) + Colour1 * falloff(p, Spot1)
                + Colour2 * falloff(p, Spot2) + Colour3 * falloff(p, Spot3);
    float light = saturate((dot(Base, float3(1,1,1)) - 384.0) / 381.0);
    float v = p.y / 740.0 - 0.46;
    float shade = (1 - light) * (0.16 + 0.17 * v * v);
    float3 rgb = lerp(Base + glow, float3(7, 9, 15), shade);
    // Screen-space interleaved gradient noise. A single achromatic quantization
    // threshold per physical pixel, anchored independently of the moving lights.
    float2 pixel = floor(uv * Pixels);
    float noise = frac(52.982 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
    return float4(saturate(floor(rgb + noise) / 255.0), 1.0);
}
