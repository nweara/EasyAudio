#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Gives Easy Effects for Windows its own virtual audio device pair with custom names.

.DESCRIPTION
    Two modes:

      -Target VBCable      Uses VB-Audio Virtual Cable (free, signed driver) as a dedicated device pair.
                           If the CABLE endpoints are not present yet, the bundled installer is run first
                           (a one-time logon task is registered if a reboot turns out to be required).
                           When present, the playback endpoint ("CABLE Input" or, in newer packs,
                           "Speakers (VB-Audio Virtual Cable)") is renamed to "nigga headphones" and the
                           recording endpoint "CABLE Output" is renamed to "nigga microphone".

      -Target RenameSonar  No installation. Renames SteelSeries Sonar's existing virtual microphone pair:
                           the playback side becomes "nigga headphones", the recording side becomes
                           "nigga microphone". Windows Audio services are restarted briefly.

    Endpoint property keys are protected by Windows (even administrators cannot write them directly), so the
    actual registry rename is executed by a one-shot task running as NT AUTHORITY\SYSTEM, started and awaited
    by this script.

    Usage (elevated PowerShell):
        powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target VBCable
        powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target RenameSonar
#>
[CmdletBinding()]
param(
    [ValidateSet('VBCable', 'RenameSonar', 'TwoBus')]
    [string]$Target = 'VBCable',

    [string]$RenderName = 'nigga headphones',
    [string]$CaptureName = 'nigga microphone',

    # Internal: set when the script is started by the one-time logon task after the VB-Cable reboot.
    [switch]$AfterLogin,

    # Internal: worker mode executed as NT AUTHORITY\SYSTEM (can write the protected endpoint property keys).
    [switch]$Worker
)

$ErrorActionPreference = 'Stop'

$enumRoot = 'HKLM:\SYSTEM\CurrentControlSet\Enum\SWD\MMDEVAPI'
$legacyRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio'
$logonTaskName = 'EasyEffectsWin-RenameVBCable'
$workerTaskName = 'EasyEffectsWin-AudioRenameWorker'
$logPath = Join-Path $PSScriptRoot 'setup-own-audio-device.log'

if (-not $Worker) {
    try {
        Start-Transcript -Path $logPath -Append | Out-Null
    }
    catch {
        # Logging is best-effort.
    }
}

function Get-AudioEndpoints {
    $items = @()

    foreach ($child in Get-ChildItem -Path $enumRoot -ErrorAction SilentlyContinue) {
        $id = $child.PSChildName

        # Audio endpoint instance ids look like {0.0.0.00000000}.{endpoint-guid} (render)
        # and {0.0.1.00000000}.{endpoint-guid} (capture).
        if ($id -match '^\{0\.0\.0\.00000000\}\.') {
            $flow = 'Render'
        }
        elseif ($id -match '^\{0\.0\.1\.00000000\}\.') {
            $flow = 'Capture'
        }
        else {
            continue
        }

        $friendly = $null
        try {
            $friendly = (Get-ItemProperty -Path $child.PSPath -Name FriendlyName -ErrorAction Stop).FriendlyName
        }
        catch {
            continue
        }

        $items += [pscustomobject]@{
            Id       = $id
            Flow     = $flow
            Friendly = [string]$friendly
        }
    }

    return $items
}

function Find-Endpoint {
    param(
        [object[]]$Endpoints,
        [string]$Flow,
        [string]$Pattern
    )

    return @($Endpoints | Where-Object { $_.Flow -eq $Flow -and $_.Friendly -match $Pattern }) | Select-Object -First 1
}

function Find-VBCableEndpoints {
    param([object[]]$Endpoints)

    # Pack46 names the playback endpoint "Speakers (VB-Audio Virtual Cable)"; older packs used
    # "CABLE Input (VB-Audio Virtual Cable)". The recording side is always "CABLE Output (...)".
    $r = Find-Endpoint -Endpoints $Endpoints -Flow 'Render' -Pattern 'CABLE Input|Speakers \(VB-Audio Virtual Cable\)'
    $c = Find-Endpoint -Endpoints $Endpoints -Flow 'Capture' -Pattern 'CABLE Output'

    # A previous (partially completed) run may already have renamed them.
    if (-not $r) {
        $r = Find-Endpoint -Endpoints $Endpoints -Flow 'Render' -Pattern ([regex]::Escape($RenderName))
    }
    if (-not $c) {
        $c = Find-Endpoint -Endpoints $Endpoints -Flow 'Capture' -Pattern ([regex]::Escape($CaptureName))
    }

    return @($r, $c)
}

