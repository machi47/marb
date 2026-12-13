import 'package:flutter_test/flutter_test.dart';
import 'package:marb_connection/marb_connection.dart';

void main() {
  test('path observations accept known paths and require timezone', () {
    final valid = PathObservation.fromJson({'path':'peer_relay','state':'running',
      'observedAt':'2026-12-13T10:00:00.1234567+00:00','privateName':'not retained'});
    expect(valid.path,NetworkPathKind.peerRelay);
    expect(valid.observedAt.isUtc,isTrue);
    for (final invalid in [
      {'path':'lan','observedAt':'2026-12-13T10:00:00Z'},
      {'path':'direct','observedAt':'nope'},
      {'path':'direct','observedAt':'2026-12-13T10:00:00'},
    ]) {
      expect(()=>PathObservation.fromJson(invalid),throwsFormatException);
    }
  });
  test('diagnostic path failure is not offline and mismatch stops before path', () async {
    final trust = ServerTrust('11111111-1111-4111-8111-111111111111',
      'https://marb.example',List.filled(64,'a').join());
    final mock = FixtureTransport(trust);
    final bearer=List.filled(64,'b').join();
    mock.state=ConnectionState.trustMismatch;
    expect((await mock.inspectConnection(bearer)).state,ConnectionState.trustMismatch);
    expect(mock.pathReads,0);
    mock.state=ConnectionState.online;
    mock.error=const ConnectionFailure(ConnectionState.unavailable,503);
    final optional=await mock.inspectConnection(bearer);
    expect(optional.state,ConnectionState.online);
    expect(optional.path,isNull);
    expect(optional.responseTime,isNotNull);
    mock.error=const ConnectionFailure(ConnectionState.authorizationRequired,401);
    expect((await mock.inspectConnection(bearer)).state,ConnectionState.authorizationRequired);
    mock.error=null;
    expect((await mock.inspectConnection(bearer)).path!.path,NetworkPathKind.direct);
    mock.close();
  });
}
class FixtureTransport extends PinnedTransport {
  FixtureTransport(super.trust);
  ConnectionState state=ConnectionState.online;
  ConnectionFailure? error;
  int pathReads=0;
  @override Future<ConnectionState> probe(String bearer) async=>state;
  @override Future<Object?> getJson(String path,String bearer) async {
    expect(path,'/api/v1/network/path');
    pathReads++;
    if(error!=null)throw error!;
    return {'path':'direct','observedAt':'2026-12-13T10:00:00Z'};
  }
}
