param(
    [string]$ExtDir = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"

$running = Get-Process -Name "BveTs", "ScenarioOnDrive.Helper" -ErrorAction SilentlyContinue
if ($running) {
    throw "BveTs.exe または ScenarioOnDrive.Helper.exe が起動中です。終了してから再実行してください。"
}

function Find-InstalledExtensionsDirs {
    $rootCandidates = New-Object System.Collections.Generic.List[string]
    $commonDocs = [Environment]::GetFolderPath("CommonDocuments")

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
            $pluginDll = Join-Path $dir.FullName "ScenarioOnDrive.Plugin.dll"
            $helperExe = Join-Path $dir.FullName "Helper\ScenarioOnDrive.Helper.exe"
            if (((Test-Path -LiteralPath $pluginDll) -or (Test-Path -LiteralPath $helperExe)) -and $seen.Add($dir.FullName)) {
                $found.Add($dir.FullName)
            }
        }
    }

    return $found | Sort-Object -Descending
}

$targets = @()
if ([string]::IsNullOrWhiteSpace($ExtDir)) {
    $targets = @(Find-InstalledExtensionsDirs)
    if ($targets.Count -eq 0) {
        Write-Host "アンインストール対象の ScenarioOnDrive ファイルは見つかりませんでした。" -ForegroundColor Yellow
        exit 0
    }
} else {
    $targets = @($ExtDir.TrimEnd('\', '/'))
}

foreach ($target in $targets) {
    Write-Host "削除対象フォルダ: $target" -ForegroundColor Cyan
    if (-not $Force) {
        $answer = Read-Host "このフォルダから ScenarioOnDrive の本体ファイルを削除しますか? [Y/n]"
        if (-not [string]::IsNullOrWhiteSpace($answer) -and $answer -notmatch '^(y|yes)$') {
            Write-Host "スキップしました: $target"
            continue
        }
    }

    $helperDir = Join-Path $target "Helper"
    $filesToRemove = @(
        (Join-Path $target "ScenarioOnDrive.Plugin.dll"),
        (Join-Path $helperDir "ScenarioOnDrive.Helper.exe"),
        (Join-Path $helperDir "ScenarioOnDrive.Core.dll"),
        (Join-Path $helperDir "ScenarioOnDrive.Helper.exe.config")
    )

    foreach ($file in $filesToRemove) {
        if (Test-Path -LiteralPath $file) {
            Remove-Item -Force -LiteralPath $file
            Write-Host "  削除: $file"
        }
    }

    if ((Test-Path -LiteralPath $helperDir) -and ((Get-ChildItem -LiteralPath $helperDir -Force | Measure-Object).Count -eq 0)) {
        Remove-Item -Force -LiteralPath $helperDir
        Write-Host "  削除 (空フォルダ): $helperDir"
    }
}

Write-Host "=== アンインストール完了 ===" -ForegroundColor Green
Write-Host "※ 設定・インデックス・学習ルールは %LOCALAPPDATA%\ScenarioOnDrive に残しています。完全に消す場合は手動で削除してください。"
