namespace LocaLizard.Core;

public sealed record DonorLanguagePackMatch(
    string PackagePath, ImageInfo Target, DismPackageIdentity Identity);

/// <summary>
/// Finds standalone Russian OS language-pack CABs in a donor ISO and validates
/// their Microsoft signature and CBS package identity against target images.
/// A language already baked into install.wim/install.esd is not a standalone CAB
/// and cannot be exported by the supported DISM servicing commands.
/// </summary>
public static class DonorLanguagePackScanner
{
    public static IReadOnlyList<string> FindRussianLanguagePackCabs(string root)
    {
        if (!Directory.Exists(root)) return [];

        return AdkBootstrapper.EnumerateFilesSafely(root, "*.cab")
            .Where(IsRussianLanguagePackCab)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsRussianLanguagePackCab(string path)
    {
        if (!Path.GetExtension(path).Equals(".cab", StringComparison.OrdinalIgnoreCase))
            return false;

        var name = Path.GetFileNameWithoutExtension(path);
        if (!name.Contains("ru-ru", StringComparison.OrdinalIgnoreCase))
            return false;

        var isOperatingSystemLanguagePack =
            name.Contains("client-language-pack", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("client-languagepack", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("clientlanguagepack", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("server-language-pack", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("server-languagepack", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("serverlanguagepack", StringComparison.OrdinalIgnoreCase);

        if (!isOperatingSystemLanguagePack)
            return false;

        return !new[] { "winpe", "setup", "recovery", "languagefeatures", "localexperiencepack" }
            .Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<IReadOnlyList<DonorLanguagePackMatch>> FindCompatiblePackagesAsync(
        string root,
        IEnumerable<ImageInfo> targets,
        ProcessRunner runner,
        CancellationToken ct,
        Action<string>? log = null)
    {
        var candidates = FindRussianLanguagePackCabs(root);
        if (candidates.Count == 0) return [];

        var uniqueTargets = targets
            .Where(image => image.BuildFamily != 0 && BuildNumbers.IsSupportedArchitecture(image.NormalizedArchitecture))
            .DistinctBy(image => (image.BuildFamily, image.NormalizedArchitecture,
                PackageCompatibilityService.ProductFamily(image)))
            .ToArray();

        var signatures = new PackageSignatureVerifier(runner);
        var identities = new DismPackageIdentityInspector(runner);
        var matches = new List<DonorLanguagePackMatch>();

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var signature = await signatures.VerifyMicrosoftAsync(candidate, ct);
            if (!signature.IsValid)
            {
                log?.Invoke($"Донорский CAB {Path.GetFileName(candidate)} отклонён: нет действительной подписи Microsoft ({signature.Error ?? signature.Status}).");
                continue;
            }

            foreach (var target in uniqueTargets)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var productFamily = PackageCompatibilityService.ProductFamily(target);
                    var resourceType = PackageCompatibilityService.IsServer(productFamily)
                        ? LanguageResourceType.ServerLanguagePack
                        : LanguageResourceType.ClientLanguagePack;
                    var request = PackageCompatibilityService.CreateRequest(target, resourceType);
                    var identity = await identities.InspectLanguagePackAsync(candidate, request, ct);
                    matches.Add(new DonorLanguagePackMatch(candidate, target, identity));
                    log?.Invoke($"Найден совместимый ru-RU {identity.PackageName}: {Path.GetFileName(candidate)}; build={identity.BuildFamily}; arch={identity.Architecture}.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log?.Invoke($"Донорский CAB {Path.GetFileName(candidate)} не подходит для {target.BuildFamily}/{target.NormalizedArchitecture}: {ex.Message}");
                }
            }
        }

        return matches
            .DistinctBy(match => (Path.GetFullPath(match.PackagePath), match.Target.BuildFamily,
                match.Target.NormalizedArchitecture, PackageCompatibilityService.ProductFamily(match.Target)))
            .ToArray();
    }
}
