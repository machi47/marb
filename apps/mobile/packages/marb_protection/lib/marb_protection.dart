library;
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';

enum ProtectionState { unavailable, running, failed, verifiedExport, stale }
class ProtectionReport {
  const ProtectionReport(this.state,this.updatedAt,this.lastVerifiedAt,this.capturedAt,this.isStale,this.reason);
  final ProtectionState state;
  final DateTime? updatedAt,lastVerifiedAt,capturedAt;
  final bool isStale;
  final String? reason;
  factory ProtectionReport.fromJson(Object? raw) {
    final json = jsonObject(raw);
    final state = switch(json['state']) {
      'unavailable' => ProtectionState.unavailable, 'running' => ProtectionState.running,
      'failed' => ProtectionState.failed, 'verified-export' => ProtectionState.verifiedExport,
      'stale' => ProtectionState.stale, _ => throw const FormatException('Invalid protection state'),
    };
    DateTime? time(Object? value) {
      if(value==null) return null;
      if(value is! String || !RegExp(r'^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|\+00:00)$').hasMatch(value)) throw const FormatException('Invalid protection timestamp');
      return DateTime.tryParse(value)?.toUtc() ?? (throw const FormatException('Invalid protection timestamp'));
    }
    final updated=time(json['updatedAt']), verified=time(json['lastVerifiedAt']), captured=time(json['capturedAt']);
    final stale=json['isStale'], reason=json['reason'];
    if(stale is! bool || (reason!=null && (reason is! String || !RegExp(r'^[a-z][a-z0-9_]{0,95}$').hasMatch(reason))) ||
      ((verified==null)!=(captured==null)) || (state!=ProtectionState.unavailable && updated==null) ||
      (state==ProtectionState.verifiedExport && (verified==null || captured==null || stale || reason!=null)) ||
      (verified!=null && updated!=null && verified.isAfter(updated)) ||
      (verified!=null && captured!=null && captured.isAfter(verified.add(const Duration(minutes:5))))) {
      throw const FormatException('Inconsistent protection report');
    }
    return ProtectionReport(state,updated,verified,captured,stale,reason as String?);
  }
}
String protectionLabel(ProtectionState s) => switch(s) {
  ProtectionState.unavailable => 'Protection status unavailable', ProtectionState.running => 'Operation in progress',
  ProtectionState.failed => 'Latest operation failed', ProtectionState.verifiedExport => 'Export verified by restoration',
  ProtectionState.stale => 'Protection information is stale',
};
String? protectionReason(String? code) => switch(code) {
  null => null, 'same_physical_disk' => 'Backup storage must be on a different physical disk.',
  'repository_disk_unproven' || 'source_disk_unproven' => 'Physical disk independence could not be verified.',
  'insufficient_capacity' => 'Not enough space for backup and full verification.',
  'fresh_capture_required' => 'A new consistent provider export is required.',
  'capture_stale' => 'The last verified capture is older than the configured interval.',
  'operation_status_stale' => 'The operation stopped reporting within its expected duration.',
  'host_status_not_configured' => 'Host protection has not been configured.',
  'host_status_not_reported' => 'No host protection operation has reported status.',
  'repository_identity_mismatch' => 'Repository identity does not match.',
  'manifest_mismatch' || 'restored_manifest_mismatch' => 'Export integrity verification failed.',
  _ => 'The host reported a protection error. Ask a server administrator to inspect it.',
};
class MarbProtectionPage extends StatefulWidget {
  const MarbProtectionPage({super.key,required this.context});
  final MarbFeatureContext context;
  @override State<MarbProtectionPage> createState()=>_MarbProtectionPageState();
}
class _MarbProtectionPageState extends State<MarbProtectionPage> {
  final _paths=const ['/api/v1/backups/status','/api/v1/replication/status'];
  final _reports=<ProtectionReport?>[null,null];
  final _loading=<bool>[true,true], _failed=<bool>[false,false];
  int _generation=0;
  @override void initState(){super.initState();_refresh();}
  @override void didUpdateWidget(covariant MarbProtectionPage oldWidget){
    super.didUpdateWidget(oldWidget);
    if(!identical(oldWidget.context.api,widget.context.api)||oldWidget.context.serverId!=widget.context.serverId||oldWidget.context.userId!=widget.context.userId){_refresh();}
  }
  @override void dispose(){_generation++;super.dispose();}
  Future<void> _refresh() async {
    final generation=++_generation, api=widget.context.api;
    setState((){for(var i=0;i<2;i++){_reports[i]=null;_loading[i]=true;_failed[i]=false;}});
    await Future.wait(List.generate(2,(i) async {
      ProtectionReport? report; var failed=false;
      try{report=ProtectionReport.fromJson(await api.get(_paths[i]));}catch(_){failed=true;}
      if(!mounted||generation!=_generation) return;
      setState((){_reports[i]=report;_failed[i]=failed;_loading[i]=false;});
    }));
  }
  String _date(DateTime? v)=>v==null?'Not verified':v.toLocal().toString();
  Widget _panel(int i,String title){
    final report=_reports[i];
    return Card(child:Padding(padding:const EdgeInsets.all(16),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
      Text(title,style:Theme.of(context).textTheme.titleMedium),const SizedBox(height:8),
      if(_loading[i]) const LinearProgressIndicator(semanticsLabel:'Loading protection status')
      else if(_failed[i]||report==null) const Text('Cannot read status. Check your connection, administrator permission and server setup.')
      else ...[
        Text(protectionLabel(report.state),style:Theme.of(context).textTheme.titleSmall),
        if(report.isStale) const Text('Fresh protection is not established.'),
        if(protectionReason(report.reason)!=null) Text(protectionReason(report.reason)!),
        Text('Last verified restoration: ${_date(report.lastVerifiedAt)}'),
        Text('Data captured: ${_date(report.capturedAt)}'),
        Text('Last report: ${_date(report.updatedAt)}'),
      ],
      if(i==1) const Text('Receiver immutability, capacity and revocation are not qualified.'),
    ])));
  }
  @override Widget build(BuildContext context)=>RefreshIndicator(onRefresh:_refresh,child:ListView(padding:const EdgeInsets.all(16),physics:const AlwaysScrollableScrollPhysics(),children:[
    Row(children:[Expanded(child:Text('Protection',style:Theme.of(context).textTheme.headlineSmall)),IconButton(tooltip:'Refresh protection status',onPressed:_loading.every((v)=>v)?null:_refresh,icon:const Icon(Icons.refresh))]),
    const Text('Protection reports are read-only. A verified export is not proof that the complete server can be recovered.'),
    _panel(0,'Local backup'),_panel(1,'Household replication'),
  ]));
}
