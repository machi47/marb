import 'dart:async';
import 'dart:math';
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart' show MarbFeatureContext;
import 'package:video_player/video_player.dart';
import 'contracts.dart';
import 'session_client.dart';
import 'vault.dart';

/// Mount with a distinct key per verified shell session. All network operations
/// use context.api; no native decoder receives a network URL or bearer.
/// A protected persistent offline vault is optional and owned by the shell.
final class MarbMediaPage extends StatefulWidget {
  final MarbFeatureContext context;
  final OfflineVault? vault;
  final MediaStageStore? staging;
  const MarbMediaPage({super.key,required this.context,this.vault,this.staging});
  @override State<MarbMediaPage> createState()=>_MarbMediaPageState();
}
final class _MarbMediaPageState extends State<MarbMediaPage> with WidgetsBindingObserver {
  late final MarbMediaClient _client;
  late final MediaStageStore _staging;
  List<MediaLibrary> _libraries=[];
  List<MediaItem> _items=[];
  List<OfflineEntry> _offline=[];
  List<ImportJob> _jobs=[];
  List<VideoAudioTrack> _audioTracks=[];
  String? _library,_cursor,_jobCursor,_error,_importError,_status;
  bool _busy=false,_closed=false,_checking=false,_reporting=false,_consent=false;
  int _epoch=0;
  VideoPlayerController? _player;
  StagedMedia? _stage;
  PlaybackPlan? _plan;
  MediaItem? _playing;
  OfflineEntry? _offlinePlaying;
  Timer? _timer;
  final _url=TextEditingController();
  final _limit=TextEditingController(text:'256');
  final _hash=TextEditingController();
  ImportJob? _job;
  String? _submitKey,_submitBody;
  bool _live(int generation)=>mounted&&!_closed&&generation==_epoch;

  @override void initState(){
    super.initState();
    _client=MarbMediaClient(widget.context);
    _staging=widget.staging??MediaStageStore();
    WidgetsBinding.instance.addObserver(this);
    unawaited(_run((generation)async{
      await _loadLibraries(generation);
      await _loadImports(generation);
      await _refreshOffline(generation);
    }));
    _timer=Timer.periodic(const Duration(seconds:15),(_)=>unawaited(_tick()));
  }
  @override void didChangeAppLifecycleState(AppLifecycleState state){
    if(state==AppLifecycleState.paused||state==AppLifecycleState.detached||state==AppLifecycleState.hidden){
      ++_epoch;
      if(mounted)setState((){_busy=false;_status=null;});
      unawaited(_releasePlayer());
    }
  }
  @override void didUpdateWidget(covariant MarbMediaPage oldWidget){
    super.didUpdateWidget(oldWidget);
    // A replacement context requires a remount. Do not reuse an old transport.
    if(!identical(widget.context,oldWidget.context)){
      _closed=true;++_epoch;
      _libraries=[];_items=[];_jobs=[];_offline=[];_job=null;
      _error='The media session changed. Reopen this feature.';
      unawaited(_releasePlayer());
    }
  }
  Future<void> _run(Future<void> Function(int) work)async{
    if(_busy||!mounted||_closed)return;
    final generation=++_epoch;
    setState((){_busy=true;_error=null;_status=null;});
    try{await work(generation);}
    catch(_){if(_live(generation))setState(()=>_error='Operation failed. Check your connection, permissions, media format and available storage.');}
    finally{if(_live(generation))setState((){_busy=false;_status=null;});}
  }
  Future<void> _loadLibraries(int generation)async{
    try{
      final libraries=await _client.libraries();
      if(_live(generation))setState((){_libraries=libraries;_items=[];_library=null;_cursor=null;});
    }catch(_){if(_live(generation))setState(()=>_error='Media libraries unavailable. Check provider setup and access.');}
  }
  Future<void> _loadItems(String id,{bool more=false})=>_run((generation)async{
    final path=libraryPath(id)+(more&&_cursor!=null?'?cursor='+Uri.encodeQueryComponent(_cursor!):'');
    final page=object(await widget.context.api.get(path)),raw=page['items'];
    if(raw is! List||raw.length>100)throw const FormatException('Invalid library page');
    final items=raw.map((v)=>MediaItem.fromJson(object(v))).toList();
    final cursor=page['nextCursor']==null?null:reference(page['nextCursor']);
    if(_live(generation))setState((){
      _library=id;_items=more?[..._items,...items]:items;_cursor=cursor;
    });
  });

