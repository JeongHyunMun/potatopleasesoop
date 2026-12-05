import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

process.env.SOOP_CLIENT_ID = 'test-client';
process.env.SOOP_CLIENT_SECRET = 'test-secret';
const { createApp } = await import('../src/server.js');

const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'pp-'));
const configDir = path.join(tmp, 'config');
fs.mkdirSync(path.join(configDir, 'rules'), { recursive: true });
fs.writeFileSync(path.join(configDir, 'central.json'), '{"publicBaseUrl":"http://127.0.0.1:9"}');
fs.writeFileSync(path.join(configDir, 'rules', 'potato-please.json'), JSON.stringify({ effects: { '탈진': { reward: 'exhaust', params: { seconds: 30 } } }, rules: [
  { kind: 'balloon', min: 10, reward: 'bonus', per: 10, max: 5 },
  { kind: 'subscribe', reward: 'gift' },
  { kind: 'sticker', eq: 20, reward: 'potatoChat', params: { seconds: 60, perChat: 2, max: 5 } }
] }));

const { app, store, runRetention, donorTexts, potatoChats } = await createApp({
  dataDir: path.join(tmp, 'data'), configDir, retentionIntervalMs: 0,
  env: { SESSION_SECRET: 'x'.repeat(40), ADMIN_USERNAME: 'owner', ADMIN_PASSWORD: 'longpassword1', DONATION_INGEST_TOKEN: 'ingest-secret', LONG_POLL_MS: '1500' }
});
const server = app.listen(0, '127.0.0.1');
await new Promise(r => server.once('listening', r));
const base = `http://127.0.0.1:${server.address().port}`;
test.after(() => server.close());

const call = async (method, url, { body, headers } = {}) => {
  const r = await fetch(base + url, { method, headers: { 'Content-Type': 'application/json', ...headers }, body: body ? JSON.stringify(body) : undefined });
  return { status: r.status, data: await r.json().catch(() => ({})), headers: r.headers };
};

test('관리자 로그인과 스트리머 등록, 후원부터 지급까지 전체 흐름', async () => {
  assert.equal((await call('GET', '/api/admin/overview')).status, 401);
  assert.equal((await call('POST', '/api/login', { body: { username: 'owner', password: 'wrong' } })).status, 401);
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  assert.equal(login.status, 200);
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };

  assert.equal((await call('POST', '/api/admin/streamers', { body: { label: 'x' }, headers: { Cookie: admin.Cookie } })).status, 403, 'CSRF 없으면 거부');
  const created = await call('POST', '/api/admin/streamers', { body: { label: '내 채널' }, headers: admin });
  assert.equal(created.status, 201);
  const agent = { 'X-Agent-Token': created.data.agentToken };
  assert.ok(!fs.readFileSync(path.join(tmp, 'data', 'db.json'), 'utf8').includes(created.data.agentToken), '토큰 평문은 저장하지 않는다');

  assert.equal((await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: { 'X-Agent-Token': 'bad' } })).status, 401);
  assert.equal((await call('POST', '/api/agent/poll', { body: { game: 'Bad Game!' }, headers: agent })).status, 400);
  const first = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(first.data.job, null);
  assert.equal(first.data.rulesLoaded, true);

  const start = await call('POST', '/api/agent/link/start', { body: {}, headers: agent });
  assert.equal(start.status, 200);
  assert.match(start.data.loginUrl, /\/link\/login\?t=/);
  const key = start.data.sessionKey;

  // SOOP 로그인을 마친 상태를 흉내 낸다 (실제 토큰 교환은 SOOP 서버가 필요).
  const streamer = store.data.streamers[0];
  streamer.soopAuth = { access: 'enc', refresh: 'enc', expiresAt: new Date(Date.now() + 3600_000).toISOString() };
  const inst = 'instance-1';
  const session = await call('POST', '/api/link/session', { body: { key, instanceId: inst, claim: true, state: 'idle' } });
  assert.equal(session.data.status, 'ready');
  assert.equal(session.data.clientId, 'test-client');
  assert.equal((await call('POST', '/api/link/session', { body: { key, instanceId: 'other', claim: false } })).data.status, 'stop');

  assert.equal((await call('POST', '/api/link/donation', { body: { key, instanceId: inst, eventId: 'e0', kind: 'balloon', count: 5 } })).status, 409, 'SOOP ID 확인 전에는 거부');
  assert.equal((await call('POST', '/api/link/profile', { body: { key, instanceId: inst, userId: 'mybj', nickname: '스트리머' } })).status, 200);

  const don = { key, instanceId: inst, eventId: 'e1', kind: 'balloon', count: 25, bjId: 'mybj', donorNickname: '러린' };
  assert.equal((await call('POST', '/api/link/donation', { body: don })).status, 201);
  assert.equal((await call('POST', '/api/link/donation', { body: don })).data.duplicate, true);
  assert.equal((await call('POST', '/api/link/donation', { body: { ...don, eventId: 'e2', bjId: 'other' } })).status, 403);
  assert.equal((await call('POST', '/api/link/donation', { body: { ...don, eventId: 'e3', count: 3 } })).status, 201); // 규칙에 안 걸림

  const poll = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(poll.data.job.kind, 'balloon');
  assert.deepEqual(poll.data.job.rewards, [{ rewardType: 'bonus', amount: 2 }]);
  assert.equal(poll.data.job.headline, '러린님이 별풍선 25개를 후원했습니다.', '후원 문구는 효과와 같은 작업에 붙어서 온다');
  assert.deepEqual(poll.data.notices.filter(n => n.kind === 'donation'), [], '후원 문구는 따로 알림으로 오지 않는다');

  const again = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(again.data.job, null, '리스 중인 작업은 다시 주지 않는다');
  // 규칙에 안 걸리는 후원(3개)은 효과 없이 완료되고, 후원 문구만 알림으로 한 번 온다.
  assert.deepEqual(again.data.notices.filter(n => n.kind === 'donation').map(n => n.message), ['러린님이 별풍선 3개를 후원했습니다.']);
  const third = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.deepEqual(third.data.notices.filter(n => n.kind === 'donation'), [], '후원 문구는 한 번만 전달');

  assert.equal((await call('POST', '/api/agent/ack', { body: { jobId: poll.data.job.id, status: 'COMPLETED' }, headers: agent })).status, 200);
  assert.equal(store.data.jobs.find(j => j.id === poll.data.job.id).status, 'COMPLETED');
  assert.equal(store.data.jobs.filter(j => j.count === 3)[0].status, 'COMPLETED', '보상 없는 후원은 자동 완료');

  await call('POST', '/api/link/donation', { body: { ...don, eventId: 'e4', kind: 'subscribe', count: 1 } });
  const sub = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.deepEqual(sub.data.job.rewards, [{ rewardType: 'gift', amount: 1 }]);

  // 다른 게임(보상표 없음)은 작업을 가져가지 못한다.
  const other = await call('POST', '/api/agent/poll', { body: { game: 'no-rules' }, headers: agent });
  assert.equal(other.data.job, null);
  assert.equal(other.data.rulesLoaded, false);

  const disk = fs.readdirSync(path.join(tmp, 'data')).map(f => fs.readFileSync(path.join(tmp, 'data', f), 'utf8')).join('\n');
  assert.ok(!disk.includes('러린'), '후원자 닉네임은 디스크에 저장되지 않는다');
});

