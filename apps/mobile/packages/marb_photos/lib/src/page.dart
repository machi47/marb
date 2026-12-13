import 'dart:async';
import 'dart:collection';
import 'package:crypto/crypto.dart';
import 'dart:io';
import 'dart:typed_data';
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';
import 'package:photo_manager/photo_manager.dart';
import 'package:uuid/uuid.dart';
import 'backup.dart';
import 'gateway.dart';
import 'restore.dart';

class MarbPhotosPage extends StatefulWidget {
  const MarbPhotosPage({super.key,required this.context,this.backup,this.mutations,this.thumbnail,this.onOpenAsset,this.protectedQueueDirectory,this.backgroundReady=false});
  final MarbFeatureContext context;
  final PhotoBackup? backup;
  final Directory? protectedQueueDirectory;
  /// True only if the shell registered its authenticated headless worker.
  final bool backgroundReady;
  final PhotoTransferApi? mutations;
  final AuthenticatedThumbnail? thumbnail;
  /// Shell supplies authorized playback/download implementation; never a provider URL.
  final Future<void> Function(PhotoAsset asset)? onOpenAsset;
  @override State<MarbPhotosPage> createState()=>_MarbPhotosPageState();
}
class _MarbPhotosPageState extends State<MarbPhotosPage>{
  late PhotoReadApi api;
  final search=TextEditingController();
  final List<PhotoAsset> items=[];
  List<PhotoAlbum> albums=[];
  String? cursor,album,error,backupState;
  bool loading=false,backupRunning=false,favorites=false;
  int epoch=0,sessionEpoch=0,albumEpoch=0;
  PhotoBackup? _owned;
  PhotoRestore? _restoring;
  String? restoreState;
  bool canRestore=false;
  PhotoAsset? _viewing;
  bool _originalView=false;
  _PhotoRequests _requests=_PhotoRequests();
  final _selection=MarbRangeSelection();
  final _scroll=ScrollController();
  bool _pageQueued=false,_bulkBusy=false;
  String? _bulkMessage;
  PhotoBackup? get effectiveBackup=>widget.backup??_owned;
  @override void initState(){super.initState();_scroll.addListener(_nearEnd);api=PhotoReadApi(widget.context);_load(reset:true);_albums();_connectBackup();_checkRestore();}
  Future<void> _checkRestore()async{
    final n=sessionEpoch;
    try{
      final supported=widget.context.api.supportsTransfers&&await PhotoRestore.supported();
      if(mounted&&n==sessionEpoch)setState(()=>canRestore=supported);
    }catch(_){if(mounted&&n==sessionEpoch)setState(()=>canRestore=false);}
  }
  Future<void> _closeOwned(PhotoBackup? value)async{
    if(value!=null){try{await value.close();}catch(_){}}
  }
  Future<void> _connectBackup()async{
    if(widget.backup!=null||widget.mutations==null||!widget.context.api.supportsTransfers||
        (!Platform.isAndroid&&widget.protectedQueueDirectory==null))return;
    final n=sessionEpoch;
    PhotoBackup? opened;
    try{
      opened=await PhotoBackup.open(widget.context,widget.mutations!,protectedDirectory:widget.protectedQueueDirectory);
      if(!mounted||n!=sessionEpoch){await _closeOwned(opened);return;}
      final counts=await opened.queue.counts();
      if(!mounted||n!=sessionEpoch){await _closeOwned(opened);return;}
      setState((){_owned=opened;backupState=_countsText(counts);});
    }catch(_){
      await _closeOwned(opened);
      if(mounted&&n==sessionEpoch)setState(()=>backupState='Cannot open the private backup queue.');
    }
  }
  String _countsText(Map<String,int> c)=>'Verified revisions: ${c['verified']??0}; pending/retry: ${(c['pending']??0)+(c['retry']??0)}; blocked: ${c['blocked']??0}.';
  @override void didUpdateWidget(covariant MarbPhotosPage old){
    super.didUpdateWidget(old);
    if(old.context!=widget.context||old.backup!=widget.backup||
        (old.mutations==null)!=(widget.mutations==null)||old.protectedQueueDirectory?.path!=widget.protectedQueueDirectory?.path){
      old.backup?.stop();final previous=_owned;_owned=null;previous?.stop();unawaited(_closeOwned(previous));
      final restoring=_restoring;_restoring=null;if(restoring!=null)unawaited(restoring.cancel());
      _requests.close();_requests=_PhotoRequests();_viewing=null;_originalView=false;
      _selection.clear();_selection.replaceItems(const []);_bulkBusy=false;_bulkMessage=null;
      canRestore=false;restoreState=null;
      epoch++;sessionEpoch++;albumEpoch++;api=PhotoReadApi(widget.context);items.clear();albums=[];album=null;cursor=null;
      search.clear();favorites=false;loading=false;backupRunning=false;error=null;backupState=null;
      _load(reset:true);_albums();_connectBackup();_checkRestore();
    }
  }
  @override void dispose(){
    _requests.close();_scroll.removeListener(_nearEnd);_scroll.dispose();_selection.dispose();
    final restoring=_restoring;if(restoring!=null)unawaited(restoring.cancel());
    epoch++;sessionEpoch++;albumEpoch++;widget.backup?.stop();_owned?.stop();unawaited(_closeOwned(_owned));
    search.dispose();super.dispose();
  }
  Future<void> _albums()async{
    final n=++albumEpoch,s=sessionEpoch;
    try{final result=await api.albums();if(mounted&&n==albumEpoch&&s==sessionEpoch)setState(()=>albums=result);}
    catch(_){if(mounted&&n==albumEpoch&&s==sessionEpoch)setState(()=>error='Albums are unavailable.');}
  }
  Map<DateTime,List<PhotoAsset>> _groups(){
    final groups=<DateTime,List<PhotoAsset>>{};
    for(final a in items){(groups[DateUtils.dateOnly(a.capturedAt.toLocal())]??=[]).add(a);}
    return groups;
  }
  void _syncSelection()=>_selection.replaceItems(_groups().values.expand((group)=>group.map((a)=>a.id)));
  void _nearEnd(){
    if(_pageQueued||loading||_bulkBusy||_selection.dragging||cursor==null||!_scroll.hasClients||
      _scroll.position.extentAfter>450)return;
    _pageQueued=true;
    scheduleMicrotask((){
      _pageQueued=false;
      if(mounted&&!loading&&!_bulkBusy&&!_selection.dragging&&cursor!=null)unawaited(_load());
    });
  }
  Future<void> _load({bool reset=false,bool retain=false})async{
    if(!reset&&(loading||cursor==null||_selection.dragging))return;
    final n=++epoch,next=reset?null:cursor;
    if(reset){_selection.clear();if(!retain){items.clear();_syncSelection();}}
    setState((){loading=true;error=null;if(reset)cursor=null;});
    try{
      final page=await api.list(cursor:next,query:search.text,albumId:album,favorites:favorites);
      if(!mounted||n!=epoch)return;
      if(next!=null&&page.cursor==next)throw const FormatException('Repeated photo cursor');
      setState((){
        if(reset)items.clear();
        final seen=items.map((a)=>a.id).toSet();items.addAll(page.items.where((a)=>seen.add(a.id)));
        cursor=page.cursor;_syncSelection();
      });
    }catch(_){
      if(mounted&&n==epoch)setState((){
        if(reset){items.clear();_syncSelection();}
        cursor=null;error='Cannot load photos. Check connection or permission.';
      });
    }finally{if(mounted&&n==epoch)setState(()=>loading=false);}
  }
  Future<void> _bulkFavorite(bool favorite)async{
    final mutations=widget.mutations,n=sessionEpoch;
    final ids=_selection.selected;
    if(mutations==null||ids.isEmpty||_bulkBusy)return;
    _selection.end();setState((){_bulkBusy=true;_bulkMessage='Updating favorites…';});
    var done=0;
    try{
      for(final id in ids){
        if(!mounted||n!=sessionEpoch||!identical(mutations,widget.mutations))return;
        final result=await mutations.favorite(id,favorite);
        if(result.id!=id||result.favorite!=favorite)throw const FormatException('Favorite not confirmed');
        done++;
        if(mounted&&n==sessionEpoch)setState(()=>_bulkMessage='Updated $done of ${ids.length}');
      }
      if(mounted&&n==sessionEpoch){_selection.clear();await _load(reset:true,retain:true);}
    }catch(_){
      if(mounted&&n==sessionEpoch){
        await _load(reset:true,retain:true);
        if(mounted&&n==sessionEpoch)setState(()=>_bulkMessage='Confirmed $done of ${ids.length}. Check the library before retrying.');
      }
    }finally{if(mounted&&n==sessionEpoch)setState(()=>_bulkBusy=false);}
  }
  Future<void> _chooseFolders()async{
    final backup=effectiveBackup;if(backup==null)return;
    try{
      final p=await backup.requestAccess();
      if(!p.hasAccess){if(mounted&&identical(backup,effectiveBackup))setState(()=>backupState='Photo access is required.');return;}
      final folders=await backup.folders(),selected=await backup.queue.selected();
      if(!mounted||!identical(backup,effectiveBackup))return;
      final chosen=await showDialog<Set<String>>(context:context,builder:(context)=>StatefulBuilder(
        builder:(context,update)=>AlertDialog(title:Text(p.isAuth?'Choose backup folders':'Choose accessible folders (limited access)'),
          content:SizedBox(width:400,height:350,child:ListView(children:[
            for(final f in folders)CheckboxListTile(title:Text(f.name),value:selected.contains(f.id),
              onChanged:(value)=>update((){if(value==true){selected.add(f.id);}else{selected.remove(f.id);}}))])),
          actions:[TextButton(onPressed:()=>Navigator.pop(context),child:const Text('Cancel')),
            FilledButton(onPressed:()=>Navigator.pop(context,selected),child:const Text('Save'))])));
      if(chosen!=null&&mounted&&identical(backup,effectiveBackup)){
        await backup.queue.select(chosen);
        if(mounted&&identical(backup,effectiveBackup))setState(()=>backupState='Selected ${chosen.length} folders. Originals will be preserved.');
      }
    }catch(_){if(mounted&&identical(backup,effectiveBackup))setState(()=>backupState='Cannot access selected folders. Grant original media and location access.');}
  }
  Future<void> _backup()async{
    final backup=effectiveBackup;if(backup==null||backupRunning)return;
    setState((){backupRunning=true;backupState='Scanning selected folders…';});
    try{
      await backup.queue.retryBlocked();
      final counts=await backup.run(onProgress:(p){
        if(mounted&&identical(backup,effectiveBackup))setState(()=>backupState='Uploading ${p.offset} / ${p.size} bytes');
      });
      if(mounted&&identical(backup,effectiveBackup)){
        setState(()=>backupState='Verified revisions: ${counts['verified']??0}; pending/retry: ${(counts['pending']??0)+(counts['retry']??0)}; blocked: ${counts['blocked']??0}.');
        await _load(reset:true);
      }
    }catch(_){if(mounted&&identical(backup,effectiveBackup))setState(()=>backupState='Backup unavailable. Originals have not been removed.');}
    finally{if(mounted&&identical(backup,effectiveBackup))setState(()=>backupRunning=false);}
  }
  Future<void> _saveOriginal(PhotoAsset asset)async{
    if(!canRestore||_restoring!=null||backupRunning)return;
    final n=sessionEpoch,session=widget.context;
    final confirmed=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(
      title:const Text('Save verified original?'),
      content:Text('Save a new copy of ${asset.name} (${asset.size} bytes) to the Marb folder in your gallery. Temporary staging needs additional device space. Existing media will not be replaced.${asset.motionVideoAssetId!=null?' The paired motion component remains a separate original.':''}'),
      actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('Cancel')),
        FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('Save copy'))]));
    if(confirmed!=true||!mounted||n!=sessionEpoch||_restoring!=null)return;
    final restore=PhotoRestore(session,isCurrent:()=>mounted&&n==sessionEpoch&&identical(session,widget.context));
    setState((){_restoring=restore;restoreState='Downloading original…';});
    try{
      final result=await restore.save(asset,progress:(bytes,total){
        if(mounted&&n==sessionEpoch)setState(()=>restoreState='Restoring $bytes / $total bytes');
      });
      if(mounted&&n==sessionEpoch)setState(()=>restoreState='Verified copy saved to Marb: ${result.name}');
    }catch(_){
      if(mounted&&n==sessionEpoch)setState(()=>restoreState='Restore was not confirmed. Check the gallery before retrying.');
    }finally{
      if(mounted&&n==sessionEpoch&&identical(_restoring,restore))setState(()=>_restoring=null);
    }
  }
  Future<void> _favorite(PhotoAsset asset)async{
    final mutations=widget.mutations,n=sessionEpoch;if(mutations==null)return;
    try{
      final updated=await mutations.favorite(asset.id,!asset.favorite);
      if(updated.id!=asset.id)throw const FormatException('Favorite identity mismatch');
      if(mounted&&n==sessionEpoch){if(_viewing?.id==asset.id)setState(()=>_viewing=updated);await _load(reset:true);}
    }
    catch(_){if(mounted&&n==sessionEpoch)setState(()=>error='Favorite could not be saved.');}
  }
  Future<void> _newAlbum()async{
    final mutations=widget.mutations,n=sessionEpoch,chosen=_selection.selected;
    if(mutations==null||_bulkBusy)return;
    final name=TextEditingController();
    try{
      final ok=await showDialog<bool>(context:context,builder:(dialog)=>AlertDialog(
        title:const Text('New private album'),
        content:Column(mainAxisSize:MainAxisSize.min,crossAxisAlignment:CrossAxisAlignment.start,children:[
          Text(chosen.isEmpty?'Create an empty album. Select photos first to include them.':'Include ${chosen.length} selected photos.'),
          const SizedBox(height:12),TextField(controller:name,maxLength:120,autofocus:true,
            decoration:const InputDecoration(labelText:'Album name')),
        ]),actions:[TextButton(onPressed:()=>Navigator.pop(dialog,false),child:const Text('Cancel')),
          FilledButton(onPressed:()=>Navigator.pop(dialog,true),child:const Text('Create'))]));
      if(ok==true&&name.text.trim().isNotEmpty&&mounted&&n==sessionEpoch&&identical(mutations,widget.mutations)){
        final id=const Uuid().v4(),result=await mutations.createAlbum(id,name.text.trim(),chosen.toList());
        if(result.id!=id||!result.assetIds.toSet().containsAll(chosen))throw const FormatException('Album not confirmed');
        if(mounted&&n==sessionEpoch){_selection.clear();await _albums();}
      }
    }catch(_){if(mounted&&n==sessionEpoch)setState(()=>error='Album could not be confirmed.');}
    finally{name.dispose();}
  }
  Future<void> _background(bool enabled)async{
    final n=sessionEpoch,c=widget.context;
    try{
      if(enabled)await PhotoBackgroundSchedule.enableAndroid(c);else await PhotoBackgroundSchedule.disable(c);
      if(mounted&&n==sessionEpoch)setState(()=>backupState=enabled?'Wi-Fi periodic backup requested; Android controls execution.':'Periodic backup disabled.');
    }catch(_){if(mounted&&n==sessionEpoch)setState(()=>backupState='Could not change background scheduling.');}
  }
  // The gallery and inline viewer share the verified session. No modal route
  // retains an image or bearer after the shell unmounts this account.
  void _open(PhotoAsset asset){
    setState((){_viewing=asset;_originalView=false;});
  }
  bool _canViewOriginal(PhotoAsset asset)=>widget.context.api.supportsTransfers&&
    asset.mimeType.startsWith('image/')&&asset.size<=12*1024*1024;
  Future<Uint8List> _original(PhotoAsset asset)async{
    final session=widget.context,version=sessionEpoch;
    bool live()=>mounted&&version==sessionEpoch&&identical(session,widget.context)&&
      _viewing?.id==asset.id&&_originalView;
    if(!live()||!_canViewOriginal(asset))throw StateError('Original preview unavailable');
    final tag='"sha256-${photoHash(asset.hash)}"',bytes=BytesBuilder(copy:false);
    var headers=false,received=0;
    final receipt=await session.api.download('/api/v1/photos/assets/${photoId(asset.id)}/original',
      maxBytes:asset.size,ifMatch:tag,deadline:const Duration(seconds:45),
      onHeaders:(meta){
        final mime=meta.contentType.split(';').first.trim().toLowerCase();
        if(!live()||headers||meta.status!=200||meta.length!=asset.size||meta.etag!=tag||
          meta.contentRange!=null||(mime!=asset.mimeType.toLowerCase()&&mime!='application/octet-stream'))
          throw const FormatException('Original does not match the photo record');
        headers=true;
      },onChunk:(chunk){
        if(!live()||!headers||chunk.length>asset.size-received)
          throw const FormatException('Original preview interrupted');
        bytes.add(chunk);received+=chunk.length;
      });
    if(!live()||!headers||receipt.bytes!=asset.size||received!=asset.size)
      throw const FormatException('Incomplete photo preview');
    final result=bytes.takeBytes();
    if(sha256.convert(result).toString()!=asset.hash)
      throw const FormatException('Photo preview checksum mismatch');
    return result;
  }
  Future<Uint8List> _thumb(PhotoAsset asset,bool Function() live){
    final loader=widget.thumbnail;
    if(loader==null)return Future.value(Uint8List(0));
    return _requests.load('/api/v1/photos/assets/${photoId(asset.id)}/thumbnail','${asset.id}:${asset.hash}',loader,live);
  }
  Widget _backupControls(BuildContext context){
    final theme=Theme.of(context);
    final backup=effectiveBackup;
    return Container(
      margin:const EdgeInsets.fromLTRB(16,6,16,12),
      decoration:BoxDecoration(borderRadius:BorderRadius.circular(16),
        border:Border.all(color:theme.colorScheme.outlineVariant)),
      child:ExpansionTile(
        key:const PageStorageKey('photo-backup-controls'),
        leading:Icon(backupRunning?Icons.cloud_upload_outlined:Icons.cloud_outlined),
        title:const Text('Camera backup'),
        subtitle:Text(backupRunning?'Backing up…':backup==null?'Not ready':widget.backgroundReady?'Manage backup':'Back up from this phone'),
        childrenPadding:const EdgeInsets.fromLTRB(16,0,16,16),
        expandedCrossAxisAlignment:CrossAxisAlignment.stretch,
        children:[
          if(backup==null)const Text('Camera backup needs an active upload connection. Your phone’s originals are unchanged.')
          else ...[
            const Text('Choose which folders to include. Marb keeps your original files.'),
            const SizedBox(height:12),
            Wrap(spacing:8,runSpacing:8,children:[
              OutlinedButton.icon(onPressed:backupRunning?null:_chooseFolders,icon:const Icon(Icons.folder_outlined),label:const Text('Choose folders')),
              FilledButton.icon(onPressed:backupRunning||_restoring!=null?null:_backup,icon:const Icon(Icons.cloud_upload_outlined),label:const Text('Back up now')),
              if(backupRunning)TextButton(onPressed:backup.stop,child:const Text('Pause')),
            ]),
            if(widget.backgroundReady&&Platform.isAndroid)Wrap(spacing:8,children:[
              TextButton(onPressed:()=>_background(true),child:const Text('Enable Wi-Fi backup')),
              TextButton(onPressed:()=>_background(false),child:const Text('Disable automatic backup')),
            ])else const Padding(padding:EdgeInsets.only(top:8),child:Text('Keep Marb open while this build backs up. Automatic background backup is not active.')),
          ],
          if(backupState!=null)Padding(padding:const EdgeInsets.only(top:10),child:Text(backupState!)),
        ],
      ),
    );
  }
  Widget _filters()=>SingleChildScrollView(scrollDirection:Axis.horizontal,padding:const EdgeInsets.symmetric(horizontal:16),
    child:Row(children:[
      ChoiceChip(label:const Text('All photos'),selected:album==null&&!favorites,
        onSelected:(_){setState((){album=null;favorites=false;});_load(reset:true);}),
      const SizedBox(width:8),
      FilterChip(label:const Text('Favorites'),selected:favorites,
        onSelected:(v){setState((){favorites=v;album=null;});_load(reset:true);}),
      for(final a in albums)...[
        const SizedBox(width:8),
        ChoiceChip(label:Text(a.name),selected:album==a.id,
          onSelected:(_){setState((){album=a.id;favorites=false;});_load(reset:true);}),
      ],
      if(widget.mutations!=null)...[const SizedBox(width:8),
        ActionChip(avatar:const Icon(Icons.add,size:18),label:const Text('New album'),onPressed:_newAlbum)],
    ]));
  Widget _status()=>Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
    if(_bulkBusy||backupRunning)const LinearProgressIndicator(),
    if(_bulkMessage!=null)Padding(padding:const EdgeInsets.all(12),child:Text(_bulkMessage!)),
    if(backupRunning&&backupState!=null)Padding(padding:const EdgeInsets.all(12),child:Text(backupState!)),
    if(restoreState!=null)Padding(padding:const EdgeInsets.all(12),child:Wrap(children:[Text(restoreState!),
      if(_restoring!=null)TextButton(onPressed:()=>_restoring?.cancel(),child:const Text('Cancel restore'))])),
    if(error!=null)Padding(padding:const EdgeInsets.all(16),child:Text(error!,
      style:TextStyle(color:Theme.of(context).colorScheme.error))),
  ]);
  Widget _viewer(PhotoAsset a){
    final theme=Theme.of(context),video=a.mimeType.startsWith('video/');
    return Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      Padding(padding:const EdgeInsets.fromLTRB(8,4,16,8),child:Row(children:[
        IconButton(tooltip:'Back to photos',onPressed:()=>setState((){_viewing=null;_originalView=false;}),
          icon:const Icon(Icons.arrow_back)),
        Expanded(child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          Text(a.name,overflow:TextOverflow.ellipsis,style:theme.textTheme.titleMedium),
          Text(MaterialLocalizations.of(context).formatFullDate(a.capturedAt.toLocal()),style:theme.textTheme.bodySmall),
        ])),
        IconButton(tooltip:a.favorite?'Remove favorite':'Add favorite',
          onPressed:widget.mutations==null?null:()=>_favorite(a),
          icon:Icon(a.favorite?Icons.favorite:Icons.favorite_border)),
      ])),
      Expanded(child:ColoredBox(color:Colors.black,
        child:InteractiveViewer(minScale:1,maxScale:4,
          child:Center(child:_PrivatePhotoImage(
            key:ValueKey('view:${a.id}:${a.hash}:${_originalView}'),
            load:(live)=>_originalView?_original(a):_thumb(a,live),
            decodeWidth:_originalView?2048:1024,maxBytes:_originalView?12*1024*1024:2*1024*1024,
            fit:BoxFit.contain,placeholderColor:Colors.white70,
          ))))),
      SingleChildScrollView(padding:const EdgeInsets.fromLTRB(16,12,16,12),child:Column(
        crossAxisAlignment:CrossAxisAlignment.stretch,children:[
          Text(video?'Video preview':_originalView?'Verified original preview':'Photo preview',
            style:theme.textTheme.bodySmall),
          Wrap(spacing:8,runSpacing:6,children:[
            if(_canViewOriginal(a))OutlinedButton(onPressed:()=>setState(()=>_originalView=!_originalView),
              child:Text(_originalView?'Use thumbnail':'View original')),
            if(widget.onOpenAsset!=null)OutlinedButton.icon(onPressed:()=>widget.onOpenAsset!(a),
              icon:Icon(video?Icons.play_arrow:Icons.open_in_full),label:Text(video?'Play video':'Open')),
            if(canRestore)FilledButton.icon(onPressed:_restoring!=null||backupRunning?null:()=>_saveOriginal(a),
              icon:const Icon(Icons.download_outlined),label:const Text('Save to phone')),
          ]),_status(),
        ])),
    ]);
  }
  @override Widget build(BuildContext context){
    final selected=_viewing;
    if(selected!=null)return _viewer(selected);
    final theme=Theme.of(context),groups=_groups();
    return MarbSelectionViewport(selection:_selection,scroll:_scroll,enabled:!_bulkBusy,
      toolbar:MarbSelectionToolbar(selection:_selection,actions:[
        if(widget.mutations!=null)...[
          IconButton(tooltip:'Add selected to favorites',onPressed:_bulkBusy?null:()=>_bulkFavorite(true),icon:const Icon(Icons.favorite_outline)),
          IconButton(tooltip:'Remove selected from favorites',onPressed:_bulkBusy?null:()=>_bulkFavorite(false),icon:const Icon(Icons.heart_broken_outlined)),
          TextButton(onPressed:_bulkBusy?null:_newAlbum,child:const Text('New album')),
        ],
      ]),
      child:RefreshIndicator(onRefresh:()=>_load(reset:true,retain:true),
      child:CustomScrollView(controller:_scroll,cacheExtent:480,physics:const AlwaysScrollableScrollPhysics(),slivers:[
        SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.fromLTRB(16,8,16,14),child:TextField(
          controller:search,textInputAction:TextInputAction.search,onSubmitted:(_)=>_load(reset:true),
          decoration:InputDecoration(hintText:'Search your photos',prefixIcon:const Icon(Icons.search),
            suffixIcon:IconButton(tooltip:'Refresh photos',onPressed:()=>_load(reset:true,retain:true),icon:const Icon(Icons.refresh)))))),
        SliverToBoxAdapter(child:_filters()),
        SliverToBoxAdapter(child:_backupControls(context)),
        SliverToBoxAdapter(child:_status()),
        if(loading&&items.isEmpty)const SliverToBoxAdapter(child:Padding(padding:EdgeInsets.all(12),child:MarbSkeleton(grid:true,label:'Loading photos')))
        else if(loading)const SliverToBoxAdapter(child:LinearProgressIndicator()),
        if(items.isEmpty&&!loading&&error==null)
          SliverFillRemaining(hasScrollBody:false,child:Padding(padding:const EdgeInsets.all(28),
            child:Column(mainAxisAlignment:MainAxisAlignment.center,children:[
              Icon(Icons.photo_library_outlined,size:64,color:theme.colorScheme.onSurfaceVariant),
              const SizedBox(height:16),
              Text(search.text.isNotEmpty?'No matching photos':favorites?'Your favorites will appear here':'Your library is ready for photos',
                style:theme.textTheme.headlineSmall,textAlign:TextAlign.center),
              const SizedBox(height:10),
              Text(search.text.isNotEmpty?'Try a different filename.':
                'Choose the Camera backup options above to add photos from your phone.',textAlign:TextAlign.center),
            ]))),
        for(final group in groups.entries)...[
          SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.fromLTRB(16,18,16,10),child:Text(
            MaterialLocalizations.of(context).formatFullDate(group.key),style:theme.textTheme.titleMedium))),
          SliverPadding(padding:const EdgeInsets.symmetric(horizontal:3),sliver:SliverGrid(
            gridDelegate:const SliverGridDelegateWithMaxCrossAxisExtent(maxCrossAxisExtent:148,mainAxisSpacing:3,crossAxisSpacing:3),
            delegate:SliverChildBuilderDelegate((context,i){
              final a=group.value[i];
              return MarbSelectableTile(id:a.id,selection:_selection,builder:(context,chosen,selecting)=>Semantics(button:true,label:a.name,child:Material(
                key:ValueKey('photo:${a.id}'),color:theme.colorScheme.surfaceContainerHigh,
                clipBehavior:Clip.antiAlias,borderRadius:BorderRadius.circular(5),child:InkWell(
                  onTap:_bulkBusy?null:selecting?()=>_selection.toggle(a.id):()=>_open(a),child:Stack(fit:StackFit.expand,children:[
                    _PrivatePhotoImage(key:ValueKey('thumb:${a.id}:${a.hash}'),
                      load:(live)=>_thumb(a,live),decodeWidth:400,maxBytes:2*1024*1024,
                      fit:BoxFit.cover,placeholderColor:theme.colorScheme.onSurfaceVariant),
                    if(a.mimeType.startsWith('video/'))const Positioned(top:6,right:6,
                      child:_PhotoBadge(Icons.play_arrow)),
                    if(a.favorite)const Positioned(bottom:6,right:6,child:_PhotoBadge(Icons.favorite)),
                    if(selecting)Positioned(top:6,left:6,child:DecoratedBox(
                      decoration:BoxDecoration(color:chosen?theme.colorScheme.primary:Colors.black54,shape:BoxShape.circle),
                      child:Padding(padding:const EdgeInsets.all(5),child:Icon(chosen?Icons.check:Icons.circle_outlined,
                        size:18,color:chosen?theme.colorScheme.onPrimary:Colors.white)))),
                    if(chosen)Positioned.fill(child:IgnorePointer(child:DecoratedBox(decoration:BoxDecoration(
                      border:Border.all(color:theme.colorScheme.primary,width:3),borderRadius:BorderRadius.circular(5))))),
                  ])))));
            },childCount:group.value.length),
          )),
        ],
        if(cursor!=null)SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.all(16),
          child:OutlinedButton(onPressed:loading?null:()=>_load(),child:const Text('Load more photos')))),
        SliverToBoxAdapter(child:ListenableBuilder(listenable:_selection,builder:(context,_)=>SizedBox(height:_selection.active?120:20))),
      ])));
  }
}
class _PhotoBadge extends StatelessWidget{
  const _PhotoBadge(this.icon);
  final IconData icon;
  @override Widget build(BuildContext context)=>DecoratedBox(
    decoration:BoxDecoration(color:Colors.black54,borderRadius:BorderRadius.circular(12)),
    child:Padding(padding:const EdgeInsets.all(5),child:Icon(icon,color:Colors.white,size:17)));
}

