#requires -Version 5.1
#requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
# Values are filled in by the LocaLizard wizard.
$EnglishIso = __ENGLISH_ISO__
$RussianIso = __RUSSIAN_ISO__
$LanguagePackCab = __LANGUAGE_PACK_CAB__
$OutputIso = __OUTPUT_ISO__

$attachedImages = New-Object System.Collections.Generic.List[string]
$work = $null
$mount = $null
$mountedWim = $false
$completed = $false

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Откройте PowerShell от имени администратора.' }
    if (![Environment]::Is64BitProcess) { throw 'Требуется 64-разрядная Windows PowerShell.' }
}
function Get-IsoRoot([string]$Path) {
    $image = Get-DiskImage -ImagePath $Path -ErrorAction Stop
    if (!$image.Attached) { $image = Mount-DiskImage -ImagePath $Path -PassThru -ErrorAction Stop; $attachedImages.Add($Path) }
    $volume = $image | Get-Volume | Where-Object DriveLetter | Select-Object -First 1
    if (!$volume) { throw "Не удалось получить букву диска для ISO: $Path" }
    return "$($volume.DriveLetter):\"
}
function Get-InstallImage([string]$Root) {
    foreach ($name in @('install.wim','install.esd')) {
        $path = Join-Path $Root "sources\$name"
        if (Test-Path -LiteralPath $path -PathType Leaf) { return $path }
    }
    throw "В ISO не найден sources\install.wim или sources\install.esd: $Root"
}
function Find-Edition([string]$Root, [string]$Edition, [string]$Locale, [bool]$Optional = $false) {
    $imagePath = Get-InstallImage $Root
    foreach ($entry in (Get-WindowsImage -ImagePath $imagePath)) {
        $image = Get-WindowsImage -ImagePath $imagePath -Index $entry.ImageIndex
        if ($image.EditionId -eq $Edition -and $image.DefaultLanguage -ieq $Locale -and [int]$image.Architecture -eq 9) {
            return [PSCustomObject]@{ ImagePath=$imagePath; ImageIndex=[int]$entry.ImageIndex; Version=[string]$image.Version; Edition=[string]$image.EditionId; Language=[string]$image.DefaultLanguage }
        }
    }
    if ($Optional) { return $null }
    throw "Не найдена редакция $Edition x64 ($Locale) в $Root"
}
function Invoke-ImageDism([string[]]$Arguments) {
    & dism.exe "/Image:$mount" @Arguments
    if ($LASTEXITCODE -notin 0,3010) { throw "Ошибка DISM (код $LASTEXITCODE): $($Arguments -join ' ')" }
}

