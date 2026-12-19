using System.Security.Cryptography;
using System.Text.Json;

namespace LocaLizard.Core;

public sealed record EnterpriseOverlayFile(string RelativePath, string Category, long Bytes, string Sha256);
public sealed record EnterpriseOverlayReport(
    int FilesCopied,
    int FilesAlreadyPresent,
    long BytesCopied,
    string ManifestPath,
    string ManifestSha256,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Experimental, unsupported file-level transfer of Russian language resources from
/// an exactly matching Enterprise donor image. This is deliberately not represented
/// as a CBS language-pack installation: copying component-store payloads does not
/// register a package in the target image's CBS state.
/// </summary>
public sealed class EnterpriseDonorOverlayService(ProcessRunner runner)
{
    private readonly ProcessRunner _runner = runner;
    private static readonly string[] CultureRoots =
    [
        @"Windows\System32",
        @"Windows\SysWOW64",
        @"Windows\PolicyDefinitions",
        @"Windows\Help",
        @"Windows\Branding",
        @"Program Files",
        @"Program Files (x86)"
    ];

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinSxS", "WindowsApps", "System Volume Information", "$Recycle.Bin",
        "config", "DriverStore", "drivers", "catroot", "catroot2", "LogFiles"
    };

    public static bool IsEligibleDonor(DonorLanguageImageMatch donor, ImageInfo target)
    {
        if (!donor.HasRussianLanguage) return false;
        if (!target.Name.Contains("IoT", StringComparison.OrdinalIgnoreCase) ||
            !target.Name.Contains("Enterprise", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!donor.Name.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ||
            donor.Name.Contains("IoT", StringComparison.OrdinalIgnoreCase))
            return false;
        if (donor.BuildFamily == 0 || donor.BuildFamily != target.BuildFamily) return false;
        if (!string.Equals(donor.Version.Trim(), target.Version.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(BuildNumbers.Architecture(donor.Architecture), target.NormalizedArchitecture,
                StringComparison.OrdinalIgnoreCase))
            return false;
        return PackageCompatibilityService.ProductFamily(target) == "Client";
    }

    public static DonorLanguageImageMatch? FindEligibleDonor(
        IEnumerable<DonorLanguageImageMatch> donors, ImageInfo target) =>
        donors.Where(x => IsEligibleDonor(x, target))
            .OrderBy(x => x.ImageFile, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Index)
            .FirstOrDefault();

    public async Task<EnterpriseOverlayReport> ApplyAsync(
        DonorLanguageImageMatch donor,
        ImageInfo target,
        string targetMount,
        string workDirectory,
        CancellationToken ct,
        Action<string>? log = null,
        string? manifestDirectory = null)
    {
        if (!IsEligibleDonor(donor, target))
            throw new InvalidDataException(
                "Режим B запрещён: требуется русский Windows Enterprise-донор без IoT, с полностью совпадающими версией, build family и архитектурой целевого IoT Enterprise.");

        if (!File.Exists(donor.ImageFile))
            throw new FileNotFoundException("Файл WIM-донорского образа недоступен. ISO-донор должен оставаться подключённым во время обработки.", donor.ImageFile);
        if (!Directory.Exists(targetMount))
            throw new DirectoryNotFoundException("Целевой WIM не смонтирован.");

        var donorMount = Path.Combine(workDirectory, "mode_b_donor_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(donorMount);
        var mounted = false;
        try
        {
            log?.Invoke($"Режим B: монтирую Enterprise-донор, индекс {donor.Index}, версия {donor.Version}, архитектура {donor.Architecture} (read-only).");
            await _runner.RunAsync("dism.exe",
                ["/Mount-Image", $"/ImageFile:{Path.GetFullPath(donor.ImageFile)}", $"/Index:{donor.Index}",
                 $"/MountDir:{donorMount}", "/ReadOnly", "/CheckIntegrity"],
                cancellationToken: ct, timeout: TimeSpan.FromMinutes(60));
            mounted = true;

            var reportDirectory = string.IsNullOrWhiteSpace(manifestDirectory)
                ? Path.Combine(workDirectory, "mode_b_overlay")
                : Path.GetFullPath(manifestDirectory);
            Directory.CreateDirectory(reportDirectory);
            var report = await HarvestAsync(donorMount, targetMount, donor, target,
                reportDirectory, ct, log);
            log?.Invoke($"Режим B: перенесено файлов {report.FilesCopied}, уже совпадало {report.FilesAlreadyPresent}, объём {report.BytesCopied / 1024d / 1024d:F1} MiB.");
            log?.Invoke("Режим B не регистрирует Language Pack в CBS и не гарантирует дальнейшее обслуживание образа через Windows Update/DISM.");
            return report;
        }
        finally
        {
            if (mounted)
                await _runner.RunAsync("dism.exe", ["/Unmount-Image", $"/MountDir:{donorMount}", "/Discard"],
                    cancellationToken: CancellationToken.None, throwOnError: false, timeout: TimeSpan.FromMinutes(30));
            try { if (Directory.Exists(donorMount)) Directory.Delete(donorMount, true); } catch { }
        }
    }

    public static IReadOnlyList<(string RelativePath, string Category)> EnumerateCandidateFiles(string donorRoot)
    {
        if (!Directory.Exists(donorRoot)) throw new DirectoryNotFoundException(donorRoot);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var relativeRoot in CultureRoots)
        {
            var absoluteRoot = Path.Combine(donorRoot, relativeRoot);
            if (!Directory.Exists(absoluteRoot)) continue;
            AddCultureTrees(absoluteRoot, donorRoot, relativeRoot.StartsWith("Program Files", StringComparison.OrdinalIgnoreCase)
                ? "Program Files MUI" : "Windows MUI", files);
        }

        var winsxs = Path.Combine(donorRoot, "Windows", "WinSxS");
        if (Directory.Exists(winsxs))
        {
            foreach (var directory in Directory.EnumerateDirectories(winsxs, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(directory);
                if (!name.Contains("ru-ru", StringComparison.OrdinalIgnoreCase)) continue;
                AddTree(directory, donorRoot, "WinSxS language satellite", files);
            }

            var manifests = Path.Combine(winsxs, "Manifests");
            if (Directory.Exists(manifests))
                foreach (var file in Directory.EnumerateFiles(manifests, "*ru-ru*.manifest", SearchOption.TopDirectoryOnly))
                    AddFile(file, donorRoot, "WinSxS component manifest", files);
        }

        return files.Select(x => (x.Key, x.Value))
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<EnterpriseOverlayReport> HarvestAsync(
        string donorRoot,
        string targetRoot,
        DonorLanguageImageMatch donor,
        ImageInfo target,
        string manifestDirectory,
        CancellationToken ct,
        Action<string>? log)
    {
        var candidates = EnumerateCandidateFiles(donorRoot).ToDictionary(x => x.RelativePath, x => x.Category,
            StringComparer.OrdinalIgnoreCase);

        // CBS package manifests are copied only together with a Microsoft-signed catalog.
        var servicingPackages = Path.Combine(donorRoot, "Windows", "servicing", "Packages");
        var signatureVerifier = new PackageSignatureVerifier(_runner);
        if (Directory.Exists(servicingPackages))
        {
            foreach (var mum in Directory.EnumerateFiles(servicingPackages, "*ru-ru*.mum", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                var cat = Path.ChangeExtension(mum, ".cat");
                if (!File.Exists(cat))
                {
                    log?.Invoke($"Режим B: CBS MUM пропущен без парного CAT: {Path.GetFileName(mum)}.");
                    continue;
                }

                var signature = await signatureVerifier.VerifyMicrosoftAsync(cat, ct);
                if (!signature.IsValid)
                {
                    log?.Invoke($"Режим B: CBS-пара отклонена, CAT не имеет действительной подписи Microsoft: {Path.GetFileName(cat)}.");
                    continue;
                }

                AddFile(mum, donorRoot, "CBS package manifest (MUM)", candidates);
                AddFile(cat, donorRoot, "CBS signed catalog (CAT)", candidates);
            }
        }

        if (candidates.Count == 0)
            throw new InvalidDataException("В Enterprise-доноре не найдено ни одного поддерживаемого ru-RU MUI/WinSxS/CBS-файла для режима B.");

        var work = manifestDirectory;
        Directory.CreateDirectory(work);
        var planned = new List<EnterpriseOverlayFile>();
        var conflicts = new List<string>();
        var alreadyPresent = 0;
        long bytesCopied = 0;

        foreach (var (relative, category) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var source = Path.GetFullPath(Path.Combine(donorRoot, relative));
            var destination = Path.GetFullPath(Path.Combine(targetRoot, relative));
            if (!IsInside(donorRoot, source) || !IsInside(targetRoot, destination))
                throw new InvalidDataException("Обнаружен путь за пределами смонтированного Windows-образа.");

            var sourceInfo = new FileInfo(source);
            if (!sourceInfo.Exists) continue;
            var hash = await HashFileAsync(source, ct);

            if (File.Exists(destination))
            {
                var targetHash = await HashFileAsync(destination, ct);
                if (!hash.Equals(targetHash, StringComparison.OrdinalIgnoreCase))
                    conflicts.Add(relative);
                else
                    alreadyPresent++;
            }
            else
            {
                bytesCopied = checked(bytesCopied + sourceInfo.Length);
            }

            planned.Add(new EnterpriseOverlayFile(relative, category, sourceInfo.Length, hash));
        }

        if (conflicts.Count > 0)
            throw new InvalidDataException(
                "Режим B остановлен до копирования: в целевом IoT-образе уже есть файлы с теми же путями, но другим содержимым. Конфликты: " +
                string.Join(", ", conflicts.Take(12)) + (conflicts.Count > 12 ? " …" : ""));

        var copied = 0;
        foreach (var entry in planned)
        {
            ct.ThrowIfCancellationRequested();
            var source = Path.Combine(donorRoot, entry.RelativePath);
            var destination = Path.Combine(targetRoot, entry.RelativePath);
            if (File.Exists(destination)) continue;

            var directory = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(directory);
            var temporary = destination + ".locallizard-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, temporary, false);
                var copiedHash = await HashFileAsync(temporary, ct);
                if (!entry.Sha256.Equals(copiedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 изменился во время копирования: " + entry.RelativePath);
                File.Move(temporary, destination, false);
                copied++;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
        }

        var warnings = new[]
        {
            "Режим B — неподдерживаемый перенос файлов из другой редакции Windows; он не эквивалентен установке Language Pack через DISM.",
            "CBS MUM/CAT файлы и WinSxS payload копируются, но состояние регистрации пакетов в CBS/COMPONENTS не создаётся и не обновляется.",
            "ACL, hard-link topology и component-store ownership исходного Enterprise-образа не переносятся; скопированные файлы становятся обычными файлами.",
            "Структурная проверка WIM не доказывает, что язык станет доступен как установленный, что Setup/OOBE будет полностью русским или что Windows Update сможет обслуживать образ."
        };

        var safeTargetName = new string(target.Name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        var manifestPath = Path.Combine(work, $"index-{target.Index}-{safeTargetName}-resource-manifest.json");
        if (File.Exists(manifestPath))
            throw new IOException("Ресурсный манифест режима B уже существует; используйте новый каталог отчётов: " + manifestPath);
        var manifest = new
        {
            schema_version = 1,
            mode = "B-experimental-enterprise-file-overlay",
            created_at = DateTimeOffset.UtcNow,
            donor = new { image = donor.ImageFile, index = donor.Index, name = donor.Name, version = donor.Version, architecture = donor.Architecture },
            target = new { index = target.Index, name = target.Name, version = target.Version, architecture = target.NormalizedArchitecture },
            copied_files = planned,
            files_copied = copied,
            files_already_present = alreadyPresent,
            bytes_copied = bytesCopied,
            warnings
        };
        await File.WriteAllTextAsync(manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), ct);
        var manifestHash = await HashFileAsync(manifestPath, ct);
        log?.Invoke("Режим B: записан детальный SHA-256 manifest: " + manifestPath);

        return new EnterpriseOverlayReport(copied, alreadyPresent, bytesCopied, manifestPath, manifestHash, warnings);
    }

    private static void AddCultureTrees(
        string baseDirectory,
        string donorRoot,
        string category,
        IDictionary<string, string> files)
    {
        var pending = new Stack<string>();
        pending.Push(baseDirectory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(current).ToArray(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var directory in directories)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(directory); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;

                var name = Path.GetFileName(directory);
                if (name.Equals("ru-RU", StringComparison.OrdinalIgnoreCase))
                {
                    AddTree(directory, donorRoot, category, files);
                    continue;
                }
                if (ExcludedDirectoryNames.Contains(name)) continue;
                pending.Push(directory);
            }
        }
    }

    private static void AddTree(
        string directory,
        string donorRoot,
        string category,
        IDictionary<string, string> files)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(current).ToArray(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else AddFile(entry, donorRoot, category, files);
            }
        }
    }

    private static void AddFile(
        string file,
        string donorRoot,
        string category,
        IDictionary<string, string> files)
    {
        var relative = Path.GetRelativePath(donorRoot, file);
        if (relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
            throw new InvalidDataException("Файл-донор находится за пределами образа.");
        files[relative] = category;
    }

    private static bool IsInside(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }
}
