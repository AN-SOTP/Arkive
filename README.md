# Arkive

**A Windows mod workbench for the Western/global Steam version of Lost Ark.**

Arkive lets you search Lost Ark’s game files by name, inspect models and effects in 3D, and share edits as portable `.arkive` mods. It validates your working files, rebuilds affected Unreal Engine 3 packages and keeps hash-verified backups for restoration. The project includes a Windows desktop app, a command-line interface and a reusable core library.

Arkive is an **AGPL-3.0-only public preview**; the current version is on the [Releases](https://github.com/AN-SOTP/Arkive/releases/latest) page. This repository contains current source, tests, build infrastructure, dependency notices, GUI screenshots and application artwork/icon. No game packages, exported game assets, databases, mods, personal settings, credentials or historical development checkouts are distributed.

**Using Arkive always carries inherent risk. Creating, sharing or using mods may result in account suspension or a permanent ban.** There is no guarantee against crashes, client repairs, incompatibility, data loss or account sanctions. Use a client you are authorized to access and keep independent backups.

Mods contain or are derived from Lost Ark game data owned by its rights holders (Smilegate and Amazon Games), which Arkive does not license to anyone. Selling access to that data is commercial use of someone else's property, and anyone who does so carries that risk alone. Paywalled mods are not welcome in this project's issues, discussions or releases, and I request that no modifications made via Arkive are paywalled in any way, and are made publicly available.

Arkive operates on files **while the game, launcher and anti-cheat are closed**. It does not inject code, attach to the game process, disable anti-cheat or provide runtime hot-swapping. Closing those processes and passing Arkive's validation do not eliminate the risks above.

## Screenshots

The mod examples use fictional data. The Asset Library, 3D viewers, maps, [Music](#user-content-music), [Sounds](#user-content-sounds) and login screens use a local game installation. The outfit photos show a custom mod in game. These are examples, not downloadable mods.

### Visual Asset Library

In **Explore → Asset library**, search by filename or in-game name. **List** puts icons beside the names. Switch to **Gallery** to compare larger thumbnails without losing your search or selection. [See all library views and filters](#user-content-asset-library-1).

| List | Gallery |
|---|---|
| [![Asset Library list with item icons, object names and the selected asset’s details](docs/screenshots/asset-library.png)](docs/screenshots/asset-library.png) | [![Asset Library gallery with resizable item tiles and the inspector open](docs/screenshots/asset-library-gallery.png)](docs/screenshots/asset-library-gallery.png) |

### Edit Mods

In **Workshop → Edit mods**, search for assets alongside your draft. Add a single working file or prepare a mesh with its linked textures and materials.

![Arkive mod editor with demonstration working assets and asset search](docs/screenshots/edit-mods.png)

**Outfit options…** lets a headwear take the place of the character's hair and gives an outfit a material of its own, so other outfits sharing the game's material keep their look. **Import texture set…** writes a painting tool's pictures into a material the way the game expects.

![Arkive Outfit options window with demonstration material slots](docs/screenshots/outfit-options.png)

![Arkive Import texture set window with demonstration pictures](docs/screenshots/texture-set.png)

### Custom Outfit Mods

A full asset replacement mod made with custom assets: a new outfit mesh and its own textures, shown in game.

| | |
|---|---|
| ![A full asset replacement outfit mod with custom assets, on a plain background](docs/screenshots/custom-outfit-mod-preview.png) | ![A full asset replacement outfit mod with custom assets, in game](docs/screenshots/custom-outfit-mod-in-game.png) |

### Mod Library

In **Mods**, select a mod to see its assets, conflicts and apply plan. Here, Ember armour has priority 20 and overrides Violet armour at priority 5. Nothing changes in the game until you apply.

![Arkive mod library with demonstration priorities and asset details](docs/screenshots/mod-library.png)

### Asset Viewer

Open a mesh to inspect its materials and animation. Here, Thaemine, Master of Darkness is displayed using **Game shader** with [Direct3D 11](#user-content-3d-viewers-and-direct3d-11) enabled.

![Thaemine, Master of Darkness in the D3D11 Asset Viewer with blue emissive armour](docs/screenshots/model-viewer-thaemine.png)

Use **Preview with edits** to compare your working files with the original. Below, the same model and camera show Death Incarnate Kazeros’s original golden wings and a violet glow from one material edit. Toggle **Your edits** with **E** to switch between them.

![Death Incarnate Kazeros with the original golden wings and the Lighting panel open](docs/screenshots/model-viewer-kazeros.png)

![The same model with Your edits enabled and the wing glow changed to violet](docs/screenshots/model-viewer-edits.png)

### Zone Viewer

Search a zone's name to open its map. Every part is grouped (terrain, sky, fog, lighting and colour grading, effects, characters, meshes, materials, textures) and marked as this map's own or shared with other maps, so a recolour changes only what you mean it to.

![Arkive Zone Viewer listing Final Day's terrain parts, which maps share each one, and a terrain material's colour settings](docs/screenshots/zone-viewer-parts.png)

**Export Zone Kit…** (Early Preview) saves everything a map uses into one folder: its 3D scene as glTF with terrain, lights and cube maps, every texture once, the characters it sets with their animations, effect data for rebuilding effects by hand, cutscenes, sound sets and videos. A list of every file, and of anything left out with the reason, is saved with it. **Explore → Sounds** has **Export Set…** and the Asset Library has **Export Effect Data…** and **Export Animations…** for individual exports.

![Arkive Export Zone Kit window with its choices for a demonstration map](docs/screenshots/zone-kit-export.png)

### Recolour

Preview a colour change before writing it to your mod’s working files. Here, **Two-tone** gives six textures a blue base and gold highlights. Each pair shows the original on the left and the preview on the right.

![Recolour preview of six Death Incarnate Kazeros textures with blue and gold highlights](docs/screenshots/recolour.png)

### Skill preview

Player classes, bosses and other NPCs play their skills from the game's own skill data, with animations, equipment and supported effects attached to their sockets.

| | |
|---|---|
| ![Kazeros, Abyss Lord, playing an attack with its blue effects in the skill preview](docs/screenshots/skill-kazeros.gif) | ![Echidna playing an attack with her wings, effects and a cracked-ground decal in the skill preview](docs/screenshots/skill-echidna.gif) |
| **Kazeros** | **Echidna** |
| ![Thaemine playing a flying-sword skill in the skill preview](docs/screenshots/skill-thaemine.gif) | ![Serca with her broom starting an attack in the skill preview](docs/screenshots/skill-serca.gif) |
| **Thaemine** | **Serca** |

### Boss Attacks (Early Preview)

**Explore → Boss attacks** shows where a hit lands and when its warning appears. The 2D map below shows Belgardin’s forked attack. The two 3D frames show separate cues in the same variant of attack No. 15.

![Belgardin's two fan-shaped ground warnings on the 2D map with a timeline of the attack](docs/screenshots/boss-attacks-map.png)

| Counter window | Just Guard warning |
|---|---|
| ![Belgardin highlighted blue during a Counter window](docs/screenshots/boss-attacks-3d.png) | ![Belgardin highlighted yellow during a Just Guard warning](docs/screenshots/boss-guard.png) |

Open **Audio** on a 3D attack to see which sounds can play automatically and which need a manual choice. **Voice** lets you choose Auto, English or Korean for the session. The viewer matches localized clips by Wwise bank and sound node, keeps shared effects and the current take, and labels any fallback. Missing media stays listed by source ID.

![Belgardin No. 2 at 3.30 seconds with the Audio panel showing four single-source cues and four manual choices](docs/screenshots/boss-audio.png)

### Music Library and Player

In **Explore → Music**, browse the soundtrack by raid and gate or switch the Jukebox to a grid of covers. The [music guide](#user-content-music) explains how to queue a gate and switch phases.

![Arkive’s Music tab showing Thaemine Gate 4 recordings and the selected battle theme](docs/screenshots/music.png)

| Illustrated list | Cover grid |
|---|---|
| ![Jukebox with Swords Crossed selected in the illustrated list](docs/screenshots/music-list.png) | ![The same track selected in the Jukebox cover grid](docs/screenshots/music-covers.png) |

The player stays at the bottom of Arkive as you switch pages. Use the star to save the version you’re hearing, drag the waveform to seek or mark **A** and **B** to repeat a passage.

![Music player with artwork, waveform, A–B repeat, favourite star, shuffle and volume](docs/screenshots/music-player.png)

### Tweaks (WIP)

Small changes to the game's own windows: extra information, extra buttons and quicker steps. Install them from **Customise → Tweaks**, then switch each one on or off and change its options in game from the **Arkive Tweaks** menu.

![Arkive Tweaks tab with Install All Tweaks, Faster Launch and the list of tweaks](docs/screenshots/tweaks.png)

### Live in game example

Mods made with Arkive, running in Lost Ark.

**Kazeros 2-3 Cutscene**

https://github.com/user-attachments/assets/1f6c9379-cdef-4ee6-ab5f-9dbd0af5e39a

**Character creator**

https://github.com/user-attachments/assets/d1f532b4-41b6-44d6-9351-42392d6c7d74

**Echidna Raid Cutscenes**

https://github.com/user-attachments/assets/81b639c8-ce7a-41b1-869f-009deb6645c7

## Contents

- [Install and first run](#user-content-install-and-first-run)
- [GUI workflow](#user-content-gui-workflow)
  - [Visual Asset Library](#user-content-asset-library-1)
  - [Outfit Swap](#user-content-outfit-swap)
  - [Animation mods](#user-content-animation-mods)
  - [Character Studio and presets](#user-content-character-studio)
  - [Simple Upscale](#user-content-simple-upscale)
  - [Tweaks, Audio Limits and buff priorities](#user-content-tweaks)
  - [Music](#user-content-music)
    - [By location](#user-content-music-locations)
    - [Raid music and gate order](#user-content-raid-music-and-gate-order)
  - [Sounds](#user-content-sounds)
  - [3D viewers and Direct3D 11](#user-content-3d-viewers-and-direct3d-11)
  - [Boss Attacks](#user-content-boss-attacks)
- [Game names and metadata](#user-content-game-names-and-metadata)
- [CLI workflow](#user-content-cli-workflow)
- [How it works](#user-content-how-it-works)
- [Game updates and recovery](#user-content-game-updates-and-recovery)
- [Reporting a problem](#user-content-reporting-a-problem)
- [Application updates](#user-content-application-updates)
- [Build and release](#user-content-build-and-release)
- [Limitations and known issues](#user-content-limitations-and-known-issues)
- [Privacy, security and licensing](#user-content-privacy-security-and-licensing)

<details>
<summary><strong>Install and first run</strong></summary>

<a name="install-and-first-run" id="user-content-install-and-first-run"></a>

<details>
<summary><strong>Requirements</strong></summary>

<a name="requirements"></a>

- Windows 11 is recommended, 64-bit x64-compatible. The installer allows Windows 10 1809+, but .NET/OS support depends on edition and lifecycle; see [Microsoft's supported OS list](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md). Older Windows and Windows on ARM are not verified Arkive targets.
- A Western/global Steam Lost Ark installation; write access to its Packages folder when applying/restoring mods.
- Space for exports, decoded packages, staged builds and original backups. A large kit can use several times its source package size.
- The 3D viewers require the Microsoft Edge WebView2 Runtime, even when Direct3D 11 renders the scene. Hardware acceleration is recommended for complex effects and arenas.

</details>

<details>
<summary><strong>Installer</strong></summary>

<a name="installer"></a>

1. Download the latest `Arkive-Setup-X.Y.Z-win-x64.exe` from [Releases](https://github.com/AN-SOTP/Arkive/releases/latest). Optionally compare `Get-FileHash -Algorithm SHA256 PATH` with the release's `.sha256` file.
2. Close running Arkive instances, run the installer and choose destination/shortcut options.
3. Open **Explore → Library setup** (or **Asset library → Index settings**), select your client’s `EFGame\ReleasePC\Packages` folder and choose **Build / update index**. The indexer reads packages without renaming them.
4. Arkive builds the in-game name mapping when a page first needs it. To build it manually or choose a different language, select **Build game DB** and point it to `EFGame\data2.lpk`. See [Game names and metadata](#user-content-game-names-and-metadata).

The per-user installer needs no administrator access and installs to `%LOCALAPPDATA%\Programs\Arkive`. It includes the .NET runtime, UModel, Crunch, SDL and SQLite. You don’t need Visual Studio, Python or QuickBMS to use the installed app. Upgrades keep the separate data folder.

The preview installer is **not Authenticode-signed**. Windows may show an unknown-publisher/SmartScreen warning. Verify trusted source and hashes; hashes are not publisher signatures.

</details>

<details>
<summary><strong>Data and existing libraries</strong></summary>

<a name="data-and-existing-libraries"></a>

Installed Arkive keeps `mods`, `staging`, `cache`, `backups`, `logs` and downloaded `updates` under `%LOCALAPPDATA%\Arkive`. Application upgrades/uninstall preserve this folder. Uninstall does not restore the game: restore active mods first.

Each session writes a log to `logs` with the Arkive, Windows and .NET versions and every mod's state. Attach it when reporting a problem.

Source/portable builds retain project-root behavior. Set `ARKIVE_DATA_ROOT` to use an existing library or another drive. This does not automatically move another checkout's data:

```powershell
$env:ARKIVE_DATA_ROOT = 'E:\ArkiveData'
& "$env:LOCALAPPDATA\Programs\Arkive\Arkive.App.exe"
```

Use a trusted local folder, not the game's Packages directory. Avoid simultaneous instances against one data root. Back up the whole data folder for migration: shared `.arkive` files are portable, but drafts, source evidence and restore receipts are separate.

</details>

</details>

<details>
<summary><strong>GUI workflow</strong></summary>

<a name="gui-workflow" id="user-content-gui-workflow"></a>

Press **Ctrl+K** to find a tool, mod or asset from any workspace. Use the picture button in the header to change the artwork and accent colour, including **Serca** and **Belgardin**, or choose **Random on each launch**.

| Workspace | Start here to… |
| --- | --- |
| **Mods** | Import and enable mods, resolve conflicts, preview changes or restore the game. |
| **Workshop** | Create and edit mods, combine outfits and presets in [Character Studio](#user-content-character-studio), adjust proportions or swap outfits. |
| **Explore** | Search assets, characters and NPCs, inspect boss attacks or browse sounds and music. |
| **Customise** | Change the login screen, fonts or language and manage [tweaks and audio limits](#user-content-tweaks). |
| **Tools** | Check index status, review game updates, run diagnostics or manage package projects. |

<details>
<summary><strong>Asset Library</strong></summary>

<a name="asset-library-1" id="user-content-asset-library-1"></a>

**Explore → Asset library** has three views of the same search results. **List** shows icons beside names, **Gallery** has resizable tiles and **Technical** shows the underlying package and object information. Switch views without repeating the search. Star items to find them in **Favourites**, or use **Recent** for previews opened this session.

The inspector shows the source of each picture. A game icon represents an item, not a render of the mesh. Check **Appearances** when several items use the same mesh. Some assets have only a type icon. Hide the inspector to give the results more space.

Search **All names and filenames** by package filename, object, class or in-game name; the index includes assets whose class is not moddable. Filter by asset type and class: a base body's class filter also finds the classes built on it, so Female Warrior shows Slayer and Valkyrie skins too. From a result you can inspect it in UModel, browse its package, export it, copy its identity or follow its relationships, each labelled as a database link, a verified dependency or a candidate.

An in-game name leads to what the game really draws for that item, NPC or prop: its mesh and the textures named after it, its materials and its effects, read from the game's own look files. So crafted (Skin Crafting) outfits, armour and chest pieces, weapons, vehicles and a boss's separate parts are found by name as well as shop outfits, including pieces whose mesh is shared between colours or whose materials belong to another class.

The index is resumable and keeps itself up to date: each time the Asset Library is opened, Arkive lists again the packages a game update or applied mods changed, and forgets packages the game removed. It waits while Lost Ark is running, and leaves a first or near-complete listing (many minutes) for **Build / update index**.

**Preview** (or double-click a mesh) opens the Arkive Asset Viewer:

- Every LOD of skeletal and static meshes from Arkive's own decoder, with LOD and UV switching, wireframe, normals, skeleton and sockets, UV layout, material IDs, vertex colours, texture channels and screenshots. PgUp/PgDn steps through the results.
- Select **Game shader** under **Colours** to preview supported materials, including packed masks, glow and transparency. Compare with colour recipes or stored textures, or use **Export colours** to save the colours as textures. The first preview can take longer while Arkive indexes the game’s shaders.
- **Animation** plays the character's own animations (idles, emotes, dances, walking and running), so clipping shows in motion. **Hair and cloth motion** adds spring motion to supported weighted bones during ordinary animation playback. Turn it off to inspect the original clip. Keyed bones keep their animation. The preview has no cloth collision solver. **Lighting**, **Game environment** and **Sky** light the model with the game's own environment maps and skies, with a sun you can aim and recolour and a few presets.
- **Preview with edits** shows a mod's edited mesh, pictures and material values on the clean asset and refreshes when they are saved; **Your edits** (E) switches back to the original. The view also refreshes when a package it reads changes, for example after Apply.
- For renderer controls, fallback modes and performance information, see [3D viewers and Direct3D 11](#user-content-3d-viewers-and-direct3d-11).

Pause an animation, full action or skill and press **←** or **→** to step one frame at a time. If a dropdown or text field has focus, click the preview first.

When both versions exist in a package, choose **View High mesh** or **View standard mesh** to switch between them. These are separate assets and can have different materials. For compatible outfits, toggle **Body motion** during an animation or choose **Test motion** to see a brief impulse. These preview controls do not change the mod.

**Skills** (a tab of the Asset Viewer) plays a class's or an NPC's skills from the game's own action files: each stage's animation, equipment and supported effects with their timing, attachments and scale. Open a boss model such as Kazeros's `MN_CNCS_00_SK` to list the skills of every NPC that uses it. Tripods and alternative effect sets are listed separately, and skills play at 0.1× to 1× speed. NPC skills have no names in the game's text, so they are listed by the developers' (Korean) names.

**Zone names** are searches too: type Final Day and a map card appears above the results, and results name the maps an asset is used in. Map cards and map results are left out when a class filter is set or the asset type is one maps do not hold. **Open in Zone Viewer** lists the map's parts by kind (terrain, sky, fog, lighting and colour grading, effects, characters, meshes, materials, textures), each marked **Only this map** or **Shared with N other maps**, with **Recolour and add to mod**, **Add selected to mod** and **Export selected…**. Its **3D Map (Early Preview)** tab draws the whole map with its baked lighting, fog and colour grading; it is very rough, and many areas will not look as they do in game.

</details>

<details>
<summary><strong>Create</strong></summary>

<a name="create"></a>

1. Choose **Workshop → Create mod** or **New mod** in the Mods workspace. Enter a name and optional version, author and description. **Create mod** saves a draft and opens **Edit mods** without changing the game.
2. Expand **Add assets**, search and select results. **Add asset only** prepares one editable GLB, PNG/DDS or material project. **Add mesh + textures/materials** prepares a skeletal mesh with every texture and material it uses. References start excluded; tick **Include** only for assets your mod should replace. Where a package holds two same-named textures or materials, the working list shows their group so they can be told apart. You can also select an asset in **Explore → Asset library** and use **Add asset only** or **Add mesh + linked assets** in its inspector.
3. **Preview original** opens meshes in the Asset Viewer and textures and materials in UModel. Extraction shows its progress and can be cancelled.
4. Select a working asset and use **Open edited file**, **Working folder**, **Replace file**, **Compare with original** or **Edit material**. When a working mesh is saved again (for example from Blender), Edit Mods checks it as soon as you come back to Arkive: a mesh that would be refused shows **Fails mesh check** and lists each problem with what to do.
5. **Save mod** validates the included edits and writes a `.arkive` file. New mods start disabled; saving is not installing.
6. **Preview changes** shows the result without changing files. **Save and apply** saves, enables, shows the plan and applies after you confirm.
7. **Share** saves and validates before copying the portable file where you choose.

</details>

<details>
<summary><strong>Edit</strong></summary>

<a name="edit"></a>

Choose **Mods → Edit mod**, or use the mod selector in **Workshop → Edit mods**. Missing working copies are prepared against a verified clean client (from verified backups when a mod is installed), and existing working edits are kept. Edit, save, then preview or apply with the game closed.

**Recolour…** recolours every selected picture, material and effect at once (all of them when nothing is selected), with a live before-and-after preview. **Tint** keeps each colour's shading and takes the new hue; **Two-tone** repaints in a main colour and puts a highlight colour on the lightest details and glows. You can limit it to one colour range or the light areas, and **Lighten** lifts surfaces a material dims on purpose. Pictures start from the game's colours, so trying again replaces the last recolour, unless you changed them elsewhere. In the Asset Viewer's **Skills** panel, **Recolour this model and its effects…** adds a boss's or class's pictures, materials and skill effects to a mod and opens Recolour on them.

Ctrl-click toggles rows, Shift-click selects a range and Ctrl+A selects every row. **Remove selected** works on all selected assets. Pane sizes, density, theme and banner choices are remembered.

</details>

<details>
<summary><strong>Character Studio (preview)</strong></summary>

<a name="character-studio" id="user-content-character-studio"></a>

Use **Workshop → Character Studio** to see how an outfit, a character preset and several mods look together **before applying anything**. Set up the [asset index and game database](#user-content-install-and-first-run) first. You can start without a preset or a free in-game preset slot.

1. Choose a class, search by outfit or asset name and double-click a chest piece or full outfit. Alternatively, choose **Open preset…** and select an extracted Western or Korean `.cus` file to preview the head first.
2. Add compatible pieces. Headwear, eyewear and earrings have separate slots. A full outfit replaces both Chest and Legs. Turn off **Base hair** if a headwear item supplies its own hair.
3. Switch from **Original** to **Enabled mods** to compare the combined result. Choose **This mod only** to isolate one mod, or **Working files** for included working copies of enabled, saved mods. **Refresh** reloads edits without resetting the camera.
4. Open **Preview sources** to see which assets won by priority and which parts could not be resolved. A blocking tie shows the original asset. **Creator scene** tries one of three in-game backgrounds in D3D11 and falls back to studio lighting if unavailable.

Opening a preset is temporary. Give it a name and choose **Save copy** to keep the original in Arkive’s local `character-presets` folder. **Remove saved copy** deletes only the library copy. **Clear preset** keeps your outfit.

The preview combines the Western client’s base face morphs and facial rig with the preset’s sliders, skin and hair colours, eye settings and makeup. **Preview sources** lists the resolved meshes, morphs, rig controls and material overrides. A mod’s edited values take precedence. If a mod replaces the face mesh, Studio skips the preset morphs rather than risk applying them to unrelated vertices.

This is an approximation: slider mapping, regional faces and hairstyles, cosmetics, lighting and gloss can differ from the game. Decal placement, two-tone hair and some class-specific controls aren’t reproduced. Unsupported controls keep their original values in the file.

**Export Western…** creates a new `.cus` file outside the game’s Customizing folder with the USA region tag, preserving the remaining bytes. It does not install a preset or guarantee that the client will accept it. Older 210-byte appearance layouts are preview-only.

</details>

<details>
<summary><strong>Simple Upscale</strong></summary>

<a name="simple-upscale" id="user-content-simple-upscale"></a>

**Workshop → Simple upscale** reshapes player bodies and outfits, and the NPCs Brelshaza, Echidna, Nineveh, Serca and Beatrice, without Blender. Search for an outfit piece and choose **Open in proportion editor** (tick **Open the whole outfit** for its other pieces too). Sliders cover the arms and neck, breasts or chest, waist and belly, hips and buttocks (including height), and legs; the model changes as you move them. **Save as mod** saves a new mod with each piece reshaped.

For a skirt stored on a separate top, include the matching lower piece in the selection. Preview and export use the lower surface to keep close-fitting fabric outside the body as thigh depth changes. The correction respects the loose-clothing switch; it cannot predict every pose or in-game cloth movement.

- **Contour sliders** adjust belly and thigh fullness, upper and lower belly, waist sides, outer hip curve, lower buttocks and inner, outer and front thighs. **Belly fat** tapers up through the ribs and chest.
- **Body motion** shows controls for the selected pieces. Adjust breast and hip response and stiffness separately, and use hip damping to reduce bounce. Double-click a label to reset it. Play an animation or choose **Test motion** for an approximate preview. Changing shared spring settings can affect other outfits and classes that use them.
- **Belly motion** and **Thigh motion** add joints to verified pieces only. Try Female Warrior `237a` with **Open the whole outfit** checked. Set each to 0% for off, 100% for the reference motion or up to 200% for a stronger response. Other outfits may support only some controls or none at all.
- **Custom mesh…** works on one selected piece. Pick a matching saved mod or an Arkive replacement GLB with a single LOD, shared vertex buffer and matching skeleton. Choose **Reshape · keep weights** to preserve its skinning, or **Restore motion…** to transfer missing breast or hip weights where supported. Save as a separate mesh mod, keep the original textures enabled and give the new mod higher priority.
- Each area is found from the bones that move it, so tight clothing and the body under it change together and an outfit's pieces keep meeting at their seams. Every class of a base body shares its tuning.
- **Loose clothing follows the body** and **Hair follows the body** (on by default) move skirts, capes, sashes and hair with the body so it does not grow through them.
- Thickness, shape and placement change; height and limb length do not, because the skeleton and animations set them. Saving runs the usual skeleton and animation checks.
- **Match physics** (in the editor beside **Save as mod**, and beside the preset buttons) also fits the body's collision shapes, the chest, pelvis, thigh and spine capsules that hair, skirts and capes swing against, to the new shape and saves them in the mod. The game keeps one set per class (every Slayer and Female Warrior class shares one), so a mod with Match physics changes the physics for all of that class's outfits; when several such mods are on, the one with the higher priority wins, and at the same priority the most recently saved one.
- **Presets** keep both shape and motion settings. **Apply preset to selected outfits** or **Apply preset to every outfit of its body** saves one mod and reports motion coverage by outfit. If none of the selected pieces support a requested motion control, turn it off or choose compatible pieces. When reshaping a batch, review the time and space estimate first. **Stop** keeps finished pieces in a draft.
- To change a saved upscale mod, right-click it in **Mods** and choose **Edit Simple Upscale** (or open it in **Edit Mods** and choose **Edit in proportion editor**). The editor's button then reads **Update mod** and saves into that mod; if it is on, choose **Apply changes** to put the new shape in the game. A body-wide mod (or one with more than 20 pieces) opens in one outfit as a preview, Nightwear when it has it; saving reshapes every outfit of its body again (or all of the mod's pieces), with progress and **Stop** in **Simple Upscale**.
- A mod changes the outfit for every character you see wearing it. Very large values can still make pieces overlap.

</details>

<details>
<summary><strong>Outfit Swap</strong></summary>

<a name="outfit-swap" id="user-content-outfit-swap"></a>

**Workshop → Outfit swap** puts any player outfit in place of another, on any body: for example an Assassin's anniversary outfit worn as a Slayer's class skin. Search on the left for the outfit to wear and on the right for the one it replaces, by in-game or object name. The class box above each list shows one class's own skins and its body's outfits. Select one of each and choose **Preview swap…**; right-click an outfit to open it alone in the Asset Viewer.

- The outfit is moved onto the other body's skeleton and given that body's shape, learned from costumes the game makes for both bodies. The first swap between two bodies learns this (about a minute); later swaps reuse it.
- Cloth that would end up inside the new body is pushed back out. Bare skin takes the new body's shape, skin picture and layout so it matches the head and skin tone, and bare hands are the new body's own. Feet and shoes keep their shape, see-through cloth stays see-through, and panels hanging at the back follow the back rather than the arms.
- **Materials → Auto** favours original materials for transparency, glow and animated textures. **Keep original** uses the source outfit’s materials, so its package must remain installed. This also changes the receiving item’s looks in `data4.lpk`, including colour variants. **Repaint** uses the receiving outfit’s shaders and bakes colours into its textures, so dyeing in game has no effect.
- **Feet → Auto** keeps closed boots and detailed footwear. **Keep original** keeps the source feet. **Recipient** uses the receiving body’s feet where exposed skin and compatible geometry allow.
- **Shared hair** defaults to **Unchanged**. Choosing a compatible style (00–07) replaces that hairstyle on the receiving body **across all outfits**. Check collars and headwear in the preview before saving.
- **Body shape** reshapes the swapped outfit with your Simple Upscale mod or preset for that body. Where both mods change the same pieces, give the swap the higher priority.
- The preview shows the new body's face and hair and plays its animations. **Save as mod** saves the swap through the usual mesh, skeleton and animation checks.
- Outfit Swap is not 100% accurate, and there will be issues: see [Limitations and known issues](#user-content-limitations-and-known-issues).

</details>

<details>
<summary><strong>Animation mods</strong></summary>

<a name="animation-mods" id="user-content-animation-mods"></a>

Open **Explore → Animations** to search a class's actions by name, command, ID or sequence. Double-click a row or press **Enter** to open its clip in the Asset Viewer. Right-click for preview and modding options. If a name occurs in multiple animation sets, pick the intended set in the inspector.

For linked multi-stage actions such as **Brutal Impact**, choose a variant and **Preview full action** to watch its sections together. The displayed order follows the recorded stage links, including repeated clips. **Load weapons and VFX** adds the class’s default weapons and recorded skill effects. Toggle **Weapons** and **VFX** separately in the viewer, even while paused. For a faster animation-only preview, uncheck **Load weapons and VFX** before opening it. This does not simulate live inputs, hit checks or server-triggered effects. Replacements still target individual clips.

1. Pick a target, for example **Slayer · Female Warrior → Surprised** (`/surprised`). Check for other classes and world interactions using the same animation. Replacing a clip affects all of them.
2. Choose one of these three workflows:
   - **Retarget GLB…** or **Retarget FBX…** — use an existing humanoid animation from another rig. Arkive maps the joints to the selected character and fits the motion to the target clip. For loops, set **Plays** (1–4) before importing. One play keeps the original ending; repeats return to the start on the last frame. Check the mapped joint count and fitted speed.
   - **Export rig… → Load GLB…** — animate the exact target skeleton. The exported GLB contains a neutral pose without the original keys. Keep the hierarchy, local rest pose, root and timing unchanged. Bake one linear clip with a key at every frame at the displayed rate. Use rotations and permitted translations only; omit meshes, extra nodes and scale tracks. **Load GLB…** validates the edit without retargeting.
   - **Compatible animation** — swap in another clip from the same animation set with matching timing, such as **Encourage** (`SC_CheerUp_1`). No external file is needed.
3. Use **Compare in 3D** to switch between the original and replacement. Check hands, feet and loop seams. **Clear** returns to the compatible animation list. Name your mod and choose **Add to Mods** (initially disabled) or **Save .arkive…** to export it. In **Mods**, enable only one replacement for the target, then **Apply changes** with the game closed.

**Automatic retargeting requirements**

- Export one upright humanoid with a rest pose and one animation, up to 128 MiB and 10 minutes. Both formats recognise Mixamo, common Unreal mannequin and Bip001 bone names. Missing core joints, ambiguous skeletons and incompatible hierarchies are rejected.
- For **GLB**, use a self-contained glTF 2.0 file with float animation keys and positive, uniform joint scales. Linear, stepped and cubic spline keys are supported. For **FBX**, bake the motion into one take.
- Arkive scales pelvis displacement to the target’s leg length where allowed, keeps the game root fixed and leaves unmapped joints in their local rest poses. It does not import meshes, audio or effects. Joint placement and foot contact can differ between body types.

You can replace individual clips for skills, movement, stances, emotes and interactions. Arkive preserves the target’s timing and events. Custom clips require a verified target rig. Unresolved references and clips without usable timing or tracks cannot be replaced.

The Windows installer includes the FBX reader and animation encoder. No Blender installation is required. For a source build, run `./tools/animations/Build-AnimationTools.ps1` from the repository root before building Arkive. The script retrieves pinned versions of ufbx, ACL and RTM. Same-set swaps don’t need either helper.

</details>

<details>
<summary><strong>Particle effects and interface</strong></summary>

<a name="particle-effects-and-interface"></a>

**Particle effects** are a mod type: search for an effect, **Preview** it in its own window, or add it in **Edit Mods** and choose **Edit effect**. The window plays the effect live and shows each change as it is made: tint colour and strength, and multipliers for brightness, opacity, size, lifetime, spawn rate and speed, with emitters you can hide one by one.

**Interface movies** (the game's HUD and menu movies) are a mod type too, and interface names are searchable, so "health bar" finds the picture that draws it. In Edit Mods, **Edit colours** recolours a texture whole or one named part of an interface atlas at a time.

</details>

<details>
<summary><strong>Music</strong></summary>

<a name="music" id="user-content-music"></a>

Open **Explore → Music** for the soundtrack. On the first visit, Arkive checks the sound index, reads the sound banks and looks up English Jukebox titles in the background. You can switch pages while it loads. Returning to Music reuses the loaded catalogue. Use **Refresh** after a game update. If the titles are unavailable, you can still browse the audio events.

Choose **Jukebox** and use **Illustrated list** or **Cover grid** next to the filters. Both layouts keep the same selection, sorting and right-click actions. If your installation lacks artwork for a track, you can still find and play it by title.

Use **+ Queue** for one recording or **+ Queue results** for all matching recordings in list order. In raid and dungeon albums, the latter button reads **+ Queue visible**. Both actions keep the version you selected. An exact event name or source ID selects the matching version.

Open **Queue** beside the track details or use the queue button on the player from any page. The list shows playback order, including shuffle. **Up next** stays visible in Music while you browse. Adding more tracks keeps a **Play next** choice in place. Removing the current item lets it finish and continues with its successor.

The queue shows individual lengths, a total for one pass and the estimated time left, including the chosen loop counts. Right-click a cue to **Play from here** or move it to the top or bottom. Use **⋯** to clear played tracks, remove duplicates or clear the queue. Duplicate removal keeps distinct versions and loop counts. **Undo** restores the last queue edit, including a cleared queue.

Expand **Where this plays** to open a specific area, scene, raid gate or Jukebox entry for the recording. **Back to previous selection** restores your filters and version. **Area reference** means the level assigns that event to a music volume. **Scene reference** means the game schedules it on a scene track. A **Listening arrangement** is Arkive’s gate order. **Unresolved** means there is no confirmed area or scene assignment for this event. Hover over a label or link for details.

Music playback uses 32-bit floating point at the source sample rate and channel count. Parts with different rates use a shared clock and band-limited conversion. The player applies the volume before sending audio to Windows through shared WASAPI. If a recording would exceed full scale, Arkive reduces the gain equally across channels for that recording. Crossfades and overlapping cues are mixed separately. Hover over the playing version for the output format and any gain limit. The game’s encoding, Windows mixer and audio device still affect what you hear. WAV and FLAC exports remain 16-bit.

* Search by title, album, boss, area, event name or source ID. Choose **Jukebox** to compare 2D and 3D versions. **Favourite** saves the selected version. **Favourites only** narrows the current search, collection and album to starred entries. **Compare** looks for closely matching recordings with similar durations. A waveform match is a suggestion. A shared source means the events actually use the same clip.
* Choose **By location** and select a place, then choose **Area music** or **Story scenes**. Search for a zone ID, replay title, event or source. Try **Ereonnor · 10501** or **Nia Village · 11401**. [How locations are matched](#user-content-music-locations)
* Search **All music** for `Thaemine G4`, `Thaemine Gate 4` or `Thaemine gate:4` to find recordings for that gate. Denouement accepts searches such as `Denouement G2 Solo`, `Denouement G2 Hard+` and `Denouement 2-3`.
* **+ Queue gate** appends a listening arrangement for the gate, even when search or stage filters hide some cues. It turns off shuffle and single-track repeat. **Play queue** starts at the beginning. Double-click the highlighted entry to start at the newly added gate. **Join queued cues** prepares the next recording. Use **Game events** to inspect each recording’s playback purposes and original names. See [raid music and gate order](#user-content-raid-music-and-gate-order).
* Hover over waveform lines and the label under the waveform to identify segment changes, loop passes, the playhead and scheduled switches.
* To change raid phase, play one cue and select another. Choose **At next exit** or **Crossfade now** in the details panel. The bar above the player shows the destination and time remaining. **Resume at** lets you return to a timed playlist you left earlier.
* Right-click a track to play it next, queue it, favourite the selected version, compare recordings, inspect the event or export audio. Right-click a queue item or related recording to show it in the library. The queue and favourites are saved with your settings.
* A coloured symbol marks the current recording even while you browse another row. Return to Music to see its selected version. If filters hide it, use **Show playing track** to clear them.
* Double-click a track or press Enter to play. The player stays available across pages. Drag the waveform to seek, use **A** and **B** to repeat a passage and **×** to clear it. Repeat one track, the queue or just the loop. Choose **Intro + loop** to hear supported intros and loops. **Full cycle** repeats every segment in the specified order. A **cue timing only** label indicates that the in-game mix may differ. Select individual clips for alternative takes and interactive music.
* **Export** renders the selected version as a tagged WAV or FLAC. Choose a loop count and an ending. Volume and A–B practice points only affect listening. **Inspect** opens the original sound controls. Listening and exporting do not replace game audio.

<details>
<summary><strong>Music player</strong></summary>

<a name="music-player"></a>

![The persistent music player with track artwork, favourite, transport, waveform, A–B, shuffle, repeat and volume controls](docs/screenshots/music-player.png)

The player stays at the bottom of Arkive when you switch workspaces. Click the track title to return to its entry. The player’s star always acts on the version you’re hearing, even if you’re comparing another recording in the library. The vertical line in the waveform marks the start of the next segment or loop. Hover over a marker to see its exact time.

</details>

<details>
<summary><strong>Music by location</strong></summary>

<a name="music-locations" id="user-content-music-locations"></a>

On first use Arkive reads the installed game's levels and caches their music references. The cache is checked against the game tables, trigger archive and package file metadata. **Refresh** rebuilds the links. The player can still load ordinary recordings when location data is unavailable.

* **Area music** follows the zone's level and its streamed packages to each music volume's entry event. The names of sublocations describe the volume or event. Some zones share the same level. Overlapping volumes, quests and character position can change which recording plays.
* **Story scenes** shows music events on enabled scene tracks. Times are relative to that scene. English replay names require a matching zone, trigger unit, remote event and scene timeline. Hover over the track details for the source package and track.
* Selecting one location shows the individual events, including different areas that share the same recording. **+ Queue results** adds each recording once. Expand **Unresolved at this location** for events without a confirmed playable arrangement. Some clips remain available separately by their original event names.
* **Jukebox** keeps its own arrangements and song IDs. Titles and durations alone cannot establish a location match. For example, replay 1001418 in Nia Village calls source 43559702 at 36.396 seconds. A different recording, 313795450, has the same length.

</details>

<details>
<summary><strong>Raid music and gate order</strong></summary>

<a name="raid-music-and-gate-order" id="user-content-raid-music-and-gate-order"></a>

In **Explore → Music**, choose **Raids** or **Abyssal Dungeons** and pick an activity. The **Gates** selector appears beside the activity for encounters with multiple checkpoints. You can filter by stage or search for a boss, event name or source ID.

When a gate number has been reused, a search such as `Kayangel G1` finds the current fight. Add **Legacy** to find the original encounter. Try `Vykas Legacy G1` for Morphe, `Kayangel Legacy G1` for Skygate Nelasia or `Ivory Tower Legacy G3` for Firehorn. The **+ Queue legacy** button adds only the original gate’s music.

<details>
<summary><strong>One recording, multiple uses</strong></summary>

<a name="one-recording-multiple-uses"></a>

A row represents one playback arrangement. **Game events** in the details panel lists where that recording is used. Selecting an event updates its purpose, original name, versions and inspection target. Search, stage and activity filters match the individual uses. When several match, Arkive favours ordinary battle and ready cues over skips and setup events. Saved queues and favourites retain the original event and version keys.

For example, a **Stairs of Worship** transition and **Abyss Lord Kazeros · Ready** both use playlist 28611325. Both play source 998009821 with the same timing. They share a row. The two game events still have different actions, and the resume action has no directly editable clip.

The comparison checks source identity, order, trims, segment boundaries, repetition counts and the loop start. Where different IDs have matching timing, size and audio formats, Arkive checks the full WEM data with SHA-256 before grouping. If a read fails, the sources stay separate. Different mixes, cuts and intro arrangements can share a song title and still have their own rows.

</details>

<details>
<summary><strong>Activity guide</strong></summary>

<a name="activity-guide"></a>

* **Abyss Raid · Argos** has three phases in the Temple of Reconstructed Memory. Gate 3 puts the introduction before the main phase, despite its higher event number. Choose a weather cue manually for an alternative. The default queue avoids playing every weather change.
* **Epic Raid · Behemoth** uses Neglected Ancient Ruin and Behemoth's Hideout. Their loading events are `DesertedAR` and `BeheN` in the mode bank.
* **Guardian Raids** groups music by hunting ground, alongside shared victory, defeat and final-minute cues. Look under **Raids** for **Mystic**, **Kaishuter** and **Tarkal** as well. These albums group related music without assuming a gate order.
* **Legion Raid · Thaemine** has four gates. Valtan and Vykas have two current gates. Kakul-Saydon and Akkan have three. Brelshaza has four. The older Vykas and Brelshaza encounters are accessible separately.
* **Legion Raid · Brelshaza → Gate 4** includes **Brelshaza · Battle** and **Battle continuation**. The game calls the final encounter gate 6 internally. The battle starts with a separate localized recording that fills the playlist’s empty first segment. The second segment loops. Choose **Illusion** under either battle cue to hear the alternate music. The encounter decides when to switch mixes.
* **Legion Raid · Brelshaza · Legacy** has separate filters and queues for **Original gate 2** and **Original gate 5**. Try `Brelshaza Legacy G2` for Prokel, or `Brelshaza G5` for Brelshaza, Monarch of Nightmares. The Prokel queue plays the outside group’s music and then the inside duel so you can hear both perspectives. The fifth gate offers the main battle track and the Skill B layer separately. The ready event prepares clips but its own music is unresolved in this client.
* **Abyssal Dungeons** includes Kayangel, Ivory Tower of Chaos, Horizon Cathedral and the earlier dungeons. Dungeons with their own entrance and no internal checkpoints are listed separately. The retired Firehorn fight is in the Ivory Tower legacy album.

</details>

<details>
<summary><strong>Where the titles come from</strong></summary>

<a name="where-the-titles-come-from"></a>

The Jukebox links its own events to English titles through `TownMusic.PlayMusic` and `TownMusic.MusicName`. Choose **Other → Music Box of Memories** for an additional set of directly named recordings. Arkive matches the sound bank and event in `CumulativePointMusic.AkEvent`, checks the prop ID and classification in `Prop`, then reads `CommonActionDesc` in `GameMsg_English`. Only explicit playback prompts supply a title. For example, interaction 680000 identifies `BGM_Memories_MBProp_AnotherSalvation` as **Second Salvation**. If the lookup fails, the original event name is still available.

Arkive checks all music sources for a shared Jukebox source ID or identical WEM content. If a whole clip has one unambiguous match, the title can appear in the list. The details panel identifies a match inside a longer arrangement by source ID. Search still finds the original event names and source IDs. Zone, boss and scene labels describe where a cue is used. They are separate from soundtrack titles.

The December 2026 review covered 994 table databases, 255 Jukebox entries and 3,844 other music entries. It found 11 explicit Music Box prompts. There was no general event-to-song table for the rest of the catalogue. Of 115 candidate source pairs with the same channel count, rate and sample count, two had identical WEM data.

| Jukebox title | Jukebox source | Other source | What the match establishes |
| --- | --- | --- | --- |
| Dear Friends (#4010) | 351022808 | 83430391 | The alternate playback events use the same recording. |
| Apocalypse Poem (#5026) | 261732192 | 797240252 | This source plays inside longer Thaemine arrangements. The title applies only to this part. |

The opening of Thaemine Gate 4 event `bgm_valhatrond_ed_04_m06_prop_startfinalkamen` and **Thaemine, Conqueror of Stars** (#5027) have the same length and very similar musical content. Their WEM data and decoded samples differ. Arkive uses the title as a descriptive cue label. A direct link to the Jukebox recording remains unverified.

</details>

<details>
<summary><strong>Play a gate in order</strong></summary>

<a name="play-a-gate-in-order"></a>

1. Choose the encounter and gate. For **Kazeros Raid · Denouement · Final Day**, choose **G2 · Solo / Normal** for 2-1 or **G2 · Hard+** for 2-1 through 2-3.
2. Select a cue and choose its queue gate button. This appends the gate to your existing queue, turns off shuffle and single-track repeat, and applies **Loop plays** to looping recordings. The gate uses the album and route, even when search, stage or favourites filters hide some of the music.
3. Choose **Play queue** to start from the top or double-click the first new entry to start the gate. Move or remove cues to customise the order.

With **Join queued cues** enabled, Arkive prepares the next raid or dungeon recording during the last 20 seconds of the current one. It plays every segment and requested loop pass before joining on the same audio device. You can still choose a manual switch. A–B, **One** and **Loop part** hold the current track. If the next recording loads too late or needs another channel layout, regular queue playback takes over and a gap is possible.

Gate queues estimate a listening order. They omit setup and reset events, skip-only alternatives and consecutive duplicates. Where a transition already includes the next phase's loop, it plays once as a single arrangement. **+ Queue visible** adds each visible recording once in list order.

**Scene transition** marks music started by a cutscene, such as Lauriel’s second phase. **Separate part** means a layer or unmuted track is available to play on its own, but its timing or balance depends on the game. Select a version to hear it. Arkive leaves these parts out of automatic gate queues.

**Scene timing** uses the interval between two events on the same track when the second event stops the first playlist and starts or resumes a different one. The gate queue selects this version for the linked pair. The full cue stays available separately. A scene can end a cue early or leave a gap before the next event. Battles, player actions and retries can change the timing outside these scenes.

</details>

<details>
<summary><strong>Read the waveform</strong></summary>

<a name="read-the-waveform"></a>

Hover over a line to see its timestamp and meaning. A segment boundary can be inside a single loop pass. The intro marker separates the one-time opening from the repeating section. Later loop markers count whole passes. A and B enclose your repeat selection. A scheduled switch has its own destination marker. The moving line shows the current position. Hover over **Track**, **Intro**, **Loop**, **Outro** or the A–B readout below the waveform for details.

</details>

<details>
<summary><strong>Switch phase during playback</strong></summary>

<a name="switch-phase-during-playback"></a>

1. Play a raid or dungeon recording, then single-click another encounter entry or select another clip. Double-clicking still starts fresh playback.
2. In **Raid phase**, choose **At next exit** for a switch at the next segment exit after the destination is ready. A plain clip offers **At track end**. You can also right-click a raid track, queue item or related recording to schedule this switch.
3. Choose **Crossfade now** to blend over one second instead. This can be shorter near the end of a recording. While waiting for an exit, use **Crossfade now** or **Cancel** in the bar above the player. Once the transition becomes audible, let it finish.

Pause holds the transition. Seeking cancels a pending switch. Clear an A–B loop before scheduling a new phase. The selected repeat mode carries over. For an extended listen, set **Loop part** so the current phase can continue while you decide when to switch.

When you return to a timed playlist you left earlier in this listening session, **Resume at** offers its saved position. Arkive preselects this when the event explicitly resumes that playlist without a corresponding stop. You can always choose to start at its entry. Closing the player or starting a fresh track clears these positions.

The destination is decoded before the switch and rendered at the current device rate. The player mixes the incoming lead-in and outgoing tail where the cue markers provide them. When a recording has an exposed edge, a four-millisecond taper reduces clicks without changing the cue time. When a lead-in or tail would overload the output, the player reduces gain equally on both channels and smoothly restores it. The last recording can ring out after the exit marker. Exports save the selected recording individually. You can listen with the game closed.

</details>

<details>
<summary><strong>Try Thaemine, Gate 4</strong></summary>

<a name="try-thaemine-gate-4"></a>

* Search for `bgm_valhatrond_ed_04_m02_ready`. The event resumes playlist 525582070. One pass plays source 75526553 five times, 902093467 once, then 75526553 five times. **Loop plays** repeats the whole cycle.
* The battle event `bgm_valhatrond_ed_04_m04_battle_kamen` resumes 26609474 and prepares 525582070 in a paused state. Its first version plays the resumed intro and loop. The other playlist is still available in the version list.
* **Thaemine Revisited** is the replay name for M03. During **Apocalyptic Poem**, the same scene track posts a transition at 140.004 seconds. Its event name ends in `_skipend`, but the timeline schedules it during the scene. The gate queue follows it into playlist 668814192 before **Return to Arkesia**.
* Search for `valhatrond_ed_04` and select **Multi-playlist** to see the event that prepares four playlists. Right-click a related recording to open it or add it to the queue.

</details>

<details>
<summary><strong>Where the timing comes from</strong></summary>

<a name="where-the-timing-comes-from"></a>

For a continuous playlist, Arkive follows the bank's segment order, repeat counts, entry and exit cues, trim and clip positions. An indefinitely repeating final segment leaves the intro outside the loop. When a repeating parent contains only finite segments, the cycle includes all of them. The player, seeking, waveform, WAV and FLAC export use the same sample timeline.

A **cue timing only** preview preserves the sequence but can omit a custom fade or overlap. Random choices, ambiguous layers, unsupported jumps and bridges stay available as clips. For events involving several playlists, Arkive links other events by the exact playlist ID. A shared source or similar audio alone cannot establish a phase change.

</details>

<details>
<summary><strong>What the local banks establish</strong></summary>

<a name="what-the-local-banks-establish"></a>

Arkive follows play, pause, stop, resume and mute actions when they identify a single audible playlist with supported timing. These are listening previews. A resume action alone cannot identify a particular clip for replacement. Counts and mappings may change after a game update.

<details>
<summary><strong>Kazeros and the Death maps</strong></summary>

<a name="kazeros-and-the-death-maps"></a>

The local level minimaps name zones 37541–37546 `LV_KUR_DEATH_ED_01_PS` through `06_PS`. Arkive uses `ZoneBase` for map order, `ZoneEpicGate` for checkpoints and the English text in `ZoneEpicGateCheckPointRewardDisplay` and `GameMsg` for boss names. The music list follows the encounter phases, so one map can span two subgates.

| Event prefix and cues | Album and gate | Boss or area |
| --- | --- | --- |
| `death_01` | Act 4 · Fortress of Destruction, Gate 1 | Covetous Master Echidna |
| `death_02` | Act 4, Gate 2 | Armoche, Sentinel of the Abyss |
| `death_03` | Denouement · Final Day, Gate 1 | Abyss Lord Kazeros |
| `death_04` | Denouement, Gate 2-1 | Archdemon Kazeros |
| `death_05` cues 01–05 | Gate 2-2, Hard+ | Land of Death and Order |
| `death_05` cues 06–07 | Gate 2-3, Hard+ | Land of Death and Order |
| `death_06` | Gate 2-3, Hard+ | Collapsed Diaspero |

Cue numbers restart on each map. Solo and Normal end at **Raging Sandstorm Within Illusions** (`04_m11`, trigger 203 in zone 37544). Hard and above take **Beyond the Storm** (`04_m12`, trigger 204) to zone 37545. Gate 2-3 begins there with **The Final Hour** and **Protector of Order Kazeros**, then continues into zone 37546 with **Diaspero Collapses** (replay 3755113, `06_m01_scene_fallingcastle`). The conditional **Kazeros · Time Reversal · Mechanic** in Gate 2-2 and the later field music remain individually selectable. Existing personal queues retain their saved choices.

</details>

<details>
<summary><strong>Other shared maps</strong></summary>

<a name="other-shared-maps"></a>

Akkan gates 2 and 3 share zone 37072. Brelshaza gates 2 and 3 share zone 37092. Arkive uses the named approach and ready events to estimate the boundaries. The old Brelshaza gate 2 and 5 cues have a separate **Legacy** album to keep them out of the current four-gate order. Other gate numbers may come from the event name alone.

</details>

<details>
<summary><strong>Final Act locations</strong></summary>

<a name="final-act-locations"></a>

The `LoadingSound` field in `ZoneBase` links events to maps. English area names and the order of the available scene replays give the browsing order. Where the replay list has no title, the label describes the music event.

| Prefix | Zone | Area |
| --- | --- | --- |
| `ContLand_D` | 12042 | Contaminated Land |
| `TrisionF_D` | 12043 | Trixion |
| `CastleAbs_D` | 12044 | Abyssal Fortress |
| `FateChamber_D` | 12045 | Contract Chamber |
| `ConDeath_1end` | 12046 | Diaspero Territory |
| `Trix_1end` | 12047 | Trixion |
| `RealmByndGt_1end` | 12048 | The World Beyond the Rift |
| `CradleOdr_1end` | 12049 | Cradle of Order |
| `ColFaterania_1end` | 12050 | Collapsing Petrania |
| `CereVictory_1end` | 11628 | Allied Forces Site of Triumph |
| `BVictorySite_1end` | 11614 | Velyonar Site of Triumph |

Quest 4500433 starts at the Allied Forces Site of Triumph and its English objectives concern the war memorials. Velyonar has the events `gloriousending` and `newbeginning`. These support an ending sequence. The local tables checked do not identify an exact quest trigger for those two events, so their position after the memorial is an estimate.

</details>

<details>
<summary><strong>Cradle of Order</strong></summary>

<a name="cradle-of-order"></a>

In the local English GameMsg table, the keys `tip.name.floor_lv_kur_cradleodr_1end_d_ps_1` and `tip.name.floor_lv_kur_cradleodr_1end_d_ps_-3` match the Cradle of Order zone and End of the Abyss area in entries `tip.name.zonebase_12049` and `tip.name.area_12049_04`. You can search for either name. These labels identify the level. They do not prove which quest or floor triggers every cue, so the matching events remain under their Final Act sound bank.

</details>

</details>

</details>

</details>

<details>
<summary><strong>Sounds</strong></summary>

<a name="sounds" id="user-content-sounds"></a>

![Sounds in Explore showing Kazeros search results, lengths, clip counts and the Listen and replace and Export Set controls](docs/screenshots/sounds.png)

Open **Explore → Sounds** (**Customise → Sounds** in 0.9.0) to play the game's sound effects, voices and music and replace clips with your own audio. Search by a sound's name: the names are the developers' own (bgm for music, vox for voices, Korean boss names such as kazeroth for Kazeros; some bosses are translated for you). Right-click a sound and choose **Add to Favourites** to mark it, and switch on **Favourites Only** to list just your favourites.

**Listen and replace** (or a double-click) opens the sound's clips with playback controls. **Replace with audio file** takes a .wav, .mp3, .ogg, .flac, .m4a or .wma file and writes it into the game's audio files (close Lost Ark first). For music, **Fit sound bank to new length** (on by default) changes the song's timing in the sound bank so a longer or shorter file plays through and loops; without it, a longer file is cut with a fade and a shorter one ends in silence. **Restore original** and **Restore all sounds** put the game's audio back byte for byte. Arkive checks each loose-file backup against the current original before writing. If the backup differs, Arkive preserves it and stops. Fitting updates every eligible placement of the clip, including linked intros. The confirmation lists shared uses.

</details>

<details>
<summary><strong>Login Screen</strong></summary>

<a name="login-screen"></a>

**Customise → Login screen** brings back the screen of an earlier update (Eclipse, Kazeros, Kurzan, Vern, Voldis, Elgacia, Papunika and more) behind the login and server select menus, with its own music and ambience. Pick a tile and **Use this screen**: Arkive writes that video over the current screen's file and points the screen's music at the chosen one's. **Back to the game's own** puts everything back byte for byte. It shows the next time Lost Ark starts, and a game update replaces it. Faton's video is in a format Arkive cannot read yet.

![Login screen gallery with Eclipse selected and Act 1 ending still in use](docs/screenshots/login-screen.png)

</details>

<details>
<summary><strong>Language</strong></summary>

<a name="language"></a>

**Customise → Language** shows the game's text in Spanish, French or German, which `data2.lpk` still holds even where the game removed them. Arkive writes the chosen language's lines over the English ones; untranslated lines stay in English, and French and German stopped getting new translations when they were removed. Each tile shows how much is translated. Arkive keeps a copy of every translation, so a language the game later drops can still be used. Voices are not changed. **Back to English** puts `data2.lpk` back byte for byte.

</details>

<details>
<summary><strong>Tweaks</strong></summary>

<a name="tweaks" id="user-content-tweaks"></a>

**Customise → Tweaks** (Early Preview) changes the game's own interface code to add information, buttons and shortcuts. **Install All Tweaks** builds them into the game's interface files from clean copies and installs them like a mod; **Remove All Tweaks** puts those files back. **Faster Launch**, which skips the publisher logos and seizure warning, is installed on its own. Close Lost Ark before installing or removing.

**Audio Limits** raises the maximum for system voice, UI, music, dialogue, ambient sounds, effects and jukebox to 140%. It leaves current volume levels, master volume, microphone and voice chat alone. It has its own controls here, separate from **Install All Tweaks**, **Remove All Tweaks** and the Mods list.

1. Close Lost Ark. Switch back to English and disable and apply any Game Data mods before installing. Arkive checks the settings archive and mixer against supported Western builds (including 27436153 and 27780391) and refuses unrecognised files.
2. Choose **Install Audio Limits**. Arkive backs up and verifies both changes. You can then reapply your language and compatible table mods. Mods editing the same slider limits are blocked.
3. If an update resets only the sliders or the mixer, the status tells you which part is still at 140%. Choose **Repair Audio Limits** to restore the missing change or **Remove Audio Limits** to undo the remaining one. Keep the original backups in Arkive’s data folder.

In game, press Esc and choose **Arkive Tweaks** at the bottom of the menu: tick a tweak to turn it on, untick it to turn it off, and change its options there. Keep Arkive running while you play so those choices are kept for next time.

**Buff Icon Stacking** has a **Choose buffs…** button on its card in **Customise → Tweaks**. Search by name or ID, then add a buff, add all its variants or expand the ID count to pick specific ones. Keep support buffs alongside your choices or untick that option to show only your picks in the top row. **Save selection** keeps the choices even when the tweak is off. Only active buffs move, and the game's visible icon limit still applies.

If you installed tweaks before the picker was added, close Lost Ark and use **Install All Tweaks** once. Enable **Buff Icon Stacking** in the game. Later edits to the list take effect within a few seconds. **Reset to support only** followed by **Save selection** restores the original layout.

- **Information:** Combat Power on Tooltips (what an item would add to your Combat Power), Combat Power per Gold in the auction house and market, Market Price on Tooltips, Compare With Me (your gear beside an inspected player's), Bracelet Reroll Judge, Astrogem Processing Advisor, Lobby CP in the party finder, Title Icons Only (name tags show a title's icon without its text), Stagger Numbers on Skill Tooltips (estimated from log data), Loot Auction Fair Bid, Box Odds on Tooltips (work in progress), Slot Tweaks (item properties at a glance, including bracelet effects), Buff Icon Stacking, Additional Top Currencies and the Extended Escape Menu.
- **Quicker steps:** Fast Advanced Honing, Fast Paradise, Auto-Dismiss Stone Faceting Results, Next Item Button, Chest Opening Tweaks, Market Tweaks, Exchange Max Button, Universal Storage Claim and Bracelet Dismantle by Stat (work in progress: puts bracelets with any of the stats you tick in the dismantle list; you press Dismantle).
- **Interface:** Audio Limits extends seven playback sliders to 140%. Edit UI moves and resizes the HUD's pieces, with the skill bar split into parts, and Spotify Player adds a small player for the Spotify app under the minimap.
- **Automation:** Auto Pull Up (work in progress) presses a hosted lobby's Pull up again while its box is ticked, also with the Find Party window closed, and Ready Check Tweaks can accept the ready check (off by default).

**Support Combat Power:** After logging in or changing builds, open your own profile and let the gear, engravings, gems and Ark Grid details load. Combat Power on Tooltips, Combat Power per Gold, Compare With Me and Bracelet Reroll Judge use your active role. Support estimates weigh Buff Power and Shield & Heal separately. They hold your current Max HP constant when comparing gear, so swaps that change HP may differ from the game. Some item effects require English tooltips.

Tweaks are newer and less tested than other mods: some read English text and only work on an English client, and a game update can stop one working until Arkive is updated. See [Limitations and known issues](#user-content-limitations-and-known-issues).

</details>

<details>
<summary><strong>3D viewers and Direct3D 11</strong></summary>

<a name="3d-viewers-and-direct3d-11" id="user-content-3d-viewers-and-direct3d-11"></a>

Arkive uses **D3D11** by default when available in the Asset Viewer, Character Studio, skill previews, Boss Attacks, the particle and proportion editors, Outfit Swap and the 3D map. The Windows desktop app still uses WebView2 for controls, scene setup, poses and displaying frames. Character shading uses the game's material inputs for skin, hair and clothing where available. Reflections, highlights and lighting can still differ from the client.

1. Open a mesh in **Explore → Asset library** and choose **Game shader** under **Colours**. This controls how materials are shaded. **D3D11** controls which renderer draws them.
2. Open **Lighting** to compare the same model under different lights. The **Studio** preset is useful for judging edits without the map’s lighting. For a raid location, use **Explore → Boss attacks → 3D view → Arena** where available.
3. Hover over **D3D11** to see the active backend. **Hardware** uses your GPU; **WARP** is a software fallback and can be slower. Toggle **D3D11** off to compare with WebGL.

For supported player meshes, **Lighting → Creator** uses the class’s character creation lights in Direct3D 11. WebGL and previous shading use Studio instead.

Click **ⓘ** next to **D3D11** for a snapshot of the renderer and its last frame. If the renderer reports a problem, the button changes to **⚠ Renderer**. Choose **Copy diagnostics** to include the fallback reason and available timings in a report.

**Native scene** means Direct3D draws the model and effects. **Hybrid** uses WebGL colour and depth for the scene and Direct3D for supported effects. Unsupported materials can use a colour recipe or stored textures. A matching game shader does not guarantee that lighting, reflections or glow will match the game.

For supported game cubemaps, Direct3D reads six reflection levels from the package and uses the stored spherical harmonics for diffuse light. The model and map viewers share the same sampling code. Older probes can still use the filtered PNG path. The reflection maps are static. Supported arenas can also use screen-space reflections, which depend on what the camera sees.

The first preview can take longer while Arkive indexes shaders and uploads textures. Switching attacks on the same model reuses its native shaders and textures. Seeking through long effects can be slower than playback because the simulation has to rebuild particle history.

Model screenshots with transparency and colour, surface and lit texture exports also use Direct3D when available. In the particle editor, moving a slider updates the working preview, then rebuilds the native preview when you stop dragging. This does not save or apply your edit.

</details>

<details>
<summary><strong>Boss Attacks</strong></summary>

<a name="boss-attacks" id="user-content-boss-attacks"></a>

**Explore → Boss attacks** (Early Preview) shows a boss's attacks from the game's own data. Pick a boss (search by name or action file), then one of its attacks. The **2D map** draws, from above and to scale on a 1 m grid, where each hit lands around the boss (circles, rings, fans and rectangles), the ground warnings it shows first, the projectiles it places and the way its missiles fly; the timeline and list below say what happens when and where. **Play** runs the attack in time; click a row or a mark on the timeline to see that moment. A warning fills up until its hit lands, and the boss glows blue while it can be countered and yellow while a Just Guard warning shows, as a preview cue. Attacks that split (on a new target, whether a hit lands, at random, towards where most players stand...) say so above the map: pick the way to follow at each split, including staying in a stage where the game allows it. Drag the bars between the lists, the view and the timeline to resize them.

Filter the attack list by **Just Guard warnings** or **Counter windows**. You can also search for **Just Guard** or **Counter**. Click the yellow **Just Guard** or blue **Counter** badge to open a path that includes that cue. If an attack has both, they can occur on different branches. Use **Variant** above the timeline to compare versions. The numbers follow file order, not difficulty. A Just Guard warning shows how long the decal lasts, not the exact input window.

Use **All difficulties** to find Normal, Hard, legacy Hell, Nightmare and Extreme references. **Extreme** groups both event ranks under one badge. Hover it for the original ranks and sources. Event additions appear first. Select **Added patterns** in the evidence filter to see just those entries, including named exclusives and inferred additions with their linked responses. The server controls which actions a raid actually uses. In **Path**, **Unlinked stages** lets you start a stage that has no recorded route from an attack variant. These manual starts stay outside normal playback. Timed transitions follow the destination stored on the stage even when it comes earlier in the file. Area and status checks include a separate no-match result when recorded. For Death Incarnate Kazeros’s fusion explosion (4300084), **Cones cleared** on the three-cone variants selects a complete recorded path for each of the eight possible outcomes. The path shows the number of active explosions. A forward explosion remains on full success and each failed damage check adds one in its direction. Narrow the results with **All evidence** and hover a badge for its source. **Named exclusive** means the original action name explicitly says so. A mode in a name, a changed effect (Δ) or a skill override (rule) does not establish exclusivity. A question mark marks an unverified candidate. **Unclassified** means there is no matching evidence, not that the attack is shared. These filters leave the preview and its separate warning controls unchanged.

To export the catalogue as a tab-separated file, run `arkive boss-attacks "<Packages-directory>" --difficulties --out difficulties.tsv`. Add `--class MN_KZAN_00` for Mordum alone. The export lists matches in the installed client, including legacy records. It is not a list of currently playable raids.

**Projectile angles.** Each missile uses its own launch offset and the turn recorded in the action. For shots with a random-angle setting, the path bar offers **Base angles** and three repeatable **Example spread** previews. The examples treat the setting as a uniform arc centred on the base heading. They illustrate possible variation, not a recording of the server's roll. The event list shows the angle setting and flags target or server placement. Changing the example keeps the current time and updates the 2D map, 3D effects and moving hit areas together.

The 3D preview follows the model’s animation sets, equipment switches and timed part visibility where the action data provides them. Scrub across a switch to see the change.

Pause and use **←** or **→** to step through the selected path. The 3D view uses the animation’s frame rate and stage speed when available. The 2D map and sections without a clip step in 1/60-second increments. **Copy attack details** beside the timeline copies the boss, skill ID, variant, branches, timestamp, difficulty filter and warning settings. In 3D it also includes the arena and renderer diagnostics.

**Audio** lists timed events for the selected 3D path, with the actor, animation and time within each stage. Click a timestamp to jump to the cue. Turn on **Sync audio with attack** and wait for the ready count before playing. **New take** rolls a fresh preview. Scrubbing keeps the selected sounds and looping prepares another take.

**Auto** follows supported Wwise step playlists, weights, shuffle, repeat avoidance, switch defaults, simultaneous layers, play probability, delay, fades and targeted stops. The preview applies inherited gain and pitch with their random ranges. Use the switch selector to try a different bank case. Volume curves, live game state and the game’s precise random choices remain unknown. Single clips can still play without a complete rule tree. Continuous playlists and parameter-driven blends with several clips remain manual.

Click **Audition** to preview a source. **Override with this clip** replaces that occurrence’s automatic choice. For manual cues, check **Use this clip at this time**. Choices clear when the path reloads. Choose **English** or **Korean** under **Voice** to follow the same sound node in that language’s bank, even when the recording has a different source ID. The list shows the selected recording’s ID and labels any fallback. **Auto** uses the default recording.

**Unresolved** means the current catalogue has no playable source for the event. Expand a missing clip count to see the source IDs from the sound bank. The preview follows playback speed, skips earlier cues when seeking and leaves out projectile sounds with unknown trigger times.

**Inspect VFX → Screen effects** enables supported blur, noise and distortion materials for this session. They can flash and are off by default. The inspector distinguishes effects with the same short name and flags missing emitter sources. **Unavailable** lists the effect path and attack step when Arkive cannot load a system, including effects on spawned actors. Hover a loaded effect path for the action file, skill and steps that use it.

The initial 3D view stays close to the boss even if the first attack covers the arena. Changing attacks on the same boss keeps your camera angle and zoom. Select **Fit attack** to frame the new attack, including known summon locations. In **Arena**, warnings and supported ground effects follow the visible floor instead of competing with the platform surface. With Arena off, the preview keeps the flat studio grid.

With an arena loaded, **Raid view** centres the camera on the fight using the arena’s viewing distance and field of view where available. **Fit attack** returns to the wider attack framing.

For a small number of effects missing from the Western game files, **Inspect VFX** shows an approximation count. Uncheck **Show substitute effects** to hide the stand-ins. They only appear in previews and are never used for exports or edits.

Abyss Lord Kazeros has two platforms across three phases. In **Arena**, choose **Phase 1 · Gold** for the opening, **Phase 2 · Abyss** for the second platform or **Phase 3 · Red** for the return to the first platform under red light. The preview starts at Gold when all three placements are available. Choose phases manually because the action file does not specify when the encounter changes platforms.

**Summons** appear on the same timeline as the boss. Teal markers show known spawn points. In 3D, Arkive plays the summoned NPC’s own model, animation and effects when the game files identify its spawn action and position. Try Brelshaza’s *ranged harass* with the status-on branch, then switch to the status-off branch. A spawn action is not the NPC’s full lifetime: server-selected positions, later AI decisions and encounter cooldowns aren’t replayed. Some events therefore have only a marker or a timeline entry. Use the **Summon** shortcut to inspect a linked actor’s attacks separately.

Each attack in the list says whether the game draws a ground warning for the hits the boss deals itself: **no warning**, some of them, all of them, or all of them but only in some game modes. The list under the search box filters on that, and the event list says it hit by hit. A warning in the game's data can carry a list of the game modes (difficulties) it shows in: a boss's ordinary attacks are often warned in Normal and Solo / Matchmaking only. **as in** next to **Warnings** picks a mode, and the map, the timeline, the 3D view and the tags then show the attacks as that mode draws them. The files number the modes without naming them: Normal (0), Hard (1) and Solo (4) are matched from what the game shows, and Nightmare, whose number is not known, is drawn as a mode no list names. What a projectile hits is not counted, since the server places it and its own effect is its warning.

**3D view** swaps the map for the boss itself, with everything else in place: it plays the attack's animations and effects along the same path and time, with the same hit areas and warnings on the ground, and you can turn, move and zoom the camera. The boss keeps the place and facing each stage's animation leaves it in, its hit areas appear around where it then stands, and the camera goes with it; turns the game makes towards a target are not in the files, so a boss that turns round between charges keeps going one way here. The first time for a boss it prepares the model, which can take a minute or two.

The preview also plays timed ground effects and projectile launch, flight and impact effects where the client supplies them. Flight and impact timing are approximate: Arkive cannot replay server targeting or collisions, so multiple shots can overlap. Some lights, distortion and full-screen effects are missing or look different in the preview.

The game names attacks only in Korean for its developers; Arkive shows those names and an English reading of them, word by word. Which attack a boss picks, in what order and at what health is decided by the server. Hits placed on a player or at a spot the server picks are drawn around the boss and marked. Grenades are listed without a path. The first use keeps a copy of the game's hit table (about 50 MB) in Arkive's cache.

**Projectile paths.** The preview uses the recorded launch angle, including rotations on stationary effects. For homing shots with known speed and lifetime, the default projects the initial heading only. Use the **Homing** selector to try a stationary example target ahead, left or right. These curves and the optional random spreads are illustrations, not the game's choice of target, steering or random roll.

**Related actions.** For some attacks, such as Aegir’s giant arms, the files point to a likely counterpart without giving its timing or location. **Related** opens that actor separately. Use **Back** to return. When available, **Example overlay** plays the matching action at the boss’s starting position in the same 3D view. It’s off by default because the placement and timing are illustrative.

In **3D view**, open **Inspect VFX** to see each particle system's emitters, their materials and whether Arkive uses a game shader, an approximation or skips them. Select an emitter to see it alone, then choose **Show all emitters** to restore the full effect. This only changes the preview. When you seek, Arkive replays up to 15 seconds of particle history; very long effects can look different from continuous playback.

Select **Arena** after the 3D attack loads to see the boss at a recorded spawn. This turns on Direct3D and uses the indexed map, its local lighting, fog, reflections and colour grading. When several locations share a boss action file, choose a location in the list. Boss Attacks also checks the minimaps of retired zones whose names are missing from the text database. Brelshaza, Monarch of Nightmares opens at the original Gate 5 placement, with the raid intro available separately. Thaemine’s raid spawns take priority over practice. Final Day restores Archdemon Kazeros’s intact platform when all 38 matching floor sections are present. The first visit builds a local scene cache and can take a while. Select **Arena** again to cancel or return to the previous lighting. The game database, zone mapping and an up-to-date Asset Library index are required.

Arena previews are static reconstructions. They do not replay terrain destruction or phase changes. Where the game supplies matching floor sections, Arkive can show the four quarters together. **Alternate platform** in the location list lets you try a similarly sized platform with the same number of pieces but different map lighting. This is an inferred match, not a recorded spawn or a verified phase assignment.

The arena renderer uses terrain layers, material masks and baked lighting. Directional lights cast filtered shadows from scenery, the animated boss and solid mesh effects. Without a usable sun, the preview uses overhead contact shadows. A spawn is not necessarily the combat position. Terrain, dynamic props, backdrops and lighting can be incomplete, and some bosses have no usable placement. Use the studio view to inspect effects in isolation.

In **Inspect VFX**, check the backend and draw counts. If a visible particle group fails to render, Arkive can fall back to WebGL. Unsupported distortion passes are reported separately. Native scenes support up to 3840 × 2160. Smaller model views can render at up to twice the displayed resolution on each axis to smooth fine detail. Live effects without a scene are limited to 2560 × 1440 and effect snapshots to 1280 × 900.

If you press **Play** while the 3D view or its first native scene upload is loading, the timeline waits at the selected time. This can take several seconds. During playback, pause or scrub to inspect a frame. Counter and Just Guard glows are preview cues tied to the timeline and can be shown without leaving the native arena.

Open **Lighting** in the 3D view to compare **Studio**, **Headlight** and **Unlit** on a paused frame. With an indexed game installation, the panel also offers reflection maps and panoramic backdrops from the game. Choose a preset such as **Daylight** or **Evening**, then adjust the sun by holding Shift and dragging in the view. **Light the model from the backdrop** uses the sky for reflections and ambient light instead of the selected environment map. These presets do not reconstruct a particular raid's lighting.

Arkive sorts translucent sections back to front and particle emitters by their live positions. A particle mesh can use a material override or separate materials for its sections. Intersecting surfaces, overlapping effects, bright beams, screen effects and server-selected targets can still differ from the game. A successful shader draw confirms that a program ran, not that all of its inputs match the game.

For a second view of a problem frame, choose **Inspect VFX → D3D11 snapshot**. This pauses playback and draws only the active effect layer. The boss and floor supply depth but are not drawn in the snapshot. You can isolate an emitter before capturing. Close the snapshot and press Play to resume.

<details>
<summary><strong>Rendering details and diagnostics</strong></summary>

<a name="rendering-details-and-diagnostics"></a>

**Sim** measures C# particle simulation and packing, **draw** measures rendering work, and **readback** measures copying the result back for display. These timings exclude WebView work.

Moving effects can spawn by distance travelled. Ribbons follow attachment poses or up to 32 sequential particle sources, with camera-facing, source-up or world-up orientation. Native simulation supports orbit, vortex, local vector fields, velocity, flipbooks, decals and chains of up to eight source links. Several emitters can send the same named spawn, death or collision event to one receiver. When source names repeat, the preview uses the last named emitter in system order. Cycles, unsupported event rules and unsupported trail modes can still need browser simulation. Spinning cylinders account for the emitter's world-space adjustment flag. Ground-projected native decals use the near and far planes and blend ranges on sampled arena surfaces. These behaviours are approximations based on the module settings.

Arena collision uses sampled ground and a bounded set of nearby steep static faces, not the game's collision meshes, players or moving scenery. Structural surfaces take priority over fine detail. On first use, Arkive rebuilds older arena caches to include additional lighting settings. It prepares model textures and effect shaders while loading the scene, then reuses unchanged particle meshes between frames. Opening a new arena can take longer than replaying an attack.

Live previews extract bright pixels before downsampling. Arena previews use up to five blur scales based on the map's bloom radius and limit glow on already bright surfaces. Direct3D can also multiply the background colour through translucent effects. The standalone snapshot omits bloom, scene distortion and particle lighting, and reports skipped groups. Draw counts do not include effects absent from the simulation or hidden by the viewer.

For a read-only inventory of the game's packages, run `arkive rendering-inventory "<Packages directory>"`. This counts exported objects by class, not the number of working effects. On Windows, `arkive shader-probe "<ReleasePC directory>" [--cache DIR]` builds or reuses a local index, validates indexed base-pass programs with Direct3D 11 WARP and compares the vertex outputs with the pixel inputs. Neither command starts the game. The probe does not render a frame or change the viewer backend.

Add `--particles` to `rendering-inventory` to audit Lost Ark's custom particle modules in `fx_*` packages. Run it on the installed Packages folder so Arkive can read class defaults from the adjacent Engine and EFGame script packages. The report separates class definitions, exported instances, selected inherited fields and unreadable or unresolved data. Zero read errors do not imply a visual match: motion, ground placement and lighting are reconstructed, and the arena uses sampled scenery heights rather than the game's collision system.

</details>

</details>

<details>
<summary><strong>Game tables</strong></summary>

<a name="game-tables"></a>

**Mods → Game tables…** makes a Game Data mod: changes to cells of the game's own tables in `data2.lpk`, such as which model an item shows, which NPCs show a name tag, or camera blur and zoom. Pick a table, find rows by any value and double-click a cell to change it. **Import .sql patch…** reads a LostArkPatcher-style patch of `UPDATE` statements and refuses anything else. Game Data mods follow priorities, Apply, **Restore mod changes** and the game-update check like other mods, and share one write of `data2.lpk` with the Language tab. **More actions → Edit table changes…** adds table changes to any mod.

</details>

<details>
<summary><strong>Import, priorities and deployment</strong></summary>

<a name="import-priorities-and-deployment"></a>

Use **Mods → Import**, drag `.arkive` files onto Arkive, or open one with Arkive. Arkive asks before importing, and new mods are turned on, but nothing reaches the game until you apply. Review, set priority, preview the plan, then confirm **Apply changes**.

If a mod is already in your library, compare the existing and incoming versions before replacing it. The Apply dialog shows progress and verification results. Check the affected files and any remaining steps if verification fails.

- Higher priority wins for the **same asset**. Edits to different assets in one package are combined into one package. Shared physics assets at equal priority use the most recently saved mod. Other equal-priority competing edits block Apply: change priority or use **Make this mod win**.
- **Profiles → Save current selection as…** remembers which mods are on and their priorities. Choose a profile to review the differences, then **Use profile** to stage them. Mods added later are turned off, not deleted. Missing files keep their current settings, and changed files are flagged. **Last applied** recalls the most recent successful selection saved through this window. Profiles are local, not backups of mod files, tweaks or game data.
- **Gallery** and **List** share the selection, sorting and filters. Thumbnails can show a mesh shape, edited texture or material colours; otherwise a type icon is used. Right-click a mod → **Choose local cover…** to supply a PNG or JPEG without changing the shared file.
- **Open in Asset Viewer** is available on the selected mod and in its right-click menu. Inspect a saved mesh in 3D with its textures and materials, without enabling or applying the mod. To choose another mesh or view a texture, select it in **Assets** first. Texture-only mods open in the Texture Viewer. The preview uses the saved archive, not unsaved Workshop edits. Mods with no saved mesh or texture do not show this action.
- **Render mesh preview** in the right-click menu uses the Asset Viewer to render a representative saved mesh with its textures and materials. Select several mods with Ctrl or Shift to render them in sequence. Matching upper and lower pieces from the same package can appear together. This is an isolated preview, not the combined result of your enabled mods. Outfit swaps need an indexed game library. The render is cached locally; a custom cover takes precedence. You can cancel a batch and keep completed pictures.
- **Search Mods** matches names, authors, packs, filenames and asset names. Use the funnel to filter by contents or status. **Look up classes and outfit names…** loads the game database on demand for item names and class filters where links exist.
- The **Assets**, **Conflicts** and **Apply Plan** tables adapt to the inspector width. Select a row and expand **Selected asset details**, **Selected conflict details** or **Selected package details** below the table to see every field.
- Ctrl- or Shift-click several mods to enable, disable, update or pack them together. Right-click a mod to rename it, change its author, update it or delete it.
- When enabled mods change the same assets, a warning above the list names each pair and which mod wins. **Hide** keeps it out of the way until the overlaps change; ties cannot be hidden.
- **New pack…** (or right-click → **Add to pack**) groups mods under one heading whose box turns them all on or off. Each mod keeps its own priority. **Mods → Mod sets** is separate: it manages groups of independently built package projects.
- Enable and priority changes take effect in the game only when you apply.
- Updating a mod also schedules packages it no longer uses for restoration on the next Apply. If an update would replace unsaved working files, Arkive stops the import or skips the file during a scan. Save or discard your edits before trying again.

<details>
<summary><strong>Restoring the original game files</strong></summary>

<a name="restoring-the-original-game-files" id="user-content-restoring-the-original-game-files"></a>

There is no separate restore button for a mod: the **On** ticks say which mods should be in the game, and **Apply changes** makes the game match them.

- **Restore one or more mods:** untick **On** and choose **Apply changes**. A package no enabled mod changes any more is put back from its verified backup; a package another mod still changes is rebuilt without the unticked ones. Until you apply, a disabled mod shows **Disabled · still in game until Apply**.
- Arkive can also modify and restore supported versions of `data3.lpk`. To restore it, disable the relevant mod and choose **Apply changes**.
- **Restore mod changes** puts back modded packages, item looks and table cells. Your ticks stay in place for the next **Apply changes**. Restore sounds, fonts, language, login screen, Faster Launch and Audio Limits separately in their tabs.
- **Apply changes** prepares packages and affected archives (`data2.lpk`, `data3.lpk`, `data4.lpk`) before replacing live files. Keep the game closed and allow space for temporary copies. If installation fails Arkive tries to restore the files and installation records from just before Apply, including any mods that were already installed. Your library choices stay selected.
- If Apply was interrupted, open **Mods → Recover** with the game closed. The CLI equivalents are `arkive-recover <data-folder>` to check and `arkive-recover <data-folder> --confirm` to recover. Use the same Arkive data folder and game installation. Recovery stops if a game file no longer matches either side of the change. Keep the backups and recovery records and investigate the changed files before retrying.
- **Delete mod** (a Mods button, or on right-click) deletes the chosen mods from the library. It refuses mods whose files are still in the game and names them: disable them, choose **Apply changes**, then delete.
- **Game file changed outside Arkive** in the Status column means a file your mods target was changed by something else: another Arkive data folder, another tool or a game patch. Apply is held back so the changed bytes are never built on. If an older Arkive installed mods, choose **More actions → Restore from another Arkive folder…** and pick its data folder (the one holding its `backups` folder); each original is checked by its SHA-256, the replaced file is kept under `backups\replaced-outside-arkive`, and Lost Ark must be closed. Otherwise use Steam's Verify integrity of game files, or after a game patch see [Game updates and recovery](#user-content-game-updates-and-recovery).

</details>

<details>
<summary><strong>Starting up and disk space</strong></summary>

<a name="starting-up-and-disk-space"></a>

- Arkive opens on the last verified Mods list, then checks your mods' files again. You can browse immediately; a note above the list explains when editing is available. Compatible updates keep the startup cache. A new or changed working file triggers a fresh check.
- **Settings → Manage storage…** breaks down disk use by folder and counts shared hard links once. Review just the preview cache or all unused files before confirming removal. Saving limits alone does not delete anything. Preview cleanup targets entries unused for 30 days, then older entries over the selected limit, protecting the most recent 24 hours.
- After Apply, Arkive can keep one alternate build per rebuilt package within the selected budget for that operation. Switching back can reuse verified matching builds. Set the alternate budget to **Off** to favour disk space. Mods, drafts, active builds and backups are protected.
- The other pages read their data when first opened, and the in-game names load the first time a page needs them.
- **More actions → Clean up working files…** lists, then deletes, what nothing can need any more: package builds that newer builds replaced, files finished builds no longer read, working files (edited meshes and textures, effects, materials and other edits) that no mod, draft or kept build uses, and old cache entries.
- **More actions → Release working files…** (also on right-click) frees the space a mod's working files take while it is off. **Apply changes** sets them up again from its `.arkive` file when you turn it on.
- Deleting a mod deletes its working files too.

**Tools → Package projects** keeps per-package rebuild, inspection, bulk install and restore, and cleanup. Prefer the named-mod workflow for normal use.

</details>

</details>

</details>

<details>
<summary><strong>Game names and metadata</strong></summary>

<a name="game-names-and-metadata" id="user-content-game-names-and-metadata"></a>

No game database is distributed. Both the installed GUI and CLI build the in-game-name mapping directly from your client's `EFGame\data2.lpk`, together with what each look draws from `EFGame\data4.lpk`. The GUI does this by itself: the first time a page needs in-game names, and again after a game update, it reads them from the game (a few seconds, shown on the wait card). The names are always the game's own, even while a language or Game Data mod is in the game. To build in another language, choose it in **Explore → Library setup** and **Build game DB**. Progress shows archive decoding and mapping stages; **Cancel DB build** stops the operation. The resulting mapping loads automatically and is remembered for the next launch.

```powershell
$cli = "$env:LOCALAPPDATA\Programs\Arkive\Arkive.Cli.exe"
& $cli database-build 'E:\Games\Lost Ark\EFGame\data2.lpk' --language English
# Optional explicit destination and JSON result; progress goes to stderr:
& $cli database-build 'E:\Games\Lost Ark\EFGame\data2.lpk' --out 'E:\ArkiveData\staging\lpk\arkive-asset-metadata.json' --language English --json
```

The default output is `staging\lpk\data2-fixed\arkive-asset-metadata.json` under Arkive's data root, with the looks beside it (`arkive-asset-metadata.looks.json.gz`). **Load mapping** accepts an existing JSON; a mapping loaded from elsewhere is used as it is and not rebuilt. After a client update the CLI's mapping is rebuilt with `database-build`; refresh verified asset links as needed. Database building does not itself scan every UPK or generate those dependency links.

`index-coverage` checks the result: it counts, for items, NPCs, props and the rest, how many in-game names a search can find at least one asset for, and lists the ones it cannot.

```powershell
& $cli index-coverage $packages --cache "$data\cache\library-index" --metadata "$data\staging\lpk\data2-fixed\arkive-asset-metadata.json" --out coverage.json
```

The builder reads the supported tables read-only; decrypted tables are temporary and only the mapping is kept, and a failed or cancelled build leaves the previous mapping in place. Unsupported protection or schema changes are refused. All outputs stay local; do not redistribute game databases or generated mappings.

</details>

<details>
<summary><strong>CLI workflow</strong></summary>

<a name="cli-workflow" id="user-content-cli-workflow"></a>

The installer includes `Arkive.Cli.exe`. For source builds replace `& $cli` with `dotnet run --project src/Arkive.Cli -c Release --`. `--help` lists all native commands; `--version` prints the version. Most commands accept `--json`. Paths/object names below are examples, not real required asset identities.

```powershell
$cli = "$env:LOCALAPPDATA\Programs\Arkive\Arkive.Cli.exe"
$data = "$env:LOCALAPPDATA\Arkive"
$packages = 'E:\Games\Lost Ark\EFGame\ReleasePC\Packages'
& $cli --help
& $cli inspect "$packages\PACKAGE.upk" --json
& $cli catalog "$packages\PACKAGE.upk" --filter hero
& $cli index-build $packages --cache "$data\cache\library-index" --workers 4
& $cli index-search $packages --cache "$data\cache\library-index" --metadata "$data\staging\lpk\arkive-asset-metadata.json" --query 'Brelshaza' --scope ObjectAndInGameName --limit 50
```

Exports read the game's files only. `export-zone` gathers a whole zone; `export-zone-scene`, `export-effects`, `export-animations`, `export-characters`, `export-cutscenes`, `export-sounds` and `export-videos` save single parts. Music is left out of `export-zone` unless `--include-music` is given, and `--plan` lists what it would save:

```powershell
& $cli export-zone $packages --out 'D:\Exports\Zone' --zone ZONE_ID --family BOSS_FAMILY --plan
```

Use the exact physical package/object identity from your own index. Do not rename client packages. Initialize the data root/game configuration in the GUI before library deployment commands.

<details>
<summary><strong>Shared mods</strong></summary>

<a name="shared-mods"></a>

```powershell
& $cli arkive-inspect 'E:\Downloads\Example.arkive' --json
& $cli arkive-import 'E:\Downloads\Example.arkive' --root $data
& $cli arkive-list $data
& $cli arkive-set $data --mod 'Example' --enable --priority 5
& $cli arkive-conflicts $data
& $cli arkive-plan $data --json
# Review first; game/launcher/anti-cheat must be closed:
& $cli arkive-apply $data --confirm

# Restore packages no longer contributed by this mod:
& $cli arkive-set $data --mod 'Example' --disable
& $cli arkive-plan $data
& $cli arkive-apply $data --confirm
```

Use IDs from `arkive-list` when names collide. Import supports `--enable`, `--priority N` and explicit `--replace`; game installation still needs Apply. `arkive-update` concerns **game-client compatibility**, not application updates:

```powershell
& $cli client-update-check-all $data --json
& $cli arkive-update $data --mod 'Example' --json
# Alternatively, rebase just one of the mod's packages:
& $cli arkive-update $data --mod 'Example' --package 'NAME.upk' --json
& $cli arkive-plan $data
```

Game Data mods can be made from a `.sql` patch, and `game-data-mod` without `--sql` lists the table changes in `data2.lpk` (or in one mod with `--mod`):

```powershell
& $cli game-data-mod $data --sql 'E:\Downloads\outfit-swap.sql' --name 'Outfit swap'
& $cli game-data-mod $data
```

</details>

<details>
<summary><strong>Lower-level authoring</strong></summary>

<a name="lower-level-authoring"></a>

The CLI exposes native project stages rather than the GUI's interactive named draft. Each stage reports a manifest consumed by the next; use actual reported paths.

```powershell
# Texture: export, edit PNG/DDS externally, register a project:
& $cli texture-export-native "$packages\PACKAGE.upk" --object OBJECT --alias ALIAS --out "$data\staging\manual\texture"
& $cli texture-project-create 'PATH\arkive-native-texture.json' --edited 'PATH\edit.png' --workspace "$data\staging\texture-mods" --name 'Example texture' --alpha preserve-original

# Simple upscale: reshape an editable player or supported NPC mesh GLB by area (percent), optionally moving loose cloth and hair too:
& $cli body-proportions 'PATH\editable.glb' --set chest=20 --set hips=10 --loose-clothing --hair --out 'PATH\edit.glb'
# Match physics: print how a class's body collision shapes would fit reshaped pieces (no files change):
& $cli body-physics "$packages\PACKAGE.upk" --object pc_wr_f_00_physics --glb 'PATH\editable.glb' --set chest=20
# Viewer animations: convert a character's AnimSet into the viewer's cached clips:
& $cli model-viewer-animations "$packages\PACKAGE.upk" --animset pc_wr_f_00_ani --cache 'PATH\animations'
# Skeletal mesh: recon, editable export, external GLB edit, validation/registration:
& $cli skeletal-mesh-recon "$packages\PACKAGE.upk" --object OBJECT --alias ALIAS --out "$data\staging\manual\mesh"
& $cli skeletal-mesh-export-editable 'PATH\arkive-skeletalmesh-recon.json' --out 'PATH\editable'
& $cli skeletal-mesh-preflight 'PATH\arkive-editable-skeletalmesh.json' --edited 'PATH\edit.glb' --json
& $cli skeletal-mesh-register-edit 'PATH\arkive-editable-skeletalmesh.json' --edited 'PATH\edit.glb' --workspace "$data\staging\skeletal-mesh-edits" --name 'Example mesh'
```

Static stages are `static-mesh-recon`, `static-mesh-export-editable`, `static-mesh-preflight`, `static-mesh-register-edit`, `static-mesh-compile`. Material stages begin with `material-recon` and `material-create-edit`; use `--help` for their exact options. Modify supported parameter manifests, not guessed raw offsets.

The advanced CLI exposes each texture reconstruction stage, skeletal topology compilation, staged-UPK construction, `package-compose`, bundle readiness and explicit `mod-install`/`mod-restore`. These use native evidence manifests, not a `.arkive` directly. `arkive-migrate $data` converts existing selected package-project assets to portable mods without changing installed game files. Then inspect/enable/plan/apply normally. New interactive cross-package authoring is simplest in the GUI; there is no single CLI equivalent to its named draft form.

Normal exit codes: `0` success, `1` failed/refused or a blocking audit finding, `2` invalid invocation. Read reports/diagnostics even when a command succeeds. Do not casually mix legacy deployment and named-mod deployment; reconcile their exact receipts and conflicts.

</details>

</details>

<details>
<summary><strong>How it works</strong></summary>

<a name="how-it-works" id="user-content-how-it-works"></a>

<details>
<summary><strong>Packages and protection</strong></summary>

<a name="packages-and-protection"></a>

The verified profile uses UE3-derived UPK `FileVersion 868`, `LicenseeVersion 16`, Lost Ark flags `0x44`, extended tables, AES-256-ECB-protected chunk prefixes and LZ4. Arkive reads a logical image, preserves unrelated serialized data, rewrites supported exports/offsets and reconstructs physical chunks/protection. No-op/decode-back and unrelated-export proofs bind outputs to clean source bytes.

The built-in Western/global protection profile is `western-global-steam-v1`. It does not imply support for other regions or future protection layouts. LPK/database archives use a separate protection profile.

</details>

<details>
<summary><strong>Textures and materials</strong></summary>

<a name="textures-and-materials"></a>

Verified paths cover BC1/DXT1, BC3/DXT5, BC5/ATI2, supported Unity-Crunch and UE3 bulk mips. Native manifests retain format/dimension/mip contracts and alpha policy. An edited image keeps the original size, or is exactly 2× or 4× it on both sides (up to 4096×4096): Arkive then adds the larger mip levels above the original ones and updates the texture's size properties. Other sizes are refused. Arkive rebuilds required mip payloads and validates decoded results. Preserve normal-map semantics; colour changes do not permit arbitrary compression/layout changes.

<details>
<summary><strong>Texture maps for artists</strong></summary>

<a name="texture-maps-for-artists"></a>

What each kind of game texture holds, so you know what to paint. A material instance names its textures by parameter (shown in the Asset Viewer's material panel), and file names usually end in a matching suffix. Rows marked *inferred* come from Arkive's colour recipes and have not been checked against the game's compiled shaders yet; treat them as a strong hint, not a rule.

| Parameter | Usual suffix | What it holds |
| --- | --- | --- |
| `texture_diffuse`, `texture_basecolor` | `_d` | Base colour (sRGB). Alpha is opacity on masked and translucent materials. |
| `texture_normal` | `_n` | Tangent-space normal map, DirectX style (green points down). |
| `texture_specular` | `_s` | Specular strength; brighter reads as shinier. *Inferred.* |
| `texture_orm` | `_orm` | Occlusion in red, roughness in green, metalness in blue. *Inferred.* |
| `texture_mask_variation` | `_cm`, `_m` | Colour-variation mask: red, green and blue each pick a region that the material's `diffusecolor_a`, `_b` and `_c` tint. *Inferred.* |
| `texture_emissive` | `_e` | Glow colour, added on top of lighting. *Inferred.* |

**Hair is different.** Two-tone hair materials (`npc_hair_fur_*`, `pc_hair_fur_*`) don't store colour in their diffuse texture. Red is the shading, blue is the two-tone mask and alpha is opacity; the colours come from the material's hair colour parameters. Paint those channels as greyscale masks and recolour the hair through the material instead. NPC hair is verified; player hair is inferred.

**Painting tips:**

- Keep the original size, or exactly 2× or 4× it on both sides (up to 4096×4096). Other sizes are refused.
- Keep alpha where the original has it: removing it makes masked parts solid.
- Keep normal maps DirectX style. When you open a mesh in Blender, Arkive gives it an OpenGL-style copy of the normal map (green flipped) so it shades correctly there; that copy is only for viewing. Flip green back before using a normal map baked in Blender as a game texture.
- Colour edits keep the original compression. A texture with a colour-variation mask can often be recoloured by editing the material's tint parameters instead of repainting it.

Supported `MaterialInstanceConstant` edits cover proven scalar/vector parameters, compatible texture references and supported parent/reference fields. Arkive is not a shader compiler or arbitrary material graph importer. An emissive recolour may also need a material-tint edit. Particle effects and animation events are separate.

</details>

</details>

<details>
<summary><strong>Meshes, skeletons, cloth and morphs</strong></summary>

<a name="meshes-skeletons-cloth-and-morphs"></a>

GLB exports retain supported position/normal/tangent/UV/colour buffers, material sections, joints/weights, reference skeleton and stable vertex identifiers. Topology-preserving edits retain native structure. Topology-capable replacements compile changed LOD0 within bone/section limits and duplicate it into source LOD slots; independently authored LODs are not supplied by this route. Zero-area triangles already present in the game mesh are kept; new ones are refused with their location in Blender coordinates. Some meshes use one material in several slots (pc_sp_av_236b_dress_sk uses its base-body material twice); Blender imports the repeats as `name.001`, `name.002`, and Arkive maps each of those names back to its own slot.

Skeleton comparison checks names, hierarchy/bind transforms. Retarget workspaces help map donors but do not guarantee live animation compatibility. Animation-aware preflight checks weights, bounds and stress poses, not every animation/attachment/physics interaction. Verified cloth/morph links are preserved/remapped; unsupported or incompatible cases are refused. This is not a universal cloth solver, new physics importer or unlimited morph authoring system.

Supported StaticMesh render buffers can be replaced while retaining original BodySetup/collision and non-editable data. Collision is not regenerated. Extensive geometry changes still need sensible target weights, supported UV/colour contracts, material correspondence and attachment expectations. Entirely new skeletons/classes are not automatically accepted.

</details>

<details>
<summary><strong>Asset Viewer and game shaders</strong></summary>

<a name="asset-viewer-and-game-shaders"></a>

Arkive decodes skeletal and static meshes and uses UModel’s glTF export when it cannot verify the native layout. It reads materials, textures and properties from UModel’s export and dump of the same object, and records which packages supplied the scene so it can rebuild the preview when one changes. WebView2 hosts the controls and three.js scene. The native renderer can draw a complete scene, including particle depth, without a WebGL context.

Skills come from the client's data archives: `data3.lpk` holds each class's and monster's action file (every stage's animation and the events it fires: effects with their socket, offset, height, turn, scale, effect set and parameters), `data4.lpk` the look files that name a character's mesh, AnimSets, weapons and parts and the sockets they go in, and `data2.lpk`'s skill and NPC tables name skills and say which action file and model each NPC uses. Particle systems are read from their packages, including modules they share with effects in other packages. The simulation follows Unreal Engine 3's particle modules; values a skill passes to an effect reach only the settings that read a parameter of that name, as in the game. Effects draw in their own high-dynamic-range pass over the scene, test against its depth and fade into the ground through the shaders' own soft-particle code, then are tone-mapped and bloomed in linear light.

Arkive indexes the LZ4-compressed DXBC programs in the game’s `ShaderCache` exports under `ReleasePC`. It matches a material instance or its parent to a compiled permutation using the static switches and masks, then evaluates the uniform expressions with the instance’s parameters.

Direct3D 11 runs supported compiled model pixel shaders and particle vertex and pixel shaders. Arkive supplies the model pose, lighting, reflections and bloom, and renders supported distortion separately. The WebGL compatibility path translates supported shader instructions to GLSL. Both paths reconstruct missing engine inputs, so even a successful draw can differ from the game.

**Game shader** identifies the selected material variant. The preview uses the game's compiled shaders where supported, but reconstructs their inputs and lighting. On older gear with a specular map and no varying roughness output, Arkive uses gloss from the texture's alpha channel for shading and surface exports. Newer materials keep the shader's roughness and metalness. Cloth and hair follow the model animation without a game physics simulation.

</details>

<details>
<summary><strong>Sounds</strong></summary>

<a name="sounds-1"></a>

The game's audio is Wwise (2019.1, bank version 134) in `ReleasePC\WwiseAudioPackage`: `.pck` packages holding the sound banks and most clips, and loose `.wem` files holding most music, with per-language packages for voices. Every file there is scrambled with a 4-byte marker and a repeating key, and loose files are named by a scramble of their Wwise source id; Arkive reads both. A sound's name (the `AkEvent` objects in the game's packages) hashes to the Wwise event id; the event's play actions lead through the bank's object tree to its clips, and each clip's length comes from its own header.

A replacement is written as uncompressed PCM, which Wwise always decodes. Fitting music to a new length also rewrites the bank's music segments that play the clip (their length, exit cue and the clip's timing), recorded and restored the same way. A clip in a package is replaced by appending the new audio to the end of the package and pointing its one table entry at it, and every bank entry that describes the clip gets the PCM codec and the new size; nothing else moves. A loose music file is replaced whole, with a copy of the original kept under `backups\sounds`. `sounds\replacements.json` records every original value before anything is written, so restoring writes them back (only where the game still holds Arkive's values) and, once no replacement uses a package, cuts it back to its original length; the result is byte-identical to the original. Previews are decoded by vgmstream (`tools\external\vgmstream`) and kept in `cache\sounds\preview`.

</details>

<details>
<summary><strong>.arkive files, composition and deployment</strong></summary>

<a name="arkive-files-composition-and-deployment"></a>

An `.arkive` is a versioned ZIP-based container with manifest, edited payloads and target/source contract metadata, not a prebuilt game UPK. Local priority/enable state, absolute working paths, install receipts and backups stay in the user's library. Import validates paths, duplicates, counts/sizes, schema, kind/class correspondence, required entries and SHA-256. Unknown/newer schemas, unsafe paths, tampering and extra payloads are refused. New archive writes are re-read/verified before replacing their destination. A target whose name is shared by another object of the same class in its package also records its path inside the package (`tex.name`); every other target is written exactly as before. Arkive 0.2.3 and earlier install a mod with one such asset correctly while the game's object is unchanged, and refuse a mod that edits two same-named objects.

Enabled winners targeting one UPK are composed from a verified clean package, validated and backed up before controlled replacement. Receipts bind exact paths/hashes; unknown current bytes, altered approval evidence and unresolved identity block unsafe operations. A tied mod is never silently chosen. Portable mods contain data, not install scripts, but malformed inputs can still target parser bugs; only import files you trust.

</details>

</details>

<details>
<summary><strong>Game updates and recovery</strong></summary>

<a name="game-updates-and-recovery" id="user-content-game-updates-and-recovery"></a>

1. **Before updating/reinstalling Lost Ark**, follow [Restoring the original game files](#user-content-restoring-the-original-game-files) while backups and receipts match. Remove Audio Limits in **Customise → Tweaks** and restore changes made in the other tabs separately.
2. Update the client, close its processes and choose **Check after game update** in the Mods tab. When Arkive starts after Steam has updated Lost Ark it offers this check itself, and names any fonts, language or login screen the update put back. The check changes no game file: it shows in the Apply Plan which mods are ready, and checks that Arkive can still read and change the updated game files.
3. Check the **Mods** banner and choose **Review**. **Partially applied** means some winning components are installed but others are missing. For example, a patch can reset an outfit's material assignments in `data4.lpk` while leaving its meshes and textures installed. The check covers packages, game tables (`data2.lpk`), actions (`data3.lpk`) and item looks (`data4.lpk`). Use the **Needs attention** or **Partially applied** filters to find affected mods after restarting Arkive.
4. Choose **Repair all** to recheck the files and review compatible changes to the enabled selection before confirming. Arkive leaves blocked changes, dependent files, drafts and restores for review. It checks again afterwards. Repair verifies installation, not how a mod looks or behaves in game.
5. If the update changed the assets a mod replaces, choose **Rebase mods**, then review **Apply changes**. An incompatible skeleton, layout or material may need reauthoring. **Tools → Game update safety** keeps the per-package evidence. The in-game names and Asset Library index refresh the next time you open the Asset Library.

Steam reinstall changes game bytes but does not clear Arkive's library. If a mod remains marked installed/outdated, inspect current hashes and receipts; do not delete recovery evidence to silence a warning. Unknown bytes require verified restore or client repair. Keep backups until clean state is confirmed. Steam repair restores stock files, not edit contracts.

**Mods → Restore mod changes** restores mod packages, item looks and table edits (see [Restoring the original game files](#user-content-restoring-the-original-game-files)); **Restore all active** in **Tools → Package projects** only restores packages. Deleting a library archive is not restoring the game.

</details>

<details>
<summary><strong>Reporting a problem</strong></summary>

<a name="reporting-a-problem" id="user-content-reporting-a-problem"></a>

If something goes wrong unexpectedly, Arkive shows what happened instead of closing, and offers to create a problem report. **Report a problem** (top bar, or **Open session logs**' menu in Asset library) packs what's needed to find a problem into one zip: a summary (Arkive and Windows versions, data and game folders, whether the game is running, the last messages shown), the three most recent session logs, the mod list with each mod's state, and the checks of the meshes in the mod being edited. It copies the zip so it can be pasted straight into Discord, an email or a GitHub issue, and shows it in Explorer (it is kept in the data folder's `reports`). It holds file paths on your PC but no game files and no settings.

</details>

<details>
<summary><strong>Application updates</strong></summary>

<a name="application-updates" id="user-content-application-updates"></a>

When enabled in Settings, Arkive checks GitHub's latest stable release when it starts and, before anything loads, asks whether to install a newer version. Installing saves your draft and settings, verifies the installer's exact size and SHA-256, runs it and reopens Arkive on the same data folder; mods and backups are never touched. If a check, download or install fails, Arkive says what failed and what to do, and the current version stays in place. Source and portable builds are not overwritten.

On the first launch after an upgrade, **What’s new** shows the release notes for the version you installed. They’re bundled with Arkive, so they also work offline with automatic checks turned off. Reopen them from **Settings → Release notes**.

Releases are checked **without a GitHub token**; **Settings → Forget token** removes one saved by an earlier version. A token (fine-grained, **Contents: read-only**, kept in Windows Credential Manager) is only needed to update from a private fork. Untrusted hosts, wrong hashes, oversized files and downgrades are refused, but a compromised repository could still publish a malicious installer, so release review and code signing remain recommended.

</details>

<details>
<summary><strong>Build and release</strong></summary>

<a name="build-and-release" id="user-content-build-and-release"></a>

<details>
<summary><strong>Developer requirements</strong></summary>

<a name="developer-requirements"></a>

Git, PowerShell, .NET **10 SDK**, Visual Studio/Build Tools with **Desktop development with C++**, x64 MSVC/Windows SDK, and [Inno Setup 6.7+ or 7](https://jrsoftware.org/isdl.php) for installer builds. Native toolset defaults to `v145`; VS2022 can use `v143`. NuGet restores pinned BouncyCastle.Cryptography, Microsoft.Data.Sqlite/SQLitePCLRaw and self-contained Microsoft runtime packs. Their notices are included in installer builds.

```powershell
git clone https://github.com/AN-SOTP/Arkive.git
cd Arkive
winget install --id Microsoft.DotNet.SDK.10 -e
# Install the C++ workload through Visual Studio Installer / Build Tools.
winget install --id JRSoftware.InnoSetup.7 -e -s winget -i

# Download Arkive-Tools-win-x64.zip from the v0.1.0 release:
.\eng\Get-ExternalTools.ps1 -Archive 'E:\Downloads\Arkive-Tools-win-x64.zip'
.\tools\Build-CrunchNative.ps1
# VS2022: .\tools\Build-CrunchNative.ps1 -PlatformToolset v143
.\tools\animations\Build-AnimationTools.ps1
.\eng\Verify-Arkive.ps1 -RequireExternalCrunch
dotnet run --project src/Arkive.App -c Release
```

`eng/ExternalTools.json` pins tested UModel/Crunch/SDL SHA-256 values and upstream sources. Do not replace them with random latest builds. The native decoder bridge is built from vendored source, not committed as a DLL.

```powershell
.\eng\Build-Installer.ps1
# The version comes from Directory.Build.props; -Version X.Y.Z only confirms it and refuses a mismatch.
# Optional: -IsccPath 'C:\Tools\Inno\ISCC.exe'
```

This verifies dependencies, runs both test suites, publishes self-contained win-x64 GUI/CLI/updater and compiles into `dist\releases`. `-SkipVerification` is for local iteration, not release acceptance. `eng/Publish-Arkive.ps1` remains a framework-dependent developer publisher, not the full installer pipeline.

On a clean Windows test account with no Arkive installed, `eng/Test-Installer.ps1 -Installer PATH` exercises installation, CLI/tool discovery, GUI launch, the staged updater/restart and uninstall against an isolated workspace. It refuses to overwrite an existing installation and retains test logs. It creates/removes the per-user test installation registration; do not run it while doing other Arkive work.

The verification baseline contains over 370 domain smoke tests and an isolated WPF UI suite: archive/asset pipelines, import validation, composition/priority, restore/source contracts, discovery, selection/layout/theme and update validation. Set `ARKIVE_TEST_PACKAGE_DIR` for optional real-client tests. Synthetic tests cannot certify all live assets. Builds use nullable checks, warnings-as-errors, deterministic settings, neutral source path mapping and no managed Release PDBs; these do not prevent decompilation.

</details>

<details>
<summary><strong>Maintainers</strong></summary>

<a name="maintainers"></a>

`Directory.Build.props` is the only place the release version is set; the installer build, the release workflow and the application's update check all read it. To release, update `<Version>` there, review/test, then push `main` and a matching tag:

```powershell
git tag vX.Y.Z
git push origin main
git push origin vX.Y.Z
```

The tag-triggered Windows workflow refuses a tag that disagrees with `Directory.Build.props`, retrieves the pinned tool pack from `v0.1.0`, runs both test suites, builds the installer and its `.sha256` file and creates a **draft** release. Write `eng/release-notes/X.Y.Z.txt` before building the installer. This file supplies both the in-app notes and the GitHub draft. Review the notes and assets before publishing: publishing offers the update to every installed copy, while drafts/prereleases are ignored by the updater. The `v0.1.0` baseline was seeded manually; its tool pack is the bootstrap dependency for later release tags.

Run release jobs on reviewed repository-owned tags, not untrusted PR code with write credentials. Published installers and source are available from the Releases page.

`eng/Export-Source.ps1 -Destination NEW_FOLDER` creates an allowlisted fresh snapshot without history, generated binaries, user data or extra Markdown documents. It is an initial-publication aid, not the normal push process. Audit new dependency/artwork additions.

</details>

</details>

<details>
<summary><strong>Limitations and known issues</strong></summary>

<a name="limitations-and-known-issues" id="user-content-limitations-and-known-issues"></a>

- Support is limited to verified Western/global Steam layouts; client updates can alter protection/serialization/contracts.
- Arbitrary new exports/imports/classes, renamed native asset identities, unlimited new skeletons and generic UE3/UE4/UE5 import are not implemented.
- UModel is an original-asset viewer/semantic oracle, not the game's renderer. Some shaders, streamed textures or animations differ; fork upgrades need a new verified tool baseline.
- The Asset Viewer runs supported game shaders in Arkive's own renderer. Studio and game-light presets are not the same as the map lighting, local lights and fog available in arena previews. Materials without a matching compiled shader can fall back to colour recipes or stored textures. The viewers still require the WebView2 Runtime.
- The skill preview simulates effects from the game data. Some rarer modules are missing. Vortex motion, ribbon geometry, flat-ground decals, bloom, atmospheric lighting and transparent layer order are approximations. Distortion and particle lighting depend on the active renderer and supported passes. Camera effects, hit reactions and live target selection are not simulated, and a skill's conditional branches are shown as separate versions. Large effects are best judged from a game-like high camera. For independently summoned actors, use **Boss Attacks**. Some, such as Echidna’s mirror, may still be missing. NPC skills are listed by developer names.
- **Outfit Swap is not 100% accurate, and there will be issues.** Some materials and parts can come out wrong, particularly when putting Mage outfits on other bodies (hands, fingers and wrists especially). A Summoner outfit can show silver toes in the open world, dresses can come out slightly less bright than the original, and swaps onto male bodies and the Specialist are rougher. Check a swap in game before sharing it.
- Cross-character replacements may deform during live animations. Stress poses cannot prove every animation, cloth/morph/attachment or physics case.
- Some cloth/morph/animation layouts and references remain unsupported. Full kits can retain unresolved dependencies and first-time preparation can be expensive; progress is not a completion-time guarantee. When a package also holds a second mesh with the same name, UModel cannot tell them apart: its cross-check is skipped for that mesh, and the kit cannot say which same-named material the mesh uses, so it leaves that material in the exported kit.
- StaticMesh collision is preserved, not rebuilt. Large visible geometry changes can disagree with it.
- Shader compilation, particle edits beyond colours and value multipliers, interface movie edits beyond their textures, animation events and runtime injection/hot-reload are outside the verified workflow. Particle and interface edits are newer than mesh and texture edits and less tested in game.
- Old projects can lack current oracle/approval evidence, or retain stale installed state after reinstall. Rebuild/reconcile against verified clean bytes; unknown identity can intentionally block deletion/restore.
- Priority resolves target ownership, not semantic compatibility of all dependencies.
- The Zone Viewer's 3D map is a very early, extremely rough preview: Lost Ark's layered materials are only roughly reproduced, so many areas look different from the game, the arenas and camera angle are guesses, and some detail drops out when zoomed in. Pieces whose material lives in a package the map does not reference are drawn plain grey. Map lights and height fog colours are level settings Arkive cannot change yet.
- Recolour changes colours the game exposes (pixels, material colour settings, effect colour tables). Colour that comes from shared textures or base materials changes everything that uses them, and material edits are newer and less tested in game than texture edits.
- **Tweaks are an Early Preview.** They change the game's own interface code, so a tweak that misreads a window can make it misbehave, and the game can freeze or close. Some match English text and only work on an English client. Batch and Automation tweaks act for you, which the game's terms may treat more strictly. Remove All Tweaks before a game update, and after one, check Arkive for an update before installing them again.
- Login Screen edits game files outside the packages: one video in `EFGame\Movies` and two small sound banks in `WwiseAudioPackage`. Pictures need the game's own `bink2w64.dll` in `Binaries\Win64`.
- Game Data mods change the game's own tables, which are not looks-only: a change the game's server disagrees with may show wrongly or be ignored, and no change has been confirmed in game yet. They rewrite `data2.lpk` too and keep a compressed copy of each table they change. Only changes to existing rows are supported.
- Language rewrites `EFGame\data2.lpk` (about 1.4 GB) and keeps a compressed copy of the game's text (about 130 MB) plus the saved translations (about 85 MB) in Arkive's data folder. Grammar markers in translations (such as Spanish gender forms) are shown by the game's English text engine and are not yet confirmed in game.
- CLI authoring requires explicit manifest chaining; the GUI is the recommended named-mod editor.
- The installer/updater is an unsigned preview; uninstall preserves data and does not restore the game.
- Not every bug is known. Report it on [GitHub Issues](https://github.com/AN-SOTP/Arkive/issues) with version, operation, asset identity, failure code and a sanitized diagnostic excerpt. Review paths/names before sharing logs; never submit credentials or whole game packages casually.

</details>

<details>
<summary><strong>Privacy, security and licensing</strong></summary>

<a name="privacy-security-and-licensing" id="user-content-privacy-security-and-licensing"></a>

No telemetry or credential upload is implemented. Asset operations run locally. Optional update checks contact GitHub with normal request metadata such as IP/user-agent. Local settings/logs contain local paths and asset identities; sanitize them before sharing.

Publication starts from a clean snapshot instead of prior commits. Mods, database/asset exports, caches, backups, builds, personal settings and AI configs are excluded. Application banners/icon and the interoperability key are intentionally retained. `THIRD-PARTY-NOTICES.txt` contains dependency licenses and artwork credits.

Bounded parsing, safe paths, exact source/backup hashes and explicit deployment confirmation are safeguards, not a formal security audit. Managed code remains decompilable; no secret client-side key can be made unrecoverable. A trusted installer still executes code. Game terms, anti-cheat policies and redistribution rights are separate from Arkive's licence; no bypass or stealth guarantee is offered.

Arkive's original code, tests, build scripts and documentation are licensed **AGPL-3.0-only**. See `LICENSE.txt` for the complete unmodified GNU licence and `COPYRIGHT.txt` for its scope. Distributed derivatives must provide corresponding source under the licence; modified versions offered for remote network interaction must offer source to their users. Recipients can redistribute it. Private modifications do not automatically require publication, and copyright licensing does not control independent implementations merely inspired by Arkive's ideas. See the [GNU licence FAQ](https://www.gnu.org/licenses/gpl-faq.html#GPLRequireSourcePostedPublic) and [AGPL section 13](https://www.gnu.org/licenses/agpl-3.0.html#section13).

Anyone receiving an installer must also have access to its exact corresponding source and build instructions. Third-party components retain their licences; Lost Ark artwork/trademarks and user/game assets are not relicensed as Arkive code. This project is not affiliated with Smilegate, Amazon Games or UE Viewer.

Primary references: [Lost Ark UModel fork](https://www.gildor.org/smf/index.php?topic=3055.0), [UE Viewer source/license](https://github.com/gildor2/UEViewer), [pinned Crunch source](https://github.com/Unity-Technologies/crunch/tree/8708900eca8ec609d279270e72936258f81ddfb7), [GitHub release API](https://docs.github.com/en/rest/releases/releases), [Inno Setup](https://jrsoftware.org/isdl.php).

</details>
