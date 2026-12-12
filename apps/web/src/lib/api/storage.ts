import { record } from './types';
export type StorageScope = 'PrivateUser' | 'HouseholdLibrary';
export interface OwnerScope { householdId: string; kind: StorageScope; scopeId: string }
export interface StorageSummary {
  scope: OwnerScope; assetCount: number; logicalBytes: number; enforcementAvailable: boolean;
  quota: null | { limitBytes: number | null; originalBytes: number; derivativeBytes: number; temporaryBytes: number; reservedBytes: number; physicalFreeBytes: number | null; enforcementAvailable: boolean };
}
function count(v: unknown): number {
  if (typeof v !== 'number' || !Number.isSafeInteger(v) || v < 0) throw new Error('Invalid or unrepresentable byte/count value');
  return v;
}
function nullableCount(v: unknown): number | null { return v === null ? null : count(v); }
function id(v: unknown): string {
  if (typeof v !== 'string' || !v.trim()) throw new Error('Invalid scope');
  return v;
}
function flag(v: unknown): boolean {
  if (typeof v !== 'boolean') throw new Error('Invalid enforcement flag');
  return v;
}
function scope(v: unknown): OwnerScope {
  const s = record(v);
  if (s.kind !== 'PrivateUser' && s.kind !== 'HouseholdLibrary') throw new Error('Unexpected storage scope');
  const result = {kind:s.kind, householdId:id(s.householdId), scopeId:id(s.scopeId)} as OwnerScope;
  if (result.kind === 'HouseholdLibrary' && result.scopeId !== result.householdId) throw new Error('Invalid household scope');
  return result;
}
export function decodeStorage(raw: unknown, expected: StorageScope): StorageSummary {
  const v = record(raw), s = scope(v.scope), catalog = record(v.catalog);
  if (s.kind !== expected) throw new Error('Unexpected storage scope');
  let quota: StorageSummary['quota'] = null;
  if (v.quota !== null) {
    const q = record(v.quota), qs = scope(q.scope);
    if (qs.kind !== s.kind || qs.scopeId !== s.scopeId || qs.householdId !== s.householdId) throw new Error('Quota scope mismatch');
    quota = {limitBytes:nullableCount(q.limitBytes),originalBytes:count(q.originalBytes),derivativeBytes:count(q.derivativeBytes),temporaryBytes:count(q.temporaryBytes),reservedBytes:count(q.reservedBytes),physicalFreeBytes:nullableCount(q.physicalFreeBytes),enforcementAvailable:flag(q.enforcementAvailable)};
  }
  const enforcementAvailable = flag(v.enforcementAvailable);
  if (enforcementAvailable !== (quota?.enforcementAvailable ?? false)) throw new Error('Inconsistent quota enforcement');
  return {scope:s, assetCount:count(catalog.assetCount), logicalBytes:count(catalog.logicalBytes), enforcementAvailable, quota};
}
export function formatBytes(bytes: number): string {
  const units = ['B','KiB','MiB','GiB','TiB','PiB'];
  let index=0, value=bytes;
  while (value >= 1024 && index < units.length-1) { value /= 1024; index++; }
  return new Intl.NumberFormat(undefined,{maximumFractionDigits:index ? 1 : 0}).format(value)+' '+units[index];
}
