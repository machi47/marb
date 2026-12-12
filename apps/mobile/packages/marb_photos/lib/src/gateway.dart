import 'dart:convert';
import 'dart:typed_data';
import 'package:marb_api/marb_api.dart';

final _uuid = RegExp(r'^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$');
final _digest = RegExp(r'^[0-9a-f]{64}$');
String photoId(Object? value) {
  if (value is! String || !_uuid.hasMatch(value)) throw const FormatException('Invalid photo ID');
  return value.toLowerCase();
}
String photoHash(Object? value) {
  if (value is! String || !_digest.hasMatch(value)) throw const FormatException('Invalid photo digest');
  return value;
}
int _integer(Object? value) {
  if (value is! int || value < 0) throw const FormatException('Invalid byte count');
  return value;
}
bool _bool(Object? value) {
  if (value is! bool) throw const FormatException('Invalid photo status');
  return value;
}
class PhotoUploadState {
  PhotoUploadState.fromJson(Object? raw) {
    final j = jsonObject(raw);
    id = photoId(j['id']);
    offset = _integer(j['offset']);
    size = _integer(j['size']);
    hash = photoHash(j['sha256']);
    verified = _bool(j['verified']);
    cancelled = _bool(j['cancelled']);
    assetId = j['assetId'] == null ? null : photoId(j['assetId']);
    if (size <= 0 || offset > size || (verified && (cancelled || offset != size || assetId == null)) ||
        (!verified && assetId != null)) throw const FormatException('Inconsistent upload state');
  }
  late final String id, hash;
  late final int offset, size;
  late final bool verified, cancelled;
  late final String? assetId;
}
class PhotoAsset {
  PhotoAsset.fromJson(Object? raw) {
    final j = jsonObject(raw);
    id = photoId(j['id']); name = requiredString(j['name']); mimeType = requiredString(j['mimeType']);
    size = _integer(j['size']); hash = photoHash(j['sha256']); favorite = _bool(j['favorite']);
    motionVideoAssetId=j['motionVideoAssetId']==null?null:photoId(j['motionVideoAssetId']);
    capturedAt = DateTime.parse(requiredString(j['capturedAt'])).toUtc();
    if (!(mimeType.startsWith('image/') || mimeType.startsWith('video/')) || size == 0) {
      throw const FormatException('Invalid photo asset');
    }
  }
  late final String id,name,mimeType,hash;
  late final int size;
  late final bool favorite;
  late final DateTime capturedAt;
  late final String? motionVideoAssetId;
}
class PhotoAlbum {
  PhotoAlbum.fromJson(Object? raw) {
    final j = jsonObject(raw);
    id = photoId(j['id']); name = requiredString(j['name']);
    if (j['assetIds'] is! List) throw const FormatException('Invalid album');
    assetIds = List.unmodifiable((j['assetIds'] as List).map(photoId));
  }
  late final String id,name;
  late final List<String> assetIds;
}
class PhotoPage {
  PhotoPage.fromJson(Object? raw) {
    final j = jsonObject(raw);
    if (j['items'] is! List) throw const FormatException('Invalid photo page');
    items = List.unmodifiable((j['items'] as List).map(PhotoAsset.fromJson));
    cursor = optionalString(j['nextCursor']);
  }
  late final List<PhotoAsset> items;
  late final String? cursor;
}
class PhotoReadApi {
  PhotoReadApi(this.context);
  final MarbFeatureContext context;
  Future<PhotoPage> list({String? cursor,String? query,String? albumId,bool favorites=false}) async {
    final params = <String,String>{'limit':'50',if(cursor!=null)'cursor':cursor,
      if(query!=null && query.isNotEmpty)'query':query,if(albumId!=null)'albumId':photoId(albumId),
      if(favorites)'favorite':'true'};
    return PhotoPage.fromJson(await context.api.get('/api/v1/photos/assets?${Uri(queryParameters:params).query}'));
  }
  Future<List<PhotoAlbum>> albums() async {
    final raw=await context.api.get('/api/v1/photos/albums');
    if(raw is! List) throw const FormatException('Invalid album list');
    return List.unmodifiable(raw.map(PhotoAlbum.fromJson));
  }
}
/// Implemented by lane 11's authenticated, cancellable gateway transport, not a second login.
/// Must apply current session TLS/identity, refuse redirects, enforce deadlines, content length,
/// bounded JSON response, safe MarbApiException status and session-close cancellation.
/// Never put bearer tokens into queue, scheduler arguments or feature configuration.
typedef AuthenticatedPhotoRequest = Future<Object?> Function(String method,String path,
    {required Map<String,String> headers,required Uint8List body,required Duration timeout});
