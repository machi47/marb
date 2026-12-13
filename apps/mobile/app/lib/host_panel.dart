import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';
import 'drive_transfer.dart' show driveKey;

const hostProfiles=['Auto','Balanced','Gaming','Paused'];
class HostObservation {
  const HostObservation(this.observedAt,this.ready,this.diskWritable,this.freeBytes,this.totalBytes,
    this.requested,this.effective,this.gameDetected,this.detectionAvailable,this.backgroundConcurrency);
  final DateTime observedAt;
  final bool ready,diskWritable,gameDetected,detectionAvailable;
  final int? freeBytes,totalBytes;
  final String requested,effective;
  final int backgroundConcurrency;
  factory HostObservation.fromJson(Object? raw){
    final v=jsonObject(raw),requested=requiredString(v['requestedProfile']),effective=requiredString(v['effectiveProfile']);
    final free=optionalCount(v['freeBytes']),total=optionalCount(v['totalBytes']),concurrency=byteCount(v['backgroundConcurrency']);
    if(!hostProfiles.contains(requested)||!hostProfiles.contains(effective)||concurrency>64||
        (free!=null&&total!=null&&free>total))throw const FormatException('Invalid host status');
    return HostObservation(wireTime(v['observedAt']),boolField(v['ready']),boolField(v['diskWritable']),free,total,
      requested,effective,boolField(v['gameDetected']),boolField(v['detectionAvailable']),concurrency);
  }
}
class HostPanel extends StatefulWidget {
  const HostPanel({super.key,required this.feature});
  final MarbFeatureContext feature;
  @override State<HostPanel> createState()=>_HostPanelState();
}
class _HostPanelState extends State<HostPanel>{
  HostObservation? status;
  String selection='Auto';
  String? unconfirmed,message;
  DateTime? receivedAt;
  bool busy=false;
  int generation=0;
  bool _current(int g)=>mounted&&g==generation;
  @override void initState(){super.initState();_refresh();}
  @override void dispose(){generation++;super.dispose();}
  Future<void> _refresh()async{
    if(busy||!mounted)return;
    final g=++generation,pending=unconfirmed;
    setState((){busy=true;status=null;message=null;});
    try{
      final result=HostObservation.fromJson(await widget.feature.api.get('/api/v1/host/status'));
      if(_current(g))setState((){
        status=result;selection=result.requested;receivedAt=DateTime.now();unconfirmed=null;
        if(pending!=null)message='Current requested profile: ${result.requested}. The earlier $pending request was not confirmed. Review the current state before another change.';
      });
    }catch(_){if(_current(g))setState(()=>message='Fresh host status is unavailable. Check administrator permission or host configuration.');}
    finally{if(_current(g))setState(()=>busy=false);}
  }
  Future<void> _confirm()async{
    final observation=status,requested=selection,g=generation;
    if(busy||observation==null||unconfirmed!=null||requested==observation.requested||!widget.feature.api.supportsTransfers)return;
    final choice=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(
      title:Text('Request $requested profile?'),content:const Text('This changes workload policy on the household server. The effective profile depends on the host adapter.'),
      actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('Cancel')),
        FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('Confirm'))]));
    if(choice!=true||!_current(g)||busy||status!=observation)return;
    if(receivedAt==null||DateTime.now().difference(receivedAt!)>const Duration(minutes:1)){
      setState((){status=null;message='Refresh host status before changing the profile.';});return;
    }
    final next=++generation;
    setState((){busy=true;message=null;unconfirmed=requested;});
    try{
      final result=HostObservation.fromJson(await widget.feature.api.jsonRequest('PUT','/api/v1/host/profile',
        body:{'profile':requested},idempotencyKey:driveKey()));
      if(result.requested!=requested)throw const FormatException('Unconfirmed host profile');
      if(_current(next))setState((){
        status=result;selection=result.requested;receivedAt=DateTime.now();unconfirmed=null;
        message='The gateway confirmed the requested $requested profile.';
      });
    }catch(_){if(_current(next))setState((){
      status=null;message='Profile change could not be confirmed. Read current host status before another change.';
    });}
    finally{if(_current(next))setState(()=>busy=false);}
  }
  @override Widget build(BuildContext context){
    final s=status;
    return MarbPanel(title:'Host and workload profiles',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      const Text('Requested and effective profiles may differ. Actual behavior depends on the host adapter.'),
      OutlinedButton(onPressed:busy?null:_refresh,child:const Text('Refresh host status')),
      if(busy)const LinearProgressIndicator(semanticsLabel:'Contacting host'),
      if(s!=null)...[
        Text('Observed at: ${s.observedAt.toLocal()}'),Text(s.ready?'Host ready':'Host not ready'),
        Text(s.diskWritable?'Storage writable':'Storage not writable'),
        Text('Physical free space: ${s.freeBytes==null?'Not reported':marbBytes(s.freeBytes!)}'),
        Text('Physical capacity: ${s.totalBytes==null?'Not reported':marbBytes(s.totalBytes!)}'),
        Text('Requested: ${s.requested} · Effective: ${s.effective}'),
        Text('Game detection: ${!s.detectionAvailable?'Unavailable':s.gameDetected?'Game detected':'No game detected'}'),
        Text('Background concurrency: ${s.backgroundConcurrency}'),
        const SizedBox(height:12),
        DropdownButtonFormField<String>(key:ValueKey(selection),initialValue:selection,isExpanded:true,
          decoration:const InputDecoration(labelText:'Requested workload profile'),
          items:hostProfiles.map((mode)=>DropdownMenuItem(value:mode,child:Text(mode))).toList(),
          onChanged:busy||unconfirmed!=null||!widget.feature.api.supportsTransfers?null:(value){if(value!=null)setState(()=>selection=value);}),
        const Text('Auto follows host policy. Balanced allows ordinary background work. Gaming reduces background interference. Paused requests suspension of background work.'),
        FilledButton(onPressed:busy||unconfirmed!=null||selection==s.requested||!widget.feature.api.supportsTransfers?null:_confirm,child:const Text('Review profile change')),
      ]else if(!busy)const Text('Host status is not available.'),
      if(message!=null)MarbNotice(message!),
    ]));
  }
}
