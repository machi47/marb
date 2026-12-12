import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';
import 'package:crypto/crypto.dart';

final _uuid = RegExp(r'^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$');
final _hex = RegExp(r'^[0-9a-fA-F]{64}$');
final _code = RegExp(r'^[0-9]{6}$');
String canonicalId(String value) {
  if (!_uuid.hasMatch(value) || value == '00000000-0000-0000-0000-000000000000') {
    throw const FormatException('Invalid identifier');
  }
  return value.toLowerCase();
}
String _fingerprint(String value) {
  if (!_hex.hasMatch(value)) throw const FormatException('Invalid fingerprint');
  return value.toLowerCase();
}
Uri canonicalOrigin(String value) {
  if (value.length > 512 || value.contains(RegExp(r'[\x00-\x20\\]'))) {
    throw const FormatException('Invalid HTTPS origin');
  }
  final uri = Uri.tryParse(value);
  if (uri == null || uri.scheme != 'https' || !uri.hasAuthority ||
      uri.host.isEmpty || uri.userInfo.isNotEmpty || uri.authority.contains('@') ||
      uri.hasQuery || uri.hasFragment || (uri.path.isNotEmpty && uri.path != '/') ||
      uri.port < 1 || uri.port > 65535 || uri.host.contains('%')) {
    throw const FormatException('Invalid HTTPS origin');
  }
  return Uri(scheme: 'https', host: uri.host, port: uri.hasPort ? uri.port : null);
}
String _text(Map<String, dynamic> json, String field) {
  final value = json[field];
  if (value is! String) throw const FormatException('Invalid response');
  return value;
}
DateTime _expiry(Map<String, dynamic> json) => DateTime.parse(_text(json, 'expiresAt')).toUtc();
Map<String, dynamic> decodeObject(String value) {
  final decoded = jsonDecode(value);
  if (decoded is! Map<String, dynamic>) throw const FormatException('Invalid JSON object');
  return decoded;
}

class ServerTrust {
  final String serverId;
  final Uri origin;
  final String fingerprint;
  ServerTrust(String serverId, String origin, String fingerprint)
      : serverId = canonicalId(serverId), origin = canonicalOrigin(origin),
        fingerprint = _fingerprint(fingerprint);

  factory ServerTrust.fromJson(Map<String, dynamic> json) => ServerTrust(
      _text(json, 'serverId'), _text(json, 'origin'), _text(json, 'fingerprint'));
  Map<String, dynamic> toJson() => {
    'serverId': serverId, 'origin': origin.toString(), 'fingerprint': fingerprint,
  };
  // Only explicit user confirmation of the new address can create this alias.
  // Never follow discovery, HTTP redirects, or a response-supplied endpoint automatically.
  ServerTrust withConfirmedAddress(String address) =>
      ServerTrust(serverId, address, fingerprint);
  @override
  String toString() => 'ServerTrust [redacted]';
}

class PairOffer {
  final ServerTrust trust;
  final String pairingId;
  final String secret;
  final DateTime expiresAt;
  PairOffer._(this.trust, this.pairingId, this.secret, this.expiresAt);
  factory PairOffer.parse(String payload, {DateTime? now}) {
    if (payload.length > 4096) throw const FormatException('Invalid pairing payload');
    final json = decodeObject(payload);
    final expires = _expiry(json);
    final current = (now ?? DateTime.now()).toUtc();
    if (!expires.isAfter(current) || expires.difference(current) > const Duration(minutes: 6)) {
      throw const FormatException('Pairing expired or device clock incorrect');
    }
    final secret = _text(json, 'secret');
    if (!_hex.hasMatch(secret)) throw const FormatException('Invalid pairing secret');
    return PairOffer._(ServerTrust.fromJson(json),
      canonicalId(_text(json, 'pairingId')), secret, expires);
  }
  PairOffer withConfirmedAddress(String address) => PairOffer._(
    trust.withConfirmedAddress(address), pairingId, secret, expiresAt);
  @override
  String toString() => 'PairOffer [redacted]';
}

enum ConnectionState { online, offline, trustMismatch, authorizationRequired, unavailable }

