import { decodeUser, decodeUsers, type UserInfo } from '../api/identity';
import { GatewayClient, GatewayError } from '../api/transport';
import { decodeJobs, decodeServer, type Job, type Server, type ViewState, type FeatureContext } from '../api/types';
import { decodeStorage, type StorageScope, type StorageSummary } from '../api/storage';
export interface DashboardState {
  server: ViewState<Server>; storage: ViewState<StorageSummary>; jobs: ViewState<Job[]>;
  user: UserInfo | null; users: ViewState<UserInfo[]>;
  scope: StorageScope; nextCursor: string | null; moreLoading: boolean; moreError: string | null; locked: boolean;
}
const empty = (scope: StorageScope, locked: boolean): DashboardState => ({server:{kind:'idle'},storage:{kind:'idle'},jobs:{kind:'idle'},user:null,users:{kind:'idle'},scope,nextCursor:null,moreLoading:false,moreError:null,locked});
const message = (e: unknown) => e instanceof GatewayError ? e.message : 'The gateway returned an unexpected response.';
export class Dashboard {
  private api: GatewayClient | null = null;
  private sessionSignal = new AbortController();
  private featureContext: FeatureContext | null = null;
  private epoch=0;
  private state=empty('PrivateUser',true);
  constructor(private readonly emit: (state:DashboardState)=>void, private readonly createClient=()=>new GatewayClient(),private readonly onAuthLost:()=>void=()=>{}) {}
  private set(change:Partial<DashboardState>) { this.state={...this.state,...change}; this.emit(this.state); }
  lock(error?: string): void {
    this.epoch++;
    this.sessionSignal.abort();
    this.api?.close(); this.api=null; this.featureContext=null;
    this.state=empty(this.state.scope,true);
    if(error) this.state.server={kind:'error',message:error};
    this.emit(this.state);
  }
  private handle401(e:unknown, epoch:number): boolean {
    if(epoch!==this.epoch) return true;
    if(e instanceof GatewayError && e.status===401) { this.onAuthLost();this.lock(e.message); return true; }
    return false;
  }
  get context(): FeatureContext | null {
    return this.featureContext;
  }
  async refresh(scope:StorageScope=this.state.scope): Promise<void> {
    this.lock();
    const epoch=this.epoch;
    this.sessionSignal=new AbortController();
    let client:GatewayClient;
    let user:UserInfo;
    this.set({locked:false,scope,server:{kind:'loading'},storage:{kind:'loading'},jobs:{kind:'loading'}});
    try {
      client=this.createClient();this.api=client;
      client.onAuthorizationLost(()=>this.handle401(new GatewayError(401,'Session ended. Sign in again.'),epoch));
      user=decodeUser(await client.get('/api/v1/auth/me',this.sessionSignal.signal));
      if(epoch!==this.epoch)return;
      if(user.disabled)throw new GatewayError(401,'Account disabled.');
      const server=decodeServer(await client.get('/api/v1/server',this.sessionSignal.signal));
      if(epoch!==this.epoch)return;
      this.featureContext={api:client,serverId:server.id,userId:user.userId,signal:this.sessionSignal.signal};
      this.set({server:{kind:'ready',data:server},user,users:{kind:user.role==='admin'?'loading':'idle'}});
    } catch(e) {
      if(!this.handle401(e,epoch)) { this.lock(message(e)); }
      return;
    }
    const query='?scopeKind='+scope;
    await Promise.all([
      client.get('/api/v1/storage'+query,this.sessionSignal.signal).then(raw=>{
        if(epoch!==this.epoch)return;
        const data=decodeStorage(raw,scope);
        if(data.scope.householdId!==user.householdId||(scope==='PrivateUser'&&data.scope.scopeId!==user.userId))throw new Error('Storage identity mismatch');
        this.set({storage:{kind:'ready',data}});
      }).catch(e=>{if(!this.handle401(e,epoch))this.set({storage:{kind:'error',message:message(e)}})}),
      client.get('/api/v1/jobs'+query+'&limit=50',this.sessionSignal.signal).then(raw=>{
        if(epoch!==this.epoch)return;
        const page=decodeJobs(raw);
        this.set({jobs:{kind:'ready',data:page.items},nextCursor:page.nextCursor});
      }).catch(e=>{if(!this.handle401(e,epoch))this.set({jobs:{kind:'error',message:message(e)}})}),
      ...(user.role==='admin'?[client.get('/api/v1/users',this.sessionSignal.signal).then(raw=>{
        if(epoch===this.epoch)this.set({users:{kind:'ready',data:decodeUsers(raw,user.householdId)}});
      }).catch(e=>{if(!this.handle401(e,epoch))this.set({users:{kind:'error',message:message(e)}})})]:[])
    ]);
  }
  async loadMore(): Promise<void> {
    const {nextCursor,scope,moreLoading,jobs}=this.state, api=this.api, epoch=this.epoch;
    if(!api || !nextCursor || moreLoading || jobs.kind!=='ready')return;
    this.set({moreLoading:true,moreError:null});
    try {
      const page=decodeJobs(await api.get('/api/v1/jobs?scopeKind='+scope+'&limit=50&cursor='+encodeURIComponent(nextCursor),this.sessionSignal.signal));
      if(epoch!==this.epoch)return;
      if(page.nextCursor===nextCursor) throw new Error('Repeated cursor');
      const existing=new Map(jobs.data.map(j=>[j.id,j]));
      for(const job of page.items)existing.set(job.id,job);
      this.set({jobs:{kind:'ready',data:[...existing.values()]},nextCursor:page.nextCursor});
    }catch(e){if(!this.handle401(e,epoch))this.set({moreError:message(e)});}
    finally{if(epoch===this.epoch)this.set({moreLoading:false});}
  }
}