function Set-EndpointProperties {
    param(
        [string]$KeyPath,
        [string]$NewName
    )

    $propertiesPath = Join-Path $KeyPath 'Properties'
    if (-not (Test-Path -LiteralPath $propertiesPath)) {
        return
    }

    # Standard endpoint property keys:
    #   {a45c254e-df1c-4efd-8020-67d146a850e0},2  -> friendly name (full display name)
    #   {a45c254e-df1c-4efd-8020-67d146a850e0},14 -> device description (short name)
    #   {b3f8fa53-0004-438e-9003-51a46e139bfc},6  -> friendly name used by newer Windows audio stacks
    Set-ItemProperty -LiteralPath $propertiesPath -Name '{a45c254e-df1c-4efd-8020-67d146a850e0},2' -Value $NewName
    Set-ItemProperty -LiteralPath $propertiesPath -Name '{a45c254e-df1c-4efd-8020-67d146a850e0},14' -Value $NewName
    Set-ItemProperty -LiteralPath $propertiesPath -Name '{b3f8fa53-0004-438e-9003-51a46e139bfc},6' -Value $NewName
}

function Rename-Endpoint {
    param(
        [pscustomobject]$Endpoint,
        [string]$NewName
    )

    Write-Host ("Renaming {0} endpoint {1}`n  '{2}' -> '{3}'" -f $Endpoint.Flow, $Endpoint.Id, $Endpoint.Friendly, $NewName)

    $deviceKey = Join-Path $enumRoot $Endpoint.Id
    try {
        Set-ItemProperty -LiteralPath $deviceKey -Name FriendlyName -Value $NewName
    }
    catch {
        Write-Host "  (device key FriendlyName not writable here: $($_.Exception.Message))"
    }

    Set-EndpointProperties -KeyPath $deviceKey -NewName $NewName

    # Windows keeps the authoritative endpoint store under MMDevices. These keys are ACL-protected (even
    # against SYSTEM), so in worker mode we take ownership and grant access before writing.
    $guid = $Endpoint.Id -replace '^\{0\.\d\.\d\.00000000\}\.', ''
    $legacySubKey = "SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\$($Endpoint.Flow)\$guid"
    $legacyKey = "HKLM:\$legacySubKey"
    if (Test-Path -LiteralPath $legacyKey) {
        try {
            if ($Worker) {
                [RegistryAcl]::GrantFullControl($legacySubKey)
                if (Test-Path -LiteralPath "$legacyKey\Properties") {
                    [RegistryAcl]::GrantFullControl("$legacySubKey\Properties")
                }
            }

            Set-ItemProperty -LiteralPath $legacyKey -Name FriendlyName -Value $NewName
            Set-EndpointProperties -KeyPath $legacyKey -NewName $NewName
            Write-Host '  Updated MMDevices store.'
        }
        catch {
            Write-Host "  (legacy MMDevices key update failed: $($_.Exception.Message))"
        }
    }
}

function Restart-AudioServices {
    Write-Host 'Restarting Windows Audio services so the new names are picked up...'
    try {
        Restart-Service -Name AudioEndpointBuilder -Force -ErrorAction Stop
    }
    catch {
        Write-Warning "Automatic audio service restart failed: $($_.Exception.Message)"
        Write-Host 'Please reboot (or restart the "Windows Audio" service manually) to see the new names.'
        return
    }
    Start-Sleep -Seconds 2
}

function Exit-Script {
    param([int]$Code = 0)
    try { Stop-Transcript | Out-Null } catch { }
    exit $Code
}