class ConnectionFailure implements Exception {
  final ConnectionState state;
  final int? status;
  const ConnectionFailure(this.state, [this.status]);
  @override
  String toString() => 'ConnectionFailure(${state.name})';
}

/// A fresh HttpClient per operation, intentionally no default trust roots, cookies,
/// proxy, redirect, or silent retry. Before sending any HTTP data the callback must
/// have positively authenticated this exact leaf at this exact origin. A platform
/// that accepts a system CA without invoking the callback fails closed.
class PinnedTransport {
  final ServerTrust trust;
  final Duration timeout;
  final DateTime Function() clock;
  final Set<HttpClient> _active = {};
  bool _closed = false;
  void close() {
    _closed = true;
    for (final client in _active) { client.close(force: true); }
    _active.clear();
  }
  PinnedTransport(this.trust, {this.timeout = const Duration(seconds: 10), DateTime Function()? clock})
      : clock = clock ?? DateTime.now;

  bool _matches(X509Certificate cert) {
    final now = clock().toUtc();
    return !now.isBefore(cert.startValidity.toUtc()) && now.isBefore(cert.endValidity.toUtc()) &&
      sha256.convert(cert.der).toString() == trust.fingerprint;
  }

  Future<Object?> _request(String method, String path,
      {Map<String, dynamic>? body, String? bearer}) async {
    if (_closed) throw const ConnectionFailure(ConnectionState.authorizationRequired);
    final client = HttpClient(context: SecurityContext(withTrustedRoots: false))
      ..connectionTimeout = timeout
      ..findProxy = (_) => 'DIRECT'
      ..autoUncompress = false;
    _active.add(client);
    var authenticated = false;
    var mismatch = false;
    client.badCertificateCallback = (cert, host, port) {
      authenticated = host.toLowerCase() == trust.origin.host.toLowerCase() &&
        port == trust.origin.port && _matches(cert);
      mismatch = !authenticated;
      return authenticated;
    };
    try {
      return await (() async {
        final uri = trust.origin.resolve(path);
        if (uri.origin != trust.origin.origin || !uri.path.startsWith('/api/v1/') ||
            uri.hasFragment || uri.pathSegments.any((part) => part.contains('/') || part.contains('\\') || part.contains('%') || part == '..' || part == '.')) {
          throw const FormatException('Invalid gateway path');
        }
        final request = await client.openUrl(method, uri);
        if (!authenticated) {
          request.abort();
          throw const ConnectionFailure(ConnectionState.trustMismatch);
        }
        request.followRedirects = false;
        request.persistentConnection = false;
        request.headers.set(HttpHeaders.acceptHeader, 'application/json');
        request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
        if (bearer != null) {
          if (bearer.isEmpty || bearer.length > 8192 || bearer.contains(RegExp(r'[\x00-\x20\x7f]'))) {
            request.abort();
            throw const ConnectionFailure(ConnectionState.authorizationRequired);
          }
          request.headers.set(HttpHeaders.authorizationHeader, 'Bearer $bearer');
        }
        if (body != null) {
          final data = utf8.encode(jsonEncode(body));
          if (data.length > 4096) {
            request.abort();
            throw const FormatException('Pairing request too large');
          }
          request.headers.contentType = ContentType.json;
          request.contentLength = data.length;
          request.add(data);
        } else if (method == 'POST') {
          request.contentLength = 0;
        }
        final response = await request.close();
        if (_closed) throw const ConnectionFailure(ConnectionState.authorizationRequired);
        final certificate = response.certificate;
        if (certificate == null || !_matches(certificate)) {
          throw const ConnectionFailure(ConnectionState.trustMismatch);
        }
        if (response.statusCode == 401 || response.statusCode == 403) {
          throw ConnectionFailure(ConnectionState.authorizationRequired, response.statusCode);
        }
        if (response.statusCode < 200 || response.statusCode >= 300) {
          throw ConnectionFailure(ConnectionState.unavailable, response.statusCode);
        }
        final max = path.startsWith('/api/v1/pairing/') ? 65536 : 1048576;
        if (response.contentLength > max) throw const FormatException('Response too large');
        final bytes = BytesBuilder(copy: false);
        await for (final chunk in response) {
          if (bytes.length + chunk.length > max) throw const FormatException('Response too large');
          bytes.add(chunk);
        }
        if (response.statusCode == 204 && bytes.isEmpty) return null;
        if (response.headers.contentType?.mimeType != 'application/json') throw const FormatException('Expected JSON');
        return jsonDecode(utf8.decode(bytes.takeBytes()));
      })().timeout(timeout, onTimeout: () {
        client.close(force: true);
        throw const ConnectionFailure(ConnectionState.offline);
      });
    } on HandshakeException {
      throw const ConnectionFailure(ConnectionState.trustMismatch);
    } on SocketException {
      throw const ConnectionFailure(ConnectionState.offline);
    } on HttpException {
      throw ConnectionFailure(mismatch ? ConnectionState.trustMismatch : ConnectionState.unavailable);
    } finally {
      _active.remove(client);
      client.close(force: true);
    }
  }