  Future<void> _releasePlayer()async{
    final player=_player,stage=_stage,offline=_offlinePlaying;
    _player=null;_stage=null;_plan=null;_playing=null;_offlinePlaying=null;_audioTracks=[];
    if(mounted&&!_closed)setState((){});
    try{await player?.dispose();}catch(_){}
    try{await stage?.close();}catch(_){}
    if(offline!=null){try{await widget.vault?.releasePlayback(offline.id);}catch(_){}}
  }
  Future<void> _report()async{
    final player=_player,plan=_plan,item=_playing;
    if(_reporting||player==null||plan==null||item==null||!player.value.isInitialized||!_client.available)return;
    _reporting=true;
    try{
      final raw=player.value.position.inMicroseconds*10;
      final ticks=min(raw,item.durationTicks??raw);
      if(ticks>=0)await _client.progress(plan.progressUrl,ticks);
    }finally{_reporting=false;}
  }
  Future<void> _tick()async{
    if(_checking||_closed||!mounted)return;
    _checking=true;
    try{
      final player=_player,item=_playing,offline=_offlinePlaying;
      if(player!=null&&item!=null){
        try{
          // Revalidate provider access while staged bytes are being played.
          // Any network/session/permission failure stops this online playback.
          await _client.details(item.id);
          if(identical(_player,player))await _report();
        }catch(_){
          if(identical(_player,player)){
            await _releasePlayer();
            if(mounted&&!_closed)setState(()=>_error='Playback stopped because current access could not be verified.');
          }
        }
      }else if(player!=null&&offline!=null&&!DateTime.now().toUtc().isBefore(offline.expiresAt)){
        if(identical(_player,player))await _releasePlayer();
        if(mounted&&!_closed)setState(()=>_error='Offline copy expired.');
      }
      final job=_job;
      if(!_busy&&job!=null&&['queued','running'].contains(job.state)){
        try{
          final updated=await _client.job(job.id);
          if(mounted&&!_closed&&_job?.id==updated.id)setState(()=>_recordJob(updated));
        }catch(_){}
      }
    }finally{_checking=false;}
  }
  Future<void> _play(MediaItem item)=>_run((generation)async{
    if(!_client.available)throw StateError('Paired transfer unavailable');
    try{await _report();}catch(_){}
    await _releasePlayer();
    if(!_live(generation))return;
    StagedMedia? stage;
    VideoPlayerController? player;
    try{
      final plan=await _client.play(item.id);
      if(plan.mode!='direct')throw StateError('Native pinned HLS is not available');
      if(!_live(generation))return;
      setState(()=>_status='Preparing private playback file…');
      var lastProgress=DateTime.fromMillisecondsSinceEpoch(0);
      stage=await _staging.stage(_client,plan.url,live:()=>_live(generation)&&_client.available,
        progress:(received,total){
          if(!_live(generation)||DateTime.now().difference(lastProgress)<const Duration(milliseconds:250))return;
          lastProgress=DateTime.now();
          setState(()=>_status='Preparing playback: '+(received/1048576).toStringAsFixed(1)+' MiB'+
            (total==null?'':' / '+(total/1048576).toStringAsFixed(1)+' MiB'));
        });
      if(!_live(generation))return;
      await _client.details(item.id);
      if(!_live(generation))return;
      player=VideoPlayerController.file(stage.file);
      await player.initialize().timeout(const Duration(seconds:35));
      if(!_live(generation))return;
      final resume=Duration(microseconds:item.resumeTicks~/10);
      if(resume>Duration.zero&&resume<player.value.duration)await player.seekTo(resume);
      final tracks=await _nativeTracks(player);
      if(!_live(generation))return;
      await player.play();
      if(!_live(generation))return;
      setState((){_player=player;_stage=stage;_plan=plan;_playing=item;_audioTracks=tracks;});
      player=null;stage=null;
    }finally{
      try{await player?.dispose();}finally{await stage?.close();}
    }
  });
  static Future<List<VideoAudioTrack>> _nativeTracks(VideoPlayerController player)async{
    try{return player.isAudioTrackSupportAvailable()?await player.getAudioTracks():[];}catch(_){return [];}
  }
  Future<void> _selectAudio(String id)=>_run((generation)async{
    final player=_player;
    if(player==null||!_audioTracks.any((t)=>t.id==id))return;
    await player.selectAudioTrack(id);
    final tracks=await _nativeTracks(player);
    if(_live(generation)&&identical(player,_player))setState(()=>_audioTracks=tracks);
  });
  Future<void> _subtitle(Json? track)=>_run((generation)async{
    final player=_player;
    if(player==null)return;
    if(track==null){await player.setClosedCaptionFile(null);return;}
    final text=await _client.subtitle(streamPath(track['subtitleUrl']));
    if(_live(generation)&&identical(player,_player))await player.setClosedCaptionFile(Future.value(WebVTTCaptionFile(text)));
  });
  Future<void> _closePlayer()=>_run((_)async{
    try{await _report();}catch(_){}
    await _releasePlayer();
  });

