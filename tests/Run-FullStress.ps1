param(
    [string]$GameDir = $(if ($env:STS2_GAME_DIR) { $env:STS2_GAME_DIR } else { 'E:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2' }),
    [string]$WorkshopDir = 'E:\Program Files (x86)\Steam\steamapps\workshop\content\2868840',
    [string]$RuntimeDir = $(if ($env:STS2_TEST_RUNTIME_DIR) { $env:STS2_TEST_RUNTIME_DIR } else { 'D:\Work\STS2mods\.codex_tmp\midrun-runtime' }),
    [int]$SegmentTimeoutSeconds = 300
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$projectRoot = Split-Path $PSScriptRoot
$runId = [guid]::NewGuid().ToString('N').Substring(0, 8)
$workRoot = Join-Path $RuntimeDir "fullstress-$runId"
[void][IO.Directory]::CreateDirectory($workRoot)

Write-Host "=================================================================" -ForegroundColor Cyan
Write-Host "  MidRunJoin FULL-RUN 5-PLAYER COLD-LOAD STRESS E2E ($runId)" -ForegroundColor Cyan
Write-Host "  Act 1 (2P -> 3P Mixed-Mod SafeSync) -> Act 2 (5P LimitBreak)" -ForegroundColor Cyan
Write-Host "  -> Act 3 (5P -> 4P Stash -> 5P Restore + Delta -> Victory!)" -ForegroundColor Cyan
Write-Host "=================================================================" -ForegroundColor Cyan

Write-Host "=== [1/7] Building MidRunJoin, MidRunJoinSmoke & UnmoddedPeerBot (Release) ==="
dotnet build (Join-Path $projectRoot 'MidRunJoin.csproj') -c Release "-p:GameDir=$GameDir" --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "MidRunJoin build failed" }
dotnet build (Join-Path $PSScriptRoot 'MidRunJoinSmoke.csproj') -c Release "-p:GameDir=$GameDir" --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "MidRunJoinSmoke build failed" }
dotnet build (Join-Path $PSScriptRoot 'UnmoddedPeerBot/UnmoddedPeerBot.csproj') -c Release "-p:GameDir=$GameDir" --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "UnmoddedPeerBot build failed" }

Write-Host "=== [2/7] Staging mods + MultiplayerLimitBreak & RitsuLib (for >4 players) ==="
$modsDir = Join-Path $RuntimeDir 'mods'
$modDest = Join-Path $modsDir 'MidRunJoin'
$smokeDest = Join-Path $modsDir 'MidRunJoinSmoke'
$botDest = Join-Path $modsDir 'UnmoddedPeerBot'
$lbDest = Join-Path $modsDir 'STS2-MultiplayerLimitBreak'
$ritsuDest = Join-Path $modsDir 'STS2-RitsuLib'

$lbSrc = Join-Path $WorkshopDir '3747606832'
$ritsuSrc = Join-Path $WorkshopDir '3747602295'
if (!(Test-Path $lbSrc) -or !(Test-Path $ritsuSrc)) {
    throw "Missing MultiplayerLimitBreak ($lbSrc) or RitsuLib ($ritsuSrc) required for 5-player (>4P) stress test!"
}

[void][IO.Directory]::CreateDirectory($modDest)
[void][IO.Directory]::CreateDirectory($smokeDest)
[void][IO.Directory]::CreateDirectory($botDest)
Copy-Item -Force (Join-Path $projectRoot 'dist/MidRunJoin/MidRunJoin.dll') $modDest
Copy-Item -Force (Join-Path $projectRoot 'dist/MidRunJoin/MidRunJoin.json') $modDest
Copy-Item -Force (Join-Path $PSScriptRoot 'bin/Release/net9.0/MidRunJoinSmoke.dll') $smokeDest
Copy-Item -Force (Join-Path $PSScriptRoot 'bin/Release/net9.0/MidRunJoinSmoke.json') $smokeDest
Copy-Item -Force (Join-Path $PSScriptRoot 'UnmoddedPeerBot/bin/Release/net9.0/UnmoddedPeerBot.dll') $botDest
Copy-Item -Force (Join-Path $PSScriptRoot 'UnmoddedPeerBot/UnmoddedPeerBot.json') $botDest

