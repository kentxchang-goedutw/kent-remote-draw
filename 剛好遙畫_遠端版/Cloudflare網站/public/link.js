'use strict';
// 與電腦直接連線(WebRTC)。用起來像 WebSocket:readyState、send、close、onopen、onmessage、onclose。
// 網站只用來交換連線資訊,STUN 只用來查詢自己的對外位址。
// 無法直連時,才經由網站以 SSL(wss)轉送,內容先在兩端加密,網站看不到。
const ICE_SERVERS = [{ urls: ['stun:stun.cloudflare.com:3478', 'stun:stun.l.google.com:19302'] }];
const CONNECT_TIMEOUT = 25000, DIRECT_TIMEOUT = 9000, RELAY_TIMEOUT = 15000;
const RELAY_FLUSH = 50, RELAY_ACK_FLUSH = 180, RELAY_PACKET = 512 * 1024; // 免費方案限制每天的訊息數,所以合併後才送出
const CHUNK = 48 * 1024;              // Safari 單則訊息上限是 64 KB
const TEXT = 0, BINARY = 1, CLOSE = 2, LAST = 0x80;

function join(parts) {
  if (parts.length === 1) return parts[0];
  const data = new Uint8Array(parts.reduce((total, part) => total + part.length, 0));
  let at = 0;
  for (const part of parts) { data.set(part, at); at += part.length; }
  return data;
}

class DirectLink {
  readyState = 0;
  onopen = null; onmessage = null; onclose = null; onrelay = null;
  /** 正在經由網站轉送,而不是直連 */
  relay = false;
  #keys = null; #outgoing = []; #flushTimer = 0; #flushAt = 0; #sending = Promise.resolve(); #receiving = Promise.resolve(); #sent = 0; #received = 0; #stream = new Uint8Array(0);
  #peer; #channel; #signal; #timer; #parts = []; #reachable = false; #hostReachable = null; #early = []; #graceTimer; #relayFirst;

