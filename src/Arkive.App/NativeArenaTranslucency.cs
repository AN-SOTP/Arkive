using System.Numerics;
using Arkive.Core.Particles;
using Vortice.Direct3D11;

namespace Arkive.App;

public sealed partial class NativeParticleRenderer
{
    private sealed partial class Pass
    {
        private enum TransparentLayer { Glass, Cloud, Fluid }

        private readonly record struct TranslucentDraw(int Priority, float Depth, TransparentLayer Layer,
            int Draw, uint Instance) : IComparable<TranslucentDraw>
        {
            public int CompareTo(TranslucentDraw other)
            {
                int order = Priority.CompareTo(other.Priority);
                if (order == 0) order = Depth.CompareTo(other.Depth); // negative camera depth
                if (order == 0) order = ((int)Layer).CompareTo((int)other.Layer);
                if (order == 0) order = Draw.CompareTo(other.Draw);
                return order == 0 ? Instance.CompareTo(other.Instance) : order;
            }
        }

        private readonly List<TranslucentDraw> _translucent = [];

        // PrimitiveComponent.TranslucencySortPriority precedes back-to-front
        // sorting by bounds origin. Meshes sharing a material can straddle a
        // cloud or liquid sheet. Sort each visible instance, then coalesce runs.
        private void SortTranslucency(Vector4 forward)
        {
            _translucent.Clear();
            Add(_glassDraws, TransparentLayer.Glass);
            Add(_cloudDraws, TransparentLayer.Cloud);
            for (int i = 0; i < _water.Count; i++)
            {
                var fluid = _water[i];
                _translucent.Add(new(fluid.Priority, -Vector4.Dot(new Vector4(fluid.Centre, 1), forward),
                    TransparentLayer.Fluid, i, 0));
            }
            _translucent.Sort();

            void Add(List<ZoneDraw> draws, TransparentLayer layer)
            {
                for (int i = 0; i < draws.Count; i++)
                {
                    var instances = draws[i].Instances;
                    for (uint j = 0; j < instances.Count; j++)
                        _translucent.Add(new(instances.Priority, instances.Depth(j), layer, i, j));
                }
            }
        }

        private void DrawTranslucency()
        {
            if (_translucent.Count == 0) return;
            // SSR already captured the opaque depth. All three material paths
            // read that same depth and leave it intact for subsequent particles.
            if (_water.Count > 0 || _cloudDraws.Count > 0)
            {
                if (_reflect == null)
                {
                    context.OMSetRenderTargets(_sceneView!, null);
                    context.CopyResource(_sampled!, _depth!);
                    context.OMSetRenderTargets(_sceneView!, _depthView);
                }
                context.PSSetShaderResource(24, _textures[(ParticleShaderPlanner.SceneDepth, false)]);
            }
            context.OMSetDepthStencilState(_depthState ??= device.CreateDepthStencilState(DepthStencilDescription.DepthRead));
            context.OMSetBlendState(_alpha);
            TransparentLayer? current = null;
            LocalProbe? probe = null;
            for (int i = 0; i < _translucent.Count;)
            {
                var entry = _translucent[i++];
                if (current != entry.Layer)
                {
                    current = entry.Layer;
                    if (probe != null)
                    {
                        BindEnvironment();
                        probe = null;
                    }
                    context.IASetInputLayout(entry.Layer == TransparentLayer.Fluid ? null : _arenaLayout);
                    switch (entry.Layer)
                    {
                        case TransparentLayer.Glass:
                            context.VSSetShader(_arenaVs);
                            context.PSSetShader(_arenaPs);
                            break;
                        case TransparentLayer.Cloud:
                            context.VSSetShader(_cloudVs);
                            context.PSSetShader(_cloudPs);
                            break;
                        case TransparentLayer.Fluid:
                            context.VSSetShader(_fluidVs);
                            context.PSSetShader(_fluidPs);
                            break;
                    }
                }
                if (entry.Layer == TransparentLayer.Fluid)
                {
                    DrawFluid(_water[entry.Draw]);
                    continue;
                }
                uint count = 1;
                while (i < _translucent.Count)
                {
                    var next = _translucent[i];
                    if (next.Layer != entry.Layer || next.Draw != entry.Draw || next.Instance != entry.Instance + count) break;
                    i++;
                    count++;
                }
                bool cloud = entry.Layer == TransparentLayer.Cloud;
                DrawMesh((cloud ? _cloudDraws : _glassDraws)[entry.Draw], entry.Instance, count, cloud, ref probe);
            }
            if (probe != null) BindEnvironment();
            if (current == TransparentLayer.Fluid) context.IASetInputLayout(_arenaLayout);
            context.OMSetBlendState(null);
        }
    }
}