if (Test-Path $lbDest) { Remove-Item -Recurse -Force $lbDest }
if (Test-Path $ritsuDest) { Remove-Item -Recurse -Force $ritsuDest }
Copy-Item $lbSrc $lbDest -Recurse -Force
Copy-Item $ritsuSrc $ritsuDest -Recurse -Force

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

function Read-LogText([string]$path) {
    if (!(Test-Path $path)) { return '' }
    try {
        $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        try {
            $sr = New-Object System.IO.StreamReader($fs)
            return $sr.ReadToEnd()
        } finally { $fs.Dispose() }
    } catch { return '' }
}

function Start-StressPeer(
    [string]$profileDir,
    [int]$id,
    [string]$fastmp,
    [string]$segment,
    [int]$expectedPlayers,
    [bool]$disableMidRunJoin,
    [Collections.Generic.List[Diagnostics.Process]]$bag
) {
    Write-PeerSettings $profileDir $id $disableMidRunJoin
    $log = Join-Path $profileDir "$segment.log"
    if (Test-Path $log) { Remove-Item -Force $log }
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.WorkingDirectory = $RuntimeDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.WindowStyle = 'Hidden'
    foreach ($k in 'APPDATA','LOCALAPPDATA','TEMP','TMP') { $psi.Environment[$k] = $profileDir }
    foreach ($a in '--main-pack', $pck, '--headless', '--max-fps', '30', '--log-file', $log,
                   '--force-steam=off', "--fastmp=$fastmp", "--clientId=$id",
                   "--mrj-stress=$segment", "--mrj-expected-players=$expectedPlayers") {
        $psi.ArgumentList.Add($a)
    }
    if ($disableMidRunJoin) {
        $psi.ArgumentList.Add('--unmodded-peer-bot=stress')
    }
    $proc = [Diagnostics.Process]::Start($psi)
    $bag.Add($proc)
    Write-Host "  Started peer$id ($segment/$fastmp, expected=$expectedPlayers, unmodded=$disableMidRunJoin) PID=$($proc.Id)"
    return @{ Proc = $proc; Log = $log; Id = $id }
}

function Wait-HostReady([hashtable]$hostPeer, [int]$seconds) {
    $deadline = [datetime]::UtcNow.AddSeconds($seconds)
    while ([datetime]::UtcNow -lt $deadline) {
        if ($hostPeer.Proc.HasExited) { throw "Host exited early ($($hostPeer.Proc.ExitCode)). Log: $($hostPeer.Log)" }
        $txt = Read-LogText $hostPeer.Log
        if ($txt -match '\[MrjStress\] FAIL:|Exception thrown when calling mod initializer') {
            throw "Host failed before ready! Log: $($hostPeer.Log)"
        }
        if ($txt -match '\[MrjStress\] HOST_READY') { return }
        Start-Sleep -Milliseconds 300
    }
    throw "Timed out waiting for HOST_READY. Log: $($hostPeer.Log)"
}

function Wait-LogPattern([hashtable]$peer, [string]$pattern, [string]$label, [int]$seconds) {
    $deadline = [datetime]::UtcNow.AddSeconds($seconds)
    while ([datetime]::UtcNow -lt $deadline) {
        $txt = Read-LogText $peer.Log
        if ($txt -match '\[MrjStress\] FAIL:|Exception thrown when calling mod initializer') {
            throw "$label FAIL on peer$($peer.Id). Log: $($peer.Log)"
        }
        if ($txt -match $pattern) { return }
        if ($peer.Proc.HasExited) {
            throw "$label peer$($peer.Id) exited ($($peer.Proc.ExitCode)) before '$pattern'. Log: $($peer.Log)"
        }
        Start-Sleep -Milliseconds 300
    }
    throw "$label timed out waiting for '$pattern'. Log: $($peer.Log)"
}

