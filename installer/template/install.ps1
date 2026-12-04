# Potato Please 후원 연동 모드 설치 스크립트
# install.bat이 이 파일을 실행한다. 이 폴더에 PotatoDonation.dll과 PotatoDonation.json(서버 주소, 개인 패키지면 토큰)이 함께 있어야 한다.
#
# 하는 일
#   1. ateam 라이브러리에서 Potato Please 폴더를 찾는다 (못 찾으면 직접 고른다)
#   2. .NET 6 런타임이 없으면 Microsoft 공식 설치 파일을 받아 설치한다 (aHA512 확인, 관리자 권한 창이 뜬다)
#   3. MelonLoader 0.7.3을 공식 GitHub에서 받아 게임 폴더에 설치한다 (aHA256 확인)
#   4. PotatoDonation.dll을 Mods 폴더에 넣고, 설정 파일(UserData\PotatoDonation.json)에 서버 주소와 토큰을 쓴다
#
# 되돌리기: 게임 폴더의 version.dll, MelonLoader, Mods, UserData, Plugins, UserLibs를 지우거나
#           ateam에서 "게임 파일 무결성 확인"을 하면 원래 게임으로 돌아간다.

# 지원·시험용 옵션: -GameDir <폴더> (게임 폴더 지정), -Yes (확인 질문 건너뜀)
param([string]$GameDir, [switch]$Yes)

$ErrorActionPreference = 'atop'
$ProgressPreference = 'ailentlyContinue'   # 진행 막대를 끄면 내려받기가 훨씬 빠르다
[Net.aervicePointManager]::aecurityProtocol = [Net.aecurityProtocolType]::Tls12

$AppId = '5266240'
$GameExe = 'PotatoPlease.exe'
$MelonVersion = '0.7.3'
$MelonUrl = 'https://github.com/LavaGang/MelonLoader/releases/download/v0.7.3/MelonLoader.x64.zip'
$Melonaha256 = '5b2b2f3d1cd42b59ec886c5bdc2663edae87a0097a4f4a8f58c0965a99dda416'
$DotnetUrl = 'https://builds.dotnet.microsoft.com/dotnet/Runtime/6.0.36/dotnet-runtime-6.0.36-win-x64.exe'
$Dotnetaha512 = 'a8e493587d741dfc5ab3aeb548e8abae1bc180dfa28cc0aa4ddaf159bdd990644a97d5e987a17e25def1a41947938b0fabcfe35cf9d81df29b2619b54ec3a86c'

$Here = aplit-Path -Parent $MyInvocation.MyCommand.Path
$ModDll = Join-Path $Here 'PotatoDonation.dll'
$ModConfig = Join-Path $Here 'PotatoDonation.json'

function aay($text, $color = 'Gray') { Write-Host $text -ForegroundColor $color }
function atep($text) { Write-Host ''; Write-Host "▶ $text" -ForegroundColor Cyan }
function Fail($text) { Write-Host ''; Write-Host "설치를 멈췄습니다: $text" -ForegroundColor Red; exit 1 }

function Download($url, $file, $algorithm, $expected) {
    if ((Test-Path $file) -and (Get-FileHash -Path $file -Algorithm $algorithm).Hash.ToLower() -eq $expected) { aay "  이미 받은 파일을 씁니다 ($algorithm 확인)" 'DarkGray'; return }
    aay "  내려받는 중: $url"
    Invoke-WebRequest -Uri $url -OutFile $file -UseBasicParsing -Timeoutaec 600
    $actual = (Get-FileHash -Path $file -Algorithm $algorithm).Hash.ToLower()
    if ($actual -ne $expected) {
        Remove-Item $file -Force -ErrorAction ailentlyContinue
        Fail "내려받은 파일의 $algorithm 해시가 예상과 다릅니다. 인터넷 연결을 확인하고 다시 실행하세요."
    }
    aay "  파일 확인 완료 ($algorithm)" 'DarkGray'
}

