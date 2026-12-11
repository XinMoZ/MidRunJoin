param(
    [string]$GameDir = $(if ($env:STS2_GAME_DIR) { $env:STS2_GAME_DIR } else { 'C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2' }),
    [string]$RuntimeDir = $(if ($env:STS2_TEST_RUNTIME_DIR) { $env:STS2_TEST_RUNTIME_DIR } else { Join-Path (Split-Path $PSScriptRoot) '.build/runtime' }),
    [string]$GuestChar = 'SILENT',
    [int]$PhaseTimeoutSeconds = 150
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$projectRoot = Split-Path $PSScriptRoot
$runId = [guid]::NewGuid().ToString('N').Substring(0, 8)
$workRoot = Join-Path $RuntimeDir "safesync-e2e-$runId"
[void][IO.Directory]::CreateDirectory($workRoot)

Write-Host "=== [SafeSync E2E 1/4] Building MidRunJoin & MidRunJoinSmoke (Release) ==="
dotnet build (Join-Path $projectRoot 'MidRunJoin.csproj') -c Release "-p:GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "MidRunJoin build failed" }
dotnet build (Join-Path $PSScriptRoot 'MidRunJoinSmoke.csproj') -c Release "-p:GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "MidRunJoinSmoke build failed" }
dotnet build (Join-Path $PSScriptRoot 'UnmoddedPeerBot/UnmoddedPeerBot.csproj') -c Release "-p:GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "UnmoddedPeerBot build failed" }

Write-Host "=== [SafeSync E2E 2/4] Staging mods into isolated runtime: $RuntimeDir/mods ==="
$modDest = Join-Path $RuntimeDir 'mods/MidRunJoin'
$smokeDest = Join-Path $RuntimeDir 'mods/MidRunJoinSmoke'
$botDest = Join-Path $RuntimeDir 'mods/UnmoddedPeerBot'
[void][IO.Directory]::CreateDirectory($modDest)
[void][IO.Directory]::CreateDirectory($smokeDest)
[void][IO.Directory]::CreateDirectory($botDest)
Copy-Item -Force (Join-Path $projectRoot 'dist/MidRunJoin/MidRunJoin.dll') $modDest
Copy-Item -Force (Join-Path $projectRoot 'dist/MidRunJoin/MidRunJoin.json') $modDest
Copy-Item -Force (Join-Path $PSScriptRoot 'bin/Release/net9.0/MidRunJoinSmoke.dll') $smokeDest
Copy-Item -Force (Join-Path $PSScriptRoot 'bin/Release/net9.0/MidRunJoinSmoke.json') $smokeDest
Copy-Item -Force (Join-Path $PSScriptRoot 'UnmoddedPeerBot/bin/Release/net9.0/UnmoddedPeerBot.dll') $botDest
Copy-Item -Force (Join-Path $PSScriptRoot 'UnmoddedPeerBot/UnmoddedPeerBot.json') $botDest

$templateSettings = Join-Path $RuntimeDir 'testprofile/SlayTheSpire2/default/1/settings.save'
$exe = Join-Path $RuntimeDir 'SlayTheSpire2.exe'
$pck = Join-Path $GameDir 'SlayTheSpire2.pck'
if (!(Test-Path $exe)) { throw "Missing isolated runtime exe: $exe" }
if (!(Test-Path $pck)) { throw "Missing game pck: $pck" }

function Write-PeerSettings([string]$profileDir, [int]$id, [bool]$disableMidRunJoin) {
    $dest = Join-Path $profileDir "SlayTheSpire2/default/$id"
    [void][IO.Directory]::CreateDirectory($dest)
    $settingsPath = Join-Path $dest 'settings.save'
    if (Test-Path $settingsPath) {
        $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
    } elseif (Test-Path $templateSettings) {
        $settings = Get-Content $templateSettings -Raw | ConvertFrom-Json
    } else {
        $settings = [pscustomobject]@{}
    }
    if ($disableMidRunJoin) {
        $modSettings = @{
            mods_enabled = $true
            mod_list = @(
                @{ id = 'MidRunJoin'; source = 'ModsDirectory'; is_enabled = $false },
                @{ id = 'MidRunJoinSmoke'; source = 'ModsDirectory'; is_enabled = $false }
            )
        }
    } else {
        $modSettings = @{
            mods_enabled = $true
            mod_list = @()
        }
    }
    $settings | Add-Member -NotePropertyName mod_settings -NotePropertyValue $modSettings -Force
    $settings | Add-Member -NotePropertyName seen_ea_disclaimer -NotePropertyValue $true -Force
    $settings | ConvertTo-Json -Depth 12 | Set-Content -Encoding utf8 $settingsPath
}

function Start-Peer([string]$profileDir, [int]$id, [string]$fastmp, [string]$phase, [string]$logName, [bool]$disableMidRunJoin, [Collections.Generic.List[Diagnostics.Process]]$bag) {
    Write-PeerSettings $profileDir $id $disableMidRunJoin
    $log = Join-Path $profileDir $logName
    if (Test-Path $log) { Remove-Item -Force $log }
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.WorkingDirectory = $RuntimeDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.WindowStyle = 'Hidden'
    foreach ($k in 'APPDATA','LOCALAPPDATA','TEMP','TMP') { $psi.Environment[$k] = $profileDir }
    foreach ($a in '--main-pack', $pck, '--headless', '--max-fps', '30', '--log-file', $log,
                   '--force-steam=off', "--fastmp=$fastmp", "--clientId=$id",
                   "--midrunjoin-e2e=$phase", "--midrunjoin-guest-char=$GuestChar") {
        $psi.ArgumentList.Add($a)
    }
    if ($disableMidRunJoin) {
        $psi.ArgumentList.Add('--unmodded-peer-bot=1')
    }
    $proc = [Diagnostics.Process]::Start($psi)
    $bag.Add($proc)
    Write-Host "  Started peer$id ($phase/$fastmp, disableMidRunJoin=$disableMidRunJoin) PID=$($proc.Id) -> $log"
    return @{ Proc = $proc; Log = $log; Id = $id }
}

function Read-Text([string]$path) {
    if (Test-Path $path) { return (Get-Content -LiteralPath $path -Encoding utf8 -Raw) }
    return ''
}

function Wait-ForPort([Diagnostics.Process]$hostProc, [string]$hostLog, [int]$seconds) {
    $deadline = [datetime]::UtcNow.AddSeconds($seconds)
    do {
        if ($hostProc.HasExited) { throw "Host exited early with code $($hostProc.ExitCode). Log: $hostLog" }
        $txt = Read-Text $hostLog
        if ($txt -match '\[MidRunJoinE2E\] FAIL|Exception thrown when calling mod initializer|Assemblies not found|Failed to create host!') {
            throw "Host failed before binding port. Log: $hostLog"
        }
        $owned = netstat -ano -p udp | Select-String "UDP\s+\S+:33771\s+\*:\*\s+$($hostProc.Id)\s*$"
        if ($owned) { return }
        Start-Sleep -Milliseconds 400
    } while ([datetime]::UtcNow -lt $deadline)
    throw "Host did not bind UDP 33771 within ${seconds}s. Log: $hostLog"
}

function Wait-ForLogPattern([hashtable]$peer, [string]$pattern, [string]$label, [int]$seconds) {
    $deadline = [datetime]::UtcNow.AddSeconds($seconds)
    while ([datetime]::UtcNow -lt $deadline) {
        $txt = Read-Text $peer.Log
        if ($txt -match '\[MidRunJoinE2E\] FAIL|Exception thrown when calling mod initializer') {
            throw "$label FAIL on peer$($peer.Id). Log: $($peer.Log)"
        }
        if ($txt -match $pattern) { return }
        if ($peer.Proc.HasExited) {
            throw "$label peer$($peer.Id) exited ($($peer.Proc.ExitCode)) before '$pattern'. Log: $($peer.Log)"
        }
        Start-Sleep -Milliseconds 300
    }
    throw "$label timed out after ${seconds}s waiting for '$pattern'. Log: $($peer.Log)"
}

function Wait-ForMarker([array]$peers, [string]$marker, [string]$label, [int]$seconds) {
    $deadline = [datetime]::UtcNow.AddSeconds($seconds)
    while ([datetime]::UtcNow -lt $deadline) {
        $allPass = $true
        foreach ($p in $peers) {
            $txt = Read-Text $p.Log
            if ($txt -match '\[MidRunJoinE2E\] FAIL|Exception thrown when calling mod initializer') {
                throw "$label FAIL on peer$($p.Id). Log: $($p.Log)"
            }
            if ($txt -notmatch "\[MidRunJoinE2E\] $marker") {
                $allPass = $false
                if ($p.Proc.HasExited) {
                    throw "$label peer$($p.Id) exited ($($p.Proc.ExitCode)) without $marker. Log: $($p.Log)"
                }
            }
        }
        if ($allPass) { return }
        Start-Sleep -Milliseconds 500
    }
    throw "$label timed out after ${seconds}s waiting for $marker. Logs in $workRoot"
}

function Stop-All([Collections.Generic.List[Diagnostics.Process]]$bag) {
    foreach ($p in $bag) {
        try { if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) } } catch {} finally { $p.Dispose() }
    }
    $bag.Clear()
}

