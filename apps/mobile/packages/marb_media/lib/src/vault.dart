import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';
import 'package:crypto/crypto.dart' as hashes;
import 'package:cryptography/cryptography.dart';

final class OfflineEntry {
  final String id, title, mime;
  final int bytes;
  final DateTime expiresAt;
  const OfflineEntry(this.id, this.title, this.mime, this.bytes, this.expiresAt);
}

final class _DigestSink implements Sink<hashes.Digest> {
  hashes.Digest? digest;
  @override
  void add(hashes.Digest value) { digest = value; }
  @override
  void close() {}
}

/// The shell supplies a private per-server/user directory and an independently
/// generated 256-bit key stored by its secure storage adapter, not this vault.
/// One instance per scope; never use a shared/external-storage directory.
/// No provider credentials or media metadata are stored in cleartext.
/// Plaintext is materialized only for native playback and is not a DRM boundary.
final class OfflineVault {
  final Directory root;
  final SecretKey key;
  final String scope;
  final int maxEntryBytes, maxCacheBytes;
  final Duration ttl;
  final DateTime Function() clock;
  final _cipher = AesGcm.with256bits();
  final _random = Random.secure();
  final _id = RegExp(r'^[a-f0-9]{32}$');
  final Set<String> _playing = {};
  Future<void> _tail = Future.value();
  bool _initialized = false, _revoked = false;
  static const _chunk = 1024 * 1024;
  static const _overhead = 33;
  OfflineVault({required this.root, required this.key, required this.scope,
    this.maxEntryBytes = 4 * 1024 * 1024 * 1024,
    this.maxCacheBytes = 8 * 1024 * 1024 * 1024,
    this.ttl = const Duration(hours: 24), DateTime Function()? clock})
    : clock = clock ?? DateTime.now {
    if (scope.isEmpty || scope.length > 512 || maxEntryBytes <= 0 ||
        maxCacheBytes < maxEntryBytes || ttl <= Duration.zero ||
        ttl > const Duration(hours: 24)) throw ArgumentError('Invalid offline vault policy');
  }

  Future<T> _serial<T>(Future<T> Function() work) {
    final result = _tail.then((_) => work());
    _tail = result.then<void>((_) {}, onError: (Object _, StackTrace __) {});
    return result;
  }
  String _newId() => List.generate(16, (_) => _random.nextInt(256).toRadixString(16).padLeft(2, '0')).join();
  String _path(String id, String suffix) {
    if (!_id.hasMatch(id)) throw const FormatException('Invalid cache ID');
    return root.path + Platform.pathSeparator + id + suffix;
  }
  File _entry(String id) => File(_path(id, '.marb'));
  File _plain(String id) => File(_path(id, '.play'));
  Future<void> _init() async {
    if (_revoked) throw StateError('Offline session revoked');
    if (_initialized) return;
    await root.create(recursive: true);
    if (await FileSystemEntity.type(root.path, followLinks: false) != FileSystemEntityType.directory) {
      throw StateError('Offline directory is not private storage');
    }
    // Crash recovery: remove only files belonging to this format. Never follow links.
    await for (final entity in root.list(followLinks: false)) {
      final name = entity.uri.pathSegments.last;
      if (entity is File && RegExp(r'^[a-f0-9]{32}\.(partial|play)$').hasMatch(name)) await entity.delete();
    }
    _initialized = true;
  }
  Future<int> _usage() async {
    var bytes = 0;
    await for (final entity in root.list(followLinks: false)) {
      if (entity is File && RegExp(r'^[a-f0-9]{32}\.(marb|partial|play)$').hasMatch(entity.uri.pathSegments.last)) {
        bytes += await entity.length();
      }
    }
    return bytes;
  }
  List<int> _aad(String id, int kind, int index) =>
    utf8.encode(jsonEncode(['marb-offline-v1', scope, id, kind, index]));
  Future<void> _write(RandomAccessFile file, String id, int kind, int index, List<int> bytes) async {
    if (_revoked || bytes.isEmpty || bytes.length > _chunk) throw StateError('Invalid cache record');
    final box = await _cipher.encrypt(bytes, secretKey: key, aad: _aad(id, kind, index));
    final header = ByteData(5)..setUint8(0, kind)..setUint32(1, box.cipherText.length);
    await file.writeFrom(header.buffer.asUint8List());
    await file.writeFrom(box.nonce);
    await file.writeFrom(box.cipherText);
    await file.writeFrom(box.mac.bytes);
  }
  Future<Uint8List> _exact(RandomAccessFile file, int count) async {
    final result = Uint8List(count);
    var offset = 0;
    while (offset < count) {
      final read = await file.readInto(result, offset, count);
      if (read == 0) throw const FormatException('Truncated offline record');
      offset += read;
    }
    return result;
  }
  Future<(int, List<int>)> _read(RandomAccessFile file, String id, int index) async {
    if (_revoked) throw StateError('Offline session revoked');
    final header = ByteData.sublistView(await _exact(file, 5));
    final kind = header.getUint8(0), length = header.getUint32(1);
    if (kind < 1 || kind > 3 || length == 0 || length > _chunk) throw const FormatException('Invalid offline record');
    final nonce = await _exact(file, 12), cipher = await _exact(file, length), mac = await _exact(file, 16);
    return (kind, await _cipher.decrypt(SecretBox(cipher, nonce: nonce, mac: Mac(mac)),
      secretKey: key, aad: _aad(id, kind, index)));
  }
  Map<String, dynamic> _json(List<int> bytes) => Map<String, dynamic>.from(jsonDecode(utf8.decode(bytes)) as Map);
  Future<OfflineEntry> save({required String title, required String mime, required Stream<Uint8List> bytes,
      String? expectedSha256, int? expectedBytes}) => saveFrom(title: title, mime: mime,
      expectedSha256: expectedSha256, expectedBytes: expectedBytes, produce: (write) async {
        await for (final chunk in bytes.timeout(const Duration(seconds: 45))) { await write(chunk); }
      });

