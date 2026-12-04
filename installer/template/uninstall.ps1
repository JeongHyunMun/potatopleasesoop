# Potato Please 후원 연동 모드 삭제 스크립트 (uninstall.bat이 실행한다)
#
# 하는 일
#   1. 게임 폴더를 찾는다 (설치 때와 같은 방법)
#   2. 후원 서버에 "모드 삭제"를 알려서 서버에 있는 이 게임 연결과 SOOP 연동 정보(토큰·아이디·닉네임)를 지운다
#   3. 숨은 SOOP 연결 창(이 모드 전용 Edge)을 끈다
#   4. 후원 연동 모드 파일과 설정, 연결 창 저장 공간을 지운다
#   5. 다른 모드가 없으면 MelonLoader도 지워서 원래 게임으로 되돌린다 (다른 모드가 있으면 MelonLoader는 남긴다)
# .NET 6 런타임은 다른 프로그램도 쓰는 Windows 구성 요소라 지우지 않는다.

param([string]$GameDir, [switch]$Yes)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$AppId = '5266240'
$GameExe = 'PotatoPlease.exe'

function Say($text, $color = 'Gray') { Write-Host $text -ForegroundColor $color }
function Step($text) { Write-Host ''; Write-Host "▶ $text" -ForegroundColor Cyan }
function Fail($text) { Write-Host ''; Write-Host "삭제를 멈췄습니다: $text" -ForegroundColor Red; exit 1 }
function Remove-Path($path) { if (Test-Path $path) { Remove-Item $path -Recurse -Force; Say "  지움: $path" 'DarkGray' } }

Clear-Host
Say '================================================================' 'Yellow'
Say '  Potato Please 후원 연동 모드 삭제' 'Yellow'
Say '================================================================' 'Yellow'
Say ''
Say '후원 연동 모드와 설정을 지우고, 후원 서버에 저장된 내 SOOP 연동 정보도 지웁니다.'
Say '다른 모드가 없으면 MelonLoader까지 지워서 원래 게임으로 되돌립니다.'
Say '게임 진행 저장 파일(세이브)은 지우지 않습니다.'
Say ''
if (-not $Yes) {
    $answer = Read-Host '계속하려면 Y를 입력하고 Enter를 누르세요'
    if ($answer -notmatch '^[Yy]') { Say '삭제를 취소했습니다.'; exit 0 }
}

