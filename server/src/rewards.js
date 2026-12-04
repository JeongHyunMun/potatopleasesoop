import fs from 'node:fs';
import path from 'node:path';
import { parseJsonc } from './jsonc.js';

// 게임별 보상표: config/rules/<게임ID>.json. 파일을 고치면 재시작 없이 다음 폴링부터 반영된다.
//
// {
//   "rules": [
//     { "kind": "balloon", "min": 10, "reward": "spawnPotato", "per": 10 }
//   ]
// }
//   kind    후원 종류(balloon, adBalloon, videoBalloon, sticker, battleMission, challengeMission, subscribe, subscribeRenew). 생략하면 모든 종류.
//   eq      이 개수와 정확히 같을 때만 적용 (선택)
//   min     이 개수 이상일 때만 적용 (기본 1)
//   reward  게임 모드가 이해하는 보상 이름
//   per     있으면 개수 / per (내림)만큼 지급, 없으면 1회 (amount = 1)
//   max     지급 개수 상한 (선택)
//   params  게임 모드에 그대로 넘기는 효과 설정 (예: { "seconds": 30 })
//
//   effect  "effects" 목록의 효과 이름. reward·params 대신 쓴다 (예: { "eq": 7, "effect": "벌금" })
//
// 효과 목록: "effects": { "탈진": { "reward": "exhaust", "params": { ... } }, ... }
//   별풍선 개수가 없는 효과. 룰렛 칸이나 규칙(effect)에서 이름으로 가리킨다. 관리자 페이지에서 하나씩 시험할 수 있다.
//
// 룰렛: reward "roulette"는 params.options 중 하나를 weight 비율로 뽑아 그 효과로 바꿔서 보낸다.
//   options[i] = { "effect": "탈진" } → effects 목록의 효과. 룰렛 칸 이름도 "탈진".
//              = { "eq": 20 } → 같은 kind에서 eq 20인 규칙의 reward·params를 그대로 쓴다 (예전 방식).
//              = { "reward": "fine", "params": {...} } → 직접 지정.
//   weight(기본 1) = 뽑힐 비율, label = 룰렛에 보일 이름(없으면 효과 이름 또는 REWARD_LABELS).
//   보내는 보상에 roulette: { labels, index, spinSeconds }가 붙는다. 게임은 룰렛을 돌린 뒤 index 칸에서 멈추고 효과를 적용한다.
export const GAME_ID_RE = /^[a-z0-9][a-z0-9_-]{0,39}$/;

export const REWARD_LABELS = {
  vegetableOrder: '채소주문', potatoChat: '감자 채팅', machineBreak: '기계 고장', exhaust: '탈진', carousel: '빙글빙글',
  slipperyHands: '미끌손', fine: '벌금', puppyBoost: '강아지 부스터', ghost: '유체화', goldenHand: '황금손', prize: '상금',
  potatoUp: '감자 증가', potatoDown: '감자 감소', blizzard: '눈보라', grantFlamethrower: '화염방사기', powerOut: '정전',
  potatoAdd: '감자 추가', potatoRemove: '감자 제거', drunk: '만취', coneVision: '고깔고깔 대작전', magnetHand: '자석손', rabbit: '나는 토끼', guardianAngel: '수호천사',
};

const isObj = v => v && typeof v === 'object' && !Array.isArray(v);

// 규칙의 kind: 없으면 모든 후원 종류, 문자열이면 그 종류만, 배열이면 그중 하나 (예: ["balloon", "adBalloon", "battleMission", "challengeMission"]).
export function kindMatches(ruleKind, kind) {
  if (!ruleKind) return true;
  if (Array.isArray(ruleKind)) return ruleKind.includes(kind);
  return ruleKind === kind;
}

// effects 목록에서 이름으로 효과를 찾는다. 없거나 잘못되면 null (서버 로그에 경고).
export function findEffect(config, name) {
  const e = isObj(config?.effects) ? config.effects[name] : undefined;
  if (!isObj(e) || typeof e.reward !== 'string' || !e.reward || e.reward === 'roulette') {
    console.warn(`[rules] 효과 "${name}"을(를) effects 목록에서 찾지 못했습니다.`);
    return null;
  }
  return { reward: e.reward, params: isObj(e.params) ? e.params : undefined };
}

