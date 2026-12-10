using System.Globalization;
using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

internal sealed unsafe class D3D11ColorConverter : IDisposable {
    private const string ShaderTarget = "cs_5_0";

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(
        byte* sourceData,
        nuint sourceSize,
        byte* sourceName,
        void* defines,
        void* include,
        byte* entryPoint,
        byte* target,
        uint flags1,
        uint flags2,
        out IntPtr code,
        out IntPtr errors);

    private readonly ID3D11DeviceContext* _context;
    private readonly ComPtr<ID3D11Device1> _device1 = new();
    private readonly ComPtr<ID3D11Texture2D> _sourceTexture = new();
    private readonly ComPtr<ID3D11Resource> _sourceResource = new();
    private readonly ComPtr<ID3D11ShaderResourceView> _sourceView = new();
    private readonly ComPtr<ID3D11Texture2D> _outputTexture = new();
    private readonly ComPtr<ID3D11Resource> _outputResource = new();
    private readonly ComPtr<ID3D11UnorderedAccessView> _outputView = new();
    private readonly ComPtr<ID3D11Texture2D> _stagingTexture = new();
    private readonly ComPtr<ID3D11Resource> _stagingResource = new();
    private readonly ComPtr<ID3D11ComputeShader> _shader = new();
    private readonly ComPtr<ID3D11VertexShader> _vertexShader = new();
    private readonly ComPtr<ID3D11PixelShader> _pixelShader = new();
    private readonly int _startX;
    private readonly int _startY;
    private readonly int _captureWidth;
    private readonly int _captureHeight;
    private readonly int _width;
    private readonly int _height;
    private readonly string _computeColorTransform;
    private readonly string _pixelColorTransform;
    private bool _graphicsShadersCreated;

