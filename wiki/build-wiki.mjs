// 감자 후원 연동 위키 만들기. 보상표(server/config/rules/potato-please.json)를 읽어서 정적 HTML을 만든다.
//   node wiki/build-wiki.mjs
// 결과: wiki/site/
//   wiki/index.html     후원 개수별 효과, 룰렛 칸, 설치·키 안내
//   privacy/index.html  개인정보처리방침 (docs/privacy-policy.html 복사)
//   index.html          /wiki/ 로 이동
// 같은 폴더를 Caddy(https://potatopleasesoop.kro.kr/wiki/)가 공개하고, 위키_GitHub_올리기.bat이 GitHub Pages(gh-pages 브랜치)에 올린다.
// 보상표를 고치면 이 스크립트를 다시 실행한다 (감자서버_시작.bat이 켤 때마다 실행한다).
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseJsonc } from '../server/src/jsonc.js';
import { REWARD_LABELS, kindMatches } from '../server/src/rewards.js';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const rulesFile = path.join(root, 'server', 'config', 'rules', 'potato-please.json');
const privacyFile = path.join(root, 'docs', 'privacy-policy.html');
const out = path.join(root, 'wiki', 'site');

const cfg = parseJsonc(fs.readFileSync(rulesFile, 'utf8'));
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const isObj = v => v && typeof v === 'object' && !Array.isArray(v);
const n = (v, d) => (Number.isFinite(Number(v)) ? Number(v) : d);
const pct = v => `${Math.round(n(v, 0) * 100)}%`;
const sec = v => { const s = n(v, 0); return s >= 60 && s % 60 === 0 ? `${s / 60}분` : `${s}초`; };
const num = v => n(v, 0).toLocaleString('ko-KR');

// 효과 설명. p = 보상표의 params. 숫자는 보상표 값을 그대로 보여 준다.
const DESC = {
  potatoChat: p => `${sec(p.seconds ?? 60)} 동안 시청자가 채팅에 <b>감자</b>를 치면 감자가 늘어납니다. 마당 문을 열기 전에는 채팅 1개당 ${num(p.perChatIndoor ?? 3)}개, 연 뒤에는 ${num(p.perChatOutdoor ?? 10)}개.${p.max ? ` 한 번에 최대 채팅 ${num(p.max)}개.` : ''} 진행 중에 또 오면 시간과 최대 채팅 수가 함께 늘어납니다.`,
  vegetableOrder: p => `스트리머 앞에 후원 채소 상자가 놓입니다. ${sec(p.seconds ?? 300)} 안에 깎아서 보내야 하고, 못 보내면 감자가 쏟아집니다.${n(p.hiddenChance, 0) > 0 ? ` ${pct(p.hiddenChance)} 확률로 채소 상자 대신 <b>대왕감자</b>가 나옵니다 (${sec(p.bossSeconds ?? p.seconds ?? 300)} 안에 손으로 깎기).` : ''}`,
  machineBreak: () => '깎는 기계가 걸리거나 전원이 내려갑니다.',
  exhaust: p => `${sec(p.seconds ?? 30)} 동안 이동 속도가 ${pct(p.factor ?? 0.4)}로 느려집니다.`,
  carousel: p => `${sec(p.seconds ?? 10)} 동안 제자리에서 못 움직이고 시야가 빙글빙글 돕니다.`,
  slipperyHands: p => `${sec(p.seconds ?? 30)} 동안 1초마다 ${pct(p.chancePerSecond ?? 0.3)} 확률로 손에 든 물건·감자를 놓치고, 기계에서 내리고, 화염방사기를 놓칩니다.`,
  fine: p => `벌금 ${num(p.amount ?? 100)}루블.`,
  powerOut: p => `정전! 차단기를 올리려면 수리 미니게임을 성공해야 합니다${n(p.seconds, 0) > 0 ? ` (${sec(p.seconds)} 지나면 자동 복구)` : ''}.`,
  drunk: p => `${sec(p.seconds ?? 30)} 동안 술 취한 듯 시야가 출렁이고 가끔 딸꾹질을 합니다.`,
  coneVision: p => `${sec(p.seconds ?? 20)} 동안 화면 가운데 작은 원만 보이고 나머지는 깜깜, 화면은 흑백.`,
  rabbit: p => `${sec(p.seconds ?? 60)} 동안 깡충깡충 앞으로 뛰기만 합니다.`,
  puppyBoost: p => `${sec(p.seconds ?? 60)} 동안 강아지가 ${num(p.factor ?? 3)}배 빨라지고 지치지 않습니다 (강아지가 없으면 기계가 빨라짐).`,
  ghost: p => `${sec(p.seconds ?? 30)} 동안 이동 속도 ${num(p.factor ?? 1.8)}배.`,
  goldenHand: p => `${sec(p.seconds ?? 30)} 동안 손에 든 감자가 바로 깎입니다.`,
  prize: p => `상금 ${num(p.amount ?? 100)}루블.`,
  grantFlamethrower: () => '화염방사기를 바로 줍니다.',
  magnetHand: p => `${sec(p.seconds ?? 20)} 동안 주변 감자가 손앞으로 끌려옵니다.`,
  guardianAngel: p => `${pct(p.chance ?? 0.3)} 확률로 걸려 있는 방해 효과 하나를 없애거나, 돌고 있는 방해 룰렛을 막습니다.`,
  blizzard: p => `진짜 눈보라! 감자가 얼고, 정전되고, 문이 잠깁니다. 화염방사기를 주니 불로 녹여야 합니다. ${sec(p.seconds ?? 180)} 동안 시야가 흐려지고 야외에서 ${num(p.chillFactor ?? 3)}배 빨리 얼어붙습니다.`,
  potatoAdd: p => `감자 ${num(p.min)}~${num(p.max)}개가 추가됩니다. 마당 문을 열기 전에는 마당에 쌓였다가 문이 열리면 한꺼번에 쏟아집니다.`,
  potatoRemove: p => `감자 ${num(p.min)}~${num(p.max)}개가 줄어듭니다.`,
  potatoUp: p => `다 깎은 감자의 ${num(p.percent)}%만큼 감자가 추가됩니다.`,
  potatoDown: p => `다 깎은 감자의 ${num(p.percent)}%만큼 감자가 줄어듭니다.`,
};
const HELP = new Set(['puppyBoost', 'ghost', 'goldenHand', 'prize', 'grantFlamethrower', 'magnetHand', 'guardianAngel', 'potatoRemove', 'potatoDown']);

