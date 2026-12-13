import 'dart:async';
import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_app/drive_transfer.dart';
import 'package:marb_app/native_documents.dart';
import 'package:marb_app/native_drive.dart';

String id(int n)=>'00000000-0000-4000-8000-'+n.toString().padLeft(12,'0');
final content=[1,2,3,4,5];
Map<String,Object?> get entry=>{'id':id(4),'locator':'file-token','name':'sample.bin','directory':false,'sizeBytes':5,'etag':'"v1"'};
class FakeGateway implements MarbTransferTransport {
  int offset=0,reads=0,starts=0,finalizes=0,exports=0;
  bool closed=false,loseChunk=false,loseComplete=false,complete=false,stale=false;
  final bytes=<int>[],keys=<String?>[];
  Map<String,Object?> receipt()=>{'id':id(5),'sizeBytes':5,'receivedBytes':offset,'chunkBytes':2,
    'state':complete?'complete':'receiving','file':complete?entry:null};
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer})async{
    if(path.startsWith('/api/v1/files/item?'))return {...entry,if(stale)'etag':'"new"'};
    if(path=='/api/v1/files/uploads/'+id(5)){reads++;return receipt();}
    throw StateError('Unexpected read');
  }
  @override Future<Object?> jsonRequest(String method,String path,{required String bearer,Map<String,Object?>? body,
      String? idempotencyKey,Duration deadline=const Duration(seconds:30)})async{
    if(path=='/api/v1/files/uploads'){
      starts++;keys.add(idempotencyKey);expect(body?['sizeBytes'],5);return receipt();
    }
    if(path.endsWith('/complete')){
      finalizes++;expect(offset,5);complete=true;
      if(loseComplete){loseComplete=false;throw const MarbApiException(0,'Lost reply');}
      return receipt();
    }
    throw StateError('Unexpected mutation');
  }
  @override Future<Object?> uploadChunk(String method,String path,{required String bearer,required int offset,
      required int length,required Stream<List<int>> source,String? idempotencyKey,Duration deadline=const Duration(minutes:2)})async{
    expect(method,'PUT');expect(offset,this.offset);expect(length,lessThanOrEqualTo(2));
    final data=<int>[];await for(final chunk in source){data.addAll(chunk);}
    expect(data.length,length);bytes.addAll(data);this.offset+=length;
    if(loseChunk){loseChunk=false;throw const MarbApiException(0,'Lost reply');}
    return receipt();
  }
  @override Future<MarbDownloadReceipt> download(String path,{required String bearer,required int maxBytes,
      required FutureOr<void> Function(MarbDownloadMetadata) onHeaders,required FutureOr<void> Function(List<int>) onChunk,
      int? rangeStart,int? rangeEnd,String? ifMatch,Duration deadline=const Duration(minutes:2)})async{
    expect(path,'/api/v1/files/content?locator=file-token');expect(ifMatch,'"v1"');expect(maxBytes,5);
    final meta=MarbDownloadMetadata(200,5,'application/octet-stream',stale?'"new"':'"v1"',null);
    await onHeaders(meta);await onChunk([1,2]);await onChunk([3,4,5]);return MarbDownloadReceipt(meta,5);
  }
  @override void close(){closed=true;}
}
MarbFeatureContext context(FakeGateway transport,{int user=1})=>MarbFeatureContext(
  api:MarbApi.withTransport(origin:Uri.parse('https://example.test'),transport:transport,bearer:'test'),
  serverId:id(3),userId:id(user));