    public ID3D11Device1* Device => _device1.Handle;
    public ID3D11DeviceContext* Context => _context;
    public int Width => _width;
    public int Height => _height;
    public D3D11ColorConverter(ComPtr<ID3D11Device> device, ComPtr<ID3D11DeviceContext> context,
        uint sourceWidth, uint sourceHeight, Format sourceFormat, bool hdr, float[,]? hdrToSdrMatrix,
        float sdrWhiteLevelScale, int startX, int startY, int width, int height,
        int outputWidth = 0, int outputHeight = 0) {
        _context = context.Handle;
        _captureWidth = width;
        _captureHeight = height;
        _startX = startX;
        _startY = startY;
        _width = outputWidth > 0 ? outputWidth : width;
        _height = outputHeight > 0 ? outputHeight : height;
        var whiteScale = sdrWhiteLevelScale < 0.1f ? 1f : sdrWhiteLevelScale;
        _computeColorTransform = BuildColorTransform(hdr, hdrToSdrMatrix, whiteScale, false);
        _pixelColorTransform = BuildColorTransform(hdr, hdrToSdrMatrix, whiteScale, true);

        if (width <= 0 || height <= 0 || _width <= 0 || _height <= 0)
            throw new InvalidOperationException("The capture region is empty.");

        try {
            Marshal.ThrowExceptionForHR(device.QueryInterface(out _device1));
            var sourceDesc = new Texture2DDesc {
                BindFlags = (uint)BindFlag.ShaderResource,
                Format = sourceFormat,
                Width = sourceWidth,
                Height = sourceHeight,
                MipLevels = 1,
                ArraySize = 1,
                SampleDesc = { Count = 1, Quality = 0 },
                Usage = Usage.Default
            };
        Marshal.ThrowExceptionForHR(device.CreateTexture2D(&sourceDesc, null, ref _sourceTexture));
        Marshal.ThrowExceptionForHR(_sourceTexture.QueryInterface(out _sourceResource));
        Marshal.ThrowExceptionForHR(_device1.CreateShaderResourceView(_sourceResource.Handle,
            (ShaderResourceViewDesc*)null, _sourceView.GetAddressOf()));

        var outputDesc = new Texture2DDesc {
            BindFlags = (uint)BindFlag.UnorderedAccess,
            Format = Format.FormatR8G8B8A8Unorm,
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            SampleDesc = { Count = 1, Quality = 0 },
            Usage = Usage.Default
        };
        Marshal.ThrowExceptionForHR(device.CreateTexture2D(&outputDesc, null, ref _outputTexture));
        Marshal.ThrowExceptionForHR(_outputTexture.QueryInterface(out _outputResource));
        Marshal.ThrowExceptionForHR(_device1.CreateUnorderedAccessView(_outputResource.Handle,
            (UnorderedAccessViewDesc*)null, _outputView.GetAddressOf()));

        var stagingDesc = outputDesc;
        stagingDesc.BindFlags = (uint)BindFlag.None;
        stagingDesc.CPUAccessFlags = (uint)CpuAccessFlag.Read;
        stagingDesc.Usage = Usage.Staging;
        Marshal.ThrowExceptionForHR(device.CreateTexture2D(&stagingDesc, null, ref _stagingTexture));
        Marshal.ThrowExceptionForHR(_stagingTexture.QueryInterface(out _stagingResource));

        var shaderSource = BuildShader();
        var sourceBytes = System.Text.Encoding.ASCII.GetBytes(shaderSource);
        var entryBytes = "main\0"u8;
        var targetBytes = "cs_5_0\0"u8;
        IntPtr shaderCode = IntPtr.Zero;
        IntPtr shaderErrors = IntPtr.Zero;
        fixed (byte* sourcePointer = sourceBytes)
        fixed (byte* entryPointer = entryBytes)
        fixed (byte* targetPointer = targetBytes) {
            var result = D3DCompile(sourcePointer, (nuint)sourceBytes.Length, null, null, null,
                entryPointer, targetPointer, 0, 0, out shaderCode, out shaderErrors);
            try {
                if (result < 0) {
                    var error = shaderErrors == IntPtr.Zero
                        ? "Unknown D3DCompile error."
                        : Marshal.PtrToStringAnsi(GetBlobPointer(shaderErrors)) ?? "Unknown D3DCompile error.";
                    throw new InvalidOperationException($"Failed to compile D3D11 color shader: {error}",
                        Marshal.GetExceptionForHR(result));
                }

                var codePointer = GetBlobPointer(shaderCode);
                var codeSize = GetBlobSize(shaderCode);
                Marshal.ThrowExceptionForHR(_device1.CreateComputeShader((void*)codePointer, (nuint)codeSize,
                    (ID3D11ClassLinkage*)null, _shader.GetAddressOf()));
            }
            finally {
                if (shaderCode != IntPtr.Zero) Marshal.Release(shaderCode);
                if (shaderErrors != IntPtr.Zero) Marshal.Release(shaderErrors);
            }
        }
        }
        catch {
            Dispose();
            throw;
        }
    }

    public TimeSpan LastGpuTime { get; private set; }
    public TimeSpan LastReadbackTime { get; private set; }
    private long _lastStartedAt;

    public void CopySource(ComPtr<ID3D11Resource> source) {
        _lastStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _context->CopyResource(_sourceResource.Handle, source.Handle);
    }

    public OpenCvSharp.Mat Convert() {
        DispatchShader();
        return ReadBack(copyPixels: true)!;
    }

    internal void DispatchShader() {
        if (_context == null || _sourceView.Handle == null || _outputView.Handle == null)
            throw new InvalidOperationException("The D3D11 color converter was not fully initialized.");
        _context->CSSetShader(_shader.Handle, null, 0);
        var sourceView = _sourceView.Handle;
        var outputView = _outputView.Handle;
        _context->CSSetShaderResources(0, 1, &sourceView);
        _context->CSSetUnorderedAccessViews(0, 1, &outputView, null);
        _context->Dispatch((uint)((_width + 15) / 16), (uint)((_height + 15) / 16), 1);
        ID3D11ShaderResourceView* nullSourceView = null;
        ID3D11UnorderedAccessView* nullOutputView = null;
        _context->CSSetShaderResources(0, 1, &nullSourceView);
        _context->CSSetUnorderedAccessViews(0, 1, &nullOutputView, null);
        _context->CSSetShader((ID3D11ComputeShader*)null, null, 0);
    }

