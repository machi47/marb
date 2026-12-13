import 'dart:async';
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';
import 'drive_transfer.dart';
import 'native_documents.dart';

enum DrivePhase { idle,picking,uploadReady,uploading,downloading,exportReady,choosingDestination,destinationReady,exporting }
/// One foreground transfer at a time. The platform picker may background the
/// Flutter activity: the shell closes the old gateway session as usual.
/// A subsequent explicit button press under the same verified account is
/// required before staged bytes can be uploaded or exported.
class NativeDriveCoordinator extends ChangeNotifier {
  NativeDriveCoordinator(this.documents);
  final NativeDocuments documents;
  DrivePhase phase=DrivePhase.idle;
  String? _server,_user,_folder,_key;
  DriveStage? _stage;
  DriveEntry? _entry;
  int completed=0,total=0,_generation=0;
  String? message;
  bool _disposed=false;
  bool get externalPickerActive=>phase==DrivePhase.picking||phase==DrivePhase.choosingDestination;
  bool get hasTransfer=>phase!=DrivePhase.idle;
  bool get supported=>documents.supported;
  bool matches(String? server,String? user)=>_server==server&&_user==user&&_server!=null;
  bool visible(MarbFeatureContext? c)=>c!=null&&matches(c.serverId,c.userId)&&c.api.supportsTransfers;
  String? filename(MarbFeatureContext? c)=>visible(c)?_stage?.name:null;
  void _notify(){if(!_disposed)notifyListeners();}
  bool _current(int g)=>!_disposed&&g==_generation;
  void _check(int g){if(!_current(g))throw const MarbApiException(0,'Transfer cancelled.');}
  void _begin(MarbFeatureContext c,DrivePhase next){
    if(_disposed||!documents.supported||!c.api.supportsTransfers||hasTransfer)throw const MarbApiException(409,'Finish or discard the current transfer first.');
    _generation++;_server=c.serverId;_user=c.userId;phase=next;completed=0;total=0;message=null;_notify();
  }
  void _progress(int g,int bytes,int size){
    _check(g);completed=bytes;total=size;_notify();
  }
  Future<void> _discard(DriveStage? stage)async{
    if(stage==null)return;
    try{await documents.discard(stage);}catch(_){/* startup cleans only app-owned stage files */}
  }
  void clear({String? notice}){
    _generation++;
    final stage=_stage;_stage=null;_entry=null;_folder=null;_key=null;_server=null;_user=null;
    phase=DrivePhase.idle;completed=0;total=0;message=notice;
    if(documents.supported){
      unawaited(documents.cancelPending().catchError((Object _){}));
      unawaited(_discard(stage));
    }
    _notify();
  }
  void onBackground(){
    // Never keep an active gateway request alive just because a picker is open.
    // The shell independently locks the API. Ordinary backgrounding clears
    // transient plaintext staging and requires re-selection.
    if(hasTransfer&&!externalPickerActive)clear(notice:'Transfer stopped in the background. Reselect the file to continue.');
  }
  Future<void> pick(MarbFeatureContext c,String? folder,VoidCallback showTransfers)async{
    final validFolder=driveLocator(folder),key=driveKey();
    _begin(c,DrivePhase.picking);final g=_generation;_folder=validFolder;_key=key;
    showTransfers();
    try{
      final stage=await documents.pickUpload();
      if(!_current(g)){await _discard(stage);return;}
      if(stage==null){clear(notice:'No file selected.');return;}
      _stage=stage;total=stage.size;phase=DrivePhase.uploadReady;
      message='File selected. Resume upload from your verified account.';_notify();
    }catch(_){if(_current(g))clear(notice:'File selection or private staging failed. No upload started.');}
  }
  Future<void> resumeUpload(MarbFeatureContext c)async{
    final stage=_stage,key=_key;
    if(!visible(c)||phase!=DrivePhase.uploadReady||stage==null||key==null)return;
    final g=_generation;phase=DrivePhase.uploading;message='Uploading and verifying…';_notify();
    try{
      await NativeDriveTransfer(c.api).upload(stage,_folder,key,check:()=>_check(g),progress:(n,t)=>_progress(g,n,t));
      if(!_current(g))return;
      clear(notice:'Upload verified by the gateway.');
    }catch(_){
      if(_current(g)){phase=DrivePhase.uploadReady;message='Upload not confirmed. Resume to reconcile the server offset, or discard locally.';_notify();}
    }
  }
  Future<void> download(MarbFeatureContext c,DriveEntry entry,VoidCallback showTransfers)async{
    final size=entry.size;
    if(size==null||size<0||size>nativeDriveLimit||entry.directory)throw const MarbApiException(413,'Native foreground download limit is 2 GiB.');
    driveTag(entry.etag);_begin(c,DrivePhase.downloading);final g=_generation;_entry=entry;total=size;showTransfers();
    try{
      final stage=await documents.allocateDownload(entry.name,size);
      if(!_current(g)){await _discard(stage);return;}
      _stage=stage;
      await NativeDriveTransfer(c.api).download(entry,stage,check:()=>_check(g),progress:(n,t)=>_progress(g,n,t));
      _check(g);phase=DrivePhase.exportReady;message='Version and length verified. Choose a destination.';_notify();
    }catch(_){if(_current(g))clear(notice:'Download failed or was interrupted. No document was exported.');}
  }
  Future<void> chooseDestination(MarbFeatureContext c)async{
    final stage=_stage;
    if(!visible(c)||phase!=DrivePhase.exportReady||stage==null)return;
    final g=_generation;phase=DrivePhase.choosingDestination;message=null;_notify();
    try{
      final chosen=await documents.chooseDestination(stage);
      if(!_current(g))return;
      phase=chosen?DrivePhase.destinationReady:DrivePhase.exportReady;
      message=chosen?'Destination selected. Confirm export after reconnecting.':'No destination selected.';_notify();
    }catch(_){if(_current(g)){phase=DrivePhase.exportReady;message='Cannot choose a destination.';_notify();}}
  }
  Future<void> export(MarbFeatureContext c)async{
    final stage=_stage,entry=_entry;
    if(!visible(c)||phase!=DrivePhase.destinationReady||stage==null||entry==null)return;
    final g=_generation;phase=DrivePhase.exporting;message='Checking current authorization and file version…';_notify();
    try{
      await NativeDriveTransfer(c.api).revalidate(entry);
      _check(g);if(!c.api.supportsTransfers)throw const MarbApiException(401,'Session closed.');
      await documents.finishExport(stage);
      _check(g);
      clear(notice:'File exported to the chosen document.');
    }catch(_){if(_current(g))clear(notice:'Export not confirmed. A selected destination may contain partial or no data.');}
  }
  @override void dispose(){_disposed=true;clear();super.dispose();}
}
class NativeDrivePanel extends StatelessWidget {
  const NativeDrivePanel({super.key,required this.drive,required this.session});
  final NativeDriveCoordinator drive;
  final MarbFeatureContext? session;
  @override Widget build(BuildContext context)=>ListenableBuilder(listenable:drive,builder:(context,_){
    final live=drive.visible(session),c=session;
    return MarbPanel(title:'Device transfers',child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      if(!drive.supported)const Text('Local document selection is not available on this platform.')
      else if(!drive.hasTransfer)const Text('Choose Upload or Download in Drive. Foreground limit: 2 GiB per file.')
      else if(!live)const Text('Reconnect the same account to view or resume this private transfer.')
      else ...[
        if(drive.filename(c)!=null)Text(drive.filename(c)!),
        Text('${drive.completed} / ${drive.total} bytes'),
        if(drive.phase==DrivePhase.uploading||drive.phase==DrivePhase.downloading)
          LinearProgressIndicator(value:drive.total>0?(drive.completed/drive.total).clamp(0.0,1.0).toDouble():null,semanticsLabel:'Transfer progress'),
        if(drive.phase==DrivePhase.uploadReady)FilledButton(onPressed:()=>drive.resumeUpload(c!),child:const Text('Resume upload')),
        if(drive.phase==DrivePhase.exportReady)FilledButton(onPressed:()=>drive.chooseDestination(c!),child:const Text('Choose save location')),
        if(drive.phase==DrivePhase.destinationReady)FilledButton(onPressed:()=>drive.export(c!),child:const Text('Confirm export')),
        if(drive.phase==DrivePhase.exporting)const LinearProgressIndicator(semanticsLabel:'Exporting'),
      ],
      if(drive.message!=null&&(!drive.hasTransfer||live))MarbNotice(drive.message!),
      if(drive.hasTransfer)OutlinedButton(onPressed:()=>drive.clear(notice:'Local staging discarded. Server-side upload state may remain.'),child:const Text('Discard local transfer')),
    ]));
  });
}
