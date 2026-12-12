import 'dart:async';
import 'dart:convert';
import 'dart:math';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'connection.dart';

/// Injectable secure record seam. Production uses platform secure storage;
/// tests may provide a disposable record implementation.
abstract interface class SecureRecordStore {
  Future<String?> read({required String key});
  Future<Map<String, String>> readAll();
  Future<void> write({required String key, required String value});
  Future<void> delete({required String key});
}

class _PlatformRecordStore implements SecureRecordStore {
  final FlutterSecureStorage storage;
  _PlatformRecordStore(this.storage);
  @override Future<String?> read({required String key}) => storage.read(key: key);
  @override Future<Map<String,String>> readAll() => storage.readAll();
  @override Future<void> write({required String key, required String value}) =>
      storage.write(key: key, value: value);
  @override Future<void> delete({required String key}) => storage.delete(key: key);
}

/// One shared instance per app isolate; serialize every read/write. Trust
/// generation prevents old sessions from becoming usable after remove/re-enroll.
class SecureServerVault {
  final SecureRecordStore _storage;
  SecureServerVault(FlutterSecureStorage storage) : _storage = _PlatformRecordStore(storage);
  SecureServerVault.withStore(this._storage);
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

  Future<Map<String, dynamic>?> _sessionRecord(String serverId, String userId,
      Map<String, dynamic> trustRecord) async {
    final value = await _storage.read(key: _sessionKey(serverId, userId));
    if (value == null) return null;
    final envelope = decodeObject(value);
    return envelope['generation'] == trustRecord['generation'] ? envelope : null;
  }

  EnrolledSession? _decodeSession(Map<String, dynamic>? envelope, String userId) {
    if (envelope == null || envelope['refreshPending'] == true) return null;
    final session = envelope['session'];
    if (session is! Map<String, dynamic>) throw const FormatException('Invalid session envelope');
    final decoded = EnrolledSession.fromJson(session, requireLiveAccess: false);
    if (decoded.userId != canonicalId(userId)) throw const FormatException('Session identity mismatch');
    return decoded;
  }

  bool _sameSession(EnrolledSession a, EnrolledSession b) =>
      a.userId == b.userId && a.householdId == b.householdId &&
      a.deviceId == b.deviceId && a.sessionId == b.sessionId;

  Future<void> _writeSession(ServerTrust trust, Map<String, dynamic> record,
      EnrolledSession session) => _storage.write(
    key: _sessionKey(trust.serverId, session.userId),
    value: jsonEncode({'generation': record['generation'], 'session': session.toJson()}),
  );

  /// Save a newly and explicitly enrolled session. Rotation must instead use
  /// refreshSession so stale callers cannot resurrect a spent refresh token.
  Future<void> saveSession(ServerTrust trust, EnrolledSession session) => _serial(() async {
    final record = await _trustRecord(trust.serverId);
    if (!_matches(record, trust)) throw StateError('Server trust is not enrolled');
    final old = await _sessionRecord(trust.serverId, session.userId, record!);
    if (old?['refreshPending'] == true && old?['sessionId'] == session.sessionId) {
      throw StateError('Refresh outcome unknown; pair a new device');
    }
    // An expired previous session must not prevent a fresh explicit enrollment.
    // Inspect the stored identity/token without requiring it to be live.
    final prior = old?['session'];
    if (prior is Map<String, dynamic> && prior['sessionId'] == session.sessionId &&
        (prior['refreshToken'] != session.refreshToken || prior['accessToken'] != session.accessToken)) {
      throw StateError('Session rotation must use refreshSession');
    }
    await _writeSession(trust, record!, session);
  });

  Future<EnrolledSession?> readSession(ServerTrust trust, String userId) => _serial(() async {
    final record = await _trustRecord(trust.serverId);
    if (!_matches(record, trust)) return null;
    return _decodeSession(await _sessionRecord(trust.serverId, userId, record!), userId);
  });

  /// Serialize rotation across the whole vault. Persist a tombstone *before*
  /// sending the refresh token, so process death, a lost response or a failed
  /// secure-storage write cannot make an already-spent token replayable.
  /// A concurrent caller with the same previous session reuses the new tokens.
  /// On ambiguous failure the account requires explicit re-pairing; offline
  /// refresh is not silently retried. No bearer response is ever persisted in a
  /// pending marker. Platform secure-store atomicity still requires device tests.
  Future<EnrolledSession> refreshSession(ServerTrust trust, EnrolledSession previous,
      PinnedTransport transport) => _serial(() async {
    final record = await _trustRecord(trust.serverId);
    if (!_matches(record, trust) || transport.trust.serverId != trust.serverId ||
        transport.trust.origin != trust.origin || transport.trust.fingerprint != trust.fingerprint) {
      throw const ConnectionFailure(ConnectionState.trustMismatch);
    }
    final current = _decodeSession(
      await _sessionRecord(trust.serverId, previous.userId, record!), previous.userId);
    if (current == null || !_sameSession(current, previous)) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired);
    }
    if (current.refreshToken != previous.refreshToken) {
      if (!current.accessExpiresAt.isAfter(transport.clock().toUtc())) {
        throw const ConnectionFailure(ConnectionState.authorizationRequired);
      }
      return current;
    }
    await _storage.write(key: _sessionKey(trust.serverId, current.userId), value: jsonEncode({
      'generation': record!['generation'], 'refreshPending': true, 'sessionId': current.sessionId,
    }));
    final next = await transport.refresh(current);
    if (!_sameSession(current, next)) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired);
    }
    await _writeSession(trust, record!, next);
    return next;
  });

  /// Caller must explicitly confirm the alternative address for this server
  /// (all its local accounts). Probe on the new pinned origin before changing
  /// the vault. Preserve the trust generation; close old transports in shell.
  /// Discovery and server responses never call this automatically.
  Future<ServerTrust> confirmAddress(ServerTrust current, String userId,
      PinnedTransport candidate) => _serial(() async {
    final record = await _trustRecord(current.serverId);
    final next = candidate.trust;
    if (!_matches(record, current) || next.serverId != current.serverId ||
        next.fingerprint != current.fingerprint) {
      throw const ConnectionFailure(ConnectionState.trustMismatch);
    }
    final session = _decodeSession(
      await _sessionRecord(current.serverId, userId, record!), userId);
    if (session == null || !session.accessExpiresAt.isAfter(candidate.clock().toUtc())) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired);
    }
    final result = await candidate.probe(session.accessToken);
    if (result != ConnectionState.online) throw ConnectionFailure(result);
    await _storage.write(key: _trustKey(current.serverId), value: jsonEncode({
      ...next.toJson(), 'generation': record!['generation'],
    }));
    return next;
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
