using System.Diagnostics;
using System.Numerics;
using Arkive.Core.Viewer.Shaders;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Arkive.App;

internal sealed class NativeSceneCompositor(ID3D11Device device, ID3D11DeviceContext context) : IDisposable
{
    // Work in linear HDR until the final display pass. Source alpha is coverage, not light intensity.
    internal static readonly Lazy<Task> Warmup = NativeShaders.Warmup(Source, "Composite", "CompositeLdr", "Bright", "StudioBright", "BlurX", "BlurY", "Smooth", "Resolve2x", "VS", "FxaaComposite", "FxaaVS");
    private const string Source = """
        Texture2D source : register(t0);
        Texture2D nearGlow : register(t1);
        Texture2D farGlow : register(t2);
        Texture2D scene : register(t3);
        Texture2D offsets : register(t4);
        Texture2D gradeMap : register(t5);
        Texture2D wideGlow : register(t6);
        Texture2D transmission : register(t7);
        Texture2D outerGlow : register(t8);
        Texture2D halo : register(t9);
        cbuffer ImageAdjustments : register(b1) { float4 adjustments; };
        cbuffer Grade : register(b0) { float4 shadows, midtones, highlights, exposure, bloom, tone, curve; };
        SamplerState linearClamp : register(s0);
        struct Quad { float4 pos : SV_Position; float2 uv : TEXCOORD; };
        Quad VS(uint i : SV_VertexID) {
            Quad o;
            o.uv = float2((i << 1) & 2, i & 2);
            o.pos = float4(o.uv * float2(2,-2) + float2(-1,1), 0, 1);
            return o;
        }
        // The installed FXAA shader reads TEXCOORD0 from register zero.
        struct FxaaQuad { float2 uv : TEXCOORD0; float4 span : TEXCOORD1; float4 pos : SV_Position; };
        FxaaQuad FxaaVS(uint i : SV_VertexID) {
            Quad q = VS(i);
            FxaaQuad o;
            o.uv = q.uv;
            o.span = 0;
            o.pos = q.pos;
            return o;
        }
        float3 display(float2 uv) { return source.SampleLevel(linearClamp, uv, 0).rgb; }
        float4 Resolve2x(Quad p) : SV_Target {
            return source.SampleLevel(linearClamp,p.uv,0);
        }
        float luma(float3 c) { return sqrt(dot(c, float3(.299,.587,.114))); }
        float4 Smooth(Quad p) : SV_Target {
            uint w,h;
            source.GetDimensions(w,h);
            float2 d = 1.0/float2(w,h), uv = p.uv;
            float4 center = source.Load(int3(p.pos.xy,0));
            float a = luma(display(uv-d)), b = luma(display(uv+float2(d.x,-d.y)));
            float c = luma(display(uv+float2(-d.x,d.y))), e = luma(display(uv+d));
            float m = luma(center.rgb);
            float low = min(m,min(min(a,b),min(c,e))), high = max(m,max(max(a,b),max(c,e)));
            if (high-low < max(.035, high*.12)) return center;
            float2 axis = float2(c+e-a-b,a+c-b-e);
            float slope = min(abs(axis.x),abs(axis.y)) + max(.008,(a+b+c+e)*.03125);
            float2 stepUV = clamp(axis/slope,-6,6)*d;
            float3 inner = .5*(display(uv-stepUV/6)+display(uv+stepUV/6));
            float3 outer = .5*inner + .25*(display(uv-stepUV*.5)+display(uv+stepUV*.5));
            float y = luma(outer);
            float3 edge = y < low || y > high ? inner : outer;
            // An isolated highlight, hair tip or tiny gap has no diagonal gradient. Smooth
            // it with axial neighbours only when the centre lies outside all four corners.
            float outside = max(m-max(max(a,b),max(c,e)),min(min(a,b),min(c,e))-m);
            if (outside > .15*(high-low)) {
                float3 crossMean = .25*(display(uv+float2(d.x,0))+display(uv-float2(d.x,0))+
                                        display(uv+float2(0,d.y))+display(uv-float2(0,d.y)));
                edge = lerp(edge,crossMean,.35*saturate(outside/(high-low)));
            }
            return float4(edge,center.a);
        }
        float3 light(float2 uv) { return min(65504, max(0, source.SampleLevel(linearClamp, uv, 0).rgb)); }
        float peak(float3 c) { return max(c.r, max(c.g, c.b)); }
        float4 background(uint2 pixel, float coverage, float2 extent) {
            float4 distortion = offsets.Load(int3(pixel,0));
            float2 uv = (pixel+.5+(distortion.xy-distortion.zw)*255)/extent;
            uint w,h;
            transmission.GetDimensions(w,h);
            float3 filter = w > 0 ? transmission.Load(int3(pixel,0)).rgb : 1;
            float4 behind = scene.SampleLevel(linearClamp,uv,0);
            return float4(behind.rgb * filter * (1-saturate(coverage)), behind.a);
        }
        float3 extractGlow(uint2 pixel, float2 extent, bool studio) {
            float4 fx = source.Load(int3(pixel,0));
            float3 c = fx.rgb;
            float threshold = 1;
            if (studio || highlights.w > 0) {
                c += background(pixel,fx.a,extent).rgb;
                if (!studio) threshold = tone.x;
            }
            if (adjustments.w > 0) c *= adjustments.x;
            c = clamp(c,0,65504);
            float m = peak(c);
            if (highlights.w > 0)
                return c * (saturate((m-threshold)*.5) * min(1,64/max(m,.0001)));
            float knee = max(.001,threshold * .5);
            float s = saturate((m - threshold + knee)/(2*knee));
            float excess = max(s*s*knee, m - threshold);
            return c * (min(excess,64) / max(m, .0001));
        }
        float4 brightPass(Quad p, bool studio) {
            uint w,h;
            source.GetDimensions(w,h);
            uint2 size = uint2(w,h), start = uint2(p.pos.xy)*2;
            float3 sum = 0;
            [unroll] for (uint i=0; i<4; i++)
                sum += extractGlow(min(start+uint2(i&1,i>>1),size-1),size,studio);
            return float4(sum*.25,1);
        }
        float4 Bright(Quad p) : SV_Target { return brightPass(p,false); }
        float4 StudioBright(Quad p) : SV_Target { return brightPass(p,true); }
        float4 blur(float2 uv, float2 axis) {
            uint w,h;
            source.GetDimensions(w,h);
            float2 d = axis * (highlights.w > 0 ? min(tone.z,2) : 1) / float2(w,h);
            return float4(light(uv) * .227027
                + (light(uv + 1.3846*d) + light(uv - 1.3846*d)) * .316216
                + (light(uv + 3.2308*d) + light(uv - 3.2308*d)) * .070270, 1);
        }
        float4 BlurX(Quad p) : SV_Target { return blur(p.uv, float2(1,0)); }
        float4 BlurY(Quad p) : SV_Target { return blur(p.uv, float2(0,1)); }
        float3 grade(float3 linearColour) {
            float3 c = lerp(12.92*linearColour,1.055*pow(linearColour,1/2.4)-.055,step(.0031308,linearColour));
            c = pow(saturate((c-shadows.xyz)/max(.01,highlights.xyz)),max(.01,midtones.xyz));
            c = lerp(c,dot(c,float3(.3,.59,.11)),saturate(shadows.w));
            if (midtones.w > 0) {
                float blue = c.b*15;
                float2 uv = (c.rg*15+.5+float2(16*floor(blue),0))/float2(256,16);
                c = lerp(gradeMap.SampleLevel(linearClamp,uv,0).rgb,
                    gradeMap.SampleLevel(linearClamp,uv+float2(1.0/16,0),0).rgb,frac(blue));
            }
            return lerp(c/12.92,pow((c+.055)/1.055,2.4),step(.04045,c));
        }
        float4 compositeColour(Quad p, bool opaqueBackdrop) {
            float4 fx = source.Load(int3(p.pos.xy,0));
            float3 a = nearGlow.Sample(linearClamp,p.uv).rgb;
            float3 b = farGlow.Sample(linearClamp,p.uv).rgb;
            float3 c0 = wideGlow.Sample(linearClamp,p.uv).rgb;
            float3 d = outerGlow.Sample(linearClamp,p.uv).rgb;
            float3 e = halo.Sample(linearClamp,p.uv).rgb;
            float shift = highlights.w > 0 ? clamp(log2(max(tone.z*.5,1)),0,4) : 0;
            float3 glow = .16*lerp(lerp(a,b,saturate(shift)),c0,saturate(shift-1))
                        + .14*lerp(lerp(b,c0,saturate(shift)),d,saturate(shift-1))
                        + .10*lerp(lerp(c0,d,saturate(shift)),e,saturate(shift-1));
            glow = lerp(glow,.16*c0+.24*e,saturate((shift-2)*.5));
            uint width, height;
            scene.GetDimensions(width,height);
            float4 back = background(uint2(p.pos.xy),fx.a,float2(width,height));
            float3 behind = back.rgb;
            if (highlights.w > 0) {
                float3 surface = max(0,behind+fx.rgb);
                float luminance = dot(surface,float3(.2126,.7152,.0722));
                float receive = tone.w > 0 ? saturate(1-luminance/tone.w) : 1;
                float3 hdr = clamp((surface+glow*bloom.rgb*bloom.w*receive)*exposure.rgb*exposure.w,0,65504);
                float3 mapped = hdr * (1+hdr/(tone.y*tone.y))/(1+hdr);
                float m = peak(hdr);
                float shoulder = smoothstep(.55,max(1,tone.y),m);
                mapped = lerp(mapped, hdr*(saturate(peak(mapped))/max(m,.0001)), shoulder);
                mapped *= lerp(1, hdr/(hdr+.035), curve.x*saturate(1-hdr/tone.y));
                return float4(grade(saturate(mapped)),1);
            }
            if (adjustments.w > 0) {
                behind *= adjustments.x;
                fx.rgb *= adjustments.x;
                glow *= adjustments.z;
            }
            float3 c = clamp(fx.rgb + glow,-65504,65504);
            behind += min(c,0);
            c = max(c,0);
            float m = peak(c);
            float mapped = m <= .55 ? m : 1 - .2025 / (m - .1);
            // Preserve the hue of additive glows. On bright covered surfaces let each channel
            // approach the display limit independently, so hot cores retain their inner gradient.
            float3 ranged = c*(mapped/max(.0001,m));
            float3 channel = min(c, 1 - .2025 / (max(.55,c) - .1));
            float film = saturate(fx.a) * smoothstep(.55,1.25,dot(c,float3(.2126,.7152,.0722)));
            float3 combined = max(0,behind)+lerp(ranged,channel,film);
            // A distorted silhouette needs coverage from the same UV as its colour.
            // The live WebGL colour buffer has already been composited over
            // an opaque backdrop. Its fourth channel is not export coverage.
            float alpha = opaqueBackdrop ? 1 : saturate(back.a);
            alpha = max(alpha + (1-alpha)*saturate(fx.a),saturate(peak(c)));
            combined /= max(alpha,.0001);
            if (adjustments.w > 0) {
                float grey = dot(combined,float3(.2126,.7152,.0722));
                combined = max(0,lerp(grey,combined,adjustments.y));
            }
            float peakValue = peak(combined);
            float value = peakValue <= .8 ? peakValue : 1-.04/(peakValue-.6);
            // Preserve a display-referred background even above the HDR knee.
            if (opaqueBackdrop) value = max(value,saturate(peak(behind)));
            return float4(combined * (value/max(.0001,peakValue)),alpha);
        }
        float4 Composite(Quad p) : SV_Target { return compositeColour(p,false); }
        float4 CompositeLdr(Quad p) : SV_Target { return compositeColour(p,true); }
        float4 FxaaComposite(Quad p) : SV_Target {
            // Match the game's last colour pass. Filter in display space with
            // perceptual luma in alpha, only after compositing an opaque view.
            float3 rgb = saturate(Composite(p).rgb);
            rgb = rgb <= .0031308 ? rgb*12.92 : 1.055*pow(rgb,1/2.4)-.055;
            return float4(rgb,dot(rgb,float3(.299,.587,.114)));
        }
        """;

