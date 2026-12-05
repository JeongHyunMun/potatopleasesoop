import express from 'express';
import path from 'node:path';
import fs from 'node:fs';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { Store } from './store.js';
import { randomToken, hashToken, safeEqual, hashPassword, verifyPassword, createSecretBox } from './security.js';
import { RulesProvider, QuizProvider, computeRewards, attachQuiz, effectReward, listEffects, GAME_ID_RE, REWARD_LABELS, kindMatches } from './rewards.js';
import { isSoopConfigured, soopConfig, authorizeUrl, exchangeCode, refreshTokens } from './soop.js';
import { parseJsonc } from './jsonc.js';

const root = path.dirname(fileURLToPath(import.meta.url));
const nowIso = () => new Date().toISOString();
const escapeHtml = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const fail = (res, status, message) => res.status(status).json({ ok: false, error: message });

const LINK_TICKET_MS = 15 * 60 * 1000;   // 연동 시작 후 SOOP 로그인을 끝내야 하는 시간
const AGENT_ALIVE_MS = 60 * 1000;        // 게임 모드가 이 시간 안에 폴링했으면 "게임 켜짐"
const SDK_ALIVE_MS = 60 * 1000;          // 연결 페이지 신호가 이 시간 안이면 "SOOP 연결 중"
const JOB_MAX_AGE_MS = Number(process.env.JOB_MAX_AGE_MIN || 60) * 60 * 1000; // 이보다 오래된 미처리 후원은 지급하지 않고 만료(EXPIRED)로 끝낸다
// 작업 상태: 지급 대기 = PENDING·LEASED / 확인 필요 = REVIEW·RETRY (지급했는지 모름)
//           끝남 = COMPLETED(지급함)·FAILED(효과를 못 써서 지급 안 함)·EXPIRED(오래 대기해서 지급 안 함)·DISMISSED(관리자 확인 완료)
const WAITING = ['PENDING', 'LEASED'], NEEDS_CHECK = ['REVIEW', 'RETRY'], DONE = ['COMPLETED', 'FAILED', 'EXPIRED', 'DISMISSED'];
const NOTICE_MAX_AGE_MS = 10 * 60 * 1000;     // 게임 알림 문구 보관 시간 (메모리)
const FAILED_LOGIN_MAX_AGE_MS = 15 * 60 * 1000; // 관리자 로그인 실패 기록(IP) 보관 시간 (메모리)
const DAY_MS = 24 * 60 * 60 * 1000;

// 후원 종류 (SOOP 이벤트 action → 보상 규칙의 kind). 연결 페이지가 같은 표를 쓴다.
export const DONATION_KINDS = {
  balloon: '별풍선', adBalloon: '애드벌룬', videoBalloon: '영상풍선', sticker: '스티커',
  battleMission: '대결미션 별풍선', challengeMission: '도전미션 별풍선', subscribe: '구독', subscribeRenew: '연속 구독'
};