class FakeDocuments implements NativeDocuments {
  FakeDocuments(this.dir,this.source);
  final Directory dir;
  final DriveStage source;
  Completer<DriveStage?>? picker;
  final discarded=<String>[];
  int exports=0;
  @override bool get supported=>true;
  @override Future<DriveStage?> pickUpload()async=>picker==null?source:await picker!.future;
  @override Future<DriveStage> allocateDownload(String name,int size)async{
    final file=File('${dir.path}/export');await file.create();
    return DriveStage(id:id(9),path:file.path,name:name,size:size);
  }
  @override Future<bool> chooseDestination(DriveStage stage)async=>true;
  @override Future<void> finishExport(DriveStage stage)async{
    expect(await File(stage.path).readAsBytes(),content);exports++;
  }
  @override Future<void> discard(DriveStage stage)async{discarded.add(stage.id);}
  @override Future<void> cancelPending()async{}
}
void main(){
  late Directory directory;
  late DriveStage stage;
  setUp(()async{
    directory=await Directory.systemTemp.createTemp('marb-drive-test-');
    final file=File('${directory.path}/source');await file.writeAsBytes(content);
    stage=DriveStage(id:id(8),path:file.path,name:'sample.bin',size:5,sha256:List.filled(64,'a').join());
  });
  tearDown(()async{await directory.delete(recursive:true);});
  test('native upload reconciles lost chunk and completion replies from authoritative status',()async{
    final transport=FakeGateway()..loseChunk=true..loseComplete=true;
    final c=context(transport);addTearDown(c.api.close);final progress=<int>[];
    final result=await NativeDriveTransfer(c.api).upload(stage,null,'stable-key',check:(){},progress:(n,_)=>progress.add(n));
    expect(result.id,id(4));expect(transport.bytes,content);expect(transport.reads,2);
    expect(transport.keys,['stable-key']);expect(progress.last,5);
  });
  test('download refuses changed version before writing any payload',()async{
    final transport=FakeGateway()..stale=true;final c=context(transport);addTearDown(c.api.close);
    final docs=FakeDocuments(directory,stage),output=await docs.allocateDownload('sample.bin',5);
    await expectLater(NativeDriveTransfer(c.api).download(DriveEntry.fromJson(entry),output,check:(){},progress:(_,__){}),throwsA(isA<MarbApiException>()));
    expect(await File(output.path).length(),0);
  });
  test('platform receipt accepts codec map keys only after typed validation',(){
    final raw=<Object?,Object?>{'id':id(8),'path':stage.path,'name':'sample.bin','size':5,'sha256':stage.sha256};
    expect(DriveStage.fromPlatform(raw,upload:true).size,5);
    expect(()=>DriveStage.fromPlatform({...raw,1:'wrong key'},upload:true),throwsFormatException);
    expect(()=>DriveStage.fromPlatform({...raw,'name':'../bad'},upload:true),throwsFormatException);
  });
  test('picker never uploads until same verified account explicitly resumes',()async{
    final docs=FakeDocuments(directory,stage),drive=NativeDriveCoordinator(docs);addTearDown(drive.dispose);
    final old=FakeGateway(),c=context(old),wrong=context(FakeGateway(),user:2);
    await drive.pick(c,null,(){});expect(drive.phase,DrivePhase.uploadReady);expect(old.starts,0);
    c.api.close();await drive.resumeUpload(c);await drive.resumeUpload(wrong);expect(old.starts,0);
    expect(drive.filename(wrong),isNull);
    final fresh=FakeGateway(),replacement=context(fresh);addTearDown(replacement.api.close);
    await drive.resumeUpload(replacement);expect(fresh.bytes,content);expect(drive.phase,DrivePhase.idle);expect(drive.message,contains('verified'));wrong.api.close();
  });
  test('background picker retains no active transport and late cancelled result is discarded',()async{
    final docs=FakeDocuments(directory,stage)..picker=Completer<DriveStage?>();
    final drive=NativeDriveCoordinator(docs);addTearDown(drive.dispose);
    final transport=FakeGateway(),c=context(transport);
    final pending=drive.pick(c,null,(){});drive.onBackground();c.api.close();
    expect(drive.externalPickerActive,isTrue);drive.clear();docs.picker!.complete(stage);await pending;
    expect(drive.hasTransfer,isFalse);expect(docs.discarded,[stage.id]);expect(transport.starts,0);
  });
  test('export needs fresh same-scope permission and exact version after choosing destination',()async{
    final docs=FakeDocuments(directory,stage),drive=NativeDriveCoordinator(docs);addTearDown(drive.dispose);
    final c=context(FakeGateway());await drive.download(c,DriveEntry.fromJson(entry),(){});
    expect(drive.phase,DrivePhase.exportReady);await drive.chooseDestination(c);expect(drive.phase,DrivePhase.destinationReady);
    c.api.close();await drive.export(c);expect(docs.exports,0);
    final wrong=context(FakeGateway(),user:2);await drive.export(wrong);expect(docs.exports,0);wrong.api.close();
    final correct=context(FakeGateway());await drive.export(correct);expect(docs.exports,1);expect(drive.phase,DrivePhase.idle);correct.api.close();
  });
  test('export refuses stale version and never writes user document',()async{
    final docs=FakeDocuments(directory,stage),drive=NativeDriveCoordinator(docs);addTearDown(drive.dispose);
    final c=context(FakeGateway());await drive.download(c,DriveEntry.fromJson(entry),(){});await drive.chooseDestination(c);c.api.close();
    final fresh=context(FakeGateway()..stale=true);await drive.export(fresh);expect(docs.exports,0);expect(drive.hasTransfer,isFalse);fresh.api.close();
  });
}
