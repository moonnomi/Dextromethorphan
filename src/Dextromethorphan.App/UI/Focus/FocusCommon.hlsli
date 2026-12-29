// What every full-screen visualizer shares: the cover itself, melted and slowly stirred, lit by the
// floating cover. Each style file adds its own lights() on top.
sampler2D Spectrum : register(s0); // x: band, y: age. 16 bits split over red (high) and green (low)
sampler2D Wash : register(s1);
sampler2D OldWash : register(s2);
float4 Frame : register(c0);   // aspect, seconds, bass, level
float4 Blend : register(c1);   // new wash, beat, brightness, words on the right
float4 Cover : register(c2);   // centre in screen heights from the middle, half its size, ribbon height
float4 First : register(c3);
float4 Second : register(c4);
float4 Third : register(c5);
float4 Style : register(c6);   // strength of the style's own lights, distance flown

/// q: screen heights from the middle, y down. words: 1 while lyrics fill the right half.
float3 lights(float2 q, float words);

float heard(float x, float age)
{
    // A cubic curve through the bands, in two reads. Straight lines between them would give the
    // ribbons elbows, and an oscilloscope is exactly what this should not look like.
    float at = x * 62 + 1, f = frac(at), cell = at - f, v = (age + .5) / 32;
    float w0 = (1 - f) * (1 - f) * (1 - f) / 6, w3 = f * f * f / 6;
    float w1 = 2.0 / 3 - f * f * (1 - f * .5), w2 = 1 - w0 - w1 - w3;
    float2 a = tex2Dlod(Spectrum, float4((cell - .5 + w1 / (w0 + w1)) / 64, v, 0, 0)).rg;
    float2 b = tex2Dlod(Spectrum, float4((cell + 1.5 + w3 / (w2 + w3)) / 64, v, 0, 0)).rg;
    a = lerp(b, a, w0 + w1);
    return a.r + a.g / 255;
}

/// The cover's three colours as one ring, 0..1.
float3 dyed(float hue)
{
    hue = frac(hue) * 3;
    return hue < 1 ? lerp(First.rgb, Second.rgb, hue) : hue < 2 ? lerp(Second.rgb, Third.rgb, hue - 1) : lerp(Third.rgb, First.rgb, hue - 2);
}

/// How far into the lyrics' half a point lies.
float beside(float2 q, float words) { return words * smoothstep(-.34, .02, q.x); }

float3 melt(float2 p)
{
    float4 at = float4(p, 0, 0);
    return lerp(tex2Dlod(OldWash, at).rgb, tex2Dlod(Wash, at).rgb, Blend.x);
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float t = Frame.y, words = Blend.w;
    float2 q = float2((uv.x - .5) * Frame.x, uv.y - .5);

    // Stir the picture. Two copies turn opposite ways so no edge of the cover is ever recognisable.
    float2 w = q * (1 - .06 * Frame.z);
    w += .17 * sin(w.yx * 2.3 + float2(t * .19, t * .15 + 2.1));
    w += .08 * sin(w.yx * 4.3 - float2(t * .14, t * .21) + 1.7);
    float2 a, b;
    sincos(t * .040, a.x, a.y);
    sincos(1.9 - t * .031, b.x, b.y);
    float3 c = lerp(melt(.5 + .42 * float2(w.x * a.y - w.y * a.x, w.x * a.x + w.y * a.y)),
                    melt(.5 + .36 * float2(w.x * b.y - w.y * b.x, w.x * b.x + w.y * b.y)),
                    .5 + .5 * sin(w.x * 1.9 + w.y * 1.1 + t * .11));
    c = max(0, lerp(dot(c, float3(.3, .59, .11)), c, 1.35));
    c *= (.66 + .30 * Frame.w) * (1 - .62 * saturate(dot(q, q)));

    // The cover lights the room, and breathes with the low end.
    float2 box = abs(q - Cover.xy) - Cover.z * .8;
    float away = length(max(box, 0));
    c += First.rgb * (.10 + .30 * Frame.z + .16 * Blend.y) * exp(-away * 5.5);

    c += lights(q, words) * (.55 + .65 * Frame.w) * Style.x;

    // White words must stay easy to read whatever the cover: hold back the light behind them.
    c *= 1 - words * .42 * smoothstep(-.12, .22, q.x) * smoothstep(.52, .16, q.y);
    c = 1 - exp(-1.25 * c);
    // A trace of grain hides the 8-bit steps in dark gradients.
    float grain = frac(sin(dot(uv, float2(12.9898, 78.233)) + frac(t)) * 43758.547);
    return float4(c * Blend.z + (grain - .5) / 170, 1);
}
