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
  try {
    final decoded = jsonDecode(value);
    if (decoded is! Map<String, dynamic>) throw const FormatException('Invalid JSON object');
    return decoded;
  } on FormatException {
    throw const FormatException('Invalid JSON object');
  }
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

enum NetworkPathKind { direct, derpRelay, peerRelay, unknown }

/// Observed host path, not identity, LAN proof or a throughput guarantee.
class PathObservation {
  final NetworkPathKind path;
  final DateTime observedAt;
  const PathObservation(this.path, this.observedAt);
  factory PathObservation.fromJson(Map<String, dynamic> json) {
    final path = switch (_text(json, 'path')) {
      'direct' => NetworkPathKind.direct,
      'derp_relay' => NetworkPathKind.derpRelay,
      'peer_relay' => NetworkPathKind.peerRelay,
      'unknown' => NetworkPathKind.unknown,
      _ => throw const FormatException('Invalid path observation'),
    };
    final raw = _text(json, 'observedAt');
    if (!RegExp(r'^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,9})?(?:Z|[+-]\d{2}:\d{2})
  final ConnectionState state;
  final int? status;
  const ConnectionFailure(this.state, [this.status]);
  @override
  String toString() => 'ConnectionFailure(${state.name})';
}

/// Non-secret response metadata, supplied before the first payload byte.
class DownloadMetadata {
  final int status;
  final int? length;
  final String contentType;
  final String? etag, contentRange;
  const DownloadMetadata(this.status, this.length, this.contentType, this.etag, this.contentRange);
}
class DownloadReceipt {
  final DownloadMetadata metadata;
  final int bytes;
  const DownloadReceipt(this.metadata, this.bytes);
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
      : clock = clock ?? DateTime.now {
    if (timeout <= Duration.zero || timeout > const Duration(minutes: 10)) {
      throw const FormatException('Invalid connection timeout');
    }
  }

  bool _matches(X509Certificate cert) {
    final now = clock().toUtc();
    return !now.isBefore(cert.startValidity.toUtc()) && now.isBefore(cert.endValidity.toUtc()) &&
      sha256.convert(cert.der).toString() == trust.fingerprint;
  }

  static const _methods = {'GET', 'POST', 'PUT', 'PATCH', 'DELETE'};
  static const _maxJson = 1048576;
  static const _maxUploadChunk = 64 * 1024 * 1024;
  static const _maxConcurrent = 8;

  Uri _target(String path) {
    if (path.length > 8192 || !path.startsWith('/api/v1/') ||
        path.contains(RegExp(r'[\\\x00-\x20\x7f#]'))) {
      throw const FormatException('Invalid gateway path');
    }
    // Check the raw path before URI resolution can normalize dot segments.
    final rawPath = path.split('?').first;
    for (final raw in rawPath.substring(1).split('/')) {
      final part = Uri.decodeComponent(raw);
      if (part.isEmpty || part == '.' || part == '..' ||
          part.contains(RegExp(r'[/\\%\x00-\x1f\x7f]'))) {
        throw const FormatException('Invalid gateway path');
      }
    }
    final uri = trust.origin.resolve(path);
    if (uri.origin != trust.origin.origin || !uri.path.startsWith('/api/v1/') ||
        uri.hasFragment) throw const FormatException('Invalid gateway path');
    return uri;
  }

  static void _bearer(String? token) {
    if (token != null && !_hex.hasMatch(token)) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired);
    }
  }

  static void _header(String value) {
    if (value.isEmpty || value.length > 512 ||
        value.contains(RegExp(r'[^\x20-\x7e]'))) {
      throw const FormatException('Invalid request header');
    }
  }

  /// Single operation, single explicitly pinned TLS connection. Never follows
  /// redirects or retries a mutation. The caller supplies stable idempotency
  /// keys when the endpoint requires them. No arbitrary header or URL injection.
  Future<T> _exchange<T>(String method, String path, {
    String? bearer, String? idempotencyKey, String? range, String? ifMatch,
    int? uploadOffset, int? length, ContentType? contentType,
    Stream<List<int>>? payload, required Duration deadline,
    required Future<T> Function(HttpClientResponse, void Function()) consume,
    String accept = 'application/json',
  }) async {
    final uri = _target(path);
    if (!_methods.contains(method)) throw const FormatException('Invalid gateway method');
    if (deadline <= Duration.zero || deadline > const Duration(minutes: 10)) {
      throw const FormatException('Invalid operation deadline');
    }
    _bearer(bearer);
    if (idempotencyKey != null) {
      if (idempotencyKey.length > 128 || idempotencyKey.contains(' ')) {
        throw const FormatException('Invalid idempotency key');
      }
      _header(idempotencyKey);
    }
    if (ifMatch != null) _header(ifMatch);
    if (_closed) throw const ConnectionFailure(ConnectionState.authorizationRequired);
    if (_active.length >= _maxConcurrent) {
      throw const ConnectionFailure(ConnectionState.unavailable, 429);
    }
    final client = HttpClient(context: SecurityContext(withTrustedRoots: false));
    client.connectionTimeout = timeout;
    client.findProxy = (_) => 'DIRECT';
    client.autoUncompress = false;
    _active.add(client);
    var authenticated = false;
    var mismatch = false;
    var expired = false;
    void check() {
      if (_closed) throw const ConnectionFailure(ConnectionState.authorizationRequired);
      if (expired) throw const ConnectionFailure(ConnectionState.offline);
    }
    client.badCertificateCallback = (cert, host, port) {
      authenticated = !_closed && !expired &&
        host.toLowerCase() == trust.origin.host.toLowerCase() &&
        port == trust.origin.port && _matches(cert);
      mismatch = !authenticated;
      return authenticated;
    };
    try {
      return await (() async {
        final request = await client.openUrl(method, uri);
        check();
        if (!authenticated) {
          request.abort();
          throw const ConnectionFailure(ConnectionState.trustMismatch);
        }
        request.followRedirects = false;
        request.persistentConnection = false;
        request.headers.set(HttpHeaders.acceptHeader, accept);
        request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
        if (bearer != null) request.headers.set(HttpHeaders.authorizationHeader, 'Bearer $bearer');
        if (idempotencyKey != null) request.headers.set('Idempotency-Key', idempotencyKey);
        if (range != null) request.headers.set('Range', range);
        if (ifMatch != null) request.headers.set('If-Match', ifMatch);
        if (uploadOffset != null) request.headers.set('Upload-Offset', uploadOffset.toString());
        if (payload != null) {
          request.headers.contentType = contentType;
          final declared = length!;
          request.contentLength = declared;
          var sent = 0;
          // A finite declared length and backpressure; no entire-file buffering.
          await for (final chunk in payload.timeout(deadline)) {
            check();
            if (chunk.length > _maxJson || sent + chunk.length > declared) {
              request.abort();
              throw const FormatException('Invalid upload length or chunk size');
            }
            sent += chunk.length;
            request.add(chunk);
            await request.flush();
          }
          check();
          if (sent != declared) {
            request.abort();
            throw const FormatException('Upload shorter than declared length');
          }
        } else if (method != 'GET') {
          request.contentLength = 0;
        }
        final response = await request.close();
        check();
        final certificate = response.certificate;
        if (certificate == null || !_matches(certificate)) {
          throw const ConnectionFailure(ConnectionState.trustMismatch);
        }
        if (response.statusCode == 401 || response.statusCode == 403) {
          throw ConnectionFailure(ConnectionState.authorizationRequired, response.statusCode);
        }
        if (response.statusCode < 200 || response.statusCode >= 300) {
          // Includes redirects; do not consume or forward a Location header.
          throw ConnectionFailure(ConnectionState.unavailable, response.statusCode);
        }
        final encoding = response.headers.value(HttpHeaders.contentEncodingHeader);
        if (encoding != null && encoding.toLowerCase() != 'identity') {
          throw const FormatException('Unexpected content encoding');
        }
        final result = await consume(response, check);
        check();
        return result;
      })().timeout(deadline, onTimeout: () {
        expired = true;
        client.close(force: true);
        throw const ConnectionFailure(ConnectionState.offline);
      });
    } on HandshakeException {
      check();
      throw const ConnectionFailure(ConnectionState.trustMismatch);
    } on SocketException {
      check();
      throw const ConnectionFailure(ConnectionState.offline);
    } on TimeoutException {
      throw const ConnectionFailure(ConnectionState.offline);
    } on HttpException {
      check();
      throw ConnectionFailure(mismatch ? ConnectionState.trustMismatch : ConnectionState.unavailable);
    } finally {
      expired = true;
      _active.remove(client);
      client.close(force: true);
    }
  }

  Future<Object?> _readJson(HttpClientResponse response, void Function() check, int max) async {
    if (response.contentLength > max) throw const FormatException('Response too large');
    final bytes = BytesBuilder(copy: false);
    await for (final chunk in response) {
      check();
      if (bytes.length + chunk.length > max) throw const FormatException('Response too large');
      bytes.add(chunk);
    }
    if (response.statusCode == 204 && bytes.isEmpty) return null;
    if (response.headers.contentType?.mimeType != 'application/json') {
      throw const FormatException('Expected JSON');
    }
    try {
      return jsonDecode(utf8.decode(bytes.takeBytes()));
    } on FormatException {
      // jsonDecode can include sensitive input in the exception's source.
      throw const FormatException('Invalid gateway JSON response');
    }
  }

  Future<Object?> _request(String method, String path,
      {Map<String, Object?>? body, String? bearer, String? idempotencyKey}) async {
    final max = path.startsWith('/api/v1/pairing/') ? 4096 : _maxJson;
    if (body != null && method == 'GET') throw const FormatException('GET cannot have a JSON body');
    final data = body == null ? null : utf8.encode(jsonEncode(body));
    if (data != null && data.length > max) throw const FormatException('JSON request too large');
    return _exchange(method, path, bearer: bearer, idempotencyKey: idempotencyKey,
      length: data?.length, contentType: ContentType.json,
      payload: data == null ? null : Stream.value(data), deadline: timeout,
      consume: (response, check) => _readJson(response, check,
        path.startsWith('/api/v1/pairing/') ? 65536 : _maxJson));
  }

  /// Public shell transport: same-origin JSON, exact pin, bounded body/response,
  /// query preservation, status-preserving failures, 204 -> null. Authenticated
  /// requests require an opaque lane 08 access token. The only credential-only
  /// route exposed here is refresh; pairing uses its separate typed client.
  Future<Object?> requestJson(String method, String path, {
    Map<String, Object?>? body, String? bearer, String? idempotencyKey,
  }) {
    if (bearer == null) {
      if (method != 'POST' || path != '/api/v1/auth/refresh' ||
          body == null || body.length != 1 ||
          body['refreshToken'] is! String || !_hex.hasMatch(body['refreshToken'] as String)) {
        throw const ConnectionFailure(ConnectionState.authorizationRequired);
      }
    }
    return _request(method, path, body: body, bearer: bearer, idempotencyKey: idempotencyKey);
  }

  Future<Object?> getJson(String path, String bearer) =>
    requestJson('GET', path, bearer: bearer);

  /// Acknowledges remote logout only for exact HTTP 204 with no content.
  /// A successful JSON null or any other 2xx is not a revocation confirmation.
  Future<void> logout(String bearer) => requestNoContent('POST',
    '/api/v1/auth/logout', bearer: bearer);

  /// Use for explicitly documented 204-only gateway mutations. Retains the
  /// same TLS pin, bounded JSON request, origin, deadline and error semantics.
  Future<void> requestNoContent(String method, String path, {
    required String bearer, Map<String, Object?>? body, String? idempotencyKey,
  }) async {
    if (!{'POST', 'PUT', 'PATCH', 'DELETE'}.contains(method)) {
      throw const FormatException('Expected a mutation');
    }
    final data = body == null ? null : utf8.encode(jsonEncode(body));
    final max = path.startsWith('/api/v1/pairing/') ? 4096 : _maxJson;
    if (data != null && data.length > max) {
      throw const FormatException('JSON request too large');
    }
    await _exchange<void>(method, path, bearer: bearer,
      idempotencyKey: idempotencyKey, length: data?.length,
      contentType: ContentType.json, payload: data == null ? null : Stream.value(data),
      deadline: timeout, consume: (response, check) async {
        if (response.statusCode != HttpStatus.noContent || response.contentLength > 0) {
          throw ConnectionFailure(ConnectionState.unavailable, response.statusCode);
        }
        await for (final chunk in response) {
          check();
          if (chunk.isNotEmpty) throw const FormatException('Expected empty response');
        }
      });
  }

  /// Lane 08 rotates the refresh token once and keeps session/device/user IDs.
  /// Never auto-retry this operation, even on timeout or lost response.
  Future<EnrolledSession> refresh(EnrolledSession previous) async {
    if (!previous.refreshExpiresAt.isAfter(clock().toUtc())) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired, 401);
    }
    final result = await requestJson('POST', '/api/v1/auth/refresh',
      body: {'refreshToken': previous.refreshToken});
    if (result is! Map<String, dynamic>) throw const FormatException('Invalid session response');
    final next = EnrolledSession.fromJson(result, now: clock());
    if (next.userId != previous.userId || next.householdId != previous.householdId ||
        next.deviceId != previous.deviceId || next.sessionId != previous.sessionId ||
        next.refreshToken == previous.refreshToken || next.accessToken == previous.accessToken ||
        next.refreshExpiresAt != previous.refreshExpiresAt) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired);
    }
    return next;
  }

  /// One bounded octet-stream chunk for lane 04 PATCH or lane 05 PUT.
  /// Source chunks must be <= 1 MiB; total <= 64 MiB and exact Content-Length.
  /// Resume only by querying the server's authoritative offset after failure.
  Future<Object?> uploadChunk(String method, String path, {
    required String bearer, required int offset, required int length,
    required Stream<List<int>> source, String? idempotencyKey,
    Duration deadline = const Duration(minutes: 2),
  }) {
    if (!{'PATCH', 'PUT'}.contains(method) || offset < 0 || length <= 0 ||
        length > _maxUploadChunk) throw const FormatException('Invalid upload chunk');
    return _exchange(method, path, bearer: bearer, idempotencyKey: idempotencyKey,
      uploadOffset: offset, length: length, contentType: ContentType.binary,
      payload: source, deadline: deadline,
      consume: (response, check) => _readJson(response, check, _maxJson));
  }

  /// Bounded streamed download into caller-owned staging. No file is committed
  /// by this transport; caller checks final integrity, version and authorization.
  /// An explicit range requires a matching 206 Content-Range; a 200 is rejected.
  Future<DownloadReceipt> download(String path, {
    required String bearer, required int maxBytes,
    required FutureOr<void> Function(DownloadMetadata) onHeaders,
    required FutureOr<void> Function(List<int>) onChunk,
    int? rangeStart, int? rangeEnd, String? ifMatch,
    Duration deadline = const Duration(minutes: 2),
  }) {
    if (maxBytes <= 0 || maxBytes > (1 << 40) ||
        (rangeStart == null) != (rangeEnd == null) ||
        (rangeStart != null && rangeEnd != null && (rangeStart < 0 || rangeEnd < rangeStart ||
          rangeEnd - rangeStart >= maxBytes))) {
      throw const FormatException('Invalid download bounds');
    }
    final range = rangeStart == null ? null : 'bytes=$rangeStart-$rangeEnd';
    return _exchange('GET', path, bearer: bearer, range: range, ifMatch: ifMatch,
      deadline: deadline, accept: '*/*', consume: (response, check) async {
        if (response.statusCode != (range == null ? 200 : 206)) {
          throw ConnectionFailure(ConnectionState.unavailable, response.statusCode);
        }
        int? expected = response.contentLength < 0 ? null : response.contentLength;
        final contentRange = response.headers.value('Content-Range');
        if (range != null) {
          final match = RegExp(r'^bytes ([0-9]+)-([0-9]+)/([0-9]+)$').firstMatch(contentRange ?? '');
          final start = int.tryParse(match?.group(1) ?? '');
          final end = int.tryParse(match?.group(2) ?? '');
          final total = int.tryParse(match?.group(3) ?? '');
          if (start == null || end == null || total == null || start != rangeStart ||
              end < start || end >= total || end > rangeEnd! ||
              (end != rangeEnd && end != total - 1)) {
            throw const FormatException('Unexpected Content-Range');
          }
          final count = end - start + 1;
          if (expected != null && expected != count) throw const FormatException('Range length mismatch');
          expected = count;
        } else if (contentRange != null) {
          throw const FormatException('Unexpected partial content');
        }
        if (expected != null && expected > maxBytes) throw const FormatException('Download too large');
        final metadata = DownloadMetadata(response.statusCode, expected,
          response.headers.contentType?.mimeType ?? 'application/octet-stream',
          response.headers.value('ETag'), contentRange);
        await onHeaders(metadata);
        check();
        var count = 0;
        await for (final chunk in response) {
          check();
          if (count + chunk.length > maxBytes ||
              (expected != null && count + chunk.length > expected)) {
            throw const FormatException('Download length exceeded');
          }
          await onChunk(chunk);
          check();
          count += chunk.length;
        }
        if (expected != null && count != expected) throw const FormatException('Incomplete download');
        return DownloadReceipt(metadata, count);
      });
  }

  /// Explicit user-requested diagnostic. Verify the selected server first.
  /// Response time includes DNS, TLS and server processing; do not estimate
  /// throughput or classify an unknown path as LAN. A failed optional path
  /// request does not imply connectivity loss; revoked sessions still stop.
  Future<ConnectionInspection> inspectConnection(String bearer) async {
    final stopwatch = Stopwatch()..start();
    final state = await probe(bearer);
    stopwatch.stop();
    if (state != ConnectionState.online) return ConnectionInspection(state);
    try {
      final result = await getJson('/api/v1/network/path', bearer);
      if (result is! Map<String, dynamic>) {
        return ConnectionInspection(state, responseTime: stopwatch.elapsed);
      }
      return ConnectionInspection(state, responseTime: stopwatch.elapsed,
        path: PathObservation.fromJson(result));
    } on ConnectionFailure catch (error) {
      if (error.state == ConnectionState.authorizationRequired ||
          error.state == ConnectionState.trustMismatch || _closed) {
        return ConnectionInspection(error.state);
      }
    } on FormatException {
      // Optional diagnostic unsupported or malformed.
    }
    return ConnectionInspection(state, responseTime: stopwatch.elapsed);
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
).hasMatch(raw)) {
      throw const FormatException('Invalid observation timestamp');
    }
    final timestamp = DateTime.tryParse(raw)?.toUtc();
    if (timestamp == null) throw const FormatException('Invalid observation timestamp');
    return PathObservation(path, timestamp);
  }
}
class ConnectionInspection {
  final ConnectionState state;
  final Duration? responseTime;
  final PathObservation? path;
  const ConnectionInspection(this.state, {this.responseTime, this.path});
}

