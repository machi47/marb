import 'dart:convert';
import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_connection/marb_connection.dart';

const serverId = '11111111-1111-4111-8111-111111111111';
const pairingId = '22222222-2222-4222-8222-222222222222';
final pin = List.filled(64, 'a').join();
final secret = List.filled(64, 'b').join();
Map<String, dynamic> offerJson(String origin, String fingerprint, DateTime expiry) => {
  'serverId': serverId, 'pairingId': pairingId, 'origin': origin,
  'fingerprint': fingerprint, 'secret': secret, 'expiresAt': expiry.toUtc().toIso8601String(),
};
void main() {
  test('offer rejects wrong scheme, bad fingerprint, expired and far future', () {
    final now = DateTime.utc(2026, 1, 1);
    final raw = offerJson('https://marb.example:8443', pin, now.add(const Duration(minutes: 5)));
    final offer = PairOffer.parse(jsonEncode(raw), now: now);
    expect(offer.trust.serverId, serverId);
    expect(offer.toString(), isNot(contains(secret)));
    for (final url in ['http://marb.example', 'https://u:p@marb.example',
        'https://marb.example/a', 'https://marb.example?q=1', 'https://marb.example/#x']) {
      expect(() => PairOffer.parse(jsonEncode({...raw, 'origin': url}), now: now), throwsFormatException);
    }
    expect(() => PairOffer.parse(jsonEncode({...raw, 'fingerprint': 'bad'}), now: now), throwsFormatException);
    expect(() => PairOffer.parse(jsonEncode(raw), now: now.add(const Duration(minutes: 5))), throwsFormatException);
    expect(() => PairOffer.parse(jsonEncode(raw), now: now.subtract(const Duration(hours: 1))), throwsFormatException);
  });

  test('real loopback TLS wrong fingerprint cannot send credentials', () async {
    // Synthetic certificate generated at test time, never committed. Openssl required.
    final temp = await Directory.systemTemp.createTemp('marb-test-tls-');
    HttpServer? server;
    var requests = 0;
    try {
      final pem = '${temp.path}/cert.pem', key = '${temp.path}/key.pem';
      final result = await Process.run('openssl', ['req','-x509','-newkey','rsa:2048','-nodes',
        '-keyout',key,'-out',pem,'-days','1','-subj','/CN=localhost',
        '-addext','subjectAltName=IP:127.0.0.1']);
      expect(result.exitCode, 0, reason: 'OpenSSL fixture generation failed');
      final der = base64Decode((await File(pem).readAsString()).split('\n')
          .where((line) => !line.startsWith('-----')).join().trim());
      final actualPin = sha256.convert(der).toString();
      final ctx = SecurityContext()..useCertificateChain(pem)..usePrivateKey(key);
      server = await HttpServer.bindSecure(InternetAddress.loopbackIPv4, 0, ctx);
      final origin = 'https://127.0.0.1:${server.port}';
      server.listen((req) async {
        requests++;
        expect(req.headers.value(HttpHeaders.authorizationHeader), 'Bearer $secret');
        req.response.headers.contentType = ContentType.json;
        req.response.write(jsonEncode({'serverId':serverId,'origin':origin,'fingerprint':actualPin}));
        await req.response.close();
      });
      final wrong = PinnedTransport(ServerTrust(serverId, origin, pin));
      expect(await wrong.probe(secret), ConnectionState.trustMismatch);
      expect(requests, 0, reason: 'Wrong pin must fail before sending HTTP');
      final valid = PinnedTransport(ServerTrust(serverId, origin, actualPin));
      expect(await valid.probe(secret), ConnectionState.online);
      expect(requests, 1);
      final otherServer = PinnedTransport(ServerTrust(pairingId, origin, actualPin));
      expect(await otherServer.probe(secret), ConnectionState.trustMismatch);
      expect(requests, 2);
    } finally {
      await server?.close(force:true);
      await temp.delete(recursive:true);
    }
  }, timeout: const Timeout(Duration(seconds: 30)));
}
