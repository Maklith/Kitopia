using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Silk.NET.Core.Contexts;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;

namespace KitopiaBenchmark;

internal static unsafe class ColorShaderProbe
{
    public static void Run()
    {
        using var d3d11 = new D3D11(new DefaultNativeContext("d3d11"));
        ComPtr<ID3D11Device> device = default;
        ComPtr<ID3D11DeviceContext> context = default;
        var featureLevel = D3DFeatureLevel.Level110;
        Marshal.ThrowExceptionForHR(d3d11.CreateDevice(null, D3DDriverType.Hardware,
            IntPtr.Zero, (uint)CreateDeviceFlag.BgraSupport, &featureLevel, 1,
            D3D11.SdkVersion, device.GetAddressOf(), null, context.GetAddressOf()));
        try
        {
            VerifySdr(device, context);
            VerifyHdr(device, context);
            Console.WriteLine("D3D11 color shader self-test passed: SDR channel order and HDR matrix/transfer.");
        }
        finally
        {
            context.Dispose();
            device.Dispose();
        }
    }

    private static void VerifySdr(ComPtr<ID3D11Device> device, ComPtr<ID3D11DeviceContext> context)
    {
        var rgba = new byte[] { 17, 51, 129, 255 };
        using var texture = CreateTexture(device, Format.FormatR8G8B8A8Unorm, rgba, 4);
        texture.QueryInterface(out ComPtr<ID3D11Resource> resource);
        using (resource)
        using (var converter = new D3D11ColorConverter(device, context, 1, 1,
                   Format.FormatR8G8B8A8Unorm, false, null, 1, 0, 0, 1, 1))
        {
            converter.CopySource(resource);
            using var result = converter.Convert();
            var pixel = result.At<Vec4b>(0, 0);
            AssertPixel(pixel, 129, 51, 17, 255, "SDR");
            VerifyRenderTarget(device, context, texture, Format.FormatR8G8B8A8Unorm, false, null,
                1f, 129, 51, 17, 255, "SDR render target");
        }
    }

