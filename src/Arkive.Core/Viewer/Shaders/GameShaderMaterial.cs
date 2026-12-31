namespace Arkive.Core.Viewer.Shaders;

public sealed record GameShaderInput(int Register, string Semantic, int Index);

/// <summary>A material's own compiled pixel shader, translated and bound for the preview.</summary>
public enum TextureDefault { Transparent, FlatNormal, Black, White, NeutralBrdf }

public sealed record GameShaderPlan(
    string MaterialMap,
    string MaterialId,
    string ShaderId,
    bool ExactVariant,
    bool ExactBindings,
    string Declarations,
    string Function,
    IReadOnlyDictionary<string, float[]> ConstantBuffers,
    IReadOnlyDictionary<string, string> Samplers,
    IReadOnlyList<GameShaderInput> Inputs,
    int AlbedoOutput,
    int InstructionCount,
    IReadOnlyList<string> Notes,
    bool EmitsSceneColour = false,
    bool Unlit = false,
    bool WritesSurface = false)
{
    /// <summary>
    /// How fast each ark_cb0 value changes per second of game time, for the material's time-driven values (panning,
    /// scrolling) that change at a steady rate; null when none does.
    /// </summary>
    public float[]? TimeRates { get; init; }
    public IReadOnlyList<UniformAnimation>? Animations { get; init; }
    public IReadOnlyDictionary<string, TextureSamplingInfo>? Sampling { get; init; }
    public IReadOnlyDictionary<int, TextureDefault>? Defaults { get; init; }

    /// <summary>The first ark_cb0 register the material's own parameters use; those before it are the engine's.</summary>
    public int FirstParameterRegister { get; init; }
    public int? MeshDynamicRegister { get; init; }
    public int? RimIntensitySlot { get; init; }
    public int? EmissiveIntensitySlot { get; init; }
    public int? RoughnessFloorSlot { get; init; }
    public int? SortingSlot { get; init; }
    public bool RealPbr { get; init; }
    public SkinShaderLayout? SkinLayout { get; init; }
    public CharacterLightPlan? Directional { get; init; }
    public bool ZeroOffset { get; init; }
}

