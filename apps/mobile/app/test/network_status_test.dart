import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_app/network_status.dart';

const server='00000000-0000-4000-8000-000000000001',user='00000000-0000-4000-8000-000000000002';
class _Reader implements MarbJsonTransport {
  _Reader(this.handler);
  final Future<Object?> Function(String path) handler;
  final paths=<String>[];
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer}){
    expect(method,'GET');expect(bearer,'synthetic');
    paths.add(path);return handler(path);
  }
  @override void close(){}
}
Map<String,Object?> identity([String id=server])=>{'serverId':id,'origin':'https://advertised.example.test','fingerprint':List.filled(64,'a').join()};
MarbFeatureContext contextFor(_Reader reader){
  final api=MarbApi.withTransport(origin:Uri.parse('https://paired.example.test'),transport:reader,bearer:'synthetic');
  addTearDown(api.close);
  return MarbFeatureContext(api:api,serverId:server,userId:user);
}
void main(){
  test('actual lane09 identity and path routes use the existing session only',()async{
    final reader=_Reader((p)async=>p=='/api/v1/network'?identity():{'path':'derp_relay','observedAt':'2026-12-13T17:00:00Z'});
    final ctx=contextFor(reader),status=await inspectNetwork(ctx);
    expect(reader.paths,['/api/v1/network','/api/v1/network/path']);
    expect(ctx.api.origin.host,'paired.example.test');
    expect(status.observation?.path,NetworkPath.derpRelay);
    expect(status.observation?.observedAt,DateTime.utc(2026,12,13,17));
  });
  test('wrong server identity stops before optional path request',()async{
    final reader=_Reader((_)async=>identity(user));
    await expectLater(inspectNetwork(contextFor(reader)),throwsA(isA<NetworkIdentityMismatch>()));
    expect(reader.paths,['/api/v1/network']);
  });
  test('optional path 403 does not end a valid session; 401 centrally invalidates',()async{
    var status=403,invalidations=0;
    final reader=_Reader((p)async{if(p=='/api/v1/network')return identity();throw MarbApiException(status,'Denied');});
    final ctx=contextFor(reader);ctx.api.onAuthorizationLost(()=>invalidations++);
    final denied=await inspectNetwork(ctx);expect(denied.pathDenied,isTrue);expect(denied.observation,isNull);expect(invalidations,0);
    status=401;
    await expectLater(inspectNetwork(ctx),throwsA(isA<MarbApiException>()));
    expect(invalidations,1);
  });
  test('malformed or unavailable optional diagnostics never claim a direct path',()async{
    final reader=_Reader((p)async=>p=='/api/v1/network'?identity():{'path':'lan','observedAt':'2026-12-13T17:00:00Z'});
    final result=await inspectNetwork(contextFor(reader));expect(result.observation,isNull);expect(result.pathDenied,isFalse);
  });
}
