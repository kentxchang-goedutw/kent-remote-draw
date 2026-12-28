// 剛好遙畫遠端版 - 配對服務
// 只負責讓平板用代碼找到電腦,並交換雙方的連線資訊。
// 畫面、操作和密碼由兩台裝置直接互傳;無法直連時才經由這裡轉送,而且內容已在兩端加密。
import { DurableObject } from 'cloudflare:workers';

const CODE_SECONDS = 720;                 // 代碼有效時間;電腦每 10 分鐘會換新的
const VERSION = 4;                        // 電腦程式用來判斷網站是不是舊版
const MAX_MESSAGE = 16 * 1024, MAX_RELAY_MESSAGE = 1024 * 1024;
const MAX_HOSTS = 200, MAX_GUESTS = 200, MAX_RELAYS = 20;  // 同時連著的數量上限
const MAX_GUEST_MESSAGES = 80;            // 一次配對大約 10 則
const MAX_TRIES = 10, TRY_WINDOW = 60_000; // 同一個網路每分鐘最多嘗試次數

const ROLES = { '/api/host': 'host', '/api/join': 'guest', '/api/relay': 'relay' };
const LIMITS = { host: MAX_HOSTS, guest: MAX_GUESTS, relay: MAX_RELAYS };

export default {
  async fetch(request, env) {
    const { pathname, origin } = new URL(request.url);
    if (pathname === '/api/health') return Response.json({ ok: true, app: 'remote-draw', version: VERSION, locked: Boolean(env.HOST_KEY) });

    const role = ROLES[pathname];
    if (!role) return new Response('找不到這個網頁', { status: 404 });
    if (request.headers.get('Upgrade')?.toLowerCase() !== 'websocket') return new Response('需要 WebSocket', { status: 426 });
    if (role !== 'guest') {
      if (env.HOST_KEY && !await sameText(request.headers.get('X-Host-Key') ?? '', env.HOST_KEY))
        return new Response('網站金鑰不正確', { status: 401 });
    } else if (request.headers.get('Origin') !== origin) return new Response('來源不正確', { status: 403 });

    try {
      return await env.LOBBY.get(env.LOBBY.idFromName('lobby')).fetch(request);
    } catch (error) {
      // 免費額度用完時,Durable Object 會丟出錯誤
      const exhausted = /exceeded|limit|free tier/i.test(String(error));
      return new Response(exhausted ? '今天的免費額度用完了' : '網站暫時無法使用', { status: exhausted ? 429 : 503 });
    }
  },
};

/** 先雜湊再比對,避免從回應時間猜出內容。 */
async function sameText(a, b) {
  const hash = text => crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  const [x, y] = await Promise.all([hash(a), hash(b)]);
  return crypto.subtle.timingSafeEqual(x, y);
}

/** 所有等待中的電腦和正在配對的平板。閒置時會休眠,不佔用免費額度。 */
export class Lobby extends DurableObject {
  tries = new Map(); // 休眠後會清空;代碼有一億種,找到後還要通過電腦的密碼

  async fetch(request) {
    const role = ROLES[new URL(request.url).pathname];
    if (this.ctx.getWebSockets(role).length >= LIMITS[role]) return new Response('目前使用人數過多', { status: 503 });
    const device = request.headers.get('X-Device')?.slice(0, 64);
    let guest;
    if (role === 'relay') {
      // 只有平板輸入代碼時找到的那台電腦,才能替它轉送
      [guest] = this.ctx.getWebSockets(String(request.headers.get('X-Guest')));
      const joined = guest?.deserializeAttachment();
      const [host] = joined?.host ? this.ctx.getWebSockets(joined.host) : [];
      if (joined?.role !== 'guest' || joined.to || !device || host?.deserializeAttachment().device !== device) return new Response('平板已離開', { status: 410 });
    }

    const { 0: client, 1: server } = new WebSocketPair();
    const id = crypto.randomUUID();
    this.ctx.acceptWebSocket(server, [role, id]);
    if (role === 'host') {
      server.serializeAttachment({ role, id, device: device || id, codes: [], resume: null });
      const code = request.headers.get('X-Fixed-Code');
      if (code !== null && /^\d{8}$/.test(code)) this.giveFixedCode(server, code); else this.giveCode(server);
    } else if (role === 'relay') {
      const joined = guest.deserializeAttachment();
      server.serializeAttachment({ role, id, to: joined.id });
      guest.serializeAttachment({ ...joined, to: id });
    } else {
      const ip = request.headers.get('CF-Connecting-IP') ?? '';
      server.serializeAttachment({ role, id, host: null, to: null, count: 0, ip, network: network(ip) });
    }
    return new Response(null, { status: 101, webSocket: client });
  }

  webSocketMessage(socket, text) {
    if (typeof text !== 'string') return this.relay(socket, text);
    if (text.length > MAX_MESSAGE) return socket.close(1009, 'too large');
    let message;
    try { message = JSON.parse(text); } catch { return socket.close(1007, 'bad message'); }
    if (typeof message !== 'object' || message === null) return socket.close(1007, 'bad message');
    const me = socket.deserializeAttachment();
    if (me.role === 'host') this.fromHost(socket, me, message); else if (me.role === 'guest') this.fromGuest(socket, me, message);
  }

