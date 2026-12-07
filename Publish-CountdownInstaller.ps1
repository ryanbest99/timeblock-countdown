#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*)?\z')]
    [string]$Version,

    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$UpdateSource,

    [string]$OutputDirectory,

    [ValidatePattern('\A[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?\z')]
    [string]$PackId = 'CountdownDesktop',

    [string]$Shortcuts = 'Desktop,StartMenuRoot',
    [string]$DotNet = 'dotnet',
    [string]$Vpk = 'vpk',
    [string]$PackageSource
)

$ErrorActionPreference = 'Stop'

if ($PackId -ieq 'TimeBlockCountdown') {
    throw 'The PackId must differ from the existing TimeBlockCountdown schedule data directory.'
}

$source = $UpdateSource.Trim()
if ($source -match '[\r\n]') {
    throw 'The update source must be a single line.'
}
if ($source -notmatch '\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9._-]+\z') {
    if ($source -notmatch '\A[A-Za-z]:[\\/]') {
        throw 'Use https://github.com/OWNER/REPO or an absolute Windows directory as the update source.'
    }
    $source = [IO.Path]::GetFullPath($source)
} elseif (($source -split '/')[-1] -in '.', '..') {
    throw 'Use https://github.com/OWNER/REPO as the update source.'
}

$null = Get-Command -Name $DotNet -CommandType Application
$null = Get-Command -Name $Vpk -CommandType Application

$project = Join-Path $PSScriptRoot 'Countdown\Countdown.csproj'
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $PSScriptRoot (Join-Path 'Countdown\bin\installer' $PackId)
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[IO.Directory]::CreateDirectory($destination) | Out-Null

$tempRoot = Get-Item -LiteralPath ([IO.Path]::GetTempPath())
$stagingName = 'Countdown-installer-' + [Guid]::NewGuid().ToString('N')
$staging = New-Item -ItemType Directory -Path (Join-Path $tempRoot.FullName $stagingName)

try {
    $publishArguments = @('publish', $project, '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '--nologo', '--disable-build-servers', '-o', $staging.FullName,
        "-p:Version=$Version")
    if ($PackageSource) {
        $publishArguments += @('--source', $PackageSource)
    }

    & $DotNet @publishArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Countdown publish failed with exit code $LASTEXITCODE."
    }

    $executable = Join-Path $staging.FullName 'Countdown.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
        throw "The published executable is missing: $executable"
    }

    $sourceFile = Join-Path $staging.FullName 'update-source.txt'
    [IO.File]::WriteAllText($sourceFile, $source + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))

    $packArguments = @('pack', '--skip-updates', '--packId', $PackId, '--packTitle', 'Countdown',
        '--packVersion', $Version, '--packDir', $staging.FullName, '--mainExe', 'Countdown.exe',
        '--runtime', 'win-x64', '--channel', 'win', '--outputDir', $destination,
        '--shortcuts', $Shortcuts, '--noPortable')
    & $Vpk @packArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Velopack packaging failed with exit code $LASTEXITCODE."
    }

    $setup = Get-ChildItem -LiteralPath $destination -File -Filter "$PackId*-Setup.exe"
    $package = Get-ChildItem -LiteralPath $destination -File -Filter "$PackId*-$Version-full.nupkg"
    $index = Join-Path $destination 'releases.win.json'
    if (@($setup).Count -ne 1 -or @($package).Count -ne 1 -or -not (Test-Path -LiteralPath $index -PathType Leaf)) {
        throw "Velopack did not produce the expected installer and update files in $destination."
    }

    Write-Output "Installer: $($setup.FullName)"
    Write-Output "Full update package: $($package.FullName)"
    Write-Output "Update index: $index"
} finally {
    $temporary = Get-Item -LiteralPath $staging.FullName -Force -ErrorAction SilentlyContinue
    $tempRootPath = $tempRoot.FullName.TrimEnd([char[]]@('\', '/'))
    if ($temporary -and $temporary.PSIsContainer -and $temporary.Parent.FullName.TrimEnd([char[]]@('\', '/')) -ieq $tempRootPath -and
        $temporary.Name -ceq $stagingName -and -not ($temporary.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $temporary.FullName -Recurse -Force
    }
}
