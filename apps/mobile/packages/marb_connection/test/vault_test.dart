import 'dart:convert';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_connection/marb_connection.dart';

const server='11111111-1111-4111-8111-111111111111';
const other='66666666-6666-4666-8666-666666666666';
const user='22222222-2222-4222-8222-222222222222';
const household='33333333-3333-4333-8333-333333333333';
const device='44444444-4444-4444-8444-444444444444';
const sid='55555555-5555-4555-8555-555555555555';
String token(String c)=>List.filled(64,c).join();
EnrolledSession fixture(String a,String r,{String sessionId=sid})=>EnrolledSession.fromJson({
  'userId':user,'householdId':household,'deviceId':device,'sessionId':sessionId,
  'accessToken':token(a),'refreshToken':token(r),
  'accessExpiresAt':'2030-01-01T00:00:00Z','refreshExpiresAt':'2030-01-02T00:00:00Z',
});
class Records implements SecureRecordStore {
  final Map<String,String> values={};
  @override Future<String?> read({required String key})async=>values[key];
  @override Future<Map<String,String>> readAll()async=>Map.of(values);
  @override Future<void> write({required String key,required String value})async{values[key]=value;}
  @override Future<void> delete({required String key})async{values.remove(key);}
}
class Rotator extends PinnedTransport {
  final Records records;
  final bool loseResponse;
  int calls=0;
  Rotator(ServerTrust trust,this.records,{this.loseResponse=false}):super(trust);
  @override Future<EnrolledSession> refresh(EnrolledSession previous)async{
    calls++;
    final marker=jsonDecode(records.values['marb.v1.session.${trust.serverId}.$user']!);
    expect(marker['refreshPending'],true);
    expect(marker.containsKey('session'),false);
    if(loseResponse)throw const ConnectionFailure(ConnectionState.offline);
    return fixture('c','d');
  }
  @override Future<ConnectionState> probe(String bearer)async=>ConnectionState.online;
}
void main(){
  final trust=ServerTrust(server,'https://a.example',token('f'));
  final alternate=trust.withConfirmedAddress('https://b.example');
  test('serialized refresh, generation and explicit verified address isolation',()async{
    final records=Records();
    final vault=SecureServerVault.withStore(records);
    final old=fixture('a','b');
    final unrelated=ServerTrust(other,'https://other.example',token('e'));
    await vault.saveTrust(trust);await vault.saveSession(trust,old);
    await vault.saveTrust(unrelated);await vault.saveSession(unrelated,old);
    final rotator=Rotator(trust,records);
    final results=await Future.wait([vault.refreshSession(trust,old,rotator),
      vault.refreshSession(trust,old,rotator)]);
    expect(rotator.calls,1);
    expect(results.map((s)=>s.refreshToken),[token('d'),token('d')]);
    expect((await vault.readSession(unrelated,user))!.refreshToken,token('b'));
    await expectLater(vault.saveSession(trust,old),throwsStateError);
    final changed=await vault.confirmAddress(trust,user,Rotator(alternate,records));
    expect(changed.origin,alternate.origin);
    expect(await vault.readSession(trust,user),isNull);
    expect((await vault.readSession(alternate,user))!.refreshToken,token('d'));
    await vault.forgetServer(server);
    expect(await vault.readSession(alternate,user),isNull);
    expect((await vault.readSession(unrelated,user))!.refreshToken,token('b'));
  });
  test('lost refresh response survives process restart without replay',()async{
    final records=Records();
    final vault=SecureServerVault.withStore(records);
    final old=fixture('a','b');
    await vault.saveTrust(trust);await vault.saveSession(trust,old);
    final rotator=Rotator(trust,records,loseResponse:true);
    await expectLater(vault.refreshSession(trust,old,rotator),throwsA(isA<ConnectionFailure>()));
    final restarted=SecureServerVault.withStore(records);
    expect(await restarted.readSession(trust,user),isNull);
    await expectLater(restarted.refreshSession(trust,old,rotator),throwsA(isA<ConnectionFailure>()));
    await expectLater(restarted.saveSession(trust,old),throwsStateError);
    expect(rotator.calls,1);
    final newSession=fixture('a','b',sessionId:'77777777-7777-4777-8777-777777777777');
    await restarted.saveSession(trust,newSession);
    expect((await restarted.readSession(trust,user))!.sessionId,newSession.sessionId);
  });
}
