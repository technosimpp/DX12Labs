Texture2D<float4> gCurrent : register(t0);
Texture2D<float4> gHistory : register(t1);
Texture2D<float4> gVelocity : register(t2);

SamplerState gPointSampler : register(s0);
SamplerState gLinearSampler : register(s1);

cbuffer TaaBuffer : register(b0)
{
    float4 Resolution;
    float BlendFactor;
    int HistoryValid;
    int ClampEnabled;
    int ReprojectionEnabled;
};

struct VertexOut
{
    float4 Position : SV_POSITION;
    float2 TexCoord : TEXCOORD;
};

VertexOut VSMain(uint id : SV_VertexID)
{
    float2 texCoord = float2((id << 1) & 2, id & 2);

    VertexOut vout;
    vout.Position = float4(texCoord * float2(2, -2) + float2(-1, 1), 0, 1);
    vout.TexCoord = texCoord;
    return vout;
}

float Luma(float3 c)
{
    return dot(c, float3(0.2126f, 0.7152f, 0.0722f));
}

float3 Sanitize(float3 c)
{
    if (any(isnan(c)) || any(isinf(c)))
        return float3(0.0f, 0.0f, 0.0f);
    return clamp(c, 0.0f, 60000.0f);
}

float3 ToWorkSpace(float3 c)
{
    return c / (1.0f + Luma(c));
}

float3 FromWorkSpace(float3 c)
{
    return c / max(1.0f - Luma(c), 1e-3f);
}

float3 ClipAABB(float3 aabbMin, float3 aabbMax, float3 history)
{
    float3 center = 0.5f * (aabbMax + aabbMin);
    float3 extents = 0.5f * (aabbMax - aabbMin) + 1e-5f;
    float3 v = history - center;
    float3 a = abs(v / extents);
    float m = max(a.x, max(a.y, a.z));
    return (m > 1.0f) ? center + v / m : history;
}

float4 SampleHistoryCatmullRom(float2 uv)
{
    float2 texSize = Resolution.xy;
    float2 samplePos = uv * texSize;
    float2 texPos1 = floor(samplePos - 0.5f) + 0.5f;
    float2 f = samplePos - texPos1;

    float2 w0 = f * (-0.5f + f * (1.0f - 0.5f * f));
    float2 w1 = 1.0f + f * f * (-2.5f + 1.5f * f);
    float2 w2 = f * (0.5f + f * (2.0f - 1.5f * f));
    float2 w3 = f * f * (-0.5f + 0.5f * f);

    float2 w12 = w1 + w2;
    float2 offset12 = w2 / w12;

    float2 texPos0 = (texPos1 - 1.0f) / texSize;
    float2 texPos3 = (texPos1 + 2.0f) / texSize;
    float2 texPos12 = (texPos1 + offset12) / texSize;

    float4 result = float4(0.0f, 0.0f, 0.0f, 0.0f);
    result += gHistory.SampleLevel(gLinearSampler, float2(texPos0.x, texPos0.y), 0.0f) * w0.x * w0.y;
    result += gHistory.SampleLevel(gLinearSampler, float2(texPos12.x, texPos0.y), 0.0f) * w12.x * w0.y;
    result += gHistory.SampleLevel(gLinearSampler, float2(texPos3.x, texPos0.y), 0.0f) * w3.x * w0.y;

    result += gHistory.SampleLevel(gLinearSampler, float2(texPos0.x, texPos12.y), 0.0f) * w0.x * w12.y;
    result += gHistory.SampleLevel(gLinearSampler, float2(texPos12.x, texPos12.y), 0.0f) * w12.x * w12.y;
    result += gHistory.SampleLevel(gLinearSampler, float2(texPos3.x, texPos12.y), 0.0f) * w3.x * w12.y;

    result += gHistory.SampleLevel(gLinearSampler, float2(texPos0.x, texPos3.y), 0.0f) * w0.x * w3.y;
    result += gHistory.SampleLevel(gLinearSampler, float2(texPos12.x, texPos3.y), 0.0f) * w12.x * w3.y;
    result += gHistory.SampleLevel(gLinearSampler, float2(texPos3.x, texPos3.y), 0.0f) * w3.x * w3.y;

    return result;
}

float2 FetchVelocity(int2 pixel)
{
    int2 maxPixel = int2(Resolution.xy) - int2(1, 1);
    float closest = 1e30f;
    float2 velocity = float2(0.0f, 0.0f);

    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 p = clamp(pixel + int2(x, y), int2(0, 0), maxPixel);
            float4 v = gVelocity.Load(int3(p, 0));
            if (v.w > 0.5f && v.z < closest)
            {
                closest = v.z;
                velocity = v.xy;
            }
        }
    }
    return velocity;
}

float4 PSResolve(VertexOut pin) : SV_TARGET
{
    int2 pixel = int2(pin.Position.xy);
    int2 maxPixel = int2(Resolution.xy) - int2(1, 1);
    float2 uv = pin.Position.xy * Resolution.zw;

    float3 current = Sanitize(gCurrent.Load(int3(pixel, 0)).rgb);
    
    if (HistoryValid == 0)
        return float4(current, 1.0f);
    
    float3 nMin = float3(1e30f, 1e30f, 1e30f);
    float3 nMax = float3(-1e30f, -1e30f, -1e30f);

    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 p = clamp(pixel + int2(x, y), int2(0, 0), maxPixel);
            float3 n = ToWorkSpace(Sanitize(gCurrent.Load(int3(p, 0)).rgb));
            nMin = min(nMin, n);
            nMax = max(nMax, n);
        }
    }
    
    float2 velocity = (ReprojectionEnabled != 0) ? FetchVelocity(pixel) : float2(0.0f, 0.0f);
    float2 historyUV = uv + velocity;
    
    if (any(historyUV < 0.0f) || any(historyUV > 1.0f))
        return float4(current, 1.0f);

    float3 history = ToWorkSpace(Sanitize(SampleHistoryCatmullRom(historyUV).rgb));

    if (ClampEnabled != 0)
        history = ClipAABB(nMin, nMax, history);

    float3 currentWork = ToWorkSpace(current);
    float3 resolved = lerp(history, currentWork, BlendFactor);

    return float4(FromWorkSpace(resolved), 1.0f);
}

float4 PSVelocityView(VertexOut pin) : SV_TARGET
{
    int2 pixel = int2(pin.Position.xy);
    float4 v = gVelocity.Load(int3(pixel, 0));

    if (v.w < 0.5f)
        return float4(0.0f, 0.0f, 0.0f, 1.0f);

    float2 px = v.xy * Resolution.xy;
    float2 m = sqrt(saturate(abs(px) * 0.5f));
    return float4(m.x, m.y, 0.15f, 1.0f);
}