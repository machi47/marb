import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_media/marb_media.dart';
class _MediaTransport implements MarbJsonTransport {
  final paths=<String>[];
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer}) async {
    paths.add(path);
    if(path=='/api/v1/media/libraries')return [{'id':'library_0123456789','name':'Movies','scope':'PrivateUser'}];
    if(path.startsWith('/api/v1/media/libraries/library_0123456789/items'))return {'items':[{
      'id':'movie_01234567890','name':'Fixture movie','type':'Movie','year':2020,'overview':'Synthetic test title',
      'durationTicks':36000000000,'resumeTicks':600000000,
    }],'nextCursor':null};
    if(path.startsWith('/api/v1/imports?'))return {'items':[],'nextCursor':null};
    throw StateError('Unexpected test path');
  }
  @override void close(){}
}
void main(){
  testWidgets('media automatically opens real library and separates imports and downloads',(tester)async{
    tester.view.physicalSize=const Size(390,844);tester.view.devicePixelRatio=1;
    addTearDown(tester.view.resetPhysicalSize);addTearDown(tester.view.resetDevicePixelRatio);
    final transport=_MediaTransport();
    final api=MarbApi.withTransport(origin:Uri.parse('https://synthetic.example.test'),transport:transport,bearer:'synthetic');
    addTearDown(api.close);
    final scope=MarbFeatureContext(api:api,serverId:'00000000-0000-4000-8000-000000000001',
      userId:'00000000-0000-4000-8000-000000000002');
    await tester.pumpWidget(MaterialApp(home:Scaffold(body:MarbMediaPage(context:scope))));
    await tester.pumpAndSettle();
    expect(transport.paths.any((p)=>p.endsWith('/library_0123456789/items')),isTrue);
    expect(find.text('Pick up where you left off'),findsOneWidget);
    expect(find.text('Continue watching'),findsOneWidget);
    expect(find.text('HTTPS media URL'),findsNothing);
    await tester.tap(find.text('Downloads'));await tester.pumpAndSettle();
    expect(find.text('Downloads are not set up'),findsOneWidget);
    await tester.tap(find.text('Imports'));await tester.pumpAndSettle();
    expect(find.text('Bring something new'),findsOneWidget);
    expect(find.text('Continue watching'),findsNothing);
    expect(tester.takeException(),isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });
}
