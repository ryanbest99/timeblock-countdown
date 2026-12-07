#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$PackageSource
)

$ErrorActionPreference = 'Stop'
$desktop = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
if (-not $desktop -or -not (Test-Path -LiteralPath $desktop -PathType Container)) {
    throw 'The Windows Desktop folder could not be found.'
}

$binDirectory = Join-Path $PSScriptRoot 'Countdown\bin'
$publishRoot = Join-Path $binDirectory 'releases'
$shortcutPath = Join-Path $desktop 'Countdown.lnk'
$project = Join-Path $PSScriptRoot 'Countdown\Countdown.csproj'
[IO.Directory]::CreateDirectory($publishRoot) | Out-Null
$lockPath = Join-Path $publishRoot '.publish.lock'
$publishLock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
$stagedPath = $null

try {
    $shell = New-Object -ComObject WScript.Shell
    $releaseTime = [DateTime]::UtcNow
    if (Test-Path -LiteralPath $shortcutPath) {
        $previousTarget = [string]$shell.CreateShortcut($shortcutPath).TargetPath
        $binPrefix = $binDirectory + [IO.Path]::DirectorySeparatorChar
        if (-not $previousTarget.StartsWith($binPrefix, [StringComparison]::OrdinalIgnoreCase) -or
            [IO.Path]::GetFileName($previousTarget) -ne 'Countdown.exe') {
            throw "This shortcut already points outside this project's Countdown build: $shortcutPath"
        }

        $previousFolder = [IO.Path]::GetDirectoryName($previousTarget)
        $previousName = [IO.Path]::GetFileName($previousFolder)
        $previousTime = [DateTime]::MinValue
        if ([IO.Path]::GetDirectoryName($previousFolder) -eq $publishRoot -and
            $previousName -match '^([0-9]{8}-[0-9]{6})-[0-9a-f]{8}$' -and
            [DateTime]::TryParseExact($Matches[1], 'yyyyMMdd-HHmmss', [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal,
                [ref]$previousTime) -and $releaseTime -lt $previousTime.AddSeconds(1)) {
            $releaseTime = $previousTime.AddSeconds(1)
        }
    }

    $releaseId = $releaseTime.ToString('yyyyMMdd-HHmmss', [Globalization.CultureInfo]::InvariantCulture) +
        '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $destination = Join-Path $publishRoot $releaseId
    $publishArguments = @('publish', $project, '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '--nologo', '--disable-build-servers', '-o', $destination)
    if ($PackageSource) {
        $publishArguments += @('--source', $PackageSource)
    }

    & $DotNet @publishArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Countdown publish failed with exit code $LASTEXITCODE."
    }

    $executable = Join-Path $destination 'Countdown.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
        throw "The published executable is missing: $executable"
    }

    $stagedPath = Join-Path $desktop ("Countdown." + [Guid]::NewGuid().ToString('N') + ".lnk")
    $shortcut = $shell.CreateShortcut($stagedPath)
    $shortcut.TargetPath = $executable
    $shortcut.Arguments = '--desktop-shortcut'
    $shortcut.WorkingDirectory = $destination
    $shortcut.Description = 'Countdown'
    $shortcut.Save()
    $savedShortcut = $shell.CreateShortcut($stagedPath)
    if ($savedShortcut.TargetPath -ne $executable -or $savedShortcut.Arguments -ne '--desktop-shortcut') {
        throw 'The new shortcut target or arguments could not be verified.'
    }

    if ([IO.File]::Exists($shortcutPath)) {
        [IO.File]::Replace($stagedPath, $shortcutPath, [NullString]::Value)
    } else {
        [IO.File]::Move($stagedPath, $shortcutPath)
    }

    Write-Output "Desktop shortcut: $shortcutPath"
    Write-Output "Published executable: $executable"
} finally {
    try {
        if ($stagedPath -and [IO.File]::Exists($stagedPath)) {
            [IO.File]::Delete($stagedPath)
        }
    } finally {
        $publishLock.Dispose()
    }
}
