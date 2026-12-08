using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace DX12Lab;

[StructLayout(LayoutKind.Sequential, Pack = 16)]
public struct TaaConstants
{
    public Vector4 Resolution;
    public float BlendFactor;
    public int HistoryValid;
    public int ClampEnabled;
    public int ReprojectionEnabled;
}

public class TemporalAA : IDisposable
{
    private const Format HistoryFormat = Format.R16G16B16A16_Float;

    private const int SlotCurrent = 0;
    private const int SlotVelocity = 1;
    private const int SlotHistory0 = 2;
    private const int SlotCb = 4;
    private const int SlotCount = 5;

    private readonly ID3D12Device _device;

    private readonly ID3D12Resource[] _history = new ID3D12Resource[2];
    private ID3D12Resource _sceneColor;

    private ID3D12DescriptorHeap _rtvHeap;
    private ID3D12DescriptorHeap _heap;
    private uint _rtvDescSize;
    private uint _cbvSrvDescSize;

    private ID3D12RootSignature _rootSig;
    private ID3D12PipelineState _resolvePso;
    private ID3D12PipelineState _velocityViewPso;

    private ID3D12Resource _cb;
    private unsafe TaaConstants* _cbData;

    private int _width, _height;
    private int _current;
    private bool _historyValid;

    public bool HistoryValid => _historyValid;

    public TemporalAA(ID3D12Device device, int width, int height)
    {
        _device = device;
        _width = width;
        _height = height;

        _cbvSrvDescSize = _device.GetDescriptorHandleIncrementSize(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        _rtvDescSize = _device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);

        _rtvHeap = _device.CreateDescriptorHeap(
            new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 2));

