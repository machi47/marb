import 'dart:io';
import 'package:flutter/services.dart';
import 'drive_transfer.dart';

abstract interface class NativeDocuments {
  bool get supported;
  Future<DriveStage?> pickUpload();
  Future<DriveStage> allocateDownload(String name,int size);
  Future<bool> chooseDestination(DriveStage stage);
  Future<void> finishExport(DriveStage stage);
  Future<void> discard(DriveStage stage);
  Future<void> cancelPending();
}
/// Android Storage Access Framework. Only the app-owned bridge may resolve
/// the opaque stage IDs; no general file access or persistent URI grant.
class AndroidDocuments implements NativeDocuments {
  AndroidDocuments({MethodChannel? channel,bool? supported})
    :_channel=channel??const MethodChannel('dev.marb/documents'),supported=supported??Platform.isAndroid;
  final MethodChannel _channel;
  @override final bool supported;
  @override Future<DriveStage?> pickUpload()async{
    final raw=await _channel.invokeMethod<Object?>('pickUpload');
    if(raw==null)return null;
    return DriveStage.fromPlatform(raw,upload:true);
  }
  @override Future<DriveStage> allocateDownload(String name,int size)async=>
    DriveStage.fromPlatform(await _channel.invokeMethod<Object?>('allocateDownload',{'name':name,'size':size}),upload:false);
  @override Future<bool> chooseDestination(DriveStage stage)async=>
    await _channel.invokeMethod<bool>('chooseDestination',{'id':stage.id})??false;
  @override Future<void> finishExport(DriveStage stage)=>_channel.invokeMethod<void>('finishExport',{'id':stage.id});
  @override Future<void> discard(DriveStage stage)=>_channel.invokeMethod<void>('discard',{'id':stage.id});
  @override Future<void> cancelPending()=>_channel.invokeMethod<void>('cancelPending');
}
