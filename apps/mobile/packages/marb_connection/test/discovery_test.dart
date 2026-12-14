import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_connection/marb_connection.dart';

void main() {
  test('DNS-SD address hints accept only explicit private IPv4 and valid ports', () {
    for (final ip in ['10.0.0.1','172.16.0.1','172.31.255.254','192.168.1.1']) {
      expect(LanDiscovery.privateAddressHint(InternetAddress(ip),8443).toString(),
        'https://$ip:8443');
    }
    for (final ip in ['127.0.0.1','0.0.0.0','100.64.0.1','172.15.0.1','172.32.0.1',
      '169.254.1.1','8.8.8.8','224.0.0.1','::1','fd00::1']) {
      expect(LanDiscovery.privateAddressHint(InternetAddress(ip),8443),isNull);
    }
    expect(LanDiscovery.privateAddressHint(InternetAddress('192.168.1.1'),0),isNull);
  });
}
