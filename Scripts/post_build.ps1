param(
    [string]$config = "Release",
    [string]$solution = (Join-Path $PSScriptRoot ".." -Resolve),
    [switch]$PrintPackageVersion
)
$ErrorActionPreference = "Stop"
Write-Host "Config: $config"

function ConvertTo-PackageVersion ([string]$version) {
    if ($version -match '^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)\.\d+$') {
        return "$($Matches.major).$($Matches.minor).$($Matches.patch)"
    }

    if ($version -match '^\d+\.\d+\.\d+(?:-[A-Za-z][0-9A-Za-z-]*)?$') {
        return $version
    }

    throw "Package version '$version' must be Squirrel-compatible (SemVer-compatible without dots or build metadata in prerelease tags)."
}

function Build-Version {
    if (-not [string]::IsNullOrEmpty($env:flowPackageVersion)) {
        $v = $env:flowPackageVersion
    } elseif ([string]::IsNullOrEmpty($env:flowVersion)) {
        $targetPath = Join-Path $solution "Output/$config/Flow.Launcher.dll"
        if (-not (Test-Path $targetPath)) {
            throw "Could not find '$targetPath' to determine build version. Build the '$config' configuration first or set flowVersion/flowPackageVersion."
        }
        $v = (Get-Command $targetPath).FileVersionInfo.FileVersion
    } else {
        $v = $env:flowVersion
    }

    $v = ConvertTo-PackageVersion $v
    Write-Host "Build Version: $v"
    return $v
}

function Build-Path {
    if (![string]::IsNullOrEmpty($env:APPVEYOR_BUILD_FOLDER)) {
        $p = $env:APPVEYOR_BUILD_FOLDER
    } elseif (![string]::IsNullOrEmpty($solution)) {
        $p = $solution
    } else {
        $p = Get-Location
    }

    Write-Host "Build Folder: $p"
    Set-Location $p

    return $p
}

function Get-SquirrelExecutable {
    $candidateRoots = @()
    if (-not [string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        $candidateRoots += $env:NUGET_PACKAGES
    }
    if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
        $candidateRoots += (Join-Path $env:USERPROFILE ".nuget\packages")
    }

    foreach ($root in $candidateRoots) {
        $squirrelPath = Join-Path $root "squirrel.windows\1.9.0\tools\Squirrel.exe"
        if (Test-Path $squirrelPath) {
            return $squirrelPath
        }
    }

    throw "Could not find Squirrel.exe in NuGet packages ($($candidateRoots -join ', '))."
}

function Copy-Resources ($path) {
    # making version static as multiple versions can exist in the nuget folder and in the case a breaking change is introduced.
    $squirrelPath = Get-SquirrelExecutable
    $outputDir = Join-Path $path "Output"
    if (-not (Test-Path $outputDir)) {
        New-Item $outputDir -ItemType Directory -Force | Out-Null
    }
    Copy-Item -Force $squirrelPath (Join-Path $outputDir "Update.exe")
}

function Delete-Unused ($path, $config) {
    $target = Join-Path $path "Output\$config"
    $pluginsDir = Join-Path $target "Plugins"
    if (Test-Path $pluginsDir) {
        $included = Get-ChildItem -Path $target -Filter "*.dll" -File
        foreach ($i in $included) {
            $deleteList = Get-ChildItem -Path $pluginsDir -Filter $i.Name -Recurse -File | Where-Object {
                $_.VersionInfo.FileVersion -eq $i.VersionInfo.FileVersion -and $_.Name -eq $i.Name
            }
            $deleteList | ForEach-Object {
                Write-Host "Deleting duplicated $($_.Name) with version $($_.VersionInfo.FileVersion) at location $($_.Directory.FullName)"
            }
            if ($deleteList) {
                $deleteList | Remove-Item -Force
            }
        }
    }

    $xmlFiles = Get-ChildItem -Path $target -Filter "*.xml" -Recurse -File
    if ($xmlFiles) {
        $xmlFiles | Remove-Item -Force
    }
}

function Remove-CreateDumpExe ($path, $config) {
    $target = Join-Path $path "Output\$config"
    $depsPath = Join-Path $target "Flow.Launcher.deps.json"
    if (Test-Path $depsPath) {
        $depjson = [System.IO.File]::ReadAllText($depsPath)
        $updatedJson = [regex]::Replace(
            $depjson,
            '(?s),\s*"(?:[^"\\]|\\.)*createdump\.exe"\s*:\s*\{(?:[^{}]|(?<o>\{)|(?<-o>\}))*(?(o)(?!))\}',
            ''
        )
        $updatedJson = [regex]::Replace(
            $updatedJson,
            '(?s)"(?:[^"\\]|\\.)*createdump\.exe"\s*:\s*\{(?:[^{}]|(?<o>\{)|(?<-o>\}))*(?(o)(?!))\}\s*,',
            ''
        )
        $updatedJson = [regex]::Replace(
            $updatedJson,
            '(?s)"(?:[^"\\]|\\.)*createdump\.exe"\s*:\s*\{(?:[^{}]|(?<o>\{)|(?<-o>\}))*(?(o)(?!))\}',
            ''
        )
        $null = $updatedJson | ConvertFrom-Json
        $utf8NoBom = New-Object System.Text.UTF8Encoding $false
        [System.IO.File]::WriteAllText($depsPath, $updatedJson, $utf8NoBom)
    }

    $dumpFiles = Get-ChildItem -Path $target -Filter "*createdump.exe" -Recurse -File
    if ($dumpFiles) {
        $dumpFiles | Remove-Item -Force
    }
}


