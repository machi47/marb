import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';
import 'package:marb_api/marb_api.dart' show MarbFeatureContext, MarbDownloadMetadata, MarbDownloadReceipt;
import 'package:path_provider/path_provider.dart';
import 'contracts.dart';

/// All calls are made through the shell's authenticated and pinned transport.
/// Native decoders never receive a bearer, network URL or TLS exception.
final class MarbMediaClient {
  const MarbMediaClient(this.context);
  final MarbFeatureContext context;
  bool get available => context.api.supportsTransfers;

  Future<List<MediaLibrary>> libraries() async {
    final raw = await context.api.get('/api/v1/media/libraries');
    if (raw is! List || raw.length > 1000) throw const FormatException('Invalid media libraries');
    return raw.map((v) => MediaLibrary.fromJson(object(v))).toList(growable:false);
  }
  Future<MediaItem> details(String id) async =>
      MediaItem.fromJson(object(await context.api.get(itemPath(id))));
  Future<PlaybackPlan> play(String id) async =>
      PlaybackPlan.fromJson(object(await context.api.jsonRequest('POST', itemPath(id) + '/playback',
        body: {'startTicks':0,'hls':false,'preferHls':false})),id);
  Future<void> progress(String path,int ticks) async {
    final match=RegExp(r'^/api/v1/media/items/([A-Za-z0-9_-]{16,16384})/progress$').firstMatch(path);
    if(match==null||ticks<0)throw const FormatException('Invalid playback progress');
    await context.api.jsonRequest('PUT',path,body:{'positionTicks':ticks});
  }
  ImportJob _job(Object? raw,{String? expectedId}) {
    final json=object(raw), owner=object(json['ownerScope']);
    final job=ImportJob.fromJson(json);
    if (owner['kind']!='PrivateUser'||owner['scopeId']!=context.userId||
        (expectedId!=null&&job.id!=expectedId))throw const FormatException('Import scope mismatch');
    return job;
  }
  Future<({List<ImportJob> items,String? cursor})> imports({String? cursor}) async {
    final path='/api/v1/imports?limit=50'+(cursor==null?'':'&cursor='+Uri.encodeQueryComponent(cursor));
    final raw=object(await context.api.get(path)), items=raw['items'];
    final next=raw['nextCursor'];
    if(items is! List||items.length>50||next!=null&&(next is! String||next.length>2048))throw const FormatException('Invalid import page');
    return (items:items.map((v)=>_job(v)).toList(growable:false),cursor:next as String?);
  }
  Future<ImportJob> submit(Json body,String key) async =>
    _job(await context.api.jsonRequest('POST','/api/v1/imports',body:body,idempotencyKey:key));
  Future<ImportJob> job(String id)async=>_job(await context.api.get(jobPath(id)),expectedId:id);
  Future<ImportJob> cancel(String id)async=>
    _job(await context.api.jsonRequest('POST',jobPath(id)+'/cancel',body:{}),expectedId:id);
  Future<ImportResult> result(String id)async=>ImportResult.fromJson(object(await context.api.get(jobPath(id)+'/result')),id);

  Future<MarbDownloadReceipt> bytes(String path,{required int maxBytes,
    required FutureOr<void> Function(MarbDownloadMetadata) onHeaders,
    required FutureOr<void> Function(List<int>) onChunk,String? ifMatch,
    Duration deadline=const Duration(minutes:10),bool subtitle=false}) async {
    if (maxBytes<=0||maxBytes>8*1024*1024*1024||!available)throw StateError('Media transfer unavailable');
    final validStream=RegExp(r'^/api/v1/media/streams/[A-Za-z0-9_-]{16,16384}$').hasMatch(path);
    final validOriginal=RegExp(r'^/api/v1/media/items/[A-Za-z0-9_-]{16,16384}/download$').hasMatch(path);
    final validImport=RegExp(r'^/api/v1/imports/[a-fA-F0-9-]{36}/content$').hasMatch(path);
    if(!validStream&&!validOriginal&&!validImport)throw const FormatException('Invalid media byte route');
    int received=0;MarbDownloadMetadata? headers;
    final receipt=await context.api.download(path,maxBytes:maxBytes,ifMatch:ifMatch,deadline:deadline,
      onHeaders:(meta)async{
        final mime=meta.contentType.split(';').first.trim().toLowerCase();
        if(meta.status!=200||meta.contentRange!=null||meta.length!=null&&(meta.length!<=0||meta.length!>maxBytes)||
            (ifMatch!=null&&meta.etag!=ifMatch)||
            (subtitle?mime!='text/vtt':!isMediaMime(mime)))throw const FormatException('Invalid media transfer metadata');
        headers=meta;await onHeaders(meta);
      },onChunk:(chunk)async{
        if(headers==null||chunk.length>maxBytes-received)throw const FormatException('Media transfer exceeded bounds');
        await onChunk(chunk);received+=chunk.length;
      });
    if(headers==null||received<=0||received!=receipt.bytes||
        headers!.length!=null&&received!=headers!.length)throw const FormatException('Incomplete media transfer');
    return receipt;
  }
  Future<String> subtitle(String path)async{
    final data=BytesBuilder(copy:false);
    await bytes(streamPath(path),maxBytes:2*1024*1024,subtitle:true,
      onHeaders:(_){},onChunk:data.add,deadline:const Duration(seconds:30));
    final text=utf8.decode(data.takeBytes());
    if(!text.startsWith('WEBVTT'))throw const FormatException('Invalid WebVTT');
    return text;
  }
}