test('eq 규칙, params 전달, acceptJobs=false, 관리자 테스트 후원', async () => {
  fs.writeFileSync(path.join(configDir, 'rules', 'eq-game.json'), JSON.stringify({ rules: [
    { kind: 'balloon', eq: 3, reward: 'machineBreak', params: { seconds: 60 } },
    { kind: 'balloon', eq: 4, reward: 'exhaust' }
  ] }));
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: 'eq' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const id = created.data.streamer.id;

  for (const n of [5, 3]) assert.equal((await call('POST', `/api/admin/streamers/${id}/test-donation`, { body: { count: n }, headers: admin })).status, 201);
  assert.equal((await call('POST', `/api/admin/streamers/${id}/test-donation`, { body: { count: 1 }, headers: { Cookie: admin.Cookie } })).status, 403);

  const waiting = await call('POST', '/api/agent/poll', { body: { game: 'eq-game', acceptJobs: false }, headers: agent });
  assert.equal(waiting.data.job, null, '메뉴 화면에서는 작업을 주지 않는다');
  assert.deepEqual(waiting.data.notices, [], '메뉴 화면에서는 후원 문구도 보류된다');

  const poll = await call('POST', '/api/agent/poll', { body: { game: 'eq-game' }, headers: agent });
  assert.equal(poll.data.job.count, 3, '5개는 규칙에 없어 자동 완료, 3개만 지급');
  assert.equal(poll.data.job.headline, '테스트님이 별풍선 3개를 후원했습니다.');
  assert.deepEqual(poll.data.notices.filter(n => n.kind === 'donation').map(n => n.message), ['테스트님이 별풍선 5개를 후원했습니다.']);
  assert.deepEqual(poll.data.job.rewards, [{ rewardType: 'machineBreak', amount: 1, params: { seconds: 60 } }]);
});

test('롱 폴링: 후원이 들어오면 붙잡아 둔 요청에 바로 응답하고, 없으면 시간이 지나 빈 응답', async () => {
  fs.writeFileSync(path.join(configDir, 'rules', 'lp-game.json'), JSON.stringify({ rules: [{ kind: 'balloon', eq: 7, reward: 'fine' }] }));
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: 'lp' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };

  let t = Date.now();
  const empty = await call('POST', '/api/agent/poll', { body: { game: 'lp-game', wait: true }, headers: agent });
  assert.equal(empty.data.job, null);
  assert.ok(Date.now() - t >= 1400, '줄 것이 없으면 LONG_POLL_MS 동안 기다린다');

  t = Date.now();
  const held = call('POST', '/api/agent/poll', { body: { game: 'lp-game', wait: true }, headers: agent });
  await new Promise(r => setTimeout(r, 200));
  await call('POST', `/api/admin/streamers/${created.data.streamer.id}/test-donation`, { body: { count: 7 }, headers: admin });
  const got = await held;
  assert.ok(Date.now() - t < 1000, `후원 즉시 응답해야 한다 (${Date.now() - t}ms)`);
  assert.equal(got.data.job.count, 7);
  assert.equal(got.data.job.headline, '테스트님이 별풍선 7개를 후원했습니다.');
  assert.deepEqual(got.data.job.rewards, [{ rewardType: 'fine', amount: 1 }]);
});

