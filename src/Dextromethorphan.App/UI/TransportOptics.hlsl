// Native WPF translation of the Liquid Glass Lab's optical idea:
// keep the texture registered to the background and bend its rays, not a colored rim.
// The only texture is the cached, downsampled in-app strip under the narrow overlap.
sampler2D camera : register(s0);
float4 size : register(c0);    // width, height, corner radius, snapshot is fresh
float4 ray : register(c1);     // inverse size, maximum bend (DIP), magnification
float4 floor : register(c2);   // matte floor RGB, overlapped strip depth (DIP)
float4 finish : register(c3);  // softening dither, transmission, reflection, dispersion
float4 pane : register(c4);    // signed distances to the clear region's left/right at center

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 halfSize = size.xy * .5;
    float2 p = uv * size.xy - halfSize;
    float2 corner = max(abs(p) - halfSize + size.zz, 0);
    float reciprocal = rsqrt(dot(corner, corner) + .0001);
    float depth = size.z - rcp(reciprocal);
    float2 normal = sign(p) * corner * reciprocal;

    // Squared falloff approximates the steep part of a bent ray through the convex
    // fillet, with gentle whole-face magnification like the original demo.
    float shoulder = saturate(1 - depth * .070);
    float bevel = shoulder * shoulder;
    float2 hit = uv - (uv - .5) * ray.w - normal * bevel * ray.xy * ray.z;
    float2 split = (normal * (bevel * finish.w) + float2(.83, 1.28) * finish.x) * ray.xy;
    float3 center = tex2D(camera, hit).rgb;
    float3 first = tex2D(camera, hit + split).rgb;
    float3 second = tex2D(camera, hit - split).rgb;
    float3 backdrop = center * .68 + float3(first.r, (first.g + second.g) * .5, second.b) * .32;

    // The upper lip visibly transmits the real shelf. Fade that transmission
    // *before* the native control labels so contrast never depends on a cover.
    float strip = saturate((floor.a + 1 - (p.y + halfSize.y)) * .104);
    float withinShelf = saturate(min(p.x + pane.x, pane.y - p.x) * .098);
    float3 body = lerp(floor.rgb, backdrop, withinShelf * strip * finish.y * size.w);
    float facing = saturate(dot(normal, float2(-.54, -.84)));
    // This narrow light pickup follows the transmitted color, not a white outline.
    float reflection = bevel * bevel * facing * finish.z;
    body += (body * .48 + .13) * reflection;
    // During scrolling/resizing, let the underlying moving visuals show through
    // directly instead of ghosting an older frozen frame.
    float alpha = saturate(depth + .45) * (1 - strip * (1 - withinShelf * (.24 + .76 * size.w)));
    return float4(body * alpha, alpha);
}
