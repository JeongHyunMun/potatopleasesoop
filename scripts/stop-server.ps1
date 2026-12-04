# 감자 후원 중앙서버 끄기 (감자서버_종료.bat이 실행한다). Caddy와 스타듀 서버는 건드리지 않는다.
$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
$Port = 47213
Write-Host ''
Write-Host '  감자 서버를 끕니다. 켜져 있는 감자 게임들의 후원 연동이 멈춥니다 (다시 켜면 이어서 받습니다).' -ForegroundColor Yellow
$a = Read-Host '  끄려면 Y 를 입력하세요'
if ($a -notmatch '^[Yy]$') { Write-Host '  취소했습니다.'; Read-Host 'Enter를 누르면 창이 닫힙니다'; exit 0 }
taskkill /fi "WINDOWTITLE eq Potato Central*" /t /f *> $null
# 창 없이 켠 경우(직접 npm start 등)도 포트로 찾아서 끈다. 이 포트를 쓰는 node만 대상으로 한다.
Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue | ForEach-Object {
    $p = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue
    if ($p -and $p.ProcessName -eq 'node') { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
}
Start-Sleep 1
if (Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue) { Write-Host '  ✖ 끄지 못했습니다.' -ForegroundColor Red }
else { Write-Host '  ✔ 감자 서버를 껐습니다 (Caddy와 스타듀 서버는 그대로).' -ForegroundColor Green }
Read-Host 'Enter를 누르면 창이 닫힙니다'
