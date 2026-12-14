import 'dart:async';
import 'package:flutter/material.dart';
import 'connection.dart' as net;

/// Optional session-scoped status panel for the shell. Owns only its dedicated
/// diagnostic transport; feature transfers are not interrupted by checking.
/// Caller must remove it on logout, pass updated trust/token on session change,
/// and supply OS interface-change notifications where supported.
class MarbConnectionDiagnostics extends StatefulWidget {
  final net.ServerTrust trust;
  final String bearer;
  final Stream<void>? interfaceChanges;
  const MarbConnectionDiagnostics({super.key, required this.trust,
    required this.bearer, this.interfaceChanges});

  @override
  State<MarbConnectionDiagnostics> createState() => _DiagnosticsState();
}

class _DiagnosticsState extends State<MarbConnectionDiagnostics> with WidgetsBindingObserver {
  net.PinnedTransport? _transport;
  StreamSubscription<void>? _interfaceSubscription;
  net.ConnectionInspection? _inspection;
  bool _busy = false;
  bool _foreground = true;
  int _generation = 0;
  Timer? _debounce;

  @override void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    final lifecycle = WidgetsBinding.instance.lifecycleState;
    _foreground = lifecycle == null || lifecycle == AppLifecycleState.resumed;
    _subscribe();
  }

  void _subscribe() {
    unawaited(_interfaceSubscription?.cancel());
    _interfaceSubscription = widget.interfaceChanges?.listen((_) {
      if (!mounted || !_foreground) return;
      _invalidate();
      _debounce?.cancel();
      _debounce = Timer(const Duration(milliseconds: 350), _check);
    }, onError: (Object _, StackTrace __) {});
  }

  @override void didUpdateWidget(covariant MarbConnectionDiagnostics oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.interfaceChanges != widget.interfaceChanges) _subscribe();
    if (oldWidget.trust.serverId != widget.trust.serverId ||
        oldWidget.trust.origin != widget.trust.origin ||
        oldWidget.trust.fingerprint != widget.trust.fingerprint ||
        oldWidget.bearer != widget.bearer) {
      _invalidate();
    }
  }

  void _invalidate() {
    ++_generation;
    _debounce?.cancel();
    _transport?.close();
    _transport = null;
    if (mounted) setState(() {
      _busy = false;
      _inspection = null;
    });
  }

  @override void didChangeAppLifecycleState(AppLifecycleState state) {
    _foreground = state == AppLifecycleState.resumed;
    // Do not retain stale identity/connection details after backgrounding.
    _invalidate();
  }

  Future<void> _check() async {
    if (!mounted || _busy || !_foreground) return;
    final generation = ++_generation;
    final transport = net.PinnedTransport(widget.trust);
    _transport = transport;
    setState(() { _busy = true; _inspection = null; });
    net.ConnectionInspection result;
    try {
      result = await transport.inspectConnection(widget.bearer);
    } on Exception {
      result = const net.ConnectionInspection(net.ConnectionState.unavailable);
    } finally {
      transport.close();
    }
    if (!mounted || generation != _generation || !_foreground) return;
    _transport = null;
    setState(() { _busy = false; _inspection = result; });
  }

  @override void dispose() {
    ++_generation;
    _debounce?.cancel();
    _transport?.close();
    unawaited(_interfaceSubscription?.cancel());
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  String _status(net.ConnectionState state) => switch (state) {
    net.ConnectionState.online => 'Trusted server reachable',
    net.ConnectionState.offline => 'Server unreachable',
    net.ConnectionState.trustMismatch => 'Server trust mismatch',
    net.ConnectionState.authorizationRequired => 'Session expired or access denied',
    net.ConnectionState.unavailable => 'Connection information unavailable',
  };
  String _path(net.NetworkPathKind kind) => switch (kind) {
    net.NetworkPathKind.direct => 'Direct tailnet connection observed',
    net.NetworkPathKind.derpRelay => 'Tailscale DERP relay observed',
    net.NetworkPathKind.peerRelay => 'Tailscale peer relay observed',
    net.NetworkPathKind.unknown => 'Path unknown',
  };

  @override Widget build(BuildContext context) {
    final inspection = _inspection;
    return Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
      OutlinedButton(onPressed: _busy || !_foreground ? null : _check,
        child: Text(_busy ? 'Checking network path…' : 'Check network path')),
      if (_busy) const LinearProgressIndicator(),
      if (inspection != null) Semantics(liveRegion: true, child: Column(
        crossAxisAlignment: CrossAxisAlignment.start, children: [
          Text(_status(inspection.state)),
          if (inspection.state == net.ConnectionState.online) ...[
            Text(inspection.path == null ? 'Path information unavailable' : _path(inspection.path!.path)),
            if (inspection.responseTime != null)
              Text('Gateway response: ${inspection.responseTime!.inMilliseconds} ms (includes TLS and processing)'),
            if (inspection.path != null)
              Text('Observed at ${inspection.path!.observedAt.toLocal()}'),
          ],
        ],
      )),
      const Text('Path can change; response time does not establish streaming bandwidth.'),
    ]);
  }
}
