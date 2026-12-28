#requires -Version 5.1
# Проверяет файлы на диске. Эталон берут из утверждённой поставки, отдельно от проверяемой папки.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][string]$Reference,
    [ValidateSet('Client', 'Server')][string]$Component = 'Client'
)

$ErrorActionPreference = 'Stop'
$manifest = Get-Content -LiteralPath $Reference -Raw -Encoding UTF8 | ConvertFrom-Json
$name = if ($Component -eq 'Client') { 'Avers' } else { 'Avers.Server' }
$exeHash = $manifest."${Component}Sha256"
$dllHash = $manifest."${Component}AssemblySha256"
if ($manifest.revision -notmatch '^[0-9a-f]{40}$' -or
    [string]::IsNullOrWhiteSpace($manifest.version) -or
    $exeHash -notmatch '^[0-9a-f]{64}$' -or $dllHash -notmatch '^[0-9a-f]{64}$') {
    throw "В эталоне нет версии, ревизии или обеих контрольных сумм для $Component."
}

$expected = "$($manifest.version)+$($manifest.revision)"
$errorsFound = @()
foreach ($file in "$name.exe", "$name.dll", 'Avers.Contracts.dll', 'Avers.Data.dll', 'Avers.Domain.dll') {
    $target = Join-Path $Path $file
    if (!(Test-Path -LiteralPath $target -PathType Leaf)) {
        $errorsFound += "Нет файла $file"
        continue
    }
    $actual = (Get-Item -LiteralPath $target).VersionInfo.ProductVersion
    if ($actual -ne $expected) {
        $errorsFound += "${file}: обнаружена сборка «$actual», ожидалась «$expected»"
        continue
    }
    if ($file -eq "$name.exe" -or $file -eq "$name.dll") {
        $hash = if ($file -eq "$name.exe") { $exeHash } else { $dllHash }
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) {
            $errorsFound += "${file}: не совпадает контрольная сумма SHA-256"
        }
    }
}
if ($errorsFound.Count) { throw ($errorsFound -join [Environment]::NewLine) }
Write-Output "$($env:COMPUTERNAME) · $Component · $expected · проверка пройдена"
