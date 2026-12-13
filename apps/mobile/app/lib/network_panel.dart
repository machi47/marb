import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';
import 'network_status.dart';

class NetworkPanel extends StatefulWidget {
  const NetworkPanel({super.key,required this.feature,required this.onIdentityMismatch});
  final MarbFeatureContext feature;
  final VoidCallback onIdentityMismatch;
  @override State<NetworkPanel> createState()=>_NetworkPanelState();
}
class _NetworkPanelState extends State<NetworkPanel>{
  NetworkStatus? status;
  String? error;
  bool busy=false;
  int generation=0;
  @override void didUpdateWidget(covariant NetworkPanel old){
    super.didUpdateWidget(old);
    if(old.feature!=widget.feature){generation++;status=null;error=null;busy=false;}
  }
  @override void dispose(){generation++;super.dispose();}
  bool _current(int g)=>mounted&&g==generation;
  Future<void> _check()async{
    if(busy)return;
    final g=++generation,session=widget.feature;
    setState((){status=null;error=null;busy=true;});
    try{
      final result=await inspectNetwork(session);
      if(_current(g))setState(()=>status=result);
    }on NetworkIdentityMismatch{
      if(_current(g))widget.onIdentityMismatch();
    }on MarbApiException catch(e){
      if(_current(g))setState(()=>error=e.status==401?'Session ended. Reconnect.':
        e.status==403?'Network diagnostics are not permitted for this account.':'Trusted server check unavailable.');
    }catch(_){
      if(_current(g))setState(()=>error='Network identity response was not valid.');
    }finally{if(_current(g))setState(()=>busy=false);}
  }
  String _path(NetworkPath p)=>switch(p){
    NetworkPath.direct=>'Direct tailnet connection observed',
    NetworkPath.derpRelay=>'Tailscale DERP relay observed',
    NetworkPath.peerRelay=>'Tailscale peer relay observed',
    NetworkPath.unknown=>'Path unknown',
  };
  @override Widget build(BuildContext context){
    final result=status,observation=result?.observation;
    return MarbPanel(title:'Connection diagnostics',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      OutlinedButton(onPressed:busy?null:_check,child:Text(busy?'Checking network path…':'Check network path')),
      if(busy)const LinearProgressIndicator(semanticsLabel:'Checking connection'),
      if(error!=null)MarbNotice(error!,error:true),
      if(result!=null)Semantics(liveRegion:true,child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
        const Text('Trusted server reachable'),
        Text('Gateway response: ${result.responseTime.inMilliseconds} ms (includes TLS and processing)'),
        if(observation!=null)...[
          Text(_path(observation.path)),
          Text('Server observation: ${observation.observedAt.toLocal()}'),
        ]else Text(result.pathDenied?'Path details not permitted.':'Path information unavailable.'),
      ])),
      const Text('Path can change. Response time is not a bandwidth measurement.'),
    ]));
  }
}