try {
    Assert-Administrator
    Import-Module Dism -ErrorAction Stop
    foreach ($path in @($EnglishIso,$RussianIso)) {
        if ([string]::IsNullOrWhiteSpace($path) -or !(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Не найден ISO: $path" }
        if ([IO.Path]::GetExtension($path) -ine '.iso') { throw "Ожидается ISO: $path" }
    }
    if ([IO.Path]::GetFullPath($EnglishIso) -ieq [IO.Path]::GetFullPath($RussianIso)) { throw 'Выберите два разных ISO-образа.' }
    if ([IO.Path]::GetExtension($OutputIso) -ine '.iso') { throw 'Выходной файл должен иметь расширение .iso.' }
    $OutputIso = [IO.Path]::GetFullPath($OutputIso)
    $outputDirectory = Split-Path -Parent $OutputIso
    if (!(Test-Path -LiteralPath $outputDirectory -PathType Container)) { New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null }
    if (Test-Path -LiteralPath $OutputIso) { throw "Выходной ISO уже существует: $OutputIso" }
    $auditPath = $OutputIso + '.localization-audit.json'
    if (Test-Path -LiteralPath $auditPath) { throw "Отчёт для выходного ISO уже существует: $auditPath" }
    if ([IO.Path]::GetFullPath($EnglishIso) -ieq $OutputIso -or [IO.Path]::GetFullPath($RussianIso) -ieq $OutputIso) { throw 'Выходной файл не может совпадать с входным ISO.' }
    if ($LanguagePackCab -and !(Test-Path -LiteralPath $LanguagePackCab -PathType Leaf)) { throw "Не найден CAB: $LanguagePackCab" }
    if ($LanguagePackCab -and [IO.Path]::GetExtension($LanguagePackCab) -ine '.cab') { throw 'Дополнительный языковой пакет должен иметь расширение .cab.' }

    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($outputDirectory))
    if ($drive.DriveFormat -ne 'NTFS') { throw 'Для рабочей папки требуется диск NTFS.' }
    if ($drive.AvailableFreeSpace -lt 30GB) { throw 'Освободите не менее 30 ГБ на диске с выходным ISO.' }
    $programFilesX86 = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
    $osc = if (![string]::IsNullOrWhiteSpace($programFilesX86)) {
        Join-Path $programFilesX86 'Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe'
    } else { $null }
    if (!$osc -or !(Test-Path -LiteralPath $osc -PathType Leaf)) {
        $command = Get-Command oscdimg.exe -ErrorAction SilentlyContinue
        if ($command) { $osc = $command.Source }
    }
    if (!$osc -or !(Test-Path -LiteralPath $osc -PathType Leaf)) { throw 'Не найден oscdimg.exe. Установите Windows ADK с компонентом Deployment Tools.' }

    Write-Host '[1/5] Проверка исходных образов'
    $englishRoot = Get-IsoRoot $EnglishIso
    $russianRoot = Get-IsoRoot $RussianIso
    $source = Find-Edition $englishRoot 'IoTEnterpriseS' 'en-US'
    $donor = Find-Edition $russianRoot 'IoTEnterpriseS' 'ru-RU' $true
    $nativeIotDonor = $null -ne $donor
    if (!$nativeIotDonor) { $donor = Find-Edition $russianRoot 'EnterpriseS' 'ru-RU' }
    $sourceVersion = [version]$source.Version
    $donorVersion = [version]$donor.Version
    if ($sourceVersion.Major -ne $donorVersion.Major -or $sourceVersion.Minor -ne $donorVersion.Minor -or $sourceVersion.Build -ne $donorVersion.Build) {
        throw "Сборки не совпадают: IoT=$($source.Version), donor=$($donor.Version)"
    }

    $cab = $LanguagePackCab
    if (!$cab) {
        $candidate = Join-Path $russianRoot 'langpacks\ru-ru\lp.cab'
        if (Test-Path -LiteralPath $candidate) { $cab = $candidate }
        else {
            $candidate = Get-ChildItem -LiteralPath $russianRoot -Recurse -Filter '*Client-Language-Pack*ru-ru*.cab' -File -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($candidate) { $cab = $candidate.FullName }
        }
    }
    if ($cab) { $cab = (Resolve-Path -LiteralPath $cab).Path }
    else {
        Write-Warning "CAB не найден. Основой станет русский образ $($donor.Edition) $($donor.Version), индекс $($donor.ImageIndex), язык $($donor.Language)."
        $answer = Read-Host 'Это заменит выбранную английскую IoT-основу. Продолжить? Введите ДА'
        if ($answer -cne 'ДА') { throw 'Пользователь отказался от замены основы на русский донорский образ.' }
        $source = $donor
    }

    $work = Join-Path $outputDirectory ('LocaLizard-IoT-' + [guid]::NewGuid().ToString('N').Substring(0,10))
    $media = Join-Path $work 'media'
    $mount = Join-Path $work 'mount'
    $wim = Join-Path $media 'sources\install.wim'
    New-Item -ItemType Directory -Path $work,$media,$mount -Force | Out-Null

    Write-Host '[2/5] Подготовка установочного носителя'
    & robocopy.exe $russianRoot $media /E /R:1 /W:1 /NFL /NDL /NP /XF install.wim install.esd install.swm 'install*.swm' ei.cfg pid.txt /XD 'System Volume Information'
    if ($LASTEXITCODE -ge 8) { throw "Ошибка копирования установщика (Robocopy $LASTEXITCODE)." }
    Get-ChildItem -LiteralPath $media -File -Force -Recurse | ForEach-Object { $_.IsReadOnly = $false }

    Write-Host '[3/5] Экспорт выбранной редакции'
    Export-WindowsImage -SourceImagePath $source.ImagePath -SourceIndex $source.ImageIndex -DestinationImagePath $wim -CompressionType Max -CheckIntegrity | Out-Null
    Mount-WindowsImage -ImagePath $wim -Index 1 -Path $mount -CheckIntegrity | Out-Null
    $mountedWim = $true

    Write-Host '[4/5] Подготовка русской Windows IoT'
    if ($cab) {
        $package = Get-WindowsPackage -Path $mount -PackagePath $cab -ErrorAction Stop
        if ($package.PackageName -notmatch '^Microsoft-Windows-Client-LanguagePack-Package~[^~]+~amd64~ru-RU~') { throw 'CAB не является русским Client Language Pack ru-RU x64.' }
        Invoke-ImageDism @('/Add-Package',"/PackagePath:$cab")
        $installed = Get-WindowsPackage -Path $mount -PackageName $package.PackageName
        if ($installed.PackageState -notcontains 'Installed') { throw 'DISM не подтвердил установку русского языкового пакета.' }
    } elseif (!$nativeIotDonor) {
        $targets = @(Get-WindowsEdition -Path $mount -Target | ForEach-Object { $_.Edition })
        if ($targets -notcontains 'IoTEnterpriseS') { throw 'Этот образ не разрешает переход EnterpriseS → IoTEnterpriseS. Используйте совместимый IoT ISO или отдельный пакет языка.' }
        Invoke-ImageDism @('/Set-Edition:IoTEnterpriseS')
    }
    $edition = (Get-WindowsEdition -Path $mount).Edition
    if ($edition -ne 'IoTEnterpriseS') { throw "Итоговая редакция не подтверждена: $edition" }
    Invoke-ImageDism @('/Set-AllIntl:ru-RU')
    Invoke-ImageDism @('/Set-InputLocale:0419:00000419;0409:00000409')
    Invoke-ImageDism @('/Gen-LangINI',"/Distribution:$media")
    Invoke-ImageDism @('/Set-SetupUILang:ru-RU',"/Distribution:$media")
    Invoke-ImageDism @('/Get-Intl')
    Dismount-WindowsImage -Path $mount -Save -CheckIntegrity | Out-Null
    $mountedWim = $false
    $verified = Get-WindowsImage -ImagePath $wim -Index 1
    if ($verified.EditionId -ne 'IoTEnterpriseS' -or $verified.DefaultLanguage -ine 'ru-RU') {
        throw "Проверка WIM не подтвердила IoTEnterpriseS/ru-RU (edition=$($verified.EditionId), language=$($verified.DefaultLanguage))."
    }
    foreach ($required in @((Join-Path $media 'boot\etfsboot.com'),(Join-Path $media 'efi\microsoft\boot\efisys.bin'))) {
        if (!(Test-Path -LiteralPath $required -PathType Leaf)) { throw "В донорском ISO отсутствует загрузочный файл: $required" }
    }

    Write-Host '[5/5] Создание загрузочного ISO'
    $tempIso = Join-Path $work 'output.iso'
    $oscdimgArgs = @('-m','-o','-u2','-udfver102','-lLOCALLIZARDRU',
        "-bootdata:2#p0,e,b$(Join-Path $media 'boot\etfsboot.com')#pEF,e,b$(Join-Path $media 'efi\microsoft\boot\efisys.bin')",
        $media,$tempIso)
    & $osc @oscdimgArgs
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $tempIso -PathType Leaf)) { throw "oscdimg завершился с ошибкой (код $LASTEXITCODE)." }
    if ((Get-Item -LiteralPath $tempIso).Length -lt 100MB) { throw 'Полученный ISO имеет подозрительно малый размер.' }

    Write-Host 'Проверяю содержимое временного ISO перед публикацией…'
    $verifiedRoot = Get-IsoRoot $tempIso
    foreach ($required in @(
        (Join-Path $verifiedRoot 'setup.exe'),
        (Join-Path $verifiedRoot 'sources\boot.wim')
    )) {
        if (!(Test-Path -LiteralPath $required -PathType Leaf)) {
            throw "В итоговом ISO отсутствует обязательный файл: $required"
        }
    }
    $verifiedInstall = Get-InstallImage $verifiedRoot
    $verifiedIndexes = @(Get-WindowsImage -ImagePath $verifiedInstall)
    if ($attachedImages.Contains($tempIso)) {
        Dismount-DiskImage -ImagePath $tempIso -ErrorAction Stop | Out-Null
        [void]$attachedImages.Remove($tempIso)
    }
    $verifiedTarget = $null
    foreach ($entry in $verifiedIndexes) {
        $candidate = Get-WindowsImage -ImagePath $verifiedInstall -Index $entry.ImageIndex
        if ($candidate.EditionId -eq 'IoTEnterpriseS' -and
            $candidate.DefaultLanguage -ieq 'ru-RU' -and
            [int]$candidate.Architecture -eq 9) {
            $verifiedTarget = $candidate
            break
        }
    }
    if ($null -eq $verifiedTarget) {
        throw 'В итоговом ISO не подтверждён индекс Windows IoTEnterpriseS x64 с языком ru-RU.'
    }
    $outputHash = (Get-FileHash -LiteralPath $tempIso -Algorithm SHA256).Hash.ToLowerInvariant()
    $audit = [ordered]@{
        application = 'LocaLizard'
        target_iso = [IO.Path]::GetFileName($OutputIso)
        sha256 = $outputHash
        created_at_utc = [DateTime]::UtcNow.ToString('o')
        source_edition = $source.Edition
        source_index = $source.ImageIndex
        source_version = $source.Version
        donor_edition = $donor.Edition
        donor_index = $donor.ImageIndex
        donor_version = $donor.Version
        language_pack_cab = if ($cab) { [IO.Path]::GetFileName($cab) } else { $null }
        verified_install_image = [IO.Path]::GetFileName($verifiedInstall)
        verified_indexes = $verifiedIndexes.Count
        verified_target_edition = $verifiedTarget.EditionId
        verified_target_language = $verifiedTarget.DefaultLanguage
    }
    $auditTemp = $auditPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    $audit | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $auditTemp -Encoding UTF8
    try {
        [IO.File]::Move($tempIso,$OutputIso)
    } catch {
        Remove-Item -LiteralPath $auditTemp -Force -ErrorAction SilentlyContinue
        throw
    }
    try {
        [IO.File]::Move($auditTemp,$auditPath)
    } catch {
        throw "ISO уже опубликован и проверен: $OutputIso. Не удалось опубликовать JSON-отчёт $auditPath. Повторно запускать сборку не нужно; сохраните временный отчёт $auditTemp. $($_.Exception.Message)"
    }
    $completed = $true
    Write-Host "Создано: $OutputIso" -ForegroundColor Green
    Write-Host "SHA-256: $outputHash"
    Write-Host "JSON-аудит: $auditPath"
    Write-Host 'Проверьте установку и интерфейс в виртуальной машине до использования на рабочем компьютере.'
}
catch { Write-Error $_; throw }
finally {
    if ($mountedWim -and $mount -and (Test-Path -LiteralPath $mount)) {
        try { Dismount-WindowsImage -Path $mount -Discard -ErrorAction Stop | Out-Null } catch { Write-Warning "Не удалось отключить WIM: $($_.Exception.Message)" }
    }
    foreach ($image in $attachedImages) {
        try { Dismount-DiskImage -ImagePath $image -ErrorAction Stop | Out-Null } catch { Write-Warning "Не удалось отключить ISO: $image" }
    }
    if ($completed -and $work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
    elseif ($work -and (Test-Path -LiteralPath $work)) { Write-Warning "Рабочие файлы сохранены для диагностики: $work" }
}