class ConnectionFailure implements Exception {
  final ConnectionState state;
  final int? status;
  const ConnectionFailure(this.state, [this.status]);
  @override
  String toString() => 'ConnectionFailure(${state.name})';
}

/// Non-secret response metadata, supplied before the first payload byte.
class DownloadMetadata {
  final int status;
  final int? length;
  final String contentType;
  final String? etag, contentRange;
  const DownloadMetadata(this.status, this.length, this.contentType, this.etag, this.contentRange);
}
class DownloadReceipt {
  final DownloadMetadata metadata;
  final int bytes;
  const DownloadReceipt(this.metadata, this.bytes);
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
      : clock = clock ?? DateTime.now {
    if (timeout <= Duration.zero || timeout > const Duration(minutes: 10)) {
      throw const FormatException('Invalid connection timeout');
    }
  }

  bool _matches(X509Certificate cert) {
    final now = clock().toUtc();
    return !now.isBefore(cert.startValidity.toUtc()) && now.isBefore(cert.endValidity.toUtc()) &&
      sha256.convert(cert.der).toString() == trust.fingerprint;
  }

  static const _methods = {'GET', 'POST', 'PUT', 'PATCH', 'DELETE'};
  static const _maxJson = 1048576;
  static const _maxUploadChunk = 64 * 1024 * 1024;
  static const _maxConcurrent = 8;