    private readonly List<IDisposable> _resources = [];
    private readonly List<IDisposable> _surfaces = [];
    private ID3D11VertexShader? _vertex, _fxaaVertex;
    private ID3D11PixelShader? _fxaaCombine, _fxaa;
    private ID3D11Buffer? _fxaaSettings;
    private bool _usingFxaa, _fxaaUnavailable;
    private ID3D11PixelShader? _bright, _studioBright, _horizontal, _vertical, _combine, _combineLdr, _smooth, _resolve2x;
    private ID3D11RenderTargetView? _composite;
    private ID3D11ShaderResourceView? _resolved;
    private ID3D11SamplerState? _sampler;
    private ID3D11Texture2D? _result;
    private readonly ID3D11DeviceContext3? _queue = context.QueryInterfaceOrNull<ID3D11DeviceContext3>();
    private readonly Readback[] _slots = [new(), new()];

    internal sealed class Readback : IDisposable
    {
        private ID3D11Texture2D? _texture;
        private uint _width, _height;
        private readonly ManualResetEvent _ready = new(false);

        public void Submit(ID3D11Device device, ID3D11DeviceContext context, ID3D11DeviceContext3? queue,
            ID3D11Texture2D source, uint w, uint h)
        {
            if (_texture == null || w != _width || h != _height)
            {
                var texture = device.CreateTexture2D(Format.R8G8B8A8_UNorm_SRgb, w, h, mipLevels: 1,
                    bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
                _texture?.Dispose();
                (_texture, _width, _height) = (texture, w, h);
            }
            context.CopyResource(_texture, source);
            if (queue == null) return;
            _ready.Reset();
            queue.Flush1(ContextType.All, _ready.SafeWaitHandle.DangerousGetHandle());
        }

        public void Wait(bool upload, CancellationToken token)
        {
            var start = Stopwatch.GetTimestamp();
            while (!_ready.WaitOne(250))
            {
                token.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(start).TotalSeconds >= (upload ? 40 : 10))
                    throw new TimeoutException("GPU frame completion timed out.");
            }
        }

