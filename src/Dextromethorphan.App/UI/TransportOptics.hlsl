// Reading a frozen cover thumbnail, never framebuffer/backdrop capture.
// ShaderEffect: rgba premultiplied, texcoords in the unit rectangle;
// geometry is in DIPs so the fillet feels the same on every aspect ratio.
sampler2D cover : register(s0);
float4 size : register(c0);       // width, height, rounded radius, refractive gain
float4 smoke : register(c1);      // bounded RGB at the dark end, artwork strength in A
float4 transmitted : register(c2); // bounded RGB at the light end
float4 polish : register(c3);     // edge reflection tint, with no framebuffer dependence

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 dip = uv * size.xy;
    float2 p = dip - size.xy * 0.5;
    float2 corner = max(abs(p) - (size.xy * 0.5 - size.zz), 0);
    float inverse = rsqrt(dot(corner, corner) + 1e-4);
    // This is the interior distance to the rounded-box surface in the entire
    // fillet. The flat optical center is intentionally distance-clamped.
    float depth = size.z - rcp(inverse);
    float2 normal = sign(p) * corner * inverse;
    float edge = saturate(1 - depth * 0.077);
    float bevel = edge * edge;

    // Sample in optical coordinates, not by squeezing the image across the player.
    // Distortion falls to zero before the quiet, optically flat center.
    float2 sampleAt = dip * float2(0.00255, 0.0041) + float2(0.08, 0.30);
    sampleAt -= normal * bevel * size.w * float2(0.092, 0.154);
    // A soft 3-tap halo plus the center keeps broad sleeve marks visible.
    // An equal-weight box can erase the image precisely where the glass bends it.
    float4 back = tex2D(cover, sampleAt) * 0.40
                + (tex2D(cover, sampleAt + float2(-0.050, -0.069))
                 + tex2D(cover, sampleAt + float2(0.065, -0.023))
                 + tex2D(cover, sampleAt + float2(-0.015, 0.092))) * 0.20;

    float distanceFromSleeve = saturate(1.12 - dip.x * 0.00250);
    float glow = smoke.a * distanceFromSleeve * distanceFromSleeve * back.a;
    float3 wash = lerp(smoke.rgb, transmitted.rgb, back.rgb);
    float lightFacing = saturate(dot(normal, float2(-0.56, -0.83)) + 0.13);
    float whiteEdge = bevel * bevel * lightFacing * (0.32 + 0.23 * distanceFromSleeve);
    float meniscus = saturate(1 - abs(depth - 6.3) * 0.38) * lightFacing * 0.125;
    float reflection = whiteEdge + meniscus + bevel * 0.047;
    float clipCoverage = saturate(depth + 0.42);
    glow *= (1 - reflection);
    return float4(wash * glow + polish.rgb * reflection, glow + reflection) * clipCoverage;
}
