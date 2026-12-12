import type { Component } from 'svelte';
import { capabilityState, type Capability, type CapabilityState, type FeatureContext } from '../api/types';
export type FeatureId = 'photos'|'files'|'media'|'networking'|'backups'|'compression'|'host'|'identity';
export interface FeatureProps { context: FeatureContext }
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