        _heap = _device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
            SlotCount, DescriptorHeapFlags.ShaderVisible));

        CreateRootSignatureAndPsos();
        CreateConstantBuffer();
        CreateHistoryTextures();
    }

    private void CreateRootSignatureAndPsos()
    {
        var rootParams = new RootParameter1[]
        {
            new RootParameter1(
                new RootDescriptorTable1(new DescriptorRange1(
                    DescriptorRangeType.ShaderResourceView, 1, 0)),
                ShaderVisibility.Pixel),
            new RootParameter1(
                new RootDescriptorTable1(new DescriptorRange1(
                    DescriptorRangeType.ShaderResourceView, 1, 1)),
                ShaderVisibility.Pixel),
            new RootParameter1(
                new RootDescriptorTable1(new DescriptorRange1(
                    DescriptorRangeType.ShaderResourceView, 1, 2)),
                ShaderVisibility.Pixel),
            new RootParameter1(
                new RootDescriptorTable1(new DescriptorRange1(
                    DescriptorRangeType.ConstantBufferView, 1, 0)),
                ShaderVisibility.Pixel),
        };

        var pointSampler = new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunction = ComparisonFunction.Always,
            MaxLOD = float.MaxValue,
        };

        var linearSampler = new StaticSamplerDescription(ShaderVisibility.Pixel, 1, 0)
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunction = ComparisonFunction.Always,
            MaxLOD = float.MaxValue,
        };

        _rootSig = _device.CreateRootSignature(
            new RootSignatureDescription1(
                RootSignatureFlags.None,
                rootParams, new[] { pointSampler, linearSampler }));

        string shaderPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "taa_resolve.hlsl");
        var vs = CompileShader(shaderPath, "VSMain", "vs_5_0");
        var psResolve = CompileShader(shaderPath, "PSResolve", "ps_5_0");
        var psView = CompileShader(shaderPath, "PSVelocityView", "ps_5_0");

        _resolvePso = CreatePso(vs, psResolve);
        _velocityViewPso = CreatePso(vs, psView);
    }

    private ID3D12PipelineState CreatePso(byte[] vs, byte[] ps)
    {
        return _device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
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
            RenderTargetFormats = new[] { HistoryFormat },
            SampleDescription = new SampleDescription(1, 0),
        });
    }

    private void CreateConstantBuffer()
    {
        int cbSize = (Marshal.SizeOf<TaaConstants>() + 255) & ~255;
        _cb = _device.CreateCommittedResource(
            new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer((ulong)cbSize),
            ResourceStates.GenericRead);

        unsafe
        {
            void* ptr = null;
            _cb.Map(0, null, &ptr);
            _cbData = (TaaConstants*)ptr;
        }

        _device.CreateConstantBufferView(
            new ConstantBufferViewDescription(_cb.GPUVirtualAddress, (uint)cbSize),
            CpuHandle(SlotCb));
    }

    private void CreateHistoryTextures()
    {
        var rtv = _rtvHeap.GetCPUDescriptorHandleForHeapStart();
        for (int i = 0; i < 2; i++)
        {
            _history[i] = _device.CreateCommittedResource(
                new HeapProperties(HeapType.Default),
                HeapFlags.None,
                ResourceDescription.Texture2D(
                    HistoryFormat,
                    (uint)_width, (uint)_height,
                    1, 1, 1, 0,
                    ResourceFlags.AllowRenderTarget),
                ResourceStates.PixelShaderResource,
                new ClearValue(HistoryFormat, new Color4(0, 0, 0, 1)));

            _device.CreateRenderTargetView(_history[i], null, rtv);
            rtv.Ptr += _rtvDescSize;

            _device.CreateShaderResourceView(_history[i], Texture2DSrv(HistoryFormat),
                CpuHandle(SlotHistory0 + i));
        }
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

    public void SetInputs(ID3D12Resource sceneColor, ID3D12Resource velocity)
    {
        _sceneColor = sceneColor;

        _device.CreateShaderResourceView(sceneColor, Texture2DSrv(HistoryFormat),
            CpuHandle(SlotCurrent));
        _device.CreateShaderResourceView(velocity, Texture2DSrv(GBuffer.Formats[GBuffer.VelocityIndex]),
            CpuHandle(SlotVelocity));
    }

    public void Reset()
    {
        _historyValid = false;
    }

    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;

        _width = width;
        _height = height;

        _history[0]?.Dispose();
        _history[1]?.Dispose();
        CreateHistoryTextures();

        _current = 0;
        _historyValid = false;
    }

    private void WriteConstants(float blendFactor, bool clampEnabled, bool reprojectionEnabled)
    {
        unsafe
        {
            _cbData->Resolution = new Vector4(_width, _height, 1.0f / _width, 1.0f / _height);
            _cbData->BlendFactor = blendFactor;
            _cbData->HistoryValid = _historyValid ? 1 : 0;
            _cbData->ClampEnabled = clampEnabled ? 1 : 0;
            _cbData->ReprojectionEnabled = reprojectionEnabled ? 1 : 0;
        }
    }

    private void BindCommon(ID3D12GraphicsCommandList cmd, int readIndex)
    {
        cmd.SetGraphicsRootSignature(_rootSig);
        cmd.SetDescriptorHeaps(_heap);
        cmd.SetGraphicsRootDescriptorTable(0, GpuHandle(SlotCurrent));
        cmd.SetGraphicsRootDescriptorTable(1, GpuHandle(SlotHistory0 + readIndex));
        cmd.SetGraphicsRootDescriptorTable(2, GpuHandle(SlotVelocity));
        cmd.SetGraphicsRootDescriptorTable(3, GpuHandle(SlotCb));

        cmd.RSSetViewport(new Viewport(0, 0, _width, _height));
        cmd.RSSetScissorRect(new Vortice.RawRect(0, 0, _width, _height));
        cmd.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
    }

    public void Resolve(ID3D12GraphicsCommandList cmd, float blendFactor,
        bool clampEnabled, bool reprojectionEnabled)
    {
        int read = _current;
        int write = 1 - _current;

        WriteConstants(blendFactor, clampEnabled, reprojectionEnabled);

        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_history[write],
                ResourceStates.PixelShaderResource, ResourceStates.RenderTarget)));

        var rtv = _rtvHeap.GetCPUDescriptorHandleForHeapStart();
        rtv.Ptr += (uint)write * _rtvDescSize;
        cmd.OMSetRenderTargets(rtv, null);

        cmd.SetPipelineState(_resolvePso);
        BindCommon(cmd, read);
        cmd.DrawInstanced(3, 1, 0, 0);

        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_history[write],
                ResourceStates.RenderTarget, ResourceStates.CopySource)));
        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_sceneColor,
                ResourceStates.PixelShaderResource, ResourceStates.CopyDest)));

        cmd.CopyResource(_sceneColor, _history[write]);

        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_sceneColor,
                ResourceStates.CopyDest, ResourceStates.PixelShaderResource)));
        cmd.ResourceBarrier(new ResourceBarrier(
            new ResourceTransitionBarrier(_history[write],
                ResourceStates.CopySource, ResourceStates.PixelShaderResource)));

        _current = write;
        _historyValid = true;
    }

    public void DrawVelocityView(ID3D12GraphicsCommandList cmd, CpuDescriptorHandle sceneColorRtv)
    {
        WriteConstants(0.0f, false, false);

        cmd.OMSetRenderTargets(sceneColorRtv, null);
        cmd.SetPipelineState(_velocityViewPso);
        BindCommon(cmd, _current);
        cmd.DrawInstanced(3, 1, 0, 0);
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
        _history[0]?.Dispose();
        _history[1]?.Dispose();
        _rtvHeap?.Dispose();
        _heap?.Dispose();
        _resolvePso?.Dispose();
        _velocityViewPso?.Dispose();
        _rootSig?.Dispose();
    }
}