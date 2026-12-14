import 'dart:async';
import 'dart:io';
import 'package:multicast_dns/multicast_dns.dart';
import 'connection.dart';

/// Discovery is only an untrusted hint. Even on a private network, no
/// credentials, identity or trust can be derived from any DNS-SD record.
class LanDiscovery {
  static const _service = '_marb._tcp.local';
  bool _running = false;

  static bool _privateV4(InternetAddress ip) {
    if (ip.type != InternetAddressType.IPv4) return false;
    final b = ip.rawAddress;
    return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
      (b[0] == 192 && b[1] == 168);
  }

  /// Validate advertised A records without resolving arbitrary public names.
  /// Kept public as a small pure boundary for deterministic tests.
  static Uri? privateAddressHint(InternetAddress address, int port) {
    if (!_privateV4(address) || port < 1 || port > 65535) return null;
    return canonicalOrigin(Uri(scheme: 'https', host: address.address, port: port).toString());
  }

  Future<List<Uri>> discover() async {
    if (_running) return const [];
    _running = true;
    final client = MDnsClient();
    final results = <Uri>{};
    Future<void>? starting;
    var started = false;
    try {
      starting = client.start();
      await starting.timeout(const Duration(seconds: 2));
      started = true;
      final services = await client.lookup<PtrResourceRecord>(
        ResourceRecordQuery.serverPointer(_service),
        timeout: const Duration(seconds: 2),
      ).take(8).toList();
      // Query bounded service candidates concurrently rather than doing a
      // sequential 8 * SRV * A timeout chain on a phone's UI.
      final candidates = await Future.wait(services.map((service) async {
        final name = service.domainName.replaceFirst(RegExp(r'\.$'), '');
        if (name.length > 253 || !name.toLowerCase().endsWith('.$_service')) return <Uri>[];
        final records = await client.lookup<SrvResourceRecord>(
          ResourceRecordQuery.service(service.domainName),
          timeout: const Duration(milliseconds: 750),
        ).take(2).toList();
        final hints = <Uri>[];
        for (final record in records) {
          try {
            final host = record.target.replaceFirst(RegExp(r'\.$'), '').toLowerCase();
            if (host.length > 253 || !host.endsWith('.local') ||
                !host.split('.').every((label) => RegExp(r'^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$').hasMatch(label)) ||
                record.port < 1 || record.port > 65535) continue;
            final addresses = await client.lookup<IPAddressResourceRecord>(
              ResourceRecordQuery.addressIPv4(record.target),
              timeout: const Duration(milliseconds: 750),
            ).take(4).toList();
            // Use explicit private A records so OS .local resolver support is
            // not a requirement. No public/loopback/Tailscale address hints.
            for (final address in addresses) {
              final hint = privateAddressHint(address.address, record.port);
              if (hint != null) hints.add(hint);
            }
          } on FormatException { continue; }
        }
        return hints;
      }));
      for (final group in candidates) {
        for (final candidate in group) {
          if (results.length < 16) results.add(candidate);
        }
      }
      return List.unmodifiable(results);
    } on Exception {
      return const []; // manual fallback; not evidence of no server
    } finally {
      if (started) {
        client.stop();
      } else if (starting != null) {
        // A timed-out asynchronous socket startup can still complete. Ensure
        // its late success does not leak multicast sockets.
        unawaited(starting.then<void>((_) => client.stop(), onError: (Object _, StackTrace __) {}));
      }
      _running = false;
    }
  }
}
