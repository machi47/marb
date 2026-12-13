import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_photos/marb_photos.dart';

const assetId='00000000-0000-4000-8000-000000000003';
class _PhotoTransport implements MarbJsonTransport{
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer})async{
    if(path.startsWith('/api/v1/photos/albums'))return [];
    if(path.startsWith('/api/v1/photos/assets?'))return {'items':[{
      'id':assetId,'name':'Lake.jpg','mimeType':'image/jpeg','size':64,
      'sha256':List.filled(64,'a').join(),'favorite':false,'capturedAt':'2026-12-13T10:00:00Z',
      'motionVideoAssetId':null,
    }],'nextCursor':null};
    throw StateError('Unexpected test path');
  }
  @override void close(){}
}
void main(){
  testWidgets('gallery uses real returned entries and opens a scoped inline preview',(tester)async{
    tester.view.physicalSize=const Size(390,844);tester.view.devicePixelRatio=1;
    addTearDown(tester.view.resetPhysicalSize);addTearDown(tester.view.resetDevicePixelRatio);
    final api=MarbApi.withTransport(origin:Uri.parse('https://synthetic.example.test'),transport:_PhotoTransport(),bearer:'synthetic');
    addTearDown(api.close);
    final context=MarbFeatureContext(api:api,serverId:'00000000-0000-4000-8000-000000000001',
      userId:'00000000-0000-4000-8000-000000000002');
    await tester.pumpWidget(MaterialApp(home:Scaffold(body:MarbPhotosPage(context:context))));
    await tester.pumpAndSettle();
    final tile=find.byKey(const ValueKey('photo:$assetId'));
    await tester.ensureVisible(tile);await tester.tap(tile);await tester.pumpAndSettle();
    expect(find.text('Lake.jpg'),findsOneWidget);
    expect(find.text('Photo preview'),findsOneWidget);
    expect(find.text('View original'),findsNothing);
    await tester.tap(find.byTooltip('Back to photos'));await tester.pumpAndSettle();
    expect(tile,findsOneWidget);
    await tester.longPress(tile);await tester.pumpAndSettle();
    expect(find.text('1 selected'),findsOneWidget);
    await tester.tap(find.byTooltip('Clear selection'));await tester.pumpAndSettle();
    expect(find.text('1 selected'),findsNothing);
    expect(tester.takeException(),isNull);
  });
}
