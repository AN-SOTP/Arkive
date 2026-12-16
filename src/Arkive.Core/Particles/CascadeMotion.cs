using System.Numerics;
using static Arkive.Core.Particles.CascadeProgram;

namespace Arkive.Core.Particles;

public sealed partial class CascadeEmitter
{
    private static Quaternion Rotation(Vector3 angles) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, angles.Y) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angles.Z) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, angles.X);

    private static Vector3 Cone(Vector3 axis, float degrees, float azimuth)
    {
        var side = Vector3.Normalize(Vector3.Cross(axis, Math.Abs(axis.Z) < .99f ? Vector3.UnitZ : Vector3.UnitX));
        var (s, c) = MathF.SinCos(azimuth * MathF.Tau);
        var (radial, along) = MathF.SinCos(degrees * (MathF.PI / 180));
        return axis * along + (side * c + Vector3.Cross(axis, side) * s) * radial;
    }

    private void ScaleBySpeed(ref Particle p, Instruction op, Vector3 factor)
    {
        float unit = _plan.Local ? 1 : _scale;
        for (int i = 0; i < 3; i++)
        {
            if ((op.Mask & (1 << i)) == 0) continue;
            var size = p.Size[i] * factor[i];
            if (op.Origin[i] != 0) size = Math.Max(size, op.Origin[i] * unit);
            if (op.Direction[i] != 0) size = Math.Min(size, op.Direction[i] * unit);
            p.Size[i] = size;
        }
    }

    private Vector3 SourcePoint(CascadeEmitter source, Vector3 position) =>
        _plan.Local == source._plan.Local ? position : Vector3.Transform(position, _plan.Local ? _inverse : _anchor);

    private bool Follow(ref Particle p)
    {
        var source = _source!;
        if (!FindParticle(source, ref p)) return false;
        var position = SourcePoint(source, source._particles[p.SourceIndex].Position);
        p.Position += position - p.SourcePosition;
        p.SourcePosition = position;
        return true;
    }

    private static bool FindParticle(CascadeEmitter source, ref Particle p)
    {
        int index = p.SourceIndex;
        // Compaction preserves serial order; a surviving source can only move to an earlier slot.
        if (index >= source._count || source._particles[index].Serial != p.SourceSerial)
        {
            int lo = 0, hi = Math.Min(index, source._count);
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (source._particles[mid].Serial < p.SourceSerial) lo = mid + 1;
                else hi = mid;
            }
            if (lo >= source._count || source._particles[lo].Serial != p.SourceSerial) return false;
            p.SourceIndex = index = lo;
        }
        return true;
    }

    private bool OutsideBounds(Instruction op, Vector3 a, in Particle p)
    {
        var b = op.B.At(_time, p.Fractions);
        var world = _plan.Local ? Vector3.Transform(p.Position, _anchor) : p.Position;
        var position = Axes((op.Mask & 1) != 0 ? world * 100 : (op.Mask & 4) != 0
            ? (world - _anchor.Translation) * 100 : Vector3.Transform(world, _inverse));
        var low = Vector3.Min(a, b);
        var high = Vector3.Max(a, b);
        bool inside = Vector3.Clamp(position, low, high) == position;
        return inside == ((op.Mask & 2) != 0);
    }

    private void Attract(Instruction op, Vector3 a, float dt, ref Particle p, ref Vector3 velocity)
    {
        var target = (op.Mask & 8) != 0 ? Axes(a) * .01f : Vector3.Transform(Axes(a), _anchor);
        ApplyAttraction(op, target, dt, ref p, ref velocity);
    }

    private void AttractParticle(Instruction op, float dt, ref Particle p, ref Vector3 velocity)
    {
        var source = _sources[op.Index];
        if (p.SourceSerial < 0) return;
        if (p.SourceSerial > 0 && !FindParticle(source, ref p))
        {
            if ((op.Mask & 32) != 0)
            {
                p.Velocity += p.SourcePosition;
                velocity += p.SourcePosition;
            }
            p.SourceSerial = (op.Mask & 16) != 0 ? 0 : -1;
        }
        if (p.SourceSerial < 0 || source.Count == 0) return;
        if (p.SourceSerial == 0)
        {
            p.SourceIndex = (op.Mask & 64) != 0 ? (p.Serial - 1) % source.Count : (int)(_random.Next() * source.Count);
            p.SourceSerial = source._particles[p.SourceIndex].Serial;
        }
        ref readonly var from = ref source._particles[p.SourceIndex];
        p.SourcePosition = _plan.Local == source._plan.Local ? from.FrameVelocity :
            Vector3.TransformNormal(from.FrameVelocity, _plan.Local ? _inverse : _anchor);
        var target = source._plan.Local ? Vector3.Transform(from.Position, _anchor) : from.Position;
        ApplyAttraction(op, target, dt, ref p, ref velocity);
    }

    private void ApplyAttraction(Instruction op, Vector3 target, float dt, ref Particle p, ref Vector3 velocity)
    {
        var offset = target - (_plan.Local ? Vector3.Transform(p.Position, _anchor) : p.Position);
        float radius = op.B.At(_time, p.Fractions).X * .01f;
        float distance = offset.Length();
        if (distance < 1e-7f || distance > radius) return;
        var strength = op.C.At((op.Mask & 1) != 0 ? 1 - distance / radius : _time, p.Fractions).X;
        var force = offset * (.01f * strength / distance);
        if (_plan.Local) force = Vector3.TransformNormal(force, _inverse);
        bool replace = (op.Mask & 4) != 0;
        velocity = replace ? force : velocity + force * dt;
        if ((op.Mask & 2) != 0) p.Velocity = replace ? force : p.Velocity + force * dt;
    }

    private void Turn(ref Particle p, Instruction op, float dt)
    {
        var axis = _plan.Local ? op.Direction : Vector3.TransformNormal(op.Direction, _anchor);
        if (axis.LengthSquared() < 1e-12f) return;
        var center = _plan.Local ? op.Origin : Vector3.Transform(op.Origin, _anchor);
        float angle = -(p.Turn + .5f * p.SpinUp * dt) * dt * (MathF.PI / 180);
        p.Turn += p.SpinUp * dt;
        var q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), angle);
        p.Position = Vector3.Transform(p.Position - center, q) + center;
        p.Velocity = Vector3.Transform(p.Velocity, q);
        p.FrameVelocity = Vector3.Transform(p.FrameVelocity, q);
    }

    private bool Contact(ref Particle p, Vector3 previous, Instruction? kill, Instruction? collision)
    {
        var world = _plan.Local ? Vector3.Transform(p.Position, _anchor) : p.Position;
        if (kill != null)
        {
            float origin = (kill.Mask & 2) != 0 ? _ground : _anchor.M42;
            float height = origin + .01f * kill.A.At(_time, p.Fractions).X;
            if ((kill.Mask & 1) != 0 ? world.Y < height : world.Y > height) return false;
        }
        if (collision == null) return true;
        var last = _plan.Local ? Vector3.Transform(previous, _anchor) : previous;
        var floor = Height(world) ?? _ground;
        var distance = last.Y - world.Y;
        var fraction = world.Y < floor && distance > 0 && last.Y >= (Height(last) ?? _ground) - 1e-5f
            ? Math.Max(0, (last.Y - floor) / distance) : float.PositiveInfinity;
        var normal = Vector3.UnitY;
        if (_walls != null && _walls.Trace(last, world, out float t, out var wall) && t < fraction)
        {
            normal = wall;
            world = Vector3.Lerp(last, world, t) + normal * .0001f;
        }
        else if (fraction <= 1) world.Y = floor;
        else return true;
        var v = _plan.Local ? Vector3.TransformNormal(p.FrameVelocity, _anchor) : p.FrameVelocity;
        v = Vector3.Reflect(v, normal);
        p.Velocity = (_plan.Local ? Vector3.TransformNormal(v, _inverse) : v) * p.Damping;
        p.Position = _plan.Local ? Vector3.Transform(world, _inverse) : world;
        p.Spin3 *= p.AngularDamping;
        p.Spin *= p.AngularDamping.X;
        if (normal.Y >= collision.Value) p.Bounces--;
        p.Impacts++;
        Send("epet_collision", p);
        if (p.Bounces == 0)
        {
            if (collision.Mask == 0) return false;
            if ((collision.Mask & 1) != 0)
            {
                p.Resting = true;
                p.Velocity = Vector3.Zero;
            }
            if ((collision.Mask & 2) != 0)
            {
                p.RotationFrozen = true;
                p.Spin = 0;
                p.Spin3 = Vector3.Zero;
            }
        }
        p.FrameVelocity = p.Velocity;
        return true;
    }

    private struct Strand
    {
        public int Id, Count;
        public Vector3 Position;
        public float Carry, Distance;
    }
    private readonly Strand[]? _strands;
    private int _strand;

    private void EmitTrails(float amount)
    {
        if (_source == null || _strands == null) return;
        var movement = _movement;
        var firstBurst = _burst;
        for (int i = 0; i < _strands.Length; i++)
        {
            ref var strand = ref _strands[i];
            if (i >= _source.Count) { strand = default; continue; }
            ref var from = ref _source._particles[i];
            var position = DrawPosition(from);
            if (_source._plan.Local) position = Vector3.Transform(position, _anchor);
            if (_plan.TrailOffsets.Length > 0)
                position += Vector3.TransformNormal(Axes(_plan.TrailOffsets[i % _plan.TrailOffsets.Length]), _anchor);
            if (strand.Id != from.Serial)
            {
                int old = i + 1;
                while (old < _strands.Length && _strands[old].Id != from.Serial) old++;
                if (old < _strands.Length) { strand = _strands[old]; _strands[old] = default; }
            }
            bool initial = strand.Id != from.Serial;
            if (initial) strand = new() { Id = from.Serial, Position = position };
            _movement = position - strand.Position;
            strand.Position = position;
            strand.Count = 0;
            for (int j = 0; j < _count; j++) if (_particles[j].Strand == strand.Id) strand.Count++;
            _strand = i;
            if (initial && _plan.Trail!.Initial && _count < Limit) Spawn(0);
            _burst = firstBurst;
            EmitBatch(amount, ref strand.Carry, ref strand.Distance);
        }
        _movement = movement;
    }

    private void PlaceSample(ref Particle p, ParticleTrailSample sample, float fraction)
    {
        var edge = Axes(sample.Second - sample.First);
        var midpoint = Axes((sample.First + sample.Second) * .5f);
        if (!_plan.Local)
        {
            var pose = _anchor;
            if (fraction < 1 && _previousAnchor != _anchor)
            {
                if (Matrix4x4.Decompose(_previousAnchor, out var startScale, out var start, out _) &&
                    Matrix4x4.Decompose(_anchor, out var endScale, out var end, out _))
                    pose = Matrix4x4.CreateScale(Vector3.Lerp(startScale, endScale, fraction)) *
                        Matrix4x4.CreateFromQuaternion(Quaternion.Slerp(start, end, fraction));
                else pose = Matrix4x4.Lerp(_previousAnchor, _anchor, fraction);
            }
            // Spawn already applied the interpolated translation.
            edge = Vector3.TransformNormal(edge, pose);
            midpoint = Vector3.TransformNormal(midpoint, pose);
        }
        p.Position += midpoint;
        p.TrailUp = edge;
        p.BaseSize.X = edge.Length();
    }

    private Vector3 TrailUp(RibbonSettings trail) => trail.Axis == TrailAxis.World
        ? _plan.Local ? Vector3.TransformNormal(Vector3.UnitY, _inverse) : Vector3.UnitY
        : _plan.Local ? Vector3.UnitY : Vector3.TransformNormal(Vector3.UnitY, _anchor);

    private static void SetTrailUp(Span<float> knot, Vector3 up)
    {
        knot[3] = up.X;
        knot[13] = up.Y;
        knot[14] = up.Z;
        knot[15] = 0;
    }

    public int CapacityNeeded => _plan.Beam is { } beam ? DrawCount * (beam.Steps + 1) :
        Math.Min(Limit, DrawCount + (_plan.Trail?.Head == true ? _plan.Trail.Trails : 0));

    public int Pack(Span<float> data, int frames, out Vector3 center, Matrix4x4? modelView = null, Span<Vector2> uvSizes = default)
    {
        center = Write(data, frames, modelView, uvSizes);
        if (_plan.Beam is { } beam) return PackBeams(data, beam, out center);
        int count = DrawCount;
        if (_plan.Trail is not { } trail || count == 0) return count;
        if (_strands != null)
        {
            int extra = !trail.Head || _done || _tick >= _stop ? 0 : Math.Min(_strands.Length, Limit - count);
            if (extra > 0) data[..(count * Stride)].CopyTo(data[(extra * Stride)..]);
            int output = 0;
            for (int start = 0; start < count;)
            {
                int id = _particles[_order[start].Index].Strand;
                int end = start + 1;
                while (end < count && _particles[_order[end].Index].Strand == id) end++;
                var span = data.Slice(output * Stride);
                int n = end - start;
                data.Slice((start + extra) * Stride, n * Stride).CopyTo(span);
                if (extra > 0 && output + n < end + extra)
                    foreach (var strand in _strands)
                        if (strand.Id == id)
                        {
                            span.Slice((n - 1) * Stride, Stride).CopyTo(span[(n * Stride)..]);
                            if (trail.Axis == TrailAxis.Source) SetTrailUp(span[(n * Stride)..], TrailUp(trail));
                            var head = _plan.Local ? Vector3.Transform(strand.Position, _inverse) : strand.Position;
                            head.CopyTo(span[(n++ * Stride)..]);
                            break;
                        }
                output += PackTrail(span, n, trail, _plan.Local ? 1 : _scale);
                start = end;
            }
            return output;
        }
        if (trail.Head && !_done && _tick < _stop && count < Limit)
        {
            data.Slice((count - 1) * Stride, Stride).CopyTo(data[(count * Stride)..]);
            if (trail.Axis == TrailAxis.Source) SetTrailUp(data[(count * Stride)..], TrailUp(trail));
            (_plan.Local ? Vector3.Zero : _anchor.Translation).CopyTo(data[(count++ * Stride)..]);
        }
        return PackTrail(data, count, trail, _plan.Local ? 1 : _scale);
    }

    private int PackBeams(Span<float> data, BeamSettings beam, out Vector3 center)
    {
        center = Vector3.Zero;
        var unit = _plan.Local ? 1 : _scale;
        int active = 0;
        for (int i = DrawCount - 1; i >= 0; i--)
        {
            ref readonly var particle = ref _particles[i];
            int offset = i * (beam.Steps + 1) * Stride;
            var first = data.Slice(offset, Stride);
            data.Slice(i * Stride, Stride).CopyTo(first);
            var start = BeamPoint(_plan.BeamStart, particle);
            var end = beam.ByDistance ? start + Motion(Vector3.UnitX * beam.Distance.At(_time, particle.Fractions).X, 2)
                : BeamPoint(_plan.BeamEnd, particle);
            var length = Vector3.Distance(start, end);
            float reach = beam.Speed > 0 && length > 0 ? Math.Min(1, particle.Age * beam.Speed * unit / length) : 1;
            var m0 = BeamTangent(_plan.BeamStart, particle, end - start);
            var m1 = BeamTangent(_plan.BeamEnd, particle, end - start);
            var c = 3 * (end - start) - 2 * m0 - m1;
            var b = m0 + m1 - 2 * (end - start);
            first[3] = 0;
            first[13..].Clear();
            float width = first[12], travelled = 0;
            var previous = start;
            for (int j = 0; j <= beam.Steps; j++)
            {
                float u = j / (float)beam.Steps;
                float t = u * reach;
                var point = beam.Steps == 1 ? Vector3.Lerp(start, end, t) : start + t * (m0 + t * (c + t * b));
                var knot = data.Slice(offset + j * Stride, Stride);
                if (j > 0) first.CopyTo(knot);
                point.CopyTo(knot);
                travelled += Vector3.Distance(previous, point);
                previous = point;
                if (beam.Taper.Present)
                    knot[12] = width * beam.Taper.At(beam.Partial ? u : t, particle.Fractions).X *
                        beam.Scale.At(_time, particle.Fractions).X;
                knot[16] = u;
                knot[17] = beam.Tiling > 0 ? travelled / (unit * beam.Tiling) : u * beam.Tiles;
                knot[18] = j < beam.Steps && length * reach > 1e-6f ? 1 : 0;
            }
            if (travelled <= 1e-6f) continue;
            center += (start + previous) * .5f;
            active++;
        }
        if (active == 0) return 0;
        center /= active;
        return DrawCount * (beam.Steps + 1);
    }

    private Vector3 BeamTangent(Endpoint? node, in Particle particle, Vector3 direct)
    {
        if (node == null || !node.Tangent.Present) return direct;
        var time = node.LockTangent ? Math.Max(0, _time - particle.Age) : _time;
        var tangent = node.Tangent.At(time, particle.Fractions);
        if (tangent.LengthSquared() < 1e-10f) return direct;
        return Motion(tangent * node.Strength.At(time, particle.Fractions).X, 2);
    }

    private Vector3 BeamPoint(Endpoint? node, in Particle particle)
    {
        if (node == null) return particle.Position;
        var xyz = Axes(node.Position.At(node.Locked ? Math.Max(0, _time - particle.Age) : _time, particle.Fractions));
        if (node.Absolute) return _plan.Local ? Vector3.Transform(xyz * .01f, _inverse) : xyz * .01f;
        return _plan.Local ? xyz : Vector3.Transform(xyz, _anchor);
    }

    private static Vector3 Point(Span<float> data, int knot) => new(data.Slice(knot * Stride, 3));

    private static int PackTrail(Span<float> data, int count, RibbonSettings trail, float scale)
    {
        int knots = 0;
        for (int i = 0; i < count; i++)
        {
            if (knots > 0 && Vector3.DistanceSquared(Point(data, i), Point(data, knots - 1)) < 1e-6f * scale * scale)
                knots--;
            if (knots != i) data.Slice(i * Stride, Stride).CopyTo(data[(knots * Stride)..]);
            knots++;
        }
        if (knots < 2) return 0;
        float distance = 0;
        for (int i = knots - 1; i >= 0; i--)
        {
            var uv = data.Slice(i * Stride + 16, 4);
            uv.Clear();
            if (i == knots - 1) continue;
            var a = Point(data, i);
            var b = Point(data, i + 1);
            float length = Vector3.Distance(a, b) / scale;
            distance += length;
            var before = b - Point(data, Math.Max(0, i - 1));
            var after = Point(data, Math.Min(knots - 1, i + 2)) - a;
            float norm = before.Length() * after.Length();
            float cosine = norm > 0 ? Math.Clamp(Vector3.Dot(before, after) / norm, -1, 1) : -1;
            float bend = MathF.Acos(cosine) / MathF.PI;
            if (trail.ScaleTessellation) length *= Math.Min(1, 1 - cosine);
            uv[0] = (float)(knots - 1 - i) / (knots - 1);
            uv[1] = trail.Tiling > 0 ? distance / trail.Tiling : uv[0];
            uv[2] = Math.Min(trail.Cap, 1 + (trail.Step > 0 ? MathF.Floor(length / trail.Step) : 0) + MathF.Floor(bend * trail.Tangent));
        }
        return knots;
    }
}
