using System.Numerics;
using System.Runtime.CompilerServices;
using static Arkive.Core.Particles.CascadeProgram;

namespace Arkive.Core.Particles;

public sealed record ParticleActorSource(bool Static, bool Surface, bool Socket, IReadOnlyList<string> Bones, bool Orient);

public interface IParticleActor
{
    bool TrySample(ParticleActorSource source, Vector3 sample, out Vector3 worldPosition, out Quaternion rotation);
}

public sealed partial class CascadeEmitter
{
    public const int Limit = 8192;
    public const int Stride = 20;
    private const float Dt = 1f / 60;
    private readonly CascadeProgram _plan;
    private readonly int _seed;
    private readonly CascadeRandom[] _streams;
    private CascadeRandom _random;
    private Particle[] _particles = new Particle[8];
    private (float Key, int Index)[] _order = [];
    private int _count, _tick, _burst, _loop, _sequence;
    private float _carry, _distanceCarry;
    private Vector3 _movement;
    private Vector3 _fieldRotation;
    private bool _trailStarted;
    private int _stop = int.MaxValue;
    private readonly CascadeEmitter[] _sources;
    private readonly List<CascadeEmitter>? _dependencies;
    private CascadeEmitter? _source => _sources.Length == 0 ? null : _sources[0];
    private readonly List<(string Name, string Type, Vector3 Position, Vector3 Velocity, float Life)> _events = [];
    private readonly int[] _eventSequence;
    private int _serial;
    private int _nextSample;
    private bool _done;
    private Matrix4x4 _anchor, _inverse, _previousAnchor;
    private float _scale, _ground;
    private short?[]? _surface;
    private CascadeCollision? _walls;
    private IParticleActor? _actor;

    private struct Particle
    {
        public float Age, InverseLife, Fraction, Rotation, Spin, Frame, Offset, BaseOffset;
        public Vector3 Position, Velocity, FrameVelocity, Acceleration, BaseSize, Size, Rotation3, Spin3, Fractions, Adjust;
        public Vector4 BaseColor, Color, Dynamic;
        public bool Snap, Retry;
        public Vector3 OrbitOffset, PathOffset, Damping, AngularDamping, TrailUp;
        public float FieldScale;
        public Quaternion ParentRotation;
        public Vector3 SourcePosition;
        public int SourceSerial, SourceIndex;
        public float Turn, SpinUp, LimitSquared, Delay;
        public double MovieFrame;
        public int Bounces, Impacts;
        public int Serial, Strand;
        public bool Resting, RotationFrozen, Following;
    }

    public CascadeEmitter(CascadeProgram plan, int seed, CascadeProgram? source = null)
        : this(plan, seed, source, null)
    {
    }

    private CascadeEmitter(CascadeProgram plan, int seed, CascadeProgram? source, Dictionary<CascadeProgram, CascadeEmitter>? graph)
    {
        _plan = plan;
        _seed = seed ^ unchecked((plan.Index + 1) * (int)0x9e3779b1);
        _streams = new CascadeRandom[plan.Spawn.Length];
        var parents = source == null ? plan.Parents : [source];
        if (parents.Length == 0) _sources = [];
        else
        {
            if (graph == null)
            {
                graph = [];
                _dependencies = [];
            }
            graph.Add(plan, this);
            _sources = Array.ConvertAll(parents, parent => graph.TryGetValue(parent, out var existing)
                ? existing : new CascadeEmitter(parent, seed, null, graph));
            if (_dependencies != null)
            {
                var seen = new HashSet<CascadeEmitter> { this };
                void Visit(CascadeEmitter emitter)
                {
                    if (!seen.Add(emitter)) return;
                    foreach (var input in emitter._sources) Visit(input);
                    _dependencies.Add(emitter);
                }
                foreach (var input in _sources) Visit(input);
            }
        }
        _eventSequence = plan.Events.Length == 0 ? [] : new int[plan.Events.Length];
        if (plan.ParticleTrails) _strands = new Strand[plan.Trail!.Trails];
        Reset();
    }

    public int Count => _count;
    public int DrawCount => _plan.DrawLimit < 0 ? _count : Math.Min(_count, _plan.DrawLimit);
    public int Tick => _tick;

    private void Reset()
    {
        _random = new(_seed);
        _fieldRotation = _plan.FieldMin == _plan.FieldMax ? _plan.FieldMin :
            _plan.FieldMin + (_plan.FieldMax - _plan.FieldMin) * _random.Vector();
        _count = _tick = _burst = _sequence = 0;
        Array.Clear(_eventSequence);
        _serial = _nextSample = 0;
        _trailStarted = false;
        if (_strands != null) Array.Clear(_strands);
        _loop = -1;
        _carry = _distanceCarry = 0;
        _events.Clear();
        if (_dependencies != null) foreach (var source in _dependencies) source.Reset();
        _done = _plan.WaitingForTrack;
    }

