'use strict';
const $ = id => document.getElementById(id);
const view = $('view'), canvas = $('screen'), drawLayer = $('drawLayer'), cursorIcon = $('cursor');
const mediaCanvas = $('mediaCanvas'), mediaCtx = mediaCanvas.getContext('2d', { alpha: false });
const cameraVideo = $('cameraVideo');
const context = canvas.getContext('2d', { alpha: false });
const drawCtx = drawLayer.getContext('2d');
const CLOSED_BY_NEW_CONNECTION = 4001;

let socket = null;
let leaving = false;                   // 使用者自己按了斷線
let cursor = { x: 0, y: 0 };           // 遠端像素座標
let lastLocalMove = 0;                 // 最後一次由本機移動游標的時間
let zoom = 1, scale = 1, offsetX = 0, offsetY = 0;
let focus = { x: 0, y: 0 };            // 放大時畫面中央對準的遠端座標
let direct = localStorage.getItem('touchMode') !== 'pad';   // 觸控模式:true=點哪到哪 false=觸控板

// ---------- 畫記狀態 ----------
let drawMode = false;
let drawTool = localStorage.getItem('drawTool') || 'pen';
let drawColor = localStorage.getItem('drawColor') || '#FF4D6D';
let drawSize = Math.min(32, Math.max(2, Number(localStorage.getItem('drawSize')) || 6));
let annotations = [];                  // 已提交的畫記
let canUndo = false, canRedo = false;
let activeStroke = null;               // 正在畫的筆畫/圖形
let pendingPoints = [];                // 待送出的點緩衝
let pendingDrawFrame = 0;
let strokeSeq = 0;
let drawOpSeq = 0;
let lastDrawRev = -1;
let drawMouseActive = false;
let drawTouch = null;                  // 畫記模式的觸控手勢

// ---------- 鏡頭／圖片即時投影狀態 ----------
let mediaMode = null;                  // null | 'camera' | 'image'
let cameraStream = null;
let cameraFacing = localStorage.getItem('cameraFacing') || 'environment';
let cameraMirror = localStorage.getItem('cameraMirror') === 'true';
let cameraFrozen = false;
let mediaRaf = 0;
let mediaSending = false;
let mediaLastSend = 0;
let mediaAckTimer = 0;
let mediaToken = 0;
let mediaImageDirty = false;
const mediaSourceCanvas = document.createElement('canvas');
const mediaSourceCtx = mediaSourceCanvas.getContext('2d', { alpha: false });
let mediaAnnotations = [];
let mediaRedoStack = [];
let mediaActiveStroke = null;
let mediaDrawMouse = false;
let mediaDrawTouch = null;

const send = message => {
  if (socket?.readyState !== 1) return;
  if (message.t !== 'ack' && message.t !== 'pong') lastUsed = Date.now();
  socket.send(JSON.stringify(message));
};
let lastUsed = 0;                      // 最後一次操作的時間
const isFreehand = tool => tool === 'pen' || tool === 'highlighter';

// ---------- 登入與連線 ----------

const CLOSED_BY_HOST = 4003;
let pendingPassword = '';              // 等待送出的密碼,驗證後就清掉
let signedIn = false;

/** 登入後取得的憑證,只留在這個分頁,斷線或重新整理後可以直接接回。 */
const ticket = {
  get() { try { return JSON.parse(sessionStorage.getItem('ticket')); } catch { return null; } },
  set(value) { if (value) sessionStorage.setItem('ticket', JSON.stringify(value)); else sessionStorage.removeItem('ticket'); },
};

/** 電腦使用固定代碼時記住它,下次不用再輸入。 */
const savedCode = {
  get() { try { return localStorage.getItem('code') ?? ''; } catch { return ''; } },
  set(value) { try { if (value) localStorage.setItem('code', value); else localStorage.removeItem('code'); } catch { } }, // 私密瀏覽可能無法儲存
};

const FAILED = {
  code: '找不到這個代碼。請確認電腦上的 8 位數代碼,臨時代碼每 10 分鐘會更換。',
  rate: '嘗試次數過多,請 1 分鐘後再試。',
  site: '連不上配對網站,請檢查平板的網路。如果是網站今天的免費額度用完了,早上 8 點會恢復。',
};

function directFailure({ reachable, hostReachable }) {
  const blocked = !reachable && hostReachable === false ? '平板和電腦兩邊的網路' : !reachable ? '平板這邊的網路' : hostReachable === false ? '電腦那邊的網路' : '';
  return '已找到電腦,但直連和 SSL 轉送都沒有成功。請確認電腦程式是 1.2.0 以上的版本。' + (blocked ? blocked + '可能擋住了直連(UDP)。' : '這兩個網路的組合不支援直連。')
    + '也可以讓平板和電腦連同一個 Wi-Fi,或改用手機熱點再試。';
}

function start() {
  const code = /^#(\d{8})$/.exec(location.hash)?.[1];
  if (location.hash) history.replaceState(null, '', location.pathname); // 代碼不留在網址裡
  if (code) {
    ticket.set(null);
    $('code').value = formatCode(code);
    showLogin('');
  } else if (ticket.get()) connect({ resume: ticket.get().resume });
  else showLogin('');
}

function clearLocalAnnotations() {
  if (pendingDrawFrame) { cancelAnimationFrame(pendingDrawFrame); pendingDrawFrame = 0; }
  pendingPoints = [];
  activeStroke = null;
  annotations = [];
  canUndo = false;
  canRedo = false;
  updateDrawActionButtons();
  renderAnnotations();
}

function showLogin(message) {
  if (!$('code').value) $('code').value = formatCode(savedCode.get());
  stopMediaProjection(false);
  clearLocalAnnotations();
  setDrawMode(false);
  setDrawRailOpen(false);
  setToolRailOpen(false);
  $('remote').hidden = true;
  $('login').hidden = false;
  setLoginBusy('');
  $('loginMessage').textContent = message;
  $($('code').value ? 'password' : 'code').focus();
}

function setLoginBusy(text) {
  $('loginButton').disabled = Boolean(text);
  $('loginButton').textContent = text || '連線';
}

const formatCode = digits => digits.length > 4 ? digits.slice(0, 4) + ' ' + digits.slice(4) : digits;

$('code').addEventListener('input', () => {
  const digits = $('code').value.replace(/[０-９]/g, c => String.fromCharCode(c.charCodeAt(0) - 0xfee0)).replace(/\D/g, '').slice(0, 8);
  $('code').value = formatCode(digits);
});

$('loginForm').addEventListener('submit', event => {
  event.preventDefault();
  $('loginMessage').textContent = '';
  const code = $('code').value.replace(/\D/g, '');
  if (code.length !== 8) {
    $('loginMessage').textContent = '請輸入電腦上顯示的 8 位數代碼。';
    $('code').focus();
    return;
  }
  pendingPassword = $('password').value;
  // 密碼打錯時連線還在,直接重送即可
  if (socket?.readyState === 1 && !signedIn && socket.code === code) {
    setLoginBusy('驗證密碼…');
    send({ t: 'login', password: pendingPassword });
  } else connect({ code });
});

function connect(target) {
  leaving = false;
  signedIn = false;
  drawOpSeq = 0;
  lastDrawRev = -1;
  clearLocalAnnotations();
  const resuming = Boolean(target.resume);
  if (resuming) {
    $('login').hidden = true;
    $('remote').hidden = false;
    notice('連線中…', true);
  } else setLoginBusy('正在直接連線…');

  const old = socket;
  socket = null;
  old?.close();
  const current = socket = new DirectLink(target, resuming && Date.now() - lastRelay < 600000);
  $('relayBadge').hidden = true;
  current.onrelay = () => { if (current === socket) { if (resuming) notice('無法直連,改走 SSL 轉送…', true); else setLoginBusy('直連不成功,改走 SSL…'); } };
  current.code = target.code;
  let drawing = Promise.resolve();     // 依序繪製,避免後到的畫面先畫
  current.onopen = () => {
    if (current !== socket) return;
    if (resuming) send({ t: 'login', token: ticket.get()?.token ?? '' });
    else { setLoginBusy('驗證密碼…'); send({ t: 'login', password: pendingPassword }); }
  };
  current.onmessage = event => {
    if (current !== socket) return;
    lastHeard = Date.now();
    if (typeof event.data === 'string') {
      const message = JSON.parse(event.data);
      if (message.t === 'ping') send({ t: 'pong' });
      else if (message.t === 'login') onLogin(message); else receive(message);
    } else drawing = drawing.then(() => draw(event.data)).catch(console.error).then(() => {
      if (current === socket) send({ t: 'ack' });
    });
  };
  current.onclose = event => {
    if (current !== socket) return;
    const wasSignedIn = signedIn;
    signedIn = false;
    stopMediaProjection(false);
    clearLocalAnnotations();
    if (leaving) return;
    if (event.code === CLOSED_BY_NEW_CONNECTION) { ticket.set(null); showLogin('已由另一個裝置接手操作。'); }
    else if (event.code === CLOSED_BY_HOST) { ticket.set(null); $('code').value = ''; showLogin('電腦已中斷連線,請重新輸入電腦上的代碼。'); }
    else if (event.reason === 'direct' && !resuming) showLogin(directFailure(event.detail));
    else if (resuming && event.reason === 'code') { ticket.set(null); showLogin('電腦已離線或已中斷連線,請重新輸入電腦上的代碼。'); }
    else if ((resuming || wasSignedIn) && ticket.get()) retry();
    else showLogin(FAILED[event.reason] ?? '連線中斷,請再試一次。');
  };
}

