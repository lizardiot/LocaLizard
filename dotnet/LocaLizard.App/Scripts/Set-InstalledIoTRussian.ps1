#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter()]
    [string]$RestoreFrom
)

$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Запустите 64-разрядную Windows PowerShell.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Откройте Windows PowerShell от имени администратора.' }

$edition = (Get-WindowsEdition -Online).Edition
if ($edition -ne 'IoTEnterpriseS') { throw "Сценарий предназначен для Windows IoT Enterprise LTSC. Обнаружена редакция: $edition" }

function Get-LanguageSnapshot {
    $userLanguages = @(
        Get-WinUserLanguageList | ForEach-Object {
            [ordered]@{
                LanguageTag = [string]$_.LanguageTag
                InputMethodTips = @($_.InputMethodTips | ForEach-Object { [string]$_ })
            }
        }
    )
    $override = Get-WinUILanguageOverride
    $preferred = $null
    if (Get-Command Get-SystemPreferredUILanguage -ErrorAction SilentlyContinue) {
        try { $preferred = [string](Get-SystemPreferredUILanguage) } catch { }
    }
    $overrideName = $null
    if ($override) { $overrideName = [string]$override.Name }
    [ordered]@{
        schemaVersion = 1
        capturedAtUtc = [DateTime]::UtcNow.ToString('o')
        UserLanguages = $userLanguages
        WinUILanguageOverride = $overrideName
        Culture = [string](Get-Culture).Name
        SystemLocale = [string](Get-WinSystemLocale).Name
        SystemPreferredUILanguage = $preferred
    }
}

function Restore-LanguageSnapshot([object]$Snapshot) {
    $restored = New-WinUserLanguageList 'en-US'
    $restored.Clear()
    foreach ($item in @($Snapshot.UserLanguages)) {
        if ([string]::IsNullOrWhiteSpace([string]$item.LanguageTag)) { continue }
        $entry = New-WinUserLanguageList ([string]$item.LanguageTag)
        if ($entry.Count -gt 0) {
            $entry[0].InputMethodTips.Clear()
            foreach ($tip in @($item.InputMethodTips)) {
                if (![string]::IsNullOrWhiteSpace([string]$tip)) { $entry[0].InputMethodTips.Add([string]$tip) }
            }
            $restored.Add($entry[0])
        }
    }
    if ($restored.Count -gt 0) { Set-WinUserLanguageList -LanguageList $restored -Force }
    if ($Snapshot.WinUILanguageOverride) {
        Set-WinUILanguageOverride -Language ([string]$Snapshot.WinUILanguageOverride)
    } else {
        Set-WinUILanguageOverride -Language $null
    }
    if ($Snapshot.Culture) { Set-Culture -CultureInfo ([string]$Snapshot.Culture) }
    if ($Snapshot.SystemLocale) { Set-WinSystemLocale -SystemLocale ([string]$Snapshot.SystemLocale) }
    if ($Snapshot.SystemPreferredUILanguage -and
        (Get-Command Set-SystemPreferredUILanguage -ErrorAction SilentlyContinue)) {
        Set-SystemPreferredUILanguage -Language ([string]$Snapshot.SystemPreferredUILanguage)
    }
}

if (![string]::IsNullOrWhiteSpace($RestoreFrom)) {
    if (!(Test-Path -LiteralPath $RestoreFrom -PathType Leaf)) { throw "Снимок языковых настроек не найден: $RestoreFrom" }
    $snapshot = Get-Content -LiteralPath $RestoreFrom -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($snapshot.schemaVersion -ne 1) { throw 'Неизвестная версия снимка языковых настроек.' }
    Restore-LanguageSnapshot $snapshot
    Write-Host "Восстановлены сохранённые настройки языка. Для применения системной локали может потребоваться перезагрузка: $RestoreFrom" -ForegroundColor Green
    return
}

function Test-RussianUiInstalled {
    $languages = @((Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop).MUILanguages)
    return $languages -contains 'ru-RU'
}

if (!(Test-RussianUiInstalled)) {
    try {
        if (!(Get-Command Install-Language -ErrorAction SilentlyContinue)) { throw 'Команда Install-Language недоступна в этой версии Windows.' }
        Write-Host 'Загрузка русского языкового пакета через Windows Update...'
        Install-Language -Language ru-RU -ErrorAction Stop
    } catch { Write-Warning $_.Exception.Message }
    if (!(Test-RussianUiInstalled)) {
        Write-Warning 'Русский интерфейс не обнаружен. Откроются языковые параметры Windows.'
        Write-Warning 'Выберите Add a language → Русский → Language pack → Install; после установки перезагрузите компьютер и повторите запуск.'
        Start-Process 'ms-settings:regionlanguage'
        exit 1
    }
}

