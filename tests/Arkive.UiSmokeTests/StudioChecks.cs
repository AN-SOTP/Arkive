using System.IO;
using System.Reflection;
using System.Windows.Controls;
using Arkive.App;
using Arkive.Core.Discovery;
using Arkive.Core.Outfits;
using Microsoft.Web.WebView2.Wpf;
using Snappier;
using static Program;

internal static class StudioChecks
{
    private static CharacterPreset Sample()
    {
        var appearance = new byte[211];
        appearance[1] = 24;
        Array.Fill(appearance, (byte)255, 4, 4);
        Array.Fill(appearance, (byte)255, 29, 8);
        for (var i = 86; i < 154; i += 4) BitConverter.GetBytes(0.5f).CopyTo(appearance, i);
        BitConverter.GetBytes(0.65f).CopyTo(appearance, 48);
        BitConverter.GetBytes(0.85f).CopyTo(appearance, 86);
        appearance[16] = 40;
        appearance[17] = 204;
        appearance[18] = 102;
        appearance[19] = 51;
        appearance[20] = 255;
        var first = Snappy.CompressToArray(appearance);
        var last = Snappy.CompressToArray(new byte[56]);
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(0xffff0003);
        writer.Write(3);
        writer.Write("KOR"u8);
        writer.Write(0L);
        writer.Write(111);
        writer.Write(first.Length);
        writer.Write(last.Length);
        writer.Write(first);
        writer.Write(last);
        return CharacterPreset.Parse(bytes.ToArray());
    }

