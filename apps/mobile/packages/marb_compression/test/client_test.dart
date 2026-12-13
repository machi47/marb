import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_compression/marb_compression.dart';
import 'policy_test.dart' show payload;

const userId = '11111111-1111-4111-8111-111111111111';
const hh = '22222222-2222-4222-8222-222222222222';
const assetId = '33333333-3333-4333-8333-333333333333';
const jobId = '44444444-4444-4444-8444-444444444444';
const derivativeId = '55555555-5555-4555-8555-555555555555';
const serverId = '66666666-6666-4666-8666-666666666666';
const stableKey = 'stable-intent-01';

Map<String,Object?> job({String state='Queued', String scopeId=userId}) => {
  'id':jobId,'type':'compression.prepare','state':state,'attempt':1,'progress':null,
  'safeErrorCode':null,'ownerScope':{'householdId':hh,'kind':'PrivateUser','scopeId':scopeId}
};

class TestTransport implements MarbTransferTransport {
  String? method, path, key, bearerSeen;
  Map<String,Object?>? body;
  Object? reply;
  @override
  Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer}) async {
    this.method=method;this.path=path;this.body=body;bearerSeen=bearer;
    return reply;
  }
  @override
  Future<Object?> jsonRequest(String method,String path,{required String bearer,Map<String,Object?>? body,
    String? idempotencyKey,Duration deadline=const Duration(seconds:30)}) async {
    key=idempotencyKey;
    return request(method,path,body:body,bearer:bearer);
  }
  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
  @override
  void close(){}
}

void main(){
  late TestTransport transport;
  late CompressionClient client;
  late CompressionAdmissionRequest request;
  late CompressionCapabilities caps;
  setUp((){
    transport=TestTransport();
    final api=MarbApi.withTransport(origin:Uri.parse('https://marb.example'),transport:transport,bearer:'test-only');
    client=CompressionClient(MarbFeatureContext(api:api,serverId:serverId,userId:userId),
      const MarbUser(userId,hh,'synthetic','Synthetic','member',false));
    request=CompressionAdmissionRequest(householdId:hh,scope:StorageScope.privateUser,scopeId:userId,
      assetId:assetId,policy:const CompressionPolicy(mode:CompressionMode.reversibleArchive,maxOutputBytes:1024),
      idempotencyKey:stableKey);
    caps=CompressionCapabilities.fromJson(payload());
  });
  test('submission and retry preserve caller-owned idempotency key and session transport',() async {
    transport.reply={'originalAssetId':assetId,'originalRetained':true,'job':job()};
    final first=await client.submit(request,caps);
    final second=await client.submit(request,caps);
    expect(first.job!.id,second.job!.id);
    expect(transport.key,stableKey);
    expect(transport.path,'/api/v1/compression/jobs');
    expect(transport.method,'POST');
    expect(transport.bearerSeen,'test-only');
    expect((transport.body!['policy'] as Map)['replaceOriginal'],false);
  });
  test('reject job scope substitution and unexpected success',() async {
    transport.reply={'originalAssetId':assetId,'originalRetained':true,'job':job(scopeId:derivativeId)};
    await expectLater(client.submit(request,caps),throwsFormatException);
    transport.reply={'job':job(state:'Succeeded'),'result':null};
    await expectLater(client.result(request,jobId),throwsFormatException);
  });
  test('result validates receipt and source linkage; cancellation uses shared core route',() async {
    transport.reply={'job':job(state:'Succeeded'),'result':{
      'jobId':jobId,'originalAssetId':assetId,'derivativeAssetId':derivativeId,'originalRetained':true,
      'receipt':{'mode':'ReversibleArchive','codec':'brotli-rfc7932','inputBytes':4096,'outputBytes':100,
        'inputSha256':List.filled(64,'a').join(),'outputSha256':List.filled(64,'b').join(),'originalModifiedUtc':'2026-01-01T00:00:00Z',
        'wallMilliseconds':10,'exactByteRestorationVerified':true,'exactPixelsVerified':false}
    }};
    final result=await client.result(request,jobId);
    expect(result.result!.receipt.outputBytes,100);
    expect(result.result!.receipt.byteExact,true);
    transport.reply=job(state:'Cancelled');
    final cancelled=await client.cancel(request,jobId,'stable-cancel-01');
    expect(cancelled.state,'cancelled');
    expect(transport.path,'/api/v1/jobs/$jobId/cancel?scopeKind=PrivateUser&scopeId=$userId');
    expect(transport.key,'stable-cancel-01');
  });
}