$before = Get-LanguageSnapshot
$backupDirectory = Join-Path $env:LOCALAPPDATA 'LocaLizard\LanguageBackups'
New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
$backupPath = Join-Path $backupDirectory ('language-settings-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8) + '.json')
$before | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $backupPath -Encoding UTF8

Write-Host 'Будут изменены: список языков текущего пользователя, язык интерфейса, региональная культура и системная локаль.'
Write-Host "Снимок исходных настроек: $backupPath"
Write-Host 'Существующие русские раскладки и InputMethodTips будут сохранены; остальные языки останутся в списке.'
$answer = Read-Host 'Продолжить? Введите ДА'
if ($answer -cne 'ДА') { Write-Host 'Изменения не применены.'; return }

try {
    $current = Get-WinUserLanguageList
    $existingRu = $current | Where-Object { $_.LanguageTag -eq 'ru-RU' } | Select-Object -First 1
    $expectedRuInputMethods = if ($existingRu) { @($existingRu.InputMethodTips | ForEach-Object { [string]$_ }) } else { @() }
    $updated = New-WinUserLanguageList 'ru-RU'
    if ($existingRu) {
        $updated[0].InputMethodTips.Clear()
        foreach ($tip in $existingRu.InputMethodTips) { $updated[0].InputMethodTips.Add([string]$tip) }
    }
    foreach ($entry in $current) {
        if ($entry.LanguageTag -notin @('ru-RU','en-US')) { $updated.Add($entry) }
    }
    if ($updated.LanguageTag -notcontains 'en-US') { $updated.Add('en-US') }

    Set-WinUserLanguageList -LanguageList $updated -Force
    Set-WinUILanguageOverride -Language 'ru-RU'
    Set-Culture -CultureInfo 'ru-RU'
    Set-WinSystemLocale -SystemLocale 'ru-RU'
    $preferredUiSettingChanged = $false
    if ((Get-Command Set-SystemPreferredUILanguage -ErrorAction SilentlyContinue) -and
        (Get-Command Get-SystemPreferredUILanguage -ErrorAction SilentlyContinue)) {
        Set-SystemPreferredUILanguage -Language 'ru-RU'
        $preferredUiSettingChanged = $true
    }

    $actualLanguages = @(Get-WinUserLanguageList | ForEach-Object { $_.LanguageTag })
    $actualOverride = Get-WinUILanguageOverride
    $actualCulture = (Get-Culture).Name
    $actualSystemLocale = (Get-WinSystemLocale).Name
    $actualRu = Get-WinUserLanguageList | Where-Object { $_.LanguageTag -eq 'ru-RU' } | Select-Object -First 1
    $actualRuInputMethods = if ($actualRu) { @($actualRu.InputMethodTips | ForEach-Object { [string]$_ }) } else { @() }
    $inputMethodsMatch = $expectedRuInputMethods.Count -eq 0 -or
        (($expectedRuInputMethods -join '|') -eq ($actualRuInputMethods -join '|'))
    $actualPreferred = $null
    if (Get-Command Get-SystemPreferredUILanguage -ErrorAction SilentlyContinue) {
        try { $actualPreferred = [string](Get-SystemPreferredUILanguage) } catch { }
    }
    $preferredMatches = !$preferredUiSettingChanged -or $actualPreferred -eq 'ru-RU'
    if ($actualLanguages -notcontains 'ru-RU' -or
        !$actualOverride -or $actualOverride.Name -ne 'ru-RU' -or
        $actualCulture -ne 'ru-RU' -or $actualSystemLocale -ne 'ru-RU' -or
        !$inputMethodsMatch -or !$preferredMatches) {
        throw "Проверка настроек не пройдена: languages=$($actualLanguages -join ','); override=$($actualOverride.Name); culture=$actualCulture; systemLocale=$actualSystemLocale; inputMethodsMatch=$inputMethodsMatch; preferredUi=$actualPreferred"
    }
}
catch {
    $operationError = $_
    try {
        Restore-LanguageSnapshot $before
        Write-Warning 'Произошла ошибка. Исходные языковые настройки восстановлены.'
    } catch {
        Write-Warning "Автоматический откат не завершился: $($_.Exception.Message). Снимок сохранён: $backupPath"
    }
    throw $operationError
}

Write-Host 'Русский интерфейс, региональная культура и системная локаль подтверждены повторным чтением параметров.' -ForegroundColor Green
Write-Host "Снимок для ручного восстановления: $backupPath"
Write-Host "Для восстановления запустите этот сценарий с параметром -RestoreFrom '$backupPath'."
Write-Host 'Сохраните работу и перезагрузите Windows. Системная локаль и часть языковых изменений вступают в силу после перезапуска.'
