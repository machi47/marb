import 'package:marb_api/marb_api.dart';

enum CompressionMode {
  preserveOriginal('PreserveOriginal', 'Keep original', 'No transformation or additional copy.'),
  reversibleArchive('ReversibleArchive', 'Byte-exact archive', 'Brotli archive with verified byte-for-byte restoration; rejected when it does not save space.'),
  pixelLossless('PixelLossless', 'Pixel-lossless image', 'Supported PPM or static 8-bit PNG images become smaller PNG derivatives with identical decoded pixels. PNG metadata chunks are retained. Not byte-identical.'),
  videoQuality('VideoQuality', 'Video quality', 'SDR MP4, software H.264, explicit quality (CRF).'),
  videoBitrate('VideoBitrate', 'Video bitrate', 'SDR MP4, explicit target bitrate; optional qualified hardware.'),
  videoDownscale('VideoDownscale', 'Video downscale', 'SDR MP4, explicit even dimensions and quality.');

  const CompressionMode(this.wire, this.label, this.description);
  final String wire, label, description;
  static CompressionMode parse(Object? raw) => values.firstWhere(
    (mode) => mode.wire.toLowerCase() == requiredString(raw).toLowerCase(),
    orElse: () => throw const FormatException('Unsupported compression mode'),
  );
}

enum CompressionSourceFormat {
  other('Other'), ppm('Ppm'), mp4('Mp4'), png('Png');
  const CompressionSourceFormat(this.wire);
  final String wire;
  static CompressionSourceFormat parse(Object? raw) => values.firstWhere(
    (format) => format.wire.toLowerCase() == requiredString(raw).toLowerCase(),
    orElse: () => throw const FormatException('Unsupported source format'),
  );
}

class CompressionModeCapability {
  const CompressionModeCapability(this.mode, this.state, this.reason);
  final CompressionMode mode;
  final CapabilityState state;
  final String? reason;
  bool get available => state == CapabilityState.available;
  factory CompressionModeCapability.fromJson(Object? raw) {
    final v = jsonObject(raw);
    final state = CapabilityState.values.firstWhere(
      (s) => s.name == requiredString(v['state']).toLowerCase(),
      orElse: () => throw const FormatException('Invalid capability state'),
    );
    return CompressionModeCapability(CompressionMode.parse(v['mode']), state, optionalString(v['reason']));
  }
}

class CompressionEncoder {
  const CompressionEncoder(this.codec, this.backend, this.available, this.reason);
  final String codec, backend;
  final bool available;
  final String? reason;
  bool get hardware => const ['nvidia','intel','amd','vaapi'].contains(backend);
  factory CompressionEncoder.fromJson(Object? raw) {
    final v = jsonObject(raw);
    final backend = requiredString(v['backend']);
    if (!const ['software','nvidia','intel','amd','vaapi'].contains(backend)) {
      throw const FormatException('Unknown encoder backend');
    }
    return CompressionEncoder(requiredString(v['codec']), backend, boolField(v['available']), optionalString(v['reason']));
  }
}

List<T> _decodeList<T>(Object? raw, T Function(Object?) decode, int max) {
  if (raw is! List || raw.length > max) throw const FormatException('Invalid compression capability list');
  return List.unmodifiable(raw.map(decode));
}
int _positiveLimit(Object? raw, int maximum) {
  final result = byteCount(raw);
  if (result < 1 || result > maximum) throw const FormatException('Invalid compression limit');
  return result;
}

class CompressionCapabilities {
  const CompressionCapabilities._(this.modes, this.encoders, this.maxInputBytes, this.maxOutputBytes,
    this.maxVideoSeconds, this.pixelLosslessFormats, this.videoFormats, this.seekableMp4Available);
  final List<CompressionModeCapability> modes;
  final List<CompressionEncoder> encoders;
  final int maxInputBytes, maxOutputBytes, maxVideoSeconds;
  final List<CompressionSourceFormat> pixelLosslessFormats, videoFormats;
  final bool seekableMp4Available;

