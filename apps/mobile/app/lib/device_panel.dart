import 'dart:math';
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';

class _Device {
  const _Device(this.id,this.name,this.created,this.revoked);
  final String id,name;
  final DateTime created;
  final DateTime? revoked;
  factory _Device.parse(Object? raw,String userId){
    final v=jsonObject(raw),name=requiredString(v['displayName']);
    if(canonicalUuid(v['userId'])!=userId||name.length>100||RegExp(r'[\x00-\x1f\x7f]').hasMatch(name)){
      throw const FormatException('Invalid device');
    }
    final created=wireTime(v['createdAt']),revoked=v['revokedAt']==null?null:wireTime(v['revokedAt']);
    if(revoked!=null&&revoked.isBefore(created))throw const FormatException('Invalid device lifetime');
    return _Device(canonicalUuid(v['deviceId']),name,created,revoked);
  }
}
class DevicePanel extends StatefulWidget {
  const DevicePanel({super.key,required this.feature});
  final MarbFeatureContext feature;
  @override State<DevicePanel> createState()=>_DevicePanelState();
}
class _DevicePanelState extends State<DevicePanel> {
  List<_Device> devices=const [];
  bool busy=false;
  String? notice;
  bool error=false;
  int generation=0;
  @override void initState(){super.initState();_refresh();}
  @override void dispose(){generation++;super.dispose();}
  bool _current(int value)=>mounted&&value==generation;
  Future<void> _refresh({bool preserveNotice=false})async{
    if(busy||!mounted)return;
    final g=++generation;setState((){busy=true;if(!preserveNotice){notice=null;error=false;}});
    try{
      final raw=await widget.feature.api.get('/api/v1/devices');
      if(raw is! List||raw.length>1000)throw const FormatException('Invalid devices');
      final list=raw.map((value)=>_Device.parse(value,widget.feature.userId)).toList();
      if(list.map((item)=>item.id).toSet().length!=list.length)throw const FormatException('Duplicate devices');
      if(_current(g))setState(()=>devices=List.unmodifiable(list));
    }catch(_){if(_current(g))setState((){devices=const [];notice='Cannot read authorized devices. Check connection or permission.';error=true;});}
    finally{if(_current(g))setState(()=>busy=false);}
  }
  Future<void> _confirm(_Device device)async{
    if(busy||!widget.feature.api.supportsNoContent)return;
    final accepted=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(
      title:Text('Revoke ${device.name}?'),
      content:const Text('This ends the device’s server sessions, possibly including this one. It does not delete stored files or photos.'),
      actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('Cancel')),
        FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('Confirm revocation'))]));
    if(accepted!=true||!mounted||busy)return;
    final g=++generation;setState((){busy=true;notice=null;error=false;});
    try{
      final random=Random.secure(),key=List.generate(32,(_)=>random.nextInt(256).toRadixString(16).padLeft(2,'0')).join();
      await widget.feature.api.noContent('DELETE','/api/v1/devices/${device.id}',idempotencyKey:key);
      if(_current(g))setState(()=>notice='Server confirmed device revocation.');
    }catch(_){if(_current(g))setState((){notice='Revocation could not be confirmed. Refresh devices before another attempt.';error=true;});}
    finally{if(_current(g))setState(()=>busy=false);}
    if(_current(g)&&!error)await _refresh(preserveNotice:true);
  }
  @override Widget build(BuildContext context)=>MarbPanel(title:'My devices',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
    const Text('View the devices associated with this account.'),
    OutlinedButton(onPressed:busy?null:()=>_refresh(),child:const Text('Refresh devices')),
    if(busy)const LinearProgressIndicator(semanticsLabel:'Contacting gateway'),
    if(notice!=null)MarbNotice(notice!,error:error),
    if(!busy&&!error&&devices.isEmpty)const Text('No devices returned.'),
    for(final device in devices)Padding(padding:const EdgeInsets.symmetric(vertical:8),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
      const Divider(),Text(device.name,style:Theme.of(context).textTheme.titleMedium),
      Text('Enrolled ${device.created.toLocal()} · ${device.revoked==null?'Active':'Revoked'}'),
      if(device.revoked==null&&widget.feature.api.supportsNoContent)
        OutlinedButton(onPressed:busy?null:()=>_confirm(device),child:const Text('Revoke device')),
    ])),
  ]));
}