# ====================================================================================================
# Worker mode: runs as NT AUTHORITY\SYSTEM (has write access to the protected endpoint property keys)
# ====================================================================================================
if ($Worker) {
    try {
        Start-Transcript -Path (Join-Path $PSScriptRoot 'setup-own-audio-device.worker.log') -Append | Out-Null
    }
    catch {
        # Logging is best-effort.
    }

    # Helper to take ownership of protected registry keys and grant full control (needs SYSTEM privileges).
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Security.AccessControl;
using System.Security.Principal;

public static class RegistryAcl
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public LUID Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static void EnablePrivilege(string name)
    {
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        LUID luid;
        if (!LookupPrivilegeValue(null, name, out luid))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
        tp.PrivilegeCount = 1;
        tp.Luid = luid;
        tp.Attributes = 2;

        if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    public static void GrantFullControl(string subKeyPath)
    {
        EnablePrivilege("SeTakeOwnershipPrivilege");
        EnablePrivilege("SeRestorePrivilege");

        using (RegistryKey key = Registry.LocalMachine.OpenSubKey(subKeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership))
        {
            if (key == null)
            {
                throw new InvalidOperationException("Cannot open key for ownership: " + subKeyPath);
            }

            RegistrySecurity ownerSecurity = key.GetAccessControl(AccessControlSections.Owner);
            ownerSecurity.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            key.SetAccessControl(ownerSecurity);
        }

        using (RegistryKey key = Registry.LocalMachine.OpenSubKey(subKeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions))
        {
            if (key == null)
            {
                throw new InvalidOperationException("Cannot open key for permissions: " + subKeyPath);
            }

            RegistrySecurity accessSecurity = key.GetAccessControl(AccessControlSections.Access);
            InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            accessSecurity.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), RegistryRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            accessSecurity.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), RegistryRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            key.SetAccessControl(accessSecurity);
        }
    }
}
'@

    try {
        $endpoints = Get-AudioEndpoints
        Write-Host "Worker: found $($endpoints.Count) audio endpoints."

        if ($Target -eq 'TwoBus') {
            $streamRender = Find-Endpoint -Endpoints $endpoints -Flow 'Render' -Pattern 'nigga headphones|Stream mix'
            $micCapture = Find-Endpoint -Endpoints $endpoints -Flow 'Capture' -Pattern 'nigga microphone|Mic input|nigga mic'
            $xRender = Find-Endpoint -Endpoints $endpoints -Flow 'Render' -Pattern 'CABLE In 16ch|Nigga X'

            if (-not $streamRender -or -not $micCapture -or -not $xRender) {
                Write-Host 'Worker: TwoBus endpoints were not found.'
                Exit-Script 1
            }

            Rename-Endpoint -Endpoint $streamRender -NewName 'Stream mix'
            Rename-Endpoint -Endpoint $micCapture -NewName 'nigga mic'
            Rename-Endpoint -Endpoint $xRender -NewName 'Nigga X'
            Restart-AudioServices
            Exit-Script 0
        }

        if ($Target -eq 'RenameSonar') {
            $render = Find-Endpoint -Endpoints $endpoints -Flow 'Render' -Pattern 'SteelSeries Sonar - Microphone'
            $capture = Find-Endpoint -Endpoints $endpoints -Flow 'Capture' -Pattern 'SteelSeries Sonar - Microphone'
        }
        else {
            $vb = Find-VBCableEndpoints -Endpoints $endpoints
            $render = $vb[0]
            $capture = $vb[1]
        }

        if (-not $render -or -not $capture) {
            Write-Host 'Worker: required endpoints were not found.'
            Exit-Script 1
        }

        Rename-Endpoint -Endpoint $render -NewName $RenderName
        Rename-Endpoint -Endpoint $capture -NewName $CaptureName
        Restart-AudioServices

        try {
            Unregister-ScheduledTask -TaskName $logonTaskName -Confirm:$false -ErrorAction SilentlyContinue
        }
        catch {
            # Cleanup of the one-time task is best-effort.
        }

        Exit-Script 0
    }
    catch {
        Write-Host "Worker error: $($_.Exception.Message)"
        Write-Host $_.ScriptStackTrace
        Exit-Script 1
    }
}

# ====================================================================================================
# Orchestrator mode (elevated administrator)
# ====================================================================================================

