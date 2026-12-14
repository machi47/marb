import 'dart:convert';
import 'dart:typed_data';
import 'package:marb_api/marb_api.dart';

const _maxThumbnail=2*1024*1024;
final _photoId=RegExp(r'^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$');
Future<Uint8List> loadPhotoThumbnail(MarbApi api,String path)async{
  final uri=Uri.parse(path),parts=uri.pathSegments;
  if(parts.length!=6||parts[0]!='api'||parts[1]!='v1'||parts[2]!='photos'||parts[3]!='assets'||
      !_photoId.hasMatch(parts[4])||parts[5]!='thumbnail'||
      uri.queryParametersAll.entries.any((e)=>e.key!='ownerUserId'||e.value.length!=1||!_photoId.hasMatch(e.value.single))){
    throw const FormatException('Invalid photo thumbnail path');
  }
  final data=BytesBuilder(copy:false);
  final receipt=await api.download(path,maxBytes:_maxThumbnail,onHeaders:(meta){
    final mime=meta.contentType.split(';').first.toLowerCase().trim();
    if(!{'image/jpeg','image/png','image/webp','image/avif','image/gif'}.contains(mime)){
      throw const FormatException('Unexpected thumbnail type');
    }
  },onChunk:(chunk){
    if(data.length+chunk.length>_maxThumbnail)throw const FormatException('Thumbnail too large');
    data.add(chunk);
  },deadline:const Duration(seconds:30));
  if(receipt.bytes<=0||receipt.bytes!=data.length)throw const FormatException('Incomplete thumbnail');
  return data.takeBytes();
}

/// Exact lane 04 callback adapter. Header allowlist; no bearer or caller
/// supplied origin. Source bytes are sliced into <=1 MiB chunks without a copy.
Future<Object?> photoRequest(MarbApi api,String method,String path,{required Map<String,String> headers,
    required Uint8List body,required Duration timeout})async{
  final uri=Uri.parse(path),segments=uri.pathSegments;
  if(uri.hasQuery||segments.length<4||segments[0]!='api'||segments[1]!='v1'||segments[2]!='photos'){
    throw const FormatException('Invalid photo mutation path');
  }
  final kind=segments[3],length=segments.length;
  final upload=kind=='uploads'&&((length==4&&method=='POST')||
    (length==5&&_photoId.hasMatch(segments[4])&&{'PATCH','DELETE'}.contains(method))||
    (length==6&&_photoId.hasMatch(segments[4])&&segments[5]=='complete'&&method=='POST'));
  final asset=kind=='assets'&&length==6&&_photoId.hasMatch(segments[4])&&{'favorite','motion'}.contains(segments[5])&&method=='PUT';
  final album=kind=='albums'&&length==5&&_photoId.hasMatch(segments[4])&&method=='PUT';
  if(!upload&&!asset&&!album)throw const FormatException('Unsupported photo operation');
  if(headers.keys.any((key)=>!{'Content-Type','Idempotency-Key','Upload-Offset','Content-Length'}.contains(key))){
    throw const FormatException('Unsupported photo header');
  }
  final mime=headers['Content-Type'],key=headers['Idempotency-Key'];
  if(mime=='application/octet-stream'){
    final offset=int.tryParse(headers['Upload-Offset']??'');
    if(method!='PATCH'||offset==null||offset<0||body.isEmpty||body.length>4*1024*1024||
        headers['Content-Length']!=body.length.toString()||key!=null){
      throw const FormatException('Invalid photo upload chunk');
    }
    Stream<List<int>> chunks()async*{
      const size=1024*1024;
      for(var start=0;start<body.length;start+=size){
        final end=(start+size<body.length)?start+size:body.length;
        yield Uint8List.sublistView(body,start,end);
      }
    }
    return api.uploadChunk(method,path,offset:offset,length:body.length,source:chunks(),deadline:timeout);
  }
  if(headers.containsKey('Upload-Offset')||headers.containsKey('Content-Length')||body.length>16384){
    throw const FormatException('Invalid JSON mutation');
  }
  Map<String,Object?>? json;
  if(body.isNotEmpty){
    if(mime!='application/json')throw const FormatException('Expected JSON');
    json=jsonObject(jsonDecode(utf8.decode(body)));
  }else if(mime!=null){
    throw const FormatException('Unexpected content type');
  }
  return api.jsonRequest(method,path,body:json,idempotencyKey:key,deadline:timeout);
}
