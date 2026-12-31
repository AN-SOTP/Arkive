using System.Numerics;

namespace Arkive.Core.Particles;

public sealed class CascadeProgram
{
    private const int MaxBeams = 256, MaxBeamSteps = 128;
    public const int MaxBeamPoints = MaxBeams * (MaxBeamSteps + 1);

    internal enum Op
    {
        Lifetime, Location, Velocity, Sphere, Cylinder, Circle, Acceleration, VelocityLife,
        Size, SizeLife, Color, ColorLife, ColorScale, Rotation, RotationRate, MeshRotation,
        MeshRotationRate, Dynamic, Camera, Ground, SubImage, Orbit, Vortex, Direct, SpinCylinder,
        KillHeight, KillLength, Collision, SizeTime, Source, SpinLife, MeshSpinLife, Movie, FieldScale,
        SizeScale, SizeVelocity, MeshRateLife, RotationLife, Cone, InheritVelocity, AccelerationLife, Attractor, KillBox,
        ParticleAttractor, MeshLocation, WorldAttractor, Path
    }

    internal sealed record Instruction(Op Code, CascadeDistribution A, CascadeDistribution B = default,
        CascadeDistribution C = default, CascadeDistribution D = default)
    {
        public int? Seed;
        public IReadOnlyList<int>? Seeds;
        public bool Repeat = true;
        public int Index;
        public int Mask;
        public int Axis;
        public float Value;
        public float Bounds;
        public float Skip;
        public Vector3 Direction, Origin;
        public CascadeDistribution Start, Sweep;
        public ParticleSurface? Surface;
        public string? SourceName;
    }

    internal readonly record struct Burst(float Time, int Count, int Low);
    internal Instruction[] Spawn = [], Update = [];
    internal Instruction[] Orbits = [];
    internal Burst[] Bursts = [];
    internal CascadeDistribution Rate, RateScale;
    internal float Duration, DurationLow, Delay, DelayLow;
    internal bool Recalculate;
    internal int Loops, DrawLimit;
    internal int RandomChanges;
    internal float? RandomInterval;
    internal bool FirstDelay, KillCompleted, KillDeactivated, Flip, Square, Newest, LinearFrames, Mesh, SubImage;
    internal bool VelocityMesh;
    internal CascadeMeshAlignment MeshAlignment;
    internal CascadeDistribution UvPosition, UvSize;
    public bool DirectUV => UvPosition.Present;
    public bool ScaleUV { get; private set; }
    public bool MeshAtlas => Mesh && (SubImage || LinearFrames || RandomInterval.HasValue);
    internal bool SortByDepth, SortByDistance;
    internal int? MovieStart;
    internal enum TrailAxis { Camera, Source, World }
    internal sealed record RibbonSettings(float Tiling, float Step, float Tangent, int Cap, int Max, bool Head, int Trails,
        bool Initial, TrailAxis Axis, bool ScaleTessellation);
    internal bool ParticleTrails;
    internal Vector3[] TrailOffsets = [];
    internal sealed record FieldSettings(ParticleVectorField Grid, Vector3 Offset, Vector3 Rotation, Vector3 Scale,
        float Intensity, float Tightness);
    internal FieldSettings? Field;
    internal Vector3 FieldSpin, FieldMin, FieldMax;
    internal Vector3? DecalSize;
    // Signed projector distances and the fade widths at each end, in metres.
    public Vector4? DecalDepth { get; private set; }
    internal readonly record struct DistanceFade(float NearCull, float NearFade, float FarFade, float FarCull)
    {
        public float At(float metres)
        {
            float near = metres >= NearFade ? 1 : metres <= NearCull ? 0 : (metres - NearCull) / (NearFade - NearCull);
            float far = metres <= FarFade ? 1 : metres >= FarCull ? 0 : (FarCull - metres) / (FarCull - FarFade);
            return near * far;
        }
    }
    internal DistanceFade? Fade;
    internal sealed record UnitSettings(CascadeDistribution Rate, float Unit, float Threshold, float Limit, int Ignore, bool StopRate, bool RateOn, bool BurstOn);
    internal RibbonSettings? Trail;
    internal ParticleTrailSample[]? Track;
    internal UnitSettings? PerUnit;
    internal sealed record BeamSettings(int Count, float Speed, float Tiling, int Tiles, bool Always, bool ByDistance,
        CascadeDistribution Distance, int Steps, bool Partial, CascadeDistribution Taper, CascadeDistribution Scale);
    internal sealed record Endpoint(CascadeDistribution Position, bool Absolute, bool Locked,
        CascadeDistribution Tangent, CascadeDistribution Strength, bool LockTangent);
    internal BeamSettings? Beam;
    internal Endpoint? BeamStart, BeamEnd;
    public bool Ribbon => Trail != null || Beam != null;
    public int Sheets { get; private set; } = 1;
    public bool Light { get; private set; }
    internal float LightRadius { get; private set; } = 1;
    public string? Source { get; private set; }
    internal bool AttractionSource;
    internal bool CanSpawnWithoutSource;
    public IReadOnlyList<string> MissingSources { get; private set; } = [];
    public IReadOnlyList<string> InactiveSources { get; private set; } = [];
    public bool WaitingForTrack { get; private set; }
    public ParticleActorSource? ActorSource { get; private set; }
    public bool NeedsActor => ActorSource != null || _actorParent;
    private bool _actorParent;
    internal sealed record EventRule(string Name, string Type, int Frequency, int Low, int PerParticle, bool FirstHit, bool LastHit);
    internal EventRule[] Events = [];
    public string? Sends => Events.FirstOrDefault()?.Name;
    internal sealed record Receiver(string Name, string Type, CascadeDistribution Count, CascadeDistribution Velocity,
        bool ParticleTime, bool Inherit, bool AtOrigin, bool Kill = false, bool Stop = false)
    {
        public bool Accepts(string name, string type) =>
            string.Equals(name, Name, StringComparison.OrdinalIgnoreCase) && (Type == "epet_any" || Type == type);
    }
    internal Receiver[] Receivers = [];
    public string? Receives => Receivers.FirstOrDefault()?.Name;
    internal CascadeProgram[] Parents = [];
    public CascadeProgram? Parent => Parents.FirstOrDefault();
    private bool Accepts(string name, string type) => Receivers.Any(r => type == "epet_any"
        ? string.Equals(name, r.Name, StringComparison.OrdinalIgnoreCase) : r.Accepts(name, type));
    public bool Local { get; private set; }
    public bool Movable { get; private set; }
    public IReadOnlyList<string> Parameters { get; private set; } = [];
    public float Tail { get; private set; }
    public bool Persistent => Tail == 0 && !KillCompleted;
    public bool Looping => Loops == 0;
    public int Index { get; private set; }
    private CascadeProgram() { }

    private static int Integer(IReadOnlyDictionary<string, object> values, string key, int fallback = 0) =>
        values.GetValueOrDefault(key) is int number ? number : fallback;

