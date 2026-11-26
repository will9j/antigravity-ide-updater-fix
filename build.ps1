param([switch]$Offline)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$buildRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot ('artifacts\publish-' + [guid]::NewGuid().ToString('N'))))
if (-not $buildRoot.StartsWith($projectRoot + '\artifacts\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid build destination' }
$savedEnvironment = @{}
foreach ($environmentName in @('DOTNET_GENERATE_ASPNET_CERTIFICATE','DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE','MSBuildEnableWorkloadResolver')) {
    $savedEnvironment[$environmentName] = [Environment]::GetEnvironmentVariable($environmentName, 'Process')
}
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$env:MSBuildEnableWorkloadResolver = 'false'
Push-Location $projectRoot
try {
    New-Item -ItemType Directory -Path $buildRoot -Force | Out-Null
    $buildLock = [IO.File]::Open((Join-Path $projectRoot 'artifacts\build.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $publishArguments = @('publish','src\AgyIdeFixer\AgyIdeFixer.csproj','-c','Release','-r','win-x64','--self-contained','true','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:NuGetAudit=false','-p:UseSharedCompilation=false','--disable-build-servers','--nologo','-o',$buildRoot)
        if ($Offline) { $publishArguments += '--ignore-failed-sources' }
        & dotnet @publishArguments
        if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE); existing dist was preserved" }
        $candidate = Join-Path $buildRoot 'antigravity-ide-updater-fix.exe'
        if (-not (Test-Path -LiteralPath $candidate)) { throw 'Published binary missing' }
        & dotnet run --project 'tests\AgyIdeFixer.Tests\AgyIdeFixer.Tests.csproj' -c Release -p:NuGetAudit=false -p:UseSharedCompilation=false -- $candidate
        if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE); existing dist was preserved" }
        $distRoot = Join-Path $projectRoot 'dist'
        New-Item -ItemType Directory -Path $distRoot -Force | Out-Null
        $release = Join-Path $distRoot 'antigravity-ide-updater-fix.exe'
        if (Test-Path -LiteralPath $release) {
            Copy-Item -LiteralPath $release -Destination (Join-Path $buildRoot 'previous-antigravity-ide-updater-fix.exe')
        }
        $releaseTemporary = Join-Path $distRoot ('antigravity-ide-updater-fix.exe.new-' + $PID)
        [IO.File]::Copy($candidate, $releaseTemporary, $false)
        if (Test-Path -LiteralPath $release) { [IO.File]::Replace($releaseTemporary, $release, (Join-Path $buildRoot 'replaced-antigravity-ide-updater-fix.exe'), $false) }
        else { [IO.File]::Move($releaseTemporary, $release) }
        Get-Item -LiteralPath $release | Select-Object FullName,Length,LastWriteTime | Format-List
        Get-FileHash -LiteralPath $release -Algorithm SHA256 | Format-List
        Write-Host "Verified release: $release" -ForegroundColor Green
    }
    finally { $buildLock.Dispose() }
}
finally {
    Pop-Location
    foreach ($environmentName in $savedEnvironment.Keys) { [Environment]::SetEnvironmentVariable($environmentName, $savedEnvironment[$environmentName], 'Process') }
}
