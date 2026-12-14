import type {PhotoAsset,PhotoAlbum} from './photo-client.mjs';
export interface PhotoActionTransport {
  bytes(path:string,maxBytes:number,signal?:AbortSignal,deadlineMs?:number,ifMatch?:string):Promise<Response>;
  mutate(method:'PUT',path:string,body:Record<string,unknown>,signal?:AbortSignal):Promise<unknown>;
}
export const maxVerifiedOriginal:number;
export function canPreview(mime:string):boolean;
export function safePhotoName(name:unknown):string;
export function verifiedOriginal(api:PhotoActionTransport,raw:PhotoAsset,signal?:AbortSignal,ownerUserId?:string|null):Promise<Blob>;
export function setFavorite(api:PhotoActionTransport,raw:PhotoAsset,favorite:boolean,signal?:AbortSignal):Promise<PhotoAsset>;
export function albumIntent(id:string,name:string,assetIds:string[]):PhotoAlbum;
export function createAlbum(api:PhotoActionTransport,intent:PhotoAlbum,signal?:AbortSignal):Promise<PhotoAlbum>;