    private static float Number(IReadOnlyDictionary<string, object> values, string key, float fallback = 0) =>
        values.GetValueOrDefault(key) switch { float f => f, int i => i, _ => fallback };

    private static ParticleTableModel? ParameterTable(ParticleParameterModel p, float[]? input)
    {
        var n = p.Dimensions;
        if (n is not (1 or 3) || p.Constant.Length < n || p.Modes.Length < n ||
            p.MinInput.Length < n || p.MaxInput.Length < n || p.MinOutput.Length < n || p.MaxOutput.Length < n) return null;
        var values = new float[n + 2];
        for (int d = 0; d < n; d++)
        {
            float x = input is { Length: 1 or 3 } ? input[input.Length == 1 ? 0 : d] : p.Constant[d];
            if (!float.IsFinite(x)) return null;
            if (p.Modes[d] != "dpm_direct")
            {
                if (p.Modes[d] == "dpm_abs") x = Math.Abs(x);
                float span = p.MaxInput[d] - p.MinInput[d];
                float t = span == 0 ? (x >= p.MaxInput[d] ? 1 : 0) : Math.Clamp((x - p.MinInput[d]) / span, 0, 1);
                x = p.MinOutput[d] + (p.MaxOutput[d] - p.MinOutput[d]) * t;
            }
            if (!float.IsFinite(x)) return null;
            values[d + 2] = x;
        }
        if (p.Multiply)
        {
            if (p.Base is not { } source || source.Dimensions != n || source.ChunkSize != n && source.ChunkSize != n * 2 ||
                source.Values.Length < 2 + source.ChunkSize || (source.Values.Length - 2) % source.ChunkSize != 0) return null;
            var scaled = new float[source.Values.Length];
            for (int i = 2; i < scaled.Length; i++)
                scaled[i] = source.Values[i] * values[2 + (i - 2) % n];
            if (!scaled.All(float.IsFinite)) return null;
            scaled[0] = scaled.Skip(2).Min();
            scaled[1] = scaled.Skip(2).Max();
            ParticleCurveKey[]? keys = null;
            if (source.Curve is { Length: > 0 } curve)
            {
                if (source.ChunkSize != n || curve.Length != (scaled.Length - 2) / n) return null;
                float[] Scale(float[] v) => n == 1 ? [v[0] * values[2]] : [v[0] * values[2], v[1] * values[3], v[2] * values[4]];
                keys = new ParticleCurveKey[curve.Length];
                for (int i = 0; i < curve.Length; i++)
                {
                    var key = curve[i];
                    if (key.Arrive.Length != n || key.Leave.Length != n) return null;
                    keys[i] = key with { Arrive = Scale(key.Arrive), Leave = Scale(key.Leave) };
                    if (!keys[i].Arrive.All(float.IsFinite) || !keys[i].Leave.All(float.IsFinite)) return null;
                }
            }
            return source with { Values = scaled, Curve = keys };
        }
        values[0] = values[1] = values[2];
        return new(values, n, n, 0, 0, p.Kind);
    }

