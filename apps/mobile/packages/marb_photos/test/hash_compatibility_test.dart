import 'dart:typed_data';
import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  test('SHA-256 fixed vectors and split input', () async {
    expect(sha256.convert([]).toString(),
        'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855');
    const abc =
        'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad';
    expect(sha256.convert([97, 98, 99]).toString(), abc);
    expect(
        (await sha256.bind(Stream<List<int>>.fromIterable([
          [97], [], [98, 99],
        ])).single).toString(),
        abc);
  });

  test('hash across actual transfer chunk boundary', () async {
    final bytes = Uint8List(4 * 1024 * 1024 + 1);
    bytes[bytes.length - 1] = 1;
    final digest = await sha256.bind(Stream<List<int>>.fromIterable([
      Uint8List.sublistView(bytes, 0, bytes.length - 1),
      Uint8List.sublistView(bytes, bytes.length - 1),
    ])).single;
    expect(digest, sha256.convert(bytes));
  });
}
