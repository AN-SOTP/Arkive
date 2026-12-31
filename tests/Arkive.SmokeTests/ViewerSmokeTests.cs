using Arkive.Core.Assets;
using Arkive.Core.Discovery;
using Arkive.Core.Viewer;
using Arkive.Core.Skills;
using Arkive.Core.Viewer.Shaders;

namespace Arkive.SmokeTests;

internal static class ViewerSmokeTests
{
    internal static IReadOnlyList<SmokeTestCase> Cases { get; } =
    [
        new("parses UModel property text with nested arrays and inline structs", TestPropertyTree),
        new("flattens material parameters along same-named parent materials", TestMaterialDescription),
        new("resolves localized texture pointers without overriding explicit material choices", TestLocalizedTexture),
        new("compiles colour recipes to GLSL and evaluates them identically on the CPU", TestRecipeLanguage),
        new("matches shipped colour recipes to master materials and falls back to stored textures", TestRecipeCatalog),
        new("reads and evaluates a shader map's uniform expressions", TestUniformExpressions),
        new("identifies character shader opacity switches and roughness floors", TestCharacterShader),
        new("separates player preview rigs, detail partners and occlusion overrides", TestCharacterCreator),
        new("declines unsupported global shader programs", TestGlobalShaderCache),
        new("keys shader permutations by their static parameter set", TestStaticParameterSet),
        new("translates pixel shader disassembly to GLSL with D3D register semantics", TestDxbcTranslation),
        new("pairs particle shaders with the factory following each counted list", TestShaderFactories),
        new("resolves group-local shader blobs across skipped shader families", TestShaderGroups),
        new("checks shader registers and component masks, excluding rasterizer inputs", TestShaderSignatures),
        new("distinguishes scene colour samples from scalar depth reads", TestSceneSamples),
        new("reads texture sampling settings from cooked properties", TestTextureProbe),
        new("keys and trims the model viewer cache", TestViewerCache),
        new("rebuilds a viewer scene when any package it read changes", TestPackageStamps),
        new("binds boss and NPC skill stages to the right form and skeleton across packages", TestSkillAnimations),
    ];

    private static void TestCharacterCreator()
    {
        (string Code, string Tag)[] families = [
            ("wr", "warrior"), ("wr_f", "warrior_female"), ("gn", "hunter"), ("gn_f", "hunter_female"),
            ("ft", "fighter"), ("ft_m", "fighter_male"), ("dl", "delain"), ("mg", "magician"),
            ("sp", "specialist"), ("sp_m", "specialist_male"), ("dk", "dragon_human")
        ];
        foreach (var (code, tag) in families)
            Assert(CharacterCreatorStages.ClassTag($"PC_{code}_00_face_sk") == "player_class_" + tag, code);
        Assert(CharacterCreatorStages.ClassTag("mn_kzan_00_sk") == null &&
            CharacterCreatorStages.ClassTag("wp_wgam_arrow_high_sk") == null, "non-player received a creator rig");
        var face = new ModelViewerRequest("file", "pc_wr_f_face", null, 0, 0, 1, "SkeletalMesh", "PC_WR_F_00_FACE_SK");
        string? Partner(string name) => ModelViewerSceneService.DetailPartnerName(face with { ObjectName = name });
        Assert(Partner(face.ObjectName) == "pc_wr_f_00_face_high_sk" &&
            Partner("pc_wr_f_00_face_high_sk") == "pc_wr_f_00_face_sk" &&
            Partner("pc_dl_24_hair_sk") == "pc_dl_24_hair_high_sk", "detail pair");
        Assert(Partner("pc_wr_f_av_001_dress_sk") == null && Partner("mn_cnbg_00_face_sk") == null &&
            ModelViewerSceneService.DetailPartnerName(face with { PartialLook = true }) == null &&
            ModelViewerSceneService.DetailPartnerName(face with { ClassName = "StaticMesh" }) == null, "unrelated model");
        const string prop = "ambientocclusion_occlusionpower";
        LevelProperty Power(float n) => new(prop, "floatproperty", null, 0, BitConverter.GetBytes(n), 0);
        LevelProperty Override(byte flag) => new("boverride_" + prop, "boolproperty", null, 0, [], flag);
        float Read(params LevelProperty[] fields) => ZoneMapSceneBuilder.ReadOcclusionPower(fields, 2);
        Assert(Read(Override(1), Power(.8f)) == .8f && Read(Override(0), Power(.8f)) == 2 &&
            Read(Power(0)) == 0 && Read() == 2 && Read(Power(float.NaN)) == 2 && Read(Power(-1)) == 2 &&
            Read(Power(25)) == 25 && Read(Power(999)) == 32, "invalid occlusion inheritance");
    }

