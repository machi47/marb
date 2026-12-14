import { constants } from 'node:fs';
import { mkdir, lstat, realpath, open, readdir, rename, link, unlink } from 'node:fs/promises';
import { resolve, dirname, join, isAbsolute, relative, sep } from 'node:path';
import { createHash, createHmac, createCipheriv, createDecipheriv, hkdfSync, randomBytes, randomUUID } from 'node:crypto';
import { Transform, Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { portablePath, portableKey } from './planner.mjs';

const NOFOLLOW = constants.O_NOFOLLOW || 0;
const PRIVATE = 0o700;
const MAX_STATE = 32 * 1024 * 1024;
const MAGIC = Buffer.from('MARBPIN1');
const HEADER = MAGIC.length + 12;
const TAG = 16;
const digest = x => /^[a-f0-9]{64}$/.test(x ?? '');
const same = (a,b) => a.dev === b.dev && a.ino === b.ino && a.size === b.size && a.mtimeNs === b.mtimeNs && a.ctimeNs === b.ctimeNs;
const missing = e => e?.code === 'ENOENT';
async function maybeStat(path) { try { return await lstat(path,{bigint:true}); } catch(e) { if(missing(e))return null; throw e; } }
async function fsyncDir(path) {
  // Windows does not reliably support directory fsync through Node. File contents
  // are flushed; the host qualification must prove crash durability on its FS.
  if(process.platform === 'win32') return;
  const fd=await open(path,constants.O_RDONLY|NOFOLLOW);
  try { await fd.sync(); } finally { await fd.close(); }
}
export async function trustedRoot(path, privateMode=false) {
  if(!isAbsolute(path)) throw Error('An absolute, pre-created root is required');
  const absolute=resolve(path);
  for(let p=absolute;;p=dirname(p)) {
    const st=await lstat(p);
    if(!st.isDirectory()||st.isSymbolicLink())throw Error('Root or ancestor is not a real directory');
    if(dirname(p)===p)break;
  }
  if(await realpath(absolute)!==absolute)throw Error('Root must be canonical');
  const st=await lstat(absolute);
  if(privateMode&&process.platform!=='win32'&&(st.mode&0o077)!==0)throw Error('Private root must be owner-only');
  return absolute;
}
// Fail closed after an unclean exit: only a local operator who verified no
// writer is running may remove a stale lock. No timestamp-based lease theft.
export async function acquireSyncLock(drive,stateRoot) {
  drive=await trustedRoot(drive);stateRoot=await trustedRoot(stateRoot,true);
  const inside=(a,b)=>{const r=relative(a,b);return r===''||(!isAbsolute(r)&&r!=='..'&&!r.startsWith('..'+sep));};
  if(inside(drive,stateRoot)||inside(stateRoot,drive))throw Error('Drive and private state roots must be disjoint');
  const path=join(drive,'.marb-sync-lock');
  const fd=await open(path,constants.O_CREAT|constants.O_EXCL|constants.O_RDWR|NOFOLLOW,0o600);
  let identity;
  try{await fd.writeFile(JSON.stringify({pid:process.pid,createdAt:new Date().toISOString()}));await fd.sync();identity=await fd.stat({bigint:true});await fsyncDir(drive);}
  catch(e){await fd.close();await remove(path);throw e;}
  let closed=false;
  return async()=>{if(closed)return;closed=true;await fd.close();const current=await maybeStat(path);
    if(!current||current.dev!==identity.dev||current.ino!==identity.ino)throw Error('Sync lock changed; refusing cleanup');
    await unlink(path);await fsyncDir(drive);
  };
}
export async function safePath(root, logical, allowMissingLeaf=false) {
  portablePath(logical);
  let path=await trustedRoot(root);
  const parts=logical.split('/');
  for(let i=0;i<parts.length;i++) {
    path=join(path,parts[i]);
    const st=await maybeStat(path);
    if(!st) { if(allowMissingLeaf&&i===parts.length-1)return path; throw Error('Path missing'); }
    if(st.isSymbolicLink()||i<parts.length-1&&!st.isDirectory()||(!st.isDirectory()&&!st.isFile()))throw Error('Unsafe local path');
  }
  return path;
}
async function openRegular(path) {
  const before=await lstat(path,{bigint:true});
  if(!before.isFile()||before.isSymbolicLink()||before.nlink!==1n)throw Error('Not an unaliased regular file');
  const fd=await open(path,constants.O_RDONLY|NOFOLLOW);
  try { const after=await fd.stat({bigint:true}); if(!same(before,after))throw Error('File changed during open'); return {fd,before}; }
  catch(e){await fd.close();throw e;}
}
export async function openRegularForTransfer(path) { return (await openRegular(path)).fd; }
export async function hashFile(path, signal) {
  const {fd,before}=await openRegular(path);
  try {
    const h=createHash('sha256'); let bytes=0;
    const buffer=Buffer.allocUnsafe(128*1024);
    for(;;){signal?.throwIfAborted();const {bytesRead}=await fd.read(buffer,0,buffer.length,null);if(!bytesRead)break;h.update(buffer.subarray(0,bytesRead));bytes+=bytesRead;}
    if(!same(before,await fd.stat({bigint:true}))||BigInt(bytes)!==before.size)throw Error('File changed while reading');
    return {sha256:h.digest('hex'),size:bytes};
  } finally { await fd.close(); }
}
export async function scanLocal(root,signal,max=10000) {
  root=await trustedRoot(root); const entries=[],recovery=[],keys=new Set();
  async function walk(parent='') {
    signal?.throwIfAborted();
    const dir=parent?await safePath(root,parent):root;
    for(const entry of await readdir(dir,{withFileTypes:true})) {
      const logical=parent?parent+'/'+entry.name:entry.name;
      if(entry.name.toLowerCase().startsWith('.marb-sync-')) { recovery.push(logical);continue; }
      if(entries.length>=max||keys.has(portableKey(logical)))throw Error('Local snapshot exceeds bounds or contains collision');
      keys.add(portableKey(logical)); const path=await safePath(root,logical);
      if(entry.isDirectory()) {entries.push({path:logical,kind:'directory'});await walk(logical);}
      else if(entry.isFile())entries.push({path:logical,kind:'file',...await hashFile(path,signal)});
      else throw Error('Unsupported local entry');
    }
  }
  await walk();return {entries,recovery,complete:true};
}
export async function mkdirLocal(root,logical) {
  const path=await safePath(root,logical,true);
  const st=await maybeStat(path);
  if(st) {if(!st.isDirectory()||st.isSymbolicLink())throw Error('Folder conflicts with local file');return;}
  await mkdir(path,{mode:PRIVATE});await fsyncDir(dirname(path));
}
function meter(size,sha256) {
  if(!Number.isSafeInteger(size)||size<0||sha256!=null&&!digest(sha256))throw Error('Invalid content expectation');
  let bytes=0;const h=createHash('sha256');let result;
  return {stream:new Transform({transform(chunk,_enc,cb){bytes+=chunk.length;if(bytes>size)return cb(Error('Content too long'));h.update(chunk);cb(null,chunk);},flush(cb){const observed=h.digest('hex');if(bytes!==size||sha256!=null&&observed!==sha256)return cb(Error('Content checksum or length mismatch'));result={sha256:observed,size:bytes};cb();}}),result:()=>{if(!result)throw Error('Content not verified');return result;}};
}
async function createTemp(parent) {
  const path=join(parent,'.marb-sync-'+randomUUID());
  const fd=await open(path,constants.O_CREAT|constants.O_EXCL|constants.O_RDWR|NOFOLLOW,0o600);
  return {path,fd};
}
async function syncFile(path){const fd=await open(path,constants.O_RDWR|NOFOLLOW);try{await fd.sync();}finally{await fd.close();}}
async function remove(path) {try{await unlink(path);}catch(e){if(!missing(e))throw e;}}
// Installation never overwrites a newly appeared target. For replacement, move the
// old inode to a recovery name first, then rehash it; retain it even on success.
export async function install(root,logical,source,{size,sha256=null,expectedLocalHash=null,signal}={}) {
  const target=await safePath(root,logical,true),parent=dirname(target);
  const tmp=await createTemp(parent);let backup=null;
  try {
    const m=meter(size,sha256);
    try {await pipeline(source,m.stream,tmp.fd.createWriteStream(),{signal});await syncFile(tmp.path);}finally{await tmp.fd.close().catch(()=>{});}
    const verified=m.result();
    if(await safePath(root,logical,true)!==target)throw Error('Destination changed');
    const existing=await maybeStat(target);
    if(existing) {
      const current=await hashFile(target,signal);
      if(current.sha256===verified.sha256&&current.size===verified.size)return {...verified,backup:null};
      if(!expectedLocalHash||current.sha256!==expectedLocalHash)throw Error('Local edit conflicts; original preserved');
      backup=join(parent,'.marb-sync-backup-'+randomUUID());
      // Random backup name, trusted root, no external attacker allowed to mutate the parent.
      if(await maybeStat(backup))throw Error('Recovery name collision');
      await rename(target,backup);await fsyncDir(parent);
      try {
        const old=await hashFile(backup,signal);
        if(old.sha256!==expectedLocalHash)throw Error('Concurrent edit preserved in recovery file');
      }catch(e){try{await link(backup,target);await fsyncDir(parent);}catch{}throw e;}
    } else if(expectedLocalHash)throw Error('Local original disappeared');
    try{await link(tmp.path,target);await fsyncDir(parent);}catch(e){if(backup){try{await link(backup,target);await fsyncDir(parent);}catch{}}throw e;}
    return {...verified,backup};
  } finally {await tmp.fd.close().catch(()=>{});await remove(tmp.path);await fsyncDir(parent);}
}

// Key must be supplied by a trusted OS/host key store. Never written to disk here.
// Each server/user pair uses a separate derived key and opaque HMAC file names.
export class EncryptedState {
  constructor(root,master,serverId,userId) {
    if(!Buffer.isBuffer(master)||master.length!==32||!serverId||!userId)throw Error('Protected 32-byte key and identity required');
    this.root=root;this.scope=JSON.stringify([serverId,userId]);
    this.key=Buffer.from(hkdfSync('sha256',master,Buffer.from('Marb.Files.State.v1'),Buffer.from(this.scope),32));
  }
  assertOpen(){if(!this.key)throw Error('Offline key revoked or closed');}
  close(){this.key?.fill(0);this.key=null;}
  async path(kind,id){this.assertOpen();const root=await trustedRoot(this.root,true);return join(root,createHmac('sha256',this.key).update(JSON.stringify([kind,id])).digest('hex'));}
  aad(kind,id,meta=null){return Buffer.from(JSON.stringify([this.scope,kind,id,meta]));}
  async save(id,value){
    const path=await this.path('record',id),plain=Buffer.from(JSON.stringify(value));
    if(plain.length>MAX_STATE)throw Error('State exceeds limit');
    const iv=randomBytes(12),cipher=createCipheriv('aes-256-gcm',this.key,iv);cipher.setAAD(this.aad('record',id));
    const encrypted=Buffer.concat([iv,cipher.update(plain),cipher.final(),cipher.getAuthTag()]);
    const tmp=await createTemp(dirname(path));
    try{await tmp.fd.writeFile(encrypted);await tmp.fd.sync();await tmp.fd.close();await rename(tmp.path,path);await fsyncDir(dirname(path));}
    finally{await tmp.fd.close().catch(()=>{});await remove(tmp.path);}
  }
  async load(id){
    const path=await this.path('record',id);let opened;
    try{opened=await openRegular(path);}catch(e){if(missing(e))return null;throw e;}
    const {fd,before}=opened;
    try{
      if(before.size<28n||before.size>BigInt(MAX_STATE+28))throw Error('Invalid encrypted state');
      const bytes=await fd.readFile(),d=createDecipheriv('aes-256-gcm',this.key,bytes.subarray(0,12));
      d.setAAD(this.aad('record',id));d.setAuthTag(bytes.subarray(-16));
      return JSON.parse(Buffer.concat([d.update(bytes.subarray(12,-16)),d.final()]).toString('utf8'));
    }finally{await fd.close();}
  }
  async forget(id){const path=await this.path('record',id);await remove(path);await fsyncDir(dirname(path));}
  async pin(id,{etag,size,sha256},source,signal){
    if(typeof etag!=='string'||!etag||!digest(sha256)||!Number.isSafeInteger(size)||size<0)throw Error('Invalid pin metadata');
    const meta={etag,size,sha256,blob:randomUUID()},path=await this.path('pin',meta.blob),tmp=await createTemp(dirname(path));
    const iv=randomBytes(12),cipher=createCipheriv('aes-256-gcm',this.key,iv);cipher.setAAD(this.aad('pin',id,meta));
    try{
      await tmp.fd.writeFile(Buffer.concat([MAGIC,iv]));const m=meter(size,sha256);
      await pipeline(source,m.stream,cipher,tmp.fd.createWriteStream({start:HEADER}),{signal});m.result();
      const tail=await open(tmp.path,constants.O_RDWR|NOFOLLOW);try{await tail.write(cipher.getAuthTag(),0,TAG,HEADER+size);await tail.sync();}finally{await tail.close();}
      await rename(tmp.path,path);await fsyncDir(dirname(path));await this.save('pin:'+id,meta);
    }finally{await tmp.fd.close().catch(()=>{});await remove(tmp.path);}
  }
  async restore(id,root,logical,signal){
    const meta=await this.load('pin:'+id);if(!meta||!digest(meta.sha256)||!Number.isSafeInteger(meta.size)||meta.size<0)throw Error('Offline pin unavailable');
    if(typeof meta.blob!=='string')throw Error('Invalid offline pin metadata');
    const path=await this.path('pin',meta.blob),{fd,before}=await openRegular(path);
    try{
      if(before.size!==BigInt(HEADER+meta.size+TAG))throw Error('Offline pin truncated');
      const head=Buffer.alloc(HEADER),tag=Buffer.alloc(TAG);
      if((await fd.read(head,0,HEADER,0)).bytesRead!==HEADER||!head.subarray(0,MAGIC.length).equals(MAGIC)||
         (await fd.read(tag,0,TAG,HEADER+meta.size)).bytesRead!==TAG)throw Error('Invalid offline pin');
      const d=createDecipheriv('aes-256-gcm',this.key,head.subarray(MAGIC.length));d.setAAD(this.aad('pin',id,meta));d.setAuthTag(tag);
      const encrypted=meta.size?fd.createReadStream({start:HEADER,end:HEADER+meta.size-1,autoClose:true,signal}):Readable.from([]);
      // Pipe errors must propagate to the install stream. No plaintext is published until GCM final and hash pass.
      const pumping=pipeline(encrypted,d,{signal});pumping.catch(()=>{});
      try{const result=await install(root,logical,d,{size:meta.size,sha256:meta.sha256,signal});await pumping;return result;}
      finally{d.destroy();await pumping.catch(()=>{});}
    }finally{await fd.close().catch(()=>{});}
  }
  async unpin(id){const meta=await this.load('pin:'+id);if(meta){const path=await this.path('pin',meta.blob);await this.forget('pin:'+id);await remove(path);await fsyncDir(dirname(path));}}
}
