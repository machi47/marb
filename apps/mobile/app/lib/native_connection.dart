import 'dart:async';
import 'package:flutter/widgets.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:marb_api/marb_api.dart';
import 'package:marb_connection/marb_connection.dart' as net;
import 'connection_port.dart';

MarbApiException _connectionError(net.ConnectionFailure error) {
  final message=switch(error.state){
    net.ConnectionState.trustMismatch=>'Server certificate does not match the trusted invitation. Verify the server before pairing again.',
    net.ConnectionState.authorizationRequired=>error.status==403?'The server denied this action.':'Session ended or is no longer authorized.',
    net.ConnectionState.offline=>'The trusted server could not be reached.',
    _=>'The trusted server did not complete the request.',
  };
  return MarbApiException(error.status??(error.state==net.ConnectionState.authorizationRequired?401:0),message);
}

/// The pinned delegate verifies TLS before sending each bearer. No CA-only
/// fallback, redirect, or secondary credential store is permitted.
class _PinnedGateway implements MarbTransferTransport,MarbNoContentTransport {
  _PinnedGateway(this.transport);
  final net.PinnedTransport transport;
  final Set<net.PinnedTransport> _extra={};
  bool _closed=false;
  int _operations=0;
  void _acquire(){
    if(_closed)throw const MarbApiException(0,'Session closed.');
    if(_operations>=8)throw const MarbApiException(429,'Too many active requests. Try again shortly.');
    _operations++;
  }
  void _release(){_operations--;}
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer}) async {
    if(bearer==null)throw const MarbApiException(401,'A trusted session is required.');
    return jsonRequest(method,path,bearer:bearer,body:body);
  }
  @override Future<Object?> jsonRequest(String method,String path,{required String bearer,Map<String,Object?>? body,
      String? idempotencyKey,Duration deadline=const Duration(seconds:30)})async{
    final delegate=net.PinnedTransport(transport.trust,timeout:deadline);
    _acquire();
    _extra.add(delegate);
    try{return await delegate.requestJson(method,path,bearer:bearer,body:body,idempotencyKey:idempotencyKey);}
    on net.ConnectionFailure catch(e){throw _connectionError(e);}
    finally{_extra.remove(delegate);delegate.close();_release();}
  }
  @override Future<void> requestNoContent(String method,String path,{required String bearer,
      Map<String,Object?>? body,String? idempotencyKey})async{
    _acquire();
    try{await transport.requestNoContent(method,path,bearer:bearer,body:body,idempotencyKey:idempotencyKey);}
    on net.ConnectionFailure catch(e){throw _connectionError(e);}
    finally{_release();}
  }
  @override Future<Object?> uploadChunk(String method,String path,{required String bearer,required int offset,
      required int length,required Stream<List<int>> source,String? idempotencyKey,
      Duration deadline=const Duration(minutes:2)})async{
    _acquire();
    try{return await transport.uploadChunk(method,path,bearer:bearer,offset:offset,length:length,source:source,
      idempotencyKey:idempotencyKey,deadline:deadline);}
    on net.ConnectionFailure catch(e){throw _connectionError(e);}
    finally{_release();}
  }
  MarbDownloadMetadata _metadata(net.DownloadMetadata m)=>MarbDownloadMetadata(m.status,m.length,m.contentType,m.etag,m.contentRange);
  @override Future<MarbDownloadReceipt> download(String path,{required String bearer,required int maxBytes,
      required FutureOr<void> Function(MarbDownloadMetadata) onHeaders,required FutureOr<void> Function(List<int>) onChunk,
      int? rangeStart,int? rangeEnd,String? ifMatch,Duration deadline=const Duration(minutes:2)})async{
    _acquire();
    try{
      final result=await transport.download(path,bearer:bearer,maxBytes:maxBytes,
        onHeaders:(m)=>onHeaders(_metadata(m)),onChunk:onChunk,rangeStart:rangeStart,
        rangeEnd:rangeEnd,ifMatch:ifMatch,deadline:deadline);
      return MarbDownloadReceipt(_metadata(result.metadata),result.bytes);
    }on net.ConnectionFailure catch(e){throw _connectionError(e);}
    finally{_release();}
  }
  @override void close(){
    _closed=true;transport.close();for(final delegate in _extra){delegate.close();}_extra.clear();
  }
}

