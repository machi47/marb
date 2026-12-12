import type { Component } from 'svelte';
import type { FeatureContext } from '../api/types';
export type FeatureId = 'photos'|'files'|'media'|'networking'|'backups'|'compression'|'host'|'identity';
export interface FeatureProps { context: FeatureContext }
// Deliberate static allowlist: integration registers verified feature packages here.
// Never dynamically discover remote code or mount an unqualified module.
export const features: Partial<Record<FeatureId,Component<FeatureProps>>> = {};
