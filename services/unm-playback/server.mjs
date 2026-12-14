import http from 'node:http';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { Worker, isMainThread, parentPort, workerData } from 'node:worker_threads';

// Never load dotenv or inherit SDK credential/logging configuration.
for (const key of Object.keys(process.env)) {
  if (/COOKIE|TOKEN|SECRET|PASSWORD/i.test(key)) delete process.env[key];
}
process.env.LOG_LEVEL = 'silent';
delete process.env.LOG_FILE;
delete process.env.ENABLE_FLAC;

function loadSearch() {
  const require = createRequire(import.meta.url);
  let entry;
  try {
    entry = require.resolve('@unblockneteasemusic/server');
  } catch {
    // Development checkout can reuse the already installed upstream dependency.
    const upstream = createRequire(new URL('../netease-enhanced/upstream/package.json', import.meta.url));
    const utils = createRequire(upstream.resolve('@neteasecloudmusicapienhanced/unblockmusic-utils'));
    entry = utils.resolve('@unblockneteasemusic/server');
  }
  const providerDir = dirname(entry);
  require(join(providerDir, 'insure.js')).disable = true;
  return require(join(providerDir, 'kugou.js')).search;
}

let search;
async function getJson(url) {
  const response = await fetch(url, {
    signal: AbortSignal.timeout(8000),
    headers: { 'user-agent': 'Mozilla/5.0 ShineMusic/0.1', accept: 'application/json', channel: '0146921', referer: 'https://music.migu.cn/' },
  });
  if (!response.ok) throw new Error('upstream_unavailable');
  return response.json();
}

function validTrack(input) {
  return !(!input || !/^\d{1,20}$/.test(String(input.id)) ||
      typeof input.title !== 'string' || !input.title.trim() || input.title.length > 300 ||
      !Array.isArray(input.artists) || !input.artists.length || input.artists.length > 20 ||
      input.artists.some(x => typeof x !== 'string' || !x.trim() || x.length > 200) ||
      !Number.isFinite(input.durationMs) || input.durationMs <= 0 || input.durationMs > 86400000);
}

const normalize = text => String(text ?? '').normalize('NFKC').toLowerCase().replace(/\s/g, '');

export async function resolveMigu(input, dependencies = {}) {
  const json = dependencies.getJson ?? getJson;
  try {
    const query = new URLSearchParams({ text: `${input.artists.join(' ')} ${input.title}`, pageNo: '1', pageSize: '5', searchSwitch: JSON.stringify({ song: 1 }) });
    const found = await json(`https://c.musicapp.migu.cn/v1.0/content/search_all.do?${query}`);
    const list = (found.songResultData?.result ?? []).slice(0, 20)
      .filter(song => normalize(song.name) === normalize(input.title) &&
        song.singers?.some(artist => input.artists.some(name => normalize(artist.name) === normalize(name))))
      .sort((a, b) => Number(b.albums?.some(x => normalize(x.name) === normalize(input.albumTitle))) -
        Number(a.albums?.some(x => normalize(x.name) === normalize(input.albumTitle))))
      .slice(0, 5);
    const resolved = await Promise.all(list.map(async picked => {
      if (!/^\d+$/.test(picked.contentId) || !/^[a-z\d]+$/i.test(picked.copyrightId)) return null;
      try {
      const parameters = new URLSearchParams({ scene: '', netType: '01', resourceType: '2', toneFlag: 'PQ', channel: '0146921', contentId: picked.contentId, copyrightId: picked.copyrightId });
      const response = await json(`https://app.c.nf.migu.cn/MIGUM3.0/strategy/pc/listen/v1.0?${parameters}`);
      const data = response.data;
      const song = data?.song;
      if (response.code !== '000000' || !song || song.contentId !== picked.contentId ||
          song.copyrightId !== picked.copyrightId || !/^https?:\/\//i.test(data.url ?? '') ||
          !song.songName || !song.singerList?.length || !(Number(song.duration) > 0)) return null;
      // PQ is the only requested format; no userId, login state or CDN rewriting.
      return { source: 'migu', id: song.contentId,
        title: song.songName, artists: song.singerList.map(x => x.name).filter(Boolean),
        durationMs: Number(song.duration) * 1000, albumTitle: song.album ?? '', url: data.url };
      } catch { return null; }
    }));
    // Preserve search preference order, including each candidate's own identity.
    // A mismatched first result must not hide a later correct recording.
    const candidates = resolved.filter(Boolean).slice(0, 3);
    return candidates.length ? { code: 200, candidates }
      : { code: 200, candidates: [], reason: 'audio_unavailable' };
  } catch {
    return { code: 200, candidates: [], reason: 'source_unavailable' };
  }
}