test('작업 정리: 실패(FAILED)는 확인 필요로 남지 않고, 확인 필요는 관리자가 확인 완료로 정리한다', async () => {
  fs.writeFileSync(path.join(configDir, 'rules', 'st-game.json'), JSON.stringify({ rules: [{ kind: 'balloon', eq: 3, reward: 'machineBreak' }] }));
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: 'st' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const sid = created.data.streamer.id;
  const health = async () => (await call('GET', '/health')).data;
  const before = await health();

  // 1) 효과를 못 씀 → FAILED. 확인 필요 수가 늘지 않는다.
  await call('POST', `/api/admin/streamers/${sid}/test-donation`, { body: { count: 3 }, headers: admin });
  const a = await call('POST', '/api/agent/poll', { body: { game: 'st-game' }, headers: agent });
  assert.equal((await call('POST', '/api/agent/ack', { body: { jobId: a.data.job.id, status: 'FAILED', message: '고장낼 수 있는 기계가 없습니다.' }, headers: agent })).status, 200);
  let h = await health();
  assert.equal(h.reviewJobs, before.reviewJobs, 'FAILED는 확인 필요로 세지 않는다');
  assert.equal(h.queuedJobs, before.queuedJobs, 'FAILED는 지급 대기로 세지 않는다');
  assert.equal(store.data.jobs.find(j => j.id === a.data.job.id).status, 'FAILED');

  // 2) 지급했는지 모름 → REVIEW. 확인 필요로 센다. 관리자가 확인 완료하면 빠진다.
  await call('POST', `/api/admin/streamers/${sid}/test-donation`, { body: { count: 3 }, headers: admin });
  const b = await call('POST', '/api/agent/poll', { body: { game: 'st-game' }, headers: agent });
  await call('POST', '/api/agent/ack', { body: { jobId: b.data.job.id, status: 'REVIEW', message: '중간 오류' }, headers: agent });
  h = await health();
  assert.equal(h.reviewJobs, before.reviewJobs + 1);
  assert.equal((await call('POST', `/api/admin/jobs/${b.data.job.id}/dismiss`, { headers: { Cookie: admin.Cookie } })).status, 403, 'CSRF 없으면 거부');
  assert.equal((await call('POST', `/api/admin/jobs/${b.data.job.id}/dismiss`, { headers: admin })).status, 200);
  h = await health();
  assert.equal(h.reviewJobs, before.reviewJobs, '확인 완료하면 확인 필요에서 빠진다');
  const dismissed = store.data.jobs.find(j => j.id === b.data.job.id);
  assert.equal(dismissed.status, 'DISMISSED');
  assert.ok(dismissed.completedAt, '끝난 작업으로 기록된다');
  // 끝난 작업에 늦게 온 보고는 무시한다
  assert.equal((await call('POST', '/api/agent/ack', { body: { jobId: b.data.job.id, status: 'COMPLETED' }, headers: agent })).data.duplicate, true);
});
test('연결 창 진단: 받은 채팅 수와 "감자" 수, 멈춘 이유가 관리자 화면에 보인다', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '진단' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  const start = await call('POST', '/api/agent/link/start', { body: {}, headers: agent });
  const key = start.data.sessionKey, inst = 'diag-1';
  const lastAt = Date.now() - 5000;
  await call('POST', '/api/link/session', { body: { key, instanceId: inst, claim: true, state: 'connected', chat: { seen: 12, potato: 3, lastAt } } });
  let ov = await call('GET', '/api/admin/overview', { headers: admin });
  let me = ov.data.streamers.find(x => x.id === created.data.streamer.id);
  assert.equal(me.chatSeen, 12);
  assert.equal(me.chatPotato, 3);
  assert.equal(Date.parse(me.chatLastAt), lastAt);
  assert.ok(me.linkSeenAt);
  await call('POST', '/api/link/session', { body: { key, instanceId: inst, claim: false, state: 'idle', lastError: '연결 창 멈춤: 테스트', chat: { seen: 12, potato: 3, lastAt } } });
  ov = await call('GET', '/api/admin/overview', { headers: admin });
  me = ov.data.streamers.find(x => x.id === created.data.streamer.id);
  assert.equal(me.linkError, '연결 창 멈춤: 테스트');
  // 게임에는 연결 창 상태가 같이 간다
  const poll = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(typeof poll.data.link.alive, 'boolean');
});
test('테스트 감자 채팅: 감자 채팅 시간에만 들어가고, 게임에는 실제 채팅과 같은 경로로 간다', async () => {
  fs.writeFileSync(path.join(configDir, 'rules', 'pc-game.json'), JSON.stringify({ rules: [{ kind: 'balloon', eq: 2, reward: 'potatoChat', params: { seconds: 60, perChat: 1, max: 15 } }] }));
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '감자 채팅 시험' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const sid = created.data.streamer.id;
  // 감자 채팅 시간 전에는 거부
  assert.equal((await call('POST', `/api/admin/streamers/${sid}/test-potato-chat`, { body: { count: 5 }, headers: admin })).status, 409);
  // 감자 채팅 후원 → 게임이 가져가면 창이 열린다
  await call('POST', `/api/admin/streamers/${sid}/test-donation`, { body: { count: 2 }, headers: admin });
  const job = await call('POST', '/api/agent/poll', { body: { game: 'pc-game' }, headers: agent });
  assert.equal(job.data.job.rewards[0].rewardType, 'potatoChat');
  assert.equal((await call('POST', `/api/admin/streamers/${sid}/test-potato-chat`, { body: { count: 5 }, headers: { Cookie: admin.Cookie } })).status, 403, 'CSRF 없으면 거부');
  const r1 = await call('POST', `/api/admin/streamers/${sid}/test-potato-chat`, { body: { count: 10 }, headers: admin });
  assert.equal(r1.data.added, 10);
  const r2 = await call('POST', `/api/admin/streamers/${sid}/test-potato-chat`, { body: { count: 10 }, headers: admin });
  assert.equal(r2.data.added, 5, 'max(15)를 넘지 않는다');
  const got = await call('POST', '/api/agent/poll', { body: { game: 'pc-game' }, headers: agent });
  assert.equal(got.data.potatoChat, 15, '게임에는 채팅 수가 그대로 간다');
});
test('ingest API는 공용 토큰이 있어야 한다', async () => {
  assert.equal((await call('POST', '/api/ingest/donation', { body: {} })).status, 401);
  assert.equal((await call('POST', '/api/ingest/donation', { body: { streamerId: 'none', eventId: 'a', count: 1 }, headers: { 'X-Donation-Token': 'ingest-secret' } })).status, 404);
});




