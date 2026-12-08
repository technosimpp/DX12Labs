Texture2D<float4> gScene : register(t0);
Texture2D<float4> gPosition : register(t1);
Texture2D<float4> gVelocity : register(t2); // w = 1 where geometry exists, 0 for sky

cbuffer AtmosphereBuffer : register(b0)
{
    float3 CameraPos;
    float MetersPerUnit;
    float3 SunDir;
    float MieG;
    float3 SunRadiance;   // sun radiance already attenuated by the atmosphere
    int SkyEnabled;
    float3 SigmaR;        // Rayleigh scattering coefficients (1/m), RGB
    float SigmaM;         // Mie scattering coefficient (1/m), grey
    float SZenithR;       // scale path for air, meters
    float SZenithM;       // scale path for haze, meters
    int ObjectsEnabled;
    float Pad0;
    float4 Resolution;    // xy = size in pixels, zw = 1 / size
    float4x4 InvViewProj;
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

static const float PI = 3.14159265f;

float PhaseRayleigh(float cosTheta)
{
    return 3.0f / (16.0f * PI) * (1.0f + cosTheta * cosTheta);
}

float PhaseHG(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = 1.0f + g2 - 2.0f * g * cosTheta;
    return (1.0f / (4.0f * PI)) * (1.0f - g2) / pow(max(denom, 1e-4f), 1.5f);
}

float OpticalPath(float cosZenith, float sZenith)
{
    float cosA = clamp(cosZenith, 0.0f, 1.0f);
    float alphaDeg = degrees(acos(cosA));
    return sZenith / (cosA + 0.15f * pow(93.885f - alphaDeg, -1.253f));
}

float3 SkyRadiance(float3 viewDir)
{
    float cosTheta = dot(viewDir, SunDir);
    float sAir = OpticalPath(viewDir.y, SZenithR);
    float sHaze = OpticalPath(viewDir.y, SZenithM);

    float3 sigmaT = max(SigmaR + SigmaM, float3(1e-9f, 1e-9f, 1e-9f));
    float pR = PhaseRayleigh(cosTheta);
    float pM = PhaseHG(cosTheta, MieG);

    float3 inner = (SigmaR * pR + SigmaM * pM) / sigmaT * (1.0f - exp(-sigmaT * sHaze));
    float3 outer = pR * (1.0f - exp(-SigmaR * max(sAir - sHaze, 0.0f))) * exp(-sigmaT * sHaze);

    return SunRadiance * (inner + outer);
}

float4 PSMain(VertexOut pin) : SV_TARGET
{
    int2 pixel = int2(pin.Position.xy);

    float3 scene = gScene.Load(int3(pixel, 0)).rgb;
    if (any(isnan(scene)) || any(isinf(scene)))
        scene = float3(0.0f, 0.0f, 0.0f);

    bool hasGeometry = gVelocity.Load(int3(pixel, 0)).w > 0.5f;

    if (!hasGeometry)
    {
        if (SkyEnabled == 0)
            return float4(scene, 1.0f);

        float2 uv = pin.Position.xy * Resolution.zw;
        float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
        float4 farPos = mul(float4(ndc, 1.0f, 1.0f), InvViewProj);
        float3 viewDir = normalize(farPos.xyz / farPos.w - CameraPos);

        return float4(SkyRadiance(viewDir), 1.0f);
    }

    if (ObjectsEnabled == 0)
        return float4(scene, 1.0f);

    float3 worldPos = gPosition.Load(int3(pixel, 0)).xyz;
    float3 toSurface = worldPos - CameraPos;
    float distUnits = max(length(toSurface), 1e-4f);
    float3 viewDir = toSurface / distUnits;
    float s = distUnits * MetersPerUnit;

    float3 sigmaT = max(SigmaR + SigmaM, float3(1e-9f, 1e-9f, 1e-9f));
    float3 ft = exp(-sigmaT * s);

    float cosTheta = dot(viewDir, SunDir);
    float3 phase = SigmaR * PhaseRayleigh(cosTheta) + SigmaM * PhaseHG(cosTheta, MieG);
    float3 inScatter = phase / sigmaT * SunRadiance * (1.0f - ft);

    return float4(scene * ft + inScatter, 1.0f);
}