/// One instance per app isolate. All durable credential changes and reads are
/// serialized; the networking vault separately serializes its trust-generation
/// records. Pending invitations are never persisted.
class NativeConnectionPort implements ConnectionPort,NativePairingView {
  NativeConnectionPort(this._storage):_vault=net.SecureServerVault(_storage);
  final FlutterSecureStorage _storage;
  final net.SecureServerVault _vault;
  Future<void> _tail=Future.value();
  int _pairEpoch=0;
  net.PinnedTransport? _pairTransport;
  net.PairOffer? _offer;
  net.PairClaim? _claim;
  Future<T> _serial<T>(Future<T> Function() fn){
    final result=_tail.then((_)=>fn());
    _tail=result.then<void>((_) {},onError:(Object _,StackTrace __){});
    return result;
  }
  @override bool get available=>true;
  @override bool get supportsRemoteSignOut=>true;
  void _checkPair(int epoch){
    if(epoch!=_pairEpoch)throw const MarbApiException(0,'Pairing was cancelled. Request a new invitation.');
  }
  @override void cancelPairing(){
    _pairEpoch++;_pairTransport?.close();_pairTransport=null;_offer=null;_claim=null;
  }
  TrustedAccount _account(net.ServerTrust trust,String userId)=>TrustedAccount(
    serverId:trust.serverId,userId:userId,origin:trust.origin,
    label:'${trust.origin.host} · ${userId.substring(0,8)}');
  Future<List<TrustedAccount>> _accounts() async {
    final trusts=await _vault.listTrusts();
    // Only enumerate keys; session contents remain validated by SecureServerVault.
    // Expired entries remain selectable for explicit removal.
    final keys=(await _storage.readAll()).keys.toSet();
    final results=<TrustedAccount>[];
    for(final trust in trusts){
      final prefix='marb.v1.session.${trust.serverId}.';
      for(final key in keys.where((k)=>k.startsWith(prefix))){
        final userId=canonicalUuid(key.substring(prefix.length));
        results.add(_account(trust,userId));
      }
    }
    results.sort((a,b)=>a.key.compareTo(b.key));
    return List.unmodifiable(results);
  }
  @override Future<List<TrustedAccount>> accounts()=>_serial(_accounts);

  @override Future<PairInvitation> inspect(String rawOffer)async{
    cancelPairing();
    final offer=net.PairOffer.parse(rawOffer);
    _offer=offer;
    return PairInvitation(origin:offer.trust.origin,fingerprint:offer.trust.fingerprint,
      expiresAt:offer.expiresAt,handle:offer);
  }
  @override Future<PairClaim> claim(PairInvitation invite,String deviceName)async{
    final offer=_offer,epoch=_pairEpoch;
    if(offer==null||!identical(invite.handle,offer))throw const MarbApiException(0,'Review a new invitation first.');
    // A claim may be consumed even if the response is lost. Never replay it.
    _offer=null;
    final transport=net.PinnedTransport(offer.trust);_pairTransport=transport;
    try{
      final claim=await net.PairingClient(transport).claim(offer,deviceName);
      _checkPair(epoch);_claim=claim;
      return PairClaim(code:claim.comparisonCode,expiresAt:claim.expiresAt,handle:claim);
    }on net.ConnectionFailure catch(e){cancelPairing();throw _connectionError(e);}
    catch(_){cancelPairing();rethrow;}
  }
  @override Future<PairApproval> poll(PairClaim claim)async{
    final current=_claim,transport=_pairTransport,epoch=_pairEpoch;
    if(current==null||transport==null||!identical(current,claim.handle))throw const MarbApiException(0,'Claim is no longer active.');
    try{
      final state=await net.PairingClient(transport).poll(current);_checkPair(epoch);
      return switch(state){'approved'=>PairApproval.approved,'rejected'=>PairApproval.rejected,_=>PairApproval.waiting};
    }on net.ConnectionFailure catch(e){throw _connectionError(e);}
  }
  @override Future<TrustedAccount> redeem(PairClaim claim)async{
    final current=_claim,transport=_pairTransport,epoch=_pairEpoch;
    if(current==null||transport==null||!identical(current,claim.handle))throw const MarbApiException(0,'Claim is no longer active.');
    _claim=null;
    try{
      final session=await net.PairingClient(transport).redeem(current);
      _checkPair(epoch);
      return await _persist(current.offer.trust,session,epoch);
    }on net.ConnectionFailure catch(e){throw _connectionError(e);}
    finally{if(epoch==_pairEpoch)cancelPairing();}
  }
  Future<TrustedAccount> _persist(net.ServerTrust trust,net.EnrolledSession session,int epoch)=>_serial(()async{
    _checkPair(epoch);
    final api=MarbApi.withTransport(origin:trust.origin,transport:_PinnedGateway(net.PinnedTransport(trust)),bearer:session.accessToken);
    try{
      final user=await api.me(),server=await api.server();
      _checkPair(epoch);
      if(user.disabled||user.userId!=session.userId||user.householdId!=session.householdId||canonicalUuid(server.id)!=trust.serverId){
        throw const MarbApiException(401,'The enrolled identity does not match the trusted server.');
      }
      // Refuse silent pin/origin replacement. Only explicit local removal of
      // existing trust permits a new certificate.
      await _vault.saveTrust(trust);_checkPair(epoch);
      await _vault.saveSession(trust,session);
      if(epoch!=_pairEpoch){
        await _remove(_account(trust,session.userId));
        _checkPair(epoch);
      }
      return _account(trust,session.userId);
    }finally{api.close();}
  });