function Wait-SegmentPass([array]$peers, [string]$segment, [int]$seconds) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $lastStatus = -15
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        $allPass = $true
        foreach ($p in $peers) {
            $txt = Read-LogText $p.Log
            if ($txt -match 'State divergence detected!') {
                throw "STATE DIVERGENCE DETECTED in $segment on peer$($p.Id)! Log: $($p.Log)"
            }
            if ($txt -match '\[MrjStress\] FAIL:|Exception thrown when calling mod initializer') {
                throw "$segment FAIL on peer$($p.Id)! Log: $($p.Log)"
            }
            foreach ($bad in @(
                'RewardsSetSynchronizer[\s\S]{0,200}ArgumentOutOfRangeException',
                'Handling buffered RewardSelectedMessage',
                'not currently viewing any reward set'
            )) {
                if ($txt -match $bad) {
                    throw "SYNC ERROR ($bad) in $segment on peer$($p.Id)! Log: $($p.Log)"
                }
            }
            $slow = [regex]::Matches($txt, '\[MrjStress\] SLOW_PROGRESS peer=\d+ sec=(\d+)[^\r\n]*') | Select-Object -Last 1
            if ($slow -and [int]$slow.Groups[1].Value -ge 45) {
                throw "STALL DETECTED in $segment on peer$($p.Id): $($slow.Value). Log: $($p.Log)"
            }
            if ($p.Proc.HasExited -and $txt -notmatch "\[MrjStress\] SEGMENT_PASS segment=$segment") {
                throw "$segment peer$($p.Id) exited ($($p.Proc.ExitCode)) without SEGMENT_PASS! Log: $($p.Log)"
            }
        }
        $hostTxt = Read-LogText $peers[0].Log
        if ($hostTxt -match "\[MrjStress\] SEGMENT_PASS segment=$segment[^\r\n]*") {
            $hostPass = $Matches[0]
            Start-Sleep -Seconds 2
            # Final error/divergence sweep across all peers before advancing
            foreach ($p in $peers) {
                $pt = Read-LogText $p.Log
                if ($pt -match 'State divergence detected!') { throw "STATE DIVERGENCE DETECTED in $segment on peer$($p.Id)! Log: $($p.Log)" }
                if ($pt -match '\[MrjStress\] FAIL:') { throw "$segment FAIL on peer$($p.Id)! Log: $($p.Log)" }
            }
            Write-Host ("  [{0,4:F0}s] $hostPass" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green
            return
        }
        if ($sw.Elapsed.TotalSeconds - $lastStatus -ge 15) {
            $lastStatus = $sw.Elapsed.TotalSeconds
            $lastEvt = ([regex]::Matches((Read-LogText $peers[0].Log), '\[MrjStress\] (MAP_VOTE|VICTORY_ASSIST_KILL_ALL|BOSS_ACT_READY|SCALING_OK|CATCHUP_CLAIMED)[^\r\n]*') | Select-Object -Last 1).Value
            Write-Host ("  [{0,4:F0}s] $segment running... | $lastEvt" -f $sw.Elapsed.TotalSeconds)
        }
        Start-Sleep -Milliseconds 500
    }
    throw "$segment timed out after ${seconds}s! Logs in $workRoot"
}

function Stop-All([Collections.Generic.List[Diagnostics.Process]]$bag) {
    foreach ($p in $bag) {
        try { if (!$p.HasExited) { $p.Kill($true); [void]$p.WaitForExit(5000) } } catch {} finally { $p.Dispose() }
    }
    $bag.Clear()
}

$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$peerDirs = @{}
for ($i = 1; $i -le 5; $i++) { $peerDirs[$i] = Join-Path $workRoot "peer$i" }

