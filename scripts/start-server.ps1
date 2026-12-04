# 감자 후원 중앙서버 켜기 (감자서버_시작.bat이 실행한다). Caddy(HTTPS 입구)는 D:\Caddy 에서 따로 관리한다.
$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
$ServerDir = 'D:\Potato Please\server'
$Port = 47213
$Domain = 'potatopleasesoop.kro.kr'
function Step($t) { Write-Host ''; Write-Host "▶ $t" -ForegroundColor Cyan }
function Ok($t)   { Write-Host "  ✔ $t" -ForegroundColor Green }
function Warn($t) { Write-Host "  ! $t" -ForegroundColor Yellow }
function Fail($t) { Write-Host "  ✖ $t" -ForegroundColor Red }
function Listening($p) { [bool](Get-NetTCPConnection -State Listen -LocalPort $p -ErrorAction SilentlyContinue) }

Step "감자 서버 (포트 $Port)"
if (Listening $Port) { Ok '이미 실행 중' }
else {
    # 최소화된 창으로 띄운다. 이 창을 닫으면 감자 서버가 꺼진다.
    Start-Process cmd.exe -ArgumentList '/k', 'title Potato Central (닫으면 꺼짐) && npm.cmd start' -WorkingDirectory $ServerDir -WindowStyle Minimized
    for ($i = 0; $i -lt 30 -and -not (Listening $Port); $i++) { Start-Sleep 1 }
    if (Listening $Port) { Ok '시작함 (작업 표시줄의 "Potato Central" 창)' } else { Fail '시작하지 못했습니다. "Potato Central" 창의 오류를 확인하세요.' }
}

Step '위키 갱신 (보상표 기준)'
& node (Join-Path (Split-Path $ServerDir -Parent) 'wiki\build-wiki.mjs') *> $null
if ($LASTEXITCODE -eq 0) { Ok "https://$Domain/wiki/ 최신화" } else { Warn '위키를 만들지 못했습니다 (node wiki\build-wiki.mjs 로 확인).' }

Step 'Caddy 확인 (D:\Caddy)'
if (Listening 443) { Ok '켜져 있음' } else { Warn 'Caddy가 꺼져 있습니다. D:\Caddy\Caddy_시작.bat 을 실행하세요 (도메인 접속에 필요).' }
$h = & curl.exe -s -m 10 --resolve "${Domain}:443:127.0.0.1" "https://$Domain/health" 2>$null
if ($h -match '"ok":true') { Ok "https://$Domain 응답 정상" } else { Warn "https://$Domain 응답 이상: $h" }

Write-Host ''
Write-Host '  "Potato Central" 창은 닫지 마세요 (닫으면 감자 후원 연동이 멈춥니다).' -ForegroundColor Yellow
Write-Host "  관리자 페이지: https://$Domain/admin (이 PC에서만)" -ForegroundColor Yellow
Read-Host 'Enter를 누르면 이 창이 닫힙니다'