$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$peer1Dir = Join-Path $workRoot 'peer1'
$peer2Dir = Join-Path $workRoot 'peer2'
$peer3Dir = Join-Path $workRoot 'peer3'

try {
    Write-Host "=== [SafeSync E2E 3/4] Phase 1: 2P run -> beat 1st monster -> Map checkpoint ==="
    $p1 = Start-Peer $peer1Dir 1 'host_standard' 'phase1' 'phase1.log' $false $children
    Wait-ForPort $p1.Proc $p1.Log 60
    $p2 = Start-Peer $peer2Dir 2 'join' 'phase1' 'phase1.log' $false $children
    Wait-ForMarker @($p1, $p2) 'PHASE1_PASS' 'Phase 1' $PhaseTimeoutSeconds
    Write-Host "  Phase 1 PASS!"
    Stop-All $children
    Start-Sleep -Seconds 1

    Write-Host "=== [SafeSync E2E 4/4] Phase 2 (Mixed-Mod SafeSync): Host(+MidRunJoin) + Existing Peer2(-MidRunJoin,+OtherMod) + Guest3(+MidRunJoin) ==="
    $p1 = Start-Peer $peer1Dir 1 'load' 'safesync_p2' 'safesync_p2.log' $false $children
    Wait-ForPort $p1.Proc $p1.Log 60
    # Existing teammate WITHOUT MidRunJoin joins first so Host downgrades run marker to Safe-Sync (244)
    $p2 = Start-Peer $peer2Dir 2 'join' 'safesync_p2' 'safesync_p2.log' $true $children
    Wait-ForLogPattern $p1 'Existing teammate 2 does not have compatible MidRunJoin' 'SafeSync Peer2 detection' 45
    Write-Host "  Host silently detected existing teammate 2 lacks MidRunJoin (no popup)!"

    $p3 = Start-Peer $peer3Dir 3 'join' 'safesync_p2' 'safesync_p2.log' $false $children
    $allPeers = @($p1, $p2, $p3)
    Wait-ForMarker $allPeers 'PHASE2_PASS' 'SafeSync Phase 2' $PhaseTimeoutSeconds

    # Verify strict zero-desync, RewardSynchronizer sync, and exact cross-peer state parity!
    $hostLog = Read-Text $p1.Log
    $p2Log = Read-Text $p2.Log
    $p3Log = Read-Text $p3.Log

    if ($hostLog -notmatch 'AllJoiningGuestsCompatible=True, AllPeersHaveMidRunJoin=False') {
        throw "Host missing expected 3-flag compatibility log! Log: $($p1.Log)"
    }
    if ($hostLog -notmatch 'EffectiveMode=SafeSync') {
        throw "Host did not enter SafeSync mode! Log: $($p1.Log)"
    }
    if ($hostLog -match 'lacks compatible MidRunJoin') {
        throw "Host unexpectedly triggered missing-mod warning popup for existing teammate! Log: $($p1.Log)"
    }
    if ($p2Log -match '\[MidRunJoin\] Checkpoint lobby enabled') {
        throw "Peer2 unexpectedly loaded MidRunJoin despite is_enabled=false! Log: $($p2.Log)"
    }
    if ($p3Log -notmatch 'SafeSyncRewardRunner opened local NRewardsScreen') {
        throw "Peer3 did not use SafeSyncRewardRunner! Log: $($p3.Log)"
    }
    if ($p3Log -notmatch 'CATCHUP_BELL_REWARDS_OK peer=3 .*cardsClaimed=[1-9]') {
        throw "Peer3 did not claim card reward in SafeSync mode! Log: $($p3.Log)"
    }

    $guestStates = @{}
    foreach ($p in $allPeers) {
        $txt = Read-Text $p.Log
        foreach ($badPattern in @(
            'ArgumentOutOfRangeException',
            'StateDivergence|State diverged|Checksum mismatch|does not match remote checksum',
            'RewardSelectedMessage.*buffer|Handling buffered RewardSelectedMessage',
            'not currently viewing any reward set'
        )) {
            if ($txt -match $badPattern) {
                throw "DESYNC/ERROR matched '$badPattern' on peer$($p.Id)! Log: $($p.Log)"
            }
        }
        foreach ($marker in 'SCALING_OK', 'PLAYED', 'END_TURN_1', 'TURN_2_REACHED', 'REWARDS_OK', 'ROOM_NEXT_ENTERED', 'PHASE2_PASS') {
            if ($txt -notmatch "\[MidRunJoinE2E\] $marker") {
                throw "Missing marker $marker on peer$($p.Id)! Log: $($p.Log)"
            }
        }
        $m = [regex]::Match($txt, '\[MidRunJoinE2E\] GUEST3_STATE peer=\d+ (gold=\d+ deck=\d+ relics=\d+ potions=\d+)')
        if (!$m.Success) {
            throw "Missing GUEST3_STATE on peer$($p.Id)! Log: $($p.Log)"
        }
        $guestStates[$p.Id] = $m.Groups[1].Value
        Write-Host "  peer$($p.Id) observed Guest3 state: $($guestStates[$p.Id])"
    }

    if ($guestStates[1] -ne $guestStates[3] -or $guestStates[2] -ne $guestStates[3]) {
        throw "CROSS-PEER STATE MISMATCH! peer1=($($guestStates[1])) peer2=($($guestStates[2])) peer3=($($guestStates[3]))"
    }

    Write-Host "=== SAFESYNC MIXED-MOD E2E PASSED! (Zero RewardsSetSynchronizer errors, zero StateDivergence, 100% cross-peer state parity: $($guestStates[3])) ==="
} finally {
    Stop-All $children
    Write-Host "Logs saved at: $workRoot"
}
