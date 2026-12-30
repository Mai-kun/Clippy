#if WINDOWS
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Clippy;

/// <summary>One same-device BGRA render target, reused by the synchronous encoder under the capture lock.</summary>
internal sealed partial class D3D11Scaler : IDisposable
{
    // The full-screen triangle covers the entire viewport. The linear sampler uses normalized
    // coordinates at pixel centers, with four subpixel samples to soften aliasing on fine detail.
    private const string Shader = """
        Texture2D picture : register(t0);
        SamplerState linearClamp : register(s0);
        // Both shaders must agree on register order, including SV_Position.
        struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };
        Vertex vertex(uint id : SV_VertexID)
        {
            Vertex result;
            result.uv = float2((id << 1) & 2, id & 2);
            result.position = float4(result.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return result;
        }
        float4 pixel(Vertex input) : SV_Target
        {
            float2 uv = input.uv;
            float2 a = float2(ddx(uv.x), ddy(uv.y)) * 0.25;
            float2 b = float2(a.x, -a.y);
            return 0.25 * (picture.Sample(linearClamp, uv - a) + picture.Sample(linearClamp, uv + a)
                         + picture.Sample(linearClamp, uv - b) + picture.Sample(linearClamp, uv + b));
        }
        """;

    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext context;
    private readonly ID3D11VertexShader vertex;
    private readonly ID3D11PixelShader pixel;
    private readonly ID3D11SamplerState sampler;
    private readonly ID3D11RenderTargetView target;
    private readonly (nint Texture, ID3D11ShaderResourceView? View)[] inputs;
    private int next;
    private ID3D11Texture2D? copy;
    private readonly int width, height;
    internal ID3D11Texture2D Output { get; }

    internal D3D11Scaler(ID3D11Device device, ID3D11DeviceContext context, int width, int height, int poolSize)
    {
        this.device = device;
        this.context = context;
        this.width = width;
        this.height = height;
        inputs = new (nint, ID3D11ShaderResourceView?)[poolSize];
        try
        {
            using var vs = Compile("vertex", "vs_5_0");
            using var ps = Compile("pixel", "ps_5_0");
            vertex = device.CreateVertexShader(vs);
            pixel = device.CreatePixelShader(ps);
            sampler = device.CreateSamplerState(SamplerDescription.LinearClamp);
            Output = Texture((uint)width, (uint)height, BindFlags.RenderTarget | BindFlags.ShaderResource);
            target = device.CreateRenderTargetView(Output);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private ID3D11Texture2D Texture(uint w, uint h, BindFlags flags) =>
        device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, w, h, 1, 1, flags));

    private ID3D11ShaderResourceView? Cached(ID3D11Texture2D source)
    {
        // The views keep their textures alive, so a pointer cannot be recycled while cached.
        foreach (var item in inputs)
            if (item.Texture == source.NativePointer)
                return item.View;
        return null;
    }

    private ID3D11ShaderResourceView Input(ID3D11Texture2D source)
    {
        // Some pool textures cannot be sampled directly. Only these need one GPU copy.
        if (copy is null)
        {
            if (Cached(source) is { } direct) return direct;
            var desc = source.Description;
            if ((desc.BindFlags & BindFlags.ShaderResource) == 0)
                copy = Texture(desc.Width, desc.Height, BindFlags.ShaderResource);
        }
        if (copy is not null)
        {
            context.CopyResource(copy, source);
            source = copy;
            if (Cached(source) is { } copied) return copied;
        }
        var view = device.CreateShaderResourceView(source);
        inputs[next].View?.Dispose();
        inputs[next] = (source.NativePointer, view);
        next = (next + 1) % inputs.Length;
        return view;
    }

    internal void Draw(ID3D11Texture2D source)
    {
        var input = Input(source);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.RSSetViewport(0, 0, width, height);
        context.VSSetShader(vertex);
        context.PSSetShader(pixel);
        context.PSSetSampler(0, sampler);
        context.OMSetRenderTargets(target, null);
        try
        {
            context.PSSetShaderResource(0, input);
            context.Draw(3, 0);
        }
        finally
        {
            context.PSUnsetShaderResource(0);
            context.OMSetRenderTargets(ReadOnlySpan<ID3D11RenderTargetView>.Empty, null);
        }
    }

    internal void ReleaseInputs()
    {
        foreach (var item in inputs) item.View?.Dispose();
        Array.Clear(inputs);
        copy?.Dispose();
        copy = null;
    }

    public void Dispose()
    {
        // The immediate context belongs exclusively to this recorder and retains bound shaders.
        context.ClearState();
        ReleaseInputs();
        target?.Dispose();
        Output?.Dispose();
        sampler?.Dispose();
        pixel?.Dispose();
        vertex?.Dispose();
    }

    private static Blob Compile(string entry, string profile)
    {
        int hr = D3DCompile(Shader, (nuint)Shader.Length, 0, 0, 0, entry, profile, 0, 0, out var code, out var errors);
        using var messages = errors != 0 ? new Blob(errors) : null;
        if (hr >= 0 && code != 0) return new Blob(code);
        if (code != 0) Marshal.Release(code);
        throw new InvalidOperationException($"D3DCompile failed (0x{hr:X8}): {messages?.AsString()}");
    }

    [LibraryImport("d3dcompiler_47.dll", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3DCompile(string source, nuint length, nint name, nint macros, nint include,
        string entry, string profile, uint flags, uint effects, out nint code, out nint errors);
}
#endif
