@echo off
chcp 65001 >nul
rem 위키와 개인정보처리방침을 최신 보상표로 다시 만들어 GitHub Pages(https://jeonghyunmun.github.io/potatopleasesoop/)에 올립니다.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0wiki\publish-wiki.ps1"
pause
