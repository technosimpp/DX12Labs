using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DX12Lab;

public static class AtmosphereModel
{
    public static readonly Vector3 SigmaRayleigh = new Vector3(6.95e-6f, 1.18e-5f, 2.44e-5f);

    public const float MieClean = 1.0e-5f;
    public const float MieDirty = (8.0e-5f + 2.0e-4f + 1.2e-4f) / 3.0f;

    public const float SZenithRayleigh = 8400.0f;
    public const float SZenithMie = 1250.0f;

    public static float OpticalPath(float cosZenith, float sZenith)
    {
        float cosA = Math.Clamp(cosZenith, 0.0f, 1.0f);
        float alphaDeg = MathF.Acos(cosA) * (180.0f / MathF.PI);
        return sZenith / (cosA + 0.15f * MathF.Pow(93.885f - alphaDeg, -1.253f));
    }

    public static float SunHorizonFade(float sunY)
    {
        float t = Math.Clamp((sunY + 0.04f) / 0.08f, 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    public static Vector3 SunTransmittance(float sunY, Vector3 sigmaR, float sigmaM)
    {
        float sR = OpticalPath(sunY, SZenithRayleigh);
        float sM = OpticalPath(sunY, SZenithMie);
        Vector3 tau = sigmaR * sR + new Vector3(sigmaM * sM);
        float fade = SunHorizonFade(sunY);
        return new Vector3(
            MathF.Exp(-tau.X) * fade,
            MathF.Exp(-tau.Y) * fade,
            MathF.Exp(-tau.Z) * fade);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 16)]
public struct AtmosphereConstants
{
    public Vector3 CameraPos;
    public float MetersPerUnit;
    public Vector3 SunDir;
    public float MieG;
    public Vector3 SunRadiance;
    public int SkyEnabled;
    public Vector3 SigmaR;
    public float SigmaM;
    public float SZenithR;
    public float SZenithM;
    public int ObjectsEnabled;
    public float Pad0;
    public Vector4 Resolution;
    public Matrix4x4 InvViewProj;
}

public class AtmosphereRenderer : IDisposable
{
    private const Format ColorFormat = Format.R16G16B16A16_Float;

    private const int SlotScene = 0;
    private const int SlotPosition = 1;
    private const int SlotVelocity = 2;
    private const int SlotCb = 3;
    private const int SlotCount = 4;

    private readonly ID3D12Device _device;

    private ID3D12Resource _temp;
    private ID3D12Resource _sceneColor;

    private ID3D12DescriptorHeap _rtvHeap;
    private ID3D12DescriptorHeap _heap;
    private uint _cbvSrvDescSize;

    private ID3D12RootSignature _rootSig;
    private ID3D12PipelineState _pso;

    private ID3D12Resource _cb;
    private unsafe AtmosphereConstants* _cbData;

    private int _width, _height;

    public AtmosphereRenderer(ID3D12Device device, int width, int height)
    {
        _device = device;
        _width = width;
        _height = height;

        _cbvSrvDescSize = _device.GetDescriptorHandleIncrementSize(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);

        _rtvHeap = _device.CreateDescriptorHeap(
            new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 1));

        _heap = _device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
            SlotCount, DescriptorHeapFlags.ShaderVisible));

