// 把配對網站部署到自己的 Cloudflare 免費帳號。請執行「部署_Windows.bat」或「部署_Mac.command」。
import { spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const source = dirname(fileURLToPath(import.meta.url));
const resultFile = join(source, '部署結果.txt');
// 在本機的資料夾工作:網路磁碟機或雲端同步資料夾常無法執行部署工具
const work = join(homedir(), '.remote-draw-deploy');

const step = text => console.log(`\n\x1b[1;36m▶ ${text}\x1b[0m`);
function stop(text) {
  console.error(`\n\x1b[1;31m✗ ${text}\x1b[0m`);
  process.exit(1);
}
function run(command, options = {}) {
  return spawnSync(command, {
    cwd: work, shell: true, stdio: 'inherit',
    env: { ...process.env, WRANGLER_SEND_METRICS: 'false', WRANGLER_HIDE_BANNER: 'true', ...options.env },
    ...(options.quiet ? { stdio: 'pipe', encoding: 'utf8' } : {}),
  });
}

const [major, minor] = process.versions.node.split('.').map(Number);
if (major < 22 || (major === 22 && minor < 19)) stop(`Node.js 版本太舊(${process.versions.node}),請到 https://nodejs.org 安裝最新的 LTS 版。`);

step('1/4 準備部署工具(第一次約需 1 到 3 分鐘)');
mkdirSync(work, { recursive: true });
for (const name of ['src', 'public']) rmSync(join(work, name), { recursive: true, force: true }); // 移除舊版檔案
for (const name of ['src', 'public', 'package.json', 'package-lock.json', 'wrangler.jsonc']) cpSync(join(source, name), join(work, name), { recursive: true });
if (run('npm ci --no-fund --no-audit').status !== 0) stop('部署工具安裝失敗,請檢查網路後再試一次。學校網路可能擋住 npm,可改用手機熱點。');

step('2/4 登入 Cloudflare');
const who = run('npx wrangler whoami --json', { quiet: true });
let loggedIn = false;
try { loggedIn = JSON.parse(who.stdout.slice(who.stdout.indexOf('{'))).loggedIn === true; } catch { }
if (loggedIn) console.log('已經登入。');
else {
  console.log('瀏覽器會開啟 Cloudflare,請登入後按「Allow」或「允許」,再回到這個視窗。');
  if (run('npx wrangler login').status !== 0) stop('沒有完成登入,請再執行一次。');
}

step('3/4 部署網站');
console.log('第一次使用時,工具會用英文詢問是否註冊 workers.dev 子網域:請按 y,再輸入想要的英文名稱。');
const old = existsSync(resultFile) ? readFileSync(resultFile, 'utf8') : '';
const key = /網站金鑰:(\S+)/.exec(old)?.[1] ?? randomBytes(12).toString('hex');
const secrets = join(work, 'secrets.json'), output = join(work, 'output.ndjson');
rmSync(output, { force: true });
writeFileSync(secrets, JSON.stringify({ HOST_KEY: key }), { mode: 0o600 });
const deployed = run('npx wrangler deploy --secrets-file secrets.json', { env: { WRANGLER_OUTPUT_FILE_PATH: output } });
rmSync(secrets, { force: true });
if (deployed.status !== 0) stop('部署失敗,請看上面的英文訊息,並對照「部署教學.md」的常見問題。');
const url = (existsSync(output) ? readFileSync(output, 'utf8') : '').split('\n').filter(Boolean).map(line => JSON.parse(line))
  .flatMap(entry => entry.type === 'deploy' ? entry.targets ?? [] : []).find(target => target.includes('.workers.dev'));
if (!url) stop('已部署,但找不到 workers.dev 網址。請到 Cloudflare 後台的 Workers 頁面查看 remote-draw 的網址。金鑰:' + key);
const site = (url.startsWith('http') ? url : 'https://' + url).replace(/\/$/, '');

// 先存檔,之後即使檢查失敗也不會遺失金鑰
const result = `剛好遙畫遠端版\r\n\r\n網站網址:${site}\r\n網站金鑰:${key}\r\n\r\n請填到電腦程式的「網站網址」和「網站金鑰」。金鑰請勿公開。\r\n`;
writeFileSync(resultFile, '\ufeff' + result);

step('4/4 檢查網站(新網址可能要等 1 到 2 分鐘才會生效)');
let healthy = false;
for (let i = 0; i < 30 && !healthy; i++) {
  try {
    const health = await (await fetch(site + '/api/health', { signal: AbortSignal.timeout(8000), headers: { 'User-Agent': 'Mozilla/5.0 (compatible; RemoteDraw/1.0)' } })).json();
    healthy = health.app === 'remote-draw' && health.locked === true;
  } catch { }
  if (!healthy) { process.stdout.write('.'); await new Promise(resolve => setTimeout(resolve, 5000)); }
}

console.log(`\n\x1b[1;32m${healthy ? '✓ 部署完成,網站運作正常。' : '網站已部署,但還沒有回應。請過幾分鐘再用瀏覽器開啟下面的網址。'}\x1b[0m\n`);
console.log(`  網站網址:${site}\n  網站金鑰:${key}\n\n已存到「部署結果.txt」。請把這兩項填到「剛好遙畫遠端版」。`);
