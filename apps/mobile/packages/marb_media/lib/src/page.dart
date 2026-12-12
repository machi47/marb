import 'dart:async';
import 'dart:math';
import 'dart:convert';
import 'package:flutter/material.dart';
import 'package:marb_api/marb_api.dart' show MarbFeatureContext, gatewayUri;
import 'package:video_player/video_player.dart';
import 'contracts.dart';
import 'vault.dart';

/// Mount per paired session; dispose on logout, server or user change.
final class MarbMediaPage extends StatefulWidget {
  final MarbFeatureContext context;
  final MarbMediaActions? actions;
  final OfflineVault? vault;
  const MarbMediaPage({super.key, required this.context, this.actions, this.vault});
  @override
  State<MarbMediaPage> createState() => _MarbMediaPageState();
}

final class _MarbMediaPageState extends State<MarbMediaPage> {
  List<MediaLibrary> _libraries = [];
  List<MediaItem> _items = [];
  String? _library, _cursor, _error;
  bool _busy = false;
  int _epoch = 0;
  VideoPlayerController? _player;
  PlaybackPlan? _plan;
  MediaItem? _playing;
  Timer? _timer;
  bool _reporting = false, _consent = false;
  final _url = TextEditingController();
  final _limit = TextEditingController(text: '100');
  ImportJob? _job;
  String? _submitKey, _submitUrl, _submitLimit;
  final List<OfflineEntry> _offline = [];
  String? _localPlaying;
  bool _offlinePlaying = false;

  @override
  void initState() {
    super.initState();
    unawaited(_loadLibraries());
    unawaited(_refreshOffline());
  }

