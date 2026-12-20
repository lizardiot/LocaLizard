#requires -Version 5.1
#requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Запустите 64-разрядную Windows PowerShell.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Откройте Windows PowerShell от имени администратора.' }
$edition = (Get-WindowsEdition -Online).Edition
if ($edition -ne 'IoTEnterpriseS') { throw "Сценарий предназначен для Windows IoT Enterprise LTSC. Обнаружена редакция: $edition" }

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
$current = Get-WinUserLanguageList
$updated = New-WinUserLanguageList 'ru-RU'
foreach ($entry in $current) { if ($entry.LanguageTag -ne 'ru-RU') { $updated.Add($entry) } }
if ($updated.LanguageTag -notcontains 'en-US') { $updated.Add('en-US') }
Set-WinUserLanguageList -LanguageList $updated -Force
Set-WinUILanguageOverride -Language 'ru-RU'
Set-Culture -CultureInfo 'ru-RU'
Set-WinSystemLocale -SystemLocale 'ru-RU'
if (Get-Command Set-SystemPreferredUILanguage -ErrorAction SilentlyContinue) { Set-SystemPreferredUILanguage -Language 'ru-RU' }
$override = Get-WinUILanguageOverride
if (!$override -or $override.Name -ne 'ru-RU') { throw 'Не удалось подтвердить выбор русского интерфейса.' }
Write-Host 'Русский интерфейс выбран для текущего пользователя; региональные форматы и системная локаль установлены в ru-RU.' -ForegroundColor Green
Write-Host 'Сохраните работу и перезагрузите Windows. Доступность полного интерфейса зависит от версии ОС и политики Windows Update.'
