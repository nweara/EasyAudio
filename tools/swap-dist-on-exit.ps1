# Waits for the previously running EasyEffectsWin.exe (pid passed as first argument) to exit, then swaps
# the freshly published build from dist_new into dist and removes the old folder. Best-effort helper.
param([int]$OldPid)

$root = 'C:\Users\deser\Projects\EasyEffectsWin'
$dist = Join-Path $root 'dist'
$next = Join-Path $root 'dist_new'
$old = Join-Path $root 'dist_old'

try {
    Wait-Process -Id $OldPid -Timeout 14400 -ErrorAction Stop
}
catch {
    exit 0
}

# Give the old process a moment to release its files, but bail out if another instance (perhaps the user
# launching the old build again) is running.
Start-Sleep -Milliseconds 400
if (Get-Process -Name EasyEffectsWin -ErrorAction SilentlyContinue) {
    exit 0
}

if (-not (Test-Path -LiteralPath (Join-Path $next 'EasyEffectsWin.dll'))) {
    exit 0
}

# The old instance saves its settings on exit; carry that config over to the new build before swapping,
# switching the output device to the newly named "nigga headphones" endpoint.
$oldConfig = Join-Path $dist 'config.json'
if (Test-Path -LiteralPath $oldConfig) {
    try {
        $cfg = Get-Content -LiteralPath $oldConfig -Raw | ConvertFrom-Json
        $cfg.outputDevice = 'nigga headphones'
        $cfg | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $next 'config.json') -Encoding UTF8
    }
    catch {
        # Keep the new build's own config.json unchanged.
    }
}

try {
    if (Test-Path -LiteralPath $old) {
        Remove-Item -LiteralPath $old -Recurse -Force -ErrorAction SilentlyContinue
    }

    Rename-Item -LiteralPath $dist -NewName 'dist_old' -ErrorAction Stop
    Rename-Item -LiteralPath $next -NewName 'dist' -ErrorAction Stop

    Start-Sleep -Milliseconds 300
    Remove-Item -LiteralPath $old -Recurse -Force -ErrorAction SilentlyContinue
}
catch {
    # Leave dist_new in place; nothing is lost.
    exit 0
}