  // Use this actual pinned delegate for shell reads; a separate TLS preflight
  // does not protect a subsequent default HttpClient.
  Future<Object?> getJson(String path, String bearer) {
    if (!path.startsWith('/api/v1/') || path.contains(RegExp(r'[\\\s#]')) || !_hex.hasMatch(bearer)) {
      throw const FormatException('Invalid gateway request');
    }
    return _request('GET', path, bearer: bearer);
  }

  // Non-mutating authenticated check. Re-resolves DNS each time, verifies server UUID.
  Future<ConnectionState> probe(String bearer) async {
    try {
      final result = await _request('GET', '/api/v1/network', bearer: bearer);
      if (result is! Map<String, dynamic>) return ConnectionState.unavailable;
      final actual = ServerTrust.fromJson(result);
      if (actual.serverId != trust.serverId || actual.fingerprint != trust.fingerprint) {
        return ConnectionState.trustMismatch;
      }
      return ConnectionState.online;
    } on ConnectionFailure catch (e) {
      return e.state;
    } on FormatException {
      return ConnectionState.unavailable;
    }
  }
}

class PairClaim {
  final PairOffer offer;
  final String claimSecret;
  final String comparisonCode;
  final DateTime expiresAt;
  PairClaim._(this.offer, this.claimSecret, this.comparisonCode, this.expiresAt);
  @override
  String toString() => 'PairClaim [redacted]';
}

class PairingClient {
  final PinnedTransport transport;
  PairingClient(this.transport);
  void _same(PairOffer offer) {
    if (offer.trust.serverId != transport.trust.serverId ||
        offer.trust.fingerprint != transport.trust.fingerprint ||
        offer.trust.origin != transport.trust.origin) {
      throw const ConnectionFailure(ConnectionState.trustMismatch);
    }
    if (!offer.expiresAt.isAfter(transport.clock().toUtc())) {
      throw const FormatException('Pairing expired');
    }
  }
  Future<PairClaim> claim(PairOffer offer, String deviceName) async {
    _same(offer);
    if (deviceName.trim().isEmpty || deviceName.length > 80 ||
        deviceName.contains(RegExp(r'[\x00-\x1f\x7f]'))) {
      throw const FormatException('Invalid device name');
    }
    final result = await transport._request('POST',
        '/api/v1/pairing/offers/${offer.pairingId}/claim', body: {
      'serverId': offer.trust.serverId, 'fingerprint': offer.trust.fingerprint,
      'secret': offer.secret, 'deviceName': deviceName.trim(),
    });
    if (result is! Map<String, dynamic>) throw const FormatException('Invalid claim response');
    final secret = _text(result, 'claimSecret');
    final code = _text(result, 'comparisonCode');
    final expires = _expiry(result);
    if (canonicalId(_text(result, 'pairingId')) != offer.pairingId ||
        !_hex.hasMatch(secret) || !_code.hasMatch(code) ||
        expires.isAfter(offer.expiresAt) || !expires.isAfter(transport.clock().toUtc())) {
      throw const FormatException('Invalid claim response');
    }
    return PairClaim._(offer, secret, code, expires);
  }
  Future<String> poll(PairClaim claim) async {
    _same(claim.offer);
    final result = await transport._request('POST',
        '/api/v1/pairing/offers/${claim.offer.pairingId}/status',
        body: {'claimSecret': claim.claimSecret});
    if (result is! Map<String, dynamic>) throw const FormatException('Invalid pairing status');
    final state = _text(result, 'state');
    if (!['claimed', 'approved', 'rejected'].contains(state)) {
      throw const FormatException('Unexpected pairing state');
    }
    return state;
  }
  // Never auto-retry: the identity authority may already have enrolled the device.
  // Canonical session JSON is returned to lane 08/11 for validation and vault storage.
  Future<EnrolledSession> redeem(PairClaim claim) async {
    _same(claim.offer);
    final result = await transport._request('POST',
        '/api/v1/pairing/offers/${claim.offer.pairingId}/redeem',
        body: {'claimSecret': claim.claimSecret});
    if (result is! Map<String, dynamic>) throw const FormatException('Invalid session response');
    return EnrolledSession.fromJson(result, now: transport.clock());
  }
}

