import 'dart:io';
import 'package:flutter_test/flutter_test.dart';

void main(){
  test('resolved Flutter lock is present',(){
    final lock=File('pubspec.lock');
    expect(lock.existsSync(),isTrue);
    final text=lock.readAsStringSync();
    expect(text,contains('packages:'));
    expect(text,contains('marb_connection:'));
    expect(text,contains('flutter_secure_storage:'));
  });
}
