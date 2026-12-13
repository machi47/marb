library;
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';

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
  bool _loading=false,_mutating=false;
  String? get _folder=>_folders.isEmpty?null:_folders.last.locator;
  @override void initState(){super.initState();_refresh();}
  @override void didUpdateWidget(covariant MarbFilesPage old){
    super.didUpdateWidget(old);
    if(old.context!=widget.context){_revision++;_folders=[];_items=[];_cursor=null;_query='';_search.clear();_status='';_mutating=false;_refresh();}
  }
  @override void dispose(){_revision++;_search.dispose();super.dispose();}
  Future<void> _refresh({bool append=false})async{
    if(append&&(_cursor==null||_loading))return;
    final version=++_revision,ctx=widget.context,cursor=append?_cursor:null;
    setState((){_loading=true;_error=null;if(!append){_items=[];_cursor=null;}});
    try{
      final page=await MarbFilesClient(ctx).list(folder:_folder,query:_query,cursor:cursor);
      if(!mounted||version!=_revision)return;
      if(append&&page.items.any((x)=>_items.any((y)=>x.id==y.id)))throw const FormatException('Listing changed');
      setState((){_items=append?[..._items,...page.items]:page.items;_cursor=page.nextCursor;});
    }catch(_){if(mounted&&version==_revision)setState((){_error='Files request failed. Refresh or check your session.';_cursor=null;});}
    finally{if(mounted&&version==_revision)setState(()=>_loading=false);}
  }
  void _enter(MarbFileEntry e){if(_mutating)return;_folders=[..._folders,e];_query='';_search.clear();_refresh();}
  void _back(){if(_mutating)return;_folders=_folders.sublist(0,_folders.length-1);_query='';_search.clear();_refresh();}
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
  @override Widget build(BuildContext context){
    final ops=widget.operations,enabled=!_mutating;
    return Column(crossAxisAlignment:CrossAxisAlignment.stretch,children:[
      Row(children:[if(_folders.isNotEmpty)IconButton(onPressed:enabled?_back:null,icon:const Icon(Icons.arrow_back),tooltip:'Back'),
        Expanded(child:Text('My files${_folders.map((x)=>' / ${x.name}').join()}',maxLines:2,overflow:TextOverflow.ellipsis)),
        IconButton(onPressed:enabled?()=>_refresh():null,icon:const Icon(Icons.refresh),tooltip:'Refresh')]),
      TextField(controller:_search,maxLength:256,enabled:enabled,decoration:const InputDecoration(labelText:'Search this folder',suffixIcon:Icon(Icons.search)),
        onSubmitted:(value){_query=value.trim();_refresh();}),
      if(ops!=null) Wrap(spacing:8,children:[
        OutlinedButton(onPressed:enabled?()=>_name():null,child:const Text('New folder')),
        OutlinedButton(onPressed:enabled?(){final ctx=widget.context;_act((o)=>o.pickAndUpload(_folder,(n,total){if(mounted&&widget.context==ctx)setState(()=>_status='Uploading $n / $total bytes');}));}:null,child:const Text('Upload'))]),
      if(ops==null)const Text('File transfers and changes require the authenticated streaming connection.'),
      if(_loading||_mutating)const LinearProgressIndicator(),
      if(_status.isNotEmpty)Text(_status),
      if(_error!=null)Text(_error!,style:TextStyle(color:Theme.of(context).colorScheme.error)),
      if(!_loading&&_error==null&&_items.isEmpty)const Text('No files found.'),
      Expanded(child:ListView.builder(itemCount:_items.length+( _cursor==null?0:1),itemBuilder:(context,i){
        if(i==_items.length)return TextButton(onPressed:_loading||!enabled?null:()=>_refresh(append:true),child:const Text('Load more'));
        final item=_items[i];
        return ListTile(leading:Icon(item.directory?Icons.folder_outlined:Icons.insert_drive_file_outlined),
          title:Text(item.name),subtitle:item.directory?null:Text('${item.sizeBytes} bytes'),
          onTap:item.directory&&enabled?()=>_enter(item):null,
          trailing:!item.directory&&ops!=null?Row(mainAxisSize:MainAxisSize.min,children:[
            IconButton(onPressed:enabled?()=>_act((o)=>o.download(item)):null,icon:const Icon(Icons.download),tooltip:'Download'),
            IconButton(onPressed:enabled&&_query.isEmpty?()=>_name(item):null,icon:const Icon(Icons.edit),tooltip:'Rename')]):null);
      })),
      const Text('Sharing, trash recovery and version history are not available in this build.')
    ]);
  }
}