const effectOf = name => (isObj(cfg.effects?.[name]) ? cfg.effects[name] : null);

// 위키에 보여 줄 룰렛 칸 (보상표와 다르게 보여 줄 때). 룰렛 제목 → 칸 이름 목록.
// 보상표의 방해 룰렛은 특정 스트리머용으로 칸을 줄여 쓸 수 있으므로, 위키에는 기본 방해 룰렛 7칸을 보여 준다.
// 효과 설명과 숫자는 보상표 effects의 값을 그대로 쓴다.
const WIKI_ROULETTE = {
  '방해 룰렛': ['탈진', '빙글빙글', '미끌손', '정전', '만취', '고깔고깔 대작전', '나는 토끼'],
};
const describe = (reward, params) => (DESC[reward] ? DESC[reward](isObj(params) ? params : {}) : esc(REWARD_LABELS[reward] || reward));

// 별풍선 개수 규칙 (별풍선에 반응하는 것만, 효과를 찾을 수 있는 것만)
const rows = [];
for (const r of cfg.rules ?? []) {
  if (!kindMatches(r.kind, 'balloon') || !Number.isSafeInteger(Number(r.eq))) continue;
  const count = Number(r.eq);
  if (r.reward === 'roulette') {
    const wikiNames = WIKI_ROULETTE[String(r.params?.title || '')];
    const names = wikiNames || (r.params?.options ?? []).map(o => (typeof o.effect === 'string' ? o.effect : null));
    const opts = names.map(name => (name ? { name, e: effectOf(name) } : null)).filter(x => x && x.e);
    if (!opts.length) continue;
    rows.push({ count, name: String(r.params?.title || '룰렛'), kind: /도움/.test(r.params?.title || '') ? 'help' : 'harm',
      html: `화면 가운데 룰렛이 돌고, 멈춘 칸의 효과를 받습니다.<ul class="opts">${opts.map(o => `<li><b>${esc(o.name)}</b> ${describe(o.e.reward, o.e.params)}</li>`).join('')}</ul>` });
    continue;
  }
  let reward = r.reward, params = r.params, name;
  if (typeof r.effect === 'string') {
    const e = effectOf(r.effect);
    if (!e) continue; // 효과를 끈(주석 처리한) 규칙
    reward = e.reward; params = { ...(e.params || {}), ...(isObj(r.params) ? r.params : {}) }; name = r.effect;
  }
  if (typeof reward !== 'string' || !reward) continue;
  rows.push({ count, name: name || REWARD_LABELS[reward] || reward, kind: HELP.has(reward) ? 'help' : 'harm', html: describe(reward, params) });
}
rows.sort((a, b) => a.count - b.count);

