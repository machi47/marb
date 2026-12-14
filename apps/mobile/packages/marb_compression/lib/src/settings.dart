import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart';
import 'policy.dart';

/// Gateway-backed settings. This page does not persist or submit a job.
/// A source feature may supply onPolicySelected to use the validated policy.
class MarbCompressionPage extends StatefulWidget {
  const MarbCompressionPage({super.key, required this.context, this.onPolicySelected});
  final MarbFeatureContext context;
  final ValueChanged<CompressionPolicy>? onPolicySelected;
  @override
  State<MarbCompressionPage> createState() => _MarbCompressionPageState();
}

class _MarbCompressionPageState extends State<MarbCompressionPage> {
  late Future<CompressionCapabilities> _request;
  int _generation = 0;
  @override
  void initState() {
    super.initState();
    _request = CompressionCapabilities.fetch(widget.context);
  }
  @override
  void didUpdateWidget(covariant MarbCompressionPage oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.context.api != widget.context.api ||
        oldWidget.context.serverId != widget.context.serverId ||
        oldWidget.context.userId != widget.context.userId) {
      _generation++;
      _request = CompressionCapabilities.fetch(widget.context);
    }
  }
  void _refresh() => setState(() {
    _generation++;
    _request = CompressionCapabilities.fetch(widget.context);
  });

  @override
  Widget build(BuildContext context) => FutureBuilder<CompressionCapabilities>(
    key: ValueKey(_generation), future: _request,
    builder: (context, snapshot) {
      if (snapshot.connectionState != ConnectionState.done) {
        return const Center(child: CircularProgressIndicator());
      }
      if (snapshot.hasError || !snapshot.hasData) {
        return Center(child: Column(mainAxisSize: MainAxisSize.min, children: [
          const Text('Compression capabilities are unavailable. No job has been submitted.'),
          TextButton(onPressed: _refresh, child: const Text('Retry')),
        ]));
      }
      return ListView(padding: const EdgeInsets.all(16), children: [
        const Text('Compression and acceleration', style: TextStyle(fontSize: 22, fontWeight: FontWeight.w600)),
        const SizedBox(height: 12),
        CompressionSettings(capabilities: snapshot.data!, onPolicySelected: widget.onPolicySelected),
        TextButton(onPressed: _refresh, child: const Text('Refresh capabilities')),
      ]);
    },
  );
}

class CompressionSettings extends StatefulWidget {
  const CompressionSettings({super.key, required this.capabilities, this.onPolicySelected});
  final CompressionCapabilities capabilities;
  final ValueChanged<CompressionPolicy>? onPolicySelected;
  @override
  State<CompressionSettings> createState() => _CompressionSettingsState();
}

