param(
    [string]$RepoRoot = (Split-Path $PSScriptRoot -Parent),
    [ValidateSet("Build", "Package", "All")][string]$Mode = "Build",
    [string]$ReleaseDir = "",
    [string]$PackagesDir = "",
    [int]$MaxSizeMB = 70,
    [int]$MaxFileCount = 270,
    [switch]$RequireZeroPdbInReleaseDir
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($ReleaseDir)) {
    $ReleaseDir = Join-Path $RepoRoot "Output\Release"
}

if ([string]::IsNullOrWhiteSpace($PackagesDir)) {
    $PackagesDir = Join-Path $RepoRoot "Output\Packages"
}

$errors = New-Object System.Collections.Generic.List[string]
$deadDependencies = @("FSharp.Core.dll", "System.Linq.Async.dll", "Microsoft.Extensions.Hosting.dll", "Droplex.dll")
$winrtAssemblies = @("Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll")
$expectedWinrtRelDir = "Plugins\Flow.Launcher.Plugin.Program"

function Resolve-CanonicalPathCompat([string]$path) {
    if (Test-Path -LiteralPath $path) {
        $resolved = (Resolve-Path -LiteralPath $path).Path
        $itemFull = (Get-Item -LiteralPath $resolved).FullName
        return [System.IO.Path]::GetFullPath($itemFull).TrimEnd('\', '/')
    }
    return [System.IO.Path]::GetFullPath($path).TrimEnd('\', '/')
}

function Get-RelativePathCompat([string]$basePath, [string]$fullPath) {
    $normalizedBase = (Resolve-CanonicalPathCompat $basePath) + "\"
    $normalizedFull = [System.IO.Path]::GetFullPath($fullPath)
    if ($normalizedFull.StartsWith($normalizedBase, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $normalizedFull.Substring($normalizedBase.Length)
    }
    return $normalizedFull
}

$resolvedRepoRoot = Resolve-CanonicalPathCompat $RepoRoot
$resolvedReleaseDirInput = Resolve-CanonicalPathCompat $ReleaseDir
$resolvedPackagesDirInput = Resolve-CanonicalPathCompat $PackagesDir

Write-Host "=== Flow.Launcher Build & Packaging Verification (Mode=$Mode) ==="
Write-Host "RepoRoot   : $resolvedRepoRoot"
Write-Host "ReleaseDir : $resolvedReleaseDirInput"
if ($Mode -eq "Package" -or $Mode -eq "All") {
    Write-Host "PackagesDir: $resolvedPackagesDirInput"
}

# 1. Nuspec PDB exclusion check
$nuspecPath = Join-Path $resolvedRepoRoot "Scripts\flowlauncher.nuspec"
if (-not (Test-Path -LiteralPath $nuspecPath)) {
    $errors.Add("Missing nuspec file: $nuspecPath")
} else {
    try {
        [xml]$nuspecXml = Get-Content -LiteralPath $nuspecPath -Raw
        $fileNodes = @($nuspecXml.package.files.file)
        if ($fileNodes.Count -eq 0) {
            $errors.Add("Nuspec '$nuspecPath' has no <file> entries.")
        } else {
            $excludes = @()
            foreach ($node in $fileNodes) {
                if ($node.exclude) {
                    $excludes += ($node.exclude -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" })
                }
            }
            if (-not ($excludes -contains "*.pdb") -or -not ($excludes -contains "**\*.pdb")) {
                $errors.Add("Nuspec '$nuspecPath' <file exclude='...'> must include both '*.pdb' and '**\*.pdb'. Actual: $($excludes -join ';')")
            } else {
                Write-Host "[OK] Nuspec excludes *.pdb and **\*.pdb."
            }
        }
    } catch {
        $errors.Add("Failed to parse nuspec '$nuspecPath': $($_.Exception.Message)")
    }
}

# 2. Publish profile TFM check (WinRT must NOT leak back into main app)
$pubxmlPath = Join-Path $resolvedRepoRoot "Flow.Launcher\Properties\PublishProfiles\Net9.0-SelfContained.pubxml"
if (-not (Test-Path -LiteralPath $pubxmlPath)) {
    $errors.Add("Missing publish profile: $pubxmlPath")
} else {
    try {
        [xml]$pubxml = Get-Content -LiteralPath $pubxmlPath -Raw
        $tfm = $pubxml.Project.PropertyGroup.TargetFramework
        if ($tfm -is [System.Array]) {
            $tfm = ($tfm | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1)
        }
        if ([string]$tfm -ne "net9.0-windows") {
            $errors.Add("Publish profile '$pubxmlPath' <TargetFramework> must be 'net9.0-windows' (found '$tfm').")
        } else {
            Write-Host "[OK] Net9.0-SelfContained.pubxml TargetFramework is net9.0-windows."
        }
    } catch {
        $errors.Add("Failed to parse publish profile '$pubxmlPath': $($_.Exception.Message)")
    }
}

# 3. ReleaseDir inspection (summary + dead deps + WinRT single-copy + bilingual XAML)
if (-not (Test-Path -LiteralPath $resolvedReleaseDirInput)) {
    $errors.Add("Release output directory does not exist: $resolvedReleaseDirInput")
} else {
    $resolvedReleaseDir = Resolve-CanonicalPathCompat $resolvedReleaseDirInput
    $allFiles = @(Get-ChildItem -LiteralPath $resolvedReleaseDir -Recurse -File)
    $totalCount = $allFiles.Count
    $totalBytes = [long]0
    foreach ($f in $allFiles) {
        $totalBytes += $f.Length
    }
    $totalMB = [math]::Round($totalBytes / 1MB, 2)
    $maxBytes = [long]$MaxSizeMB * 1MB

    Write-Host ""
    Write-Host "--- Release Output Volume Summary ---"
    Write-Host ("Total Files : {0} (limit: {1})" -f $totalCount, $MaxFileCount)
    Write-Host ("Total Size  : {0:N2} MB ({1:N0} bytes; limit: {2} MB / {3:N0} bytes)" -f $totalMB, $totalBytes, $MaxSizeMB, $maxBytes)

    $pluginsPrefix = $resolvedReleaseDir.TrimEnd('\', '/') + "\Plugins\"
    $rootFiles = @($allFiles | Where-Object { -not $_.FullName.StartsWith($pluginsPrefix, [System.StringComparison]::OrdinalIgnoreCase) })
    $pluginFiles = @($allFiles | Where-Object { $_.FullName.StartsWith($pluginsPrefix, [System.StringComparison]::OrdinalIgnoreCase) })

    $rootBytes = [long]0
    foreach ($f in $rootFiles) { $rootBytes += $f.Length }
    $pluginBytes = [long]0
    foreach ($f in $pluginFiles) { $pluginBytes += $f.Length }

    Write-Host ("  Top-level/Non-Plugin : {0} files, {1:N2} MB" -f $rootFiles.Count, ($rootBytes / 1MB))
    Write-Host ("  Plugins\*            : {0} files, {1:N2} MB" -f $pluginFiles.Count, ($pluginBytes / 1MB))

    $pluginDirGroups = @{}
    foreach ($pf in $pluginFiles) {
        $relFromPlugins = $pf.FullName.Substring($pluginsPrefix.Length)
        $slashIdx = $relFromPlugins.IndexOf('\')
        $pluginFolder = if ($slashIdx -gt 0) { $relFromPlugins.Substring(0, $slashIdx) } else { "(root)" }
        if (-not $pluginDirGroups.ContainsKey($pluginFolder)) {
            $pluginDirGroups[$pluginFolder] = @{ Count = 0; Bytes = [long]0 }
        }
        $pluginDirGroups[$pluginFolder].Count += 1
        $pluginDirGroups[$pluginFolder].Bytes += $pf.Length
    }
    foreach ($key in ($pluginDirGroups.Keys | Sort-Object)) {
        $entry = $pluginDirGroups[$key]
        Write-Host ("    - {0,-36} : {1,3} files, {2,6:N2} MB" -f $key, $entry.Count, ($entry.Bytes / 1MB))
    }

    $extGroups = @{ ".dll" = @{ Count = 0; Bytes = [long]0 }; ".pdb" = @{ Count = 0; Bytes = [long]0 }; ".xaml" = @{ Count = 0; Bytes = [long]0 }; ".json" = @{ Count = 0; Bytes = [long]0 }; "other" = @{ Count = 0; Bytes = [long]0 } }
    foreach ($f in $allFiles) {
        $ext = $f.Extension.ToLowerInvariant()
        $bucket = if ($extGroups.ContainsKey($ext)) { $ext } else { "other" }
        $extGroups[$bucket].Count += 1
        $extGroups[$bucket].Bytes += $f.Length
    }
    Write-Host "  By extension:"
    foreach ($bucket in @(".dll", ".pdb", ".xaml", ".json", "other")) {
        $entry = $extGroups[$bucket]
        Write-Host ("    - {0,-6} : {1,3} files, {2,6:N2} MB" -f $bucket, $entry.Count, ($entry.Bytes / 1MB))
    }

    Write-Host "  Top 10 largest files:"
    $topFiles = $allFiles | Sort-Object -Property Length -Descending | Select-Object -First 10
    foreach ($tf in $topFiles) {
        $rel = Get-RelativePathCompat $resolvedReleaseDir $tf.FullName
        Write-Host ("    - {0,8:N2} MB  {1}" -f ($tf.Length / 1MB), $rel)
    }
    Write-Host "-------------------------------------"

    # 3a. Dead dependencies check
    foreach ($deadDll in $deadDependencies) {
        $hits = @($allFiles | Where-Object { $_.Name -ieq $deadDll })
        if ($hits.Count -gt 0) {
            $relHits = $hits | ForEach-Object { Get-RelativePathCompat $resolvedReleaseDir $_.FullName }
            $errors.Add("Dead dependency '$deadDll' found in Release output: $($relHits -join ', ')")
        }
    }
    if (($allFiles | Where-Object { $deadDependencies -icontains $_.Name }).Count -eq 0) {
        Write-Host "[OK] Zero dead dependencies ($($deadDependencies -join ', '))."
    }

    # 3b. WinRT single-copy check
    foreach ($winrtDll in $winrtAssemblies) {
        $winrtHits = @($allFiles | Where-Object { $_.Name -ieq $winrtDll })
        if ($winrtHits.Count -ne 1) {
            $relPaths = if ($winrtHits.Count -eq 0) { "(none)" } else { ($winrtHits | ForEach-Object { Get-RelativePathCompat $resolvedReleaseDir $_.FullName }) -join ", " }
            $errors.Add("WinRT assembly '$winrtDll' must appear exactly once under '$expectedWinrtRelDir', found $($winrtHits.Count): $relPaths")
        } else {
            $actualRelDir = Get-RelativePathCompat $resolvedReleaseDir $winrtHits[0].Directory.FullName
            if ($actualRelDir -ine $expectedWinrtRelDir) {
                $errors.Add("WinRT assembly '$winrtDll' must reside in '$expectedWinrtRelDir', found in '$actualRelDir'.")
            } else {
                Write-Host "[OK] WinRT single-copy verified: $expectedWinrtRelDir\$winrtDll"
            }
        }
    }

    # 3c. Bilingual XAML parity check (Languages\*.xaml must be strictly en.xaml and zh-cn.xaml)
    $langXamlFiles = @($allFiles | Where-Object { $_.Extension -ieq ".xaml" -and $_.Directory.Name -ieq "Languages" })
    if ($langXamlFiles.Count -eq 0) {
        $errors.Add("No Languages\*.xaml files found in '$resolvedReleaseDir'.")
    } else {
        $invalidLangFiles = @($langXamlFiles | Where-Object { $_.Name -ine "en.xaml" -and $_.Name -ine "zh-cn.xaml" })
        if ($invalidLangFiles.Count -gt 0) {
            $relInvalid = $invalidLangFiles | ForEach-Object { Get-RelativePathCompat $resolvedReleaseDir $_.FullName }
            $errors.Add("Unexpected non-bilingual language XAML files found in Release output: $($relInvalid -join ', ')")
        }
        $langDirs = @($langXamlFiles | Group-Object -Property DirectoryName)
        foreach ($grp in $langDirs) {
            $names = @($grp.Group | ForEach-Object { $_.Name.ToLowerInvariant() })
            if (-not ($names -contains "en.xaml") -or -not ($names -contains "zh-cn.xaml")) {
                $relDir = Get-RelativePathCompat $resolvedReleaseDir $grp.Name
                $errors.Add("Language folder '$relDir' is missing en.xaml or zh-cn.xaml (found: $($names -join ', ')).")
            }
        }
        if ($invalidLangFiles.Count -eq 0) {
            Write-Host "[OK] Bilingual Languages\*.xaml parity verified ($($langDirs.Count) folders, strictly en.xaml & zh-cn.xaml)."
        }
    }

    # 4. Mode Build checks
    if ($Mode -eq "Build") {
        $coreClrPath = Join-Path $resolvedReleaseDir "coreclr.dll"
        if (Test-Path -LiteralPath $coreClrPath) {
            $errors.Add("Detected 'coreclr.dll' in '$resolvedReleaseDir', which means self-contained publish (post_build.ps1) has already expanded the .NET runtime into Output\Release. Run a clean 'dotnet build Flow.Launcher.sln -c Release' before '-Mode Build', or run '-Mode Package' for post-publish verification.")
        } else {
            if ($totalCount -gt $MaxFileCount) {
                $errors.Add("Release output file count $totalCount exceeds limit $MaxFileCount.")
            } else {
                Write-Host "[OK] File count $totalCount <= $MaxFileCount."
            }

            if ($totalBytes -gt $maxBytes) {
                $errors.Add("Release output size $totalMB MB ($totalBytes bytes) exceeds limit $MaxSizeMB MB ($maxBytes bytes).")
            } else {
                Write-Host "[OK] Release output size $totalMB MB <= $MaxSizeMB MB."
            }
        }

        if ($RequireZeroPdbInReleaseDir) {
            $pdbFiles = @($allFiles | Where-Object { $_.Extension -ieq ".pdb" })
            if ($pdbFiles.Count -gt 0) {
                $relPdbs = $pdbFiles | ForEach-Object { Get-RelativePathCompat $resolvedReleaseDir $_.FullName }
                $errors.Add("RequireZeroPdbInReleaseDir enabled, found $($pdbFiles.Count) .pdb file(s): $($relPdbs -join ', ')")
            } else {
                Write-Host "[OK] Zero .pdb files in ReleaseDir."
            }
        }
    }

    # 5. ProductVersion check in Build and All modes
    if ($Mode -eq "Build" -or $Mode -eq "All") {
        $infraDllPath = Join-Path $resolvedReleaseDir "Flow.Launcher.Infrastructure.dll"
        if (-not (Test-Path -LiteralPath $infraDllPath)) {
            $errors.Add("Missing Flow.Launcher.Infrastructure.dll in '$resolvedReleaseDir'.")
        } else {
            $productVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($infraDllPath).ProductVersion
            if ([string]::IsNullOrWhiteSpace($productVersion) -or ($productVersion -notmatch '^\d+\.\d+\.\d+(?:\.\d+|-[A-Za-z][0-9A-Za-z-]*)?$')) {
                $errors.Add("Flow.Launcher.Infrastructure.dll ProductVersion '$productVersion' does not match 3-part SemVer or 4-part Dev version format.")
            } else {
                Write-Host "[OK] Flow.Launcher.Infrastructure.dll ProductVersion='$productVersion'."
            }
        }
    }
}

# 6. Mode Package / All archive inspection
if ($Mode -eq "Package" -or $Mode -eq "All") {
    if (-not (Test-Path -LiteralPath $resolvedPackagesDirInput)) {
        $errors.Add("Packages output directory does not exist: $resolvedPackagesDirInput")
    } else {
        $setupPath = Join-Path $resolvedPackagesDirInput "Flow-Launcher-Setup.exe"
        $portableZipPath = Join-Path $resolvedPackagesDirInput "Flow-Launcher-Portable.zip"
        $releasesPath = Join-Path $resolvedPackagesDirInput "RELEASES"
        $fullNupkgs = @(Get-ChildItem -LiteralPath $resolvedPackagesDirInput -Filter "FlowLauncher-*-full.nupkg" -File)

        if (-not (Test-Path -LiteralPath $setupPath)) {
            $errors.Add("Missing packaged installer: $setupPath")
        }
        if (-not (Test-Path -LiteralPath $portableZipPath)) {
            $errors.Add("Missing packaged portable archive: $portableZipPath")
        }
        if (-not (Test-Path -LiteralPath $releasesPath)) {
            $errors.Add("Missing Squirrel RELEASES file: $releasesPath")
        }
        if ($fullNupkgs.Count -eq 0) {
            $errors.Add("Missing Squirrel full nupkg matching 'FlowLauncher-*-full.nupkg' in '$resolvedPackagesDirInput'.")
        }

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archivesToCheck = @()
        foreach ($pkg in $fullNupkgs) {
            $archivesToCheck += $pkg.FullName
        }
        if (Test-Path -LiteralPath $portableZipPath) {
            $archivesToCheck += $portableZipPath
        }

        $forbiddenInArchive = @("FSharp.Core.dll", "System.Linq.Async.dll", "Microsoft.Extensions.Hosting.dll", "Droplex.dll", "createdump.exe")
        foreach ($archivePath in $archivesToCheck) {
            $archiveName = [System.IO.Path]::GetFileName($archivePath)
            $zip = $null
            try {
                $zip = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
                $pdbEntries = New-Object System.Collections.Generic.List[string]
                $deadEntries = New-Object System.Collections.Generic.List[string]
                $sdkNetEntries = New-Object System.Collections.Generic.List[string]
                $winrtRuntimeEntries = New-Object System.Collections.Generic.List[string]

                foreach ($entry in $zip.Entries) {
                    $normalized = $entry.FullName -replace '\\', '/'
                    if ($normalized.EndsWith('/')) {
                        continue
                    }

                    $fileName = [System.IO.Path]::GetFileName($normalized)
                    if ([System.IO.Path]::GetExtension($normalized) -ieq ".pdb") {
                        $pdbEntries.Add($normalized)
                    }
                    if ($forbiddenInArchive -icontains $fileName) {
                        $deadEntries.Add($normalized)
                    }
                    if ($fileName -ieq "Microsoft.Windows.SDK.NET.dll") {
                        $sdkNetEntries.Add($normalized)
                    }
                    if ($fileName -ieq "WinRT.Runtime.dll") {
                        $winrtRuntimeEntries.Add($normalized)
                    }
                }

                if ($pdbEntries.Count -gt 0) {
                    $errors.Add("Archive '$archiveName' leaked $($pdbEntries.Count) .pdb file(s): $($pdbEntries -join ', ')")
                } else {
                    Write-Host "[OK] Archive '$archiveName' has zero .pdb leaks."
                }

                if ($deadEntries.Count -gt 0) {
                    $errors.Add("Archive '$archiveName' contains forbidden dependency/dump files: $($deadEntries -join ', ')")
                } else {
                    Write-Host "[OK] Archive '$archiveName' has zero dead dependencies or createdump.exe."
                }

                if ($sdkNetEntries.Count -ne 1 -or ($sdkNetEntries[0] -notmatch '(?i)(^|/)Plugins/Flow\.Launcher\.Plugin\.Program/Microsoft\.Windows\.SDK\.NET\.dll$')) {
                    $errors.Add("Archive '$archiveName' Microsoft.Windows.SDK.NET.dll must appear once under Plugins/Flow.Launcher.Plugin.Program/ (found $($sdkNetEntries.Count): $($sdkNetEntries -join ', ')).")
                } else {
                    Write-Host "[OK] Archive '$archiveName' Microsoft.Windows.SDK.NET.dll single-copy verified: $($sdkNetEntries[0])"
                }

                if ($winrtRuntimeEntries.Count -ne 1 -or ($winrtRuntimeEntries[0] -notmatch '(?i)(^|/)Plugins/Flow\.Launcher\.Plugin\.Program/WinRT\.Runtime\.dll$')) {
                    $errors.Add("Archive '$archiveName' WinRT.Runtime.dll must appear once under Plugins/Flow.Launcher.Plugin.Program/ (found $($winrtRuntimeEntries.Count): $($winrtRuntimeEntries -join ', ')).")
                } else {
                    Write-Host "[OK] Archive '$archiveName' WinRT.Runtime.dll single-copy verified: $($winrtRuntimeEntries[0])"
                }
            } catch {
                $errors.Add("Failed to inspect archive '$archivePath': $($_.Exception.Message)")
            } finally {
                if ($null -ne $zip) {
                    $zip.Dispose()
                }
            }
        }
    }
}

Write-Host ""
if ($errors.Count -gt 0) {
    Write-Host "=== VERIFICATION FAILED ($($errors.Count) issue(s)) ===" -ForegroundColor Red
    foreach ($err in $errors) {
        Write-Host "  [FAIL] $err" -ForegroundColor Red
    }
    exit 1
}

Write-Host "=== VERIFICATION PASSED (Mode=$Mode) ===" -ForegroundColor Green
exit 0
