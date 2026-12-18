// The live WPF sibling is registered in lens space before this effect runs.
// No baked artwork, generated background, previous frame, or desktop capture.
// The immutable field stores ray offsets (R,G) and bevel weight (B), not colors.
sampler2D scene : register(s0); // WPF implicit input, before the native controls
sampler2D field : register(s1); // the Floating Glass Study's asymmetric slab
float4 size : register(c0);    // half-width/height (DIP), corner radius, device pixels/DIP
float4 ray : register(c1);     // byte-to-UV offsets, inverse reference half-width, center span
float4 floor : register(c2);   // dyed base in distance-from-pole RGB, signed transmission
float4 finish : register(c3);  // safe ink-contrast pole (black or white), dispersion, glint bias/value
float4 frost : register(c4);   // blur radius in UV, contrast-shoulder intercept and slope
float4 guard : register(c5);   // inner UV bounds: do not read WPF's transparent RT gutter

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 n = uv * 2 - 1;
    float2 inset = (1 - abs(n)) * size.xy;
    float2 q = size.z - inset;
    float2 fillet = max(q, 0);
    // Rounded-box signed distance, positive inside; truncated after the fillet.
    // The mask and hairline are already constant there. epsilon avoids rsq(0).
    float depth = size.z - sqrt(dot(fillet, fillet) + .00001);

    // A nine-slice mapping, not a stretched normal map: a long dock still has
    // the narrow cut sidewalls of the reference. The central run stays quiet.
    float fieldX = max(abs(n.x) * ray.w, 1 - inset.x * ray.z) * (n.x < 0 ? -1 : 1);
    float3 shape = tex2D(field, float2(fieldX * .5 + .5, uv.y)).rgb;
    float2 shift = (shape.rg * 255 - 128) * ray.xy;
    float2 hit = clamp(uv + shift, guard.xy, guard.zw);
    float2 split = shift * finish.y; // spectral separation only where a ray actually bends
    float3 spectral = float3(tex2D(scene, hit + split).r, tex2D(scene, hit).g,
                             tex2D(scene, hit - split).b);

    // Tangible, softened transmission, not a flat gradient. The center gets a
    // wider footprint; the steep outer bevel still resolves the bent artwork.
    float2 d = frost.xy * (1 - .68 * shape.b);
    float2 cross = float2(-d.x, d.y);
    float3 soft = .25 * (tex2D(scene, hit + d).rgb + tex2D(scene, hit - d).rgb
                       + tex2D(scene, hit + cross).rgb + tex2D(scene, hit - cross).rgb);
    // The steep face resolves the actual spectral taps. Flat backdrops cannot
    // acquire an edge color: all seven artwork samples then agree.
    float3 glass = lerp(soft, spectral, .26 + .74 * shape.b);

    // Dye the refracted image once, uniformly. Geometry changes which art we see
    // and its focus, never the tint density. Compress only the far tonal end so
    // colorful artwork retains its hue and remains legible under native labels.
    float3 dyed = glass * floor.a + floor.rgb;
    const float3 luma = float3(.2126, .7152, .0722);
    float energy = dot(dyed * dyed, luma);
    float gain = saturate(frost.z * rsqrt(max(energy, .0000001)) + frost.w);
    float3 body = abs(finish.x - dyed * gain);

    // Subpixel escape-cone glint runs along the rounded isocontour. Optical color
    // comes from the scene; the contour has no painted iridescent stripes.
    float key = dot(n, float2(-.11, -.17)) + finish.z;
    float glint = saturate(1.46 - depth * size.w);
    body = lerp(body, finish.www, glint * key);
    float coverage = saturate(depth * size.w + .50);
    return float4(body * coverage, coverage); // WPF requires premultiplied alpha
}
