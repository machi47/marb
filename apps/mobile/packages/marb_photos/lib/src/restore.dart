import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter/services.dart';
import 'package:marb_api/marb_api.dart';
import 'package:uuid/uuid.dart';
import 'gateway.dart';

class PhotoRestoreReceipt {
  const PhotoRestoreReceipt(this.name,this.size,this.sha256);
  final String name,sha256;
  final int size;
}

/// User-initiated Android 10+ original restore, not a device deletion operation.
/// Download through the shell's pinned, authenticated session. No provider credentials.
class PhotoRestore {
  PhotoRestore(this.context,{required this.isCurrent});
  final MarbFeatureContext context;
  final bool Function() isCurrent;
  static const _channel=MethodChannel('marb/photos/platform');
  static const maxBytes=10*1024*1024*1024;
  static const _rangeSize=16*1024*1024;
  bool _cancelled=false,_running=false;
  String? _id;
  static Future<bool> supported()async=>
      Platform.isAndroid&&(await _channel.invokeMethod<bool>('supportsRestore')==true);
  void _check(){
    if(_cancelled||!isCurrent()||!context.api.supportsTransfers)
      throw StateError('Restore session is no longer active.');
  }
  Future<void> cancel()async{
    _cancelled=true;
    final id=_id;
    if(id!=null){try{await _channel.invokeMethod<void>('cancelRestore',{'requestId':id});}catch(_){}}
  }
  Future<PhotoRestoreReceipt> save(PhotoAsset asset,{String? ownerUserId,void Function(int,int)? progress})async{
    if(_running||asset.size<=0||asset.size>maxBytes||!await supported())
      throw UnsupportedError('Verified gallery restore is unavailable.');
    final id=const Uuid().v4();
    final path='/api/v1/photos/assets/${photoId(asset.id)}/original'
        '${ownerUserId==null?'':'?ownerUserId=${photoId(ownerUserId)}'}';
    final hash=photoHash(asset.hash),tag='"sha256-$hash"';
    _check();_id=id;_running=true;
    RandomAccessFile? writer;
    try{
      final target=await _channel.invokeMethod<String>('allocateRestore',{'requestId':id,'size':asset.size});
      if(target==null||target.isEmpty)throw const FormatException('Restore stage unavailable.');
      final file=File(target);
      final opened=await file.open(mode:FileMode.write);writer=opened;
      var total=0;
      final deadline=DateTime.now().add(const Duration(minutes:45));
      while(total<asset.size){
        _check();
        if(DateTime.now().isAfter(deadline))throw StateError('Restore exceeded its time budget.');
        final ranged=asset.size>_rangeSize;
        final start=total,remaining=asset.size-start;
        final count=ranged&&remaining>_rangeSize?_rangeSize:remaining;
        final end=start+count-1;
        var received=0,headersSeen=false;
        final receipt=await context.api.download(path,maxBytes:count,
          rangeStart:ranged?start:null,rangeEnd:ranged?end:null,ifMatch:tag,
          deadline:const Duration(minutes:2),
          onHeaders:(meta){
            _check();
            final mime=meta.contentType.split(';').first.trim().toLowerCase();
            if(headersSeen||meta.status!=(ranged?206:200)||meta.length!=count||meta.etag!=tag||
                meta.contentRange!=(ranged?'bytes $start-$end/${asset.size}':null)||
                (mime!=asset.mimeType.toLowerCase()&&mime!='application/octet-stream'))
              throw const FormatException('Original response differs from catalog.');
            headersSeen=true;
          },onChunk:(chunk)async{
            _check();
            if(!headersSeen||chunk.length>count-received)throw const FormatException('Original length exceeded.');
            await opened.writeFrom(chunk);received+=chunk.length;progress?.call(start+received,asset.size);
          });
        if(!headersSeen||receipt.bytes!=count||received!=count)
          throw const FormatException('Incomplete original range.');
        total+=count;
      }
      await opened.flush();await opened.close();writer=null;
      final actual=await sha256.bind(file.openRead().map((bytes){_check();return bytes;})).single;
      if(await file.length()!=asset.size||actual.toString()!=hash)
        throw const FormatException('Original checksum verification failed.');
      _check();
      final receipt=await _channel.invokeMapMethod<String,dynamic>('publishRestore',{
        'requestId':id,'name':asset.name,'mimeType':asset.mimeType,'size':asset.size,
        'sha256':hash,'capturedMillis':asset.capturedAt.millisecondsSinceEpoch});
      if(receipt==null||receipt['requestId']!=id||receipt['size']!=asset.size||
          receipt['sha256']!=hash||receipt['name'] is! String)
        throw const FormatException('Gallery publication was not confirmed.');
      return PhotoRestoreReceipt(receipt['name'] as String,asset.size,hash);
    }finally{
      if(writer!=null){try{await writer.close();}catch(_){}}
      try{await _channel.invokeMethod<void>('releaseRestore',{'requestId':id});}catch(_){}
      _id=null;_running=false;
    }
  }
}
