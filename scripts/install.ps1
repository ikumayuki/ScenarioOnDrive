param(
    [string]$ExtDir = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"

# Stop early if BVE or the Helper process is running and locking DLLs.
$running = Get-Process -Name "BveTs", "ScenarioOnDrive.Helper" -ErrorAction SilentlyContinue
if ($running) {
    throw "BveTs.exe または ScenarioOnDrive.Helper.exe が起動中です。終了してから再実行してください。"
}

function Find-BveExExtensionsDirs {
    $rootCandidates = New-Object System.Collections.Generic.List[string]
    $commonDocs = [Environment]::GetFolderPath("CommonDocuments")

    # Check BveEx.Caller.InputDevice.txt created by BveEX.Setup (standard and copied BVE paths).
    $callerTxtPaths = @(
        "C:\Program Files\mackoy\BveTs6\Input Devices\BveEx.Caller.InputDevice.txt",
        "C:\Program Files (x86)\mackoy\BveTs5\Input Devices\BveEx.Caller.InputDevice.txt",
        (Join-Path $commonDocs "mackoy\BveTs6\Input Devices\BveEx.Caller.InputDevice.txt"),
        (Join-Path $commonDocs "mackoy\BveTs5\Input Devices\BveEx.Caller.InputDevice.txt")
    )

    foreach ($txtPath in $callerTxtPaths) {
        if (Test-Path -LiteralPath $txtPath) {
            $raw = (Get-Content -LiteralPath $txtPath -Raw -ErrorAction SilentlyContinue)
            if ($null -ne $raw) {
                $target = $raw.Trim()
                if (-not [string]::IsNullOrWhiteSpace($target) -and (Test-Path -LiteralPath $target)) {
                    $rootCandidates.Add($target)
                }
            }
        }
    }

    # Fallback paths (BveEX.Setup default CommonDocuments\BveEx and manual BVE install paths).
    $fallbackRoots = @(
        (Join-Path $commonDocs "BveEx"),
        "C:\Program Files\mackoy\BveTs6\Input Devices\BveEx",
        "C:\Program Files (x86)\mackoy\BveTs5\Input Devices\BveEx",
        (Join-Path $commonDocs "mackoy\BveTs6\Input Devices\BveEx"),
        (Join-Path $commonDocs "mackoy\BveTs5\Input Devices\BveEx")
    )
    foreach ($root in $fallbackRoots) {
        if (Test-Path -LiteralPath $root) {
            $rootCandidates.Add($root)
        }
    }

    $seen = New-Object "System.Collections.Generic.HashSet[string]" ([System.StringComparer]::OrdinalIgnoreCase)
    $found = New-Object System.Collections.Generic.List[string]

    foreach ($root in $rootCandidates) {
        $dirs = Get-ChildItem -LiteralPath $root -Directory -Depth 2 -Filter "Extensions" -ErrorAction SilentlyContinue
        foreach ($dir in $dirs) {
            # Exclude Legacy (AtsEx) Extensions directory and require BveEx.CoreExtensions.dll.
            if ($dir.FullName -match '\\Legacy\\') { continue }
            $coreExt = Join-Path $dir.FullName "BveEx.CoreExtensions.dll"
            if ((Test-Path -LiteralPath $coreExt) -and $seen.Add($dir.FullName)) {
                $found.Add($dir.FullName)
            }
        }
    }

    return $found | Sort-Object -Descending
}

function Resolve-SourceFiles {
    # Layout A: Release ZIP (script is next to ScenarioOnDrive.Plugin.dll and Helper\)
    $zipPlugin = Join-Path $PSScriptRoot "ScenarioOnDrive.Plugin.dll"
    $zipHelperExe = Join-Path $PSScriptRoot "Helper\ScenarioOnDrive.Helper.exe"
    $zipCoreDll = Join-Path $PSScriptRoot "Helper\ScenarioOnDrive.Core.dll"
    $zipConfig = Join-Path $PSScriptRoot "Helper\ScenarioOnDrive.Helper.exe.config"

    if ((Test-Path -LiteralPath $zipPlugin) -and (Test-Path -LiteralPath $zipHelperExe) -and (Test-Path -LiteralPath $zipCoreDll)) {
        return @{
            PluginDll    = $zipPlugin
            HelperExe    = $zipHelperExe
            CoreDll      = $zipCoreDll
            HelperConfig = $(if (Test-Path -LiteralPath $zipConfig) { $zipConfig } else { $null })
        }
    }

    # Layout B: Source checkout (script is in <repo>\scripts\)
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $buildPlugin = Join-Path $repoRoot "src\ScenarioOnDrive.Plugin\bin\Release\net48\ScenarioOnDrive.Plugin.dll"
    $buildHelperExe = Join-Path $repoRoot "src\ScenarioOnDrive.Helper\bin\Release\net48\ScenarioOnDrive.Helper.exe"
    $buildCoreDll = Join-Path $repoRoot "src\ScenarioOnDrive.Helper\bin\Release\net48\ScenarioOnDrive.Core.dll"
    $buildConfig = Join-Path $repoRoot "src\ScenarioOnDrive.Helper\bin\Release\net48\ScenarioOnDrive.Helper.exe.config"

    if ((Test-Path -LiteralPath $buildPlugin) -and (Test-Path -LiteralPath $buildHelperExe) -and (Test-Path -LiteralPath $buildCoreDll)) {
        return @{
            PluginDll    = $buildPlugin
            HelperExe    = $buildHelperExe
            CoreDll      = $buildCoreDll
            HelperConfig = $(if (Test-Path -LiteralPath $buildConfig) { $buildConfig } else { $null })
        }
    }

    throw "配置元のビルド成果物が見つかりません。Release ZIP を展開したフォルダで実行するか、先に dotnet build ScenarioOnDrive.sln -c Release を実行してください。"
}

$sources = Resolve-SourceFiles

if ([string]::IsNullOrWhiteSpace($ExtDir)) {
    $candidates = @(Find-BveExExtensionsDirs)
    if ($candidates.Count -eq 0) {
        throw "BveEX の通常版 Extensions フォルダ (BveEx.CoreExtensions.dll あり / Legacy 以外) が見つかりませんでした。-ExtDir パラメータで配置先を指定してください。"
    }
    $ExtDir = $candidates[0]
    if ($candidates.Count -gt 1) {
        Write-Host "検出された候補:" -ForegroundColor Yellow
        foreach ($c in $candidates) {
            Write-Host "  - $c"
        }
    }
}

$ExtDir = $ExtDir.TrimEnd('\', '/')
if (-not (Test-Path -LiteralPath $ExtDir)) {
    throw "指定された Extensions フォルダが存在しません: $ExtDir"
}

Write-Host "配置先: $ExtDir" -ForegroundColor Cyan
Write-Host "  - ScenarioOnDrive.Plugin.dll"
Write-Host "  - Helper\ScenarioOnDrive.Helper.exe"
Write-Host "  - Helper\ScenarioOnDrive.Core.dll"
if ($sources.HelperConfig) {
    Write-Host "  - Helper\ScenarioOnDrive.Helper.exe.config"
}

if (-not $Force) {
    $answer = Read-Host "このフォルダへインストール（上書き更新）しますか? [Y/n]"
    if (-not [string]::IsNullOrWhiteSpace($answer) -and $answer -notmatch '^(y|yes)$') {
        Write-Host "キャンセルしました。"
        exit 0
    }
}

# Remove Mark of the Web (Zone.Identifier) from downloaded ZIP files before copying.
$toUnblock = @($sources.PluginDll, $sources.HelperExe, $sources.CoreDll)
if ($sources.HelperConfig) { $toUnblock += $sources.HelperConfig }
foreach ($f in $toUnblock) {
    Unblock-File -LiteralPath $f -ErrorAction SilentlyContinue
}

$helperDest = Join-Path $ExtDir "Helper"
New-Item -ItemType Directory -Force -Path $helperDest | Out-Null

Copy-Item -Force -LiteralPath $sources.PluginDll -Destination (Join-Path $ExtDir "ScenarioOnDrive.Plugin.dll")
Copy-Item -Force -LiteralPath $sources.HelperExe -Destination (Join-Path $helperDest "ScenarioOnDrive.Helper.exe")
Copy-Item -Force -LiteralPath $sources.CoreDll -Destination (Join-Path $helperDest "ScenarioOnDrive.Core.dll")
if ($sources.HelperConfig) {
    Copy-Item -Force -LiteralPath $sources.HelperConfig -Destination (Join-Path $helperDest "ScenarioOnDrive.Helper.exe.config")
}

Unblock-File -LiteralPath (Join-Path $ExtDir "ScenarioOnDrive.Plugin.dll") -ErrorAction SilentlyContinue
Get-ChildItem -LiteralPath $helperDest -File | ForEach-Object {
    Unblock-File -LiteralPath $_.FullName -ErrorAction SilentlyContinue
}

Write-Host "=== インストール完了 ===" -ForegroundColor Green
Write-Host "BVE を起動し、右クリックメニューから「ScenarioOnDrive: ドライブからシナリオを開く...」を選択してください。"