        CreateRootSignatureAndPso();
        CreateConstantBuffer();
        CreateTempTexture();
    }

    private void CreateRootSignatureAndPso()
    {
        var rootParams = new RootParameter1[]
        {
            new RootParameter1(
                new RootDescriptorTable1(new DescriptorRange1(
                    DescriptorRangeType.ShaderResourceView, 3, 0)),
                ShaderVisibility.Pixel),
            new RootParameter1(
                new RootDescriptorTable1(new DescriptorRange1(
                    DescriptorRangeType.ConstantBufferView, 1, 0)),
                ShaderVisibility.Pixel),
        };

        _rootSig = _device.CreateRootSignature(
            new RootSignatureDescription1(RootSignatureFlags.None, rootParams));

        string shaderPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "atmosphere.hlsl");
        var vs = CompileShader(shaderPath, "VSMain", "vs_5_0");
        var ps = CompileShader(shaderPath, "PSMain", "ps_5_0");

        _pso = _device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
        {
            RootSignature = _rootSig,
            VertexShader = vs,
            PixelShader = ps,
            InputLayout = new InputLayoutDescription(),
            SampleMask = uint.MaxValue,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RasterizerState = new RasterizerDescription(CullMode.None, FillMode.Solid),
            BlendState = BlendDescription.Opaque,
            DepthStencilState = DepthStencilDescription.None,
            RenderTargetFormats = new[] { ColorFormat },
            SampleDescription = new SampleDescription(1, 0),
        });
    }

    private void CreateConstantBuffer()
    {
        int cbSize = (Marshal.SizeOf<AtmosphereConstants>() + 255) & ~255;
        _cb = _device.CreateCommittedResource(
            new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)cbSize),
            ResourceStates.GenericRead);

        unsafe
        {
            void* ptr = null;
            _cb.Map(0, null, &ptr);
            _cbData = (AtmosphereConstants*)ptr;
        }

        _device.CreateConstantBufferView(
            new ConstantBufferViewDescription(_cb.GPUVirtualAddress, (uint)cbSize),
            CpuHandle(SlotCb));
    }

    private void CreateTempTexture()
    {
        _temp = _device.CreateCommittedResource(
            new HeapProperties(HeapType.Default),
            HeapFlags.None,
            ResourceDescription.Texture2D(
                ColorFormat,
                (uint)_width, (uint)_height,
                1, 1, 1, 0,
                ResourceFlags.AllowRenderTarget),
            ResourceStates.PixelShaderResource,
            new ClearValue(ColorFormat, new Color4(0, 0, 0, 1)));

        _device.CreateRenderTargetView(_temp, null, _rtvHeap.GetCPUDescriptorHandleForHeapStart());
    }

    private static ShaderResourceViewDescription Texture2DSrv(Format format)
    {
        return new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
        };
    }

    private CpuDescriptorHandle CpuHandle(int slot)
    {
        var h = _heap.GetCPUDescriptorHandleForHeapStart();
        h.Ptr += (uint)slot * _cbvSrvDescSize;
        return h;
    }

    private GpuDescriptorHandle GpuHandle(int slot)
    {
        var h = _heap.GetGPUDescriptorHandleForHeapStart();
        h.Ptr += (uint)slot * _cbvSrvDescSize;
        return h;
    }

    public void SetInputs(ID3D12Resource sceneColor, ID3D12Resource position, ID3D12Resource velocity)
    {
        _sceneColor = sceneColor;

        _device.CreateShaderResourceView(sceneColor, Texture2DSrv(ColorFormat), CpuHandle(SlotScene));
        _device.CreateShaderResourceView(position, Texture2DSrv(GBuffer.Formats[0]), CpuHandle(SlotPosition));
        _device.CreateShaderResourceView(velocity,
            Texture2DSrv(GBuffer.Formats[GBuffer.VelocityIndex]), CpuHandle(SlotVelocity));
    }

    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;

        _width = width;
        _height = height;

        _temp?.Dispose();
        CreateTempTexture();
    }

    public void Render(ID3D12GraphicsCommandList cmd, AtmosphereConstants constants)
    {
        constants.Resolution = new Vector4(_width, _height, 1.0f / _width, 1.0f / _height);
        unsafe { *_cbData = constants; }

        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_temp,
                ResourceStates.PixelShaderResource, ResourceStates.RenderTarget)));

        var rtv = _rtvHeap.GetCPUDescriptorHandleForHeapStart();
        cmd.OMSetRenderTargets(rtv, null);

        cmd.SetPipelineState(_pso);
        cmd.SetGraphicsRootSignature(_rootSig);
        cmd.SetDescriptorHeaps(_heap);
        cmd.SetGraphicsRootDescriptorTable(0, GpuHandle(SlotScene));
        cmd.SetGraphicsRootDescriptorTable(1, GpuHandle(SlotCb));

        cmd.RSSetViewport(new Viewport(0, 0, _width, _height));
        cmd.RSSetScissorRect(new Vortice.RawRect(0, 0, _width, _height));
        cmd.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
        cmd.DrawInstanced(3, 1, 0, 0);

        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_temp,
                ResourceStates.RenderTarget, ResourceStates.CopySource)));
        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_sceneColor,
                ResourceStates.PixelShaderResource, ResourceStates.CopyDest)));

        cmd.CopyResource(_sceneColor, _temp);

        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_sceneColor,
                ResourceStates.CopyDest, ResourceStates.PixelShaderResource)));
        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_temp,
                ResourceStates.CopySource, ResourceStates.PixelShaderResource)));
    }

    private static byte[] CompileShader(string path, string entry, string profile)
    {
        Compiler.CompileFromFile(path, null, null, entry, profile,
            ShaderFlags.Debug | ShaderFlags.SkipOptimization, out var blob, out var errors);
        if (blob == null)
            throw new Exception($"{profile} error: {errors?.AsString()}");
        byte[] bytes = new byte[blob.BufferSize];
        Marshal.Copy(blob.BufferPointer, bytes, 0, bytes.Length);
        return bytes;
    }

    public void Dispose()
    {
        unsafe { _cb?.Unmap(0, null); }
        _cb?.Dispose();
        _temp?.Dispose();
        _rtvHeap?.Dispose();
        _heap?.Dispose();
        _pso?.Dispose();
        _rootSig?.Dispose();
    }
}