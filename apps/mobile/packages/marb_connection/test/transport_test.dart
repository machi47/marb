import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_connection/marb_connection.dart';

const serverId = '11111111-1111-4111-8111-111111111111';
const userId = '22222222-2222-4222-8222-222222222222';
const householdId = '33333333-3333-4333-8333-333333333333';
const deviceId = '44444444-4444-4444-8444-444444444444';
const sessionId = '55555555-5555-4555-8555-555555555555';
String token(String c) => List.filled(64, c).join();

void main() {
  test('pinned TLS JSON, mutation, refresh, byte ranges, rejection and close', () async {
    final temp = await Directory.systemTemp.createTemp('marb-transport-');
    HttpServer? server;
    PinnedTransport? transport;
    final hanging = Completer<void>();
    final received = Completer<void>();
    var requests = 0;
    var refreshes = 0;
    var logoutStatus = 204;
    final now = DateTime.now().toUtc();
    final session = EnrolledSession.fromJson({
      'userId':userId,'householdId':householdId,'deviceId':deviceId,'sessionId':sessionId,
      'accessToken':token('a'),'refreshToken':token('b'),
      'accessExpiresAt':now.add(const Duration(minutes: 5)).toIso8601String(),
      'refreshExpiresAt':now.add(const Duration(days: 1)).toIso8601String(),
    });
    try {
      final pem = '${temp.path}/cert.pem', key = '${temp.path}/key.pem';
      final gen = await Process.run('openssl',['req','-x509','-newkey','rsa:2048','-nodes',
        '-keyout',key,'-out',pem,'-days','1','-subj','/CN=localhost',
        '-addext','subjectAltName=IP:127.0.0.1']);
      expect(gen.exitCode,0);
      final der = base64Decode((await File(pem).readAsString()).split('\n')
        .where((line)=>!line.startsWith('-----')).join().trim());
      final pin = sha256.convert(der).toString();
      server = await HttpServer.bindSecure(InternetAddress.loopbackIPv4,0,
        SecurityContext()..useCertificateChain(pem)..usePrivateKey(key));
      final origin = 'https://127.0.0.1:${server.port}';
      server.listen((request) async {
        requests++;
        final response = request.response;
        try {
          switch (request.uri.path) {
            case '/api/v1/auth/refresh':
              refreshes++;
              expect(request.headers.value('authorization'), isNull);
              expect(jsonDecode(await utf8.decoder.bind(request).join()),
                {'refreshToken':token('b')});
              response.headers.contentType=ContentType.json;
              response.write(jsonEncode({...session.toJson(),
                'accessToken':token('c'),'refreshToken':token('d')}));
              break;
            case '/api/v1/auth/logout':
              expect(request.headers.value('authorization'),'Bearer ${token('a')}');
              response.statusCode=logoutStatus;
              if (logoutStatus == 200) {
                response.headers.contentType=ContentType.json;
                response.write('null');
              }
              break;
            case '/api/v1/files/uploads/$deviceId':
              expect(request.method,'PUT');
              expect(request.headers.value('authorization'),'Bearer ${token('a')}');
              expect(request.headers.value('upload-offset'),'7');
              expect(request.headers.value('idempotency-key'),sessionId);
              expect(request.contentLength,5);
              expect(await request.expand((chunk)=>chunk).toList(),[1,2,3,4,5]);
              response.headers.contentType=ContentType.json;
              response.write('{"offset":12}');
              break;
            case '/api/v1/files/content':
              expect(request.headers.value('range'),'bytes=2-4');
              expect(request.headers.value('if-match'),'"version"');
              response.statusCode=206;
              response.headers.set('Content-Range','bytes 2-4/9');
              response.headers.set('ETag','"version"');
              response.headers.contentType=ContentType.binary;
              response.contentLength=3;
              response.add([3,4,5]);
              break;
            case '/api/v1/wrong-range':
              response.statusCode=206;
              response.headers.set('Content-Range','bytes 3-5/9');
              response.contentLength=3;
              response.add([4,5,6]);
              break;
            case '/api/v1/redirect':
              response.statusCode=302;
              response.headers.set('Location','/api/v1/server');
              break;
            case '/api/v1/forbidden':
              response.statusCode=403;
              break;
            case '/api/v1/revoked':
              response.statusCode=401;
              break;
            case '/api/v1/hang':
              received.complete();
              await hanging.future;
              break;
            default:
              expect(request.uri.queryParameters,{'cursor':'a+b','limit':'5'});
              expect(request.headers.value('authorization'),'Bearer ${token('a')}');
              response.headers.contentType=ContentType.json;
              response.write('[1,2]');
          }
          await response.close();
        } on SocketException {
          // Expected when the caller closes an in-flight operation.
        } on HttpException {
          // Expected when the caller closes an in-flight operation.
        }
      });
      final trust = ServerTrust(serverId,origin,pin);
      transport = PinnedTransport(trust);
      final wrong = PinnedTransport(ServerTrust(serverId,origin,token('f')));
      await expectLater(wrong.requestJson('POST','/api/v1/auth/logout',bearer:token('a')),
        throwsA(isA<ConnectionFailure>().having((e)=>e.state,'state',ConnectionState.trustMismatch)));
      await expectLater(wrong.uploadChunk('PUT','/api/v1/files/uploads/$deviceId',
        bearer:token('a'),offset:7,length:1,source:Stream.value([1])),
        throwsA(isA<ConnectionFailure>().having((e)=>e.state,'state',ConnectionState.trustMismatch)));
      wrong.close();
      expect(requests,0);
      for (final path in ['/api/v1/../server','/api/v1/%2e%2e/server',
        '/api/v1/%2Fserver','https://other.invalid/api/v1/server','/api/v1/server#x']) {
        await expectLater(transport.getJson(path,token('a')),throwsFormatException);
      }
      expect(requests,0);
      expect(await transport.requestJson('GET','/api/v1/server?cursor=a%2Bb&limit=5',
        bearer:token('a')),[1,2]);
      expect(await transport.requestJson('POST','/api/v1/auth/logout',bearer:token('a')),isNull);
      await transport.logout(token('a'));
      logoutStatus=200;
      await expectLater(transport.logout(token('a')),
        throwsA(isA<ConnectionFailure>().having((e)=>e.status,'status',200)));
      logoutStatus=204;
      final next=await transport.refresh(session);
      expect(next.sessionId,sessionId);
      expect(next.refreshToken,token('d'));
      expect(refreshes,1);
      expect(await transport.uploadChunk('PUT','/api/v1/files/uploads/$deviceId',
        bearer:token('a'),offset:7,length:5,source:Stream.fromIterable([[1,2],[3,4,5]]),
        idempotencyKey:sessionId),{'offset':12});
      final bytes=<int>[];
      final receipt=await transport.download('/api/v1/files/content',bearer:token('a'),maxBytes:3,
        rangeStart:2,rangeEnd:4,ifMatch:'"version"',onHeaders:(h){
          expect(h.status,206);expect(h.length,3);expect(h.etag,'"version"');
        },onChunk:bytes.addAll);
      expect(receipt.bytes,3);expect(bytes,[3,4,5]);
      await expectLater(transport.download('/api/v1/wrong-range',bearer:token('a'),maxBytes:3,
        rangeStart:2,rangeEnd:4,onHeaders:(_)=>fail('Unexpected metadata'),
        onChunk:(_)=>fail('Unexpected bytes')),throwsFormatException);
      final beforeRedirect=requests;
      await expectLater(transport.getJson('/api/v1/redirect',token('a')),
        throwsA(isA<ConnectionFailure>().having((e)=>e.status,'status',302)));
      expect(requests,beforeRedirect+1);
      for(final status in [401,403]){
        await expectLater(transport.getJson('/api/v1/${status==401?'revoked':'forbidden'}',token('a')),
          throwsA(isA<ConnectionFailure>().having((e)=>e.status,'status',status)));
      }
      final pending=transport.getJson('/api/v1/hang',token('a'));
      final assertion=expectLater(pending,throwsA(isA<ConnectionFailure>()));
      await received.future.timeout(const Duration(seconds:5));
      transport.close();
      await assertion;
      expect(refreshes,1);
    } finally {
      transport?.close();
      if(!hanging.isCompleted)hanging.complete();
      await server?.close(force:true);
      await temp.delete(recursive:true);
    }
  },timeout:const Timeout(Duration(seconds:45)));
}
