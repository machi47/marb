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
class _PinnedGateway implements MarbJsonTransport {
  _PinnedGateway(this.transport);
  final net.PinnedTransport transport;
  @override Future<Object?> request(String method,String path,{Map<String,Object?>? body,String? bearer}) async {
    if(method!='GET'||body!=null)throw const MarbApiException(503,'This native transport does not yet expose authenticated mutations.');
    if(bearer==null)throw const MarbApiException(401,'A trusted session is required.');
    try{return await transport.getJson(path,bearer);}
    on net.ConnectionFailure catch(e){throw _connectionError(e);}
  }
  @override void close()=>transport.close();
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
  @override bool get supportsRemoteSignOut=>false;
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
    on FormatException{throw const MarbApiException(401,'Stored session expired or is invalid. Remove the account and pair again.');}
    if(session==null||!session.accessExpiresAt.isAfter(DateTime.now().toUtc())){
      throw const MarbApiException(401,'Stored access session expired. Native refresh is not connected yet; pair again.');
    }
    final api=MarbApi.withTransport(origin:trust.origin,
      transport:_PinnedGateway(net.PinnedTransport(trust)),bearer:session.accessToken);
    return ConnectedSession(account:account,householdId:session.householdId,api:api,accessExpiresAt:session.accessExpiresAt);
  });
  Future<void> _remove(TrustedAccount account)async{
    await _vault.forgetSession(account.serverId,account.userId);
    if(!(await _accounts()).any((item)=>item.serverId==account.serverId)){
      await _vault.forgetServer(account.serverId);
    }
  }
  @override Future<void> forget(TrustedAccount account)=>_serial(()=>_remove(account));
  @override Future<bool> signOut(TrustedAccount account)=>_serial(()async{
    // No public pinned POST at the pinned peer revision. Do not bypass TLS
    // verification or claim revocation; remove local credentials only.
    await _remove(account);return false;
  });
}
