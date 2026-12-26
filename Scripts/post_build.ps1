param(
    [string]$config = "Release",
    [string]$solution = (Join-Path $PSScriptRoot ".." -Resolve),
    [switch]$PrintPackageVersion
)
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
    $target = "$path\Output\$config"
    $included = Get-ChildItem $target -Filter "*.dll"
    foreach ($i in $included){
        $deleteList = Get-ChildItem $target\Plugins -Include $i -Recurse | Where { $_.VersionInfo.FileVersion -eq $i.VersionInfo.FileVersion -And $_.Name -eq "$i" }
        $deleteList | ForEach-Object{ Write-Host Deleting duplicated $_.Name with version $_.VersionInfo.FileVersion at location $_.Directory.FullName }
        $deleteList | Remove-Item
    }
    Remove-Item -Path $target -Include "*.xml" -Recurse
}

function Remove-CreateDumpExe ($path, $config) {
    $target = "$path\Output\$config"

    $depjson = Get-Content $target\Flow.Launcher.deps.json -raw
    $depjson -replace '(?s)(.createdump.exe": {.*?}.*?\n)\s*', "" | Out-File $target\Flow.Launcher.deps.json -Encoding UTF8
    Remove-Item -Path $target -Include "*createdump.exe" -Recurse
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

    $nupkg = "$output\FlowLauncher.$version.nupkg"
    Write-Host "nupkg path: $nupkg"
    $icon = "$path\Flow.Launcher\Resources\app.ico"
    Write-Host "icon: $icon"
    # Squirrel.com: https://github.com/Squirrel/Squirrel.Windows/issues/369
    New-Alias Squirrel (Get-SquirrelExecutable) -Force
    # why we need Write-Output: https://github.com/Squirrel/Squirrel.Windows/issues/489#issuecomment-156039327
    # directory of releaseDir in squirrel can't be same as directory ($nupkg) in releasify
    $temp = "$output\Temp"

    Squirrel --releasify $nupkg --releaseDir $temp --setupIcon $icon --no-msi | Write-Output
    Move-Item $temp\* $output -Force
    Remove-Item $temp

    $file = "$output\Flow-Launcher-Setup.exe"
    Write-Host "Filename: $file"

    Move-Item "$output\Setup.exe" $file -Force

    Write-Host "End pack squirrel installer"
}

function Publish-Self-Contained ($p) {

    $csproj  = Join-Path "$p" "Flow.Launcher/Flow.Launcher.csproj" -Resolve
    $profile = Join-Path "$p" "Flow.Launcher/Properties/PublishProfiles/Net9.0-SelfContained.pubxml" -Resolve

    # we call dotnet publish on the main project. 
    # The other projects should have been built in Release at this point.
    dotnet publish -c Release $csproj /p:PublishProfile=$profile
}

function Publish-Portable ($outputLocation, $version) {

    & $outputLocation\Flow-Launcher-Setup.exe --silent | Out-Null
    mkdir "$env:LocalAppData\FlowLauncher\app-$version\UserData"
    Compress-Archive -Path $env:LocalAppData\FlowLauncher -DestinationPath $outputLocation\Flow-Launcher-Portable.zip
}

function Main {
    $p = Build-Path
    Copy-Resources $p


    if ($config -eq "Release"){
        $v = Build-Version

        Delete-Unused $p $config

        Publish-Self-Contained $p

        Remove-CreateDumpExe $p $config

        $o = "$p\Output\Packages"
        Validate-Directory $o
        Pack-Squirrel-Installer $p $v $o

        Publish-Portable $o $v
    }
}

if ($PrintPackageVersion) {
    Build-Version
    exit 0
}

Main