export async function createApp(options = {}) {
  const env = { ...process.env, ...options.env };
  const dataDir = options.dataDir || env.DATA_DIR || path.resolve(root, '../data');
  const configDir = options.configDir || path.resolve(root, '../config');
  const sessionSecret = env.SESSION_SECRET || '';
  if (sessionSecret.length < 32) throw new Error('SESSION_SECRET을 32자 이상의 무작위 비밀값으로 설정하세요.');
  const ingestToken = env.DONATION_INGEST_TOKEN || '';
  const secure = env.TRUST_PROXY === 'true';
  const port = Number(env.PORT || 47213);
  fs.mkdirSync(configDir, { recursive: true });

  const publicBaseUrl = () => {
    try { return String(parseJsonc(fs.readFileSync(path.join(configDir, 'central.json'), 'utf8')).publicBaseUrl).replace(/\/+$/, ''); }
    catch { return `http://127.0.0.1:${port}`; }
  };
  const linkCookieSecure = () => publicBaseUrl().startsWith('https://');

  const store = await new Store(dataDir).init();
  // 허용 목록(화이트리스트): 운영자가 미리 등록한 SOOP ID만 자동 가입 연결로 후원을 받는다.
  // 처음 한 번, 지금 승인된 채로 쓰고 있는 스스로 가입한 스트리머를 목록에 넣어서 기존 스트리머가 끊기지 않게 한다.
  if (!store.data.allowlistSeededV2) {
    for (const s of store.data.streamers) {
      if (s.deleted || !s.selfRegistered || s.approved === false) continue;
      // SOOP 연동을 해제해서 아이디가 없는 기존 연결은 다음 로그인 때 그 아이디를 목록에 넣는다 (/api/link/profile).
      if (!s.soopId) { s.allowOnNextLogin = true; continue; }
      if (store.data.allowlist.some(a => a.soopId.toLowerCase() === s.soopId.toLowerCase())) continue;
      store.data.allowlist.push({ soopId: s.soopId, note: s.nickname || s.label || '', addedAt: nowIso(), addedBy: 'system' });
    }
    store.data.allowlistSeededV2 = true;
    await store.save();
  }
  const tokenBox = createSecretBox(sessionSecret);
  const rules = new RulesProvider(path.join(configDir, 'rules'));
  const quizzes = new QuizProvider(path.join(configDir, 'quiz'));
  // 알림(연동 결과, "OO님이 후원했습니다")은 디스크에 저장하지 않는다. 후원자 닉네임이 여기에만 잠깐 머문다.
  const notices = new Map(); // streamerId -> [{ id, kind, message, at }]
  // 후원 문구(예: "OO님이 별풍선 N개를 후원했습니다.")는 작업(jobId)에 붙여서 게임 모드에 한 번만 전달한다. 메모리에만 두고 디스크에는 저장하지 않는다.
  const donorTexts = new Map(); // jobId -> { text, at }. 정리 타이머(sweepMemory)가 JOB_MAX_AGE_MS가 지나면 지운다
  // 롱 폴링으로 기다리는 게임 모드 요청. 후원·알림이 생기면 wake(streamerId)로 바로 응답하게 한다.
  const longPollMs = Math.min(55_000, Math.max(200, Number(env.LONG_POLL_MS) || 25_000));
  const waiters = new Map(); // streamerId -> Set<깨우는 함수>
  const wake = streamerId => { const set = waiters.get(streamerId); if (!set) return; waiters.delete(streamerId); for (const fn of set) fn(); };
  // 감자 채팅: potatoChat 보상이 게임에 전달되면 seconds초 동안 창이 열린다. 그동안 연결 창이 보낸 "감자" 채팅 수를 모아 게임에 준다.
  // 시청자 아이디·닉네임·채팅 내용은 받지 않고 횟수만 받는다. 메모리에만 두고 디스크에 저장하지 않는다.
  const POTATO_CHAT_GRACE_MS = 2000; // 연결 창이 1초씩 모아 보내므로 끝난 직후 도착분까지 받는다
  const potatoChats = new Map(); // streamerId -> { until, perChat, max, added, pending }
  const openPotatoChat = (streamerId, reward) => {
    const p = reward.params || {};
    const times = Math.max(1, reward.amount || 1);
    const seconds = Math.min(600, Math.max(5, Number(p.seconds) || 60)) * times;
    // 최대 채팅 수(max)도 시간처럼 후원마다 더한다: 진행 중에 또 오면 시간 +seconds, 한도 +max (10연차 = 10분, 최대 10 x max).
    const max = Math.max(0, Math.floor(Number(p.max) || 0)) * times; // 0 = 제한 없음
    const now = Date.now();
    const cur = potatoChats.get(streamerId);
    const live = cur && cur.until > now;
    potatoChats.set(streamerId, {
      until: (live ? cur.until : now) + seconds * 1000,
      perChat: Math.min(100, Math.max(1, Math.floor(Number(p.perChat) || 1))),
      max: live ? (cur.max && max ? cur.max + max : 0) : max, // 둘 중 하나라도 제한 없음이면 제한 없음
      added: live ? cur.added : 0,
      pending: live ? cur.pending : 0
    });
  };
  const takePotatoChat = streamerId => {
    const c = potatoChats.get(streamerId);
    if (!c) return 0;
    const n = c.pending; c.pending = 0;
    if (Date.now() > c.until + POTATO_CHAT_GRACE_MS) potatoChats.delete(streamerId);
    return n;
  };
  const pushNotice = (streamerId, kind, message) => {
    const list = (notices.get(streamerId) || []).filter(e => Date.now() - Date.parse(e.at) < NOTICE_MAX_AGE_MS).slice(-50);
    list.push({ id: crypto.randomUUID(), kind, message: String(message).slice(0, 200), at: nowIso() });
    notices.set(streamerId, list);
    wake(streamerId);
  };

  const app = express();
  if (secure) app.set('trust proxy', 1);
  app.disable('x-powered-by');
  app.use(express.json({ limit: '32kb' }));
  app.use((req, res, next) => {
    res.set('X-Content-Type-Options', 'nosniff');
    res.set('Referrer-Policy', 'same-origin');
    res.set('X-Frame-Options', 'DENY');
    res.set('Permissions-Policy', 'camera=(), microphone=(), geolocation=()');
    if (/^\/(api|link|oauth)/.test(req.path)) res.set('Cache-Control', 'no-store');
    next();
  });
  const publicDir = path.resolve(root, '../public');
  app.use(express.static(publicDir, { index: 'index.html', setHeaders: (res, f) => { if (f.endsWith('.html')) res.set('Cache-Control', 'no-store'); } }));

  // ── 관리자 로그인 (세션 쿠키 + CSRF) ──────────────────────────────────
  const cookieName = 'pp_session';
  const linkCookieName = 'pp_link';
  const cookieOptions = `Path=/; HttpOnly; SameSite=Strict; Max-Age=43200${secure ? '; Secure' : ''}`;
  const sessionHash = token => crypto.createHmac('sha256', sessionSecret).update(String(token)).digest('hex');
  const readCookie = (req, name) => (req.headers.cookie || '').split(';').map(x => x.trim()).find(x => x.startsWith(name + '='))?.slice(name.length + 1) || null;

  function getSession(req) {
    const raw = readCookie(req, cookieName);
    if (!raw) return null;
    const hash = sessionHash(decodeURIComponent(raw));
    const s = store.data.sessions.find(x => x.tokenHash === hash && Date.parse(x.expiresAt) > Date.now());
    const user = s && store.data.users.find(x => x.id === s.userId && x.active);
    return user ? { session: s, user } : null;
  }
  function auth(req, res, next) {
    const found = getSession(req);
    if (!found) return fail(res, 401, '로그인이 필요합니다.');
    req.auth = found;
    if (!['GET', 'HEAD', 'OPTIONS'].includes(req.method) && !safeEqual(req.headers['x-csrf-token'], found.session.csrf)) return fail(res, 403, '요청 보안 토큰이 올바르지 않습니다. 새로고침 후 다시 시도하세요.');
    next();
  }

  async function bootstrapOwner() {
    if (store.data.users.some(u => u.role === 'owner')) return;
    const username = String(env.ADMIN_USERNAME || '').trim();
    const password = String(env.ADMIN_PASSWORD || '');
    if (!username || password.length < 8) throw new Error('최초 실행에는 ADMIN_USERNAME과 8자 이상의 ADMIN_PASSWORD가 필요합니다.');
    store.data.users.push({ id: crypto.randomUUID(), username, displayName: '최고 관리자', role: 'owner', active: true, password: await hashPassword(password), createdAt: nowIso() });
    await store.save(); await store.audit('system', 'owner_bootstrapped', { username });
    console.log(`[보안] 최고 관리자 계정을 만들었습니다: ${username}`);
  }
  await bootstrapOwner();

  const failedLogins = new Map();
  app.get('/health', (_req, res) => res.json({ ok: true, service: 'PotatoPlease-Central', time: nowIso(), queuedJobs: store.data.jobs.filter(j => WAITING.includes(j.status)).length, reviewJobs: store.data.jobs.filter(j => NEEDS_CHECK.includes(j.status)).length }));
  app.get('/api/session', (req, res) => { const f = getSession(req); res.json({ ok: true, authenticated: !!f, user: f ? { username: f.user.username, role: f.user.role } : null, csrf: f?.session.csrf || null }); });
  app.post('/api/login', async (req, res) => {
    const ip = req.ip || 'unknown';
    const tries = failedLogins.get(ip);
    if (tries && tries.count >= 10 && Date.now() - tries.at < 60_000) return fail(res, 429, '로그인 시도가 너무 많습니다. 잠시 후 다시 시도하세요.');
    const user = store.data.users.find(u => u.active && u.username.toLowerCase() === String(req.body?.username || '').toLowerCase());
    const ok = user && await verifyPassword(String(req.body?.password || ''), user.password);
    if (!ok) { failedLogins.set(ip, { count: (tries?.count || 0) + 1, at: Date.now() }); return fail(res, 401, '아이디 또는 비밀번호가 올바르지 않습니다.'); }
    failedLogins.delete(ip);
    const token = randomToken(32), csrf = randomToken(24);
    store.data.sessions = store.data.sessions.filter(s => Date.parse(s.expiresAt) > Date.now());
    store.data.sessions.push({ tokenHash: sessionHash(token), userId: user.id, csrf, expiresAt: new Date(Date.now() + 12 * 3600_000).toISOString() });
    await store.save(); await store.audit(user.username, 'login');
    res.set('Set-Cookie', `${cookieName}=${encodeURIComponent(token)}; ${cookieOptions}`);
    res.json({ ok: true, csrf });
  });
  app.post('/api/logout', auth, async (req, res) => {
    store.data.sessions = store.data.sessions.filter(s => s.tokenHash !== req.auth.session.tokenHash);
    await store.save();
    res.set('Set-Cookie', `${cookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0${secure ? '; Secure' : ''}`);
    res.json({ ok: true });
  });

  // ── 스트리머 (게임 연결 하나 = AgentToken 하나, 여러 게임에서 같이 쓴다) ───
  const isAgentOnline = s => Boolean(s.agentSeenAt && Date.now() - Date.parse(s.agentSeenAt) < AGENT_ALIVE_MS);
  const linkState = s => {
    if (s.sdkSeenAt && Date.now() - Date.parse(s.sdkSeenAt) < SDK_ALIVE_MS && s.sdkState === 'connected') return 'connected';
    if (s.soopAuth?.access) return 'loggedIn';
    return s.loginTicketHash ? 'waitingLogin' : 'none';
  };
  // 승인: 게임에서 스스로 가입한 연결(/api/agent/register)은 관리자가 승인하기 전까지 후원을 반영하지 않는다.
  // 관리자가 직접 등록한 연결과 이 기능 전에 만든 연결은 approved 값이 없으며 승인된 것으로 본다.
  const isApproved = s => s.approved !== false;
  const isAllowed = soopId => Boolean(soopId) && store.data.allowlist.some(a => a.soopId.toLowerCase() === String(soopId).toLowerCase());
  // 게임에 알려 주는 승인 상태. SOOP 로그인 전에는 아직 누구인지 모르므로 approved로 둔다 (후원은 SOOP ID 확인 뒤에만 들어온다).
  const approvalState = s => (!isApproved(s) && s.soopId ? 'pending' : 'approved');
  const publicStreamer = s => ({ id: s.id, label: s.label || null, soopId: s.soopId || null, nickname: s.nickname || null, active: s.active, approved: isApproved(s), selfRegistered: Boolean(s.selfRegistered), createdAt: s.createdAt, linkState: linkState(s), online: isAgentOnline(s), game: s.lastGame || null, lastSeenAt: s.agentSeenAt || null, sdkError: s.sdkError || null , linkSeenAt: s.sdkSeenAt || null, linkError: s.sdkError || null, chatSeen: s.chatSeen ?? null, chatPotato: s.chatPotato ?? null, chatLastAt: s.chatLastAt || null });
  const publicJob = j => ({ id: j.id, streamerId: j.streamerId, game: j.game || null, kind: j.kind, selfGrant: String(j.createdBy || '').startsWith('self:'), count: j.count, effect: j.effect || null, rewards: j.rewards || null, status: j.status, createdAt: j.createdAt, updatedAt: j.updatedAt, attempts: j.attempts, lastError: j.lastError || null });
  const liveStreamers = () => store.data.streamers.filter(s => !s.deleted);

  app.get('/api/admin/overview', auth, (_req, res) => res.json({
    ok: true, soopConfigured: isSoopConfigured(), publicBaseUrl: publicBaseUrl(),
    streamers: liveStreamers().map(publicStreamer),
    // 확인 필요 건은 오래됐어도 항상 맨 위에 모두 보여 준다. 나머지는 최근 100건.
    jobs: [...store.data.jobs.filter(j => NEEDS_CHECK.includes(j.status)), ...store.data.jobs.filter(j => !NEEDS_CHECK.includes(j.status)).slice(0, 100)].map(publicJob),
    // 스트리머 직접 지급 기록 (최근 3일). 이름은 지금 스트리머 정보에서 찾는다.
    selfGrants: store.data.selfGrants.filter(g => Date.now() - Date.parse(g.at) < SELF_GRANT_KEEP_MS).map(g => {
      const s = liveStreamers().find(x => x.id === g.streamerId);
      return { at: g.at, count: g.count, label: g.label, game: g.game, streamer: s ? (s.label || s.nickname || s.soopId || '(새 가입)') : '(삭제됨)', soopId: s?.soopId || null };
    }),
    audit: store.data.audit.slice(0, 50)
  }));
  app.post('/api/admin/streamers', auth, async (req, res) => {
    const label = String(req.body?.label || '').replace(/[\u0000-\u001f\u007f]/g, '').trim().slice(0, 40);
    if (!label) return fail(res, 400, '이름(label)을 입력하세요.');
    const agentToken = randomToken(32);
    const s = { id: crypto.randomUUID(), label, agentTokenHash: hashToken(agentToken), active: true, createdAt: nowIso(), soopId: null, nickname: null };
    store.data.streamers.push(s);
    await store.save(); await store.audit(req.auth.user.username, 'streamer_created', { streamerId: s.id });
    res.status(201).json({ ok: true, streamer: publicStreamer(s), agentToken }); // 평문 토큰은 이때 한 번만 보여 준다
  });
  // 스스로 가입한 연결 승인. 이름(label)을 주지 않으면 SOOP 닉네임이나 아이디를 이름으로 쓴다. 거절은 삭제(DELETE)로 한다.
  app.post('/api/admin/streamers/:id/approve', auth, async (req, res) => {
    const s = liveStreamers().find(x => x.id === req.params.id);
    if (!s) return fail(res, 404, '스트리머를 찾을 수 없습니다.');
    const label = String(req.body?.label || '').replace(/[\u0000-\u001f\u007f]/g, '').trim().slice(0, 40);
    s.approved = true; s.approvedAt = nowIso();
    s.label = label || s.label || s.nickname || s.soopId || '이름 없음';
    if (s.soopId && !isAllowed(s.soopId)) store.data.allowlist.push({ soopId: s.soopId, note: s.label, addedAt: nowIso(), addedBy: req.auth.user.username });
    pushNotice(s.id, 'success', '관리자 승인 완료! 이제 후원이 게임에 반영됩니다.');
    await store.save(); await store.audit(req.auth.user.username, 'streamer_approved', { streamerId: s.id });
    res.json({ ok: true, streamer: publicStreamer(s) });
  });
  app.patch('/api/admin/streamers/:id', auth, async (req, res) => {
    const s = liveStreamers().find(x => x.id === req.params.id);
    if (!s) return fail(res, 404, '스트리머를 찾을 수 없습니다.');
    s.active = req.body?.active === true;
    await store.save(); await store.audit(req.auth.user.username, s.active ? 'streamer_enabled' : 'streamer_disabled', { streamerId: s.id });
    res.json({ ok: true, streamer: publicStreamer(s) });
  });
  // 허용 목록 관리. soopId = SOOP 아이디(방송국 주소의 아이디), note = 구분용 메모(선택).
  app.get('/api/admin/allowlist', auth, (_req, res) => res.json({ ok: true, allowlist: store.data.allowlist }));
  app.post('/api/admin/allowlist', auth, async (req, res) => {
    const soopId = String(req.body?.soopId || '').trim();
    const note = String(req.body?.note || '').replace(/[\u0000-\u001f\u007f<>]/g, '').trim().slice(0, 40);
    if (!/^[A-Za-z0-9_.-]{2,100}$/.test(soopId)) return fail(res, 400, 'SOOP 아이디가 올바르지 않습니다 (영문·숫자·_·.·-).');
    if (isAllowed(soopId)) return fail(res, 409, '이미 등록된 SOOP 아이디입니다.');
    store.data.allowlist.push({ soopId, note, addedAt: nowIso(), addedBy: req.auth.user.username });
    // 이미 로그인했다가 막혀 있던 연결이 있으면 바로 승인한다.
    for (const s of liveStreamers()) {
      if (!s.selfRegistered || isApproved(s) || s.soopId?.toLowerCase() !== soopId.toLowerCase()) continue;
      s.approved = true; s.approvedAt = nowIso(); s.label = s.label || note || s.nickname || soopId;
      pushNotice(s.id, 'success', '운영자 등록 완료! 이제 후원이 게임에 반영됩니다.');
    }
    await store.save(); await store.audit(req.auth.user.username, 'allowlist_added', { soopId });
    res.status(201).json({ ok: true, allowlist: store.data.allowlist });
  });
  app.delete('/api/admin/allowlist/:soopId', auth, async (req, res) => {
    const id = String(req.params.soopId || '').toLowerCase();
    const before = store.data.allowlist.length;
    store.data.allowlist = store.data.allowlist.filter(a => a.soopId.toLowerCase() !== id);
    if (store.data.allowlist.length === before) return fail(res, 404, '목록에 없는 SOOP 아이디입니다.');
    // 그 SOOP 계정으로 스스로 가입한 연결은 바로 막는다.
    for (const s of liveStreamers()) if (s.selfRegistered && s.soopId?.toLowerCase() === id) s.approved = false;
    await store.save(); await store.audit(req.auth.user.username, 'allowlist_removed', { soopId: req.params.soopId });
    res.json({ ok: true, allowlist: store.data.allowlist });
  });
  app.delete('/api/admin/streamers/:id', auth, async (req, res) => {
    const s = liveStreamers().find(x => x.id === req.params.id);
    if (!s) return fail(res, 404, '스트리머를 찾을 수 없습니다.');
    await unlinkStreamer(s, req.auth.user.username, '관리자가 삭제함');
    res.json({ ok: true });
  });
  // 시험용 감자 채팅: 실제 채팅 없이 "감자" 채팅 count개가 들어온 것처럼 넣는다. 감자 채팅 시간(potatoChat 후원 뒤)에만 들어간다.
  app.post('/api/admin/streamers/:id/test-potato-chat', auth, async (req, res) => {
    const s = liveStreamers().find(x => x.id === req.params.id && x.active);
    if (!s) return fail(res, 404, '활성 스트리머를 찾을 수 없습니다.');
    const count = Number(req.body?.count);
    if (!Number.isSafeInteger(count) || count <= 0 || count > 1000) return fail(res, 400, '채팅 수는 1~1000이어야 합니다.');
    const r = addPotatoChat(s.id, count);
    if (!r.active) return fail(res, 409, '감자 채팅 시간이 아닙니다. 먼저 감자 채팅 후원(테스트 별풍선)을 보내고 게임에 적용된 뒤 누르세요.');
    await store.audit(`${req.auth.user.username}:test`, 'test_potato_chat', { count, added: r.added });
    res.json({ ok: true, ...r });
  });
  // 시험용 후원: 실제 후원과 같은 경로로 작업과 알림을 만든다.
  app.post('/api/admin/streamers/:id/test-donation', auth, async (req, res) => {
    const s = liveStreamers().find(x => x.id === req.params.id && x.active);
    if (!s) return fail(res, 404, '활성 스트리머를 찾을 수 없습니다.');
    const count = Number(req.body?.count);
    const kind = DONATION_KINDS[req.body?.kind] ? req.body.kind : 'balloon';
    // 관리자 시험은 승인 전에도 보낼 수 있다 (승인하기 전에 게임 연결을 확인할 때).
    const r = await recordDonation(s, { eventId: `test-${crypto.randomUUID()}`, count, kind, donorNickname: '테스트', actor: `${req.auth.user.username}:test`, allowUnapproved: true });
    res.status(r.status).json(r.body);
  });
  // 효과 시험: 보상표 effects 목록의 효과 하나를 후원 없이 바로 게임에 보낸다 (룰렛 칸 효과를 하나씩 확인할 때).
  const DEFAULT_GAME = 'potato-please';
  app.get('/api/admin/effects', auth, (req, res) => {
    const game = GAME_ID_RE.test(String(req.query.game || '')) ? String(req.query.game) : DEFAULT_GAME;
    res.json({ ok: true, game, effects: listEffects(rules.get(game)) });
  });
  // 효과 숫자 설정 바꾸기 (예: 수호천사 성공 확률). 규칙 파일에서 그 효과가 적힌 한 줄의 숫자만 바꿔서 주석과 배치는 그대로 둔다.
  const EDITABLE = { '수호천사': { chance: [0, 1] } };
  app.get('/api/admin/effect-settings', auth, (_req, res) => {
    const cfg = rules.get(DEFAULT_GAME);
    const out = Object.entries(EDITABLE).map(([name, keys]) => ({ name, values: Object.fromEntries(Object.keys(keys).map(k => [k, cfg?.effects?.[name]?.params?.[k] ?? null])) }));
    res.json({ ok: true, settings: out });
  });
  app.post('/api/admin/effect-settings', auth, async (req, res) => {
    const name = String(req.body?.effect || ''), key = String(req.body?.key || ''), value = Number(req.body?.value);
    const range = EDITABLE[name]?.[key];
    if (!range) return fail(res, 400, '바꿀 수 없는 설정입니다.');
    if (!Number.isFinite(value) || value < range[0] || value > range[1]) return fail(res, 400, `${range[0]}~${range[1]} 사이 숫자여야 합니다.`);
    const file = path.join(configDir, 'rules', `${DEFAULT_GAME}.json`);
    const text = fs.readFileSync(file, 'utf8');
    const lines = text.split('\n');
    const idx = lines.findIndex(l => !l.trimStart().startsWith('//') && l.includes(`"${name}"`) && l.includes('"params"'));
    const keyRe = new RegExp(`("${key}"\\s*:\\s*)(-?\\d+(?:\\.\\d+)?)`);
    if (idx < 0 || !keyRe.test(lines[idx])) return fail(res, 409, `규칙 파일에서 "${name}"의 ${key} 줄을 찾지 못했습니다. 파일에서 직접 바꿔 주세요.`);
    lines[idx] = lines[idx].replace(keyRe, `$1${Math.round(value * 1000) / 1000}`);
    const tmp = `${file}.tmp`;
    fs.writeFileSync(tmp, lines.join('\n'), 'utf8'); fs.renameSync(tmp, file);
    await store.audit(req.auth.user.username, 'effect_setting', { effect: name, key, value });
    res.json({ ok: true, value: rules.get(DEFAULT_GAME)?.effects?.[name]?.params?.[key] ?? null });
  });
  app.post('/api/admin/streamers/:id/test-effect', auth, async (req, res) => {
    const s = liveStreamers().find(x => x.id === req.params.id && x.active);
    if (!s) return fail(res, 404, '활성 스트리머를 찾을 수 없습니다.');
    const name = String(req.body?.effect || '').slice(0, 40);
    const game = GAME_ID_RE.test(String(s.game || '')) ? s.game : DEFAULT_GAME;
    if (!listEffects(rules.get(game)).some(e => e.name === name)) return fail(res, 400, `효과 "${name}"을(를) 보상표 effects 목록에서 찾지 못했습니다.`);
    const job = { id: crypto.randomUUID(), streamerId: s.id, game: null, kind: 'test', count: 1, effect: name, status: 'PENDING', createdAt: nowIso(), updatedAt: nowIso(), attempts: 0, createdBy: `${req.auth.user.username}:test` };
    store.data.jobs.unshift(job);
    donorTexts.set(job.id, { text: `[테스트] ${name}`, at: Date.now() });
    await store.save(); await store.audit(`${req.auth.user.username}:test`, 'test_effect', { effect: name });
    wake(s.id);
    res.status(201).json({ ok: true, jobId: job.id });
  });
  // retry = 다시 지급 대기로, review = 확인 필요로 표시, dismiss = 확인 완료(끝남으로 정리)
  for (const [action, status] of [['retry', 'PENDING'], ['review', 'REVIEW'], ['dismiss', 'DISMISSED']]) {
    app.post(`/api/admin/jobs/:id/${action}`, auth, async (req, res) => {
      const j = store.data.jobs.find(x => x.id === req.params.id);
      if (!j) return fail(res, 404, '작업을 찾을 수 없습니다.');
      j.status = status; j.updatedAt = nowIso(); j.leaseUntil = null; j.completedAt = DONE.includes(status) ? nowIso() : null; if (status === 'PENDING') j.lastError = null;
      await store.save(); await store.audit(req.auth.user.username, `job_${action}`, { jobId: j.id });
      wake(j.streamerId);
      res.json({ ok: true, job: publicJob(j) });
    });
  }

  // ── 후원 기록 ─────────────────────────────────────────────────────────
  // 후원 1건을 기록하고 지급 대기 작업을 만든다. 보상 계산은 게임이 폴링할 때(어떤 게임인지 알 때) 한다.
  // 후원자 닉네임은 알림 문구에만 쓰고 후원 기록·작업·감사 로그에는 저장하지 않는다. 같은 스트리머의 같은 eventId는 한 번만 처리한다.
  const cleanNick = v => String(v ?? '').replace(/[\u0000-\u001f\u007f<>]/g, '').trim().slice(0, 20) || '익명';
  // headline: 후원자 닉네임 대신 쓸 알림 문구 (스트리머 직접 지급). audit=false면 감사 로그에 남기지 않는다 (직접 지급은 3일 보관 기록에만 남긴다).
  async function recordDonation(streamer, { eventId, count, kind, donorNickname, actor, allowUnapproved = false, headline, audit = true }) {
    if (!isApproved(streamer) && !allowUnapproved) return { status: 403, body: { ok: false, error: '관리자 승인 대기 중이라 후원을 반영하지 않습니다.' } };
    if (!DONATION_KINDS[kind]) kind = 'balloon';
    if (!eventId || eventId.length > 200 || !Number.isSafeInteger(count) || count <= 0 || count > 1_000_000) return { status: 400, body: { ok: false, error: '후원 이벤트 데이터가 올바르지 않습니다.' } };
    if (store.data.donations.some(d => d.streamerId === streamer.id && d.eventId === eventId)) return { status: 200, body: { ok: true, duplicate: true } };
    const donation = { id: crypto.randomUUID(), streamerId: streamer.id, eventId, kind, count, receivedAt: nowIso() };
    store.data.donations.unshift(donation);
    const job = { id: crypto.randomUUID(), streamerId: streamer.id, game: null, kind, count, donationId: donation.id, status: 'PENDING', createdAt: nowIso(), updatedAt: nowIso(), attempts: 0, createdBy: actor };
    store.data.jobs.unshift(job);
    if (headline) donorTexts.set(job.id, { text: String(headline).slice(0, 120), at: Date.now() });
    else if (donorNickname !== undefined) donorTexts.set(job.id, { text: `${cleanNick(donorNickname)}님이 ${DONATION_KINDS[kind]} ${count}개를 후원했습니다.`, at: Date.now() });
    await store.save(); if (audit) await store.audit(actor, 'donation_received', { eventId, kind, count });
    wake(streamer.id);
    return { status: 201, body: { ok: true, donationId: donation.id } };
  }

  // 서버 간 연동용 (공용 DONATION_INGEST_TOKEN). streamerId로 대상 스트리머를 지정한다.
  app.post('/api/ingest/donation', async (req, res) => {
    if (!ingestToken || !safeEqual(req.get('X-Donation-Token'), ingestToken)) return fail(res, 401, '후원 수신 인증 실패');
    const s = liveStreamers().find(x => x.active && x.id === String(req.body?.streamerId || ''));
    if (!s) return fail(res, 404, '스트리머를 찾을 수 없습니다.');
    const r = await recordDonation(s, { eventId: String(req.body?.eventId || '').trim(), count: Number(req.body?.count), kind: req.body?.kind, actor: 'ingest' });
    res.status(r.status).json(r.body);
  });

  // 연동 해제: 토큰과 식별 정보를 지우고, 대기 중인 작업은 확인 필요로 돌린다.
  // keepAgent: 게임에서 해제할 때. SOOP 정보만 지우고 게임 연결 토큰은 남겨서 다시 연동(F9)할 수 있게 한다.
  async function unlinkStreamer(s, actor, reason, { keepAgent = false } = {}) {
    for (const j of store.data.jobs) if (j.streamerId === s.id && ['PENDING', 'RETRY', 'LEASED'].includes(j.status)) { j.status = 'REVIEW'; j.lastError = `연결 해제: ${reason}`; j.updatedAt = nowIso(); }
    const soopFields = { soopId: null, nickname: null, soopAuth: null, linkKeyHash: null, linkInstance: null, loginTicketHash: null, loginTicketExpiresAt: null, sdkState: null, sdkError: null, verifiedAt: null, linkedAt: null, successAnnouncedInstance: null, unlinkedAt: nowIso() };
    Object.assign(s, soopFields, keepAgent ? {} : { deleted: true, active: false, label: null, agentTokenHash: null });
    for (const j of store.data.jobs) if (j.streamerId === s.id) donorTexts.delete(j.id);
    if (!keepAgent) store.data.selfGrants = store.data.selfGrants.filter(g => g.streamerId !== s.id); // 연결을 지우면 직접 지급 기록도 바로 지운다
    notices.delete(s.id);
    potatoChats.delete(s.id);
    wake(s.id);
    await store.save(); await store.audit(actor, 'streamer_unlinked', { streamerId: s.id, reason });
  }

  // ── 게임 모드 (AgentToken) ────────────────────────────────────────────
  const agentStreamer = req => {
    const token = String(req.get('X-Agent-Token') || '');
    if (!token) return null;
    const hash = hashToken(token);
    return liveStreamers().find(s => s.active && s.agentTokenHash && safeEqual(s.agentTokenHash, hash)) || null;
  };
  const gameOf = req => (GAME_ID_RE.test(String(req.body?.game || '')) ? String(req.body.game) : null);
  // 게임 연결 토큰이 안 맞을 때. 모드가 스스로 대처할 수 있게 이유를 code로 구분한다.
  //  - 403 disabled : 관리자가 이 연결을 중지함. 모드는 기다린다 (다시 가입하지 않음). 관리자가 재개하면 그대로 이어진다.
  //  - 401 unknown_token : 서버에 없는 토큰 (관리자가 삭제, uninstall, 14일 미승인 자동 삭제, 다른 서버의 토큰).
  //                        모드는 토큰을 지우고 새로 가입한다 (다시 운영자 승인이 필요하다).
  const agentFail = (req, res) => {
    const token = String(req.get('X-Agent-Token') || '');
    const hash = token ? hashToken(token) : '';
    const paused = hash && liveStreamers().find(s => !s.active && s.agentTokenHash && safeEqual(s.agentTokenHash, hash));
    if (paused) return res.status(403).json({ ok: false, code: 'disabled', error: '운영자가 이 연결을 중지했습니다. 운영자에게 문의하세요.' });
    return res.status(401).json({ ok: false, code: 'unknown_token', error: '게임 연결 토큰이 서버에 없습니다 (삭제되었거나 다른 서버의 토큰).' });
  };

  // 게임 모드의 작업 요청 (롱 폴링). game은 "potato-please" 같은 게임 ID이고, 게임별 보상표로 보상을 계산해 준다.
  // wait=true면 줄 것이 없을 때 응답을 붙잡아 두었다가, 후원이나 알림이 들어오는 즉시 응답한다.
  // 아무 일도 없으면 LONG_POLL_MS 뒤에 빈 응답을 보내고, 모드는 바로 다시 요청한다.
  // unavailable: 게임이 지금 쓸 수 없다고 알려 준 효과 이름 (예: 기계가 없어 machineBreak 불가). 룰렛 칸에서 뺀다.
  function takeWork(s, game, acceptJobs, unavailable = new Set()) {
    const now = Date.now();
    const mine = store.data.jobs.filter(j => j.streamerId === s.id);
    for (const j of mine) {
      if (j.status === 'LEASED' && j.leaseUntil && Date.parse(j.leaseUntil) < now) { j.status = 'RETRY'; j.lastError = '게임 응답 시간 초과. 지급 여부 확인 필요'; j.updatedAt = nowIso(); }
      if (j.status === 'PENDING' && now - Date.parse(j.createdAt) > JOB_MAX_AGE_MS) { j.status = 'EXPIRED'; j.lastError = '게임이 꺼져 있어 오래 대기한 후원. 지급하지 않음'; j.updatedAt = nowIso(); j.completedAt = nowIso(); }
    }
    // 더는 지급할 수 없는 작업(확인 필요 등)의 후원 문구는 버린다.
    for (const j of mine) if (j.status !== 'PENDING') donorTexts.delete(j.id);
    const out = (notices.get(s.id) || []).map(({ kind, message }) => ({ kind, message }));
    notices.delete(s.id);
    const config = rules.get(game);
    // 가장 오래된 대기 작업부터. 보상이 없는 후원(규칙에 안 걸림)은 바로 완료 처리한다.
    // acceptJobs: false = 게임이 메뉴 화면 등이라 지금은 보상을 적용할 수 없음. 알림만 받고 작업은 남겨 둔다.
    let job = null;
    if (config && acceptJobs) {
      for (const j of mine.slice().reverse()) {
        if (j.status !== 'PENDING') continue;
        // 효과 시험 작업은 그 효과 하나만, 후원은 보상표로 계산한다.
        const rewards = attachQuiz(j.effect ? [effectReward(config, j.effect)].filter(Boolean) : computeRewards(config, j.kind, j.count, Math.random, { unavailable }), quizzes.get(game));
        if (!rewards.length && j.effect) {
          j.status = 'FAILED'; j.game = game; j.rewards = []; j.lastError = `효과 "${j.effect}"을(를) 찾지 못함`; j.completedAt = nowIso(); j.updatedAt = nowIso(); donorTexts.delete(j.id);
          continue;
        }
        // 규칙에 안 걸리는 후원은 효과 없이 완료. 후원 문구만 알림으로 보낸다.
        if (!rewards.length) {
          j.status = 'COMPLETED'; j.game = game; j.rewards = []; j.completedAt = nowIso(); j.updatedAt = nowIso();
          const text = donorTexts.get(j.id)?.text; donorTexts.delete(j.id);
          if (text) out.push({ kind: 'donation', message: text });
          continue;
        }
        Object.assign(j, { status: 'LEASED', game, rewards, attempts: j.attempts + 1, leaseUntil: new Date(now + 120_000).toISOString(), updatedAt: nowIso() });
        for (const r of rewards) if (r.rewardType === 'potatoChat') openPotatoChat(s.id, r);
        job = j; break;
      }
    }
    let headline = null;
    if (job) { headline = donorTexts.get(job.id)?.text || null; donorTexts.delete(job.id); }
    // 메뉴 화면이면 감자를 줄 수 없으므로 모아 둔다 (창이 끝나면 버린다).
    const pc = potatoChats.get(s.id);
    const potatoChatState = pc ? { chats: pc.added, max: pc.max || null } : null; // 게임 화면 "채팅 N / 최대 M"
    const potatoChat = acceptJobs ? takePotatoChat(s.id) : 0;
    return { job, headline, out, config, potatoChat, potatoChatState };
  }
  function waitForWork(streamerId, res) {
    return new Promise(resolve => {
      let done = false;
      const finish = () => { if (done) return; done = true; clearTimeout(timer); waiters.get(streamerId)?.delete(finish); resolve(); };
      const timer = setTimeout(finish, longPollMs);
      if (!waiters.has(streamerId)) waiters.set(streamerId, new Set());
      waiters.get(streamerId).add(finish);
      res.on('close', finish);
    });
  }

  app.post('/api/agent/poll', async (req, res) => {
    const s = agentStreamer(req);
    if (!s) return agentFail(req, res);
    const game = gameOf(req);
    if (!game) return fail(res, 400, 'game(게임 ID)이 올바르지 않습니다. 소문자, 숫자, - _ 만 쓸 수 있습니다.');
    const acceptJobs = req.body?.acceptJobs !== false;
    const unavailable = new Set((Array.isArray(req.body?.unavailable) ? req.body.unavailable : []).filter(x => typeof x === 'string' && x.length <= 40).slice(0, 50));
    let closed = false;
    res.on('close', () => { closed = true; });
    s.agentSeenAt = nowIso(); s.lastGame = game;
    let work = takeWork(s, game, acceptJobs, unavailable);
    if (req.body?.wait === true && !work.job && !work.out.length && !work.potatoChat) {
      await store.save();
      await waitForWork(s.id, res);
      // 기다리는 동안 모드가 연결을 끊었으면 작업을 내주지 않는다 (받을 사람이 없는 작업이 LEASED로 묶이지 않게).
      if (closed) return;
      s.agentSeenAt = nowIso();
      work = takeWork(s, game, acceptJobs, unavailable);
    }
    await store.save();
    const { job, headline, out, config, potatoChat, potatoChatState } = work;
    res.json({ ok: true, approval: approvalState(s), job: job && { id: job.id, kind: job.kind, count: job.count, rewards: job.rewards, headline }, notices: out, potatoChat, potatoChatState, link: { loggedIn: Boolean(s.soopAuth?.access), alive: linkState(s) === 'connected', seenAgo: s.sdkSeenAt ? Math.round((Date.now() - Date.parse(s.sdkSeenAt)) / 1000) : null }, publicBaseUrl: publicBaseUrl(), rulesLoaded: Boolean(config), serverTime: nowIso() });
  });  app.post('/api/agent/ack', async (req, res) => {
    const s = agentStreamer(req);
    if (!s) return agentFail(req, res);
    const job = store.data.jobs.find(j => j.id === req.body?.jobId && j.streamerId === s.id);
    if (!job) return fail(res, 404, '작업을 찾을 수 없습니다.');
    const result = req.body?.status;
    // FAILED = 게임이 효과를 쓸 수 없어서 아무것도 주지 않음 (확인할 필요 없음). REVIEW = 지급했는지 모름.
    if (!['COMPLETED', 'FAILED', 'RETRY', 'REVIEW'].includes(result)) return fail(res, 400, '상태가 올바르지 않습니다.');
    if (DONE.includes(job.status)) return res.json({ ok: true, duplicate: true });
    Object.assign(job, { status: result, updatedAt: nowIso(), completedAt: DONE.includes(result) ? nowIso() : null, leaseUntil: null, lastError: result === 'COMPLETED' ? null : String(req.body?.message || '게임 측에서 완료 확인 불가').slice(0, 240) });
    // 게임이 감자 채팅을 시작하지 못했으면 창을 닫는다.
    if (result !== 'COMPLETED' && (job.rewards || []).some(r => r.rewardType === 'potatoChat')) potatoChats.delete(s.id);
    await store.save(); await store.audit(`agent:${s.id}`, 'job_acknowledged', { jobId: job.id, status: result });
    res.json({ ok: true });
  });

  // ── 스트리머 직접 지급 (게임에서 F7) ─────────────────────────────────
  // 보상표(rules)의 별풍선 개수 규칙을 목록으로 주고, 스트리머가 고른 것을 실제 후원과 같은 경로(보상표·룰렛)로 지급한다.
  // 누락된 후원을 스트리머가 직접 채울 때 쓴다. 관리자 페이지에서 누가 무엇을 지급했는지 3일 동안 볼 수 있다 (selfGrants).
  // 직접 지급은 감사 로그에 남기지 않는다 (감사 로그는 10,000건까지 오래 남으므로). 후원자 닉네임은 없다.
  const grantHits = new Map(); // streamerId -> 마지막 지급 시각 (메모리, 연타 방지)
  function grantItems(config) {
    const items = [];
    for (const r of config?.rules ?? []) {
      if (!kindMatches(r.kind, 'balloon')) continue; // F7 목록은 별풍선 개수 기준 (별풍선에 반응하는 규칙만)
      const count = Number(r.eq);
      if (!Number.isSafeInteger(count) || count <= 0 || items.some(i => i.count === count)) continue;
      if (!computeRewards(config, 'balloon', count, () => 0).length) continue; // 효과를 찾지 못하는 규칙(주석 처리된 효과 등)은 뺀다
      let label = r.effect ? String(r.effect) : r.reward === 'roulette' ? String(r.params?.title || '룰렛') : (REWARD_LABELS[r.reward] || String(r.reward));
      if (Number.isFinite(Number(r.params?.min)) && Number.isFinite(Number(r.params?.max))) label += ` ${r.params.min}~${r.params.max}개`;
      items.push({ count, label: label.slice(0, 40) });
    }
    return items.sort((a, b) => a.count - b.count);
  }
  app.post('/api/agent/grants', (req, res) => {
    const s = agentStreamer(req);
    if (!s) return agentFail(req, res);
    const game = gameOf(req);
    if (!game) return fail(res, 400, 'game(게임 ID)이 올바르지 않습니다.');
    res.json({ ok: true, approved: isApproved(s), items: grantItems(rules.get(game)) });
  });
  app.post('/api/agent/grant', async (req, res) => {
    const s = agentStreamer(req);
    if (!s) return agentFail(req, res);
    const game = gameOf(req);
    if (!game) return fail(res, 400, 'game(게임 ID)이 올바르지 않습니다.');
    if (!isApproved(s)) return fail(res, 403, '관리자 승인 대기 중이라 직접 지급을 쓸 수 없습니다.');
    const count = Number(req.body?.count);
    const item = grantItems(rules.get(game)).find(i => i.count === count);
    if (!item) return fail(res, 400, '보상표에 없는 항목입니다. 목록을 다시 불러오세요.');
    if (Date.now() - (grantHits.get(s.id) || 0) < 2000) return fail(res, 429, '너무 빨리 눌렀습니다. 잠시 뒤 다시 시도하세요.');
    grantHits.set(s.id, Date.now());
    const r = await recordDonation(s, { eventId: `self-${crypto.randomUUID()}`, count, kind: 'balloon', actor: `self:${s.id}`, headline: `[직접 지급] ${item.label} (별풍선 ${count}개)`, audit: false });
    if (r.status === 201) {
      store.data.selfGrants.unshift({ id: crypto.randomUUID(), streamerId: s.id, count, label: item.label, game, at: nowIso() });
      store.data.selfGrants = store.data.selfGrants.slice(0, 5000);
      await store.save();
    }
    res.status(r.status).json(r.status === 201 ? { ok: true, count, label: item.label } : r.body);
  });

  // 게임에서 스스로 가입: 토큰이 없는 공용 설치 파일로 설치한 모드가 처음 켜질 때 부른다.
  // 새 게임 연결 토큰을 만들어 준다. F9로 SOOP 로그인했을 때 그 SOOP ID가 허용 목록에 있으면 바로 후원이 연결되고, 없으면 막힌다.
  // 끄기: .env에 SELF_REGISTER=false. 남용 방지: IP당 1시간에 REGISTER_PER_HOUR(기본 5)회, 승인 대기는 최대 REGISTER_MAX_PENDING(기본 200)개.
  const selfRegisterEnabled = String(env.SELF_REGISTER ?? 'true').toLowerCase() !== 'false';
  const registerPerHour = Math.max(1, Number(env.REGISTER_PER_HOUR) || 5);
  const registerMaxPending = Math.max(1, Number(env.REGISTER_MAX_PENDING) || 200);
  const registerHits = new Map(); // ip -> { count, at } (메모리, 1시간)
  app.post('/api/agent/register', async (req, res) => {
    if (!selfRegisterEnabled) return fail(res, 403, '이 서버는 자동 가입을 받지 않습니다. 운영자에게 연결 토큰을 받아 주세요.');
    const ip = req.ip || 'unknown';
    const hit = registerHits.get(ip);
    const fresh = hit && Date.now() - hit.at < 3600_000;
    if (fresh && hit.count >= registerPerHour) return fail(res, 429, '가입 요청이 너무 많습니다. 1시간 뒤에 다시 시도하세요.');
    if (liveStreamers().filter(s => !isApproved(s)).length >= registerMaxPending) return fail(res, 503, '승인 대기 중인 가입이 너무 많습니다. 운영자에게 문의하세요.');
    registerHits.set(ip, { count: (fresh ? hit.count : 0) + 1, at: fresh ? hit.at : Date.now() });
    const agentToken = randomToken(32);
    const s = { id: crypto.randomUUID(), label: null, agentTokenHash: hashToken(agentToken), active: true, approved: false, selfRegistered: true, createdAt: nowIso(), soopId: null, nickname: null };
    store.data.streamers.push(s);
    await store.save(); await store.audit('agent', 'streamer_self_registered', { streamerId: s.id });
    // 승인은 F9로 SOOP 로그인해서 SOOP ID가 확인되는 순간 허용 목록으로 정한다 (/api/link/profile).
    res.status(201).json({ ok: true, agentToken, approval: approvalState(s) }); // 평문 토큰은 이때 한 번만 준다
  });

  // 게임에서 SOOP 연동 시작: 일회용 로그인 주소와 연결 페이지용 세션 키를 발급한다.
  app.post('/api/agent/link/start', async (req, res) => {
    const s = agentStreamer(req);
    if (!s) return agentFail(req, res);
    if (!isSoopConfigured()) return fail(res, 503, '서버에 SOOP 앱 정보(SOOP_CLIENT_ID/SECRET)가 설정되지 않았습니다.');
    const sessionKey = randomToken(32), ticket = randomToken(24);
    Object.assign(s, { linkKeyHash: hashToken(sessionKey), linkInstance: null, loginTicketHash: hashToken(ticket), loginTicketExpiresAt: new Date(Date.now() + LINK_TICKET_MS).toISOString() });
    await store.save(); await store.audit(`agent:${s.id}`, 'link_started', { streamerId: s.id });
    const base = publicBaseUrl();
    res.json({ ok: true, loginUrl: `${base}/link/login?t=${ticket}`, pageUrl: `${base}/link/page`, sessionKey });
  });
  // 게임에서 SOOP 연동 해제(F10): SOOP 토큰과 아이디·닉네임을 지운다. 게임 연결 토큰은 남으므로 F9로 다시 연동할 수 있다.
  app.post('/api/agent/link/remove', async (req, res) => {
    const s = agentStreamer(req);
    if (!s) return agentFail(req, res);
    await unlinkStreamer(s, `agent:${s.id}`, '스트리머가 연동 해제함', { keepAgent: true });
    res.json({ ok: true, removed: true });
  });

  // 스트리머가 모드를 지울 때(uninstall.bat): 이 게임 연결과 SOOP 토큰·아이디·닉네임을 모두 지운다 (관리자 삭제와 같다).
  app.post('/api/agent/unregister', async (req, res) => {
    const s = agentStreamer(req) || (() => {
      // 중지된 연결도 스스로 지울 수 있게 한다.
      const token = String(req.get('X-Agent-Token') || '');
      if (!token) return null;
      const hash = hashToken(token);
      return liveStreamers().find(x => x.agentTokenHash && safeEqual(x.agentTokenHash, hash)) || null;
    })();
    if (!s) return fail(res, 401, '게임 연결 토큰이 올바르지 않거나 이미 지워졌습니다.');
    await unlinkStreamer(s, `agent:${s.id}`, '스트리머가 모드를 삭제함');
    res.json({ ok: true, removed: true });
  });

  // ── 스트리머 브라우저: SOOP 로그인 ─────────────────────────────────────
  const page = (title, body) => `<!doctype html><html lang="ko"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><title>${escapeHtml(title)}</title>
<style>body{font-family:system-ui,"Segoe UI",sans-serif;background:#0e131b;color:#edf3fa;max-width:560px;margin:10vh auto;padding:0 20px;line-height:1.6}main{background:#171f2b;border:1px solid #2b3a4f;border-radius:14px;padding:26px}h1{font-size:20px;margin:0 0 12px}.muted{color:#9aaec4;font-size:14px}a.btn{display:inline-block;margin-top:14px;background:#9bd5b2;color:#102219;padding:12px 18px;border-radius:9px;font-weight:700;text-decoration:none}</style></head><body><main>${body}</main></body></html>`;
  const failPage = () => page('인증 실패', '<h1>인증 실패</h1><p>게임에서 SOOP 연동을 다시 시작해 주세요.</p>');
  const findByTicket = ticket => {
    if (!ticket) return null;
    const hash = hashToken(ticket);
    return liveStreamers().find(s => s.loginTicketHash && safeEqual(s.loginTicketHash, hash) && Date.parse(s.loginTicketExpiresAt) > Date.now()) || null;
  };

  // 연결 이유를 먼저 보여 준 뒤 SOOP 로그인으로 보낸다.
  app.get('/link/login', (req, res) => {
    const ticket = String(req.query.t || '');
    if (!findByTicket(ticket)) return res.status(410).send(failPage());
    res.set('Set-Cookie', `${linkCookieName}=${encodeURIComponent(ticket)}; Path=/; HttpOnly; SameSite=Lax; Max-Age=${LINK_TICKET_MS / 1000}${linkCookieSecure() ? '; Secure' : ''}`);
    res.send(page('SOOP 계정 연결', `<h1>SOOP 계정 연결</h1>
<p>별풍선 등 후원 이벤트를 게임에 반영하기 위해 SOOP 계정을 연결합니다. 후원자 닉네임은 저장하지 않습니다.</p>
<p class="muted">연결 해제: 게임에서 F10 키를 두 번 누르기</p>
<a class="btn" href="${escapeHtml(authorizeUrl())}">SOOP으로 로그인</a>`));
  });
  app.get('/oauth/callback', async (req, res) => {
    const ticket = decodeURIComponent(readCookie(req, linkCookieName) || '');
    const code = String(req.query.code || req.query.authCode || '');
    const s = findByTicket(ticket);
    res.set('Set-Cookie', `${linkCookieName}=; Path=/; HttpOnly; SameSite=Lax; Max-Age=0${linkCookieSecure() ? '; Secure' : ''}`);
    if (!s) return res.status(410).send(failPage());
    if (!code) { pushNotice(s.id, 'error', 'SOOP 연동 실패: SOOP 로그인이 취소되었습니다.'); return res.status(400).send(failPage()); }
    try {
      const t = await exchangeCode(code);
      s.soopAuth = { access: tokenBox.seal(t.accessToken), refresh: tokenBox.seal(t.refreshToken), expiresAt: t.expiresAt };
      s.loginTicketHash = null; s.loginTicketExpiresAt = null; s.linkedAt = nowIso();
      pushNotice(s.id, 'info', 'SOOP 로그인 완료. 방송 채팅에 연결하는 중입니다...');
      await store.save(); await store.audit('soop', 'soop_login_completed', { streamerId: s.id });
      res.send(page('인증 성공', '<h1>인증 성공</h1><p>이 창을 닫아도 됩니다.</p>'));
    } catch (error) {
      console.error('[SOOP 로그인]', error.message);
      pushNotice(s.id, 'error', `SOOP 연동 실패: 로그인 처리 중 오류 (${error.message})`);
      await store.audit('soop', 'soop_login_failed', { streamerId: s.id, error: error.message });
      res.status(502).send(failPage());
    }
  });

  // ── 연결 페이지 (게임 모드가 스트리머 PC에서 브라우저로 연다) ──────────
  const linkPagePath = path.join(publicDir, 'link.html');
  app.get('/link/page', (_req, res) => res.sendFile(linkPagePath));
  const linkFromKey = key => {
    if (!key || typeof key !== 'string' || key.length > 200) return null;
    const hash = hashToken(key);
    return liveStreamers().find(s => s.linkKeyHash && safeEqual(s.linkKeyHash, hash)) || null;
  };
  const isCurrentInstance = (s, id) => Boolean(id && s.linkInstance === id);
  const refreshWarnAt = new Map();

  async function accessTokenFor(s) {
    if (!s.soopAuth?.access) return null;
    if (Date.parse(s.soopAuth.expiresAt) - Date.now() > 10 * 60 * 1000) return tokenBox.open(s.soopAuth.access);
    const refresh = tokenBox.open(s.soopAuth.refresh);
    if (!refresh) return Date.parse(s.soopAuth.expiresAt) > Date.now() ? tokenBox.open(s.soopAuth.access) : null;
    try {
      const t = await refreshTokens(refresh);
      s.soopAuth = { access: tokenBox.seal(t.accessToken), refresh: tokenBox.seal(t.refreshToken || refresh), expiresAt: t.expiresAt };
      await store.save(); await store.audit('soop', 'soop_token_refreshed', { streamerId: s.id });
      return t.accessToken;
    } catch (error) {
      if (error.rejected) {
        // SOOP이 갱신을 거절함(동의 철회, 토큰 폐기): 연동 정보를 모두 지운다.
        // 게임 연결(토큰·승인)은 남긴다. 스트리머는 F9로 SOOP 로그인만 다시 하면 되고, 운영자 승인을 다시 받을 필요가 없다.
        await unlinkStreamer(s, 'soop', `SOOP 토큰 갱신 거절 (HTTP ${error.status})`, { keepAgent: true });
        pushNotice(s.id, 'error', 'SOOP 로그인이 만료되었습니다. F9를 눌러 SOOP 로그인을 다시 해 주세요.');
        return null;
      }
      if (Date.now() - (refreshWarnAt.get(s.id) || 0) > 10 * 60 * 1000) { refreshWarnAt.set(s.id, Date.now()); console.warn(`[SOOP] 토큰 갱신 실패, 다시 시도합니다: ${error.message}`); }
      return Date.parse(s.soopAuth.expiresAt) > Date.now() ? tokenBox.open(s.soopAuth.access) : null;
    }
  }

  app.post('/api/link/session', async (req, res) => {
    const s = linkFromKey(req.body?.key);
    if (!s) return res.status(401).json({ ok: false, status: 'invalid', message: '연결 정보가 없거나 해제되었습니다. 게임에서 SOOP 연동을 다시 하세요.' });
    const instanceId = String(req.body?.instanceId || '').slice(0, 64);
    if (req.body?.claim === true) { s.linkInstance = instanceId; s.linkClaimedAt = nowIso(); }
    else if (!isCurrentInstance(s, instanceId)) return res.json({ ok: true, status: 'stop', message: '다른 연결이 대신 동작 중이라 이 연결은 종료합니다.' });
    s.sdkSeenAt = nowIso();
    s.sdkState = ['connected', 'connecting', 'idle', 'error'].includes(req.body?.state) ? req.body.state : 'idle';
    s.sdkError = req.body?.lastError ? String(req.body.lastError).slice(0, 200) : null;
    // 진단용: 연결 창이 받은 채팅 수와 그중 "감자" 수, 마지막 채팅 시각 (횟수만. 채팅 내용·아이디·닉네임은 받지 않는다)
    const ch = req.body?.chat;
    if (ch && typeof ch === 'object') {
      s.chatSeen = Math.max(0, Math.min(1e9, Math.floor(Number(ch.seen) || 0)));
      s.chatPotato = Math.max(0, Math.min(1e9, Math.floor(Number(ch.potato) || 0)));
      s.chatLastAt = Number(ch.lastAt) > 0 ? new Date(Math.min(Date.now(), Number(ch.lastAt))).toISOString() : null;
    }
    if (s.sdkState === 'error' && s.sdkError && s.errorAnnouncedInstance !== instanceId) {
      s.errorAnnouncedInstance = instanceId;
      pushNotice(s.id, 'error', `SOOP 연동 실패: 방송 채팅에 연결하지 못했습니다 (${s.sdkError}).`);
    }
    const answer = async body => { await store.save(); return res.json({ ok: true, ...body }); };
    if (!s.active) return answer({ status: 'stop', message: '관리자가 이 연결을 중지했습니다.' });
    if (!isAgentOnline(s)) {
      if (Date.now() - Date.parse(s.linkClaimedAt || 0) > 45 * 1000) return answer({ status: 'stop', message: '게임이 켜져 있지 않아 연결을 종료합니다.' });
      return answer({ status: 'waiting', message: '게임 접속을 확인하는 중입니다.' });
    }
    if (!s.soopAuth?.access) return answer({ status: 'waiting', message: s.loginTicketHash ? 'SOOP 로그인을 기다리는 중입니다.' : 'SOOP 로그인이 필요합니다. 게임에서 SOOP 연동을 하세요.' });
    const body = { status: 'ready', clientId: soopConfig().clientId, soopId: s.soopId || null };
    if (req.body?.wantToken === true) {
      const token = await accessTokenFor(s);
      if (!token) return answer({ status: 'waiting', message: 'SOOP 로그인이 만료되었습니다. 게임에서 SOOP 연동을 다시 하세요.' });
      body.accessToken = token;
    }
    return answer(body);
  });

  // SDK의 JOIN 이벤트로 받은 본인 SOOP ID와 닉네임을 저장한다.
  app.post('/api/link/profile', async (req, res) => {
    const s = linkFromKey(req.body?.key);
    if (!s) return fail(res, 401, '연결 정보가 없습니다.');
    if (!isCurrentInstance(s, req.body?.instanceId)) return fail(res, 409, '현재 연결이 아닙니다.');
    const soopId = String(req.body?.userId || '').trim();
    const nickname = String(req.body?.nickname || '').replace(/[\u0000-\u001f\u007f]/g, '').trim().slice(0, 60);
    if (!/^[A-Za-z0-9_.-]{2,100}$/.test(soopId)) return fail(res, 400, 'SOOP ID가 올바르지 않습니다.');
    const taken = liveStreamers().find(x => x.id !== s.id && x.soopId && x.soopId.toLowerCase() === soopId.toLowerCase());
    if (taken) { pushNotice(s.id, 'error', `SOOP 연동 실패: 이 SOOP 계정(${soopId})은 이미 다른 연결에 쓰이고 있습니다.`); return fail(res, 409, '이 SOOP 계정은 이미 다른 연결에 쓰이고 있습니다.'); }
    s.soopId = soopId; if (nickname) s.nickname = nickname; s.verifiedAt = nowIso();
    // 스스로 가입한 연결은 로그인할 때마다 허용 목록을 확인한다 (목록에서 빼면 다음 로그인부터 막힌다).
    if (s.selfRegistered) {
      if (s.allowOnNextLogin) {
        delete s.allowOnNextLogin;
        if (!isAllowed(soopId)) store.data.allowlist.push({ soopId, note: s.nickname || s.label || '', addedAt: nowIso(), addedBy: 'system' });
      }
      const ok = isAllowed(soopId);
      if (ok && !isApproved(s)) { s.approved = true; s.approvedAt = nowIso(); s.label = s.label || s.nickname || soopId; }
      if (!ok) s.approved = false;
    }
    if (s.successAnnouncedInstance !== req.body.instanceId) {
      s.successAnnouncedInstance = req.body.instanceId;
      pushNotice(s.id, isApproved(s) ? 'success' : 'error', isApproved(s) ? `SOOP 연동 성공! ${s.nickname || soopId} 방송의 후원을 받습니다.`
        : `등록되지 않은 SOOP 계정(${soopId})이라 후원을 반영할 수 없습니다. 운영자에게 등록을 요청하세요.`);
    }
    await store.save();
    res.json({ ok: true, soopId, nickname: s.nickname });
  });

  app.post('/api/link/donation', async (req, res) => {
    const s = linkFromKey(req.body?.key);
    if (!s) return fail(res, 401, '연결 정보가 없습니다.');
    if (!isCurrentInstance(s, req.body?.instanceId)) return fail(res, 409, '현재 연결이 아니라서 후원을 기록하지 않았습니다.');
    if (!s.soopId) return fail(res, 409, '아직 방송 정보(SOOP ID)를 받지 못했습니다.');
    const bjId = String(req.body?.bjId || '').trim();
    if (bjId && bjId.toLowerCase() !== s.soopId.toLowerCase()) return fail(res, 403, '다른 방송의 후원입니다.');
    const r = await recordDonation(s, { eventId: String(req.body?.eventId || '').trim(), count: Number(req.body?.count), kind: req.body?.kind, donorNickname: String(req.body?.donorNickname ?? ''), actor: `link:${s.id}` });
    res.status(r.status).json(r.body);
  });

  // 감자 채팅: 연결 창이 1초 동안 모은 "감자" 채팅 수(count)만 보낸다. 창이 열려 있지 않으면 버린다.
  app.post('/api/link/potato', (req, res) => {
    const s = linkFromKey(req.body?.key);
    if (!s) return fail(res, 401, '연결 정보가 없습니다.');
    if (!isCurrentInstance(s, req.body?.instanceId)) return fail(res, 409, '현재 연결이 아닙니다.');
    const count = Number(req.body?.count);
    if (!Number.isSafeInteger(count) || count <= 0 || count > 1000) return fail(res, 400, 'count가 올바르지 않습니다.');
    if (!isApproved(s)) return res.json({ ok: true, active: false, added: 0 });
    res.json({ ok: true, ...addPotatoChat(s.id, count) });
  });
  // "감자" 채팅 count개를 감자 채팅 창에 넣는다. 창이 열려 있지 않으면 버린다.
  function addPotatoChat(streamerId, count) {
    const c = potatoChats.get(streamerId);
    if (!c || Date.now() > c.until + POTATO_CHAT_GRACE_MS) return { active: false, added: 0 };
    let add = count * c.perChat;
    if (c.max) add = Math.max(0, Math.min(add, c.max - c.added));
    c.added += add; c.pending += add;
    if (add) wake(streamerId);
    return { active: true, added: add, leftSeconds: Math.max(0, Math.round((c.until - Date.now()) / 1000)), total: c.added, max: c.max || null };
  }
  // ── 보유 기간 자동 정리 (개인정보처리방침 6항) ────────────────────────
  // 메모리: 1분마다. 게임이 다시 접속하지 않아도 기한이 지나면 지운다.
  //  - 후원자 닉네임 문구: JOB_MAX_AGE_MS(기본 60분) / 게임 알림 문구: 10분 / 감자 채팅: 끝나면 / 로그인 실패 IP: 15분
  // 디스크: 1분마다 확인
  //  - 오래 대기한 후원(PENDING) → REVIEW (지급하지 않음)
  //  - 만료된 관리자 세션 삭제
  //  - 마지막 사용 후 INACTIVE_UNLINK_DAYS(기본 180일)가 지난 스트리머의 SOOP 토큰·아이디·닉네임 삭제 (게임 연결 토큰은 남음)
  //  - 삭제된 스트리머의 남은 기록(내부 ID·시각)은 7일 뒤 완전히 삭제
  //  - 후원·작업 기록은 store.prune()이 7일 뒤 삭제 (완료 여부와 관계없이)
  //  - 서비스 운영 종료일(config/central.json의 serviceEndsAt)이 지나면 모든 스트리머 정보와 기록을 파기
  const INACTIVE_UNLINK_MS = Number(env.INACTIVE_UNLINK_DAYS || 180) * DAY_MS;
  const RECORD_KEEP_MS = 7 * DAY_MS;
  const PENDING_MAX_MS = Number(env.PENDING_MAX_DAYS || 14) * DAY_MS;
  const SELF_GRANT_KEEP_MS = 3 * DAY_MS; // 스트리머 직접 지급 기록 보관 기간 (개인정보처리방침 6항)
  const serviceEndsAt = () => {
    try {
      const v = parseJsonc(fs.readFileSync(path.join(configDir, 'central.json'), 'utf8')).serviceEndsAt;
      if (!v) return null;
      // 날짜만 적으면 그날 끝(한국 시간 23:59:59)까지 운영한다.
      const t = Date.parse(/^\d{4}-\d{2}-\d{2}$/.test(v) ? `${v}T23:59:59+09:00` : v);
      return Number.isNaN(t) ? null : t;
    } catch { return null; }
  };
  const lastUsedAt = s => Math.max(...[s.agentSeenAt, s.sdkSeenAt, s.verifiedAt, s.linkedAt, s.createdAt].map(v => Date.parse(v || '') || 0));
  function sweepMemory(now = Date.now()) {
    for (const [id, d] of donorTexts) if (now - d.at > JOB_MAX_AGE_MS) donorTexts.delete(id);
    for (const [sid, list] of notices) {
      const keep = list.filter(e => now - Date.parse(e.at) < NOTICE_MAX_AGE_MS);
      if (keep.length) notices.set(sid, keep); else notices.delete(sid);
    }
    for (const [sid, c] of potatoChats) if (now > c.until + POTATO_CHAT_GRACE_MS) potatoChats.delete(sid);
    for (const [ip, f] of failedLogins) if (now - f.at > FAILED_LOGIN_MAX_AGE_MS) failedLogins.delete(ip);
    for (const [ip, h] of registerHits) if (now - h.at > 3600_000) registerHits.delete(ip);
  }
  async function purgeAll(reason) {
    for (const s of liveStreamers()) await unlinkStreamer(s, 'system', reason);
    store.data.streamers = [];
    store.data.sessions = [];
    store.data.audit = [];
    store.data.selfGrants = [];
    donorTexts.clear(); notices.clear(); potatoChats.clear(); failedLogins.clear();
    await store.purgeRecords();
    store.data.serviceEndedAt = nowIso();
    await store.save();
    console.log(`[보유 기간] ${reason}: 스트리머 정보, 후원·작업 기록, 감사 로그를 모두 파기했습니다. (관리자 계정은 남김)`);
  }
  async function runRetention(now = Date.now()) {
    sweepMemory(now);
    const end = serviceEndsAt();
    if (end && now > end) {
      if (!store.data.serviceEndedAt) await purgeAll('서비스 운영 종료');
      return;
    }
    let changed = false;
    for (const j of store.data.jobs) {
      if (j.status === 'PENDING' && now - Date.parse(j.createdAt) > JOB_MAX_AGE_MS) { j.status = 'EXPIRED'; j.lastError = '게임이 꺼져 있어 오래 대기한 후원. 지급하지 않음'; j.updatedAt = nowIso(); j.completedAt = nowIso(); changed = true; }
    }
    const grants = store.data.selfGrants.filter(g => now - Date.parse(g.at) < SELF_GRANT_KEEP_MS);
    if (grants.length !== store.data.selfGrants.length) { store.data.selfGrants = grants; changed = true; }
    const sessions = store.data.sessions.filter(s => Date.parse(s.expiresAt) > now);
    if (sessions.length !== store.data.sessions.length) { store.data.sessions = sessions; changed = true; }
    for (const s of liveStreamers()) {
      // 스스로 가입했는데 PENDING_MAX_DAYS(기본 14일) 안에 승인되지 않은 연결은 지운다 (SOOP 정보 포함).
      if (!isApproved(s) && now - (Date.parse(s.createdAt || '') || 0) > PENDING_MAX_MS) {
        await unlinkStreamer(s, 'system', `${Math.round(PENDING_MAX_MS / DAY_MS)}일 동안 승인되지 않음`);
        continue;
      }
      if ((s.soopId || s.nickname || s.soopAuth) && now - lastUsedAt(s) > INACTIVE_UNLINK_MS) {
        await unlinkStreamer(s, 'system', `${Math.round(INACTIVE_UNLINK_MS / DAY_MS)}일 동안 사용하지 않음`, { keepAgent: true });
      }
    }
    const streamers = store.data.streamers.filter(s => !s.deleted || now - (Date.parse(s.unlinkedAt || '') || 0) < RECORD_KEEP_MS);
    if (streamers.length !== store.data.streamers.length) { store.data.streamers = streamers; changed = true; }
    await store.prune();
    await store.save(); // 바뀐 파일만 다시 쓴다 (prune 결과와 위의 변경 반영)
    return changed;
  }
  const retentionMs = options.retentionIntervalMs ?? 60_000;
  if (retentionMs > 0) {
    runRetention().catch(e => console.error('[보유 기간] 정리 실패', e));
    setInterval(() => runRetention().catch(e => console.error('[보유 기간] 정리 실패', e)), retentionMs).unref();
  }

  app.get('/admin', (_req, res) => res.sendFile(path.join(publicDir, 'admin.html')));
  app.use((err, _req, res, _next) => { console.error('[server error]', err?.stack || err); fail(res, 500, '서버 내부 오류가 발생했습니다. 서버 로그를 확인하세요.'); });

  return { app, store, rules, notices, runRetention, donorTexts, potatoChats };
}