  Uri _target(String path) {
    if (path.length > 8192 || !path.startsWith('/api/v1/') ||
        path.contains(RegExp(r'[\\\x00-\x20\x7f#]'))) {
      throw const FormatException('Invalid gateway path');
    }
    // Check the raw path before URI resolution can normalize dot segments.
    final rawPath = path.split('?').first;
    for (final raw in rawPath.substring(1).split('/')) {
      final part = Uri.decodeComponent(raw);
      if (part.isEmpty || part == '.' || part == '..' ||
          part.contains(RegExp(r'[/\\%\x00-\x1f\x7f]'))) {
        throw const FormatException('Invalid gateway path');
      }
    }
    final uri = trust.origin.resolve(path);
    if (uri.origin != trust.origin.origin || !uri.path.startsWith('/api/v1/') ||
        uri.hasFragment) throw const FormatException('Invalid gateway path');
    return uri;
  }

  static void _bearer(String? token) {
    if (token != null && !_hex.hasMatch(token)) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired);
    }
  }

  static void _header(String value) {
    if (value.isEmpty || value.length > 512 ||
        value.contains(RegExp(r'[^\x20-\x7e]'))) {
      throw const FormatException('Invalid request header');
    }
  }

  /// Single operation, single explicitly pinned TLS connection. Never follows
  /// redirects or retries a mutation. The caller supplies stable idempotency
  /// keys when the endpoint requires them. No arbitrary header or URL injection.
  Future<T> _exchange<T>(String method, String path, {
    String? bearer, String? idempotencyKey, String? range, String? ifMatch,
    int? uploadOffset, int? length, ContentType? contentType,
    Stream<List<int>>? payload, required Duration deadline,
    required Future<T> Function(HttpClientResponse, void Function()) consume,
    String accept = 'application/json',
  }) async {
    final uri = _target(path);
    if (!_methods.contains(method)) throw const FormatException('Invalid gateway method');
    if (deadline <= Duration.zero || deadline > const Duration(minutes: 10)) {
      throw const FormatException('Invalid operation deadline');
    }
    _bearer(bearer);
    if (idempotencyKey != null) {
      if (idempotencyKey.length > 128 || idempotencyKey.contains(' ')) {
        throw const FormatException('Invalid idempotency key');
      }
      _header(idempotencyKey);
    }
    if (ifMatch != null) _header(ifMatch);
    if (_closed) throw const ConnectionFailure(ConnectionState.authorizationRequired);
    if (_active.length >= _maxConcurrent) {
      throw const ConnectionFailure(ConnectionState.unavailable, 429);
    }
    final client = HttpClient(context: SecurityContext(withTrustedRoots: false));
    client.connectionTimeout = timeout;
    client.findProxy = (_) => 'DIRECT';
    client.autoUncompress = false;
    _active.add(client);
    var authenticated = false;
    var mismatch = false;
    var expired = false;
    void check() {
      if (_closed) throw const ConnectionFailure(ConnectionState.authorizationRequired);
      if (expired) throw const ConnectionFailure(ConnectionState.offline);
    }
    client.badCertificateCallback = (cert, host, port) {
      authenticated = !_closed && !expired &&
        host.toLowerCase() == trust.origin.host.toLowerCase() &&
        port == trust.origin.port && _matches(cert);
      mismatch = !authenticated;
      return authenticated;
    };
    try {
      return await (() async {
        final request = await client.openUrl(method, uri);
        check();
        if (!authenticated) {
          request.abort();
          throw const ConnectionFailure(ConnectionState.trustMismatch);
        }
        request.followRedirects = false;
        request.persistentConnection = false;
        request.headers.set(HttpHeaders.acceptHeader, accept);
        request.headers.set(HttpHeaders.acceptEncodingHeader, 'identity');
        if (bearer != null) request.headers.set(HttpHeaders.authorizationHeader, 'Bearer $bearer');
        if (idempotencyKey != null) request.headers.set('Idempotency-Key', idempotencyKey);
        if (range != null) request.headers.set('Range', range);
        if (ifMatch != null) request.headers.set('If-Match', ifMatch);
        if (uploadOffset != null) request.headers.set('Upload-Offset', uploadOffset.toString());
        if (payload != null) {
          request.headers.contentType = contentType;
          final declared = length!;
          request.contentLength = declared;
          var sent = 0;
          // A finite declared length and backpressure; no entire-file buffering.
          await for (final chunk in payload.timeout(deadline)) {
            check();
            if (chunk.length > _maxJson || sent + chunk.length > declared) {
              request.abort();
              throw const FormatException('Invalid upload length or chunk size');
            }
            sent += chunk.length;
            request.add(chunk);
            await request.flush();
          }
          check();
          if (sent != declared) {
            request.abort();
            throw const FormatException('Upload shorter than declared length');
          }
        } else if (method != 'GET') {
          request.contentLength = 0;
        }
        final response = await request.close();
        check();
        final certificate = response.certificate;
        if (certificate == null || !_matches(certificate)) {
          throw const ConnectionFailure(ConnectionState.trustMismatch);
        }
        if (response.statusCode == 401 || response.statusCode == 403) {
          throw ConnectionFailure(ConnectionState.authorizationRequired, response.statusCode);
        }
        if (response.statusCode < 200 || response.statusCode >= 300) {
          // Includes redirects; do not consume or forward a Location header.
          throw ConnectionFailure(ConnectionState.unavailable, response.statusCode);
        }
        final encoding = response.headers.value(HttpHeaders.contentEncodingHeader);
        if (encoding != null && encoding.toLowerCase() != 'identity') {
          throw const FormatException('Unexpected content encoding');
        }
        final result = await consume(response, check);
        check();
        return result;
      })().timeout(deadline, onTimeout: () {
        expired = true;
        client.close(force: true);
        throw const ConnectionFailure(ConnectionState.offline);
      });
    } on HandshakeException {
      check();
      throw const ConnectionFailure(ConnectionState.trustMismatch);
    } on SocketException {
      check();
      throw const ConnectionFailure(ConnectionState.offline);
    } on TimeoutException {
      throw const ConnectionFailure(ConnectionState.offline);
    } on HttpException {
      check();
      throw ConnectionFailure(mismatch ? ConnectionState.trustMismatch : ConnectionState.unavailable);
    } finally {
      expired = true;
      _active.remove(client);
      client.close(force: true);
    }
  }

  Future<Object?> _readJson(HttpClientResponse response, void Function() check, int max) async {
    if (response.contentLength > max) throw const FormatException('Response too large');
    final bytes = BytesBuilder(copy: false);
    await for (final chunk in response) {
      check();
      if (bytes.length + chunk.length > max) throw const FormatException('Response too large');
      bytes.add(chunk);
    }
    if (response.statusCode == 204 && bytes.isEmpty) return null;
    if (response.headers.contentType?.mimeType != 'application/json') {
      throw const FormatException('Expected JSON');
    }
    try {
      return jsonDecode(utf8.decode(bytes.takeBytes()));
    } on FormatException {
      // jsonDecode can include sensitive input in the exception's source.
      throw const FormatException('Invalid gateway JSON response');
    }
  }

  Future<Object?> _request(String method, String path,
      {Map<String, Object?>? body, String? bearer, String? idempotencyKey}) async {
    final max = path.startsWith('/api/v1/pairing/') ? 4096 : _maxJson;
    if (body != null && method == 'GET') throw const FormatException('GET cannot have a JSON body');
    final data = body == null ? null : utf8.encode(jsonEncode(body));
    if (data != null && data.length > max) throw const FormatException('JSON request too large');
    return _exchange(method, path, bearer: bearer, idempotencyKey: idempotencyKey,
      length: data?.length, contentType: ContentType.json,
      payload: data == null ? null : Stream.value(data), deadline: timeout,
      consume: (response, check) => _readJson(response, check,
        path.startsWith('/api/v1/pairing/') ? 65536 : _maxJson));
  }

  /// Public shell transport: same-origin JSON, exact pin, bounded body/response,
  /// query preservation, status-preserving failures, 204 -> null. Authenticated
  /// requests require an opaque lane 08 access token. The only credential-only
  /// route exposed here is refresh; pairing uses its separate typed client.
  Future<Object?> requestJson(String method, String path, {
    Map<String, Object?>? body, String? bearer, String? idempotencyKey,
  }) {
    if (bearer == null) {
      if (method != 'POST' || path != '/api/v1/auth/refresh' ||
          body == null || body.length != 1 ||
          body['refreshToken'] is! String || !_hex.hasMatch(body['refreshToken'] as String)) {
        throw const ConnectionFailure(ConnectionState.authorizationRequired);
      }
    }
    return _request(method, path, body: body, bearer: bearer, idempotencyKey: idempotencyKey);
  }

  Future<Object?> getJson(String path, String bearer) =>
    requestJson('GET', path, bearer: bearer);

  /// Acknowledges remote logout only for exact HTTP 204 with no content.
  /// A successful JSON null or any other 2xx is not a revocation confirmation.
  Future<void> logout(String bearer) => requestNoContent('POST',
    '/api/v1/auth/logout', bearer: bearer);

  /// Use for explicitly documented 204-only gateway mutations. Retains the
  /// same TLS pin, bounded JSON request, origin, deadline and error semantics.
  Future<void> requestNoContent(String method, String path, {
    required String bearer, Map<String, Object?>? body, String? idempotencyKey,
  }) async {
    if (!{'POST', 'PUT', 'PATCH', 'DELETE'}.contains(method)) {
      throw const FormatException('Expected a mutation');
    }
    final data = body == null ? null : utf8.encode(jsonEncode(body));
    final max = path.startsWith('/api/v1/pairing/') ? 4096 : _maxJson;
    if (data != null && data.length > max) {
      throw const FormatException('JSON request too large');
    }
    await _exchange<void>(method, path, bearer: bearer,
      idempotencyKey: idempotencyKey, length: data?.length,
      contentType: ContentType.json, payload: data == null ? null : Stream.value(data),
      deadline: timeout, consume: (response, check) async {
        if (response.statusCode != HttpStatus.noContent || response.contentLength > 0) {
          throw ConnectionFailure(ConnectionState.unavailable, response.statusCode);
        }
        await for (final chunk in response) {
          check();
          if (chunk.isNotEmpty) throw const FormatException('Expected empty response');
        }
      });
  }

  /// Lane 08 rotates the refresh token once and keeps session/device/user IDs.
  /// Never auto-retry this operation, even on timeout or lost response.
  Future<EnrolledSession> refresh(EnrolledSession previous) async {
    if (!previous.refreshExpiresAt.isAfter(clock().toUtc())) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired, 401);
    }
    final result = await requestJson('POST', '/api/v1/auth/refresh',
      body: {'refreshToken': previous.refreshToken});
    if (result is! Map<String, dynamic>) throw const FormatException('Invalid session response');
    final next = EnrolledSession.fromJson(result, now: clock());
    if (next.userId != previous.userId || next.householdId != previous.householdId ||
        next.deviceId != previous.deviceId || next.sessionId != previous.sessionId ||
        next.refreshToken == previous.refreshToken || next.accessToken == previous.accessToken ||
        next.refreshExpiresAt != previous.refreshExpiresAt) {
      throw const ConnectionFailure(ConnectionState.authorizationRequired);
    }
    return next;
  }

  /// One bounded octet-stream chunk for lane 04 PATCH or lane 05 PUT.
  /// Source chunks must be <= 1 MiB; total <= 64 MiB and exact Content-Length.
  /// Resume only by querying the server's authoritative offset after failure.
  Future<Object?> uploadChunk(String method, String path, {
    required String bearer, required int offset, required int length,
    required Stream<List<int>> source, String? idempotencyKey,
    Duration deadline = const Duration(minutes: 2),
  }) {
    if (!{'PATCH', 'PUT'}.contains(method) || offset < 0 || length <= 0 ||
        length > _maxUploadChunk) throw const FormatException('Invalid upload chunk');
    return _exchange(method, path, bearer: bearer, idempotencyKey: idempotencyKey,
      uploadOffset: offset, length: length, contentType: ContentType.binary,
      payload: source, deadline: deadline,
      consume: (response, check) => _readJson(response, check, _maxJson));
  }

  /// Bounded streamed download into caller-owned staging. No file is committed
  /// by this transport; caller checks final integrity, version and authorization.
  /// An explicit range requires a matching 206 Content-Range; a 200 is rejected.
  Future<DownloadReceipt> download(String path, {
    required String bearer, required int maxBytes,
    required FutureOr<void> Function(DownloadMetadata) onHeaders,
    required FutureOr<void> Function(List<int>) onChunk,
    int? rangeStart, int? rangeEnd, String? ifMatch,
    Duration deadline = const Duration(minutes: 2),
  }) {
    if (maxBytes <= 0 || maxBytes > (1 << 40) ||
        (rangeStart == null) != (rangeEnd == null) ||
        (rangeStart != null && rangeEnd != null && (rangeStart < 0 || rangeEnd < rangeStart ||
          rangeEnd - rangeStart >= maxBytes))) {
      throw const FormatException('Invalid download bounds');
    }
    final range = rangeStart == null ? null : 'bytes=$rangeStart-$rangeEnd';
    return _exchange('GET', path, bearer: bearer, range: range, ifMatch: ifMatch,
      deadline: deadline, accept: '*/*', consume: (response, check) async {
        if (response.statusCode != (range == null ? 200 : 206)) {
          throw ConnectionFailure(ConnectionState.unavailable, response.statusCode);
        }
        int? expected = response.contentLength < 0 ? null : response.contentLength;
        final contentRange = response.headers.value('Content-Range');
        if (range != null) {
          final match = RegExp(r'^bytes ([0-9]+)-([0-9]+)/([0-9]+)$').firstMatch(contentRange ?? '');
          final start = int.tryParse(match?.group(1) ?? '');
          final end = int.tryParse(match?.group(2) ?? '');
          final total = int.tryParse(match?.group(3) ?? '');
          if (start == null || end == null || total == null || start != rangeStart ||
              end < start || end >= total || end > rangeEnd! ||
              (end != rangeEnd && end != total - 1)) {
            throw const FormatException('Unexpected Content-Range');
          }
          final count = end - start + 1;
          if (expected != null && expected != count) throw const FormatException('Range length mismatch');
          expected = count;
        } else if (contentRange != null) {
          throw const FormatException('Unexpected partial content');
        }
        if (expected != null && expected > maxBytes) throw const FormatException('Download too large');
        final metadata = DownloadMetadata(response.statusCode, expected,
          response.headers.contentType?.mimeType ?? 'application/octet-stream',
          response.headers.value('ETag'), contentRange);
        await onHeaders(metadata);
        check();
        var count = 0;
        await for (final chunk in response) {
          check();
          if (count + chunk.length > maxBytes ||
              (expected != null && count + chunk.length > expected)) {
            throw const FormatException('Download length exceeded');
          }
          await onChunk(chunk);
          check();
          count += chunk.length;
        }
        if (expected != null && count != expected) throw const FormatException('Incomplete download');
        return DownloadReceipt(metadata, count);
      });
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
