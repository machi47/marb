import 'package:flutter/widgets.dart';
import 'package:marb_api/marb_api.dart';

class TrustedAccount {
  const TrustedAccount({required this.serverId,required this.userId,required this.origin,required this.label});
  final String serverId,userId,label;
  final Uri origin;
  String get key=>'$serverId:$userId';
}
class PairInvitation {
  const PairInvitation({required this.origin,required this.fingerprint,required this.expiresAt,required this.handle});
  final Uri origin;
  final String fingerprint;
  final DateTime expiresAt;
  final Object handle;
  @override String toString()=>'PairInvitation [redacted]';
}
class PairClaim {
  const PairClaim({required this.code,required this.expiresAt,required this.handle});
  final String code;
  final DateTime expiresAt;
  final Object handle;
  @override String toString()=>'PairClaim [redacted]';
}
enum PairApproval { waiting,approved,rejected }
class ConnectedSession {
  const ConnectedSession({required this.account,required this.householdId,required this.api,this.accessExpiresAt});
  final TrustedAccount account;
  final String householdId;
  final MarbApi api;
  final DateTime? accessExpiresAt;
}
/// The lane 09 bridge is the only implementation allowed to establish a paired
/// origin, save tokens in its scoped secure vault and open the pinned transport.
/// Port methods must cancel/fence stale operations, serialize vault mutations,
/// and never replay redeem or refresh after an uncertain result.
abstract interface class ConnectionPort {
  bool get available;
  Future<List<TrustedAccount>> accounts();
  Future<PairInvitation> inspect(String rawOffer);
  Future<PairClaim> claim(PairInvitation invite,String deviceName);
  Future<PairApproval> poll(PairClaim claim);
  Future<TrustedAccount> redeem(PairClaim claim);
  Future<ConnectedSession> open(TrustedAccount account);
  /// Remove local credentials even if the server cannot be reached. Return true
  /// only after an authenticated server 204. Throw if local deletion fails.
  Future<bool> signOut(TrustedAccount account);
  Future<void> forget(TrustedAccount account);
  void cancelPairing();
}
/// Optional native pairing presentation, provided by the networking module.
abstract interface class NativePairingView {
  Widget enrollmentView(Future<void> Function(TrustedAccount) onEnrolled);
  bool get supportsRemoteSignOut;
}
class UnavailableConnectionPort implements ConnectionPort {
  const UnavailableConnectionPort();
  @override bool get available=>false;
  Never _unavailable()=>throw const MarbApiException(503,'The trusted connection adapter is not included in this build.');
  @override Future<List<TrustedAccount>> accounts() async=>const [];
  @override Future<PairInvitation> inspect(String rawOffer) async=>_unavailable();
  @override Future<PairClaim> claim(PairInvitation invite,String deviceName) async=>_unavailable();
  @override Future<PairApproval> poll(PairClaim claim) async=>_unavailable();
  @override Future<TrustedAccount> redeem(PairClaim claim) async=>_unavailable();
  @override Future<ConnectedSession> open(TrustedAccount account) async=>_unavailable();
  @override Future<bool> signOut(TrustedAccount account) async=>_unavailable();
  @override Future<void> forget(TrustedAccount account) async=>_unavailable();
  @override void cancelPairing(){}
}