  Future<void> _refreshOffline(int generation)async{
    final vault=widget.vault;if(vault==null)return;
    try{
      final entries=await vault.list();
      if(_live(generation))setState(()=>_offline=entries);
    }catch(_){if(_live(generation))setState(()=>_error='Protected offline storage unavailable.');}
  }
  Future<void> _save(MediaItem item)=>_run((generation)async{
    final vault=widget.vault;if(vault==null||!_client.available)return;
    await vault.saveFrom(title:item.name,mime:item.type=='Audio'?'audio':'video',produce:(write)async{
      await _client.bytes(itemPath(item.id)+'/download',maxBytes:vault.maxEntryBytes,onHeaders:(_){
        if(!_live(generation))throw StateError('Download cancelled');
      },onChunk:(chunk)async{
        if(!_live(generation))throw StateError('Download cancelled');
        await write(chunk);
      });
      if(!_live(generation))throw StateError('Download cancelled');
    });
    await _refreshOffline(generation);
  });
  Future<void> _playOffline(OfflineEntry entry)=>_run((generation)async{
    final vault=widget.vault;if(vault==null)return;
    try{await _report();}catch(_){}
    await _releasePlayer();
    if(!_live(generation))return;
    VideoPlayerController? player;bool acquired=false;
    try{
      final file=await vault.open(entry.id);acquired=true;
      if(!_live(generation))return;
      player=VideoPlayerController.file(file);
      await player.initialize().timeout(const Duration(seconds:35));
      final tracks=await _nativeTracks(player);
      if(!_live(generation))return;
      await player.play();
      if(!_live(generation))return;
      setState((){_player=player;_offlinePlaying=entry;_audioTracks=tracks;});
      player=null;acquired=false;
    }finally{
      try{await player?.dispose();}finally{if(acquired)await vault.releasePlayback(entry.id);}
    }
  });

