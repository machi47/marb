import 'connection_port.dart';

// Standalone lane build: fail closed until lane 09's public pinned transport
// and scoped secure vault adapter are assembled. Never insert fake sessions.
ConnectionPort createConnectionPort()=>const UnavailableConnectionPort();