function Validate-Directory ($output) {
    New-Item $output -ItemType Directory -Force
}


function Pack-Squirrel-Installer ($path, $version, $output) {
    # msbuild based installer generation is not working in appveyor, not sure why
    Write-Host "Begin pack squirrel installer"

    $spec = "$path\Scripts\flowlauncher.nuspec"
    $input = "$path\Output\Release"

    Write-Host "Packing: $spec"
    Write-Host "Input path:  $input"

    # dotnet pack is not used because ran into issues, need to test installation and starting up if to use it.
    nuget pack $spec -Version $version -BasePath $input -OutputDirectory $output -Properties Configuration=Release
    if ($LASTEXITCODE -ne 0) {
        throw "nuget pack failed with exit code $LASTEXITCODE."
    }

    $nupkg = "$output\FlowLauncher.$version.nupkg"
    Write-Host "nupkg path: $nupkg"
    $icon = "$path\Flow.Launcher\Resources\app.ico"
    Write-Host "icon: $icon"
    # Squirrel.com: https://github.com/Squirrel/Squirrel.Windows/issues/369
    New-Alias Squirrel (Get-SquirrelExecutable) -Force
    # why we need Write-Output: https://github.com/Squirrel/Squirrel.Windows/issues/489#issuecomment-156039327
    # directory of releaseDir in squirrel can't be same as directory ($nupkg) in releasify
    $temp = "$output\Temp"
    if (Test-Path $temp) {
        Remove-Item -Path $temp -Recurse -Force
    }

    Squirrel --releasify $nupkg --releaseDir $temp --setupIcon $icon --no-msi | Write-Output
    if ($LASTEXITCODE -ne 0) {
        throw "Squirrel --releasify failed with exit code $LASTEXITCODE."
    }
    Move-Item -Path "$temp\*" -Destination $output -Force
    Remove-Item -Path $temp -Recurse -Force

    $file = "$output\Flow-Launcher-Setup.exe"
    Write-Host "Filename: $file"

    Move-Item "$output\Setup.exe" $file -Force

    Write-Host "End pack squirrel installer"
}

function Publish-Self-Contained ($p) {

    $csproj  = Join-Path "$p" "Flow.Launcher/Flow.Launcher.csproj" -Resolve
    $profile = Join-Path "$p" "Flow.Launcher/Properties/PublishProfiles/Net9.0-SelfContained.pubxml" -Resolve
    $noLockPath = Join-Path ([System.IO.Path]::GetTempPath()) ("flowlauncher-publish-nolock-{0}.lock.json" -f [guid]::NewGuid().ToString("N"))

    # we call dotnet publish on the main project.
    # Retain implicit restore for win-x64 RID, while keeping committed packages.lock.json untouched.
    # NuGet errors with NU1005 when RestorePackagesWithLockFile=false and $(NuGetLockFilePath) exists on disk,
    # so redirect NuGetLockFilePath to a non-existent temp path for this publish restore.
    dotnet publish -c Release $csproj /p:PublishProfile=$profile /p:RestorePackagesWithLockFile=false "/p:NuGetLockFilePath=$noLockPath"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
}

function Publish-Portable ($outputLocation, $version) {
    $localAppDir = Join-Path $env:LocalAppData "FlowLauncher"
    if (Test-Path $localAppDir) {
        Get-Process -Name "Flow.Launcher" -ErrorAction SilentlyContinue | Where-Object {
            $_.Path -and $_.Path.StartsWith($localAppDir, [System.StringComparison]::OrdinalIgnoreCase)
        } | Stop-Process -Force

        $staleAppDir = Join-Path $localAppDir "app-$version"
        if (Test-Path $staleAppDir) {
            Remove-Item -Path $staleAppDir -Recurse -Force
        }
    }

    $portableZip = Join-Path $outputLocation "Flow-Launcher-Portable.zip"
    if (Test-Path $portableZip) {
        Remove-Item -Path $portableZip -Force
    }

    $setupExe = Join-Path $outputLocation "Flow-Launcher-Setup.exe"
    & $setupExe --silent | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Setup installer failed with exit code $LASTEXITCODE."
    }

    $userDataDir = Join-Path $localAppDir "app-$version\UserData"
    New-Item -ItemType Directory -Force -Path $userDataDir | Out-Null
    Compress-Archive -Path $localAppDir -DestinationPath $portableZip -Force
}

function Main {
    $p = Build-Path
    Copy-Resources $p


    if ($config -eq "Release"){
        $v = Build-Version

        Publish-Self-Contained $p

        Delete-Unused $p $config

        Remove-CreateDumpExe $p $config

        $o = "$p\Output\Packages"
        Validate-Directory $o | Out-Null
        Pack-Squirrel-Installer $p $v $o

        Publish-Portable $o $v
    }
}

if ($PrintPackageVersion) {
    Build-Version
    exit 0
}

Main