test('게임에서 연동 해제(F10)하면 SOOP 정보만 지우고 게임 연결 토큰은 남아 다시 연동할 수 있다', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '해제 시험' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const start = await call('POST', '/api/agent/link/start', { body: {}, headers: agent });
  const s = store.data.streamers.find(x => x.id === created.data.streamer.id);
  Object.assign(s, { soopId: 'unlinkme', nickname: '해제닉', soopAuth: { access: 'enc', refresh: 'enc', expiresAt: new Date(Date.now() + 3600_000).toISOString() } });
  assert.equal((await call('POST', '/api/agent/link/remove', { body: {}, headers: agent })).status, 200);
  assert.equal(s.soopId, null); assert.equal(s.nickname, null); assert.equal(s.soopAuth, null); assert.equal(s.linkKeyHash, null);
  assert.ok(!fs.readFileSync(path.join(tmp, 'data', 'db.json'), 'utf8').includes('unlinkme'), 'SOOP 아이디가 디스크에서 지워진다');
  const status = await call('POST', '/api/link/session', { body: { key: start.data.sessionKey, instanceId: 'i1' } });
  assert.equal(status.status, 401, '열려 있던 연결 창은 끊긴다');
  assert.equal((await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent })).status, 200, '게임 연결 토큰은 그대로');
  assert.equal((await call('POST', '/api/agent/link/start', { body: {}, headers: agent })).status, 200, 'F9로 다시 연동 가능');
});

test('자동 가입: 허용 목록에 있는 SOOP 계정은 F9로 로그인하면 바로 후원을 받는다', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  assert.equal((await call('POST', '/api/admin/allowlist', { body: { soopId: 'newbj', note: '새 스트리머' }, headers: admin })).status, 201);
  const reg = await call('POST', '/api/agent/register', { body: {} });
  assert.equal(reg.status, 201);
  assert.equal(reg.data.approval, 'approved');
  const agent = { 'X-Agent-Token': reg.data.agentToken };
  assert.ok(!fs.readFileSync(path.join(tmp, 'data', 'db.json'), 'utf8').includes(reg.data.agentToken), '토큰 평문은 저장하지 않는다');

  const first = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(first.status, 200);
  assert.equal(first.data.approval, 'approved');
  const start = await call('POST', '/api/agent/link/start', { body: {}, headers: agent });
  assert.equal(start.status, 200);

  const s = store.data.streamers.find(x => !x.deleted && x.selfRegistered && x.loginTicketHash && !x.soopId);
  s.soopAuth = { access: 'enc', refresh: 'enc', expiresAt: new Date(Date.now() + 3600_000).toISOString() };
  const key = start.data.sessionKey, inst = 'reg-1';
  await call('POST', '/api/link/session', { body: { key, instanceId: inst, claim: true, state: 'idle' } });
  assert.equal((await call('POST', '/api/link/profile', { body: { key, instanceId: inst, userId: 'newbj', nickname: '새스트리머' } })).status, 200);
  const linked = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.ok(linked.data.notices.some(n => n.message.includes('SOOP 연동 성공')), '바로 연동 성공 안내');
  assert.ok(!linked.data.notices.some(n => n.message.includes('등록되지 않은')), '막힘 안내는 없다');
  assert.equal(linked.data.approval, 'approved');

  const don = { key, instanceId: inst, eventId: 'reg-e1', kind: 'balloon', count: 10, bjId: 'newbj', donorNickname: '시청자' };
  assert.equal((await call('POST', '/api/link/donation', { body: don })).status, 201, '관리자 승인 없이 후원을 받는다');
  const after = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(after.data.job.count, 10);
});