// 電腦每 5 秒會傳一次訊號;太久沒收到就重新連線,不必等瀏覽器判斷
let lastHeard = 0;
setInterval(() => {
  if (!signedIn) return;
  if (Date.now() - lastHeard > (socket.relay ? 40000 : 15000)) socket.drop();
  else if (socket.relay && Date.now() - lastUsed > RELAY_IDLE) pauseRelay();
}, 3000);

const RELAY_IDLE = 15 * 60000;         // 轉送會消耗免費額度,沒有操作就先暫停
let lastRelay = Number(sessionStorage.getItem('relay')) || 0; // 最近一次使用轉送的時間,重新整理後仍記得

function pauseRelay() {
  const saved = ticket.get();
  leaving = true;
  signedIn = false;
  stopMediaProjection(false);
  socket.close();
  $('relayBadge').hidden = true;
  notice('15 分鐘沒有操作,已暫停轉送以節省免費額度。點一下畫面繼續。', true);
  document.addEventListener('pointerup', () => { if (saved && ticket.get()?.resume === saved.resume) connect({ resume: saved.resume }); }, { once: true });
}

/** 網路中斷時逐漸拉長間隔重試,最多約 5 分鐘,避免一直使用免費額度。 */
let retries = 0;
function retry() {
  if (retries >= 14) { retries = 0; ticket.set(null); $('code').value = ''; showLogin('連線中斷太久,請重新輸入電腦上的代碼。'); return; }
  $('login').hidden = true;
  $('remote').hidden = false;
  notice('連線中斷,重新連線中…', true);
  const saved = ticket.get();
  setTimeout(() => { if (!leaving && ticket.get()?.resume === saved.resume && socket?.readyState === 3) connect({ resume: saved.resume }); },
    Math.min(30000, 1000 * 1.5 ** retries++));
}

function onLogin(message) {
  if (message.state === 'wait') {
    setLoginBusy('請在電腦上按「允許」…');
    return;
  }
  if (message.state === 'ok') {
    signedIn = true;
    retries = 0;
    pendingPassword = '';
    ticket.set({ resume: message.resume, token: message.token });
    if (socket.code) savedCode.set(message.fixedCode ? socket.code : '');
    $('password').value = '';
    $('code').value = '';
    $('password').blur();
    for (const element of document.querySelectorAll('[data-os]')) element.hidden = element.dataset.os !== message.os;
    $('showQuality').hidden = !message.quality; // 1.2.0 以前的電腦程式不支援
    if (message.quality) send({ t: 'quality', s: quality });
    setLoginBusy('');
    $('login').hidden = true;
    $('remote').hidden = false;
    lastUsed = Date.now();
    $('relayBadge').hidden = !socket.relay;
    if (socket.relay) {
      // 短時間內自動重新連線時,不重複提醒
      if (Date.now() - lastRelay > 600000) notice('無法直連,已改走 SSL 轉送。這會使用 Cloudflare 免費方案的每日額度,畫面也會比直連慢。額度用完會暫停,早上 8 點恢復,不會扣款。', false, 12000);
      else notice('');
      lastRelay = Date.now();
      sessionStorage.setItem('relay', lastRelay);
    } else notice('');
    layout();
    return;
  }
  const text = { password: '密碼錯誤。', locked: '密碼錯誤次數過多,請 5 分鐘後再試。', denied: '電腦沒有允許這次連線。', expired: '登入已失效,請重新輸入電腦上的代碼。' }[message.state];
  if (message.state === 'expired') ticket.set(null);
  if (message.state !== 'password') { leaving = true; socket.close(); }
  showLogin(text ?? '無法登入。');
  if (message.state === 'password') $('password').select();
}

async function draw(data) {
  const header = new DataView(data);
  const width = header.getInt32(0, true), height = header.getInt32(4, true), top = header.getInt32(8, true), rows = header.getInt32(12, true);
  const image = await createImageBitmap(new Blob([new Uint8Array(data, 16)], { type: 'image/jpeg' }));
  if (canvas.width !== width || canvas.height !== height) {
    canvas.width = width;
    canvas.height = height;
    drawLayer.width = width;
    drawLayer.height = height;
    layout();
    renderAnnotations();
  }
  context.drawImage(image, 0, top, width, rows); // 網路較慢時,電腦會先傳縮小的畫面
  image.close();
}

function receive(message) {
  switch (message.t) {
    case 'cursor':
      if (Date.now() - lastLocalMove > 300) { cursor = { x: message.x, y: message.y }; layout(); }
      break;
    case 'screen':
      notice(message.ok ? '' : '目前無法取得畫面。電腦可能已鎖定、正顯示系統權限視窗,或尚未允許「螢幕錄製」權限。', true);
      break;
    case 'notice':
      notice(message.s, false, 6000);
      break;
    case 'open':
      notice(message.ok ? '已在電腦開啟 ' + message.s : message.s ? '電腦無法開啟瀏覽器' : '這不是有效的網址');
      if (message.ok) $('link').value = '';
      break;
    case 'clipset':
      notice(message.ok ? '已放到遠端剪貼簿' : '遠端剪貼簿被占用,請再試一次');
      break;
    case 'clipget':
      if (message.ok && message.s) $('text').value = message.s;
      notice(!message.ok ? '遠端剪貼簿被占用,請再試一次' : message.s ? '已取得遠端剪貼簿' : '遠端剪貼簿沒有文字');
      break;
    case 'draw_sync':
      if (typeof message.rev === 'number' && message.rev < lastDrawRev) break;
      if (!message.fromHost && typeof message.ackSeq === 'number' && message.ackSeq < drawOpSeq) break;
      if (typeof message.rev === 'number') lastDrawRev = message.rev;
      if (message.fromHost && (!Array.isArray(message.items) || message.items.length === 0)) {
        if (pendingDrawFrame) { cancelAnimationFrame(pendingDrawFrame); pendingDrawFrame = 0; }
        pendingPoints = [];
        activeStroke = null;
      }
      annotations = Array.isArray(message.items) ? message.items : [];
      canUndo = Boolean(message.canUndo);
      canRedo = Boolean(message.canRedo);
      updateDrawActionButtons();
      renderAnnotations();
      break;
    case 'media_ack':
      mediaSending = false;
      clearTimeout(mediaAckTimer);
      if ((mediaMode === 'image' || (mediaMode === 'camera' && cameraFrozen)) && mediaImageDirty) {
        mediaImageDirty = false;
        sendMediaCanvasFrame(mediaToken, 0.84);
      }
      break;
    case 'media_closed':
      stopMediaProjection(false);
      notice('電腦端已結束畫面投影');
      break;
  }
}

let noticeTimer;
function notice(text, keep = false, duration = 2000) {
  clearTimeout(noticeTimer);
  $('notice').textContent = text;
  $('notice').hidden = !text;
  if (text && !keep) noticeTimer = setTimeout(() => { $('notice').hidden = true; }, duration);
}

// ---------- 畫面縮放:觸控板模式放大時跟著游標移動 ----------

function layout() {
  if (!canvas.width) return;
  if (!direct && !drawMode) focus = { ...cursor };  // 點哪到哪或畫記模式時畫面不跟著游標跑
  const viewWidth = view.clientWidth, viewHeight = view.clientHeight;
  scale = Math.min(viewWidth / canvas.width, viewHeight / canvas.height) * zoom;
  offsetX = place(viewWidth, canvas.width * scale, focus.x * scale);
  offsetY = place(viewHeight, canvas.height * scale, focus.y * scale);
  const transform = `translate(${offsetX}px, ${offsetY}px) scale(${scale})`;
  canvas.style.transform = transform;
  drawLayer.style.transform = transform;
  cursorIcon.style.transform = `translate(${offsetX + cursor.x * scale}px, ${offsetY + cursor.y * scale}px)`;
}

function place(viewSize, contentSize, focus) {
  if (contentSize <= viewSize) return (viewSize - contentSize) / 2;
  return Math.min(0, Math.max(viewSize - contentSize, viewSize / 2 - focus));
}

// 螢幕鍵盤彈出時縮小畫面,讓文字框保持可見
function fitViewport() {
  const viewport = window.visualViewport;
  $('remote').style.height = viewport.height + 'px';
  $('remote').style.top = viewport.offsetTop + 'px';
  focus = { ...cursor };
  layout();
}
window.visualViewport.addEventListener('resize', fitViewport);
window.visualViewport.addEventListener('scroll', fitViewport);

