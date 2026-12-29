<#
.SYNOPSIS
    Builds clean single-file green portable packages for Lu-memo (Windows x64):
      - Standalone (self-contained, zero .NET runtime required — for GitHub Releases)
      - Lite (framework-dependent, ultra-tiny ~1 MB — for machines with .NET 10 Desktop Runtime)
#>
param(
    [ValidateSet("Standalone", "Lite", "All")]
    [string]$Mode = "Standalone",
    [string]$DotnetExe = "dotnet"
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path "$PSScriptRoot\..").Path
$PublishRoot = Join-Path $RepoRoot "publish"
New-Item -ItemType Directory -Force -Path $PublishRoot | Out-Null

function Build-Package([string]$Name, [bool]$SelfContained) {
    $stageApp = Join-Path $PublishRoot "_stage-app-$Name"
    $stageCli = Join-Path $PublishRoot "_stage-cli-$Name"
    $outDir   = Join-Path $PublishRoot "LuMemo-win-x64-$Name"
    $outZip   = Join-Path $PublishRoot "LuMemo-win-x64-$Name.zip"

    Remove-Item $stageApp, $stageCli, $outDir, $outZip -Recurse -Force -ErrorAction SilentlyContinue

    $commonArgs = @(
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", $(if ($SelfContained) { "true" } else { "false" }),
        "-p:PublishSingleFile=true",
        "-p:DebugType=none",
        "-p:DebugSymbols=false"
    )
    if ($SelfContained) {
        $commonArgs += "-p:PublishReadyToRun=true"
        $commonArgs += "-p:IncludeNativeLibrariesForSelfExtract=true"
        $commonArgs += "-p:EnableCompressionInSingleFile=true"
    }

    & $DotnetExe publish (Join-Path $RepoRoot "src\LuMemo.App\LuMemo.App.csproj") @commonArgs -o $stageApp
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish LuMemo.App ($Name)" }

    & $DotnetExe publish (Join-Path $RepoRoot "src\LuMemo.Cli\LuMemo.Cli.csproj") @commonArgs -o $stageCli
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish LuMemo.Cli ($Name)" }

    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    Copy-Item (Join-Path $stageApp "LuMemo.exe") $outDir -Force
    Copy-Item (Join-Path $stageCli "lumemo-cli.exe") $outDir -Force
    Copy-Item (Join-Path $RepoRoot "README.md"), (Join-Path $RepoRoot "LICENSE") $outDir -Force

    Compress-Archive -Path (Join-Path $outDir "*") -DestinationPath $outZip -CompressionLevel Optimal
    Remove-Item $stageApp, $stageCli -Recurse -Force -ErrorAction SilentlyContinue

    $exeMb = [Math]::Round((Get-Item (Join-Path $outDir "LuMemo.exe")).Length / 1MB, 2)
    $cliMb = [Math]::Round((Get-Item (Join-Path $outDir "lumemo-cli.exe")).Length / 1MB, 2)
    $zipMb = [Math]::Round((Get-Item $outZip).Length / 1MB, 2)
    Write-Output "Built [$Name]: LuMemo.exe=${exeMb} MB, lumemo-cli.exe=${cliMb} MB, zip=${zipMb} MB -> $outZip"
}

if ($Mode -eq "Standalone" -or $Mode -eq "All") { Build-Package -Name "standalone" -SelfContained $true }
if ($Mode -eq "Lite" -or $Mode -eq "All")       { Build-Package -Name "lite"       -SelfContained $false }