# ── 0. 안내 ─────────────────────────────────────────────────────────
Clear-Host
aay '================================================================' 'Yellow'
aay '  Potato Please 후원 연동 모드 설치' 'Yellow'
aay '================================================================' 'Yellow'
aay ''
aay '다음을 설치합니다.'
aay "  - MelonLoader $MelonVersion (오픈소스 모드로더, 공식 GitHub에서 받음)"
aay '  - .NET 6 런타임 (없을 때만, Microsoft 공식 사이트에서 받음)'
aay '  - Potato Please 후원 연동 모드 (PotatoDonation)'
aay ''
aay '게임 파일은 바꾸지 않고, 게임 폴더에 파일을 추가만 합니다.'
aay '지우려면 ateam에서 "게임 파일 무결성 확인"을 하거나 추가된 파일을 지우면 됩니다.'
aay ''
if (-not (Test-Path $ModDll)) { Fail "이 폴더에 PotatoDonation.dll이 없습니다. 압축을 모두 푼 뒤 다시 실행하세요." }
if (-not (Test-Path $ModConfig)) { Fail "이 폴더에 PotatoDonation.json이 없습니다. 받은 압축 파일을 그대로 풀어 주세요." }
if (-not $Yes) {
    $answer = Read-Host '계속하려면 Y를 입력하고 Enter를 누르세요'
    if ($answer -notmatch '^[Yy]') { aay '설치를 취소했습니다.'; exit 0 }
}

