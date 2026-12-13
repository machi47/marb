import 'dart:io';
import 'package:flutter/services.dart';
import 'package:uuid/uuid.dart';

/// Android source access is explicit and fail-closed. No MediaStore mutation API.
class AndroidOriginal {
  const AndroidOriginal(this.requestId,this.file,this.name,this.mimeType,this.size,this.modifiedSeconds,this.relativePath);
  final String requestId,name,mimeType;
  final File file;
  final int size,modifiedSeconds;
  final String? relativePath;
}
class PhotoPlatform {
  static const _channel=MethodChannel('marb/photos/platform');
  static const _uuid=Uuid();
  static Future<Directory> androidQueueDirectory() async {
    if(!Platform.isAndroid)throw UnsupportedError('Android no-backup directory unavailable');
    final path=await _channel.invokeMethod<String>('queueDirectory');
    if(path==null||path.isEmpty)throw const FormatException('Private queue directory unavailable');
    return Directory(path);
  }
  static Future<bool> hasOriginalAccess() async =>
      !Platform.isAndroid||await _channel.invokeMethod<bool>('hasOriginalPermission')==true;
  static Future<String> androidSourceBucket(String assetId,{required bool video}) async {
    final value=await _channel.invokeMethod<String>('sourceBucket',{'assetId':assetId,'kind':video?'video':'image'});
    if(value==null||value.isEmpty)throw const FormatException('Original bucket unavailable');
    return value;
  }
  String? _active;
  Future<AndroidOriginal> export(String assetId,{required bool video,required int maxBytes})async{
    if(!Platform.isAndroid||_active!=null)throw StateError('Original export unavailable or busy');
    final request=_uuid.v4();_active=request;
    var accepted=false;
    try{
      final raw=await _channel.invokeMapMethod<String,dynamic>('exportOriginal',{
        'requestId':request,'assetId':assetId,'kind':video?'video':'image','maxBytes':maxBytes});
      if(raw==null||raw['requestId']!=request||raw['path'] is! String||raw['size'] is! int||
          (raw['size'] as int)<=0||(raw['size'] as int)>maxBytes||raw['name'] is! String||
          raw['mimeType'] is! String||raw['modifiedSeconds'] is! int||
          (raw['relativePath']!=null&&raw['relativePath'] is! String))throw const FormatException('Invalid original snapshot receipt');
      final file=File(raw['path'] as String);
      if(await file.length()!=raw['size'])throw const FormatException('Incomplete original snapshot');
      accepted=true;
      return AndroidOriginal(request,file,raw['name'] as String,raw['mimeType'] as String,
          raw['size'] as int,raw['modifiedSeconds'] as int,raw['relativePath'] as String?);
    }finally{
      _active=null;
      if(!accepted){try{await release(request);}catch(_){}}
    }
  }
  Future<void> cancel()async{
    final request=_active;
    if(request!=null)await _channel.invokeMethod<void>('cancelExport',{'requestId':request});
  }
  Future<void> release(String requestId)async{
    await _channel.invokeMethod<void>('releaseExport',{'requestId':requestId});
  }
}
