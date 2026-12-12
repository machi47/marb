export const protectionRoutes = {
  backup: '/api/v1/backups/status', replication: '/api/v1/replication/status',
} as const;
export type ProtectionKind = keyof typeof protectionRoutes;
export type ProtectionState = 'unavailable' | 'running' | 'failed' | 'verified-export' | 'stale';
export interface ProtectionReport {
  state: ProtectionState;
  updatedAt: string | null;
  lastVerifiedAt: string | null;
  capturedAt: string | null;
  isStale: boolean;
  reason: string | null;
}
const states = new Set<string>(['unavailable','running','failed','verified-export','stale']);
const timestamp = (v: unknown): string | null => {
  if (v == null) return null;
  if (typeof v !== 'string' || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|\+00:00)$/.test(v) || !Number.isFinite(Date.parse(v)))
    throw new Error('Invalid protection timestamp');
  return v;
};
export function decodeProtection(value: unknown): ProtectionReport {
  if (!value || typeof value !== 'object' || Array.isArray(value)) throw new Error('Invalid protection response');
  const v = value as Record<string, unknown>;
  if (typeof v.state !== 'string' || !states.has(v.state) || typeof v.isStale !== 'boolean' ||
      (v.reason != null && (typeof v.reason !== 'string' || !/^[a-z][a-z0-9_]{0,95}$/.test(v.reason)))) throw new Error('Invalid protection response');
  const updatedAt = timestamp(v.updatedAt), lastVerifiedAt = timestamp(v.lastVerifiedAt), capturedAt = timestamp(v.capturedAt);
  if ((lastVerifiedAt == null) !== (capturedAt == null) ||
      (v.state === 'verified-export' && (!updatedAt || !lastVerifiedAt || !capturedAt || v.isStale || v.reason != null)) ||
      (v.state !== 'unavailable' && updatedAt == null) ||
      (lastVerifiedAt && updatedAt && Date.parse(lastVerifiedAt) > Date.parse(updatedAt)) ||
      (lastVerifiedAt && capturedAt && Date.parse(capturedAt) > Date.parse(lastVerifiedAt) + 300_000)) throw new Error('Inconsistent protection response');
  return {state: v.state as ProtectionState, updatedAt, lastVerifiedAt, capturedAt, isStale: v.isStale, reason: v.reason == null ? null : v.reason as string};
}
export function protectionLabel(state: ProtectionState): string {
  switch (state) {
    case 'verified-export': return 'Export verified by restoration';
    case 'running': return 'Operation in progress';
    case 'failed': return 'Latest operation failed';
    case 'stale': return 'Protection information is stale';
    case 'unavailable': return 'Protection status unavailable';
  }
}
const reasons: Record<string,string> = {
  same_physical_disk:'Backup storage must be on a different physical disk.',
  repository_disk_unproven:'Backup disk independence could not be verified.',
  source_disk_unproven:'Source storage identity could not be verified.',
  insufficient_capacity:'Not enough space for a backup and full verification.',
  capacity_unavailable:'Available storage could not be determined.',
  fresh_capture_required:'A new consistent provider export is required.',
  capture_stale:'The last verified capture is older than the configured interval.',
  operation_status_stale:'The operation stopped reporting within its expected duration.',
  host_status_not_configured:'Host protection has not been configured.',
  host_status_not_reported:'No host protection operation has reported status.',
  host_status_invalid:'The host protection report could not be validated.',
  host_status_unavailable:'The host protection report could not be read.',
  repository_identity_mismatch:'The repository identity does not match the configured repository.',
  restic_exit_12:'The repository credentials were rejected.',
  manifest_mismatch:'The captured files do not match the sealed manifest.',
  restored_manifest_mismatch:'The restored export does not match the captured manifest.',
};
export function protectionReason(code: string | null): string | null {return code ? (Object.hasOwn(reasons,code) ? reasons[code] : 'The host reported a protection error. Ask a server administrator to inspect it.') : null;}
