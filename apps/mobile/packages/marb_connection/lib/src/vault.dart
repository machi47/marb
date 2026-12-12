import 'dart:convert';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'connection.dart';

/// No global bearer/token slot. The app shell validates lane 08's canonical
/// session payload and passes the authenticated user UUID before saving.
/// Trust changes are explicit; session data never follows a server switch.
class SecureServerVault {
  final FlutterSecureStorage _storage;
  SecureServerVault(this._storage);
  String _trustKey(String serverId) => 'marb.v1.trust.${canonicalId(serverId)}';
  String _sessionKey(String serverId, String userId) =>
    'marb.v1.session.${canonicalId(serverId)}.${canonicalId(userId)}';

  Future<void> saveTrust(ServerTrust trust) async {
    final previous = await readTrust(trust.serverId);
    if (previous != null && (previous.fingerprint != trust.fingerprint || previous.origin != trust.origin)) {
      throw StateError('Explicit trust replacement required');
    }
    await _storage.write(key: _trustKey(trust.serverId), value: jsonEncode(trust.toJson()));
  }

  Future<ServerTrust?> readTrust(String serverId) async {
    final value = await _storage.read(key: _trustKey(serverId));
    if (value == null) return null;
    final trust = ServerTrust.fromJson(decodeObject(value));
    if (trust.serverId != canonicalId(serverId)) throw const FormatException('Server identity mismatch');
    return trust;
  }

  Future<void> saveSession(ServerTrust trust, String userId, Map<String, dynamic> canonicalSession) async {
    final existing = await readTrust(trust.serverId);
    if (existing == null || existing.fingerprint != trust.fingerprint || existing.origin != trust.origin) {
      throw StateError('Server trust is not enrolled');
    }
    final encoded = jsonEncode(canonicalSession);
    if (encoded.length > 65536) throw const FormatException('Session exceeds storage bound');
    await _storage.write(key: _sessionKey(trust.serverId, userId), value: jsonEncode({
      'fingerprint': trust.fingerprint, 'origin': trust.origin.toString(), 'session': canonicalSession,
    }));
  }

  Future<Map<String, dynamic>?> readSession(ServerTrust trust, String userId) async {
    final current = await readTrust(trust.serverId);
    if (current == null || current.fingerprint != trust.fingerprint || current.origin != trust.origin) return null;
    final value = await _storage.read(key: _sessionKey(trust.serverId, userId));
    if (value == null) return null;
    final json = decodeObject(value);
    if (json['fingerprint'] != trust.fingerprint || json['origin'] != trust.origin.toString()) return null;
    final session = json['session'];
    if (session is! Map<String, dynamic>) throw const FormatException('Invalid session envelope');
    return session;
  }

  Future<void> forgetSession(String serverId, String userId) =>
    _storage.delete(key: _sessionKey(serverId, userId));

  // Call only after explicit user consent. Invalidate every local account for this
  // server before removing trust. Host-side revoke remains a separate authenticated action.
  Future<void> forgetServer(String serverId) async {
    final id = canonicalId(serverId);
    await _storage.delete(key: _trustKey(id));
    final entries = await _storage.readAll();
    for (final key in entries.keys.where((key) => key.startsWith('marb.v1.session.$id.'))) {
      await _storage.delete(key: key);
    }
  }
}