/// Limit concurrent thumbnail reads below the shared session transport ceiling.
/// Pending tiles that scroll out or lose the session never start a new request.
class _PhotoRequests{
  final _pending=Queue<Future<void> Function()>();
  final _cache=LinkedHashMap<String,Uint8List>();
  int _active=0,_cacheBytes=0;
  static const _cacheLimit=12*1024*1024;
  bool _closed=false;
  Future<Uint8List> load(String path,String key,AuthenticatedThumbnail loader,bool Function() live){
    if(_closed||!live())return Future.value(Uint8List(0));
    final cached=_cache.remove(key);
    if(cached!=null){_cache[key]=cached;return Future.value(cached);}
    if(_pending.length>=64)return Future.value(Uint8List(0));
    final done=Completer<Uint8List>();
    _pending.add(()async{
      if(_closed||!live()){done.complete(Uint8List(0));return;}
      try{
        final bytes=await loader(path);
        if(!_closed&&live()&&bytes.isNotEmpty&&bytes.length<=2*1024*1024){
          _cacheBytes-=(_cache.remove(key)?.length??0);
          _cache[key]=bytes;_cacheBytes+=bytes.length;
          while(_cacheBytes>_cacheLimit||_cache.length>96){_cacheBytes-=_cache.remove(_cache.keys.first)!.length;}
          done.complete(bytes);
        }else{done.complete(Uint8List(0));}
      }catch(_){done.complete(Uint8List(0));}
    });
    _pump();return done.future;
  }
  void _pump(){
    while(_active<3&&_pending.isNotEmpty){
      final task=_pending.removeFirst();_active++;
      unawaited(task().whenComplete((){_active--;_pump();}));
    }
  }
  void close(){_closed=true;_cache.clear();_cacheBytes=0;_pump();}
}