// 관리자 페이지 효과 시험용 목록: [{ name, reward }]
export function listEffects(config) {
  return Object.entries(isObj(config?.effects) ? config.effects : {})
    .filter(([, e]) => isObj(e) && typeof e.reward === 'string' && e.reward && e.reward !== 'roulette')
    .map(([name, e]) => ({ name, reward: e.reward }));
}

// 효과 하나를 보상으로 만든다 (관리자 시험용).
export function effectReward(config, name) {
  const e = findEffect(config, name);
  if (!e) return null;
  const reward = { rewardType: e.reward, amount: 1 };
  if (e.params) reward.params = e.params;
  return reward;
}

function rouletteOptions(config, kind, params, unavailable) {
  const list = [];
  for (const o of Array.isArray(params?.options) ? params.options : []) {
    if (!isObj(o)) continue;
    let reward = o.reward, p = o.params, name;
    if (typeof o.effect === 'string') {
      const e = findEffect(config, o.effect);
      if (!e) continue;
      reward = e.reward; p = p ?? e.params; name = o.effect;
    } else if (o.eq !== undefined) {
      const ref = (config?.rules ?? []).find(r => (!kind || kindMatches(r.kind, kind)) && Number(r.eq) === Number(o.eq) && r.reward !== 'roulette');
      if (!ref) continue;
      reward = ref.reward; p = p ?? ref.params;
    }
    if (typeof reward !== 'string' || !reward || reward === 'roulette') continue;
    const weight = o.weight === undefined ? 1 : Number(o.weight);
    if (!(weight > 0)) continue;
    if (unavailable?.has(reward)) continue; // 게임이 지금 쓸 수 없다고 한 효과는 뺀다
    list.push({ reward, params: isObj(p) ? p : undefined, weight, label: String(o.label || name || REWARD_LABELS[reward] || reward).slice(0, 20) });
  }
  return list;
}

// unavailable에 든 효과는 칸에서 뺀다. 모두 빠지면 원래 칸 그대로 돌린다.
export function spinRoulette(config, kind, params, random = Math.random, unavailable) {
  let options = rouletteOptions(config, kind, params, unavailable);
  if (!options.length && unavailable?.size) options = rouletteOptions(config, kind, params);
  if (!options.length) return null;
  const total = options.reduce((s, o) => s + o.weight, 0);
  let roll = random() * total, index = options.length - 1;
  for (let i = 0; i < options.length; i++) { roll -= options[i].weight; if (roll < 0) { index = i; break; } }
  const spinSeconds = Math.min(15, Math.max(2, Number(params?.spinSeconds) || 6));
  const won = options[index];
  const reward = { rewardType: won.reward, amount: 1 };
  if (won.params) reward.params = won.params;
  reward.roulette = { labels: options.map(o => o.label), index, spinSeconds };
  if (params?.title) reward.roulette.title = String(params.title).slice(0, 20);
  return reward;
}

// opts.unavailable: 게임이 지금 쓸 수 없는 효과 이름 Set (룰렛 칸에서만 뺀다)
export function computeRewards(config, kind, count, random = Math.random, opts = {}) {
  const out = [];
  for (const rule of config?.rules ?? []) {
    if (!kindMatches(rule.kind, kind)) continue;
    if (rule.eq !== undefined && count !== Number(rule.eq)) continue;
    if (count < (Number(rule.min) || 1)) continue;
    let amount = rule.per ? Math.floor(count / Number(rule.per)) : 1;
    if (rule.max) amount = Math.min(amount, Number(rule.max));
    if (amount > 0 && rule.reward === 'roulette') {
      // 룰렛은 한 번만 돌린다 (amount 무시).
      const won = spinRoulette(config, kind, rule.params, random, opts.unavailable);
      if (won) out.push(won);
      else console.error('[rules] roulette: 쓸 수 있는 options가 없습니다.');
      continue;
    }
    if (amount > 0 && typeof rule.effect === 'string') {
      const e = findEffect(config, rule.effect);
      if (!e) continue;
      if (e.reward === 'roulette') continue;
      const reward = { rewardType: e.reward, amount };
      const p = isObj(rule.params) ? { ...(e.params || {}), ...rule.params } : e.params;
      if (p) reward.params = p;
      out.push(reward);
      continue;
    }
    if (amount > 0 && typeof rule.reward === 'string' && rule.reward) {
      const reward = { rewardType: rule.reward, amount };
      if (isObj(rule.params)) reward.params = rule.params;
      out.push(reward);
    }
  }
  return out;
}

