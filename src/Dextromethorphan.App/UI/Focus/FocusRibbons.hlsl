// Ribbons of the cover's own colours that carry the spectrum. Bass sits nearest the cover; treble
// runs out to the edges. Each ribbon hears the music a moment later than the one before, so a hit
// travels through them.
#include "FocusCommon.hlsli"

static const int Ribbons = 6;

float3 lights(float2 q, float words)
{
    float t = Frame.y, right = beside(q, words);
    float3 light = 0;
    float anchor = lerp(0, Cover.x * .55, words);
    float reach = (sqrt((q.x - anchor) * (q.x - anchor) + .012) - .1) / (Frame.x * .5 + abs(anchor)); // rounded where the halves meet
    for (int i = 0; i < Ribbons; i++)
    {
        float k = i / (Ribbons - 1.0);
        float s = heard(saturate(reach * (.80 + .16 * k) + .03 * i), i * 3.2);
        float wave = (.045 + .02 * k) * sin(q.x * (1.25 + .45 * k) + t * (.31 + .06 * k) + i * 1.35)
            + .018 * sin(q.x * (2.9 - .3 * k) - t * .43 + i * 2.2);
        float y = lerp(.15, .335, words) + .040 * k + wave;
        // Beside the cover they may dance; beneath the lyrics they sink to the floor.
        y = lerp(y, .468 + .012 * k + .22 * wave, right);
        float d = q.y - y + s * Cover.w * (1 - .09 * i) * (1 - .72 * right);
        // Keep the thread equally thin where it climbs.
        float slope = ddx(d) / max(1e-5, ddx(q.x));
        d *= rsqrt(1 + min(slope * slope, 60));
        float thread = .0033 / (abs(d) + .0033);
        float veil = d > 0 ? exp(-d * (5 + 2.5 * k)) : exp(d * 42);
        float3 dye = dyed(k * .75 + .10 * sin(q.x * 1.6 + t * .17 + i) + .5);
        light += dye * (thread * thread * (.45 + .85 * s) + thread * (.12 + .40 * s) + veil * (.05 + .34 * s));
    }
    return light * lerp(1, .74, words) * (1 - .30 * right);
}