const style = `body{font-family:"Malgun Gothic","Apple SD Gothic Neo",system-ui,sans-serif;background:#0e131b;color:#edf3fa;margin:0;line-height:1.65}
main{max-width:880px;margin:0 auto;padding:28px 20px 60px}h1{font-size:26px;margin:0 0 4px}h2{font-size:19px;margin:34px 0 12px;padding-bottom:6px;border-bottom:1px solid #2b3a4f}
.muted{color:#9aaec4;font-size:14px}a{color:#9bd5b2}table{width:100%;border-collapse:collapse;font-size:15px}th,td{text-align:left;padding:10px;border-bottom:1px solid #2b3a4f;vertical-align:top}
th{color:#9aaec4;font-weight:600}td.c{white-space:nowrap;font-weight:700;color:#ffd37a}.tag{display:inline-block;font-size:12px;padding:1px 8px;border-radius:999px;margin-left:6px;vertical-align:1px}
.tag.harm{background:#4d2a1f;color:#ffd0bf}.tag.help{background:#1f4d36;color:#bff0d2}ul.opts{margin:8px 0 0;padding-left:18px}ul.opts li{margin:3px 0}
.card{background:#171f2b;border:1px solid #2b3a4f;border-radius:12px;padding:16px 18px}kbd{background:#2b3a4f;border-radius:6px;padding:1px 7px;font-family:inherit}
ol li,ul li{margin:4px 0}footer{margin-top:40px;color:#7d8fa3;font-size:13px}`;

const wiki = `<!doctype html><html lang="ko"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>감자깎이 SOOP 후원 연동 위키</title><style>${style}</style></head><body><main>
<h1>🥔 감자깎이(Potato Please) SOOP 후원 연동</h1>
<p class="muted">별풍선을 보내면 스트리머의 감자깎이 게임에 효과가 터집니다. 이 표는 서버 보상표에서 자동으로 만들어집니다.</p>

<h2>후원 개수별 효과</h2>
<p class="muted">별풍선·애드벌룬·대결미션 별풍선·도전미션 별풍선 모두 <b>같은 개수</b>로 반응합니다 (미션 별풍선은 건 순간). 표에 없는 개수는 후원 알림만 뜹니다.</p>
<table><thead><tr><th>개수</th><th>효과</th></tr></thead><tbody>
${rows.map(r => `<tr><td class="c">${num(r.count)}개</td><td><b>${esc(r.name)}</b><span class="tag ${r.kind}">${r.kind === 'help' ? '도움' : '방해'}</span><br>${r.html}</td></tr>`).join('\n')}
</tbody></table>

<h2>스트리머: 설치와 사용</h2>
<div class="card"><ol>
<li>받은 압축 파일을 풀고 <b>install.bat</b>을 더블클릭한 뒤 <kbd>Y</kbd>를 누릅니다. ("Windows의 PC 보호" 창이 뜨면 "추가 정보" → "실행")</li>
<li>Steam에서 Potato Please를 <b>PLAY</b>합니다. 처음 한 번은 준비하느라 몇 분 걸립니다.</li>
<li>게임에서 <kbd>F9</kbd>를 누르고 SOOP 로그인을 합니다. "SOOP 연동 성공"이 뜨면 끝입니다. 다음부터는 게임만 켜면 자동으로 연결됩니다.</li>
</ol>
<p><b>게임 안 키</b></p><ul>
<li><kbd>F9</kbd> SOOP 연동 (다시 로그인할 때도)</li>
<li><kbd>F10</kbd> 두 번: SOOP 연동 해제</li>
<li><kbd>F7</kbd> 직접 지급: 놓친 후원을 골라서 직접 터뜨리기 (↑↓ 고르기, <kbd>Enter</kbd> 두 번)</li>
</ul></div>

<footer>이 서비스는 Golden Horn Studios 및 SOOP의 공식 제품이 아닌 개인 팬 모드입니다. MelonLoader(Apache License 2.0)를 사용합니다.</footer>
</main></body></html>
`;

fs.rmSync(out, { recursive: true, force: true });
fs.mkdirSync(path.join(out, 'wiki'), { recursive: true });
fs.mkdirSync(path.join(out, 'privacy'), { recursive: true });
fs.writeFileSync(path.join(out, 'wiki', 'index.html'), wiki);
fs.copyFileSync(privacyFile, path.join(out, 'privacy', 'index.html'));
fs.writeFileSync(path.join(out, 'index.html'), '<!doctype html><meta charset="utf-8"><meta http-equiv="refresh" content="0; url=wiki/"><a href="wiki/">위키로 이동</a>\n');
fs.writeFileSync(path.join(out, '.nojekyll'), ''); // GitHub Pages가 파일을 가공하지 않게
console.log(`위키를 만들었습니다: ${path.relative(root, out)} (효과 ${rows.length}줄)`);