  /** @param {{code?: string, resume?: string}} target 代碼,或上次登入後取得的編號 */
  /** @param {boolean} relayFirst 剛才已確認無法直連,直接轉送 */
  constructor(target, relayFirst = false) {
    this.#relayFirst = relayFirst;
    this.#timer = setTimeout(() => this.#fail('site'), CONNECT_TIMEOUT);
    const signal = this.#signal = new WebSocket(`${location.protocol === 'https:' ? 'wss:' : 'ws:'}//${location.host}/api/join`);
    signal.onopen = () => this.#signalSend({ t: 'join', ...target });
    signal.binaryType = 'arraybuffer';
    signal.onerror = signal.onclose = () => {
      if (this.relay && this.readyState === 1) this.#receiving.then(() => this.#closed(1006)); // 先處理完已收到的內容
      else if (this.relay || !this.#peer) this.#fail(this.relay ? 'direct' : 'site');
    };
    signal.onmessage = event => typeof event.data !== 'string' ? this.#onRelayed(event.data) : this.#onSignal(JSON.parse(event.data)).catch(error => { console.error(error); this.#tryRelay(); });
  }

  #signalSend(message) { if (this.#signal.readyState === 1) this.#signal.send(JSON.stringify(message)); }

  async #onSignal(message) {
    if (message.t === 'error') { if (this.readyState === 0) this.#fail(message.reason); return; }
    if (message.t === 'joined') return this.#relayFirst || !window.RTCPeerConnection ? this.#tryRelay() : this.#offer();
    if (message.t !== 'sig') return;
    if (message.data.relay) return this.#openRelay(message.data.relay);
    if (!this.#peer) return;
    const { sdp, candidate, reachable } = message.data;
    if (typeof reachable === 'boolean') this.#hostReachable = reachable;
    if (sdp) {
      await this.#peer.setRemoteDescription({ type: 'answer', sdp });
      for (const early of this.#early.splice(0)) await this.#addCandidate(early);
    } else if (candidate) {
      if (this.#peer.remoteDescription) await this.#addCandidate(candidate); else this.#early.push(candidate);
    }
  }

  // 瀏覽器不認得某個位址時略過,其他位址仍可能連得上
  #addCandidate(candidate) { return this.#peer.addIceCandidate({ candidate, sdpMid: '0' }).catch(console.warn); }

  async #offer() {
    clearTimeout(this.#timer);
    this.#timer = setTimeout(() => this.#tryRelay(), DIRECT_TIMEOUT);
    const peer = this.#peer = new RTCPeerConnection({ iceServers: ICE_SERVERS });
    const channel = this.#channel = peer.createDataChannel('remote', { ordered: true });
    channel.binaryType = 'arraybuffer';
    channel.onopen = () => {
      if (this.readyState !== 0 || this.relay) return;
      clearTimeout(this.#timer);
      this.#signal.close();
      this.readyState = 1;
      this.onopen?.();
    };
    channel.onmessage = event => this.#receive(new Uint8Array(event.data));
    channel.onclose = () => { if (!this.relay) this.#closed(1006); };
    peer.onicecandidate = ({ candidate }) => {
      if (!candidate?.candidate) return;
      if (candidate.type === 'srflx') this.#reachable = true;
      this.#signalSend({ t: 'sig', data: { candidate: candidate.candidate } });
    };
    peer.onconnectionstatechange = () => {
      clearTimeout(this.#graceTimer);
      if (this.relay) return;
      if (peer.connectionState === 'failed') { if (this.readyState === 0) this.#tryRelay(); else this.#closed(1006); }
      // Wi-Fi 短暫中斷常會自己恢復,等幾秒再重新連線
      if (peer.connectionState === 'disconnected') this.#graceTimer = setTimeout(() => this.#closed(1006), 6000);
    };
    await peer.setLocalDescription(await peer.createOffer());
    this.#signalSend({ t: 'sig', data: { sdp: peer.localDescription.sdp } });
  }

  // ---------- 經由網站轉送 ----------

  /** 無法直連,請電腦改由網站轉送。兩端各自產生金鑰,網站只看得到公開的部分。 */
  async #tryRelay() {
    if (this.relay || this.readyState !== 0) return;
    this.relay = true;
    clearTimeout(this.#timer);
    this.#timer = setTimeout(() => this.#fail('direct'), RELAY_TIMEOUT);
    this.#peer?.close();
    this.onrelay?.();
    try {
      const pair = this.#pair = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
      this.#publicKey = new Uint8Array(await crypto.subtle.exportKey('raw', pair.publicKey));
      this.#signalSend({ t: 'sig', data: { relay: btoa(String.fromCharCode(...this.#publicKey)) } });
    } catch (error) { console.error(error); this.#fail('direct'); }
  }

  #pair; #publicKey;

  async #openRelay(hostKeyText) {
    if (!this.relay || !this.#pair || this.#keys) return;
    const hostKey = Uint8Array.from(atob(hostKeyText), c => c.charCodeAt(0));
    const shared = await crypto.subtle.deriveBits({ name: 'ECDH', public: await crypto.subtle.importKey('raw', hostKey, { name: 'ECDH', namedCurve: 'P-256' }, false, []) }, this.#pair.privateKey, 256);
    const salt = new Uint8Array([...this.#publicKey, ...hostKey]);
    const bits = await crypto.subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt, info: new TextEncoder().encode('remote-draw relay v1') },
      await crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveBits']), 512);
    const key = (from, use) => crypto.subtle.importKey('raw', bits.slice(from, from + 32), 'AES-GCM', false, [use]);
    this.#keys = { encrypt: await key(0, 'encrypt'), decrypt: await key(32, 'decrypt') };
    if (this.readyState !== 0) return;
    clearTimeout(this.#timer);
    this.readyState = 1;
    this.onopen?.();
  }

  /** 每個方向的金鑰只用在一條連線,而且依序傳送,所以用流水號當作 nonce。 */
  #nonce(counter) {
    const nonce = new Uint8Array(12);
    new DataView(nonce.buffer).setBigUint64(4, BigInt(counter));
    return nonce;
  }

  #queue(kind, data, wait) {
    const record = new Uint8Array(data.length + 5);
    record[0] = kind;
    new DataView(record.buffer).setUint32(1, data.length, true);
    record.set(data, 5);
    this.#outgoing.push(record);
    const at = performance.now() + wait;
    if (this.#flushTimer && this.#flushAt <= at) return;
    clearTimeout(this.#flushTimer);
    this.#flushAt = at;
    this.#flushTimer = setTimeout(() => this.#flush(), wait);
  }

  #flush() {
    clearTimeout(this.#flushTimer);
    this.#flushTimer = 0;
    const data = join(this.#outgoing.splice(0));
    for (let at = 0; at < data.length; at += RELAY_PACKET) {
      const part = data.subarray(at, at + RELAY_PACKET), iv = this.#nonce(this.#sent++);
      this.#sending = this.#sending.then(async () => {
        const packet = await crypto.subtle.encrypt({ name: 'AES-GCM', iv }, this.#keys.encrypt, part);
        if (this.#signal.readyState === 1) this.#signal.send(packet);
      }).catch(console.error);
    }
    return this.#sending;
  }

  #onRelayed(packet) {
    this.#receiving = this.#receiving.then(async () => {
      if (!this.#keys || this.readyState !== 1) return;
      const plain = new Uint8Array(await crypto.subtle.decrypt({ name: 'AES-GCM', iv: this.#nonce(this.#received++) }, this.#keys.decrypt, packet));
      const data = this.#stream.length ? join([this.#stream, plain]) : plain;
      let at = 0;
      while (data.length - at >= 5) {
        const size = new DataView(data.buffer, data.byteOffset + at).getUint32(1, true);
        if (data.length - at - 5 < size) break;
        this.#deliver(data[at], data.subarray(at + 5, at + 5 + size));
        at += 5 + size;
      }
      this.#stream = data.slice(at);
    }).catch(error => { console.error(error); this.#closed(1006); });
  }

  // ---------- 收送訊息 ----------

  #receive(chunk) {
    this.#parts.push(chunk.subarray(1));
    if (!(chunk[0] & LAST)) return;
    const parts = this.#parts;
    this.#parts = [];
    this.#deliver(chunk[0] & ~LAST, join(parts));
  }

  #deliver(kind, data) {
    if (kind === CLOSE) return this.#closed(new DataView(data.buffer, data.byteOffset).getUint16(0, true));
    this.onmessage?.({ data: kind === TEXT ? new TextDecoder().decode(data) : data.slice().buffer });
  }

  /** @param {string | ArrayBuffer} message */
  send(message) {
    if (this.readyState !== 1 || (!this.relay && this.#channel.readyState !== 'open')) return;
    const isText = typeof message === 'string';
    const data = isText ? new TextEncoder().encode(message) : new Uint8Array(message);
    if (this.relay) return this.#queue(isText ? TEXT : BINARY, data, message === '{"t":"ack"}' ? RELAY_ACK_FLUSH : RELAY_FLUSH);
    let at = 0;
    do {
      const part = data.subarray(at, at += CHUNK);
      const chunk = new Uint8Array(part.length + 1);
      chunk[0] = (isText ? TEXT : BINARY) | (at >= data.length ? LAST : 0);
      chunk.set(part, 1);
      this.#channel.send(chunk);
    } while (at < data.length);
  }

  close() {
    if (this.relay && this.readyState === 1) {
      this.#queue(CLOSE, new Uint8Array([1000 & 0xff, 1000 >> 8]), 0);
      const signal = this.#signal;
      this.#flush().then(() => signal.close());
      this.#closed(1000, '', null, true);
      return;
    }
    if (this.readyState === 1 && this.#channel.readyState === 'open') {
      this.#channel.send(new Uint8Array([CLOSE | LAST, 1000 & 0xff, 1000 >> 8]));
      const peer = this.#peer;
      this.#peer = null;
      setTimeout(() => peer.close(), 300); // 讓關閉通知先送出
    }
    this.#closed(1000);
  }

  /** 已經沒有回應,直接放棄這條連線。 */
  drop() { this.#closed(1006); }

  /** reason:code 代碼無效、rate 嘗試太多次、site 連不上網站、direct 無法直接連線 */
  #fail(reason) {
    this.#closed(4000, reason, { reachable: this.#reachable, hostReachable: this.#hostReachable });
  }

  #closed(code, reason = '', detail = null, keepSignal = false) {
    if (this.readyState === 3) return;
    this.readyState = 3;
    clearTimeout(this.#timer);
    clearTimeout(this.#graceTimer);
    clearTimeout(this.#flushTimer);
    if (!keepSignal) this.#signal.close();
    this.#peer?.close();
    this.onclose?.({ code, reason, detail });
  }
}