  /// The producer MUST await each write and propagate errors. This is the native
  /// session transport callback seam: no unbounded StreamController buffering.
  Future<OfflineEntry> saveFrom({required String title, required String mime,
      required Future<void> Function(Future<void> Function(List<int>)) produce,
      String? expectedSha256, int? expectedBytes}) => _serial(() async {
    await _init();
    if (title.isEmpty || title.length > 1024 || mime.length > 128 ||
        (expectedSha256 != null && !RegExp(r'^[a-fA-F0-9]{64}$').hasMatch(expectedSha256)) ||
        (expectedBytes != null && (expectedBytes <= 0 || expectedBytes > maxEntryBytes))) {
      throw const FormatException('Invalid offline metadata');
    }
    final id = _newId(), temp = File(_path(id, '.partial'));
    if (await temp.exists() || await _entry(id).exists()) throw StateError('Cache collision');
    final expiry = clock().toUtc().add(ttl);
    final used = await _usage();
    if (used >= maxCacheBytes) throw StateError('Offline cache is full');
    final output = await temp.open(mode: FileMode.write);
    final digest = _DigestSink(), hasher = hashes.sha256.startChunkedConversion(digest);
    var total = 0, index = 1, written = 0;
    try {
      final metadata = utf8.encode(jsonEncode({'title': title, 'mime': mime, 'expires': expiry.millisecondsSinceEpoch}));
      written = metadata.length + _overhead;
      if (used + written > maxCacheBytes) throw StateError('Offline cache is full');
      await _write(output, id, 1, 0, metadata);
      var writing = false;
      await produce((chunk) async {
        if (writing) throw StateError('Concurrent cache producer writes');
        writing = true;
        try {
        for (var offset = 0; offset < chunk.length; offset += _chunk) {
          final end = min(chunk.length, offset + _chunk);
          final part = chunk is Uint8List ? Uint8List.sublistView(chunk, offset, end) : chunk.sublist(offset, end);
          total += part.length; written += part.length + _overhead;
          if (total > maxEntryBytes || used + written > maxCacheBytes || _revoked) {
            throw StateError('Offline cache limit or session revoked');
          }
          hasher.add(part);
          await _write(output, id, 2, index++, part);
        }
        } finally { writing = false; }
      });
      if (writing) throw StateError('Cache producer did not await writes');
      hasher.close();
      final sha = digest.digest.toString();
      if (total == 0 || (expectedBytes != null && expectedBytes != total) ||
          (expectedSha256 != null && expectedSha256.toLowerCase() != sha) || _revoked) {
        throw const FormatException('Offline media integrity mismatch');
      }
      final footer = utf8.encode(jsonEncode({'bytes': total, 'records': index - 1, 'sha256': sha}));
      if (used + written + footer.length + _overhead > maxCacheBytes) throw StateError('Offline cache is full');
      await _write(output, id, 3, index, footer);
      await output.flush(); await output.close();
      if (_revoked) throw StateError('Offline session revoked');
      await temp.rename(_entry(id).path);
      return OfflineEntry(id, title, mime, total, expiry);
    } catch (_) {
      try { await output.close(); } catch (_) {}
      if (await temp.exists()) await temp.delete();
      rethrow;
    }
  });