    public static IReadOnlyDictionary<int, CascadeProgram> CompileSystem(ParticleEffectModel system,
        IReadOnlyDictionary<string, float[]>? parameters = null, IReadOnlyDictionary<string, ParticleVectorField>? fields = null,
        bool resolveByEmitterOrder = false, bool allowMissingLocations = false, bool waitForTrail = false)
    {
        var names = allowMissingLocations ? system.Emitters.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var candidates = system.Emitters.Where(e => e.Enabled)
            .Select(e => (Model: e, Plan: CompileEmitter(e, parameters, fields, names, waitForTrail))).ToArray();
        var result = new Dictionary<int, CascadeProgram>();
        foreach (var (model, plan) in candidates)
        {
            if (plan == null) continue;
            if (plan.Source != null || plan.Receives != null)
            {
                var source = resolveByEmitterOrder && plan.Source != null
                    ? system.Emitters.LastOrDefault(e => e.Name.Equals(plan.Source, StringComparison.OrdinalIgnoreCase))
                    : null;
                if (source == model)
                {
                    var others = system.Emitters.Where(e => e.Index != model.Index &&
                        e.Name.Equals(plan.Source, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (others.Length != 1 && !allowMissingLocations) continue;
                    source = allowMissingLocations ? system.Emitters.LastOrDefault(e => e.Index != model.Index &&
                        e.Name.Equals(plan.Source, StringComparison.OrdinalIgnoreCase)) : others[0];
                }
                if (source == null && plan.Source != null && allowMissingLocations && resolveByEmitterOrder)
                {
                    plan.MissingSources = [.. plan.MissingSources, plan.Source];
                    plan.Source = null;
                    plan.Spawn = Array.FindAll(plan.Spawn, op => op.Code != Op.Source);
                    plan.Update = Array.FindAll(plan.Update, op => op.Code != Op.ParticleAttractor);
                }
                if (source is { Enabled: false } && allowMissingLocations)
                {
                    plan.InactiveSources = [source.Name];
                    plan.Source = null;
                    plan.Spawn = Array.FindAll(plan.Spawn, op => op.Code != Op.Source);
                    plan.Update = Array.FindAll(plan.Update, op => op.Code != Op.ParticleAttractor);
                }
                bool Primary(ParticleEmitterModel candidate) => plan.Source != null && (resolveByEmitterOrder
                    ? candidate == source : candidate.Name.Equals(plan.Source, StringComparison.OrdinalIgnoreCase));
                var additional = plan.Spawn.Concat(plan.Update).Where(op => op.SourceName != null &&
                    !string.Equals(op.SourceName, plan.Source, StringComparison.OrdinalIgnoreCase)).ToArray();
                var extra = additional.Select(op => system.Emitters.LastOrDefault(e => e.Index != model.Index &&
                    e.Name.Equals(op.SourceName, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (extra.Any(e => e is not { Enabled: true })) continue;
                bool IsSource(ParticleEmitterModel candidate) => Primary(candidate) || Array.IndexOf(extra, candidate) >= 0;
                var matches = candidates.Where(item => IsSource(item.Model) || plan.Receivers.Length > 0 &&
                    item.Model.Modules.Any(m => m.Class == "particlemoduleeventgenerator" && m.Values.GetValueOrDefault("benabled") is not false &&
                        m.Values.GetValueOrDefault("events") is IEnumerable<IReadOnlyDictionary<string, object>> events &&
                        events.Any(ev => ev.GetValueOrDefault("customname") is string name &&
                            ev.GetValueOrDefault("type") is string type && plan.Accepts(name, type)))).Take(65).ToArray();
                if (matches.Length > 64 || plan.Source != null && matches.Count(m => Primary(m.Model)) != 1 ||
                    matches.Any(m => m.Plan == null || !IsSource(m.Model) && !m.Plan.Events.Any(e => plan.Accepts(e.Name, e.Type)))) continue;
                plan.Parents = matches.OrderByDescending(m => Primary(m.Model)).Select(m => m.Plan!).ToArray();
                for (int i = 0; i < additional.Length; i++)
                    additional[i].Index = Array.FindIndex(plan.Parents, p => p.Index == extra[i]!.Index);
            }
            result[model.Index] = plan;
        }
        foreach (var (index, plan) in result)
        {
            if (plan.Parents.Length == 0) continue;
            var pending = new Queue<CascadeProgram>(plan.Parents);
            var visited = new HashSet<CascadeProgram>();
            while (pending.TryDequeue(out var source))
            {
                if (!visited.Add(source)) continue;
                if (visited.Count > 64 || result.GetValueOrDefault(source.Index) != source ||
                    source == plan && !(resolveByEmitterOrder && allowMissingLocations))
                {
                    result.Remove(index);
                    break;
                }
                if (source == plan) plan.CanSpawnWithoutSource = true;
                if (source.ActorSource != null) plan._actorParent = true;
                if (source.Parameters.Count > 0) plan.Parameters = plan.Parameters.Union(source.Parameters).ToArray();
                foreach (var parent in source.Parents) pending.Enqueue(parent);
            }
        }
        return result;
    }

    public static CascadeProgram? Compile(ParticleEmitterModel emitter, IReadOnlyDictionary<string, float[]>? inputs = null,
        IReadOnlyDictionary<string, ParticleVectorField>? fields = null) => CompileEmitter(emitter, inputs, fields, null);

    private static CascadeProgram? CompileEmitter(ParticleEmitterModel emitter, IReadOnlyDictionary<string, float[]>? inputs,
        IReadOnlyDictionary<string, ParticleVectorField>? fields, HashSet<string>? names, bool waitForTrail = false)
    {
        if (!emitter.Enabled || emitter.Modules.Count > 128) return null;
        var plan = new CascadeProgram { Index = emitter.Index, Mesh = emitter.Mesh != null };
        var spawn = new List<Instruction>();
        var update = new List<Instruction>();
        HashSet<string>? defaults = null;
        ParticleTableModel? Resolve(object? value)
        {
            if (value is not ParticleParameterModel p) return value as ParticleTableModel;
            var parameter = p.Name.ToLowerInvariant();
            var input = inputs?.GetValueOrDefault(parameter);
            if (input == null && parameter.Length > 0) (defaults ??= []).Add(parameter);
            return ParameterTable(p, input);
        }
        bool required = false, spawning = false, typeSpecific = false;
        IReadOnlyDictionary<string, object>? mesh = null;
        foreach (var module in emitter.Modules)
        {
            var v = module.Values;
            if (v.GetValueOrDefault("benabled") is false && module.Class != "particlemodulerequired")
            {
                if (module.Class == "particlemodulespawn")
                {
                    if (spawning) return null;
                    spawning = true;
                }
                continue;
            }
            Dictionary<string, object>? resolved = null;
            foreach (var (key, value) in v)
            {
                if (value is not ParticleParameterModel) continue;
                if (Resolve(value) is not { } table) return null;
                (resolved ??= new(v))[key] = table;
            }
            if (resolved != null) v = resolved;
            var name = module.Class;
            if (name.EndsWith("_seeded", StringComparison.Ordinal)) name = name[..^7];
            bool On(string key, bool fallback = false) => v.GetValueOrDefault(key) as bool? ?? fallback;
            string? Text(string key) => v.GetValueOrDefault(key) as string;
            Vector3 Vector(string key, float fallback = 0) => v.GetValueOrDefault(key) is float[] { Length: 3 } xyz
                ? new(xyz) : new(fallback);
            CascadeDistribution Read(string key, float fallback = 0) => new(v.GetValueOrDefault(key) as ParticleTableModel, fallback);
            int? seed = null;
            IReadOnlyList<int>? choices = null;
            bool repeat = true;
            if (v.GetValueOrDefault("randomseedinfo") is IReadOnlyDictionary<string, object> info)
            {
                if (info.GetValueOrDefault("bgetseedfrominstance") is true && info.GetValueOrDefault("parametername") is string seedName)
                {
                    var key = seedName.ToLowerInvariant();
                    if (inputs?.GetValueOrDefault(key) is { Length: 1 } number)
                    {
                        if (!float.IsFinite(number[0]) || number[0] < int.MinValue || number[0] >= 2147483648f) return null;
                        int input = (int)number[0];
                        if (info.GetValueOrDefault("binstanceseedisindex") is true)
                        {
                            if (info.GetValueOrDefault("randomseeds") is not IReadOnlyList<int> list || (uint)input >= list.Count) return null;
                            input = list[input];
                        }
                        seed = input;
                    }
                    else (defaults ??= []).Add(key);
                }
                if (!seed.HasValue && info.GetValueOrDefault("randomseeds") is IReadOnlyList<int> { Count: > 0 } seeds)
                {
                    if (seeds.Count > 1 && info.GetValueOrDefault("brandomlyselectseedarray") is true) choices = seeds;
                    seed = seeds[0];
                }
                repeat = info.GetValueOrDefault("bresetseedonemitterlooping") is not false;
            }
            void Add(Instruction instruction, bool atSpawn = true, bool atUpdate = false)
            {
                instruction.Seed = seed;
                instruction.Seeds = choices;
                instruction.Repeat = repeat;
                if (atSpawn && On("bspawnmodule", true)) spawn.Add(instruction);
                if (atUpdate && On("bupdatemodule", true)) update.Add(instruction);
            }

            switch (name)
            {
                case "particlemodulerequired":
                    if (required) return null;
                    if (Text("interpolationmethod") is "psuvim_random" or "psuvim_random_blend")
                    {
                        plan.RandomChanges = Integer(v, "randomimagechanges");
                        if (plan.RandomChanges is < 0 or > 7200) return null;
                        float interval = Number(v, "randomimagetime", 1f / (plan.RandomChanges + 1));
                        if (!float.IsFinite(interval) || interval is < 0 or > 1) return null;
                        plan.RandomInterval = interval;
                    }
                    required = true;
                    plan.ScaleUV = On("bscaleuv");
                    plan.Local = On("buselocalspace");
                    plan.Duration = Math.Max(.05f, Number(v, "emitterduration", 1));
                    plan.Delay = Number(v, "emitterdelay");
                    plan.DurationLow = On("bemitterdurationuserange") ? Math.Max(.05f, Number(v, "emitterdurationlow")) : plan.Duration;
                    plan.DelayLow = On("bemitterdelayuserange") || On("bdelayuserange") ? Number(v, "emitterdelaylow") : plan.Delay;
                    plan.Recalculate = On("bdurationrecalceachloop");
                    plan.Loops = Integer(v, "emitterloops");
                    plan.FirstDelay = On("bdelayfirstlooponly");
                    plan.KillCompleted = On("bkilloncompleted");
                    plan.KillDeactivated = On("bkillondeactivate");
                    plan.Flip = On("ballowimageflipping");
                    plan.Square = Text("screenalignment") is null or "psa_square" or "psa_typespecific";
                    plan.VelocityMesh = plan.Mesh && Text("screenalignment") == "psa_velocity";
                    typeSpecific = Text("screenalignment") == "psa_typespecific";
                    plan.Newest = Text("sortmode") == "psortmode_age_newestfirst";
                    plan.SortByDepth = Text("sortmode") == "psortmode_viewprojdepth";
                    plan.SortByDistance = Text("sortmode") == "psortmode_distancetoview";
                    bool near = On("benablenearparticleculling"), far = On("benablefarparticleculling");
                    if (near || far)
                        plan.Fade = new(near ? Number(v, "nearculldistance", 10) * .01f : 0,
                            near ? Number(v, "nearfadedistance", 150) * .01f : 0,
                            far ? Number(v, "farfadedistance", 2000) * .01f : float.MaxValue,
                            far ? Number(v, "farculldistance", 2100) * .01f : float.MaxValue);
                    plan.LinearFrames = Text("interpolationmethod") is "psuvim_linear" or "psuvim_linear_blend";
                    plan.DrawLimit = On("busemaxdrawcount", true) ? Integer(v, "maxdrawcount", 500) : -1;
                    break;
                case "particlemodulespawn":
                    if (spawning) return null;
                    spawning = true;
                    plan.Rate = Read("rate", 20);
                    plan.RateScale = Read("ratescale", 1);
                    if (v.GetValueOrDefault("burstlist") is IEnumerable<IReadOnlyDictionary<string, object>> bursts)
                        plan.Bursts = bursts.Select(b => new Burst(Number(b, "time"), Integer(b, "count"), Integer(b, "countlow", -1)))
                            .OrderBy(b => b.Time).ToArray();
                    break;
                case "particlemodulelifetime":
                    var life = Read("lifetime");
                    if (!life.Present || life.UpperBound < 0) return null;
                    plan.Tail = Math.Max(plan.Tail, life.UpperBound);
                    Add(new(Op.Lifetime, life));
                    break;
                case "particlemodulelocation":
                case "particlemodulelocationworldoffset":
                    if (Number(v, "distributeovernpoints") > 1) return null;
                    Add(new(Op.Location, Read("startlocation")) { Mask = name == "particlemodulelocationworldoffset" ? 1 : 0 });
                    break;
                case "particlemodulevelocity":
                    Add(new(Op.Velocity, Read("startvelocity"), Read("startvelocityradial"))
                        { Mask = (On("binworldspace") ? 1 : 0) | (On("bapplyownerscale") ? 2 : 0) });
                    break;
                case "efparticlemodulelocationskelvertsurface":
                case "efparticlemodulelocationstaticvertsurface":
                case "particlemodulelocationbonesocket":
                    if (plan.ActorSource != null) return null;
                    plan.ActorSource = new(name.Contains("staticvert", StringComparison.Ordinal),
                        Text("sourcetype") == "vertsurfacesource_surface", name == "particlemodulelocationbonesocket",
                        v.GetValueOrDefault("validassociatedbones") as IReadOnlyList<string> ?? [], On("borientmeshemitters"));
                    break;
                case "efparticlemodulelocationprimitivemesh":
                case "particlemodulelocationprimitivesphere":
                case "efparticlemodulelocationprimitivesphere":
                case "particlemodulelocationprimitivecylinder":
                    var sphere = name.EndsWith("sphere", StringComparison.Ordinal);
                    var primitive = name.EndsWith("mesh", StringComparison.Ordinal) ? Op.MeshLocation : sphere ? Op.Sphere : Op.Cylinder;
                    if (primitive == Op.MeshLocation && module.Surface == null) return null;
                    Add(new(primitive, Read("startradius", 50), Read("startheight"),
                        Read("velocityscale", 1), Read("startlocation"))
                    {
                        Surface = module.Surface,
                        Axis = Text("heightaxis") switch { "pmlpc_heightaxis_x" => 0, "pmlpc_heightaxis_y" => 1, _ => 2 },
                        Mask = (On("velocity") ? 1 : 0) | (On("surfaceonly") ? 2 : 0) | (On("radialvelocity", true) ? 4 : 0) |
                            (On("positive_x", true) ? 8 : 0) | (On("negative_x", true) ? 16 : 0) |
                            (On("positive_y", true) ? 32 : 0) | (On("negative_y", true) ? 64 : 0) |
                            (On("positive_z", true) ? 128 : 0) | (On("negative_z", true) ? 256 : 0)
                    });
                    break;
                case "efparticlemodulelocationcirclesurface":
                    Add(new(Op.Circle, Read("startradius", 1), Read("startrot"), Read("velocityscale", 1), Read("startlocation"))
                    {
                        Index = Integer(v, "splitcirclecount", 6),
                        Axis = Text("surfaceaxis") switch { "pmlcs_circle_axis_yz" => 0, "pmlcs_circle_axis_zx" => 1, _ => 2 },
                        Mask = (On("velocity") ? 1 : 0) | (On("bhalfmode") ? 2 : 0) | (On("bnegativeaxis") ? 4 : 0)
                    });
                    break;
                case "efparticlemodulelocationprimitivecylinderspin":
                    Add(new(Op.SpinCylinder, Read("startradius", 50), Read("startheight"), Read("velocityscale", 1), Read("startlocation"))
                    {
                        Axis = Text("spinaxis") switch { "pmlpcs_axis_x" => 0, "pmlpcs_axis_y" => 1, _ => 2 },
                        Start = Read("startcylinderrot"), Sweep = Read("spinangle"),
                        Mask = (On("velocity") ? 1 : 0) | (On("surfaceonly") ? 2 : 0) | (On("radialvelocity", true) ? 4 : 0)
                            | (On("badjustforworldspace") ? 8 : 0)
                    });
                    break;
                case "particlemoduleorbit":
                    var chain = Text("chainmode") switch
                    {
                        "eochainmode_add" => 0, "eochainmode_scale" => 1, null or "eochainmode_link" => 2, _ => -1
                    };
                    if (chain < 0 || plan.Orbits.Length == 16) return null;
                    int Options(string property)
                    {
                        var options = v.GetValueOrDefault(property) as IReadOnlyDictionary<string, object>;
                        return (On("bspawnmodule", true) && options?.GetValueOrDefault("bprocessduringspawn") is not false ? 1 : 0) |
                            (On("bupdatemodule", true) && options?.GetValueOrDefault("bprocessduringupdate") is true ? 2 : 0) |
                            (options?.GetValueOrDefault("buseemittertime") is true ? 4 : 0);
                    }
                    var orbit = new Instruction(Op.Orbit, Read("offsetamount"), Read("rotationamount"), Read("rotationrateamount"))
                    {
                        Mask = Options("offsetoptions") | Options("rotationoptions") << 3 | Options("rotationrateoptions") << 6,
                        Axis = chain, Index = plan.Orbits.Length
                    };
                    plan.Orbits = [.. plan.Orbits, orbit];
                    spawn.Add(orbit);
                    break;
                case "efparticlemodulevortex":
                    Add(new(Op.Vortex, Read("poweracceleration"))
                    {
                        Value = Number(v, "power", 100),
                        Origin = new(Number(v, "posx"), Number(v, "posz"), Number(v, "posy")),
                        Direction = new(Number(v, "dirx"), Number(v, "dirz", 1), Number(v, "diry"))
                    }, true, true);
                    break;
                case "particlemodulelocationdirect":
                    Add(new(Op.Direct, Read("location"), Read("locationoffset"), Read("scalefactor", 1)), true, true);
                    break;
                case "particlemodulekillheight":
                    Add(new(Op.KillHeight, Read("height")) { Mask = (On("bfloor") ? 1 : 0) | (On("babsolute") ? 2 : 0) }, false, true);
                    break;
                case "particlemodulekillbox":
                    Add(new(Op.KillBox, Read("lowerleftcorner"), Read("upperrightcorner"))
                        { Mask = (On("babsolute") ? 1 : 0) | (On("bkillinside") ? 2 : 0) |
                            (On("baxisalignedandfixedsize", true) ? 4 : 0) }, false, true);
                    break;
                case "particlemoduleattractorparticle":
                    if (plan.ParticleTrails || Text("emittername") is not { Length: > 0 } target ||
                        plan.Source != null && (names == null || spawn.Any(op => op.Code == Op.Source && op.Mask == 2))) return null;
                    if (names != null && !names.Contains(target))
                    {
                        plan.MissingSources = [.. plan.MissingSources, target];
                        break;
                    }
                    plan.AttractionSource = plan.Source == null;
                    plan.Source ??= target;
                    Add(new(Op.ParticleAttractor, default, Read("range"), Read("strength"))
                        { SourceName = target, Mask = (On("bstrengthbydistance", true) ? 1 : 0) | (On("baffectbasevelocity") ? 2 : 0) |
                            (On("brenewsource") ? 16 : 0) | (On("binheritsourcevel") ? 32 : 0) |
                            (Text("selectionmethod") == "eapsm_sequential" ? 64 : 0) }, false, true);
                    break;
                case "particlemoduleworldattractor":
                    Add(new(Op.WorldAttractor, Read("attractorinfluence", 1))
                        { Mask = On("bparticleliferelative") ? 0 : 1 }, false, true);
                    break;
                case "efparticlemodulelocationpath":
                    Add(new(Op.Path, default), false, true);
                    break;
                case "particlemoduleattractorpoint":
                    Add(new(Op.Attractor, Read("position"), Read("range"), Read("strength"))
                        { Mask = (On("strengthbydistance", true) ? 1 : 0) | (On("baffectbasevelocity") ? 2 : 0) |
                            (On("boverridevelocity") ? 4 : 0) | (On("buseworldspaceposition") ? 8 : 0) }, false, true);
                    break;
                case "efparticlemodulekilllength":
                    Add(new(Op.KillLength, Read("length")) { Mask = On("bapplypsysscale") ? 1 : 0 }, true, true);
                    break;
                case "particlemodulecollisionactor":
                    if (On("bcheckpawncollisions") || v.GetValueOrDefault("actorstocollidewith") is IReadOnlyList<string> { Count: > 0 })
                        return null;
                    break;
                case "particlemodulecollision":
                    if (!On("bcollidewithworld", true)) return null;
                    int mode = Text("collisioncompletionoption") switch
                    {
                        null or "epcc_kill" => 0, "epcc_freeze" or "epcc_freezemovement" => 3,
                        "epcc_freezetranslation" => 1, "epcc_freezerotation" => 2, "epcc_haltcollisions" => 4, _ => -1
                    };
                    if (mode < 0) return null;
                    Add(new(Op.Collision, Read("maxcollisions", 1), Read("dampingfactor", .5f),
                        Read("dampingfactorrotation", 1), Read("delayamount"))
                    {
                        Mask = mode,
                        Value = On("bonlyverticalnormalsdecrementcount") ? 1 - Math.Clamp(Number(v, "verticalfudgefactor", .1f), 0, 1) : -1
                    }, true, true);
                    break;
                case "particlemodulesizescalebytime":
                    Add(new(Op.SizeTime, Read("sizescalebytime", 1)) { Mask = (On("benablex", true) ? 1 : 0) |
                        (On("benabley", true) ? 2 : 0) | (On("benablez", true) ? 4 : 0) }, false, true);
                    break;
                case "particlemoduleacceleration":
                case "efparticlemoduleacceleration":
                    Add(new(Op.Acceleration, Read(name[0] == 'e' ? "acceldata" : "acceleration"))
                        { Mask = (On("balwaysinworldspace") ? 1 : 0) | (On("bapplyownerscale") ? 2 : 0) });
                    break;
                case "particlemoduleaccelerationoverlifetime":
                    Add(new(Op.AccelerationLife, Read("acceloverlife")) { Mask = On("balwaysinworldspace") ? 1 : 0 }, false, true);
                    break;
                case "particlemodulevelocityinheritparent":
                    Add(new(Op.InheritVelocity, Read("scale", 1)) { Mask = On("binworldspace") ? 1 : 0 });
                    break;
                case "particlemodulevelocitycone":
                    var direction = v.ContainsKey("direction") ? Vector("direction") : Vector3.UnitZ;
                    if (!(direction.LengthSquared() > 1e-10f) || !float.IsFinite(direction.LengthSquared())) return null;
                    Add(new(Op.Cone, Read("angle"), Read("velocity")) { Direction = Vector3.Normalize(direction),
                        Mask = (On("binworldspace") ? 1 : 0) | (On("bapplyownerscale") ? 2 : 0) });
                    break;
                case "particlemodulevelocityoverlifetime":
                case "efparticlemodulevelocityoverlifetime":
                    Add(new(Op.VelocityLife, Read("veloverlife", 1))
                        { Mask = (On("binworldspace") ? 1 : 0) | (On("absolute") ? 2 : 0) }, false, true);
                    break;
                case "particlemodulesize":
                    Add(new(Op.Size, Read("startsize", 1)));
                    break;
                case "particlemodulesizemultiplylife":
                case "particlemodulesizemultiplyvelocity":
                    bool bySpeed = name == "particlemodulesizemultiplyvelocity";
                    Add(new(bySpeed ? Op.SizeVelocity : Op.SizeLife, Read(bySpeed ? "velocitymultiplier" : "lifemultiplier", 1))
                        { Origin = Vector("capminsize"), Direction = Vector("capmaxsize"), Mask = (On("multiplyx", true) ? 1 : 0) |
                        (On("multiplyy", true) ? 2 : 0) | (On("multiplyz", true) ? 4 : 0) }, false, true);
                    break;
                case "particlemodulesizescale":
                    Add(new(Op.SizeScale, Read("sizescale", 1)) { Mask = (On("enablex", true) ? 1 : 0) |
                        (On("enabley", true) ? 2 : 0) | (On("enablez", true) ? 4 : 0) }, false, true);
                    break;
                case "particlemodulecolorbyparameter":
                    var tint = Vector("defaultcolor", 1);
                    if (Text("colorparam")?.ToLowerInvariant() is { Length: > 0 } colorKey)
                    {
                        if (inputs?.GetValueOrDefault(colorKey) is { Length: >= 3 } color) tint = new Vector3(color);
                        else (defaults ??= []).Add(colorKey);
                    }
                    if (!float.IsFinite(tint.LengthSquared())) return null;
                    Add(new(Op.Color, new(new([0, 0, tint.X, tint.Y, tint.Z], 3, 3, 0, 0, null)), new(null, 1)));
                    break;
                case "particlemodulecolor":
                    Add(new(Op.Color, Read("startcolor"), Read("startalpha", 1)) { Mask = On("bclampalpha", true) ? 1 : 0 });
                    break;
                case "particlemodulecoloroverlife":
                    Add(new(Op.ColorLife, Read("coloroverlife", 1), Read("alphaoverlife", 1))
                        { Mask = On("bclampalpha", true) ? 1 : 0 }, false, true);
                    break;
                case "particlemodulecolorscaleoverlife":
                    Add(new(Op.ColorScale, Read("colorscaleoverlife", 1), Read("alphascaleoverlife", 1))
                        { Mask = On("bemittertime") || On("buseemittertime") ? 1 : 0 }, false, true);
                    break;
                case "particlemodulerotation": Add(new(Op.Rotation, Read("startrotation"))); break;
                case "particlemodulerotationrate": Add(new(Op.RotationRate, Read("startrotationrate"))); break;
                case "particlemodulemeshrotation":
                    Add(new(Op.MeshRotation, Read("startrotation")) { Mask = On("binheritparent") ? 1 : 0 });
                    break;
                case "particlemodulemeshrotationrateoverlife":
                    Add(new(Op.MeshRateLife, Read("rotrate")) { Mask = On("bscalerotrate") ? 1 : 0 }, false, true);
                    break;
                case "particlemodulerotationoverlifetime":
                    Add(new(Op.RotationLife, Read("rotationoverlife")) { Mask = On("scale", true) ? 1 : 0 }, false, true);
                    break;
                case "particlemodulemeshrotationrate": Add(new(Op.MeshRotationRate, Read("startrotationrate"))); break;
                case "particlemodulerotationratemultiplylife": Add(new(Op.SpinLife, Read("lifemultiplier", 1)), false, true); break;
                case "particlemodulemeshrotationratemultiplylife": Add(new(Op.MeshSpinLife, Read("lifemultiplier", 1)), false, true); break;
                case "particlemoduleparameterdynamic":
                    if (v.GetValueOrDefault("dynamicparams") is not IEnumerable<IReadOnlyDictionary<string, object>> parameters) return null;
                    var slot = 0;
                    foreach (var p in parameters)
                    {
                        var value = p.GetValueOrDefault("paramvalue");
                        var table = Resolve(value);
                        if (slot >= 4 || value != null && table == null) return null;
                        int method = p.GetValueOrDefault("valuemethod") switch
                        {
                            null or "edpv_userset" => 0, "edpv_velocityx" => 1, "edpv_velocityy" => 2,
                            "edpv_velocityz" => 3, "edpv_velocitymag" => 4, _ => -1
                        };
                        if (method < 0) return null;
                        bool once = p.GetValueOrDefault("bspawntimeonly") is true;
                        bool scale = method == 0 || p.GetValueOrDefault("bscalevelocitybyparamvalue") is true;
                        Add(new(Op.Dynamic, new(scale ? table : null, 1))
                        {
                            Index = slot++, Axis = method, Mask = p.GetValueOrDefault("buseemittertime") is true ? 1 : 0
                        }, once, !once);
                    }
                    break;
                case "particlemodulecameraoffset":
                    var camera = new Instruction(Op.Camera, Read("cameraoffset"))
                        { Mask = Text("updatemethod") switch { "epcoum_additive" => 1, "epcoum_scalar" => 2, _ => 0 } };
                    Add(camera, On("bspawntimeonly"), !On("bspawntimeonly"));
                    break;
                case "efparticlemodulelocationonground":
                    Add(new(Op.Ground, Read("adjustlocation"), Read("skiplocation")) {
                        Value = Number(v, "foffsetheight"), Bounds = Number(v, "fcheckbounds", 400),
                        Skip = On("benableskipheight") ? Number(v, "fskipheight", 100) : float.PositiveInfinity,
                        Mask = (On("btickupdate") ? 1 : 0) | (On("bcontinouscheck") ? 2 : 0)
                    }, true, true);
                    break;
                case "particlemodulesubuvdirect":
                case "particlemodulesubuvselect":
                    if (plan.DirectUV) return null;
                    plan.SubImage = true;
                    plan.UvPosition = Read(name == "particlemodulesubuvdirect" ? "subuvposition" : "subimageselect");
                    plan.UvSize = Read("subuvsize");
                    if (!plan.DirectUV) return null;
                    break;
                case "particlemodulesubuvmovie":
                    if (plan.MovieStart.HasValue) return null;
                    plan.SubImage = true;
                    plan.MovieStart = Math.Max(0, Integer(v, "startingframe", 1));
                    Add(new(Op.Movie, Read("framerate", 30)) { Mask = On("buseemittertime") ? 1 : 0 }, false, true);
                    break;
                case "particlemodulesubuv":
                    plan.SubImage = true;
                    if (!plan.RandomInterval.HasValue && !plan.MovieStart.HasValue)
                        Add(new(Op.SubImage, Read("subimageindex")), false, true);
                    break;
                case "particlemoduletypedatabeam2":
                    var beamMethod = Text("beammethod") ?? "peb2m_target";
                    plan.Sheets = Math.Max(1, Integer(v, "sheets", 1));
                    var steps = Math.Max(1, Integer(v, "interpolationpoints"));
                    var taper = Text("tapermethod");
                    if (plan.Sheets > 16 || plan.Mesh || plan.Ribbon || !On("rendergeometry", true) ||
                        steps > MaxBeamSteps || beamMethod is not ("peb2m_target" or "peb2m_distance") ||
                        taper is not (null or "pebtm_none" or "pebtm_partial" or "pebtm_full")) return null;
                    plan.Beam = new(Math.Clamp(Integer(v, "maxbeamcount", 1), 1, MaxBeams), Math.Max(0, Number(v, "speed")),
                        Number(v, "texturetiledistance"), Math.Max(1, Integer(v, "texturetile", 1)), On("balwayson"),
                        beamMethod == "peb2m_distance", Read("distance", 25), steps, taper == "pebtm_partial",
                        taper is null or "pebtm_none" ? default : Read("taperfactor", 1), Read("taperscale", 1));
                    break;
                case "particlemodulebeamsource":
                case "particlemodulebeamtarget":
                    var endpoint = name.EndsWith("source", StringComparison.Ordinal) ? "source" : "target";
                    if (Text(endpoint + "method") is not (null or "peb2stm_default" or "peb2stm_userset")) return null;
                    var position = Read(endpoint);
                    if (Text(endpoint + "method") == "peb2stm_userset")
                    {
                        string key = Text(endpoint + "name")?.ToLowerInvariant() ?? endpoint;
                        if (inputs?.GetValueOrDefault(key) is { Length: 3 } point)
                        {
                            if (!point.All(float.IsFinite)) return null;
                            position = new(new([0, 0, .. point], 3, 3, 0, 0, null));
                        }
                        else (defaults ??= []).Add(key);
                    }
                    var tangent = Text(endpoint + "tangentmethod") is "peb2sttm_userset" or "peb2sttm_distribution"
                        ? Read(endpoint + "tangent") : default;
                    var node = new Endpoint(position, On("b" + endpoint + "absolute"), On("block" + endpoint),
                        tangent, Read(endpoint + "strength", 1), On("block" + endpoint + "tangent"));
                    if (endpoint == "source") plan.BeamStart = node;
                    else plan.BeamEnd = node;
                    break;
                case "particlemoduletypedataanimtrail":
                    if (emitter.TrailSamples is { Length: >= 2 and <= 4096 } samples) plan.Track = samples;
                    else if (waitForTrail && emitter.TrailSamples == null) plan.WaitingForTrack = true;
                    else return null;
                    goto case "particlemoduletypedataribbon";
                case "particlemoduletypedataribbon":
                    plan.Sheets = Integer(v, "sheetspertrail", 1);
                    if (plan.Ribbon || Integer(v, "maxtrailcount", 1) is < 1 or > 256 || plan.Sheets is < 1 or > 128 ||
                        !On("brendergeometry", true) || plan.Mesh) return null;
                    plan.Trail = new(Number(v, "tilingdistance"), Number(v, "distancetessellationstepsize", 15),
                        Math.Max(0, Number(v, "tangenttessellationscalar", 5)),
                        1 + Math.Clamp(Integer(v, "maxtessellationbetweenparticles", 25), 0, 25),
                        Math.Clamp(Integer(v, "maxparticleintrailcount", plan.Track == null ? 500 : 4000), 2, CascadeEmitter.Limit),
                        plan.Track == null && !On("bclipsourcesegement", On("bclipsourcesegment", true)), Integer(v, "maxtrailcount", 1),
                        On("bspawninitialparticle"), Text("renderaxis") switch
                        {
                            "trails_sourceup" => TrailAxis.Source,
                            "trails_worldup" => TrailAxis.World,
                            _ => TrailAxis.Camera
                        }, On("benabletangentdiffinterpscale"));
                    break;
                case "efparticlemoduletypedatadecal":
                    if (plan.Mesh || plan.DecalSize != null) return null;
                    float nearPlane = Number(v, "nearplane", -200), farPlane = Number(v, "farplane", 300);
                    var fade = v.GetValueOrDefault("blendrange") as float[];
                    if (nearPlane <= 0 && farPlane > 0 && float.IsFinite(nearPlane + farPlane))
                    {
                        float Width(float span, int side) => Math.Min(span, Math.Max(0,
                            fade is { Length: >= 2 } && float.IsFinite(fade[side]) ? fade[side] : 100));
                        plan.DecalDepth = new Vector4(nearPlane, farPlane, Width(-nearPlane, 0), Width(farPlane, 1)) * .01f;
                    }
                    plan.DecalSize = v.GetValueOrDefault("defaultsize") is float[] { Length: >= 2 } size
                        ? new Vector3(size[0], size[1], 1) : new Vector3(50, 50, 1);
                    break;
                case "particlemoduletrailsource":
                    if (Integer(v, "sourceoffsetcount") is < 0 or > 256 || On("binheritrotation")) return null;
                    if (v.GetValueOrDefault("sourceoffsetdefaults") is float[][] offsets)
                    {
                        if (offsets.Any(p => p.Length != 3 || !p.All(float.IsFinite))) return null;
                        plan.TrailOffsets = offsets.Take(Integer(v, "sourceoffsetcount")).Select(p => new Vector3(p)).ToArray();
                    }
                    if (Text("sourcemethod") is null or "pet2srcm_default") break;
                    if (Text("sourcemethod") != "pet2srcm_particle" || Text("sourcename") is not { Length: > 0 } trailSource ||
                        plan.Source != null && !plan.Source.Equals(trailSource, StringComparison.OrdinalIgnoreCase) ||
                        Text("selectionmethod") is not (null or "epssm_sequential")) return null;
                    spawn.RemoveAll(op => op.Code == Op.Source);
                    plan.Source = trailSource;
                    plan.ParticleTrails = true;
                    break;
                case "particlemodulespawnperunit":
                    plan.PerUnit = new(Read("spawnperunit"), Number(v, "unitscalar", 50), Number(v, "movementtolerance", .1f),
                        Number(v, "maxframedistance"), (On("bignoremovementalongx") ? 1 : 0) |
                        (On("bignoremovementalongy") ? 2 : 0) | (On("bignoremovementalongz") ? 4 : 0),
                        On("bignorespawnratewhenmoving"), On("bprocessspawnrate", true), On("bprocessburstlist", true));
                    break;
                case "efparticlemodulelocationemitter":
                case "efparticlemodulelocationemitterdirect":
                case "particlemodulelocationemitterdirect":
                case "particlemodulelocationemitter":
                    if (Text("emittername") is not { Length: > 0 } location)
                    {
                        if (names == null) return null;
                        plan.MissingSources = [.. plan.MissingSources, "(unnamed)"];
                        break;
                    }
                    if (names != null && !names.Contains(location))
                    {
                        plan.MissingSources = [.. plan.MissingSources, location];
                        break;
                    }
                    if (plan.Source != null && (plan.ParticleTrails || plan.AttractionSource ||
                        names == null && !string.Equals(plan.Source, location, StringComparison.OrdinalIgnoreCase)))
                        return null;
                    plan.Source ??= location;
                    var follow = name.EndsWith("direct", StringComparison.Ordinal);
                    Add(new(Op.Source, default) { Origin = Vector("offsetpos"), SourceName = location,
                        Mask = follow ? 2 : Text("selectionmethod")?.EndsWith("_sequential", StringComparison.Ordinal) == true ? 1 : 0,
                        Bounds = On("binheritsourcerotation") ? Number(v, "inheritsourcerotationscale", 1) : 0,
                        Value = On("inheritsourcevelocity") ? Number(v, "inheritsourcevelocityscale", 1) : 0 });
                    break;
                case "particlemoduleeventgenerator":
                    if (v.GetValueOrDefault("events") is not IEnumerable<IReadOnlyDictionary<string, object>> events) return null;
                    foreach (var ev in events)
                    {
                        if (plan.Events.Length >= 8 || ev.GetValueOrDefault("type") is not ("epet_spawn" or "epet_death" or "epet_collision" or "epet_any") ||
                            ev.GetValueOrDefault("customname") is not string { Length: > 0 } key) return null;
                        int high = Math.Max(1, Integer(ev, "frequency"));
                        int low = Integer(ev, "lowfreq", -1);
                        plan.Events = [.. plan.Events, new(key, (string)ev["type"], high,
                            low < 0 ? high : Math.Clamp(low, 1, high),
                            Math.Max(1, Integer(ev, "particlefrequency")),
                            ev.GetValueOrDefault("firsttimeonly") is true || ev.GetValueOrDefault("bfirsttimeonly") is true,
                            ev.GetValueOrDefault("lasttimeonly") is true || ev.GetValueOrDefault("blasttimeonly") is true)];
                    }
                    break;
                case "particlemoduleeventreceiverkillparticles":
                case "particlemoduleeventreceiverspawn":
                    var type = Text("eventgeneratortype") ?? "epet_any";
                    if (names != null && Text("eventname") is not { Length: > 0 })
                    {
                        plan.MissingSources = [.. plan.MissingSources, "(unnamed event)"];
                        break;
                    }
                    if (plan.Receivers.Length >= 32 || type is not ("epet_spawn" or "epet_collision" or "epet_death" or "epet_any")
                        || Text("eventname") is not string { Length: > 0 } eventName) return null;
                    plan.Receivers = [.. plan.Receivers, new(eventName, type, Read("spawncount"), Read("inheritvelocityscale", 1),
                        On("buseparticletime"), On("binheritvelocity"), On("busepsyslocation"),
                        name == "particlemoduleeventreceiverkillparticles", On("bstopspawning"))];
                    break;
                case "efparticlemoduletypedatalight":
                case "particlemoduletypedatalight":
                    plan.Light = true;
                    if (v.GetValueOrDefault("light") is IReadOnlyDictionary<string, object> light)
                        plan.LightRadius = Math.Abs(Number(light, "radius", 200));
                    break;
                case "particlemodulelocalvectorfield":
                    if (plan.Field != null || Text("vectorfield") is not { } field ||
                        fields?.GetValueOrDefault(field) is not { } grid) return null;
                    var fieldScale = Vector("relativescale3d", 1);
                    if (fieldScale.X == 0 || fieldScale.Y == 0 || fieldScale.Z == 0) return null;
                    plan.Field = new(grid, Vector("relativetranslation"), Vector("relativerotation"), fieldScale,
                        Number(v, "intensity", 1), Math.Clamp(Number(v, "tightness"), 0, 1));
                    break;
                case "particlemodulevectorfieldrotation":
                    plan.FieldMin = Vector("mininitialrotation");
                    plan.FieldMax = Vector("maxinitialrotation");
                    break;
                case "particlemodulevectorfieldrotationrate":
                    plan.FieldSpin += Vector("rotationrate");
                    break;
                case "particlemodulevectorfieldscale":
                    Add(new(Op.FieldScale, Read("scale", 1)));
                    break;
                case "particlemodulevectorfieldscaleoverlife":
                    Add(new(Op.FieldScale, Read("scaleoverlife", 1)), false, true);
                    break;
                case "particlemoduletypedatamesh":
                    mesh = v;
                    break;
                case "efparticlemoduleakevent":
                case "particlemoduleorientationaxislock":
                case "particlemodulematerialbyparameter":
                case "particlemodulemeshmaterial":
                    break;
                default: return null;
            }
        }

        if (plan.Mesh && mesh != null)
            plan.MeshAlignment = CascadeMeshAlignment.Read(typeSpecific, mesh.GetValueOrDefault("bcamerafacing") is true,
                mesh.GetValueOrDefault("camerafacingoption") as string, mesh.GetValueOrDefault("axislockoption") as string,
                mesh.GetValueOrDefault("meshalignment") as string, mesh.GetValueOrDefault("bapplyparticlerotationasspin") is true);

        if (!spawning && required && names != null)
        {
            plan.MissingSources = [.. plan.MissingSources, "spawn module"];
            var legacy = emitter.Modules.First(m => m.Class == "particlemodulerequired").Values;
            plan.Rate = new(legacy.GetValueOrDefault("spawnrate") as ParticleTableModel, 20);
            plan.RateScale = new(legacy.GetValueOrDefault("ratescale") as ParticleTableModel, 1);
            if (legacy.GetValueOrDefault("burstlist") is IEnumerable<IReadOnlyDictionary<string, object>> legacyBursts)
                plan.Bursts = legacyBursts.Select(b => new Burst(Number(b, "time"), Integer(b, "count"), Integer(b, "countlow", -1)))
                    .OrderBy(b => b.Time).ToArray();
            spawning = true;
        }
        if (plan.Beam is { ByDistance: false } && plan.BeamEnd == null ||
            plan.Beam == null && (plan.BeamStart != null || plan.BeamEnd != null)) return null;
        if (plan.DirectUV && (plan.Ribbon || plan.DecalSize != null || plan.MovieStart.HasValue)) return null;
        if (plan.Mesh || plan.Ribbon || plan.Light || plan.DecalSize != null) plan.Fade = null;
        if (plan.Ribbon)
        {
            plan.SortByDepth = plan.SortByDistance = plan.Newest = false;
            if (!plan.ParticleTrails && plan.Trail != null) plan.Trail = plan.Trail with { Trails = 1 };
        }
        if ((plan.Track != null || plan.WaitingForTrack) && (plan.ParticleTrails || plan.Receivers.Length > 0 || plan.Source != null) ||
            plan.DecalSize != null && plan.Ribbon || plan.ParticleTrails && plan.Trail == null ||
            !required || !spawning || !float.IsFinite(plan.Tail) || plan.Tail > 3600 ||
            !float.IsFinite(plan.Duration) || !float.IsFinite(plan.Delay) || plan.Bursts.Length > 256 ||
            !float.IsFinite(plan.DurationLow) || !float.IsFinite(plan.DelayLow) ||
            Math.Min(plan.Duration, plan.DurationLow) + Math.Min(plan.Delay, plan.DelayLow) <= 0) return null;
        plan.Spawn = spawn.ToArray();
        plan.Update = update.ToArray();
        if (defaults != null) plan.Parameters = defaults.ToArray();
        plan.Movable = plan.Local && plan.PerUnit == null && plan.Track == null && plan.ActorSource == null && !spawn.Concat(update).Any(op =>
            op.Code is Op.Ground or Op.KillHeight or Op.KillBox or Op.Attractor or Op.WorldAttractor or Op.Path or Op.Collision or Op.Source or Op.InheritVelocity ||
            op.Code == Op.Location && op.Mask != 0 ||
            (op.Code is Op.Velocity or Op.Cone or Op.Acceleration or Op.AccelerationLife or Op.VelocityLife && (op.Mask & 1) != 0));
        return plan;
    }
}
