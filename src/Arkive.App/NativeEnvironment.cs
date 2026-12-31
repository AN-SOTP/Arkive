using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Arkive.Core.Viewer;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private ID3D11Buffer? _incident;
        private bool _gameCube;

        private void UpdateEnvironment(NativeProbe? probe)
        {
            if (probe == null) return;
            if (probe.Kind != 5)
            {
                UpdateMap(ref _environment, probe);
                _gameCube = false;
                return;
            }
            if (probe.Pixels.Length != GameEnvironmentCube.Length) throw new InvalidDataException("Invalid reflection data.");
            var values = IncidentLighting(probe.Pixels, probe.Values[0], probe.Values[1], default);
            if (_incident == null) _incident = Keep(device.CreateBuffer<Vector4>(values, BindFlags.ConstantBuffer));
            else context.UpdateSubresource(values, _incident);
            var next = UploadCube(probe.Pixels);
            _environment?.Dispose();
            _environment = next;
            _gameCube = true;
        }

        private ID3D11ShaderResourceView UploadCube(ReadOnlySpan<byte> pixels)
        {
            const int levels = GameEnvironmentCube.Levels, width = GameEnvironmentCube.Size;
            if (pixels.Length != GameEnvironmentCube.Length) throw new InvalidDataException("Invalid reflection data.");
            // The source is linear RGBM (sRGB disabled). The hardware interpolates RGB and M
            // separately, across both mip levels and face boundaries, before the shader decodes.
            using var cube = device.CreateTexture2D(Format.R8G8B8A8_UNorm, width, width, arraySize: 6,
                mipLevels: levels, bindFlags: BindFlags.ShaderResource, miscFlags: ResourceOptionFlags.TextureCube);
            int offset = 0;
            for (int face = 0; face < 6; face++)
                for (int mip = 0; mip < levels; mip++)
                {
                    int size = width >> mip, bytes = 4 * size * size;
                    context.UpdateSubresource<byte>(pixels.Slice(offset, bytes), cube,
                        (uint)(face * levels + mip), (uint)(size * 4));
                    offset += bytes;
                }
            return device.CreateShaderResourceView(cube);
        }

        private static Vector4[] IncidentLighting(ReadOnlySpan<byte> pixels, float angle, float brightness, Vector4 tint)
        {
            var sh = MemoryMarshal.Cast<byte, float>(pixels[(6 * GameEnvironmentCube.FaceBytes)..]);
            var values = new Vector4[9];
            values[8] = tint;
            values[0] = new(MathF.Cos(angle), MathF.Sin(angle), brightness, sh[0] + sh[9] + sh[18] > 0 ? 1 : 2);
            // Project the first three SH bands onto the cosine hemisphere, packed as three
            // linear terms, three quadratics and the shared x² - y² term used by the game.
            for (int i = 0; i < 3; i++)
            {
                var c = sh[(i * 9)..];
                values[1 + i] = new(-1.023327f * c[3], -1.023327f * c[1], 1.023327f * c[2], .886227f * c[0] - .247708f * c[6]);
                values[4 + i] = new(.858086f * c[4], -.858086f * c[5], .743124f * c[6], -.858086f * c[7]);
                values[7][i] = .429043f * c[8];
            }
            return values;
        }

        private void BindEnvironment()
        {
            if (_gameCube)
            {
                context.PSSetConstantBuffer(8, _incident!);
                context.PSSetShaderResource(25, _environment!);
            }
            else
            {
                context.PSUnsetConstantBuffers(8, 1);
                context.PSUnsetShaderResources(25, 1);
                if (_environment != null) context.PSSetShaderResource(4, _environment);
            }
        }

        private ID3D11PixelShader? _filterProbe;
        private const string ProbeShader = """
            Texture2D image : register(t0);
            SamplerState linearClamp : register(s0);
            cbuffer Probe : register(b0) { float4 source, settings, ground; };
            float panel(float3 d, float3 centre, float2 halfSize) {
                float3 n = normalize(centre);
                float3 x = normalize(cross(float3(0,1,0),n));
                float3 y = cross(n,x);
                float2 p = float2(dot(x,d),dot(y,d))*length(centre)/max(.0001,dot(d,n));
                return (dot(d,n)>0) * (1-smoothstep(.91,1.09,max(abs(p.x)/halfSize.x,abs(p.y)/halfSize.y)));
            }
            float3 readProbe(float3 d) {
                if (source.x == 2) {
                    float3 grey = (.055 + d.y*(d.y<0?.04:.125))*float3(.90,.96,1.1);
                    grey = lerp(grey,4,panel(d,float3(5,5,5),float2(2,1.5)));
                    grey = lerp(grey,1.6,panel(d,float3(-6,2,3),float2(1.5,2)));
                    return lerp(grey,2.5,panel(d,float3(0,6,-5),float2(3,.6)));
                }
                d.xz = d.xz*settings.x + float2(-d.z,d.x)*settings.y;
                if (source.x == 4) {
                    float h = asin(clamp(d.y,-1,1))-settings.w;
                    float2 uv = float2(frac(atan2(d.z,d.x)/6.2831853+.5),1-saturate(h/max(.001,1.5707963-settings.w)));
                    float3 below = ground.rgb*lerp(.35,1,saturate(1+h*3));
                    return lerp(below,image.SampleLevel(linearClamp,uv,0).rgb,smoothstep(-.01,.08,h))*settings.z;
                }
                d.x *= source.w;
                float3 a = abs(d);
                float2 uv;
                float face;
                if (a.x >= max(a.y,a.z)) {
                    uv = float2(d.x>0?-d.z:d.z,-d.y)/a.x;
                    face = d.x>0 ? 0 : 1;
                } else if (a.y >= a.z) {
                    uv = float2(d.x,d.y>0?d.z:-d.z)/a.y;
                    face = d.y>0 ? 2 : 3;
                } else {
                    uv = float2(d.z>0?d.x:-d.x,-d.y)/a.z;
                    face = d.z>0 ? 4 : 5;
                }
                uv = clamp(uv*.5+.5,source.y,1-source.y);
                uv.y = (face+uv.y)/6;
                float4 encoded = image.SampleLevel(linearClamp,uv,0);
                return encoded.rgb * settings.z * (source.z > 0 ? 6 * encoded.a : 1);
            }
            float4 Filter(float4 p : SV_Position) : SV_Target {
                float level = p.y<960 ? floor(log2(1024-p.y))-1 : 4-floor(p.x/48);
                float size = exp2(max(4,level));
                float2 coord = p.xy-float2(48*max(0,4-level),1024-4*size);
                if (level < -2 || coord.x>=size*3 || coord.y>=size*2) return 0;
                float2 cell = floor(coord/size);
                float2 t = (coord-cell*size-1)*2/(size-2)-1;
                float s = cell.y == 0 ? 1 : -1;
                float3 n = normalize(cell.x==0 ? float3(s,t.y,s*t.x) :
                                     cell.x==1 ? float3(-t.x,s,-s*t.y) : float3(-s*t.x,t.y,s));
                if (level >= 8) return float4(readProbe(n),1);
                float rough = level>=4 ? exp2(-level*.5)/1.16 : level>=2 ? .4-(level-2)*.095 :
                              level>=-1 ? (5-level)/7.5 : 1;
                float a2 = pow(rough,4);
                float3 x = normalize(cross(abs(n.y)>.99 ? float3(1,0,0) : float3(0,1,0),n));
                float3 y = cross(n,x);
                uint count = level>=7 ? 8 : level>=5 ? 24 : 128;
                float3 sum = 0;
                float weight = 0;
                [loop] for(uint i=0;i<count;i++) {
                    float u = (i+.5)/count;
                    float c = level <= -2 ? sqrt(1-u) : 2*(1-u)/(1+(a2-1)*u)-1;
                    if (c<=0) break;
                    float phi = i*2.39996323;
                    float3 d = n*c + (cos(phi)*x+sin(phi)*y)*sqrt(saturate(1-c*c));
                    float w = level <= -2 ? 1 : c;
                    sum += w*readProbe(d);
                    weight += w;
                }
                return float4(sum/max(weight,.0001),1);
            }
            """;

        private void FilterEnvironment(NativeProbe probe, ID3D11Texture2D map)
        {
            _filterProbe ??= Keep(device.CreatePixelShader(NativeShaders.Compile(ProbeShader, "Filter", "ps_5_0")));
            using var image = device.CreateTexture2D(Format.R8G8B8A8_UNorm_SRgb, (uint)probe.Width, (uint)probe.Height,
                mipLevels: 1, bindFlags: BindFlags.ShaderResource);
            context.UpdateSubresource(probe.Pixels, image, 0, (uint)probe.Width * 4);
            using var input = device.CreateShaderResourceView(image);
            using var output = device.CreateRenderTargetView(map);
            var v = probe.Values;
            Vector4[] constants = [new(probe.Kind, .5f / probe.Width, probe.Kind == 3 && !LegacyMaterials ? 1 : 0, v[3]),
                new(MathF.Cos(v[0]), MathF.Sin(v[0]), v[1], v[2]), new(v[3], v[4], v[5], 0)];
            context.RSSetViewport(0, 0, NativeLighting.Width, NativeLighting.Height);
            context.RSSetState(_raster ??= device.CreateRasterizerState(RasterizerDescription.CullNone));
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.OMSetRenderTargets(output, null);
            context.VSSetShader(_quad);
            context.PSSetShader(_filterProbe);
            context.PSSetConstantBuffer(0, Buffer(constants, BindFlags.ConstantBuffer, 40));
            context.PSSetSampler(0, _filtered!);
            context.PSSetShaderResource(0, input);
            context.Draw(3, 0);
            context.ClearState();
        }
    }
}
