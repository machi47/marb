import 'dart:async';
import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_media/marb_media.dart';

const user='11111111-1111-4111-8111-111111111111';
const household='22222222-2222-4222-8222-222222222222';
const jobId='33333333-3333-4333-8333-333333333333';
const item='opaque_reference_1234567890';
const path='/api/v1/media/streams/'+item;
const hash='aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
class FakeTransport implements MarbTransferTransport {
  bool closed=false,wrongScope=false,wrongLength=false,failed=false;
  String? lastMethod,lastPath,lastKey;
  int transfers=0;
  Map<String,Object?> get job=>{'id':jobId,'type':'media.url_import','state':'Queued','progress':null,
    'ownerScope':{'kind':'PrivateUser','scopeId':wrongScope?household:user,'householdId':household}};
  @override Future<Object?> request(String method,String route,{Map<String,Object?>? body,String? bearer})async{
    if(route.startsWith('/api/v1/imports?'))return {'items':[job],'nextCursor':null};
    return job;
  }
  @override Future<Object?> jsonRequest(String method,String route,{required String bearer,
    Map<String,Object?>? body,String? idempotencyKey,Duration deadline=const Duration(seconds:30)})async{
    lastMethod=method;lastPath=route;lastKey=idempotencyKey;
    expect(bearer,'test-only-session');
    if(route.endsWith('/playback')){
      expect(body?['hls'],false);
      return {'mode':'direct','url':path,'progressUrl':'/api/v1/media/items/'+item+'/progress','tracks':[]};
    }
    return job;
  }
  @override Future<MarbDownloadReceipt> download(String route,{required String bearer,required int maxBytes,
    required FutureOr<void> Function(MarbDownloadMetadata) onHeaders,
    required FutureOr<void> Function(List<int>) onChunk,int? rangeStart,int? rangeEnd,String? ifMatch,
    Duration deadline=const Duration(minutes:2)})async{
    transfers++;
    expect(route,path);
    final meta=MarbDownloadMetadata(200,wrongLength?6:5,'video/mp4',null,null);
    await onHeaders(meta);await onChunk([1,2]);await onChunk([3,4,5]);
    if(failed)throw StateError('fixture interruption');
    return MarbDownloadReceipt(meta,5);
  }
  @override Future<Object?> uploadChunk(String method,String route,{required String bearer,required int offset,
    required int length,required Stream<List<int>> source,String? idempotencyKey,
    Duration deadline=const Duration(minutes:2)})=>throw UnimplementedError();
  @override void close(){closed=true;}
}

void main(){
  late FakeTransport transport;
  late MarbApi api;
  late MarbMediaClient client;
  setUp((){
    transport=FakeTransport();
    api=MarbApi.withTransport(origin:Uri.parse('https://marb.example'),transport:transport,bearer:'test-only-session');
    client=MarbMediaClient(MarbFeatureContext(api:api,serverId:household,userId:user));
  });
  tearDown(()=>api.close());
  test('paired mutation uses shared API and retains idempotency key',()async{
    final plan=await client.play(item);
    expect(plan.url,path);
    expect(transport.lastMethod,'POST');
    await client.submit({'url':'https://example.com/fixture.mp4'},'stable-fixture-key');
    expect(transport.lastKey,'stable-fixture-key');
    expect((await client.imports()).items.single.id,jobId);
    transport.wrongScope=true;
    await expectLater(client.imports(),throwsFormatException);
  });
  test('bounded staging writes and cleans private generated file',()async{
    final root=await Directory.systemTemp.createTemp('marb-stage-fixture-');
    try{
      final store=MediaStageStore(cacheDirectory:()async=>root,maxBytes:10);
      final media=await store.stage(client,path,live:()=>true);
      expect(await media.file.readAsBytes(),[1,2,3,4,5]);
      expect(media.file.path.endsWith('.mp4'),true);
      await media.close();expect(await media.file.exists(),false);
      transport.failed=true;
      await expectLater(store.stage(client,path,live:()=>true),throwsStateError);
      final folder=Directory(root.path+Platform.pathSeparator+'marb-media-stage-v1');
      expect(await folder.list().toList(),isEmpty);
      transport.failed=false;transport.wrongLength=true;
      await expectLater(store.stage(client,path,live:()=>true),throwsFormatException);
      expect(await folder.list().toList(),isEmpty);
      await expectLater(store.stage(client,path,live:()=>false),throwsStateError);
    }finally{await root.delete(recursive:true);}
  });
  test('route and result metadata reject mismatch',()async{
    await expectLater(client.bytes('/api/v1/auth/me',maxBytes:20,onHeaders:(_){},onChunk:(_){}),throwsFormatException);
    expect(transport.transfers,0);
    final data=<String,Object?>{'bytes':5,'sha256':hash,'fileName':'media.mp4',
      'downloadUrl':jobPath(jobId)+'/content','kind':'video','etag':'"'+hash+'"'};
    expect(ImportResult.fromJson(data,jobId).bytes,5);
    expect(()=>ImportResult.fromJson({...data,'etag':'"different"'},jobId),throwsFormatException);
  });
}