export async function resolveCandidate(input, dependencies = {}) {
  if (!validTrack(input)) {
    return { code: 400, candidates: [], reason: 'invalid_track' };
  }
  // Provider results are independent: a playable but mismatched Migu recording
  // must not hide Kugou, and one failed SDK load must not discard Migu.
  const migu = dependencies.migu ?? (dependencies.search
    ? async () => ({ code: 200, candidates: [] }) : resolveMigu);
  const collected = [[], []];
  const outcomes = await Promise.allSettled([
    () => migu(input, dependencies),
    () => resolveKugou(input, dependencies),
  ].map(async (call, index) => {
    const result = await call();
    collected[index] = result.candidates.slice(0, index === 0 ? 3 : 1);
    dependencies.onProgress?.(collected.flat());
    return result;
  }));
  const candidates = collected.flat();
  if (candidates.length) return { code: 200, candidates };
  return { code: 200, candidates: [], reason: outcomes.some(x => x.status === 'fulfilled' && x.value.reason === 'audio_unavailable')
    ? 'audio_unavailable' : 'source_unavailable' };
}

export async function resolveKugou(input, dependencies = {}) {
  const json = dependencies.getJson ?? getJson;
  const info = {
    id: String(input.id), name: input.title, duration: input.durationMs,
    artists: input.artists.map(name => ({ name })),
    album: { name: input.albumTitle ?? '' },
    keyword: `${input.title} - ${input.artists.join(' / ')}`,
  };
  try {
    const find = dependencies.search ?? (search ??= loadSearch());
    // SDK selection supplies one candidate only. Identity is checked against
    // official metadata for that exact hash; callers must still match the track.
    const picked = await find(info);
    if (!picked || !/^[a-f\d]{32}$/i.test(picked.id)) return { code: 200, candidates: [] };
    const metadata = await json(`https://m.kugou.com/app/i/getSongInfo.php?cmd=playInfo&hash=${picked.id}&from=mkugou`);
    const hash = metadata.hash ?? metadata.req_hash;
    if (typeof hash !== 'string' || hash.toLowerCase() !== picked.id.toLowerCase()) {
      return { code: 200, candidates: [], reason: 'identity_unavailable' };
    }
    const title = metadata.songName;
    const artists = Array.isArray(metadata.authors)
      ? metadata.authors.map(x => x.author_name ?? x.name).filter(x => typeof x === 'string' && x.trim())
      : [];
    if (!artists.length && typeof metadata.singerName === 'string') {
      artists.push(...metadata.singerName.split(/[、&]/).map(x => x.trim()).filter(Boolean));
    }
    const durationMs = Number(metadata.timeLength) > 0
      ? Number(metadata.timeLength) * 1000 : Number(picked.duration);
    if (!title || !artists.length || !Number.isFinite(durationMs) || durationMs <= 0) {
      return { code: 200, candidates: [], reason: 'identity_unavailable' };
    }
    // A paid/unavailable official response is not bypassed with alternate hashes.
    const url = typeof metadata.url === 'string' ? metadata.url : '';
    if (!/^https?:\/\//i.test(url)) return { code: 200, candidates: [], reason: 'audio_unavailable' };
    return { code: 200, candidates: [{
      source: 'kugou', id: picked.id, title, artists, durationMs,
      albumTitle: picked.album?.name ?? '', url,
    }] };
  } catch {
    return { code: 200, candidates: [], reason: 'source_unavailable' };
  }
}

export function resolveInWorker(input, { signal, budgetMs = 20000 } = {}) {
  if (!validTrack(input)) return Promise.resolve({ code: 400, candidates: [], reason: 'invalid_track' });
  if (signal?.aborted) return Promise.resolve({ code: 200, candidates: [], reason: 'cancelled' });
  return new Promise(resolve => {
    // SDK requests cannot consume AbortSignal. Terminating their isolated worker
    // stops its sockets as well as timers; Promise.race alone would leave them live.
    const worker = new Worker(new URL(import.meta.url), { workerData: input, execArgv: [] });
    let settled = false;
    let partial = [];
    const finish = result => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      signal?.removeEventListener('abort', cancel);
      void worker.terminate();
      resolve(result);
    };
    const cancel = () => finish({ code: 200, candidates: [], reason: 'cancelled' });
    const timer = setTimeout(() => finish(partial.length
      ? { code: 200, candidates: partial } : { code: 200, candidates: [], reason: 'timeout' }), budgetMs);
    worker.on('message', message => {
      if (message.progress) partial = message.candidates;
      else finish(message);
    });
    worker.once('error', () => finish({ code: 200, candidates: [], reason: 'source_unavailable' }));
    worker.once('exit', () => finish({ code: 200, candidates: [], reason: 'source_unavailable' }));
    signal?.addEventListener('abort', cancel, { once: true });
    if (signal?.aborted) cancel();
  });
}

