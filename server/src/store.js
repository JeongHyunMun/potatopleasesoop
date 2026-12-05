import fs from 'node:fs/promises';
import path from 'node:path';
import crypto from 'node:crypto';
// ????뚯씪 援ъ꽦
//  - db.json                     : ?ㅽ듃由щ㉧/?좏겙/?쒕쾭/?ъ슜???몄뀡/媛먯궗 濡쒓렇 (?뺣━?섏? ?딆쓬)
//  - pending.json                : ?꾩쭅 ?앸굹吏 ?딆? ?묒뾽 (PENDING/RETRY/LEASED/REVIEW). ?꾨즺???뚭퉴吏 怨꾩냽 ?⑤뒗??
//  - history-YYYY-MM-DD.json     : ?꾨즺???묒뾽怨??꾩썝 湲곕줉. 蹂닿? 湲곌컙??吏???좎쭨 ?뚯씪? ??젣?쒕떎.
// 硫붾え由ъ뿉?쒕뒗 ?덉쟾泥섎읆 data.jobs / data.donations 濡?洹몃?濡??대떎 (誘몄셿猷??묒뾽 + 蹂닿? 湲곌컙 ??湲곕줉).
// selfGrants: 스트리머가 게임에서 직접 지급(F7)한 기록. 3일 보관 (server.js runRetention).
// allowlist: 운영자가 등록한 SOOP ID 허용 목록 [{ soopId, note, addedAt, addedBy }]. 스스로 가입한 연결은 이 목록에 있어야 후원을 받는다.
const initial = () => ({ version: 1, users: [], streamers: [], jobs: [], donations: [], audit: [], sessions: [], selfGrants: [], allowlist: [] });
const ARCHIVED_KEYS = ['jobs', 'donations'];
const DAY_MS = 24 * 60 * 60 * 1000;
const HISTORY_RE = /^history-(\d{4}-\d{2}-\d{2})\.json$/;
const dayOf = iso => { const t = Date.parse(iso); return new Date(Number.isNaN(t) ? Date.now() : t).toISOString().slice(0, 10); };
const byNewest = (a, b) => String(b.createdAt || b.receivedAt || '').localeCompare(String(a.createdAt || a.receivedAt || ''));

export class Store {
  constructor(dir, { retentionDays = 7 } = {}) {
    this.dir = path.resolve(dir);
    this.file = path.join(this.dir, 'db.json');
    this.pendingFile = path.join(this.dir, 'pending.json');
    this.retentionDays = retentionDays;
    this.data = initial();
    this.chain = Promise.resolve();
    this.written = new Map(); // ?뚯씪紐?-> 留덉?留됱쑝濡????댁슜 (諛붾??뚯씪留??ㅼ떆 ?곌린 ?꾪븿)
    this.lastPruneDay = '';
  }
  historyFile(day) { return path.join(this.dir, `history-${day}.json`); }
  // 끝난 작업: 지급함(COMPLETED), 지급 안 함(FAILED·EXPIRED), 관리자 확인 완료(DISMISSED). 날짜별 기록 파일로 옮겨진다.
  isDone(job) { return ['COMPLETED', 'FAILED', 'EXPIRED', 'DISMISSED'].includes(job.status); }
  cutoffDay() { return new Date(Date.now() - this.retentionDays * DAY_MS).toISOString().slice(0, 10); }

  async readJson(file) {
    try { return JSON.parse(await fs.readFile(file, 'utf8')); }
    catch (e) { if (e.code === 'ENOENT') return null; throw e; }
  }
  async init() {
    await fs.mkdir(this.dir, { recursive: true });
    const main = await this.readJson(this.file);
    if (main) {
      this.data = main;
      // ?덉쟾 ?⑥씪 ?뚯씪 ?뺤떇(jobs/donations媛 db.json ?덉뿉 ?덉쓬)?대㈃ 遺꾨━?섍린 ?꾩뿉 諛깆뾽???④릿??
      if (ARCHIVED_KEYS.some(k => Array.isArray(main[k]) && main[k].length)) {
        const backup = `${this.file}.bak-before-split-${Date.now()}`;
        await fs.copyFile(this.file, backup);
        console.log(`[??μ냼] jobs/donations瑜?蹂꾨룄 ?뚯씪濡?遺꾨━?⑸땲?? 諛깆뾽: ${path.basename(backup)}`);
      }
    }
    for (const key of Object.keys(initial())) if (!Array.isArray(this.data[key])) this.data[key] = [];

    // 誘몄셿猷??묒뾽 + 蹂닿? 湲곌컙 ???꾨즺 湲곕줉???⑹퀜 硫붾え由ъ뿉 ?щ┛?? (媛숈? id媛 ?섏씠硫??꾨즺??履쎌쓣 ?대떎)
    const jobs = new Map(), donations = new Map();
    const addJob = j => { const old = jobs.get(j.id); if (!old || (!this.isDone(old) && this.isDone(j))) jobs.set(j.id, j); };
    for (const j of this.data.jobs) addJob(j);
    for (const d of this.data.donations) donations.set(d.id, d);
    for (const j of (await this.readJson(this.pendingFile))?.jobs || []) addJob(j);
    const cutoff = this.cutoffDay();
    for (const name of await fs.readdir(this.dir)) {
      const m = HISTORY_RE.exec(name); if (!m || m[1] < cutoff) continue;
      const h = await this.readJson(path.join(this.dir, name));
      for (const j of h?.jobs || []) addJob(j);
      for (const d of h?.donations || []) donations.set(d.id, d);
    }
    this.data.jobs = [...jobs.values()].sort(byNewest);
    this.data.donations = [...donations.values()].sort(byNewest);
    await this.prune();
    await this.save();
    return this;
  }

