import { GatewayClient } from './transport';
import { record } from './types';
const uuid='[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}';
const photo=new RegExp('^/api/v1/photos/assets/'+uuid+'/thumbnail(?:\\?ownerUserId='+uuid+')?$');
const mediaRef='[A-Za-z0-9_-]{16,16384}';
const mediaStream=new RegExp('^/api/v1/media/streams/'+mediaRef+'$');
const mediaOriginal=new RegExp('^/api/v1/media/items/'+mediaRef+'/download$');
const importContent=new RegExp('^/api/v1/imports/'+uuid+'/content$');
const play=new RegExp('^/api/v1/media/items/'+mediaRef+'/playback$');
const progress=new RegExp('^/api/v1/media/items/'+mediaRef+'/progress$');
const cancel=new RegExp('^/api/v1/imports/'+uuid+'/cancel$');
const pairingOffer=new RegExp('^/api/v1/pairing/offers/'+uuid+'/decision$');
function combine(session:AbortSignal,signal?:AbortSignal){return signal?AbortSignal.any([session,signal]):session;}
export function photoThumbnail(api:GatewayClient,session:AbortSignal){
  return async(path:string,signal?:AbortSignal):Promise<Blob>=>{
    if(!photo.test(path))throw new Error('Invalid photo thumbnail path.');
    const response=await api.bytes(path,2*1024*1024,combine(session,signal),30000);
    const mime=response.headers.get('content-type')?.split(';')[0].trim().toLowerCase()??'';
    if(!/^image\/(jpeg|png|webp|avif|gif)$/.test(mime)){await response.body?.cancel();throw new Error('Invalid thumbnail type.');}
    const blob=await response.blob();combine(session,signal).throwIfAborted();
    if(blob.size===0)throw new Error('Empty thumbnail.');return blob;
  };
}
export function mediaActions(api:GatewayClient,session:AbortSignal){
  return {
    // Lane 06 MediaModule explicitly authorizes this separate original route.
    // Do not advertise HLS without the qualified host transcoder lifecycle.
    supportsOriginalDownloads:true as const,
    async json(method:'POST'|'PUT',path:string,body:unknown,signal:AbortSignal,headers?:Record<string,string>):Promise<unknown>{
      const allowed=method==='POST'&&(play.test(path)||path==='/api/v1/imports'||cancel.test(path))||method==='PUT'&&progress.test(path);
      if(!allowed||Object.keys(headers??{}).some(k=>k!=='Idempotency-Key'))throw new Error('Invalid media operation.');
      const key=headers?.['Idempotency-Key'];
      if(path==='/api/v1/imports'&&!key)throw new Error('Import requires an idempotency key.');
      return api.mutate(method,path,record(body),combine(session,signal),key);
    },
    async fetch(path:string,signal:AbortSignal):Promise<Response>{
      if(!mediaStream.test(path)&&!importContent.test(path)&&!mediaOriginal.test(path))throw new Error('Invalid media byte path.');
      return api.bytes(path,128*1024*1024,combine(session,signal));
    }
  };
}
export function pairingWriter(api:GatewayClient,session:AbortSignal){
  return {
    get:(path:string,signal?:AbortSignal)=>api.get(path,combine(session,signal)),
    async post(path:string,body:unknown,options:{signal?:AbortSignal;idempotencyKey?:string}):Promise<unknown>{
      const signal=combine(session,options.signal);
      if(path==='/api/v1/pairing/offers'){
        if(!options.idempotencyKey)throw new Error('Pairing offer requires an idempotency key.');
        return api.mutate('POST',path,record(body),signal,options.idempotencyKey);
      }
      if(!pairingOffer.test(path)||options.idempotencyKey!==undefined)throw new Error('Invalid pairing operation.');
      await api.postNoContent(path,record(body),signal);return null;
    }
  };
}
);
const importContent=new RegExp('^/api/v1/imports/'+uuid+'/content$');
const play=new RegExp('^/api/v1/media/items/'+mediaRef+'/playback$');
const progress=new RegExp('^/api/v1/media/items/'+mediaRef+'/progress$');
const cancel=new RegExp('^/api/v1/imports/'+uuid+'/cancel$');
const pairingOffer=new RegExp('^/api/v1/pairing/offers/'+uuid+'/decision$');
function combine(session:AbortSignal,signal?:AbortSignal){return signal?AbortSignal.any([session,signal]):session;}
export function photoThumbnail(api:GatewayClient,session:AbortSignal){
  return async(path:string,signal?:AbortSignal):Promise<Blob>=>{
    if(!photo.test(path))throw new Error('Invalid photo thumbnail path.');
    const response=await api.bytes(path,2*1024*1024,combine(session,signal),30000);
    const mime=response.headers.get('content-type')?.split(';')[0].trim().toLowerCase()??'';
    if(!/^image\/(jpeg|png|webp|avif|gif)$/.test(mime)){await response.body?.cancel();throw new Error('Invalid thumbnail type.');}
    const blob=await response.blob();combine(session,signal).throwIfAborted();
    if(blob.size===0)throw new Error('Empty thumbnail.');return blob;
  };
}
export function mediaActions(api:GatewayClient,session:AbortSignal){
  return {
    async json(method:'POST'|'PUT',path:string,body:unknown,signal:AbortSignal,headers?:Record<string,string>):Promise<unknown>{
      const allowed=method==='POST'&&(play.test(path)||path==='/api/v1/imports'||cancel.test(path))||method==='PUT'&&progress.test(path);
      if(!allowed||Object.keys(headers??{}).some(k=>k!=='Idempotency-Key'))throw new Error('Invalid media operation.');
      const key=headers?.['Idempotency-Key'];
      if(path==='/api/v1/imports'&&!key)throw new Error('Import requires an idempotency key.');
      return api.mutate(method,path,record(body),combine(session,signal),key);
    },
    async fetch(path:string,signal:AbortSignal):Promise<Response>{
      if(!mediaStream.test(path)&&!importContent.test(path))throw new Error('Invalid media byte path.');
      return api.bytes(path,128*1024*1024,combine(session,signal));
    }
  };
}
export function pairingWriter(api:GatewayClient,session:AbortSignal){
  return {
    get:(path:string,signal?:AbortSignal)=>api.get(path,combine(session,signal)),
    async post(path:string,body:unknown,options:{signal?:AbortSignal;idempotencyKey?:string}):Promise<unknown>{
      const signal=combine(session,options.signal);
      if(path==='/api/v1/pairing/offers'){
        if(!options.idempotencyKey)throw new Error('Pairing offer requires an idempotency key.');
        return api.mutate('POST',path,record(body),signal,options.idempotencyKey);
      }
      if(!pairingOffer.test(path)||options.idempotencyKey!==undefined)throw new Error('Invalid pairing operation.');
      await api.postNoContent(path,record(body),signal);return null;
    }
  };
}
