# 감자깎이(Potato Please) SOOP 후원 연동

SOOP 방송의 별풍선·애드벌룬·미션 별풍선을 감자깎이 게임 효과로 바꾸는 비공식 팬 모드와 중앙 서버.

- 위키 (후원 개수별 효과, 설치 방법): https://potatopleasesoop.kro.kr/wiki/
- 개인정보처리방침: https://potatopleasesoop.kro.kr/privacy/

## 폴더

| 폴더 | 내용 |
|---|---|
| `server/` | 중앙 서버 (Node.js). 보상표 `config/rules/potato-please.json` |
| `mod/PotatoDonation/` | 게임 모드 (MelonLoader 0.7.3, .NET 6) |
| `installer/` | 스트리머용 설치 패키지 만들기 (`make-public-package.bat`) |
| `wiki/` | 위키 생성기 `build-wiki.mjs`와 결과 `site/` (Caddy와 GitHub Pages가 그대로 공개) |
| `docs/` | 서버 문서, 개인정보처리방침 원본 |
| `scripts/`, `감자서버_시작.bat`, `감자서버_종료.bat` | 서버 켜기·끄기 |

## 서버 실행

```
cd server
copy .env.example .env   (값 채우기)
npm install
npm start
npm test
```

HTTPS 입구(Caddy)는 이 저장소 밖 `D:\Caddy`에서 관리한다 (`sites\potato.caddy`).

## 위키 고치기

보상표나 `wiki/build-wiki.mjs`를 고친 뒤 `node wiki/build-wiki.mjs` → 커밋·푸시. `감자서버_시작.bat`도 켤 때마다 다시 만든다.
GitHub Pages: 저장소 Settings → Pages → Source를 "GitHub Actions"로 (`.github/workflows/wiki.yml`).

## 올리지 않는 것 (.gitignore)

`server/.env`(비밀값), `server/data/`(스트리머 정보·후원 기록), `installer/out/`(토큰이 든 패키지),
`tools/`(게임 코드 덤프·MelonLoader 사본, 게임사 저작물), 빌드 결과, 백업 파일.

이 서비스는 Golden Horn Studios 및 SOOP의 공식 제품이 아닙니다.