    internal OpenCvSharp.Mat? ReadBack(bool copyPixels) {
        _context->CopyResource(_stagingResource.Handle, _outputResource.Handle);
        _context->Flush();

        var mapped = new MappedSubresource();
        Marshal.ThrowExceptionForHR(_context->Map(_stagingResource.Handle, 0, Map.Read, 0, &mapped));
        LastGpuTime = System.Diagnostics.Stopwatch.GetElapsedTime(_lastStartedAt);
        try {
            if (!copyPixels) return null;
            var cloneStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = new OpenCvSharp.Mat(_height, _width, OpenCvSharp.MatType.CV_8UC4);
            try {
                var rowBytes = checked(_width * 4);
                for (var y = 0; y < _height; y++) {
                    var source = (byte*)mapped.PData + y * mapped.RowPitch;
                    var destination = (byte*)result.DataPointer + y * rowBytes;
                    Buffer.MemoryCopy(source, destination, rowBytes, rowBytes);
                }
                LastReadbackTime = System.Diagnostics.Stopwatch.GetElapsedTime(cloneStarted);
                return result;
            }
            catch {
                result.Dispose();
                throw;
            }
        }
        finally {
            _context->Unmap(_stagingResource.Handle, 0);
        }
    }

    public void RenderTo(ID3D11Resource* target, uint outputWidth, uint outputHeight) {
        if (_context == null || _sourceView.Handle == null || target == null)
            throw new InvalidOperationException("The D3D11 color converter was not fully initialized.");
        if (outputWidth < _width || outputHeight < _height)
            throw new ArgumentOutOfRangeException(nameof(outputWidth), "The NVENC surface cannot be smaller than the captured region.");
        if (!_graphicsShadersCreated) {
            CreateGraphicsShaders();
            _graphicsShadersCreated = true;
        }

        ComPtr<ID3D11RenderTargetView> renderTarget = default;
        try {
            Marshal.ThrowExceptionForHR(_device1.CreateRenderTargetView(target,
                (RenderTargetViewDesc*)null, renderTarget.GetAddressOf()));
            var view = renderTarget.Handle;
            _context->OMSetRenderTargets(1, &view, null);
            var viewport = new Viewport { Width = outputWidth, Height = outputHeight, MinDepth = 0, MaxDepth = 1 };
            _context->RSSetViewports(1, &viewport);
            _context->VSSetShader(_vertexShader.Handle, null, 0);
            _context->PSSetShader(_pixelShader.Handle, null, 0);
            var source = _sourceView.Handle;
            _context->PSSetShaderResources(0, 1, &source);
            _context->Draw(3, 0);
            ID3D11ShaderResourceView* nullSource = null;
            _context->PSSetShaderResources(0, 1, &nullSource);
            _context->PSSetShader((ID3D11PixelShader*)null, null, 0);
            _context->VSSetShader((ID3D11VertexShader*)null, null, 0);
            ID3D11RenderTargetView* nullTarget = null;
            _context->OMSetRenderTargets(1, &nullTarget, null);
        }
        finally {
            renderTarget.Dispose();
        }
    }

    private void CreateGraphicsShaders() {
        CreateVertexShader(BuildVertexShader());
        CreatePixelShader(BuildPixelShader());
    }

    private void CreateVertexShader(string source) {
        Compile(source, "main\0"u8, "vs_5_0\0"u8, (code, size) =>
            Marshal.ThrowExceptionForHR(_device1.CreateVertexShader((void*)code, size,
                (ID3D11ClassLinkage*)null, _vertexShader.GetAddressOf())));
    }

    private void CreatePixelShader(string source) {
        Compile(source, "main\0"u8, "ps_5_0\0"u8, (code, size) =>
            Marshal.ThrowExceptionForHR(_device1.CreatePixelShader((void*)code, size,
                (ID3D11ClassLinkage*)null, _pixelShader.GetAddressOf())));
    }

