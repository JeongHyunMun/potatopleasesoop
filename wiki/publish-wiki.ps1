# 위키와 개인정보처리방침을 GitHub Pages(https://jeonghyunmun.github.io/potatopleasesoop/)에 올린다.
# 스타듀 위키(C:\Users\gusan\st\wiki\publish-wiki.ps1)와 같은 방식:
#   wiki\site 의 내용만 wiki\publish(별도 git 폴더)로 복사해서 저장소의 gh-pages 브랜치에 올린다.
#   코드(main 브랜치)와 섞이지 않고, 위키 파일 말고는 절대 올라가지 않는다. 이 PC가 꺼져 있어도 GitHub에서 위키를 볼 수 있다.
$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
$Here    = Split-Path -Parent $MyInvocation.MyCommand.Path
$Site    = Join-Path $Here 'site'
$Publish = Join-Path $Here 'publish'
$Remote  = 'https://github.com/JeongHyunMun/potatopleasesoop.git'
$Branch  = 'gh-pages'
$PagesUrl = 'https://jeonghyunmun.github.io/potatopleasesoop/wiki/'

function Ok($t)   { Write-Host "  ✔ $t" -ForegroundColor Green }
function Fail($t) { Write-Host "  ✖ $t" -ForegroundColor Red }

# 1. 최신 보상표로 위키 다시 만들기
& node (Join-Path $Here 'build-wiki.mjs')
if ($LASTEXITCODE -ne 0) { Fail '위키를 만들지 못했습니다.'; exit 1 }

# 2. 올릴 폴더 준비 (처음 한 번만 git 폴더로 만든다)
if (-not (Test-Path (Join-Path $Publish '.git'))) {
    New-Item -ItemType Directory -Force $Publish | Out-Null
    git -C $Publish init -b $Branch | Out-Null
    git -C $Publish remote add origin $Remote
    git -C $Publish config core.autocrlf false
}
git -C $Publish remote set-url origin $Remote
# 예전 파일을 지우고 site 내용으로 바꾼다 (.git은 남긴다)
Get-ChildItem $Publish -Force | Where-Object { $_.Name -ne '.git' } | Remove-Item -Recurse -Force
Copy-Item (Join-Path $Site '*') $Publish -Recurse -Force
Copy-Item (Join-Path $Site '.nojekyll') $Publish -Force

# 3. 올리기 전 안전 확인: site에서 온 파일만 있는지
$allowed = @('index.html', '.nojekyll', 'wiki', 'privacy', '.git')
$extra = Get-ChildItem $Publish -Force | Where-Object { $allowed -notcontains $_.Name }
if ($extra) { Fail "올리면 안 되는 파일이 있습니다: $($extra.Name -join ', ')"; exit 1 }

git -C $Publish add -A
git -C $Publish commit -m "위키 갱신 $(Get-Date -Format 'yyyy-MM-dd HH:mm')" | Out-Null
if ($LASTEXITCODE -ne 0) { Ok '바뀐 내용이 없습니다.' }

# 4. 올리기 (위키 브랜치는 항상 이 PC의 위키로 덮어쓴다)
git -C $Publish push -f -u origin $Branch
if ($LASTEXITCODE -eq 0) { Ok "올렸습니다. 1~2분 뒤 $PagesUrl 에 반영됩니다." }
else { Fail 'GitHub에 올리지 못했습니다. 인터넷 연결과 GitHub 로그인을 확인하세요.'; exit 1 }