    public static async Task VerifyAsync(MainWindow window, string indexPath, string metadataPath)
    {
        var store = new PackageIndexStore(indexPath);
        var packages = (await store.GetManifestAsync())!.LastRootPath;
        var metadata = await Task.Run(() => GameAssetMetadataIndex.Load(metadataPath));
        void Set(string name, object? value) =>
            typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
        window.ShowInTaskbar = false;
        window.Show();
        try
        {
            await Task.Delay(1000);
            Set("_gameMetadataIndex", metadata);
            Set("_packageIndexStore", store);
            Set("_libraryRootPath", packages);
            Invoke<object?>(window, "FillOutfitSwapClasses");
            Control<TabControl>(window, "MainTabControl").SelectedItem = Control<TabItem>(window, "CharacterStudioTab");
            Control<TextBox>(window, "StudioQuery").Text = "Romantic Wear";
            await Invoke<Task>(window, "SearchStudioAsync");
            var rows = Control<ListBox>(window, "StudioResults");
            var dress = rows.Items.OfType<StudioPiece>().FirstOrDefault(p => p.ObjectName == "pc_wr_f_av_178b_dress_sk");
            Check(dress is not null && dress.Slots == StudioSlot.Outfit && dress.Family == "wr_f",
                "Expected Female Warrior Romantic Wear: " + Control<TextBlock>(window, "StudioMatches").Text);
            rows.SelectedItem = dress;
            var viewer = Control<WebView2>(window, "StudioBrowser");
            var status = Control<TextBlock>(window, "StudioStatus");
            async Task CheckPreset(int pieces, int example = -1)
            {
                await UntilAsync(() => status.Text.StartsWith("Preview only ·") || status.Text.StartsWith("Could not show"),
                    () => status.Text, TimeSpan.FromSeconds(120));
                var sources = string.Join(" / ", Control<ListBox>(window, "StudioSources").Items.Cast<string>());
                Console.WriteLine(status.Text + " " + sources);
                Check(sources.Contains("Face · ") && !sources.Contains("0 rig controls") && !sources.Contains("Face morphs:"),
                    "Face rig not applied: " + sources);
                if (example < 0) Check(status.Text.StartsWith($"Preview only · {pieces} pieces") && sources.Contains("pc_wr_f_40_hair_sk", StringComparison.OrdinalIgnoreCase)
                    && sources.Contains("pc_wr_f_18_face_d", StringComparison.OrdinalIgnoreCase) && sources.Contains("#3366CC")
                    && !sources.Contains("not available"), "Missing preset materials or hair: " + sources);
                for (var i = 0; i < 120; i++)
                {
                    await Task.Delay(250);
                    var drawn = await viewer.CoreWebView2.ExecuteScriptAsync(
                        "!!document.querySelector('#nativeScene:not([hidden])') && document.getElementById('loading').hidden && " +
                        "window.arkiveViewer.state?.scene?.parts?.length === " + pieces);
                    if (drawn != "true") continue;
                    if (Environment.GetEnvironmentVariable("ARKIVE_STUDIO_SHOTS") is { } folder)
                    {
                        await Task.Delay(700);
                        var image = await viewer.CoreWebView2.ExecuteScriptAsync("document.getElementById('nativeScene').toDataURL('image/png')");
                        var encoded = System.Text.Json.JsonSerializer.Deserialize<string>(image)!;
                        var name = example < 0 ? $"preset-{pieces}" : $"sample-{example}";
                        File.WriteAllBytes(Path.Combine(folder, name + ".png"), Convert.FromBase64String(encoded.Split(',')[1]));
                    }
                    return;
                }
                throw new InvalidOperationException("D3D11 did not draw the preset.");
            }
            if (Environment.GetEnvironmentVariable("ARKIVE_STUDIO_STDIN") == "1")
            {
                var example = 0;
                while (Console.ReadLine() is { Length: > 0 } line)
                {
                    var preset = CharacterPreset.Parse(Convert.FromBase64String(line));
                    Invoke<object?>(window, "SelectStudioPreset", preset, "External example", false);
                    await CheckPreset(2, ++example);
                }
                Check(example > 0, "No presets supplied.");
                return;
            }
            Invoke<object?>(window, "SelectStudioPreset", Sample(), "Example", false);
            await CheckPreset(2);
            Invoke<object?>(window, "StudioSavePreset_Click", window, new System.Windows.RoutedEventArgs());
            Check(Control<ComboBox>(window, "StudioPresets").SelectedIndex == 1, status.Text);
            rows.SelectedItem = dress;
            Invoke<object?>(window, "EquipStudioPiece");
            await CheckPreset(3);
            Invoke<object?>(window, "SelectStudioPreset", null, "", false);
            Control<ComboBox>(window, "StudioPresets").SelectedIndex = 1;
            await CheckPreset(3);
            Invoke<object?>(window, "SelectStudioPreset", null, "", false);
            for (var location = 0; location <= 3; location++)
            {
                var creator = location != 0;
                if (location > 1) Control<ComboBox>(window, "StudioSceneBox").SelectedIndex = location - 1;
                else if (creator)
                {
                    Control<CheckBox>(window, "StudioCreator").IsChecked = true;
                    Invoke<object?>(window, "RefreshStudio");
                }
                await UntilAsync(() => status.Text.StartsWith("Preview only ·") || status.Text.StartsWith("Could not show"),
                    () => status.Text, TimeSpan.FromSeconds(120));
                Console.WriteLine(status.Text);
                Check(status.Text.StartsWith("Preview only · 3 pieces") && (!creator || status.Text.Contains("Creator scene (partial")), status.Text);
                await Task.Delay(800);
                var rendered = false;
                for (var i = 0; i < 180 && !rendered; i++)
                {
                    await Task.Delay(250);
                    var frame = await viewer.CoreWebView2.ExecuteScriptAsync(
                        "!!document.querySelector('#nativeScene:not([hidden])') && [...document.querySelectorAll('[title]')].some(b => " +
                        "b.title.startsWith('D3D11 · ') && b.title.includes('arena') === " + (creator ? "true" : "false") + ")");
                    rendered = frame == "true";
                }
                Check(rendered, "D3D11 did not draw: " + status.Text + " " + await viewer.CoreWebView2.ExecuteScriptAsync(
                    "[document.getElementById('loading')?.textContent, [...document.querySelectorAll('button')].find(b=>b.textContent.includes('D3D'))?.title]"));
                if (Environment.GetEnvironmentVariable("ARKIVE_STUDIO_SHOTS") is { } folder)
                {
                    var image = await viewer.CoreWebView2.ExecuteScriptAsync("document.getElementById('nativeScene').toDataURL('image/png')");
                    var encoded = System.Text.Json.JsonSerializer.Deserialize<string>(image)!;
                    File.WriteAllBytes(Path.Combine(folder, creator ? $"creator{location}.png" : "studio.png"), Convert.FromBase64String(encoded.Split(',')[1]));
                }
                Console.WriteLine("PASS: Character Studio rendered Romantic Wear · " + (creator ? "creator scene" : "studio"));
            }
        }
        finally { window.Close(); }
    }
}
