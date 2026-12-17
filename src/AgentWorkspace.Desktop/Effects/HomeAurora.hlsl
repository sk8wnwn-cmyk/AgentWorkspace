// Phase is periodic. A highlight travels across two soft, changing folds.
float4 Phase : register(c0);
float4 Idle0 : register(c1);
float4 Idle1 : register(c2);
float4 Idle2 : register(c3);
float4 Idle3 : register(c4);
float2 Viewport : register(c5);
float4 Logo : register(c6);
float4 Create : register(c7);
float4 Providers : register(c8);
float4 Agents : register(c9);
float RimStrength : register(c10);
float Heat : register(c11);
float4 Idle4 : register(c12);
float4 Running0 : register(c13);
float4 Running1 : register(c14);
float4 Running2 : register(c15);
float4 Running3 : register(c16);
float4 Running4 : register(c17);

// Each rectangle is (center, half extent) in DIPs. Evaluate the nearest rim
// once, so the moving light and its refraction can never be a frame apart.
float3 Lens(float2 p, float4 rect, float radius)
{
    float2 q = p - rect.xy;
    float2 a = abs(q) - rect.zw + radius;
    float2 b = max(a, 0.0);
    float d = length(b) + min(max(a.x, a.y), 0.0) - radius;
    float2 normal = b / max(0.001, length(b));
    if (max(a.x, a.y) <= 0.0) normal = a.x > a.y ? float2(1,0) : float2(0,1);
    return float3(normal * sign(q), d);
}

float Bell(float value, float softness)
{
    return exp2(-value * value * softness);
}

float4 Main(float2 uv : TEXCOORD0) : COLOR0
{
    const float tau = 6.28318530718;
    float t = Phase.x * tau;
    float2 p = uv * Viewport;
    // Uniform branch: chat and other pages have no lenses.
    bool glass = Logo.z > 1.0 || Create.z > 1.0 || Providers.z > 1.0 || Agents.z > 1.0;
    float3 lens = float3(0.0, 0.0, 1000.0);
    float isLogo = 0.0;
    [branch] if (glass)
    {
        lens = Lens(p, Create, 14.0);
        float3 left = Lens(p, Providers, 17.0);
        float3 right = Lens(p, Agents, 17.0);
        lens = left.z < lens.z ? left : lens;
        lens = right.z < lens.z ? right : lens;
        float3 badge = Lens(p, Logo, Logo.z * 0.36);
        isLogo = step(badge.z, lens.z);
        lens = lerp(lens, badge, isLogo);
    }
    float d = lens.z;
    float2 normal = lens.xy;
    float inside = 1.0 - smoothstep(-0.6, 0.6, d);
    float bevel = inside * Bell(d + 0.65, 0.074);
    float2 ray = uv - normal * bevel * lerp(18.0, 11.0, isLogo) / Viewport;
    float x = ray.x;
    float y = ray.y;

    float axis = 0.65 - 0.38 * x
        + 0.139 * sin(4.7 * x + t)
        + 0.057 * cos(8.9 * x - t);
    float fold = 0.078 * cos(6.6 * x + t) + 0.043 * sin(10.2 * x + 2.0 * t);
    float mist = Bell(y - axis, 14.0);
    float pearl = Bell(y - axis - fold, 101.0);
    float veil = Bell(y - axis + 0.126 + 0.061 * cos(7.5 * x - t), 51.0);

    float side = smoothstep(-0.1, 0.65, x);
    float edge = smoothstep(-0.05, 0.17, y) * (1.0 - smoothstep(0.68, 1.045, y));
    float spread = (0.79 + 0.21 * side) * edge;
    float tint = 0.5 + 0.5 * sin(5.0 * x - t + 3.1 * y);
    float sweep = 0.5 + 0.5 * cos(5.3 * x + 2.1 * y - t);
    float aMist = mist * 0.159;
    float aPearl = pearl * (0.091 + 0.172 * sweep);
    float aVeil = veil * (0.076 + 0.068 * tint);

    // Fine, low-impact caustics inside the wide wash. No extra render surfaces.
    float drift = 0.036 * sin(9.0 * x + t + 3.0 * y);
    float silk = Bell(y - axis - fold * 0.62 - drift, 810.0) * (0.033 + 0.075 * tint);
    float glint = Bell(y - axis + 0.086 + drift, 1900.0) * 0.051 * sweep;
    // The lower fold carries the last two stops.
    float lower = 0.58 + 0.15 * sin(4.4 * x - t) + 0.088 * cos(7.7 * x + t);
    float warm = Bell(y - lower, 24.0) * (0.099 + 0.126 * (1.0 - sweep)) * edge;
    float dusk = Bell(y - 0.72 + 0.12 * sin(6.5 * x + t), 32.0) * edge * 0.16;
    // Changing task state only mixes the two palettes. Keep phase continuous.
    float3 a = lerp(Idle0.rgb, Running0.rgb, Heat);
    float3 b = lerp(Idle1.rgb, Running1.rgb, Heat);
    float3 c = lerp(Idle2.rgb, Running2.rgb, Heat);
    float3 e = lerp(Idle3.rgb, Running3.rgb, Heat);
    float3 f = lerp(Idle4.rgb, Running4.rgb, Heat);
    float alpha = (aMist + aPearl + aVeil + silk + glint) * spread + warm + dusk;
    float3 light = (lerp(c, a, tint) * aMist
        + lerp(a, b, sweep) * aPearl
        + lerp(e, c, tint) * aVeil
        + lerp(b, c, sweep) * silk + b * glint) * spread
        + lerp(f, e, tint) * warm + lerp(a, f, sweep) * dusk;
    // Limit the wash behind text, including very bright user-selected colors.
    float peak = max(alpha, 1.65 * dot(light, float3(0.213, 0.715, 0.072)));
    float4 color = float4(light, alpha) * min(1.0 + 0.42 * Heat, (0.49 + 0.06 * Heat) / max(0.001, peak));

    [branch] if (!glass) return color;

    // Optical depth, soft contact shadow and a directional specular edge.
    float facing = dot(normal, float2(-0.48,-0.877));
    float rim = Bell(d + 0.63, 1.32);
    float shadow = (1.0 - inside) * (0.054 * Bell(d, 0.014) + 0.096 * Bell(d, 0.46))
        * (0.65 - 0.35 * facing);
    float depth = shadow * 0.72 + bevel * (0.046 - 0.025 * facing);
    color = lerp(color, float4(0.19, 0.25, 0.41, 1.0), depth);
    float glimmer = 0.5 + 0.5 * cos(11.0 * uv.x + 6.0 * uv.y - t);
    float specular = rim * (0.19 + 0.47 * facing * facing + 0.12 * glimmer)
        + inside * Bell(d + 1.55, 0.038) * max(0, facing) * 0.13;
    return lerp(color, float4(1.0,1.0,1.0,1.0), specular * RimStrength);
}