class _CompressionSettingsState extends State<CompressionSettings> {
  CompressionMode _mode = CompressionMode.preserveOriginal;
  final _bytes = TextEditingController();
  final _crf = TextEditingController(text: '23');
  final _bitrate = TextEditingController(text: '2000');
  final _width = TextEditingController(text: '1280');
  final _height = TextEditingController(text: '720');
  bool _hardware = false;
  @override
  void initState() {
    super.initState();
    _bytes.text = widget.capabilities.maxOutputBytes.toString();
  }
  @override
  void dispose() {
    for (final controller in [_bytes, _crf, _bitrate, _width, _height]) { controller.dispose(); }
    super.dispose();
  }
  CompressionPolicy _policy() => CompressionPolicy(
    mode: _mode,
    maxOutputBytes: _mode == CompressionMode.preserveOriginal ? 0 : int.tryParse(_bytes.text) ?? -1,
    crf: _mode == CompressionMode.videoQuality || _mode == CompressionMode.videoDownscale ? int.tryParse(_crf.text) : null,
    bitrateKbps: _mode == CompressionMode.videoBitrate ? int.tryParse(_bitrate.text) : null,
    width: _mode == CompressionMode.videoDownscale ? int.tryParse(_width.text) : null,
    height: _mode == CompressionMode.videoDownscale ? int.tryParse(_height.text) : null,
    preferHardware: _mode == CompressionMode.videoBitrate && _hardware && widget.capabilities.hardwareAvailable,
  );
  Widget _number(String label, TextEditingController controller) => Padding(
    padding: const EdgeInsets.only(top: 12),
    child: TextField(controller: controller, keyboardType: TextInputType.number,
      decoration: InputDecoration(labelText: label, border: const OutlineInputBorder()),
      onChanged: (_) => setState(() {})),
  );
  @override
  Widget build(BuildContext context) {
    final caps = widget.capabilities;
    final policy = _policy();
    final error = policy.validationError(caps);
    final transforms = _mode != CompressionMode.preserveOriginal;
    return Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
      const Text('Originals are always retained. Derived files use additional storage. No automatic replacement or deletion.'),
      const SizedBox(height: 12),
      for (final capability in caps.modes)
        RadioListTile<CompressionMode>(
          value: capability.mode, groupValue: _mode,
          onChanged: capability.available ? (mode) => setState(() { _mode = mode!; _hardware = false; }) : null,
          title: Text(capability.mode.label),
          subtitle: Text(capability.available ? capability.mode.description :
            '${capability.mode.description}\nUnavailable: ${capability.reason ?? capability.state.name}'),
        ),
      if (transforms) _number('Maximum derivative bytes (hard limit)', _bytes),
      if (_mode == CompressionMode.videoQuality || _mode == CompressionMode.videoDownscale) ...[
        _number('CRF (18–35; lower is higher quality)', _crf),
        if (_mode == CompressionMode.videoDownscale) ...[
          _number('Width (even pixels)', _width), _number('Height (even pixels)', _height),
          const Text('Downscale only; server rejects enlargement or aspect-ratio changes.'),
        ],
      ],
      if (_mode == CompressionMode.videoBitrate) ...[
        _number('Target bitrate (kbps)', _bitrate),
        SwitchListTile(title: const Text('Prefer qualified hardware'), value: _hardware && caps.hardwareAvailable,
          onChanged: caps.hardwareAvailable ? (value) => setState(() => _hardware = value) : null,
          subtitle: const Text('Software fallback is allowed; the server validates the output.')),
      ],
      const SizedBox(height: 12),
      Text('Input limit: ${caps.maxInputBytes} bytes; output limit: ${caps.maxOutputBytes} bytes. '
        'Maximum video duration: ${caps.maxVideoSeconds} seconds.'),
      Text(caps.seekableMp4Available ? 'Seekable MP4 path configured; audio and subtitles still require per-file validation.' :
        'Video with audio or subtitles requires a qualified seekable MP4 runner.'),
      Text('Pixel-lossless formats: ${caps.pixelLosslessFormats.map((f) => f.wire).join(", ")}. '
        'Video formats: ${caps.videoFormats.map((f) => f.wire).join(", ")}.'),
      const SizedBox(height: 8),
      const Text('Encoder capability checks'),
      if (caps.encoders.isEmpty) const Text('No encoder smoke results are available.'),
      for (final encoder in caps.encoders)
        ListTile(dense: true, contentPadding: EdgeInsets.zero,
          title: Text('${encoder.codec} · ${encoder.backend}'),
          subtitle: Text(encoder.available ? 'Smoke test passed (not a per-file guarantee)' :
            'Unavailable: ${encoder.reason ?? "not qualified"}')),
      if (error != null) Text(error, style: TextStyle(color: Theme.of(context).colorScheme.error)),
      const SizedBox(height: 12),
      if (widget.onPolicySelected != null)
        FilledButton(onPressed: error == null ? () => widget.onPolicySelected!(policy) : null,
          child: const Text('Use policy for selected asset'))
      else
        const Text('Preview only. Select an asset in a connected source feature to request compression. No policy has been saved or job submitted.'),
    ]);
  }
}
