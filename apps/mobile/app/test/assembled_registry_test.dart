import 'dart:io';
import 'package:flutter/widgets.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_app/feature_registry.dart';
import 'package:marb_app/native_drive.dart';
import 'package:marb_app/native_documents.dart';

class _NoNetwork implements MarbJsonTransport {
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer})async{
    throw StateError('Constructor must not start a request');
  }
  @override void close(){}
}
void main(){
  test('generated registry constructs actual locally composed peer entrypoints',(){
    final registry=createFeatureRegistry();
    const packages={
      'photos':'marb_photos','files':'marb_files','media':'marb_media',
      'backups':'marb_protection','compression':'marb_compression',
    };
    final installed=packages.entries.where((p)=>File('../packages/${p.value}/pubspec.yaml').existsSync()).map((p)=>p.key).toSet();
    expect(registry.keys.toSet(),installed);
    if(Platform.environment['MARB_REQUIRE_ASSEMBLED']=='1'){
      expect(installed,packages.keys.toSet(),reason:'An integration run must not qualify an incomplete registry.');
      expect(File('../packages/marb_connection/pubspec.yaml').existsSync(),isTrue);
    }
    final api=MarbApi.withTransport(origin:Uri.parse('https://synthetic.example.test'),transport:_NoNetwork(),bearer:'synthetic');
    final drive=NativeDriveCoordinator(AndroidDocuments(supported:false));
    addTearDown(api.close);addTearDown(drive.dispose);
    final context=MarbFeatureContext(api:api,serverId:'00000000-0000-4000-8000-000000000001',userId:'00000000-0000-4000-8000-000000000002');
    for(final entry in registry.entries){
      expect(entry.value(context,drive,(){}),isA<Widget>(),reason:'Actual constructor for ${entry.key}');
    }
  });
}