typedef AuthenticatedThumbnail = Future<Uint8List> Function(String path);
class PhotoTransferApi {
  PhotoTransferApi(this.context,this.request);
  final MarbFeatureContext context;
  final AuthenticatedPhotoRequest request;
  static const chunkSize=4*1024*1024;
  Future<PhotoUploadState> start(String key,Map<String,Object> metadata) async =>
      PhotoUploadState.fromJson(await request('POST','/api/v1/photos/uploads',
        headers:{'Content-Type':'application/json','Idempotency-Key':photoId(key)},
        body:Uint8List.fromList(utf8.encode(jsonEncode(metadata))),timeout:const Duration(minutes:2)));
  Future<PhotoUploadState> status(String id) async =>
      PhotoUploadState.fromJson(await context.api.get('/api/v1/photos/uploads/${photoId(id)}'));
  Future<PhotoUploadState> append(String id,int offset,Uint8List data) async {
    if (offset<0 || data.isEmpty || data.length>chunkSize) throw ArgumentError('Invalid chunk');
    return PhotoUploadState.fromJson(await request('PATCH','/api/v1/photos/uploads/${photoId(id)}',
      headers:{'Content-Type':'application/octet-stream','Upload-Offset':offset.toString(),
        'Content-Length':data.length.toString()},body:data,timeout:const Duration(minutes:2)));
  }
  Future<PhotoUploadState> complete(String id) async =>
      PhotoUploadState.fromJson(await request('POST','/api/v1/photos/uploads/${photoId(id)}/complete',
        headers:{},body:Uint8List(0),timeout:const Duration(minutes:10)));
  Future<PhotoUploadState> cancel(String id) async =>
      PhotoUploadState.fromJson(await request('DELETE','/api/v1/photos/uploads/${photoId(id)}',
        headers:{},body:Uint8List(0),timeout:const Duration(minutes:2)));
  Future<PhotoAsset> favorite(String id,bool favorite) async =>
      PhotoAsset.fromJson(await request('PUT','/api/v1/photos/assets/${photoId(id)}/favorite',
        headers:{'Content-Type':'application/json'},body:Uint8List.fromList(utf8.encode(jsonEncode({'favorite':favorite}))),
        timeout:const Duration(seconds:30)));
  Future<PhotoAsset> linkMotion(String stillId,String videoId) async {
    final still=photoId(stillId),video=photoId(videoId);
    if(still==video)throw ArgumentError('Motion pair components must differ');
    final result=PhotoAsset.fromJson(await request('PUT','/api/v1/photos/assets/${still}/motion',
      headers:{'Content-Type':'application/json'},body:Uint8List.fromList(utf8.encode(jsonEncode({'videoAssetId':video}))),
      timeout:const Duration(minutes:10)));
    if(result.id!=still||result.motionVideoAssetId!=video)throw const FormatException('Motion pair was not confirmed');
    return result;
  }
  Future<PhotoAlbum> createAlbum(String id,String name,List<String> assets) async =>
      PhotoAlbum.fromJson(await request('PUT','/api/v1/photos/albums/${photoId(id)}',
        headers:{'Content-Type':'application/json'},
        body:Uint8List.fromList(utf8.encode(jsonEncode({'name':name,'assetIds':assets.map(photoId).toList()}))),
        timeout:const Duration(seconds:30)));
}
