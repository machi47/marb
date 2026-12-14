import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'client.dart';
import 'policy.dart';

/// Source features supply a canonical asset, verified context and persisted intent key.
/// A new policy requires a new intent key; after an ambiguous response, retry the SAME
/// request/key. Cancellation has its own persisted key. No automatic source deletion.
class CompressionAssetPanel extends StatefulWidget {
  const CompressionAssetPanel({super.key, required this.client, required this.request,
    required this.capabilities, required this.cancelKey, this.recoveredJobId,
    this.onJobAccepted});
  final CompressionClient client;
  final CompressionAdmissionRequest request;
  final CompressionCapabilities capabilities;
  final String cancelKey;
  final String? recoveredJobId;
  /// Persist the returned job ID with the source intent so process restart can resume status.
  final ValueChanged<String>? onJobAccepted;
  @override
  State<CompressionAssetPanel> createState() => _CompressionAssetPanelState();
}

class _CompressionAssetPanelState extends State<CompressionAssetPanel> {
  String? _jobId;
  MarbJob? _job;
  CompressionResult? _result;
  bool _busy = false, _keptOriginal = false;
  String? _error;
  int _generation = 0;

  @override
  void initState() {
    super.initState();
    _jobId = widget.recoveredJobId;
    if (_jobId != null) WidgetsBinding.instance.addPostFrameCallback((_) { if (mounted) _refresh(); });
  }
  @override
  void didUpdateWidget(covariant CompressionAssetPanel old) {
    super.didUpdateWidget(old);
    if (old.client.context.api != widget.client.context.api ||
        old.client.context.serverId != widget.client.context.serverId ||
        old.client.context.userId != widget.client.context.userId ||
        old.request.idempotencyKey != widget.request.idempotencyKey ||
        old.request.assetId != widget.request.assetId ||
        old.request.scopeId != widget.request.scopeId ||
        old.request.householdId != widget.request.householdId ||
        old.request.scope != widget.request.scope ||
        old.request.policy != widget.request.policy) {
      _generation++;
      _jobId = widget.recoveredJobId; _job = null; _result = null;
      _busy = false; _keptOriginal = false; _error = null;
      if (_jobId != null) WidgetsBinding.instance.addPostFrameCallback((_) { if (mounted) _refresh(); });
    }
  }

  Future<void> _run(Future<void> Function(int generation) action) async {
    if (_busy) return;
    final generation = _generation;
    setState(() { _busy = true; _error = null; });
    try {
      await action(generation);
    } catch (_) {
      if (mounted && generation == _generation) {
        setState(() => _error = 'The gateway could not verify this operation. Retry with the same intent key, or refresh the job.');
      }
    } finally {
      if (mounted && generation == _generation) setState(() => _busy = false);
    }
  }

  Future<void> _submit() => _run((generation) async {
    final admission = await widget.client.submit(widget.request, widget.capabilities);
    if (!mounted || generation != _generation) return;
    setState(() {
      _job = admission.job; _jobId = admission.job?.id;
      _keptOriginal = admission.job == null;
    });
    if (_jobId != null) widget.onJobAccepted?.call(_jobId!);
  });

  Future<void> _refresh() => _run((generation) async {
    final id = _jobId;
    if (id == null) return;
    final state = await widget.client.result(widget.request, id);
    if (!mounted || generation != _generation) return;
    setState(() { _job = state.job; _result = state.result; });
  });

  Future<void> _cancel() => _run((generation) async {
    final id = _jobId;
    if (id == null) return;
    final job = await widget.client.cancel(widget.request, id, widget.cancelKey);
    if (!mounted || generation != _generation) return;
    setState(() { _job = job; _result = null; });
  });

  @override
  Widget build(BuildContext context) {
    final state = _job?.state;
    final terminal = const ['succeeded', 'failed', 'cancelled'].contains(state);
    final error = widget.request.policy.validationError(widget.capabilities);
    final result = _result;
    return Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
      Text(widget.request.policy.mode.label, style: Theme.of(context).textTheme.titleMedium),
      const Text('Original retained. A derivative consumes extra storage.'),
      if (_jobId == null && !_keptOriginal)
        FilledButton(onPressed: !_busy && error == null && widget.client.canSubmit ? _submit : null,
          child: Text(widget.request.policy.mode == CompressionMode.preserveOriginal ? 'Keep original' : 'Request derivative')),
      if (!widget.client.canSubmit) const Text('Authenticated mutation transport unavailable.'),
      if (_jobId == null && error != null) Text(error),
      if (_keptOriginal) const Text('Original retained; no derivative job created.'),
      if (_jobId != null) ...[
        Text('Job: '+(state ?? 'status not verified')),
        if (_job?.progress != null) LinearProgressIndicator(value: _job!.progress!.toDouble()),
        if (state == 'succeeded' && result == null) const Text('Result not yet verified. Refresh before using it.'),
        if (state == 'failed') const Text('Compression failed; the original remains intact.'),
        if (state == 'cancelled') const Text('Compression cancelled; the original remains intact.'),
        if (result != null) ...[
          Text('Verified derivative: '+result.receipt.outputBytes.toString()+' bytes'),
          Text('Original: '+result.receipt.inputBytes.toString()+' bytes (retained)'),
          if (result.receipt.byteExact) const Text('Byte-exact restoration verified.'),
          if (result.receipt.pixelExact) const Text('Decoded pixels verified identical.'),
        ],
        Wrap(spacing: 8, children: [
          TextButton(onPressed: _busy ? null : _refresh, child: const Text('Refresh')),
          if (!terminal && widget.client.canSubmit)
            TextButton(onPressed: _busy ? null : _cancel, child: const Text('Request cancellation')),
        ]),
      ],
      if (_busy) const LinearProgressIndicator(),
      if (_error != null) Text(_error!, style: TextStyle(color: Theme.of(context).colorScheme.error)),
    ]);
  }
}
