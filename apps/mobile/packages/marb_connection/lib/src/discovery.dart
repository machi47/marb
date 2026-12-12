import 'dart:async';
import 'package:multicast_dns/multicast_dns.dart';
import 'connection.dart';

/// Untrusted hints only; do not use for TLS trust or send a token to a discovered
/// address. Shell must show/select a candidate and require an out-of-band QR pin.
/// The host must advertise _marb._tcp via its platform DNS-SD service.
class LanDiscovery {
  Future<List<Uri>> discover() async {
    final client = MDnsClient();
    final results = <Uri>{};
    try {
      await client.start().timeout(const Duration(seconds: 2));
      final services = await client.lookup<PtrResourceRecord>(
        ResourceRecordQuery.serverPointer('_marb._tcp.local'),
        timeout: const Duration(seconds: 2),
      ).take(8).toList();
      for (final service in services) {
        final records = await client.lookup<SrvResourceRecord>(
          ResourceRecordQuery.service(service.domainName),
          timeout: const Duration(milliseconds: 500),
        ).take(2).toList();
        for (final record in records) {
          try {
            final host = record.target.replaceFirst(RegExp(r'\.$'), '');
            if (!host.toLowerCase().endsWith('.local')) continue;
            final origin = canonicalOrigin(Uri(scheme: 'https', host: host, port: record.port).toString());
            results.add(origin);
          } on FormatException { continue; }
        }
      }
      return List.unmodifiable(results);
    } on Exception {
      return const []; // manual fallback; not evidence of no server
    } finally {
      client.stop();
    }
  }
}
