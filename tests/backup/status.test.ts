import { decodeProtection, protectionLabel, protectionReason } from '../../apps/web/src/lib/features/protection/status';
const assert=(value:unknown)=>{if(!value)throw new Error('assertion failed');};
const verified={state:'verified-export',updatedAt:'2026-01-01T12:00:00+00:00',lastVerifiedAt:'2026-01-01T12:00:00+00:00',capturedAt:'2026-01-01T10:00:00Z',isStale:false,reason:null};
assert(decodeProtection(verified).state==='verified-export');
assert(protectionLabel('verified-export').includes('restoration'));
assert(decodeProtection({...verified,state:'failed',reason:'insufficient_capacity'}).lastVerifiedAt===verified.lastVerifiedAt);
assert(protectionReason('insufficient_capacity')?.includes('space'));
assert(!protectionReason('constructor')?.includes('Object'));
for(const invalid of [{...verified,capturedAt:null},{...verified,isStale:true},{...verified,reason:'unexpected error secret'},{...verified,lastVerifiedAt:'2026-01-01T13:00:00Z'},{...verified,state:'healthy'},null]){
  let rejected=false;try{decodeProtection(invalid);}catch{rejected=true;}assert(rejected);
}
console.log('Protection status decoder checks passed');
