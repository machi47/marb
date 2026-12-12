library;
import 'dart:async';
import 'dart:convert';
import 'dart:io';

enum CapabilityState { available, degraded, unavailable, unsupported }
class MarbCapability {
  const MarbCapability(this.id, this.state, this.reason, this.version);
  final String id;
  final CapabilityState state;
  final String? reason, version;
  factory MarbCapability.fromJson(Object? value) {
    final json = jsonObject(value);
    return MarbCapability(requiredString(json['id']),
      CapabilityState.values.byName(requiredString(json['state']).toLowerCase()),
      optionalString(json['reason']), optionalString(json['version']));
  }
}
Map<String, dynamic> jsonObject(Object? value) {
  if (value is! Map<String, dynamic>) throw const FormatException('Invalid gateway response');
  return value;
}
String requiredString(Object? value) {
  if (value is! String || value.trim().isEmpty) throw const FormatException('Invalid gateway response');
  return value;
}
String? optionalString(Object? value) => value == null ? null : requiredString(value);
class MarbServer {
  const MarbServer(this.id, this.displayName, this.apiVersion, this.capabilities);
  final String id, displayName, apiVersion;
  final List<MarbCapability> capabilities;
  factory MarbServer.fromJson(Object? value) {
    final json = jsonObject(value);
    final raw = json['capabilities'];
    if (raw is! List) throw const FormatException('Invalid capabilities');
    final caps = raw.map(MarbCapability.fromJson).toList();
    if (caps.map((c) => c.id).toSet().length != caps.length) throw const FormatException('Duplicate capabilities');
    return MarbServer(requiredString(json['id']), requiredString(json['displayName']),
      requiredString(json['apiVersion']), List.unmodifiable(caps));
  }
  CapabilityState stateFor(String id) {
    for (final capability in capabilities) {
      if (capability.id == id) return capability.state;
    }
    return CapabilityState.unavailable;
  }
}
class MarbApiException implements Exception {
  const MarbApiException(this.status, this.message);
  final int status;
  final String message;
  @override
  String toString() => message;
}
Uri gatewayOrigin(String value) {
  final uri = Uri.parse(value.trim());
  if (uri.scheme != 'https' || !uri.hasAuthority || uri.host.isEmpty || uri.userInfo.isNotEmpty ||
      (uri.path.isNotEmpty && uri.path != '/') || uri.hasQuery || uri.hasFragment) {
    throw const FormatException('Use a trusted HTTPS server origin without a path.');
  }
  return Uri(scheme: 'https', host: uri.host, port: uri.hasPort ? uri.port : null);
}
Uri gatewayUri(Uri origin, String path) {
  if (!path.startsWith('/api/v1/') || RegExp(r'[\\\s#]').hasMatch(path)) throw const FormatException('Invalid gateway path');
  final parsed = origin.resolve(path);
  if (parsed.origin != origin.origin || !parsed.path.startsWith('/api/v1/') ||
      parsed.pathSegments.any((s) => s.contains('/') || s.contains('\\') || s == '.' || s == '..' || s.contains('%'))) {
    throw const FormatException('Invalid gateway path');
  }
  return parsed;
}
String _status(int code) => switch (code) {
  401 => 'Session required or expired. Sign in again.',
  403 => 'Your account does not have permission.',
  404 => 'This resource or feature is not available.',
  429 => 'Server is busy or a limit was reached.',
  503 => 'Server feature is temporarily unavailable.',
  _ => 'Gateway request failed ($code).',
};
/// One per enrolled session. Uses platform TLS validation; never bypasses certificates.
/// A lane 09 trust adapter must establish the origin and identity before supplying credentials.
class MarbApi {
  MarbApi({required Uri origin, String? bearer, HttpClient Function()? clientFactory})
    : origin = gatewayOrigin(origin.toString()), _bearer = bearer, _factory = clientFactory ?? HttpClient.new;
  final Uri origin;
  final HttpClient Function() _factory;
  String? _bearer;
  bool _closed = false;
  final Set<HttpClient> _active = {};
  static const maxJsonBytes = 1024 * 1024;
  static const deadline = Duration(seconds: 15);
  void close() {
    _closed = true;
    _bearer = null;
    for (final client in _active) { client.close(force: true); }
    _active.clear();
  }
  Future<Object?> get(String path) async {
    if (_closed) throw const MarbApiException(0, 'Session closed.');
    final uri = gatewayUri(origin, path);
    final client = _factory()..connectionTimeout = deadline;
    _active.add(client);
    final timer = Timer(deadline, () => client.close(force: true));
    try {
      final request = await client.getUrl(uri);
      request.followRedirects = false;
      request.headers.set(HttpHeaders.acceptHeader, 'application/json, application/problem+json');
      request.headers.set(HttpHeaders.cacheControlHeader, 'no-store');
      if (_bearer != null) request.headers.set(HttpHeaders.authorizationHeader, 'Bearer $_bearer');
      final response = await request.close();
      if (response.statusCode < 200 || response.statusCode >= 300) {
        throw MarbApiException(response.statusCode, _status(response.statusCode));
      }
      final mime = response.headers.contentType?.mimeType;
      if (mime != 'application/json' && !(mime?.endsWith('+json') ?? false)) throw const MarbApiException(0, 'Unexpected gateway response.');
      if (response.contentLength > maxJsonBytes) throw const MarbApiException(0, 'Gateway response exceeds the client limit.');
      final buffer = <int>[];
      await for (final chunk in response) {
        if (buffer.length + chunk.length > maxJsonBytes) throw const MarbApiException(0, 'Gateway response exceeds the client limit.');
        buffer.addAll(chunk);
      }
      if (_closed) throw const MarbApiException(0, 'Session closed.');
      return jsonDecode(utf8.decode(buffer));
    } on MarbApiException { rethrow; }
    catch (_) { throw const MarbApiException(0, 'Cannot reach the gateway or read its response. Check your connection.'); }
    finally {
      timer.cancel();
      client.close(force: true);
      _active.remove(client);
    }
  }
  Future<MarbServer> server() async => MarbServer.fromJson(await get('/api/v1/server'));
}
class MarbFeatureContext {
  const MarbFeatureContext({required this.api, required this.serverId, required this.userId});
  final MarbApi api;
  final String serverId, userId;
}
