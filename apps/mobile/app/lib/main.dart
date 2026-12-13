import 'dart:async';
import 'package:flutter/material.dart';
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

void main(){WidgetsFlutterBinding.ensureInitialized();runApp(MarbApp(port:createConnectionPort(),features:createFeatureRegistry()));}
class MarbApp extends StatefulWidget {
  const MarbApp({super.key,this.port=const UnavailableConnectionPort(),this.features=const {}});
  final ConnectionPort port;
  final Map<String,MarbFeatureBuilder> features;
  @override State<MarbApp> createState()=>_MarbAppState();
}
class _MarbAppState extends State<MarbApp>{
  ThemeMode theme=ThemeMode.system;
  @override Widget build(BuildContext context)=>MaterialApp(title:'Marb',debugShowCheckedModeBanner:false,
    theme:marbTheme(Brightness.light),darkTheme:marbTheme(Brightness.dark),themeMode:theme,
    home:MarbShell(port:widget.port,features:widget.features,themeMode:theme,onThemeChanged:(value)=>setState(()=>theme=value)));
}
const _labels=['Home','Photos','Drive','Media','Transfers','Settings'];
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
  int _route=0;
  bool _suspended=false;
  @override void initState(){
    super.initState();controller=ShellController(widget.port);drive=NativeDriveCoordinator(AndroidDocuments());controller.addListener(_checkDriveAccount);WidgetsBinding.instance.addObserver(this);
    unawaited(controller.initialize());
  }
  void _checkDriveAccount(){
    final selected=controller.selected;
    if(drive.hasTransfer&&!drive.matches(selected?.serverId,selected?.userId)){drive.clear();return;}
    if(drive.hasTransfer&&!_suspended&&!controller.busy&&controller.context==null&&!drive.externalPickerActive){drive.clear();}
  }
  @override void didChangeAppLifecycleState(AppLifecycleState state){
    if(state==AppLifecycleState.paused||state==AppLifecycleState.hidden){
      if(!_suspended){_suspended=true;drive.onBackground();widget.port.cancelPairing();controller.lock(retainSelection:true,message:'Private views cleared while the app is in the background.');}
    }else if(state==AppLifecycleState.resumed&&_suspended){
      _suspended=false;unawaited(controller.refresh());
    }
  }
  @override void dispose(){WidgetsBinding.instance.removeObserver(this);controller.removeListener(_checkDriveAccount);drive.dispose();controller.dispose();super.dispose();}
  void _navigate(int index){if(index!=_route)setState(()=>_route=index);}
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
    if(controller.context!=null&&widget.features.containsKey(id)&&(capability==CapabilityState.available||capability==CapabilityState.degraded)){
      return MarbPanel(title:title,child:FilledButton.tonal(onPressed:()=>_openFeature(id,title),child:Text('Open $title')));
    }
    return MarbPanel(title:'$title unavailable',child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
      Text('Gateway capability: ${capability.name}.'),
      const Text('A verified session and connected feature implementation are required.'),
      TextButton(onPressed:controller.selected==null||controller.busy?null:controller.refresh,child:const Text('Check availability')),
    ]));
  }
  Widget _read<T>(ReadState<T> state,Widget Function(T) content,String idle){
    return switch(state.kind){
      ReadKind.idle=>Text(idle),
      ReadKind.loading=>const LinearProgressIndicator(semanticsLabel:'Loading'),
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
    return [
      MarbPanel(title:s?.displayName??'Your household, your data',child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
        Text(s==null?'Select a trusted account or pair this device.':'Gateway authenticated. Storage and jobs are reported by this server.'),
        if(controller.user!=null)Text('Signed in as ${controller.user!.displayName}'),
        if(s==null)TextButton(onPressed:()=>_navigate(5),child:const Text('Connection settings')),
      ])),
      MarbPanel(title:'Storage',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        _scope(),const SizedBox(height:16),
        _read(controller.storage,(data)=>Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          _metric('Catalog logical usage',marbBytes(data.logicalBytes)),Text('${data.assetCount} catalogued assets'),
          const Divider(),_metric('Scope quota',data.limitBytes==null?'Not reported':marbBytes(data.limitBytes!)),
          Text(data.enforcementAvailable?'Quota enforcement reported available':'Quota enforcement not available'),
          _metric('Physical free space',data.physicalFreeBytes==null?'Not reported':marbBytes(data.physicalFreeBytes!)),
          if(data.originalBytes!=null)...[
            const Divider(),_metric('Originals',marbBytes(data.originalBytes!)),_metric('Derivatives',marbBytes(data.derivativeBytes!)),
            _metric('Temporary',marbBytes(data.temporaryBytes!)),_metric('Reserved',marbBytes(data.reservedBytes!)),
          ],
        ]),'Connect to see storage.'),
      ])),
      MarbPanel(title:'Services',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        for(final item in [(1,'photos'),(2,'files'),(3,'media')]) ListTile(
          leading:Icon(_icons[item.$1]),title:Text(_labels[item.$1]),subtitle:Text(_featureState(item.$2).name),onTap:()=>_navigate(item.$1))
      ])),
    ];
  }
  List<Widget> _transfers()=>[
    NativeDrivePanel(drive:drive,session:controller.context),
    MarbPanel(title:'Gateway jobs',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      _scope(),const SizedBox(height:12),
      const Text('These are server jobs, separate from device-local transfers.'),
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
    ]))
  ];
  Future<void> _confirmRemove(TrustedAccount account,bool local)async{
    final confirmed=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(
      title:Text(local?'Remove local account?':'Sign out of this server?'),
      content:Text(local?'Local credentials will be removed. This will not revoke the server session.':'Marb will request session revocation and remove local credentials. Other devices and data are unaffected.'),
      actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('Cancel')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:Text(local?'Remove':'Sign out'))]));
    if(confirmed==true&&mounted){drive.clear();await controller.signOut(account,localOnly:local);}
  }
  Future<void> _showNativePairing(NativePairingView port) async {
    final view=port.enrollmentView(controller.enrolled);
    try {
      await Navigator.of(context).push<void>(MaterialPageRoute(builder:(_)=>Scaffold(
        appBar:AppBar(title:const Text('Pair this device')),body:SafeArea(child:view))));
    } finally {widget.port.cancelPairing();}
  }
  List<Widget> _settings()=>[
    MarbPanel(title:'Appearance',child:DropdownButtonFormField<ThemeMode>(
      key:ValueKey(widget.themeMode),initialValue:widget.themeMode,decoration:const InputDecoration(labelText:'Theme'),
      items:ThemeMode.values.map((v)=>DropdownMenuItem(value:v,child:Text(v.name))).toList(),onChanged:(v){if(v!=null)widget.onThemeChanged(v);})),
    MarbPanel(title:'Trusted servers and accounts',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      if(controller.accounts.isEmpty)const Text('No trusted accounts are stored.'),
      for(final account in controller.accounts)Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        const Divider(),Text(account.label,style:Theme.of(context).textTheme.titleMedium),Text(account.origin.toString()),
        if(controller.selected?.key==account.key)const Text('Selected'),
        Wrap(spacing:8,runSpacing:8,children:[
          FilledButton.tonal(onPressed:controller.busy?null:(){drive.clear();unawaited(controller.select(account));},child:const Text('Select')),
          if(widget.port is! NativePairingView||(widget.port as NativePairingView).supportsRemoteSignOut)
            OutlinedButton(onPressed:controller.busy?null:()=>_confirmRemove(account,false),child:const Text('Sign out')),
          TextButton(onPressed:controller.busy?null:()=>_confirmRemove(account,true),child:const Text('Remove locally')),
        ]),
      ]),
      if(controller.selected!=null)TextButton(onPressed:(){drive.clear();controller.lock();},child:const Text('Lock local view')),
    ])),
    if(widget.port is NativePairingView)
      MarbPanel(title:'Pair this device',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
        const Text('Use an invitation from a trusted Marb administrator. Review the server address and certificate fingerprint, then compare the approval code.'),
        FilledButton(onPressed:controller.busy?null:()=>_showNativePairing(widget.port as NativePairingView),child:const Text('Scan or enter invitation')),
        if(!(widget.port as NativePairingView).supportsRemoteSignOut)
          const Text('Remote sign-out is not available in this native build. Remove locally, then revoke the device from an authorized session.'),
      ]))
    else PairingPanel(port:widget.port,onEnrolled:controller.enrolled),
    if(controller.user?.role=='admin')MarbPanel(title:'Household members',child:_read(controller.users,(data)=>Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      const Text('Read-only list authorized by the gateway.'),
      if(data.isEmpty)const Text('No members returned.'),
      for(final u in data)ListTile(title:Text(u.displayName),subtitle:Text('${u.username} · ${u.role} · ${u.disabled?'Disabled':'Enabled'}')),
    ]),'Member list unavailable.')),
    if(controller.context!=null&&{CapabilityState.available,CapabilityState.degraded}.contains(_featureState('networking')))
      ...[
        NetworkPanel(key:ValueKey('network:${controller.epoch}'),feature:controller.context!,
          onIdentityMismatch:(){drive.clear();controller.lock(retainSelection:true,message:'Unexpected server identity. Verify the trusted server before reconnecting.');}),
        DevicePanel(key:ValueKey('devices:${controller.epoch}'),feature:controller.context!),
      ],
    if(controller.user?.role=='admin'&&controller.context!=null&&{CapabilityState.available,CapabilityState.degraded}.contains(_featureState('host')))
      HostPanel(key:ValueKey('host:${controller.epoch}'),feature:controller.context!)
    else const MarbPanel(title:'Host and workload profiles',child:Text('A verified household administrator session and available host adapter are required.')),
    _feature('identity','Household administration'),_feature('compression','Compression preferences'),_feature('backups','Protection and recovery'),
  ];
  @override Widget build(BuildContext context)=>ListenableBuilder(listenable:controller,builder:(context,child){
    return LayoutBuilder(builder:(context,constraints){
      final wide=constraints.maxWidth>=900&&MediaQuery.textScalerOf(context).scale(1)<1.6;
      final contents=switch(_route){0=>_home(),1=>[_feature('photos','Photos')],2=>[_feature('files','Drive')],3=>[_feature('media','Media')],4=>_transfers(),_=>_settings()};
      final featureId=switch(_route){1=>'photos',2=>'files',3=>'media',_=>null};
      // A peer may use Expanded/ListView. Mount it in a bounded viewport, never
      // inside the shell's unbounded scroll view.
      final mounted=featureId==null?null:_mountedFeature(featureId);
      final body=mounted??ListView(key:PageStorageKey(_route),padding:const EdgeInsets.all(16),children:[
        if(controller.notice!=null)Padding(padding:const EdgeInsets.only(bottom:12),child:MarbNotice(controller.notice!)),
        if(controller.busy)const Padding(padding:EdgeInsets.only(bottom:12),child:LinearProgressIndicator(semanticsLabel:'Connecting to gateway')),
        for(final content in contents)Padding(padding:const EdgeInsets.only(bottom:16),child:content),
      ]);
      return Scaffold(appBar:AppBar(title:Text('Marb · ${_labels[_route]}'),actions:[
        IconButton(tooltip:'Refresh gateway data',onPressed:controller.busy||controller.selected==null?null:controller.refresh,icon:const Icon(Icons.refresh)),
      ]),
      body:SafeArea(child:wide?Row(children:[
        NavigationRail(selectedIndex:_route,onDestinationSelected:_navigate,labelType:NavigationRailLabelType.all,
          destinations:List.generate(_labels.length,(i)=>NavigationRailDestination(icon:Icon(_icons[i]),label:Text(_labels[i])))),
        const VerticalDivider(width:1),Expanded(child:body),
      ]):body),
      bottomNavigationBar:wide?null:SafeArea(top:false,child:Material(color:Theme.of(context).colorScheme.surfaceContainer,
        child:SingleChildScrollView(scrollDirection:Axis.horizontal,padding:const EdgeInsets.symmetric(horizontal:6),child:Row(children:[
          for(var i=0;i<_labels.length;i++)Semantics(selected:_route==i,child:TextButton.icon(
            key:ValueKey('nav-$i'),onPressed:()=>_navigate(i),icon:Icon(_icons[i]),label:Text(_labels[i]),
            style:TextButton.styleFrom(minimumSize:const Size(48,48),backgroundColor:_route==i?Theme.of(context).colorScheme.secondaryContainer:null))),
        ])))));
    });
  });
}
