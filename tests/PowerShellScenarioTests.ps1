$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$scripts = @(
    (Join-Path $repositoryRoot 'dotnet/LocaLizard.App/Scripts/Build-RussianIoTIso.ps1'),
    (Join-Path $repositoryRoot 'dotnet/LocaLizard.App/Scripts/Set-InstalledIoTRussian.ps1')
)

function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw "FAILED: $Message" }
}

function Assert-Contains([string]$Text, [string]$Pattern, [string]$Message) {
    Assert-True ($Text -match $Pattern) $Message
}

foreach ($scriptPath in $scripts) {
    if (!(Test-Path -LiteralPath $scriptPath -PathType Leaf)) {
        throw "PowerShell scenario file not found: $scriptPath"
    }
    $tokens = $null
    $parseErrors = $null
    [System.Management.Automation.Language.Parser]::ParseFile(
        $scriptPath, [ref]$tokens, [ref]$parseErrors) | Out-Null
    if ($parseErrors.Count -gt 0) {
        $messages = ($parseErrors | ForEach-Object { "$($_.Extent.StartLineNumber): $($_.Message)" }) -join [Environment]::NewLine
        throw ("PowerShell syntax errors in " + $scriptPath + [Environment]::NewLine + $messages)
    }
    $source = Get-Content -LiteralPath $scriptPath -Raw
    if ($scriptPath -like '*Build-RussianIoTIso.ps1') {
        $tokensFound = [regex]::Matches($source, '__[A-Z0-9_]+__') |
            ForEach-Object { $_.Value } | Sort-Object -Unique
        $expectedTokens = @('__ENGLISH_ISO__', '__LANGUAGE_PACK_CAB__', '__OUTPUT_ISO__', '__RUSSIAN_ISO__') |
            Sort-Object -Unique
        Assert-True (($tokensFound -join '|') -ceq ($expectedTokens -join '|')) 'ISO wizard template contains only its four documented input tokens'
    }
    else {
        Assert-True ($source -notmatch '__[A-Z0-9_]+__') "No unresolved template tokens remain in $scriptPath"
    }
}

$isoScript = Get-Content -LiteralPath $scripts[0] -Raw
Assert-Contains $isoScript 'GetFolderPath\(\[Environment\+SpecialFolder\]::ProgramFilesX86\)' 'ISO wizard resolves Program Files (x86) using the .NET environment API'
Assert-Contains $isoScript 'Введите ДА' 'ISO wizard explicitly confirms replacement of the selected source image'
Assert-Contains $isoScript 'Get-IsoRoot \$tempIso' 'ISO wizard mounts the temporary result for read-back validation'
Assert-Contains $isoScript 'Get-FileHash[^\r\n]*SHA256' 'ISO wizard calculates the resulting ISO SHA-256'
Assert-Contains $isoScript 'verified_target_edition' 'ISO wizard records the verified edition in its audit manifest'
Assert-Contains $isoScript 'verified_target_language' 'ISO wizard records the verified language in its audit manifest'
Assert-Contains $isoScript 'Dismount-DiskImage -ImagePath \$tempIso' 'ISO wizard releases its staging mount before publishing the temporary ISO'

$languageScript = Get-Content -LiteralPath $scripts[1] -Raw
Assert-Contains $languageScript 'param\([\s\S]*\[string\]\$RestoreFrom' 'Installed language scenario exposes a restore-from option'
Assert-Contains $languageScript 'Get-LanguageSnapshot' 'Installed language scenario captures original language settings'
Assert-Contains $languageScript 'InputMethodTips' 'Installed language scenario preserves keyboard layouts'
Assert-Contains $languageScript 'Restore-LanguageSnapshot' 'Installed language scenario can restore original settings'
Assert-Contains $languageScript 'catch \{[\s\S]*Restore-LanguageSnapshot \$before' 'Installed language scenario attempts rollback after a partial failure'
Assert-Contains $languageScript 'Введите ДА' 'Installed language scenario requires explicit consent before changing system language settings'

Write-Host 'LocaLizard PowerShell scenario contract tests passed.'