bool isMediaMime(String mime)=>mime.startsWith('video/')||mime.startsWith('audio/')||
  mime=='application/octet-stream'||mime=='application/mp4'||mime=='application/ogg';

final class ImportResult {
  final int bytes;
  final String sha256,name,path,mime,etag;
  ImportResult.fromJson(Json json,String id):
    bytes=nonnegative(json,'bytes'),sha256=requiredString(json,'sha256').toLowerCase(),
    name=requiredString(json,'fileName'),path=requiredString(json,'downloadUrl'),
    mime=requiredString(json,'kind'),etag=requiredString(json,'etag'){
    if(bytes<=0||!RegExp(r'^[a-f0-9]{64}$').hasMatch(sha256)||
      etag!='"'+sha256+'"'||path!=jobPath(id)+'/content'||
      !RegExp(r'^media\.(mp4|mkv|mp3|flac|wav|ogg)$').hasMatch(name)||
      !['video','audio'].contains(mime))throw const FormatException('Invalid import result');
  }
}

/// Private app cache only. This is staged direct playback, not progressive
/// network playback. File paths are generated, never derived from provider names.
/// One Flutter UI isolate owns this cache. Crash leftovers are swept on next use.
final class StagedMedia {
  StagedMedia._(this.file);
  final File file;
  bool _closed=false;
  Future<void> close()async{
    if(_closed)return;
    _closed=true;
    try{if(await file.exists())await file.delete();}
    finally{MediaStageStore._active.remove(file.path);}
  }
}
final class MediaStageStore {
  MediaStageStore({Future<Directory> Function()? cacheDirectory,this.maxBytes=2*1024*1024*1024})
    :_cacheDirectory=cacheDirectory??getTemporaryDirectory{
    if(maxBytes<=0||maxBytes>8*1024*1024*1024)throw ArgumentError('Invalid staging cap');
  }
  final Future<Directory> Function() _cacheDirectory;
  final int maxBytes;
  static final Set<String> _active={};
  static Future<void> _tail=Future.value();
  static final _owned=RegExp(r'^[a-f0-9]{32}\.(mp4|m4a|mp3|mkv|webm|flac|wav|ogg|bin|part)$');
  static String _name(FileSystemEntity f)=>f.uri.pathSegments.last;
  static String _ext(String mime)=>switch(mime.split(';').first.trim().toLowerCase()){
    'video/mp4'||'application/mp4'=>'mp4','audio/mp4'=>'m4a','audio/mpeg'=>'mp3',
    'video/x-matroska'=>'mkv','video/webm'=>'webm','audio/flac'||'audio/x-flac'=>'flac',
    'audio/wav'||'audio/x-wav'=>'wav','audio/ogg'||'application/ogg'=>'ogg',_=>'bin'};
  Future<T> _serial<T>(Future<T> Function() action){
    final task=_tail.then((_)=>action());
    _tail=task.then<void>((_) {},onError:(Object _,StackTrace __){});
    return task;
  }
  Future<StagedMedia> stage(MarbMediaClient client,String path,{required bool Function() live,
      void Function(int,int?)? progress})async{
    final root=await _cacheDirectory();
    final dir=Directory(root.path+Platform.pathSeparator+'marb-media-stage-v1');
    late File partial;
    late String stem;
    await _serial(()async{
      await dir.create(recursive:true);
      if(await FileSystemEntity.type(dir.path,followLinks:false)!=FileSystemEntityType.directory)throw StateError('Private cache unavailable');
      // No other app storage is traversed; active files survive parallel UI work.
      await for(final entry in dir.list(followLinks:false)){
        if(entry is File&&_owned.hasMatch(_name(entry))&&!_active.contains(entry.path))await entry.delete();
      }
      if(!live())throw StateError('Playback cancelled');
      final random=Random.secure();
      stem=List.generate(16,(_)=>random.nextInt(256).toRadixString(16).padLeft(2,'0')).join();
      partial=File(dir.path+Platform.pathSeparator+stem+'.part');
      await partial.create(exclusive:true);
      _active.add(partial.path);
    });
    RandomAccessFile? output;
    File? finalFile;
    var count=0;int? length;String? mime;
    bool success=false;
    try{
      final target=await partial.open(mode:FileMode.writeOnly);
      output=target;
      await client.bytes(streamPath(path),maxBytes:maxBytes,
        onHeaders:(meta){if(!live())throw StateError('Playback cancelled');length=meta.length;mime=meta.contentType;},
        onChunk:(chunk)async{
          if(!live())throw StateError('Playback cancelled');
          await target.writeFrom(chunk);count+=chunk.length;progress?.call(count,length);
        });
      if(!live()||count==0||mime==null)throw StateError('Playback cancelled');
      await target.flush();await target.close();output=null;
      await _serial(()async{
        if(!live())throw StateError('Playback cancelled');
        final dest=dir.path+Platform.pathSeparator+stem+'.'+_ext(mime!);
        if(await FileSystemEntity.type(dest,followLinks:false)!=FileSystemEntityType.notFound)throw StateError('Stage collision');
        finalFile=await partial.rename(dest);
        _active.remove(partial.path);_active.add(dest);
      });
      if(!live())throw StateError('Playback cancelled');
      success=true;return StagedMedia._(finalFile!);
    }finally{
      await output?.close();
      if(!success){
        try{if(await partial.exists())await partial.delete();if(finalFile!=null&&await finalFile!.exists())await finalFile!.delete();}
        finally{_active.remove(partial.path);if(finalFile!=null)_active.remove(finalFile!.path);}
      }
    }
  }
}
