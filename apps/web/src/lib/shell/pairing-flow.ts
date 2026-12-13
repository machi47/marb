// Presentation state only. Wire parsing and requests belong to lane 09's PairingAdmin.
export interface PairOffer {
  pairingId:string;serverId:string;origin:string;fingerprint:string;expiresAt:string;secret:string;
}
export interface PairView {
  pairingId:string;state:'offered'|'claimed'|'approved'|'rejected'|'consumed';
  deviceName:string|null;comparisonCode:string|null;expiresAt:string;
}
export interface PairingController {
  create(key:string,signal?:AbortSignal):Promise<PairOffer>;
  inspect(id:string,signal?:AbortSignal):Promise<PairView>;
  decide(id:string,approve:boolean,code:string|null,signal?:AbortSignal):Promise<void>;
}
export interface PairingState {
  offer:PairOffer|null;view:PairView|null;busy:boolean;retryCreate:boolean;needsCheck:boolean;message:string;
}
const empty=():PairingState=>({offer:null,view:null,busy:false,retryCreate:false,needsCheck:false,message:''});
export class PairingFlow {
  private state=empty();
  private controller=new AbortController();
  private key:string|null=null;
  private expiry=0;
  private closed=false;
  private readonly abort=()=>this.close();
  constructor(private readonly admin:PairingController,private readonly session:AbortSignal,
    private readonly emit:(state:PairingState)=>void,private readonly now:()=>number=Date.now,
    private readonly makeKey:()=>string=()=>crypto.randomUUID()){
    if(session.aborted)this.close();else session.addEventListener('abort',this.abort,{once:true});
  }
  private get signal(){return this.controller.signal;}
  private live(){return !this.closed&&!this.session.aborted;}
  private update(change:Partial<PairingState>){if(!this.live())return;this.state={...this.state,...change};this.emit(this.state);}
  private validateExpiry(value:string):number{
    const time=Date.parse(value);
    if(!Number.isFinite(time)||time<=this.now()||time>this.now()+360000)throw Error('Invalid invitation expiry');
    return time;
  }
  private valid(){return this.live()&&this.expiry>this.now();}
  tick(){
    if(this.live()&&this.expiry!==0&&this.expiry<=this.now()){
      this.key=null;this.expiry=0;
      this.update({offer:null,view:null,retryCreate:false,needsCheck:false,message:'Invitation expired. Create a new invitation.'});
    }
  }
  async create(){
    this.tick();
    if(!this.live()||this.state.busy||this.state.view||this.state.offer)return;
    // A lost response may have created an offer. Reuse the same key on
    // explicit retry, never silently issue a second offer.
    this.key??=this.makeKey();
    this.update({busy:true,message:'',retryCreate:false});
    try{
      const offer=await this.admin.create(this.key,this.signal);
      if(!this.live())return;
      this.expiry=this.validateExpiry(offer.expiresAt);
      this.update({offer,view:{pairingId:offer.pairingId,state:'offered',deviceName:null,comparisonCode:null,expiresAt:offer.expiresAt},
        needsCheck:false,message:'Invitation created. Share the private payload only with the intended device.'});
    }catch{this.update({retryCreate:true,message:'Invitation creation could not be confirmed. Retry using the same request key, or discard locally and wait for expiry.'});}
    finally{this.update({busy:false});}
  }
  async inspect(){
    this.tick();const prior=this.state.view;
    if(!prior||!this.valid()||this.state.busy)return;
    this.update({busy:true,message:''});
    try{
      const view=await this.admin.inspect(prior.pairingId,this.signal);
      if(!this.valid())return;
      if(view.pairingId!==prior.pairingId||this.validateExpiry(view.expiresAt)!==this.expiry)throw Error('Invitation identity changed');
      if(view.state==='claimed'&&(!view.deviceName||!view.comparisonCode))throw Error('Invalid claim');
      this.update({view,offer:view.state==='offered'?this.state.offer:null,needsCheck:false,
        message:view.state==='consumed'?'The server reports that the invitation was redeemed. Check the enrolled device list.':''});
    }catch{this.update({offer:null,needsCheck:true,message:'Could not verify the current invitation. Check status before approving.'});}
    finally{this.update({busy:false});}
  }
  async decide(approve:boolean,comparison:string){
    this.tick();const view=this.state.view;
    if(!view||!this.valid()||this.state.busy||this.state.needsCheck)return;
    if(approve&&(view.state!=='claimed'||!/^\d{6}$/.test(comparison)||comparison!==view.comparisonCode)){
      this.update({message:'Enter the six-digit code shown on the intended device; it must match the server claim.'});return;
    }
    if(!approve&&!['offered','claimed','approved'].includes(view.state))return;
    // Remove the invitation secret before sending either decision. No
    // automatic replay after lost response; inspect authoritative state.
    this.update({busy:true,offer:null,needsCheck:true,message:''});
    try{
      await this.admin.decide(view.pairingId,approve,approve?comparison:null,this.signal);
      if(!this.valid())return;
      const current=await this.admin.inspect(view.pairingId,this.signal);
      if(!this.valid())return;
      if(current.pairingId!==view.pairingId||this.validateExpiry(current.expiresAt)!==this.expiry)throw Error('Invitation identity changed');
      this.update({view:current,needsCheck:false,message:current.state==='consumed'?'Invitation redeemed.':current.state==='approved'?'Approval recorded. Finish pairing on the intended device.':current.state==='rejected'?'Invitation rejected.':'Check the server-reported invitation state.'});
    }catch{this.update({needsCheck:true,message:'Decision could not be confirmed. Check server status before another decision.'});}
    finally{this.update({busy:false});}
  }
  discard(){
    if(!this.live()||this.state.busy)return;
    this.key=null;this.expiry=0;this.state=empty();this.emit({...this.state,message:'Local invitation cleared. This does not revoke a server-side offer; unused offers expire automatically.'});
  }
  close(){
    if(this.closed)return;
    this.closed=true;this.session.removeEventListener('abort',this.abort);this.controller.abort();
    this.key=null;this.expiry=0;this.state=empty();this.emit(this.state);
  }
}