// ---------- 畫記繪製與即時同步 ----------

function toNormalized(clientX, clientY) {
  const pt = toRemote(clientX, clientY);
  return {
    x: Math.min(1, Math.max(0, pt.x / Math.max(1, canvas.width))),
    y: Math.min(1, Math.max(0, pt.y / Math.max(1, canvas.height))),
  };
}

function constrainPoint(start, end, tool) {
  const dx = (end.x - start.x) * canvas.width;
  const dy = (end.y - start.y) * canvas.height;
  if (tool === 'line' || tool === 'arrow') {
    const angle = Math.round(Math.atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
    const len = Math.hypot(dx, dy);
    return {
      x: Math.min(1, Math.max(0, start.x + (Math.cos(angle) * len) / canvas.width)),
      y: Math.min(1, Math.max(0, start.y + (Math.sin(angle) * len) / canvas.height)),
    };
  }
  const side = Math.max(Math.abs(dx), Math.abs(dy));
  return {
    x: Math.min(1, Math.max(0, start.x + (Math.sign(dx || 1) * side) / canvas.width)),
    y: Math.min(1, Math.max(0, start.y + (Math.sign(dy || 1) * side) / canvas.height)),
  };
}

function beginStroke(nx, ny) {
  const id = `s${Date.now().toString(36)}_${++strokeSeq}`;
  const pts = isFreehand(drawTool) ? [[nx, ny]] : [[nx, ny], [nx, ny]];
  activeStroke = { id, tool: drawTool, color: drawColor, size: drawSize, points: pts };
  pendingPoints = [];
  send({ t: 'draw_begin', seq: ++drawOpSeq, id, tool: drawTool, color: drawColor, size: drawSize, x: nx, y: ny });
  updateDrawActionButtons();
  renderAnnotations();
}

function updateStroke(nx, ny, shiftKey = false) {
  if (!activeStroke) return;
  if (isFreehand(activeStroke.tool)) {
    const last = activeStroke.points[activeStroke.points.length - 1];
    const distPx = Math.hypot((nx - last[0]) * canvas.width, (ny - last[1]) * canvas.height);
    if (distPx < 1.5) return;
    activeStroke.points.push([nx, ny]);
    pendingPoints.push([nx, ny]);
  } else {
    let target = { x: nx, y: ny };
    if (shiftKey) target = constrainPoint({ x: activeStroke.points[0][0], y: activeStroke.points[0][1] }, target, activeStroke.tool);
    activeStroke.points[1] = [target.x, target.y];
    pendingPoints = [[target.x, target.y]];
  }
  renderAnnotations();
  if (!pendingDrawFrame) pendingDrawFrame = requestAnimationFrame(flushDrawPoints);
}

function flushDrawPoints() {
  pendingDrawFrame = 0;
  if (!activeStroke || pendingPoints.length === 0) return;
  const pts = pendingPoints;
  pendingPoints = [];
  const last = pts[pts.length - 1];
  send({ t: 'draw_point', id: activeStroke.id, x: last[0], y: last[1], pts });
}

function finishStroke() {
  if (!activeStroke) return;
  if (pendingDrawFrame) { cancelAnimationFrame(pendingDrawFrame); pendingDrawFrame = 0; }
  flushDrawPoints();
  const committed = activeStroke;
  activeStroke = null;
  annotations.push(committed);
  canUndo = true;
  canRedo = false;
  updateDrawActionButtons();
  renderAnnotations();
  send({ t: 'draw_end', seq: ++drawOpSeq, id: committed.id });
}

function renderAnnotations() {
  const w = drawLayer.width, h = drawLayer.height;
  if (!w || !h) return;
  drawCtx.clearRect(0, 0, w, h);
  for (const item of annotations) drawItem(drawCtx, item, w, h);
  if (activeStroke) drawItem(drawCtx, activeStroke, w, h);
}

function drawItem(ctx, item, w, h) {
  const pts = item.points;
  if (!pts || pts.length === 0) return;
  const scaleH = h / 1080;
  const strokeWidth = Math.max(1.2, (item.size || 6) * scaleH);

  ctx.save();
  ctx.strokeStyle = item.color || '#FF4D6D';
  ctx.fillStyle = item.color || '#FF4D6D';
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
  ctx.lineWidth = strokeWidth;

  switch (item.tool) {
    case 'pen':
      drawFreehand(ctx, pts, strokeWidth, w, h);
      break;
    case 'highlighter':
      ctx.globalAlpha = 0.38;
      ctx.lineWidth = Math.max(6, strokeWidth * 2.8);
      drawFreehand(ctx, pts, ctx.lineWidth, w, h);
      break;
    case 'line': {
      if (pts.length < 2) break;
      ctx.beginPath();
      ctx.moveTo(pts[0][0] * w, pts[0][1] * h);
      ctx.lineTo(pts[1][0] * w, pts[1][1] * h);
      ctx.stroke();
      break;
    }
    case 'arrow': {
      if (pts.length < 2) break;
      const x1 = pts[0][0] * w, y1 = pts[0][1] * h;
      const x2 = pts[1][0] * w, y2 = pts[1][1] * h;
      ctx.beginPath();
      ctx.moveTo(x1, y1);
      ctx.lineTo(x2, y2);
      const len = Math.hypot(x2 - x1, y2 - y1);
      if (len >= 1) {
        const headLen = Math.min(len * 0.45, Math.max(14, strokeWidth * 3.8));
        const angle = Math.atan2(y2 - y1, x2 - x1);
        const spread = Math.PI / 6.2;
        ctx.moveTo(x2, y2);
        ctx.lineTo(x2 - headLen * Math.cos(angle - spread), y2 - headLen * Math.sin(angle - spread));
        ctx.moveTo(x2, y2);
        ctx.lineTo(x2 - headLen * Math.cos(angle + spread), y2 - headLen * Math.sin(angle + spread));
      }
      ctx.stroke();
      break;
    }
    case 'ellipse':
    case 'filled-ellipse': {
      if (pts.length < 2) break;
      const x1 = pts[0][0] * w, y1 = pts[0][1] * h;
      const x2 = pts[1][0] * w, y2 = pts[1][1] * h;
      const cx = (x1 + x2) / 2, cy = (y1 + y2) / 2;
      const rx = Math.abs(x2 - x1) / 2, ry = Math.abs(y2 - y1) / 2;
      ctx.beginPath();
      ctx.ellipse(cx, cy, rx, ry, 0, 0, Math.PI * 2);
      if (item.tool === 'filled-ellipse') ctx.fill(); else ctx.stroke();
      break;
    }
    case 'rect':
    case 'filled-rect': {
      if (pts.length < 2) break;
      const x1 = pts[0][0] * w, y1 = pts[0][1] * h;
      const x2 = pts[1][0] * w, y2 = pts[1][1] * h;
      const rx = Math.min(x1, x2), ry = Math.min(y1, y2);
      const rw = Math.abs(x2 - x1), rh = Math.abs(y2 - y1);
      if (item.tool === 'filled-rect') ctx.fillRect(rx, ry, rw, rh);
      else ctx.strokeRect(rx, ry, rw, rh);
      break;
    }
  }
  ctx.restore();
}

function drawFreehand(ctx, pts, width, w, h) {
  if (pts.length === 1) {
    ctx.beginPath();
    ctx.arc(pts[0][0] * w, pts[0][1] * h, width / 2, 0, Math.PI * 2);
    ctx.fill();
    return;
  }
  ctx.beginPath();
  ctx.moveTo(pts[0][0] * w, pts[0][1] * h);
  if (pts.length === 2) {
    ctx.lineTo(pts[1][0] * w, pts[1][1] * h);
  } else {
    for (let i = 1; i < pts.length - 1; i++) {
      const cx = pts[i][0] * w, cy = pts[i][1] * h;
      const nx = pts[i + 1][0] * w, ny = pts[i + 1][1] * h;
      ctx.quadraticCurveTo(cx, cy, (cx + nx) / 2, (cy + ny) / 2);
    }
    const last = pts[pts.length - 1];
    ctx.lineTo(last[0] * w, last[1] * h);
  }
  ctx.stroke();
}

function setDrawMode(enabled) {
  if (drawMode === enabled) return;
  drawMode = enabled;
  if (!enabled) {
    finishStroke();
    finishMediaStroke();
    drawMouseActive = false;
    drawTouch = null;
    mediaDrawMouse = false;
    mediaDrawTouch = null;
    closeDrawFlyouts();
  } else {
    release();
    endGesture();
    mouseDown = false;
    cursorIcon.toggleAttribute('hidden', true);
  }
  $('remote').classList.toggle('drawing-mode', drawMode);
  view.classList.toggle('drawing', drawMode);
  $('mediaStage').classList.toggle('drawing', drawMode);
  $('drawTab').setAttribute('data-tip', drawMode ? '畫記中（點此展開）' : '畫筆工具');
  updateDrawActionButtons();
  layout();
}

function setDrawRailOpen(open) {
  $('drawDock').classList.toggle('collapsed', !open);
  $('drawTab').setAttribute('aria-expanded', String(open));
  if (!open) closeDrawFlyouts();
}

function setToolRailOpen(open) {
  $('dock').classList.toggle('collapsed', !open);
  $('collapse').setAttribute('aria-expanded', String(open));
  if (!open) togglePanel('');
}

function closeDrawFlyouts() {
  for (const [flyoutId, triggerId] of [['colorFlyout', 'colorTrigger'], ['sizeFlyout', 'sizeTrigger']]) {
    $(flyoutId).hidden = true;
    $(triggerId).setAttribute('aria-expanded', 'false');
  }
}

function toggleDrawFlyout(flyoutId, triggerId) {
  const flyout = $(flyoutId);
  const opening = flyout.hidden;
  closeDrawFlyouts();
  if (!opening) return;
  const railRect = $('drawRail').getBoundingClientRect();
  const btnRect = $(triggerId).getBoundingClientRect();
  const centerY = btnRect.top + btnRect.height / 2 - railRect.top;
  flyout.style.top = `${Math.max(36, Math.min(railRect.height - 36, centerY))}px`;
  flyout.hidden = false;
  $(triggerId).setAttribute('aria-expanded', 'true');
}

function updateDrawActionButtons() {
  if (mediaMode) {
    const hasAny = mediaAnnotations.length > 0 || mediaActiveStroke !== null;
    $('drawUndo').disabled = !hasAny;
    $('drawRedo').disabled = mediaRedoStack.length === 0;
    $('drawClear').disabled = !hasAny;
    return;
  }
  const hasAny = annotations.length > 0 || activeStroke !== null;
  $('drawUndo').disabled = !canUndo;
  $('drawRedo').disabled = !canRedo;
  $('drawClear').disabled = !hasAny;
}

function selectDrawTool(tool) {
  drawTool = tool;
  localStorage.setItem('drawTool', tool);
  for (const btn of $('drawTools').querySelectorAll('button[data-tool]')) {
    btn.setAttribute('aria-pressed', String(btn.dataset.tool === tool));
  }
}

function selectDrawColor(color) {
  drawColor = color;
  localStorage.setItem('drawColor', color);
  $('colorPreview').style.background = color;
  $('drawTabDot').style.background = color;
  $('customColor').value = color;
  for (const btn of $('drawColors').querySelectorAll('button[data-color]')) {
    btn.setAttribute('aria-pressed', String(btn.dataset.color.toLowerCase() === color.toLowerCase()));
  }
}

function selectDrawSize(size) {
  drawSize = Math.min(32, Math.max(2, Math.round(Number(size) || 6)));
  localStorage.setItem('drawSize', String(drawSize));
  $('drawSizeRange').value = String(drawSize);
  $('drawSizeValue').textContent = drawSize + 'px';
  const dotPx = Math.round(5 + ((drawSize - 2) / 30) * 14);
  $('sizePreviewDot').style.width = `${dotPx}px`;
  $('sizePreviewDot').style.height = `${dotPx}px`;
  if (!CSS.supports('accent-color', 'auto')) {
    const pct = ((drawSize - 2) / 30) * 100;
    $('drawSizeRange').style.setProperty('--progress', `${pct}%`);
  }
  for (const btn of $('drawSizes').querySelectorAll('button[data-size]')) {
    btn.setAttribute('aria-pressed', String(Number(btn.dataset.size) === drawSize));
  }
}

// ---------- 滑鼠 ----------

let pendingMove = 0;
function flushMove() {
  if (!pendingMove) return;
  cancelAnimationFrame(pendingMove);
  pendingMove = 0;
  send({ t: 'move', x: (Math.floor(cursor.x) + 0.5) / canvas.width, y: (Math.floor(cursor.y) + 0.5) / canvas.height });
}

function setCursor(x, y) {
  lastLocalMove = Date.now();
  cursor.x = Math.min(canvas.width - 1, Math.max(0, x));
  cursor.y = Math.min(canvas.height - 1, Math.max(0, y));
  if (!pendingMove) pendingMove = requestAnimationFrame(flushMove);
}

const button = (b, d) => { flushMove(); send({ t: 'button', b, d }); };
const click = b => { button(b, true); button(b, false); };

function toRemote(clientX, clientY) {
  const box = view.getBoundingClientRect();
  return { x: (clientX - box.left - offsetX) / scale, y: (clientY - box.top - offsetY) / scale };
}

function moveTo(clientX, clientY) {
  const point = toRemote(clientX, clientY);
  setCursor(point.x, point.y);
}

function moveToMouse(event) {
  cursorIcon.toggleAttribute('hidden', true);    // SVG 元素沒有 hidden 屬性可設
  moveTo(event.clientX, event.clientY);
}

// touchstart 已取消預設行為,觸控不會再產生 mouse 事件
let mouseDown = false;
view.addEventListener('mousedown', event => {
  event.preventDefault();
  document.activeElement?.blur();      // 讓鍵盤回到遠端
  closeDrawFlyouts();
  if (drawMode) {
    if (event.button !== 0 || !canvas.width) return;
    drawMouseActive = true;
    const { x, y } = toNormalized(event.clientX, event.clientY);
    beginStroke(x, y);
    return;
  }
  mouseDown = true;
  moveToMouse(event);
  button(event.button, true);
});
// 監聽 window,拖曳到畫面外時仍能移動與放開
window.addEventListener('mousemove', event => {
  if (drawMouseActive) {
    const { x, y } = toNormalized(event.clientX, event.clientY);
    updateStroke(x, y, event.shiftKey);
    return;
  }
  if (drawMode) return;
  if (mouseDown || view.contains(event.target)) moveToMouse(event);
});
window.addEventListener('mouseup', event => {
  if (drawMouseActive) {
    event.preventDefault();
    drawMouseActive = false;
    finishStroke();
    return;
  }
  if (!mouseDown) return;
  event.preventDefault();
  mouseDown = event.buttons !== 0;
  button(event.button, false);
});
view.addEventListener('contextmenu', event => event.preventDefault());
view.addEventListener('wheel', event => {
  event.preventDefault();
  if (drawMode) return;
  const unit = event.deltaMode === 1 ? 40 : 1.2;   // 行或像素,換算成 Windows 滾輪單位(一格 120)
  scroll(event.deltaX * unit, -event.deltaY * unit);
}, { passive: false });

let wheelX = 0, wheelY = 0;
function scroll(dx, dy) {
  wheelX += dx; wheelY += dy;
  const x = Math.trunc(wheelX), y = Math.trunc(wheelY);
  if (!x && !y) return;
  wheelX -= x; wheelY -= y;
  flushMove();
  send({ t: 'wheel', x, y });
}

// ---------- 觸控 ----------
// 畫記模式:單指畫記,雙指縮放平移畫面
// 點哪到哪:游標直接跳到手指位置,單指或三指移動=按住左鍵拖曳(可繪圖) 雙指輕點=右鍵
// 觸控板:單指移動=游標依手指移動的距離移動。其餘手勢相同:
// 輕點=左鍵 輕點兩下=雙擊 輕點後按住移動=拖曳
// 長按=右鍵 雙指移動=捲動 雙指開合=縮放

const TAP_MOVE = 8, TAP_DELAY = 220, LONG_PRESS = 550;
const SAME_SPOT = 30, EDGE = 20;       // 兩次輕點視為同一處的距離;畫面外仍算點在邊緣的距離
let gesture = null, tapTimer = null, lastTap = null;

const distance = t => Math.hypot(t[0].clientX - t[1].clientX, t[0].clientY - t[1].clientY);
const middle = t => ({               // 所有手指的中心
  x: [...t].reduce((sum, touch) => sum + touch.clientX, 0) / t.length,
  y: [...t].reduce((sum, touch) => sum + touch.clientY, 0) / t.length,
});

view.addEventListener('touchstart', event => {
  event.preventDefault();
  document.activeElement?.blur();
  closeDrawFlyouts();
  const touches = event.targetTouches; // 不含按在虛擬左右鍵上的手指

  if (drawMode) {
    if (!canvas.width) return;
    if (touches.length === 1) {
      const { clientX: x, clientY: y } = touches[0];
      if (!onScreen(x, y)) { drawTouch = null; return; }
      drawTouch = { type: 'pending', startX: x, startY: y };
    } else if (touches.length === 2) {
      // 雙指手勢：若原本剛開始畫記則先結束，改為縮放平移
      if (drawTouch?.type === 'draw') finishStroke();
      drawTouch = { type: 'pinch', distance: distance(touches), zoom, ...middle(touches) };
    }
    return;
  }

  cursorIcon.toggleAttribute('hidden', false);
  if (touches.length === 1 && padHeld) {
    gesture = { type: 'move', x: touches[0].clientX, y: touches[0].clientY };   // 按住虛擬鍵拖曳
  } else if (touches.length === 1) {
    const { clientX: x, clientY: y } = touches[0];
    let afterTap = tapTimer !== null;
    clearTimeout(tapTimer);
    tapTimer = null;
    if (direct) {
      if (afterTap && Math.hypot(x - lastTap.x, y - lastTap.y) > SAME_SPOT) {
        click(0);                      // 很快點了另一處:先完成前一次點擊
        afterTap = false;
      }
      if (!onScreen(x, y)) { gesture = null; return; }
      if (!afterTap) { moveTo(x, y); layout(); }
    }
    gesture = { type: 'tap', afterTap, startX: x, startY: y, x, y };
    if (!afterTap) gesture.longPress = setTimeout(() => {
      gesture.type = 'done';
      click(2);
    }, LONG_PRESS);
  } else if (touches.length === 2) {
    endGesture();
    gesture = { type: 'two', start: Date.now(), distance: distance(touches), zoom, ...middle(touches) };
    if (direct) { moveTo(gesture.x, gesture.y); layout(); }   // 捲動手指所在的視窗
  } else if (touches.length === 3 && direct) {
    endGesture();
    gesture = { type: 'three', ...middle(touches) };
    moveTo(gesture.x, gesture.y);
    layout();
  }
}, { passive: false });

view.addEventListener('touchmove', event => {
  event.preventDefault();
  const touches = event.targetTouches;

  if (drawMode) {
    if (!drawTouch) return;
    if (touches.length === 2 && drawTouch.type === 'pinch') {
      const now = middle(touches);
      const held = toRemote(drawTouch.x, drawTouch.y), oldZoom = zoom;
      zoom = Math.min(6, Math.max(1, drawTouch.zoom * distance(touches) / Math.max(1, drawTouch.distance)));
      const box = view.getBoundingClientRect(), newScale = scale * zoom / oldZoom;
      focus = {
        x: held.x + (view.clientWidth / 2 - (now.x - box.left)) / newScale,
        y: held.y + (view.clientHeight / 2 - (now.y - box.top)) / newScale,
      };
      drawTouch.x = now.x; drawTouch.y = now.y;
      layout();
      return;
    }
    if (touches.length === 1) {
      const t = touches[0];
      if (drawTouch.type === 'pending') {
        if (Math.hypot(t.clientX - drawTouch.startX, t.clientY - drawTouch.startY) < 2) return;
        drawTouch.type = 'draw';
        const start = toNormalized(drawTouch.startX, drawTouch.startY);
        beginStroke(start.x, start.y);
      }
      if (drawTouch.type === 'draw') {
        const pt = toNormalized(t.clientX, t.clientY);
        updateStroke(pt.x, pt.y);
      }
    }
    return;
  }

  if (!gesture) return;
  if (touches.length === 3) moveThreeFingers(touches);
  else if (touches.length === 2) moveTwoFingers(touches);
  else if (touches.length === 1) moveOneFinger(touches[0]);
}, { passive: false });

function onScreen(clientX, clientY) {
  const { x, y } = toRemote(clientX, clientY), edge = EDGE / scale;
  return x >= -edge && y >= -edge && x <= canvas.width + edge && y <= canvas.height + edge;
}

function moveOneFinger(touch) {
  if (gesture.type === 'tap') {
    if (Math.hypot(touch.clientX - gesture.startX, touch.clientY - gesture.startY) < TAP_MOVE) return;
    clearTimeout(gesture.longPress);
    gesture.type = direct || gesture.afterTap ? 'drag' : 'move';
    if (direct) moveTo(gesture.startX, gesture.startY);   // 從手指落下處開始拖曳
    if (gesture.type === 'drag') button(0, true);
  }
  if (gesture.type !== 'move' && gesture.type !== 'drag') return;
  if (direct) moveTo(touch.clientX, touch.clientY);
  else {
    const speed = 1.4 / scale;
    setCursor(cursor.x + (touch.clientX - gesture.x) * speed, cursor.y + (touch.clientY - gesture.y) * speed);
  }
  gesture.x = touch.clientX; gesture.y = touch.clientY;
  layout();
}

function moveTwoFingers(touches) {
  const now = middle(touches);
  if (gesture.type === 'two') {
    if (Math.abs(distance(touches) - gesture.distance) > 24) gesture.type = 'pinch';
    else if (Math.hypot(now.x - gesture.x, now.y - gesture.y) > 10) gesture.type = 'scroll';
  }
  if (gesture.type === 'pinch') {
    const held = toRemote(gesture.x, gesture.y), oldZoom = zoom;
    zoom = Math.min(6, Math.max(1, gesture.zoom * distance(touches) / gesture.distance));
    if (direct) {                      // 兩指之間的內容跟著手指縮放與平移
      const box = view.getBoundingClientRect(), newScale = scale * zoom / oldZoom;
      focus = {
        x: held.x + (view.clientWidth / 2 - (now.x - box.left)) / newScale,
        y: held.y + (view.clientHeight / 2 - (now.y - box.top)) / newScale,
      };
      gesture.x = now.x; gesture.y = now.y;
    }
    layout();
  } else if (gesture.type === 'scroll') {
    scroll((gesture.x - now.x) * 3, (now.y - gesture.y) * 3);
    gesture.x = now.x; gesture.y = now.y;
  }
}

function moveThreeFingers(touches) {
  const now = middle(touches);
  if (gesture.type === 'three') {
    if (Math.hypot(now.x - gesture.x, now.y - gesture.y) < TAP_MOVE) return;
    gesture.type = 'drag';
    button(0, true);
  }
  if (gesture.type !== 'drag') return;
  moveTo(now.x, now.y);
  layout();
}

function endGesture() {
  if (!gesture) return;
  clearTimeout(gesture.longPress);
  if (gesture.type === 'drag') button(0, false);
  gesture = null;
}

view.addEventListener('touchend', event => {
  event.preventDefault();
  if (drawMode) {
    if (drawTouch?.type === 'pending' && isFreehand(drawTool)) {
      const pt = toNormalized(drawTouch.startX, drawTouch.startY);
      beginStroke(pt.x, pt.y);
      finishStroke();
    } else if (drawTouch?.type === 'draw') {
      finishStroke();
    }
    if (event.targetTouches.length === 0) drawTouch = null;
    return;
  }
  if (gesture?.type === 'tap') {
    if (gesture.afterTap) { click(0); click(0); }
    else {
      lastTap = { x: gesture.startX, y: gesture.startY };
      tapTimer = setTimeout(() => { tapTimer = null; click(0); }, TAP_DELAY);
    }
  } else if (direct && gesture?.type === 'two' && Date.now() - gesture.start < LONG_PRESS) click(2);
  endGesture();
}, { passive: false });
view.addEventListener('touchcancel', () => {
  if (drawMode) { finishStroke(); drawTouch = null; return; }
  endGesture();
});

// 觸控板模式的虛擬左右鍵:可按住,同時用另一指滑動來拖曳
let padHeld = 0;                       // 目前按住的虛擬鍵數量
for (const [id, b] of [['padLeft', 0], ['padRight', 2]]) {
  const pad = $(id);
  let pointer = null;
  pad.addEventListener('touchstart', event => event.preventDefault(), { passive: false });
  pad.addEventListener('contextmenu', event => event.preventDefault());
  pad.addEventListener('pointerdown', event => {
    if (pointer !== null) return;
    pointer = event.pointerId;
    pad.setPointerCapture(pointer);
    pad.classList.add('held');
    padHeld++;
    if (tapTimer !== null) { clearTimeout(tapTimer); tapTimer = null; click(0); }   // 先完成前一次輕點
    if (gesture?.type === 'tap') { clearTimeout(gesture.longPress); gesture.type = 'move'; }
    button(b, true);
  });
  const up = event => {
    if (event.pointerId !== pointer) return;
    pointer = null;
    pad.classList.remove('held');
    padHeld--;
    button(b, false);
  };
  pad.addEventListener('pointerup', up);
  pad.addEventListener('pointercancel', up);
}

// ---------- 鍵盤 ----------

window.addEventListener('keydown', event => {
  if ($('remote').hidden || $('dock').contains(document.activeElement)) return;
  if (mediaMode) {
    if (drawMode) {
      const mod = event.ctrlKey || event.metaKey;
      if (mod && event.key.toLowerCase() === 'z') {
        event.preventDefault();
        if (event.shiftKey) redoMediaStroke(); else undoMediaStroke();
        return;
      }
      if (mod && event.key.toLowerCase() === 'y') {
        event.preventDefault();
        redoMediaStroke();
        return;
      }
      if (event.key === 'Escape') {
        event.preventDefault();
        setDrawMode(false);
        setDrawRailOpen(false);
        return;
      }
    } else if (event.key === 'Escape') {
      event.preventDefault();
      stopMediaProjection(true);
    }
    return;
  }
  if (drawMode) {
    const mod = event.ctrlKey || event.metaKey;
    if (mod && event.key.toLowerCase() === 'z') {
      event.preventDefault();
      send({ t: event.shiftKey ? 'draw_redo' : 'draw_undo', seq: ++drawOpSeq });
    } else if (mod && event.key.toLowerCase() === 'y') {
      event.preventDefault();
      send({ t: 'draw_redo', seq: ++drawOpSeq });
    } else if (event.key === 'Escape') {
      event.preventDefault();
      setDrawMode(false);
      setDrawRailOpen(false);
    }
    return;
  }
  event.preventDefault();
  send({ t: 'key', c: event.code, d: true });
});
window.addEventListener('keyup', event => {
  if ($('remote').hidden || $('dock').contains(document.activeElement) || drawMode) return;
  send({ t: 'key', c: event.code, d: false });
  if (event.key === 'Meta') release();  // macOS 按住 Command 時不會送出其他鍵的放開事件
});
// 離開頁面或切到文字框時放開所有按鍵,避免遠端卡鍵
const release = () => send({ t: 'release' });
window.addEventListener('blur', () => {
  release();
  if (drawMouseActive) { drawMouseActive = false; finishStroke(); }
  if (mediaDrawMouse) { mediaDrawMouse = false; finishMediaStroke(); }
});
$('dock').addEventListener('focusin', release);
document.addEventListener('visibilitychange', () => { if (document.hidden) release(); });

// ---------- 工具列 ----------

function togglePanel(name) {
  for (const id of ['Link', 'Text', 'Keys', 'Quality']) {
    const panel = $(id.toLowerCase() + 'Panel');
    panel.hidden = id !== name || !panel.hidden;
    $('show' + id).setAttribute('aria-expanded', String(!panel.hidden));
  }
}

function openDrawRail() {
  const firstEnter = !drawMode;
  setDrawMode(true);
  setDrawRailOpen(true);
  togglePanel('');
  if (firstEnter) {
    notice(mediaMode ? '畫記模式：可直接在鏡頭／圖片上畫記，PC 會同步顯示' : '畫記模式：直接在畫面上畫記，會即時顯示在電腦螢幕');
  }
}

$('drawTab').onclick = () => {
  openDrawRail();
  $('drawTab').blur();
};
$('drawRailCollapse').onclick = () => {
  setDrawRailOpen(false);
  $('drawRailCollapse').blur();
};
$('collapse').onclick = () => {
  setToolRailOpen(true);
  $('collapse').blur();
};
$('toolRailCollapse').onclick = () => {
  setToolRailOpen(false);
  $('toolRailCollapse').blur();
};
$('showLink').onclick = () => { togglePanel('Link'); if (!$('linkPanel').hidden) $('link').focus(); };
$('showText').onclick = () => { togglePanel('Text'); if (!$('textPanel').hidden) $('text').focus(); };
$('showKeys').onclick = () => togglePanel('Keys');
$('showQuality').onclick = () => togglePanel('Quality');
$('showCamera').onclick = () => {
  $('showCamera').blur();
  startCameraProjection();
};
$('showPhoto').onclick = () => {
  $('showPhoto').blur();
  $('mediaFile').click();
};

// ---------- 鏡頭／圖片即時最大化投影 ----------

function updateMediaUI() {
  const isCam = mediaMode === 'camera';
  const isImg = mediaMode === 'image';
  const active = isCam || isImg;
  $('mediaStage').hidden = !active;
  $('remote').classList.toggle('media-mode', active);
  $('showCamera').classList.toggle('active', isCam);
  $('showPhoto').classList.toggle('active', isImg);
  $('mediaTitle').textContent = isCam ? (cameraFrozen ? '鏡頭已凍結' : '鏡頭投影中') : '圖片投影中';
  $('mediaFreeze').hidden = !isCam;
  $('mediaFlip').hidden = !isCam;
  $('mediaSwitchCam').hidden = !isCam;
  $('mediaStartCam').hidden = !isImg;
  $('mediaPickPhoto').textContent = isImg ? '換一張圖' : '改投圖片';
  $('mediaFreeze').setAttribute('aria-pressed', String(cameraFrozen));
  $('mediaFreeze').textContent = cameraFrozen ? '取消凍結' : '凍結畫面';
  $('mediaFlip').setAttribute('aria-pressed', String(cameraMirror));
  $('mediaFlip').textContent = cameraMirror ? '水平翻轉：開' : '水平翻轉';
}

function stopCameraStreamOnly() {
  if (mediaRaf) { cancelAnimationFrame(mediaRaf); mediaRaf = 0; }
  clearTimeout(mediaAckTimer);
  mediaSending = false;
  if (cameraStream) {
    for (const track of cameraStream.getTracks()) track.stop();
    cameraStream = null;
  }
  cameraVideo.srcObject = null;
}

function resetMediaAnnotations() {
  mediaAnnotations = [];
  mediaRedoStack = [];
  mediaActiveStroke = null;
  mediaDrawMouse = false;
  mediaDrawTouch = null;
  mediaImageDirty = false;
  updateDrawActionButtons();
}

function getMediaDisplayRect() {
  const box = $('mediaStage').getBoundingClientRect();
  const mw = Math.max(1, mediaCanvas.width), mh = Math.max(1, mediaCanvas.height);
  const s = Math.min(box.width / mw, box.height / mh);
  const dw = mw * s, dh = mh * s;
  return { left: box.left + (box.width - dw) / 2, top: box.top + (box.height - dh) / 2, width: dw, height: dh };
}

function toMediaNormalized(clientX, clientY) {
  const r = getMediaDisplayRect();
  return {
    x: Math.min(1, Math.max(0, (clientX - r.left) / Math.max(1, r.width))),
    y: Math.min(1, Math.max(0, (clientY - r.top) / Math.max(1, r.height))),
  };
}

function constrainMediaPoint(start, end, tool) {
  const w = Math.max(1, mediaCanvas.width), h = Math.max(1, mediaCanvas.height);
  const dx = (end.x - start.x) * w, dy = (end.y - start.y) * h;
  if (tool === 'line' || tool === 'arrow') {
    const angle = Math.round(Math.atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
    const len = Math.hypot(dx, dy);
    return {
      x: Math.min(1, Math.max(0, start.x + (Math.cos(angle) * len) / w)),
      y: Math.min(1, Math.max(0, start.y + (Math.sin(angle) * len) / h)),
    };
  }
  const side = Math.max(Math.abs(dx), Math.abs(dy));
  return {
    x: Math.min(1, Math.max(0, start.x + (Math.sign(dx || 1) * side) / w)),
    y: Math.min(1, Math.max(0, start.y + (Math.sign(dy || 1) * side) / h)),
  };
}

function drawMediaAnnotationsOverlay() {
  const w = mediaCanvas.width, h = mediaCanvas.height;
  if (!w || !h) return;
  for (const item of mediaAnnotations) drawItem(mediaCtx, item, w, h);
  if (mediaActiveStroke) drawItem(mediaCtx, mediaActiveStroke, w, h);
}

function renderStaticMedia(forceSend = false) {
  const isStatic = mediaMode === 'image' || (mediaMode === 'camera' && cameraFrozen);
  if (!isStatic || !mediaSourceCanvas.width) return;
  if (mediaCanvas.width !== mediaSourceCanvas.width || mediaCanvas.height !== mediaSourceCanvas.height) {
    mediaCanvas.width = mediaSourceCanvas.width;
    mediaCanvas.height = mediaSourceCanvas.height;
  }
  mediaCtx.drawImage(mediaSourceCanvas, 0, 0);
  drawMediaAnnotationsOverlay();
  if (forceSend) {
    if (!mediaSending) {
      mediaImageDirty = false;
      sendMediaCanvasFrame(mediaToken, 0.84);
    } else {
      mediaImageDirty = true;
    }
  } else if (!mediaSending && performance.now() - mediaLastSend >= 60) {
    mediaImageDirty = false;
    sendMediaCanvasFrame(mediaToken, 0.8);
  }
}

function beginMediaStroke(nx, ny) {
  const id = `m${Date.now().toString(36)}_${++strokeSeq}`;
  const pts = isFreehand(drawTool) ? [[nx, ny]] : [[nx, ny], [nx, ny]];
  mediaActiveStroke = { id, tool: drawTool, color: drawColor, size: drawSize, points: pts };
  updateDrawActionButtons();
  renderStaticMedia(false);
}

function updateMediaStroke(nx, ny, shiftKey = false) {
  if (!mediaActiveStroke) return;
  if (isFreehand(mediaActiveStroke.tool)) {
    const last = mediaActiveStroke.points[mediaActiveStroke.points.length - 1];
    const distPx = Math.hypot((nx - last[0]) * mediaCanvas.width, (ny - last[1]) * mediaCanvas.height);
    if (distPx < 1.5) return;
    mediaActiveStroke.points.push([nx, ny]);
  } else {
    let target = { x: nx, y: ny };
    if (shiftKey) {
      target = constrainMediaPoint(
        { x: mediaActiveStroke.points[0][0], y: mediaActiveStroke.points[0][1] },
        target,
        mediaActiveStroke.tool
      );
    }
    mediaActiveStroke.points[1] = [target.x, target.y];
  }
  renderStaticMedia(false);
}

function finishMediaStroke() {
  if (!mediaActiveStroke) return;
  mediaAnnotations.push(mediaActiveStroke);
  mediaActiveStroke = null;
  mediaRedoStack = [];
  updateDrawActionButtons();
  renderStaticMedia(true);
}

function undoMediaStroke() {
  if (mediaActiveStroke) mediaActiveStroke = null;
  else if (mediaAnnotations.length > 0) mediaRedoStack.push(mediaAnnotations.pop());
  updateDrawActionButtons();
  renderStaticMedia(true);
}

function redoMediaStroke() {
  if (mediaRedoStack.length > 0) mediaAnnotations.push(mediaRedoStack.pop());
  updateDrawActionButtons();
  renderStaticMedia(true);
}

function clearMediaStrokes() {
  resetMediaAnnotations();
  renderStaticMedia(true);
  notice('已清除投影畫記');
}

function stopMediaProjection(notifyServer = true) {
  const wasActive = mediaMode !== null;
  mediaToken++;
  stopCameraStreamOnly();
  cameraFrozen = false;
  mediaMode = null;
  resetMediaAnnotations();
  mediaCanvas.width = 1;
  mediaCanvas.height = 1;
  mediaSourceCanvas.width = 1;
  mediaSourceCanvas.height = 1;
  updateMediaUI();
  updateDrawActionButtons();
  if (notifyServer && wasActive) send({ t: 'media_close' });
}

function drawToMediaCanvas(source, srcW, srcH, maxEdge, mirror) {
  const ratio = Math.min(1, maxEdge / Math.max(srcW, srcH));
  const w = Math.max(1, Math.round(srcW * ratio));
  const h = Math.max(1, Math.round(srcH * ratio));
  if (mediaCanvas.width !== w || mediaCanvas.height !== h) {
    mediaCanvas.width = w;
    mediaCanvas.height = h;
  }
  mediaCtx.save();
  if (mirror) {
    mediaCtx.translate(w, 0);
    mediaCtx.scale(-1, 1);
  }
  mediaCtx.drawImage(source, 0, 0, w, h);
  mediaCtx.restore();
}

function sendMediaCanvasFrame(token, quality) {
  if (token !== mediaToken || socket?.readyState !== 1 || mediaSending) return;
  mediaSending = true;
  mediaLastSend = performance.now();
  clearTimeout(mediaAckTimer);
  mediaAckTimer = setTimeout(() => { mediaSending = false; }, socket.relay ? 3000 : 900);
  mediaCanvas.toBlob(async blob => {
    if (!blob || token !== mediaToken || socket?.readyState !== 1) {
      mediaSending = false;
      clearTimeout(mediaAckTimer);
      return;
    }
    try {
      const buf = await blob.arrayBuffer();
      if (token === mediaToken && socket?.readyState === 1) { lastUsed = Date.now(); socket.send(buf); }
      else { mediaSending = false; clearTimeout(mediaAckTimer); }
    } catch {
      mediaSending = false;
      clearTimeout(mediaAckTimer);
    }
  }, 'image/jpeg', quality);
}

function pumpCameraFrame(token) {
  if (token !== mediaToken || mediaMode !== 'camera') return;
  if (!cameraFrozen && cameraVideo.readyState >= 2 && cameraVideo.videoWidth > 0) {
    drawToMediaCanvas(cameraVideo, cameraVideo.videoWidth, cameraVideo.videoHeight, 1280, cameraMirror);
    drawMediaAnnotationsOverlay();
    if (!mediaSending && performance.now() - mediaLastSend >= (socket?.relay ? 125 : 55)) {
      sendMediaCanvasFrame(token, 0.72);
    }
  }
  mediaRaf = requestAnimationFrame(() => pumpCameraFrame(token));
}

async function startCameraProjection() {
  if (!navigator.mediaDevices?.getUserMedia) {
    notice('這個瀏覽器無法使用鏡頭,請改用 https 開頭的網址', false, 4500);
    return;
  }
  const token = ++mediaToken;
  stopCameraStreamOnly();
  setDrawMode(false);
  setDrawRailOpen(false);
  setToolRailOpen(false);
  notice('正在啟動鏡頭…', true);

  let stream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({
      video: { facingMode: { ideal: cameraFacing }, width: { ideal: 1280 }, height: { ideal: 720 } },
      audio: false,
    });
  } catch {
    try {
      stream = await navigator.mediaDevices.getUserMedia({ video: true, audio: false });
    } catch {
      notice('無法存取鏡頭，請確認瀏覽器已允許相機權限', false, 3500);
      return;
    }
  }

  if (token !== mediaToken) {
    for (const track of stream.getTracks()) track.stop();
    return;
  }

  cameraStream = stream;
  cameraVideo.srcObject = stream;
  try { await cameraVideo.play(); } catch { }
  cameraFrozen = false;
  resetMediaAnnotations();
  mediaMode = 'camera';
  mediaLastSend = 0;
  updateMediaUI();
  updateDrawActionButtons();
  notice('已啟動鏡頭即時投影，PC 畫面同步顯示中');
  pumpCameraFrame(token);
}

async function projectImageFile(file) {
  if (!file) return;
  const token = ++mediaToken;
  stopCameraStreamOnly();
  cameraFrozen = false;
  setDrawMode(false);
  setDrawRailOpen(false);
  setToolRailOpen(false);
  notice('正在載入圖片…', true);

  try {
    let source, w, h, cleanup = () => {};
    if (typeof createImageBitmap === 'function') {
      const bitmap = await createImageBitmap(file);
      source = bitmap;
      w = bitmap.width;
      h = bitmap.height;
      cleanup = () => bitmap.close();
    } else {
      const url = URL.createObjectURL(file);
      const img = await new Promise((resolve, reject) => {
        const el = new Image();
        el.onload = () => resolve(el);
        el.onerror = reject;
        el.src = url;
      });
      source = img;
      w = img.naturalWidth;
      h = img.naturalHeight;
      cleanup = () => URL.revokeObjectURL(url);
    }

    if (token !== mediaToken) { cleanup(); return; }
    const ratio = Math.min(1, 1920 / Math.max(w, h));
    const sw = Math.max(1, Math.round(w * ratio));
    const sh = Math.max(1, Math.round(h * ratio));
    mediaSourceCanvas.width = sw;
    mediaSourceCanvas.height = sh;
    mediaSourceCtx.drawImage(source, 0, 0, sw, sh);
    cleanup();

    resetMediaAnnotations();
    mediaMode = 'image';
    updateMediaUI();
    updateDrawActionButtons();
    renderStaticMedia(true);
    notice('圖片已即時投放至 PC 畫面');
  } catch {
    notice('無法讀取這張圖片，請換一張再試', false, 3000);
  }
}

// 投影舞台上的畫筆滑鼠／觸控事件
$('mediaStage').addEventListener('mousedown', event => {
  if (!mediaMode || !drawMode || event.button !== 0 || $('mediaBar').contains(event.target)) return;
  event.preventDefault();
  document.activeElement?.blur();
  closeDrawFlyouts();
  mediaDrawMouse = true;
  const pt = toMediaNormalized(event.clientX, event.clientY);
  beginMediaStroke(pt.x, pt.y);
});
window.addEventListener('mousemove', event => {
  if (!mediaDrawMouse) return;
  const pt = toMediaNormalized(event.clientX, event.clientY);
  updateMediaStroke(pt.x, pt.y, event.shiftKey);
});
window.addEventListener('mouseup', event => {
  if (!mediaDrawMouse) return;
  event.preventDefault();
  mediaDrawMouse = false;
  finishMediaStroke();
});
$('mediaStage').addEventListener('touchstart', event => {
  if (!mediaMode || !drawMode || $('mediaBar').contains(event.target)) return;
  event.preventDefault();
  document.activeElement?.blur();
  closeDrawFlyouts();
  if (event.targetTouches.length === 1) {
    const t = event.targetTouches[0];
    mediaDrawTouch = { startX: t.clientX, startY: t.clientY, started: false };
  }
}, { passive: false });
$('mediaStage').addEventListener('touchmove', event => {
  if (!mediaMode || !drawMode || !mediaDrawTouch || event.targetTouches.length !== 1) return;
  event.preventDefault();
  const t = event.targetTouches[0];
  if (!mediaDrawTouch.started) {
    if (Math.hypot(t.clientX - mediaDrawTouch.startX, t.clientY - mediaDrawTouch.startY) < 2) return;
    mediaDrawTouch.started = true;
    const start = toMediaNormalized(mediaDrawTouch.startX, mediaDrawTouch.startY);
    beginMediaStroke(start.x, start.y);
  }
  const pt = toMediaNormalized(t.clientX, t.clientY);
  updateMediaStroke(pt.x, pt.y);
}, { passive: false });
$('mediaStage').addEventListener('touchend', event => {
  if (!mediaMode || !drawMode || !mediaDrawTouch) return;
  event.preventDefault();
  if (!mediaDrawTouch.started && isFreehand(drawTool)) {
    const pt = toMediaNormalized(mediaDrawTouch.startX, mediaDrawTouch.startY);
    beginMediaStroke(pt.x, pt.y);
    finishMediaStroke();
  } else if (mediaDrawTouch.started) {
    finishMediaStroke();
  }
  if (event.targetTouches.length === 0) mediaDrawTouch = null;
}, { passive: false });
$('mediaStage').addEventListener('touchcancel', () => {
  if (mediaDrawTouch) { finishMediaStroke(); mediaDrawTouch = null; }
});

$('mediaFile').addEventListener('change', event => {
  const file = event.target.files?.[0];
  event.target.value = '';
  if (file) projectImageFile(file);
});
$('mediaFreeze').onclick = () => {
  if (mediaMode !== 'camera') return;
  if (!cameraFrozen) {
    if (cameraVideo.readyState < 2 || !cameraVideo.videoWidth) return;
    const ratio = Math.min(1, 1280 / Math.max(cameraVideo.videoWidth, cameraVideo.videoHeight));
    const sw = Math.max(1, Math.round(cameraVideo.videoWidth * ratio));
    const sh = Math.max(1, Math.round(cameraVideo.videoHeight * ratio));
    mediaSourceCanvas.width = sw;
    mediaSourceCanvas.height = sh;
    mediaSourceCtx.save();
    if (cameraMirror) {
      mediaSourceCtx.translate(sw, 0);
      mediaSourceCtx.scale(-1, 1);
    }
    mediaSourceCtx.drawImage(cameraVideo, 0, 0, sw, sh);
    mediaSourceCtx.restore();
    cameraFrozen = true;
    updateMediaUI();
    renderStaticMedia(true);
    notice('已凍結鏡頭畫面，可直接畫記講解');
  } else {
    cameraFrozen = false;
    mediaLastSend = 0;
    updateMediaUI();
    notice('已恢復即時鏡頭畫面');
  }
  $('mediaFreeze').blur();
};
$('mediaFlip').onclick = () => {
  cameraMirror = !cameraMirror;
  localStorage.setItem('cameraMirror', String(cameraMirror));
  if (mediaMode === 'camera' && cameraFrozen && mediaSourceCanvas.width > 1) {
    // 凍結狀態下按水平翻轉也即時翻轉已凍結的定格畫面
    const tmp = document.createElement('canvas');
    tmp.width = mediaSourceCanvas.width;
    tmp.height = mediaSourceCanvas.height;
    tmp.getContext('2d').drawImage(mediaSourceCanvas, 0, 0);
    mediaSourceCtx.save();
    mediaSourceCtx.translate(tmp.width, 0);
    mediaSourceCtx.scale(-1, 1);
    mediaSourceCtx.drawImage(tmp, 0, 0);
    mediaSourceCtx.restore();
    renderStaticMedia(true);
  }
  updateMediaUI();
  mediaLastSend = 0;
  $('mediaFlip').blur();
};
$('mediaSwitchCam').onclick = () => {
  cameraFacing = cameraFacing === 'environment' ? 'user' : 'environment';
  localStorage.setItem('cameraFacing', cameraFacing);
  $('mediaSwitchCam').blur();
  startCameraProjection();
};
$('mediaPickPhoto').onclick = () => {
  $('mediaPickPhoto').blur();
  $('mediaFile').click();
};
$('mediaStartCam').onclick = () => {
  $('mediaStartCam').blur();
  startCameraProjection();
};
$('mediaClose').onclick = () => {
  $('mediaClose').blur();
  stopMediaProjection(true);
  notice('已結束畫面投影');
};
updateMediaUI();

// 畫記右側縱列事件
$('drawTools').onclick = event => {
  const btn = event.target.closest('button[data-tool]');
  if (!btn) return;
  closeDrawFlyouts();
  setDrawMode(true);
  selectDrawTool(btn.dataset.tool);
  btn.blur();
};
$('colorTrigger').onclick = () => toggleDrawFlyout('colorFlyout', 'colorTrigger');
$('sizeTrigger').onclick = () => toggleDrawFlyout('sizeFlyout', 'sizeTrigger');
$('drawRailScroll').addEventListener('scroll', closeDrawFlyouts, { passive: true });
document.addEventListener('pointerdown', event => {
  if (!$('drawDock').contains(event.target)) closeDrawFlyouts();
});

$('drawColors').onclick = event => {
  const btn = event.target.closest('button[data-color]');
  if (!btn) return;
  selectDrawColor(btn.dataset.color);
  closeDrawFlyouts();
  btn.blur();
};
$('customColor').addEventListener('input', event => selectDrawColor(event.target.value));
$('drawSizes').onclick = event => {
  const btn = event.target.closest('button[data-size]');
  if (!btn) return;
  selectDrawSize(btn.dataset.size);
  closeDrawFlyouts();
  btn.blur();
};
$('drawSizeRange').addEventListener('input', event => selectDrawSize(event.target.value));

$('drawUndo').onclick = () => {
  closeDrawFlyouts();
  if (mediaMode) undoMediaStroke(); else send({ t: 'draw_undo', seq: ++drawOpSeq });
};
$('drawRedo').onclick = () => {
  closeDrawFlyouts();
  if (mediaMode) redoMediaStroke(); else send({ t: 'draw_redo', seq: ++drawOpSeq });
};
$('drawClear').onclick = () => {
  closeDrawFlyouts();
  if (mediaMode) { clearMediaStrokes(); return; }
  clearLocalAnnotations();
  send({ t: 'draw_clear', seq: ++drawOpSeq });
  notice('已清除所有畫記');
};
$('drawExit').onclick = () => {
  setDrawMode(false);
  setDrawRailOpen(false);
  notice(mediaMode ? '已收起畫記模式' : '已切回遠端操控模式');
};

// 初始化畫筆預設選擇
selectDrawTool(drawTool);
selectDrawColor(drawColor);
selectDrawSize(drawSize);
updateDrawActionButtons();

$('keysPanel').onclick = event => {
  const keys = event.target.dataset.keys?.split('+');
  if (!keys) return;
  for (const c of keys) send({ t: 'key', c, d: true });
  for (const c of keys.reverse()) send({ t: 'key', c, d: false });
  event.target.blur();
};

$('linkPanel').addEventListener('submit', event => {
  event.preventDefault();
  if ($('link').value.trim()) send({ t: 'open', s: $('link').value });
});

$('sendText').onclick = () => {
  if (!$('text').value) return;
  send({ t: 'text', s: $('text').value });
  $('text').value = '';
};
$('setClipboard').onclick = () => { if ($('text').value) send({ t: 'clipset', s: $('text').value }); };
$('getClipboard').onclick = () => send({ t: 'clipget' });
$('copyText').onclick = async () => {
  try { await navigator.clipboard.writeText($('text').value); }
  catch { $('text').select(); document.execCommand('copy'); }
  notice('已複製到本機');
};

function showTouchMode() {
  const label = direct ? '直接點' : '觸控板';
  $('touchMode').setAttribute('data-tip', '模式：' + label);
  $('touchMode').setAttribute('aria-label', '切換觸控模式（目前：' + label + '）');
  $('touchMode').classList.toggle('pad', !direct);
  $('padButtons').hidden = direct || !navigator.maxTouchPoints;
}
$('touchMode').hidden = !navigator.maxTouchPoints;
$('touchMode').onclick = () => {
  direct = !direct;
  localStorage.setItem('touchMode', direct ? 'direct' : 'pad');
  showTouchMode();
  layout();
  $('touchMode').blur();
  notice(direct ? '直接點:點哪裡,滑鼠就在哪裡' : '觸控板:滑動手指來移動滑鼠');
};
showTouchMode();

const QUALITIES = { auto: '自動', smooth: '流暢', sharp: '清晰' };
let quality = localStorage.getItem('quality');
if (!Object.hasOwn(QUALITIES, quality)) quality = 'auto';
function showQuality() {
  $('showQuality').setAttribute('data-tip', '畫質：' + QUALITIES[quality]);
  $('showQuality').setAttribute('aria-label', '畫質（目前：' + QUALITIES[quality] + '）');
  for (const item of $('qualityPanel').children) item.setAttribute('aria-pressed', String(item.dataset.quality === quality));
}
$('qualityPanel').onclick = event => {
  const item = event.target.closest('button');
  if (!item) return;
  quality = item.dataset.quality;
  localStorage.setItem('quality', quality);
  showQuality();
  togglePanel('');
  send({ t: 'quality', s: quality });
  notice('畫質已改成「' + QUALITIES[quality] + '」');
};
showQuality();

// iPhone 的 Safari 不支援網頁全螢幕
$('fullscreen').hidden = !document.fullscreenEnabled;
$('fullscreen').onclick = event => {
  event.target.blur();
  if (document.fullscreenElement) document.exitFullscreen(); else document.documentElement.requestFullscreen();
};

$('disconnect').onclick = () => {
  leaving = true;
  stopMediaProjection(true);
  send({ t: 'logout' });
  ticket.set(null);
  socket.close();
  showLogin('已斷線。');
};

start();
