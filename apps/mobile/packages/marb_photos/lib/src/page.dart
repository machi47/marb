import 'dart:typed_data';
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:photo_manager/photo_manager.dart';
import 'package:uuid/uuid.dart';
import 'backup.dart';
import 'gateway.dart';

class MarbPhotosPage extends StatefulWidget {
  const MarbPhotosPage({super.key,required this.context,this.backup,this.mutations,this.thumbnail,this.onOpenAsset});
  final MarbFeatureContext context;
  final PhotoBackup? backup;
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
  int epoch=0;
  @override void initState(){super.initState();api=PhotoReadApi(widget.context);_load(reset:true);_albums();}
  @override void didUpdateWidget(covariant MarbPhotosPage old){
    super.didUpdateWidget(old);
    if(old.context!=widget.context){
      old.backup?.stop();epoch++;api=PhotoReadApi(widget.context);items.clear();albums=[];album=null;
      loading=false;backupState=null;_load(reset:true);_albums();
    }
  }
  @override void dispose(){epoch++;widget.backup?.stop();search.dispose();super.dispose();}
  Future<void> _albums()async{
    final n=epoch;
    try{final result=await api.albums();if(mounted&&n==epoch)setState(()=>albums=result);}
    catch(_){if(mounted&&n==epoch)setState(()=>error='Albums are unavailable.');}
  }
  Future<void> _load({bool reset=false})async{
    if(loading&&!reset)return;
    final n=++epoch;
    setState((){loading=true;error=null;if(reset){items.clear();cursor=null;}});
    try{
      final page=await api.list(cursor:cursor,query:search.text,albumId:album,favorites:favorites);
      if(!mounted||n!=epoch)return;
      setState((){items.addAll(page.items);cursor=page.cursor;});
    }catch(_){if(mounted&&n==epoch)setState(()=>error='Cannot load photos. Check connection or permission.');}
    finally{if(mounted&&n==epoch)setState(()=>loading=false);}
  }
  Future<void> _chooseFolders()async{
    final backup=widget.backup;if(backup==null)return;
    try{
      final p=await backup.requestAccess();
      if(!p.hasAccess){if(mounted)setState(()=>backupState='Photo access is required.');return;}
      final folders=await backup.folders(),selected=await backup.queue.selected();
      if(!mounted)return;
      final chosen=await showDialog<Set<String>>(context:context,builder:(context)=>StatefulBuilder(
        builder:(context,update)=>AlertDialog(title:Text(p.isAuth?'Choose backup folders':'Choose accessible folders (limited access)'),
          content:SizedBox(width:400,height:350,child:ListView(children:[
            for(final f in folders)CheckboxListTile(title:Text(f.name),value:selected.contains(f.id),
              onChanged:(value)=>update((){if(value==true){selected.add(f.id);}else{selected.remove(f.id);}}))])),
          actions:[TextButton(onPressed:()=>Navigator.pop(context),child:const Text('Cancel')),
            FilledButton(onPressed:()=>Navigator.pop(context,selected),child:const Text('Save'))])));
      if(chosen!=null&&mounted&&identical(backup,widget.backup)){
        await backup.queue.select(chosen);
        if(mounted)setState(()=>backupState='Selected ${chosen.length} folders. Originals will be preserved.');
      }
    }catch(_){if(mounted)setState(()=>backupState='Cannot access selected folders.');}
  }
  Future<void> _backup()async{
    final backup=widget.backup;if(backup==null||backupRunning)return;
    setState((){backupRunning=true;backupState='Scanning selected folders…';});
    try{
      final counts=await backup.run(onProgress:(p){
        if(mounted&&identical(backup,widget.backup))setState(()=>backupState='Uploading ${p.offset} / ${p.size} bytes');
      });
      if(mounted&&identical(backup,widget.backup)){
        setState(()=>backupState='Verified revisions: ${counts['verified']??0}; pending/retry: ${(counts['pending']??0)+(counts['retry']??0)}; blocked: ${counts['blocked']??0}.');
        await _load(reset:true);
      }
    }catch(_){if(mounted&&identical(backup,widget.backup))setState(()=>backupState='Backup unavailable. Originals have not been removed.');}
    finally{if(mounted)setState(()=>backupRunning=false);}
  }
  Future<void> _favorite(PhotoAsset asset)async{
    final mutations=widget.mutations;if(mutations==null)return;
    try{await mutations.favorite(asset.id,!asset.favorite);if(mounted)await _load(reset:true);}
    catch(_){if(mounted)setState(()=>error='Favorite could not be saved.');}
  }
  Future<void> _newAlbum()async{
    final mutations=widget.mutations;if(mutations==null)return;
    final name=TextEditingController();
    final chosen=<String>{};
    try{
      final ok=await showDialog<bool>(context:context,builder:(context)=>StatefulBuilder(builder:(context,update)=>
        AlertDialog(title:const Text('New private album'),content:SizedBox(width:400,height:400,child:Column(children:[
          TextField(controller:name,decoration:const InputDecoration(labelText:'Name')),
          Expanded(child:ListView(children:[for(final a in items)CheckboxListTile(title:Text(a.name),
            value:chosen.contains(a.id),onChanged:(value)=>update((){if(value==true){chosen.add(a.id);}else{chosen.remove(a.id);}}))]))
        ])),actions:[TextButton(onPressed:()=>Navigator.pop(context,false),child:const Text('Cancel')),
          FilledButton(onPressed:()=>Navigator.pop(context,true),child:const Text('Create'))])));
      if(ok==true&&name.text.trim().isNotEmpty&&mounted&&identical(mutations,widget.mutations)){
        await mutations.createAlbum(const Uuid().v4(),name.text.trim(),chosen.toList());await _albums();
      }
    }catch(_){if(mounted)setState(()=>error='Album could not be created.');}
    finally{name.dispose();}
  }
  @override Widget build(BuildContext context)=>Column(children:[
    Padding(padding:const EdgeInsets.all(12),child:TextField(controller:search,onSubmitted:(_)=>_load(reset:true),
      decoration:const InputDecoration(labelText:'Search filenames',prefixIcon:Icon(Icons.search)))),
    Wrap(spacing:8,runSpacing:4,children:[
      FilterChip(label:const Text('Favorites'),selected:favorites,onSelected:(v){setState(()=>favorites=v);_load(reset:true);}),
      ChoiceChip(label:const Text('Timeline'),selected:album==null,onSelected:(_){setState(()=>album=null);_load(reset:true);}),
      for(final a in albums)ChoiceChip(label:Text(a.name),selected:album==a.id,onSelected:(_){setState(()=>album=a.id);_load(reset:true);}),
      if(widget.mutations!=null)TextButton(onPressed:_newAlbum,child:const Text('New album')),
      TextButton(onPressed:()=>_load(reset:true),child:const Text('Refresh')),
    ]),
    if(widget.backup==null)const Padding(padding:EdgeInsets.all(8),child:Text('Camera backup is unavailable until the authenticated upload transport is connected.')),
    if(widget.backup!=null)Wrap(spacing:8,children:[
      TextButton(onPressed:backupRunning?null:_chooseFolders,child:const Text('Backup folders')),
      FilledButton(onPressed:backupRunning?null:_backup,child:const Text('Back up originals')),
      if(backupRunning)TextButton(onPressed:widget.backup!.stop,child:const Text('Pause')),
    ]),
    if(backupState!=null)Text(backupState!),
    if(error!=null)Text(error!,style:TextStyle(color:Theme.of(context).colorScheme.error)),
    if(loading)const LinearProgressIndicator(),
    Expanded(child:items.isEmpty&&!loading&&error==null?const Center(child:Text('No verified photos in this view.')):
      ListView.builder(itemCount:items.length+(cursor==null?0:1),itemBuilder:(context,i){
        if(i==items.length)return TextButton(onPressed:loading?null:()=>_load(),child:const Text('Load more'));
        final a=items[i];
        return ListTile(key:ValueKey('${widget.context.serverId}:${widget.context.userId}:${a.id}'),
          leading:widget.thumbnail==null?Icon(a.mimeType.startsWith('video/')?Icons.movie:Icons.photo):
            _Thumbnail(key:ValueKey(a.id),asset:a,loader:widget.thumbnail!),
          title:Text(a.name,maxLines:1,overflow:TextOverflow.ellipsis),
          subtitle:Text('${a.capturedAt.toLocal()} · ${a.size} bytes${a.motionVideoAssetId!=null?' · paired motion':''}'),
          trailing:IconButton(icon:Icon(a.favorite?Icons.favorite:Icons.favorite_border),
            onPressed:widget.mutations==null?null:()=>_favorite(a)),
          onTap:widget.onOpenAsset==null?null:()=>widget.onOpenAsset!(a));
      })),
  ]);
}
class _Thumbnail extends StatefulWidget{
  const _Thumbnail({super.key,required this.asset,required this.loader});
  final PhotoAsset asset;
  final AuthenticatedThumbnail loader;
  @override State<_Thumbnail> createState()=>_ThumbnailState();
}
class _ThumbnailState extends State<_Thumbnail>{
  late Future<Uint8List> image;
  @override void initState(){super.initState();image=widget.loader('/api/v1/photos/assets/${photoId(widget.asset.id)}/thumbnail');}
  @override Widget build(BuildContext context)=>FutureBuilder<Uint8List>(future:image,builder:(context,snapshot){
    final data=snapshot.data;
    if(data==null||data.isEmpty||data.length>2*1024*1024)return const SizedBox(width:48,child:Icon(Icons.image_outlined));
    return Image.memory(data,width:48,height:48,fit:BoxFit.cover,errorBuilder:(_,__,___)=>const Icon(Icons.broken_image));
  });
}