/// <summary>Finds, translates and binds the game's base-pass pixel shader for one material instance.</summary>
public static class GameShaderMaterial
{
    /// <summary>
    /// Whether the material sets up glow. The scene colour (o0) of a lit shader also holds rim light and
    /// specular terms that depend on lighting inputs the viewer can only approximate (hair turns pink with
    /// them), so it is added only for materials that emit light.
    /// </summary>
    private static bool HasEmissiveParameter(MaterialInstanceDescription material) =>
        material.Textures.Keys.Concat(material.Vectors.Keys).Concat(material.Scalars.Keys)
            .Any(name => name.Contains("emissive", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("glow", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What an unset texture parameter reads: empty make-up and decal masks (their alpha weights the colour),
    /// a flat normal, and white for colour, occlusion and other multipliers.
    /// </summary>
    private static TextureDefault NeutralTexture(string parameter, bool customization)
    {
        if (customization) return TextureDefault.Transparent;
        if (parameter.Contains("normal", StringComparison.OrdinalIgnoreCase)) return TextureDefault.FlatNormal;
        if (parameter.Contains("mask", StringComparison.OrdinalIgnoreCase) || parameter.Contains("emissive", StringComparison.OrdinalIgnoreCase) ||
            parameter.Contains("fx", StringComparison.OrdinalIgnoreCase) || parameter.Contains("pan", StringComparison.OrdinalIgnoreCase))
            return TextureDefault.Black;
        return TextureDefault.White;
    }

    private static readonly System.Text.RegularExpressions.Regex UnlitAlbedo = new(
        @"ark_o3\.xyz = \(floatBitsToUint\(ark_cb2\[\d+\]\)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool IsUnlit(string function) => UnlitAlbedo.IsMatch(function);

    /// <param name="materialBytes">
    /// Export bytes of a material by name (null when unavailable). The instance and then its parents are
    /// searched for the static parameters of the compiled permutation they use.
    /// </param>
    /// <param name="textureUrl">Resolves an exported texture name to a scene URL (null when it was not exported).</param>
    /// <param name="sampling">The cooked sampling settings of each bound texture.</param>
    public static GameShaderPlan? Build(
        ShaderCacheIndex index,
        MaterialInstanceDescription material,
        Func<string, byte[]?> materialBytes,
        Func<string, string?> textureUrl,
        Func<string, TextureSamplingInfo> sampling,
        out string? failure,
        string? pixelShaderId = null)
    {
        var notes = new List<string>();
        if (SelectMap(index, material, materialBytes, notes, out var exactVariant, out failure) is not { } map) return null;
        return Build(index, map, pixelShaderId ?? map.BasePassPixelShaderId, exactVariant, notes, material, textureUrl, sampling, out failure);
    }

    /// <summary>
    /// The compiled shader map of the material's static permutation: the first material in its parent chain with its
    /// own permutation decides it, else one compiled variant of its base material.
    /// </summary>
    public static ShaderCacheMaterialMap? SelectMap(
        ShaderCacheIndex index,
        MaterialInstanceDescription material,
        Func<string, byte[]?> materialBytes,
        List<string> notes,
        out bool exactVariant,
        out string? failure)
    {
        failure = null;
        // The first material in the chain with its own static permutation decides the variant; a material
        // without one renders with its parent's.
        ShaderVariantMatch? match = null;
        string? owner = null;
        foreach (var name in material.ParentChain.Prepend(material.Name))
        {
            if (materialBytes(name) is not { } bytes || index.FindVariant(bytes) is not { } found) continue;
            if (match is null || found.FromStaticParameters)
            {
                match = found;
                owner = name;
            }
            if (found.FromStaticParameters) break;
        }
        var map = match?.Map;
        exactVariant = match?.Exact == true;
        if (match is not null)
        {
            if (!owner!.Equals(material.Name, StringComparison.OrdinalIgnoreCase))
                notes.Add($"Uses the static permutation of its parent {owner}.");
            if (!match.Exact)
                notes.Add(match.Differences > 0
                    ? $"The game's exact permutation is not in the cache; using the nearest one ({match.Differences} static switch(es) differ)."
                    : "The game's exact permutation is not in the cache; using the nearest one.");
        }
        if (map is null)
        {
            var candidates = index.FindMapsByName(material.RootMaterial);
            map = candidates.FirstOrDefault(candidate => candidate.BasePassPixelShaderId is not null || candidate.VertexFactoryPixelShaders is { Count: > 0 });
            if (map is null)
            {
                failure = $"The shader cache has no compiled shader for {material.RootMaterial}.";
                return null;
            }
            notes.Add(candidates.Count > 1
                ? $"Using one of {candidates.Count} compiled variants of {map.FriendlyName}; this instance's own variant was not found."
                : $"Using the base material's compiled shader ({map.FriendlyName}).");
        }
        return map;
    }

    /// <summary>Translates and binds one of the map's pixel shaders (its base pass, or a particle vertex factory's).</summary>
    public static GameShaderPlan? Build(
        ShaderCacheIndex index,
        ShaderCacheMaterialMap map,
        string? pixelShaderId,
        bool exactVariant,
        IReadOnlyList<string> mapNotes,
        MaterialInstanceDescription material,
        Func<string, string?> textureUrl,
        Func<string, TextureSamplingInfo> sampling,
        out string? failure,
        Func<bool, string?>? sceneTexture = null)
    {
        failure = null;
        var notes = mapNotes.ToList();
        if (pixelShaderId is null)
        {
            failure = $"{map.FriendlyName} has no base-pass pixel shader in the cache.";
            return null;
        }

        ShaderMaterialExpressions expressions;
        try { expressions = index.ReadExpressions(map); }
        catch (Exception exception) when (exception is FormatException or EndOfStreamException or IOException)
        {
            failure = $"Could not read {map.FriendlyName}'s uniform expressions: {exception.Message}";
            return null;
        }
        var dxbc = index.ReadShader(pixelShaderId, map.CacheIndex);
        if (dxbc is null)
        {
            failure = $"The compiled shader {pixelShaderId} is missing from the cache.";
            return null;
        }

        var bindings = index.ReadBindings(pixelShaderId);
        var exactBindings = bindings is not null;

        // Each 2D texture expression is bound to the t# slot the shader record names (or, when that is
        // unknown, to the slot matching its position).
        var slotTextures = new Dictionary<int, string>();
        var neutralSlots = new Dictionary<int, TextureDefault>();
        var slotParameters = new Dictionary<int, (string? Parameter, bool Customization)>();
        for (var expression = 0; expression < expressions.Textures.Count; expression++)
        {
            if (expressions.Textures[expression] is not UniformTexture texture) continue;
            var slot = bindings is { TextureSlots.Count: > 0 }
                ? expression < bindings.TextureSlots.Count ? bindings.TextureSlots[expression] : -1
                : expression;
            if (slot < 0) continue;
            slotParameters[slot] = (texture.Parameter, false);
            string? name = null;
            if (texture.Parameter is not null) material.Textures.TryGetValue(texture.Parameter, out name);
            // Character-creator textures (var_*_ui) the instance leaves unset hold placeholders such as flat_red;
            // the game supplies them from customization data, so they stay unbound (no make-up or decal).
            var customization = texture.Parameter is { } parameter &&
                                parameter.StartsWith("var_", StringComparison.OrdinalIgnoreCase) &&
                                parameter.EndsWith("_ui", StringComparison.OrdinalIgnoreCase);
            // An unset texture parameter's default is not recoverable from the cooked data (its texture index does
            // not address ReferencedTextures), so it reads a neutral value; only non-parameter textures use the index.
            if (name is null && texture.Parameter is null && material.ReferencedTextures is { } referenced &&
                texture.TextureIndex >= 0 && texture.TextureIndex < referenced.Count)
                name = referenced[texture.TextureIndex];
            // Some particle masters store their last unnamed sampler only in CollectedTextureParameters.
            if (sceneTexture != null && name is null && texture.Parameter is null &&
                expression == texture.TextureIndex && expressions.Textures.Take(expression).Select((entry, i) =>
                    entry is UniformTexture { Parameter: null } prior && prior.TextureIndex == i).All(match => match))
                name = Particles.ParticleMaterialInfo.ResolveTrailingTexture(texture.TextureIndex, expressions.Textures.Count,
                    material.ReferencedTextures, material.Textures);
            // A material that references exactly one texture leaves no doubt which one an unset parameter means
            // (effect masters like FX_C_Pa_SmokeSeq_01_Tr keep no collected default for their texturesubuv).
            if (name is null && texture.Parameter is not null && !customization && material.ReferencedTextures is { Count: 1 } only)
                name = only[0];
            if (name is null && sceneTexture is not null)
                name = Particles.ParticleMaterialInfo.ResolveAtlas(texture.Parameter, material.ReferencedTextures, material.Textures.Values);
            // The engine's "null" texture is transparent black; its exported PNG has lost the alpha, which as a
            // decal mask would paint the whole region (Beatrice's face turned white).
            if (sceneTexture != null && Particles.ParticleMaterialInfo.IsEditorLabel(name))
            {
                var bound = Particles.ParticleMaterialInfo.ResolveLabel(name, material.Textures);
                if (bound is null)
                {
                    neutralSlots[slot] = NeutralTexture(name!, false);
                    continue;
                }
                name = bound;
            }
            if (string.Equals(name, "null", StringComparison.OrdinalIgnoreCase)) neutralSlots[slot] = TextureDefault.Transparent;
            else if (!string.IsNullOrWhiteSpace(name))
            {
                slotTextures[slot] = name;
                slotParameters[slot] = (texture.Parameter, customization);
            }
            else if (texture.Parameter is { } unset) neutralSlots[slot] = NeutralTexture(unset, customization);
            if (Environment.GetEnvironmentVariable("ARKIVE_VIEWER_TRACE") == "1")
                Console.Error.WriteLine($"[texture] {material.Name} t{slot} <- {texture.Parameter ?? "-"} #{texture.TextureIndex} = {name ?? "(none)"}");
        }
        var samplers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (slot, name) in slotTextures)
        {
            if (textureUrl(name) is { } url) samplers[$"ark_gt{slot}"] = url;
            // A texture that was not exported (an engine noise for a death dissolve, say) reads what an unset parameter
            // would; left unbound it would read black, which dissolves or masks out the whole surface.
            else if (slotParameters.GetValueOrDefault(slot) is { Parameter: { } parameter } owner)
                neutralSlots[slot] = NeutralTexture(parameter, owner.Customization);
        }

        var settings = new Dictionary<string, TextureSamplingInfo>(StringComparer.Ordinal);
        foreach (var (slot, name) in slotTextures)
            if (samplers.ContainsKey($"ark_gt{slot}"))
            {
                var info = sampling(name);
                if (sceneTexture is not null && slotParameters[slot].Parameter is null &&
                    material.Textures.TryGetValue("shape_tex", out var shape) && name.Equals(shape, StringComparison.OrdinalIgnoreCase) &&
                    material.ReferencedTextures?.Contains(name, StringComparer.OrdinalIgnoreCase) == false)
                    info = info with { AddressX = info.AddressX ?? "TA_Clamp", AddressY = info.AddressY ?? "TA_Clamp" };
                settings[$"ark_gt{slot}"] = info;
            }

        DxbcTranslation translation;
        var zeroOffset = false;
        string assembly;
        try
        {
            assembly = DxbcDisassembler.Disassemble(dxbc);
            if (sceneTexture == null && exactBindings && pixelShaderId == map.BasePassPixelShaderId &&
                material.ReferencedTextures is { } referenced &&
                referenced.Count(name => name.Equals("statefx_default", StringComparison.OrdinalIgnoreCase)) == 1)
            {
                var candidates = slotParameters.Where(p => p.Value.Parameter == null &&
                    !samplers.ContainsKey($"ark_gt{p.Key}") && !neutralSlots.ContainsKey(p.Key) &&
                    CharacterShaderLayout.ReadsStateAtlas(assembly, p.Key)).Select(p => p.Key).ToArray();
                if (candidates is [var state] && textureUrl("statefx_default") is string atlas)
                {
                    samplers[$"ark_gt{state}"] = atlas;
                    settings[$"ark_gt{state}"] = sampling("statefx_default");
                }
            }
            var screen = sceneTexture is not null && assembly.Contains("cb2[0]", StringComparison.Ordinal);
            var colours = screen ? DxbcGlslTranslator.ColourSamples(assembly) : [];
            var depth = screen && assembly.Contains("cb2[1]", StringComparison.Ordinal);
            if (depth && map.DistortionPixels?.Values.Contains(pixelShaderId) == true)
            {
                zeroOffset = DxbcGlslTranslator.DiscardsZeroOffset(assembly);
                // The offset pass reads depth after the material textures. Parameter-free variants
                // have no binding arrays, so a speculative texture binding must not shadow depth.
                var slots = DxbcGlslTranslator.SamplerSlots(assembly);
                var depthSlots = slots.Where(pair => pair.Value.Contains(0u)).Select(pair => (int)pair.Key).ToArray();
                if (depthSlots is [var depthSlot])
                {
                    slotTextures.Remove(depthSlot);
                    neutralSlots.Remove(depthSlot);
                    settings.Remove($"ark_gt{depthSlot}");
                    foreach (var name in samplers.Keys.Where(name => !slots.ContainsKey(uint.Parse(name.AsSpan(6)))).ToArray())
                        samplers.Remove(name);
                }
            }
            string? Scene(int slot) => screen && !slotTextures.ContainsKey(slot) && !neutralSlots.ContainsKey(slot) &&
                (colours.Contains(slot) || depth) ? sceneTexture!(colours.Contains(slot)) : null;
            if (!screen && DxbcGlslTranslator.EnvironmentBrdfSlot(assembly) is int brdf && !samplers.ContainsKey($"ark_gt{brdf}"))
                neutralSlots.TryAdd(brdf, TextureDefault.NeutralBrdf);
            var sampledDefaults = new SortedSet<int>();
            translation = DxbcGlslTranslator.Translate(
                assembly,
                slot => samplers.ContainsKey($"ark_gt{slot}") || Scene(slot) is not null,
                slot => settings.TryGetValue($"ark_gt{slot}", out var info) ? TexturePropertyProbe.SamplesSrgb(info)
                    : colours.Contains(slot) && Scene(slot) is not null,
                slot => !neutralSlots.TryGetValue(slot, out var value) ? null : DefaultSample(slot, value));
            string DefaultSample(int slot, TextureDefault value)
            {
                sampledDefaults.Add(slot);
                return value switch
                {
                    TextureDefault.FlatNormal => "vec4(0.5, 0.5, 1.0, 1.0)",
                    TextureDefault.Black => "vec4(0.0, 0.0, 0.0, 1.0)",
                    TextureDefault.White => "vec4(1.0)",
                    TextureDefault.NeutralBrdf => "vec4(0.0, 1.0, 0.0, 1.0)",
                    _ => "vec4(0.0)"
                };
            }
            if (sampledDefaults.Count > 0)
                notes.Add("Sampled defaults: " + string.Join(", ", sampledDefaults.Select(slot =>
                    $"t{slot} ({slotParameters.GetValueOrDefault(slot).Parameter ?? "unnamed"}): {neutralSlots[slot]}")));
            foreach (var slot in translation.Textures2D)
                if (Scene(slot) is { } reference) samplers[$"ark_gt{slot}"] = reference;
        }
        catch (Exception exception) when (exception is DxbcTranslationException or InvalidDataException or DllNotFoundException)
        {
            failure = $"{map.FriendlyName}'s shader could not be translated: {exception.Message}";
            return null;
        }

        if (bindings is null)
        {
            notes.Add("The shader's parameter registers were not found; assumed the usual layout.");
            var vectorRegisters = Enumerable.Range(2, expressions.Vectors.Count).ToList();
            bindings = new ShaderParameterBindings(
                Enumerable.Range(2 + expressions.Vectors.Count, (expressions.Scalars.Count + 3) / 4).ToList(),
                vectorRegisters,
                []);
        }

        float[]? Vector(string name) => material.Vectors.TryGetValue(name, out var value) ? value : null;
        float? Scalar(string name) => material.Scalars.TryGetValue(name, out var value) ? value : null;
        float[] Constants(float time)
        {
            var values = new float[Math.Max(1, translation.ConstantBufferSizes.GetValueOrDefault(0)) * 4];
            for (var k = 0; k < expressions.Vectors.Count && k < bindings.VectorRegisters.Count; k++)
            {
                var register = bindings.VectorRegisters[k];
                if (register < 0 || register * 4 + 3 >= values.Length) continue;
                var value = UniformExpressionEvaluator.Evaluate(expressions.Vectors[k], Vector, Scalar, time);
                Array.Copy(value, 0, values, register * 4, 4);
            }
            for (var k = 0; k < expressions.Scalars.Count; k++)
            {
                if (k / 4 >= bindings.ScalarRegisters.Count) break;
                if (bindings.ScalarRegisters[k / 4] < 0) continue;
                var slot = bindings.ScalarRegisters[k / 4] * 4 + k % 4;
                if (slot >= values.Length) continue;
                values[slot] = UniformExpressionEvaluator.Evaluate(expressions.Scalars[k], Vector, Scalar, time)[0];
            }
            return values;
        }
        var cb0 = Constants(0);
        int? ParameterSlot(string name)
        {
            if (!exactBindings) return null;
            for (var k = 0; k < expressions.Scalars.Count && k / 4 < bindings.ScalarRegisters.Count; k++)
            {
                if (expressions.Scalars[k] is not UniformScalarParameter scalar ||
                    !scalar.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                var slot = bindings.ScalarRegisters[k / 4] * 4 + k % 4;
                if ((uint)slot < cb0.Length) return slot;
            }
            return null;
        }
        var animations = new List<UniformAnimation>();
        void Animate(UniformExpression expression, int slot, int width)
        {
            if (slot < 0 || slot + width > cb0.Length || !UniformAnimation.UsesTime(expression)) return;
            animations.Add(new UniformAnimation(slot, width, UniformAnimation.Bind(expression, Vector, Scalar)));
        }
        for (var k = 0; k < Math.Min(expressions.Vectors.Count, bindings.VectorRegisters.Count); k++)
            Animate(expressions.Vectors[k], bindings.VectorRegisters[k] * 4, 4);
        for (var k = 0; k < expressions.Scalars.Count && k / 4 < bindings.ScalarRegisters.Count; k++)
            Animate(expressions.Scalars[k], bindings.ScalarRegisters[k / 4] * 4 + k % 4, 1);
        // Values that grow steadily with time (the same step from 0 to 1 s as from 1 to 2 s) are animated by the page.
        var (one, two) = (Constants(1), Constants(2));
        float[]? rates = null;
        for (var slot = 0; slot < cb0.Length; slot++)
        {
            var step = one[slot] - cb0[slot];
            if (step == 0 || !float.IsFinite(step) || Math.Abs(two[slot] - one[slot] - step) > 1e-4f * Math.Max(1, Math.Abs(step))) continue;
            (rates ??= new float[cb0.Length])[slot] = step;
        }

        if (Environment.GetEnvironmentVariable("ARKIVE_VIEWER_TRACE") == "1")
        {
            Console.Error.WriteLine($"[shader] {material.Name} {map.FriendlyName} scalars@{string.Join(',', bindings.ScalarRegisters)} vectors@{string.Join(',', bindings.VectorRegisters)} textures@{string.Join(',', bindings.TextureSlots)}");
            for (var k = 0; k < expressions.Scalars.Count; k++) Console.Error.WriteLine($"   s{k}: {expressions.Scalars[k]}");
            for (var k = 0; k < expressions.Vectors.Count; k++) Console.Error.WriteLine($"   v{k}: {expressions.Vectors[k]}");
        }

        // Engine constant buffers are zero, except the per-object tint cb2[3] (rgb added, w scales),
        // whose identity is (0,0,0,1).
        var buffers = new Dictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var (buffer, size) in translation.ConstantBufferSizes)
            buffers[$"ark_cb{buffer}"] = buffer == 0 ? cb0 : new float[Math.Max(1, size) * 4];
        if (buffers.TryGetValue("ark_cb2", out var cb2) && cb2.Length >= 16) cb2[15] = 1;

        // Translucent shaders scale their opacity by engine constants held in the registers before the material's
        // own parameters (1 while the object is fully faded in), so those are set to 1.
        var translucent = material.BlendMode.Contains("Translucent", StringComparison.OrdinalIgnoreCase) ||
                          material.BlendMode.Contains("Additive", StringComparison.OrdinalIgnoreCase) ||
                          material.BlendMode.Contains("AlphaComposite", StringComparison.OrdinalIgnoreCase);
        var firstParameter = bindings.VectorRegisters.Concat(bindings.ScalarRegisters).Where(register => register >= 0)
            .DefaultIfEmpty(cb0.Length / 4).Min();
        if (translucent)
            for (var slot = 0; slot < Math.Min(firstParameter * 4, cb0.Length); slot++) cb0[slot] = 1;

        var character = sceneTexture == null && pixelShaderId == map.BasePassPixelShaderId && exactBindings;
        var realPbr = character && map.FriendlyName.StartsWith("RealPBR_Base_", StringComparison.OrdinalIgnoreCase) &&
            translation.Outputs.Contains(2) && translation.Outputs.Contains(3) && translation.Outputs.Contains(5) &&
            (assembly.Contains("mov o5.z, l(0.450000)", StringComparison.Ordinal) ||
             assembly.Contains("mov o5.xz, l(0,0,0.450000,0)", StringComparison.Ordinal));
        var floor = realPbr && translucent && map.FriendlyName.StartsWith("RealPBR_Base_TRN", StringComparison.OrdinalIgnoreCase)
            ? CharacterShaderLayout.RoughnessFloor(assembly, firstParameter) : null;
        if (floor is int minimum && minimum < cb0.Length) cb0[minimum] = 0;

        // Effect shaders write only the per-object tint to the albedo target; their colour is the scene colour
        // they emit (o0), with its alpha as opacity.
        var unlit = IsUnlit(translation.Function);
        if (unlit) notes.Add("Effect material: shown as the light it emits.");
        var albedo = translation.Outputs.Contains(3) && !unlit ? 3 : 0;
        SkinShaderLayout? skinLayout = null;
        const string factory = "fgpuskinvertexfactory";
        if (character && map.VertexFactoryPixelShaders?.GetValueOrDefault(factory) == pixelShaderId &&
            map.VertexFactoryVertexShaders?.GetValueOrDefault(factory) is string vertex)
        {
            try
            {
                if (index.ReadShader(vertex, map.CacheIndex) is { } code)
                    skinLayout = SkinShaderLayout.Read(code, dxbc);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or FormatException or NotSupportedException)
            {
                notes.Add($"Using default vertex inputs for {map.FriendlyName}. {e.Message}");
            }
        }
        CharacterLightPlan? directional = null;
        if (character && albedo == 3 && !realPbr)
        {
            try
            {
                directional = CharacterLightPlan.Build(index, map, expressions, bindings, material, textureUrl,
                    samplers, settings, neutralSlots);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or FormatException or NotSupportedException)
            {
                // A missing optional light must not discard the working base pass.
                notes.Add($"Directional light unavailable: {e.Message}");
            }
        }
        return new GameShaderPlan(
            map.FriendlyName,
            map.MaterialId,
            pixelShaderId,
            exactVariant,
            exactBindings,
            translation.Declarations,
            translation.Function,
            buffers,
            samplers,
            translation.Inputs.Select(input => new GameShaderInput(input.Register, input.Semantic, input.Index)).ToArray(),
            albedo,
            translation.InstructionCount,
            notes,
            albedo != 0 && translation.Outputs.Contains(0) && HasEmissiveParameter(material),
            unlit,
            // The deferred surface target: o2.z roughness, o2.w metalness (checked against RealPBR, PBR and hair).
            albedo == 3 && translation.Outputs.Contains(2))
        {
            TimeRates = rates,
            ZeroOffset = zeroOffset,
            RealPbr = realPbr,
            RoughnessFloorSlot = floor,
            SortingSlot = character && map.FriendlyName.Contains("AutoSorting", StringComparison.OrdinalIgnoreCase)
                ? CharacterShaderLayout.SortingSlot(assembly) : null,
            SkinLayout = skinLayout,
            Directional = directional,
            Animations = animations.Count > 0 ? animations : null,
            Sampling = settings,
            Defaults = neutralSlots.Count > 0 ? neutralSlots : null,
            FirstParameterRegister = firstParameter,
            RimIntensitySlot = ParameterSlot("rimlight_intensity"),
            EmissiveIntensitySlot = ParameterSlot("emissive_intensity"),
            MeshDynamicRegister = expressions.Vectors.Zip(bindings.VectorRegisters)
                .Where(pair => pair.Second >= 0 && pair.First is UniformVectorParameter vector &&
                    vector.Name.Equals("MeshEmitterDynamicParameter", StringComparison.OrdinalIgnoreCase))
                .Select(pair => (int?)pair.Second).FirstOrDefault(),
        };
    }
}