        public void Copy(ID3D11DeviceContext context, Span<byte> output)
        {
            var mapped = context.Map(_texture!, 0, MapMode.Read);
            try
            {
                int stride = (int)_width * 4;
                int pitch = checked((int)mapped.RowPitch);
                var source = mapped.AsSpan(checked(pitch * (int)_height));
                if (pitch == stride) source.CopyTo(output);
                else for (int y = 0; y < _height; y++)
                    source.Slice(pitch * y, stride).CopyTo(output[(stride * y)..]);
            }
            finally { context.Unmap(_texture!, 0); }
        }

        public void Dispose()
        {
            _texture?.Dispose();
            _ready.Dispose();
        }
    }
    private ID3D11RenderTargetView? _display;
    private readonly ID3D11RenderTargetView[] _targets = new ID3D11RenderTargetView[10];
    private readonly ID3D11ShaderResourceView[] _views = new ID3D11ShaderResourceView[10];
    private uint _width, _height;
    private bool _halfSize;

    private static T Keep<T>(List<IDisposable> list, T value) where T : IDisposable
    {
        list.Add(value);
        return value;
    }

    private void Prepare(uint w, uint h, bool resolve2x, ShaderCacheIndex? fxaa)
    {
        if (_vertex == null)
        {
            byte[] Compile(string entry, string target = "ps_5_0") =>
                NativeShaders.Compile(Source, entry, target);
            _bright = Keep(_resources, device.CreatePixelShader(Compile("Bright")));
            _studioBright = Keep(_resources, device.CreatePixelShader(Compile("StudioBright")));
            _horizontal = Keep(_resources, device.CreatePixelShader(Compile("BlurX")));
            _vertical = Keep(_resources, device.CreatePixelShader(Compile("BlurY")));
            _combine = Keep(_resources, device.CreatePixelShader(Compile("Composite")));
            _smooth = Keep(_resources, device.CreatePixelShader(Compile("Smooth")));
            _resolve2x = Keep(_resources, device.CreatePixelShader(Compile("Resolve2x")));
            _sampler = Keep(_resources, device.CreateSamplerState(SamplerDescription.LinearClamp));
            _vertex = Keep(_resources, device.CreateVertexShader(Compile("VS", "vs_5_0")));
        }
        if (fxaa != null && !_fxaaUnavailable && _fxaa == null && !fxaa.Fxaa3.IsEmpty)
        {
            try
            {
                _fxaaVertex = Keep(_resources, device.CreateVertexShader(NativeShaders.Compile(Source, "FxaaVS", "vs_5_0")));
                _fxaaCombine = Keep(_resources, device.CreatePixelShader(NativeShaders.Compile(Source, "FxaaComposite")));
                _fxaa = Keep(_resources, device.CreatePixelShader(fxaa.Fxaa3.Span));
            }
            catch (SharpGen.Runtime.SharpGenException) { _fxaaUnavailable = true; }
        }
        bool useFxaa = fxaa != null && _fxaa != null;
        if (w == _width && h == _height && _halfSize == resolve2x && useFxaa == _usingFxaa) return;
        Release(_surfaces);
        for (int i = 0; i < _targets.Length; i++)
        {
            int shift = 1 + i / 2;
            using var tex = device.CreateTexture2D(Format.R16G16B16A16_Float, Scale(w, shift),
                Scale(h, shift), mipLevels: 1, bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
            _targets[i] = Keep(_surfaces, device.CreateRenderTargetView(tex));
            _views[i] = Keep(_surfaces, device.CreateShaderResourceView(tex));
        }
        _usingFxaa = useFxaa;
        if (useFxaa)
        {
            // FXAA 3.11 quality controls. These are preview defaults, independent
            // of the player's graphics settings and screen resolution.
            Vector4[] settings = [new(1f / w, 1f / h, .75f, .166f), new(.0833f, 0, 0, 0)];
            _fxaaSettings = Keep(_surfaces, device.CreateBuffer<Vector4>(settings, BindFlags.ConstantBuffer));
        }
        var format = useFxaa ? Format.R8G8B8A8_UNorm : Format.R8G8B8A8_UNorm_SRgb;
        using var intermediate = device.CreateTexture2D(format, w, h, mipLevels: 1,
            bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
        _composite = Keep(_surfaces, device.CreateRenderTargetView(intermediate));
        _resolved = Keep(_surfaces, device.CreateShaderResourceView(intermediate));
        _result = Keep(_surfaces, device.CreateTexture2D(format, resolve2x ? w / 2 : w, resolve2x ? h / 2 : h,
            mipLevels: 1, bindFlags: BindFlags.RenderTarget));
        _display = Keep(_surfaces, device.CreateRenderTargetView(_result));
        (_width, _height, _halfSize) = (w, h, resolve2x);
    }

    private static uint Scale(uint size, int shift) => ((size - 1) >> shift) + 1;

    public double Draw(ID3D11Texture2D target, ID3D11ShaderResourceView scene, uint width, uint height, Span<byte> output,
        ID3D11ShaderResourceView? offsets, ID3D11Buffer? grade, ID3D11ShaderResourceView? lut,
        ID3D11ShaderResourceView? transmission, float kernel, int slot, bool smooth, bool studio, bool resolve2x = false,
        ID3D11Buffer? adjustments = null, bool enableBloom = true, ShaderCacheIndex? fxaa = null, bool opaqueBackdrop = false)
    {
        Prepare(width, height, resolve2x, smooth && !resolve2x ? fxaa : null);
        if (opaqueBackdrop) _combineLdr ??= Keep(_resources, device.CreatePixelShader(NativeShaders.Compile(Source, "CompositeLdr")));
        var composite = _usingFxaa ? _fxaaCombine : opaqueBackdrop ? _combineLdr : _combine;
        using var effects = device.CreateShaderResourceView(target);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(_vertex);
        context.PSSetSampler(0, _sampler);
        if (grade != null) context.PSSetConstantBuffer(0, grade);
        if (adjustments != null) context.PSSetConstantBuffer(1, adjustments);
        else context.PSUnsetConstantBuffers(1, 1);
        void Pass(ID3D11ShaderResourceView input, ID3D11PixelShader? shader, int index)
        {
            var shift = shader == _resolve2x ? 1 : index < 0 ? 0 : 1 + index / 2;
            context.RSSetViewport(0, 0, Scale(width, shift), Scale(height, shift));
            context.OMSetRenderTargets(index >= 0 ? _targets[index] : smooth && shader == composite ? _composite! : _display!, null);
            context.PSSetShader(shader);
            context.PSSetShaderResource(0, input);
            if (input == effects)
            {
                context.PSSetShaderResource(3, scene);
                if (offsets != null) context.PSSetShaderResource(4, offsets);
                if (transmission != null) context.PSSetShaderResource(7, transmission);
            }
            if (shader == composite)
            {
                if (enableBloom)
                {
                    context.PSSetShaderResource(1, _views[0]);
                    context.PSSetShaderResource(2, _views[3]);
                    context.PSSetShaderResource(6, _views[5]);
                    if (kernel > 32) context.PSSetShaderResource(8, _views[7]);
                    if (kernel > 64) context.PSSetShaderResource(9, _views[9]);
                }
                if (lut != null) context.PSSetShaderResource(5, lut);
            }
            context.Draw(3, 0);
            context.PSUnsetShaderResources(0, 10);
        }
        if (enableBloom)
        {
            Pass(effects, studio ? _studioBright : _bright, 0);
            Pass(_views[0], _horizontal, 1);
            Pass(_views[1], _vertical, 0);
            Pass(_views[0], _horizontal, 2);
            Pass(_views[2], _vertical, 3);
            Pass(_views[3], _horizontal, 4);
            Pass(_views[4], _vertical, 5);
            if (kernel > 32)
            {
                Pass(_views[5], _horizontal, 6);
                Pass(_views[6], _vertical, 7);
            }
            if (kernel > 64)
            {
                Pass(_views[7], _horizontal, 8);
                Pass(_views[8], _vertical, 9);
            }
        }
        else context.PSUnsetShaderResources(0, 10);
        Pass(effects, composite, -1);
        if (_usingFxaa)
        {
            context.VSSetShader(_fxaaVertex);
            context.PSSetConstantBuffer(0, _fxaaSettings!);
            Pass(_resolved!, _fxaa, -1);
        }
        else if (smooth) Pass(_resolved!, resolve2x ? _resolve2x : _smooth, -1);
        context.ClearState();
        long start = Stopwatch.GetTimestamp();
        var stage = _slots[Math.Max(slot, 0)];
        var queue = slot < 0 ? null : _queue;
        stage.Submit(device, context, queue, _result!, resolve2x ? width / 2 : width, resolve2x ? height / 2 : height);
        if (queue != null) return -1;
        stage.Copy(context, output);
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    public void Wait(int slot, bool upload, CancellationToken token) => _slots[slot].Wait(upload, token);
    public void Copy(int slot, Span<byte> output) => _slots[slot].Copy(context, output);

    private static void Release(List<IDisposable> items)
    {
        foreach (var item in items) item.Dispose();
        items.Clear();
    }

    public void Dispose()
    {
        _queue?.Dispose();
        foreach (var slot in _slots) slot.Dispose();
        Release(_surfaces);
        Release(_resources);
    }
}