    private static void TestGlobalShaderCache()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("BMSG"u8);
        writer.Write(868); writer.Write(16); writer.Write((byte)4); writer.Write(1);
        var name = "FFXAABlendPixelShader3\0"u8;
        writer.Write(name.Length); writer.Write(name); writer.Write(1); writer.Write(new byte[16]);
        writer.Write((ushort)0); writer.Write(0); writer.Write((ushort)4);
        writer.Write(1); writer.Write(4); writer.Write(5); writer.Write((byte)0x40); writer.Write("DXBC"u8);
        stream.Position = 0;
        Assert(GlobalShaderCache.Read(stream) == null, "unknown program accepted by name");
        stream.SetLength(stream.Length - 1);
        stream.Position = 0;
        Assert(GlobalShaderCache.Read(stream) == null, "truncated program");
        stream.Position = 4; writer.Write(999);
        stream.Position = 0;
        Assert(GlobalShaderCache.Read(stream) == null, "unsupported cache header");
    }

    private static void TestCharacterShader()
    {
        const string atlas = """
            frc r1.w, r3.x
            mul r2.x, r1.w, l(0.125000)
            mul r2.y, r0.z, l(0.125000)
            sample_indexable(texture2d)(float,float,float,float) r1.xyzw, r2.xyxx, t4.xyzw, s5
            """;
        Assert(CharacterShaderLayout.ReadsStateAtlas(atlas, 4) && !CharacterShaderLayout.ReadsStateAtlas(atlas, 5) &&
            !CharacterShaderLayout.ReadsStateAtlas(atlas.Replace("frc ", "mov "), 4) &&
            !CharacterShaderLayout.ReadsStateAtlas(atlas.Replace("0.125000", "0.250000"), 4),
            "wrong state atlas layout");
        const string code = """
            eq r2.y, cb0[41].x, l(0.000000)
            not r3.w, r2.y
            discard_nz r3.w
            movc o0.w, r2.y, r1.w, r2.w
            """;
        Assert(CharacterShaderLayout.SortingSlot(code) == 164 &&
            CharacterShaderLayout.SortingSlot(code.Replace("].x,", "].xxxx,")) == 164 &&
            CharacterShaderLayout.SortingSlot(code.Replace("o0.w", "o0.x")) == null &&
            CharacterShaderLayout.SortingSlot(code + "\n" + code) == null, "ambiguous opacity switch");
        const string floor = """
            max r1.w, r1.w, cb0[1].x
            min r9.z, r1.w, l(1.000000)
            mov r9.xy, r1.xyxx
            mov o2.zw, r9.zzzw
            """;
        Assert(CharacterShaderLayout.RoughnessFloor(floor, 2) == 4 &&
            CharacterShaderLayout.RoughnessFloor(floor, 1) == null &&
            CharacterShaderLayout.RoughnessFloor(floor.Replace("r9.xy", "r9.xz"), 2) == null &&
            CharacterShaderLayout.RoughnessFloor(floor.Replace("o2.zw", "o3.zw"), 2) == null,
            "roughness changed outside the engine prefix or without reaching the surface");
        var animated = new UniformMath(2, new UniformTime(false), new UniformScalarParameter("scale", 1));
        var bound = new UniformAnimation(0, 1, UniformAnimation.Bind(animated, _ => null, _ => 2));
        Assert(UniformExpressionEvaluator.Evaluate(bound.ToExpression(), _ => null, _ => null, 3)[0] == 6,
            "light-only expression lost its bound value");
    }

    private static void TestSkillAnimations()
    {
        var look = new ClassLook("form", new("base", "body"), new Dictionary<string, LookMesh>(),
            [new("form", new("part", "prop"), "slot", "part", "PROP_ANI")])
        {
            AnimSets = [new("base", "base_ani"), new("part", "prop_ani")],
        };
        var sources = SkillAnimationResolver.Candidates(look, "FORM",
            [new("base", "base_ani"), new("part", "prop_ani"), new("alternate", "form_ani")]).ToArray();
        Assert(sources.Select(s => s.Name).SequenceEqual(["form_ani", "base_ani", "prop_ani"]),
            "The socketed set was treated as a body or the selected action's form lost priority.");
        var variant = look with { AnimSets = [new("phase", "phase_evt2_ani")] };
        Assert(SkillAnimationResolver.Candidates(variant, "shared",
                   [new("base", "base_ani"), new("phase", "phase_evt2_ani"), new("phase", "phase_ani")]).First().Name == "phase_ani",
            "A shared mesh or cinematic set overrode the look's own combat animations.");
        var resolver = new SkillAnimationResolver(["root", "hips", "spine", "head"], ["Swing", "Hit", "HIT", "Absent"]);
        static ModelViewerAnimation Clip(string name, int frames = 20) => new(name, "Other", frames, 30, "0000.bin");
        Assert(!resolver.Include(new("prop", "a", ["root", "handle", "tip"], [Clip("Swing"), Clip("Hit")])),
            "A matching name and a shared root cannot animate the body.");
        Assert(resolver.Include(new("form", "b", ["ROOT", "Hips", "Spine"], [Clip("SWING"), Clip("hit", 0)])) &&
               resolver.Missing.SetEquals(["Hit", "Absent"]), "The resolver did not verify the actual form clips.");
        resolver.Include(new("base", "c", ["root", "head", "spine", "hips"], [Clip("Swing"), Clip("hit"), Clip("Idle")]));
        Assert(resolver.Sets.Count == 2 && resolver.Sets[0].Animations.Single().Name == "SWING" &&
               resolver.Sets[1].Animations.Single().Name == "hit" && resolver.Missing.SetEquals(["Absent"]),
            "A fallback lost a clip, changed an earlier stage, or hid missing data.");
        Assert(resolver.Include(new(sources[2].Name, "d", ["root", "hips", "spine"], [Clip("Absent")])) &&
               resolver.Missing.Count == 0, "A socketed part may share the body's animation set.");
        var props = new SkillAnimationResolver(["root", "hips"], ["A", "B"]);
        foreach (var name in new[] { "A", "B" })
            props.Include(new(name, name, ["root", "hips"], [Clip("idle_battle_1"), Clip(name)]), includeIdleReference: true);
        Assert(props.Sets.SelectMany(s => s.Animations).Select(a => a.Name).SequenceEqual(["A", "idle_battle_1", "B"]) &&
               props.Missing.Count == 0, "The prop reference should be optional and included just once.");
    }

    private static void TestPropertyTree()
    {
        const string text = """
            Parent = MaterialInstanceConstant'mat.master_mi'
            ScalarParameterValues[1] =
            {
                ScalarParameterValues[0] =
                {
                    ParameterInfo =
                    ParameterValue = 0.5
                    ParameterName = edge
                }
            }
            Sockets[1] =
            {
                Sockets[0] = { Name=fx_head, Bone=b_head, Offset={ X=1, Y=2 } }
            }
            """;
        var tree = UmodelPropertyTree.Parse(text);
        Assert(UmodelPropertyTree.ParseObjectReference(tree.ChildValue("Parent")) is ("MaterialInstanceConstant", "mat.master_mi", "master_mi"),
            "object references were not parsed");
        var scalar = tree.Elements("ScalarParameterValues").Single();
        Assert(scalar.ChildValue("ParameterName") == "edge" && scalar.ChildValue("ParameterValue") == "0.5",
            "nested array elements were not parsed");
        var socket = tree.Elements("Sockets").Single();
        Assert(socket.ChildValue("Name") == "fx_head" && socket.ChildValue("Bone") == "b_head" &&
               socket.ChildValue("Offset") == "{ X=1, Y=2 }",
            "inline struct fields (including nested braces) were not parsed");
    }

    private static void TestLocalizedTexture()
    {
        var root = Path.Combine(fixtureDirectory, "viewer-localized");
        Write(root, "MaterialInstanceConstant", "body", """
            TextureParameterValues[2] =
            {
                TextureParameterValues[0] =
                {
                    ParameterName = texture_diffuse
                    ParameterValue = None
                }
                TextureParameterValues[1] =
                {
                    ParameterName = texture_normal
                    ParameterValue = None
                }
            }
            """);
        Write(root, "MaterialInstanceConstant", "outfit", """
            Parent = MaterialInstanceConstant'mat.body'
            TextureParameterValues[1] =
            {
                TextureParameterValues[0] =
                {
                    ParameterName = texture_diffuse
                    ParameterValue = Texture2D'tex.custom'
                }
            }
            """);
        var result = MaterialInstanceDescriptionReader.ReadExportFolder(root)["MaterialInstanceConstant'outfit'"];
        Assert(result.UnresolvedTextures is { Count: 1 } pending && pending["texture_normal"] == "body"
            && result.Textures["texture_diffuse"] == "custom", "explicit leaf texture lost or wrong owner");
        UnrealNameEntry[] names = [new(0, "other", 0), new(1, "none", 0)];
        var texture = new AssetCatalogEntry(7, "body_loc_int", "pkg.tex.body_loc_int", "texture2d", AssetKind.Texture, 512, 128);
        var data = new byte[20];
        data[4] = 1;
        data[12] = 7;
        Assert(LocalizedTexture.Destination(names, [texture], data) == texture, "expected a one-based texture export");
        Assert(LocalizedTexture.Destination(names, [texture], data.AsSpan(0, 16)) == null &&
            LocalizedTexture.Destination(names, [texture with { ExportIndex = 6 }], data) == null &&
            LocalizedTexture.Destination(names, [texture with { ClassName = "material" }], data) == null,
            "accepted a truncated redirect, invalid index or non-texture destination");
        data[16] = 1;
        Assert(LocalizedTexture.Destination(names, [texture], data) == null, "unknown redirect layout accepted");
    }

    private static void TestMaterialDescription()
    {
        var root = Path.Combine(fixtureDirectory, "viewer-materials");
        Write(root, "MaterialInstanceConstant", "leaf_mi", """
            Parent = MaterialInstanceConstant'mat.hair_msk'
            VectorParameterValues[1] =
            {
                VectorParameterValues[0] =
                {
                    ParameterValue = { R=0.25, G=0.5, B=0.75, A=1 }
                    ParameterName = haircolor
                }
            }
            """);
        Write(root, "MaterialInstanceConstant", "hair_msk", """
            Parent = Material3'ch.hair_msk'
            ScalarParameterValues[1] =
            {
                ScalarParameterValues[0] =
                {
                    ParameterValue = 2
                    ParameterName = power
                }
            }
            VectorParameterValues[1] =
            {
                VectorParameterValues[0] =
                {
                    ParameterValue = { R=1, G=1, B=1, A=1 }
                    ParameterName = haircolor
                }
            }
            """);
        Write(root, "Material3", "hair_msk", """
            TwoSided = true
            bIsMasked = true
            BlendMode = BLEND_Masked (1)
            OpacityMaskClipValue = 0.001
            CollectedTextureParameters[1] =
            {
                CollectedTextureParameters[0] =
                {
                    Texture = Texture2D'tex.variation'
                    Name = texture_mask_variation
                }
            }
            ReferencedTextures[1] =
            {
                ReferencedTextures[0] = Texture2D'tex.diffuse'
            }
            """);
        var materials = MaterialInstanceDescriptionReader.ReadExportFolder(root);
        var leaf = materials[MaterialInstanceDescriptionReader.Key("MaterialInstanceConstant", "leaf_mi")];
        Assert(leaf.Vectors["mask_variation_visible"] is [1, 1, 1, 1], "an intact part inherited a disabled visibility mask");
        var sprite = Arkive.Core.Particles.ParticleMaterialInfo.Read(["FX_E_AdBa.png", "fx_e_trli.png", "flare.png"], "flare");
        Assert(sprite.TexturePath == "flare.png" && Arkive.Core.Particles.ParticleMaterialInfo.IsEditorLabel("FX_E_AdSi"),
            "a master material's label was used as the sprite");
        Assert(leaf.ParentChain.SequenceEqual(["hair_msk", "hair_msk"]) && leaf.RootMaterial == "hair_msk",
            "a master instance and its same-named base material were not both followed");
        Assert(leaf.Vectors["haircolor"].SequenceEqual([0.25f, 0.5f, 0.75f, 1f]) && leaf.Scalars["power"] == 2,
            "the leaf did not win over parent parameters, or inherited parameters were lost");
        Assert(leaf.TwoSided && leaf.Masked && leaf.OpacityMaskClipValue == 0.001f &&
               leaf.ReferencedTextures!.SequenceEqual(["diffuse"]),
            "base material flags and referenced textures were not read");

        Write(root, "Material3", "wave", """
            ReferencedTextures[2] =
            {
                ReferencedTextures[0] = Texture2D'tex.line'
                ReferencedTextures[1] = Texture2D'tex.noise'
            }
            CollectedTextureParameters[1] =
            {
                CollectedTextureParameters[0] =
                {
                    Texture = Texture2D'tex.noise'
                    Name = noise
                }
            }
            """);
        Write(root, "MaterialInstanceConstant", "wave_inst", """
            Parent = Material3'wave'
            TextureParameterValues[1] =
            {
                TextureParameterValues[0] =
                {
                    ParameterValue = None
                    ParameterName = maintex
                }
            }
            """);
        var key = MaterialInstanceDescriptionReader.Key("MaterialInstanceConstant", "wave_inst");
        Assert(MaterialInstanceDescriptionReader.ReadExportFolder(root, particleDefaults: true)[key].Textures["maintex"] == "line" &&
               !MaterialInstanceDescriptionReader.ReadExportFolder(root)[key].Textures.ContainsKey("maintex"),
            "the particle mask was not recovered or the fallback affected ordinary materials");
        Write(root, "MaterialInstanceConstant", "wave_child", """
            Parent = MaterialInstanceConstant'wave_inst'
            TextureParameterValues[1] =
            {
                TextureParameterValues[0] =
                {
                    ParameterValue = Texture2D'child_texture'
                    ParameterName = MainTex
                }
            }
            """);
        var child = MaterialInstanceDescriptionReader.Key("MaterialInstanceConstant", "wave_child");
        var regional = MaterialInstanceDescriptionReader.ReadExportFolder(root, false,
            new Dictionary<(string, string), string> { [("wave_inst", "maintex")] = "local_texture" });
        Assert(regional[key].Textures["maintex"] == "local_texture" && regional[child].Textures["maintex"] == "child_texture",
            "a regional sampler must participate in ordinary material inheritance");
    }

    private static void Write(string root, string className, string name, string text)
    {
        var directory = Path.Combine(root, "PKG", className);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, name + ".props.txt"), text);
    }

    private static void TestRecipeLanguage()
    {
        var bindings = new Bindings(
            new Dictionary<string, float[]> { ["tint"] = [0.5f, 0.25f, 1f, 1f] },
            new Dictionary<string, float> { ["mix"] = 0.5f },
            ["diffuse"]);
        var defines = new Dictionary<string, string> { ["d"] = "tex('diffuse')", ["base"] = "$d.rgb * vec('tint').rgb" };
        var node = RecipeParser.Parse("lerp($base, vec3(1.0), scalar('mix')) + srgb(0.5) * 0.0 + uv(1).x * 0.0", defines);
        var compiler = new RecipeGlslCompiler(bindings);
        var glsl = compiler.Compile(node, 3);
        Assert(compiler.UsesSecondUv && compiler.Samplers.ContainsKey("diffuse") &&
               compiler.Uniforms.Any(uniform => uniform.Parameter == "tint" && uniform.Value[1] == 0.25f) &&
               glsl.Contains("texture2D(ark_t0, vUv)", StringComparison.Ordinal) && glsl.Contains("ark_vUv1", StringComparison.Ordinal),
            "recipe GLSL did not bind its texture, vector, scalar and second UV set");
        var evaluator = new RecipeEvaluator(bindings, (_, _, _) => [0.8f, 0.4f, 0.2f, 1f]);
        var value = evaluator.Evaluate(node, 0.5f, 0.5f, 3);
        // lerp((0.4, 0.1, 0.2), 1, 0.5)
        Assert(Math.Abs(value[0] - 0.7f) < 1e-5 && Math.Abs(value[1] - 0.55f) < 1e-5 && Math.Abs(value[2] - 0.6f) < 1e-5,
            "CPU evaluation of a recipe disagreed with its definition");
        var refused = false;
        try { RecipeParser.Parse("vec('a').rgbx"); }
        catch (RecipeSyntaxException) { refused = true; }
        Assert(refused, "an invalid swizzle was accepted");
    }

    private static void TestRecipeCatalog()
    {
        var catalog = MaterialRecipeCatalog.LoadEmbedded();
        var hair = Material("npc_hair_fur_msk");
        var plan = catalog.Plan(hair, _ => true);
        Assert(plan.FamilyId == "npc-hair-fur-masked" && plan.Status == MaterialRecipeStatus.Verified && plan.UsesSecondUv,
            "the verified hair recipe did not match its master material");
        var unknown = catalog.Plan(Material("something_new_msk"), _ => true);
        Assert(unknown.Status == MaterialRecipeStatus.Fallback, "an unknown master did not fall back to the stored texture");
        var stored = catalog.Plan(hair, _ => true, storedTextureOnly: true);
        Assert(stored.Status == MaterialRecipeStatus.Fallback, "the stored-texture view used a recipe");

        static MaterialInstanceDescription Material(string root) => new(
            "leaf_mi", "MaterialInstanceConstant", [root], root,
            new Dictionary<string, float>(), new Dictionary<string, float[]>(),
            new Dictionary<string, string> { ["texture_diffuse"] = "leaf_d", ["texture_normal"] = "leaf_n" },
            new Dictionary<string, bool>(), false, true, "BLEND_Masked", 0.001f);
    }

    private static void TestUniformExpressions()
    {
        string[] names =
        [
            "fmaterialuniformexpressionvectorparameter", "fmaterialuniformexpressionscalarparameter",
            "fmaterialuniformexpressionappendvector", "fmaterialuniformexpressionconstant",
            "fmaterialuniformexpressionfoldedmath", "fmaterialuniformexpressionclamp",
            "fmaterialuniformexpressiontextureparameter", "haircolor", "edge", "texture_diffuse",
            "fmaterialuniformexpressionfmod", "fmaterialuniformexpressiontime",
        ];
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            void Name(int index) { writer.Write(index); writer.Write(0); }
            void Color(float r, float g, float b, float a) { writer.Write(r); writer.Write(g); writer.Write(b); writer.Write(a); }
            // Vectors: haircolor, append(constant(0.5), edge)
            writer.Write(2);
            Name(0); Name(7); Color(1, 1, 1, 1);
            Name(2); Name(3); Color(0.5f, 0, 0, 0); writer.Write((byte)1); Name(1); Name(8); writer.Write(0.25f); writer.Write(1);
            // Scalars: clamp(edge * edge, 0.1, 1)
            writer.Write(2);
            Name(5); Name(4); Name(1); Name(8); writer.Write(0.25f); Name(1); Name(8); writer.Write(0.25f); writer.Write((byte)2);
            Name(3); Color(0.1f, 0, 0, 0); writer.Write((byte)1); Name(3); Color(1, 0, 0, 0); writer.Write((byte)1);
            Name(10); Name(11); Name(3); Color(0.5f, 0, 0, 0); writer.Write((byte)1);
            // Textures: texture_diffuse in material texture 3
            writer.Write(1);
            Name(6); Name(9); writer.Write(3);
        }
        stream.Position = 0;
        var reader = new UniformExpressionReader(stream, names);
        var expressions = new ShaderMaterialExpressions(reader.ReadList(), reader.ReadList(), reader.ReadList());
        Assert(expressions.Textures.Single() is UniformTexture { Parameter: "texture_diffuse", TextureIndex: 3 },
            "texture parameter expressions were not read");
        float[]? Vector(string name) => name == "haircolor" ? [0.3f, 0.2f, 0.1f, 1] : null;
        float? Scalar(string name) => name == "edge" ? 0.2f : null;
        var colour = UniformExpressionEvaluator.Evaluate(expressions.Vectors[0], Vector, Scalar);
        var append = UniformExpressionEvaluator.Evaluate(expressions.Vectors[1], Vector, Scalar);
        var clamp = UniformExpressionEvaluator.Evaluate(expressions.Scalars[0], Vector, Scalar);
        var periodic = expressions.Scalars[1];
        var nodes = UniformAnimation.Bind(periodic, Vector, Scalar);
        Assert(UniformExpressionEvaluator.Evaluate(periodic, Vector, Scalar, -1.25f)[0] == -0.25f &&
            nodes.Count == 3 && nodes[2] is { Op: "math", Count: 12, Args: [0, 1] }, "remainder lost its sign or clock");
        Assert(colour.SequenceEqual([0.3f, 0.2f, 0.1f, 1]) && append[0] == 0.5f && Math.Abs(append[1] - 0.2f) < 1e-6 &&
               Math.Abs(clamp[0] - 0.1f) < 1e-6,
            "uniform expressions did not evaluate with the material's parameters");
    }

    private static void TestStaticParameterSet()
    {
        var baseId = Guid.NewGuid().ToByteArray();
        var dyeing = Guid.NewGuid().ToByteArray();
        var masked = Guid.NewGuid().ToByteArray();
        byte[] Set(params (byte[] Expression, int Name, bool Value, bool Override)[] switches)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(baseId);
            writer.Write(switches.Length);
            foreach (var (expression, name, value, overridden) in switches)
            {
                writer.Write(name); writer.Write(0); writer.Write(value ? 1 : 0); writer.Write(overridden ? 1 : 0);
                writer.Write(expression);
            }
            writer.Write(0); writer.Write(0); writer.Write(0);
            writer.Write(11);
            return stream.ToArray();
        }

        // The cache and an instance list the same switches with different name indices (each package has its
        // own name table) and override flags, in any order: the permutation is the same.
        var cache = Set((dyeing, 7, false, false), (masked, 9, true, false));
        var instance = Set((masked, 40, true, true), (dyeing, 31, false, false));
        Assert(StaticParameterSet.TryRead(cache, 0, out var cached, out var end) && end == cache.Length - 4 &&
               BitConverter.ToInt32(cache, end) == 11, "a static parameter set was not read to its end");
        Assert(StaticParameterSet.TryRead(instance, 0, out var used, out _) && used.Key == cached.Key &&
               used.OnSwitches.SequenceEqual([Convert.ToHexString(masked)[..8]]),
            "equal static permutations were keyed differently");
        var other = Set((dyeing, 7, true, true), (masked, 9, true, false));
        Assert(StaticParameterSet.TryRead(other, 0, out var different, out _) && different.Key != cached.Key,
            "a different switch value kept the same permutation key");
        var broken = Set((dyeing, 7, false, false));
        broken[16 + 4 + 8] = 2;
        Assert(!StaticParameterSet.TryRead(broken, 0, out _, out _), "a switch value that is not a boolean was accepted");
    }

    private static void TestDxbcTranslation()
    {
        const string disassembly = """
            //
            // Input signature:
            //
            // Name                 Index   Mask Register SysValue  Format   Used
            // -------------------- ----- ------ -------- -------- ------- ------
            // TEXCOORD                 0   xyzw        4     NONE   float   xy
            //
            ps_5_0
            dcl_globalFlags refactoringAllowed
            dcl_constantbuffer CB0[4], immediateIndexed
            dcl_sampler s0, mode_default
            dcl_resource_texture2d (float,float,float,float) t0
            dcl_resource_texture2d (float,float,float,float) t1
            dcl_input_ps linear v4.xy
            dcl_output o3.xyzw
            dcl_temps 2
            sample_b_indexable(texture2d)(float,float,float,float) r0.xyzw, v4.xyxx, t0.zxyw, s0, l(0.000000)
            lt r1.x, r0.w, l(0.500000)
            discard_nz r1.x
            mad_sat r0.xyz, r0.xyzx, cb0[2].xyzx, -cb0[3].xxxx
            dp3 r1.y, r0.xyzx, l(0.300000, 0.590000, 0.110000, 0.000000)
            if_nz r1.x
              movc r0.xyz, r1.xxxx, l(0,0,0,0), r0.xyzx
            else
              sample_indexable(texture2d)(float,float,float,float) r0.w, v4.xyxx, t1.wxyz, s0
            endif
            mov o3.xyzw, r0.xyzw
            ret
            """;
        var translation = DxbcGlslTranslator.Translate(disassembly, slot => slot == 0, slot => slot == 0);
        var glsl = translation.Function;
        Assert(translation.ConstantBufferSizes[0] == 4 && translation.Outputs.SequenceEqual([3]) &&
               translation.Inputs.Single() is { Semantic: "TEXCOORD", Index: 0, Register: 4 },
            "declarations and signatures were not read");
        Assert(glsl.Contains("ark_srgb(texture(ark_gt0", StringComparison.Ordinal) && glsl.Contains(".zxyw", StringComparison.Ordinal) &&
               glsl.Contains("discard;", StringComparison.Ordinal) && glsl.Contains("clamp(", StringComparison.Ordinal) &&
               glsl.Contains("} else {", StringComparison.Ordinal) && glsl.Contains("ark_cb0[2]", StringComparison.Ordinal) &&
               glsl.Contains("vec4(0.0, 0.0, 0.0, 1.0)", StringComparison.Ordinal) && glsl.Contains("ark_o3.xyzw", StringComparison.Ordinal),
            "the translated GLSL is missing sampling, sRGB, discard, saturate, branching or unbound-texture handling");
        // Bit-field instructions, hexadecimal literals and MSVC infinity spellings appear in game shaders.
        var bits = DxbcGlslTranslator.Translate(
            "ps_5_0\ndcl_temps 2\nbfi r0.x, l(4), l(8), r1.x, r1.y\nmov r0.y, l(0x3c6ef35f)\nmov r0.z, l(-1.#INF00)\nret\n", _ => true);
        Assert(bits.Declarations.Contains("uvec4 ark_bfi(", StringComparison.Ordinal) &&
               bits.Function.Contains("ark_bfi(", StringComparison.Ordinal) &&
               bits.Function.Contains("1013904223u", StringComparison.Ordinal) && bits.Function.Contains("4286578688u", StringComparison.Ordinal),
            "bit-field inserts, hexadecimal literals or infinities were not translated");
        var refused = false;
        try { DxbcGlslTranslator.Translate("ps_5_0\nlds_bogus r0.x, r1.x\n", _ => true); }
        catch (DxbcTranslationException) { refused = true; }
        Assert(refused, "an unknown instruction was translated instead of refused");
    }

    private static void TestShaderSignatures()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("DXBC"u8);
        stream.Position = 24;
        writer.Write(85); writer.Write(1); writer.Write(36);
        writer.Write("ISGN"u8); writer.Write(41); writer.Write(1); writer.Write(8);
        writer.Write(32); writer.Write(1); writer.Write(0); writer.Write(3); writer.Write(2);
        writer.Write(0x030f); writer.Write("TEXCOORD\0"u8);
        var bytes = stream.ToArray();
        var input = DxbcStageSignature.Read(bytes, false)!.Single();
        Assert(input == new DxbcStageParameter("TEXCOORD", 1, 2, 3, 15, 3), "unexpected input signature");
        Assert(DxbcStageSignature.Read(bytes.AsSpan(0, bytes.Length - 1), false) is null, "truncated signature accepted");
        var output = input with { Usage = 12 };
        Assert(DxbcStageSignature.Covers([output], [input, input with { Name = "SV_ISFRONTFACE" }]), "valid inputs rejected");
        Assert(!DxbcStageSignature.Covers([output], [input with { Register = 3 }]), "wrong register accepted");
        Assert(!DxbcStageSignature.Covers([output], [input with { Usage = 7 }]), "unwritten component accepted");
    }

    private static void TestShaderGroups()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        stream.Position = 17;
        writer.Write(3);
        foreach (var type in new[] { 42, 77, 43 })
        {
            WriteNameReference(writer, type);
            writer.Write(1);
            writer.Write(new byte[24]);
            writer.Write(1);
            writer.Write(4);
            writer.Write(4);
            writer.Write(type);
        }
        var offsets = new List<long>();
        var groups = new List<ShaderGroup>();
        var cache = new ShaderCacheExport("", stream.Length, 0, 0, stream.Length);
        ShaderCacheIndex.ReadGroups(stream, cache, 42, 43, offsets, groups, default);
        Assert(groups.Count == 2 && offsets.Count == 2 && groups[1].FirstBlob == 1 &&
               BitConverter.ToInt32(stream.ToArray(), (int)offsets[1] + 8) == 43, "vertex table reused the pixel blob");
        try
        {
            ShaderCacheIndex.ReadGroups(stream, cache with { Size = cache.Size - 1 }, 42, 43, [], [], default);
            Assert(false, "shader blob crossing the export boundary was accepted");
        }
        catch (InvalidDataException) { }
    }

    private static void TestShaderFactories()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(868); writer.Write(16); writer.Write(0L); writer.Write(3);
        var names = new Dictionary<int, string> { [1] = "sprite", [2] = "unused", [3] = "mesh" };
        void Shader(int type, byte id)
        {
            WriteNameReference(writer, type);
            writer.Write(Enumerable.Repeat(id, 16).ToArray());
            WriteNameReference(writer, type);
        }
        writer.Write(2); Shader(42, 1); Shader(43, 2); WriteNameReference(writer, 1);
        writer.Write(0); WriteNameReference(writer, 2);
        writer.Write(1); Shader(42, 3); WriteNameReference(writer, 3);
        var data = stream.ToArray();
        var shaders = ShaderCacheIndex.ReadFactoryShaders(data, 42, names);
        Assert(shaders?.Count == 2 && shaders["sprite"] == string.Concat(Enumerable.Repeat("01", 16)) &&
               shaders["mesh"] == string.Concat(Enumerable.Repeat("03", 16)), "a shader crossed a factory boundary");
        Assert(ShaderCacheIndex.ReadFactoryShaders(data.AsSpan(0, data.Length - 1), 42, names) is null,
            "truncated factory list was accepted");
        // Put the material name just after the scan boundary, with its factory header before it.
        using var chunked = new MemoryStream(new byte[1400]);
        const int nameAt = 514;
        chunked.Position = nameAt - 16 - data.Length;
        chunked.Write(data);
        chunked.Position = 0;
        var buffer = new byte[1280];
        int visited = 0;
        foreach (var (offset, begin, limit, length) in ShaderCacheIndex.MapWindows(chunked, chunked.Length, buffer, 512, default))
        {
            Assert(offset + begin == visited, "A window skipped or repeated shader offsets.");
            visited = (int)offset + limit;
            int at = nameAt - (int)offset;
            if (at < begin || at >= limit) continue;
            var table = ShaderCacheIndex.ReadFactoryShaders(buffer.AsSpan(0, at - 16), 43, names);
            Assert(table?["sprite"] == string.Concat(Enumerable.Repeat("02", 16)) && length > at + 48,
                "Lost the vertex factory table that precedes a material name across a scan boundary.");
        }
        Assert(visited == chunked.Length - 5, "Did not scan to the end of the shader cache.");
        BitConverter.GetBytes(int.MaxValue).CopyTo(data, 20);
        Assert(ShaderCacheIndex.ReadFactoryShaders(data, 42, names) is null, "invalid shader count was accepted");
    }

    private static void TestSceneSamples()
    {
        const string discarded = """
            mad r0.xyzw, cb2[0].xyxy, l(-1.000000, 1.000000, -1.000000, 1.000000), cb2[0].wzwz
            dp2 r1.x, r0.zwzz, r0.zwzz
            add r1.x, r1.x, l(-0.100000)
            lt r1.x, r1.x, l(0.000000)
            discard_nz r1.x
            """;
        Assert(DxbcGlslTranslator.DiscardsZeroOffset(discarded), "Constant zero displacement was not detected");
        Assert(!DxbcGlslTranslator.DiscardsZeroOffset(discarded.Replace("cb2[0].xyxy", "r0.xyxy")), "Variable distortion was removed");
        Assert(!DxbcGlslTranslator.DiscardsZeroOffset(discarded.Replace("discard_nz", "discard_z")), "Reversed discard was ignored");
        var colour = DxbcGlslTranslator.ColourSamples("""
            sample_l r0.y, r0.xyxx, t0.yxzw, s0, l(0)
            sample_b r0.xyz, r0.xyxx, t1.xyzw, s1, l(0)
            sample r0.w, r0.xyxx, t2.xywy, s2
            sample r1.xyzw, r0.xyxx, t3.xxxx, s3
            """);
        Assert(colour.SetEquals([1, 2]), "texture swizzle or destination mask ignored");
        var bindings = DxbcGlslTranslator.SamplerSlots("""
            sample_indexable(texture2d)(float,float,float,float) r0.xyz, r0.xyxx, t4.xyzw, s0
            sample_b_indexable(texture2d)(float,float,float,float) r0.x, r0.xyxx, t1.xyzw, s4, l(0.000000)
            sample_l r0.y, r0.xyxx, t1.yxzw, s2, l(0)
            sample r0.x, r0.xyxx, t1.xyzw, s4
            sample r0.x, r0.xyxx, t1.xyzw, s16
            """);
        Assert(bindings.Count == 2 && bindings[4] is [0] && bindings[1].Order().SequenceEqual(new uint[] { 2, 4 }),
            "texture and sampler registers must be mapped independently");
        const string brdf = """
            sample_indexable(texture2d)(float,float,float,float) r12.xy, r4.xyxx, t6.xyzw, s7
            mul r13.xyz, r5.xyzx, r12.yyyy
            mad r10.xyz, r10.xyzx, r12.xxxx, r13.xyzx
            div r3.w, l(1.000000, 1.000000, 1.000000, 1.000000), r12.y
            add r3.w, r3.w, l(-1.000000)
            """;
        Assert(DxbcGlslTranslator.EnvironmentBrdfSlot(brdf) == 6, "missing environment lookup in lit material");
        Assert(DxbcGlslTranslator.EnvironmentBrdfSlot("""
            sample_indexable(texture2d)(float,float,float,float) r0.yz, r8.xyxx, t10.zxyw, s11
            add r0.x, r0.x, r8.x
            div r0.y, l(1.000000), r0.z
            add r0.y, r0.y, l(-1.000000)
            """) == 10, "packed environment lookup used sampler index or ignored the swizzle");
        Assert(DxbcGlslTranslator.EnvironmentBrdfSlot(brdf.Replace("r13.xyz", "r12.xyz")) is null &&
            DxbcGlslTranslator.EnvironmentBrdfSlot(brdf.Replace("t6.xyzw", "t6.yxzw")) is null &&
            DxbcGlslTranslator.EnvironmentBrdfSlot(brdf.Replace("l(-1.000000)", "l(0.000000)")) is null,
            "an unrelated two-channel sample was treated as an environment lookup");
    }

    private static void TestTextureProbe()
    {
        var names = new[] { "None", "SRGB", "BoolProperty", "CompressionSettings", "ByteProperty", "TextureCompressionSettings", "TC_NormalmapBC5",
            "AddressY", "TextureAddress", "TA_Clamp" }
            .Select((value, index) => new UnrealNameEntry(index, value, 0)).ToArray();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(-1);
            WriteNameReference(writer, 3); WriteNameReference(writer, 4); writer.Write(8); writer.Write(0);
            WriteNameReference(writer, 5); WriteNameReference(writer, 6);
            WriteNameReference(writer, 7); WriteNameReference(writer, 4); writer.Write(8); writer.Write(0);
            WriteNameReference(writer, 8); WriteNameReference(writer, 9);
            WriteNameReference(writer, 1); WriteNameReference(writer, 2); writer.Write(0); writer.Write(0); writer.Write((byte)1);
            WriteNameReference(writer, 0);
        }
        var info = TexturePropertyProbe.Read(stream.ToArray(), names);
        Assert(info.AddressX is null && info.AddressY == "TA_Clamp", "texture axis settings were lost");
        Assert(info.Srgb && info.CompressionSettings == "TC_NormalmapBC5" && !TexturePropertyProbe.SamplesSrgb(info),
            "normal-map compression did not force linear sampling");
        Assert(TexturePropertyProbe.SamplesSrgb(new TextureSamplingInfo(true, "TC_Default", "PF_DXT5")) &&
               !TexturePropertyProbe.SamplesSrgb(new TextureSamplingInfo(false, "TC_Default", "PF_DXT5")),
            "default textures did not follow their SRGB flag");
    }

    private static void TestPackageStamps()
    {
        var root = Path.Combine(Path.GetTempPath(), "arkive-viewer-stamps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var texturePackage = Path.Combine(root, "textures.upk");
            File.WriteAllBytes(texturePackage, [1, 2, 3]);
            var stamp = ModelViewerPackageStamp.Of(texturePackage);
            Assert(stamp.Unchanged, "an untouched package was reported as changed");
            File.WriteAllBytes(texturePackage, [1, 2, 3, 4]);
            File.SetLastWriteTimeUtc(texturePackage, DateTime.UtcNow.AddMinutes(1));
            Assert(!stamp.Unchanged, "a rewritten texture package did not invalidate the scene");
            File.Delete(texturePackage);
            Assert(!stamp.Unchanged, "a removed package did not invalidate the scene");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestViewerCache()
    {
        var root = Path.Combine(fixtureDirectory, "viewer-cache");
        var package = Path.Combine(fixtureDirectory, "viewer-package.upk");
        File.WriteAllBytes(package, new byte[16]);
        var key = ModelViewerCache.Key(package, 5, "mesh_sk", 1);
        File.SetLastWriteTimeUtc(package, DateTime.UtcNow.AddMinutes(1));
        Assert(key != ModelViewerCache.Key(package, 5, "mesh_sk", 1), "the cache key ignored a changed package");
        var moved = ModelViewerCache.Key(package, 5, "mesh_sk", 1);
        Assert(moved == ModelViewerCache.Key(package, 5, "mesh_sk", 1, fixtureDirectory),
            "searching the package's own folder changed the cache key");
        Assert(moved != ModelViewerCache.Key(package, 5, "mesh_sk", 1, Path.Combine(fixtureDirectory, "game", "Packages")),
            "the cache key ignored a different folder for linked packages");
        Assert(ModelViewerEnvironmentService.SkyLabel("lv_dynamicskypack03_02_d") == "Sky 3-2" &&
               ModelViewerEnvironmentService.SkyLabel("lv_auroraskies_04_d") == "Aurora 4" &&
               ModelViewerEnvironmentService.SkyLabel("lv_chaotic_skies_iii_02_d") == "Chaotic III 2" &&
               ModelViewerEnvironmentService.SkyLabel("lv_chaotic_sky_ii_01") == "Chaotic II 1",
            "game skies were not given readable names");
        // UModel's rest pose (a .psk REFSKELT chunk) converts like the animation keys: the root bone's rotation
        // (x, z, y, w) and position (x, z, y) / 100; every other bone is stored conjugated, so (-x, -z, y, w) and (x, z, -y) / 100.
        var psk = new byte[32 + 2 * 120];
        Encoding.ASCII.GetBytes("REFSKELT").CopyTo(psk, 0);
        BinaryPrimitives.WriteInt32LittleEndian(psk.AsSpan(24), 120);
        BinaryPrimitives.WriteInt32LittleEndian(psk.AsSpan(28), 2);
        float[] record = [0.1f, 0.3f, 0.3f, 0.9f, 10f, 20f, 30f];
        foreach (var (bone, name) in new[] { (0, "b_root"), (1, "Bip001-Pelvis") })
        {
            Encoding.ASCII.GetBytes(name).CopyTo(psk, 32 + bone * 120);
            for (var i = 0; i < 4; i++) BinaryPrimitives.WriteSingleLittleEndian(psk.AsSpan(32 + bone * 120 + 76 + i * 4), record[i]);
            for (var i = 0; i < 3; i++) BinaryPrimitives.WriteSingleLittleEndian(psk.AsSpan(32 + bone * 120 + 92 + i * 4), record[4 + i]);
        }
        var rest = ModelViewerAnimationService.ReadRestPose(psk);
        bool Converted(string name, float[] expected) => rest.TryGetValue(name, out var values) &&
            values.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) < 1e-5f);
        Assert(Converted("b_root", [0.1f, 0.3f, 0.3f, 0.9f, 0.1f, 0.3f, 0.2f]) &&
               Converted("bip001-pelvis", [-0.1f, -0.3f, 0.3f, 0.9f, 0.1f, 0.3f, -0.2f]),
            "UModel's rest pose was not converted like the animation keys: " +
            string.Join(" | ", rest.Select(pair => $"{pair.Key} {string.Join(", ", pair.Value)}")));
        var cache = new ModelViewerCache(root, 64L << 20);
        for (var i = 0; i < 3; i++)
        {
            var directory = cache.Prepare($"scene{i}");
            File.WriteAllBytes(Path.Combine(directory, "scene.json"), new byte[30 << 20]);
            Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddMinutes(i));
        }
        var preparing = cache.Prepare("preparing");
        File.WriteAllText(Path.Combine(preparing, "material.mat"), "pending");
        Directory.SetLastWriteTimeUtc(preparing, DateTime.UtcNow.AddMinutes(-10));
        cache.Trim(keepKey: "scene0");
        Assert(File.Exists(Path.Combine(preparing, "material.mat")), "trim evicted an in-progress export");
        Assert(cache.IsReady("scene0") && cache.IsReady("scene2") && !cache.IsReady("scene1") && cache.CurrentBytes() <= 64L << 20,
            "the cache did not evict the least recently used scene while keeping the requested one");

        // Shared sets are evicted one at a time, never a whole shared folder; old leftovers of killed exports are deleted.
        var lighting = Path.Combine(root, "environments", "lighting1");
        var animations = Path.Combine(root, "animations", "set1");
        var leftover = Path.Combine(root, "animations", "export-0123");
        var running = Path.Combine(root, "animations", "export-4567");
        foreach (var (directory, bytes) in new[] { (lighting, 2 << 20), (animations, 10 << 20), (leftover, 40 << 20), (running, 1 << 10) })
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "data.bin"), new byte[bytes]);
        }
        var old = DateTime.UtcNow - ModelViewerCache.LeftoverAge - TimeSpan.FromMinutes(5);
        File.SetLastWriteTimeUtc(Path.Combine(leftover, "data.bin"), old);
        Directory.SetLastWriteTimeUtc(leftover, old);
        Directory.SetLastWriteTimeUtc(animations, DateTime.UtcNow.AddMinutes(-30));
        ModelViewerCache.TouchDirectory(lighting);
        cache.Trim(keepKey: "scene0");
        Assert(!Directory.Exists(leftover) && Directory.Exists(running),
            "the cache did not delete an old leftover export while keeping one still being written");
        Assert(Directory.Exists(lighting) && !Directory.Exists(animations) && Directory.Exists(Path.Combine(root, "animations")),
            "the cache did not evict the oldest shared set alone while keeping the recently used lighting");
        Assert(cache.IsReady("scene0") && cache.IsReady("scene2") && cache.CurrentBytes() <= 64L << 20,
            "the cache did not fit its cap after counting shared sets one at a time");
    }

    private sealed class Bindings(
        IReadOnlyDictionary<string, float[]> vectors,
        IReadOnlyDictionary<string, float> scalars,
        IReadOnlyCollection<string> textures) : IRecipeBindings
    {
        public bool HasTexture(string parameter) => textures.Contains(parameter);
        public float[]? Vector(string parameter) => vectors.GetValueOrDefault(parameter);
        public float? Scalar(string parameter) => scalars.TryGetValue(parameter, out var value) ? value : null;
        public bool? Switch(string parameter) => null;
    }
}
