# uninstall_mod.ps1
# Cleanly removes TABCoopMod files and restores the original TheyAreBillions.exe.config.

param(
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir

$configPath = "$GameDir\TheyAreBillions.exe.config"
$backupPath = "$GameDir\TABCoopMod_Logs\ConfigBackup\TheyAreBillions.exe.config.vanilla"
$legacyBakPath = "$GameDir\TheyAreBillions.exe.config.bak"

if (Test-Path $backupPath) {
    Copy-Item $backupPath $configPath -Force
    Remove-Item $backupPath -Force
    Write-Host "Restored original TheyAreBillions.exe.config from TABCoopMod_Logs\ConfigBackup."
} elseif (Test-Path $legacyBakPath) {
    Copy-Item $legacyBakPath $configPath -Force
    Write-Host "Restored original TheyAreBillions.exe.config from legacy backup."
} elseif ((Test-Path $configPath) -and ([System.IO.File]::ReadAllText($configPath) -match "ModAppDomainManager")) {
    $vanillaXml = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
<startup><supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.6"/></startup></configuration>
"@
    [System.IO.File]::WriteAllText($configPath, $vanillaXml, [System.Text.Encoding]::UTF8)
    Write-Host "Restored default vanilla TheyAreBillions.exe.config."
}

if (Test-Path $legacyBakPath) {
    Remove-Item $legacyBakPath -Force
    Write-Host "Removed legacy TheyAreBillions.exe.config.bak"
}

foreach ($f in @("TABCoopMod.dll", "TABCoopMod.dll.old", "TABCoopMod.pdb", "0Harmony.dll", "CustomLevel.TABLevel", "TABCoopMod.log")) {
    $p = Join-Path $GameDir $f
    if (Test-Path $p) {
        Remove-Item $p -Force
        Write-Host "Removed $f"
    }
}
Write-Host "TABCoopMod uninstalled cleanly."
