// The full-screen visualizer: the cover itself, melted and slowly stirred, with ribbons of its
// own colours that carry the spectrum. Bass sits nearest the cover; treble runs out to the edges.
// Each ribbon hears the music a moment later than the one before, so a hit travels through them.
sampler2D Spectrum : register(s0); // x: band, y: age. 16 bits split over red (high) and green (low)
sampler2D Wash : register(s1);
sampler2D OldWash : register(s2);
float4 Frame : register(c0);   // aspect, seconds, bass, level
float4 Blend : register(c1);   // new wash, beat, brightness, words on the right
float4 Cover : register(c2);   // centre in screen heights from the middle, half its size, ribbon height
float4 First : register(c3);
float4 Second : register(c4);
float4 Third : register(c5);

static const int Ribbons = 6;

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
    float2 r = q - Cover.xy;
    float2 box = abs(r) - Cover.z * .8;
    float away = length(max(box, 0));
    c += First.rgb * (.10 + .30 * Frame.z + .16 * Blend.y) * exp(-away * 5.5);

    float3 light = 0;
    float anchor = lerp(0, Cover.x * .55, words);
    float reach = (sqrt((q.x - anchor) * (q.x - anchor) + .012) - .1) / (Frame.x * .5 + abs(anchor)); // rounded where the halves meet
    for (int i = 0; i < Ribbons; i++)
    {
        float k = i / (Ribbons - 1.0);
        float s = heard(saturate(reach * (.80 + .16 * k) + .03 * i), i * 3.2);
        float y = lerp(.15, .30, words) + .040 * k
            + (.045 + .02 * k) * sin(q.x * (1.25 + .45 * k) + t * (.31 + .06 * k) + i * 1.35)
            + .018 * sin(q.x * (2.9 - .3 * k) - t * .43 + i * 2.2);
        float d = q.y - y + s * Cover.w * (1 - .09 * i);
        // Keep the thread equally thin where it climbs.
        float slope = ddx(d) / max(1e-5, ddx(q.x));
        d *= rsqrt(1 + min(slope * slope, 60));
        float thread = .0030 / (abs(d) + .0030);
        float veil = d > 0 ? exp(-d * (5 + 2.5 * k)) : exp(d * 42);
        float hue = frac(k * .75 + .10 * sin(q.x * 1.6 + t * .17 + i) + .5);
        float3 dye = hue < .5 ? lerp(First.rgb, Second.rgb, hue * 2) : lerp(Second.rgb, Third.rgb, hue * 2 - 1);
        light += dye * (thread * thread * (.45 + .85 * s) + thread * (.12 + .40 * s) + veil * (.05 + .34 * s));
    }
    c += light * (.55 + .65 * Frame.w) * lerp(1, .74, words);

    // White words must stay easy to read whatever the cover: hold back the light behind them.
    c *= 1 - words * .42 * smoothstep(-.12, .22, q.x) * smoothstep(.52, .16, q.y);
    c = 1 - exp(-1.25 * c);
    // A trace of grain hides the 8-bit steps in dark gradients.
    float grain = frac(sin(dot(uv, float2(12.9898, 78.233)) + frac(t)) * 43758.547);
    return float4(c * Blend.z + (grain - .5) / 170, 1);
}
