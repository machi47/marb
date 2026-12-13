import 'dart:typed_data';

typedef Json = Map<String, Object?>;

Json object(Object? value) {
  if (value is! Map) throw const FormatException('Expected object');
  return Map<String, Object?>.from(value);
}
String requiredString(Json value, String key) {
  final field = value[key];
  if (field is! String || field.isEmpty) throw FormatException('Invalid ' + key);
  return field;
}
int nonnegative(Json value, String key) {
  final field = value[key];
  if (field is! int || field < 0) throw FormatException('Invalid ' + key);
  return field;
}
final _ref = RegExp(r'^[A-Za-z0-9_-]{16,16384}$');
final _uuid = RegExp(r'^[a-fA-F0-9]{8}-[a-fA-F0-9]{4}-[a-fA-F0-9]{4}-[a-fA-F0-9]{4}-[a-fA-F0-9]{12}$');
String reference(Object? value) {
  if (value is! String || !_ref.hasMatch(value)) throw const FormatException('Invalid media reference');
  return value;
}
String libraryPath(String id) => '/api/v1/media/libraries/' + reference(id) + '/items';
String itemPath(String id) => '/api/v1/media/items/' + reference(id);
String streamPath(Object? value) {
  const prefix = '/api/v1/media/streams/';
  if (value is! String || !value.startsWith(prefix)) throw const FormatException('Invalid media stream');
  reference(value.substring(prefix.length));
  return value;
}
String jobPath(String id) {
  if (!_uuid.hasMatch(id)) throw const FormatException('Invalid import ID');
  return '/api/v1/imports/' + id;
}
Uri checkedGatewayUri(Uri origin, String path) {
  final uri = Uri.parse(path);
  if (origin.scheme != 'https' || origin.userInfo.isNotEmpty ||
      !origin.hasAuthority || !uri.path.startsWith('/api/v1/') ||
      uri.hasAuthority || uri.hasScheme || uri.hasFragment ||
      uri.pathSegments.any((p) => p == '..' || p == '.' || p.contains('/') || p.contains('\\'))) {
    throw const FormatException('Invalid gateway URI');
  }
  return origin.resolveUri(uri);
}

final class MediaLibrary {
  final String id, name, scope;
  MediaLibrary.fromJson(Json json)
    : id = reference(json['id']), name = requiredString(json, 'name'),
      scope = requiredString(json, 'scope') {
    if (scope != 'PrivateUser' && scope != 'HouseholdLibrary') {
      throw const FormatException('Unknown library scope');
    }
  }
}
final class MediaItem {
  final String id, name, type;
  final String? overview;
  final int? year;
  final int? durationTicks;
  final int resumeTicks;
  MediaItem.fromJson(Json json)
    : id = reference(json['id']), name = requiredString(json, 'name'),
      type = requiredString(json, 'type'),
      overview = json['overview'] is String && (json['overview'] as String).length <= 32768 ? json['overview'] as String : null,
      year = json['year'] is int && (json['year'] as int) >= 1800 && (json['year'] as int) <= 3000 ? json['year'] as int : null,
      durationTicks = json['durationTicks'] == null ? null : nonnegative(json, 'durationTicks'),
      resumeTicks = nonnegative(json, 'resumeTicks');
}
final class PlaybackPlan {
  final String mode, url, progressUrl;
  final List<Json> tracks;
  PlaybackPlan.fromJson(Json json, String id)
    : mode = requiredString(json, 'mode'), url = streamPath(json['url']),
      progressUrl = requiredString(json, 'progressUrl'),
      tracks = _tracks(json['tracks']) {
    if ((mode != 'direct' && mode != 'hls') ||
        progressUrl != itemPath(id) + '/progress') {
      throw const FormatException('Invalid playback plan');
    }
  }
}
List<Json> _tracks(Object? value){
  if(value is! List||value.length>128)throw const FormatException('Invalid media tracks');
  return value.map((raw){
    final track=object(raw);
    final index=nonnegative(track,'index'),type=requiredString(track,'type');
    if(index>4096||!['Audio','Video','Subtitle'].contains(type))throw const FormatException('Invalid media track');
    if(track['subtitleUrl']!=null)streamPath(track['subtitleUrl']);
    return track;
  }).toList(growable:false);
}
final class ImportJob {
  final String id, state;
  final double? progress;
  final String? error;
  ImportJob.fromJson(Json json)
    : id = requiredString(json, 'id'), state = requiredString(json, 'state').toLowerCase(),
      progress = (json['progress'] as num?)?.toDouble(),
      error = json['safeErrorCode'] is String ? json['safeErrorCode'] as String : null {
    jobPath(id);
    if (json['type'] != 'media.url_import' ||
        !['queued','running','succeeded','failed','cancelled'].contains(state) ||
        (progress != null && (!progress!.isFinite || progress! < 0 || progress! > 1))) {
      throw const FormatException('Invalid import state');
    }
  }
}
final class MediaPlayerSource {
  final Uri uri;
  final Map<String, String> headers;
  const MediaPlayerSource(this.uri, this.headers);
}
/// The paired shell must implement these operations using the existing session,
/// enforce origin and TLS trust, and reject redirects/credential forwarding.
/// Native playerSource must fail closed if native TLS trust cannot match the
/// session's trust policy. Never persist or log its authorization headers.
abstract interface class MarbMediaActions {
  Future<Object?> json(String method, String path, {Json? body, Map<String,String>? headers});
  Future<MediaPlayerSource> playerSource(String path);
  Future<Stream<Uint8List>> download(String path);
}
