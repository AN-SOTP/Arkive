using System.Numerics;
using Arkive.Core.Discovery;
using Arkive.Core.Particles;

namespace Arkive.SmokeTests;

internal static class CascadeSmokeTests
{
    public static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("executes ordered particle modules and packs shader inputs", Ordered),
        new("particle light programs retain radius, colour and brightness inputs", Light),
        new("particle dynamic parameters use the right axes, units and clocks", Dynamic),
        new("particle parameter defaults preserve direct, absolute and zero-span mappings", Defaults),
        new("particle multipliers preserve curve tangents and nested shader inputs", Multipliers),
        new("replays particle primitives, seeded streams, lifetimes and cancellations", Replay),
        new("samples terrain in world space and declines unsupported particle programs", Terrain),
        new("particle orbit, vortex, direct paths and collision respond to authored motion", Motion),
        new("particle vector fields decode padded grids, interpolate and replay authored motion", VectorFields),
        new("particle ribbons replay moving poses and pack distance and tangent data", Trails),
        new("particle ribbon strands keep independent origins, UVs and end markers", MultiTrail),
        new("particle emitters inherit positions and receive spawn events on the same tick", Links),
        new("particle mesh surfaces retain axis order and reject invalid triangles", Surface),
        new("particle sources handle attraction, fan-in, feedback and replay", FanIn),
        new("particle world forces, moving paths and signed delays respect their clocks", EnvironmentForces),
        new("particle ranged loops replay and zero lifetime auras stop on deactivation", Timing),
        new("particle structural settings survive disabled modules without inventing spawns", Disabled),
        new("particle direct links track live sources across compaction and replay", Follow),
        new("particle cones, inherited motion and size scales preserve units and axes", Velocity),
        new("particle mesh rotations compose parent orientation and authored rates", Rotation),
        new("mesh alignment uses the current camera without changing particle motion", MeshFacing),
        new("velocity meshes point along each radial spoke, including sub-centimetre motion", RadialMeshes),
        new("particle beams retain separate segments, target parameters, speed and texture tiles", Beams),
        new("particle animation trails use sub-frame edge samples and rewind without stale knots", AnimationTrail),
        new("particle force, bounds and orbit chains evaluate in authored space", Forces),
        new("particle scalar curves retain alpha tangents and replay holding frames", Alpha),
        new("particle chains replay impact and death events and reject cycles", Chains),
        new("particle events merge independent senders and filter names and frequencies on replay", SharedEvents),
        new("particle collision sweeps through thin walls and selects the nearest contact", Walls),
        new("particle EF decals retain rectangular dimensions and implicit square height", Decals),
        new("particle transparency reorders with the camera without changing simulation state", Sort),
        new("particle near and far sprite fades follow the camera and preserve authored alpha", DistanceFade),
        new("particle editor recipes change native tables without altering the source", Recipe),
        new("particle flipbooks integrate frame rate and wrap the blend frame", Movie),
        new("particle random sub-images hold, blend and replay without advancing the random stream", RandomImages),
    ];

    private static readonly Matrix4x4 Anchor = Matrix4x4.CreateScale(.01f);
    private static void VectorFields()
    {
        static LevelProperty Property(string name, byte[] data) => new(name, "", null, 0, data, 0);
        var raw = new byte[4 + 25 * 4];
        BitConverter.TryWriteBytes(raw, 25);
        for (int i = 0; i < 8; i++) BitConverter.TryWriteBytes(raw.AsSpan(4 + i * 12), 53f + 2 * i);
        ParticleVectorField? Read() => ParticleVectorField.Read([Property("sizex", BitConverter.GetBytes(2)),
            Property("sizey", BitConverter.GetBytes(2)), Property("sizez", BitConverter.GetBytes(2)), Property("vectordata", raw)]);
        var grid = Read() ?? throw new InvalidOperationException("missing field");
        Assert(grid.TrySample(Vector3.Zero, out var middle) && middle.X == 60 && grid.TrySample(new(-.5f), out var corner)
            && corner.X == 53 && !grid.TrySample(new(2, 0, 0), out _), "field bounds or interpolation");
        raw[^1] = 1;
        Assert(Read() == null, "invalid field padding");
        raw[^1] = 0;
        BitConverter.TryWriteBytes(raw.AsSpan(4), float.NaN);
        Assert(Read() == null, "non-finite field");
        var model = Model(1, Module("particlemodulelocalvectorfield", ("vectorfield", "flow"), ("tightness", 1f),
            ("relativescale3d", new float[] { 100, 100, 100 }), ("intensity", 2f)),
            Module("particlemodulevectorfieldscaleoverlife", ("scaleoverlife", Scalar(.5f))));
        Assert(CascadeProgram.Compile(model) == null, "missing vector field cannot be simulated");
        var plan = CascadeProgram.Compile(model, fields: new Dictionary<string, ParticleVectorField> { ["flow"] = grid });
        var simulation = new CascadeEmitter(plan!, 1);
        var data = new float[CascadeEmitter.Stride];
        for (int n = 0; n < 2; n++)
        {
            simulation.Advance(0, int.MaxValue, Anchor, 0);
            simulation.Advance(2, int.MaxValue, Anchor, 0);
            simulation.Write(data, 1);
            Near(data[0], .02000333f);
        }
    }

    private static void Light()
    {
        var plan = CascadeProgram.Compile(Model(1, Module("efparticlemoduletypedatalight"),
            Module("particlemodulesize", ("startsize", Vector(80, 80, 80))),
            Module("particlemodulecolor", ("startcolor", Vector(1, .5f, .25f)), ("startalpha", Scalar(.75f)))));
        Assert(plan is { Light: true }, "light not compiled");
        var emitter = new CascadeEmitter(plan!, 5);
        emitter.Advance(1, int.MaxValue, Anchor, 0, null, default);
        var data = new float[CascadeEmitter.Stride];
        Assert(emitter.Pack(data, 1, out _) == 1 && data[4] == 1 && data[5] == .5f && data[6] == .25f &&
            data[7] == .75f, "light packing");
        Near(data[12], .8f);
        var point = Module("efparticlemoduletypedatalight", ("light", new Dictionary<string, object> { ["radius"] = 350f }));
        emitter = new CascadeEmitter(CascadeProgram.Compile(Model(1, point))!, 5);
        emitter.Advance(1, int.MaxValue, Anchor, 0);
        emitter.Pack(data, 1, out _);
        Near(data[12], 3.5f);
    }
    private static ParticleTableModel Scalar(float v) => new([v, v, v], 1, 1, 1, 0, null);
    private static ParticleTableModel Vector(float x, float y, float z) => new([0, 1, x, y, z], 3, 3, 1, 0, null);
    private static ParticleModuleModel Module(string type, params (string Key, object Value)[] properties)
        => new(type, type, properties.ToDictionary(x => x.Key, x => x.Value));

    private static ParticleEmitterModel Model(int count, params ParticleModuleModel[] modules)
        => new(3, "test", true, "spark", null,
        [
            Module("particlemodulerequired", ("emitterloops", 1), ("screenalignment", "psa_rectangle")),
            Module("particlemodulespawn", ("rate", Scalar(0)), ("burstlist", new[] { new Dictionary<string, object> { ["count"] = count } })),
            Module("particlemodulelifetime", ("lifetime", Scalar(2))),
            .. modules
        ]);

    private static void Near(float actual, float expected)
        => Assert(Math.Abs(actual - expected) < 1e-4f, $"expected {expected}, got {actual}");

    private static void Defaults()
    {
        var position = new ParticleParameterModel("Origin", 3, [-100, -2, 0], [0, 0, 0], [1, 4, 0],
            [0, 100, 0], [1, 300, 400], ["dpm_direct", "dpm_abs", "dpm_normal"], false, null, null);
        CascadeProgram? Compile(ParticleParameterModel value) =>
            CascadeProgram.Compile(Model(1, Module("particlemodulelocation", ("startlocation", value))));
        var plan = Compile(position)!;
        Assert(plan.Parameters.SequenceEqual(["origin"]), "default parameter name was not reported");
        var sim = new CascadeEmitter(plan, 5);
        sim.Advance(1, 1, Anchor, 0);
        var center = sim.Write(stackalloc float[CascadeEmitter.Stride], 1);
        Near(center.X, -1);
        Near(center.Y, 4);
        Near(center.Z, 2);
        Assert(Compile(position with { Multiply = true }) == null, "multiply needs a live distribution");
        Assert(Compile(position with { Constant = [] }) == null, "missing defaults must decline native execution");
        var input = Model(1, Module("particlemodulelocation", ("startlocation", position)));
        var system = new ParticleEffectModel("test", "test", [input]);
        var bound = CascadeProgram.CompileSystem(system, new Dictionary<string, float[]> { ["origin"] = [0, -4, -1] })[input.Index];
        Assert(bound.Parameters.Count == 0, "resolved input should not require browser simulation");
        var placed = new CascadeEmitter(bound, 5);
        placed.Advance(1, 1, Anchor, 0);
        center = placed.Write(stackalloc float[CascadeEmitter.Stride], 1);
        Near(center.X, 0);
        Near(center.Y, 0);
        Near(center.Z, 3);
        Assert(CascadeProgram.Compile(input, new Dictionary<string, float[]> { ["origin"] = [float.NaN] }) == null,
            "non-finite skill values must not enter simulation");
    }

    private static void RandomImages()
    {
        static CascadeEmitter Create(float interval, int changes, string method, string? mesh = null)
        {
            var model = Model(1, Module("particlemodulesubuv", ("subimageindex", Scalar(55))));
            var required = Module("particlemodulerequired", ("interpolationmethod", method),
                ("randomimagetime", interval), ("randomimagechanges", changes));
            return new(CascadeProgram.Compile(model with { Mesh = mesh, Modules = [required, .. model.Modules.Skip(1)] })!, 37);
        }
        static (float Frame, float Next) Sample(CascadeEmitter sim, int tick)
        {
            sim.Advance(tick, 1, Anchor, 0);
            Span<float> data = stackalloc float[CascadeEmitter.Stride];
            sim.Write(data, 8);
            Assert(data[14] is >= 0 and < 8 && data[19] is >= 0 and < 8, "invalid atlas coordinates");
            return (data[14], data[19]);
        }
        var held = Create(1, 0, "psuvim_random");
        Assert(Sample(held, 1) == Sample(held, 100), "a locked random frame changed during playback");
        var flip = Create(0, 0, "psuvim_random");
        Assert(Sample(flip, 1) != Sample(flip, 2), "zero interval did not refresh the image");
        var blended = Create(.5f, 1, "psuvim_random_blend");
        var middle = Sample(blended, 30);
        Near(middle.Frame - MathF.Floor(middle.Frame), .5f);
        Assert(middle == Sample(blended, 30), "redrawing changed the selection");
        Near(Sample(blended, 90).Frame, middle.Next);
        Assert(middle == Sample(blended, 30), "seeking changed the selection");
        var stone = Create(.5f, 1, "psuvim_random_blend", "stone");
        stone.Advance(30, 1, Anchor, 0);
        Span<float> packed = stackalloc float[CascadeEmitter.Stride];
        stone.Write(packed, 8);
        Near(packed[3], middle.Frame);
        Near(packed[19], middle.Next);
        Near(packed[14], packed[12]);
        Near(packed[18], 1);
    }

    private static void Multipliers()
    {
        var curve = new ParticleTableModel([0, 1, 0, 1, 2, 1, 2, 3], 3, 3, 0, 0, null)
        {
            Curve = [new(0, "cim_curveuser", [0, 0, 0], [4, 0, 0]), new(1, "cim_linear", [0, 0, 0], [0, 0, 0])]
        };
        var colour = new ParticleParameterModel("Tint", 3, [1, 1, 1], [0, 0, 0], [1, 1, 1],
            [0, 0, 0], [1, 1, 1], ["dpm_direct", "dpm_direct", "dpm_direct"], true, curve, null);
        var power = new ParticleParameterModel("Power", 1, [1], [0], [1], [0], [1], ["dpm_direct"], true,
            new([0, 1, 0, 1], 1, 1, 1, 0, null), null);
        var model = Model(1, Module("particlemodulecoloroverlife", ("coloroverlife", colour), ("alphaoverlife", Scalar(1))),
            Module("particlemoduleparameterdynamic", ("dynamicparams", new[] { new Dictionary<string, object> { ["paramvalue"] = power } })));
        Assert(CascadeProgram.Compile(model)!.Parameters.Contains("power"), "nested shader input not tracked");
        var plan = CascadeProgram.Compile(model, new Dictionary<string, float[]> { ["tint"] = [-2, 0, 3], ["power"] = [4] })!;
        var sim = new CascadeEmitter(plan, 1);
        Span<float> packed = stackalloc float[CascadeEmitter.Stride];
        sim.Advance(60, 1, Anchor, 0);
        sim.Write(packed, 1);
        Near(packed[4], -2);
        Near(packed[5], 0);
        Near(packed[6], 7.5f);
        Near(packed[8], 2);
        Near(curve.Curve[0].Leave[0], 4);
        Near(curve.Values[7], 3);
    }

    private static void Ordered()
    {
        var model = Model(1,
            Module("particlemodulevelocity", ("startvelocity", Vector(100, 0, 200))),
            Module("particlemodulevelocity", ("startvelocity", Vector(200, 0, -100))),
            Module("particlemodulesize", ("startsize", Vector(200, 300, 100))),
            Module("particlemodulesizemultiplylife", ("lifemultiplier", Vector(2, 3, 1)), ("multiplyy", false)),
            Module("particlemodulecoloroverlife", ("coloroverlife", Vector(1, 2, 3)), ("alphaoverlife", Scalar(2))),
            Module("particlemodulecolorscaleoverlife", ("colorscaleoverlife", Vector(.5f, 2, -1)), ("alphascaleoverlife", Scalar(.5f))),
            Module("particlemoduleparameterdynamic", ("dynamicparams", new[] { new Dictionary<string, object>
                { ["paramvalue"] = new ParticleTableModel([0, 1, 0, 1], 1, 1, 1, 0, null) } })));
        var sim = new CascadeEmitter(CascadeProgram.Compile(model)!, 5);
        sim.Advance(30, 1, Anchor, 0);
        Span<float> packed = stackalloc float[CascadeEmitter.Stride];
        var center = sim.Write(packed, 1);
        Near(center.X, 1.5f);
        Near(center.Y, .5f);
        Near(packed[4], .5f);
        Near(packed[5], 4);
        Near(packed[6], -3);
        Near(packed[7], .5f);
        Near(packed[8], .25f);
        Near(packed[12], 4);
        Near(packed[13], 3);
        Near(packed[16], 3);
        Near(packed[17], 1);
        sim.Advance(122, 1, Anchor, 0);
        Assert(sim.Count == 0, "burst must expire after deactivation");
    }

    private static void Dynamic()
    {
        var curve = new ParticleTableModel([0, 1, 0, 1], 1, 1, 1, 0, null);
        var model = Model(1,
            Module("particlemodulevelocity", ("startvelocity", Vector(30, 0, 40))),
            Module("particlemoduleparameterdynamic", ("dynamicparams", new Dictionary<string, object>[]
            {
                new() { ["paramvalue"] = Scalar(5), ["valuemethod"] = "edpv_velocityz" },
                new() { ["paramvalue"] = Scalar(5), ["valuemethod"] = "edpv_velocitymag", ["bscalevelocitybyparamvalue"] = true },
                new() { ["paramvalue"] = curve, ["buseemittertime"] = true },
                new() { ["paramvalue"] = curve }
            })));
        var sim = new CascadeEmitter(CascadeProgram.Compile(model)!, 3);
        sim.Advance(31, int.MaxValue, Anchor, 0);
        Span<float> packed = stackalloc float[CascadeEmitter.Stride];
        sim.Write(packed, 1);
        Near(packed[8], 40);
        Near(packed[9], 250);
        Near(packed[10], .5f);
        Near(packed[11], 31f / 120);
    }

    private static void Replay()
    {
        var model = Model(12,
            Module("efparticlemodulelocationcirclesurface", ("splitcirclecount", 12), ("startradius", Scalar(100))),
            Module("particlemodulelocationprimitivesphere_seeded", ("startradius", Scalar(5)), ("surfaceonly", true),
                ("randomseedinfo", new Dictionary<string, object> { ["randomseeds"] = new[] { 123 } })));
        var plan = CascadeProgram.Compile(model)!;
        var sim = new CascadeEmitter(plan, 1);
        sim.Advance(60, int.MaxValue, Anchor, 0);
        var baseline = new float[12 * CascadeEmitter.Stride];
        sim.Write(baseline, 1);
        for (int i = 0; i < 12; i++)
        {
            float angle = MathF.Tau * (i + .5f) / 12;
            var point = new Vector3(baseline.AsSpan(i * CascadeEmitter.Stride, 3));
            Near(Vector3.Distance(point, new(MathF.Cos(angle), 0, MathF.Sin(angle))), .05f);
        }
        foreach (var replay in new[] { sim, new CascadeEmitter(plan, 67) })
        {
            for (int i = 0; i <= 60; i++) replay.Advance(i, int.MaxValue, Anchor, 0);
            var result = new float[baseline.Length];
            replay.Write(result, 1);
            Assert(result.SequenceEqual(baseline), "module seed or rewind changed");
        }
        try
        {
            sim.Advance(61, 60, Anchor, 0, cancellationToken: new(true));
            throw new InvalidOperationException("cancelled simulation ran");
        }
        catch (OperationCanceledException) { }
    }

    private static CascadeProgram Plan(ParticleEmitterModel model)
        => CascadeProgram.Compile(model) ?? throw new InvalidOperationException("Declined supported particle program");

    private static void Motion()
    {
        var location = Module("particlemodulelocation", ("startlocation", Vector(100, 0, 0)));
        var orbit = Module("particlemoduleorbit", ("offsetamount", Vector(100, 0, 0)), ("rotationrateamount", Vector(0, 0, .25f)));
        foreach (bool adjust in new[] { false, true })
        {
            var spin = Module("efparticlemodulelocationprimitivecylinderspin_seeded", ("startradius", Scalar(100)),
                ("surfaceonly", true), ("badjustforworldspace", adjust));
            var cylinder = new CascadeEmitter(Plan(Model(1, spin)), 1);
            var facing = Anchor * Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(2, 0, 1);
            cylinder.Advance(1, int.MaxValue, facing, 0);
            Near(Vector3.Distance(cylinder.Write(new float[CascadeEmitter.Stride], 1),
                adjust ? new(2, 0, 0) : new(3, 0, 1)), 0);
        }
        var xSpin = Module("efparticlemodulelocationprimitivecylinderspin", ("spinaxis", "pmlpcs_axis_x"),
            ("startradius", Scalar(200)), ("surfaceonly", true), ("startcylinderrot", Scalar(90)));
        var xCylinder = new CascadeEmitter(Plan(Model(1, xSpin)), 1);
        xCylinder.Advance(1, int.MaxValue, Anchor, 0);
        Near(Vector3.Distance(xCylinder.Write(new float[CascadeEmitter.Stride], 1), new(0, 0, 2)), 0);
        var vortex = Module("efparticlemodulevortex", ("power", 90f));
        var data = new float[CascadeEmitter.Stride];
        foreach (var model in new[] { Model(1, orbit), Model(1, location, vortex) })
        {
            var sim = new CascadeEmitter(Plan(model), 1);
            sim.Advance(60, int.MaxValue, Anchor, 0);
            Near(Vector3.Distance(sim.Write(data, 1), Vector3.UnitZ), 0);
        }
        var path = new CascadeEmitter(Plan(Model(1, Module("particlemodulelocationdirect",
            ("location", Vector(0, 200, 0)), ("locationoffset", Vector(10, 0, 0))))), 5);
        path.Advance(10, int.MaxValue, Anchor, 0);
        Near(Vector3.Distance(path.Write(data, 1), new(.1f, 0, 2)), 0);
        var falling = Module("particlemodulevelocity", ("startvelocity", Vector(0, 0, -200)));
        var above = Module("particlemodulelocation", ("startlocation", Vector(0, 0, 100)));
        var bounce = new CascadeEmitter(Plan(Model(1, above, falling, Module("particlemodulecollision",
            ("maxcollisions", Scalar(2)), ("dampingfactor", Vector(1, 1, 1))))), 1);
        bounce.Advance(36, int.MaxValue, Anchor, 0);
        Assert(bounce.Write(data, 1).Y > 0 && data[17] > 0, "floor collision did not reflect the particle");
        var kill = new CascadeEmitter(Plan(Model(1, above, falling, Module("particlemodulecollision"))), 1);
        kill.Advance(36, int.MaxValue, Anchor, 0);
        Assert(kill.Count == 0, "collision completion did not kill the particle");
    }

    private static void Decals()
    {
        var decal = Module("efparticlemoduletypedatadecal", ("defaultsize", new float[] { 400, 250 }));
        var depth = Plan(Model(1, Module("efparticlemoduletypedatadecal", ("nearplane", -150f),
            ("farplane", 250f), ("blendrange", new float[] { 50, 300 })))).DecalDepth;
        Assert(depth is { } range && Vector4.Distance(range, new(-1.5f, 2.5f, .5f, 2.5f)) < .0001f,
            "Decal projection must convert centimetres to metres and cap the fade at the projector origin.");
        var data = new float[CascadeEmitter.Stride];
        foreach (var (model, x, y) in new[] {
            (Model(1, decal), 4f, 2.5f),
            (Model(1, decal, Module("particlemodulesize", ("startsize", Vector(1400, 0, 0)))), 14f, 14f),
            (Model(1, decal, Module("particlemodulesize", ("startsize", Vector(1500, 1850, 0)))), 15f, 18.5f)
        })
        {
            var sim = new CascadeEmitter(Plan(model), 1);
            sim.Advance(1, 1, Anchor, 0);
            sim.Write(data, 1);
            Near(data[12], x);
            Near(data[13], y);
        }
    }

    private static void Walls()
    {
        var walls = new CascadeCollision();
        foreach (var x in new[] { 3f, 1f })
            walls.Add(new(x, 0, -2), new(x, 4, 0), new(x, 0, 2));
        Assert(walls.Trace(new(0, 1, 0), new(4, 1, 0), out var fraction, out var normal), "wall missed");
        Near(fraction, .25f);
        Near(normal.X, -1);
        Assert(!walls.Trace(new(0, 1, 2), new(4, 1, 2), out _, out _), "outside triangle");
        var stacked = new CascadeCollision();
        for (int i = 0; i < 9000; i++)
            stacked.Add(new(1, 6, -1), new(1, 7, 0), new(1, 6, 1));
        stacked.Add(new(1, 0, -1), new(1, 2, 0), new(1, 0, 1));
        Assert(stacked.Trace(new(0, 1, 0), new(4, 1, 0), out var t, out _) && t == .25f,
            "overhead detail must not exhaust the ground trace budget");
        var sim = new CascadeEmitter(Plan(Model(1, Module("particlemodulelocation", ("startlocation", Vector(0, 0, 100))),
            Module("particlemodulevelocity", ("startvelocity", Vector(12000, 0, 0))),
            Module("particlemodulecollision", ("maxcollisions", Scalar(3)), ("dampingfactor", Vector(1, 1, 1))))), 1);
        var data = new float[CascadeEmitter.Stride];
        sim.Advance(2, 1, Anchor, 0, walls: walls);
        Assert(sim.Write(data, 1).X < 0 && data[16] < 0, "particle tunnelled through wall");
        sim.Advance(2, 1, Anchor, 0);
        Near(sim.Write(data, 1).X, 4);
        var vertical = new CascadeEmitter(Plan(Model(1, Module("particlemodulelocation", ("startlocation", Vector(0, 0, 100))),
            Module("particlemodulevelocity", ("startvelocity", Vector(12000, 0, -1200))),
            Module("particlemodulecollision", ("bonlyverticalnormalsdecrementcount", true)))), 1);
        vertical.Advance(1, 1, Anchor, 0, walls: walls);
        Assert(vertical.Count == 1, "wall used the floor bounce");
        vertical.Advance(20, 1, Anchor, 0, walls: walls);
        Assert(vertical.Count == 0, "floor did not consume collision");
    }

    private static void Trails()
    {
        var poses = Enumerable.Range(0, 7).Select(i => Anchor * Matrix4x4.CreateTranslation(i, 0, 0)).ToArray();
        var plan = Plan(Model(0, Module("particlemoduletypedataribbon", ("tilingdistance", 100f)),
            Module("particlemodulespawnperunit", ("spawnperunit", Scalar(1)), ("unitscalar", 100f))));
        var sim = new CascadeEmitter(plan, 1);
        sim.Advance(6, int.MaxValue, poses[^1], 0, poses: poses);
        var data = new float[sim.CapacityNeeded * CascadeEmitter.Stride];
        Assert(sim.Pack(data, 1, out _) == 6, "expected one ribbon knot per metre");
        Near(data[0], 1);
        Near(data[16], 1);
        Near(data[17], 5);
        Near(data[18], 7);
        Near(data[5 * CascadeEmitter.Stride], 6);
        for (var i = 0; i < poses.Length; i++)
            sim.Advance(i, int.MaxValue, poses[i], 0, poses: poses.AsSpan(0, i + 1));
        var replay = new float[data.Length];
        Assert(sim.Pack(replay, 1, out _) == 6 && replay.SequenceEqual(data), "seek and playback disagree");
        foreach (var axis in new[] { "trails_worldup", "trails_sourceup" })
        {
            var ribbon = Module("particlemoduletypedataribbon", ("renderaxis", axis), ("bspawninitialparticle", true),
                ("benabletangentdiffinterpscale", true));
            var moving = new CascadeEmitter(Plan(Model(0, ribbon,
                Module("particlemodulespawnperunit", ("spawnperunit", Scalar(1)), ("unitscalar", 100f)))), 1);
            var rotated = poses.Select(p => Matrix4x4.CreateRotationX(MathF.PI / 2) * p).ToArray();
            moving.Advance(6, int.MaxValue, rotated[^1], 0, poses: rotated);
            var packed = new float[moving.CapacityNeeded * CascadeEmitter.Stride];
            Assert(moving.Pack(packed, 1, out _) == 7, "missing first moving knot");
            Near(packed[0], 0);
            Near(packed[axis == "trails_worldup" ? 13 : 14], axis == "trails_worldup" ? 1 : .01f);
            Near(packed[18], 1);
        }
    }

    private static void MultiTrail()
    {
        var source = Model(2, Module("efparticlemodulelocationcirclesurface", ("splitcirclecount", 2), ("startradius", Scalar(100))),
            Module("particlemodulevelocity", ("startvelocity", Vector(6000, 0, 0)))) with { Index = 1, Name = "parent" };
        var trail = Model(0, Module("particlemoduletypedataribbon", ("maxtrailcount", 2), ("bspawninitialparticle", true)),
            Module("particlemoduletrailsource", ("sourcemethod", "pet2srcm_particle"), ("sourcename", "parent")),
            Module("particlemodulespawnperunit", ("spawnperunit", Scalar(1)), ("unitscalar", 100f)));
        var plans = CascadeProgram.CompileSystem(new("ribbons", "test", [trail, source]));
        var sim = new CascadeEmitter(plans[3], 12);
        sim.Advance(4, int.MaxValue, Anchor, 0);
        const int stride = CascadeEmitter.Stride;
        var data = new float[stride * sim.CapacityNeeded];
        Assert(sim.Pack(data, 1, out _) == 8, "expected two trails with four knots");
        for (int i = 0; i < 8; i++)
        {
            Near(data[i * stride], 1 + i % 4);
            Near(data[i * stride + 2], i < 4 ? 1 : -1);
            Near(data[i * stride + 16], 1 - i % 4 / 3f);
            Assert((data[i * stride + 18] == 0) == (i % 4 == 3), "joined independent trails");
        }
    }

    private static void AnimationTrail()
    {
        var model = Model(0, Module("particlemoduletypedataanimtrail", ("tilingdistance", 100f)));
        Assert(CascadeProgram.Compile(model) == null, "an animation trail requires the recorded track");
        var paused = CascadeProgram.CompileSystem(new("trail", "test", [model]), waitForTrail: true)[model.Index];
        var idle = new CascadeEmitter(paused, 17);
        idle.Advance(40, int.MaxValue, Matrix4x4.Identity, 0);
        idle.Advance(4, int.MaxValue, Matrix4x4.Identity, 0);
        Assert(paused.WaitingForTrack && idle.Count == 0 && idle.Tick == 4, "no synthetic motion for a missing track");
        Assert(CascadeProgram.CompileSystem(new("trail", "test", [model with { TrailSamples = [] }]),
            waitForTrail: true).Count == 0, "invalid samples are not a waiting track");
        static ParticleTrailSample Point(float time, float x) => new(time, new(x, 0, -20), new(x, 0, 0), new(x, 0, 20));
        var sim = new CascadeEmitter(Plan(model with
        {
            TrailSamples = [Point(0, 0), Point(.004f, 10), Point(.009f, 30), Point(.021f, 50)]
        }), 9);
        var data = new float[4 * CascadeEmitter.Stride];
        foreach (int tick in new[] { 1, 2, 1, 2 })
        {
            sim.Advance(tick, int.MaxValue, Anchor, 0);
            int count = sim.Pack(data, 1, out _);
            Assert(count == (tick == 1 ? 3 : 4), "lost sub-frame samples");
            Near(data[12], .4f);
            Near(data[13], .4f);
            Near(data[17], tick == 1 ? .3f : .5f);
            Near(data[CascadeEmitter.Stride], .1f);
        }
        var moving = new CascadeEmitter(Plan(model with
        {
            TrailSamples = [Point(0, 100), Point(1f / 120, 100), Point(1f / 60, 100)]
        }), 9);
        var end = Anchor * Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(2, 0, 0);
        moving.Advance(1, int.MaxValue, end, 0, poses: [Anchor, end]);
        Assert(moving.Pack(data, 1, out _) == 3, "turning track lost a knot");
        Near(data[0], 1);
        Near(data[2], 0);
        Near(data[CascadeEmitter.Stride], 1 + MathF.Sqrt(.5f));
        Near(data[CascadeEmitter.Stride + 2], -MathF.Sqrt(.5f));
        Near(data[2 * CascadeEmitter.Stride], 2);
        Near(data[2 * CascadeEmitter.Stride + 2], -1);
    }

    private static void Beams()
    {
        var curved = Model(1, Module("particlemoduletypedatabeam2", ("interpolationpoints", 4), ("sheets", 0),
            ("tapermethod", "pebtm_full"), ("taperfactor", Scalar(.5f))),
            Module("particlemodulebeamsource", ("sourcetangentmethod", "peb2sttm_distribution"),
                ("sourcetangent", Vector(0, 0, 100))),
            Module("particlemodulebeamtarget", ("target", Vector(200, 0, 0))),
            Module("particlemodulesize", ("startsize", Vector(40, 40, 40))));
        var interpolated = new CascadeEmitter(Plan(curved), 22);
        interpolated.Advance(1, int.MaxValue, Anchor, 0);
        var knots = new float[5 * CascadeEmitter.Stride];
        Assert(interpolated.Pack(knots, 1, out _) == 5, "missing beam interpolation points");
        Near(knots[2 * CascadeEmitter.Stride + 1], .125f);
        Near(knots[4 * CascadeEmitter.Stride], 2);
        Near(knots[12], .2f);
        Near(knots[4 * CascadeEmitter.Stride + 18], 0);
        var model = Model(2, Module("particlemoduletypedatabeam2", ("maxbeamcount", 2), ("speed", 200f),
            ("texturetiledistance", 50f), ("beammethod", "peb2m_target")),
            Module("particlemodulebeamsource", ("source", Vector(10, 0, 0))),
            Module("particlemodulebeamtarget", ("targetmethod", "peb2stm_userset"), ("targetname", "Target")));
        var program = CascadeProgram.Compile(model, new Dictionary<string, float[]> { ["target"] = [310, 0, 0] })!;
        Assert(program.Ribbon && program.Parameters.Count == 0, "beam endpoint was not bound");
        var sim = new CascadeEmitter(program, 99);
        var data = new float[4 * CascadeEmitter.Stride];
        foreach (var tick in new[] { 30, 100, 30 })
        {
            sim.Advance(tick, int.MaxValue, Anchor, 0);
            Assert(sim.CapacityNeeded == 4 && sim.Pack(data, 1, out _) == 4, "missing beam endpoint");
            float length = tick == 30 ? 1 : 3;
            for (int i = 0; i < 4; i++)
            {
                var k = i * CascadeEmitter.Stride;
                Near(data[k], .1f + i % 2 * length);
                Near(data[k + 17], i % 2 * length * 2);
                Near(data[k + 18], 1 - i % 2);
            }
        }
    }

    private static void Forces()
    {
        var sim = new CascadeEmitter(Plan(Model(1, Module("particlemoduleattractorpoint", ("position", Vector(100, 0, 0)),
            ("range", Scalar(200)), ("strength", Scalar(100)), ("boverridevelocity", true)),
            Module("particlemodulekillbox", ("lowerleftcorner", Vector(-10, -10, -10)), ("upperrightcorner", Vector(30, 10, 10))))), 10);
        sim.Advance(12, int.MaxValue, Anchor, 0);
        Near(sim.Write(stackalloc float[CascadeEmitter.Stride], 1).X, .2f);
        sim.Advance(24, int.MaxValue, Anchor, 0);
        Assert(sim.Count == 0, "particle escaped the kill box");
        ParticleModuleModel Orbit(string mode, float x, float turns) => Module("particlemoduleorbit",
            ("chainmode", "eochainmode_" + mode), ("offsetamount", Vector(x, 0, 0)), ("rotationamount", Vector(0, 0, turns)));
        var orbit = new CascadeEmitter(Plan(Model(1, Orbit("link", 20, .25f), Orbit("add", 30, 0),
            Orbit("scale", 2, 1), Orbit("link", 50, -.25f))), 9);
        orbit.Advance(1, int.MaxValue, Anchor, 0);
        Near(Vector3.Distance(orbit.Write(stackalloc float[CascadeEmitter.Stride], 1), new(.5f, 0, 1)), 0);
    }

    private static void Alpha()
    {
        var alpha = new ParticleTableModel([0, 1, 0, 1, 0], 1, 1, 0, 0, "Alpha")
        {
            Curve = [new(0, "cim_curveuser", [0], [2]), new(.5f, "cim_constant", [0], [0]), new(1, "cim_linear", [0], [0])]
        };
        var sim = new CascadeEmitter(Plan(Model(1, Module("particlemodulecoloroverlife", ("alphaoverlife", alpha)))), 3);
        var data = new float[CascadeEmitter.Stride];
        foreach (int tick in new[] { 30, 90, 30 })
        {
            sim.Advance(tick, int.MaxValue, Anchor, 0);
            sim.Write(data, 1);
            Near(data[7], tick == 30 ? .625f : 1);
        }
    }

    private static void Timing()
    {
        var model = Model(1);
        var required = Module("particlemodulerequired", ("bemitterdurationuserange", true), ("emitterduration", .25f),
            ("emitterdurationlow", .1f), ("bdurationrecalceachloop", true), ("bemitterdelayuserange", true),
            ("emitterdelay", .2f), ("emitterdelaylow", .1f), ("bdelayfirstlooponly", true), ("emitterloops", 4));
        var plan = Plan(model with { Modules = [required, model.Modules[1], Module("particlemodulelifetime", ("lifetime", Scalar(0)))] });
        Assert(plan.Persistent, "zero lifetime must not expire after one tick");
        int[] Starts(CascadeEmitter emitter)
        {
            emitter.Advance(0, 120, Anchor, 0);
            var starts = new List<int>();
            for (int i = 1; i <= 119; i++)
            {
                emitter.Advance(i, 120, Anchor, 0);
                if (emitter.Count > starts.Count) starts.Add(i);
            }
            Assert(emitter.Count == 4 && starts[0] is >= 7 and <= 13, "wrong initial delay or loop count");
            for (int i = 1; i < starts.Count; i++)
                Assert(starts[i] - starts[i - 1] is >= 6 and <= 15, "duration range or first-loop delay violated");
            emitter.Advance(120, 120, Anchor, 0);
            Assert(emitter.Count == 0, "aura survived stop");
            return starts.ToArray();
        }
        var sim = new CascadeEmitter(plan, 81);
        var times = Starts(sim);
        Assert(times.SequenceEqual(Starts(sim)), "seek changed random timings");
        Assert(!times.SequenceEqual(Starts(new(plan, 100))), "range ignored seed");
    }

    private static void Follow()
    {
        var bursts = new Dictionary<string, object>[] { new() { ["count"] = 1 }, new() { ["count"] = 1, ["time"] = .1f } };
        var source = Model(0);
        source = source with { Name = "spark", Index = 2, Modules = [source.Modules[0],
            Module("particlemodulespawn", ("rate", Scalar(0)), ("burstlist", bursts)),
            Module("particlemodulelifetime", ("lifetime", Scalar(.25f))),
            Module("particlemodulevelocity", ("startvelocity", Vector(100, 0, 0)))] };
        var child = Model(0, Module("efparticlemodulelocationemitterdirect", ("emittername", "spark"),
            ("offsetpos", new float[] { 0, 0, 10 })));
        child = child with { Modules = [child.Modules[0], source.Modules[1], child.Modules[2], child.Modules[3]] };
        var plans = CascadeProgram.CompileSystem(new("follow", "test", [child, source]));
        var sim = new CascadeEmitter(plans[3], 88);
        var data = new float[CascadeEmitter.Stride * 2];
        foreach (var tick in new[] { 12, 17, 24, 12, 17, 24 })
        {
            sim.Advance(tick, int.MaxValue, Anchor, 0);
            Assert(sim.Count == (tick == 12 ? 2 : tick == 17 ? 1 : 0), "followed a recycled particle");
            if (sim.Count == 0) continue;
            sim.Write(data, 1);
            Near(data[0], (tick == 12 ? 12 : 11) / 60f);
            Near(data[1], .1f);
        }
        var poses = Enumerable.Range(0, 5).Select(i => Anchor * Matrix4x4.CreateTranslation(i, 0, 0)).ToArray();
        var local = Module("particlemodulerequired", ("buselocalspace", true), ("emitterloops", 1));
        foreach (bool localParent in new[] { true, false })
        {
            var parent = Model(1) with { Name = "spark", Index = 2 };
            var follower = Model(1, child.Modules[3]);
            if (localParent) parent = parent with { Modules = [local, .. parent.Modules.Skip(1)] };
            else follower = follower with { Modules = [local, .. follower.Modules.Skip(1)] };
            var follow = new CascadeEmitter(CascadeProgram.CompileSystem(new("mixed", "test", [parent, follower]))[3], 88);
            foreach (int tick in new[] { 4, 1, 4 })
            {
                follow.Advance(tick, int.MaxValue, poses[tick], 0, poses: poses.AsSpan(0, tick + 1));
                var point = follow.Write(data, 1);
                if (!localParent) point = Vector3.Transform(point, poses[tick]);
                Near(point.X, localParent ? tick : 1);
                Near(point.Y, .1f);
            }
        }
    }

    private static void Disabled()
    {
        var required = Module("particlemodulerequired", ("benabled", false), ("buselocalspace", true), ("emitterloops", 1));
        var model = Model(1);
        var spawn = Module("particlemodulespawn", ("benabled", false), ("rate", Scalar(60)),
            ("burstlist", model.Modules[1].Values["burstlist"]));
        var sim = new CascadeEmitter(Plan(model with { Modules = [required, spawn, model.Modules[2]] }), 2);
        sim.Advance(60, int.MaxValue, Anchor, 0);
        Assert(sim.Count == 0, "disabled rate and burst");
        var longLife = Plan(model with { Modules = [required, model.Modules[1],
            Module("particlemodulelifetime", ("lifetime", Scalar(500))),
            Module("particlemodulecollision", ("bapplyphysics", true))] });
        Assert(longLife.Local && longLife.Tail == 500, "required settings and long-lived particles");
        var running = new CascadeEmitter(longLife, 1);
        running.Advance(7200, int.MaxValue, Anchor, 0, maxSteps: 7200);
        var history = new Matrix4x4[7201];
        history[^2] = history[^1] = Anchor;
        running.Advance(7201, int.MaxValue, Anchor, 0, poses: history, maxSteps: 7200);
        Assert(running.Count == 1, "long-lived particles must survive continuous playback");
        try { running.Advance(7202, int.MaxValue, Anchor, 1, maxSteps: 7200); }
        catch (InvalidDataException)
        {
            Assert(running.Tick == 7201, "oversized replay mutated playback");
            return;
        }
        throw new InvalidOperationException("a ground change must not bypass the replay limit");
    }

    private static void Velocity()
    {
        var model = Model(1, Module("particlemodulevelocitycone", ("direction", new float[] { 1, 0, 0 }), ("velocity", Scalar(100))),
            Module("particlemodulevelocityinheritparent", ("scale", Vector(1, 1, .5f))),
            Module("particlemoduleaccelerationoverlifetime", ("acceloverlife", Vector(60, 0, 0))),
            Module("particlemodulesize", ("startsize", Vector(50, 100, 10))),
            Module("particlemodulesizemultiplylife", ("lifemultiplier", Vector(10, 2, 1))),
            Module("particlemodulesizescale", ("sizescale", Vector(.25f, 10, 1)), ("enabley", false)),
            Module("particlemodulesizemultiplyvelocity", ("velocitymultiplier", Vector(1, 1, 1)), ("multiplyx", false),
                ("capmaxsize", new float[] { 0, 250, 0 })));
        var sim = new CascadeEmitter(Plan(model), 9);
        sim.Advance(1, int.MaxValue, Anchor, 0, poses: [Anchor, Anchor * Matrix4x4.CreateTranslation(0, 1f / 30, 0)]);
        var data = new float[CascadeEmitter.Stride];
        sim.Write(data, 1);
        Near(data[16], 1.01f);
        Near(data[17], 1);
        Near(data[12], .125f);
        Near(data[13], 2.5f);
        var offset = Plan(Model(1, Module("particlemodulelocationworldoffset", ("startlocation", Vector(100, 0, 50)))));
        var world = new CascadeEmitter(offset, 2);
        world.Advance(1, int.MaxValue, Anchor * Matrix4x4.CreateRotationY(MathF.PI / 2), 0);
        world.Write(data, 1);
        Near(data[0], 1);
        Near(data[1], .5f);
        Near(data[2], 0);
    }

    private static void MeshFacing()
    {
        var data = new float[CascadeEmitter.Stride];
        // One tick of 1 cm/s along UE Y has elapsed before packing.
        var origin = new Vector3(.7f, 1.1f, -2.2f + .01f / 60);
        CascadeEmitter Scene(string option = "", string lockAxis = "", string mode = "", bool local = false,
            string alignment = "psa_typespecific", float rotation = 0)
        {
            var source = Model(1,
                Module("particlemoduletypedatamesh", ("bcamerafacing", option != ""), ("camerafacingoption", option),
                    ("axislockoption", lockAxis), ("meshalignment", mode)),
                Module("particlemodulelocation", ("startlocation", Vector(70, -220, 110))),
                Module("particlemodulerotation", ("startrotation", Scalar(rotation))),
                Module("particlemodulevelocity", ("startvelocity", Vector(0, 1, 0))));
            var required = Module("particlemodulerequired", ("emitterloops", 1), ("screenalignment", alignment),
                ("buselocalspace", local));
            var sim = new CascadeEmitter(Plan(source with { Mesh = "fan", Modules = [required, .. source.Modules.Skip(1)] }), 17);
            sim.Advance(1, int.MaxValue, Anchor, 0);
            return sim;
        }
        Quaternion Read(CascadeEmitter sim, Vector3 eye, bool local = false)
        {
            var transform = Matrix4x4.CreateTranslation(-origin - eye);
            var p = sim.Write(data, 1, local ? Anchor * transform : transform);
            Near(Vector3.Distance(p * (local ? .01f : 1), origin), 0);
            var q = new Quaternion(data[15], data[16], data[17], data[18]);
            Near(q.LengthSquared(), 1);
            return q;
        }
        static void Points(Quaternion q, Vector3 from, Vector3 to) =>
            Near(Vector3.Distance(Vector3.Transform(from, q), Vector3.Normalize(to)), 0);

        foreach (bool local in new[] { false, true })
        {
            var sim = Scene(mode: "psma_meshfacecamerawithspin", local: local);
            var eye = new Vector3(-2, 3, 1);
            Points(Read(sim, eye, local), Vector3.UnitX, eye);
            var first = data.ToArray();
            Points(Read(sim, Vector3.UnitY, local), Vector3.UnitX, Vector3.UnitY);
            Read(sim, eye, local);
            Assert(first.SequenceEqual(data), "view-dependent mesh rotation accumulated over successive draws");
        }

        var camera = Read(Scene("xaxisfacing_negativeyup", "epal_z"), -Vector3.UnitZ);
        Points(camera, Vector3.UnitX, -Vector3.UnitZ);
        Points(camera, -Vector3.UnitZ, Vector3.UnitY);
        Points(Read(Scene(lockAxis: "epal_z"), Vector3.UnitX), Vector3.UnitX, Vector3.UnitY);
        Points(Read(Scene(mode: "psma_meshfacecamerawithlockedaxis"), new(0, 1, 1)), Vector3.UnitX, Vector3.UnitZ);
        Points(Read(Scene(alignment: "psa_rectangle"), -Vector3.UnitZ), Vector3.UnitX, Vector3.UnitX);
        Points(Read(Scene(mode: "psma_meshfacecamerawithspin", rotation: .25f), Vector3.UnitX), Vector3.UnitX, Vector3.UnitY);
        var velocity = Read(Scene("velocityaligned_negativezaxisfacing", alignment: "psa_square"), -Vector3.UnitX);
        Points(velocity, Vector3.UnitX, Vector3.UnitZ);
        Points(velocity, -Vector3.UnitY, -Vector3.UnitX);
        var locked = Read(Scene("lockedaxis_yaxisfacing", "epal_negative_x"), Vector3.UnitY);
        Points(locked, Vector3.UnitX, -Vector3.UnitX);
        Points(locked, Vector3.UnitZ, Vector3.UnitY);
        Read(Scene("xaxisfacing_noup"), -Vector3.UnitX);
        Read(Scene(), Vector3.Zero);
    }

    private static void RadialMeshes()
    {
        var ring = Model(12,
            Module("particlemoduletypedatamesh"), Module("particlemodulemeshrotation", ("binheritparent", true)),
            Module("efparticlemodulelocationcirclesurface", ("velocity", true), ("velocityscale", Scalar(.001f)),
                ("startradius", Scalar(280)), ("splitcirclecount", 12), ("startrot", Scalar(30))));
        foreach (var local in new[] { false, true })
        {
            var required = Module("particlemodulerequired", ("emitterloops", 1), ("screenalignment", "psa_velocity"),
                ("buselocalspace", local));
            var sim = new CascadeEmitter(Plan(ring with { Mesh = "spoke", Modules = [required, .. ring.Modules.Skip(1)] }), 8);
            sim.Advance(2, int.MaxValue, Anchor * Matrix4x4.CreateRotationY(.65f), 0);
            var data = new float[12 * CascadeEmitter.Stride];
            sim.Write(data, 1);
            Assert(sim.DrawCount == 12, "radial burst lost particles");
            for (int i = 0; i < data.Length; i += CascadeEmitter.Stride)
            {
                var direction = Vector3.Normalize(new Vector3(data.AsSpan(i, 3)));
                var q = new Quaternion(data[i + 15], data[i + 16], data[i + 17], data[i + 18]);
                Near(Vector3.Distance(Vector3.Transform(Vector3.UnitX, q), direction), 0);
            }
        }
    }

    private static void Rotation()
    {
        var model = Model(1, Module("particlemodulemeshrotation", ("binheritparent", true)),
            Module("particlemodulemeshrotationrateoverlife", ("rotrate", Vector(1, 0, 0)))) with { Mesh = "shard" };
        var sim = new CascadeEmitter(Plan(model), 9);
        var parent = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .5f);
        sim.Advance(15, int.MaxValue, Anchor * Matrix4x4.CreateFromQuaternion(parent), 0);
        var data = new float[CascadeEmitter.Stride];
        sim.Write(data, 1);
        var q = new Quaternion(data[15], data[16], data[17], data[18]);
        Near(Math.Abs(Quaternion.Dot(parent * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2), q)), 1);
        var bend = Model(1, Module("particlemodulesize", ("startsize", Vector(-2.5f, 2.5f, -.2f)))) with { Mesh = "bend" };
        foreach (var flip in new[] { false, true })
        {
            var required = Module("particlemodulerequired", ("ballowimageflipping", flip), ("buselocalspace", true));
            var emitter = new CascadeEmitter(Plan(bend with { Modules = [required, .. bend.Modules.Skip(1)] }), 1);
            emitter.Advance(1, int.MaxValue, Anchor, 0);
            emitter.Write(data, 1);
            Near(data[12], flip ? -2.5f : 2.5f);
            Near(data[13], flip ? -.2f : .2f);
            Near(data[14], 2.5f);
        }
    }

    private static void Links()
    {
        var events = new Dictionary<string, object>[] { new() { ["type"] = "epet_spawn", ["customname"] = "spark" } };
        var source = Plan(Model(1, Module("particlemodulelocation", ("startlocation", Vector(0, 0, 100))),
            Module("particlemoduleeventgenerator", ("events", events))));
        var child = Plan(Model(2, Module("particlemodulelocationemitter", ("emittername", "test"))));
        foreach (bool stop in new[] { true, false })
        {
            var target = Model(1, Module("particlemoduleeventreceiverkillparticles", ("eventname", "spark"), ("bstopspawning", stop)));
            var continuous = target with { Modules = [target.Modules[0], Module("particlemodulespawn", ("rate", Scalar(60))),
                .. target.Modules.Skip(2)] };
            var killed = new CascadeEmitter(Plan(continuous), 1, source);
            killed.Advance(1, int.MaxValue, Anchor, 0);
            Assert(killed.Count == 0, "kill event did not clear live particles");
            killed.Advance(3, int.MaxValue, Anchor, 0);
            Assert(killed.Count == (stop ? 0 : 2), "kill and stop-spawning must be independent");
        }
        var receiver = Plan(Model(0, Module("particlemoduleeventreceiverspawn", ("eventgeneratortype", "epet_spawn"),
            ("eventname", "spark"), ("spawncount", Scalar(2)))));
        var data = new float[2 * CascadeEmitter.Stride];
        foreach (var plan in new[] { child, receiver })
        {
            var sim = new CascadeEmitter(plan, 1, source);
            sim.Advance(1, int.MaxValue, Anchor, 0);
            Assert(sim.Count == 2, "source was not evaluated before child");
            Near(sim.Write(data, 1).Y, 1);
            sim.Advance(10, int.MaxValue, Anchor, 0);
            Assert(sim.Count == 2, "duplicated source events");
        }
    }

    private static void Surface()
    {
        Vector3[] vertices = [new(0, 1, 0), new(2, 1, 0), new(0, 1, 2)];
        Assert(ParticleSurface.Create(vertices, [0, 1, 3]) == null && ParticleSurface.Create(vertices, [0, 0, 0]) == null,
            "invalid mesh shape");
        var module = Module("efparticlemodulelocationprimitivemesh", ("surfaceonly", true)) with
            { Surface = ParticleSurface.Create(vertices, [0, 1, 2]) };
        var sim = new CascadeEmitter(Plan(Model(16, module)), 74);
        sim.Advance(1, int.MaxValue, Anchor, 0);
        var data = new float[16 * CascadeEmitter.Stride];
        sim.Write(data, 1);
        for (int i = 0; i < data.Length; i += CascadeEmitter.Stride)
        {
            Near(data[i + 1], 1);
            Assert(data[i] >= 0 && data[i + 2] >= 0 && data[i] + data[i + 2] <= 2.0001f, "particle outside mesh");
        }
    }

    private static void EnvironmentForces()
    {
        var walls = new CascadeCollision();
        walls.AddAttractor(new(1, 0, 0), 2, 2, 1);
        Near(walls.Force(Vector3.Zero).X, 1);
        Near(walls.Force(new(-2, 0, 0)).X, 0);
        var sim = new CascadeEmitter(Plan(Model(1, Module("particlemoduleworldattractor", ("attractorinfluence", Scalar(2))))), 1);
        sim.Advance(1, int.MaxValue, Anchor, 0, walls: walls);
        var data = new float[CascadeEmitter.Stride];
        Near(sim.Write(data, 1).X, 2 / 3600f);
        var mover = new CascadeEmitter(Plan(Model(1, Module("efparticlemodulelocationpath"))), 1);
        mover.Advance(2, int.MaxValue, Anchor, 0, poses: [Anchor, Anchor, Anchor * Matrix4x4.CreateTranslation(1, 0, 0)]);
        Near(mover.Write(data, 1).X, 1);
        var template = Model(0);
        var early = template with { Modules = [
            Module("particlemodulerequired", ("emitterduration", 1f), ("emitterdelay", -.5f), ("emitterloops", 1)),
            Module("particlemodulespawn", ("rate", Scalar(0)), ("burstlist", new[] {
                new Dictionary<string, object> { ["time"] = .4f, ["count"] = 1 } })), template.Modules[2]] };
        var advance = new CascadeEmitter(Plan(early), 1);
        advance.Advance(1, int.MaxValue, Anchor, 0);
        Assert(advance.Count == 1, "negative delay must cross the burst threshold at start");
        advance.Advance(64, int.MaxValue, Anchor, 0);
        advance.Advance(1, int.MaxValue, Anchor, 0);
        Assert(advance.Count == 1, "negative delay must replay identically");
    }

    private static void FanIn()
    {
        var events = new Dictionary<string, object>[] { new() { ["type"] = "epet_spawn", ["customname"] = "spark" } };
        var parents = Enumerable.Range(10, 12).Select(i => Model(1, Module("particlemoduleeventgenerator", ("events", events)),
            Module("particlemodulelocation", ("startlocation", Vector(100, 0, 0)))) with { Name = "p" + i, Index = i }).ToArray();
        var receiver = Model(0, Module("particlemoduleeventreceiverspawn", ("eventname", "spark"), ("spawncount", Scalar(1))));
        var attract = Model(1, Module("particlemoduleattractorparticle", ("emittername", "p10"), ("range", Scalar(200)),
            ("strength", Scalar(1000)), ("baffectbasevelocity", true))) with { Index = 4 };
        var plans = CascadeProgram.CompileSystem(new("many", "test", [.. parents, receiver, attract]));
        var fan = new CascadeEmitter(plans[3], 17);
        fan.Advance(2, int.MaxValue, Anchor, 0);
        Assert(fan.Count == 12, "all twelve generators should contribute exactly one event");
        var sim = new CascadeEmitter(plans[4], 17);
        sim.Advance(10, int.MaxValue, Anchor, 0);
        var data = new float[CascadeEmitter.Stride];
        sim.Write(data, 1);
        Assert(data[0] > 0 && data[0] < 1, "particles did not accelerate toward the source");
        sim.Advance(130, int.MaxValue, Anchor, 0);
        sim.Advance(10, int.MaxValue, Anchor, 0);
        var replay = new float[data.Length];
        sim.Write(replay, 1);
        Assert(data.SequenceEqual(replay), "particle attraction changed after rewind");
    }

    private static void Chains()
    {
        ParticleModuleModel Source(string name) => Module("particlemodulelocationemitter", ("emittername", name));
        var start = Model(1, Module("particlemodulelocation", ("startlocation", Vector(50, 0, 100)))) with { Index = 1, Name = "start" };
        var child = Model(1, Source("start")) with { Index = 2, Name = "child" };
        foreach (var kind in new[] { "epet_collision", "epet_death" })
        {
            var events = new Dictionary<string, object>[] { new() { ["type"] = kind, ["customname"] = "impact" } };
            var impact = Model(1, Source("child"), Module("particlemodulevelocity", ("startvelocity", Vector(0, 0, -200))),
                Module("particlemodulecollision"), Module("particlemoduleeventgenerator", ("events", events)));
            var end = Model(0, Module("particlemoduleeventreceiverspawn", ("eventname", "Impact"),
                ("eventgeneratortype", kind), ("spawncount", Scalar(2)))) with { Index = 4 };
            var plans = CascadeProgram.CompileSystem(new("impact", "test", [end, impact, child, start]));
            var sim = new CascadeEmitter(plans[4], 1);
            var data = new float[CascadeEmitter.Stride * 2];
            foreach (int tick in new[] { 5, 40, 5, 40 })
            {
                sim.Advance(tick, int.MaxValue, Anchor, 0);
                Assert(sim.Count == (tick == 5 ? 0 : 2), "event was dropped or duplicated");
                if (tick == 40) Near(sim.Write(data, 1).X, .5f);
            }
        }
        var loop = Model(1, Source("child")) with { Index = 1, Name = "start" };
        Assert(CascadeProgram.CompileSystem(new("cycle", "test", [child, loop])).Count == 0, "cyclic sources must fall back");
        var feedback = CascadeProgram.CompileSystem(new("cycle", "test", [child, loop]), resolveByEmitterOrder: true,
            allowMissingLocations: true);
        var cyclic = new CascadeEmitter(feedback[2], 1);
        cyclic.Advance(10, int.MaxValue, Anchor, 0);
        cyclic.Advance(1, int.MaxValue, Anchor, 0);
        Assert(cyclic.Count == 1, "feedback must advance once per tick and support rewind");
        var duplicate = start with { Index = 5 };
        Assert(!CascadeProgram.CompileSystem(new("duplicate", "test", [child, start, duplicate])).ContainsKey(2), "ambiguous emitter source");
        var ordered = CascadeProgram.CompileSystem(new("duplicate", "test", [child, duplicate, start]), resolveByEmitterOrder: true);
        Assert(ordered[2].Parent == ordered[start.Index], "preview source uses the last named emitter, not the largest index");
        var sharedName = child with { Name = "START" };
        var repeated = CascadeProgram.CompileSystem(new("repeat", "test", [start, sharedName]), resolveByEmitterOrder: true);
        Assert(repeated[2].Parent == repeated[start.Index], "an emitter cannot be its own parent");
        Assert(!CascadeProgram.CompileSystem(new("self", "test", [sharedName]), resolveByEmitterOrder: true).ContainsKey(2),
            "no substitute for a truly self-referencing emitter");
        Assert(!CascadeProgram.CompileSystem(new("many", "test", [start, duplicate, sharedName]),
            resolveByEmitterOrder: true).ContainsKey(2), "ambiguous self reference");
        Assert(!CascadeProgram.CompileSystem(new("disabled", "test", [child, start, duplicate with { Enabled = false }]),
            resolveByEmitterOrder: true).ContainsKey(2), "disabled final source must not select another emitter");
        var absent = new ParticleEffectModel("absent", "test", [child]);
        Assert(!CascadeProgram.CompileSystem(absent).ContainsKey(2), "strict missing emitter source");
        var detached = CascadeProgram.CompileSystem(absent, allowMissingLocations: true)[2];
        Assert(detached.Source == null && detached.MissingSources.SequenceEqual(["start"]), "absent source is reported");
        var independent = new CascadeEmitter(detached, 1);
        independent.Advance(1, int.MaxValue, Matrix4x4.Identity, 0);
        Assert(independent.Count == 1, "missing source should not suppress independent spawning");
        var linked = child with { Modules = [.. child.Modules, Source("unused")] };
        var partial = CascadeProgram.CompileSystem(new("partial", "test", [linked, start]), allowMissingLocations: true);
        Assert(partial[2].Parent == partial[start.Index] && partial[2].MissingSources.SequenceEqual(["unused"]),
            "absent link must not disrupt valid source");
        Assert(!CascadeProgram.CompileSystem(new("disabled", "test", [child, start with { Enabled = false }]),
            allowMissingLocations: true).ContainsKey(2), "disabled source is not absent");
        var inactive = CascadeProgram.CompileSystem(new("inactive", "test",
            [start with { Enabled = false }, sharedName, child with { Index = 3 }]),
            resolveByEmitterOrder: true, allowMissingLocations: true);
        Assert(inactive[2].Source == null && inactive[2].InactiveSources.SequenceEqual([start.Name]) &&
            inactive[2].MissingSources.Count == 0 && inactive[3].Parent == inactive[2], "inactive source broke a live descendant");
        var descendant = new CascadeEmitter(inactive[3], 1);
        descendant.Advance(1, int.MaxValue, Matrix4x4.Identity, 0);
        Assert(descendant.Count == 1, "independent spawning after an inactive link");
    }

    private static void SharedEvents()
    {
        var events = new Dictionary<string, object>[]
        {
            new() { ["type"] = "epet_spawn", ["customname"] = "other" },
            new() { ["type"] = "epet_spawn", ["customname"] = "center", ["frequency"] = 2 }
        };
        var generator = Module("particlemoduleeventgenerator", ("events", events));
        var left = Model(3, generator, Module("particlemodulelocation", ("startlocation", Vector(-100, 0, 0)))) with { Index = 1 };
        var right = Model(3, generator, Module("particlemodulelocation", ("startlocation", Vector(100, 0, 0)))) with { Index = 2 };
        var receiver = Model(0, Module("particlemoduleeventreceiverspawn", ("eventname", "Center"),
            ("eventgeneratortype", "epet_spawn"), ("spawncount", Scalar(1))));
        var plans = CascadeProgram.CompileSystem(new("shared", "test", [receiver, left, right]));
        var both = receiver with { Modules = [.. receiver.Modules, Module("particlemoduleeventreceiverspawn",
            ("eventname", "other"), ("spawncount", Scalar(2)))] };
        var combined = new CascadeEmitter(CascadeProgram.CompileSystem(new("both", "test", [both, left, right]))[3], 1);
        combined.Advance(2, int.MaxValue, Anchor, 0);
        Assert(combined.Count == 14, "receiver names, counts or frequencies were combined incorrectly");
        var waiting = new CascadeEmitter(CascadeProgram.CompileSystem(new("waiting", "test", [receiver]))[3], 1);
        var wildcard = Model(30, Module("particlemoduleeventgenerator", ("events", new Dictionary<string, object>[]
        {
            new() { ["type"] = "epet_any", ["customname"] = "center", ["lowfreq"] = 2, ["frequency"] = 3 }
        }))) with { Index = 1 };
        var ranged = new CascadeEmitter(CascadeProgram.CompileSystem(new("ranged", "test", [receiver, wildcard]))[3], 2);
        ranged.Advance(2, int.MaxValue, Anchor, 0);
        int hits = ranged.Count;
        Assert(hits is >= 10 and <= 15, "wildcard generation must retain actual event type and frequency bounds");
        ranged.Advance(0, int.MaxValue, Anchor, 0);
        ranged.Advance(2, int.MaxValue, Anchor, 0);
        Assert(ranged.Count == hits, "event frequency changed on replay");
        waiting.Advance(2, int.MaxValue, Anchor, 0);
        Assert(waiting.Count == 0, "receiver without a matching event should remain idle");
        var sim = new CascadeEmitter(plans[3], 1);
        var data = new float[2 * CascadeEmitter.Stride];
        for (int n = 0; n < 2; n++)
        {
            sim.Advance(0, int.MaxValue, Anchor, 0);
            sim.Advance(2, int.MaxValue, Anchor, 0);
            Assert(sim.Count == 2, "shared event was duplicated or lost");
            sim.Write(data, 1);
            Near(data[0], -1);
            Near(data[CascadeEmitter.Stride], 1);
        }
    }

    private static void Sort()
    {
        var model = Model(2, Module("efparticlemodulelocationcirclesurface", ("splitcirclecount", 2), ("startradius", Scalar(100))));
        foreach (var mode in new[] { "psortmode_distancetoview", "psortmode_viewprojdepth" })
        {
            var required = Module("particlemodulerequired", ("sortmode", mode));
            var sim = new CascadeEmitter(Plan(model with { Modules = [required, .. model.Modules.Skip(1)] }), 9);
            sim.Advance(1, int.MaxValue, Anchor, 0);
            var data = new float[2 * CascadeEmitter.Stride];
            foreach (int side in new[] { 1, -1, 1 })
            {
                var view = Matrix4x4.CreateLookAt(new(0, 0, 5 * side), Vector3.Zero, Vector3.UnitY);
                sim.Pack(data, 1, out _, view);
                Near(data[2], -side);
                Near(data[CascadeEmitter.Stride + 2], side);
                Assert(sim.Tick == 1, "camera advanced the simulation");
            }
        }
    }

    private static void DistanceFade()
    {
        var model = Model(1, Module("particlemodulecolor", ("startcolor", Vector(1, 1, 1)), ("startalpha", Scalar(.8f))));
        var required = Module("particlemodulerequired", ("benablenearparticleculling", true),
            ("benablefarparticleculling", true), ("nearculldistance", 100f), ("nearfadedistance", 300f),
            ("farfadedistance", 500f), ("farculldistance", 700f));
        var sim = new CascadeEmitter(Plan(model with { Modules = [required, .. model.Modules.Skip(1)] }), 17);
        sim.Advance(1, int.MaxValue, Anchor, 0);
        var data = new float[CascadeEmitter.Stride];
        foreach (var (metres, expected) in new[] { (1, 0f), (2, .4f), (4, .8f), (6, .4f), (7, 0f), (4, .8f) })
        {
            sim.Pack(data, 1, out _, Matrix4x4.CreateTranslation(0, 0, -metres));
            Near(data[7], expected);
            Assert(sim.Tick == 1 && sim.Count == 1, "camera fade changed the simulation");
        }
    }

    private static void Recipe()
    {
        var colour = Vector(1, 2, 3) with { Kind = "Color" };
        var model = new ParticleEffectModel("spark", "test", [Model(1, Module("particlemodulecoloroverlife", ("coloroverlife", colour)))]);
        var edit = ParticleEffects.ForPreview(model, new(Brightness: .35f));
        var sim = new CascadeEmitter(Plan(edit.Emitters[0]), 1);
        sim.Advance(2, int.MaxValue, Anchor, 0);
        var data = new float[CascadeEmitter.Stride];
        sim.Write(data, 1);
        Near(data[4], .35f);
        Near(data[5], .70f);
        Near(data[6], 1.05f);
        Near(colour.Values[2], 1);
    }

    private static void Movie()
    {
        var atlas = Model(1, Module("particlemodulesubuvdirect", ("subuvposition", Vector(1, 1, 0)),
            ("subuvsize", Vector(2, 1, 0)))) with { Mesh = "atlas" };
        var direct = new CascadeEmitter(Plan(atlas), 1);
        direct.Advance(1, int.MaxValue, Anchor, 0);
        var packed = new float[CascadeEmitter.Stride];
        var sizes = new Vector2[1];
        direct.Pack(packed, 4, out _, uvSizes: sizes);
        Assert(packed[3] == 1 && packed[19] == 1 && sizes[0] == new Vector2(2, 1), "direct UV placement and size");
        var movie = Module("particlemodulesubuvmovie", ("startingframe", 3), ("framerate", Scalar(3)));
        var spin = Module("particlemodulerotationrate", ("startrotationrate", Scalar(.5f)));
        var scale = Module("particlemodulerotationratemultiplylife", ("lifemultiplier", Scalar(.5f)));
        var sim = new CascadeEmitter(Plan(Model(1, movie, spin, scale)), 5);
        var data = new float[CascadeEmitter.Stride];
        sim.Advance(30, int.MaxValue, Anchor, 0);
        sim.Write(data, 4);
        Near(Math.Abs(data[3]), MathF.PI / 4);
        Near(data[14], 3.5f);
        Near(data[19], 0);
        sim.Advance(60, int.MaxValue, Anchor, 0);
        sim.Write(data, 4);
        Near(data[14], 1);
        Near(data[19], 2);
    }

    private static void Terrain()
    {
        var model = Model(1, Module("efparticlemodulelocationonground", ("foffsetheight", 10f)));
        var sim = new CascadeEmitter(CascadeProgram.Compile(model)!, 5);
        var data = new float[CascadeEmitter.Stride];
        sim.Advance(1, 1, Anchor, -1, [10, 20, 30, 40]);
        Near(sim.Write(data, 1).Y, .35f);
        sim.Advance(1, 1, Anchor, -1);
        Near(sim.Write(data, 1).Y, -.9f);
        foreach (var type in new[] { "particlemoduleeventgenerator", "particlemodulelocationemitter", "efparticlemoduleunknown" })
            Assert(CascadeProgram.Compile(Model(1, Module(type))) == null, $"accepted {type}");
    }
}
