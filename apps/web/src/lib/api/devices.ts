import { record, type FeatureContext } from './types';
import { GatewayClient } from './transport';
export interface DeviceInfo {deviceId:string;userId:string;displayName:string;createdAt:string;revokedAt:string|null}
const uuid=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
function time(value:unknown):string{
  if(typeof value!=='string'||!/(?:Z|[+-]\d\d:\d\d)$/.test(value)||!Number.isFinite(Date.parse(value)))throw Error('Invalid device timestamp');
  return value;
}
export function decodeDevices(raw:unknown,userId:string):DeviceInfo[]{
  if(!Array.isArray(raw)||raw.length>1000||!uuid.test(userId))throw Error('Invalid devices response');
  const ids=new Set<string>();
  return raw.map(item=>{
    const v=record(item),deviceId=v.deviceId,displayName=v.displayName;
    if(typeof deviceId!=='string'||!uuid.test(deviceId)||ids.has(deviceId.toLowerCase())||
      v.userId!==userId||typeof displayName!=='string'||!displayName.trim()||displayName.length>100||/[\x00-\x1f\x7f]/.test(displayName))throw Error('Invalid device response');
    ids.add(deviceId.toLowerCase());
    const createdAt=time(v.createdAt),revokedAt=v.revokedAt==null?null:time(v.revokedAt);
    if(revokedAt!==null&&Date.parse(revokedAt)<Date.parse(createdAt))throw Error('Invalid device lifetime');
    return {deviceId,userId,displayName,createdAt,revokedAt};
  });
}
export class DeviceAdmin {
  constructor(private readonly context:FeatureContext,private readonly api:GatewayClient,private readonly key=()=>crypto.randomUUID()){}
  async list(signal:AbortSignal):Promise<DeviceInfo[]>{
    const active=AbortSignal.any([signal,this.context.signal]);active.throwIfAborted();
    const devices=decodeDevices(await this.api.get('/api/v1/devices',active),this.context.userId);
    active.throwIfAborted();return devices;
  }
  async revoke(device:DeviceInfo,signal:AbortSignal):Promise<void>{
    if(device.userId!==this.context.userId||!uuid.test(device.deviceId)||device.revokedAt!==null)throw Error('Invalid device selection');
    const active=AbortSignal.any([signal,this.context.signal]);active.throwIfAborted();
    await this.api.deleteNoContent('/api/v1/devices/'+device.deviceId,active,this.key());
    active.throwIfAborted();
  }
}
