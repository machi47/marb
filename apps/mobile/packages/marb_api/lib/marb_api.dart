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
abstract interface class MarbJsonTransport {
  Future<Object?> request(String method, String path, {Map<String, Object?>? body, String? bearer});
  void close();
}
class MarbDownloadMetadata {
  const MarbDownloadMetadata(this.status,this.length,this.contentType,this.etag,this.contentRange);
  final int status;
  final int? length;
  final String contentType;
  final String? etag,contentRange;
}
class MarbDownloadReceipt {
  const MarbDownloadReceipt(this.metadata,this.bytes);
  final MarbDownloadMetadata metadata;
  final int bytes;
}
/// Optional session-owned streaming transport. Features receive no bearer.
abstract interface class MarbTransferTransport implements MarbJsonTransport {
  Future<Object?> jsonRequest(String method,String path,{required String bearer,Map<String,Object?>? body,
    String? idempotencyKey,Duration deadline=const Duration(seconds:30)});
  Future<Object?> uploadChunk(String method,String path,{required String bearer,required int offset,
    required int length,required Stream<List<int>> source,String? idempotencyKey,
    Duration deadline=const Duration(minutes:2)});
  Future<MarbDownloadReceipt> download(String path,{required String bearer,required int maxBytes,
    required FutureOr<void> Function(MarbDownloadMetadata) onHeaders,
    required FutureOr<void> Function(List<int>) onChunk,int? rangeStart,int? rangeEnd,String? ifMatch,
    Duration deadline=const Duration(minutes:2)});
}
abstract interface class MarbNoContentTransport implements MarbJsonTransport {
  Future<void> requestNoContent(String method,String path,{required String bearer,
    Map<String,Object?>? body,String? idempotencyKey});
}
class MarbApi {
  MarbApi({required Uri origin, String? bearer, HttpClient Function()? clientFactory})
    : origin = gatewayOrigin(origin.toString()), _bearer = bearer, _factory = clientFactory ?? HttpClient.new, _transport = null;
  MarbApi.withTransport({required Uri origin, required MarbJsonTransport transport, String? bearer})
    : origin = gatewayOrigin(origin.toString()), _bearer = bearer, _factory = HttpClient.new, _transport = transport;
  final MarbJsonTransport? _transport;
  final Uri origin;
  final HttpClient Function() _factory;
  String? _bearer;
  bool _closed = false;
  void Function()? _authorizationLost;
  final Set<HttpClient> _active = {};
  static const maxJsonBytes = 1024 * 1024;
  static const deadline = Duration(seconds: 15);
  void close() {
    _closed = true;
    _authorizationLost=null;
    _bearer = null;
    _transport?.close();
    for (final client in _active) { client.close(force: true); }
    _active.clear();
  }
  void onAuthorizationLost(void Function() handler){_authorizationLost=handler;}
  Future<T> _observe<T>(Future<T> Function() operation)async{
    try{return await operation();}
    on MarbApiException catch(e){
      if(e.status==401&&!_closed&&_bearer!=null){
        final handler=_authorizationLost;_authorizationLost=null;handler?.call();
      }
      rethrow;
    }
  }
  bool get supportsNoContent=>!_closed&&_bearer!=null&&_transport is MarbNoContentTransport;
  Future<void> noContent(String method,String path,{Map<String,Object?>? body,String? idempotencyKey})async{
    if(!supportsNoContent)throw const MarbApiException(503,'Confirmed mutation transport unavailable.');
    gatewayUri(origin,path);
    final transport=_transport! as MarbNoContentTransport;
    await _observe(()=>transport.requestNoContent(method,path,bearer:_bearer!,body:body,idempotencyKey:idempotencyKey));
    _live();
  }
  bool get supportsTransfers=>!_closed&&_bearer!=null&&_transport is MarbTransferTransport;
  MarbTransferTransport _streaming(String path){
    if(!supportsTransfers)throw const MarbApiException(503,'Session-owned transfer transport unavailable.');
    gatewayUri(origin,path);
    return _transport! as MarbTransferTransport;
  }
  void _live(){if(_closed)throw const MarbApiException(0,'Session closed.');}
  Future<Object?> jsonRequest(String method,String path,{Map<String,Object?>? body,String? idempotencyKey,
      Duration deadline=const Duration(seconds:30)})async{
    final transport=_streaming(path);
    final result=await _observe(()=>transport.jsonRequest(method,path,bearer:_bearer!,body:body,idempotencyKey:idempotencyKey,deadline:deadline));
    _live();return result;
  }
  Future<Object?> uploadChunk(String method,String path,{required int offset,required int length,
      required Stream<List<int>> source,String? idempotencyKey,Duration deadline=const Duration(minutes:2)})async{
    final transport=_streaming(path);
    final result=await _observe(()=>transport.uploadChunk(method,path,bearer:_bearer!,offset:offset,length:length,
      source:source,idempotencyKey:idempotencyKey,deadline:deadline));
    _live();return result;
  }
  Future<MarbDownloadReceipt> download(String path,{required int maxBytes,
      required FutureOr<void> Function(MarbDownloadMetadata) onHeaders,
      required FutureOr<void> Function(List<int>) onChunk,int? rangeStart,int? rangeEnd,
      String? ifMatch,Duration deadline=const Duration(minutes:2)})async{
    final transport=_streaming(path);
    final result=await _observe(()=>transport.download(path,bearer:_bearer!,maxBytes:maxBytes,
      onHeaders:(meta)async{_live();await onHeaders(meta);_live();},
      onChunk:(chunk)async{_live();await onChunk(chunk);_live();},
      rangeStart:rangeStart,rangeEnd:rangeEnd,ifMatch:ifMatch,deadline:deadline));
    _live();return result;
  }
  Future<Object?> get(String path) async {
    if (_closed) throw const MarbApiException(0, 'Session closed.');
    final uri = gatewayUri(origin, path);
    if (_transport != null) {
      final result = await _observe(()=>_transport.request('GET', path, bearer: _bearer));
      if (_closed) throw const MarbApiException(0, 'Session closed.');
      return result;
    }
    if (_bearer != null) throw const MarbApiException(0, 'Paired credentials require the verified transport.');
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
  Future<Object?> post(String path, {Map<String,Object?>? body}) async {
    if (_closed || _transport == null) throw const MarbApiException(0, 'Verified transport required.');
    gatewayUri(origin, path);
    final result = await _observe(()=>_transport.request('POST', path, body: body, bearer: _bearer));
    if (_closed) throw const MarbApiException(0, 'Session closed.');
    return result;
  }
  Future<MarbServer> server() async => MarbServer.fromJson(await get('/api/v1/server'));
}
class MarbFeatureContext {
  const MarbFeatureContext({required this.api, required this.serverId, required this.userId});
  final MarbApi api;
  final String serverId, userId;
}

String canonicalUuid(Object? raw) {
  final value=requiredString(raw).toLowerCase();
  if(!RegExp(r'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$').hasMatch(value) ||
     value=='00000000-0000-0000-0000-000000000000') throw const FormatException('Invalid identity');
  return value;
}
String sessionToken(Object? raw) {
  final token=requiredString(raw);
  if(!RegExp(r'^[0-9a-f]{64}$').hasMatch(token)) throw const FormatException('Invalid credentials');
  return token;
}
DateTime wireTime(Object? raw) {
  final s=requiredString(raw);
  if(!RegExp(r'(Z|[+-]\d\d:\d\d)$').hasMatch(s)) throw const FormatException('Invalid timestamp');
  return DateTime.parse(s).toUtc();
}
class MarbSessionTokens {
  const MarbSessionTokens._(this.userId,this.householdId,this.deviceId,this.sessionId,this.accessToken,this.refreshToken,this.accessExpiresAt,this.refreshExpiresAt);
  final String userId,householdId,deviceId,sessionId,accessToken,refreshToken;
  final DateTime accessExpiresAt,refreshExpiresAt;
  factory MarbSessionTokens.fromJson(Object? value,{DateTime? now,bool allowExpiredAccess=false}) {
    final v=jsonObject(value), t=(now??DateTime.now()).toUtc();
    final a=wireTime(v['accessExpiresAt']),r=wireTime(v['refreshExpiresAt']);
    final access=sessionToken(v['accessToken']),refresh=sessionToken(v['refreshToken']);
    if((!allowExpiredAccess&&!a.isAfter(t))||!r.isAfter(t)||r.isBefore(a)||access==refresh) throw const FormatException('Invalid or expired session');
    return MarbSessionTokens._(canonicalUuid(v['userId']),canonicalUuid(v['householdId']),canonicalUuid(v['deviceId']),canonicalUuid(v['sessionId']),access,refresh,a,r);
  }
  bool sameIdentity(MarbSessionTokens other)=>userId==other.userId&&householdId==other.householdId&&deviceId==other.deviceId&&sessionId==other.sessionId;
  Map<String,dynamic> toJson()=>{'userId':userId,'householdId':householdId,'deviceId':deviceId,'sessionId':sessionId,'accessToken':accessToken,'refreshToken':refreshToken,'accessExpiresAt':accessExpiresAt.toIso8601String(),'refreshExpiresAt':refreshExpiresAt.toIso8601String()};
  @override String toString()=>'MarbSessionTokens [redacted]';
}
class MarbUser {
  const MarbUser(this.userId,this.householdId,this.username,this.displayName,this.role,this.disabled);
  final String userId,householdId,username,displayName,role;
  final bool disabled;
  factory MarbUser.fromJson(Object? value) {
    final v=jsonObject(value),role=requiredString(v['role']);
    if(!['admin','member'].contains(role)||v['disabled'] is! bool)throw const FormatException('Invalid user');
    return MarbUser(canonicalUuid(v['userId']),canonicalUuid(v['householdId']),requiredString(v['username']),requiredString(v['displayName']),role,v['disabled'] as bool);
  }
}
enum StorageScope { privateUser, householdLibrary }
extension StorageScopeWire on StorageScope {
  String get wire=>this==StorageScope.privateUser?'PrivateUser':'HouseholdLibrary';
  String get label=>this==StorageScope.privateUser?'Personal':'Household';
}
int byteCount(Object? value) {
  if(value is! int||value<0)throw const FormatException('Invalid byte count');
  return value;
}
int? optionalCount(Object? value)=>value==null?null:byteCount(value);
bool boolField(Object? value) {
  if(value is! bool)throw const FormatException('Invalid flag');
  return value;
}
class MarbStorage {
  const MarbStorage(this.assetCount,this.logicalBytes,this.enforcementAvailable,this.limitBytes,this.originalBytes,this.derivativeBytes,this.temporaryBytes,this.reservedBytes,this.physicalFreeBytes);
  final int assetCount,logicalBytes;
  final bool enforcementAvailable;
  final int? limitBytes,originalBytes,derivativeBytes,temporaryBytes,reservedBytes,physicalFreeBytes;
  factory MarbStorage.fromJson(Object? raw,StorageScope expected,MarbUser user) {
    final v=jsonObject(raw),s=jsonObject(v['scope']),c=jsonObject(v['catalog']);
    final id=canonicalUuid(s['scopeId']),hh=canonicalUuid(s['householdId']);
    if(s['kind']!=expected.wire||hh!=user.householdId||id!=(expected==StorageScope.privateUser?user.userId:user.householdId))throw const FormatException('Storage identity mismatch');
    final enforced=boolField(v['enforcementAvailable']);
    if(v['quota']==null) {
      if(enforced)throw const FormatException('Invalid quota enforcement');
      return MarbStorage(byteCount(c['assetCount']),byteCount(c['logicalBytes']),false,null,null,null,null,null,null);
    }
    final q=jsonObject(v['quota']),qs=jsonObject(q['scope']);
    if(qs['kind']!=s['kind']||canonicalUuid(qs['scopeId'])!=id||canonicalUuid(qs['householdId'])!=hh||boolField(q['enforcementAvailable'])!=enforced)throw const FormatException('Quota scope mismatch');
    return MarbStorage(byteCount(c['assetCount']),byteCount(c['logicalBytes']),enforced,optionalCount(q['limitBytes']),byteCount(q['originalBytes']),byteCount(q['derivativeBytes']),byteCount(q['temporaryBytes']),byteCount(q['reservedBytes']),optionalCount(q['physicalFreeBytes']));
  }
}
class MarbJob {
  const MarbJob(this.id,this.type,this.state,this.attempt,this.progress,this.safeErrorCode);
  final String id,type,state;
  final int attempt;
  final num? progress;
  final String? safeErrorCode;
  factory MarbJob.fromJson(Object? raw) {
    final v=jsonObject(raw),state=requiredString(v['state']).toLowerCase(),progress=v['progress'];
    if(!['queued','running','succeeded','failed','cancelled'].contains(state)||(progress!=null&&(progress is! num||!progress.isFinite)))throw const FormatException('Invalid job');
    return MarbJob(canonicalUuid(v['id']),requiredString(v['type']),state,byteCount(v['attempt']),progress as num?,optionalString(v['safeErrorCode']));
  }
}
class MarbJobPage {
  const MarbJobPage(this.items,this.nextCursor);
  final List<MarbJob> items;
  final String? nextCursor;
  factory MarbJobPage.fromJson(Object? raw) {
    final v=jsonObject(raw),items=v['items'];
    if(items is! List||items.length>100)throw const FormatException('Invalid job page');
    final jobs=items.map(MarbJob.fromJson).toList();
    if(jobs.map((j)=>j.id).toSet().length!=jobs.length)throw const FormatException('Duplicate job IDs');
    return MarbJobPage(List.unmodifiable(jobs),optionalString(v['nextCursor']));
  }
}
extension MarbCoreReads on MarbApi {
  Future<MarbUser> me() async=>MarbUser.fromJson(await get('/api/v1/auth/me'));
  Future<MarbStorage> storage(StorageScope scope,MarbUser user) async=>MarbStorage.fromJson(await get('/api/v1/storage?scopeKind=${scope.wire}'),scope,user);
  Future<MarbJobPage> jobs(StorageScope scope,{String? cursor}) async=>MarbJobPage.fromJson(await get('/api/v1/jobs?scopeKind=${scope.wire}&limit=50${cursor==null?'':'&cursor=${Uri.encodeQueryComponent(cursor)}'}'));
  Future<List<MarbUser>> users(MarbUser user) async {
    final raw=await get('/api/v1/users');
    if(raw is! List||raw.length>1000)throw const FormatException('Invalid household members');
    final users=raw.map(MarbUser.fromJson).toList();
    if(users.any((u)=>u.householdId!=user.householdId)||users.map((u)=>u.userId).toSet().length!=users.length)throw const FormatException('Invalid household members');
    return List.unmodifiable(users);
  }
}