test('자동 가입: 허용 목록에 없는 SOOP 계정은 후원이 막히고, 목록에 넣으면 바로 풀리고, 빼면 다시 막힌다', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const reg = await call('POST', '/api/agent/register', { body: {} });
  assert.equal(reg.status, 201);
  const agent = { 'X-Agent-Token': reg.data.agentToken };
  const start = await call('POST', '/api/agent/link/start', { body: {}, headers: agent });
  const s = store.data.streamers.find(x => !x.deleted && x.selfRegistered && x.loginTicketHash && !x.soopId);
  s.soopAuth = { access: 'enc', refresh: 'enc', expiresAt: new Date(Date.now() + 3600_000).toISOString() };
  const key = start.data.sessionKey, inst = 'stranger-1';
  await call('POST', '/api/link/session', { body: { key, instanceId: inst, claim: true, state: 'idle' } });
  assert.equal((await call('POST', '/api/link/profile', { body: { key, instanceId: inst, userId: 'strangerbj', nickname: '모르는사람' } })).status, 200);
  const blocked = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(blocked.data.approval, 'pending');
  assert.ok(blocked.data.notices.some(n => n.message.includes('등록되지 않은 SOOP 계정')), '막힘 안내');
  const don = { key, instanceId: inst, eventId: 'stranger-e1', kind: 'balloon', count: 10, bjId: 'strangerbj', donorNickname: '시청자' };
  assert.equal((await call('POST', '/api/link/donation', { body: don })).status, 403, '허용 목록에 없으면 후원을 받지 않는다');

  assert.equal((await call('POST', '/api/admin/allowlist', { body: { soopId: 'bad id!' }, headers: admin })).status, 400);
  assert.equal((await call('POST', '/api/admin/allowlist', { body: { soopId: 'StrangerBJ' }, headers: admin })).status, 201, '대소문자 무시');
  assert.equal((await call('POST', '/api/admin/allowlist', { body: { soopId: 'strangerbj' }, headers: admin })).status, 409, '중복 등록 거부');
  assert.equal((await call('POST', '/api/link/donation', { body: { ...don, eventId: 'stranger-e2' } })).status, 201, '등록하면 바로 풀린다');

  assert.equal((await call('DELETE', '/api/admin/allowlist/strangerbj', { headers: admin })).status, 200);
  assert.equal((await call('POST', '/api/link/donation', { body: { ...don, eventId: 'stranger-e3' } })).status, 403, '빼면 다시 막힌다');
  assert.ok(!(await call('GET', '/api/admin/allowlist', { headers: admin })).data.allowlist.some(a => a.soopId.toLowerCase() === 'strangerbj'));
});

test('자동 가입 남용 방지: IP당 1시간에 5번까지', async () => {
  let last;
  for (let i = 0; i < 6; i++) last = await call('POST', '/api/agent/register', { body: {} });
  assert.equal(last.status, 429, '1시간에 5번까지 (위 시험들의 가입 포함)');
});

test('직접 지급(F7): 보상표 목록에서 고른 것을 후원처럼 지급하고, 관리자 페이지에 3일 동안 남는다', async () => {
  fs.writeFileSync(path.join(configDir, 'rules', 'grant-game.json'), JSON.stringify({ effects: { '수호천사': { reward: 'guardianAngel', params: { chance: 0.3 } } }, rules: [
    { kind: 'balloon', eq: 33, reward: 'potatoAdd', params: { min: 100, max: 500 } },
    { kind: 'balloon', eq: 51, effect: '수호천사' },
    { kind: 'balloon', eq: 100, effect: '없는 효과' },
    { kind: 'balloon', eq: 50, reward: 'roulette', params: { title: '방해 룰렛', options: [{ effect: '수호천사' }] } }
  ] }));
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '지급 시험' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const auditBefore = store.data.audit.length;

  const list = await call('POST', '/api/agent/grants', { body: { game: 'grant-game' }, headers: agent });
  assert.deepEqual(list.data.items, [{ count: 33, label: '감자 추가 100~500개' }, { count: 50, label: '방해 룰렛' }, { count: 51, label: '수호천사' }], '효과를 못 찾는 규칙은 빠진다');
  assert.equal((await call('POST', '/api/agent/grant', { body: { game: 'grant-game', count: 7 }, headers: agent })).status, 400, '목록에 없는 개수는 거부');
  const g = await call('POST', '/api/agent/grant', { body: { game: 'grant-game', count: 33 }, headers: agent });
  assert.equal(g.status, 201);
  assert.equal((await call('POST', '/api/agent/grant', { body: { game: 'grant-game', count: 51 }, headers: agent })).status, 429, '연타 방지');

  const poll = await call('POST', '/api/agent/poll', { body: { game: 'grant-game' }, headers: agent });
  assert.equal(poll.data.job.count, 33);
  assert.equal(poll.data.job.rewards[0].rewardType, 'potatoAdd', '실제 후원과 같은 보상표로 계산');
  assert.equal(poll.data.job.headline, '[직접 지급] 감자 추가 100~500개 (별풍선 33개)');
  assert.equal(store.data.audit.length, auditBefore, '감사 로그에는 남기지 않는다');

  const ov = (await call('GET', '/api/admin/overview', { headers: admin })).data;
  const row = ov.selfGrants.find(x => x.streamer === '지급 시험');
  assert.equal(row.count, 33); assert.equal(row.label, '감자 추가 100~500개');
  assert.ok(ov.jobs.some(j => j.selfGrant && j.count === 33));

  const rec = store.data.selfGrants.find(x => x.streamerId === created.data.streamer.id);
  rec.at = new Date(Date.now() - 3 * 24 * 3600_000 - 1000).toISOString();
  await runRetention();
  assert.ok(!store.data.selfGrants.some(x => x.streamerId === created.data.streamer.id), '3일이 지나면 지운다');
  assert.ok(!fs.readFileSync(path.join(tmp, 'data', 'db.json'), 'utf8').includes(rec.id));

});

test('토큰 오류 구분: 중지된 연결은 403 disabled, 삭제된 토큰은 401 unknown_token (모드가 다시 가입한다)', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '토큰 시험' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const id = created.data.streamer.id;
  await call('PATCH', `/api/admin/streamers/${id}`, { body: { active: false }, headers: admin });
  for (const url of ['/api/agent/poll', '/api/agent/link/start', '/api/agent/grants']) {
    const r = await call('POST', url, { body: { game: 'potato-please' }, headers: agent });
    assert.equal(r.status, 403, url); assert.equal(r.data.code, 'disabled', url);
  }
  await call('PATCH', `/api/admin/streamers/${id}`, { body: { active: true }, headers: admin });
  assert.equal((await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent })).status, 200, '재개하면 같은 토큰으로 이어진다');
  await call('DELETE', `/api/admin/streamers/${id}`, { headers: admin });
  const gone = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(gone.status, 401); assert.equal(gone.data.code, 'unknown_token');
  assert.equal((await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: { 'X-Agent-Token': 'never-issued' } })).data.code, 'unknown_token');
});