    private static void VerifyHdr(ComPtr<ID3D11Device> device, ComPtr<ID3D11DeviceContext> context)
    {
        var rgba = new Half[] { (Half)0.25f, (Half)0.5f, (Half)0.75f, (Half)1f };
        using var texture = CreateTexture(device, Format.FormatR16G16B16A16Float, rgba, 8);
        texture.QueryInterface(out ComPtr<ID3D11Resource> resource);
        using (resource)
        using (var converter = new D3D11ColorConverter(device, context, 1, 1,
                   Format.FormatR16G16B16A16Float, true, HdrTestMatrix(), 0.05f, 0, 0, 1, 1))
        {
            converter.CopySource(resource);
            using var result = converter.Convert();
            var pixel = result.At<Vec4b>(0, 0);
            AssertPixel(pixel, ToByte(0.475f), ToByte(0.375f), ToByte(0.25f), 255, "HDR");
            VerifyRenderTarget(device, context, texture, Format.FormatR16G16B16A16Float, true,
                HdrTestMatrix(), 0.05f, ToByte(0.475f), ToByte(0.375f), ToByte(0.25f), 255,
                "HDR render target");
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_outputResource")]
    private static extern ref ComPtr<ID3D11Resource> OutputResource(D3D11ColorConverter converter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_stagingResource")]
    private static extern ref ComPtr<ID3D11Resource> StagingResource(D3D11ColorConverter converter);

    private static void VerifyRenderTarget(ComPtr<ID3D11Device> device,
        ComPtr<ID3D11DeviceContext> context, ComPtr<ID3D11Texture2D> sourceTexture, Format sourceFormat,
        bool hdr, float[,]? matrix, float whiteScale, byte b, byte g, byte r, byte a, string label)
    {
        sourceTexture.QueryInterface(out ComPtr<ID3D11Resource> source);
        using (source)
        using (var converter = new D3D11ColorConverter(device, context, 1, 1, sourceFormat, hdr,
                   matrix, whiteScale, 0, 0, 1, 1))
        {
            var outputDescription = new Texture2DDesc
            {
                BindFlags = (uint)BindFlag.RenderTarget,
                Format = Format.FormatB8G8R8A8Unorm,
                Width = 1,
                Height = 1,
                MipLevels = 1,
                ArraySize = 1,
                SampleDesc = { Count = 1, Quality = 0 },
                Usage = Usage.Default
            };
            ComPtr<ID3D11Texture2D> outputTexture = default;
            Marshal.ThrowExceptionForHR(device.CreateTexture2D(&outputDescription, null, ref outputTexture));
            using (outputTexture)
            {
                outputTexture.QueryInterface(out ComPtr<ID3D11Resource> output);
                using (output)
                {
                    var stagingDescription = outputDescription;
                    stagingDescription.BindFlags = (uint)BindFlag.None;
                    stagingDescription.CPUAccessFlags = (uint)CpuAccessFlag.Read;
                    stagingDescription.Usage = Usage.Staging;
                    ComPtr<ID3D11Texture2D> stagingTexture = default;
                    Marshal.ThrowExceptionForHR(device.CreateTexture2D(&stagingDescription, null,
                        ref stagingTexture));
                    using (stagingTexture)
                    {
                        stagingTexture.QueryInterface(out ComPtr<ID3D11Resource> staging);
                        using (staging)
                        {
                            converter.CopySource(source);
                            converter.RenderTo(output.Handle, 1, 1);
                            if (OutputResource(converter).Handle != null || StagingResource(converter).Handle != null)
                                throw new InvalidOperationException($"{label} allocated CPU readback textures during direct rendering.");
                            context.Handle->CopyResource(staging.Handle, output.Handle);
                            context.Handle->Flush();
                            var mapped = new MappedSubresource();
                            Marshal.ThrowExceptionForHR(context.Handle->Map(staging.Handle, 0, Map.Read, 0,
                                &mapped));
                            try
                            {
                                var bytes = (byte*)mapped.PData;
                                AssertPixel(new Vec4b(bytes[0], bytes[1], bytes[2], bytes[3]),
                                    b, g, r, a, label);
                            }
                            finally
                            {
                                context.Handle->Unmap(staging.Handle, 0);
                            }

                            using var fallback = converter.Convert();
                            AssertPixel(fallback.At<Vec4b>(0, 0), b, g, r, a, $"{label} CPU fallback");
                            var readbackOutput = OutputResource(converter).Handle;
                            var readbackStaging = StagingResource(converter).Handle;
                            converter.CopySource(source);
                            using var repeated = converter.Convert();
                            AssertPixel(repeated.At<Vec4b>(0, 0), b, g, r, a, $"{label} repeated readback");
                            if (OutputResource(converter).Handle != readbackOutput ||
                                StagingResource(converter).Handle != readbackStaging)
                                throw new InvalidOperationException($"{label} did not reuse its readback textures.");
                        }
                    }
                }
            }
        }
    }
    private static ComPtr<ID3D11Texture2D> CreateTexture<T>(ComPtr<ID3D11Device> device, Format format,
        T[] pixels, uint rowPitch) where T : unmanaged
    {
        ComPtr<ID3D11Texture2D> texture = default;
        var desc = new Texture2DDesc
        {
            Format = format,
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            SampleDesc = { Count = 1, Quality = 0 },
            Usage = Usage.Default
        };
        fixed (T* pixelPointer = pixels)
        {
            var initial = new SubresourceData
            {
                PSysMem = pixelPointer,
                SysMemPitch = rowPitch,
                SysMemSlicePitch = rowPitch
            };
            Marshal.ThrowExceptionForHR(device.CreateTexture2D(&desc, &initial, ref texture));
        }
        return texture;
    }

    private static float[,] HdrTestMatrix() => new float[,]
    {
        { 0.3f, 0.2f, 0.1f },
        { 0.1f, 0.4f, 0.2f },
        { 0.2f, 0.1f, 0.5f }
    };

    private static byte ToByte(float linear) => (byte)Math.Clamp(
        Math.Round(Math.Pow(linear, 1.0 / 2.2) * 255), 0, 255);

    private static void AssertPixel(Vec4b pixel, byte b, byte g, byte r, byte a, string path)
    {
        if (pixel.Item0 != b || pixel.Item1 != g || pixel.Item2 != r || pixel.Item3 != a)
            throw new InvalidOperationException(
                $"{path} shader returned BGRA({pixel.Item0},{pixel.Item1},{pixel.Item2},{pixel.Item3}); " +
                $"expected ({b},{g},{r},{a}).");
    }
}