  /** 平板和電腦之間的加密內容,原封不動送給對方。 */
  relay(socket, data) {
    const { to } = socket.deserializeAttachment();
    if (!to || data.byteLength > MAX_RELAY_MESSAGE) return socket.close(1008, 'no relay');
    const [other] = this.ctx.getWebSockets(to);
    try { other?.send(data); } catch { } // 對方剛好離線
  }

  fromHost(socket, me, message) {
    switch (message.t) {
      case 'code': // burn:代碼已經用過,立即失效
        this.giveCode(socket, message.burn === true);
        break;
      case 'resume': // 已登入的平板斷線後,用這個編號找回電腦
        if (typeof message.id === 'string' && /^[0-9A-F]{32}$/.test(message.id)) socket.serializeAttachment({ ...me, resume: message.id });
        break;
      case 'sig': {
        const [guest] = this.ctx.getWebSockets(String(message.to));
        if (guest?.deserializeAttachment().host === me.id) send(guest, { t: 'sig', data: message.data });
        break;
      }
    }
  }

  fromGuest(socket, me, message) {
    if (++me.count > MAX_GUEST_MESSAGES) return socket.close(1008, 'too many');
    if (message.t === 'sig' && me.host) {
      socket.serializeAttachment(me);
      const [host] = this.ctx.getWebSockets(me.host);
      if (host) send(host, { t: 'sig', from: me.id, ip: me.ip, data: message.data });
      return;
    }
    if (message.t !== 'join' || me.host) return;

    if (this.tooManyTries(me.network)) return refuse(socket, 'rate');
    const now = Date.now();
    const host = this.ctx.getWebSockets('host').find(candidate => {
      const { codes, resume } = candidate.deserializeAttachment();
      return typeof message.resume === 'string' ? resume !== null && resume === message.resume
        : codes.some(({ code, until }) => code === message.code && until > now);
    });
    if (!host) return refuse(socket, 'code');
    this.tries.delete(me.network);
    me.host = host.deserializeAttachment().id;
    socket.serializeAttachment(me);
    send(socket, { t: 'joined' });
  }

  /** 使用者自己設定的代碼,不會過期。被另一台電腦使用時改給臨時代碼。 */
  giveFixedCode(host, code) {
    const me = host.deserializeAttachment();
    for (const other of this.ctx.getWebSockets('host')) {
      if (other === host) continue;
      const holder = other.deserializeAttachment();
      if (!holder.codes.some(c => c.code === code && c.until > Date.now())) continue;
      if (holder.device !== me.device) return this.giveCode(host, false, true);
      // 同一台電腦重新連線,舊的連線還沒有結束
      other.serializeAttachment({ ...holder, codes: [], resume: null });
      try { other.close(1000, 'replaced'); } catch { }
    }
    host.serializeAttachment({ ...me, codes: [{ code, until: Infinity }] });
    send(host, { t: 'code', v: VERSION, code, fixed: true });
  }

  giveCode(host, burn = false, taken = false) {
    const now = Date.now(), me = host.deserializeAttachment();
    const used = new Set(this.ctx.getWebSockets('host').flatMap(h => h.deserializeAttachment().codes.map(c => c.code)));
    let code;
    do code = String(crypto.getRandomValues(new Uint32Array(1))[0] % 100_000_000).padStart(8, '0'); while (used.has(code));
    // 自動更換時,舊代碼留到原本的期限,避免剛好輸入到一半失效
    const kept = burn ? [] : me.codes.filter(c => c.until > now).slice(-1);
    host.serializeAttachment({ ...me, codes: [...kept, { code, until: now + CODE_SECONDS * 1000 }] });
    send(host, { t: 'code', v: VERSION, code, ...(taken && { taken }) });
  }

  tooManyTries(network) {
    const now = Date.now();
    if (this.tries.size > 5000) this.tries.clear();
    const recent = (this.tries.get(network) ?? []).filter(time => now - time < TRY_WINDOW);
    recent.push(now);
    this.tries.set(network, recent.slice(-MAX_TRIES - 1));
    return recent.length > MAX_TRIES;
  }

  webSocketClose(socket, code) {
    const me = socket.deserializeAttachment();
    if (me.role === 'host') {
      for (const guest of this.ctx.getWebSockets('guest'))
        if (guest !== socket && guest.deserializeAttachment().host === me.id && !guest.deserializeAttachment().to) refuse(guest, 'code');
    } else if (me.to) {
      for (const other of this.ctx.getWebSockets(me.to)) try { other.close(1000, 'relay closed'); } catch { }
    }
    try { socket.close(code === 1005 || code === 1006 ? 1000 : code); } catch { } // 對方已經關閉
  }

  webSocketError() { }
}

function send(socket, message) {
  try { socket.send(JSON.stringify(message)); } catch { } // 對方剛好離線
}

function refuse(socket, reason) {
  send(socket, { t: 'error', reason });
  try { socket.close(1000); } catch { }
}

/** IPv6 以前四段(同一個網路)計算。 */
function network(ip) {
  return ip?.includes(':') ? ip.split(':').slice(0, 4).join(':') : ip ?? '';
}
