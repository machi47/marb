import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_files/marb_files.dart';
const folderId='00000000-0000-4000-8000-000000000003';
const fileId='00000000-0000-4000-8000-000000000004';
class _FilesTransport implements MarbJsonTransport{
  final paths=<String>[];
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer})async{
    paths.add(path);
    final folder=Uri.parse(path).queryParameters['folder'];
    if(folder==null)return {'items':[{'id':folderId,'locator':'test-folder','name':'Documents','directory':true,
      'sizeBytes':null,'etag':null,'modifiedAt':null}],'nextCursor':null};
    return {'items':[{'id':fileId,'locator':'test-file','name':'Receipt.pdf','directory':false,
      'sizeBytes':1500,'etag':'test','modifiedAt':null}],'nextCursor':null};
  }
  @override void close(){}
}
void main(){
  testWidgets('Drive opens real scoped folders, supports grid and file details', (tester)async{
    tester.view.physicalSize=const Size(390,844);tester.view.devicePixelRatio=1;
    addTearDown(tester.view.resetPhysicalSize);addTearDown(tester.view.resetDevicePixelRatio);
    final transport=_FilesTransport();
    final api=MarbApi.withTransport(origin:Uri.parse('https://synthetic.example.test'),transport:transport,bearer:'synthetic');
    addTearDown(api.close);
    final scope=MarbFeatureContext(api:api,serverId:'00000000-0000-4000-8000-000000000001',
      userId:'00000000-0000-4000-8000-000000000002');
    await tester.pumpWidget(MaterialApp(home:Scaffold(body:MarbFilesPage(context:scope))));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const ValueKey('file:$folderId')));await tester.pumpAndSettle();
    expect(transport.paths.any((p)=>Uri.parse(p).queryParameters['folder']=='test-folder'),isTrue);
    await tester.tap(find.byTooltip('Grid view'));await tester.pumpAndSettle();
    final file=find.byKey(const ValueKey('file:$fileId'));
    await tester.ensureVisible(file);await tester.tap(file);await tester.pumpAndSettle();
    expect(find.text('Receipt.pdf'),findsOneWidget);
    expect(find.text('1.5 KB'),findsOneWidget);
    expect(find.text('Save to device'),findsNothing);
    await tester.tap(find.text('Back to files'));await tester.pumpAndSettle();
    expect(file,findsOneWidget);
    await tester.longPress(file);await tester.pumpAndSettle();
    expect(find.text('1 selected'),findsOneWidget);
    expect(find.text('1.5 KB in selected files'),findsOneWidget);
    await tester.tap(find.byTooltip('Clear selection'));await tester.pumpAndSettle();
    expect(find.text('1 selected'),findsNothing);
    expect(tester.takeException(),isNull);
  });
}
