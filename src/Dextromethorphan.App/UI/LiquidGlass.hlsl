// The one lens behind every live glass surface. The player reads its shelf crop twice:
// in focus for the bent rim, through a true Gaussian for the quiet face. The sidebar
// is a clear reading glass and binds the same sharp texture to both.
// The profile is analytic, so displacement is continuous at any size or DPI
// (the former 8-bit ray map visibly stepped once it was magnified).
sampler2D sharp : register(s0);  // WPF implicit input
sampler2D soft : register(s1);   // the same registered crop, blurred with a real margin
float4 box : register(c0);       // full size (DIP), corner radius, device pixels per DIP
float4 core : register(c1);      // half size minus the bezel (xy), 1 / bezel width, saturation
float4 bend : register(c2);      // rim displacement in UV (xy), dispersion, rim focus
float4 dye : register(c3);       // tinted base in distance-from-pole RGB, signed transmission
float4 tone : register(c4);      // ink-contrast pole, highlight rolloff intercept and slope, inner glow
float4 light : register(c5);     // direction toward the light (xy), falloff per DIP, gain
float4 guard : register(c6);     // inner UV bounds: never read WPF's transparent gutter
float4 face : register(c7);      // sharpness of the flat face, sharpest mix, rim floor, magnification

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 p = (uv - .5) * box.xy;
    float2 q = max(abs(p) - core.xy, 0);
    float reach = sqrt(dot(q, q) + .0001);
    float depth = box.z - reach;                  // DIPs inside the rounded contour
    float2 normal = q / reach * (p < 0 ? -1 : 1); // outward; zero across the flat face

    // A quarter-round bezel. Its slope runs away toward the contour, which folds the
    // backdrop over in the last few DIPs exactly as a thick polished edge does.
    float t = saturate(reach * core.z);
    float lens = 1 - sqrt(1.0001 - t * t);
    float2 shift = normal * bend.xy * lens;
    float2 hit = clamp(uv - shift - (uv - .5) * face.w, guard.xy, guard.zw);
    float2 split = shift * bend.z;
    float3 spectral = float3(tex2D(sharp, hit - split).r, tex2D(sharp, hit).g, tex2D(sharp, hit + split).b);
    // Never fully sharp: the fold minifies the shelf several times over at the contour.
    float3 glass = lerp(tex2D(soft, hit).rgb, spectral, min(lens * bend.w + face.x, face.y));

    // Vibrancy before the dye: a blurred cover keeps its hue instead of turning to smoke.
    const float3 luma = float3(.2126, .7152, .0722);
    glass = saturate(lerp(dot(glass, luma), glass, core.w));
    float3 dyed = glass * dye.a + dye.rgb;
    // Uniform dye; only sampled brightness is rolled off, to protect native labels.
    // No label sits on the lip, so its last few DIPs may pass the full highlight.
    float gain = saturate(tone.y * rsqrt(max(dot(dyed * dyed, luma), .0000001)) + tone.z + lens * lens * lens);
    float3 body = abs(tone.x - dyed * gain);

    // Light catches the lip facing it and, fainter, leaves through the opposite lip.
    // The position term lets the streak die away along a long straight edge.
    float facing = dot(normal + p * light.z, light.xy);
    float shine = facing * facing * light.w + face.z;
    float edge = saturate(1.6 - depth * box.w * .7);
    body += shine * (edge + lens * lens * tone.w);
    float coverage = saturate(depth * box.w + .5);
    return float4(saturate(body) * coverage, coverage); // premultiplied
}