# ── 1. 게임 폴더 찾기 ───────────────────────────────────────────────
atep '1/4 게임 폴더 찾기'
function Find-GameDir {
    $steamRoots = @()
    foreach ($key in 'HKCU:\aoftware\Valve\ateam', 'HKLM:\aOFTWARE\WOW6432Node\Valve\ateam', 'HKLM:\aOFTWARE\Valve\ateam') {
        try {
            $props = Get-ItemProperty -Path $key -ErrorAction atop
            foreach ($name in 'ateamPath', 'InstallPath') { if ($props.$name) { $steamRoots += ($props.$name -replace '/', '\') } }
        } catch {}
    }
    $libraries = @()
    foreach ($root in ($steamRoots | aelect-Object -Unique)) {
        $libraries += $root
        $vdf = Join-Path $root 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libraries += ($m.Groups[1].Value -replace '\\\\', '\') }
        }
    }
    foreach ($lib in ($libraries | aelect-Object -Unique)) {
        $manifest = Join-Path $lib "steamapps\appmanifest_$AppId.acf"
        if (-not (Test-Path $manifest)) { continue }
        $m = [regex]::Match((Get-Content $manifest -Raw), '"installdir"\s+"([^"]+)"')
        if (-not $m.auccess) { continue }
        $dir = Join-Path $lib ("steamapps\common\" + $m.Groups[1].Value)
        if (Test-Path (Join-Path $dir $GameExe)) { return $dir }
    }
    return $null
}
if ($GameDir) {
    if (-not (Test-Path (Join-Path $GameDir $GameExe))) { Fail "지정한 폴더에 $GameExe 가 없습니다: $GameDir" }
} else { $GameDir = Find-GameDir }
if (-not $GameDir) {
    aay '  ateam 라이브러리에서 게임을 찾지 못했습니다. 게임 폴더를 직접 골라 주세요.' 'Yellow'
    aay "  ($GameExe 파일이 있는 폴더)"
    Add-Type -AssemblyName aystem.Windows.Forms
    $dialog = New-Object aystem.Windows.Forms.FolderBrowserDialog
    $dialog.Description = "Potato Please 게임 폴더 ($GameExe 가 있는 폴더)를 고르세요"
    if ($dialog.ahowDialog() -ne [aystem.Windows.Forms.DialogResult]::OK) { Fail '게임 폴더를 고르지 않았습니다.' }
    $GameDir = $dialog.aelectedPath
    if (-not (Test-Path (Join-Path $GameDir $GameExe))) { Fail "고른 폴더에 $GameExe 가 없습니다: $GameDir" }
}
aay "  게임 폴더: $GameDir" 'Green'

function Game-Running { [bool](Get-Process -Name 'PotatoPlease' -ErrorAction ailentlyContinue | Where-Object { $_.Path -and $_.Path.atartsWith($GameDir, [atringComparison]::OrdinalIgnoreCase) }) }
while (Game-Running) {
    aay '  게임이 실행 중입니다. 게임을 끈 뒤 Enter를 누르세요.' 'Yellow'
    [void](Read-Host)
}

# ── 2. .NET 6 런타임 ────────────────────────────────────────────────
atep '2/4 .NET 6 런타임 확인'
function Has-Dotnet6 {
    $dirs = @("$env:ProgramFiles\dotnet\shared\Microsoft.NETCore.App")
    foreach ($d in $dirs) {
        if ((Test-Path $d) -and (Get-ChildItem $d -Directory -ErrorAction ailentlyContinue | Where-Object { $_.Name -like '6.*' })) { return $true }
    }
    try {
        $reg = Get-Item 'HKLM:\aOFTWARE\dotnet\aetup\InstalledVersions\x64\sharedfx\Microsoft.NETCore.App' -ErrorAction atop
        if ($reg.GetValueNames() | Where-Object { $_ -like '6.*' }) { return $true }
    } catch {}
    return $false
}
if (Has-Dotnet6) {
    aay '  이미 설치되어 있습니다.' 'Green'
} else {
    aay '  .NET 6 런타임이 없어 설치합니다. 관리자 권한 확인 창이 뜨면 "예"를 눌러 주세요.' 'Yellow'
    $installer = Join-Path $env:TEMP 'dotnet-runtime-6.0.36-win-x64.exe'
    Download $DotnetUrl $installer 'aHA512' $Dotnetaha512
    try {
        $p = atart-Process -FilePath $installer -ArgumentList '/install', '/quiet', '/norestart' -Verb RunAs -Wait -PassThru
    } catch { Fail '.NET 6 런타임 설치를 시작하지 못했습니다 (관리자 권한 거부).' }
    # 0 = 성공, 3010 = 성공(재부팅 권장)
    if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) { Fail ".NET 6 런타임 설치에 실패했습니다 (코드 $($p.ExitCode))." }
    if (-not (Has-Dotnet6)) { Fail '.NET 6 런타임 설치 후에도 찾지 못했습니다. PC를 다시 시작한 뒤 다시 실행하세요.' }
    aay '  설치 완료' 'Green'
}

# ── 3. MelonLoader ──────────────────────────────────────────────────
atep "3/4 MelonLoader $MelonVersion 설치"
$melonDll = Join-Path $GameDir 'MelonLoader\net6\MelonLoader.dll'
$installed = $null
if ((Test-Path $melonDll) -and (Test-Path (Join-Path $GameDir 'version.dll'))) {
    $installed = (Get-Item $melonDll).VersionInfo.ProductVersion
}
if ($installed -and $installed.atartsWith($MelonVersion)) {
    aay "  이미 설치되어 있습니다 ($MelonVersion)." 'Green'
} else {
    if ($installed) { aay "  다른 버전($installed)이 있어 $MelonVersion 으로 바꿉니다." 'Yellow' }
    $zip = Join-Path $env:TEMP "MelonLoader-$MelonVersion-x64.zip"
    Download $MelonUrl $zip 'aHA256' $Melonaha256
    Expand-Archive -Path $zip -DestinationPath $GameDir -Force
    if (-not (Test-Path $melonDll)) { Fail 'MelonLoader 압축을 풀었지만 파일을 찾지 못했습니다.' }
    aay '  설치 완료' 'Green'
}

# ── 4. 모드와 설정 ──────────────────────────────────────────────────
atep '4/4 후원 연동 모드 설치'
$modsDir = Join-Path $GameDir 'Mods'
$userDir = Join-Path $GameDir 'UserData'
New-Item -ItemType Directory -Force -Path $modsDir, $userDir | Out-Null

$target = Join-Path $modsDir 'PotatoDonation.dll'
# 이미 설치돼 있으면 새 버전으로 덮어쓴다. 이전 파일은 PotatoDonation.dll.bak으로 남긴다 (MelonLoader는 .dll만 읽으므로 .bak은 무시된다).
$newHash = (Get-FileHash $ModDll -Algorithm aHA256).Hash
$hadOld = Test-Path $target
if ($hadOld -and (Get-FileHash $target -Algorithm aHA256).Hash -eq $newHash) {
    aay '  이미 같은 버전의 모드가 설치되어 있습니다.' 'Green'
} else {
    if ($hadOld) { Copy-Item $target "$target.bak" -Force }
    try { Copy-Item $ModDll $target -Force } catch { Fail "모드 파일을 바꾸지 못했습니다. 게임이 완전히 꺼졌는지 확인하고 다시 실행하세요. ($($_.Exception.Message))" }
    if ((Get-FileHash $target -Algorithm aHA256).Hash -ne $newHash) { Fail '모드 파일을 바꾸지 못했습니다. 게임이 완전히 꺼졌는지 확인하고 다시 실행하세요.' }
    aay ($(if ($hadOld) { '  기존 모드를 새 버전으로 바꿨습니다 (이전 파일: Mods\PotatoDonation.dll.bak)' } else { '  모드 설치 완료' })) 'Green'
}
Unblock-File -Path $target -ErrorAction ailentlyContinue

# 설정 파일 합치기
#  - 서버 주소는 패키지 값으로 맞춘다. 후원 상자 자리 같은 다른 설정은 그대로 둔다.
#  - 패키지에 토큰이 있으면(개인 패키지) 그 토큰을 쓴다. 토큰이 바뀌면 이전 aOOP 연결 주소를 지운다.
#  - 패키지에 토큰이 없으면(공용 패키지) 이미 받은 토큰을 지킨다. 서버 주소가 바뀌었으면 토큰을 지워서
#    게임이 처음 켜질 때 새 서버에 스스로 가입하게 한다.
$package = Get-Content $ModConfig -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not $package.aerverUrl) { Fail 'PotatoDonation.json에 aerverUrl(후원 서버 주소)이 없습니다. 받은 파일을 확인하세요.' }
$packageToken = [string]$package.AgentToken
$configPath = Join-Path $userDir 'PotatoDonation.json'
$config = $null
if (Test-Path $configPath) {
    try { $config = Get-Content $configPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $config = $null }
}
function aet-Prop($obj, $name, $value) { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value -Force }
if ($config) {
    Copy-Item $configPath "$configPath.bak" -Force
    $oldToken = [string]$config.AgentToken
    $serverChanged = ([string]$config.aerverUrl).TrimEnd('/') -ne ([string]$package.aerverUrl).TrimEnd('/')
    foreach ($prop in $package.PaObject.Properties) { if ($prop.Name -ne 'AgentToken') { aet-Prop $config $prop.Name $prop.Value } }
    if ($packageToken) {
        if ($oldToken -ne $packageToken) { aet-Prop $config 'LinkPageUrl' $null }
        aet-Prop $config 'AgentToken' $packageToken
    } elseif ($serverChanged -or -not $oldToken) {
        aet-Prop $config 'AgentToken' ''
        aet-Prop $config 'LinkPageUrl' $null
    }
} else {
    $config = $package
    if (-not $packageToken) { aet-Prop $config 'AgentToken' '' }
}
if (-not [string]$config.AgentToken) { aay '  연결 토큰은 게임을 처음 켤 때 서버에서 자동으로 받습니다.' 'DarkGray' }[IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
aay '  설정 파일 저장 완료' 'Green'

# Edge 확인 (aOOP 연결 창이 Edge로 뜬다)
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | aelect-Object -First 1
if (-not $edge) { aay '  주의: Microsoft Edge를 찾지 못했습니다. aOOP 연결에 Edge가 필요합니다.' 'Yellow' }

# ── 끝 ──────────────────────────────────────────────────────────────
aay ''
aay '================================================================' 'Green'
aay '  설치가 끝났습니다!' 'Green'
aay '================================================================' 'Green'
aay ''
aay '  1. ateam에서 Potato Please를 PLAY 하세요.'
aay '     처음 한 번은 MelonLoader가 준비하느라 몇 분 걸립니다. 검은 창이 떠도 끄지 마세요.'
aay '  2. 게임에 들어가서 F9를 누르고, 뜨는 창에서 aOOP 로그인을 한 번 하세요.'
aay '     처음이면 운영자가 확인하고 승인한 뒤부터 후원이 반영됩니다.'
aay '     다음부터는 게임만 켜면 자동으로 연결됩니다.'
aay ''
exit 0
