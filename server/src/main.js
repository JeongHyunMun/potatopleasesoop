import { createApp } from './server.js';
import { isSoopConfigured } from './soop.js';

const { app } = await createApp();
const port = Number(process.env.PORT || 47213);
const host = process.env.HOST || '127.0.0.1';
if (!isSoopConfigured()) console.warn('[경고] .env에 SOOP_CLIENT_ID / SOOP_CLIENT_SECRET이 없어 SOOP 연동을 쓸 수 없습니다.');
app.listen(port, host, () => console.log(`[PotatoPlease Central] listening on http://${host}:${port}; admin: /admin; health: /health`));