# One-time tidy-up after a reboot: if a freshly published build is waiting in dist_new and no EasyEffectsWin
# instance is running, swap it into dist (carrying the saved configuration over).
function Invoke-DistSwap {
    $root = Split-Path -Parent $PSScriptRoot
    $dist = Join-Path $root 'dist'
    $next = Join-Path $root 'dist_new'
    $old = Join-Path $root 'dist_old'

    if (-not (Test-Path -LiteralPath (Join-Path $next 'EasyEffectsWin.dll'))) {
        return
    }

    if (Get-Process -Name EasyEffectsWin -ErrorAction SilentlyContinue) {
        Write-Host 'Dist swap skipped: EasyEffectsWin is running.'
        return
    }

    $oldConfig = Join-Path $dist 'config.json'
    if (Test-Path -LiteralPath $oldConfig) {
        Copy-Item -LiteralPath $oldConfig -Destination (Join-Path $next 'config.json') -Force -ErrorAction SilentlyContinue
    }

    try {
        if (Test-Path -LiteralPath $old) {
            Remove-Item -LiteralPath $old -Recurse -Force -ErrorAction SilentlyContinue
        }

        Rename-Item -LiteralPath $dist -NewName 'dist_old' -ErrorAction Stop
        Rename-Item -LiteralPath $next -NewName 'dist' -ErrorAction Stop
        Start-Sleep -Milliseconds 300
        Remove-Item -LiteralPath $old -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host 'Swapped the updated app build into dist.'
    }
    catch {
        Write-Host "Dist swap skipped: $($_.Exception.Message)"
    }
}

function Invoke-SystemWorker {
    Write-Host 'Running the registry rename as NT AUTHORITY\SYSTEM (endpoint property keys are protected)...'

    $arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$PSCommandPath`" -Target $Target -RenderName `"$RenderName`" -CaptureName `"$CaptureName`" -Worker"
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments
    $principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries

    Register-ScheduledTask -TaskName $workerTaskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $workerTaskName

    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 500
        $task = Get-ScheduledTask -TaskName $workerTaskName -ErrorAction SilentlyContinue
        if ($null -eq $task -or $task.State -ne 'Running') {
            break
        }
    }

    Start-Sleep -Milliseconds 700
    $info = Get-ScheduledTaskInfo -TaskName $workerTaskName -ErrorAction SilentlyContinue
    $code = if ($info) { $info.LastTaskResult } else { -1 }

    Unregister-ScheduledTask -TaskName $workerTaskName -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host "SYSTEM worker exit code: $code"
    return $code
}

if ($AfterLogin) {
    Invoke-DistSwap
}

# ====================================================================================================
# Mode: 2-bus relabel of the existing VB-Cable endpoints (no installation)
#   nigga headphones -> Stream mix, nigga microphone -> Mic input, CABLE In 16ch -> Nigga X
# ====================================================================================================
if ($Target -eq 'TwoBus') {
    $endpoints = Get-AudioEndpoints
    $streamRender = Find-Endpoint -Endpoints $endpoints -Flow 'Render' -Pattern 'nigga headphones|Stream mix'
    $micCapture = Find-Endpoint -Endpoints $endpoints -Flow 'Capture' -Pattern 'nigga microphone|Mic input|nigga mic'
    $xRender = Find-Endpoint -Endpoints $endpoints -Flow 'Render' -Pattern 'CABLE In 16ch|Nigga X'

    if (-not $streamRender -or -not $micCapture -or -not $xRender) {
        Write-Host 'TwoBus endpoints were not found (need Stream mix, nigga mic / Mic input and Nigga X / CABLE In 16ch).'
        Exit-Script 1
    }

    $code = Invoke-SystemWorker
    if ($code -ne 0) {
        Write-Host 'Renaming failed. See the worker exit code above.'
        Exit-Script 1
    }

    Write-Host ''
    Write-Host 'Done. 2-bus layout applied:'
    Write-Host '  Stream mix  (playback)  <- processed mic + apps routed through mic'
    Write-Host '  nigga mic   (recording) <- what games and streams record'
    Write-Host '  Nigga X     (playback)  <- extra cable input endpoint'
    Exit-Script 0
}