  // 蹂닿? 湲곌컙??吏???꾨즺 湲곕줉? 硫붾え由ъ? ?좎쭨 ?뚯씪?먯꽌 吏?대떎. 誘몄셿猷??묒뾽? ?섏씠? ?곴??놁씠 ?④릿??
  // 보유 기간(기본 7일)이 지난 기록을 지운다. 완료된 작업은 완료 시각, 끝나지 않은 작업(REVIEW 등)은 마지막 변경 시각 기준.
  async prune() {
    const cutoff = this.cutoffDay();
    this.lastPruneDay = new Date().toISOString().slice(0, 10);
    this.data.jobs = this.data.jobs.filter(j => dayOf(this.isDone(j) ? (j.completedAt || j.updatedAt || j.createdAt) : (j.updatedAt || j.createdAt)) >= cutoff);
    this.data.donations = this.data.donations.filter(d => dayOf(d.receivedAt) >= cutoff);
    for (const name of await fs.readdir(this.dir)) {
      const m = HISTORY_RE.exec(name);
      if (m && m[1] < cutoff) { await fs.rm(path.join(this.dir, name), { force: true }); this.written.delete(name); }
    }
  }

  // 서비스 운영 종료 시: 후원·작업 기록과 날짜 파일을 모두 지운다.
  async purgeRecords() {
    this.data.jobs = []; this.data.donations = [];
    for (const name of await fs.readdir(this.dir)) {
      if (HISTORY_RE.test(name) || /^db\.json\.bak-/.test(name)) { await fs.rm(path.join(this.dir, name), { force: true }); this.written.delete(name); }
    }
  }
  async writeIfChanged(file, content) {
    const name = path.basename(file);
    if (this.written.get(name) === content) return;
    const tmp = `${file}.${process.pid}.tmp`;
    await fs.writeFile(tmp, content, { mode: 0o600 });
    await fs.rename(tmp, file);
    this.written.set(name, content);
  }
  async writeAll() {
    if (this.lastPruneDay !== new Date().toISOString().slice(0, 10)) await this.prune();
    const { jobs, donations, ...core } = this.data;
    // ?꾨즺 湲곕줉???좎쭨蹂꾨줈 ?섎늿?? ?묒뾽? ?꾨즺???? ?꾩썝? 諛쏆? ??湲곗?.
    const days = new Map();
    const bucket = day => { if (!days.has(day)) days.set(day, { version: 1, jobs: [], donations: [] }); return days.get(day); };
    const pending = [];
    for (const j of jobs) { if (this.isDone(j)) bucket(dayOf(j.completedAt || j.updatedAt || j.createdAt)).jobs.push(j); else pending.push(j); }
    for (const d of donations) bucket(dayOf(d.receivedAt)).donations.push(d);
    // ?쒖꽌: ?꾨즺 湲곕줉 ??pending ??db.json. 以묎컙??爰쇱졇???묒뾽???щ씪吏吏 ?딄퀬 理쒖븙??寃쎌슦 ?묒そ??以묐났?쇰줈 ?⑥쓣 肉먯씠??(?쎌쓣 ???⑹튇??.
    for (const [day, body] of days) await this.writeIfChanged(this.historyFile(day), JSON.stringify(body, null, 2));
    await this.writeIfChanged(this.pendingFile, JSON.stringify({ version: 1, jobs: pending }, null, 2));
    await this.writeIfChanged(this.file, JSON.stringify(core, null, 2));
  }
  async save() {
    this.chain = this.chain.catch(() => {}).then(() => this.writeAll());
    return this.chain;
  }
  async audit(actor, action, details = {}) {
    this.data.audit.unshift({ id: crypto.randomUUID(), at: new Date().toISOString(), actor, action, details });
    this.data.audit = this.data.audit.slice(0, 10000);
    await this.save();
  }
}


