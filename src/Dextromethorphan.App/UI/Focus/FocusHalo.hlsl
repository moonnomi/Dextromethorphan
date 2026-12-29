// A halo that hugs the cover. Bass bulges above it, treble runs down its sides, and every kick
// sends a ring outwards.
#include "FocusCommon.hlsli"

static const int Rings = 5;

float3 lights(float2 q, float words)
{
    float t = Frame.y;
    float2 r = q - Cover.xy;
    // Distance from the outline of the cover, with its corners opening up as they move away.
    float2 box = abs(r) - Cover.z * .80;
    float d = length(max(box, 0)) + min(max(box.x, box.y), 0) - Cover.z * .20;
    float around = atan2(abs(r.x), -r.y) / 3.14159; // 0 above the cover, 1 below it
    float open = 1 - smoothstep(.60, .80, around);  // the title stands below
    float x = sqrt(around * around + .008) - .09;   // rounded where the halves meet
    float pixel = abs(ddy(q.y)) + 1e-5;
    float3 light = 0;
    for (int i = 0; i < Rings; i++)
    {
        float k = i / (Rings - 1.0);
        float s = heard(saturate(x * 1.12 + .015 * i), i * 3.6);
        float sway = .006 * sin(around * 9 + t * (.5 + .2 * k) + i * 1.9) + .004 * sin(around * 17 - t * .7 + i);
        float e = d - (.012 + .017 * k + sway * (.4 + k) + s * (.23 + .11 * k) * Cover.z * (.25 + .75 * open));
        e /= max(1, length(float2(ddx(e), ddy(e))) / pixel);
        float thread = .0026 / (abs(e) + .0026);
        float veil = e < 0 ? exp(e * (13 - 4 * k)) : exp(-e * 55);
        float3 dye = dyed(k * .70 + .12 * sin(around * 4 + t * .21 + i) + .35);
        light += dye * (thread * thread * (.40 + .90 * s) + thread * (.08 + .36 * s) + veil * (.05 + .40 * s));
    }
    // The kick starts at the cover's edge and has faded by the time it gets far.
    float beat = Blend.y, wave = abs(d - .34 * (1 - beat));
    light += dyed(.2 + t * .03) * beat * beat * (.05 / (1 + wave * wave * 9000) + .5 * exp(-wave * 26)) * step(0, d);
    return light * (.16 + .84 * open) * (1 - .75 * beside(q, words));
}
