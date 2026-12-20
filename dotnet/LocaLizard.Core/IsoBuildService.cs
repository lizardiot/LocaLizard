using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocaLizard.Core;

public sealed class IsoBuildService
{
    private readonly ProcessRunner _runner = new();
    private readonly WindowsImageService _images;
    private readonly UupDumpClient _uup = new();
    private readonly AdkBootstrapper _adk;
    private readonly WimSplitService _splitter;
    private readonly WinReService _winre;
    private readonly SetupLocalizationService _setup;
    private readonly HyperVSmokeTestService _hyperv;
    private readonly List<string> _donorSetupPackages = [];
    public Func<string, Task<bool>>? ConfirmHyperVSetup { get; set; }

    public event Action<string>? Log;
    public event Action<string>? Status;
    public event Action<BuildProgress>? Progress;

    public IsoBuildService()
    {
        _images = new WindowsImageService(_runner);
        _adk = new AdkBootstrapper(_runner);
        _splitter = new WimSplitService(_runner, _images);
        _winre = new WinReService(_runner, _adk);
        _setup = new SetupLocalizationService(_runner, _images, _adk);
        _hyperv = new HyperVSmokeTestService(_runner);
        _runner.OutputLine += line => Log?.Invoke(line);
    }

    public async Task<string> RunAsync(RunOptions options, CancellationToken ct)
    {
        Validate(options);
        EnsureWindowsAdmin();
        var source = Path.GetFullPath(options.SourceIso);
        var output = Path.GetFullPath(options.OutputIso);
        var workRoot = Path.GetFullPath(options.WorkDirectory);
        var packageRoot = Path.GetFullPath(options.PackageDirectory);
        Directory.CreateDirectory(workRoot);
        Directory.CreateDirectory(packageRoot);

        var sourceSize = new FileInfo(source).Length;
        var workRequired = (long)(sourceSize * 3.5) + 8L * 1024 * 1024 * 1024;
        if (!string.IsNullOrWhiteSpace(options.DonorIso) && File.Exists(options.DonorIso))
            workRequired += (long)(new FileInfo(options.DonorIso).Length * 0.75);
        workRequired += GetDirectorySize(options.UpdatesDirectory) + GetDirectorySize(options.FodDirectory) +
                        GetDirectorySize(options.DriverDirectory);
        var outputRequired = (long)(sourceSize * 1.2) + 512L * 1024 * 1024;
        var workDrive = new DriveInfo(Path.GetPathRoot(workRoot)!);
        var outputDrive = new DriveInfo(Path.GetPathRoot(output)!);
        var sameDrive = string.Equals(workDrive.Name, outputDrive.Name, StringComparison.OrdinalIgnoreCase);
        var workAvailable = workDrive.AvailableFreeSpace;
        var outputAvailable = sameDrive ? workAvailable : outputDrive.AvailableFreeSpace;
        var requiredOnWork = sameDrive ? workRequired + outputRequired : workRequired;
        if (workAvailable < requiredOnWork)
            throw new IOException($"Недостаточно места на рабочем диске {workDrive.Name}: доступно {workAvailable / (1024d * 1024 * 1024):N1} GiB, требуется ориентировочно {requiredOnWork / (1024d * 1024 * 1024):N1} GiB.");
        if (!sameDrive && outputAvailable < outputRequired)
            throw new IOException($"Недостаточно места на диске результата {outputDrive.Name}: доступно {outputAvailable / (1024d * 1024 * 1024):N1} GiB, требуется ориентировочно {outputRequired / (1024d * 1024 * 1024):N1} GiB.");

        var outputDirectory = Path.GetDirectoryName(output)!;
        var partialOutput = Path.Combine(outputDirectory, $".{Path.GetFileNameWithoutExtension(output)}.{Guid.NewGuid():N}.partial.iso");
        var auditPath = output + ".localization-audit.json";
        if (File.Exists(output)) throw new IOException("Выходной ISO уже существует; перезапись запрещена.");
        if (File.Exists(auditPath)) throw new IOException("JSON-аудит для этого ISO уже существует; перезапись запрещена.");
        var work = Path.Combine(workRoot, "LocaLizard_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..8]);
        var media = Path.Combine(work, "media");
        Directory.CreateDirectory(media);
        var journal = new BuildJournal(Path.Combine(work, "build-state.json"), source, output);
        var sourceMounted = false;
        var donorMounted = false;
        string? activeDonorIso = null;
        IReadOnlyList<DonorLanguageImageMatch> donorLanguageInventory = [];
        try
        {
            await journal.RecordAsync("started", "in_progress", "Проверка параметров завершена; рабочая копия создаётся.", ct);
            var sourceHash = await ComputeSha256Async(source, ct);
            await journal.RecordAsync("source_verified", "completed", "SHA-256: " + sourceHash, ct);
            Status?.Invoke("Подключаю исходный ISO…");
            var sourceRoot = await MountIsoAsync(source, ct);
            sourceMounted = true;
            var copy = await _runner.RunAsync("robocopy.exe",
                [sourceRoot, media, "/E", "/COPY:DAT", "/DCOPY:DAT", "/A-:R", "/R:1", "/W:1", "/XJ", "/NFL", "/NDL", "/NP"],
                cancellationToken: ct, throwOnError: false, timeout: TimeSpan.FromHours(2),
                maxCapturedCharacters: 50_000);
            if (copy.ExitCode >= 8) throw new IOException($"Robocopy завершился с кодом {copy.ExitCode}.");
            await DismountIsoAsync(source);
            sourceMounted = false;
            await journal.RecordAsync("source_copied", "completed", "ISO скопирован в рабочую папку; Robocopy exit code=" + copy.ExitCode, ct);

            var sources = Path.Combine(media, "sources");
            var boot = Path.Combine(sources, "boot.wim");
            if (!File.Exists(boot)) throw new InvalidDataException("В исходном ISO отсутствует sources\\boot.wim.");
            _donorSetupPackages.Clear();
            _ = await _splitter.MergeInputAsync(sources, ct, message => Log?.Invoke(message));
            var installImages = Directory.EnumerateFiles(sources, "install*.wim").ToList();
            var esdImages = Directory.EnumerateFiles(sources, "install*.esd").ToArray();
            if (installImages.Count == 0 && esdImages.Length == 0)
                throw new InvalidDataException("В исходном ISO не найден install.wim/install.esd.");

            foreach (var esd in esdImages)
            {
                ct.ThrowIfCancellationRequested();
                var wim = Path.ChangeExtension(esd, ".wim");
                Status?.Invoke($"Преобразую {Path.GetFileName(esd)} → WIM…");
                await _runner.RunAsync("dism.exe",
                    ["/Export-Image", $"/SourceImageFile:{esd}", "/All", $"/DestinationImageFile:{wim}", "/Compress:max", "/CheckIntegrity"],
                    cancellationToken: ct, timeout: TimeSpan.FromHours(3));
                File.Delete(esd);
                installImages.Add(wim);
            }

            await journal.RecordAsync("install_images_normalized", "completed",
                $"WIM-образов: {installImages.Count}; ESD преобразованы; SWM обработаны.", ct);
            var imagePlan = new List<(string File, ImageInfo Info)>();
            foreach (var file in installImages)
                foreach (var info in await _images.GetImageInfoAsync(file, ct))
                    imagePlan.Add((file, info));

            if (!string.IsNullOrWhiteSpace(options.DonorIso))
            {
                var donor = Path.GetFullPath(options.DonorIso);
                if (donor.Equals(source, StringComparison.OrdinalIgnoreCase) || donor.Equals(output, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Донорский ISO должен отличаться от входного и выходного ISO.");
                Status?.Invoke("Проверяю русский ISO-донор…");
                var donorRoot = await MountIsoAsync(donor, ct);
                donorMounted = true;
                activeDonorIso = donor;
                donorLanguageInventory = await DonorLanguageImageInspector.InspectAsync(
                    donorRoot, work, _images, _runner, ct, message => Log?.Invoke(message),
                    retainConvertedEsd: options.EnableEnterpriseDonorOverlay);
                var russianDonorIndexes = donorLanguageInventory.Count(x => x.HasRussianLanguage);
                if (russianDonorIndexes == 0)
                    Log?.Invoke("В install.wim/install.esd ISO-донора не подтверждён установленный ru-RU. Проверю отдельные CAB; если их нет, русский LP/FOD будут получены из проверенных источников для целевой IoT-сборки.");
                else
                    Log?.Invoke($"В ISO-доноре подтверждён установленный ru-RU в индексах Windows: {russianDonorIndexes}. Для обычной локализации используются отдельные совместимые Microsoft-пакеты.");
                await ImportDonorPackagesAsync(donorRoot, imagePlan, packageRoot, work, ct);
                if (options.EnableEnterpriseDonorOverlay)
                    Log?.Invoke("Режим B включён: ISO-донор останется подключённым до завершения обработки индексов, чтобы при отсутствии CAB можно было смонтировать проверенный Enterprise WIM.");
                else
                {
                    await DismountIsoAsync(donor);
                    donorMounted = false;
                    activeDonorIso = null;
                }
                await journal.RecordAsync("donor_checked", "completed", "Проверка и импорт пакетов ISO-донора завершены.", ct);
            }

            var packages = FindPackages(packageRoot);
            var updatePlan = string.IsNullOrWhiteSpace(options.UpdatesDirectory)
                ? null : await UpdateManifestValidator.LoadAsync(options.UpdatesDirectory, ct: ct);

            var storeLxpRoot = Path.Combine(packageRoot, "store_lxp");
            if (!string.IsNullOrWhiteSpace(options.StoreProductId))
            {
                Directory.CreateDirectory(storeLxpRoot);
                var targets = imagePlan.Select(x => (x.Info.BuildFamily, x.Info.NormalizedArchitecture))
                    .Distinct().ToArray();
                var signatureVerifier = new PackageSignatureVerifier(_runner);
                var managedRepository = new ManagedRepositoryService();
                var storeDownloader = new StorePackageDownloader();
                using var storeProvider = new MicrosoftStoreProvider(options.StoreProductId);
                foreach (var target in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var storeRequest = new LanguageResourceRequest(target.BuildFamily,
                            target.NormalizedArchitecture, "ru-RU", "Client", LanguageResourceType.LocalExperiencePack);
                        var storeCandidates = await storeProvider.DiscoverAsync(storeRequest, ct);
                        foreach (var storeCandidate in storeCandidates)
                        {
                            try
                            {
                                var downloadedLxp = await storeDownloader.DownloadVerifiedAsync(
                                    storeCandidate, storeLxpRoot, target.NormalizedArchitecture,
                                    signatureVerifier, managedRepository, ct);
                                Log?.Invoke($"Найден и проверен Microsoft ru-RU LXP: {downloadedLxp.FileName}.");
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Log?.Invoke($"Store LXP пропущен ({storeCandidate.FileName}): {ex.Message}");
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log?.Invoke($"Store metadata не вернула ru-RU LXP для {target.BuildFamily}/{target.NormalizedArchitecture}: {ex.Message}");
                    }
                }
            }
            var lxpRoots = new[] { options.LxpDirectory, storeLxpRoot }
                .Where(x => !string.IsNullOrWhiteSpace(x) && Directory.Exists(x))
                .Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            var fodByTarget = new Dictionary<(int BuildFamily, string Architecture), string?>();
            if (!string.IsNullOrWhiteSpace(options.FodDirectory) && Directory.Exists(options.FodDirectory))
            {
                foreach (var item in imagePlan)
                    fodByTarget[(item.Info.BuildFamily, item.Info.NormalizedArchitecture)] = options.FodDirectory;
            }
            else
            {
                foreach (var item in imagePlan)
                {
                    var key = (item.Info.BuildFamily, item.Info.NormalizedArchitecture);
                    if (fodByTarget.ContainsKey(key)) continue;
                    fodByTarget[key] = await DiscoverAndDownloadRussianFodAsync(item.Info, packageRoot, ct);
                }
            }

            var completed = 0;
            foreach (var item in imagePlan)
            {
                ct.ThrowIfCancellationRequested();
                await ProcessImageIndexAsync(item, packages, packageRoot, options, work, updatePlan,
                    fodByTarget, lxpRoots, donorLanguageInventory, output, ct);
                completed++;
                await journal.RecordAsync("install_index_" + item.Info.Index, "completed",
                    $"{Path.GetFileName(item.File)}; build={item.Info.BuildFamily}; arch={item.Info.NormalizedArchitecture}", ct);
                var progressMessage = $"Обработано индексов: {completed}/{imagePlan.Count}";
                Status?.Invoke(progressMessage);
                Progress?.Invoke(new BuildProgress("install-index", completed, imagePlan.Count, progressMessage));
            }

            if (donorMounted && activeDonorIso is not null)
            {
                await DismountIsoAsync(activeDonorIso);
                donorMounted = false;
                activeDonorIso = null;
            }

            LocalizationStep setupAudit = new("disabled");
            if (options.ProcessSetup)
            {
                Status?.Invoke("Локализую Windows Setup и WinPE…");
                try
                {
                    var setupImage = imagePlan[0].Info;
                    var setupFod = fodByTarget.GetValueOrDefault((setupImage.BuildFamily, setupImage.NormalizedArchitecture));
                    setupAudit = await _setup.LocalizeAsync(media, setupImage.NormalizedArchitecture,
                        setupFod, _donorSetupPackages, updatePlan, ct, message => Log?.Invoke(message));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    setupAudit = new LocalizationStep("failed", Error: ex.Message);
                    if (!options.AllowPartialLocalization)
                        throw new InvalidOperationException("Полная локализация Setup/WinPE не выполнена. Включите режим частичной локализации только если принимаете неполный результат.", ex);
                    Log?.Invoke("Setup/WinPE не локализованы; разрешён частичный результат: " + ex.Message);
                }
                if (!options.AllowPartialLocalization && setupAudit.Status != "localized")
                    throw new InvalidOperationException($"Полная локализация Setup/WinPE не подтверждена: {setupAudit.Status}. {setupAudit.Error}");
            }
            await journal.RecordAsync("setup_localization", "completed", setupAudit.Status, ct);
            var splitReport = await _splitter.SplitOutputAsync(sources, options.SplitWim, ct, message => Log?.Invoke(message));
            await journal.RecordAsync("wim_split", "completed", options.SplitWim ? "install.wim разделён на SWM и проверен." : "Split-WIM отключён.", ct);
            ValidateMedia(media);
            var oscdimg = await _adk.EnsureOscdimgAsync(ct, message => Log?.Invoke(message));
            if (File.Exists(output)) throw new IOException("Выходной ISO уже существует; перезапись запрещена.");
            var bios = Path.Combine(media, "boot", "etfsboot.com");
            var uefi = Path.Combine(media, "efi", "microsoft", "boot", "efisys.bin");
            if (!File.Exists(bios) || !File.Exists(uefi))
                throw new InvalidDataException("Для BIOS/UEFI необходимы boot\\etfsboot.com и efi\\microsoft\\boot\\efisys.bin.");

            Status?.Invoke("Создаю загрузочный ISO…");
            var bootData = $"-bootdata:2#p0,e,b{bios}#pEF,e,b{uefi}";
            await _runner.RunAsync(oscdimg, ["-m", "-o", "-u2", "-udfver102", bootData, media, partialOutput],
                cancellationToken: ct, timeout: TimeSpan.FromHours(3));
            if (!File.Exists(partialOutput) || new FileInfo(partialOutput).Length < 1024 * 1024)
                throw new IOException("oscdimg не создал временный выходной ISO.");

            await journal.RecordAsync("iso_created", "completed", "Временный ISO создан; размер=" + new FileInfo(partialOutput).Length, ct);
            Status?.Invoke("Повторно подключаю временный ISO и проверяю WIM…");
            var verification = await VerifyOutputIsoAsync(partialOutput, ct);
            HyperVTestResult? hypervAudit = null;
            if (options.RunHyperVTest)
            {
                Status?.Invoke("Проверяю загрузку временного ISO в Hyper-V…");
                hypervAudit = await _hyperv.RunAsync(partialOutput, work,
                    ConfirmHyperVSetup ?? (_ => Task.FromResult(false)), ct, message => Log?.Invoke(message));
            }
            var outputHash = await ComputeSha256Async(partialOutput, ct);
            var buildManifest = new
            {
                schema_version = 1,
                application_version = AppInfo.Version,
                source_iso_sha256 = sourceHash,
                source_iso_name = Path.GetFileName(source),
                output_sha256 = outputHash,
                dism_file_version = GetToolFileVersion(Path.Combine(Environment.SystemDirectory, "dism.exe")),
                adk_oscdimg_file_version = GetToolFileVersion(oscdimg),
                target_indexes = imagePlan.Select(x => new
                {
                    image_file = Path.GetFileName(x.File),
                    x.Info.Index,
                    x.Info.Name,
                    x.Info.Version,
                    architecture = x.Info.NormalizedArchitecture
                }).ToArray(),
                update_packages = updatePlan?.Packages.Select(x => new { x.File, x.Kind, x.Sha256 }).ToArray() ?? [],
                package_inventory = packages.Select(x => new { x.File, x.Kind, x.Sha256 }).ToArray(),
                options = new
                {
                    options.ProcessSetup,
                    options.SplitWim,
                    options.RunHyperVTest,
                    options.AllowPartialLocalization,
                    options.EnableEnterpriseDonorOverlay,
                    has_donor_iso = options.DonorIso is not null,
                    has_fod_source = options.FodDirectory is not null,
                    has_lxp_source = options.LxpDirectory is not null,
                    has_updates = options.UpdatesDirectory is not null,
                    has_driver_source = options.DriverDirectory is not null,
                    has_unattend_file = options.UnattendFile is not null
                }
            };
            var audit = new
            {
                application = AppInfo.Name,
                version = AppInfo.Version,
                created_at = DateTimeOffset.Now,
                source_iso = source,
                output_iso = output,
                output_sha256 = outputHash,
                source_iso_sha256 = sourceHash,
                image_language_checks = _images.Audit,
                setup_winpe_localization = setupAudit,
                split_wim = splitReport,
                hyperv_smoke_test = hypervAudit,
                output_static_validation = verification,
                build_manifest = buildManifest,
                limitations = new[] { "Hyper-V screen verification is operator-confirmed, not automated." }
            };
            var auditJson = JsonSerializer.Serialize(audit, new JsonSerializerOptions { WriteIndented = true });
            await IsoBuildPublisher.PublishAsync(partialOutput, output, auditJson, ct);
            await journal.RecordAsync("iso_published", "completed", "SHA-256: " + outputHash, ct);
            await journal.RecordAsync("audit_written", "completed", auditPath, ct);

            if (!options.KeepWorkFiles)
            {
                try { Directory.Delete(work, true); }
                catch (Exception ex) { Log?.Invoke("Не удалось удалить временную папку: " + ex.Message); }
            }
            Status?.Invoke("Готово.");
            Log?.Invoke($"Создан ISO: {output}");
            Log?.Invoke($"JSON-аудит: {auditPath}");
            return output;
        }
        catch (Exception ex)
        {
            var outputAlreadyPublished = File.Exists(output);
            var stage = outputAlreadyPublished ? "published_report_failed" :
                ex is OperationCanceledException ? "cancelled" : "failed";
            var state = outputAlreadyPublished ? "partial_success" :
                ex is OperationCanceledException ? "cancelled" : "error";
            try { await journal.RecordAsync(stage, state, ex.ToString(), CancellationToken.None); } catch { }
            if (sourceMounted) await SafeDismountAsync(source);
            if (donorMounted && activeDonorIso is not null) await SafeDismountAsync(activeDonorIso);
            try { if (File.Exists(partialOutput)) File.Delete(partialOutput); } catch { }
            throw;
        }
    }

    public async Task<string> PatchExistingWimAsync(string sourceWim, string outputWim, RunOptions options, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Обработка WIM доступна только в Windows.");
        EnsureWindowsAdmin();
        sourceWim = Path.GetFullPath(sourceWim);
        outputWim = Path.GetFullPath(outputWim);
        if (!sourceWim.EndsWith(".wim", StringComparison.OrdinalIgnoreCase) || !File.Exists(sourceWim))
            throw new FileNotFoundException("Для режима patch-existing требуется существующий WIM.", sourceWim);
        if (!outputWim.EndsWith(".wim", StringComparison.OrdinalIgnoreCase) ||
            sourceWim.Equals(outputWim, StringComparison.OrdinalIgnoreCase) || File.Exists(outputWim))
            throw new InvalidOperationException("Выходной WIM должен быть новым файлом, отличным от исходного.");
        var outputFolder = Path.GetDirectoryName(outputWim)!;
        if (!Directory.Exists(outputFolder)) throw new DirectoryNotFoundException("Каталог выходного WIM не существует.");
        if (!Directory.Exists(options.WorkDirectory)) Directory.CreateDirectory(options.WorkDirectory);
        Directory.CreateDirectory(options.PackageDirectory);
        if (options.FodDirectory is not null && !Directory.Exists(options.FodDirectory))
            throw new DirectoryNotFoundException("FOD должен быть существующим каталогом.");
        var work = Path.Combine(options.WorkDirectory, "LocaLizard_PatchWIM_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(work);
        var staged = Path.Combine(work, Path.GetFileName(sourceWim));
        File.Copy(sourceWim, staged);
        var sourceInfos = await _images.GetImageInfoAsync(staged, ct);
        var imagePlan = sourceInfos.Select(info => (File: staged, Info: info)).ToList();
        _donorSetupPackages.Clear();
        if (options.EnableEnterpriseDonorOverlay && !options.AllowPartialLocalization)
            throw new InvalidOperationException("Режим B требует явного разрешения частичной локализации.");
        IReadOnlyList<DonorLanguageImageMatch> donorLanguageInventory = [];
        string? activePatchDonorIso = null;
        if (!string.IsNullOrWhiteSpace(options.DonorIso))
        {
            var donor = Path.GetFullPath(options.DonorIso);
            if (!File.Exists(donor) || donor.Equals(sourceWim, StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException("Русский ISO-донор не найден или совпадает с исходным WIM.", donor);
            var donorRoot = await MountIsoAsync(donor, ct);
            activePatchDonorIso = donor;
            try
            {
                if (options.EnableEnterpriseDonorOverlay)
                    donorLanguageInventory = await DonorLanguageImageInspector.InspectAsync(
                        donorRoot, work, _images, _runner, ct, message => Log?.Invoke(message),
                        retainConvertedEsd: true);
                await ImportDonorPackagesAsync(donorRoot, imagePlan, options.PackageDirectory, work, ct);
                if (!options.EnableEnterpriseDonorOverlay)
                {
                    await DismountIsoAsync(donor);
                    activePatchDonorIso = null;
                }
            }
            catch
            {
                if (activePatchDonorIso is not null) await SafeDismountAsync(activePatchDonorIso);
                throw;
            }
        }

        UpdatePlan? updatePlan = null;
        try
        {
            updatePlan = string.IsNullOrWhiteSpace(options.UpdatesDirectory)
                ? null : await UpdateManifestValidator.LoadAsync(options.UpdatesDirectory, ct: ct);
            var packages = FindPackages(options.PackageDirectory);
            for (var i = 0; i < imagePlan.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = imagePlan[i];
                var candidates = await FindVerifiedMatchingPackagesAsync(packages, item.Info, options.PackageDirectory, ct);
                if (candidates.Count == 0)
                {
                    Status?.Invoke($"Ищу Client Language Pack ru-RU для индекса {item.Info.Index}…");
                    try
                    {
                        packages.AddRange(await _uup.DownloadRussianLanguagePackAsync(item.Info, options.PackageDirectory,
                            _runner, message => Log?.Invoke(message), ct));
                        candidates = await FindVerifiedMatchingPackagesAsync(packages, item.Info, options.PackageDirectory, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log?.Invoke("UUP Dump не вернул пригодный CAB для patch-existing WIM: " + ex.Message);
                    }
                }
                if (candidates.Count == 0)
                {
                    try
                    {
                        packages.AddRange(await DiscoverAndDownloadLegacyLanguagePackAsync(item.Info, options.PackageDirectory, ct));
                        candidates = await FindVerifiedMatchingPackagesAsync(packages, item.Info, options.PackageDirectory, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log?.Invoke("Автоматический поиск CAB для patch-existing WIM не завершился успешно: " + ex.Message);
                    }
                }
                var donorFallback = candidates.Count == 0 && options.EnableEnterpriseDonorOverlay
                    ? EnterpriseDonorOverlayService.FindEligibleDonor(donorLanguageInventory, item.Info)
                    : null;
                if (candidates.Count == 0 && donorFallback is null)
                    throw new FileNotFoundException($"Нет проверенного Client Language Pack ru-RU или строго совместимого Enterprise-донорского индекса для {item.Info.Index}.");
                Status?.Invoke($"Обрабатываю существующий WIM: индекс {item.Info.Index} ({i + 1}/{imagePlan.Count})…");
                await _images.ServiceAsync(staged, item.Info, candidates, options.FodDirectory, updatePlan, work,
                    message => Log?.Invoke(message), ct,
                    mount => _winre.LocalizeAsync(mount, item.Info.NormalizedArchitecture, options.FodDirectory,
                        updatePlan, ct, message => Log?.Invoke(message)),
                    options.DriverDirectory, options.UnattendFile, options.AllowPartialLocalization,
                    enterpriseDonor: donorFallback,
                    resourceManifestDirectory: Path.ChangeExtension(outputWim, ".resource-manifests"));
            }
        }
        finally
        {
            if (activePatchDonorIso is not null)
                await SafeDismountAsync(activePatchDonorIso);
        }

        var stagedInfos = await _images.GetImageInfoAsync(staged, ct);
        if (stagedInfos.Count != sourceInfos.Count)
            throw new InvalidDataException("После обслуживания изменилось число WIM-индексов; публикация результата отменена.");
        var pending = outputWim + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            File.Copy(staged, pending, false);
            var pendingInfos = await _images.GetImageInfoAsync(pending, ct);
            if (pendingInfos.Count != sourceInfos.Count)
                throw new InvalidDataException("Повторная проверка выходного WIM не прошла; итоговый файл не опубликован.");
            File.Move(pending, outputWim, false);
        }
        finally { try { if (File.Exists(pending)) File.Delete(pending); } catch { } }

        var report = new
        {
            application = AppInfo.Name,
            version = AppInfo.Version,
            created_at = DateTimeOffset.Now,
            mode = "patch-existing-wim",
            source_wim = sourceWim,
            output_wim = outputWim,
            indexes_processed = stagedInfos,
            image_language_checks = _images.Audit,
            update_plan = updatePlan?.Packages.Select(x => new { x.File, x.Kind, x.Sha256 }),
            limitations = new[] { "The WIM-only mode does not modify boot.wim or Windows Setup resources." }
        };
        var auditPath = outputWim + ".localization-audit.json";
        if (File.Exists(auditPath))
            throw new IOException("JSON-аудит для выходного WIM уже существует; перезапись запрещена.");
        var auditTemporary = auditPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(auditTemporary,
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), ct);
            File.Move(auditTemporary, auditPath, false);
        }
        finally { try { if (File.Exists(auditTemporary)) File.Delete(auditTemporary); } catch { } }
        if (!options.KeepWorkFiles)
        {
            try { Directory.Delete(work, true); }
            catch (Exception ex) { Log?.Invoke("Не удалось удалить рабочую папку: " + ex.Message); }
        }
        Log?.Invoke("Обработанный WIM прошёл повторную проверку: " + outputWim);
        return outputWim;
    }

    private async Task ImportDonorPackagesAsync(
        string donorRoot, IReadOnlyList<(string File, ImageInfo Info)> targets, string packageRoot, string work, CancellationToken ct)
    {
        var donorSources = Path.Combine(donorRoot, "sources");
        var donorImages = Directory.Exists(donorSources)
            ? AdkBootstrapper.EnumerateFilesSafely(donorSources, "install*.wim")
                .Concat(AdkBootstrapper.EnumerateFilesSafely(donorSources, "install*.esd")).ToArray()
            : Array.Empty<string>();
        var donorInfo = new List<ImageInfo>();
        foreach (var file in donorImages)
        {
            try { donorInfo.AddRange(await _images.GetImageInfoAsync(file, ct)); }
            catch (Exception ex) { Log?.Invoke($"Пропускаю метаданные {Path.GetFileName(file)}: {ex.Message}"); }
        }

        var compatible = targets.Any(t => donorInfo.Any(d =>
            d.BuildFamily == t.Info.BuildFamily && d.NormalizedArchitecture == t.Info.NormalizedArchitecture));
        if (!compatible)
        {
            Log?.Invoke("В донорском ISO не найден install.wim/install.esd с совпадающими build family и архитектурой. Проверяю отдельные языковые CAB-пакеты независимо от индексов WIM.");
        }

        var donorCabFiles = AdkBootstrapper.EnumerateFilesSafely(donorRoot, "*.cab").ToArray();
        if (compatible)
        {
            var mediaSources = Path.Combine(work, "media", "sources");
            var donorRu = Path.Combine(donorSources, "ru-ru");
            var targetRu = Path.Combine(mediaSources, "ru-ru");
            if (Directory.Exists(donorRu) && (!Directory.Exists(targetRu) || !Directory.EnumerateFileSystemEntries(targetRu).Any()))
            {
                Directory.CreateDirectory(targetRu);
                foreach (var item in AdkBootstrapper.EnumerateFilesSafely(donorRu, "*"))
                {
                    var relative = Path.GetRelativePath(donorRu, item);
                    var copyTo = Path.Combine(targetRu, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(copyTo)!);
                    File.Copy(item, copyTo, true);
                }
                Log?.Invoke("Совместимые localized Setup resources скопированы в sources\\ru-ru.");
            }

            var setupDestination = Path.Combine(work, "donor_setup_packages");
            Directory.CreateDirectory(setupDestination);
            foreach (var file in donorCabFiles)
            {
                var lowName = Path.GetFileName(file).ToLowerInvariant();
                var lowPath = file.ToLowerInvariant();
                if ((lowName == "lp.cab" || lowName.Contains("winpe") || lowName.Contains("setup")) &&
                    lowPath.Contains("ru-ru", StringComparison.Ordinal))
                {
                    var setupCopy = Path.Combine(setupDestination, Path.GetFileName(file));
                    if (!File.Exists(setupCopy)) File.Copy(file, setupCopy);
                }
            }
            _donorSetupPackages.AddRange(Directory.EnumerateFiles(setupDestination, "*.cab")
                .Distinct(StringComparer.OrdinalIgnoreCase));
        }

        var donorLanguagePacks = await DonorLanguagePackScanner.FindCompatiblePackagesAsync(
            donorRoot, targets.Select(target => target.Info), _runner, ct,
            message => Log?.Invoke(message));
        Directory.CreateDirectory(packageRoot);
        foreach (var match in donorLanguagePacks)
        {
            ct.ThrowIfCancellationRequested();
            var productFamily = PackageCompatibilityService.ProductFamily(match.Target);
            var targetFolder = Path.Combine(packageRoot, "donor_iso",
                $"{match.Target.BuildFamily}_{match.Target.NormalizedArchitecture}_{productFamily}");
            Directory.CreateDirectory(targetFolder);
            var prefix = match.Identity.ProductFamily == "Server"
                ? "Microsoft-Windows-Server-LanguagePack-Package"
                : "Microsoft-Windows-Client-LanguagePack-Package";
            var fileName = $"{prefix}_ru-ru_{match.Identity.Architecture}_{match.Identity.BuildFamily}.cab";
            var targetPath = Path.Combine(targetFolder, fileName);
            File.Copy(match.PackagePath, targetPath, true);
            Log?.Invoke($"Проверенный ru-RU Language Pack скопирован в кэш: {targetPath}");
        }

        if (donorLanguagePacks.Count == 0)
        {
            Log?.Invoke("В донорском ISO не найден отдельный подписанный CAB-пакет ru-RU Client/Server Language Pack, совместимый с целевыми build family и архитектурой.");
            Log?.Invoke("Если русский язык уже встроен как базовый язык install.wim/install.esd, поддерживаемого DISM-экспорта этого встроенного языка в самостоятельный Language Pack CAB нет. Используйте ISO с отдельным Language Pack (Languages and Optional Features) либо автоматический источник UUP.");
        }
        else
        {
            Log?.Invoke($"Из ISO-донора импортировано совместимых подписанных ru-RU Language Pack CAB: {donorLanguagePacks.Count}.");
        }
    }

    private async Task<string> MountIsoAsync(string iso, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(iso);
        var escaped = fullPath.Replace("'", "''");
        var script = "$image = Mount-DiskImage -StorageType ISO -ImagePath '" + escaped +
                     "' -PassThru -ErrorAction Stop; try { " +
                     "$volume = $image | Get-Volume -ErrorAction Stop | Where-Object DriveLetter | Select-Object -First 1; " +
                     "if (-not $volume) { throw 'ISO volume has no drive letter' }; " +
                     "Write-Output ($volume.DriveLetter + ':') " +
                     "} catch { Dismount-DiskImage -ImagePath '" + escaped +
                     "' -ErrorAction SilentlyContinue; throw }";
        var result = await _runner.RunAsync("powershell.exe",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            cancellationToken: ct, timeout: TimeSpan.FromMinutes(3));
        var drive = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).LastOrDefault(x => x.Length >= 2 && char.IsLetter(x[0]) && x[1] == ':');
        if (drive is null)
        {
            await SafeDismountAsync(fullPath);
            throw new IOException("Не удалось определить букву смонтированного ISO; подключение отменено.");
        }
        return drive + "\\";
    }

    private async Task DismountIsoAsync(string iso)
    {
        var command = "Dismount-DiskImage -ImagePath '" + iso.Replace("'", "''") + "' -ErrorAction SilentlyContinue";
        await _runner.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", command],
            cancellationToken: CancellationToken.None, throwOnError: false, timeout: TimeSpan.FromMinutes(2));
    }

    private async Task SafeDismountAsync(string iso)
    {
        try { await DismountIsoAsync(iso); }
        catch (Exception ex) { Log?.Invoke("Ошибка отключения ISO: " + ex.Message); }
    }

    private async Task<Dictionary<string, int>> VerifyOutputIsoAsync(string output, CancellationToken ct)
    {
        var root = await MountIsoAsync(output, ct);
        try
        {
            var sources = Path.Combine(root, "sources");
            if (!File.Exists(Path.Combine(sources, "boot.wim")))
                throw new InvalidDataException("В выходном ISO отсутствует boot.wim.");
            var indexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(sources, "install*.wim"))
                indexes[Path.GetFileName(file)] = (await _images.GetImageInfoAsync(file, ct)).Count;
            var stems = Directory.EnumerateFiles(sources, "install*.swm")
                .Select(p => Regex.Match(Path.GetFileName(p), "^(install.*?)\\.swm$", RegexOptions.IgnoreCase))
                .Where(m => m.Success).Select(m => m.Groups[1].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var stem in stems)
            {
                var first = Path.Combine(sources, stem + ".swm");
                var pattern = Path.Combine(sources, stem + "*.swm");
                indexes[stem + ".swm"] = (await _images.GetImageInfoAsync(first, ct, pattern)).Count;
                _ = WimSplitService.Sequence(sources, stem);
            }
            if (indexes.Count == 0) throw new InvalidDataException("В выходном ISO отсутствуют install.wim/install*.swm.");
            _ = await _images.GetImageInfoAsync(Path.Combine(sources, "boot.wim"), ct);
            return indexes;
        }
        finally { await DismountIsoAsync(output); }
    }

    private async Task<string?> DiscoverAndDownloadRussianFodAsync(
        ImageInfo image, string packageRoot, CancellationToken ct)
    {
        var request = PackageCompatibilityService.CreateRequest(image, LanguageResourceType.FeatureOnDemand);
        using var registry = LanguageSourceFactory.CreateDefault();
        registry.Diagnostic += message => Log?.Invoke(message);
        var candidates = await registry.DiscoverAsync(request, ct);
        if (candidates.Count == 0)
        {
            Log?.Invoke($"Legacy-каталоги не вернули русские FOD CAB для {image.BuildFamily}/{image.NormalizedArchitecture}.");
            return null;
        }

        var target = Path.Combine(packageRoot, $"fod_ru_ru_{image.BuildFamily}_{image.NormalizedArchitecture}");
        var downloaded = await new RussianFodPackageDownloader().DownloadAsync(
            candidates, request, target, new PackageSignatureVerifier(_runner),
            new ManagedRepositoryService(), _runner, ct, message => Log?.Invoke(message));
        Log?.Invoke($"Русские FOD пакеты, прошедшие проверку Microsoft/CBS: {downloaded.Count}.");
        return downloaded.Count == 0 ? null : target;
    }

    private async Task<IReadOnlyList<string>> DiscoverAndDownloadLegacyLanguagePackAsync(
        ImageInfo image, string packageRoot, CancellationToken ct)
    {
        var productFamily = PackageCompatibilityService.ProductFamily(image);
        var resourceType = PackageCompatibilityService.IsServer(productFamily)
            ? LanguageResourceType.ServerLanguagePack : LanguageResourceType.ClientLanguagePack;
        var request = PackageCompatibilityService.CreateRequest(image, resourceType);
        using var registry = LanguageSourceFactory.CreateDefault();
        registry.Diagnostic += message => Log?.Invoke(message);
        var discovered = await registry.DiscoverAsync(request, ct);
        Log?.Invoke($"Legacy providers: найдено кандидатов Microsoft-hosted metadata — {discovered.Count}.");
        if (discovered.Count == 0) return [];

        var signatureVerifier = new PackageSignatureVerifier(_runner);
        var repositoryManifest = new ManagedRepositoryService();
        var downloader = new LegacyPackageDownloader();
        foreach (var candidate in discovered.OrderBy(x => x.TrustLevel))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var downloaded = await downloader.DownloadVerifiedAsync(candidate, request, packageRoot,
                    signatureVerifier, repositoryManifest, _runner, ct, message => Log?.Invoke(message));
                if (downloaded.LocalPath is not null &&
                    WindowsImageService.IsLanguagePackForImage(downloaded.LocalPath, image))
                {
                    Log?.Invoke($"Legacy-провайдер подтвердил пакет ru-RU: {downloaded.FileName}");
                    return [downloaded.LocalPath];
                }
                Log?.Invoke($"Пакет {downloaded.FileName} не прошёл проверку CBS identity для целевого индекса.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log?.Invoke($"Legacy-кандидат {candidate.FileName} отклонён: {ex.Message}");
            }
        }
        return [];
    }

    private async Task ProcessImageIndexAsync(
        (string File, ImageInfo Info) item,
        List<string> packages,
        string packageRoot,
        RunOptions options,
        string work,
        UpdatePlan? updatePlan,
        IReadOnlyDictionary<(int BuildFamily, string Architecture), string?> fodByTarget,
        IReadOnlyList<string> lxpRoots,
        IReadOnlyList<DonorLanguageImageMatch> donorLanguageInventory,
        string output,
        CancellationToken ct)
    {
        var candidates = await FindVerifiedMatchingPackagesAsync(packages, item.Info, options.PackageDirectory, ct);
        if (candidates.Count == 0 &&
            !PackageCompatibilityService.IsServer(PackageCompatibilityService.ProductFamily(item.Info)))
        {
            Status?.Invoke($"Ищу Client Language Pack ru-RU через UUP Dump для {item.Info.BuildFamily}/{item.Info.NormalizedArchitecture}…");
            try
            {
                var downloaded = await _uup.DownloadRussianLanguagePackAsync(item.Info, packageRoot, _runner,
                    message => Log?.Invoke(message), ct);
                packages.AddRange(downloaded);
                candidates = await FindVerifiedMatchingPackagesAsync(packages, item.Info, options.PackageDirectory, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log?.Invoke($"UUP Dump не дал пригодный пакет; проверяю legacy-каталоги: {ex.Message}");
            }
        }

        if (candidates.Count == 0)
        {
            Status?.Invoke($"Ищу ru-RU Language Pack в автоматических каталогах языковых пакетов для {item.Info.BuildFamily}/{item.Info.NormalizedArchitecture}…");
            try
            {
                var downloaded = await DiscoverAndDownloadLegacyLanguagePackAsync(item.Info, packageRoot, ct);
                packages.AddRange(downloaded);
                candidates = await FindVerifiedMatchingPackagesAsync(packages, item.Info, options.PackageDirectory, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log?.Invoke("Автоматический поиск CAB не завершился успешно: " + ex.Message);
            }
        }

        var donorFallback = candidates.Count == 0 && options.EnableEnterpriseDonorOverlay
            ? EnterpriseDonorOverlayService.FindEligibleDonor(donorLanguageInventory, item.Info)
            : null;
        if (candidates.Count == 0 && donorFallback is null)
            throw new FileNotFoundException(
                $"Нет проверенного совместимого ru-RU Language Pack для индекса {item.Info.Index} ({PackageCompatibilityService.ProductFamily(item.Info)}, {item.Info.BuildFamily}/{item.Info.NormalizedArchitecture}); строго совместимый Enterprise-донор режима B также не найден.");

        var fodForImage = fodByTarget.GetValueOrDefault((item.Info.BuildFamily, item.Info.NormalizedArchitecture));
        Status?.Invoke($"Локализую {Path.GetFileName(item.File)}, индекс {item.Info.Index}…");
        await _images.ServiceAsync(item.File, item.Info, candidates, fodForImage,
            updatePlan, work, message => Log?.Invoke(message), ct,
            mount => _winre.LocalizeAsync(mount, item.Info.NormalizedArchitecture, fodForImage,
                updatePlan, ct, message => Log?.Invoke(message)),
            options.DriverDirectory, options.UnattendFile, options.AllowPartialLocalization,
            lxpRoots, donorFallback,
            Path.ChangeExtension(output, ".resource-manifests"));
    }

    private async Task<List<string>> FindVerifiedMatchingPackagesAsync(
        IEnumerable<string> all, ImageInfo image, string repositoryRoot, CancellationToken ct)
    {
        var verified = new List<string>();
        var request = PackageCompatibilityService.CreateRequest(image,
            PackageCompatibilityService.IsServer(PackageCompatibilityService.ProductFamily(image))
                ? LanguageResourceType.ServerLanguagePack : LanguageResourceType.ClientLanguagePack);
        var signatures = new PackageSignatureVerifier(_runner);
        var identities = new DismPackageIdentityInspector(_runner);
        var manifest = new ManagedRepositoryService();

        foreach (var candidate in FindMatchingPackages(all, image))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string normalized;
                PackageSignatureResult signature;
                if (Path.GetFileName(candidate).Equals("update.mum", StringComparison.OrdinalIgnoreCase))
                {
                    if (!await UupDumpClient.VerifyManagedCacheFileAsync(candidate, ct))
                        throw new InvalidDataException("update.mum отсутствует в проверенном кэше.");
                    _ = await identities.InspectLanguagePackAsync(candidate, request, ct);
                    var packageDirectory = Path.GetDirectoryName(candidate)
                        ?? throw new InvalidDataException("update.mum has no package directory.");
                    var catalogFiles = AdkBootstrapper.EnumerateFilesSafely(packageDirectory, "*.cat").ToArray();
                    signature = new PackageSignatureResult(false, "missing",
                        Error: "Для извлечённого update.mum не найден подписанный CAT.");
                    foreach (var catalog in catalogFiles)
                    {
                        var result = await signatures.VerifyMicrosoftAsync(catalog, ct);
                        if (!result.IsValid) continue;
                        signature = result;
                        break;
                    }
                    if (!signature.IsValid)
                        throw new InvalidDataException(signature.Error ?? "Не удалось подтвердить подпись Microsoft CAT для update.mum.");
                    normalized = candidate;
                }
                else
                {
                    signature = await signatures.VerifyMicrosoftAsync(candidate, ct);
                    if (!signature.IsValid)
                        throw new InvalidDataException("CAB не прошёл Microsoft Authenticode: " + signature.Error);
                    normalized = await identities.NormalizeFileNameAsync(candidate, request, ct);
                }

                if (!WindowsImageService.IsLanguagePackForImage(normalized, image))
                    throw new InvalidDataException("Package Identity не совпадает с целевым продуктом, ru-RU и архитектурой.");
                var normalizedName = Path.GetFileName(normalized.Equals(candidate, StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(normalized)! : normalized);
                var record = new LanguageResourceCandidate(
                    $"local:{Path.GetFullPath(normalized)}", "local-repository", normalizedName,
                    request.ResourceType ?? LanguageResourceType.ClientLanguagePack, "ru-RU",
                    request.Architecture, request.BuildFamily, request.ProductFamily, normalizedName,
                    LocalPath: normalized, TrustLevel: ResourceTrustLevel.MicrosoftSigned);
                await manifest.RegisterAsync(repositoryRoot, normalized, record, signature, ct);
                verified.Add(normalized);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                Log?.Invoke($"Пакет {Path.GetFileName(candidate)} не прошёл проверку подписи/CBS identity: {ex.Message}");
            }
        }
        return verified.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static List<string> FindPackages(string root) =>
        Directory.Exists(root)
            ? AdkBootstrapper.EnumerateFilesSafely(root, "*")
                .Where(p => p.EndsWith(".cab", StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith(".mum", StringComparison.OrdinalIgnoreCase)).ToList()
            : [];

    private static List<string> FindMatchingPackages(IEnumerable<string> all, ImageInfo image) =>
        all.Where(p => WindowsImageService.IsLanguagePackForImage(p, image) ||
                       Path.GetFileName(p).Equals("lp.cab", StringComparison.OrdinalIgnoreCase) ||
                       Path.GetFileName(p).Contains("languagepack", StringComparison.OrdinalIgnoreCase) ||
                       Path.GetFileName(p).Contains("language-pack", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static void ValidateMedia(string media)
    {
        var sources = Path.Combine(media, "sources");
        var hasWim = Directory.EnumerateFiles(sources, "install*.wim").Any();
        var hasSwm = File.Exists(Path.Combine(sources, "install.swm"));
        if (!File.Exists(Path.Combine(sources, "boot.wim")) || (!hasWim && !hasSwm) ||
            !File.Exists(Path.Combine(media, "setup.exe")))
            throw new InvalidDataException("Структура установочного ISO не прошла проверку.");
    }

    private static string? FindOscdimg()
    {
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        }.Where(Directory.Exists))
        {
            var adk = Path.Combine(root, "Windows Kits", "10", "Assessment and Deployment Kit", "Deployment Tools");
            if (!Directory.Exists(adk)) continue;
            var path = Directory.EnumerateFiles(adk, "oscdimg.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (path is not null) return path;
        }
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p => Path.Combine(p, "oscdimg.exe")).FirstOrDefault(File.Exists);
    }

    private static void EnsureWindowsAdmin()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Обработка ISO доступна только в Windows 10/11.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Перезапустите LocaLizard от имени администратора для операций DISM.");
    }

    private static void Validate(RunOptions o)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("LocaLizard предназначен для Windows.");
        if (!File.Exists(o.SourceIso) || !o.SourceIso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Укажите существующий входной ISO.", o.SourceIso);
        if (!o.OutputIso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Выходной файл должен иметь расширение ISO.");
        var source = Path.GetFullPath(o.SourceIso);
        var output = Path.GetFullPath(o.OutputIso);
        if (source.Equals(output, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Входной и выходной ISO должны отличаться.");
        if (File.Exists(output)) throw new IOException("Выходной ISO уже существует; перезапись запрещена.");
        if (!Directory.Exists(Path.GetDirectoryName(output))) throw new DirectoryNotFoundException("Папка выходного ISO не существует.");
        if (o.DonorIso is not null && !File.Exists(o.DonorIso)) throw new FileNotFoundException("Русский ISO-донор не найден.", o.DonorIso);
        if (o.FodDirectory is not null && !Directory.Exists(o.FodDirectory)) throw new DirectoryNotFoundException("FOD должен быть каталогом Language and Optional Features.");
        if (o.UpdatesDirectory is not null && !Directory.Exists(o.UpdatesDirectory)) throw new DirectoryNotFoundException("Каталог обновлений не найден.");
        if (o.DriverDirectory is not null && !Directory.Exists(o.DriverDirectory))
            throw new DirectoryNotFoundException("Каталог INF-драйверов не найден.");
        if (o.UnattendFile is not null && !File.Exists(o.UnattendFile))
            throw new FileNotFoundException("Файл unattend.xml не найден.", o.UnattendFile);
    }

    private static long GetDirectorySize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total = checked(total + new FileInfo(file).Length); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }

    private static string? GetToolFileVersion(string path)
    {
        try { return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
