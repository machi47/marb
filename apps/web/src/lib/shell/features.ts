import type { Component } from 'svelte';
import { GatewayClient } from '../api/transport';
import { photoThumbnail, mediaActions } from '../api/feature-transport';
import { capabilityState, type Capability, type CapabilityState, type FeatureContext } from '../api/types';
export type FeatureId = 'photos'|'files'|'media'|'networking'|'backups'|'compression'|'host'|'identity';
export interface FeatureProps { context: FeatureContext; thumbnail?: ReturnType<typeof photoThumbnail>; actions?: ReturnType<typeof mediaActions> }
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

export function propsForFeature(id:FeatureId,context:FeatureContext):FeatureProps {
  const api=context.api;
  if(!(api instanceof GatewayClient))return {context};
  if(id==='photos')return {context,thumbnail:photoThumbnail(api,context.signal)};
  if(id==='media')return {context,actions:mediaActions(api,context.signal)};
  return {context};
}