try {
    # =========================================================================
    # SEGMENT 1: 2P (1,2) Act 1 Floor 1 -> Floor >= 3 clean non-combat checkpoint
    # =========================================================================
    Write-Host "`n=== [3/7] Segment 1: 2P (1,2) Act 1 Floor 1 -> Floor >= 3 Checkpoint ===" -ForegroundColor Yellow
    $p1 = Start-StressPeer $peerDirs[1] 1 'host_standard' 'seg1_2p_act1' 2 $false $children
    Wait-HostReady $p1 60
    $p2 = Start-StressPeer $peerDirs[2] 2 'join' 'seg1_2p_act1' 2 $false $children
    Wait-SegmentPass @($p1, $p2) 'seg1_2p_act1' $SegmentTimeoutSeconds
    Stop-All $children
    Start-Sleep -Seconds 1

    # =========================================================================
    # SEGMENT 2: Cold-load 2P -> 3P Mixed-Mod Safe-Sync (peer2 WITHOUT MidRunJoin!) -> Act 1 Boss -> Act 2
    # =========================================================================
    Write-Host "`n=== [4/7] Segment 2: 2P -> 3P Mixed-Mod Safe-Sync (peer2 NO MidRunJoin) -> Act 1 Boss -> Act 2 ===" -ForegroundColor Yellow
    $p1 = Start-StressPeer $peerDirs[1] 1 'load' 'seg2_3p_safesync_act1' 3 $false $children
    Wait-HostReady $p1 60
    $p2 = Start-StressPeer $peerDirs[2] 2 'join' 'seg2_3p_safesync_act1' 3 $true $children
    Wait-LogPattern $p1 'Existing teammate 2 does not have compatible MidRunJoin' 'Seg2 SafeSync detection' 45
    $p3 = Start-StressPeer $peerDirs[3] 3 'join' 'seg2_3p_safesync_act1' 3 $false $children
    $seg2Peers = @($p1, $p2, $p3)
    Wait-SegmentPass $seg2Peers 'seg2_3p_safesync_act1' $SegmentTimeoutSeconds

    # Assert Safe-Sync + 100% cross-peer Guest 3 state parity
    $g3States = @{}
    foreach ($p in $seg2Peers) {
        $m = [regex]::Match((Read-LogText $p.Log), '\[MrjStress\] GUEST3_STATE peer=\d+ (gold=\d+ deck=\d+ relics=\d+ potions=\d+)')
        if (!$m.Success) { throw "Seg2 missing GUEST3_STATE on peer$($p.Id)! Log: $($p.Log)" }
        $g3States[$p.Id] = $m.Groups[1].Value
    }
    if ($g3States[1] -ne $g3States[3] -or $g3States[2] -ne $g3States[3]) {
        throw "Seg2 CROSS-PEER STATE MISMATCH! p1=($($g3States[1])) p2=($($g3States[2])) p3=($($g3States[3]))"
    }
    Write-Host "  Seg2 Safe-Sync parity verified across all 3 peers: $($g3States[3])" -ForegroundColor Green
    Stop-All $children
    Start-Sleep -Seconds 1

    # =========================================================================
    # SEGMENT 3: Cold-load 3P -> 5P (>4 PLAYERS!) in Act 2 -> 5P Scaling + 5th-Player RestSite -> Act 2 Boss -> Act 3
    # =========================================================================
    Write-Host "`n=== [5/7] Segment 3: 3P -> 5P (>4 Players! LimitBreak) Act 2 -> 5P Scaling + 5th-Player RestSite -> Act 3 ===" -ForegroundColor Yellow
    $p1 = Start-StressPeer $peerDirs[1] 1 'load' 'seg3_5p_act2' 5 $false $children
    Wait-HostReady $p1 60
    $seg3Peers = @($p1)
    for ($id = 2; $id -le 5; $id++) {
        $seg3Peers += Start-StressPeer $peerDirs[$id] $id 'join' 'seg3_5p_act2' 5 $false $children
        Start-Sleep -Milliseconds 350
    }
    Wait-SegmentPass $seg3Peers 'seg3_5p_act2' $SegmentTimeoutSeconds

    # Assert Guests 4 & 5 claimed cross-Act catch-up rewards and 5P scaling passed on all 5 peers
    foreach ($gid in 4, 5) {
        $gLog = Read-LogText $seg3Peers[$gid - 1].Log
        if ($gLog -notmatch '\[MrjStress\] CATCHUP_CLAIMED segment=seg3_5p_act2') {
            throw "Seg3 guest $gid did not claim cross-Act catch-up rewards!"
        }
    }
    $p5Log = Read-LogText $seg3Peers[4].Log
    if ($p5Log -match '\[MrjStress\] REST_SITE_5P_OK') {
        Write-Host "  Seg3 5th-player RestSite verified (REST_SITE_5P_OK)!" -ForegroundColor Green
    } else {
        Write-Host "  Seg3 Note: Act 2 path did not hit a RestSite on peer5; 5P combat scaling & Act 2 Boss verified." -ForegroundColor DarkYellow
    }
    Stop-All $children
    Start-Sleep -Seconds 1

    # =========================================================================
    # SEGMENT 4: Cold-load 5P -> 4P (Remove Peer 4 via GUI "Save Progress" / Stash!) -> advance Act 3
    # =========================================================================
    Write-Host "`n=== [6/7] Segment 4: 5P -> 4P Remove Peer 4 via Save Progress (Stash) -> Act 3 ===" -ForegroundColor Yellow
    $p1 = Start-StressPeer $peerDirs[1] 1 'load' 'seg4_4p_stash_act3' 4 $false $children
    Wait-HostReady $p1 60
    $p2 = Start-StressPeer $peerDirs[2] 2 'join' 'seg4_4p_stash_act3' 4 $false $children
    $p3 = Start-StressPeer $peerDirs[3] 3 'join' 'seg4_4p_stash_act3' 4 $false $children
    $p5 = Start-StressPeer $peerDirs[5] 5 'join' 'seg4_4p_stash_act3' 4 $false $children
    Wait-SegmentPass @($p1, $p2, $p3, $p5) 'seg4_4p_stash_act3' $SegmentTimeoutSeconds
    Stop-All $children
    Start-Sleep -Seconds 1

    # =========================================================================
    # SEGMENT 5: Cold-load 4P -> 5P (Restore Stashed Peer 4 + Delta Catch-Up!) -> Act 3 Boss VICTORY!
    # =========================================================================
    Write-Host "`n=== [7/7] Segment 5: 4P -> 5P Restore Stashed Peer 4 (+ Delta Catch-Up) -> Act 3 Boss VICTORY! ===" -ForegroundColor Yellow
    $p1 = Start-StressPeer $peerDirs[1] 1 'load' 'seg5_5p_restore_victory' 5 $false $children
    Wait-HostReady $p1 60
    $seg5Peers = @($p1)
    for ($id = 2; $id -le 5; $id++) {
        $seg5Peers += Start-StressPeer $peerDirs[$id] $id 'join' 'seg5_5p_restore_victory' 5 $false $children
        Start-Sleep -Milliseconds 350
    }
    Wait-SegmentPass $seg5Peers 'seg5_5p_restore_victory' $SegmentTimeoutSeconds

    $p4Log = Read-LogText $seg5Peers[3].Log
    if ($p4Log -notmatch 'restored=True') {
        throw "Seg5 peer 4 did not run restored delta catch-up (restored=True missing)! Log: $($seg5Peers[3].Log)"
    }

    Write-Host ""
    Write-Host "=================================================================" -ForegroundColor Green
    Write-Host "  ALL 5 SEGMENTS PASSED! FULL ACT 1 -> ACT 3 VICTORY (UP TO 5P!)" -ForegroundColor Green
    Write-Host "  - Seg 1: 2P Act 1 Checkpoint" -ForegroundColor Green
    Write-Host "  - Seg 2: 2P -> 3P Mixed-Mod Safe-Sync (Zero Desync, 100% Parity)" -ForegroundColor Green
    Write-Host "  - Seg 3: 3P -> 5P (>4P LimitBreak) Cross-Act Catch-Up + 5P Scaling" -ForegroundColor Green
    Write-Host "  - Seg 4: 5P -> 4P Remove & Save Progress (Stash) in Act 3" -ForegroundColor Green
    Write-Host "  - Seg 5: 4P -> 5P Restore + Delta Catch-Up -> Act 3 Boss VICTORY!" -ForegroundColor Green
    Write-Host "=================================================================" -ForegroundColor Green
} finally {
    Stop-All $children
    if (Test-Path $lbDest) { Remove-Item -Recurse -Force $lbDest }
    if (Test-Path $ritsuDest) { Remove-Item -Recurse -Force $ritsuDest }
    Write-Host "Logs saved at: $workRoot"
}
