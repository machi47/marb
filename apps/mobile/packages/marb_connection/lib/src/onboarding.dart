import 'package:flutter/material.dart';
import 'package:mobile_scanner/mobile_scanner.dart';
import 'package:qr_flutter/qr_flutter.dart';
import 'connection.dart' as marb;
import 'discovery.dart';

/// Inviter supplies the server-generated payload; render locally only.
class MarbPairingQr extends StatelessWidget {
  final String payload;
  const MarbPairingQr({super.key, required this.payload});
  @override Widget build(BuildContext context) {
    try { marb.PairOffer.parse(payload); }
    on FormatException { return const Text('Pairing invitation expired or invalid.'); }
    return Semantics(label: 'One-time device pairing QR code. Do not share publicly.',
      child: QrImageView(data: payload, version: QrVersions.auto, size: 260,
        backgroundColor: Colors.white));
  }
}

class _ScanPage extends StatefulWidget {
  const _ScanPage();
  @override State<_ScanPage> createState() => _ScanPageState();
}
class _ScanPageState extends State<_ScanPage> {
  bool _returned = false;
  @override Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('Scan Marb pairing code')),
    body: MobileScanner(onDetect: (capture) {
      if (_returned || !mounted) return;
      for (final barcode in capture.barcodes) {
        final value = barcode.rawValue;
        if (value == null || value.length > 4096) continue;
        try { marb.PairOffer.parse(value); }
        on FormatException { continue; }
        _returned = true;
        Navigator.of(context).pop(value);
        return;
      }
    }),
  );
}

