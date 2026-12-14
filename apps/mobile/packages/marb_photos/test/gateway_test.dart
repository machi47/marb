import 'package:flutter_test/flutter_test.dart';
import 'package:marb_photos/marb_photos.dart';
void main(){
  const id='12345678-1234-1234-1234-123456789abc';
  final hash=List.filled(64,'a').join();
  Map<String,Object?> state({bool verified=false,int offset=0,String? assetId,bool cancelled=false})=>
    {'id':id,'offset':offset,'size':8,'sha256':hash,'verified':verified,'assetId':assetId,'cancelled':cancelled};
  test('accepts durable offset and matching verified receipt',(){
    expect(PhotoUploadState.fromJson(state(offset:4)).offset,4);
    expect(PhotoUploadState.fromJson(state(verified:true,offset:8,assetId:id)).verified,isTrue);
  });
  test('rejects malformed or false successful receipt',(){
    expect(()=>PhotoUploadState.fromJson(state(verified:true,offset:4,assetId:id)),throwsFormatException);
    expect(()=>PhotoUploadState.fromJson(state(verified:true,offset:8)),throwsFormatException);
    expect(()=>PhotoUploadState.fromJson(state(offset:9)),throwsFormatException);
    expect(()=>PhotoUploadState.fromJson(state(verified:true,offset:8,assetId:id,cancelled:true)),throwsFormatException);
    expect(()=>photoId('../users'),throwsFormatException);
  });
}
