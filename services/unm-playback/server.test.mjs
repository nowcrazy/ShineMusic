import test from 'node:test';
import assert from 'node:assert/strict';
import { resolveCandidate, resolveMigu, resolveInWorker, createServer } from './server.mjs';

const hash = 'a'.repeat(32);
const input = { id: '66842', title: '十年', artists: ['陈奕迅'], durationMs: 205000, albumTitle: '黑白灰' };
const search = async () => ({ id: hash, name: '十年', duration: 205000, album: { name: '黑白灰' } });
const metadata = { hash, songName: '十年', singerName: '陈奕迅', timeLength: 205, url: 'https://audio.example/song.mp3' };

test('returns identity from exact hash metadata, not requested identity', async () => {
  const result = await resolveCandidate(input, { search, getJson: async () => ({ ...metadata, songName: '十年 (Live)', singerName: '另一歌手' }) });
  assert.equal(result.candidates[0].title, '十年 (Live)');
  assert.deepEqual(result.candidates[0].artists, ['另一歌手']);
  assert.equal(result.candidates[0].source, 'kugou');
});

test('rejects changed hash and missing artist instead of copying requested identity', async () => {
  for (const value of [{ ...metadata, hash: 'b'.repeat(32) }, { ...metadata, singerName: '' }]) {
    const result = await resolveCandidate(input, { search, getJson: async () => value });
    assert.deepEqual(result.candidates, []);
    assert.equal(result.reason, 'source_unavailable');
  }
});

test('unavailable audio and transport failure produce empty candidates without leaking errors', async () => {
  assert.equal((await resolveCandidate(input, { search, getJson: async () => ({ ...metadata, url: '', error: '需要付费' }) })).reason, 'audio_unavailable');
  const failed = await resolveCandidate(input, { search: async () => { throw new Error('secret-url'); } });
  assert.equal(failed.reason, 'source_unavailable');
  assert.ok(!JSON.stringify(failed).includes('secret-url'));
});

test('rejects invalid track before calling upstream', async () => {
  const result = await resolveCandidate({ ...input, artists: [] }, { search: () => { throw new Error('must not call'); } });
  assert.equal(result.code, 400);
});

test('HTTP contract exposes health, handles malformed JSON and resolve response', async (t) => {
  const server = createServer(async () => ({ code: 200, candidates: [] }));
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  const root = `http://127.0.0.1:${server.address().port}`;
  const health = await fetch(`${root}/health`);
  assert.equal(health.status, 200);
  assert.deepEqual((await health.json()).sources, ['migu', 'kugou']);
  const bad = await fetch(`${root}/resolve`, { method: 'POST', body: '{' });
  assert.equal(bad.status, 400);
  const response = await fetch(`${root}/resolve`, { method: 'POST', body: JSON.stringify(input) });
  assert.deepEqual(await response.json(), { code: 200, candidates: [] });
  assert.equal(response.headers.get('cache-control'), 'no-store');
});

test('Migu binds returned identity to exact selected content and copyright IDs', async () => {
  const picked = { contentId: '123', copyrightId: 'abc', name: '十年', singers: [{ name: '陈奕迅' }], albums: [{ name: '黑白灰' }] };
  const song = { contentId: '123', copyrightId: 'abc', songName: '十年', singerList: [{ name: '陈奕迅' }], duration: 205, album: '黑白灰' };
  let calls = 0;
  const dependencies = { getJson: async url => {
    calls++;
    if (url.includes('search_all')) return { songResultData: { result: [picked] } };
    assert.equal(new URL(url).searchParams.get('toneFlag'), 'PQ');
    assert.equal(new URL(url).searchParams.has('userId'), false);
    return { code: '000000', data: { song, url: 'https://audio.example/song.mp3' } };
  } };
  const result = await resolveMigu(input, dependencies);
  assert.equal(result.candidates[0].source, 'migu');
  assert.equal(result.candidates[0].durationMs, 205000);
  assert.equal(calls, 2);
  song.contentId = '456';
  assert.deepEqual((await resolveMigu(input, dependencies)).candidates, []);
});

test('Migu excludes cover or live search candidates before resolving links', async () => {
  let calls = 0;
  const result = await resolveMigu(input, { getJson: async () => {
    calls++;
    return { songResultData: { result: [{ name: '十年 (Live)', singers: [{ name: '陈奕迅' }] }] } };
  } });
  assert.equal(calls, 1);
  assert.deepEqual(result.candidates, []);
});

test('Migu preserves later matching recording when first playable candidate has wrong duration', async () => {
  const track = { ...input, id: '347230', title: '海阔天空', artists: ['Beyond'], durationMs: 326000, albumTitle: '海阔天空' };
  const list = ['123', '456'].map(contentId => ({ contentId, copyrightId: `a${contentId}`, name: track.title, singers: [{ name: 'Beyond' }], albums: [] }));
  const result = await resolveMigu(track, { getJson: async url => {
    if (url.includes('search_all')) return { songResultData: { result: list } };
    const id = new URL(url).searchParams.get('contentId');
    return { code: '000000', data: { url: 'https://audio.example/song.mp3', song: {
      contentId: id, copyrightId: `a${id}`, songName: track.title,
      singerList: [{ name: 'Beyond' }], duration: id === '123' ? 239 : 325,
      album: id === '123' ? '华纳廿三周年纪念精选系列' : '乐与怒',
    } } };
  } });
  assert.equal(result.candidates.length, 2);
  assert.deepEqual(result.candidates.map(x => x.durationMs), [239000, 325000]);
  assert.deepEqual(result.candidates.map(x => x.albumTitle), ['华纳廿三周年纪念精选系列', '乐与怒']);
  assert.equal(result.candidates[1].id, '456');
});

test('worker honours total budget and cancellation before or during resolution', async () => {
  const timed = await resolveInWorker(input, { budgetMs: 1 });
  assert.equal(timed.reason, 'timeout');
  const cancellation = new AbortController();
  const pending = resolveInWorker(input, { signal: cancellation.signal });
  cancellation.abort();
  assert.equal((await pending).reason, 'cancelled');
  assert.equal((await resolveInWorker(input, { signal: cancellation.signal })).reason, 'cancelled');
});

test('HTTP rejects oversized body before resolving', async (t) => {
  let calls = 0;
  const server = createServer(async () => { calls++; return { code: 200, candidates: [] }; });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  const response = await fetch(`http://127.0.0.1:${server.address().port}/resolve`, { method: 'POST', body: 'x'.repeat(17000) });
  assert.equal(response.status, 413);
  assert.equal(calls, 0);
});

test('combines Migu and Kugou so later strict matching can choose either source', async () => {
  const migu = async () => ({ code: 200, candidates: [{ source: 'migu', title: '十年', durationMs: 239000 }] });
  const result = await resolveCandidate(input, { migu, search, getJson: async () => metadata });
  assert.deepEqual(result.candidates.map(x => x.source), ['migu', 'kugou']);
  assert.equal(result.candidates[0].durationMs, 239000);
  assert.equal(result.candidates[1].durationMs, 205000);
});

test('SDK failure does not discard Migu and Migu failure does not discard Kugou', async () => {
  const kept = await resolveCandidate(input, {
    migu: async () => ({ code: 200, candidates: [{ source: 'migu' }] }),
    search: async () => { throw new Error('SDK unavailable'); },
  });
  assert.deepEqual(kept.candidates, [{ source: 'migu' }]);
  const fallback = await resolveCandidate(input, {
    migu: async () => { throw new Error('Migu unavailable'); }, search, getJson: async () => metadata,
  });
  assert.equal(fallback.candidates[0].source, 'kugou');
});
