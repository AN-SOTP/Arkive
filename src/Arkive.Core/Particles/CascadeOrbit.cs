using System.Numerics;
using static Arkive.Core.Particles.CascadeProgram;

namespace Arkive.Core.Particles;

public sealed partial class CascadeEmitter
{
    private struct Orbit
    {
        public Vector3 Offset, Rotation, Rate, Phase;
        public Quaternion Frame;
        public Vector3 Scale;
    }

    private Orbit[] _orbits = [];

    private void StartOrbit(Instruction op, ref CascadeRandom rng)
    {
        int length = _plan.Orbits.Length;
        if (_orbits.Length < length * _count) Array.Resize(ref _orbits, length * _particles.Length);
        ref var state = ref _orbits[(_count - 1) * length + op.Index];
        state = default;
        if ((op.Mask & 1) != 0) state.Offset = op.A.Draw((op.Mask & 4) != 0 ? _time : 0, ref rng);
        if ((op.Mask & 8) != 0) state.Rotation = op.B.Draw((op.Mask & 32) != 0 ? _time : 0, ref rng);
        if ((op.Mask & 64) != 0) state.Rate = op.C.Draw((op.Mask & 256) != 0 ? _time : 0, ref rng);
        if (op.Index == 0 && !_plan.Local)
            Matrix4x4.Decompose(_anchor, out state.Scale, out state.Frame, out _);
    }

    private void StepOrbit(int index, int kept, ref Particle p, float life, float dt)
    {
        int length = _plan.Orbits.Length;
        var states = _orbits.AsSpan(index * length, length);
        var sum = Vector3.Zero;
        var frame = Quaternion.Identity;
        var offset = Vector3.Zero;
        var angle = Vector3.Zero;
        var rate = Vector3.Zero;
        for (int i = 0; i < length; i++)
        {
            var op = _plan.Orbits[i];
            ref var state = ref states[i];
            var a = state.Offset;
            var b = state.Rotation;
            var c = state.Rate;
            if ((op.Mask & 2) != 0) a += op.A.At((op.Mask & 4) != 0 ? _time : life, p.Fractions);
            if ((op.Mask & 16) != 0) b += op.B.At((op.Mask & 32) != 0 ? _time : life, p.Fractions);
            if ((op.Mask & 128) != 0) c += op.C.At((op.Mask & 256) != 0 ? _time : life, p.Fractions);
            if (i > 0 && op.Axis == 1)
            {
                offset *= a;
                angle *= b;
                rate *= c;
            }
            else
            {
                offset += a;
                angle += b;
                rate += c;
            }
            if (i + 1 < length && _plan.Orbits[i + 1].Axis != 2) continue;
            if (!p.RotationFrozen) state.Phase += rate * dt;
            frame *= Rotation(MeshTurns(angle + state.Phase));
            sum += Vector3.Transform(Axes(offset), frame);
            offset = angle = rate = Vector3.Zero;
        }
        p.OrbitOffset = _plan.Local ? sum : Vector3.Transform(sum * states[0].Scale, states[0].Frame);
        if (kept != index) states.CopyTo(_orbits.AsSpan(kept * length));
    }
}
