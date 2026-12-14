import { GatewayClient } from './transport';
import { record } from './types';

// Core's actual HostPublicStatus, contracts/core-host.md (52916bb3).
export const profiles=['Auto','Balanced','Gaming','Paused'] as const;
export type HostProfile=typeof profiles[number];
export interface HostStatus {
  observedAt:string;ready:boolean;diskWritable:boolean;freeBytes:number|null;totalBytes:number|null;
  requestedProfile:HostProfile;effectiveProfile:HostProfile;gameDetected:boolean;detectionAvailable:boolean;backgroundConcurrency:number;
}
function flag(value:unknown):boolean{
  if(typeof value!=='boolean')throw Error('Invalid host status');return value;
}
function capacity(value:unknown):number|null{
  if(value===null)return null;
  if(typeof value!=='number'||!Number.isSafeInteger(value)||value<0)throw Error('Invalid host capacity');
  return value;
}
function profile(value:unknown):HostProfile{
  if(typeof value!=='string'||!profiles.includes(value as HostProfile))throw Error('Invalid host profile');
  return value as HostProfile;
}
export function decodeHostStatus(raw:unknown):HostStatus{
  const v=record(raw),observedAt=v.observedAt,concurrency=v.backgroundConcurrency;
  if(typeof observedAt!=='string'||!/(?:Z|[+-]\d\d:\d\d)$/.test(observedAt)||!Number.isFinite(Date.parse(observedAt))||
      typeof concurrency!=='number'||!Number.isInteger(concurrency)||concurrency<0||concurrency>64)throw Error('Invalid host observation');
  const freeBytes=capacity(v.freeBytes),totalBytes=capacity(v.totalBytes);
  if(freeBytes!==null&&totalBytes!==null&&freeBytes>totalBytes)throw Error('Invalid host capacity');
  return {observedAt,ready:flag(v.ready),diskWritable:flag(v.diskWritable),freeBytes,totalBytes,
    requestedProfile:profile(v.requestedProfile),effectiveProfile:profile(v.effectiveProfile),
    gameDetected:flag(v.gameDetected),detectionAvailable:flag(v.detectionAvailable),backgroundConcurrency:concurrency};
}
export interface HostState {status:HostStatus|null;busy:boolean;unconfirmed:HostProfile|null;message:string}
const empty=():HostState=>({status:null,busy:false,unconfirmed:null,message:''});
export class HostControls {
  private state=empty();
  private controller=new AbortController();
  private closed=false;
  private readonly abort=()=>this.close();
  private receivedAt=0;
  constructor(private readonly api:GatewayClient,private readonly session:AbortSignal,
    private readonly emit:(state:HostState)=>void,private readonly makeKey:()=>string=()=>crypto.randomUUID(),
    private readonly now:()=>number=Date.now){
    if(session.aborted)this.close();else session.addEventListener('abort',this.abort,{once:true});
  }
  private live(){return !this.closed&&!this.session.aborted;}
  private update(change:Partial<HostState>){if(this.live()){this.state={...this.state,...change};this.emit(this.state);}}
  async refresh(){
    if(!this.live()||this.state.busy)return;
    const pending=this.state.unconfirmed;
    this.update({busy:true,status:null,message:''});
    try{
      const status=decodeHostStatus(await this.api.get('/api/v1/host/status',this.controller.signal));
      if(!this.live())return;
      this.receivedAt=this.now();
      this.update({status,unconfirmed:null,message:pending===null?'':
        'Current requested profile: '+status.requestedProfile+'. The earlier '+pending+' request was not confirmed. Review the current state before another explicit change.'});
    }catch{this.update({status:null,message:'Fresh host status is unavailable. Check administrator permission or host configuration.'});}
    finally{this.update({busy:false});}
  }
  async apply(value:HostProfile){
    if(!this.live()||this.state.busy||this.state.unconfirmed!==null||!this.state.status)return;
    const requested=profile(value);
    if(this.now()-this.receivedAt>60000){this.update({status:null,message:'Refresh the host status before changing the profile.'});return;}
    if(requested===this.state.status.requestedProfile){this.update({message:'This profile is already requested.'});return;}
    const key=this.makeKey();
    this.update({busy:true,message:'',unconfirmed:requested});
    try{
      const status=decodeHostStatus(await this.api.mutate('PUT','/api/v1/host/profile',{profile:requested},this.controller.signal,key));
      if(!this.live())return;
      if(status.requestedProfile!==requested)throw Error('Unconfirmed host profile');
      this.receivedAt=this.now();
      this.update({status,unconfirmed:null,message:'The gateway confirmed the requested '+requested+' profile.'});
    }catch{this.update({status:null,message:'Profile change could not be confirmed. Read the current host status before another change.'});}
    finally{this.update({busy:false});}
  }
  close(){
    if(this.closed)return;
    this.closed=true;this.controller.abort();this.session.removeEventListener('abort',this.abort);
    this.state=empty();this.emit(this.state);
  }
}
