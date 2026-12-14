const assert = require('node:assert/strict');
const test = require('node:test');
const {mediaPath, libraryPath, decodeLibraries, decodeItems, decodePlayback, decodeJob, decodeImportPage, importsPath, decodeImportResult, boundedBlob} = require('./out/media.js');
const token = 'opaque_reference_1234567890';
const item = {id: token, name: 'Fixture', type: 'Movie', overview: null, year: 2026, durationTicks: 20000000, resumeTicks: 0};
const stream = '/api/v1/media/streams/' + token;
const id = '6aad1a12-2fa4-4a42-8046-d0a0b2ba0001';
test('library and item decode; reject provider identifiers and scope escalation', () => {
  assert.equal(decodeLibraries([{id: token, name: 'Private', scope: 'PrivateUser'}])[0].scope, 'PrivateUser');
  assert.throws(() => decodeLibraries([{id: token, name: 'Private', scope: 'Granted'}]));
  assert.equal(decodeItems({items: [item], nextCursor: token}).items[0].name, 'Fixture');
  assert.throws(() => libraryPath('../admin'));
  assert.throws(() => decodeItems({items: [{...item, resumeTicks: -1}], nextCursor: null}));
});
test('playback paths are gateway-only and progress is bound to item', () => {
  const plan = {mode: 'direct', url: stream, progressUrl: '/api/v1/media/items/' + token + '/progress', tracks: [], startTicks: 0, durationTicks: 20000000};
  assert.equal(decodePlayback(plan, token).url, stream);
  for (const path of ['https://other.example/media', '/api/v1/media/streams/../admin', stream + '?api_key=secret', '/api/v1/auth/me']) assert.throws(() => mediaPath(path));
  assert.throws(() => decodePlayback({...plan, progressUrl: '/api/v1/auth/me'}, token));
});
test('job and result decode, reject foreign route, path and invalid progress', () => {
  assert.equal(decodeJob({id, type: 'media.url_import', state: 'Running', progress: .5}).state, 'running');
  assert.throws(() => decodeJob({id, type: 'media.url_import', state: 'Running', progress: 1.1}));
  const result = {bytes: 20, sha256: 'a'.repeat(64), etag: '"'+'a'.repeat(64)+'"', fileName: 'media.mp4', downloadUrl: '/api/v1/imports/' + id + '/content'};
  assert.equal(decodeImportResult(result, id).bytes, 20);
  assert.throws(() => decodeImportResult({...result, fileName: '../../media.mp4'}, id));
  assert.throws(() => decodeImportResult({...result, downloadUrl: 'https://other.example/a'}, id));
});
test('bounded blob rejects oversized, truncated, unsafe MIME and aborted data', async () => {
  const signal = new AbortController().signal;
  const valid = new Response(new Uint8Array([1,2,3]), {headers: {'Content-Type': 'video/mp4', 'Content-Length': '3'}});
  assert.equal((await boundedBlob(valid, 3, signal)).size, 3);
  await assert.rejects(boundedBlob(new Response(new Uint8Array(4), {headers: {'Content-Type':'video/mp4'}}), 3, signal));
  await assert.rejects(boundedBlob(new Response(new Uint8Array(2), {headers: {'Content-Type':'video/mp4','Content-Length':'3'}}), 3, signal));
  await assert.rejects(boundedBlob(new Response('<script>x</script>', {headers: {'Content-Type':'text/html'}}), 100, signal));
  const abort = new AbortController(); abort.abort();
  await assert.rejects(boundedBlob(new Response(new Uint8Array(3), {headers:{'Content-Type':'video/mp4'}}), 3, abort.signal));
});

test('import history binds owner and result binds immutable ETag', () => {
  const user = '11111111-1111-4111-8111-111111111111';
  const job = {id, type:'media.url_import', state:'Succeeded', progress:1, ownerScope:{kind:'PrivateUser',scopeId:user}};
  assert.equal(decodeImportPage({items:[job],nextCursor:'next'},user).items[0].id,id);
  assert.equal(importsPath('next+cursor'),'/api/v1/imports?limit=50&cursor=next%2Bcursor');
  assert.throws(()=>decodeImportPage({items:[job,job]},user));
  assert.throws(()=>decodeJob(job,id));
  assert.throws(()=>decodeJob(job,user,'22222222-2222-4222-8222-222222222222'));
  const result={bytes:20,sha256:'a'.repeat(64),etag:'"wrong"',fileName:'media.mp4',downloadUrl:importPathForTest(id)};
  assert.throws(()=>decodeImportResult(result,id));
  function importPathForTest(id){return '/api/v1/imports/'+id+'/content';}
});