test('모드 삭제(uninstall): 게임 연결 토큰과 SOOP 정보를 모두 지우고, 같은 토큰은 더 쓸 수 없다', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '삭제 시험' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const s = store.data.streamers.find(x => x.id === created.data.streamer.id);
  Object.assign(s, { soopId: 'byebj', nickname: '삭제닉', soopAuth: { access: 'enc', refresh: 'enc', expiresAt: new Date(Date.now() + 3600_000).toISOString() } });
  await call('PATCH', `/api/admin/streamers/${s.id}`, { body: { active: false }, headers: admin });
  assert.equal((await call('POST', '/api/agent/unregister', { body: {}, headers: agent })).status, 200, '중지된 연결도 스스로 지울 수 있다');
  assert.equal(s.deleted, true); assert.equal(s.soopId, null); assert.equal(s.soopAuth, null); assert.equal(s.agentTokenHash, null);
  assert.ok(!fs.readFileSync(path.join(tmp, 'data', 'db.json'), 'utf8').includes('byebj'));
  assert.equal((await call('POST', '/api/agent/unregister', { body: {}, headers: agent })).status, 401, '두 번째는 이미 지워짐');
  assert.equal((await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent })).status, 401);
});

test('감자 채팅: 보상이 게임에 전달된 뒤에만 "감자" 채팅 수를 받고, perChat·max를 적용해 게임에 준다', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '감자 시험' }, headers: admin });
  const agent = { 'X-Agent-Token': created.data.agentToken };
  const key = (await call('POST', '/api/agent/link/start', { body: {}, headers: agent })).data.sessionKey;
  const s = store.data.streamers.find(x => x.id === created.data.streamer.id);
  s.soopAuth = { access: 'enc', refresh: 'enc', expiresAt: new Date(Date.now() + 3600_000).toISOString() };
  await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  await call('POST', '/api/link/session', { body: { key, instanceId: 'p1', claim: true } });
  s.soopId = 'potatobj';
  const potato = count => call('POST', '/api/link/potato', { body: { key, instanceId: 'p1', count } });
  assert.equal((await potato(3)).data.active, false, '감자 채팅 시간이 아니면 버린다');
  assert.equal((await potato(0)).status, 400);
  assert.equal((await call('POST', '/api/link/donation', { body: { key, instanceId: 'p1', eventId: 'chat-1', kind: 'sticker', count: 20, donorNickname: '시청자' } })).status, 201);
  const leased = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(leased.data.job.rewards[0].rewardType, 'potatoChat');
  assert.equal(leased.data.potatoChat, 0);
  assert.equal((await potato(2)).data.added, 4, '한 번에 perChat(2)개');
  assert.equal((await potato(5)).data.added, 1, 'max(5)를 넘지 않는다');
  assert.equal((await potato(1)).data.added, 0);
  const menu = await call('POST', '/api/agent/poll', { body: { game: 'potato-please', acceptJobs: false }, headers: agent });
  assert.equal(menu.data.potatoChat, 0, '메뉴 화면에서는 주지 않는다');
  const got = await call('POST', '/api/agent/poll', { body: { game: 'potato-please', wait: true }, headers: agent });
  assert.equal(got.data.potatoChat, 5);
  assert.deepEqual(got.data.potatoChatState, { chats: 5, max: 5 }, '게임 화면용 채팅 수 / 한도');
  // 진행 중에 또 오면 시간과 함께 한도도 늘어난다 (10연차 = 최대 10 x max)
  const untilBefore = potatoChats.get(s.id).until;
  assert.equal((await call('POST', '/api/link/donation', { body: { key, instanceId: 'p1', eventId: 'chat-2', kind: 'sticker', count: 20, donorNickname: '시청자' } })).status, 201);
  const second = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.equal(second.data.job.rewards[0].rewardType, 'potatoChat');
  assert.ok(potatoChats.get(s.id).until - untilBefore >= 59_000, '시간 +60초');
  assert.equal(second.data.potatoChatState.max, 10, '한도 5 + 5');
  assert.equal((await potato(10)).data.added, 5, '늘어난 한도만큼 더 받는다');
  const files = fs.readdirSync(path.join(tmp, 'data')).map(n => fs.readFileSync(path.join(tmp, 'data', n), 'utf8')).join('');
  assert.ok(!files.includes('시청자'), '후원자 닉네임은 디스크에 없다');
});
test('보유 기간 자동 정리: 후원자 문구 60분, 끝나지 않은 작업 7일, 만료 세션, 180일 미사용 SOOP 정보', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const created = await call('POST', '/api/admin/streamers', { body: { label: '정리 시험' }, headers: admin });
  const s = store.data.streamers.find(x => x.id === created.data.streamer.id);
  // 게임이 다시 접속하지 않아도 60분이 지나면 후원자 문구를 지우고 작업은 만료(EXPIRED, 지급 안 함)로 끝낸다
  await call('POST', `/api/admin/streamers/${s.id}/test-donation`, { body: { count: 10 }, headers: admin });
  const job = store.data.jobs.find(j => j.streamerId === s.id);
  assert.ok(donorTexts.has(job.id));
  await runRetention(Date.now() + 61 * 60_000);
  assert.ok(!donorTexts.has(job.id), '후원자 닉네임 문구 삭제');
  assert.equal(job.status, 'EXPIRED');
  assert.ok(job.completedAt, '만료는 끝난 작업이다');
  // 보관 기간(7일)이 지난 작업 기록은 삭제
  job.updatedAt = job.completedAt = new Date(Date.now() - 9 * 86400_000).toISOString();
  await runRetention();
  assert.ok(!store.data.jobs.some(j => j.id === job.id), '오래된 미완료 작업 삭제');
  assert.ok(!fs.readFileSync(path.join(tmp, 'data', 'pending.json'), 'utf8').includes(job.id));
  // 만료 세션 삭제
  store.data.sessions.push({ tokenHash: 'old', userId: 'x', csrf: 'x', expiresAt: new Date(Date.now() - 1000).toISOString() });
  await runRetention();
  assert.ok(!store.data.sessions.some(x => x.tokenHash === 'old'));
  // 180일 동안 사용하지 않으면 SOOP 정보만 삭제
  const old = new Date(Date.now() - 181 * 86400_000).toISOString();
  Object.assign(s, { soopId: 'sleepy', nickname: '잠꾸러기', soopAuth: { access: 'e', refresh: 'e', expiresAt: old }, createdAt: old, agentSeenAt: old, linkedAt: old, verifiedAt: old, sdkSeenAt: old });
  await runRetention();
  assert.equal(s.soopId, null); assert.equal(s.soopAuth, null);
  assert.ok(s.agentTokenHash, '게임 연결 토큰은 남는다');
  assert.ok(!fs.readFileSync(path.join(tmp, 'data', 'db.json'), 'utf8').includes('sleepy'));
});

