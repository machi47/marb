import { Gateway } from './gateway.mjs';
import { EncryptedState, acquireSyncLock } from './local.mjs';
import { reconcile } from './sync.mjs';

async function main(){
  const args=process.argv.slice(2);
  if(args.length!==4||!['plan','apply'].includes(args[0]))throw Error('Usage: node cli.mjs plan|apply ABSOLUTE_SYNC_ROOT ABSOLUTE_PRIVATE_STATE_ROOT CLIENT_ID');
  const [mode,root,stateRoot,clientId]=args;
  const {MARB_ORIGIN:origin,MARB_ACCESS_TOKEN:bearer,MARB_SERVER_ID:serverId,MARB_USER_ID:userId,MARB_STATE_KEY_HEX:keyHex}=process.env;
  delete process.env.MARB_ACCESS_TOKEN;delete process.env.MARB_STATE_KEY_HEX;
  if(!/^[a-f0-9]{64}$/i.test(keyHex??''))throw Error('Protected 256-bit state key required');
  const key=Buffer.from(keyHex,'hex');
  const gateway=new Gateway({origin,bearer,serverId,userId});
  const state=new EncryptedState(stateRoot,key,serverId,userId);key.fill(0);
  const abort=new AbortController(),stop=()=>abort.abort();
  process.once('SIGINT',stop);process.once('SIGTERM',stop);
  let release;
  try{
    release=await acquireSyncLock(root,stateRoot);
    await gateway.verify(abort.signal);
    const result=await reconcile({gateway,state,root,clientId,apply:mode==='apply',signal:abort.signal});
    // Local operator explicitly requested a plan. No credentials, provider IDs, or tokens.
    console.log(JSON.stringify(result,null,2));
  }finally{gateway.close();state.close();process.removeListener('SIGINT',stop);process.removeListener('SIGTERM',stop);await release?.();}
}
main().catch(()=>{console.error('Sync stopped. Check authenticated session, provider, protected state, local files and quota. No automatic deletion performed.');process.exitCode=1;});
