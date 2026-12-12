export interface PhotoAsset {id:string;name:string;mimeType:string;size:number;sha256:string;favorite:boolean;capturedAt:string;motionVideoAssetId:string|null}
export interface PhotoAlbum {id:string;name:string;assetIds:string[]}
export interface PhotoPage {items:PhotoAsset[];nextCursor:string|null}
export interface PhotoFilters {cursor?:string|null;query?:string;favorite?:boolean;albumId?:string|null}
export interface PhotoReader {get(path:string,signal?:AbortSignal):Promise<unknown>}
export type ThumbnailLoader=(path:string,signal?:AbortSignal)=>Promise<Blob>;
export function photoId(value:unknown):string;
export function decodePhoto(raw:unknown):PhotoAsset;
export function decodePhotoPage(raw:unknown):PhotoPage;
export function decodeAlbums(raw:unknown):PhotoAlbum[];
export function assetsPath(filters?:PhotoFilters):string;
export function assetPath(id:string,variant?:'thumbnail'|'playback'|'original'|null,ownerUserId?:string|null):string;
export function loadPhotos(api:PhotoReader,filters?:PhotoFilters,signal?:AbortSignal):Promise<PhotoPage>;
export function loadAlbums(api:PhotoReader,signal?:AbortSignal):Promise<PhotoAlbum[]>;
export function loadThumbnail(loader:ThumbnailLoader,id:string,signal?:AbortSignal,ownerUserId?:string|null):Promise<Blob>;