/// A scoped image provider is evicted when its tile/view is disposed.
/// Nothing is written to shared storage or fetched outside the paired gateway.
class _PrivatePhotoImage extends StatefulWidget{
  const _PrivatePhotoImage({super.key,required this.load,required this.decodeWidth,required this.maxBytes,
    required this.fit,required this.placeholderColor});
  final Future<Uint8List> Function(bool Function()) load;
  final int decodeWidth,maxBytes;
  final BoxFit fit;
  final Color placeholderColor;
  @override State<_PrivatePhotoImage> createState()=>_PrivatePhotoImageState();
}
class _PrivatePhotoImageState extends State<_PrivatePhotoImage>{
  ImageProvider<Object>? _image;
  bool _loading=true;
  @override void initState(){super.initState();unawaited(_load());}
  Future<void> _load()async{
    try{
      final data=await widget.load(()=>mounted);
      if(!mounted)return;
      if(data.isNotEmpty&&data.length<=widget.maxBytes){
        _image=ResizeImage.resizeIfNeeded(widget.decodeWidth,null,MemoryImage(data));
      }
    }catch(_){/* Show an honest preview placeholder, never a sample photo. */}
    finally{if(mounted)setState(()=>_loading=false);}
  }
  @override void dispose(){_image?.evict();super.dispose();}
  @override Widget build(BuildContext context){
    final image=_image;
    if(image!=null)return Image(image:image,fit:widget.fit,gaplessPlayback:false,
      frameBuilder:(context,child,frame,synchronous)=>synchronous?child:AnimatedOpacity(
        opacity:frame==null?0:1,duration:MediaQuery.disableAnimationsOf(context)?Duration.zero:const Duration(milliseconds:160),child:child),
      errorBuilder:(_,__,___)=>Center(child:Icon(Icons.broken_image_outlined,color:widget.placeholderColor)));
    return Center(child:_loading?const SizedBox.shrink():Icon(Icons.image_outlined,color:widget.placeholderColor));
  }
}