  factory CompressionCapabilities.fromJson(Object? raw) {
    final v = jsonObject(raw);
    final modes = _decodeList(v['modes'], CompressionModeCapability.fromJson, CompressionMode.values.length);
    final encoders = _decodeList(v['encoders'], CompressionEncoder.fromJson, 16);
    if (modes.length != CompressionMode.values.length || modes.map((m) => m.mode).toSet().length != modes.length ||
        encoders.map((e) => e.codec).toSet().length != encoders.length ||
        !boolField(v['originalsRetained']) || boolField(v['originalReplacementSupported'])) {
      throw const FormatException('Incompatible compression capabilities');
    }
    final images = _decodeList(v['pixelLosslessFormats'], CompressionSourceFormat.parse, CompressionSourceFormat.values.length);
    final videos = _decodeList(v['videoFormats'], CompressionSourceFormat.parse, CompressionSourceFormat.values.length);
    if (images.toSet().length != images.length || videos.toSet().length != videos.length) {
      throw const FormatException('Duplicate source formats');
    }
    return CompressionCapabilities._(modes, encoders, _positiveLimit(v['maxInputBytes'], 16 << 30),
      _positiveLimit(v['maxOutputBytes'], 16 << 30), _positiveLimit(v['maxVideoSeconds'], 3600),
      images, videos, boolField(v['seekableMp4Available']));
  }

  bool supports(CompressionMode mode) => modes.any((m) => m.mode == mode && m.available);
  bool get hardwareAvailable => encoders.any((e) => e.available && e.hardware);
  static Future<CompressionCapabilities> fetch(MarbFeatureContext context) async =>
    CompressionCapabilities.fromJson(await context.api.get('/api/v1/compression/capabilities'));
}

class CompressionPolicy {
  const CompressionPolicy({required this.mode, this.maxOutputBytes = 0, this.crf,
    this.bitrateKbps, this.width, this.height, this.preferHardware = false});
  final CompressionMode mode;
  final int maxOutputBytes;
  final int? crf, bitrateKbps, width, height;
  final bool preferHardware;

  String? validationError(CompressionCapabilities caps) {
    if (!caps.supports(mode)) return 'This mode is not available on the server.';
    if (mode == CompressionMode.preserveOriginal) {
      return maxOutputBytes == 0 && crf == null && bitrateKbps == null && width == null &&
        height == null && !preferHardware ? null : 'Keep original cannot contain transformation settings.';
    }
    if (maxOutputBytes < 1 || maxOutputBytes > caps.maxOutputBytes) return 'Enter an output byte limit within the server maximum.';
    if (mode == CompressionMode.videoDownscale) {
      if (width == null || height == null || width! < 2 || width! > 4096 ||
          height! < 2 || height! > 4096 || width!.isOdd || height!.isOdd) {
        return 'Both dimensions must be even integers between 2 and 4096.';
      }
    } else if (width != null || height != null) {
      return 'Dimensions require video downscale.';
    }
    if (mode == CompressionMode.videoQuality || mode == CompressionMode.videoDownscale) {
      if (crf == null || crf! < 18 || crf! > 35 || bitrateKbps != null || preferHardware) {
        return 'Quality mode requires software CRF 18–35.';
      }
    } else if (mode == CompressionMode.videoBitrate) {
      if (bitrateKbps == null || bitrateKbps! < 128 || bitrateKbps! > 100000 || crf != null) {
        return 'Bitrate must be 128–100000 kbps.';
      }
      if (preferHardware && !caps.hardwareAvailable) return 'No hardware encoder has passed its smoke test.';
    } else if (crf != null || bitrateKbps != null || preferHardware) {
      return 'Video parameters require a video mode.';
    }
    return null;
  }

  Map<String, Object?> toJson(CompressionCapabilities caps) {
    final error = validationError(caps);
    if (error != null) throw ArgumentError(error);
    return {'mode': mode.wire, 'maxOutputBytes': maxOutputBytes, 'crf': crf, 'bitrateKbps': bitrateKbps,
      'width': width, 'height': height, 'preferHardware': preferHardware, 'replaceOriginal': false};
  }
}

/// Builds the authenticated gateway request body; transport still must attach the
/// caller-owned Idempotency-Key header. No upload or local original deletion occurs.
class CompressionAdmissionRequest {
  CompressionAdmissionRequest({required String householdId, required StorageScope scope,
    required String scopeId, required String assetId, required this.policy, required this.idempotencyKey})
    : householdId = canonicalUuid(householdId), scope = scope, scopeId = canonicalUuid(scopeId),
      assetId = canonicalUuid(assetId) {
    if (!RegExp(r'^[a-zA-Z0-9_.-]{8,128}$').hasMatch(idempotencyKey)) throw ArgumentError('Invalid idempotency key');
    if (scope == StorageScope.householdLibrary && this.scopeId != this.householdId) {
      throw ArgumentError('Invalid household scope');
    }
  }
  final String householdId, scopeId, assetId, idempotencyKey;
  final StorageScope scope;
  final CompressionPolicy policy;
  Map<String, Object?> body(CompressionCapabilities caps) => {
    'scope': {'householdId': householdId, 'kind': scope.wire, 'scopeId': scopeId},
    'assetId': assetId, 'policy': policy.toJson(caps),
  };
}