/// Shell remains router and secure-session owner; no silent trust decisions.
class MarbPairingOnboarding extends StatefulWidget {
  final Future<void> Function(marb.ServerTrust trust, marb.EnrolledSession session) onEnrolled;
  final LanDiscovery? discovery;
  const MarbPairingOnboarding({super.key, required this.onEnrolled, this.discovery});
  @override State<MarbPairingOnboarding> createState() => _OnboardingState();
}
class _OnboardingState extends State<MarbPairingOnboarding> {
  final _payload = TextEditingController(), _name = TextEditingController(), _manual = TextEditingController();
  marb.PairOffer? _offer;
  marb.PairClaim? _claim;
  marb.PairingClient? _client;
  bool _busy = false, _confirmed = false, _approved = false, _complete = false;
  String? _message;
  late final LanDiscovery _discovery = widget.discovery ?? LanDiscovery();
  List<Uri> _candidates = const [];
  @override void dispose() { _client?.transport.close(); _payload.dispose(); _name.dispose(); _manual.dispose(); super.dispose(); }
  void _reset() {
    _client?.transport.close(); _payload.clear(); _manual.clear(); _offer = null; _claim = null; _client = null;
    _confirmed = false; _approved = false; _candidates = const [];
  }
  void _parse(String payload) {
    try {
      final offer = marb.PairOffer.parse(payload.trim());
      setState(() {
        _reset(); _offer = offer;
        _client = marb.PairingClient(marb.PinnedTransport(offer.trust));
        _message = null;
      });
    } on FormatException {
      setState(() { _reset(); _message = 'Invalid or expired pairing invitation.'; });
    }
  }
  Future<void> _scan() async {
    final payload = await Navigator.of(context).push<String>(
      MaterialPageRoute(builder: (_) => const _ScanPage()));
    if (mounted && payload != null) _parse(payload);
  }
  Future<void> _run(Future<void> Function() action, {bool oneShot = false}) async {
    if (_busy) return;
    setState(() { _busy = true; _message = null; });
    try { await action(); }
    on Object {
      if (mounted) setState(() {
        if (oneShot) _reset();
        _message = oneShot
          ? 'Pairing could not be confirmed. Start a fresh invitation; if a device was created, revoke it on the inviter.'
          : 'Cannot check pairing status. Verify connection and expiry.';
      });
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }
  Future<void> _findLan() => _run(() async {
    final candidates = await _discovery.discover();
    if (!mounted) return;
    setState(() {
      _candidates = candidates;
      if (candidates.isEmpty) _message = 'No LAN hints found. Use the invitation address or enter an alternate address manually.';
    });
  });
  Future<void> _claimDevice() => _run(() async {
    if (_manual.text.trim().isNotEmpty) {
      final offer = _offer!.withConfirmedAddress(_manual.text.trim());
      _client?.transport.close();
      _offer = offer;
      _client = marb.PairingClient(marb.PinnedTransport(offer.trust));
    }
    final claim = await _client!.claim(_offer!, _name.text);
    if (mounted) setState(() => _claim = claim);
  }, oneShot: true);
  Future<void> _check() => _run(() async {
    final state = await _client!.poll(_claim!);
    if (!mounted) return;
    setState(() {
      _approved = state == 'approved';
      if (state == 'rejected') { _reset(); _message = 'Device was rejected.'; }
      else if (!_approved) { _message = 'Waiting for the inviter to approve the matching code.'; }
    });
  });
  Future<void> _redeem() => _run(() async {
    final trust = _offer!.trust;
    final session = await _client!.redeem(_claim!);
    if (!mounted) return;
    await widget.onEnrolled(trust, session);
    if (mounted) setState(() { _reset(); _complete = true; });
  }, oneShot: true);
  @override Widget build(BuildContext context) {
    final offer = _offer, claim = _claim;
    return ListView(padding: const EdgeInsets.all(16), children: [
      Text('Connect to your Marb server', style: Theme.of(context).textTheme.headlineSmall),
      if (_complete) const Text('Device enrolled.'),
      if (!_complete && offer == null) ...[
        const Text('Scan an invitation displayed by your trusted server or inviter. Never use an unsolicited QR.'),
        FilledButton(onPressed: _busy ? null : _scan, child: const Text('Scan QR')),
        TextField(controller: _payload, obscureText: true, autocorrect: false,
          enableSuggestions: false, decoration: const InputDecoration(labelText: 'Or paste private invitation JSON')),
        OutlinedButton(onPressed: _busy ? null : () => _parse(_payload.text), child: const Text('Review invitation')),
      ],
      if (!_complete && offer != null && claim == null) ...[
        Text('Server: ${offer.trust.origin}'),
        Text('Certificate SHA-256: ${offer.trust.fingerprint}'),
        CheckboxListTile(value: _confirmed, onChanged: _busy ? null : (value) => setState(() => _confirmed = value == true),
          title: const Text('I verified the server and fingerprint with my trusted inviter.')),
        TextField(controller: _manual, enabled: !_busy, autocorrect: false,
          decoration: const InputDecoration(labelText: 'Alternate trusted HTTPS address (optional)', helperText: 'The same server ID and certificate pin are required.')),
        OutlinedButton(onPressed: _busy ? null : _findLan, child: const Text('Find addresses on this LAN')),
        if (_candidates.isNotEmpty) ...[
          const Text('Unverified local addresses. Select only an address you recognize; the invitation certificate pin must still match.'),
          for (final candidate in _candidates)
            ListTile(title: Text(candidate.toString()), enabled: !_busy,
              onTap: _busy ? null : () => setState(() { _manual.text = candidate.toString(); })),
        ],
        TextField(controller: _name, enabled: !_busy, maxLength: 80, decoration: const InputDecoration(labelText: 'Device name')),
        FilledButton(onPressed: !_confirmed || _busy ? null : _claimDevice, child: const Text('Request device approval')),
      ],
      if (claim != null) ...[
        const Text('Compare this code on both devices before approving:'),
        Text(claim.comparisonCode, style: Theme.of(context).textTheme.headlineMedium),
        OutlinedButton(onPressed: _busy ? null : _check, child: const Text('Check approval')),
        FilledButton(onPressed: _approved && !_busy ? _redeem : null, child: const Text('Finish enrollment')),
      ],
      if (offer != null && !_complete)
        TextButton(onPressed: _busy ? null : () => setState(_reset), child: const Text('Cancel')),
      if (_busy) const LinearProgressIndicator(),
      if (_message != null) Text(_message!, semanticsLabel: _message),
    ]);
  }
}