  Future<void> _loadImports(int generation,{bool more=false})async{
    try{
      final page=await _client.imports(cursor:more?_jobCursor:null);
      if(!_live(generation))return;
      final combined={for(final j in (more?_jobs:<ImportJob>[]))j.id:j,for(final j in page.items)j.id:j};
      setState((){_jobs=combined.values.toList();_jobCursor=page.cursor;_importError=null;});
    }catch(_){if(_live(generation))setState(()=>_importError='Import history unavailable.');}
  }
  void _recordJob(ImportJob job){
    _job=job;
    _jobs=[job,..._jobs.where((j)=>j.id!=job.id)];
  }
  String _key(){
    final random=Random.secure();
    return List.generate(24,(_)=>random.nextInt(256).toRadixString(16).padLeft(2,'0')).join();
  }
  Future<void> _submit()=>_run((generation)async{
    if(!_client.available||!_consent)return;
    final url=_url.text.trim(),limit=int.tryParse(_limit.text.trim()),hash=_hash.text.trim().toLowerCase();
    final uri=Uri.tryParse(url);
    if(uri==null||uri.scheme!='https'||!uri.hasAuthority||uri.userInfo.isNotEmpty||uri.hasFragment||
      limit==null||limit<1||limit>8192||hash.isNotEmpty&&!RegExp(r'^[a-f0-9]{64}$').hasMatch(hash))throw const FormatException('Invalid import request');
    final body=<String,Object?>{'url':url,'maxBytes':limit*1024*1024,'format':'original','destination':'personal-media',
      'expectedSha256':hash.isEmpty?null:hash,'authorizedSource':true};
    final fingerprint=url+'\n'+limit.toString()+'\n'+hash;
    if(_submitBody!=fingerprint||_submitKey==null){_submitBody=fingerprint;_submitKey=_key();}
    final job=await _client.submit(body,_submitKey!);
    if(_live(generation))setState((){
      _recordJob(job);_submitKey=null;_submitBody=null;_url.clear();_hash.clear();_consent=false;
    });
  });
  Future<void> _refreshJob()=>_run((generation)async{
    final job=_job;if(job==null)return;
    final updated=await _client.job(job.id);
    if(_live(generation))setState(()=>_recordJob(updated));
  });
  Future<void> _cancelJob()=>_run((generation)async{
    final job=_job;if(job==null)return;
    final updated=await _client.cancel(job.id);
    if(_live(generation))setState(()=>_recordJob(updated));
  });
  Future<void> _saveImport()=>_run((generation)async{
    final job=_job,vault=widget.vault;
    if(job==null||job.state!='succeeded'||vault==null)return;
    final result=await _client.result(job.id);
    if(result.bytes>vault.maxEntryBytes)throw StateError('Offline cache limit reached');
    await vault.saveFrom(title:result.name,mime:result.mime,expectedSha256:result.sha256,expectedBytes:result.bytes,
      produce:(write)async{
        await _client.bytes(result.path,maxBytes:result.bytes,ifMatch:result.etag,onHeaders:(meta){
          if(!_live(generation)||meta.length!=result.bytes)throw const FormatException('Import receipt mismatch');
        },onChunk:(chunk)async{
          if(!_live(generation))throw StateError('Download cancelled');
          await write(chunk);
        });
        if(!_live(generation))throw StateError('Download cancelled');
      });
    await _refreshOffline(generation);
  });
  @override void dispose(){
    _closed=true;++_epoch;_timer?.cancel();WidgetsBinding.instance.removeObserver(this);
    unawaited(_releasePlayer());_url.dispose();_limit.dispose();_hash.dispose();super.dispose();
  }
  @override Widget build(BuildContext context){
    final player=_player,plan=_plan,job=_job;
    final online=!_closed&&_client.available;
    return ListView(padding:const EdgeInsets.all(16),children:[
      Row(children:[Expanded(child:Text('Media',style:Theme.of(context).textTheme.headlineMedium)),
        IconButton(tooltip:'Refresh media and imports',onPressed:_busy||_closed?null:()=>_run((g)async{await _loadLibraries(g);await _loadImports(g);await _refreshOffline(g);}),icon:const Icon(Icons.refresh))]),
      if(_error!=null)Text(_error!,style:TextStyle(color:Theme.of(context).colorScheme.error)),
      if(_busy)const LinearProgressIndicator(),
      if(_status!=null)Text(_status!),
      if(!online)const Text('Paired media transfer unavailable.'),
      const Text('Direct playback prepares a private local file (up to 2 GiB) using the paired connection. Native HLS streaming is not yet enabled.'),
      if(player!=null)ValueListenableBuilder<VideoPlayerValue>(valueListenable:player,builder:(context,value,_)=>Column(children:[
        Text(_playing?.name??_offlinePlaying?.title??'Media'),
        if(value.isInitialized)AspectRatio(aspectRatio:value.aspectRatio>0?value.aspectRatio:16/9,child:VideoPlayer(player)),
        if(value.caption.text.isNotEmpty)Text(value.caption.text,textAlign:TextAlign.center),
        if(value.hasError)const Text('Native decoder could not play this file.'),
        VideoProgressIndicator(player,allowScrubbing:true),
        Row(mainAxisAlignment:MainAxisAlignment.center,children:[
          IconButton(tooltip:value.isPlaying?'Pause':'Play',icon:Icon(value.isPlaying?Icons.pause:Icons.play_arrow),onPressed:()async{
            try{if(value.isPlaying){await player.pause();await _report();}else{await player.play();}}catch(_){}
          }),
          Text(value.position.inSeconds.toString()+' s / '+value.duration.inSeconds.toString()+' s'),
          IconButton(tooltip:'Close playback',icon:const Icon(Icons.close),onPressed:_busy?null:_closePlayer),
        ]),
        if(_audioTracks.isNotEmpty)Wrap(children:[for(final track in _audioTracks)
          ChoiceChip(label:Text(track.label??track.language??track.codec??'Audio track'),selected:track.isSelected,
            onSelected:_busy?null:(_)=>_selectAudio(track.id))]),
        if(plan!=null&&plan.tracks.any((t)=>t['subtitleUrl']!=null))Wrap(children:[
          TextButton(onPressed:_busy?null:()=>_subtitle(null),child:const Text('Subtitles off')),
          for(final track in plan.tracks.where((t)=>t['subtitleUrl']!=null))
            TextButton(onPressed:_busy?null:()=>_subtitle(track),child:Text(track['name']?.toString()??track['language']?.toString()??'Subtitle')),
        ]),
      ])),
      Wrap(spacing:8,runSpacing:8,children:[for(final library in _libraries)
        ChoiceChip(label:Text(library.name+' · '+(library.scope=='PrivateUser'?'Private':'Household')),
          selected:library.id==_library,onSelected:_busy?null:(_)=>_loadItems(library.id))]),
      if(_libraries.isEmpty&&!_busy)const Text('No accessible libraries.'),
      for(final item in _items)ListTile(title:Text(item.name),subtitle:Text(item.type+(item.resumeTicks>0?' · Resume available':'')),
        leading:Icon(item.type=='Audio'?Icons.music_note:Icons.movie),
        onTap:_busy||!online?null:()=>_play(item),
        trailing:IconButton(tooltip:'Save protected offline copy',icon:const Icon(Icons.download),onPressed:_busy||!online||widget.vault==null?null:()=>_save(item))),
      if(_cursor!=null&&_library!=null)TextButton(onPressed:_busy?null:()=>_loadItems(_library!,more:true),child:const Text('Load more media')),
      const Divider(),Text('Protected offline copies',style:Theme.of(context).textTheme.titleLarge),
      if(widget.vault==null)const Text('Persistent offline storage requires the shell’s protected per-account key and directory.'),
      for(final entry in _offline)ListTile(title:Text(entry.title),subtitle:Text('Expires '+entry.expiresAt.toLocal().toString()),onTap:_busy?null:()=>_playOffline(entry),
        trailing:IconButton(tooltip:'Remove offline copy',icon:const Icon(Icons.delete_outline),onPressed:_busy||_offlinePlaying?.id==entry.id?null:()=>_run((g)async{await widget.vault!.remove(entry.id);await _refreshOffline(g);}))),
      const Divider(),Text('URL imports',style:Theme.of(context).textTheme.titleLarge),
      const Text('Authorized public media file · Original format · Personal media destination'),
      TextField(controller:_url,enabled:online&&!_busy,keyboardType:TextInputType.url,decoration:const InputDecoration(labelText:'HTTPS media URL')),
      TextField(controller:_limit,enabled:online&&!_busy,keyboardType:TextInputType.number,decoration:const InputDecoration(labelText:'Maximum MiB')),
      TextField(controller:_hash,enabled:online&&!_busy,decoration:const InputDecoration(labelText:'Expected SHA-256 (optional)')),
      CheckboxListTile(value:_consent,onChanged:online&&!_busy?(value)=>setState(()=>_consent=value??false):null,title:const Text('I am authorized to download this source.')),
      FilledButton(onPressed:online&&!_busy&&_consent?_submit:null,child:const Text('Import original')),
      if(_importError!=null)Text(_importError!),
      Row(children:[const Expanded(child:Text('Import history')),TextButton(onPressed:_busy?null:()=>_run(_loadImports),child:const Text('Refresh'))]),
      for(final entry in _jobs)ListTile(selected:entry.id==job?.id,title:Text('Import '+entry.id.substring(0,8)),subtitle:Text(entry.state),
        onTap:_busy?null:()=>setState(()=>_job=entry)),
      if(_jobCursor!=null)TextButton(onPressed:_busy?null:()=>_run((g)=>_loadImports(g,more:true)),child:const Text('More imports')),
      if(job!=null)...[
        Text('Selected import: '+job.state),
        if(job.progress!=null)LinearProgressIndicator(value:job.progress),
        if(job.error!=null)Text(job.error!),
        Wrap(children:[
          TextButton(onPressed:_busy?null:_refreshJob,child:const Text('Refresh status')),
          if(['queued','running'].contains(job.state))TextButton(onPressed:_busy||!online?null:_cancelJob,child:const Text('Cancel')),
          if(job.state=='succeeded')TextButton(onPressed:_busy||!online||widget.vault==null?null:_saveImport,child:const Text('Save verified offline copy')),
          if(['failed','cancelled'].contains(job.state))const Text('Retry by submitting the authorized source again.'),
        ])
      ],
    ]);
  }
}
