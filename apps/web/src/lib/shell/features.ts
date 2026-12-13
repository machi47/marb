import type { Component } from 'svelte';
import { filesActions, type EntryDecoder, type FileOperations } from '../api/file-operations';
import { GatewayClient } from '../api/transport';
import { photoThumbnail, mediaActions, pairingWriter } from '../api/feature-transport';
import { capabilityState, type Capability, type CapabilityState, type FeatureContext } from '../api/types';
import type { PairingController } from './pairing-flow';
type PairingConstructor=new(api:ReturnType<typeof pairingWriter>,serverId:string)=>PairingController;
const pairingModules=import.meta.glob<PairingConstructor>(['../features/connection/connection.ts'],{eager:true,import:'PairingAdmin'});
export function pairingAdminFor(context:FeatureContext):PairingController|null{
  const PairingAdmin=pairingModules['../features/connection/connection.ts'];
  return PairingAdmin&&context.api instanceof GatewayClient?new PairingAdmin(pairingWriter(context.api,context.signal),context.serverId):null;
}
export type FeatureId = 'photos'|'files'|'media'|'networking'|'backups'|'compression'|'host'|'identity';
export interface FeatureProps { context: FeatureContext; operations?: FileOperations; thumbnail?: ReturnType<typeof photoThumbnail>; actions?: ReturnType<typeof mediaActions> }
// Explicit build-time allowlist, not remote plugin discovery. Missing peer
// paths yield no entry in standalone builds. After assembly Vite compiles the
// real source at these paths; feature code cannot bypass capability/session gates.
const modules = import.meta.glob<Component<FeatureProps>>([
  '../features/photos/Feature.svelte','../features/files/Feature.svelte',
  '../features/media/Feature.svelte','../features/connection/Feature.svelte',
  '../features/protection/Feature.svelte',
], { eager: true, import: 'default' });
export const features: Partial<Record<FeatureId,Component<FeatureProps>>> = {
  photos:modules['../features/photos/Feature.svelte'],
  files:modules['../features/files/Feature.svelte'],
  media:modules['../features/media/Feature.svelte'],
  networking:modules['../features/connection/Feature.svelte'],
  backups:modules['../features/protection/Feature.svelte'],
};
export function featureState(caps: readonly Capability[], id:FeatureId):CapabilityState {
  const ids=id==='media'?['media','imports']:id==='backups'?['backups','replication']:[id];
  const states=ids.map(key=>capabilityState(caps,key));
  if(states.includes('available'))return 'available';
  if(states.includes('degraded'))return 'degraded';
  return states.every(value=>value==='unsupported')?'unsupported':'unavailable';
}

const fileDecoders=import.meta.glob<EntryDecoder>(['../features/files/client.ts'],{eager:true,import:'decodeEntry'});
const fileOperations=new WeakMap<FeatureContext,FileOperations>();
export function propsForFeature(id:FeatureId,context:FeatureContext):FeatureProps {
  const api=context.api;
  if(!(api instanceof GatewayClient))return {context};
  if(id==='photos')return {context,thumbnail:photoThumbnail(api,context.signal)};
  if(id==='media')return {context,actions:mediaActions(api,context.signal)};
  if(id==='files'){
    const decode=fileDecoders['../features/files/client.ts'];
    if(!decode)return {context};
    let operations=fileOperations.get(context);
    if(!operations){operations=filesActions(api,context.signal,decode);fileOperations.set(context,operations);}
    return {context,operations};
  }
  return {context};
}
