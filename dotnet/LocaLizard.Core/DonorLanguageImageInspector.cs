using System.Text.RegularExpressions;

namespace LocaLizard.Core;

public sealed record DonorLanguageImageMatch(
    string ImageFile, int Index, string Name, int BuildFamily, string Architecture,
    string Version, string DefaultUiLanguage, bool HasRussianLanguage);

/// <summary>
/// Inspects the donor's actual Windows image language inventory. This does not
/// attempt to extract a language pack from the WIM: it identifies the donor's
/// installed language and lets the build use separately serviced Microsoft LP/FOD
/// packages for the target edition.
/// </summary>
public static class DonorLanguageImageInspector
{
    public static bool ContainsRussianInstalledLanguage(string dismIntlOutput)
    {
        if (string.IsNullOrWhiteSpace(dismIntlOutput)) return false;

        var defaultUi = Regex.Match(dismIntlOutput,
            @"(?im)^\s*Default system UI language\s*:\s*([a-z]{2}-[a-z]{2})\s*$");
        if (defaultUi.Success &&
            defaultUi.Groups[1].Value.Equals("ru-RU", StringComparison.OrdinalIgnoreCase))
            return true;

        var installed = Regex.Match(dismIntlOutput,
            @"(?ims)^\s*Installed language\(s\)\s*:\s*(.*?)(?=^\s*[A-Za-z][^\r\n]{0,80}:|\z)");
        return installed.Success &&
               Regex.IsMatch(installed.Groups[1].Value, @"(?i)(?<![a-z])ru-ru(?![a-z])");
    }

    public static async Task<IReadOnlyList<DonorLanguageImageMatch>> InspectAsync(
        string donorRoot, string workDirectory, WindowsImageService images,
        ProcessRunner runner, CancellationToken ct, Action<string>? log = null,
        bool retainConvertedEsd = false)
    {
        var sources = Path.Combine(donorRoot, "sources");
        if (!Directory.Exists(sources)) return [];

        var files = AdkBootstrapper.EnumerateFilesSafely(sources, "install*.wim")
            .Concat(AdkBootstrapper.EnumerateFilesSafely(sources, "install*.esd"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var matches = new List<DonorLanguageImageMatch>();

        foreach (var original in files)
        {
            ct.ThrowIfCancellationRequested();
            var imageFile = original;
            var temporaryWim = false;
            if (Path.GetExtension(original).Equals(".esd", StringComparison.OrdinalIgnoreCase))
            {
                var convertedDirectory = Path.Combine(workDirectory, "donor_images");
                if (retainConvertedEsd) Directory.CreateDirectory(convertedDirectory);
                imageFile = retainConvertedEsd
                    ? Path.Combine(convertedDirectory, Path.GetFileNameWithoutExtension(original) + "_" + Guid.NewGuid().ToString("N") + ".wim")
                    : Path.Combine(workDirectory, "donor_language_" + Guid.NewGuid().ToString("N") + ".wim");
                await runner.RunAsync("dism.exe",
                    ["/Export-Image", $"/SourceImageFile:{original}", "/All",
                     $"/DestinationImageFile:{imageFile}", "/Compress:max", "/CheckIntegrity"],
                    cancellationToken: ct, timeout: TimeSpan.FromHours(3));
                temporaryWim = !retainConvertedEsd;
            }

            try
            {
                foreach (var info in await images.GetImageInfoAsync(imageFile, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    var mount = Path.Combine(workDirectory,
                        $"donor_language_mount_{info.Index}_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(mount);
                    var mounted = false;
                    try
                    {
                        await runner.RunAsync("dism.exe",
                            ["/Mount-Image", $"/ImageFile:{imageFile}", $"/Index:{info.Index}",
                             $"/MountDir:{mount}", "/CheckIntegrity"],
                            cancellationToken: ct, timeout: TimeSpan.FromMinutes(40));
                        mounted = true;
                        var intl = await runner.RunAsync("dism.exe",
                            [$"/Image:{mount}", "/Get-Intl", "/English"],
                            cancellationToken: ct, timeout: TimeSpan.FromMinutes(10));
                        var hasRussian = ContainsRussianInstalledLanguage(intl.StandardOutput);
                        var ui = Regex.Match(intl.StandardOutput,
                            @"(?im)^\s*Default system UI language\s*:\s*([^\r\n]+)");
                        var uiLanguage = ui.Success ? ui.Groups[1].Value.Trim() : "unknown";
                        var item = new DonorLanguageImageMatch(imageFile, info.Index, info.Name,
                            info.BuildFamily, info.NormalizedArchitecture, info.Version, uiLanguage, hasRussian);
                        matches.Add(item);
                        log?.Invoke(hasRussian
                            ? $"ISO-донор: в {Path.GetFileName(original)}, индекс {info.Index} ({info.Name}) обнаружен установленный ru-RU; default UI={uiLanguage}."
                            : $"ISO-донор: {Path.GetFileName(original)}, индекс {info.Index}; установленный ru-RU не обнаружен (default UI={uiLanguage}).");
                    }
                    finally
                    {
                        if (mounted)
                            await runner.RunAsync("dism.exe",
                                ["/Unmount-Image", $"/MountDir:{mount}", "/Discard"],
                                cancellationToken: CancellationToken.None, throwOnError: false,
                                timeout: TimeSpan.FromMinutes(20));
                        try { if (Directory.Exists(mount)) Directory.Delete(mount, true); } catch { }
                    }
                }
            }
            finally
            {
                if (temporaryWim)
                    try { if (File.Exists(imageFile)) File.Delete(imageFile); } catch { }
            }
        }

        return matches;
    }
}
