# 스트리머용 설치 패키지(zip)를 만든다. 운영자(나)만 쓴다.
#
#   공용 패키지 (모두에게 같은 파일, 토큰 없음. 게임이 처음 켜질 때 서버에 스스로 가입하고, F9로 SOOP 로그인하면 바로 연결):
#     powershell -ExecutionPolicy Bypass -File "d:\Potato Please\installer\make-package.ps1"
#   개인 패키지 (관리자 페이지에서 직접 등록한 토큰을 넣음):
#     powershell -ExecutionPolicy Bypass -File "d:\Potato Please\installer\make-package.ps1" -Name 스트리머이름 -Token 받은토큰
#
#   -Name       zip 파일 이름에 쓰는 구분용 이름 (영문·숫자·한글·-·_). 생략하면 public
#   -Token      생략하면 공용 패키지. 넣으면 그 스트리머 전용 개인 패키지
#   -ServerUrl  생략하면 server\config\central.json 의 publicBaseUrl
#   -NoBuild    모드를 다시 빌드하지 않고 지금 있는 DLL을 쓴다
#
# 결과: installer\out\PotatoDonation-<Name>.zip
#   (모드로더설치.bat, install.ps1, uninstall.bat, uninstall.ps1, README.txt, PotatoDonation.dll, PotatoDonation.json[서버 주소, 개인 패키지면 토큰])
# 개인 패키지에는 그 스트리머의 토큰이 들어 있다. 본인에게만 1:1로 전달한다. 공용 패키지는 공개 링크로 배포해도 된다.
# 게임 파일, MelonLoader, 디버그 파일(.pdb)은 넣지 않는다. MelonLoader는 설치할 때 공식 GitHub에서 받는다.

param(
    [string]$Name = 'public',
    [string]$Token = '',
    [string]$ServerUrl,
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'

$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Template = Join-Path $Root 'installer\template'
$OutDir = Join-Path $Root 'installer\out'
$Project = Join-Path $Root 'mod\PotatoDonation\PotatoDonation.csproj'
$Dll = Join-Path $Root 'mod\PotatoDonation\bin\Release\net6.0\PotatoDonation.dll'

if ($Name -notmatch '^[\w가-힣-]{1,40}$') { throw "Name은 영문·숫자·한글·-·_ 40자 이내로 적어 주세요: $Name" }
$Token = $Token.Trim()
if ($Token -and ($Token.Length -lt 16 -or $Token -match '\s')) { throw '토큰 형식이 이상합니다. 관리자 페이지에서 받은 값을 그대로 넣어 주세요.' }

if (-not $ServerUrl) {
    $central = Get-Content (Join-Path $Root 'server\config\central.json') -Raw -Encoding UTF8
    $m = [regex]::Match($central, '"publicBaseUrl"\s*:\s*"([^"]+)"')
    if (-not $m.Success) { throw 'central.json에서 publicBaseUrl을 찾지 못했습니다. -ServerUrl로 직접 넣어 주세요.' }
    $ServerUrl = $m.Groups[1].Value
}
$ServerUrl = $ServerUrl.TrimEnd('/')
if ($ServerUrl -match '^https?://(127\.0\.0\.1|localhost)') {
    Write-Warning "서버 주소가 $ServerUrl 입니다. 이 PC에서만 접속되므로 다른 스트리머는 연결할 수 없습니다 (시험용으로만 쓰세요)."
} elseif ($ServerUrl -notmatch '^https://') {
    Write-Warning "서버 주소가 https가 아닙니다: $ServerUrl"
}

if (-not $NoBuild) {
    Write-Host '모드 빌드 중...'
    & dotnet build $Project -c Release -nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '모드 빌드에 실패했습니다. dotnet build로 오류를 확인하세요.' }
}
if (-not (Test-Path $Dll)) { throw "모드 DLL이 없습니다: $Dll" }

$stage = Join-Path $env:TEMP ("pp-package-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    Copy-Item (Join-Path $Template '모드로더설치.bat'), (Join-Path $Template 'install.ps1'), (Join-Path $Template 'uninstall.bat'), (Join-Path $Template 'uninstall.ps1'), (Join-Path $Template 'README.txt') $stage
    Copy-Item $Dll $stage
    # 그림 퍼즐 사진: installer\puzzle 폴더의 PNG/JPG (10MB 이하)를 패키지의 puzzle 폴더에 넣는다. 설치하면 UserData\PotatoDonationPuzzle로 복사된다.
    $puzzleSrc = Join-Path $Root 'installer\puzzle'
    $photos = @(Get-ChildItem $puzzleSrc -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -match '^\.(png|jpe?g)$' -and $_.Length -le 10MB })
    if ($photos.Count) {
        New-Item -ItemType Directory -Force -Path (Join-Path $stage 'puzzle') | Out-Null
        $photos | Copy-Item -Destination (Join-Path $stage 'puzzle')
        Write-Host "  퍼즐 사진 $($photos.Count)장을 넣었습니다."
    } else { Write-Host '  퍼즐 사진이 없어서 내장 그림을 씁니다 (installer\puzzle 폴더에 PNG/JPG를 넣으면 들어갑니다).' }
    $config = [ordered]@{ ServerUrl = $ServerUrl; AgentToken = $Token; EdgeHeadless = $true }
    [IO.File]::WriteAllText((Join-Path $stage 'PotatoDonation.json'), ($config | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))

    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    $zip = Join-Path $OutDir "PotatoDonation-$Name.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
    Write-Host ''
    Write-Host "만들었습니다: $zip" -ForegroundColor Green
    Write-Host "  서버 주소: $ServerUrl"
    if ($Token) { Write-Host '  개인 패키지입니다. 이 zip에는 토큰이 들어 있으니 그 스트리머에게만 1:1로 전달하세요.' -ForegroundColor Yellow }
    else { Write-Host '  공용 패키지입니다 (토큰 없음). 설치한 스트리머가 게임에서 F9로 SOOP 로그인을 하면 바로 연결됩니다.' -ForegroundColor Green }
} finally {
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
}
