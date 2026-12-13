import 'dart:async';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_app/connection_port.dart';
import 'package:marb_app/main.dart';
import 'package:marb_app/shell_controller.dart';

String id(int value)=>'00000000-0000-4000-8000-'+value.toString().padLeft(12,'0');
final account=TrustedAccount(serverId:id(3),userId:id(1),origin:Uri.parse('https://example.test'),label:'Test');
Map<String,Object?> get profile=>{'userId':id(1),'householdId':id(2),'username':'test','displayName':'Test','role':'member','disabled':false};
Map<String,Object?> get server=>{'id':id(3),'displayName':'Test server','apiVersion':'1','capabilities':[]};
Map<String,Object?> get storage=>{'scope':{'householdId':id(2),'kind':'PrivateUser','scopeId':id(1)},'catalog':{'assetCount':2,'logicalBytes':100},'quota':null,'enforcementAvailable':false};

class _Transport implements MarbJsonTransport {
  _Transport(this.read);
  final Future<Object?> Function(String) read;
  bool closed=false;
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer})=>read(path);
  @override void close(){closed=true;}
}
class _Port extends UnavailableConnectionPort {
  _Port(this.transport);
  final _Transport transport;
  @override bool get available=>true;
  @override Future<List<TrustedAccount>> accounts()async=>[account];
  @override Future<ConnectedSession> open(TrustedAccount value)async=>ConnectedSession(account:value,householdId:id(2),
    api:MarbApi.withTransport(origin:value.origin,transport:transport,bearer:'test'));
}
void main(){
  test('controller validates identity, uses scoped reads and purges private data on lock',()async{
    final paths=<String>[];
    final transport=_Transport((path)async{
      paths.add(path);
      if(path.endsWith('/me'))return profile;
      if(path.endsWith('/server'))return server;
      if(path.contains('/storage'))return storage;
      if(path.contains('/jobs'))return {'items':[],'nextCursor':null};
      throw StateError('Unexpected test path');
    });
    final controller=ShellController(_Port(transport));addTearDown(controller.dispose);
    await controller.initialize();await controller.select(account);
    expect(controller.user?.userId,id(1));expect(controller.storage.kind,ReadKind.ready);
    expect(controller.jobs.kind,ReadKind.ready);
    expect(paths.any((p)=>p.contains('scopeKind=PrivateUser')),isTrue);
    expect(paths.any((p)=>p.endsWith('/users')),isFalse);
    controller.lock();expect(transport.closed,isTrue);expect(controller.context,isNull);
    expect(controller.user,isNull);expect(controller.storage.kind,ReadKind.idle);
  });
  test('late profile cannot restore private data after lock',()async{
    final pending=Completer<Object?>();
    final transport=_Transport((_)=>pending.future);
    final controller=ShellController(_Port(transport));addTearDown(controller.dispose);
    await controller.initialize();
    final selecting=controller.select(account);
    await Future<void>.delayed(Duration.zero);
    controller.lock();pending.complete(profile);await selecting;
    expect(controller.context,isNull);expect(controller.user,isNull);expect(transport.closed,isTrue);
  });
  test('feature 401 clears the native session while 403 does not',()async{
    var status=403;
    final transport=_Transport((path)async{
      if(path.endsWith('/me'))return profile;
      if(path.endsWith('/server'))return server;
      if(path.contains('/storage'))return storage;
      if(path.contains('/jobs'))return {'items':[],'nextCursor':null};
      throw MarbApiException(status,'Denied');
    });
    final controller=ShellController(_Port(transport));addTearDown(controller.dispose);
    await controller.initialize();await controller.select(account);
    final feature=controller.context!;
    await expectLater(feature.api.get('/api/v1/photos/assets'),throwsA(isA<MarbApiException>()));
    expect(controller.context,same(feature));
    status=401;
    await expectLater(feature.api.get('/api/v1/photos/assets'),throwsA(isA<MarbApiException>()));
    expect(controller.context,isNull);expect(controller.user,isNull);expect(transport.closed,isTrue);
  });
  test('native path cannot escape pinned gateway scope',(){
    final origin=gatewayOrigin('https://example.test');
    expect(gatewayUri(origin,'/api/v1/jobs?cursor=a%2Fb').host,'example.test');
    for(final path in ['https://other.test/api/v1/jobs','/api/v1/../../outside','/api/v1/%2fsecret','/api/v1/jobs#fragment']){
      expect(()=>gatewayUri(origin,path),throwsFormatException);
    }
  });
  testWidgets('phone has welcoming first run and actionable disconnected feature screens',(tester)async{
    tester.view.physicalSize=const Size(360,740);tester.view.devicePixelRatio=1;
    addTearDown(tester.view.resetPhysicalSize);addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(const MarbApp());await tester.pumpAndSettle();
    expect(find.text('Your digital life, at home.'),findsOneWidget);
    expect(find.byKey(const ValueKey('welcome-connect')),findsOneWidget);
    expect(find.text('Gateway capability: unavailable.'),findsNothing);
    final photos=find.byKey(const ValueKey('nav-1'));
    await tester.ensureVisible(photos);await tester.tap(photos);await tester.pumpAndSettle();
    expect(find.text('All your memories, together.'),findsOneWidget);
    expect(find.text('Connect my phone'),findsOneWidget);
    for(var i=0;i<5;i++)expect(find.byKey(ValueKey('nav-$i')),findsOneWidget);
    expect(tester.takeException(),isNull);
  });
  testWidgets('wide shell uses navigation rail and large text has a bounded layout',(tester)async{
    tester.view.physicalSize=const Size(1200,900);tester.view.devicePixelRatio=1;
    addTearDown(tester.view.resetPhysicalSize);addTearDown(tester.view.resetDevicePixelRatio);
    addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
    await tester.pumpWidget(const MarbApp());await tester.pumpAndSettle();
    expect(find.byType(NavigationRail),findsOneWidget);
    tester.platformDispatcher.textScaleFactorTestValue=1.8;await tester.pumpAndSettle();
    expect(find.byType(NavigationRail),findsNothing);expect(tester.takeException(),isNull);
  });
  testWidgets('setup guide works without server or pairing adapter',(tester)async{
    tester.view.physicalSize=const Size(360,800);tester.view.devicePixelRatio=1;
    addTearDown(tester.view.resetPhysicalSize);addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(const MarbApp());await tester.pumpAndSettle();
    final guide=find.byKey(const ValueKey('welcome-setup'));
    await tester.ensureVisible(guide);await tester.tap(guide);await tester.pumpAndSettle();
    expect(find.text('Set up your own cloud'),findsOneWidget);
    expect(find.text('Get the computer ready'),findsOneWidget);
    expect(find.text('I have an invitation'),findsNothing);
    expect(tester.takeException(),isNull);
  });
  testWidgets('compact navigation reaches every space and settings without horizontal scrolling',(tester)async{
    tester.view.physicalSize=const Size(320,640);tester.view.devicePixelRatio=1;
    tester.platformDispatcher.textScaleFactorTestValue=1.8;
    addTearDown(tester.view.resetPhysicalSize);addTearDown(tester.view.resetDevicePixelRatio);
    addTearDown(tester.platformDispatcher.clearTextScaleFactorTestValue);
    await tester.pumpWidget(const MarbApp());await tester.pumpAndSettle();
    for(var i=1;i<5;i++){
      await tester.tap(find.byKey(ValueKey('nav-$i')));await tester.pumpAndSettle();
      expect(tester.takeException(),isNull);
    }
    await tester.tap(find.byKey(const ValueKey('settings')));await tester.pumpAndSettle();
    expect(find.text('Your home computers'),findsOneWidget);
    await tester.tap(find.byTooltip('Back'));await tester.pumpAndSettle();
    expect(find.text('Keep track of your transfers.'),findsOneWidget);
    expect(tester.takeException(),isNull);
  });
  testWidgets('saved account can still open real scoped controller and storage view',(tester)async{
    final transport=_Transport((path)async{
      if(path.endsWith('/me'))return profile;
      if(path.endsWith('/server'))return server;
      if(path.contains('/storage'))return storage;
      if(path.contains('/jobs'))return {'items':[],'nextCursor':null};
      throw StateError('Unexpected test path');
    });
    await tester.pumpWidget(MarbApp(port:_Port(transport)));await tester.pumpAndSettle();
    expect(find.text('Welcome back.'),findsOneWidget);
    await tester.tap(find.text('Test'));await tester.pumpAndSettle();
    expect(find.text('Hello, Test.'),findsOneWidget);
    expect(find.text('100 B'),findsOneWidget);
    expect(find.text('Storage limits are not currently verified.'),findsOneWidget);
    expect(tester.takeException(),isNull);
  });
  testWidgets('account picker shows saved accounts and switches via verified controller',(tester)async{
    final transport=_Transport((path)async{
      if(path.endsWith('/me'))return profile;
      if(path.endsWith('/server'))return server;
      if(path.contains('/storage'))return storage;
      if(path.contains('/jobs'))return {'items':[],'nextCursor':null};
      throw StateError('Unexpected test path');
    });
    await tester.pumpWidget(MarbApp(port:_Port(transport)));await tester.pumpAndSettle();
    await tester.tap(find.byKey(const ValueKey('account-picker')));await tester.pumpAndSettle();
    expect(find.text('Your accounts'),findsOneWidget);
    final saved=find.descendant(of:find.byType(BottomSheet),matching:find.text('Test'));
    expect(saved,findsOneWidget);
    await tester.tap(saved);await tester.pumpAndSettle();
    expect(find.text('Hello, Test.'),findsOneWidget);
    expect(find.byType(BottomSheet),findsNothing);
    expect(tester.takeException(),isNull);
  });

}