    public void Advance(int tick, int stopTick, Matrix4x4 anchor, float ground, short?[]? surface = null,
        CancellationToken cancellationToken = default, ReadOnlySpan<Matrix4x4> poses = default, CascadeCollision? walls = null,
        int maxSteps = int.MaxValue, IParticleActor? actor = null)
    {
        if (tick < 0 || (!poses.IsEmpty && poses.Length != Math.Min(tick, 7200) + 1))
            throw new InvalidDataException("Invalid emitter history.");
        bool restart = tick < _tick || surface != _surface || walls != _walls || ground != _ground ||
            stopTick != _stop && Math.Min(_stop, stopTick) < _tick;
        int steps = tick - (restart ? 0 : _tick);
        if (steps > maxSteps || !poses.IsEmpty && steps >= poses.Length) throw new InvalidDataException("Particle replay limit exceeded.");
        int firstPose = tick - poses.Length + 1;
        if (restart) Reset();
        _walls = walls;
        _actor = actor;
        _stop = stopTick;
        _surface = surface;
        _ground = ground;
        if (poses.IsEmpty) SetAnchor(anchor);
        while (_tick < tick)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pose = poses.IsEmpty ? anchor : poses[_tick - firstPose + 1];
            _previousAnchor = poses.IsEmpty ? pose : poses[_tick - firstPose];
            _movement = pose.Translation - _previousAnchor.Translation;
            if (!poses.IsEmpty) SetAnchor(pose);
            TickOnce(stopTick);
            if (_count == 0 && (_done || _tick >= stopTick)) _tick = tick;
        }
        if (tick >= stopTick && (_plan.KillDeactivated || _plan.Tail == 0)) _count = 0;
    }

    private void AdvanceSource(CascadeEmitter source, int stop)
    {
        source._anchor = _anchor;
        source._previousAnchor = _previousAnchor;
        source._inverse = _inverse;
        source._scale = _scale;
        source._movement = _movement;
        source._surface = _surface;
        source._walls = _walls;
        source._actor = _actor;
        source._ground = _ground;
        source.TickOnce(stop);
    }

    private void SetAnchor(Matrix4x4 anchor)
    {
        _anchor = anchor;
        if (!Matrix4x4.Invert(anchor, out _inverse)) throw new InvalidDataException("Invalid emitter transform.");
        _scale = Vector3.TransformNormal(Vector3.UnitX, anchor).Length();
    }

    private void TickOnce(int stop)
    {
        if (_dependencies != null) foreach (var source in _dependencies) AdvanceSource(source, stop);
        _events.Clear();
        if (_tick < stop && !_done) Emit(_tick * Dt);
        else if (_tick == stop && (_plan.KillDeactivated || _plan.Tail == 0)) _count = 0;
        Step();
        if (_tick < stop && !_done && _time >= 0 && _plan.Receivers.Length > 0)
            foreach (var source in _sources)
            foreach (var hit in source._events)
            foreach (var receiver in _plan.Receivers)
            {
                if (_done || !receiver.Accepts(hit.Name, hit.Type)) continue;
                if (receiver.Kill)
                {
                    _count = 0;
                    if (_strands != null) Array.Clear(_strands);
                    _done = receiver.Stop;
                    continue;
                }
                var time = receiver.ParticleTime && hit.Type == "epet_death" ? hit.Life : source._time;
                var count = Math.Clamp((int)receiver.Count.Draw(time, ref _random).X, 0, Limit - _count);
                var velocity = receiver.Inherit ? hit.Velocity * Axes(receiver.Velocity.Draw(time, ref _random)) : Vector3.Zero;
                for (int i = 0; i < count; i++) Spawn(0, receiver.AtOrigin ? Vector3.Zero : hit.Position, velocity);
            }
        _tick++;
    }

    private float _time;
    private double _loopStart;
    private float _duration, _delay;

    private float Range(float low, float high) => low == high ? high : float.Lerp(low, high, _random.Next());

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Emit(float elapsed)
    {
        if (_loop < 0 || elapsed + 1e-6 >= _loopStart + _duration + _delay)
        {
            _loopStart = _loop < 0 ? 0 : _loopStart + _duration + _delay;
            if (_loop < 0 || _plan.Recalculate)
            {
                _duration = Range(_plan.DurationLow, _plan.Duration);
                if (_loop < 0 || !_plan.FirstDelay) _delay = Range(_plan.DelayLow, _plan.Delay);
            }
            if (_loop >= 0 && _plan.FirstDelay) _delay = 0;
            for (int i = 0; i < _streams.Length; i++)
                if (_plan.Spawn[i] is { Seed: int seed } module && (_loop < 0 || module.Repeat))
                {
                    if (module.Seeds is { } choices)
                    {
                        var picker = new CascadeRandom(_seed ^ i);
                        seed = choices[(int)(picker.Next() * choices.Count)];
                    }
                    _streams[i] = new(seed);
                }
            _loop++;
            _burst = _sequence = 0;
        }
        if (_plan.Loops > 0 && _loop >= _plan.Loops)
        {
            _done = true;
            if (_plan.KillCompleted) _count = 0;
            return;
        }
        _time = (float)(elapsed - _loopStart - _delay);
        if (_time < -1e-6f) return;
        _time = Math.Max(0, _time);
        if (_plan.Track is { } samples)
        {
            float end = elapsed + Dt;
            while (_nextSample < samples.Length && samples[_nextSample].Time <= end + 1e-6f)
            {
                var sample = samples[_nextSample++];
                if (_count >= Limit) continue;
                var fraction = Math.Clamp((sample.Time - elapsed) / Dt, 0, 1);
                int index = _count;
                Spawn(fraction);
                if (index != _count) PlaceSample(ref _particles[index], sample, fraction);
            }
            return;
        }
        float amount = _plan.Rate.Draw(_time, ref _random).X * _plan.RateScale.Draw(_time, ref _random).X * Dt;
        if (_strands != null)
        {
            EmitTrails(amount);
            return;
        }
        EmitBatch(amount, ref _carry, ref _distanceCarry);
        if (_plan.Beam?.Always == true && _count == 0) Spawn(0);
    }

    private void EmitBatch(float amount, ref float carry, ref float distanceCarry)
    {
        if (_strands == null && !_trailStarted && _plan.Trail?.Initial == true && _movement.LengthSquared() > 0)
        {
            if (_count == 0) Spawn(0);
            _trailStarted = true;
        }
        if (_plan.PerUnit is { } per)
        {
            var d = _movement;
            if ((per.Ignore & 1) != 0) d.X = 0;
            if ((per.Ignore & 2) != 0) d.Z = 0;
            if ((per.Ignore & 4) != 0) d.Y = 0;
            float distance = d.Length() * 100;
            if (per.Unit > 0 && distance > 0 && (per.Limit <= 0 || distance <= per.Limit))
                EmitRate(per.Rate.Draw(_time, ref _random).X * distance / per.Unit, ref distanceCarry);
            if (!per.RateOn || per.StopRate && distance > per.Threshold * per.Unit) amount = 0;
        }
        EmitRate(amount, ref carry);
        if (_plan.PerUnit?.BurstOn == false) return;
        while (_burst < _plan.Bursts.Length && _plan.Bursts[_burst].Time <= _time + 1e-6f)
        {
            var b = _plan.Bursts[_burst++];
            int count = b.Low < 0 || b.Low >= b.Count ? b.Count : b.Low + (int)(_random.Next() * (b.Count - b.Low + 1f));
            for (int i = 0; i < count && _count < Limit; i++) Spawn(0);
        }
    }

    private void EmitRate(float amount, ref float carry)
    {
        if (!(amount > 0) || !float.IsFinite(amount)) return;
        amount = Math.Min(Limit, amount);
        int count = (int)(carry + amount + 1e-6f);
        for (int i = 1; i <= count && _count < Limit; i++)
            Spawn(Math.Min(1, (i - carry) / amount));
        carry = Math.Max(0, carry + amount - count);
    }

    private static Vector3 Axes(Vector3 value) => new(value.X, value.Z, value.Y);
    private static Vector3 MeshTurns(Vector3 value) => new(-value.X * MathF.Tau, -value.Z * MathF.Tau, value.Y * MathF.Tau);
    private static float Alpha(Instruction op, float alpha) => op.Mask != 0 ? Math.Clamp(alpha, 0, 1) : alpha;

    private Vector3 Motion(Vector3 input, int mask)
    {
        var vector = Axes(input);
        if ((mask & 1) != 0)
        {
            vector *= (mask & 2) != 0 ? _scale : .01f;
            return _plan.Local ? Vector3.TransformNormal(vector, _inverse) : vector;
        }
        if ((mask & 2) == 0) vector *= .01f / Math.Max(_scale, 1e-7f);
        return _plan.Local ? vector : Vector3.TransformNormal(vector, _anchor);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Spawn(float fraction, Vector3 eventOffset = default, Vector3 inherited = default)
    {
        if (_plan.Beam is { } beam && _count >= beam.Count) return;
        var origin = Vector3.Zero;
        var orientation = Quaternion.Identity;
        if (_plan.ActorSource is { } actor && (_actor == null ||
            !_actor.TrySample(actor, _random.Vector(), out origin, out orientation))) return;
        if (_plan.Source != null && !_plan.AttractionSource && !_plan.CanSpawnWithoutSource && (_source == null || _source.Count == 0)) return;
        if (_plan.Trail is { } ribbon && (_strands == null ? _count : _strands[_strand].Count) >= ribbon.Max) return;
        if (_particles.Length == _count) Array.Resize(ref _particles, Math.Min(Limit, _count * 2));
        ref var p = ref _particles[_count++];
        p = new Particle { Fraction = fraction, BaseColor = Vector4.One, Dynamic = Vector4.One, Fractions = _random.Vector() };
        p.Serial = ++_serial;
        p.FieldScale = 1;
        if (_plan.Trail is { Axis: not TrailAxis.Camera } trail) p.TrailUp = TrailUp(trail);
        if (_strands != null)
        {
            p.Strand = _strands[_strand].Id;
            _strands[_strand].Count++;
        }
        var location = Vector3.Zero;
        var radial = Vector3.Zero;
        Instruction? surface = null;
        bool sized = false;
        for (int i = 0; i < _plan.Spawn.Length; i++)
        {
            var op = _plan.Spawn[i];
            ref var rng = ref (op.Seed.HasValue ? ref _streams[i] : ref _random);
            if (op.Code == Op.Orbit)
            {
                StartOrbit(op, ref rng);
                continue;
            }
            var a = op.A.Draw(op.Code == Op.Direct || op.Code == Op.Dynamic && op.Mask == 0 ? 0 : _time, ref rng);
            switch (op.Code)
            {
                case Op.Lifetime:
                    if (_plan.Tail > 0) p.InverseLife += 1 / Math.Max(.01f, a.X);
                    break;
                case Op.Location:
                    location += op.Mask == 0 ? a : Axes(Vector3.TransformNormal(Axes(a) * .01f, _inverse));
                    break;
                case Op.Source:
                    var source = _sources[op.Index];
                    if (source.Count == 0) break;
                    int index = op.Mask switch
                    {
                        1 => _sequence % source.Count,
                        2 => (_count - 1) % source.Count,
                        _ => (int)(rng.Next() * source.Count)
                    };
                    ref var from = ref source._particles[index];
                    if (op.Mask == 2 && op.Index == 0)
                    {
                        p.Following = true;
                        p.SourceSerial = from.Serial;
                        p.SourceIndex = index;
                        p.SourcePosition = SourcePoint(source, from.Position);
                    }
                    var point = source._plan.Local ? from.Position : Vector3.Transform(from.Position, _inverse);
                    location += Axes(point) + op.Origin;
                    p.Rotation += from.Rotation * op.Bounds;
                    p.Rotation3 += from.Rotation3 * op.Bounds;
                    if (op.Value != 0)
                    {
                        var v = source._plan.Local ? from.FrameVelocity : Vector3.TransformNormal(from.FrameVelocity, _inverse);
                        p.Velocity += (_plan.Local ? v : Vector3.TransformNormal(v, _anchor)) * op.Value;
                    }
                    break;
                case Op.Vortex: p.Turn = op.Value; p.SpinUp = a.X; break;
                case Op.Direct:
                    p.PathOffset = op.B.Draw(_time, ref rng);
                    location = a + p.PathOffset;
                    break;
                case Op.Collision:
                    p.Bounces = Math.Max(1, (int)a.X);
                    p.Damping = Axes(op.B.Draw(_time, ref rng));
                    p.AngularDamping = Axes(op.C.Draw(_time, ref rng));
                    p.Delay = op.D.Draw(_time, ref rng).X;
                    break;
                case Op.KillLength:
                    float limit = a.X * (op.Mask != 0 ? _scale : .01f) / (_plan.Local ? _scale : 1);
                    p.LimitSquared = limit > 0 ? limit * limit : float.PositiveInfinity;
                    break;
                case Op.Velocity:
                    var speed = op.B.Draw(_time, ref rng).X;
                    if (speed != 0 && location.LengthSquared() > 1e-9f) a += Vector3.Normalize(location) * speed;
                    p.Velocity += Motion(a, op.Mask);
                    break;
                case Op.Acceleration: p.Acceleration += Motion(a, op.Mask); break;
                case Op.Cone:
                    var cone = Cone(op.Direction, a.X, rng.Next()) * op.B.Draw(_time, ref rng).X;
                    p.Velocity += Motion(cone, op.Mask);
                    break;
                case Op.InheritVelocity:
                    var parentSpeed = _movement / Dt;
                    if (op.Mask == 0) parentSpeed = Vector3.TransformNormal(parentSpeed, _inverse);
                    parentSpeed *= Axes(a);
                    if (_plan.Local == (op.Mask != 0))
                        parentSpeed = Vector3.TransformNormal(parentSpeed, _plan.Local ? _inverse : _anchor);
                    p.Velocity += parentSpeed;
                    break;
                case Op.Circle:
                case Op.MeshLocation:
                case Op.SpinCylinder:
                case Op.Sphere:
                case Op.Cylinder:
                    Primitive(op, ref rng, a.X, ref location, ref radial);
                    break;
                case Op.Size: p.BaseSize += a; sized = true; break;
                case Op.Color: p.BaseColor = new(a, Alpha(op, op.B.Draw(_time, ref rng).X)); break;
                case Op.Rotation: p.Rotation += a.X * MathF.Tau; break;
                case Op.RotationRate: p.Spin += a.X * MathF.Tau; break;
                case Op.MeshRotation:
                    p.Rotation3 += MeshTurns(a);
                    if (op.Mask != 0 && !_plan.Local && Matrix4x4.Decompose(_anchor, out _, out var rotation, out _))
                        p.ParentRotation = rotation;
                    break;
                case Op.FieldScale: p.FieldScale *= a.X; break;
                case Op.MeshRotationRate: p.Spin3 += MeshTurns(a); break;
                case Op.Dynamic: p.Dynamic[op.Index] = Dynamic(op.Axis, a.X, p.Velocity + Motion(radial, 2)); break;
                case Op.Camera: p.BaseOffset = CameraOffset(p.BaseOffset, a.X, op.Mask); break;
                case Op.Ground:
                    if (op.B.Draw(_time, ref rng).X <= 0) { surface = op; p.Adjust = Axes(a); }
                    break;
            }
        }
        _sequence++;
        if (!sized) p.BaseSize = _plan.DecalSize ?? new Vector3(_plan.LightRadius, 1, 1);
        if (!_plan.Flip) p.BaseSize = Vector3.Abs(p.BaseSize);
        if (!_plan.Local) p.BaseSize *= _scale;
        p.Position = _plan.Local ? Axes(location) : Vector3.Transform(Axes(location), _anchor);
        if (_plan.ActorSource is { } binding)
        {
            p.Position += _plan.Local ? Vector3.Transform(origin, _inverse) : origin - _anchor.Translation;
            if (binding.Orient && _plan.Mesh) p.ParentRotation = orientation;
        }
        p.Velocity += Motion(radial, 2);
        if (_strands != null)
        {
            var offset = _strands[_strand].Position - _anchor.Translation + _movement * (fraction - 1);
            p.Position += _plan.Local ? Vector3.TransformNormal(offset, _inverse) : offset;
        }
        else if (!_plan.Local && (_plan.Ribbon || _plan.PerUnit != null)) p.Position += _movement * (fraction - 1);
        p.Position += _plan.Local ? eventOffset : Vector3.TransformNormal(eventOffset, _anchor);
        p.Velocity += _plan.Local ? inherited : Vector3.TransformNormal(inherited, _anchor);
        p.FrameVelocity = p.Velocity;
        p.Size = p.BaseSize;
        p.Color = p.BaseColor;
        if (surface != null)
        {
            p.Snap = true;
            if (!_plan.Local) p.Adjust = Vector3.TransformNormal(p.Adjust, _anchor);
            Snap(ref p, surface, true);
        }
        Send("epet_spawn", p);
    }

    private void Send(string type, in Particle p)
    {
        for (int i = 0; i < _plan.Events.Length && _events.Count < Limit; i++)
        {
            var rule = _plan.Events[i];
            if (rule.Type != type && rule.Type != "epet_any") continue;
            ref int remaining = ref _eventSequence[i];
            if (remaining == 0)
                remaining = rule.Low == rule.Frequency ? rule.Frequency :
                    rule.Low + (int)(_random.Next() * (rule.Frequency - rule.Low + 1));
            if (--remaining > 0) continue;
            if (type == "epet_collision" && (rule.FirstHit && p.Impacts != 1 || rule.LastHit && p.Bounces > 0 ||
                p.Impacts % rule.PerParticle != 0)) continue;
            float life = Math.Min(1, p.Age * p.InverseLife);
            _events.Add(_plan.Local ? (rule.Name, type, p.Position, p.Velocity, life) :
                (rule.Name, type, Vector3.Transform(p.Position, _inverse), Vector3.TransformNormal(p.Velocity, _inverse), life));
        }
    }

    private void Primitive(Instruction op, ref CascadeRandom random, float radius, ref Vector3 position, ref Vector3 velocity)
    {
        var mask = op.Mask;
        var center = op.D.Draw(_time, ref random);
        Vector3 offset;
        if (op.Code == Op.Circle)
        {
            var start = op.B.Draw(_time, ref random).X;
            var phase = op.Index > 0 ? (_sequence % op.Index + .5f) / op.Index : random.Next();
            var angle = start * (MathF.PI / 180) + phase * ((mask & 2) != 0 ? MathF.PI : MathF.Tau) * ((mask & 4) != 0 ? -1 : 1);
            var (sin, cos) = MathF.SinCos(angle);
            Vector3 direction = op.Axis switch { 0 => new(0, cos, sin), 1 => new(sin, 0, cos), _ => new(cos, sin, 0) };
            position += center + direction * Math.Abs(radius);
            if ((mask & 1) != 0) velocity += direction * op.C.Draw(_time, ref random).X;
            return;
        }

        bool sphere = op.Code == Op.Sphere;
        bool spinning = op.Code == Op.SpinCylinder;
        var radians = spinning ? (op.Start.Draw(_time, ref random).X + op.Sweep.Draw(_time, ref random).X * random.Next()) *
            (MathF.PI / 180) : random.Next() * MathF.Tau;
        var (y, x) = MathF.SinCos(radians);
        var distance = Math.Abs(radius);
        if ((mask & 2) == 0) distance *= sphere ? MathF.Cbrt(random.Next()) : MathF.Sqrt(random.Next());
        if (op.Surface != null) offset = op.Surface.Sample(ref random, (mask & 2) != 0);
        else if (sphere)
        {
            float z = 2 * random.Next() - 1;
            float horizontal = MathF.Sqrt(1 - z * z);
            offset = new Vector3(x * horizontal, y * horizontal, z) * distance;
        }
        else
        {
            float z = (random.Next() - .5f) * op.B.Draw(_time, ref random).X;
            x *= distance;
            y *= distance;
            offset = op.Axis switch { 0 => new(z, y, x), 1 => new(x, z, y), _ => new(x, y, z) };
        }
        for (int i = 0; !spinning && i < 3; i++)
        {
            int signs = (mask >> (3 + i * 2)) & 3;
            if (signs != 3) offset[i] = signs == 0 ? 0 : signs == 1 ? Math.Abs(offset[i]) : -Math.Abs(offset[i]);
        }
        // A spinning cylinder can keep its axes in world space. Transform the offset
        // and radial velocity independently, leaving the emitter's centre attached.
        bool worldAxes = spinning && !_plan.Local && (mask & 8) == 0;
        Vector3 Orient(Vector3 v) => worldAxes ? Axes(Vector3.TransformNormal(Axes(v) * _scale, _inverse)) : v;
        position += center + Orient(offset);
        if ((mask & 1) == 0) return;
        if (!sphere && op.Surface == null && (mask & 4) != 0) offset[op.Axis] = 0;
        velocity += Orient(offset) * op.C.Draw(_time, ref random).X;
    }

    private void Snap(ref Particle p, Instruction op, bool initial)
    {
        var world = _plan.Local ? Vector3.Transform(p.Position, _anchor) : p.Position;
        var sampled = Height(world);
        float target = sampled ?? _ground;
        float distance = Math.Abs(world.Y - target) * 100;
        if (distance > op.Skip || sampled != null && distance > op.Bounds)
        {
            p.Retry = (op.Mask & 2) != 0;
            return;
        }
        world.Y = target + op.Value * .01f;
        p.Position = _plan.Local ? Vector3.Transform(world, _inverse) : world;
        if (initial) p.Position += p.Adjust;
        else p.Position.Y += p.Adjust.Y;
        p.Retry = false;
    }

    private float? Height(Vector3 world)
    {
        if (_surface == null) return null;
        int side = (int)Math.Sqrt(_surface.Length);
        float x = world.X * 2 + (side - 1) * .5f, z = world.Z * 2 + (side - 1) * .5f;
        if (!(x >= 0 && x <= side - 1 && z >= 0 && z <= side - 1) || side * side != _surface.Length) return null;
        int i = (int)x, j = (int)z, h = i + j * side;
        if (i == side - 1 || j == side - 1 || _surface[h] is not { } a || _surface[h + 1] is not { } b ||
            _surface[h + side] is not { } c || _surface[h + side + 1] is not { } d ||
            Math.Max(Math.Max(a, b), Math.Max(c, d)) - Math.Min(Math.Min(a, b), Math.Min(c, d)) > 60)
            return _surface[(int)(z + .5f) * side + (int)(x + .5f)] * .01f;
        return float.Lerp(float.Lerp(a, b, x - i), float.Lerp(c, d, x - i), z - j) * .01f;
    }

    private static float CameraOffset(float previous, float value, int mode) =>
        mode switch { 1 => previous + value, 2 => previous * value, _ => value };

    private float Dynamic(int method, float value, Vector3 velocity)
    {
        if (method == 0) return value;
        var speed = method switch { 1 => velocity.X, 2 => velocity.Z, 3 => velocity.Y, _ => velocity.Length() };
        return value * speed * (_plan.Local ? 1 : 100);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Step()
    {
        int kept = 0;
        var field = _plan.Field;
        var orientation = field == null ? Quaternion.Identity :
            Rotation(MeshTurns((field.Rotation + _fieldRotation + _plan.FieldSpin * (_tick * Dt)) / 360));
        for (int i = 0; i < _count; i++)
        {
            ref var p = ref _particles[i];
            float dt = (1 - p.Fraction) * Dt;
            p.Fraction = 0;
            p.Age += dt;
            float life = p.Age * p.InverseLife;
            if (life >= 1) { Send("epet_death", p); continue; }
            if (p.Following && !Follow(ref p)) { Send("epet_death", p); continue; }
            if (!p.Resting) p.Velocity += p.Acceleration * dt;
            var velocity = p.Velocity;
            var fieldScale = p.FieldScale;
            float spin = 1;
            var meshSpin = p.Spin3;
            p.Size = p.BaseSize;
            p.Color = p.BaseColor;
            p.Offset = p.BaseOffset;
            Instruction? surface = null, vortex = null, collision = null, kill = null;
            var previous = p.Position;
            bool direct = false, bounded = false, killed = false;
            foreach (var op in _plan.Update)
            {
                var time = op.Code switch {
                    Op.SizeTime => p.Age,
                    Op.Attractor or Op.KillBox => _time,
                    Op.ColorScale or Op.Dynamic or Op.Movie or Op.WorldAttractor when op.Mask != 0 => _time,
                    _ => life
                };
                var a = op.A.At(time, p.Fractions);
                switch (op.Code)
                {
                    case Op.KillBox:
                        killed |= OutsideBounds(op, a, p);
                        break;
                    case Op.Path:
                        if (!_plan.Local) p.Position += _movement * (dt / Dt);
                        break;
                    case Op.WorldAttractor:
                        if (!p.Resting && _walls != null)
                        {
                            var world = _plan.Local ? Vector3.Transform(p.Position, _anchor) : p.Position;
                            var force = _walls.Force(world) * (dt * a.X);
                            if (_plan.Local) force = Vector3.TransformNormal(force, _inverse);
                            p.Velocity += force;
                            velocity += force;
                        }
                        break;
                    case Op.ParticleAttractor:
                        if (!p.Resting) AttractParticle(op, dt, ref p, ref velocity);
                        break;
                    case Op.Attractor:
                        if (!p.Resting) Attract(op, a, dt, ref p, ref velocity);
                        break;
                    case Op.VelocityLife:
                        if ((op.Mask & 2) != 0) velocity = Motion(a, op.Mask & 1);
                        else if (((op.Mask & 1) != 0) == _plan.Local)
                        {
                            var basis = _plan.Local ? _anchor : _inverse;
                            velocity = Vector3.TransformNormal(Vector3.TransformNormal(velocity, basis) * Axes(a),
                                _plan.Local ? _inverse : _anchor);
                        }
                        else velocity *= Axes(a);
                        break;
                    case Op.AccelerationLife:
                        if (p.Resting) break;
                        var delta = Motion(a, op.Mask) * dt;
                        velocity += delta;
                        p.Velocity += delta;
                        break;
                    case Op.SizeVelocity:
                        ScaleBySpeed(ref p, op, a * velocity.Length() * (_plan.Local ? 1 : 100));
                        break;
                    case Op.SizeScale:
                        if ((op.Mask & 1) != 0) p.Size.X = p.BaseSize.X * a.X;
                        if ((op.Mask & 2) != 0) p.Size.Y = p.BaseSize.Y * a.Y;
                        if ((op.Mask & 4) != 0) p.Size.Z = p.BaseSize.Z * a.Z;
                        break;
                    case Op.SizeTime:
                    case Op.SizeLife:
                        if ((op.Mask & 1) != 0) p.Size.X *= a.X;
                        if ((op.Mask & 2) != 0) p.Size.Y *= a.Y;
                        if ((op.Mask & 4) != 0) p.Size.Z *= a.Z;
                        break;
                    case Op.ColorLife: p.Color = new(a, Alpha(op, op.B.At(life, p.Fractions).X)); break;
                    case Op.ColorScale:
                        p.Color *= new Vector4(a, op.B.At(time, p.Fractions).X);
                        break;
                    case Op.Camera: p.Offset = CameraOffset(p.Offset, a.X, op.Mask); break;
                    case Op.FieldScale: fieldScale *= a.X; break;
                    case Op.Dynamic: p.Dynamic[op.Index] = Dynamic(op.Axis, a.X, velocity); break;
                    case Op.SubImage: p.Frame = a.X; break;
                    case Op.SpinLife: spin *= a.X; break;
                    case Op.MeshSpinLife: meshSpin *= Axes(a); break;
                    case Op.MeshRateLife: meshSpin = op.Mask != 0 ? meshSpin * Axes(a) : MeshTurns(a); break;
                    case Op.RotationLife:
                        if (!p.RotationFrozen) p.Rotation = op.Mask != 0 ? p.Rotation * a.X : p.Rotation + a.X * MathF.Tau;
                        break;
                    case Op.Movie: p.MovieFrame += (double)a.X * dt; break;
                    case Op.Vortex: vortex = op; break;
                    case Op.Collision: if (p.Bounces > 0 && p.Age >= p.Delay) collision = op; break;
                    case Op.KillHeight: kill = op; break;
                    case Op.KillLength: bounded = true; break;
                    case Op.Direct:
                        if (p.Resting) break;
                        direct = true;
                        var point = Axes(a + p.PathOffset);
                        p.Position = _plan.Local ? point : Vector3.Transform(point, _anchor);
                        velocity = dt > 0 ? (p.Position - previous) / dt * Axes(op.C.At(life, p.Fractions)) : Vector3.Zero;
                        p.Velocity = velocity;
                        break;
                    case Op.Ground: if (p.Snap && (p.Retry || (op.Mask & 1) != 0)) surface = op; break;
                }
            }
            if (killed) { Send("epet_death", p); continue; }
            if (!direct && !p.Resting)
            {
                if (field != null && field.Intensity != 0 && fieldScale != 0)
                {
                    var local = _plan.Local ? p.Position : Vector3.Transform(p.Position, _inverse);
                    var point = Vector3.Transform(local - Axes(field.Offset), Quaternion.Conjugate(orientation));
                    if (field.Grid.TrySample(Axes(point) / field.Scale, out var flow))
                    {
                        var target = Vector3.Transform(Axes(flow), orientation) * (fieldScale * field.Intensity);
                        if (!_plan.Local) target = Vector3.TransformNormal(target, _anchor);
                        var next = Vector3.Lerp(velocity + dt * target, target, field.Tightness);
                        p.Velocity += next - velocity;
                        velocity = next;
                    }
                }
                p.Position += velocity * dt;
            }
            p.FrameVelocity = p.Resting ? Vector3.Zero : velocity;
            if (vortex != null && !p.Resting) Turn(ref p, vortex, dt);
            if (surface != null) Snap(ref p, surface, p.Retry);
            if (bounded && Vector3.DistanceSquared(p.Position, _plan.Local ? Vector3.Zero : _anchor.Translation) > p.LimitSquared) continue;
            if ((kill != null || collision != null) && !Contact(ref p, previous, kill, collision)) { Send("epet_death", p); continue; }
            if (_plan.Orbits.Length > 0) StepOrbit(i, kept, ref p, life, dt);
            p.Rotation += p.Spin * spin * dt;
            if (!p.RotationFrozen) p.Rotation3 += meshSpin * dt;
            if (kept != i) _particles[kept] = p;
            kept++;
        }
        _count = kept;
    }

    private static Vector3 DrawPosition(in Particle p) => p.Position + p.OrbitOffset;

    private static int PickImage(uint seed, int change, int frames)
    {
        uint key = seed ^ unchecked((uint)change * 0x9e3779b1u);
        return (int)(((ulong)key * (uint)frames) >> 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Vector3 Write(Span<float> output, int frames, Matrix4x4? modelView = null, Span<Vector2> uvSizes = default)
    {
        var sum = Vector3.Zero;
        int count = DrawCount;
        var inverseView = default(Matrix4x4);
        bool face = _plan.MeshAlignment.Enabled && modelView.HasValue &&
            Matrix4x4.Invert(modelView.Value, out inverseView) && float.IsFinite(inverseView.Translation.LengthSquared());
        bool sort = _strands != null || (_plan.SortByDepth || _plan.SortByDistance) && _count > 1 && modelView.HasValue;
        if (sort)
        {
            if (_order.Length < _count) _order = new (float, int)[_particles.Length];
            for (int i = 0; i < _count; i++)
            {
                if (_strands != null) { _order[i] = (_particles[i].Strand, i); continue; }
                var point = Vector3.Transform(DrawPosition(_particles[i]), modelView.GetValueOrDefault());
                _order[i] = (_plan.SortByDepth ? point.Z : -point.LengthSquared(), i);
            }
            Array.Sort(_order, 0, _count);
        }
        for (int i = 0; i < count; i++)
        {
            ref readonly var p = ref _particles[sort ? _order[i].Index : _plan.Newest ? _count - 1 - i : i];
            var dst = output.Slice(i * Stride, Stride);
            var position = DrawPosition(p);
            sum += position;
            position.CopyTo(dst);
            dst[3] = _plan.Mesh ? 0 : p.Rotation;
            p.Color.CopyTo(dst[4..]);
            dst[7] = Math.Max(0, dst[7]);
            if (_plan.Fade is { } fade && modelView is { } view)
                dst[7] *= fade.At(Vector3.Transform(position, view).Length());
            p.Dynamic.CopyTo(dst[8..]);
            if (_plan.Mesh)
            {
                Axes(p.Size).CopyTo(dst[12..]);
                var q = Rotation(p.Rotation3);
                if (face)
                    q = _plan.MeshAlignment.Turn(inverseView.Translation - position, p.FrameVelocity, p.Rotation) * q;
                else if (_plan.VelocityMesh && p.FrameVelocity.LengthSquared() > 1e-16f)
                {
                    // PSA_Velocity points mesh X along travel, in the particle's
                    // simulation space. Some radial emitters use just 0.001 uu/s
                    // as an orientation vector. Avoid applying parent yaw twice.
                    var v = p.ParentRotation == default ? p.FrameVelocity :
                        Vector3.Transform(p.FrameVelocity, Quaternion.Conjugate(p.ParentRotation));
                    q = Rotation(new(0, -MathF.Atan2(v.Z, v.X),
                        MathF.Atan2(v.Y, MathF.Sqrt(v.X * v.X + v.Z * v.Z)))) * q;
                }
                if (!face && p.ParentRotation != default) q = p.ParentRotation * q;
                dst[15] = q.X;
                dst[16] = q.Y;
                dst[17] = q.Z;
                dst[18] = q.W;
            }
            else
            {
                dst[12] = p.Size.X;
                if (_plan.Ribbon)
                {
                    SetTrailUp(dst, p.TrailUp);
                    dst[16..].Clear();
                    continue;
                }
                dst[13] = (_plan.DecalSize != null ? p.Size.Y == 0 : _plan.Square) ? p.Size.X : p.Size.Y;
                dst[15] = p.Offset * (_plan.Local ? 1 : _scale);
                p.FrameVelocity.CopyTo(dst[16..]);
            }
            // Mesh instances use the sprite frame slot for scale Z; their position W is free.
            ref float frame = ref dst[_plan.Mesh ? 3 : 14];
            if (_plan.DirectUV)
            {
                var uv = _plan.UvPosition.At(p.Age * p.InverseLife, p.Fractions);
                frame = uv.X;
                dst[19] = uv.Y;
                if (!uvSizes.IsEmpty)
                {
                    var size = _plan.UvSize.At(p.Age * p.InverseLife, p.Fractions);
                    uvSizes[i] = new(size.X, size.Y);
                }
                continue;
            }
            if (_plan.MovieStart is int first && frames > 0)
            {
                int start = first == 0 ? (int)(p.Fractions.X * frames) : Math.Min(first - 1, frames - 1);
                frame = (float)((start + p.MovieFrame) % frames);
                if (frame < 0) frame += frames;
                if (frame >= frames) frame = 0;
                dst[19] = (MathF.Floor(frame) + 1) % frames;
            }
            else if (_plan.RandomInterval is float interval && frames > 1)
            {
                // Sampling must not advance the random stream when the camera moves or playback seeks.
                uint seed = (uint)(p.Fractions.X * 4294967296d);
                float phase = interval == 0 ? _tick : Math.Min(p.Age * p.InverseLife / interval, _plan.RandomChanges);
                int change = (int)phase;
                int image = PickImage(seed, change, frames);
                bool blend = interval > 0 && change < _plan.RandomChanges;
                frame = image + (blend ? phase - change : 0);
                dst[19] = blend ? PickImage(seed, change + 1, frames) : image;
            }
            else
            {
                frame = _plan.LinearFrames && !_plan.SubImage ? Math.Min(p.Age * p.InverseLife * frames, frames - 1) : p.Frame;
                dst[19] = Math.Min(MathF.Floor(frame) + 1, frames - 1);
            }
        }
        return count == 0 ? sum : sum / count;
    }
}