class EnrolledSession {
  final String userId, householdId, deviceId, sessionId, accessToken, refreshToken;
  final DateTime accessExpiresAt, refreshExpiresAt;
  EnrolledSession._(this.userId, this.householdId, this.deviceId, this.sessionId,
    this.accessToken, this.refreshToken, this.accessExpiresAt, this.refreshExpiresAt);
  factory EnrolledSession.fromJson(Map<String, dynamic> json, {DateTime? now, bool requireLiveAccess = true}) {
    final access = _text(json, 'accessToken'), refresh = _text(json, 'refreshToken');
    final ae = DateTime.parse(_text(json, 'accessExpiresAt')).toUtc();
    final re = DateTime.parse(_text(json, 'refreshExpiresAt')).toUtc();
    final current = (now ?? DateTime.now()).toUtc();
    if (!_hex.hasMatch(access) || !_hex.hasMatch(refresh) || access == refresh ||
        (requireLiveAccess && !ae.isAfter(current)) || !re.isAfter(current) || re.isBefore(ae)) {
      throw const FormatException('Invalid session response');
    }
    return EnrolledSession._(canonicalId(_text(json, 'userId')), canonicalId(_text(json, 'householdId')),
      canonicalId(_text(json, 'deviceId')), canonicalId(_text(json, 'sessionId')), access, refresh, ae, re);
  }
  Map<String, dynamic> toJson() => {'userId': userId, 'householdId': householdId, 'deviceId': deviceId,
    'sessionId': sessionId, 'accessToken': accessToken, 'refreshToken': refreshToken,
    'accessExpiresAt': accessExpiresAt.toIso8601String(), 'refreshExpiresAt': refreshExpiresAt.toIso8601String()};
  @override String toString() => 'EnrolledSession [redacted]';
}

/// No mutation queue; caller triggers a check on app resume/interface transitions.
/// Generation fence prevents stale in-flight results from overwriting selected server.
class ConnectionMonitor {
  final StreamController<ConnectionState> _states = StreamController.broadcast();
  Stream<ConnectionState> get states => _states.stream;
  int _generation = 0;
  Timer? _timer;
  bool _closed = false;
  void select(PinnedTransport transport, String bearer) {
    if (_closed) throw StateError('Monitor disposed');
    _timer?.cancel();
    final gen = ++_generation;
    var failures = 0;
    Future<void> check() async {
      if (_closed || gen != _generation) return;
      final state = await transport.probe(bearer);
      if (_closed || gen != _generation) return;
      _states.add(state);
      if (state == ConnectionState.trustMismatch || state == ConnectionState.authorizationRequired) return;
      failures = state == ConnectionState.online ? 0 : (failures + 1).clamp(0, 5).toInt();
      _timer = Timer(Duration(seconds: state == ConnectionState.online ? 15 : 1 << failures), check);
    }
    unawaited(check());
  }
  void stop() { ++_generation; _timer?.cancel(); }
  Future<void> dispose() async {
    _closed = true;
    stop();
    await _states.close();
  }
}