    private static void Compile(string source, ReadOnlySpan<byte> entry, ReadOnlySpan<byte> target,
        Action<IntPtr, nuint> createShader) {
        var sourceBytes = System.Text.Encoding.ASCII.GetBytes(source);
        fixed (byte* sourcePointer = sourceBytes)
        fixed (byte* entryPointer = entry)
        fixed (byte* targetPointer = target) {
            var result = D3DCompile(sourcePointer, (nuint)sourceBytes.Length, null, null, null,
                entryPointer, targetPointer, 0, 0, out var shaderCode, out var shaderErrors);
            try {
                if (result < 0) {
                    var error = shaderErrors == IntPtr.Zero
                        ? "Unknown D3DCompile error."
                        : Marshal.PtrToStringAnsi(GetBlobPointer(shaderErrors)) ?? "Unknown D3DCompile error.";
                    throw new InvalidOperationException($"Failed to compile D3D11 graphics shader: {error}",
                        Marshal.GetExceptionForHR(result));
                }
                createShader(GetBlobPointer(shaderCode), GetBlobSize(shaderCode));
            }
            finally {
                if (shaderCode != IntPtr.Zero) Marshal.Release(shaderCode);
                if (shaderErrors != IntPtr.Zero) Marshal.Release(shaderErrors);
            }
        }
    }

    private string BuildVertexShader() => """
        struct VertexOutput { float4 position : SV_Position; };
        VertexOutput main(uint vertexId : SV_VertexID) {
            float2 corner = float2((vertexId << 1) & 2, vertexId & 2);
            VertexOutput output;
            output.position = float4(corner * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
            return output;
        }
        """;

    private string BuildShader() => $$"""
        Texture2D<float4> Input : register(t0);
        RWTexture2D<float4> Output : register(u0);
        [numthreads(16, 16, 1)]
        void main(uint3 id : SV_DispatchThreadID) {
            if (id.x >= {{_width}} || id.y >= {{_height}}) return;
        uint sampleX = (id.x * {{_captureWidth}} / {{_width}}) + {{_startX}};
        uint sampleY = (id.y * {{_captureHeight}} / {{_height}}) + {{_startY}};
        float4 color = Input.Load(int3(sampleX, sampleY, 0));
            {{_computeColorTransform}}
        }
        """;

    private string BuildPixelShader() => $$"""
        Texture2D<float4> Input : register(t0);
        float4 main(float4 position : SV_Position) : SV_Target {
            uint2 outputPosition = min((uint2)position.xy, uint2({{_width - 1}}, {{_height - 1}}));
            uint2 sourcePosition = uint2(outputPosition.x * {{_captureWidth}} / {{_width}}, outputPosition.y * {{_captureHeight}} / {{_height}}) + uint2({{_startX}}, {{_startY}});
            float4 color = Input.Load(int3(sourcePosition, 0));
            {{_pixelColorTransform}}
        }
        """;

    private static string BuildColorTransform(bool hdr, float[,]? matrix, float whiteScale, bool renderTarget) {
        if (!hdr || matrix == null)
            return renderTarget ? "return color;" : "Output[id.xy] = color.zyxw;";

        var transform = $"float3 transformed = float3(dot(color.rgb, float3({F(matrix[2, 0])}, {F(matrix[2, 1])}, {F(matrix[2, 2])})), " +
                        $"dot(color.rgb, float3({F(matrix[1, 0])}, {F(matrix[1, 1])}, {F(matrix[1, 2])})), " +
                        $"dot(color.rgb, float3({F(matrix[0, 0])}, {F(matrix[0, 1])}, {F(matrix[0, 2])})));\n" +
                        $"float3 mapped = pow(max(transformed / {F(whiteScale)}, 0.0), 1.0 / 2.2);\n";
        return transform + (renderTarget
            ? "return float4(saturate(mapped.zyx), 1.0);"
            : "Output[id.xy] = float4(saturate(mapped), 1.0);");
    }

    private static string F(float value) {
        var literal = value.ToString("R", CultureInfo.InvariantCulture);
        return literal.Contains('.') || literal.Contains('E') ? literal : literal + ".0";
    }

    private static IntPtr GetBlobPointer(IntPtr blob) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)((void**)(*(void***)blob))[3])(blob);

    private static nuint GetBlobSize(IntPtr blob) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, nuint>)((void**)(*(void***)blob))[4])(blob);

    public void Dispose() {
        _device1.Dispose();
        _pixelShader.Dispose();
        _vertexShader.Dispose();
        _shader.Dispose();
        _stagingResource.Dispose();
        _stagingTexture.Dispose();
        _outputView.Dispose();
        _outputResource.Dispose();
        _outputTexture.Dispose();
        _sourceView.Dispose();
        _sourceResource.Dispose();
        _sourceTexture.Dispose();
    }
}
