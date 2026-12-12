import 'dart:async';
import 'dart:convert';
import 'dart:math';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'connection.dart';

/// One shared instance per app isolate; serialize every read/write. Trust
/// generation prevents old sessions from becoming usable after remove/re-enroll.
class SecureServerVault {
  final FlutterSecureStorage _storage;
  SecureServerVault(this._storage);
  Future<void> _tail = Future.value();
  Future<T> _serial<T>(Future<T> Function() fn) {
    final result = _tail.then((_) => fn());
    _tail = result.then<void>((_) {}, onError: (Object _, StackTrace __) {});
    return result;
  }
  String _trustKey(String serverId) => 'marb.v1.trust.${canonicalId(serverId)}';
  String _sessionKey(String serverId, String userId) =>
    'marb.v1.session.${canonicalId(serverId)}.${canonicalId(userId)}';

  Future<Map<String, dynamic>?> _trustRecord(String serverId) async {
    final value = await _storage.read(key: _trustKey(serverId));
    if (value == null) return null;
    final record = decodeObject(value);
    final trust = ServerTrust.fromJson(record);
    if (trust.serverId != canonicalId(serverId) || record['generation'] is! String) {
      throw const FormatException('Invalid trust record');
    }
    return record;
  }
  bool _matches(Map<String, dynamic>? record, ServerTrust trust) =>
    record != null && record['serverId'] == trust.serverId &&
    record['fingerprint'] == trust.fingerprint && record['origin'] == trust.origin.toString();

  Future<void> saveTrust(ServerTrust trust) => _serial(() async {
    final previous = await _trustRecord(trust.serverId);
    if (previous != null) {
      if (!_matches(previous, trust)) throw StateError('Explicit trust replacement required');
      return;
    }
    final random = Random.secure();
    final generation = base64UrlEncode(List.generate(16, (_) => random.nextInt(256)));
    await _storage.write(key: _trustKey(trust.serverId), value: jsonEncode({
      ...trust.toJson(), 'generation': generation,
    }));
  });

  Future<ServerTrust?> readTrust(String serverId) => _serial(() async {
    final record = await _trustRecord(serverId);
    return record == null ? null : ServerTrust.fromJson(record);
  });

  Future<List<ServerTrust>> listTrusts() => _serial(() async {
    final entries = await _storage.readAll();
    final results = <ServerTrust>[];
    const prefix = 'marb.v1.trust.';
    for (final entry in entries.entries.where((entry) => entry.key.startsWith(prefix))) {
      final record = decodeObject(entry.value);
      final trust = ServerTrust.fromJson(record);
      if (entry.key != _trustKey(trust.serverId) || record['generation'] is! String) {
        throw const FormatException('Invalid trust record');
      }
      results.add(trust);
    }
    results.sort((a,b) => a.serverId.compareTo(b.serverId));
    return List.unmodifiable(results);
  });

  Future<void> saveSession(ServerTrust trust, EnrolledSession session) => _serial(() async {
    final record = await _trustRecord(trust.serverId);
    if (!_matches(record, trust)) throw StateError('Server trust is not enrolled');
    await _storage.write(key: _sessionKey(trust.serverId, session.userId), value: jsonEncode({
      'generation': record!['generation'], 'session': session.toJson(),
    }));
  });

  Future<EnrolledSession?> readSession(ServerTrust trust, String userId) => _serial(() async {
    final current = await _trustRecord(trust.serverId);
    if (!_matches(current, trust)) return null;
    final value = await _storage.read(key: _sessionKey(trust.serverId, userId));
    if (value == null) return null;
    final json = decodeObject(value);
    if (json['generation'] != current!['generation']) return null;
    final session = json['session'];
    if (session is! Map<String, dynamic>) throw const FormatException('Invalid session envelope');
    final decoded = EnrolledSession.fromJson(session, requireLiveAccess: false);
    if (decoded.userId != canonicalId(userId)) throw const FormatException('Session identity mismatch');
    return decoded;
  });

  Future<void> forgetSession(String serverId, String userId) =>
    _serial(() => _storage.delete(key: _sessionKey(serverId, userId)));

  // Explicit consent only. Delete trust first; even a failed token cleanup
  // cannot authorize old credentials when the new trust generation is created.
  Future<void> forgetServer(String serverId) => _serial(() async {
    final id = canonicalId(serverId);
    await _storage.delete(key: _trustKey(id));
    final entries = await _storage.readAll();
    for (final key in entries.keys.where((key) => key.startsWith('marb.v1.session.$id.'))) {
      await _storage.delete(key: key);
    }
  });
}