test('서비스 운영 종료일이 지나면 스트리머 정보와 기록을 모두 파기한다', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'pp-end-'));
  const cfg = path.join(dir, 'config');
  fs.mkdirSync(path.join(cfg, 'rules'), { recursive: true });
  fs.writeFileSync(path.join(cfg, 'central.json'), '{"publicBaseUrl":"http://127.0.0.1:9","serviceEndsAt":"2029-12-04"}');
  const ended = await createApp({ dataDir: path.join(dir, 'data'), configDir: cfg, retentionIntervalMs: 0,
    env: { SESSION_SECRET: 'y'.repeat(40), ADMIN_USERNAME: 'owner', ADMIN_PASSWORD: 'longpassword1' } });
  ended.store.data.streamers.push({ id: 's1', label: '스트리머', agentTokenHash: 'h', active: true, createdAt: new Date().toISOString(), soopId: 'endbj', nickname: '끝' });
  ended.store.data.jobs.push({ id: 'j1', streamerId: 's1', status: 'REVIEW', createdAt: new Date().toISOString(), updatedAt: new Date().toISOString() });
  await ended.store.save();
  await ended.runRetention(Date.parse('2029-12-04T23:59:00+09:00'));
  assert.equal(ended.store.data.streamers.length, 1, '종료일 당일에는 아직 운영');
  await ended.runRetention(Date.parse('2029-12-05T00:00:01+09:00'));
  assert.equal(ended.store.data.streamers.length, 0);
  assert.equal(ended.store.data.jobs.length, 0);
  assert.equal(ended.store.data.audit.length, 0);
  assert.ok(ended.store.data.users.length === 1, '관리자 계정은 남는다');
  const files = fs.readdirSync(path.join(dir, 'data')).map(n => fs.readFileSync(path.join(dir, 'data', n), 'utf8')).join('');
  assert.ok(!files.includes('endbj'));
});




test('후원 종류 배열: 별풍선·애드벌룬·대결미션·도전미션은 같은 개수로 반응하고, 구독은 반응하지 않는다', async () => {
  const { computeRewards } = await import('../src/rewards.js');
  const cfg = { rules: [{ kind: ['balloon', 'adBalloon', 'battleMission', 'challengeMission'], eq: 33, reward: 'potatoAdd' }, { kind: 'balloon', eq: 7, reward: 'fine' }] };
  for (const k of ['balloon', 'adBalloon', 'battleMission', 'challengeMission']) assert.deepEqual(computeRewards(cfg, k, 33).map(r => r.rewardType), ['potatoAdd'], k);
  assert.deepEqual(computeRewards(cfg, 'subscribe', 33), []);
  assert.deepEqual(computeRewards(cfg, 'adBalloon', 7), [], '문자열 kind는 그 종류만');
});

test('roulette picks one option by weight and resolves eq references', async () => {
  const { computeRewards } = await import('../src/rewards.js');
  const config = { rules: [
    { kind: 'balloon', eq: 20, reward: 'drunk', params: { seconds: 30 } },
    { kind: 'balloon', eq: 50, reward: 'roulette', params: { spinSeconds: 5, options: [
      { eq: 20 }, { reward: 'prize', params: { amount: 5000 }, label: '상금 5000', weight: 3 }, { eq: 99 }, { reward: 'roulette' }
    ] } }
  ] };
  const low = computeRewards(config, 'balloon', 50, () => 0);
  assert.deepEqual(low, [{ rewardType: 'drunk', amount: 1, params: { seconds: 30 }, roulette: { labels: ['만취', '상금 5000'], index: 0, spinSeconds: 5 } }]);
  const high = computeRewards(config, 'balloon', 50, () => 0.99);
  assert.equal(high[0].rewardType, 'prize');
  assert.equal(high[0].roulette.index, 1);
  assert.deepEqual(high[0].params, { amount: 5000 });
  assert.deepEqual(computeRewards({ rules: [{ eq: 50, reward: 'roulette', params: { options: [] } }] }, 'balloon', 50), []);
});

