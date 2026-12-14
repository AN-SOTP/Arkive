using System.Collections.Concurrent;
using Arkive.Core.Archives;
using Arkive.Core.Assets;
using Arkive.Core.Packages;
using Arkive.Core.Discovery;
using Arkive.Core.Particles;

internal static class RenderingAudit
{
    public static object Scan(string directory, bool particles = false)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint };
        var provider = ChunkProtectionProviderFactory.CreateWesternGlobal();
        var totals = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var errors = new ConcurrentDictionary<string, int>();
        var packages = 0;
        var withEffects = 0;
        Parallel.ForEach(Directory.EnumerateFiles(directory, "*.upk", options),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, path =>
        {
            if (particles && !LostArkPackageName.GetDisplayName(path).StartsWith("fx_", StringComparison.OrdinalIgnoreCase)) return;
            Interlocked.Increment(ref packages);
            try
            {
                var catalog = new AssetCatalogReader(protectionProvider: provider).Read(path);
                if (catalog.Assets.Any(a => a.ClassName.Equals("ParticleSystem", StringComparison.OrdinalIgnoreCase)))
                    Interlocked.Increment(ref withEffects);
                if (particles)
                {
                    if (catalog.Assets.Any(a => a.ClassName.StartsWith("EFParticleModule", StringComparison.OrdinalIgnoreCase)))
                        ParticleEffectModels.AuditModules(catalog, path, provider, key => totals.AddOrUpdate(key, 1, (_, n) => n + 1));
                    return;
                }
                foreach (var group in catalog.Assets.Where(a => Relevant(a.ClassName)).GroupBy(a => a.ClassName.ToLowerInvariant()))
                {
                    var count = group.LongCount();
                    totals.AddOrUpdate(group.Key, count, (_, old) => old + count);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or
                                             ArgumentException or UnauthorizedAccessException or OverflowException)
            {
                errors.AddOrUpdate(ex.GetType().Name, 1, (_, count) => count + 1);
            }
        });
        return new
        {
            Packages = packages,
            PackagesWithEffects = withEffects,
            FailedPackages = errors.Values.Sum(),
            Errors = errors,
            ParticleClasses = particles ? ParticleEffectModels.ModuleClasses(directory, provider) : null,
            Exports = totals.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                .ToDictionary(p => p.Key, p => p.Value)
        };
    }

    private static bool Relevant(string name) =>
        name.Contains("particle", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("material", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("StaticMesh", StringComparison.OrdinalIgnoreCase);
}