// 상식 퀴즈 문제: config/quiz/<게임ID>.json = { "questions": [ { "q", "choices": [...], "answer": 0 } ] }
// 보상 params에 quizPool이 있으면(또는 games에 "quiz"가 있으면) 무작위 문제를 params.quiz로 붙여 보낸다.
export class QuizProvider {
  #dir; #cache = new Map();
  constructor(dir) { this.#dir = dir; }
  get(gameId) {
    if (!GAME_ID_RE.test(gameId || '')) return [];
    const file = path.join(this.#dir, `${gameId}.json`);
    try {
      const mtime = fs.statSync(file).mtimeMs;
      const hit = this.#cache.get(file);
      if (hit?.mtime === mtime) return hit.value;
      const raw = parseJsonc(fs.readFileSync(file, 'utf8'));
      const value = (Array.isArray(raw.questions) ? raw.questions : []).filter(q =>
        q && typeof q.q === 'string' && Array.isArray(q.choices) && q.choices.length >= 2 && q.choices.length <= 4 &&
        q.choices.every(c => typeof c === 'string') && Number.isInteger(q.answer) && q.answer >= 0 && q.answer < q.choices.length)
        .map(q => ({ q: q.q.slice(0, 120), choices: q.choices.map(c => c.slice(0, 40)), answer: q.answer }));
      this.#cache.set(file, { mtime, value });
      return value;
    } catch (error) {
      if (error.code !== 'ENOENT') console.error(`[quiz] ${gameId}.json 오류: ${error.message}`);
      return this.#cache.get(file)?.value ?? [];
    }
  }
}

// 퀴즈를 쓰는 보상에 문제를 붙인다. 규칙 params는 캐시와 공유하므로 복사해서 바꾼다.
export function attachQuiz(rewards, questions, random = Math.random) {
  for (const r of rewards) {
    const p = r.params;
    if (!isObj(p)) continue;
    const wants = p.quizPool !== undefined || (Array.isArray(p.games) && p.games.includes('quiz'));
    if (!wants || !questions.length) continue;
    const n = Math.min(questions.length, Math.max(1, Math.min(30, Number(p.quizPool) || 15)));
    const pool = questions.slice();
    for (let i = pool.length - 1; i > 0; i--) { const j = Math.floor(random() * (i + 1)); [pool[i], pool[j]] = [pool[j], pool[i]]; }
    r.params = { ...p, quiz: pool.slice(0, n) };
  }
  return rewards;
}

export class RulesProvider {
  #dir; #cache = new Map();
  constructor(dir) { this.#dir = dir; }

  // 게임 ID에 맞는 보상표를 돌려준다. 파일이 없거나 잘못되면 null.
  get(gameId) {
    if (!GAME_ID_RE.test(gameId || '')) return null;
    const file = path.join(this.#dir, `${gameId}.json`);
    try {
      const mtime = fs.statSync(file).mtimeMs;
      const hit = this.#cache.get(file);
      if (hit?.mtime === mtime) return hit.value;
      const value = parseJsonc(fs.readFileSync(file, 'utf8'));
      if (!Array.isArray(value.rules)) throw new Error('rules 배열이 필요합니다.');
      this.#cache.set(file, { mtime, value });
      return value;
    } catch (error) {
      if (error.code !== 'ENOENT') console.error(`[rules] ${gameId}.json 오류: ${error.message}`);
      return this.#cache.get(file)?.value ?? null;
    }
  }
}
