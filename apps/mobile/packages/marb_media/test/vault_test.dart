import 'dart:io';
import 'dart:typed_data';
import 'package:crypto/crypto.dart';
import 'package:cryptography/cryptography.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_media/marb_media.dart';

void main() {
  test('authenticated cache, corruption, scope isolation, expiry and revoke', () async {
    final dir = await Directory.systemTemp.createTemp('marb-vault-');
    var now = DateTime.utc(2026, 1, 1);
    final key = SecretKey(List<int>.generate(32, (i) => i));
    final vault = OfflineVault(root: dir, key: key, scope: 'server/user',
      maxEntryBytes: 4 * 1024 * 1024, maxCacheBytes: 12 * 1024 * 1024, clock: () => now);
    final data = Uint8List.fromList(List.generate(1049000, (i) => i % 251));
    try {
      final entry = await vault.save(title: 'private title', mime: 'video',
        bytes: Stream.value(data), expectedBytes: data.length, expectedSha256: sha256.convert(data).toString());
      expect((await vault.list()).single.title, 'private title');
      final encrypted = File(dir.path + Platform.pathSeparator + entry.id + '.marb');
      expect(await encrypted.length(), greaterThan(data.length));
      final other = OfflineVault(root: dir, key: key, scope: 'different/user',
        maxEntryBytes: 4 * 1024 * 1024, maxCacheBytes: 12 * 1024 * 1024, clock: () => now);
      expect(await other.list(), isEmpty);
      final plain = await vault.open(entry.id);
      expect(await plain.readAsBytes(), data);
      await vault.releasePlayback(entry.id);
      expect(await plain.exists(), isFalse);
      final raw = await encrypted.readAsBytes();
      raw[raw.length ~/ 2] ^= 1;
      await encrypted.writeAsBytes(raw);
      await expectLater(vault.open(entry.id), throwsA(anything));
      expect(await plain.exists(), isFalse);
      now = now.add(const Duration(hours: 25));
      expect(await vault.list(), isEmpty);
      await vault.revoke();
      await expectLater(vault.list(), throwsStateError);
    } finally { await dir.delete(recursive: true); }
  });
  test('over-budget and wrong hash do not publish entries', () async {
    final dir = await Directory.systemTemp.createTemp('marb-vault-');
    try {
      final vault = OfflineVault(root: dir, key: SecretKey(List.filled(32, 1)), scope: 'user',
        maxEntryBytes: 100, maxCacheBytes: 4096);
      await expectLater(vault.save(title: 'oversize', mime: 'video', bytes: Stream.value(Uint8List(101))), throwsStateError);
      await expectLater(vault.save(title: 'wrong', mime: 'video', bytes: Stream.value(Uint8List(1)),
        expectedSha256: List.filled(64, '0').join()), throwsFormatException);
      expect(await vault.list(), isEmpty);
      expect(await dir.list().toList(), isEmpty);
    } finally { await dir.delete(recursive: true); }
  });
}
