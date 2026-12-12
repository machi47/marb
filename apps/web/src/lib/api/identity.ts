import { record } from './types';
import { GatewayClient, GatewayError } from './transport';
export interface UserInfo { userId:string; householdId:string; username:string; displayName:string; role:'admin'|'member'; disabled:boolean }
interface Tokens { userId:string; householdId:string; deviceId:string; sessionId:string; accessToken:string; refreshToken:string; accessExpiresAt:number; refreshExpiresAt:number }
function text(value:unknown):string {
  if(typeof value!=='string'||!value.trim())throw new Error('Invalid identity response');return value;
}
function uuid(value:unknown):string {
  const s=text(value).toLowerCase();
  if(!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(s)||s==='00000000-0000-0000-0000-000000000000')throw new Error('Invalid identity identifier');
  return s;
}
function token(value:unknown):string {const s=text(value);if(!/^[0-9a-f]{64}$/.test(s))throw new Error('Invalid token');return s;}
function time(value:unknown):number {
  const s=text(value),n=Date.parse(s);
  if(!/(?:Z|[+-]\d\d:\d\d)$/.test(s)||!Number.isFinite(n))throw new Error('Invalid expiry');
  return n;
}
function decodeTokens(raw:unknown,now:number):Tokens {
  const v=record(raw);
  const result={userId:uuid(v.userId),householdId:uuid(v.householdId),deviceId:uuid(v.deviceId),sessionId:uuid(v.sessionId),accessToken:token(v.accessToken),refreshToken:token(v.refreshToken),accessExpiresAt:time(v.accessExpiresAt),refreshExpiresAt:time(v.refreshExpiresAt)};
  if(result.accessExpiresAt<=now||result.refreshExpiresAt<result.accessExpiresAt||result.accessToken===result.refreshToken)throw new Error('Invalid session lifetime');
  return result;
}
export function decodeUser(raw:unknown):UserInfo {
  const v=record(raw);
  if((v.role!=='admin'&&v.role!=='member')||typeof v.disabled!=='boolean')throw new Error('Invalid user');
  return {userId:uuid(v.userId),householdId:uuid(v.householdId),username:text(v.username),displayName:text(v.displayName),role:v.role,disabled:v.disabled};
}
export function decodeUsers(raw:unknown,householdId:string):UserInfo[] {
  if(!Array.isArray(raw)||raw.length>1000)throw new Error('Invalid household users');
  const ids=new Set<string>();
  return raw.map(item=>{const u=decodeUser(item);if(u.householdId!==householdId||ids.has(u.userId))throw new Error('Invalid household users');ids.add(u.userId);return u;});
}
export function secureWebOrigin(origin:string):boolean {
  try{return new URL(origin).protocol==='https:';}catch{return false;}
}
/// The browser stores no session or refresh token outside this in-memory object.
/// Same-origin HTTPS bearer only. Do not retry a rotated refresh token.
export class BrowserSession {
  private tokens:Tokens|null=null;
  private epoch=0;
  private active:GatewayClient|null=null;
  private rotation:Promise<void>|null=null;
  constructor(private readonly fetcher:typeof fetch=fetch,private readonly now:()=>number=Date.now){}
  get signedIn(){return this.tokens!==null;}
  get accessExpiresAt(){return this.tokens?.accessExpiresAt??null;}
  clear():void {this.epoch++;this.active?.close();this.active=null;this.tokens=null;this.rotation=null;}
  private same(a:Tokens,b:Tokens):boolean {return a.userId===b.userId&&a.householdId===b.householdId&&a.deviceId===b.deviceId&&a.sessionId===b.sessionId;}
  client():GatewayClient {
    if(!this.tokens||this.tokens.accessExpiresAt<=this.now())throw new GatewayError(401,'Sign in again.');
    return new GatewayClient(this.fetcher,this.tokens.accessToken);
  }
  async signIn(username:string,password:string,deviceName='Marb web'):Promise<void>{
    this.clear();
    const epoch=this.epoch,client=new GatewayClient(this.fetcher);
    this.active=client;
    try{
      const tokens=decodeTokens(await client.post('/api/v1/auth/login',{username,password,deviceName}),this.now());
      if(epoch!==this.epoch)throw new GatewayError(0,'Sign-in cancelled.');
      this.tokens=tokens;
      const profileClient=this.client();this.active=profileClient;
      try {
        const user=decodeUser(await profileClient.get('/api/v1/auth/me'));
        if(epoch!==this.epoch||user.disabled||user.userId!==tokens.userId||user.householdId!==tokens.householdId)throw new GatewayError(401,'Account validation failed.');
      } finally {profileClient.close();}
    }catch(e){if(epoch===this.epoch)this.clear();throw e;}
    finally {client.close();if(epoch===this.epoch)this.active=null;}
  }
  ensureFresh():Promise<void>{
    const old=this.tokens;
    if(!old)return Promise.reject(new GatewayError(401,'Sign in again.'));
    if(this.rotation)return this.rotation;
    if(old.accessExpiresAt>this.now()+30000)return Promise.resolve();
    if(old.refreshExpiresAt<=this.now()){this.clear();return Promise.reject(new GatewayError(401,'Session expired. Sign in again.'));}
    const epoch=this.epoch,client=new GatewayClient(this.fetcher);
    this.active=client;
    const operation=(async()=>{
      try{
        const fresh=decodeTokens(await client.post('/api/v1/auth/refresh',{refreshToken:old.refreshToken}),this.now());
        if(epoch!==this.epoch||!this.same(old,fresh)||fresh.refreshToken===old.refreshToken)throw new GatewayError(401,'Session validation failed.');
        this.tokens=fresh;
      }catch(e){if(epoch===this.epoch)this.clear();throw e;}
      finally{client.close();if(epoch===this.epoch){this.active=null;this.rotation=null;}}
    })();
    this.rotation=operation;return operation;
  }
  async logout():Promise<void>{
    const epoch=this.epoch;
    try{
      await this.ensureFresh();
      if(epoch!==this.epoch)throw new GatewayError(0,'Sign-out cancelled.');
      const client=this.client();this.active=client;
      try{if(await client.post('/api/v1/auth/logout')!==null)throw new GatewayError(0,'Unexpected sign-out response.');}
      finally{client.close();}
    }finally{if(epoch===this.epoch)this.clear();}
  }
}