export function createServer(resolve = resolveInWorker) {
  let active = false;
  return http.createServer(async (req, res) => {
    res.setHeader('content-type', 'application/json; charset=utf-8');
    res.setHeader('cache-control', 'no-store');
    const send = (status, data) => {
      if (res.destroyed) return;
      res.writeHead(status); res.end(JSON.stringify(data));
    };
    if (req.method === 'GET' && req.url === '/health') {
      return send(200, { status: 'ok', sources: ['migu', 'kugou'], anonymous: true });
    }
    if (req.method !== 'POST' || req.url !== '/resolve') return send(404, { code: 404 });
    if (active) return send(429, { code: 429, candidates: [], reason: 'busy' });
    active = true;
    const cancellation = new AbortController();
    const cancel = () => cancellation.abort();
    res.once('close', cancel);
    req.setTimeout(5000, () => req.destroy());
    try {
      let body = '';
      for await (const chunk of req) {
        body += chunk.toString();
        if (Buffer.byteLength(body) > 16384) return send(413, { code: 413, candidates: [] });
      }
      let input;
      try { input = JSON.parse(body); } catch { return send(400, { code: 400, candidates: [] }); }
      const result = await resolve(input, { signal: cancellation.signal });
      send(result.code === 400 ? 400 : 200, result);
    } catch {
      if (!res.headersSent) send(503, { code: 503, candidates: [], reason: 'source_unavailable' });
    } finally {
      res.removeListener('close', cancel);
      active = false;
    }
  });
}

if (!isMainThread) {
  resolveCandidate(workerData, { onProgress: candidates => parentPort.postMessage({ progress: true, candidates }) })
    .then(result => parentPort.postMessage(result))
    .catch(() => parentPort.postMessage({ code: 200, candidates: [], reason: 'source_unavailable' }));
} else if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const port = Number(process.env.UNM_PLAYBACK_PORT ?? 3010);
  createServer().listen(port, '127.0.0.1', () => {
    console.log(`UNM playback resolver listening on 127.0.0.1:${port} (migu PQ, kugou, anonymous)`);
  });
}