  @override Widget enrollmentView(Future<void> Function(TrustedAccount) onEnrolled){
    cancelPairing();final epoch=_pairEpoch;
    return net.MarbPairingOnboarding(onEnrolled:(trust,session) async {
      final account=await _persist(trust,session,epoch);_checkPair(epoch);
      await onEnrolled(account);
    });
  }

  @override Future<ConnectedSession> open(TrustedAccount account)=>_serial(()async{
    final trust=await _vault.readTrust(account.serverId);
    if(trust==null||trust.origin!=account.origin)throw const MarbApiException(401,'Trusted server record is missing or changed. Pair again.');
    net.EnrolledSession? session;
    try{session=await _vault.readSession(trust,account.userId);}
    on FormatException{throw const MarbApiException(401,'Stored refresh session expired or is invalid. Remove the account and pair again.');}
    if(session==null)throw const MarbApiException(401,'Session unavailable or a previous rotation was interrupted. Pair again.');
    session=await _fresh(trust,session);
    final api=MarbApi.withTransport(origin:trust.origin,
      transport:_PinnedGateway(net.PinnedTransport(trust)),bearer:session.accessToken);
    return ConnectedSession(account:account,householdId:session.householdId,api:api,accessExpiresAt:session.accessExpiresAt);
  });
  Future<net.EnrolledSession> _fresh(net.ServerTrust trust,net.EnrolledSession previous)async{
    if(previous.accessExpiresAt.isAfter(DateTime.now().toUtc().add(const Duration(seconds:30))))return previous;
    final transport=net.PinnedTransport(trust);
    try{
      // Lane 09 persists a rotation tombstone before sending the token and
      // atomically writes the validated replacement. Never replay after error.
      return await _vault.refreshSession(trust,previous,transport);
    }on net.ConnectionFailure catch(e){throw _connectionError(e);}
    finally{transport.close();}
  }
  Future<void> _remove(TrustedAccount account)async{
    await _vault.forgetSession(account.serverId,account.userId);
    if(!(await _accounts()).any((item)=>item.serverId==account.serverId)){
      await _vault.forgetServer(account.serverId);
    }
  }
  @override Future<void> forget(TrustedAccount account)=>_serial(()=>_remove(account));
  @override Future<bool> signOut(TrustedAccount account)=>_serial(()async{
    // Lane 09's typed logout succeeds only on exact HTTP 204 with no content.
    // Local deletion must still complete when remote revocation is uncertain.
    var revoked=false;
    try{
      final trust=await _vault.readTrust(account.serverId);
      if(trust!=null&&trust.origin==account.origin){
        final prior=await _vault.readSession(trust,account.userId);
        if(prior!=null){
          final session=await _fresh(trust,prior),transport=net.PinnedTransport(trust);
          try{await transport.logout(session.accessToken);revoked=true;}
          finally{transport.close();}
        }
      }
    }catch(_){/* No remote success claim. Local removal must still complete. */}
    await _remove(account);return revoked;
  });
}
