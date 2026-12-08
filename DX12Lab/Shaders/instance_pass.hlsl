cbuffer ConstantBuffer : register(b0)
{
    float4x4 ViewProj;           // с jitter - для растеризации
    float4x4 ViewProjNoJitter;   // без jitter - для motion vectors
    float4x4 PrevViewProj;       // прошлый кадр, без jitter
};

struct InstanceData
{
    row_major float4x4 World;
    row_major float4x4 WorldInvTranspose;
    row_major float4x4 PrevWorld;
};
StructuredBuffer<InstanceData> gInstances : register(t1);

Texture2D gDiffuseMap : register(t0);
SamplerState gSampler : register(s0);

static const float InstanceRoughness = 0.6f;
static const float InstanceMetallic = 0.0f;

struct VertexIn
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float2 TexCoord : TEXCOORD;
};

struct VS_OUT
{
    float4 Position : SV_POSITION;
    float3 PosWorld : POSITION1;
    float3 Normal : NORMAL;
    float2 TexCoord : TEXCOORD;
    float4 CurClip : TEXCOORD1;
    float4 PrevClip : TEXCOORD2;
};

VS_OUT VSMain(VertexIn vin, uint instanceID : SV_InstanceID)
{
    InstanceData inst = gInstances[instanceID];

    float4 worldPos = mul(float4(vin.Position, 1.0f), inst.World);
    float4 prevWorldPos = mul(float4(vin.Position, 1.0f), inst.PrevWorld);

    VS_OUT vout;
    vout.PosWorld = worldPos.xyz;
    vout.Position = mul(worldPos, ViewProj);
    vout.Normal = mul(vin.Normal, (float3x3) inst.WorldInvTranspose);
    vout.TexCoord = vin.TexCoord;
    vout.CurClip = mul(worldPos, ViewProjNoJitter);
    vout.PrevClip = mul(prevWorldPos, PrevViewProj);
    return vout;
}

struct PSOutput
{
    float4 Position : SV_TARGET0;
    float4 Normal : SV_TARGET1;
    float4 Albedo : SV_TARGET2;
    float4 Velocity : SV_TARGET3;
};

// velocity = prevUV - currUV (jitter сюда не входит), z = view-space глубина, w = 1 (есть геометрия).
float4 CalcVelocity(float4 curClip, float4 prevClip)
{
    float2 velocity = float2(0.0f, 0.0f);
    if (curClip.w > 1e-4f && prevClip.w > 1e-4f)
    {
        float2 curNdc = curClip.xy / curClip.w;
        float2 prevNdc = prevClip.xy / prevClip.w;
        velocity = (prevNdc - curNdc) * float2(0.5f, -0.5f);
    }
    return float4(velocity, curClip.w, 1.0f);
}

PSOutput PSMain(VS_OUT pin)
{
    PSOutput output;
    output.Position = float4(pin.PosWorld, 1.0f);
    output.Normal = float4(normalize(pin.Normal), InstanceMetallic);
    output.Albedo = float4(gDiffuseMap.Sample(gSampler, pin.TexCoord).rgb, InstanceRoughness);
    output.Velocity = CalcVelocity(pin.CurClip, pin.PrevClip);
    return output;
}