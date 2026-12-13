import 'dart:async';
import 'package:flutter/foundation.dart';
import 'package:marb_api/marb_api.dart';
import 'connection_port.dart';

enum ReadKind { idle,loading,ready,error }
class ReadState<T> {
  const ReadState.idle():kind=ReadKind.idle,data=null,error=null;
  const ReadState.loading():kind=ReadKind.loading,data=null,error=null;
  const ReadState.ready(this.data):kind=ReadKind.ready,error=null;
  const ReadState.error(this.error):kind=ReadKind.error,data=null;
  final ReadKind kind;
  final T? data;
  final String? error;
}
String safeMessage(Object error)=>error is MarbApiException?error.message:'The gateway or local device returned an unexpected response.';
class ShellController extends ChangeNotifier {
  ShellController(this.port);
  final ConnectionPort port;
  List<TrustedAccount> accounts=const [];
  TrustedAccount? selected;
  MarbServer? server;
  MarbUser? user;
  ReadState<MarbStorage> storage=const ReadState.idle();
  ReadState<List<MarbJob>> jobs=const ReadState.idle();
  ReadState<List<MarbUser>> users=const ReadState.idle();
  StorageScope scope=StorageScope.privateUser;
  String? cursor,notice,moreError;
  bool busy=false,moreBusy=false;
  MarbApi? _api;
  MarbFeatureContext? _featureContext;
  Timer? _expiry;
  int _epoch=0;
  bool _disposed=false;
  int get epoch=>_epoch;
  MarbFeatureContext? get context=>_featureContext;
  bool _current(int epoch)=>!_disposed&&epoch==_epoch;
  void _notify(){if(!_disposed)notifyListeners();}
  void _clear(){
    _epoch++;_expiry?.cancel();_expiry=null;
    _api?.close();_api=null;_featureContext=null;server=null;user=null;
    storage=const ReadState.idle();jobs=const ReadState.idle();users=const ReadState.idle();
    cursor=null;moreBusy=false;moreError=null;busy=false;
  }
  Future<void> initialize() async {
    final epoch=_epoch;
    try {
      final list=await port.accounts();
      if(!_current(epoch))return;
      if(list.map((a)=>a.key).toSet().length!=list.length)throw const FormatException('Duplicate trusted accounts');
      accounts=List.unmodifiable(list);_notify();
    }catch(e){if(_current(epoch)){notice=safeMessage(e);_notify();}}
  }
  Future<void> select(TrustedAccount account) async {
    if(!accounts.any((a)=>a.key==account.key&&a.origin==account.origin))return;
    selected=account;scope=StorageScope.privateUser;
    await refresh();
  }
  Future<void> changeScope(StorageScope value) async {
    if(scope==value||selected==null||busy)return;
    scope=value;await refresh();
  }
  void lock({bool retainSelection=false,String? message}){
    _clear();if(!retainSelection)selected=null;
    notice=message??'Local view locked. Stored trusted accounts are not revoked.';
    _notify();
  }
  Future<void> refresh() async {
    final account=selected;
    if(account==null||_disposed)return;
    _clear();final epoch=_epoch;
    busy=true;notice=null;storage=const ReadState.loading();jobs=const ReadState.loading();_notify();
    try{
      final connection=await port.open(account);
      if(!_current(epoch)){connection.api.close();return;}
      _api=connection.api;
      connection.api.onAuthorizationLost((){
        if(_current(epoch))lock(retainSelection:true,message:'Session ended. Reconnect or pair again.');
      });
      final expires=connection.accessExpiresAt;
      if(expires!=null){
        final remaining=expires.difference(DateTime.now());
        if(remaining<=Duration.zero)throw const MarbApiException(401,'Session expired.');
        _expiry=Timer(remaining,(){if(_current(epoch))lock(retainSelection:true,message:'Session expired. Reconnect or pair again.');});
      }
      if(connection.account.key!=account.key||connection.account.origin!=account.origin||connection.api.origin!=gatewayOrigin(account.origin.toString()))throw const FormatException('Connection identity mismatch');
      // Two independent identity reads; expose nothing until both are verified.
      final verified=await Future.wait<Object>([connection.api.me(),connection.api.server()],eagerError:true);
      if(!_current(epoch))return;
      final verifiedUser=verified[0] as MarbUser,verifiedServer=verified[1] as MarbServer;
      if(verifiedUser.disabled||verifiedUser.userId!=account.userId||verifiedUser.householdId!=connection.householdId)throw const MarbApiException(401,'Account validation failed.');
      if(canonicalUuid(verifiedServer.id)!=account.serverId)throw const MarbApiException(0,'Server identity mismatch. Verify the server and pair again.');
      server=verifiedServer;user=verifiedUser;
      _featureContext=MarbFeatureContext(api:connection.api,serverId:verifiedServer.id,userId:verifiedUser.userId);
      users=verifiedUser.role=='admin'?const ReadState.loading():const ReadState.idle();
      _notify();
      Future<void> load<T>(Future<T> request,void Function(T) success,void Function(String) failure) async{
        try{final value=await request;if(_current(epoch)){success(value);_notify();}}
        catch(e){
          if(!_current(epoch))return;
          if(e is MarbApiException&&e.status==401){_clear();notice='Session ended. Select a trusted account or pair again.';_notify();return;}
          failure(safeMessage(e));_notify();
        }
      }
      await Future.wait([
        load(connection.api.storage(scope,verifiedUser),(value)=>storage=ReadState.ready(value),(error)=>storage=ReadState.error(error)),
        load(connection.api.jobs(scope),(page){jobs=ReadState.ready(page.items);cursor=page.nextCursor;},(error)=>jobs=ReadState.error(error)),
        if(verifiedUser.role=='admin')load(connection.api.users(verifiedUser),(value)=>users=ReadState.ready(value),(error)=>users=ReadState.error(error)),
      ]);
    }catch(e){
      if(_current(epoch)){_clear();notice=safeMessage(e);_notify();}
    }finally{if(_current(epoch)){busy=false;_notify();}}
  }
  Future<void> loadMore() async{
    final api=_api,next=cursor,previous=jobs.data,epoch=_epoch;
    if(api==null||next==null||previous==null||moreBusy)return;
    moreBusy=true;moreError=null;_notify();
    try{
      final page=await api.jobs(scope,cursor:next);
      if(!_current(epoch))return;
      if(page.nextCursor==next)throw const FormatException('Repeated cursor');
      final result={for(final j in previous)j.id:j};
      for(final j in page.items){result[j.id]=j;}
      jobs=ReadState.ready(List.unmodifiable(result.values));cursor=page.nextCursor;
    }catch(e){
      if(_current(epoch)){
        if(e is MarbApiException&&e.status==401){_clear();notice='Session ended. Select a trusted account or pair again.';_notify();return;}
        moreError=safeMessage(e);
      }
    }finally{if(_current(epoch)){moreBusy=false;_notify();}}
  }
  Future<void> enrolled(TrustedAccount account) async {
    await initialize();
    if(!_disposed)await select(account);
  }
  Future<void> signOut(TrustedAccount account,{bool localOnly=false}) async{
    if(busy||_disposed)return;
    if(selected?.key==account.key){_clear();selected=null;}
    final epoch=_epoch;busy=true;notice=null;_notify();
    try{
      final revoked=localOnly?false:await port.signOut(account);
      if(localOnly)await port.forget(account);
      if(!_current(epoch))return;
      accounts=List.unmodifiable(await port.accounts());
      if(!_current(epoch))return;
      notice=localOnly?'Trusted account removed locally. Server session was not revoked.':revoked?'Server confirmed sign-out.':'Local credentials removed. Server revocation could not be confirmed.';
    }catch(e){if(_current(epoch))notice='Account removal could not be confirmed. '+safeMessage(e);}
    finally{if(_current(epoch)){busy=false;_notify();}}
  }
  @override void dispose(){_clear();_disposed=true;port.cancelPairing();super.dispose();}
}
