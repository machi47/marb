// Pure three-way reconciliation. No filesystem/network side effects. Conservative deletions and conflicts.
function utf8Length(value) { return encodeURIComponent(value).replace(/%[0-9A-F]{2}/g,'x').length; }

function portablePath(path) {
  if (typeof path !== 'string' || !path || path.length > 4096 || path.split('/').length > 64) throw new Error('Invalid logical path');
  for (const s of path.split('/')) {
    if (!s || s === '.' || s === '..' || s !== s.normalize('NFC') || utf8Length(s) > 255 ||
        /[\\%:*?"<>|\p{Cc}\p{Cf}]/u.test(s) || /[. ]$/.test(s) ||
        /^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$/i.test(s.split('.')[0].trimEnd()) ||
        ['.marb-staging','.marb-trash'].includes(s.toLowerCase()) || s.toLowerCase().startsWith('.marb-sync-')) throw new Error('Non-portable logical path');
  }
  return path;
}

function portableKey(path) { return portablePath(path).toUpperCase().normalize('NFC'); }

function hash(value) { return typeof value === 'string' && /^[0-9a-f]{64}$/.test(value); }

function index(entries, side) {
  const values = new Map();
  if (!Array.isArray(entries) || entries.length > 100000) throw new Error('Snapshot exceeds bounds');
  for (const entry of entries) {
    const key = portableKey(entry.path);
    if (!['file','directory'].includes(entry.kind) || values.has(key)) throw new Error('Ambiguous or unsupported snapshot');
    if (entry.kind === 'file' && side === 'local' && (!hash(entry.sha256) || !Number.isSafeInteger(entry.size) || entry.size < 0)) throw new Error('Invalid local file snapshot');
    if (side === 'remote' && (typeof entry.id !== 'string' || !entry.id || typeof entry.etag !== 'string' || !entry.etag || entry.etag.startsWith('W/') || (entry.kind === 'file' && (!Number.isSafeInteger(entry.size) || entry.size < 0)))) throw new Error('Invalid remote file snapshot');
    if (side === 'base' && (typeof entry.remoteId !== 'string' || !entry.remoteId || typeof entry.remoteEtag !== 'string' || !entry.remoteEtag || (entry.kind === 'file' && !hash(entry.localHash)))) throw new Error('Invalid reconciliation base');
    values.set(key, entry);
  }
  return values;
}

function conflictPath(path, clientId, digest, occupied) {
  if (!/^[a-z0-9-]{1,24}$/.test(clientId) || !hash(digest)) throw new Error('Invalid conflict identity');
  const split = path.lastIndexOf('/'), parent = split < 0 ? '' : path.slice(0, split + 1);
  const leaf = path.slice(split + 1), dot = leaf.lastIndexOf('.');
  const extension = dot > 0 && leaf.length - dot <= 20 ? leaf.slice(dot) : '';
  const stem = extension ? leaf.slice(0, dot) : leaf;
  for (let i = 0; i < 1000; i++) {
    const suffix = ' (conflict ' + clientId + ' ' + digest.slice(0,12) + (i ? '-' + i : '') + ')' + extension;
    let prefix = '';
    for (const rune of stem) {
      if (utf8Length(prefix + rune + suffix) > 255) break;
      prefix += rune;
    }
    const candidate = portablePath(parent + prefix + suffix);
    const key = portableKey(candidate);
    if (!occupied.has(key)) { occupied.add(key); return candidate; }
  }
  throw new Error('Conflict namespace exhausted');
}

function planReconciliation({local, remote, base, completeLocal, completeRemote, clientId}) {
  if (completeLocal !== true || completeRemote !== true) throw new Error('Incomplete scans cannot authorize reconciliation');
  if (!/^[a-z0-9-]{1,24}$/.test(clientId)) throw new Error('Invalid client identity');
  const l = index(local,'local'), r = index(remote,'remote'), b = index(base,'base');
  const keys = [...new Set([...l.keys(),...r.keys(),...b.keys()])].sort();
  const occupied = new Set(keys);
  const actions = [];
  for (const key of keys) {
    const left = l.get(key), right = r.get(key), previous = b.get(key);
    const path = (left || right || previous).path;
    const items = [left,right,previous].filter(Boolean);
    const add = (type, extra = {}) => actions.push({type,path,local:left||null,remote:right||null,base:previous||null,...extra});
    if (items.some(item=>item.path !== path)) { add('review-case-or-unicode'); continue; }
    if (items.some(item=>item.kind !== items[0].kind)) { add('review-type-conflict'); continue; }
    if (!left && !right) { add('forget-base'); continue; }
    const directory = items[0].kind === 'directory';
    if (!previous) {
      if (left && !right) add(directory?'mkdir-remote':'upload-new');
      else if (right && !left) add(directory?'mkdir-local':'download-new');
      else if (directory || (hash(right.sha256) && left.sha256 === right.sha256 && left.size === right.size)) add('adopt');
      else add('conflict-copy',{conflictPath:conflictPath(path,clientId,left.sha256,occupied)});
      continue;
    }
    if (!left) { add('review-local-deletion'); continue; }
    if (!right) { add('review-remote-deletion'); continue; }
    if (directory) { add(right.id !== previous.remoteId ? 'review-directory-replaced':'adopt'); continue; }
    const lc = left.sha256 !== previous.localHash;
    const rc = right.id !== previous.remoteId || right.etag !== previous.remoteEtag;
    if (!lc && !rc) { add('adopt'); continue; }
    if (hash(right.sha256) && left.sha256 === right.sha256 && left.size === right.size) { add('adopt'); continue; }
    if (lc && !rc) { add('replace-remote-required',{expectedEtag:right.etag}); continue; }
    if (!lc && rc) { add('download-replace',{expectedLocalHash:left.sha256,expectedEtag:right.etag}); continue; }
    add('conflict-copy',{conflictPath:conflictPath(path,clientId,left.sha256,occupied)});
  }
  const barriers=actions.filter(a=>a.type.startsWith('review-')&&[a.local,a.remote,a.base].some(x=>x?.kind==='directory'))
    .map(a=>portableKey(a.path)+'/');
  const safe=actions.map(a=>barriers.some(p=>portableKey(a.path).startsWith(p))?{...a,type:'review-parent-conflict'}:a);
  return safe.sort((a,b)=>{
    const rank=x=>x.type.startsWith('mkdir-')?0:x.type.startsWith('review-')?2:1;
    return rank(a)-rank(b) || a.path.split('/').length-b.path.split('/').length ||
      (a.path<b.path?-1:a.path>b.path?1:0);
  });
}

function retryDelay(attempt) {
  if (!Number.isInteger(attempt) || attempt < 0) throw new Error('Invalid retry attempt');
  return Math.min(60000, 1000 * 2 ** Math.min(16, attempt));
}

export { utf8Length, portablePath, portableKey, conflictPath, planReconciliation, retryDelay };
