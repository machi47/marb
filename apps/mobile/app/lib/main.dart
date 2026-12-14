import 'dart:async';
import 'package:flutter/material.dart';
import 'package:flutter/foundation.dart' show LicenseRegistry, LicenseEntryWithLineBreaks;
import 'package:flutter/services.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';
import 'connection_port.dart';
import 'device_panel.dart';
import 'host_panel.dart';
import 'pairing_panel.dart';
import 'shell_controller.dart';
import 'composition.dart';
import 'feature_registry.dart';
import 'native_drive.dart';
import 'native_documents.dart';
import 'network_panel.dart';
import 'consumer_ui.dart';

void main(){WidgetsFlutterBinding.ensureInitialized();runApp(MarbApp(port:createConnectionPort(),features:createFeatureRegistry()));}
class MarbApp extends StatefulWidget {
  const MarbApp({super.key,this.port=const UnavailableConnectionPort(),this.features=const {}});
  final ConnectionPort port;
  final Map<String,MarbFeatureBuilder> features;
  @override State<MarbApp> createState()=>_MarbAppState();
}
class _MarbAppState extends State<MarbApp>{
  ThemeMode theme=ThemeMode.system;
  @override void initState(){super.initState();LicenseRegistry.addLicense(()async*{
    final license=await rootBundle.loadString('packages/marb_ui/assets/fonts/OFL.txt');
    yield LicenseEntryWithLineBreaks(const ['Manrope'],license);
  });}
  @override Widget build(BuildContext context)=>MaterialApp(title:'Marb',debugShowCheckedModeBanner:false,
    theme:marbTheme(Brightness.light),darkTheme:marbTheme(Brightness.dark),themeMode:theme,
    home:MarbShell(port:widget.port,features:widget.features,themeMode:theme,onThemeChanged:(value)=>setState(()=>theme=value)));
}
enum _AccountChoice { add, settings }
const _labels=['Home','Photos','Drive','Media','Activity','Settings'];
const _icons=[Icons.home_outlined,Icons.photo_library_outlined,Icons.folder_outlined,Icons.play_circle_outline,Icons.swap_vert,Icons.settings_outlined];
class MarbShell extends StatefulWidget {
  const MarbShell({super.key,required this.port,required this.features,required this.themeMode,required this.onThemeChanged});
  final ConnectionPort port;
  final Map<String,MarbFeatureBuilder> features;
  final ThemeMode themeMode;
  final ValueChanged<ThemeMode> onThemeChanged;
  @override State<MarbShell> createState()=>_MarbShellState();
}
class _MarbShellState extends State<MarbShell> with WidgetsBindingObserver{
  late final ShellController controller;
  late final NativeDriveCoordinator drive;
  int _route=0,_lastSpace=0,_visitedEpoch=-1;
  final Set<int> _visitedLibraries={};
  bool _suspended=false,_initializing=true;
  @override void initState(){
    super.initState();controller=ShellController(widget.port);drive=NativeDriveCoordinator(AndroidDocuments());controller.addListener(_checkDriveAccount);WidgetsBinding.instance.addObserver(this);
    unawaited(controller.initialize().whenComplete((){if(mounted)setState(()=>_initializing=false);}));
  }
  void _checkDriveAccount(){
    final selected=controller.selected;
    if(drive.hasTransfer&&!drive.matches(selected?.serverId,selected?.userId)){drive.clear();return;}
    if(drive.hasTransfer&&!_suspended&&!controller.busy&&controller.context==null&&!drive.externalPickerActive){drive.clear();}
  }
  @override void didChangeAppLifecycleState(AppLifecycleState state){
    if(state==AppLifecycleState.paused||state==AppLifecycleState.hidden){
      if(!_suspended){_suspended=true;drive.onBackground();widget.port.cancelPairing();controller.lock(retainSelection:true,message:controller.selected==null?'':'Private views cleared while the app is in the background.');}
    }else if(state==AppLifecycleState.resumed&&_suspended){
      _suspended=false;unawaited(controller.refresh());
    }
  }
  @override void dispose(){WidgetsBinding.instance.removeObserver(this);controller.removeListener(_checkDriveAccount);drive.dispose();controller.dispose();super.dispose();}
  void _navigate(int index){
    if(index==_route)return;
    setState((){if(index!=5)_lastSpace=index;_route=index;});
  }
  void _connect(){
    if(controller.busy||_initializing)return;
    if(controller.selected!=null){unawaited(controller.refresh());return;}
    if(controller.accounts.isNotEmpty){unawaited(_accountPicker());return;}
    unawaited(_openPairing());
  }
  Future<void> _selectAccount(TrustedAccount account)async{
    if(!mounted||controller.busy||_initializing)return;
    if(controller.context!=null&&controller.selected?.key==account.key)return;
    drive.clear();
    await controller.select(account);
  }
  Future<void> _accountPicker()async{
    if(_initializing||controller.busy)return;
    if(controller.accounts.isEmpty){await _openPairing();return;}
    final result=await showModalBottomSheet<Object>(context:context,isScrollControlled:true,
      useSafeArea:true,showDragHandle:true,builder:(sheet)=>FractionallySizedBox(heightFactor:.78,
        child:ListenableBuilder(listenable:controller,builder:(context,_)=>ListView(
          padding:const EdgeInsets.fromLTRB(20,4,20,24),children:[
            const MarbSectionTitle('Your accounts',subtitle:'Choose which personal cloud to use. Your libraries stay separate.'),
            const SizedBox(height:20),
            for(final account in controller.accounts)
              Builder(builder:(context){
                final active=controller.context!=null&&controller.selected?.key==account.key;
                final name=active?controller.user?.displayName??account.label:account.label;
                return Card(child:ListTile(contentPadding:const EdgeInsets.symmetric(horizontal:16,vertical:6),
                  leading:CircleAvatar(child:Text(name.isEmpty?'?':name.substring(0,1).toUpperCase())),
                  title:Text(name,maxLines:2,overflow:TextOverflow.ellipsis),
                  subtitle:Text(active?'${controller.server?.displayName??account.origin.host} · Connected':account.origin.host),
                  trailing:active?const Icon(Icons.check_circle_outline):const Icon(Icons.chevron_right),
                  onTap:controller.busy?null:()=>Navigator.pop(sheet,account)));
              }),
            const SizedBox(height:14),
            ListTile(leading:const Icon(Icons.person_add_alt_1_outlined),title:const Text('Add another account'),
              onTap:controller.busy?null:()=>Navigator.pop(sheet,_AccountChoice.add)),
            ListTile(leading:const Icon(Icons.manage_accounts_outlined),title:const Text('Manage accounts and devices'),
              onTap:()=>Navigator.pop(sheet,_AccountChoice.settings)),
          ]))));
    if(!mounted||result==null)return;
    if(result is TrustedAccount){await _selectAccount(result);}
    else if(result==_AccountChoice.add){await _openPairing();}
    else if(result==_AccountChoice.settings){_navigate(5);}
  }
  Future<void> _setupGuide()async{
    final wantsPair=await Navigator.of(context).push<bool>(MaterialPageRoute(builder:(ctx)=>Scaffold(
      appBar:AppBar(title:const MarbBrand()),
      body:SafeArea(child:MarbSetupGuide(pairingAvailable:widget.port.available,onInvitation:()=>Navigator.pop(ctx,true))))));
    if(mounted&&wantsPair==true)await _openPairing();
  }
  Future<void> _openPairing()async{
    if(!widget.port.available){await _setupGuide();return;}
    if(widget.port is NativePairingView){await _showNativePairing(widget.port as NativePairingView);}
    else{
      try{
        await Navigator.of(context).push<void>(MaterialPageRoute(builder:(_)=>Scaffold(
          appBar:AppBar(title:const Text('Connect your phone')),
          body:SafeArea(child:ListView(padding:const EdgeInsets.all(20),children:[
            const MarbSectionTitle('Your invitation',subtitle:'Ask the person who set up Marb to send you an invitation.'),
            const SizedBox(height:20),PairingPanel(port:widget.port,onEnrolled:controller.enrolled),
          ])))));
      }finally{widget.port.cancelPairing();}
    }
    if(mounted&&controller.context!=null)_navigate(0);
  }
  String _featureLabel(String id){
    if(!widget.features.containsKey(id))return 'Not included in this app build';
    return switch(_featureState(id)){
      CapabilityState.available=>'Ready to use',
      CapabilityState.degraded=>'Some features are limited',
      CapabilityState.unsupported=>'Not supported on this server',
      CapabilityState.unavailable=>'Needs attention on your home computer',
    };
  }
  Widget _landing(MarbSpace space,String id){
    final connected=controller.context!=null;
    final hasAccount=controller.selected!=null||controller.accounts.isNotEmpty;
    final reason=!connected
      ?(hasAccount?'Reconnect to your home computer to open your private library.':'Connect your phone to a home computer first. You can use an invitation from someone who has already set up Marb.')
      :_featureLabel(id)+'. Ask the person who manages this Marb server for help.';
    return MarbSpaceLanding(space,reason:reason,
      actionLabel:connected?'Check again':hasAccount?'Reconnect':'Connect my phone',
      onAction:controller.busy||_initializing?null:connected?controller.refresh:_connect,
      secondaryLabel:connected?null:'How to set up Marb',onSecondary:connected?null:_setupGuide);
  }
  CapabilityState _featureState(String id){
    final server=controller.server;
    if(server==null)return CapabilityState.unavailable;
    final ids=id=='media'?['media','imports']:id=='backups'?['backups','replication']:[id];
    final states=ids.map(server.stateFor).toList();
    if(states.contains(CapabilityState.available))return CapabilityState.available;
    if(states.contains(CapabilityState.degraded))return CapabilityState.degraded;
    return states.every((state)=>state==CapabilityState.unsupported)?CapabilityState.unsupported:CapabilityState.unavailable;
  }
  Widget? _mountedFeature(String id){
    final featureContext=controller.context,builder=widget.features[id],capability=_featureState(id);
    if(featureContext==null||builder==null||(capability!=CapabilityState.available&&capability!=CapabilityState.degraded))return null;
    return KeyedSubtree(key:ValueKey('$id:${controller.epoch}'),child:builder(featureContext,drive,()=>_navigate(4)));
  }
  Future<void> _openFeature(String id,String title)async{
    await Navigator.of(context).push<void>(MaterialPageRoute(builder:(_)=>Scaffold(
      appBar:AppBar(title:Text(title)),body:SafeArea(child:ListenableBuilder(listenable:controller,
        builder:(context,child)=>_mountedFeature(id)??Center(child:Text('$title is unavailable.')))))));
  }
  Widget _feature(String id,String title){
    final capability=_featureState(id);
    final available=controller.context!=null&&widget.features.containsKey(id)&&
      (capability==CapabilityState.available||capability==CapabilityState.degraded);
    return ListTile(contentPadding:EdgeInsets.zero,
      title:Text(title),subtitle:Text(_featureLabel(id)),
      trailing:Icon(available?Icons.chevron_right_rounded:Icons.info_outline),
      onTap:available?()=>_openFeature(id,title):null);
  }
  Widget _read<T>(ReadState<T> state,Widget Function(T) content,String idle){
    return switch(state.kind){
      ReadKind.idle=>Text(idle),
      ReadKind.loading=>const MarbSkeleton(count:2,label:'Loading account information'),
      ReadKind.error=>MarbNotice(state.error??'Request failed.',error:true,retry:controller.selected==null||controller.busy?null:controller.refresh),
      ReadKind.ready=>content(state.data as T),
    };
  }
  Widget _scope(){
    return DropdownButtonFormField<StorageScope>(key:ValueKey(controller.scope),initialValue:controller.scope,
      decoration:const InputDecoration(labelText:'Storage and job scope'),
      isExpanded:true,items:StorageScope.values.map((s)=>DropdownMenuItem(value:s,child:Text(s.label))).toList(),
      onChanged:controller.busy||controller.server==null?null:(s){if(s!=null)unawaited(controller.changeScope(s));});
  }
  Widget _metric(String label,String value)=>Padding(padding:const EdgeInsets.only(bottom:12),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[Text(label),Text(value,style:Theme.of(context).textTheme.titleLarge)]));
  List<Widget> _home(){
    final s=controller.server;
    if(_initializing)return [const SizedBox(height:48),const MarbLoading(label:'Getting Marb ready…')];
    if(controller.context==null){
      if(controller.busy)return [const SizedBox(height:48),const MarbLoading(label:'Connecting to your home computer…')];
      if(controller.accounts.isEmpty)return [
        MarbWelcome(onConnect:_connect,onSetup:_setupGuide,onExplore:_navigate),
      ];
      return [
        const MarbIllustration(MarbSpace.home),
        MarbSectionTitle('Welcome back.',subtitle:controller.busy?'Connecting to your home computer…':'Choose your home computer to pick up where you left off.'),
        if(controller.selected!=null)FilledButton(onPressed:controller.busy?null:controller.refresh,child:const Text('Reconnect')),
        for(final account in controller.accounts)
          Card(child:ListTile(leading:const Icon(Icons.computer_outlined),title:Text(account.label),
            subtitle:Text(account.origin.host),trailing:const Icon(Icons.chevron_right),
            onTap:controller.busy?null:()=>_selectAccount(account))),
        OutlinedButton(onPressed:controller.busy?null:_openPairing,child:const Text('Connect another computer')),
      ];
    }
    final user=controller.user;
    return [
      MarbSectionTitle(user==null?'Your home cloud':'Hello, ${user.displayName}.',subtitle:s?.displayName),
      MarbPanel(title:'Your storage',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        _scope(),const SizedBox(height:18),
        _read(controller.storage,(data){
          final used=data.originalBytes==null||data.derivativeBytes==null||data.temporaryBytes==null||data.reservedBytes==null
            ?null:data.originalBytes!+data.derivativeBytes!+data.temporaryBytes!+data.reservedBytes!;
          final limit=data.limitBytes;
          final ratio=used!=null&&limit!=null&&limit>0?(used/limit).clamp(0.0,1.0).toDouble():null;
          return Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
            Text(marbBytes(used??data.logicalBytes),style:Theme.of(context).textTheme.headlineLarge),
            Text(used==null?'Catalogued content':limit==null?'Accounted storage':'of ${marbBytes(limit)} allotted'),
            if(ratio!=null)...[const SizedBox(height:14),LinearProgressIndicator(value:ratio,semanticsLabel:'Accounted storage')],
            const SizedBox(height:12),Text('${data.assetCount} items in the catalog'),
            if(!data.enforcementAvailable)const Text('Storage limits are not currently verified.'),
            ExpansionTile(tilePadding:EdgeInsets.zero,title:const Text('Storage details'),children:[
              _metric('Catalog logical usage',marbBytes(data.logicalBytes)),
              _metric('Physical free space',data.physicalFreeBytes==null?'Not reported':marbBytes(data.physicalFreeBytes!)),
              if(data.originalBytes!=null)...[
                _metric('Originals',marbBytes(data.originalBytes!)),
                _metric('Derivatives',marbBytes(data.derivativeBytes!)),
                _metric('Temporary',marbBytes(data.temporaryBytes!)),
                _metric('Reserved',marbBytes(data.reservedBytes!)),
              ],
            ]),
          ]);
        },'Storage information has not loaded yet.'),
      ])),
      Text('Your spaces',style:Theme.of(context).textTheme.titleLarge),
      for(final item in [(MarbSpace.photos,'photos',1),(MarbSpace.drive,'files',2),(MarbSpace.media,'media',3)])
        MarbSpaceTile(item.$1,status:_featureLabel(item.$2),onTap:()=>_navigate(item.$3)),
      MarbSpaceTile(MarbSpace.transfers,onTap:()=>_navigate(4)),
    ];
  }
  List<Widget> _transfers()=>[
    if(controller.context==null)...[
      MarbSpaceLanding(MarbSpace.transfers,reason:'Connect to your home computer to see and manage your transfers.',
        actionLabel:'Connect my phone',onAction:controller.busy||_initializing?null:_connect,
        secondaryLabel:'Setup guide',onSecondary:_setupGuide),
    ]else...[
    const MarbSectionTitle('Activity',subtitle:'Uploads, downloads and server tasks.'),
    NativeDrivePanel(drive:drive,session:controller.context),
    MarbPanel(title:'Server activity',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      _scope(),const SizedBox(height:12),
      const Text('Background work on your home computer.'),
      _read(controller.jobs,(data)=>Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        if(data.isEmpty)const Text('No jobs in this scope.'),
        for(final job in data) Padding(padding:const EdgeInsets.symmetric(vertical:8),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          const Divider(),Text(job.type,style:Theme.of(context).textTheme.titleMedium),
          Text('${job.state} · Attempt ${job.attempt}'),
          if(job.progress!=null)Text('Reported progress: ${job.progress}'),
          if(job.safeErrorCode!=null)Text(job.safeErrorCode!),
        ])),
        if(controller.cursor!=null)OutlinedButton(onPressed:controller.moreBusy?null:controller.loadMore,child:Text(controller.moreBusy?'Loading…':'Load more')),
        if(controller.moreError!=null)MarbNotice(controller.moreError!,error:true),
      ]),'Connect to see jobs.'),
    ])),
    ],
  ];
  Future<void> _confirmRemove(TrustedAccount account,bool local)async{
    final confirmed=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(
      title:Text(local?'Remove local account?':'Sign out of this server?'),
      content:Text(local?'Local credentials will be removed. This will not revoke the server session.':'Marb will request session revocation and remove local credentials. Other devices and data are unaffected.'),
      actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('Cancel')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:Text(local?'Remove':'Sign out'))]));
    if(confirmed==true&&mounted){drive.clear();await controller.signOut(account,localOnly:local);}
  }
  Future<void> _showNativePairing(NativePairingView port) async {
    BuildContext? pairingRoute;
    final view=port.enrollmentView((account)async{
      await controller.enrolled(account);
      final route=pairingRoute;
      if(mounted&&route!=null&&route.mounted&&controller.context!=null&&ModalRoute.of(route)?.isCurrent==true){
        Navigator.of(route).pop();
      }
    });
    try {
      await Navigator.of(context).push<void>(MaterialPageRoute(builder:(route){
        pairingRoute=route;
        return Scaffold(appBar:AppBar(title:const Text('Connect your phone')),body:SafeArea(child:view));
      }));
    } finally {widget.port.cancelPairing();}
  }
  List<Widget> _settings()=>[
    const MarbSectionTitle('Settings',subtitle:'Your account, your devices and how Marb looks.'),
    MarbPanel(title:'Your home computers',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      if(controller.accounts.isEmpty)const Text('No computers connected yet. Add one using a private invitation.'),
      for(final account in controller.accounts)Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        const Divider(),const SizedBox(height:12),Text(account.label,style:Theme.of(context).textTheme.titleMedium),
        Text(account.origin.host),
        if(controller.selected?.key==account.key)Text(controller.context==null?'Selected · disconnected':'Connected'),
        Wrap(spacing:8,runSpacing:8,children:[
          FilledButton.tonal(onPressed:controller.busy?null:()=>_selectAccount(account),child:const Text('Connect')),
          if(widget.port is! NativePairingView||(widget.port as NativePairingView).supportsRemoteSignOut)
            OutlinedButton(onPressed:controller.busy?null:()=>_confirmRemove(account,false),child:const Text('Sign out')),
          TextButton(onPressed:controller.busy?null:()=>_confirmRemove(account,true),child:const Text('Remove locally')),
        ]),
        const SizedBox(height:8),
      ]),
      if(controller.selected!=null)TextButton(onPressed:(){drive.clear();controller.lock();},child:const Text('Lock private view')),
      MarbAction(onPressed:controller.busy||_initializing?null:_openPairing,icon:Icons.add_link,label:'Connect a computer'),
      TextButton(onPressed:_setupGuide,child:const Text('How to set up Marb')),
    ])),
    MarbPanel(title:'Appearance',child:Column(children:[
      for(final option in [
        (ThemeMode.system,'Match my device',Icons.brightness_auto_outlined),
        (ThemeMode.light,'Light',Icons.light_mode_outlined),
        (ThemeMode.dark,'Dark',Icons.dark_mode_outlined),
      ])Semantics(selected:widget.themeMode==option.$1,child:ListTile(
        contentPadding:EdgeInsets.zero,leading:Icon(option.$3),
        title:Text(option.$2),trailing:widget.themeMode==option.$1?const Icon(Icons.check_circle_outline):null,
        onTap:()=>widget.onThemeChanged(option.$1))),
    ])),
    if(controller.context!=null)...[
      if(controller.user?.role=='admin')MarbPanel(title:'Family',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        _feature('identity','Manage household'),
        _read(controller.users,(data)=>Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
          if(data.isEmpty)const Text('No members returned.'),
          for(final u in data)ListTile(title:Text(u.displayName),subtitle:Text(u.disabled?'Disabled':u.role=='admin'?'Administrator':'Member')),
        ]),'Member list has not loaded.'),
      ])),
      MarbPanel(title:'Storage & protection',child:Column(children:[
        _feature('compression','Photo and video quality'),
        if(controller.user?.role=='admin')_feature('backups','Backups and recovery'),
      ])),
      MarbPanel(title:'Connection & advanced',child:ExpansionTile(tilePadding:EdgeInsets.zero,
        title:const Text('Technical details'),subtitle:const Text('Network, devices and computer settings'),
        children:[
          if({CapabilityState.available,CapabilityState.degraded}.contains(_featureState('networking'))) ...[
            NetworkPanel(key:ValueKey('network:${controller.epoch}'),feature:controller.context!,
              onIdentityMismatch:(){drive.clear();controller.lock(retainSelection:true,message:'Unexpected server identity. Verify the trusted server before reconnecting.');}),
            DevicePanel(key:ValueKey('devices:${controller.epoch}'),feature:controller.context!),
          ]else const ListTile(title:Text('Network details'),subtitle:Text('Not reported by this server.')),
          if(controller.user?.role=='admin')
            if({CapabilityState.available,CapabilityState.degraded}.contains(_featureState('host')))
              HostPanel(key:ValueKey('host:${controller.epoch}'),feature:controller.context!)
            else const ListTile(title:Text('Computer performance'),subtitle:Text('Not reported by this server.')),
        ])),
    ],
    const Padding(padding:EdgeInsets.symmetric(vertical:8),child:Text('Marb · Development preview. Use nonessential data until your server and backups are verified.')),
  ];
  @override Widget build(BuildContext context)=>ListenableBuilder(listenable:controller,builder:(context,child){
    return LayoutBuilder(builder:(context,constraints){
      final largeText=MediaQuery.textScalerOf(context).scale(1)>=1.5;
      final wide=constraints.maxWidth>=720&&constraints.maxHeight>=550&&!largeText;
      final contents=switch(_route){0=>_home(),1=>[_landing(MarbSpace.photos,'photos')],
        2=>[_landing(MarbSpace.drive,'files')],3=>[_landing(MarbSpace.media,'media')],4=>_transfers(),_=>_settings()};
      // Retain only visited libraries within the same verified session. No
      // previous account's tree survives a controller epoch change.
      if(_visitedEpoch!=controller.epoch||controller.context==null){
        _visitedEpoch=controller.epoch;_visitedLibraries.clear();
      }
      if(controller.context!=null&&(_route==1||_route==2))_visitedLibraries.add(_route);
      final photo=_visitedLibraries.contains(1)?_mountedFeature('photos'):null;
      final files=_visitedLibraries.contains(2)?_mountedFeature('files'):null;
      final media=_route==3?_mountedFeature('media'):null;
      final selectedSlot=_route==1&&photo!=null?1:_route==2&&files!=null?2:0;
      final fallback=media??ListView(key:PageStorageKey(_route),padding:const EdgeInsets.fromLTRB(20,12,20,24),children:[
        Center(child:ConstrainedBox(constraints:const BoxConstraints(maxWidth:720),child:Column(
          crossAxisAlignment:CrossAxisAlignment.stretch,children:[
          if(controller.notice?.isNotEmpty==true)Padding(padding:const EdgeInsets.only(bottom:16),child:MarbNotice(controller.notice!)),
          if(controller.busy&&controller.context==null&&_route!=0)const Padding(padding:EdgeInsets.only(bottom:12),child:MarbLoading(label:'Connecting…',size:36)),
          for(final content in contents)Padding(padding:const EdgeInsets.only(bottom:16),child:content),
        ]))),
      ]);
      Widget slot(int index,Widget child)=>TickerMode(enabled:selectedSlot==index,
        child:ExcludeFocus(excluding:selectedSlot!=index,child:child));
      final body=IndexedStack(index:selectedSlot,children:[
        slot(0,fallback),slot(1,photo??const SizedBox.shrink()),slot(2,files??const SizedBox.shrink()),
      ]);
      return Scaffold(appBar:AppBar(
        systemOverlayStyle:Theme.of(context).brightness==Brightness.dark?SystemUiOverlayStyle.light:SystemUiOverlayStyle.dark,
        leading:!wide&&_route==5?IconButton(tooltip:'Back',icon:const Icon(Icons.arrow_back),onPressed:()=>_navigate(_lastSpace)):null,
        title:_route==0?const MarbBrand():Text(_labels[_route]),
        actions:[
          if(controller.selected!=null)IconButton(tooltip:'Refresh',onPressed:controller.busy?null:controller.refresh,icon:const Icon(Icons.refresh)),
          if(_route!=5)IconButton(key:const ValueKey('account-picker'),tooltip:'Switch account',
            onPressed:controller.busy||_initializing?null:_accountPicker,
            icon:controller.user==null?const Icon(Icons.account_circle_outlined):CircleAvatar(radius:15,
              child:Text(controller.user!.displayName.isEmpty?'?':controller.user!.displayName.substring(0,1).toUpperCase()))),
          if(_route!=5)IconButton(key:const ValueKey('settings'),tooltip:'Settings and accounts',onPressed:()=>_navigate(5),icon:const Icon(Icons.settings_outlined)),
        ]),
        body:SafeArea(child:wide?Row(children:[
          NavigationRail(selectedIndex:_route,onDestinationSelected:_navigate,labelType:NavigationRailLabelType.all,
            destinations:List.generate(_labels.length,(i)=>NavigationRailDestination(icon:i<5?MarbSpaceIcon(MarbSpace.values[i]):Icon(_icons[i]),selectedIcon:i<5?MarbSpaceIcon(MarbSpace.values[i],selected:true):Icon(_icons[i]),label:Text(_labels[i])))),
          const VerticalDivider(width:1),Expanded(child:body),
        ]):body),
        bottomNavigationBar:wide||_route==5?null:NavigationBar(
          selectedIndex:_route,onDestinationSelected:_navigate,
          labelBehavior:largeText||constraints.maxWidth<350?NavigationDestinationLabelBehavior.alwaysHide:NavigationDestinationLabelBehavior.alwaysShow,
          destinations:List.generate(5,(i)=>NavigationDestination(key:ValueKey('nav-$i'),icon:MarbSpaceIcon(MarbSpace.values[i]),selectedIcon:MarbSpaceIcon(MarbSpace.values[i],selected:true),label:_labels[i])),
        ));
    });
  });
}