# ====================================================================================================
# Mode: rename SteelSeries Sonar's existing virtual microphone pair (no installation)
# ====================================================================================================
if ($Target -eq 'RenameSonar') {
    $endpoints = Get-AudioEndpoints
    $render = Find-Endpoint -Endpoints $endpoints -Flow 'Render' -Pattern 'SteelSeries Sonar - Microphone'
    $capture = Find-Endpoint -Endpoints $endpoints -Flow 'Capture' -Pattern 'SteelSeries Sonar - Microphone'

    if (-not $render -or -not $capture) {
        Write-Host 'SteelSeries Sonar - Microphone endpoints were not found.'
        Exit-Script 1
    }

    $code = Invoke-SystemWorker
    if ($code -ne 0) {
        Write-Host 'Renaming failed. See the worker exit code above.'
        Exit-Script 1
    }

    Write-Host ''
    Write-Host 'Done. In Easy Effects for Windows:'
    Write-Host "  Virtual Microphone Output -> $RenderName"
    Write-Host "  Apps / games microphone   -> $CaptureName"
    Write-Host 'Note: Sonar itself may still feed its own mic into this pair; disable Sonar''s Mic input as before.'
    Exit-Script 0
}

# ====================================================================================================
# Mode: VB-Cable (dedicated device pair, installs driver if missing)
# ====================================================================================================
$endpoints = Get-AudioEndpoints
$vb = Find-VBCableEndpoints -Endpoints $endpoints
$render = $vb[0]
$capture = $vb[1]

if (-not $render -or -not $capture) {
    if ($AfterLogin) {
        Write-Host 'VB-Cable endpoints are still not available after logon. Driver installation may have failed.'
        Exit-Script 1
    }

    $setup = Join-Path $PSScriptRoot 'vbcable\pack46\VBCABLE_Setup_x64.exe'
    if (-not (Test-Path -LiteralPath $setup)) {
        Write-Host "VB-Cable setup not found at $setup"
        Exit-Script 1
    }

    Write-Host 'VB-Cable endpoints not found. Installing the VB-Cable driver silently...'
    $process = Start-Process -FilePath $setup -ArgumentList '-i', '-HiddenInstall' -PassThru -Wait
    Write-Host "VB-Cable installer exit code: $($process.ExitCode)"

    # The endpoints often appear within a few seconds once the audio service loads the new driver.
    for ($attempt = 0; $attempt -lt 8 -and (-not $render -or -not $capture); $attempt++) {
        Start-Sleep -Seconds 2
        $endpoints = Get-AudioEndpoints
        $vb = Find-VBCableEndpoints -Endpoints $endpoints
        $render = $vb[0]
        $capture = $vb[1]
    }

    if (-not $render -or -not $capture) {
        Write-Host 'Reboot required before the VB-Cable endpoints exist.'
        Write-Host 'Registering a one-time logon task so the custom names are applied automatically after reboot...'
        try {
            $arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$PSCommandPath`" -Target VBCable -AfterLogin"
            $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments
            $trigger = New-ScheduledTaskTrigger -AtLogOn
            $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
            Register-ScheduledTask -TaskName $logonTaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
            Write-Host "Registered scheduled task '$logonTaskName' (runs at your next logon)."
        }
        catch {
            Write-Warning "Could not register the logon task: $($_.Exception.Message)"
            Write-Host 'After rebooting, run this script again as administrator:'
            Write-Host '  powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target VBCable'
        }

        Write-Host 'REBOOT_REQUIRED: restart Windows when convenient. The rename is applied automatically at logon.'
        Exit-Script 0
    }

    Write-Host 'VB-Cable endpoints are live. Renaming now...'
}

$code = Invoke-SystemWorker
if ($code -ne 0) {
    Write-Host 'Renaming failed. See the worker exit code above.'
    Exit-Script 1
}

Write-Host ''
Write-Host 'Done. In Easy Effects for Windows:'
Write-Host "  Virtual Microphone Output -> $RenderName"
Write-Host "  Apps / games microphone   -> $CaptureName"
Write-Host 'This device pair is independent from SteelSeries Sonar, so the Sonar double-mic conflict is gone.'
Exit-Script 0
