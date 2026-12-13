import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/services.dart';
import 'package:crypto/crypto.dart';
import 'package:marb_api/marb_api.dart';
import 'package:photo_manager/photo_manager.dart';
import 'package:sqflite/sqflite.dart';
import 'package:uuid/uuid.dart';
import 'package:workmanager/workmanager.dart';
import 'gateway.dart';
import 'platform.dart';

const _permission = PermissionRequestOption(
  androidPermission:AndroidPermission(type:RequestType.common,mediaLocation:true));
const _uuid=Uuid();
String _scope(MarbFeatureContext c)=>sha256.convert(utf8.encode('${c.serverId}\u0000${c.userId}')).toString();
String _revision(AssetEntity a)=>'original-v3:${a.modifiedDateSecond ?? 0}:${a.createDateSecond ?? 0}:${a.width}:${a.height}:${a.duration}:${a.subtype}';
int _now()=>DateTime.now().millisecondsSinceEpoch;
class BackupBlocked implements Exception {
  const BackupBlocked(this.reason);
  final String reason;
}
class BackupPaused implements Exception { const BackupPaused(); }
class BackupProgress {
  const BackupProgress(this.localId,this.offset,this.size);
  final String localId;
  final int offset,size;
}
class PhotoQueue {
  PhotoQueue._(this.db,this.scopeKey);
  final Database db;
  final String scopeKey;
  /// protectedDirectory must be app-private and excluded from OS cloud backup by shell.
  /// Database stores local asset IDs, digests and receipts, never credentials or original bytes.
  static Future<PhotoQueue> open(MarbFeatureContext context,Directory protectedDirectory) async {
    await protectedDirectory.create(recursive:true);
    final scope=_scope(context);
    final db=await openDatabase('${protectedDirectory.path}/marb-photo-$scope.sqlite',version:3,singleInstance:false,
      onUpgrade:(d,oldVersion,newVersion)async {
        if(oldVersion<2){
          for(final column in ['motion_key TEXT','motion_upload TEXT','motion_hash TEXT','motion_size INTEGER','motion_offset INTEGER NOT NULL DEFAULT 0','motion_remote TEXT']){
            await d.execute('ALTER TABLE queue ADD COLUMN $column');
          }
          await d.rawUpdate("UPDATE queue SET state='pending',next=0,tries=0,error=NULL WHERE state='blocked' AND error='Paired Live Photo is not supported yet.'");
        }
        if(oldVersion<3){
          await d.execute('ALTER TABLE selected ADD COLUMN generation INTEGER NOT NULL DEFAULT 1');
          await d.execute('ALTER TABLE selected ADD COLUMN completed_generation INTEGER NOT NULL DEFAULT 0');
          await d.execute('ALTER TABLE membership ADD COLUMN seen_generation INTEGER NOT NULL DEFAULT 0');
          await d.rawUpdate('UPDATE selected SET page=0');
          await d.rawUpdate("UPDATE queue SET state='legacy_review',lease=NULL,lease_until=NULL");
        }
      },
      onConfigure:(d)=>d.execute('PRAGMA foreign_keys=ON'),
      onCreate:(d,_) async {
        await d.execute('CREATE TABLE selected (album TEXT PRIMARY KEY, page INTEGER NOT NULL DEFAULT 0, generation INTEGER NOT NULL DEFAULT 1, completed_generation INTEGER NOT NULL DEFAULT 0)');
        await d.execute('CREATE TABLE queue (local TEXT NOT NULL, revision TEXT NOT NULL, key TEXT NOT NULL UNIQUE, state TEXT NOT NULL, tries INTEGER NOT NULL DEFAULT 0, next INTEGER NOT NULL DEFAULT 0, lease TEXT, lease_until INTEGER, upload TEXT, hash TEXT, size INTEGER, offset INTEGER NOT NULL DEFAULT 0, remote TEXT, error TEXT, motion_key TEXT, motion_upload TEXT, motion_hash TEXT, motion_size INTEGER, motion_offset INTEGER NOT NULL DEFAULT 0, motion_remote TEXT, PRIMARY KEY(local,revision))');
        await d.execute('CREATE TABLE membership (local TEXT NOT NULL, revision TEXT NOT NULL, album TEXT NOT NULL, seen_generation INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(local,revision,album), FOREIGN KEY(local,revision) REFERENCES queue(local,revision) ON DELETE CASCADE, FOREIGN KEY(album) REFERENCES selected(album) ON DELETE CASCADE)');
        await d.execute('CREATE INDEX queue_pending ON queue(state,next,lease_until)');
      });
    return PhotoQueue._(db,scope);
  }
  Future<Set<String>> selected() async =>(await db.query('selected')).map((r)=>r['album'] as String).toSet();
  Future<void> select(Set<String> albums) async {
    await db.transaction((tx)async {
      final old=(await tx.query('selected')).map((r)=>r['album'] as String).toSet();
      for(final a in old.difference(albums)) { await tx.delete('selected',where:'album=?',whereArgs:[a]); }
      for(final a in albums.difference(old)) { await tx.insert('selected',{'album':a}); }
    });
  }
  Future<({int page,int generation})?> cursor(String album) async {
    final rows=await db.query('selected',where:'album=?',whereArgs:[album]);
    if(rows.isEmpty)return null;
    return (page:rows.single['page'] as int,generation:rows.single['generation'] as int);
  }
  Future<bool> discoverPage(String album,int page,int generation,List<AssetEntity> assets,bool end) async =>
    db.transaction((tx)async {
      final current=await tx.query('selected',where:'album=? AND page=? AND generation=?',whereArgs:[album,page,generation]);
      if(current.isEmpty)return false;
      for(final a in assets) {
        if(a.isTrashed || (a.type!=AssetType.image && a.type!=AssetType.video)) continue;
        final r=_revision(a);
        await tx.insert('queue',{'local':a.id,'revision':r,'key':_uuid.v4(),'state':'pending',if(a.isLivePhoto)'motion_key':_uuid.v4()},conflictAlgorithm:ConflictAlgorithm.ignore);
        await tx.insert('membership',{'local':a.id,'revision':r,'album':album,'seen_generation':generation},conflictAlgorithm:ConflictAlgorithm.ignore);
        await tx.update('membership',{'seen_generation':generation},where:'local=? AND revision=? AND album=?',whereArgs:[a.id,r,album]);
        await tx.rawUpdate("UPDATE queue SET state='pending',next=0,error=NULL WHERE local=? AND revision=? AND state='superseded'",[a.id,r]);
        await tx.rawUpdate("UPDATE queue SET state='superseded',lease=NULL,lease_until=NULL WHERE local=? AND revision<>? AND state IN ('pending','retry','blocked')",[a.id,r]);
      }
      if(end){
        await tx.delete('membership',where:'album=? AND seen_generation<>?',whereArgs:[album,generation]);
      }
      await tx.update('selected',end?{'page':0,'generation':generation+1,'completed_generation':generation}:{'page':page+1},
        where:'album=? AND page=? AND generation=?',whereArgs:[album,page,generation]);
      return true;
    });
  Future<Map<String,Object?>?> claim() async => db.transaction((tx)async {
    final now=_now();
    final rows=await tx.rawQuery("""SELECT q.* FROM queue q WHERE
      ((q.state IN ('pending','retry') AND q.next<=?) OR (q.state='running' AND q.lease_until<=?))
      AND EXISTS(SELECT 1 FROM membership m JOIN selected s ON s.album=m.album WHERE m.local=q.local AND m.revision=q.revision AND m.seen_generation>0 AND m.seen_generation>=s.completed_generation)
      ORDER BY q.next,q.local LIMIT 1""",[now,now]);
    if(rows.isEmpty)return null;
    final row=Map<String,Object?>.of(rows.single), lease=_uuid.v4();
    final changed=await tx.update('queue',{'state':'running','lease':lease,'lease_until':now+30*60*1000},
      where:'local=? AND revision=?',whereArgs:[row['local'],row['revision']]);
    if(changed!=1)throw StateError('Queue lease not acquired');
    row['lease']=lease;
    return row;
  });
  Future<void> update(Map<String,Object?> row,Map<String,Object?> values,{bool release=false}) async {
    final update=Map<String,Object?>.of(values);
    if(release){update['lease']=null;update['lease_until']=null;}
    else{update['lease_until']=_now()+30*60*1000;}
    final changed=await db.update('queue',update,where:"local=? AND revision=? AND state='running' AND lease=? AND lease_until>?",
      whereArgs:[row['local'],row['revision'],row['lease'],_now()]);
    if(changed!=1)throw const BackupPaused();
    row.addAll(values);
  }
  Future<Set<String>> memberFolders(Map<String,Object?> row)async =>
      (await db.rawQuery('SELECT m.album FROM membership m JOIN selected s ON s.album=m.album WHERE m.local=? AND m.revision=? AND m.seen_generation>0 AND m.seen_generation>=s.completed_generation',
        [row['local'],row['revision']])).map((r)=>r['album'] as String).toSet();
  Future<bool> stillSelected(Map<String,Object?> row) async =>(await memberFolders(row)).isNotEmpty;
  Future<Map<String,int>> counts() async {
    final rows=await db.rawQuery('SELECT state,COUNT(*) AS n FROM queue q WHERE EXISTS(SELECT 1 FROM membership m JOIN selected s ON s.album=m.album WHERE m.local=q.local AND m.revision=q.revision AND m.seen_generation>0 AND m.seen_generation>=s.completed_generation) GROUP BY state');
    return {for(final r in rows)r['state'] as String:r['n'] as int};
  }
  Future<void> retryBlocked()async {
    // Modified or unsupported originals require a new revision or explicit operator review.
    await db.rawUpdate("UPDATE queue SET state='retry',next=0,tries=0,error=NULL WHERE state='blocked' AND error IN ('Permission or source unavailable.','Session or permission required.','Original is no longer in a selected folder.','Insufficient device space for original snapshot.')");
  }
  Future<void> close()=>db.close();
}
class PhotoBackup {
  PhotoBackup(this.context,this.queue,this.api){
    if(queue.scopeKey!=_scope(context)||!identical(context.api,api.context.api)||
        context.serverId!=api.context.serverId||context.userId!=api.context.userId){
      throw ArgumentError('Photo backup session and queue scope differ');
    }
  }
  static Future<PhotoBackup> open(MarbFeatureContext context,PhotoTransferApi api,{Directory? protectedDirectory})async{
    final directory=protectedDirectory??await PhotoPlatform.androidQueueDirectory();
    final queue=await PhotoQueue.open(context,directory);
    try{return PhotoBackup(context,queue,api);}catch(_){await queue.close();rethrow;}
  }
  final MarbFeatureContext context;
  final PhotoQueue queue;
  final PhotoTransferApi api;
  final _platform=PhotoPlatform();
  bool _running=false,_stop=false,_closed=false;
  Completer<void>? _idle;
  void stop(){_stop=true;unawaited(_platform.cancel().catchError((_){}));}
  Future<void> close()async{
    if(_closed)return;
    _closed=true;stop();
    final idle=_idle;
    if(idle!=null)await idle.future;
    await queue.close();
  }
  Future<PermissionState> requestAccess()=>PhotoManager.requestPermissionExtend(requestOption:_permission);
  Future<List<AssetPathEntity>> folders()async {
    final state=await PhotoManager.getPermissionState(requestOption:_permission);
    if(!state.hasAccess||!await PhotoPlatform.hasOriginalAccess())throw const BackupBlocked('Permission or source unavailable.');
    return PhotoManager.getAssetPathList(type:RequestType.common);
  }
  Future<void> _requirePermission()async {
    if(_stop)throw const BackupPaused();
    final p=await PhotoManager.getPermissionState(requestOption:_permission);
    if(!p.hasAccess||!await PhotoPlatform.hasOriginalAccess())throw const BackupBlocked('Permission or source unavailable.');
  }
  /// Fair bounded page scans. A full sweep repeats from page 0 to catch library mutations.
  /// Previously discovered revisions are not rehashed; MediaStore timestamp granularity can miss same-second edits.
  Future<void> discover({int pagesPerAlbum=8,DateTime? deadline})async {
    if(pagesPerAlbum<1||pagesPerAlbum>100)throw ArgumentError('Invalid discovery budget');
    final selected=await queue.selected();
    for(final folder in await folders()) {
      if(!selected.contains(folder.id))continue;
      final cursor=await queue.cursor(folder.id);
      if(cursor==null||folder.albumType!=1)continue;
      var page=cursor.page;final generation=cursor.generation;
      for(var i=0;i<pagesPerAlbum;i++){
        if(deadline!=null&&DateTime.now().isAfter(deadline))return;
        await _requirePermission();
        final assets=await folder.getAssetListPaged(page:page,size:100);
        final end=assets.length<100;
        if(!await queue.discoverPage(folder.id,page,generation,assets,end))break;
        if(end)break;
        page++;
      }
    }
  }
  void _checkState(PhotoUploadState s,String digest,int size,{String? id}) {
    if(s.hash!=digest || s.size!=size || (id!=null && s.id!=id))
      throw const BackupBlocked('Gateway upload does not match this original.');
  }
  Future<String> _component(Map<String,Object?> row,AssetEntity asset,File original,String name,String mime,
      DateTime deadline,void Function(BackupProgress)? progress,{bool motion=false,int baseOffset=0,int? totalSize})async {
    void checkTime(){if(_stop||DateTime.now().isAfter(deadline))throw const BackupPaused();}
    final prefix=motion?'motion_':'';
    final size=await original.length();
    if(size<=0||size>10*1024*1024*1024)throw const BackupBlocked('Original is empty or exceeds supported size.');
    if(!(mime.startsWith('image/')||mime.startsWith('video/'))||name.isEmpty)
      throw const BackupBlocked('Unsupported original media type or filename.');
    checkTime();
    final digest=await sha256.bind(original.openRead().map((bytes){checkTime();return bytes;})).first;
    final hash=digest.toString();
    if(row['${prefix}hash']!=null&&(row['${prefix}hash']!=hash||row['${prefix}size']!=size))
      throw const BackupBlocked('Original changed; rescan before retry.');
    var key=(row['${prefix}key'] as String?)??_uuid.v4();
    await queue.update(row,{'${prefix}key':key,'${prefix}hash':hash,'${prefix}size':size});
    checkTime();await _requirePermission();
    if(!await queue.stillSelected(row))throw const BackupPaused();
    final metadata=<String,Object>{'name':name,'mimeType':mime,'size':size,'sha256':hash,
      'capturedAt':asset.createDateTime.toUtc().toIso8601String(),'modifiedAt':asset.modifiedDateTime.toUtc().toIso8601String()};
    var state=await api.start(key,metadata);
    _checkState(state,hash,size,id:row['${prefix}upload'] as String?);
    if(state.cancelled){
      if(row['${prefix}remote']!=null)throw const BackupBlocked('Gateway original identity changed.');
      key=_uuid.v4();
      await queue.update(row,{'${prefix}key':key,'${prefix}upload':null,'${prefix}offset':0});
      state=await api.start(key,metadata);
      _checkState(state,hash,size);
      if(state.cancelled)throw const MarbApiException(0,'Gateway stage was cancelled; retry later.');
    }
    await queue.update(row,{'${prefix}upload':state.id,'${prefix}offset':state.offset});
    if(!state.verified){
      final reader=await original.open(mode:FileMode.read);
      try{
        while(state.offset<size){
          checkTime();await _requirePermission();
          if(!await queue.stillSelected(row))throw const BackupPaused();
          final offset=state.offset;
          await reader.setPosition(offset);
          final remaining=size-offset;
          final data=await reader.read(remaining<PhotoTransferApi.chunkSize?remaining:PhotoTransferApi.chunkSize);
          if(data.isEmpty)throw const BackupBlocked('Original changed; rescan before retry.');
          PhotoUploadState next;
          try{next=await api.append(state.id,offset,data);}
          on MarbApiException catch(e){
            if(e.status!=409&&e.status!=0)rethrow;
            next=await api.status(state.id);
          }
          _checkState(next,hash,size,id:state.id);
          if(next.cancelled)throw const MarbApiException(0,'Gateway stage was cancelled; retry later.');
          if(next.offset<=offset)throw const MarbApiException(0,'Chunk was not acknowledged; retry later.');
          state=next;
          await queue.update(row,{'${prefix}offset':state.offset});
          progress?.call(BackupProgress(asset.id,baseOffset+state.offset,totalSize??size));
        }
      }finally{await reader.close();}
      checkTime();await _requirePermission();
      if(!await queue.stillSelected(row))throw const BackupPaused();
      await _requireCurrentMembership(row,asset,deadline);
      final expectedId=state.id;
      state=await api.complete(expectedId);
      _checkState(state,hash,size,id:expectedId);
    }
    if(!state.verified||state.assetId==null)throw const BackupBlocked('Gateway did not verify the original.');
    if(row['${prefix}remote']!=null&&row['${prefix}remote']!=state.assetId)
      throw const BackupBlocked('Gateway original identity changed.');
    await queue.update(row,{'${prefix}remote':state.assetId,'${prefix}offset':size});
    progress?.call(BackupProgress(asset.id,baseOffset+size,totalSize??size));
    return state.assetId!;
  }
  Future<void> _requireCurrentMembership(Map<String,Object?> row,AssetEntity old,DateTime deadline)async{
    await _requirePermission();
    final asset=await AssetEntity.fromId(old.id);
    if(asset==null||asset.isTrashed||_revision(asset)!=row['revision'])
      throw const BackupBlocked('Original changed; rescan before retry.');
    final members=await queue.memberFolders(row);
    String? bucket;
    if(Platform.isAndroid){
      try{bucket=await PhotoPlatform.androidSourceBucket(asset.id,video:asset.type==AssetType.video);}
      on PlatformException{throw const BackupBlocked('Permission or source unavailable.');}
    }
    for(final folder in await folders()){
      if(!members.contains(folder.id)||folder.albumType!=1)continue;
      if(folder.isAll)return;
      if(Platform.isAndroid){
        if(bucket==folder.id)return;
      }else{
        for(var page=0;page<1000;page++){
          if(_stop||DateTime.now().isAfter(deadline))throw const BackupPaused();
          final assets=await folder.getAssetListPaged(page:page,size:100);
          if(assets.any((a)=>a.id==asset.id&&!a.isTrashed))return;
          if(assets.length<100)break;
        }
      }
    }
    throw const BackupBlocked('Original is no longer in a selected folder.');
  }
  Future<void> _one(Map<String,Object?> row,DateTime deadline,void Function(BackupProgress)? progress)async {
    void checkTime(){if(_stop||DateTime.now().isAfter(deadline))throw const BackupPaused();}
    checkTime();await _requirePermission();
    if(!await queue.stillSelected(row))throw const BackupPaused();
    final asset=await AssetEntity.fromId(row['local'] as String);
    if(asset==null||asset.isTrashed)throw const BackupBlocked('Permission or source unavailable.');
    await _requireCurrentMembership(row,asset,deadline);
    AndroidOriginal? snapshot;
    try{
      File? original;String? mime;String name;
      if(Platform.isAndroid){
        try{
          snapshot=await _platform.export(asset.id,video:asset.type==AssetType.video,maxBytes:10*1024*1024*1024);
        }on PlatformException catch(e){
          if(_stop||e.code=='photo_cancelled')throw const BackupPaused();
          if(e.code=='photo_low_space')throw const BackupBlocked('Insufficient device space for original snapshot.');
          throw const BackupBlocked('Permission or source unavailable.');
        }
        if(asset.modifiedDateSecond!=null&&snapshot.modifiedSeconds!=asset.modifiedDateSecond)
          throw const BackupBlocked('Original changed; rescan before retry.');
        original=snapshot.file;mime=snapshot.mimeType;name=snapshot.name;
      }else if(Platform.isIOS){
        if(await asset.darwin.hasAdjustments)throw const BackupBlocked('Edited Apple media requires base-resource qualification.');
        original=await asset.originFile;mime=await asset.mimeTypeAsync;name=await asset.titleAsync;
      }else{
        throw const BackupBlocked('Original access is unsupported on this platform.');
      }
      if(original==null||mime==null||!(mime.startsWith('image/')||mime.startsWith('video/')))
        throw const BackupBlocked('Permission or source unavailable.');
      checkTime();await _requireCurrentMembership(row,asset,deadline);
      final stillSize=await original.length();
      String remote;
      if(asset.isLivePhoto){
        if(!Platform.isIOS||!mime.startsWith('image/'))throw const BackupBlocked('Unsupported paired media platform.');
        checkTime();
        final motionFile=await asset.originFileWithSubtype;
        final motionName=await asset.titleAsyncWithSubtype;
        if(motionFile==null||motionFile.path==original.path||motionName.isEmpty)
          throw const BackupBlocked('Permission or source unavailable.');
        final lower=motionName.toLowerCase();
        final motionMime=lower.endsWith('.mov')?'video/quicktime':lower.endsWith('.mp4')?'video/mp4':null;
        if(motionMime==null)throw const BackupBlocked('Unsupported paired video container.');
        final total=stillSize+await motionFile.length();
        remote=await _component(row,asset,original,name,mime,deadline,progress,totalSize:total);
        final motionRemote=await _component(row,asset,motionFile,motionName,motionMime,deadline,progress,
          motion:true,baseOffset:stillSize,totalSize:total);
        checkTime();await _requireCurrentMembership(row,asset,deadline);
        final linked=await api.linkMotion(remote,motionRemote);
        if(linked.id!=remote||linked.motionVideoAssetId!=motionRemote)
          throw const BackupBlocked('Gateway did not verify the paired original.');
      }else{
        remote=await _component(row,asset,original,name,mime,deadline,progress);
      }
      await queue.update(row,{'state':'verified','remote':remote,'offset':stillSize,'error':null},release:true);
    }finally{
      if(snapshot!=null){try{await _platform.release(snapshot.requestId);}catch(_){}}
    }
  }
  /// Returns real persisted state. No fake successful backup when session, provider or permission is missing.
  Future<Map<String,int>> run({Duration budget=const Duration(minutes:8),int maxAssets=30,
      void Function(BackupProgress)? onProgress,bool scan=true})async {
    if(_running||_closed)throw StateError('Backup is running or closed');
    if(budget<=Duration.zero||maxAssets<1||maxAssets>1000)throw ArgumentError('Invalid backup budget');
    _running=true;_stop=false;_idle=Completer<void>();
    final end=DateTime.now().add(budget);
    final timer=Timer(budget,stop);
    try{
      if(scan)await discover(pagesPerAlbum:4,deadline:end);
      for(var i=0;i<maxAssets&&!_stop&&DateTime.now().isBefore(end);i++){
        final row=await queue.claim();if(row==null)break;
        try{await _one(row,end,onProgress);}
        on BackupPaused{await queue.update(row,{'state':'retry','next':_now()},release:true);break;}
        on BackupBlocked catch(e){await queue.update(row,{'state':'blocked','error':e.reason},release:true);}
        on MarbApiException catch(e){
          if(e.status==401||e.status==403){
            await queue.update(row,{'state':'blocked','error':'Session or permission required.'},release:true);break;
          }
          if(e.status==400||e.status==413||e.status==409){
            await queue.update(row,{'state':'blocked','error':'Gateway rejected this transfer; review required.'},release:true);
          }else{
            await _retry(row);break;
          }
        }
        catch(_){await _retry(row);break;}
      }
      return await queue.counts();
    }finally{timer.cancel();_running=false;_idle?.complete();_idle=null;}
  }
  Future<void> _retry(Map<String,Object?> row)async{
    final tries=(row['tries'] as int)+1;
    final delay=30*(1<<(tries>7?7:tries));
    await queue.update(row,{'state':'retry','tries':tries,'next':_now()+delay*1000,
      'error':'Transfer interrupted or gateway unavailable.'},release:true);
  }
}
/// Shell initializes Workmanager callback once. Its headless handler obtains the currently
/// authorized session from secure storage, verifies server/user scope and invokes PhotoBackup.run.
/// Task payload contains only a scope digest; no credentials or media identifiers.
class PhotoBackgroundSchedule {
  static const task='marb.photos.backup';
  static String uniqueName(MarbFeatureContext context)=>'$task.${_scope(context)}';
  static Future<void> enableAndroid(MarbFeatureContext context,{bool wifiOnly=true})async {
    if(!Platform.isAndroid)throw UnsupportedError('iOS background upload requires separately qualified native scheduling.');
    await Workmanager().registerPeriodicTask(uniqueName(context),task,
      frequency:const Duration(minutes:15),inputData:{'scope':_scope(context)},
      constraints:Constraints(networkType:wifiOnly?NetworkType.unmetered:NetworkType.connected));
  }
  static Future<void> disable(MarbFeatureContext context)=>Workmanager().cancelByUniqueName(uniqueName(context));
  static Future<bool> runHeadless(String taskName,Map<String,dynamic>? input,PhotoBackup? backup)async {
    if(taskName!=task||backup==null||input?['scope']!=_scope(backup.context))return false;
    try{
      final counts=await backup.run(budget:const Duration(minutes:8));
      return (counts['retry']??0)==0;
    }catch(_){return false;}
  }
}