  Future<OfflineEntry> _verify(String id, {RandomAccessFile? output, int? available}) async {
    final entry = _entry(id);
    if (await FileSystemEntity.type(entry.path, followLinks: false) != FileSystemEntityType.file) {
      throw const FormatException('Offline media missing');
    }
    final input = await entry.open();
    try {
      final (kind, data) = await _read(input, id, 0);
      if (kind != 1 || data.length > 8192) throw const FormatException('Invalid offline metadata');
      final metadata = _json(data);
      final expiry = DateTime.fromMillisecondsSinceEpoch(metadata['expires'] as int, isUtc: true);
      if (!clock().toUtc().isBefore(expiry) || expiry.isAfter(clock().toUtc().add(ttl))) throw StateError('Offline entitlement expired');
      final title = metadata['title'] as String, mime = metadata['mime'] as String;
      final digest = _DigestSink(), hasher = hashes.sha256.startChunkedConversion(digest);
      var index = 1, total = 0;
      while (true) {
        final (kind, bytes) = await _read(input, id, index);
        if (kind == 3) {
          hasher.close();
          final footer = _json(bytes);
          if (footer['records'] != index - 1 || footer['bytes'] != total || total == 0 ||
              footer['sha256'] != digest.digest.toString() || await input.readByte() != -1) {
            throw const FormatException('Offline integrity mismatch');
          }
          return OfflineEntry(id, title, mime, total, expiry);
        }
        if (kind != 2) throw const FormatException('Invalid offline record order');
        total += bytes.length; index++;
        if (total > maxEntryBytes || (available != null && total > available)) throw StateError('Offline cache limit');
        hasher.add(bytes);
        if (output != null) await output.writeFrom(bytes);
      }
    } finally { await input.close(); }
  }
  Future<List<OfflineEntry>> list() => _serial(() async {
    await _init();
    final result = <OfflineEntry>[];
    // Listing validates metadata only; the complete authenticated record sequence
    // and digest are verified before allowing any playback.
    await for (final entity in root.list(followLinks: false)) {
      if (entity is! File) continue;
      final name = entity.uri.pathSegments.last;
      if (!RegExp(r'^[a-f0-9]{32}\.marb$').hasMatch(name)) continue;
      final id = name.substring(0, 32);
      RandomAccessFile? input;
      try {
        input = await entity.open();
        final (kind, bytes) = await _read(input, id, 0);
        if (kind != 1 || bytes.length > 8192) throw const FormatException('Invalid cache metadata');
        final data = _json(bytes);
        final expiry = DateTime.fromMillisecondsSinceEpoch(data['expires'] as int, isUtc: true);
        if (!clock().toUtc().isBefore(expiry) || expiry.isAfter(clock().toUtc().add(ttl))) {
          await input.close(); input = null;
          if (!_playing.contains(id)) await entity.delete();
          continue;
        }
        result.add(OfflineEntry(id, data['title'] as String, data['mime'] as String, await entity.length(), expiry));
      } catch (_) {
        // Corrupt or wrong-key entries never become playable; removal is explicit.
      } finally { await input?.close(); }
    }
    return result;
  });
  Future<File> open(String id) => _serial(() async {
    await _init();
    if (_playing.contains(id)) throw StateError('Offline copy already playing');
    final outputFile = _plain(id);
    if (await FileSystemEntity.type(outputFile.path, followLinks: false) != FileSystemEntityType.notFound) {
      throw StateError('Unexpected playback file');
    }
    final available = maxCacheBytes - await _usage();
    final output = await outputFile.open(mode: FileMode.write);
    try {
      await _verify(id, output: output, available: available);
      await output.flush(); await output.close();
      if (_revoked) throw StateError('Offline session revoked');
      _playing.add(id);
      return outputFile;
    } catch (_) {
      try { await output.close(); } catch (_) {}
      if (await outputFile.exists()) await outputFile.delete();
      rethrow;
    }
  });
  Future<void> releasePlayback(String id) => _serial(() async {
    if (!_playing.remove(id)) return;
    final file = _plain(id);
    if (await file.exists()) await file.delete();
  });
  Future<void> remove(String id) => _serial(() async {
    await _init();
    if (_playing.contains(id)) throw StateError('Offline copy is playing');
    final file = _entry(id);
    if (await file.exists()) await file.delete();
  });
  /// Shell MUST stop the player, cancel authenticated streams, call this on
  /// logout/revocation/server removal, and delete the corresponding secure key.
  Future<void> revoke() {
    _revoked = true;
    return _serial(() async {
      if (!await root.exists()) return;
      await for (final entity in root.list(followLinks: false)) {
        if (entity is File && RegExp(r'^[a-f0-9]{32}\.(marb|partial|play)$').hasMatch(entity.uri.pathSegments.last)) {
          await entity.delete();
        }
      }
      _playing.clear();
    });
  }
}
