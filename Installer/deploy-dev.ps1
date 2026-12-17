<#
.SYNOPSIS
  Собирает AerBIM Manager и обновляет постоянную папку bin\Dev\R<версия>, на которую указывают манифесты Revit.
.DESCRIPTION
  Манифест %APPDATA%\Autodesk\Revit\Addins\<версия>\PluginForRevit2022.addin указывает на bin\Dev\R<версия>\PluginForRevit2022.dll.
  Скрипт при необходимости один раз исправляет манифест (старый сохраняется копией .bak-<время>). Дальше достаточно
  запускать скрипт после изменений кода и перезапускать Revit. Revit должен быть закрыт: он блокирует DLL.
.EXAMPLE
  .\Installer\deploy-dev.ps1                      # все версии 2021–2024
  .\Installer\deploy-dev.ps1 -Versions 2021       # только 2021
  .\Installer\deploy-dev.ps1 -NoBuild             # только скопировать уже собранное
#>
param(
    [int[]] $Versions = @(2021, 2022, 2023, 2024),
    [switch] $NoBuild,
    [switch] $AllowRunningRevit
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$devRoot = Join-Path $root 'bin\Dev'

$running = Get-Process Revit -ErrorAction SilentlyContinue
if ($running -and -not $AllowRunningRevit) {
    throw "Revit запущен (PID: $($running.Id -join ', ')). Закройте его: он блокирует DLL. Для обхода есть -AllowRunningRevit."
}

if (-not $NoBuild) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
    if (-not $msbuild) { throw 'MSBuild не найден (vswhere).' }
}

foreach ($v in $Versions) {
    $config = "Release R$v"
    if (-not $NoBuild) {
        Write-Host "== Сборка $config"
        & $msbuild (Join-Path $root 'PluginForRevit2022.csproj') "/p:Configuration=$config" /p:Platform=AnyCPU /t:Rebuild /v:m
        if ($LASTEXITCODE -ne 0) { throw "Сборка $config не удалась." }
    }
    $source = Join-Path $root "bin\$config"
    $target = Join-Path $devRoot "R$v"
    if (-not (Test-Path (Join-Path $source 'PluginForRevit2022.dll'))) { throw "Нет собранной DLL: $source" }
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    & robocopy $source $target /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Копирование в $target не удалось (robocopy $LASTEXITCODE)." }

    $dll = Join-Path $target 'PluginForRevit2022.dll'
    $addinDir = Join-Path $env:APPDATA "Autodesk\Revit\Addins\$v"
    $addin = Join-Path $addinDir 'PluginForRevit2022.addin'
    New-Item -ItemType Directory -Path $addinDir -Force | Out-Null
    $xmlText = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>AerBIM Manager</Name>
    <Assembly>$dll</Assembly>
    <ClientId>E6966094-298D-4E0A-BE44-7283D558AFE2</ClientId>
    <FullClassName>PluginForRevit2022.App</FullClassName>
    <VendorId>AerBIM</VendorId>
    <VendorDescription>Aerbim</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
    $current = $null
    if (Test-Path $addin) { try { $current = ([xml](Get-Content $addin -Raw)).RevitAddIns.AddIn.Assembly } catch { $current = $null } }
    if ($current -ne $dll) {
        if (Test-Path $addin) { Copy-Item $addin ($addin + '.bak-' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
        [IO.File]::WriteAllText($addin, $xmlText, (New-Object Text.UTF8Encoding($true)))
        Write-Host "Манифест $v обновлён: $dll"
    }
    $sha = (Get-FileHash $dll -Algorithm SHA256).Hash
    $srcSha = (Get-FileHash (Join-Path $source 'PluginForRevit2022.dll') -Algorithm SHA256).Hash
    $status = if ($sha -eq $srcSha) { 'совпадает со сборкой' } else { 'НЕ совпадает со сборкой' }
    Write-Host "Revit $v : $dll`n  SHA-256 $sha ($status)"
}
Write-Host "Готово. Запустите Revit заново."
$global:LASTEXITCODE = 0