# ── 1. 게임 폴더 ────────────────────────────────────────────────────
Step '1/4 게임 폴더 찾기'
function Find-GameDir {
    $steamRoots = @()
    foreach ($key in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam') {
        try {
            $props = Get-ItemProperty -Path $key -ErrorAction Stop
            foreach ($name in 'SteamPath', 'InstallPath') { if ($props.$name) { $steamRoots += ($props.$name -replace '/', '\') } }
        } catch {}
    }
    $libraries = @()
    foreach ($root in ($steamRoots | Select-Object -Unique)) {
        $libraries += $root
        $vdf = Join-Path $root 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libraries += ($m.Groups[1].Value -replace '\\\\', '\') }
        }
    }
    foreach ($lib in ($libraries | Select-Object -Unique)) {
        $manifest = Join-Path $lib "steamapps\appmanifest_$AppId.acf"
        if (-not (Test-Path $manifest)) { continue }
        $m = [regex]::Match((Get-Content $manifest -Raw), '"installdir"\s+"([^"]+)"')
        if (-not $m.Success) { continue }
        $dir = Join-Path $lib ("steamapps\common\" + $m.Groups[1].Value)
        if (Test-Path (Join-Path $dir $GameExe)) { return $dir }
    }
    return $null
}
if ($GameDir) {
    if (-not (Test-Path (Join-Path $GameDir $GameExe))) { Fail "지정한 폴더에 $GameExe 가 없습니다: $GameDir" }
} else { $GameDir = Find-GameDir }
if (-not $GameDir) {
    Say '  Steam 라이브러리에서 게임을 찾지 못했습니다. 게임 폴더를 직접 골라 주세요.' 'Yellow'
    Add-Type -AssemblyName System.Windows.Forms
    $dialog = New-Object System.Windows.Forms.FolderBrowserDialog
    $dialog.Description = "Potato Please 게임 폴더 ($GameExe 가 있는 폴더)를 고르세요"
    if ($dialog.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { Fail '게임 폴더를 고르지 않았습니다.' }
    $GameDir = $dialog.SelectedPath
    if (-not (Test-Path (Join-Path $GameDir $GameExe))) { Fail "고른 폴더에 $GameExe 가 없습니다: $GameDir" }
}
Say "  게임 폴더: $GameDir" 'Green'
function Game-Running { [bool](Get-Process -Name 'PotatoPlease' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($GameDir, [StringComparison]::OrdinalIgnoreCase) }) }
while (Game-Running) {
    Say '  게임이 실행 중입니다. 게임을 끈 뒤 Enter를 누르세요.' 'Yellow'
    [void](Read-Host)
}

$modsDir = Join-Path $GameDir 'Mods'
$userDir = Join-Path $GameDir 'UserData'
$configPath = Join-Path $userDir 'PotatoDonation.json'

# ── 2. 서버의 연동 정보 지우기 ──────────────────────────────────────
Step '2/4 후원 서버에서 내 연동 정보 지우기'
$config = $null
if (Test-Path $configPath) { try { $config = Get-Content $configPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch {} }
if ($config -and $config.AgentToken -and $config.ServerUrl) {
    try {
        $url = ([string]$config.ServerUrl).TrimEnd('/') + '/api/agent/unregister'
        Invoke-RestMethod -Method Post -Uri $url -Headers @{ 'X-Agent-Token' = [string]$config.AgentToken } -ContentType 'application/json' -Body '{}' -TimeoutSec 20 | Out-Null
        Say '  서버에서 지웠습니다.' 'Green'
    } catch {
        $code = $null; try { $code = [int]$_.Exception.Response.StatusCode } catch {}
        if ($code -eq 401) { Say '  서버에 이미 없습니다.' 'Green' }
        else { Say "  서버에 연결하지 못해 서버 쪽 정보는 지우지 못했습니다. 운영자에게 삭제를 요청해 주세요. ($($_.Exception.Message))" 'Yellow' }
    }
} else {
    Say '  서버 연결 정보가 없어 건너뜁니다.' 'DarkGray'
}

# ── 3. 숨은 연결 창 끄기 ────────────────────────────────────────────
Step '3/4 SOOP 연결 창 끄기'
$edgeProfile = Join-Path $userDir 'PotatoDonationEdge'
$edges = Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf($edgeProfile, [StringComparison]::OrdinalIgnoreCase) -ge 0 }
foreach ($p in $edges) { try { Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop } catch {} }
if ($edges) { Start-Sleep -Seconds 1; Say '  껐습니다.' 'Green' } else { Say '  켜진 창이 없습니다.' 'DarkGray' }

# ── 4. 파일 지우기 ──────────────────────────────────────────────────
Step '4/4 파일 지우기'
Remove-Path (Join-Path $modsDir 'PotatoDonation.dll')
Remove-Path (Join-Path $modsDir 'PotatoDonation.dll.bak')
Remove-Path $configPath
Remove-Path "$configPath.bak"
Remove-Path $edgeProfile

# 다른 모드(Mods, Plugins 안의 .dll)가 남아 있으면 MelonLoader는 남긴다.
$others = @()
foreach ($d in $modsDir, (Join-Path $GameDir 'Plugins')) {
    if (Test-Path $d) { $others += Get-ChildItem $d -Filter '*.dll' -File -ErrorAction SilentlyContinue }
}
if ($others.Count -gt 0) {
    Say ''
    Say "  다른 모드가 있어 MelonLoader는 남겼습니다: $(($others | ForEach-Object Name) -join ', ')" 'Yellow'
} else {
    foreach ($name in 'version.dll', 'MelonLoader', 'Mods', 'Plugins', 'UserLibs', 'UserData') { Remove-Path (Join-Path $GameDir $name) }
    Say '  MelonLoader도 지웠습니다. 원래 게임으로 돌아갔습니다.' 'Green'
}

Say ''
Say '================================================================' 'Green'
Say '  삭제가 끝났습니다. 즐겨 주셔서 감사합니다!' 'Green'
Say '================================================================' 'Green'
Say ''
exit 0
