import 'package:marb_api/marb_api.dart';

enum NetworkPath { direct,derpRelay,peerRelay,unknown }
class NetworkIdentityMismatch implements Exception {
  const NetworkIdentityMismatch();
}
class NetworkObservation {
  const NetworkObservation(this.path,this.observedAt);
  final NetworkPath path;
  final DateTime observedAt;
  factory NetworkObservation.decode(Object? raw){
    final v=jsonObject(raw);
    final path=switch(v['path']){
      'direct'=>NetworkPath.direct,'derp_relay'=>NetworkPath.derpRelay,
      'peer_relay'=>NetworkPath.peerRelay,'unknown'=>NetworkPath.unknown,
      _=>throw const FormatException('Invalid path observation'),
    };
    return NetworkObservation(path,wireTime(v['observedAt']));
  }
}
class NetworkStatus {
  const NetworkStatus(this.responseTime,this.observation,{this.pathDenied=false});
  final Duration responseTime;
  final NetworkObservation? observation;
  final bool pathDenied;
}
/// Lane 09 /network and /network/path contract, at 61e72f845ec12eb05198de16ba4288aec22dc94e.
/// Reuse the existing authenticated/pinned transport so that a 401 reaches the
/// shell's central invalidation handler. Never use an advertised origin as a
/// new destination, update a certificate pin, or expose a bearer to a widget.
Future<NetworkStatus> inspectNetwork(MarbFeatureContext context)async{
  final clock=Stopwatch()..start();
  final v=jsonObject(await context.api.get('/api/v1/network'));
  clock.stop();
  if(canonicalUuid(v['serverId'])!=canonicalUuid(context.serverId)){
    throw const NetworkIdentityMismatch();
  }
  final origin=requiredString(v['origin']),fingerprint=requiredString(v['fingerprint']);
  if(origin.length>512||RegExp(r'[\x00-\x20\\]').hasMatch(origin)||
      !RegExp(r'^[a-fA-F0-9]{64}$').hasMatch(fingerprint)){
    throw const FormatException('Invalid network identity');
  }
  // This is informational. The actual HTTPS trust was already established by
  // the transport. A path change is not a permission to change the paired pin.
  gatewayOrigin(origin);
  NetworkObservation? observation;
  bool denied=false;
  try{
    observation=NetworkObservation.decode(await context.api.get('/api/v1/network/path'));
  }on MarbApiException catch(e){
    if(e.status==401)rethrow;
    denied=e.status==403;
  }on FormatException{
    // Optional diagnostic unavailable does not imply the server is offline.
  }
  return NetworkStatus(clock.elapsed,observation,pathDenied:denied);
}
