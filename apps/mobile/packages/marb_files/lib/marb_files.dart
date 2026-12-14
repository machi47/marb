library;
import 'dart:async';
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_ui/marb_ui.dart';

class MarbFileEntry {
  const MarbFileEntry(this.id,this.locator,this.name,this.directory,this.sizeBytes,this.etag,this.modifiedAt,{this.assetId});
  final String id,locator,name;
  final bool directory;
  final int? sizeBytes;
  final String? etag,assetId;
  final DateTime? modifiedAt;
  factory MarbFileEntry.fromJson(Object? raw){
    final v=jsonObject(raw),dir=boolField(v['directory']),size=optionalCount(v['sizeBytes']);
    final name=requiredString(v['name']),locator=requiredString(v['locator']);
    if(name.length>255||name.contains('/')||name.contains('\\')||locator.length>16384||(!dir&&size==null)){
      throw const FormatException('Invalid file entry');
    }
    final assetId=v['assetId']==null?null:canonicalUuid(v['assetId']);
    if(dir&&assetId!=null)throw const FormatException('Invalid canonical file asset');
    return MarbFileEntry(canonicalUuid(v['id']),locator,name,dir,size,optionalString(v['etag']),v['modifiedAt']==null?null:wireTime(v['modifiedAt']),assetId:assetId);
  }
}
class MarbFilePage {
  const MarbFilePage(this.items,this.nextCursor);
  final List<MarbFileEntry> items;
  final String? nextCursor;
  factory MarbFilePage.fromJson(Object? raw){
    final v=jsonObject(raw),items=v['items'];
    if(items is! List||items.length>100)throw const FormatException('Invalid file page');
    final entries=items.map(MarbFileEntry.fromJson).toList(),cursor=optionalString(v['nextCursor']);
    if(entries.map((x)=>x.id).toSet().length!=entries.length||(cursor!=null&&cursor.length>16384)){
      throw const FormatException('Invalid file page');
    }
    return MarbFilePage(List.unmodifiable(entries),cursor);
  }
}
String filesPath({String? folder,String query='',String? cursor}){
  if(query.length>256||(folder!=null&&folder.length>16384)||(cursor!=null&&cursor.length>16384))throw const FormatException('Invalid files request');
  return Uri(path:query.isEmpty?'/api/v1/files':'/api/v1/files/search',queryParameters:{
    'limit':'100',if(folder!=null)'folder':folder,if(cursor!=null)'cursor':cursor,if(query.isNotEmpty)'q':query
  }).toString();
}
class MarbFilesClient {
  const MarbFilesClient(this.context);
  final MarbFeatureContext context;
  Future<MarbFilePage> list({String? folder,String query='',String? cursor})async=>
    MarbFilePage.fromJson(await context.api.get(filesPath(folder:folder,query:query,cursor:cursor)));
}
// Provided only by the shell once its verified streaming transport is connected.
// File selection/destination permission belongs to the platform adapter, not unrestricted filesystem access.
abstract interface class MarbFileOperations {
  Future<void> pickAndUpload(String? folder,void Function(int,int) progress);
  Future<void> download(MarbFileEntry entry);
  Future<void> mkdir(String? folder,String name);
  Future<void> rename(MarbFileEntry entry,String? folder,String name);
}
class MarbFilesPage extends StatefulWidget {
  const MarbFilesPage({super.key,required this.context,this.operations});
  final MarbFeatureContext context;
  final MarbFileOperations? operations;
  @override State<MarbFilesPage> createState()=>_MarbFilesPageState();
}
class _MarbFilesPageState extends State<MarbFilesPage>{
  final _search=TextEditingController();
  List<MarbFileEntry> _folders=[],_items=[];
  String? _cursor,_error;
  String _query='',_status='';
  int _revision=0;
  bool _loading=false,_mutating=false,_grid=false;
  MarbFileEntry? _selected;
  final _selection=MarbRangeSelection();
  final _scroll=ScrollController();
  bool _pageQueued=false;
  String? get _folder=>_folders.isEmpty?null:_folders.last.locator;
  @override void initState(){super.initState();_scroll.addListener(_nearEnd);_refresh();}
  @override void didUpdateWidget(covariant MarbFilesPage old){
    super.didUpdateWidget(old);
    if(old.context!=widget.context){_revision++;_selection.clear();_selection.replaceItems(const []);_folders=[];_items=[];_selected=null;_cursor=null;_query='';_search.clear();_status='';_mutating=false;_refresh();}
  }
  @override void dispose(){_revision++;_scroll.removeListener(_nearEnd);_scroll.dispose();_selection.dispose();_search.dispose();super.dispose();}
  void _nearEnd(){
    if(_pageQueued||_loading||_mutating||_selection.dragging||_cursor==null||!_scroll.hasClients||
        _scroll.position.extentAfter>440)return;
    _pageQueued=true;
    scheduleMicrotask((){
      _pageQueued=false;
      if(mounted&&!_loading&&!_mutating&&!_selection.dragging&&_cursor!=null)unawaited(_refresh(append:true));
    });
  }
  Future<void> _refresh({bool append=false,bool retain=false})async{
    if(append&&(_cursor==null||_loading||_selection.dragging))return;
    if(!append){_selection.clear();if(!retain)_selection.replaceItems(const []);}
    final version=++_revision,ctx=widget.context,cursor=append?_cursor:null;
    setState((){_loading=true;_error=null;if(!append){if(!retain)_items=[];_selected=null;_cursor=null;}});
    try{
      final page=await MarbFilesClient(ctx).list(folder:_folder,query:_query,cursor:cursor);
      if(!mounted||version!=_revision)return;
      if(append&&(page.nextCursor==cursor||page.items.any((x)=>_items.any((y)=>x.id==y.id))))throw const FormatException('Listing changed');
      setState((){_items=append?[..._items,...page.items]:page.items;_cursor=page.nextCursor;_selection.replaceItems(_items.map((x)=>x.id));});
    }catch(_){if(mounted&&version==_revision)setState((){_error='Files request failed. Refresh or check your session.';_cursor=null;if(!append){_items=[];_selection.replaceItems(const []);}});}
    finally{if(mounted&&version==_revision)setState(()=>_loading=false);}
  }
  void _enter(MarbFileEntry e){if(_mutating)return;_folders=[..._folders,e];_query='';_search.clear();_refresh();}
  void _goTo(int depth){if(_mutating||depth<0||depth>_folders.length)return;_folders=_folders.sublist(0,depth);_query='';_search.clear();_refresh();}
  Future<void> _act(Future<void> Function(MarbFileOperations) work)async{
    final ops=widget.operations,ctx=widget.context;
    if(ops==null||_mutating)return;
    setState((){_mutating=true;_error=null;_status='';});
    try{await work(ops);if(mounted&&widget.context==ctx)await _refresh();}
    catch(_){if(mounted&&widget.context==ctx)setState(()=>_error='File operation failed. Refresh or check your session.');}
    finally{if(mounted&&widget.context==ctx)setState(()=>_mutating=false);}
  }
  Future<void> _name([MarbFileEntry? entry])async{
    final ctx=widget.context,controller=TextEditingController(text:entry?.name??'');
    String? name;
    try{name=await showDialog<String>(context:context,builder:(dialog)=>AlertDialog(
      title:Text(entry==null?'Create folder':'Rename file'),content:TextField(controller:controller,maxLength:255,autofocus:true),
      actions:[TextButton(onPressed:()=>Navigator.pop(dialog),child:const Text('Cancel')),
      TextButton(onPressed:()=>Navigator.pop(dialog,controller.text.trim()),child:const Text('Save'))]));}
    finally{controller.dispose();}
    if(!mounted||widget.context!=ctx||name==null||name.isEmpty)return;
    final value=name,folder=_folder;
    await _act((ops)=>entry==null?ops.mkdir(folder,value):ops.rename(entry,folder,value));
  }
  void _upload(){
    final ctx=widget.context,folder=_folder;
    _act((o)=>o.pickAndUpload(folder,(n,total){
      if(mounted&&widget.context==ctx)setState(()=>_status='Uploading ${_fileSize(n)} of ${_fileSize(total)}');
    }));
  }
  String _fileSize(int bytes){
    var n=bytes.toDouble(),i=0;const units=['B','KB','MB','GB','TB'];
    while(n>=1000&&i<units.length-1){n/=1000;i++;}
    return '${n.toStringAsFixed(i==0?0:1)} ${units[i]}';
  }
  String _description(MarbFileEntry item){
    if(item.directory)return 'Folder';
    final modified=item.modifiedAt;
    return '${_fileSize(item.sizeBytes!)}${modified==null?'':' · ${MaterialLocalizations.of(context).formatShortDate(modified.toLocal())}'}';
  }
  IconData _fileIcon(MarbFileEntry item){
    if(item.directory)return Icons.folder_rounded;
    final extension=item.name.split('.').last.toLowerCase();
    return switch(extension){
      'jpg'||'jpeg'||'png'||'webp'||'heic'||'gif'||'avif'=>Icons.image_outlined,
      'mp4'||'mkv'||'mov'||'webm'=>Icons.movie_outlined,
      'mp3'||'wav'||'flac'||'m4a'||'ogg'=>Icons.audio_file_outlined,
      'pdf'=>Icons.picture_as_pdf_outlined,
      'zip'||'7z'||'tar'||'gz'=>Icons.inventory_2_outlined,
      'doc'||'docx'||'txt'||'rtf'||'odt'=>Icons.description_outlined,
      'xls'||'xlsx'||'csv'||'ods'=>Icons.table_chart_outlined,
      'ppt'||'pptx'||'odp'=>Icons.slideshow_outlined,
      _=>Icons.insert_drive_file_outlined,
    };
  }
  Widget _icon(MarbFileEntry item,{double size=28}){
    final scheme=Theme.of(context).colorScheme;
    return Container(width:size+20,height:size+20,
      decoration:BoxDecoration(color:scheme.surfaceContainerHigh,borderRadius:BorderRadius.circular(12)),
      alignment:Alignment.center,child:Icon(_fileIcon(item),size:size,
        color:item.directory?scheme.secondary:scheme.onSurfaceVariant));
  }
  void _open(MarbFileEntry item){
    if(_mutating)return;
    if(item.directory)_enter(item);else setState(()=>_selected=item);
  }
  Widget _breadcrumbs(){
    final theme=Theme.of(context);
    return SingleChildScrollView(scrollDirection:Axis.horizontal,padding:const EdgeInsets.symmetric(horizontal:12),
      child:Row(children:[
        TextButton.icon(onPressed:_mutating||_folders.isEmpty?null:()=>_goTo(0),
          icon:const Icon(Icons.folder_outlined,size:18),label:Text('My Drive',style:theme.textTheme.titleMedium)),
        for(var depth=1;depth<=_folders.length;depth++)...[
          const Icon(Icons.chevron_right,size:18),
          TextButton(onPressed:_mutating||depth==_folders.length?null:()=>_goTo(depth),
            child:Text(_folders[depth-1].name,maxLines:1)),
        ],
      ]));
  }
  Widget _actions(MarbFileEntry item){
    if(widget.operations==null||item.directory)return const SizedBox.shrink();
    return PopupMenuButton<String>(tooltip:'File actions',enabled:!_mutating,
      onSelected:(value){
        if(!mounted||_mutating)return;
        if(value=='download')_act((ops)=>ops.download(item));
        if(value=='rename'&&_query.isEmpty)_name(item);
      },
      itemBuilder:(_)=>[
        const PopupMenuItem(value:'download',child:ListTile(contentPadding:EdgeInsets.zero,
          leading:Icon(Icons.download_outlined),title:Text('Save to device'))),
        if(_query.isEmpty)const PopupMenuItem(value:'rename',child:ListTile(contentPadding:EdgeInsets.zero,
          leading:Icon(Icons.edit_outlined),title:Text('Rename'))),
      ]);
  }
  Widget _listItem(MarbFileEntry item)=>MarbSelectableTile(
    id:item.id,selection:_selection,builder:(context,chosen,selecting)=>ListTile(
      key:ValueKey('file:${item.id}'),contentPadding:const EdgeInsets.symmetric(horizontal:18,vertical:5),
      selected:chosen,selectedTileColor:Theme.of(context).colorScheme.primaryContainer,
      leading:selecting?Icon(chosen?Icons.check_circle:Icons.radio_button_unchecked):_icon(item),
      title:Text(item.name,maxLines:2,overflow:TextOverflow.ellipsis),
      subtitle:Text(_description(item)),onTap:_mutating?null:selecting?()=>_selection.toggle(item.id):()=>_open(item),
      trailing:selecting?null:item.directory?const Icon(Icons.chevron_right):_actions(item)));
  Widget _gridItem(MarbFileEntry item)=>MarbSelectableTile(
    id:item.id,selection:_selection,builder:(context,chosen,selecting){
      final theme=Theme.of(context);
      return Material(key:ValueKey('file:${item.id}'),color:chosen?theme.colorScheme.primaryContainer:theme.colorScheme.surfaceContainerLow,
        shape:RoundedRectangleBorder(borderRadius:BorderRadius.circular(16),
          side:BorderSide(color:chosen?theme.colorScheme.primary:theme.colorScheme.outlineVariant,width:chosen?2:1)),
        clipBehavior:Clip.antiAlias,child:InkWell(onTap:_mutating?null:selecting?()=>_selection.toggle(item.id):()=>_open(item),
          child:Padding(padding:const EdgeInsets.all(10),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
            Row(children:[_icon(item,size:24),const Spacer(),
              if(selecting)Icon(chosen?Icons.check_circle:Icons.radio_button_unchecked)
              else if(!item.directory&&widget.operations!=null)_actions(item),
            ]),
            const Spacer(),
            Text(item.name,maxLines:2,overflow:TextOverflow.ellipsis,style:theme.textTheme.titleSmall),
            const SizedBox(height:4),Text(_description(item),maxLines:1,overflow:TextOverflow.ellipsis,style:theme.textTheme.bodySmall),
          ]))));
    });
  Widget _selectionActions()=>ListenableBuilder(listenable:_selection,builder:(context,_){
    final chosen=_items.where((item)=>_selection.contains(item.id)).toList(growable:false);
    final bytes=chosen.where((item)=>!item.directory).fold<int>(0,(total,item)=>total+(item.sizeBytes??0));
    final single=chosen.length==1&&!chosen.single.directory?chosen.single:null;
    return Wrap(spacing:6,runSpacing:4,crossAxisAlignment:WrapCrossAlignment.center,children:[
      if(chosen.isNotEmpty)Text('${_fileSize(bytes)} in selected files',style:Theme.of(context).textTheme.bodySmall),
      if(single!=null&&widget.operations!=null)...[
        IconButton(tooltip:'Save selected file',onPressed:_mutating?null:()=>_act((ops)=>ops.download(single)),icon:const Icon(Icons.download_outlined)),
        if(_query.isEmpty)IconButton(tooltip:'Rename selected file',onPressed:_mutating?null:()=>_name(single),icon:const Icon(Icons.edit_outlined)),
      ],
    ]);
  });
  Widget _detail(MarbFileEntry item){
    final theme=Theme.of(context);
    return ListView(padding:const EdgeInsets.fromLTRB(20,8,20,24),children:[
      Align(alignment:Alignment.centerLeft,child:TextButton.icon(onPressed:()=>setState(()=>_selected=null),
        icon:const Icon(Icons.arrow_back),label:const Text('Back to files'))),
      const SizedBox(height:24),Center(child:_icon(item,size:64)),const SizedBox(height:24),
      Text(item.name,textAlign:TextAlign.center,style:theme.textTheme.headlineSmall),
      const SizedBox(height:8),Text(_description(item),textAlign:TextAlign.center,style:theme.textTheme.bodyMedium),
      const SizedBox(height:24),
      if(widget.operations!=null)...[
        FilledButton.icon(onPressed:_mutating?null:()=>_act((o)=>o.download(item)),
          icon:const Icon(Icons.download_outlined),label:const Text('Save to device')),
        if(_query.isEmpty)OutlinedButton.icon(onPressed:_mutating?null:()=>_name(item),
          icon:const Icon(Icons.edit_outlined),label:const Text('Rename')),
      ],
      const SizedBox(height:10),
      const Text('File previews are not available for this item in this build.',textAlign:TextAlign.center),
      if(_error!=null)Text(_error!,style:TextStyle(color:theme.colorScheme.error)),
      if(_mutating)const LinearProgressIndicator(),
    ]);
  }
  @override Widget build(BuildContext context){
    final selected=_selected;
    if(selected!=null)return _detail(selected);
    final theme=Theme.of(context),ops=widget.operations,enabled=!_mutating;
    final grid=_grid&&MediaQuery.textScalerOf(context).scale(1)<1.35;
    return MarbSelectionViewport(selection:_selection,scroll:_scroll,enabled:!_mutating,
      toolbar:MarbSelectionToolbar(selection:_selection,actions:[_selectionActions()]),
      child:RefreshIndicator(onRefresh:()=>_refresh(retain:true),child:CustomScrollView(
      controller:_scroll,cacheExtent:460,physics:const AlwaysScrollableScrollPhysics(),slivers:[
        SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.fromLTRB(16,8,16,12),child:TextField(
          controller:_search,maxLength:256,enabled:enabled,textInputAction:TextInputAction.search,
          decoration:InputDecoration(hintText:'Search your files',counterText:'',prefixIcon:const Icon(Icons.search),
            suffixIcon:IconButton(tooltip:'Clear search',onPressed:enabled?(){_search.clear();_query='';_refresh();}:null,icon:const Icon(Icons.close))),
          onSubmitted:(value){_query=value.trim();_refresh();}))),
        SliverToBoxAdapter(child:_breadcrumbs()),
        SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.fromLTRB(16,4,16,12),child:Wrap(
          spacing:10,runSpacing:8,crossAxisAlignment:WrapCrossAlignment.center,children:[
            if(ops!=null)...[
              FilledButton.icon(onPressed:enabled?_upload:null,icon:const Icon(Icons.upload_outlined),label:const Text('Upload')),
              OutlinedButton.icon(onPressed:enabled?()=>_name():null,icon:const Icon(Icons.create_new_folder_outlined),label:const Text('New folder')),
            ],
            IconButton(tooltip:'Refresh files',onPressed:enabled?()=>_refresh(retain:true):null,icon:const Icon(Icons.refresh)),
            if(MediaQuery.textScalerOf(context).scale(1)<1.35)IconButton(
              tooltip:grid?'List view':'Grid view',onPressed:()=>setState(()=>_grid=!_grid),
              icon:Icon(grid?Icons.view_list_outlined:Icons.grid_view_outlined)),
          ]))),
        if(ops==null)const SliverToBoxAdapter(child:Padding(padding:EdgeInsets.symmetric(horizontal:18,vertical:8),
          child:Text('Browsing only. File changes need an active transfer connection.'))),
        if(_loading&&_items.isEmpty)SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.all(16),child:MarbSkeleton(grid:grid,label:'Loading files')))
        else if(_loading||_mutating)const SliverToBoxAdapter(child:LinearProgressIndicator()),
        if(_status.isNotEmpty)SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.all(16),child:Text(_status))),
        if(_error!=null)SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.all(18),
          child:Text(_error!,style:TextStyle(color:theme.colorScheme.error)))),
        if(!_loading&&_error==null&&_items.isEmpty)SliverToBoxAdapter(child:Padding(
          padding:const EdgeInsets.fromLTRB(28,56,28,24),child:Column(children:[
            Icon(_query.isEmpty?Icons.folder_open_outlined:Icons.search_off,size:64,color:theme.colorScheme.onSurfaceVariant),
            const SizedBox(height:16),Text(_query.isEmpty?'Nothing here yet':'No matching files',
              textAlign:TextAlign.center,style:theme.textTheme.headlineSmall),
            const SizedBox(height:8),Text(_query.isEmpty?'Add a file or create a folder to get organized.':
              'Try a different filename or return to your files.',textAlign:TextAlign.center),
            if(ops!=null&&_query.isEmpty)...[const SizedBox(height:18),OutlinedButton(onPressed:enabled?_upload:null,child:const Text('Add your first file'))],
          ]))),
        if(grid)SliverPadding(padding:const EdgeInsets.symmetric(horizontal:16),sliver:SliverGrid(
          gridDelegate:const SliverGridDelegateWithMaxCrossAxisExtent(maxCrossAxisExtent:240,
            mainAxisExtent:154,crossAxisSpacing:10,mainAxisSpacing:10),
          delegate:SliverChildBuilderDelegate((_,i)=>_gridItem(_items[i]),childCount:_items.length)))
        else SliverList(delegate:SliverChildBuilderDelegate((_,i)=>_listItem(_items[i]),childCount:_items.length)),
        if(_cursor!=null)SliverToBoxAdapter(child:Padding(padding:const EdgeInsets.all(16),
          child:OutlinedButton(onPressed:_loading||!enabled?null:()=>_refresh(append:true),child:const Text('Load more files')))),
        SliverToBoxAdapter(child:ListenableBuilder(listenable:_selection,builder:(context,_)=>SizedBox(height:_selection.active?128:24))),
      ],
    )));
  }
}
