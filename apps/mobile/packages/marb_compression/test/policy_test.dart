import 'package:flutter_test/flutter_test.dart';
import 'package:marb_compression/marb_compression.dart';

Map<String, Object?> payload({bool available = true, bool hardware = false}) => {
  'modes': CompressionMode.values.map((mode) => {
    'mode': mode.wire, 'state': available || mode == CompressionMode.preserveOriginal ? 'Available' : 'Unavailable',
    'reason': null,
  }).toList(),
  'encoders': [{'codec': 'h264_nvenc', 'backend': 'nvidia', 'available': hardware, 'reason': null}],
  'maxInputBytes': 1073741824, 'maxOutputBytes': 1073741824, 'maxVideoSeconds': 600,
  'originalReplacementSupported': false, 'originalsRetained': true,
  'pixelLosslessFormats': ['Ppm'], 'videoFormats': ['Mp4'], 'seekableMp4Available': false,
};

void main() {
  test('preserve original has no transform and never requests replacement', () {
    final caps = CompressionCapabilities.fromJson(payload());
    final wire = const CompressionPolicy(mode: CompressionMode.preserveOriginal).toJson(caps);
    expect(wire['maxOutputBytes'], 0);
    expect(wire['replaceOriginal'], false);
    expect(wire['mode'], 'PreserveOriginal');
  });
  test('unsupported mode, invalid quality, cap and dimensions fail closed', () {
    final unavailable = CompressionCapabilities.fromJson(payload(available: false));
    final caps = CompressionCapabilities.fromJson(payload());
    const valid = CompressionPolicy(mode: CompressionMode.videoQuality, maxOutputBytes: 1024, crf: 23);
    expect(valid.validationError(unavailable), isNotNull);
    expect(valid.validationError(caps), isNull);
    expect(const CompressionPolicy(mode: CompressionMode.videoQuality, maxOutputBytes: 1024, crf: 36).validationError(caps), isNotNull);
    expect(const CompressionPolicy(mode: CompressionMode.videoQuality, maxOutputBytes: 1073741825, crf: 23).validationError(caps), isNotNull);
    expect(const CompressionPolicy(mode: CompressionMode.videoDownscale, maxOutputBytes: 1024,
      crf: 23, width: 321, height: 240).validationError(caps), isNotNull);
    expect(const CompressionPolicy(mode: CompressionMode.reversibleArchive, maxOutputBytes: 0).validationError(caps), isNotNull);
  });
  test('hardware preference limited to qualified bitrate mode', () {
    const policy = CompressionPolicy(mode: CompressionMode.videoBitrate, maxOutputBytes: 1024,
      bitrateKbps: 2000, preferHardware: true);
    expect(policy.validationError(CompressionCapabilities.fromJson(payload())), isNotNull);
    expect(policy.validationError(CompressionCapabilities.fromJson(payload(hardware: true))), isNull);
  });
  test('malformed capabilities are not interpreted as available', () {
    expect(() => CompressionCapabilities.fromJson({...payload(), 'originalsRetained': false}), throwsFormatException);
    expect(() => CompressionCapabilities.fromJson({...payload(), 'modes': []}), throwsFormatException);
    expect(() => CompressionCapabilities.fromJson({...payload(), 'originalReplacementSupported': true}), throwsFormatException);
    expect(() => CompressionCapabilities.fromJson({...payload(), 'maxOutputBytes': -1}), throwsFormatException);
  });
}
