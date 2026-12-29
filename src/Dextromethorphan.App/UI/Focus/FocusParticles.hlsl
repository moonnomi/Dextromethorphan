// Dust in the light of the cover. It drifts out towards the viewer, every grain listens to its own
// part of the spectrum, and a kick throws all of it forward.
#include "FocusCommon.hlsli"

static const int Layers = 7;

float3 lights(float2 q, float words)
{
    float t = Frame.y;
    float2 r = q - Cover.xy;
    r += .020 * sin(q.yx * 3.1 + float2(t * .23, t * .19 + 1.3));
    float3 light = 0;
    for (int i = 0; i < Layers; i++)
    {
        float age = Style.y + i / (float)Layers;
        float near = frac(age), born = fmod(age - near, 61) + i * 71;
        // One cell of the grid holds one grain at most; the grid grows as it comes closer.
        float2 turn;
        sincos(i * 2.4 + born, turn.x, turn.y);
        float2 g = float2(r.x * turn.y - r.y * turn.x, r.x * turn.x + r.y * turn.y) * 15 * exp(-1.85 * near) + .5;
        float2 cell = floor(g);
        float3 h = frac(sin(float3(dot(cell, float2(127.1, 311.7)), dot(cell, float2(269.5, 183.3)), dot(cell, float2(419.2, 371.9))) + born * 1.7) * 43758.547);
        float2 f = g - cell - .5 - (h.xy - .5) * .56;
        float s = heard(h.z * .92, h.x * 6);
        float away = dot(f, f), size = .00022 + .0018 * s * s + .0006 * near;
        float edge = saturate(1 - away / .048);
        float grain = size / (away + size * .4) * edge * edge;
        float shown = smoothstep(0, .30, near) * smoothstep(1, .72, near) * step(.38, frac(h.x * 7 + h.y * 13));
        light += dyed(h.z * 1.3 + h.y * .3) * grain * shown * (.10 + 1.25 * s + .30 * Blend.y);
    }
    // Grains would be mistaken for punctuation between the words.
    return light * 1.25 * (1 - .90 * beside(q, words));
}
