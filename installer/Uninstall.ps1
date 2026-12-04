# PowerWash VR - uninstaller
#
# Removes the mod and the three OpenXR files. MelonLoader stays unless you pass
# -RemoveMelonLoader, because other mods may use it. Your settings in
# UserData\MelonPreferences.cfg are left alone.
#
#   powershell -ExecutionPolicy Bypass -File Uninstall.ps1 [-GamePath "..."] [-RemoveMelonLoader]

param(
    [string] $GamePath = "",
    [switch] $RemoveMelonLoader
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$ExeName = 'PowerWashSimulator.exe'

function Say([string] $Text, [string] $Colour = 'Gray') { Write-Host $Text -ForegroundColor $Colour }

# Found the same way as the installer does: next to this script, one folder
# up, or in any Steam library.
function Find-Game {
    if ($GamePath) { return $GamePath }
    if (Test-Path -LiteralPath (Join-Path $Here $ExeName)) { return $Here }
    $parent = Split-Path -Parent $Here
    if ($parent -and (Test-Path -LiteralPath (Join-Path $parent $ExeName))) { return $parent }

    $steam = $null
    foreach ($key in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam') {
        try {
            $item = Get-ItemProperty -Path $key -ErrorAction Stop
            if ($item.PSObject.Properties['SteamPath']) { $steam = $item.SteamPath }
            elseif ($item.PSObject.Properties['InstallPath']) { $steam = $item.InstallPath }
            if ($steam) { break }
        } catch { }
    }
    if (-not $steam) { return $null }

    $libraries = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path -LiteralPath $vdf) {
        foreach ($line in Get-Content -LiteralPath $vdf) {
            if ($line -match '"path"\s+"([^"]+)"') { $libraries += ($Matches[1] -replace '\\\\', '\') }
        }
    }
    foreach ($library in $libraries) {
        $candidate = Join-Path $library 'steamapps\common\PowerWash Simulator'
        if (Test-Path -LiteralPath (Join-Path $candidate $ExeName)) { return $candidate }
    }
    return $null
}

Say ''
Say 'PowerWash VR uninstaller' 'Cyan'
Say ''

$GamePath = Find-Game
if (-not $GamePath -or -not (Test-Path -LiteralPath (Join-Path $GamePath $ExeName))) {
    Write-Host "PowerWash Simulator was not found. Run again with -GamePath ""<folder that contains $ExeName>""." -ForegroundColor Red
    exit 1
}
$GamePath = (Resolve-Path -LiteralPath $GamePath).Path
Say "Game folder: $GamePath"

if (Get-Process -Name 'PowerWashSimulator' -ErrorAction SilentlyContinue) {
    Write-Host 'Close PowerWash Simulator first.' -ForegroundColor Red
    exit 1
}

$remove = @(
    'Mods\PowerWashVR.dll'
    # Left by an auto-update.
    'Mods\PowerWashVR.dll.old'
    'Mods\PowerWashVR.dll.new'
    # The OpenXR files belong to the game itself and stay.
)
if ($RemoveMelonLoader) { $remove += @('version.dll', 'MelonLoader') }

foreach ($relative in $remove) {
    $path = Join-Path $GamePath $relative
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
        Say "removed $relative"
    }
}

Say 'PowerWash VR removed. The game runs flat again.' 'Cyan'
