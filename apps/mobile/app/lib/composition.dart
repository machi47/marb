import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'connection_port.dart';
import 'native_connection.dart';

ConnectionPort createConnectionPort()=>NativeConnectionPort(const FlutterSecureStorage());
