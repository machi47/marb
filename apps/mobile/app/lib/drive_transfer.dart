import 'dart:io';
import 'dart:math';
import 'package:marb_api/marb_api.dart';

/// Lane 05 API.md at 2fa75393a620ecdc1fcb008a26ec8366b2db4332.
/// Transfer receipts validate the fields needed by the shell, not provider IDs.
const nativeDriveLimit=2*1024*1024*1024;
const nativeDriveChunk=4*1024*1024;
const _phases={'starting','receiving','staged','charging','charged','published','catalogued','complete','cancelling','cancelled'};
const _finalizable={'receiving','staged','charging','charged','published','catalogued'};
final _strong=RegExp(r'^"[!#-~]{1,510}"$');
final _hash=RegExp(r'^[a-f0-9]{64}$');
String driveName(String name){
  if(name.isEmpty||name.length>255||name=='.'||name=='..'||RegExp(r'[\\/\x00-\x1f\x7f]').hasMatch(name))throw const FormatException('Invalid filename');
  return name;
}
String? driveLocator(String? locator){
  if(locator!=null&&(locator.isEmpty||locator.length>16384||RegExp(r'[\x00-\x20\x7f]').hasMatch(locator)))throw const FormatException('Invalid file locator');
  return locator;
}
String driveTag(String? tag){
  if(tag==null||!_strong.hasMatch(tag))throw const MarbApiException(409,'Refresh the file listing to get its current version.');
  return tag;
}
String driveKey(){
  final random=Random.secure();
  return List.generate(32,(_)=>random.nextInt(256).toRadixString(16).padLeft(2,'0')).join();
}
class DriveEntry {
  const DriveEntry({required this.id,required this.locator,required this.name,required this.directory,required this.size,required this.etag});
  final String id,locator,name;
  final bool directory;
  final int? size;
  final String? etag;
  factory DriveEntry.fromJson(Object? raw){
    final v=jsonObject(raw),directory=boolField(v['directory']),size=optionalCount(v['sizeBytes']);
    if(!directory&&size==null)throw const FormatException('Missing file size');
    return DriveEntry(id:canonicalUuid(v['id']),locator:driveLocator(requiredString(v['locator']))!,
      name:driveName(requiredString(v['name'])),directory:directory,size:size,etag:optionalString(v['etag']));
  }
}
class DriveStage {
  const DriveStage({required this.id,required this.path,required this.name,required this.size,this.sha256});
  final String id,path,name;
  final int size;
  final String? sha256;
  factory DriveStage.fromPlatform(Object? raw,{required bool upload}){
    if(raw is! Map||raw.keys.any((k)=>k is! String))throw const FormatException('Invalid private staging receipt');
    final v=Map<String,Object?>.from(raw),size=byteCount(v['size']),digest=optionalString(v['sha256']);
    if(size>nativeDriveLimit||(upload&&(digest==null||!_hash.hasMatch(digest))))throw const FormatException('Invalid private staging receipt');
    return DriveStage(id:canonicalUuid(v['id']),path:requiredString(v['path']),name:driveName(requiredString(v['name'])),size:size,sha256:digest);
  }
  @override String toString()=>'DriveStage [redacted]';
}
class DriveUploadReceipt {
  const DriveUploadReceipt(this.id,this.received,this.chunk,this.state,this.file);
  final String id,state;
  final int received,chunk;
  final DriveEntry? file;
  factory DriveUploadReceipt.decode(Object? raw,DriveStage source,{String? expectedId}){
    final v=jsonObject(raw),id=canonicalUuid(v['id']),state=requiredString(v['state']);
    final received=byteCount(v['receivedBytes']),chunk=byteCount(v['chunkBytes']);
    if((expectedId!=null&&id!=expectedId)||!_phases.contains(state)||byteCount(v['sizeBytes'])!=source.size||
        received>source.size||chunk<1||chunk>8*1024*1024)throw const FormatException('Invalid upload status');
    final file=v['file']==null?null:DriveEntry.fromJson(v['file']);
    if(state=='complete'&&(received!=source.size||file==null||file.directory||file.size!=source.size||file.name!=source.name)){
      throw const FormatException('Invalid verified upload receipt');
    }
    return DriveUploadReceipt(id,received,chunk,state,file);
  }
}
class NativeDriveTransfer {
  const NativeDriveTransfer(this.api);
  final MarbApi api;
  static bool _uncertain(Object e)=>e is MarbApiException&&{0,408,409,429,500,502,503,504}.contains(e.status);
  void _active(void Function() check){
    check();
    if(!api.supportsTransfers)throw const MarbApiException(401,'Reconnect the same account to continue.');
  }
  Future<void> mkdir(String? folder,String name)async{
    final valid=driveName(name);
    final entry=DriveEntry.fromJson(await api.jsonRequest('POST','/api/v1/files/folders',
      body:{'folder':driveLocator(folder),'name':valid},idempotencyKey:driveKey()));
    if(!entry.directory||entry.name!=valid)throw const FormatException('Invalid folder receipt');
  }
  Future<void> rename(DriveEntry entry,String? folder,String name)async{
    if(entry.directory)throw const FormatException('Folder rename is not exposed by this client.');
    final valid=driveName(name);
    final result=DriveEntry.fromJson(await api.jsonRequest('POST','/api/v1/files/move',
      body:{'locator':driveLocator(entry.locator),'folder':driveLocator(folder),'name':valid,'etag':driveTag(entry.etag)},idempotencyKey:driveKey()));
    if(result.directory||result.name!=valid||result.size!=entry.size)throw const FormatException('Invalid rename receipt');
  }
  Future<DriveEntry> upload(DriveStage stage,String? folder,String key,{
      required void Function() check,required void Function(int,int) progress})async{
    _active(check);
    if(stage.size<0||stage.size>nativeDriveLimit||stage.sha256==null||!_hash.hasMatch(stage.sha256!))throw const FormatException('Invalid source');
    final source=File(stage.path);
    if(await source.length()!=stage.size)throw const FormatException('Staged source changed');
    _active(check);
    var current=DriveUploadReceipt.decode(await api.jsonRequest('POST','/api/v1/files/uploads',
      body:{'folder':driveLocator(folder),'name':driveName(stage.name),'sizeBytes':stage.size,'sha256':stage.sha256},idempotencyKey:key),stage);
    final id=current.id,path='/api/v1/files/uploads/$id';
    Future<DriveUploadReceipt> status()async=>DriveUploadReceipt.decode(await api.get(path),stage,expectedId:id);
    void report(){_active(check);progress(current.received,stage.size);}
    report();
    while(current.received<stage.size){
      _active(check);
      if(current.state!='receiving')throw const MarbApiException(409,'The upload is not accepting bytes.');
      final start=current.received;
      final end=min(stage.size,start+min(nativeDriveChunk,current.chunk)).toInt();
      bool advanced=false;
      for(var attempt=0;attempt<2;attempt++){
        _active(check);
        try{
          current=DriveUploadReceipt.decode(await api.uploadChunk('PUT',path,offset:start,length:end-start,
            source:_boundedSource(source,start,end,check),deadline:const Duration(minutes:2)),stage,expectedId:id);
        }catch(e){
          _active(check);
          if(!_uncertain(e))rethrow;
          current=await status();
        }
        if(current.received==end){advanced=true;break;}
        if(current.received!=start||current.state!='receiving')throw const MarbApiException(409,'The durable upload offset changed.');
      }
      if(!advanced)throw const MarbApiException(0,'Upload paused. Resume with the same staged file.');
      report();
    }
    if(current.state!='complete'){
      if(!_finalizable.contains(current.state))throw const MarbApiException(409,'The upload cannot be finalized.');
      try{
        current=DriveUploadReceipt.decode(await api.jsonRequest('POST','$path/complete',
          deadline:const Duration(minutes:10)),stage,expectedId:id);
      }catch(e){
        _active(check);
        if(!_uncertain(e))rethrow;
        current=await status();
      }
    }
    _active(check);
    if(current.state!='complete'||current.file==null)throw const MarbApiException(0,'Verification not confirmed. Resume to reconcile this upload.');
    report();
    return current.file!;
  }
  Stream<List<int>> _boundedSource(File file,int start,int end,void Function() check)async*{
    var total=0;
    await for(final chunk in file.openRead(start,end)){
      _active(check);
      for(var i=0;i<chunk.length;i+=1024*1024){
        final next=min(chunk.length,i+1024*1024);
        total+=next-i;
        if(total>end-start)throw const FormatException('Source length changed');
        yield chunk.sublist(i,next);
      }
    }
    if(total!=end-start)throw const FormatException('Incomplete staged source');
  }
  String _itemPath(DriveEntry entry,String endpoint)=>Uri(path:'/api/v1/files/$endpoint',queryParameters:{'locator':driveLocator(entry.locator)!}).toString();
  Future<void> revalidate(DriveEntry entry)async{
    final actual=DriveEntry.fromJson(await api.get(_itemPath(entry,'item')));
    if(actual.id!=entry.id||actual.directory||actual.size!=entry.size||actual.name!=entry.name||actual.etag!=driveTag(entry.etag)){
      throw const MarbApiException(409,'The server file changed. Download its current version again.');
    }
  }
  Future<void> download(DriveEntry entry,DriveStage stage,{
      required void Function() check,required void Function(int,int) progress})async{
    final expected=entry.size,etag=driveTag(entry.etag);
    if(entry.directory||expected==null||expected<0||expected>nativeDriveLimit||stage.size!=expected)throw const FormatException('Invalid download bounds');
    _active(check);
    final output=await File(stage.path).open(mode:FileMode.write);
    var written=0;
    try{
      final receipt=await api.download(_itemPath(entry,'content'),maxBytes:max(1,expected),ifMatch:etag,
        onHeaders:(meta){
          _active(check);
          if(meta.status!=200||meta.etag!=etag||(meta.length!=null&&meta.length!=expected))throw const MarbApiException(409,'The server file version changed.');
        },onChunk:(chunk)async{
          _active(check);
          if(written+chunk.length>expected)throw const FormatException('Download exceeded expected length');
          await output.writeFrom(chunk);written+=chunk.length;
          _active(check);progress(written,expected);
        },deadline:const Duration(minutes:10));
      _active(check);
      if(receipt.bytes!=expected||written!=expected)throw const FormatException('Incomplete file download');
      await output.flush();
      _active(check);
    }finally{await output.close();}
  }
}