  Future<void> _run(Future<void> Function() work) async {
    if (_busy || !mounted) return;
    setState(() { _busy = true; _error = null; });
    try { await work(); }
    catch (_) { if (mounted) setState(() => _error = 'Operation failed. Check your connection, permissions and server configuration.'); }
    finally { if (mounted) setState(() => _busy = false); }
  }
  Future<void> _loadLibraries() => _run(() async {
    final raw = await widget.context.api.get('/api/v1/media/libraries');
    final libraries = (raw as List).map((v) => MediaLibrary.fromJson(object(v))).toList();
    if (mounted) setState(() { _libraries = libraries; _items = []; _library = null; _cursor = null; });
  });
  Future<void> _loadItems(String id, {bool more = false}) => _run(() async {
    final path = libraryPath(id) + (more && _cursor != null ? '?cursor=' + Uri.encodeQueryComponent(_cursor!) : '');
    final page = object(await widget.context.api.get(path));
    final items = (page['items'] as List).map((v) => MediaItem.fromJson(object(v))).toList();
    final cursor = page['nextCursor'] == null ? null : reference(page['nextCursor']);
    if (mounted) setState(() {
      _library = id; _items = more ? [..._items, ...items] : items; _cursor = cursor;
    });
  });
  Future<void> _report() async {
    final player = _player, plan = _plan, actions = widget.actions;
    if (_reporting || player == null || plan == null || actions == null || !player.value.isInitialized) return;
    _reporting = true;
    try {
      await actions.json('PUT', plan.progressUrl, body: {
        'positionTicks': player.value.position.inMicroseconds * 10,
      });
    } catch (_) {
      // A progress failure must not interrupt local playback.
    } finally { _reporting = false; }
  }
  Future<void> _closePlayer({bool report = true}) async {
    ++_epoch;
    _timer?.cancel();
    if (report) await _report();
    final player = _player;
    final local = _localPlaying;
    _player = null; _plan = null; _playing = null; _localPlaying = null; _offlinePlaying = false;
    if (player != null) await player.dispose();
    if (local != null) await widget.vault?.releasePlayback(local);
    if (mounted) setState(() {});
  }
  Future<void> _play(MediaItem item, {bool preferHls = false, int? audioIndex, int? subtitleIndex, int? startTicks}) => _run(() async {
    final actions = widget.actions;
    if (actions == null) throw StateError('Native playback unavailable');
    await _closePlayer();
    if (!mounted) return;
    final epoch = ++_epoch;
    final plan = PlaybackPlan.fromJson(object(await actions.json('POST', itemPath(item.id) + '/playback', body: {
      'startTicks': 0, 'preferHls': preferHls,
      if (audioIndex != null) 'audioIndex': audioIndex,
      if (subtitleIndex != null) 'subtitleIndex': subtitleIndex,
    })), item.id);
    final source = await actions.playerSource(plan.url);
    final expected = gatewayUri(widget.context.api.origin, plan.url);
    if (source.uri != expected) throw const FormatException('Playback origin mismatch');
    final player = VideoPlayerController.networkUrl(source.uri, httpHeaders: source.headers,
      formatHint: plan.mode == 'hls' ? VideoFormat.hls : null);
    try {
      await player.initialize();
      if (!mounted || epoch != _epoch) { await player.dispose(); return; }
      {
        final position = Duration(microseconds: (startTicks ?? item.resumeTicks) ~/ 10);
        if (position < player.value.duration) await player.seekTo(position);
      }
      await player.play();
      if (!mounted || epoch != _epoch) { await player.dispose(); return; }
      setState(() { _player = player; _plan = plan; _playing = item; });
      _timer = Timer.periodic(const Duration(seconds: 15), (_) => unawaited(_report()));
    } catch (_) { await player.dispose(); rethrow; }
  });
  Future<void> _switchTrack(Json track, bool audio) async {
    final item = _playing, player = _player;
    if (item == null || player == null) return;
    if (!audio) {
      await _run(() async {
        final actions = widget.actions;
        if (actions == null) return;
        final path = streamPath(track['subtitleUrl']);
        final data = <int>[];
        await for (final chunk in await actions.download(path)) {
          if (data.length + chunk.length > 2 * 1024 * 1024) throw StateError('Subtitle limit');
          data.addAll(chunk);
        }
        if (mounted && _player == player) await player.setClosedCaptionFile(Future.value(WebVTTCaptionFile(utf8.decode(data))));
      });
      return;
    }
    final index = track['index'];
    if (index is! int || index < 0) return;
    await _play(item, preferHls: true, audioIndex: audio ? index : null,
        subtitleIndex: audio ? null : index, startTicks: player.value.position.inMicroseconds * 10);
  }
  Future<void> _refreshOffline() async {
    final vault = widget.vault;
    if (vault == null) return;
    try {
      final entries = await vault.list();
      if (mounted) setState(() { _offline..clear()..addAll(entries); });
    } catch (_) { if (mounted) setState(() => _error = 'Offline storage unavailable.'); }
  }
  Future<void> _cache(MediaItem item) => _run(() async {
    final actions = widget.actions, vault = widget.vault;
    if (actions == null || vault == null) throw StateError('Offline unavailable');
    final data = await actions.download(itemPath(item.id) + '/download');
    await vault.save(title: item.name, mime: item.type == 'Audio' ? 'audio' : 'video', bytes: data);
    await _refreshOffline();
  });
  Future<void> _playOffline(OfflineEntry entry) => _run(() async {
    final vault = widget.vault;
    if (vault == null) return;
    await _closePlayer();
    final epoch = ++_epoch;
    final file = await vault.open(entry.id);
    final player = VideoPlayerController.file(file);
    try {
      await player.initialize();
      if (!mounted || epoch != _epoch) { await player.dispose(); await vault.releasePlayback(entry.id); return; }
      await player.play();
      if (!mounted || epoch != _epoch) { await player.dispose(); await vault.releasePlayback(entry.id); return; }
      setState(() { _player = player; _localPlaying = entry.id; _offlinePlaying = true; });
    } catch (_) { await player.dispose(); await vault.releasePlayback(entry.id); rethrow; }
  });
  String _key() {
    final random = Random.secure();
    return List.generate(24, (_) => random.nextInt(256).toRadixString(16).padLeft(2, '0')).join();
  }
  Future<void> _submit() => _run(() async {
    final actions = widget.actions;
    if (actions == null || !_consent) throw StateError('Imports unavailable');
    final url = _url.text.trim(), limit = int.tryParse(_limit.text.trim());
    final uri = Uri.tryParse(url);
    if (uri == null || uri.scheme != 'https' || !uri.hasAuthority || uri.userInfo.isNotEmpty ||
        limit == null || limit <= 0 || limit > 1024) throw const FormatException('Invalid import');
    if (_submitUrl != url || _submitLimit != _limit.text) {
      _submitKey = _key(); _submitUrl = url; _submitLimit = _limit.text;
    }
    final job = ImportJob.fromJson(object(await actions.json('POST', '/api/v1/imports',
      body: {'url': url, 'maxBytes': limit * 1024 * 1024, 'destination': 'personal-media', 'format': 'original', 'authorizedSource': true},
      headers: {'Idempotency-Key': _submitKey!})));
    _submitKey = null; _submitUrl = null; _submitLimit = null;
    if (mounted) setState(() { _job = job; _url.clear(); _consent = false; });
  });
  Future<void> _saveImport() => _run(() async {
    final job = _job, actions = widget.actions, vault = widget.vault;
    if (job == null || actions == null || vault == null || job.state != 'succeeded') return;
    final result = object(await widget.context.api.get(jobPath(job.id) + '/result'));
    final path = jobPath(job.id) + '/content';
    if (result['downloadUrl'] != path) throw const FormatException('Invalid import result');
    final hash = requiredString(result, 'sha256');
    final name = requiredString(result, 'fileName');
    if (!RegExp(r'^media\.(mp4|mkv|mp3|flac|wav|ogg) _run(() async {
    final job = _job;
    if (job == null) return;
    final updated = ImportJob.fromJson(object(await widget.context.api.get(jobPath(job.id))));
    if (mounted) setState(() => _job = updated);
  });
  Future<void> _cancelJob() => _run(() async {
    final job = _job, actions = widget.actions;
    if (job == null || actions == null) return;
    await actions.json('POST', jobPath(job.id) + '/cancel');
    final updated = ImportJob.fromJson(object(await widget.context.api.get(jobPath(job.id))));
    if (mounted) setState(() => _job = updated);
  });
  @override
  void dispose() {
    _timer?.cancel(); ++_epoch;
    final player = _player, local = _localPlaying;
    if (player != null) {
      unawaited(player.dispose().whenComplete(() async {
        if (local != null) await widget.vault?.releasePlayback(local);
      }));
    }
    _url.dispose(); _limit.dispose(); super.dispose();
  }
  @override
  Widget build(BuildContext context) {
    final player = _player, plan = _plan;
    return ListView(padding: const EdgeInsets.all(16), children: [
      Text('Media', style: Theme.of(context).textTheme.headlineMedium),
      if (_error != null) Text(_error!, style: TextStyle(color: Theme.of(context).colorScheme.error)),
      if (_busy) const LinearProgressIndicator(),
      if (widget.actions == null) const Text('Playback and imports require an authenticated native transport.'),
      if (player != null) ValueListenableBuilder<VideoPlayerValue>(
        valueListenable: player,
        builder: (context, value, _) => Column(children: [
          Text(_playing?.name ?? 'Offline media'),
          AspectRatio(aspectRatio: value.aspectRatio > 0 ? value.aspectRatio : 16 / 9, child: VideoPlayer(player)),
          if (value.hasError) const Text('Playback failed on this device.'),
          VideoProgressIndicator(player, allowScrubbing: true),
          if (value.caption.text.isNotEmpty) Text(value.caption.text, textAlign: TextAlign.center),
          Wrap(children: [
            IconButton(tooltip: value.isPlaying ? 'Pause' : 'Play', icon: Icon(value.isPlaying ? Icons.pause : Icons.play_arrow),
              onPressed: () async { if (value.isPlaying) { await player.pause(); await _report(); } else { await player.play(); } }),
            IconButton(tooltip: 'Close playback', icon: const Icon(Icons.close), onPressed: _busy ? null : () => unawaited(_closePlayer())),
            if (!_offlinePlaying && _playing != null && plan?.mode == 'direct')
              TextButton(onPressed: _busy ? null : () => _play(_playing!, preferHls: true, startTicks: value.position.inMicroseconds * 10), child: const Text('Transcode')),
          ]),
          if (plan != null) Wrap(children: [
            TextButton(onPressed: _busy ? null : () => player.setClosedCaptionFile(null), child: const Text('Subtitles off')),
            for (final track in plan.tracks)
              if (track['type'] == 'Audio' || track['type'] == 'Subtitle' && track['subtitleUrl'] != null)
                TextButton(onPressed: _busy ? null : () => _switchTrack(track, track['type'] == 'Audio'),
                  child: Text((track['type'] as String) + ': ' + (track['name']?.toString() ?? track['index'].toString()))),
          ]),
        ]),
      ),
      Wrap(spacing: 8, children: [
        for (final library in _libraries)
          ChoiceChip(label: Text(library.name), selected: library.id == _library,
            onSelected: _busy ? null : (_) => _loadItems(library.id)),
      ]),
      TextButton(onPressed: _busy ? null : _loadLibraries, child: const Text('Refresh libraries')),
      for (final item in _items)
        ListTile(title: Text(item.name), subtitle: Text(item.type),
          onTap: _busy || widget.actions == null ? null : () => _play(item),
          trailing: widget.vault == null || widget.actions == null ? null :
            IconButton(tooltip: 'Save offline', icon: const Icon(Icons.download), onPressed: _busy ? null : () => _cache(item))),
      if (_cursor != null && _library != null)
        TextButton(onPressed: _busy ? null : () => _loadItems(_library!, more: true), child: const Text('Load more')),
      if (widget.vault != null) ...[
        const Divider(), const Text('Offline (expires after 24 hours)'),
        for (final entry in _offline) ListTile(title: Text(entry.title), onTap: _busy ? null : () => _playOffline(entry),
          trailing: IconButton(tooltip: 'Remove offline copy', icon: const Icon(Icons.delete_outline),
            onPressed: _busy || _localPlaying == entry.id ? null : () => _run(() async { await widget.vault!.remove(entry.id); await _refreshOffline(); }))),
      ],
      const Divider(), const Text('Import a public media URL'),
      TextField(controller: _url, decoration: const InputDecoration(labelText: 'HTTPS URL'), keyboardType: TextInputType.url),
      TextField(controller: _limit, decoration: const InputDecoration(labelText: 'Maximum MiB'), keyboardType: TextInputType.number),
      CheckboxListTile(value: _consent, onChanged: _busy ? null : (v) => setState(() => _consent = v ?? false), title: const Text('I am authorized to download this source.')),
      FilledButton(onPressed: _busy || !_consent || widget.actions == null || ['queued','running'].contains(_job?.state) ? null : _submit, child: const Text('Import original')),
      if (_job != null) ...[
        Text('Import: ' + _job!.state),
        if (_job!.progress != null) LinearProgressIndicator(value: _job!.progress),
        Wrap(children: [
          TextButton(onPressed: _busy ? null : _refreshJob, child: const Text('Refresh status')),
          if (_job!.state == 'succeeded' && widget.vault != null) TextButton(onPressed: _busy ? null : _saveImport, child: const Text('Save verified offline copy')),
          if (['queued', 'running'].contains(_job!.state))
            TextButton(onPressed: _busy ? null : _cancelJob, child: const Text('Cancel')),
        ]),
      ],
    ]);
  }
}
).hasMatch(name)) throw const FormatException('Invalid media filename');
    await vault.save(title: name, mime: requiredString(result, 'kind'), bytes: await actions.download(path),
      expectedSha256: hash, expectedBytes: nonnegative(result, 'bytes'));
    await _refreshOffline();
  });
  Future<void> _refreshJob() => _run(() async {
    final job = _job;
    if (job == null) return;
    final updated = ImportJob.fromJson(object(await widget.context.api.get(jobPath(job.id))));
    if (mounted) setState(() => _job = updated);
  });
  Future<void> _cancelJob() => _run(() async {
    final job = _job, actions = widget.actions;
    if (job == null || actions == null) return;
    await actions.json('POST', jobPath(job.id) + '/cancel');
    final updated = ImportJob.fromJson(object(await widget.context.api.get(jobPath(job.id))));
    if (mounted) setState(() => _job = updated);
  });
  @override
  void dispose() {
    _timer?.cancel(); ++_epoch;
    final player = _player, local = _localPlaying;
    if (player != null) {
      unawaited(player.dispose().whenComplete(() async {
        if (local != null) await widget.vault?.releasePlayback(local);
      }));
    }
    _url.dispose(); _limit.dispose(); super.dispose();
  }
  @override
  Widget build(BuildContext context) {
    final player = _player, plan = _plan;
    return ListView(padding: const EdgeInsets.all(16), children: [
      Text('Media', style: Theme.of(context).textTheme.headlineMedium),
      if (_error != null) Text(_error!, style: TextStyle(color: Theme.of(context).colorScheme.error)),
      if (_busy) const LinearProgressIndicator(),
      if (widget.actions == null) const Text('Playback and imports require an authenticated native transport.'),
      if (player != null) ValueListenableBuilder<VideoPlayerValue>(
        valueListenable: player,
        builder: (context, value, _) => Column(children: [
          Text(_playing?.name ?? 'Offline media'),
          AspectRatio(aspectRatio: value.aspectRatio > 0 ? value.aspectRatio : 16 / 9, child: VideoPlayer(player)),
          if (value.hasError) const Text('Playback failed on this device.'),
          VideoProgressIndicator(player, allowScrubbing: true),
          if (value.caption.text.isNotEmpty) Text(value.caption.text, textAlign: TextAlign.center),
          Wrap(children: [
            IconButton(tooltip: value.isPlaying ? 'Pause' : 'Play', icon: Icon(value.isPlaying ? Icons.pause : Icons.play_arrow),
              onPressed: () async { if (value.isPlaying) { await player.pause(); await _report(); } else { await player.play(); } }),
            IconButton(tooltip: 'Close playback', icon: const Icon(Icons.close), onPressed: _busy ? null : () => unawaited(_closePlayer())),
            if (!_offlinePlaying && _playing != null && plan?.mode == 'direct')
              TextButton(onPressed: _busy ? null : () => _play(_playing!, preferHls: true, startTicks: value.position.inMicroseconds * 10), child: const Text('Transcode')),
          ]),
          if (plan != null) Wrap(children: [
            TextButton(onPressed: _busy ? null : () => player.setClosedCaptionFile(null), child: const Text('Subtitles off')),
            for (final track in plan.tracks)
              if (track['type'] == 'Audio' || track['type'] == 'Subtitle' && track['subtitleUrl'] != null)
                TextButton(onPressed: _busy ? null : () => _switchTrack(track, track['type'] == 'Audio'),
                  child: Text((track['type'] as String) + ': ' + (track['name']?.toString() ?? track['index'].toString()))),
          ]),
        ]),
      ),
      Wrap(spacing: 8, children: [
        for (final library in _libraries)
          ChoiceChip(label: Text(library.name), selected: library.id == _library,
            onSelected: _busy ? null : (_) => _loadItems(library.id)),
      ]),
      TextButton(onPressed: _busy ? null : _loadLibraries, child: const Text('Refresh libraries')),
      for (final item in _items)
        ListTile(title: Text(item.name), subtitle: Text(item.type),
          onTap: _busy || widget.actions == null ? null : () => _play(item),
          trailing: widget.vault == null || widget.actions == null ? null :
            IconButton(tooltip: 'Save offline', icon: const Icon(Icons.download), onPressed: _busy ? null : () => _cache(item))),
      if (_cursor != null && _library != null)
        TextButton(onPressed: _busy ? null : () => _loadItems(_library!, more: true), child: const Text('Load more')),
      if (widget.vault != null) ...[
        const Divider(), const Text('Offline (expires after 24 hours)'),
        for (final entry in _offline) ListTile(title: Text(entry.title), onTap: _busy ? null : () => _playOffline(entry),
          trailing: IconButton(tooltip: 'Remove offline copy', icon: const Icon(Icons.delete_outline),
            onPressed: _busy || _localPlaying == entry.id ? null : () => _run(() async { await widget.vault!.remove(entry.id); await _refreshOffline(); }))),
      ],
      const Divider(), const Text('Import a public media URL'),
      TextField(controller: _url, decoration: const InputDecoration(labelText: 'HTTPS URL'), keyboardType: TextInputType.url),
      TextField(controller: _limit, decoration: const InputDecoration(labelText: 'Maximum MiB'), keyboardType: TextInputType.number),
      CheckboxListTile(value: _consent, onChanged: _busy ? null : (v) => setState(() => _consent = v ?? false), title: const Text('I am authorized to download this source.')),
      FilledButton(onPressed: _busy || !_consent || widget.actions == null || ['queued','running'].contains(_job?.state) ? null : _submit, child: const Text('Import original')),
      if (_job != null) ...[
        Text('Import: ' + _job!.state),
        if (_job!.progress != null) LinearProgressIndicator(value: _job!.progress),
        Wrap(children: [
          TextButton(onPressed: _busy ? null : _refreshJob, child: const Text('Refresh status')),
          if (['queued', 'running'].contains(_job!.state))
            TextButton(onPressed: _busy ? null : _cancelJob, child: const Text('Cancel')),
        ]),
      ],
    ]);
  }
}
