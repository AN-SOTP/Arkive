using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arkive.Core.Archives;
using Arkive.Core.Inspection;
using Arkive.Core.Packages;

namespace Arkive.Core.Textures;

public sealed class NativeTextureExportService
{
    public const int CurrentManifestSchemaVersion = 5;
    public const string ManifestFileName = "arkive-native-texture.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly UpkPackageReader _summaryReader;
    private readonly IChunkProtectionProvider _protectionProvider;
    private readonly ICrunchDecoder _crunchDecoder;
    private readonly ExportArtifactInspector _artifactInspector = new();

    public NativeTextureExportService(
        UpkPackageReader? summaryReader = null,
        IChunkProtectionProvider? protectionProvider = null,
        ICrunchDecoder? crunchDecoder = null)
    {
        _summaryReader = summaryReader ?? new UpkPackageReader();
        _protectionProvider = protectionProvider ?? NoChunkProtectionProvider.Instance;
        _crunchDecoder = crunchDecoder ?? new NativeCrunchDecoder();
    }

    public string DecoderName => $"{_crunchDecoder.Name}; managed UE3/LZ4 bulk decoder";

    public static async Task<NativeTextureExportManifest> LoadManifestAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The native texture manifest was not found.", fullPath);
        }
        await using var stream = File.OpenRead(fullPath);
        var manifest = await JsonSerializer.DeserializeAsync<NativeTextureExportManifest>(
                           stream, JsonOptions, cancellationToken).ConfigureAwait(false) ??
                       throw new InvalidDataException("The native texture manifest was empty.");
        if (manifest.SchemaVersion != CurrentManifestSchemaVersion)
        {
            throw new NotSupportedException(
                $"Native texture manifest schema {manifest.SchemaVersion} is unsupported; " +
                $"Arkive requires {CurrentManifestSchemaVersion}.");
        }
        return manifest;
    }

    public static bool TryValidateReconnaissanceGate(
        TextureReconnaissanceReport report,
        out NativeTextureFormatProfile? profile,
        out string detail)
    {
        try
        {
            profile = ValidateReportGate(report);
            detail = $"Exporter reconnaissance gate satisfied: {profile.ManifestPixelFormat}.";
            return true;
        }
        catch (NativeTextureExportRefusalException exception)
        {
            profile = null;
            detail = exception.Message;
            return false;
        }
    }

    public Task<NativeTextureExportResult> ExportAsync(
        NativeTextureExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExportCoreAsync(request, cancellationToken);
    }

    /// <summary>
    /// One level of a texture as a picture, for a preview: the largest stored level no wider or taller than
    /// <paramref name="maximumSize"/> (the smallest stored one when all are larger), decoded in memory with no files
    /// written. The checks of a full export are skipped; nothing decoded here goes into a mod.
    /// </summary>
    /// <param name="opaque">Shows alpha as opaque (pictures); false keeps it (masks that store data in alpha).</param>
    public Task<RgbaImage> DecodePreviewAsync(TextureReconnaissanceReport report, int maximumSize,
        CancellationToken cancellationToken = default, bool opaque = true) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(report);
        var formatProfile = ValidateReportGate(report, viewOnly: true);
        var summary = _summaryReader.Read(report.PackagePath);
        using var logical = new LogicalPackageStream(summary, _protectionProvider);
        var exportBytes = new byte[checked((int)report.SerialSize)];
        logical.Position = report.SerialOffset;
        logical.ReadExactly(exportBytes);
        var width = RequiredIntProperty(report, "SizeX");
        var height = RequiredIntProperty(report, "SizeY");
        var mips = report.MipCandidates[0].Mips;
        var index = 0;
        while (index < mips.Count - 1 && Math.Max(mips[index].Width, mips[index].Height) > maximumSize) index++;
        var mip = mips[index];
        cancellationToken.ThrowIfCancellationRequested();
        var stored = ViewStoredBytes(report, exportBytes, mip)
                     ?? throw new InvalidDataException($"Mip {index} of {report.ObjectName} has no stored bytes to show.");
        var mipWidth = Math.Max(1, width >> index);
        var mipHeight = Math.Max(1, height >> index);
        var decoded = DecodeForView(stored, mip, index, formatProfile.CalculateMipBytes(mipWidth, mipHeight), formatProfile);
        var dds = DdsBlockCompressedWriter.Build(mipWidth, mipHeight, formatProfile.DdsFormat, [decoded]);
        return DdsBlockTexture.Parse(report.ObjectName + ".dds", dds).DecodeMip(0, editableView: opaque);
    }, cancellationToken);

    /// <summary>
    /// A texture's levels from the largest stored one no wider or taller than <paramref name="maximumSize"/> down to
    /// the smallest, still in their GPU format (DXT1, DXT5, BC5 or BGRA), as one DDS in memory: what a 3D view can
    /// upload as it is. The checks of a full export are skipped; nothing decoded here goes into a mod.
    /// </summary>
    public Task<(byte[] Dds, int Width, int Height, string Format)> DecodeChainAsync(TextureReconnaissanceReport report, int maximumSize,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(report);
        var formatProfile = ValidateReportGate(report, viewOnly: true);
        var summary = _summaryReader.Read(report.PackagePath);
        using var logical = new LogicalPackageStream(summary, _protectionProvider);
        var exportBytes = new byte[checked((int)report.SerialSize)];
        logical.Position = report.SerialOffset;
        logical.ReadExactly(exportBytes);
        var width = RequiredIntProperty(report, "SizeX");
        var height = RequiredIntProperty(report, "SizeY");
        var mips = report.MipCandidates[0].Mips;
        var first = 0;
        while (first < mips.Count - 1 && Math.Max(mips[first].Width, mips[first].Height) > maximumSize) first++;
        var decoded = new List<ReadOnlyMemory<byte>>();
        for (var index = first; index < mips.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mip = mips[index];
            if (ViewStoredBytes(report, exportBytes, mip) is not { } stored) break;
            var bytes = DecodeForView(stored, mip, index,
                formatProfile.CalculateMipBytes(Math.Max(1, width >> index), Math.Max(1, height >> index)), formatProfile);
            decoded.Add(bytes);
        }
        var topWidth = Math.Max(1, width >> first);
        var topHeight = Math.Max(1, height >> first);
        return (DdsBlockCompressedWriter.Build(topWidth, topHeight, formatProfile.DdsFormat, decoded), topWidth, topHeight,
            formatProfile.DdsFormat.FourCc);
    }, cancellationToken);

    // A mip decoded for viewing. Besides Crunch and LZ4 it takes a mip stored as plain GPU bytes (no codec flag, exactly
    // the level's size), as the small tail mips of streamed textures are; exports for mods do not, since a replacement
    // could not be written back in that form.
    private byte[] DecodeForView(byte[] stored, TextureMipEvidence mip, int index, int expectedDecodedSize,
        NativeTextureFormatProfile formatProfile)
    {
        var decoded = (mip.BulkDataFlags & ~TextureFileCache.SeparateFileFlag) == 0 && stored.Length == expectedDecodedSize &&
        !(stored.Length >= 2 && stored[0] == (byte)'H' && stored[1] == (byte)'x')
            ? stored
            : DecodeStoredMip(stored, Convert.ToHexString(SHA256.HashData(stored)), mip, index, expectedDecodedSize, formatProfile).Decoded;
        return formatProfile == NativeTextureFormats.V8U8Preview ? ExpandSignedNormal(decoded) : decoded;
    }

    internal static byte[] ExpandSignedNormal(ReadOnlySpan<byte> xy)
    {
        if ((xy.Length & 1) != 0) throw new InvalidDataException("Incomplete V8U8 pixel.");
        var bgra = new byte[checked(xy.Length * 2)];
        for (int i = 0; i < xy.Length; i += 2)
        {
            // The game shader samples RG, then applies 2 * XY - 1.
            bgra[i * 2] = 255;
            bgra[i * 2 + 1] = (byte)(xy[i + 1] ^ 128);
            bgra[i * 2 + 2] = (byte)(xy[i] ^ 128);
            bgra[i * 2 + 3] = 255;
        }
        return bgra;
    }

    // A mip's stored bytes for viewing: from the export when inline, from the texture file cache when the texture
    // streams it (its larger mips usually); null when it has none. Exports for mods still take inline mips only.
    private static byte[]? ViewStoredBytes(TextureReconnaissanceReport report, byte[] exportBytes, TextureMipEvidence mip)
    {
        if (mip.PayloadRelativeOffset is { } offset && mip.StoredSize > 0 && offset >= 0 && offset <= exportBytes.Length - mip.StoredSize)
            return exportBytes.AsSpan(checked((int)offset), mip.StoredSize).ToArray();
        return TextureFileCache.IsExternal(mip) ? TextureFileCache.ReadMip(report, mip) : null;
    }

    private async Task<NativeTextureExportResult> ExportCoreAsync(
        NativeTextureExportRequest request,
        CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var report = request.Reconnaissance;
        var formatProfile = ValidateReportGate(report);

        var outputDirectory = Path.GetFullPath(request.OutputDirectory);
        Directory.CreateDirectory(outputDirectory);
        if (Directory.EnumerateFileSystemEntries(outputDirectory).Any())
        {
            Refuse("NTX002", "The native texture export directory must be empty.");
        }

        var source = new FileInfo(report.PackagePath);
        if (!source.Exists)
        {
            throw new FileNotFoundException("The source package no longer exists.", source.FullName);
        }

        if (source.Length != report.PackageLength ||
            source.LastWriteTimeUtc.Ticks != report.PackageLastWriteUtcTicks)
        {
            Refuse("NTX003", "The source package metadata changed after reconnaissance; run it again.");
        }

        var summary = _summaryReader.Read(source.FullName);
        using var logical = new LogicalPackageStream(summary, _protectionProvider);
        if (report.SerialOffset < 0 || report.SerialSize <= 0 ||
            report.SerialOffset > logical.Length - report.SerialSize ||
            report.SerialSize > int.MaxValue)
        {
            Refuse("NTX004", "The reconnaissance export range is outside the current logical package.");
        }

        var exportBytes = new byte[checked((int)report.SerialSize)];
        logical.Position = report.SerialOffset;
        logical.ReadExactly(exportBytes);
        var exportHash = Convert.ToHexString(SHA256.HashData(exportBytes));
        if (!exportHash.Equals(report.ExportPayloadSha256, StringComparison.OrdinalIgnoreCase))
        {
            Refuse("NTX005", "The logical export payload no longer matches its reconnaissance hash.");
        }

        var candidate = report.MipCandidates[0];
        var width = RequiredIntProperty(report, "SizeX");
        var height = RequiredIntProperty(report, "SizeY");
        var originalWidth = RequiredIntProperty(report, "OriginalSizeX");
        var originalHeight = RequiredIntProperty(report, "OriginalSizeY");
        if (candidate.Mips[0].Width != width || candidate.Mips[0].Height != height)
        {
            Refuse(
                "NTX006",
                "The top mip dimensions do not match the verified SizeX/SizeY properties.");
        }

        var rawDirectory = Path.Combine(outputDirectory, "source-mips");
        Directory.CreateDirectory(rawDirectory);
        var decodedMips = new List<ReadOnlyMemory<byte>>(candidate.Mips.Count);
        var mipExports = new List<NativeTextureMipExport>(candidate.Mips.Count);
        long ddsPayloadOffset = DdsBlockCompressedWriter.HeaderBytes;
        for (var index = 0; index < candidate.Mips.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mip = candidate.Mips[index];
            ValidateMipGate(mip, index, width, height, exportBytes.Length, formatProfile.IsUncompressed ? 1 : 4);
            var payloadOffset = checked((int)mip.PayloadRelativeOffset!.Value);
            var storedData = exportBytes.AsSpan(payloadOffset, mip.StoredSize).ToArray();
            var storedHash = Convert.ToHexString(SHA256.HashData(storedData));
            if (!storedHash.Equals(mip.PayloadSha256, StringComparison.OrdinalIgnoreCase))
            {
                Refuse("NTX007", $"Stored mip {index} does not match its reconnaissance hash.");
            }

            var expectedDecodedSize = formatProfile.CalculateMipBytes(
                Math.Max(1, width >> index),
                Math.Max(1, height >> index));
            var (decoded, storageCodec, rawExtension, storageHeaderBytes) = DecodeStoredMip(
                storedData, storedHash, mip, index, expectedDecodedSize, formatProfile);
            if (decoded.Length != expectedDecodedSize)
            {
                Refuse(
                    "NTX009",
                    $"Decoded mip {index} has {decoded.Length:N0} bytes; the {formatProfile.GpuFormatName} DDS level requires " +
                    $"{expectedDecodedSize:N0}.");
            }

            var rawFileName = $"mip-{index:D2}-{mip.Width}x{mip.Height}{rawExtension}";
            var rawPath = Path.Combine(rawDirectory, rawFileName);
            await File.WriteAllBytesAsync(rawPath, storedData, cancellationToken).ConfigureAwait(false);
            var decodedHash = Convert.ToHexString(SHA256.HashData(decoded));
            decodedMips.Add(decoded);
            mipExports.Add(new NativeTextureMipExport(
                index,
                mip.Width,
                mip.Height,
                mip.PayloadLogicalOffset!.Value,
                mip.BulkDataFlags,
                storageCodec,
                storedData.Length,
                storedHash,
                Path.GetRelativePath(outputDirectory, rawPath),
                storageHeaderBytes,
                decoded.Length,
                decodedHash,
                ddsPayloadOffset));
            ddsPayloadOffset = checked(ddsPayloadOffset + decoded.Length);
        }

        var safeObjectName = SafePathSegment(report.ObjectName);
        var ddsPath = Path.Combine(outputDirectory, safeObjectName + ".dds");
        await DdsBlockCompressedWriter.WriteAsync(
            ddsPath,
            width,
            height,
            formatProfile.DdsFormat,
            decodedMips,
            cancellationToken).ConfigureAwait(false);
        var ddsInspection = await _artifactInspector
            .InspectAsync(ddsPath, cancellationToken)
            .ConfigureAwait(false);
        if (ddsInspection.ErrorCount != 0)
        {
            throw new InvalidDataException(
                $"Arkive's post-export DDS inspection found {ddsInspection.ErrorCount} structural error(s): " +
                string.Join("; ", ddsInspection.Issues
                    .Where(issue => issue.Severity == ArtifactInspectionSeverity.Error)
                    .Select(issue => $"{issue.Code}: {issue.Message}")));
        }

        var editImagePath = Path.Combine(outputDirectory, safeObjectName + "-edit.png");
        var editImage = await TextureEditableImageService.CreatePngAsync(
            ddsPath,
            editImagePath,
            report.ObjectName,
            cancellationToken).ConfigureAwait(false);
        var editImageReload = await TextureEditableImageService.LoadAsync(
            editImagePath,
            cancellationToken).ConfigureAwait(false);
        if (editImageReload.Image.Width != width || editImageReload.Image.Height != height ||
            !editImageReload.Sha256.Equals(editImage.OutputSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "Arkive's editable PNG failed post-creation validation.");
        }

        var ddsFile = new FileInfo(ddsPath);
        var ddsHash = await ComputeFileHashAsync(ddsPath, cancellationToken).ConfigureAwait(false);
        var manifestPath = Path.Combine(outputDirectory, ManifestFileName);
        var manifest = new NativeTextureExportManifest(
            CurrentManifestSchemaVersion,
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            source.FullName,
            source.Name,
            report.PackageAlias,
            source.Length,
            source.LastWriteTimeUtc.Ticks,
            report.PackageSha256,
            logical.ProtectionProviderName,
            report.ExportIndex,
            report.NativeExportIndex,
            report.ClassName,
            report.ObjectName,
            report.SerialOffset,
            report.SerialSize,
            exportHash,
            report.PropertyStreamRelativeOffset!.Value,
            report.NativeDataRelativeOffset!.Value,
            formatProfile.ManifestPixelFormat,
            $"Hybrid per mip: Crunch CRN/{formatProfile.CrunchFourCc} to DDS/{formatProfile.DdsFourCc} or " +
            $"UE3 compressed-bulk Lost Ark LZ4/{formatProfile.GpuFormatName}",
            width,
            height,
            originalWidth,
            originalHeight,
            decodedMips.Count,
            DecoderName,
            Path.GetRelativePath(outputDirectory, ddsPath),
            ddsFile.Length,
            ddsHash,
            mipExports,
            Path.GetFullPath(request.ReconnaissanceJsonPath),
            watch.Elapsed.TotalSeconds,
            RgbViewDdsRelativePath: null,
            RgbViewDdsBytes: null,
            RgbViewDdsSha256: null,
            EditImageRelativePath: Path.GetRelativePath(outputDirectory, editImage.OutputPngPath),
            EditImageBytes: editImage.OutputBytes,
            EditImageSha256: editImage.OutputSha256,
            EditImageSemantic: editImage.Semantic.ToString());
        await SaveJsonAtomicAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);

        source.Refresh();
        if (!source.Exists || source.Length != report.PackageLength ||
            source.LastWriteTimeUtc.Ticks != report.PackageLastWriteUtcTicks)
        {
            throw new IOException(
                "The source package changed while native texture export was running; output must be discarded.");
        }

        watch.Stop();
        var outputFiles = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new NativeTextureExportResult(
            outputDirectory,
            ddsPath,
            manifestPath,
            manifest with { DurationSeconds = watch.Elapsed.TotalSeconds },
            outputFiles,
            ddsInspection,
            watch.Elapsed);
    }

    private (byte[] Decoded, string Codec, string Extension, int HeaderBytes) DecodeStoredMip(
        byte[] storedData,
        string storedHash,
        TextureMipEvidence mip,
        int index,
        int expectedDecodedSize,
        NativeTextureFormatProfile formatProfile)
    {
        byte[] decoded;
        string storageCodec;
        string rawExtension;
        int storageHeaderBytes;
        if (storedData.Length >= 2 && storedData[0] == (byte)'H' && storedData[1] == (byte)'x')
        {
            CrunchTextureInfo crnInfo;
            try
            {
                crnInfo = _crunchDecoder.Inspect(storedData);
            }
            catch (Exception exception) when (
                exception is IOException or InvalidDataException or NotSupportedException)
            {
                throw new InvalidDataException(
                    $"Mip {index} Crunch inspection failed: dimensions={mip.Width}x{mip.Height}, " +
                    $"flags=0x{mip.BulkDataFlags:X8}, storedBytes={storedData.Length:N0}, " +
                    $"storedSha256={storedHash}, prefix=" +
                    Convert.ToHexString(storedData.AsSpan(0, Math.Min(16, storedData.Length))) + ".",
                    exception);
            }
            if (crnInfo.Width != mip.Width || crnInfo.Height != mip.Height ||
                crnInfo.Levels != 1 || crnInfo.Faces != 1 ||
                crnInfo.Format != formatProfile.CrunchFormat ||
                crnInfo.FourCc != formatProfile.CrunchFourCc ||
                crnInfo.BytesPerBlock != formatProfile.BytesPerBlock ||
                crnInfo.ActualDataSize != storedData.Length ||
                crnInfo.HeaderSize <= 0 || crnInfo.HeaderSize > storedData.Length)
            {
                Refuse(
                    "NTX008",
                    $"Mip {index} CRN metadata disagrees with the verified {formatProfile.CrunchFourCc} layout: " +
                    $"{crnInfo.Width}x{crnInfo.Height}, levels={crnInfo.Levels}, faces={crnInfo.Faces}, " +
                    $"format={crnInfo.Format}/{crnInfo.FourCc}, data={crnInfo.ActualDataSize}.");
            }

            try
            {
                decoded = formatProfile.DecodeCrunch(_crunchDecoder, storedData);
            }
            catch (Exception exception) when (
                exception is IOException or InvalidDataException or NotSupportedException)
            {
                throw new InvalidDataException(
                    $"Mip {index} Crunch {formatProfile.CrunchFourCc} transcoding failed after metadata validation: " +
                    $"dimensions={mip.Width}x{mip.Height}, storedSha256={storedHash}.",
                    exception);
            }
            storageCodec = $"Crunch CRN / {formatProfile.CrunchFourCc}";
            rawExtension = ".crn";
            storageHeaderBytes = crnInfo.HeaderSize;
        }
        // The separate-file bit only says where the bytes were read from (the texture file cache), not how they are encoded.
        else if ((mip.BulkDataFlags & ~TextureFileCache.SeparateFileFlag) == Ue3BulkMipDecoder.LostArkCompressedBulkFlag)
        {
            if (mip.ElementCount != expectedDecodedSize)
            {
                Refuse(
                    "NTX020",
                    $"Mip {index} compressed-bulk element count is {mip.ElementCount:N0}; " +
                    $"{formatProfile.GpuFormatName} requires {expectedDecodedSize:N0} bytes.");
            }

            Ue3BulkDecodeInfo bulkInfo;
            try
            {
                decoded = Ue3BulkMipDecoder.DecodeLostArkLz4(
                    storedData,
                    expectedDecodedSize,
                    out bulkInfo);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(
                    $"Mip {index} Lost Ark UE3/LZ4 bulk decoding failed: " +
                    $"dimensions={mip.Width}x{mip.Height}, flags=0x{mip.BulkDataFlags:X8}, " +
                    $"storedBytes={storedData.Length:N0}, expectedGpuBytes={expectedDecodedSize:N0}, " +
                    $"storedSha256={storedHash}, prefix=" +
                    Convert.ToHexString(storedData.AsSpan(0, Math.Min(24, storedData.Length))) + ".",
                    exception);
            }
            storageCodec = bulkInfo.Codec;
            rawExtension = ".ue3bulk";
            storageHeaderBytes = bulkInfo.HeaderBytes;
        }
        else
        {
            Refuse(
                "NTX021",
                $"Mip {index} uses unsupported stored data: flags=0x{mip.BulkDataFlags:X8}, " +
                $"prefix={Convert.ToHexString(storedData.AsSpan(0, Math.Min(8, storedData.Length)))}.");
            throw new UnreachableException();
        }

        return (decoded, storageCodec, rawExtension, storageHeaderBytes);
    }

    // A short, wide texture can reach four rows early. The scanner then reads
    // each height as another count, including four-level runs *inside* the full
    // chain. Only accept byte-identical subranges for display.
    internal static bool OnlyNestedMipTails(IReadOnlyList<TextureMipChainEvidence> candidates, int width, int height)
    {
        if (candidates.Count < 2) return false;
        var full = candidates[0].Mips;
        if (full.Count == 0 || full[0].Width != width || full[0].Height != height) return false;
        foreach (var suffix in candidates.Skip(1))
        {
            int start = 1;
            while (start < full.Count && full[start].HeaderRelativeOffset - sizeof(int) != suffix.ArrayRelativeOffset)
                start++;
            if (start + suffix.Mips.Count > full.Count || suffix.Mips.Count == 0 ||
                suffix.DeclaredMipCount != suffix.Mips.Count || suffix.DeclaredMipCount != full[start - 1].Height ||
                suffix.ArrayLogicalOffset != full[start].HeaderLogicalOffset - sizeof(int)) return false;
            for (int i = 0; i < suffix.Mips.Count; i++)
            {
                var mip = full[start + i];
                var tail = suffix.Mips[i];
                if (mip.Storage != "Inline" || !mip.BulkOffsetMatchesPayload || string.IsNullOrEmpty(mip.PayloadSha256) ||
                    tail.MipIndex != i || mip.MipIndex != start + i ||
                    tail with { MipIndex = mip.MipIndex, PackageChunkNumbers = mip.PackageChunkNumbers } != mip ||
                    !tail.PackageChunkNumbers.SequenceEqual(mip.PackageChunkNumbers)) return false;
            }
        }
        return true;
    }

    private static NativeTextureFormatProfile ValidateReportGate(TextureReconnaissanceReport report, bool viewOnly = false)
    {
        if (report.SchemaVersion != TextureReconnaissanceService.CurrentSchemaVersion)
        {
            Refuse(
                "NTX010",
                "The reconnaissance report schema is stale; rerun Native texture recon first.");
        }

        // Lightmaps and shadow maps are Texture2D underneath; they can be viewed, not exported into a mod.
        if (!report.ClassName.Equals("Texture2D", StringComparison.OrdinalIgnoreCase) &&
            !(viewOnly && report.ClassName is { } name && (name.Equals("LightMapTexture2D", StringComparison.OrdinalIgnoreCase) ||
                                                          name.Equals("ShadowMapTexture2D", StringComparison.OrdinalIgnoreCase))))
        {
            Refuse("NTX011", "The first exporter supports only the exact Texture2D class.");
        }

        if (report.PropertyStreamRelativeOffset is null || report.NativeDataRelativeOffset is null)
        {
            Refuse("NTX012", "The UObject property stream was not verified.");
        }

        NativeTextureFormatProfile formatProfile;
        if (viewOnly && report.Properties.SingleOrDefault(p => p.Name.Equals("Format", StringComparison.OrdinalIgnoreCase))
            is { NumericValue: 25 } format && format.ValuePreview.Equals("PF_V8U8", StringComparison.OrdinalIgnoreCase))
            formatProfile = NativeTextureFormats.V8U8Preview;
        else if (!NativeTextureFormats.TryResolve(report, out formatProfile))
        {
            Refuse(
                "NTX013",
                "The verified texture format is not a currently supported PF_DXT1, PF_DXT5, or PF_BC5 profile.");
        }

        if (report.MipCandidates.Count != 1 && (!viewOnly || report.MipCandidates.Count == 0 ||
            !OnlyNestedMipTails(report.MipCandidates, RequiredIntProperty(report, "SizeX"), RequiredIntProperty(report, "SizeY"))))
        {
            Refuse("NTX015", "Exactly one mip-layout candidate is required.");
        }

        var candidate = report.MipCandidates[0];
        if (candidate.Confidence < TextureReconnaissanceConfidence.StrongCandidate ||
            candidate.DeclaredMipCount < 1 ||
            candidate.DeclaredMipCount != candidate.Mips.Count)
        {
            Refuse("NTX016", "The unique mip chain does not meet the strong-candidate gate.");
        }

        var crunch = report.Properties.SingleOrDefault(property =>
            property.Name.Equals("bUseCrunchCompression", StringComparison.OrdinalIgnoreCase));
        var compressedSizeEvidence = candidate.Mips.Any(mip =>
            mip.StoredSize > 0 && mip.ElementCount > 0 && mip.StoredSize < mip.ElementCount);
        if (crunch is not null && crunch.NumericValue != 1)
        {
            Refuse("NTX014", "bUseCrunchCompression is present but is not True.");
        }
        if (crunch is null && !compressedSizeEvidence)
        {
            // Very small LZ4 blocks can grow. The view decoder still validates
            // each bulk header and the exact output size before uploading.
            if (viewOnly && candidate.Mips.All(m =>
                    m.BulkDataFlags == Ue3BulkMipDecoder.LostArkCompressedBulkFlag &&
                    m.Storage == "Inline" && m.BulkOffsetMatchesPayload && m.StoredSize > 0 &&
                    m.ElementCount == formatProfile.CalculateMipBytes(m.Width, m.Height))) return formatProfile;
            Refuse(
                "NTX014",
                "Neither bUseCrunchCompression=True nor a confirmed compressed-size mip chain was verified.");
        }

        return formatProfile;
    }

    private static void ValidateMipGate(
        TextureMipEvidence mip,
        int index,
        int width,
        int height,
        int exportSize,
        int smallest)
    {
        // Block-compressed mips stop at one 4x4 block; uncompressed ones go down to single pixels.
        var expectedWidth = Math.Max(smallest, width >> index);
        var expectedHeight = Math.Max(smallest, height >> index);
        if (mip.MipIndex != index || mip.Width != expectedWidth || mip.Height != expectedHeight)
        {
            Refuse(
                "NTX017",
                $"Mip {index} dimensions/order are not the verified block-aligned chain: " +
                $"expected {expectedWidth}x{expectedHeight}, found {mip.Width}x{mip.Height}.");
        }

        if (!mip.Storage.Equals("Inline", StringComparison.Ordinal) ||
            !mip.BulkOffsetMatchesPayload ||
            mip.PayloadRelativeOffset is null ||
            mip.PayloadLogicalOffset is null ||
            string.IsNullOrWhiteSpace(mip.PayloadSha256) ||
            mip.StoredSize <= 0 ||
            mip.PayloadRelativeOffset < 0 ||
            mip.PayloadRelativeOffset > exportSize - mip.StoredSize)
        {
            Refuse("NTX018", TextureFileCache.IsExternal(mip)
                ? $"Mip {index} is streamed from the game's texture file cache, not stored in the package; " +
                  "Arkive can show streamed textures but cannot yet export them for editing."
                : $"Mip {index} is not a bounded, hash-verified inline payload.");
        }
    }

    private static int RequiredIntProperty(TextureReconnaissanceReport report, string name)
    {
        var property = report.Properties.SingleOrDefault(item =>
            item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (property?.NumericValue is not { } value || value is <= 0 or > 65_536)
        {
            throw new NativeTextureExportRefusalException(
                "NTX019",
                $"The required positive {name} property was not verified.");
        }

        return checked((int)value);
    }

    private static void Refuse(string code, string message) =>
        throw new NativeTextureExportRefusalException(code, message);

    private static async Task<string> ComputeFileHashAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    /// <summary>Writes a native texture manifest to a new file (it never replaces an existing one).</summary>
    public static Task SaveManifestAsync(string path, NativeTextureExportManifest manifest,
        CancellationToken cancellationToken = default) =>
        SaveJsonAtomicAsync(Path.GetFullPath(path), manifest, cancellationToken);

    private static async Task SaveJsonAtomicAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    value,
                    JsonOptions,
                    cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static string SafePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray())
            .Trim()
            .TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned)
            ? "texture"
            : cleaned[..Math.Min(80, cleaned.Length)];
    }
}
