using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Windows;
using Arkive.App;
using Arkive.Core.Archives;
using Arkive.Core.BossAttacks;
using Arkive.Core.Discovery;
using Arkive.Core.Particles;
using Arkive.Core.Skills;
using Arkive.Core.Textures;
using Arkive.Core.Viewer;
using Arkive.Core.Viewer.Shaders;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static class ParticlePreviewChecks
{
    private static void CheckBossParticleFallbacks()
    {
        const string roar = "FX_MN_BOSS_02.RPAT.Par_V_RPAT_Voice_02";
        Program.Check(BossParticleFallbacks.Lookup("mn_rpat_00", 538600, roar.ToLowerInvariant()) is
                { Asset: "FX_MN_BOSS_02.RPAT.Par_M_RPAT_Voice_01", Skill: 538919 } &&
            BossParticleFallbacks.Lookup("MN_RPAT_00", 538600, roar.Replace(".RPAT.", ".")) == null &&
            BossParticleFallbacks.Lookup("MN_RPAT_00", 538600, roar.Replace(".RPAT.", ".RRAT.")) == null &&
            BossParticleFallbacks.Lookup("MN_RPAT_00", 538601, roar) == null &&
            BossParticleFallbacks.Lookup("MN_RPAT_01", 538600, roar) == null,
            "A substitute crossed an action, skill or package group.");

        var floor = BossParticleFallbacks.Lookup("MN_TSLC_03", 4242568, "FX_MN_TSLC_03_Z.Par_Z_TSLC_Sk15_01")
            ?? throw new InvalidOperationException("Akkan's breath has no ground fallback.");
        foreach (var y in new[] { -400, 400 })
        {
            var lane = new BossHitArea(BossAreaShape.Rectangle, 1800, 0, 800, 0, y, 0, 0);
            var hit = new BossAttackEvent("hit", 0, 0) { Hit = new BossHit(1, 1, BossHitKind.Damage, 1, 0, lane, 0) };
            var stage = new BossAttackStage(0, "lane", 1, null, [hit]);
            float[] authored = [600, y + 400, 15];
            Program.Check(floor.PlaybackOffset(authored, stage) is [900, var centre, 15] && centre == y &&
                authored[1] == y + 400 && floor.PlaybackOffset(authored, null) == authored &&
                floor.PlaybackOffset([0, y, 0], stage) is [0, var unchanged, 0] && unchanged == y,
                "A breath substitute missed its lane or moved an unconfirmed cue.");
        }

        var look = new ClassLook("MN_Test", null, new Dictionary<string, LookMesh>(), []);
        var mesh = new LookMesh("MN_Test", "WP_Test_SK");
        SkillActionNotify Hand(string socket) => new("PlaySkeletalMesh", 0, 1, null, null, null, [])
        {
            Mount = (new LookWeapon("Blade", mesh, socket, "MN_Test", socket + "_Ani") { BattleSocket = socket }, "Cast")
        };
        var clip = new SkillActionNotify("Anim", 0, 1, null, "Cast", null, []);
        var pair = new SkillActionStage("pair", 1, 1, [clip, Hand("WP_2"), Hand("WP_1")]);
        var cut = pair with { Notifies = [clip, Hand("WP_1"), Hand("WP_2") with { Duration = .5f }] };
        var equipped = SkillPreviewService.WithActionWeapons(look, "MN_Test", [pair, pair]);
        Program.Check(equipped.Weapons is [{ BattleSocket: "WP_1" }, { BattleSocket: "WP_2" }] &&
            SkillPreviewService.WithActionWeapons(look, "MN_Test", [pair, cut]) == look &&
            SkillPreviewService.WithActionWeapons(look, "MN_Other", [pair]) == look &&
            SkillPreviewService.WithActionWeapons(equipped, "MN_Test", [pair]) == equipped,
            "A pair of action props was missing, doubled or left visible outside its timeline.");
    }

    private static void CheckDecalParent()
    {
        var decal = new MaterialInstanceDescription("mark", "MaterialInstanceConstant", [], "mark",
            new Dictionary<string, float> { ["tile"] = 3 }, new Dictionary<string, float[]>(),
            new Dictionary<string, string> { ["decal"] = "stamp" }, new Dictionary<string, bool>(), false, false, "", .33f);
        var source = decal with { ParentChain = ["line"], RootMaterial = "line", BlendMode = "BLEND_Translucent",
            Scalars = new Dictionary<string, float> { ["Tile"] = 1, ["amount"] = .25f },
            Textures = new Dictionary<string, string> { ["Decal"] = "base", ["noise"] = "clouds" } };
        var resolved = ParticleShaderCache.CompleteChain(decal, source);
        if (resolved.RootMaterial != "line" || resolved.BlendMode != "BLEND_Translucent" ||
            resolved.Scalars["TILE"] != 3 || resolved.Scalars["amount"] != .25f ||
            resolved.Textures["Decal"] != "stamp" || resolved.Textures["noise"] != "clouds" ||
            ParticleShaderCache.CompleteChain(source, source with { ParentChain = ["spot", "line"] }) != source ||
            ParticleShaderCache.CompleteChain(decal, source with { Name = "other" }) != decal)
            throw new InvalidOperationException("Particle material inheritance lost a binding or crossed a different parent.");
    }

    private static void CheckParticleLimits()
    {
        DxbcStageParameter[] layout = [new("BLENDWEIGHT", 0, 0, 0, 0, 0)];
        var beam = new NativeParticleGroup("beam", "fparticlebeamtrailvertexfactory", [], -1,
            new float[NativeParticleGroup.MaxBeamWords + NativeParticleGroup.Stride], [], 0, [1, 0, 0], [0, 1, 0],
            0, [0, 0], [1, 1], false);
        var sprite = beam with { Factory = "fparticlevertexfactory" };
        Program.Check((beam with { SimulatedCount = 256 * 129 }).Supported(layout) && !beam.Supported(layout) &&
            (sprite with { SimulatedCount = CascadeEmitter.Limit }).Supported(layout) &&
            !(sprite with { SimulatedCount = CascadeEmitter.Limit + 1 }).Supported(layout),
            "Expanded beam points and live particles must have separate bounds.");

        var pair = sprite with { Instances = new float[2 * NativeParticleGroup.Stride] };
        pair.Instances[NativeParticleGroup.Stride + 7] = .25f;
        DxbcStageParameter[] position = [new("POSITION", 0, 0, 0, 0, 0)];
        var vertices = Enumerable.Repeat(Vector4.One, 12).ToArray();
        pair.WriteSprites(Matrix4x4.Identity, position, Vector3.Zero, vertices, sceneColour: true);
        Program.Check(vertices.Take(6).All(v => v == Vector4.Zero) && vertices.Skip(6).All(v => v.W == 1),
            "A fully faded screen copy must not cover earlier effects or suppress a live neighbour.");
        pair.WriteSprites(Matrix4x4.Identity, position, Vector3.Zero, vertices);
        Program.Check(vertices.All(v => v.W == 1), "Additive shaders may emit light at zero coverage.");
        pair.Instances[4] = -.5f;
        pair.Instances[5] = 3;
        pair.Instances[7] = .9f;
        DxbcStageParameter[] colour = [new("TEXCOORD", 1, 0, 0, 0, 0)];
        pair.WriteSprites(Matrix4x4.Identity, colour, Vector3.Zero, vertices, additive: true);
        Program.Check(vertices.Take(6).All(v => v == new Vector4(0, 3, 0, .9f)),
            "Negative additive tints must not darken the scene or clip HDR highlights.");
        pair.WriteSprites(Matrix4x4.Identity, colour, Vector3.Zero, vertices);
        Program.Check(vertices[0].X == -.5f, "Other passes retain signed tint inputs.");
    }

    private static void CheckGroundProjection()
    {
        var field = new ArenaHeightField();
        Vector3[] ledge = [new(1,0,-5), new(15,0,-5), new(15,0,5), new(1,0,5)];
        ushort[] faces = [0,1,2,2,3,0];
        field.Add(ledge, faces, Matrix4x4.CreateTranslation(0,-4,0), false, default);
        Program.Check(field.PlatformHeight() == null, "An unrelated lower storey counted as the arena.");
        var distant = new ArenaHeightField();
        distant.Add(ledge, faces, Matrix4x4.CreateTranslation(9,.02f,0), false, default);
        Program.Check(distant.PlatformHeight() == null && distant.PlatformHeight(8) is > .01f and < .03f,
            "A giant's platform was not sampled in front of the off-edge spawn.");
        field.Add(ledge, faces, Matrix4x4.CreateTranslation(0,-.18f,0), false, default);
        Program.Check(field.PlatformHeight() is > -.19f and < -.17f, "Platform beside the boss was missed.");
        float[] matrix = [.01f, 0, 0, 0, 0, .01f, 0, 0, 0, 0, .01f, 0, 3, 0, -2, 1];
        var data = new float[NativeParticleGroup.Stride * 2];
        var sprite = new NativeParticleGroup("ground", "fparticlevertexfactory", matrix, -1, data, [],
            2, [1, 0, 0], [0, 0, 1], 0, [], [1, 1], false);
        var strip = sprite with { Alignment = 4, Factory = "fparticleoffsetcentervertexfactory", Pivot = [0, .5f] };
        DxbcStageParameter[] weights = [new("BLENDWEIGHT", 0, 0, 3, 3, 3)];
        var corners = new Vector4[12];
        var camera = Matrix4x4.CreateRotationY(.71f) * Matrix4x4.CreateRotationX(-.32f);
        data[16] = 20; // Across U, not V. The second instance is travelling in the opposite direction.
        data[NativeParticleGroup.Stride + 16] = -20;
        strip.WriteSprites(camera, weights, Vector3.Zero, corners);
        Program.Check(Math.Abs(corners[0].X - MathF.PI / 2) < .0001f && Math.Abs(corners[6].X + MathF.PI / 2) < .0001f &&
            strip.VertexConstants(camera)[16] == new Vector4(.5f, 1, 0, 0), "Locked velocity strips lost their direction or end pivot.");
        data[16] = 0;
        data[17] = 8; // Perpendicular to the plane. Preserve the authored spin.
        data[3] = .43f;
        strip.WriteSprites(camera, weights, Vector3.Zero, corners);
        Program.Check(corners[0].X == -.43f, "A stationary planar strip must retain its rotation.");
        Array.Clear(data);
        var decal = sprite with { Factory = "flocaldecalvertexfactory", Lift = .5f };
        Program.Check(sprite.GroundPlane() == 0 && decal.GroundPlane() == .005f, "Ground plane lost decal lift.");
        Program.Check((sprite with { Alignment = 0 }).GroundPlane() == null &&
            (sprite with { MeshIndex = 0 }).GroundPlane() == null &&
            (decal with { V = [0, 1, 0] }).GroundPlane() == null &&
            (sprite with { Factory = "fparticlebeamtrailvertexfactory" }).GroundPlane() == null,
            "Billboards, meshes, vertical decals and trails must stay in world space.");
        data[15] = 1;
        Program.Check(sprite.GroundPlane() == null, "A camera offset must not be projected.");
        data[15] = 0;
        data[1] = 10;
        Program.Check(decal.GroundPlane() == null, "Mixed-height decals must not share a projection.");
        data[NativeParticleGroup.Stride + 1] = 10;
        Program.Check(sprite.GroundPlane() == null && decal.GroundPlane() is > .104f and < .106f,
            "An elevated sprite is not a floor decal.");
        var masked = sprite with { Fan = new Vector4(3, -2, 0, 5 * MathF.PI / 6) };
        Program.Check(masked.GroundPlane() is > .099f and < .101f, "A masked wave missed its authored ground offset.");
        matrix[13] = 3;
        Program.Check(decal.GroundPlane() == null && masked.GroundPlane() == null, "Elevated effects must not project onto the arena.");
    }

    private static void CheckArenaWarnings(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "projection")).FullName;
        using (var data = new BinaryWriter(File.Create(Path.Combine(folder, ZoneMapScene.DataFileName))))
        {
            foreach (float value in new float[] { -1,0,-1, 1,0,-1, 1,0,1, -1,0,1 }) data.Write(value);
            for (int i = 0; i < 4; i++) data.Write(0);
            foreach (ushort index in new ushort[] { 0,2,1, 0,3,2 }) data.Write(index);
            foreach (var (x, y, z) in new[] { (0, .12f, 0), (3, .12f, 0), (-3, .12f, 0), (0, .12f, 3), (0, 1.2f, 3) })
                foreach (float value in new float[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, x,y,z,1 }) data.Write(value);
            // Four extra placements in one batch. Reflect X for the right
            // column, turn the upper row away from the camera by flipping Y.
            foreach (var z in new[] { -2, 2 })
                foreach (var x in new[] { -2, 2 })
                    foreach (float value in new float[] { -x/2,0,0,0, 0,z/2,0,0, 0,0,1,0, x,0,z,1 }) data.Write(value);
        }
        Directory.CreateDirectory(Path.Combine(folder, "t"));
        // RGB565 grey matches the stone's 0.3 sRGB tint. A non-block-aligned top mip
        // reproduces the D3D11 upload failure seen with 853 x 682 scenery.
        var block = new byte[] { 0x69,0x4a,0,0,0,0,0,0 };
        File.WriteAllBytes(Path.Combine(folder, "t", "odd.dds"), DdsBlockCompressedWriter.Build(5, 3,
            NativeTextureFormats.Dxt1.DdsFormat, [block.Concat(block).ToArray(), block, block]));
        var map = new ZoneMapScene(ZoneMapScene.CurrentVersion, "test", [0,0,0], 10,
            [new ZoneSceneMesh("tile", new(0,4), null, new(48,4), new(64,6), [new(0,6,0)], ["stone"])],
            [new ZoneSceneTexture("odd", "t/odd.dds", "DXT1", 5, 3, [.3f,.3f,.3f])],
            [new ZoneSceneMaterial("stone", 0, [1,1,1], -1, [0,0,0], 1, false, [.3f,.3f,.3f])],
            [new ZoneSceneBatch(0, [0], new(76,5))], [],
            [new ZoneSceneEnvironment("test", [0,0,0], [-10,-10,-10], [10,10,10], [0,-1,0], [1,1,1], 1, [.5f,.5f,.5f],
                [0,0,0], 0,0,0,0, null, [0,0,0], [1,1,1], [1,1,1], 0)], 0,5,0);
        using var source = new NativeSceneSource("{\"materials\":[]}", folder);
        using var renderer = new NativeParticleRenderer(null, folder, true, source, new(map, folder, new BossPlacement(1, 1, default)));
        var assets = new ParticleEditorAssets(new Dictionary<string, ParticleEditorTexture>(), new Dictionary<string, string>());
        var frame = new NativeParticleFrame([1,0,0,0, 0,0,1,0, 0,-1,0,0, 0,0,-10,1],
            [2,0,0,0, 0,2,0,0, 0,0,-1.02f,-1, 0,0,-2.02f,0], 1,0, [], [],0,100,100,null,null);
        byte[] Draw(params NativeOverlay[] warnings)
        {
            var pixels = new byte[100 * 100 * 4];
            var scene = new NativeSceneFrame(0, [0,0,0], [], [], [], warnings, [],
                new(0,0,0, [0,1,0], [1,1,1], null, null));
            var result = renderer.Draw(frame with { Scene = scene }, assets, CancellationToken.None, pixels);
            Program.Check(result.ArenaFloor == true, "Missing test arena floor.");
            return pixels;
        }
        var plain = Draw();
        var fan = Draw(new NativeOverlay(NativeOverlay.Ground, [0,0,1,0, 5,1,MathF.PI*.8f,0, 1,0,0,1, .6f,0,0,0]));
        int Change(byte[] image, int x, int z) => Math.Abs(image[(z * 100 + x) * 4] - plain[(z * 100 + x) * 4]);
        Program.Check(Change(fan,80,50) > 30 && Change(fan,20,50) < 5 && Change(fan,50,50) < 5 &&
            Change(fan,65,50) < 5 && Change(fan,50,80) < 5, "Arena fan crossed a gap, obstacle or safe sector.");
        var strip = Draw(new NativeOverlay(NativeOverlay.Ground, [-4,0,1,0, 8,0,.5f,1, 1,0,0,1, 0,.6f,.8f,0]));
        Program.Check(Change(strip,20,50) > 30 && Change(strip,50,50) > 30 && Change(strip,80,50) < 5 &&
            Change(strip,20,58) < 5 && Change(strip,35,50) < 5, "Arena rectangle lost its width, gaps or progress.");
        var ring = Draw(new NativeOverlay(NativeOverlay.Ground, [0,0,1,0, 4,2,MathF.PI,0, 1,0,0,1, .6f,0,0,0]));
        Program.Check(Change(ring,20,50) > 30 && Change(ring,80,50) > 30 && Change(ring,50,50) < 5 &&
            Change(ring,50,80) < 5, "Arena ring must leave its centre and raised obstacles clear.");

        byte[] Faces(bool cull)
        {
            var panels = map with
            {
                Materials = [map.Materials[0] with { CullBackFaces = cull, Emissive = 0, EmissiveColour = [5,0,0] }],
                Batches = [new ZoneSceneBatch(0, [0], new(76 + 5 * 64, 4))]
            };
            using var pass = new NativeParticleRenderer(null, folder, true, source, new(panels, folder, new BossPlacement(1, 1, default)));
            var pixels = new byte[100 * 100 * 4];
            var scene = new NativeSceneFrame(0, [0,0,0], [], [], [], [], [], new(0,0,0, [0,1,0], [1,1,1], null, null));
            Program.Check(pass.Draw(frame with { Scene = scene }, assets, CancellationToken.None, pixels).Composed,
                "Arena panel test did not compose.");
            return pixels;
        }
        var both = Faces(false);
        var single = Faces(true);
        foreach (var x in new[] { 30, 70 })
        {
            int front = (70 * 100 + x) * 4, back = (30 * 100 + x) * 4;
            Program.Check(both[back] > single[back] + 40 && both[front] > 80 && Math.Abs(both[front] - single[front]) < 5,
                $"Incorrect arena panel visibility at X={x}, front {both[front]}/{single[front]}, back {both[back]}/{single[back]}.");
        }
    }

    private static void CheckGameProbe(string root)
    {
        // Each D3D face has a distinct green value, and each mip a distinct red value.
        var data = new byte[GameEnvironmentCube.Length];
        int offset = 0;
        for (int face = 0; face < 6; face++)
            for (int mip = 0; mip < GameEnvironmentCube.Levels; mip++)
            {
                int side = GameEnvironmentCube.Size >> mip;
                for (int pixel = 0; pixel < side * side; pixel++)
                {
                    data[offset++] = (byte)(20 * mip);
                    data[offset++] = (byte)(10 * face);
                    data[offset++] = 64;
                    data[offset++] = 85;
                }
            }
        using var source = new NativeSceneSource("{\"materials\":[]}", root);
        using var renderer = new NativeParticleRenderer(null, root, true, source);
        var assets = new ParticleEditorAssets(new Dictionary<string, ParticleEditorTexture>(), new Dictionary<string, string>());
        var frame = new NativeParticleFrame([1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,-10,1],
            [2,0,0,0, 0,2,0,0, 0,0,-1.02f,-1, 0,0,-2.02f,0], 1,0, [], [],0,32,32,null,null);
        (byte R, byte G, byte B) Sample(float blur, float? rotation)
        {
            var probe = rotation is float angle ? new NativeProbe(5, 128, 768, [angle,1,0,1,0,0], data) : null;
            var light = new NativeLighting(3, 1, blur, [0,1,0], [0,0,0], probe, null) { Grade = new(0, 1, 0) };
            var scene = new NativeSceneFrame(0, [0,0,0], [], [], [], [], [], light);
            var pixels = new byte[32 * 32 * 4];
            var result = renderer.Draw(frame with { Scene = scene }, assets, CancellationToken.None, pixels);
            Program.Check(result.Composed, "Native game cubemap did not render.");
            int centre = (16 * 32 + 16) * 4;
            return (pixels[centre], pixels[centre + 1], pixels[centre + 2]);
        }
        var sharp = Sample(0, 0);
        var rough = Sample(1, null);
        var middle = Sample(.5f, null);
        var turned = Sample(0, MathF.PI);
        Program.Check(sharp is (0, >= 166 and <= 169, >= 186 and <= 190) &&
            rough.R is >= 228 and <= 231 && middle.R is >= 166 and <= 169 &&
            turned.G is >= 150 and <= 153 && Sample(0, 0) == sharp,
            $"Wrong RGBM, orientation or mip filtering. {sharp}, {rough}, {middle}, {turned}");
    }

    private static void CheckStudioBloom()
    {
        D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.None, [FeatureLevel.Level_11_0],
            out var device, out _, out var context).CheckError();
        using (device)
        using (context)
        using (var compositor = new NativeSceneCompositor(device, context))
        {
            const int size = 32, centre = 16 * size + 16;
            using var scene = device.CreateTexture2D(Format.R32G32B32A32_Float, size, size, mipLevels: 1, bindFlags: BindFlags.ShaderResource);
            using var view = device.CreateShaderResourceView(scene);
            using var effects = device.CreateTexture2D(Format.R32G32B32A32_Float, size, size, mipLevels: 1, bindFlags: BindFlags.ShaderResource);
            var pixels = new byte[size * size * 4];
            var model = Enumerable.Repeat(Vector4.UnitW, size * size).ToArray();
            var overlay = new Vector4[model.Length];
            int Halo(float blue, float cover, bool studio)
            {
                model[centre] = new(0, 0, blue, 1);
                overlay[centre] = new(0, 0, 0, cover);
                context.UpdateSubresource(model, scene, 0, size * 16);
                context.UpdateSubresource(overlay, effects, 0, size * 16);
                compositor.Draw(effects, view, size, size, pixels, null, null, null, null, 0, -1, false, studio);
                return pixels[(centre + 1) * 4 + 2];
            }
            Program.Check(Halo(8, 0, true) > 0 && Halo(.1f, 0, true) == 0 && Halo(8, 1, true) == 0 && Halo(8, 0, false) == 0,
                "Studio bloom must include visible HDR model highlights only.");
            using var adjustments = device.CreateBuffer<Vector4>([new(2, 0, 0, 1)], BindFlags.ConstantBuffer);
            Halo(8, 0, true);
            compositor.Draw(effects, view, size, size, pixels, null, null, null, null, 0, -1, false, true,
                adjustments: adjustments);
            Program.Check(pixels[centre * 4] > 0 && pixels[centre * 4] == pixels[centre * 4 + 2] &&
                pixels[(centre + 1) * 4 + 2] == 0, "Zero saturation and disabled bloom must affect the model.");
            // With bloom off the compositor must not sample a bright pass from the previous frame.
            var suppressed = pixels.ToArray();
            Halo(8, 0, true);
            compositor.Draw(effects, view, size, size, pixels, null, null, null, null, 0, -1, false, true,
                adjustments: adjustments, enableBloom: false);
            Program.Check(pixels.SequenceEqual(suppressed), "Disabled bloom reused a previous halo.");
            using var warp = device.CreateTexture2D(Format.R32G32B32A32_Float, size, size, mipLevels: 1, bindFlags: BindFlags.ShaderResource);
            using var offsets = device.CreateShaderResourceView(warp);
            var displacement = new Vector4[model.Length];
            displacement[centre] = new(1f/255, 0, 0, 0);
            context.UpdateSubresource(displacement, warp, 0, size * 16);
            model[centre + 1] = Vector4.Zero;
            context.UpdateSubresource(model, scene, 0, size * 16);
            compositor.Draw(effects, view, size, size, pixels, offsets, null, null, null, 0, -1, false, false, enableBloom: false);
            Program.Check(pixels[centre * 4 + 3] == 0, "Distortion left coverage at the old silhouette.");
            int Green(float alpha)
            {
                model[centre] = Vector4.UnitW;
                overlay[centre] = new(8, 1.4f, .08f, alpha);
                context.UpdateSubresource(model, scene, 0, size * 16);
                context.UpdateSubresource(overlay, effects, 0, size * 16);
                compositor.Draw(effects, view, size, size, pixels, null, null, null, null, 0, -1, false, false, enableBloom: false);
                return pixels[centre * 4 + 1];
            }
            Program.Check(Green(0) < 130 && Green(1) > 210 && pixels[centre * 4 + 2] < 100,
                "Bright opaque cores should roll off by channel without whitening additive light or lifting blue.");
            model[centre + 1] = Vector4.UnitW;
            Halo(.4f, 0, false);
            Array.Fill(pixels, (byte)0xab);
            compositor.Draw(effects, view, size, size, pixels, null, null, null, null, 0, -1, true, false, true);
            Program.Check(pixels[((size/4)*(size/2)+size/4)*4+2] is >= 85 and <= 94 && pixels[size*size] == 0xab &&
                Halo(.1f, 0, true) == 0, "Resolve four linear samples to one display pixel and restore normal output on resize.");
        }
    }

    private static void CheckArenaParticles()
    {
        static ParticleTableModel Constant(float value) => new([value, value, value], 1, 1, 1, 0, null);
        var sprite = new ParticleEmitterModel(1, "mist", true, "mist", null,
        [
            new("particlemodulerequired", "required", new Dictionary<string, object>
                { ["emitterloops"] = 0, ["screenalignment"] = "psa_velocity" }),
            new("particlemodulespawn", "spawn", new Dictionary<string, object> { ["rate"] = Constant(12) }),
            new("particlemodulelifetime", "life", new Dictionary<string, object> { ["lifetime"] = Constant(1) }),
            new("particlemoduleorientationaxislock", "lock", new Dictionary<string, object> { ["lockaxisflags"] = "epal_z" })
        ]);
        var leaf = sprite with
        {
            Index = 2, Material = "leaf", Mesh = "leaf",
            Modules = [.. sprite.Modules.Take(3), new("particlemoduletypedatamesh", "mesh", new Dictionary<string, object>())]
        };
        var mesh = new NativeParticleMesh(new float[60], [0, 1, 2]);
        mesh.Validate();
        var anchor = Matrix4x4.CreateTranslation(1, 2, -3);
        var mist = new ArenaEmitter(CascadeProgram.Compile(sprite)!, sprite, "arena/mist", anchor, 42, 1, .5f, 20);
        var foliage = new ArenaEmitter(CascadeProgram.Compile(leaf)!, leaf, "arena/leaf", anchor, 43, -1, 1, 0, mesh);
        var shader = new ParticleShader("id", "", "", new Dictionary<string, float[]>(),
            new Dictionary<string, string>(), [], 0);
        var set = new ParticleShaderSet("test", true, "BLEND_Translucent", true,
            new Dictionary<string, string> { ["fparticlevertexfactory"] = "id", ["flocalvertexfactory"] = "id" },
            new Dictionary<string, ParticleShader> { ["id"] = shader }, []);
        var texture = new ParticleEditorTexture(null, "translucent") { Shader = set };
        var backdrop = new NativeArenaParticles(new([mist, foliage],
            new Dictionary<string, ParticleEditorTexture> { [mist.Material] = texture, [foliage.Material] = texture }));
        float[] identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        var beam = sprite with { Modules =
        [
            new("particlemodulerequired", "required", new Dictionary<string, object>
            {
                ["screenalignment"] = "psa_velocity", ["buselocalspace"] = true,
                ["boffsetcenter"] = true, ["offsetcentery"] = 1f
            }),
            sprite.Modules[1], sprite.Modules[2],
            new("particlemoduleorientationaxislock", "lock", new Dictionary<string, object> { ["lockaxisflags"] = "epal_x" }),
            new("particlemodulevelocity", "motion", new Dictionary<string, object>
                { ["startvelocity"] = new ParticleTableModel([0,10,10,0,0,10,0,0], 3, 3, 0, 0, null) })
        ] };
        var end = mist with { Program = CascadeProgram.Compile(beam)!, Model = beam };
        Program.Check(NativeArenaParticles.MakeGroup(end, set) is { Alignment: 4, U: [1,0,0], V: [0,1,0] },
            "An upright velocity strip must include the local travel direction in its plane.");
        var pivot = set with { Factories = new Dictionary<string, string>
        {
            ["fparticledynamicparametervertexfactory"] = "id",
            ["fparticleoffsetcenterdynamicparametervertexfactory"] = "id"
        }};
        Program.Check(NativeArenaParticles.MakeGroup(end, pivot)?.Factory == "fparticleoffsetcenterdynamicparametervertexfactory",
            "A dynamic input with defaults must still preserve the emitter pivot.");
        var surface = new ParticleShader("id", "", "ark_o2.xy = a; ark_o3.rgb = b;", shader.ConstantBuffers,
            shader.Samplers, [], 0);
        var solid = set with
        {
            BlendMode = "BLEND_Masked", Shaders = new Dictionary<string, ParticleShader> { ["id"] = surface }
        };
        var readsScene = solid with { Shaders = new Dictionary<string, ParticleShader>
        {
            ["id"] = surface with { Samplers = new Dictionary<string, string> { ["ark_gt0"] = "scene:depth" } }
        }};
        Program.Check(NativeArenaParticles.MakeGroup(foliage, solid) != null &&
            NativeArenaParticles.MakeGroup(foliage, solid with { BlendMode = "BLEND_Opaque" }) != null &&
            NativeArenaParticles.MakeGroup(mist, solid) == null && NativeArenaParticles.MakeGroup(foliage, readsScene) == null &&
            NativeArenaParticles.MakeGroup(foliage, set with { BlendMode = "BLEND_Masked" }) == null,
            "The scenery pass only accepts lit, depth-writing meshes that can run before the scene resolve.");
        var attack = NativeArenaParticles.MakeGroup(mist, set)! with { Material = "attack" };
        var frame = new NativeParticleFrame(identity, identity, 1, 2, [attack], [new([], [])], 0, 64, 64, null, null);
        var tex = new Dictionary<string, string> { ["ark_gt0"] = "noise" };
        var glow = shader with { Function = "ark_o0 = colour;", Samplers = tex };
        var offset = shader with
        {
            Function = "ark_o0 = texture(ark_gt0,uv);", Samplers = tex, ZeroOffset = false,
            ConstantBuffers = new Dictionary<string, float[]> { ["ark_cb0"] = [4, 1, 1, 1] },
            TimeRates = [2, 0, 0, 0]
        };
        NativeArenaParticles Haze(ParticleShader colour, ParticleShader distortion)
        {
            var pair = set with
            {
                BlendMode = "BLEND_Additive",
                DistortionFactories = new Dictionary<string, string> { ["fparticlevertexfactory"] = "warp" },
                Shaders = new Dictionary<string, ParticleShader> { ["id"] = colour, ["warp"] = distortion }
            };
            return new(new([mist], new Dictionary<string, ParticleEditorTexture>
                { [mist.Material] = texture with { Shader = pair } }));
        }
        var haze = Haze(glow, offset);
        const string warp = "distort:fparticlevertexfactory";
        Program.Check(haze.Shaders is [(_, warp)] && haze.AddTo(frame, default).Groups is
            [{ Material: "attack" }, { Factory: warp, Constants: [9, 1, 1, 1] }],
            "Heat haze drew the unmasked additive rectangle or used the colour pass constants.");
        var refracted = Haze(glow with { Function = offset.Function }, offset).AddTo(frame, default);
        Program.Check(refracted.Groups is [_, { Factory: "fparticlevertexfactory", Constants.Length: 0 },
            { Factory: warp, Constants.Length: 4 }] &&
            ReferenceEquals(refracted.Groups[1].Instances, refracted.Groups[2].Instances) &&
            Haze(glow, offset with { ZeroOffset = true }).AddTo(frame, default).Groups is
                [_, { Factory: "fparticlevertexfactory" }],
            "Tinted refraction needs two programs sharing a simulation. Inert offsets should leave the colour pass alone.");
        var first = backdrop.AddTo(frame, default);
        Program.Check(first.Groups is [{ MeshIndex: 1 }, { Material: "attack" }, { Alignment: 4, MeshIndex: -1 }] &&
            first.Meshes.Length == 2 && first.Meshes[1] == mesh && first.Meshes[0] == frame.Meshes[0] &&
            first.Groups[0].Count > 0 && first.Groups[2].Count > 0 && backdrop.Draws == 2 &&
            NativeArenaParticles.MakeGroup(mist, set with { BlendMode = "BLEND_Opaque" }) == null,
            "Ambient meshes and translucent sprites must preserve the attack's slots and sort priority.");
        var particles = first.Groups[2].Instances.AsSpan(0, first.Groups[2].Count * NativeParticleGroup.Stride).ToArray();
        _ = backdrop.AddTo(frame with { Time = 0 }, default);
        var repeated = backdrop.AddTo(frame, default);
        Program.Check(particles.AsSpan().SequenceEqual(repeated.Groups[2].Instances.AsSpan(0,
            repeated.Groups[2].Count * NativeParticleGroup.Stride)), "Arena particles changed after a backward seek.");
        var far = identity.ToArray();
        far[14] = -50;
        Program.Check(backdrop.AddTo(frame with { View = far }, default).Groups.Length == 2,
            "The mist should stop drawing beyond the actor's cull distance.");
    }

    private static void CheckMeshSections()
    {
        static ParticleTableModel Constant(float v) => new([v, v, v], 1, 1, 1, 0, null);
        var emitter = new ParticleEmitterModel(1, "split", true, "stone", "slab",
        [
            new("particlemodulerequired", "required", new Dictionary<string, object> { ["emitterloops"] = 1 }),
            new("particlemodulespawn", "spawn", new Dictionary<string, object>
            {
                ["rate"] = Constant(0), ["burstlist"] = new[] { new Dictionary<string, object> { ["count"] = 2 } }
            }),
            new("particlemodulelifetime", "life", new Dictionary<string, object> { ["lifetime"] = Constant(1) }),
            new("particlemoduletypedatamesh", "mesh", new Dictionary<string, object>())
        ]);
        var simulation = new NativeCascade(new ParticleEditorAssets(new Dictionary<string, ParticleEditorTexture>(),
            new Dictionary<string, string>()) { Systems = new Dictionary<string, ParticleEffectModel> { ["slab"] = new("slab", "test", [emitter]) } });
        float[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var request = new NativeEmitterRequest(1, 42, 2, int.MaxValue, 0, Matrix4x4.Identity, 1, null);
        var first = new NativeParticleGroup("stone", "flocalvertexfactory", identity, 0, [], [], 0, [], [], 0, [], [1, 1], false)
            { Simulation = request };
        var second = first with { Material = "fire", MeshIndex = 1, Matrix = [.. identity], Simulation = request with { } };
        NativeParticleFrame Frame(NativeParticleGroup other) => new(identity, identity, 1, .033f, [first, other], [], 0, 4, 4, null, null);
        var groups = simulation.Resolve(Frame(second), null, default).Groups;
        if (simulation.Active != 1 || simulation.Particles != 2 || groups.Length != 2 ||
            groups[0].Count != 2 || groups[1].Count != 2 || groups[1].Material != "fire" ||
            !ReferenceEquals(groups[0].Instances, groups[1].Instances))
            throw new InvalidOperationException("Mesh sections must share one simulation and keep both material draws.");
        try { simulation.Resolve(Frame(second with { Simulation = request with { Tick = 3 } }), null, default); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Mismatched simulation times across mesh sections were accepted.");
    }

    private static void CheckAtlasMesh()
    {
        var instances = new float[2 * NativeParticleGroup.Stride];
        for (int i = 0; i < instances.Length; i += NativeParticleGroup.Stride)
        {
            instances[i + 12] = instances[i + 13] = instances[i + 14] = instances[i + 18] = 1;
        }
        instances[3] = 1;
        instances[19] = 1;
        var group = new NativeParticleGroup("atlas", "flocalvertexfactory", [], 0, instances, [], 0, [], [], 0, [], [2, 2], false)
            { MeshAtlas = true, ScaleUV = true, UvSizes = [Vector2.Zero, Vector2.One] };
        var vertices = new float[40];
        vertices[16] = 1;
        vertices[37] = 1;
        var mesh = new NativeParticleMesh(vertices, [1, 0, 1]);
        Vector4[] Uvs(int i) => group.MeshVertices(mesh, Matrix4x4.Identity, [new("TEXCOORD", 0, 0, 0, 0, 0)], i, out _);
        var first = Uvs(0);
        var next = Uvs(1);
        if (first.Length != 3 || first[0] != new Vector4(.5f, 1, 0, 0) || first[1] != new Vector4(1, .5f, 0, 0) ||
            next[0] != new Vector4(0, .5f, 0, 0) || vertices[16] != 1)
            throw new InvalidOperationException("Mesh atlas UVs must follow the instance and respect shared index order.");
        DxbcStageParameter[] extra = [new("TEXCOORD", 2, 0, 0, 0, 0), new("TEXCOORD", 3, 0, 0, 0, 0)];
        vertices[20] = 42;
        if (!group.Supported(extra) || group.MeshVertices(mesh, Matrix4x4.Identity, extra, 0, out _).Any(v => v != Vector4.Zero))
            throw new InvalidOperationException("An absent UV set read the next vertex.");
        var four = new NativeParticleMesh(new float[48], [1, 0, 1]) { Stride = 24 };
        four.Vertices[20] = .3f;
        four.Vertices[47] = .7f;
        four.Validate();
        var coordinates = group.MeshVertices(four, Matrix4x4.Identity, extra, 0, out _);
        if (!four.Valid || coordinates[1].Y != .7f || coordinates[2].X != .3f || coordinates[4] != Vector4.Zero)
            throw new InvalidOperationException("Particle mesh UV channel order changed.");
    }

    private static void CheckInstancedMesh()
    {
        var instances = new float[2 * NativeParticleGroup.Stride];
        instances[12] = instances[13] = instances[14] = instances[18] = 1;
        var i = NativeParticleGroup.Stride;
        instances[i] = 2;
        instances[i + 5] = .75f;
        instances[i + 12] = -2;
        instances[i + 13] = 3;
        instances[i + 14] = instances[i + 18] = 1;
        var group = new NativeParticleGroup("rock", "fparticleinstancedmeshvertexfactory", [], 0, instances, [], 0, [], [], 0, [], [1, 1], false);
        var mesh = new NativeParticleMesh(new float[60], [0, 1, 2, 2, 1, 0]);
        mesh.Vertices[0] = 1;
        DxbcStageParameter[] layout = [new("POSITION", 0, 0, 0, 0, 0), new("COLOR", 1, 1, 0, 0, 0), new("TEXCOORD", 4, 2, 0, 0, 0)];
        var transform = Matrix4x4.CreateTranslation(0, 2, 3);
        var vertices = group.MeshVertices(mesh, transform, layout, 0, out var first);
        var reused = group.MeshVertices(mesh, transform, layout, 1, out var second, prepareVertices: false);
        foreach (var emitter in new[] { group, group with { Factory = "flocalvertexfactory" } })
        {
            var scratch = new Vector4[emitter.InstanceStream ? NativeParticleGroup.InstanceVectors : NativeParticleGroup.ConstantVectors];
            Array.Fill(scratch, new Vector4(float.NaN));
            for (int instance = 0; instance < 2; ++instance)
            {
                var original = emitter.MeshVertices(mesh, transform, layout, instance, out var expected, instance == 0);
                var cached = emitter.MeshVertices(mesh, transform, layout, instance, out var actual, instance == 0, scratch);
                Program.Check(ReferenceEquals(actual, scratch) && expected.SequenceEqual(actual) && original.SequenceEqual(cached),
                    "Reusing particle buffers must preserve all constants and vertices across instances.");
            }
        }
        var rotated = group with { MeshTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2) };
        var shared = rotated.MeshVertices(mesh, transform, layout, 1, out var turned);
        Program.Check(shared[0] == vertices[0] && Vector4.Distance(turned[2], new Vector4(0, 3, 0, 0)) < .00001f &&
            Vector4.Distance(turned[3], new Vector4(2, 0, 0, 0)) < .00001f && turned[1] == second[1],
            "Emitter rotation must act before nonuniform scale without moving the particle or changing shared vertices.");
        Program.Check(group.InstanceStream && vertices.Length == 3 * layout.Length && vertices[0] == new Vector4(1, 0, 0, 1)
            && reused.Length == 0 && first[1] == new Vector4(0, 2, 3, 0) && second[1] == new Vector4(2, 2, 3, 0)
            && second[0].Y == .75f && second[2].X == -2 && second[3].Y == 3 && second[4].Z == 1
            && layout.Select(NativeParticleGroup.InstanceSlot).SequenceEqual([-1, 0, 4])
            && !(group with { MeshAtlas = true }).InstanceStream, "Instanced particles must reuse indexed geometry and retain placement and colour.");
    }

    private static void CheckParticleActor()
    {
        static float[] Matrices(params Matrix4x4[] matrices) =>
            System.Runtime.InteropServices.MemoryMarshal.Cast<Matrix4x4, float>(matrices.AsSpan()).ToArray();
        var stream = new float[90];
        stream[30] = stream[61] = 1;
        stream[26] = stream[56] = stream[86] = 1;
        var pose = new NativePose(Matrices(Matrix4x4.CreateTranslation(0, 0, 3), Matrix4x4.Identity),
            Matrices(Matrix4x4.CreateTranslation(0, 2, 0)), []);
        var actor = new NativeParticleActor([stream], [new(0, 0, [0, 1, 2])], [pose],
            [Matrix4x4.CreateTranslation(1, 0, 0)], new Dictionary<string, int> { ["root"] = 0 });
        var source = new ParticleActorSource(false, true, false, ["root"], true);
        var sample = new Vector3(0, .5f, .25f);
        Program.Check(actor.TrySample(source, sample, out var point, out var rotation) &&
            point == new Vector3(.25f, 2.25f, 3) && float.IsFinite(rotation.LengthSquared()), "Posed surface coordinates");
        Program.Check(!actor.TrySample(source with { Bones = ["missing"] }, sample, out _, out _), "Unknown bone filter");
        Program.Check(actor.TrySample(source with { Socket = true }, sample, out point, out _) &&
            point == Vector3.UnitX, "Particle socket pose");
    }

    private static void CheckRibbonSheets()
    {
        var knots = new float[4 * NativeParticleGroup.Stride];
        for (int i = 0; i < 4; i++)
        {
            int k = i * NativeParticleGroup.Stride;
            knots[k] = i;
            knots[k + 2] = -2;
            knots[k + 12] = 2;
            knots[k + 18] = i % 2 == 0 ? 1 : 0;
        }
        var group = new NativeParticleGroup("beam", "fparticlebeamtrailvertexfactory", [], -1, knots, [], 0, [], [], 0, [], [1, 1], false)
            { SimulatedCount = 4, Sheets = 2 };
        if (group.RibbonVertexCount() != 24) throw new InvalidOperationException("Disconnected beams were joined.");
        var regular = group.VertexConstants(Matrix4x4.Identity);
        var distortion = group.VertexConstants(Matrix4x4.Identity, distortion: true);
        if (regular[8].X != 2 || !regular.AsSpan(6, 3).SequenceEqual(distortion.AsSpan(5, 3)))
            throw new InvalidOperationException("Distortion trails use a different camera and alignment register range.");
        var vertices = new Vector4[24];
        group.WriteRibbon(Matrix4x4.Identity, [new("POSITION", 0, 0, 0, 0, 0)], vertices);
        if (Math.Abs(vertices[0].Y) < .99f || Math.Abs(vertices[6].Y) > .001f || vertices[12].X != 2)
            throw new InvalidOperationException("Beam sheets must rotate around the beam axis and preserve segment boundaries.");
    }

    internal static async Task VerifyAsync(string root, string[] args)
    {
        Program.Check(SkillPreviewService.DefaultClass("pc_ft_m_00_sk") == "BATTLEMASTER_MALE" &&
                      SkillPreviewService.DefaultClass("pc_gn_00_sk") == "HUNTER" &&
                      SkillPreviewService.DefaultClass("PC_GN_F_AV_120_LOWER_SK") == "HUNTER_FEMALE" &&
                      SkillPreviewService.DefaultClass("pc_dl_av_151_upper_sk") == "BLADE" &&
                      SkillPreviewService.DefaultClass("mn_tslc_03_sk") == null,
            "Skills must start on the model's class family even for shared body profiles.");
        var left = new SkillActionNotify("PlaySkeletalMesh", 0, 1, "L", null, null, []) { Group = "FX-WP" };
        var right = left with { Name = "R" };
        var stage = new SkillActionStage("swing", 1, 1, [left, right]);
        var cue = new SkillActionNotify("CounterAttack", .5f, 1, null, null, null, []);
        var windows = SkillPreviewService.WithCounterEffects([stage with { Notifies = [cue] },
            stage with { Notifies = [cue with { Start = 0 }] }, stage with { Notifies = [cue] }], [1, 1, .4f]);
        if (windows[0].Notifies.Count != 3 || windows[0].Notifies[^1].Duration != .5f ||
            windows[1].Notifies.Count != 2 || windows[2].Notifies.Count != 1)
            throw new InvalidOperationException("The counter restarted between stages or fired past a branch exit.");
        if (!SkillPreviewService.UsesPairedWeaponMeshes(stage) ||
            SkillPreviewService.UsesPairedWeaponMeshes(stage with { Notifies = [left] }) ||
            SkillPreviewService.UsesPairedWeaponMeshes(stage with { Notifies = [left, right with { Group = "FX" }] }))
            throw new InvalidOperationException("Paired mesh override detection failed.");
        var arm = new SkillActionNotify("PlayParticleEffect", 0, 1, null, "arm", "B_L_elbow_00", []) { Group = "FX-ArmHorn" };
        var punch = new SkillAction(2, "boss_combo", [stage with { Notifies = [arm] }]);
        var jab = new SkillAction(1, "boss_연속 잽 콤보_원본", []);
        if (!SkillPreviewService.UsesBareHands(punch) || !SkillPreviewService.UsesBareHands(jab) ||
            SkillPreviewService.UsesBareHands(punch with { Name = "boss_(쌍날검)_throw" }) ||
            SkillPreviewService.UsesBareHands(punch with { Stages = [stage with { Notifies = [arm, arm with { Name = "WP-Attach" }] }] }) ||
            SkillPreviewService.UsesBareHands(jab with { Stages = [stage with { Notifies = [arm with { Kind = "Trails" }] }] }) ||
            SkillPreviewService.UsesBareHands(jab with { Name = "unknown" }))
            throw new InvalidOperationException("NPC hand stance inference failed.");
        var mounts = SkillPreviewService.ArchdemonMounts(4301346, [
            stage with { Notifies = [arm with { Socket = "WP_1" }] },
            stage with { Notifies = [] },
            stage with { Notifies = [arm with { Socket = "wp_3" }] }]);
        Program.Check(mounts is ["pair", "pair", "combined"] &&
            SkillPreviewService.ArchdemonMounts(4301342, [stage]) == null &&
            SkillPreviewService.UsesBareHands(new SkillAction(4301343, "rush", [])) &&
            SkillPreviewService.UsesBareHands(new SkillAction(4301344, "hellfire", [])),
            "Regional Archdemon actions must choose one weapon stance at a time.");
        var old = Directory.CreateDirectory(Path.Combine(root, "flare", "export", "fx_01", "MaterialInstanceConstant"));
        File.WriteAllText(Path.Combine(old.FullName, "flare.props.txt"), "");
        if (ParticleAssetFinder.MaterialFolder(root, "flare", "fx_01") != Path.Combine(root, "flare") ||
            ParticleAssetFinder.MaterialFolder(root, "flare", "fx_02") == Path.Combine(root, "flare"))
            throw new InvalidOperationException("Particle cache reused another package's material.");
        if (ParticleAssetFinder.MaterialFolder(root, "..", null) != Path.Combine(root, "_"))
            throw new InvalidOperationException("An invalid particle name resolved outside the material cache.");
        if (NativeCascade.LightTint(new(4, 2.5f, 1), 2) != new Vector3(1, .625f, .25f) ||
            NativeCascade.LightTint(new(.5f, .25f, 0), .5f) != new Vector3(.25f, .125f, 0))
            throw new InvalidOperationException("Particle light tint lost its hue or fade.");
        var lookups = ParticleAssetFinder.Requests([new("Mist", "FX_R"), new("mist", "fx_s"), new("mist", "FX_S"),
            new("mist", null), new("ring", "fx_s"), new("ring", null)]).ToArray();
        Program.Check(lookups.Select(v => v.Key).SequenceEqual(["mist@fx_r", "mist@fx_s", "ring"]) &&
            lookups[2].Package == "fx_s", "Same-named particle assets crossed package boundaries.");
        CheckBossParticleFallbacks();
        CheckDecalParent();
        CheckMeshSections();
        CheckAtlasMesh();
        CheckInstancedMesh();
        CheckRibbonSheets();
        CheckParticleActor();
        CheckParticleLimits();
        CheckArenaParticles();
        CheckGroundProjection();
        Program.Check(NativeParticleRenderer.ParticleBudget(0) == 64L << 20 &&
            NativeParticleRenderer.ParticleBudget(4UL << 30) == 128L << 20 &&
            NativeParticleRenderer.ParticleBudget(ulong.MaxValue) == 192L << 20, "Invalid texture allowance.");
        var packed = DdsBlockCompressedWriter.Build(256, 256, NativeTextureFormats.Dxt1.DdsFormat,
            [new byte[32768], new byte[8192], new byte[2048]]);
        var chain = DdsBlockTexture.Parse("mist.dds", packed);
        Program.Check(NativeParticleRenderer.ParticleMip(chain, 512, 65536, false) == 0 &&
            NativeParticleRenderer.ParticleMip(chain, 512, 32768, true) == 1 &&
            NativeParticleRenderer.ParticleMip(chain, 512, 4096, true) == 2 &&
            NativeParticleRenderer.ParticleMip(chain, 512, 32768, false) == -1 &&
            NativeParticleRenderer.ParticleMip(chain, 512, 0, true) == -1, "Incorrect particle mip budget or reduction.");
        Program.Check(NativeParticleRenderer.ParticleScale(2048, 2048, 4194304) == 1 &&
            NativeParticleRenderer.ParticleScale(2048, 2048, 3410208) == 2 &&
            NativeParticleRenderer.ParticleScale(2048, 2048, 0) == 0, "Unexpected texture reduction.");
        CheckArenaWarnings(root);
        CheckGameProbe(root);
        CheckStudioBloom();
        using var browser = new WebView2();
        var window = new Window { Width = 1100, Height = 700, Left = -5000, Top = -5000, ShowActivated = false, Content = browser };
        window.Show();
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(root, "browser"));
            await browser.EnsureCoreWebView2Async(environment);
            var page = browser.CoreWebView2;
            page.SetVirtualHostNameToFolderMapping("viewer.test", Path.Combine(AppContext.BaseDirectory, "Viewer"),
                CoreWebView2HostResourceAccessKind.DenyCors);
            var ready = false;
            int? trail = null;
            page.WebMessageReceived += (_, e) =>
            {
                using var message = JsonDocument.Parse(e.WebMessageAsJson);
                if (message.RootElement.GetProperty("type").GetString() == "ready") ready = true;
                if (message.RootElement.GetProperty("type").GetString() == "previewTrail")
                    trail = message.RootElement.GetProperty("index").GetInt32();
                if (message.RootElement.GetProperty("type").GetString() == "nativeFrame")
                {
                    var snapshot = message.RootElement.GetProperty("snapshot");
                    if (snapshot.GetProperty("view").GetArrayLength() != 16 || snapshot.GetProperty("width").GetInt32() < 1) return;
                    page.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        type = "nativeFrame", request = message.RootElement.GetProperty("request").GetInt32(),
                        text = "Frame received", png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
                    }));
                }
            };
            async Task Load(string name)
            {
                ready = false;
                page.Navigate($"https://viewer.test/{name}.html");
                await Program.UntilAsync(() => ready, () => $"{name} did not start.", TimeSpan.FromSeconds(20));
            }
            async Task Expect(string expression)
            {
                for (var i = 0; i < 100; i++)
                {
                    if (await page.ExecuteScriptAsync(expression) == "true") return;
                    await Task.Delay(60);
                }
                throw new InvalidOperationException($"Preview check failed: {expression}");
            }

            await Load("particles");
            page.PostWebMessageAsJson("""
                {"type":"load","model":{"system":"test","emitters":[{"index":0,"name":"flash","enabled":true,
                  "material":"spark","modules":[{"class":"particlemodulerequired","values":{"boffsetcenter":true,"offsetcentery":1}},
                  {"class":"particlemodulelifetime","values":{"lifetime":{"values":[0,0,1],"dimensions":1,"chunkSize":1,"timeScale":0,"startTime":0}}}]}]}}
                """);
            page.PostWebMessageAsJson("""
                {"type":"textures","items":{"spark":{"shader":{"exactVariant":true,"blendMode":"BLEND_Translucent",
                  "factories":{"fparticleoffsetcentervertexfactory":"sprite"},"shaders":{"sprite":{
                  "constantBuffers":{"ark_cb2":[0,0,0,0,0,0,0,0]},"samplers":{"ark_gt0":"scene:colour","ark_gt1":"scene:depth"},
                  "inputs":[],"declarations":"uvec4 ark_o0;",
                  "function":"void ark_game_shader() { ark_o0 = floatBitsToUint(vec4(texture(ark_gt0, vec2(0.5)).rgb, texture(ark_gt1, vec2(0.5)).r)); }"
                }}}}}}
                """);
            await Expect("""
                (() => {
                  const {emitters,view,assets} = arkiveParticles, e = emitters[0], u = e.material.uniforms;
                  const program = view.renderer.properties.get(e.material).currentProgram;
                  return e.geometry.instanceCount > 0 && e.shaderId === 'sprite' && !!program && program.diagnostics?.runnable !== false &&
                    u.ark_gt0.value.isFramebufferTexture && u.ark_gt1.value.isDepthTexture && assets.brokenShaders.size === 0 &&
                    view.renderer.getContext().getError() === 0;
                })()
                """);
            await Expect("document.querySelector('#trailPanel').hidden");
            page.PostWebMessageAsJson("""{"type":"trailAvailable"}""");
            await Expect("!document.querySelector('#trailPanel').hidden");
            await page.ExecuteScriptAsync("document.querySelector('#findTrails').click()");
            await Program.UntilAsync(() => trail == -1, () => "Trail lookup did not start.", TimeSpan.FromSeconds(5));
            page.PostWebMessageAsJson("""{"type":"trailChoices","choices":["First","Second"]}""");
            await Program.UntilAsync(() => trail == 0, () => "No first trail preview.", TimeSpan.FromSeconds(5));
            page.PostWebMessageAsJson("""{"type":"trailLoaded","index":0}""");
            await Expect("!document.querySelector('#trailSelect').disabled");
            await page.ExecuteScriptAsync("const sel = document.querySelector('#trailSelect'); sel.selectedIndex=1; sel.dispatchEvent(new Event('change'))");
            await Program.UntilAsync(() => trail == 1, () => "Second track did not load.", TimeSpan.FromSeconds(5));
            page.PostWebMessageAsJson("""{"type":"trailError","text":"Missing track"}""");
            await Expect("!sel.disabled && sel.selectedIndex === 0 && document.querySelector('#trailStatus').textContent === 'Missing track'");
            if (args is [_, var release, var indexPath, var textures])
            {
                var index = await Task.Run(() => ShaderCacheIndex.LoadOrBuild(release, indexPath, null,
                    ChunkProtectionProviderFactory.CreateWesternGlobal()));
                foreach (var name in new[] { "fx_j_pa_splitline_01_ad", "fx_j_pa_blackvoid_01_01_tr" })
                {
                    var export = Path.Combine(textures, name, "export");
                    var material = MaterialInstanceDescriptionReader.ReadExportFolder(export).Values
                        .First(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    var ids = new HashSet<string>();
                    var sampledScene = false;
                    var nativeDraw = false;
                    foreach (var map in index.FindMapsByName(material.RootMaterial))
                    {
                        if (map.VertexFactoryPixelShaders?.GetValueOrDefault("fparticledynamicparametervertexfactory") is not { } id ||
                            !ids.Add(id)) continue;
                        var shader = GameShaderMaterial.Build(index, map, id, false, [], material,
                            texture => Directory.EnumerateFiles(export, texture + ".png", SearchOption.AllDirectories).FirstOrDefault() is { } path
                                ? "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(path)) : null,
                            TexturePropertyProbe.Default, out var error, colour => colour ? "scene:colour" : "scene:depth")
                            ?? throw new InvalidOperationException(error);
                        var expected = name.Contains("splitline", StringComparison.Ordinal) ? "scene:colour" : "scene:depth";
                        if (shader.Function.Contains("ark_cb2[1]", StringComparison.Ordinal) || expected == "scene:colour")
                        {
                            Program.Check(shader.Samplers.Values.Contains(expected), $"Missing {expected} for {name}.");
                            sampledScene = true;
                            if (!nativeDraw)
                            {
                                var native = GameShaderMaterial.Build(index, map, id, false, [], material,
                                    texture => Directory.EnumerateFiles(export, texture + ".png", SearchOption.AllDirectories).FirstOrDefault() is { } path
                                        ? Path.GetRelativePath(textures, path) : null,
                                    TexturePropertyProbe.Default, out _, colour => colour ? "scene:colour" : "scene:depth");
                                if (native != null)
                                    nativeDraw = await Task.Run(() => DrawSprite(index, textures, native, material.BlendMode));
                            }
                        }
                        else Program.Check(!shader.Samplers.Values.Any(value => value.StartsWith("scene:", StringComparison.Ordinal)),
                            $"Unexpected scene input for {name}.");
                        page.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        {
                            type = "textures", prelude = RecipeGlslCompiler.Prelude,
                            items = new { spark = new { shader = new
                            {
                                exactVariant = true, material.BlendMode,
                                factories = new { fparticleoffsetcentervertexfactory = id },
                                shaders = new Dictionary<string, GameShaderPlan> { [id] = shader },
                            } } },
                        }, JsonSerializerOptions.Web));
                        await Expect($$"""
                            (() => {
                              const {emitters,view,assets} = arkiveParticles, e = emitters[0];
                              const program = view.renderer.properties.get(e.material).currentProgram;
                              return e.shaderId === '{{id}}' && !!program && program.diagnostics?.runnable !== false &&
                                assets.brokenShaders.size === 0 && view.renderer.getContext().getError() === 0;
                            })()
                            """);
                    }
                    Program.Check(sampledScene, $"No scene-sampling sprite shader for {name}.");
                    Program.Check(nativeDraw, $"No native sprite drawn for {name}.");
                    Console.WriteLine($"PASS: {name} compiled {ids.Count} game shader(s) in WebView2");
                }
            }
            await page.ExecuteScriptAsync("""
                (async () => {
                  const {PlaneGeometry} = await import('./vendor/three/three.module.min.js');
                  const e = arkiveParticles.emitters[0], mesh = new PlaneGeometry(2, 2);
                  mesh.computeTangents();
                  mesh.setAttribute('uv1', mesh.attributes.uv);
                  mesh.setAttribute('color', mesh.attributes.tangent);
                  const set = arkiveParticles.assets.textures.spark.shader;
                  set.factories.flocalvertexfactory = e.shaderId;
                  e.isMesh = true;
                  e.buildRenderer(mesh);
                })()
                """);
            await Expect("""
                (() => {
                  const {emitters,view,assets} = arkiveParticles, e = emitters[0];
                  const program = view.renderer.properties.get(e.material).currentProgram;
                  return e.drawMesh && !!e.shaderId && !!program && program.diagnostics?.runnable !== false &&
                    e.material.defines.ARK_UV1 && e.material.defines.ARK_TANGENT && e.material.defines.ARK_VERTEX_COLOR &&
                    assets.brokenShaders.size === 0 && view.renderer.getContext().getError() === 0;
                })()
                """);
            await Load("boss-attacks");
            await page.ExecuteScriptAsync("document.getElementById('view3dButton').click()");
            await Expect("!!document.querySelector('#view3d iframe').contentWindow.arkiveSkills");
            await page.ExecuteScriptAsync("""
                (() => {
                  const skills = document.querySelector('#view3d iframe').contentWindow.arkiveSkills;
                  skills.external.programs = { 'fx.test': { 0: { missingSources: ['origin'] } } };
                  skills.player.data = { stages: [{}, {missingSystems:['fx.notFound']}],
                    summons:[{npc:42,stage:0,stages:[{missingSystems:['fx.child']}]}] };
                  skills.player.warm = { effects: [{systemKey:'fx.test',model:{system:'test'}, emitters:[
                    {model:{index:0,name:'flash'},visible:true,materialName:'spark',renderPath:'Game shader'}]}] };
                  document.getElementById('vfxButton').click();
                  document.querySelector('#vfxList button').click();
                })()
                """);
            await Expect("document.querySelector('#view3d iframe').contentWindow.arkiveSkills.external.solo?.system === 'fx.test'");
            await Expect("document.querySelector('#vfxList button').textContent.includes('Missing source: origin')");
            await Expect("document.getElementById('vfxList').textContent.includes('Unavailable · step 2 · fx.notFound')");
            await Expect("document.getElementById('vfxList').textContent.includes('Spawn 42 at step 1 · step 1 · fx.child')");
            await page.ExecuteScriptAsync("document.querySelector('#view3d iframe').contentWindow.arkiveSkills.external.programs = null");
            await page.ExecuteScriptAsync("document.getElementById('nativeVfx').click()");
            await Expect("document.getElementById('nativeDialog').open && !document.getElementById('nativeVfx').disabled");
            await page.ExecuteScriptAsync("document.getElementById('nativeDialog').close()");
            await page.ExecuteScriptAsync("document.getElementById('view2dButton').click()");
            await Expect("document.getElementById('vfxPanel').hidden && !document.querySelector('#view3d iframe').contentWindow.arkiveSkills.external.solo");
            page.PostWebMessageAsJson("""
                {"type":"bosses","bosses":[{"name":"Test","actionFile":"test","model":"test","otherNames":[]},
                  {"name":"Child","actionFile":"child","model":"child","npcIds":[42],"otherNames":[]}]}
                """);
            await Expect("!!document.querySelector('#bossList .row')");
            await page.ExecuteScriptAsync("document.querySelector('#bossList .row').click()");
            page.PostWebMessageAsJson("""
                {"type":"attacks","actionFile":"test","projectiles":{"7":{"id":7,"kind":"Missile","speed":1500,"lifetime":2,"certain":true,"hits":[]},
                  "8":{"id":8,"kind":"FixArea","certain":true,"hits":[]},"9":{"id":9,"kind":"Trace","speed":1000,"lifetime":2,"certain":true,
                  "hits":[{"delay":0,"repeats":1,"interval":0,"hit":{"kind":"damage","area":{"shape":"circle","range":100,"offsetX":0,"offsetY":0,"offsetAngle":0}}}]}},
                  "attacks":[{"id":1,"name":"Test","title":"Test","hitCount":0,
                  "variantStarts":[0],"stages":[{"index":0,"name":"Open","duration":5,"visualEnd":8,"events":[
                    {"kind":"projectile","start":0,"projectileId":8,"launch":{"x":100,"y":0,"angle":90,"turn":90},
                     "hit":{"id":8,"area":{"shape":"none","origin":0}},"spawns":[
                       {"delay":0.5,"x":100,"y":0,"angle":90,"hit":{"kind":"projectile","reference":9,"area":{"shape":"none","origin":0}}},
                       {"delay":0.75,"x":100,"y":0,"angle":90,"hit":{"kind":"summon","reference":42,"area":{"shape":"none","origin":0}}}]},
                    {"kind":"projectile","start":1,"projectileId":7,"launch":{"x":0,"y":500,"angle":90,"turn":90,"seed":218},
                     "hit":{"id":9,"offsetAngleRandom":330,"area":{"shape":"none","origin":0,"offsetX":0,"offsetY":500,"offsetAngle":0}}}]}]},
                  {"id":2,"name":"Wings","title":"Wings","hitCount":0,"variantStarts":[0,1],
                   "difficulties":[{"mode":"Extreme Hard","evidence":"variant","detail":"Replacement"},{"mode":"Extreme Normal","evidence":"rule","detail":"Override"},{"mode":"Extreme","evidence":"candidate","detail":"Event"},{"mode":"Hell","evidence":"exclusive","detail":"Name"}],"stages":[
                    {"index":0,"name":"First","duration":1,"events":[{"kind":"counter","start":0.2,"duration":0.5}]},
                    {"index":1,"name":"Second","duration":2,"events":[{"kind":"warning","start":0.1,"duration":1,"justGuard":true,
                     "hit":{"id":12,"area":{"shape":"circle","range":100,"inner":0,"origin":0,"x":0,"y":0,"angle":0}}}]}]}]}
                """);
            await Expect("!!document.querySelector('#attackList .row')");
            await page.ExecuteScriptAsync("""
                window.setFilter = (id, value) => {
                  const filter = document.getElementById(id);
                  filter.value = value;
                  filter.dispatchEvent(new Event('change'));
                };
                setFilter('difficultyFilter', 'Extreme');
                """);
            await Expect("document.querySelectorAll('#attackList [data-id]').length === 1 && document.querySelector('.difficulty').title.includes('Replacement')");
            await Expect("document.querySelectorAll('#attackList .difficulty').length === 1 && document.querySelector('.difficulty').textContent === 'Extreme' && document.querySelector('.difficulty').title.includes('Extreme Normal')");
            await Expect("[...document.querySelectorAll('#difficultyFilter option')].filter(o => o.textContent.startsWith('Extreme')).length === 1");
            await page.ExecuteScriptAsync("setFilter('evidenceFilter','additions')");
            await Expect("document.querySelector('.difficulty').title.includes('Replacement')");
            await page.ExecuteScriptAsync("setFilter('difficultyFilter','Hard')");
            await Expect("!document.querySelector('#attackList [data-id]') && !document.getElementById('evidenceFilter').value");
            await page.ExecuteScriptAsync("setFilter('difficultyFilter','Extreme'); setFilter('evidenceFilter','label')");
            await Expect("!document.querySelector('#attackList [data-id]')");
            await page.ExecuteScriptAsync("setFilter('evidenceFilter','exclusive'); setFilter('difficultyFilter','Hell')");
            await Expect("document.querySelector('.difficulty.exclusive').textContent === 'Hell only' && !document.querySelector('.difficulty:not(.exclusive)')");
            await page.ExecuteScriptAsync("setFilter('difficultyFilter','unknown')");
            await Expect("document.querySelector('#attackList [data-id]').dataset.id === '1' && document.getElementById('evidenceFilter').disabled");
            await page.ExecuteScriptAsync("setFilter('difficultyFilter',''); setFilter('evidenceFilter','')");
            await page.ExecuteScriptAsync("""
                document.querySelector('#attackList .row').click();
                // Capture only in this test page; never touch the user's clipboard.
                Object.defineProperty(navigator, 'clipboard', { value: { writeText: async text => window.copied = text } });
                window.stepKey = (target, key) => target.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles:true, cancelable:true }));
                stepKey(document.body, 'ArrowRight');
                stepKey(document.querySelector('#attackSearch'), 'ArrowRight');
                document.getElementById('copyAttack').click();
                """);
            await Expect("window.copied?.includes('skill 1') && copied.includes('Time: 0.017 s') && copied.includes('2D map')");
            await page.ExecuteScriptAsync("""
                stepKey(document.querySelector('#timeSlider'), 'ArrowLeft');
                document.getElementById('view3dButton').click();
                stepKey(document.querySelector('#view3d iframe').contentDocument.body, 'ArrowRight');
                document.getElementById('copyAttack').click();
                """);
            await Expect("copied.includes('3D') && copied.includes('Time: 0.017 s')");
            await page.ExecuteScriptAsync("""
                stepKey(document.querySelector('#playButton'), 'ArrowLeft');
                document.getElementById('playButton').click();
                window.framesWaiting = 0;
                requestAnimationFrame(function count() { if (++framesWaiting < 8) requestAnimationFrame(count); });
                """);
            await Expect("framesWaiting === 8 && document.getElementById('playButton').textContent === 'Pause' && +document.getElementById('timeSlider').value === 0");
            await Expect("+document.getElementById('timeSlider').max === 5.4");
            await page.ExecuteScriptAsync("document.getElementById('view2dButton').click()");
            await Expect("+document.getElementById('timeSlider').value > .05");
            await page.ExecuteScriptAsync("document.getElementById('playButton').click()");
            await Expect("document.getElementById('playButton').textContent === 'Play'");
            await Expect("document.querySelector('[data-spread]')?.value === '0' && document.querySelector('#events').textContent.includes('5 m right, base right')");
            await page.ExecuteScriptAsync("""
                window.pickSpread = value => {
                  const select = document.querySelector('[data-spread]');
                  select.value = value;
                  select.dispatchEvent(new Event('change', { bubbles: true }));
                };
                window.beforeSpread = document.getElementById('timeSlider').value;
                pickSpread('1');
                """);
            await Expect("document.querySelector('#events').textContent.includes('illustrative spread') && document.getElementById('timeSlider').value === beforeSpread");
            await page.ExecuteScriptAsync("pickSpread('0')");
            await Expect("document.querySelector('#events').textContent.includes('5 m right, base right')");
            await Expect("document.querySelector('#paths [data-actor]')?.textContent === 'Summon: Child' && document.querySelector('#events').textContent.includes('from projectile 8')");
            await page.ExecuteScriptAsync("""
                const target = document.querySelector('[data-target]');
                target.value = '2';
                target.dispatchEvent(new Event('change', { bubbles: true }));
                """);
            await Expect("document.querySelector('#events').textContent.includes('example steering') && !document.querySelector('#summonKey').hidden");
            await page.ExecuteScriptAsync("""
                document.getElementById('warningFilter').value = 'guard';
                document.getElementById('warningFilter').dispatchEvent(new Event('change'));
                """);
            await Expect("document.querySelectorAll('#attackList .row').length === 1 && !!document.querySelector('#attackList .guard')");
            await page.ExecuteScriptAsync("document.querySelector('#attackList .row').click()");
            await Expect("document.querySelector('#paths [data-variant]').value === '1' && document.querySelector('#events').textContent.includes('Just Guard warning')");
            await Expect("!document.querySelector('[data-spread]')");
            await page.ExecuteScriptAsync("""
                document.querySelector('#paths [data-variant]').value = '0';
                document.querySelector('#paths [data-variant]').dispatchEvent(new Event('change', { bubbles:true }));
                """);
            await Expect("!document.querySelector('#events').textContent.includes('Just Guard warning') && +document.getElementById('timeSlider').max === 1");
            await page.ExecuteScriptAsync("""
                document.getElementById('warningFilter').value = 'counter';
                document.getElementById('warningFilter').dispatchEvent(new Event('change'));
                document.querySelector('#attackList .row').click();
                """);
            await Expect("document.querySelectorAll('#attackList .row').length === 1 && !!document.querySelector('#attackList .counter') && document.querySelector('#events').textContent.includes('Counter window')");
            await page.ExecuteScriptAsync("document.querySelector('#attackList .guard').click()");
            await Expect("document.querySelector('#events').textContent.includes('Just Guard warning')");
            await page.ExecuteScriptAsync("""
                document.getElementById('warningFilter').value = '';
                document.getElementById('attackSearch').value = 'Counter';
                document.getElementById('attackSearch').dispatchEvent(new Event('input'));
                document.querySelector('#attackList .counter').click();
                """);
            await Expect("document.querySelectorAll('#attackList .row').length === 1 && document.querySelector('#paths [data-variant]').value === '0' && document.querySelector('#events').textContent.includes('Counter window')");
            Console.WriteLine("PASS: counter and Just Guard filters, search and badges select their own playable variants");
            Console.WriteLine("PASS: particle WebGL scene samplers, Boss Attacks isolation and native frame request");
            await page.ExecuteScriptAsync("""
                (async () => {
                  const { createAttackAudio } = await import('./boss-audio.js');
                  const byId = id => document.getElementById(id);
                  const audio = createAttackAudio(byId, () => {}, t => window.cueJump = t, () => {});
                  const cue = { actor: 'boss', animation: 'cast', event: 'voice', step: 1, time: .001, offset: .001 };
                  const events = [{ available: [41, 42], missing: 0 }, { available: [41, 42], missing: 0 },
                    { available: [], missing: 1, missingIds: [77] }];
                  const attack = [cue, { ...cue, step: 2, time: 2.83 }, { ...cue, event: 'missing' }];
                  audio.reset(8, attack);
                  await audio.receive({ request: 8, events });
                  const list = byId('audioList');
                  list.querySelector('select').value = '42';
                  list.querySelector('input').click();
                  list.querySelector('button').click();
                  window.checkedAudio = byId('audioStatus').textContent.includes('1 chosen · 1 manual · 1 unresolved')
                    && !list.children[1].querySelector('input').checked && list.querySelector('details').textContent.includes('77');
                  audio.reset(9, attack);
                  await audio.receive({ request: 8, events });
                  window.checkedAudio &&= !list.querySelector('select');
                  await audio.receive({ request: 9, events });
                  window.resetAudio = !list.querySelector('input').checked;
                  const timing = { delayMs: 0, fadeMs: 0, probability: 100 };
                  const rules = { actions: [{ isPlay: true, targetId: 1, timing }], nodes: {
                    1: { delay: 0, switch: { groupType: 'switch', groupId: 30, defaultSwitchId: 10, cases: [
                      { switchId: 10, nodeIds: [2] }, { switchId: 20, nodeIds: [3] }] } },
                    2: { delay: 0, layers: [3, 4] }, 3: { delay: 0, source: 41 }, 4: { delay: .1, source: 42 }
                  } };
                  audio.reset(10, [cue]);
                  await audio.receive({ request: 10, events, ids: [7], rules: { 7: rules }, languages: { 42: 'korean' },
                    variants: { 42: { 'english(us)': 70, korean: 42 } } });
                  const pick = byId('audioSwitches').querySelector('select');
                  window.layeredAudio = list.textContent.includes('Layers · 41 + 42 (Korean) +0.100 s')
                    && byId('audioStatus').textContent.includes('1 auto');
                  pick.value = '20';
                  pick.dispatchEvent(new Event('change'));
                  window.switchedAudio = list.textContent.includes('Auto · 41') && !list.textContent.includes('Layers');
                  list.querySelector('select').value = '42';
                  list.querySelector('input').click();
                  byId('newTake').click();
                  window.overrideAudio = list.querySelector('input').checked && list.querySelector('select').value === '42';
                  const voice = byId('voiceLanguage');
                  voice.value = 'english(us)';
                  voice.dispatchEvent(new Event('change'));
                  window.voiceChanged = list.textContent.includes('70 (English)') && list.querySelector('input').checked
                    && byId('audioSwitches').querySelector('select').value === '20';
                  audio.reset(11, [cue]);
                  await audio.receive({ request: 11, events, languages: { 42: 'korean' } });
                  window.voiceChanged &&= voice.value === 'english(us)' && list.textContent.includes('42 (Korean, fallback)')
                    && !byId('voiceStatus').hidden;
                  audio.reset(12);
                  window.resetSwitch = !byId('audioSwitches').children.length;
                })();
                """);
            await Expect("window.checkedAudio && window.resetAudio && window.cueJump === .001");
            await Expect("window.layeredAudio && window.switchedAudio && window.overrideAudio && window.resetSwitch && window.voiceChanged");
            Console.WriteLine("PASS: attack audio switch defaults, layer timing and per-cue overrides across takes");
            Console.WriteLine("PASS: attack audio source selection is per cue and resets on a new path");
            await Load("index");
            await CheckSkillClips(page, Expect, embedded: false);
            await Load("boss-attacks");
            await page.ExecuteScriptAsync("document.getElementById('view3dButton').click()");
            await Expect("!!document.querySelector('#view3d iframe').contentWindow.arkiveViewer");
            await CheckSkillClips(page, Expect, embedded: true);
        }
        finally { window.Close(); }
    }

    private static async Task CheckSkillClips(CoreWebView2 page, Func<string, Task> expect, bool embedded)
    {
        await page.ExecuteScriptAsync($$"""
            window.frameUnderTest = {{(embedded ? "document.querySelector('#view3d iframe').contentWindow" : "window")}};
            (async () => {
              const { Group, Bone } = await import('./vendor/three/three.module.min.js');
              const model = new Group(), root = new Bone(), joint = new Bone();
              root.name = 'root';
              joint.name = 'spine__ARKIVE_1';
              root.add(joint);
              model.add(root);
              const child = new Group(), torso = root.clone();
              child.add(torso);
              child.userData.attached = true;
              child.userData.summonPart = 1;
              model.add(child);
              window.summonJoint = torso.children[0];
              frameUnderTest.arkiveViewer.state.model = model;
              frameUnderTest.arkiveSkills.external.setTime(.5);
              window.testJoint = joint;
            })();
            """);
        await expect("!!window.testJoint");
        await page.ExecuteScriptAsync("""
            (() => {
              const { camera, controls } = frameUnderTest.arkiveViewer;
              const start = camera.position.clone();
              camera.far = 10;
              camera.position.copy(controls.target).addScalar(60);
              controls.update();
              window.farVisible = camera.far > controls.getDistance() && camera.near >= .1;
              camera.position.copy(controls.target).addScalar(.05);
              controls.update();
              window.closeVisible = camera.near <= .001;
              camera.position.copy(start);
              controls.update();
            })()
            """);
        await expect("window.farVisible && window.closeVisible");
        if (!embedded) page.PostWebMessageAsJson("""{"type":"nativeReady","available":false}""");

        static object Clip(string name, string joint, float distance, float rootOffset = 0)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            writer.Write(3);
            writer.Write(2);
            foreach (var bone in new[] { false, true })
            {
                writer.Write((byte)(bone ? 2 : 0));
                writer.Write(new byte[6]);
                writer.Write(short.MaxValue);
                foreach (var x in bone ? new[] { 0f, distance, 0f } : new[] { rootOffset })
                {
                    writer.Write(x);
                    writer.Write(0f);
                    writer.Write(0f);
                }
            }
            return new { baseUrl = "data:application/octet-stream;base64,", bones = new[] { "root", joint },
                list = new[] { new { name, frames = 3, rate = 2, file = Convert.ToBase64String(buffer.ToArray()) } } };
        }

        if (!embedded)
        {
            var motion = JsonSerializer.SerializeToElement(Clip("Pose", "spine", 1));
            page.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "animations", baseUrl = motion.GetProperty("baseUrl"),
                bones = motion.GetProperty("bones"), animations = motion.GetProperty("list"),
            }));
            await expect("arkiveAnimation.animation.list.length === 1");
            await page.ExecuteScriptAsync("""
                window.stepClip = key => document.body.dispatchEvent(new KeyboardEvent('keydown', {key,bubbles:true,cancelable:true}));
                document.getElementById('animationPlay').click();
                arkiveAnimation.playAnimation(arkiveAnimation.animation.list[0].file);
                """);
            await expect("!!arkiveAnimation.animation.clip");
            await page.ExecuteScriptAsync("stepClip('ArrowRight')");
            await expect("arkiveAnimation.animation.scrub === 1 && Math.abs(testJoint.position.x - 1) < .01");
            await page.ExecuteScriptAsync("stepClip('ArrowRight'); stepClip('ArrowRight')");
            await expect("document.getElementById('motionFrameLabel').textContent === '3 / 3' && Math.abs(testJoint.position.x) < .01");
            await page.ExecuteScriptAsync("stepClip('ArrowLeft')");
            await expect("arkiveAnimation.animation.scrub === 1 && Math.abs(testJoint.position.x - 1) < .01");
            await page.ExecuteScriptAsync("arkiveAnimation.playAnimation(''); document.getElementById('animationPlay').click()");
        }

        var skill = new
        {
            type = "skill", name = "Two sets", systems = new { },
            summons = new[] { new { npc = 42, stage = 0, start = .75, anchor = .25, x = 425, y = -100, angle = 90,
                firstPart = 1, partCount = 1, scale = 1.3, animations = new[] { Clip("Child", "spine", 3), Clip("Next", "spine", 4, 2) },
                stages = new object[] { new { anim = "Child", rate = 1, duration = .7, hidden = new[] { new { start = 0, end = .2 } } },
                    new { anim = "Next", rate = 1, duration = .3 } } } },
            animations = new[] { Clip("start", "prop", 5), Clip("start", "SPINE", 1), Clip("end", "spine", 2), Clip("bad", "prop", 9) },
            stages = new[] { "Start", "End", "Bad" }.Select(anim => new { anim, duration = 1, timed = true, notifies = Array.Empty<object>() }),
        };
        page.PostWebMessageAsJson(JsonSerializer.Serialize<object>(embedded ? new { type = "viewer", message = skill } : skill));
        try
        {
            await expect("frameUnderTest.arkiveSkills.player.missing?.has('bad') && Math.abs(testJoint.position.x - 1) < .01");
        }
        catch
        {
            Console.Error.WriteLine(await page.ExecuteScriptAsync("""
                (() => {
                  const { player, external } = frameUnderTest.arkiveSkills;
                  return { playing: player.playing, time: player.time, target: external.time, clips: [...player.clips.keys()],
                    missing: [...(player.missing ?? [])], position: testJoint.position.x, status: frameUnderTest.document.querySelector('#skillStatus')?.textContent };
                })()
                """));
            throw;
        }
        await expect("frameUnderTest.arkiveSkills.player.actors[0]?.root.visible === false");
        await page.ExecuteScriptAsync("frameUnderTest.arkiveSkills.external.setTime(.8)");
        await expect("frameUnderTest.arkiveSkills.player.time === .8 && !frameUnderTest.arkiveSkills.player.actors[0].root.visible");
        await page.ExecuteScriptAsync("frameUnderTest.arkiveSkills.external.setTime(1.25)");
        await expect("""
            (() => {
              const { root } = frameUnderTest.arkiveSkills.player.actors[0];
              return root.visible && Math.abs(root.matrix.elements[12] - 4.25) < .001 &&
                Math.abs(root.matrix.elements[14] + 1) < .001 && Math.abs(summonJoint.position.x - 3) < .01 &&
                Math.abs(testJoint.position.x - 1) < .01;
            })()
            """);
        await page.ExecuteScriptAsync("frameUnderTest.arkiveSkills.external.setTime(1.9)");
        await expect("frameUnderTest.arkiveSkills.player.actors[0].root.visible === false");
        await page.ExecuteScriptAsync("frameUnderTest.arkiveSkills.external.setTime(1.5)");
        await expect("Math.abs(testJoint.position.x - 2) < .01");
        await expect("frameUnderTest.arkiveSkills.player.actors[0].root.visible");
        await expect("""
            (() => {
              const bone = summonJoint.parent;
              bone.updateWorldMatrix(true, false);
              return Math.abs(bone.position.x - 2) < .001 && Math.abs(bone.matrixWorld.elements[12] - 4.25) < .001 &&
                Math.abs(bone.matrixWorld.elements[14] + 1) < .001;
            })()
            """);
        await page.ExecuteScriptAsync("frameUnderTest.arkiveSkills.external.setTime(.5)");
        await expect("Math.abs(testJoint.position.x - 1) < .01");
        await page.ExecuteScriptAsync("""
            (() => {
              const { external, player } = frameUnderTest.arkiveSkills;
              let visible = true;
              external.setGround([{ shape: 'circle', color: 0xff0000, range: 100, x: 0, y: 0, angle: 90, time: 0,
                flight: { from: 0, lifetime: 1, speed: 800, angle: 0 } }], () => visible && { fill: .5, line: .9, grow: 0 });
              const hit = player.ground.items[0];
              window.flewForward = Math.abs(hit.group.position.x - 4) < .001 && Math.abs(hit.group.position.z) < .001;
              visible = false;
              external.refreshGround();
              window.reusedGround = player.ground.items[0] === hit && !hit.group.visible;
            })()
            """);
        await expect("window.flewForward && window.reusedGround");
        if (!embedded)
        {
            await page.ExecuteScriptAsync("document.querySelector('[data-render-info]').click()");
            await expect("document.querySelector('.viewer-details pre')?.textContent.includes('No native renderer data')");
            await page.ExecuteScriptAsync("document.querySelector('.viewer-details').close()");
            await page.ExecuteScriptAsync("""
                arkiveSkills.external.on = false;
                document.getElementById('animationPlay').click();
                stepClip('ArrowRight');
                """);
            await expect("arkiveSkills.player.paused && arkiveSkills.player.time === 1 && Math.abs(testJoint.position.x) < .01");
            await page.ExecuteScriptAsync("stepClip('ArrowLeft')");
            await expect("arkiveSkills.player.time === .5 && Math.abs(testJoint.position.x - 1) < .01");
            await page.ExecuteScriptAsync("document.getElementById('animationPlay').click()");
            await expect("!arkiveSkills.player.paused");
            Console.WriteLine("PASS: paused skill steps, pose rewind and render diagnostics");
        }
        Console.WriteLine($"PASS: {(embedded ? "Boss Attacks" : "Asset Viewer")} binds body tracks across sets, seeks and rejects root-only clips");
    }

    private static bool DrawSprite(ShaderCacheIndex index, string textures, GameShaderPlan plan, string blend)
    {
        const string factory = "fparticledynamicparametervertexfactory";
        var shader = new ParticleShader(plan.ShaderId, plan.Declarations, plan.Function, plan.ConstantBuffers,
            plan.Samplers, plan.Inputs, plan.InstructionCount) { Sampling = plan.Sampling };
        var material = new ParticleShaderSet(plan.MaterialMap, plan.ExactVariant, blend, true,
            new Dictionary<string, string> { [factory] = plan.ShaderId },
            new Dictionary<string, ParticleShader> { [plan.ShaderId] = shader }, []);
        var assets = new ParticleEditorAssets(new Dictionary<string, ParticleEditorTexture>
        {
            ["test"] = new(null, "translucent") { Shader = material }
        }, new Dictionary<string, string>());
        float[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var group = new NativeParticleGroup("test", factory, identity, -1,
            [0, 0, -2, 0, 1, 1, 1, 1, 0.5f, 1, 1, 1, 2, 2, 0, 0, 0, 1, 0, 0],
            plan.ConstantBuffers.GetValueOrDefault("ark_cb0") ?? [], 0, [1, 0, 0], [0, 1, 0], 0, [0, 0], [1, 1], false);
        var depth = new byte[64 * 64 * 4];
        var frame = new NativeParticleFrame(identity, [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1.002f, -1, 0, 0, -0.2f, 0],
            1, 0, [group], [], 0, 64, 64, depth, Enumerable.Repeat((byte)128, depth.Length).ToArray());
        using var renderer = new NativeParticleRenderer(index, textures, software: true);
        NativeParticleResult Draw() => renderer.Draw(frame, assets, CancellationToken.None);
        var hidden = Draw();
        Program.Check(hidden.Groups == 1, $"Native sprite not submitted: {hidden.Summary}");
        Program.Check(hidden.LitPixels == 0, $"Particle visible through foreground: {hidden.Summary}");
        var pixels = new byte[depth.Length];
        var composed = renderer.Draw(frame, assets, CancellationToken.None, pixels);
        Program.Check(composed.Composed && Enumerable.Range(0, pixels.Length).All(i =>
            i % 4 == 3 ? pixels[i] == 255 : Math.Abs(pixels[i] - 128) <= 1), "Occluded particles changed scene colour.");
        var clear = pixels.ToArray();
        var bright = frame with { Colour = Enumerable.Repeat((byte)250, depth.Length).ToArray() };
        Program.Check(renderer.Draw(bright, assets, CancellationToken.None, pixels).Composed &&
            Math.Abs(pixels[0] - 250) <= 1 && pixels[3] == 255, "Display-referred highlights changed behind hidden particles.");
        var smaller = frame with { Width = 31, Height = 31, Depth = new byte[31 * 31 * 4],
            Colour = Enumerable.Repeat((byte)64, 31 * 31 * 4).ToArray() };
        Program.Check(renderer.Draw(smaller, assets, CancellationToken.None, pixels).Composed &&
            Math.Abs(pixels[31 * 31 * 4 - 4] - 64) <= 1, "Native resize or padded-row copy failed.");
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(depth.AsSpan()).Fill(1);
        var visible = Draw();
        if (visible.LitPixels > 0)
        {
            Program.Check(renderer.Draw(frame, assets, CancellationToken.None, pixels).Composed &&
                !clear.SequenceEqual(pixels), "Native composition did not update when the depth changed.");
            var baseline = pixels.ToArray();
            foreach (var mode in new[] { "BLEND_Modulate", "BLEND_ModulateAndAdd" })
            {
                var filter = new ParticleEditorTexture(null, "translucent") { Shader = material with { BlendMode = mode } };
                var alternate = assets with { Textures = new Dictionary<string, ParticleEditorTexture> { ["test"] = filter } };
                Program.Check(renderer.Draw(frame, alternate, CancellationToken.None, pixels).Composed,
                    $"Native {mode} was not composited.");
                Program.Check(renderer.Draw(frame, assets, CancellationToken.None, pixels).Composed && pixels.SequenceEqual(baseline),
                    $"{mode} contaminated a subsequent frame.");
            }
            var incomplete = frame with { Omitted = 1 };
            Program.Check(!renderer.Draw(incomplete, assets, CancellationToken.None, pixels).Composed,
                "A partial native frame was presented.");
        }
        return visible.LitPixels is > 0 and < 4096 && visible.Png is { Length: > 0 };
    }
}