test('named effects: rules and roulette options resolve by name', async () => {
  const { computeRewards, effectReward, listEffects } = await import('../src/rewards.js');
  const config = {
    effects: { '탈진': { reward: 'exhaust', params: { seconds: 30 } }, '벌금': { reward: 'fine', params: { amount: 100 } } },
    rules: [
      { kind: 'balloon', eq: 7, effect: '벌금' },
      { kind: 'balloon', eq: 50, reward: 'roulette', params: { title: '방해 룰렛', options: [{ effect: '탈진' }, { effect: '없는효과' }, { effect: '벌금', weight: 3 }] } }
    ]
  };
  assert.deepEqual(computeRewards(config, 'balloon', 7), [{ rewardType: 'fine', amount: 1, params: { amount: 100 } }]);
  const r = computeRewards(config, 'balloon', 50, () => 0);
  assert.equal(r[0].rewardType, 'exhaust');
  assert.deepEqual(r[0].roulette.labels, ['탈진', '벌금']);
  assert.equal(computeRewards(config, 'balloon', 50, () => 0.99)[0].rewardType, 'fine');
  assert.deepEqual(effectReward(config, '탈진'), { rewardType: 'exhaust', amount: 1, params: { seconds: 30 } });
  assert.equal(effectReward(config, '없는효과'), null);
  assert.deepEqual(listEffects(config).map(e => e.name), ['탈진', '벌금']);
});

test('관리자 효과 테스트: effects 목록의 효과 하나를 후원 없이 게임에 보낸다', async () => {
  const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
  const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
  const list = await call('GET', '/api/admin/effects', { headers: admin });
  assert.deepEqual(list.data.effects, [{ name: '탈진', reward: 'exhaust' }]);
  const created = await call('POST', '/api/admin/streamers', { body: { label: '효과 시험' }, headers: admin });
  const id = created.data.streamer.id, agent = { 'X-Agent-Token': created.data.agentToken };
  assert.equal((await call('POST', `/api/admin/streamers/${id}/test-effect`, { body: { effect: '없는효과' }, headers: admin })).status, 400);
  assert.equal((await call('POST', `/api/admin/streamers/${id}/test-effect`, { body: { effect: '탈진' }, headers: admin })).status, 201);
  const poll = await call('POST', '/api/agent/poll', { body: { game: 'potato-please' }, headers: agent });
  assert.deepEqual(poll.data.job.rewards, [{ rewardType: 'exhaust', amount: 1, params: { seconds: 30 } }]);
  assert.equal(poll.data.job.headline, '[테스트] 탈진');
});
test('roulette skips effects the game says are unavailable, and falls back if all are', async () => {
  const { computeRewards } = await import('../src/rewards.js');
  const config = {
    effects: { '기계 고장': { reward: 'machineBreak' }, '정전': { reward: 'powerOut' }, '탈진': { reward: 'exhaust' } },
    rules: [{ kind: 'balloon', eq: 50, reward: 'roulette', params: { options: [{ effect: '기계 고장' }, { effect: '정전' }, { effect: '탈진' }] } }]
  };
  const r = computeRewards(config, 'balloon', 50, () => 0, { unavailable: new Set(['machineBreak', 'powerOut']) });
  assert.deepEqual(r[0].roulette.labels, ['탈진']);
  assert.equal(r[0].rewardType, 'exhaust');
  const all = computeRewards(config, 'balloon', 50, () => 0, { unavailable: new Set(['machineBreak', 'powerOut', 'exhaust']) });
  assert.equal(all[0].roulette.labels.length, 3, '모두 빠지면 원래 칸으로 돌린다');
});

test('관리자 효과 설정: 수호천사 확률을 바꾸면 규칙 파일의 그 숫자만 바뀌고 주석은 남는다', async () => {
  const file = path.join(configDir, 'rules', 'potato-please.json');
  const before = fs.readFileSync(file, 'utf8');
  fs.writeFileSync(file, '{\n  // 주석 유지 확인\n  "effects": {\n    "수호천사": { "reward": "guardianAngel", "params": { "chance": 0.3 } }\n  },\n  "rules": []\n}\n');
  try {
    const login = await call('POST', '/api/login', { body: { username: 'owner', password: 'longpassword1' } });
    const admin = { Cookie: login.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.data.csrf };
    assert.equal((await call('POST', '/api/admin/effect-settings', { body: { effect: '수호천사', key: 'chance', value: 2 }, headers: admin })).status, 400);
    assert.equal((await call('POST', '/api/admin/effect-settings', { body: { effect: '탈진', key: 'seconds', value: 5 }, headers: admin })).status, 400);
    const ok = await call('POST', '/api/admin/effect-settings', { body: { effect: '수호천사', key: 'chance', value: 0.55 }, headers: admin });
    assert.equal(ok.status, 200);
    const after = fs.readFileSync(file, 'utf8');
    assert.match(after, /"chance": 0\.55/);
    assert.match(after, /\/\/ 주석 유지 확인/);
    const get = await call('GET', '/api/admin/effect-settings', { headers: admin });
    assert.equal(get.data.settings.find(s => s.name === '수호천사').values.chance, 0.55);
  } finally { fs.writeFileSync(file, before); }
});