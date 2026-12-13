import 'package:marb_api/marb_api.dart';
import 'policy.dart';

String _hash(Object? raw) {
  final value = requiredString(raw).toLowerCase();
  if (!RegExp(r'^[0-9a-f]{64}$').hasMatch(value)) {
    throw const FormatException('Invalid compression checksum');
  }
  return value;
}

class CompressionReceipt {
  const CompressionReceipt._(this.mode, this.codec, this.inputBytes, this.inputSha256,
    this.outputBytes, this.outputSha256, this.modifiedUtc, this.wallMilliseconds,
    this.byteExact, this.pixelExact);
  final CompressionMode mode;
  final String codec, inputSha256, outputSha256;
  final int inputBytes, outputBytes, wallMilliseconds;
  final DateTime modifiedUtc;
  final bool byteExact, pixelExact;

  factory CompressionReceipt.fromJson(Object? raw) {
    final v = jsonObject(raw);
    final mode = CompressionMode.parse(v['mode']);
    final input = byteCount(v['inputBytes']), output = byteCount(v['outputBytes']);
    final exact = boolField(v['exactByteRestorationVerified']), pixels = boolField(v['exactPixelsVerified']);
    if (mode == CompressionMode.preserveOriginal || input == 0 || output == 0 ||
        (mode == CompressionMode.reversibleArchive && (!exact || output >= input)) ||
        (mode != CompressionMode.reversibleArchive && exact) ||
        (mode == CompressionMode.pixelLossless && !pixels) ||
        (mode != CompressionMode.pixelLossless && pixels)) {
      throw const FormatException('Invalid compression receipt');
    }
    return CompressionReceipt._(mode, requiredString(v['codec']), input, _hash(v['inputSha256']),
      output, _hash(v['outputSha256']), wireTime(v['originalModifiedUtc']),
      byteCount(v['wallMilliseconds']), exact, pixels);
  }

  int get derivativeBytesSavedComparedWithOriginal => inputBytes - outputBytes;
}

class CompressionResult {
  const CompressionResult._(this.jobId, this.originalAssetId, this.derivativeAssetId, this.receipt);
  final String jobId, originalAssetId, derivativeAssetId;
  final CompressionReceipt receipt;
  factory CompressionResult.fromJson(Object? raw, String expectedJobId, String expectedOriginalId) {
    final v = jsonObject(raw);
    final job = canonicalUuid(v['jobId']), original = canonicalUuid(v['originalAssetId']);
    final derivative = canonicalUuid(v['derivativeAssetId']);
    if (job != expectedJobId || original != expectedOriginalId || original == derivative ||
        !boolField(v['originalRetained'])) {
      throw const FormatException('Compression result identity mismatch');
    }
    return CompressionResult._(job, original, derivative, CompressionReceipt.fromJson(v['receipt']));
  }
}

MarbJob _job(Object? raw, CompressionAdmissionRequest request, {String? expectedId}) {
  final v = jsonObject(raw), owner = jsonObject(v['ownerScope']);
  final job = MarbJob.fromJson(v);
  if (job.type != 'compression.prepare' || (expectedId != null && job.id != expectedId) ||
      canonicalUuid(owner['householdId']) != request.householdId ||
      canonicalUuid(owner['scopeId']) != request.scopeId || owner['kind'] != request.scope.wire ||
      (job.progress != null && (job.progress! < 0 || job.progress! > 1))) {
    throw const FormatException('Compression job identity mismatch');
  }
  return job;
}

class CompressionAdmission {
  const CompressionAdmission._(this.originalAssetId, this.job);
  final String originalAssetId;
  final MarbJob? job;
  factory CompressionAdmission.fromJson(Object? raw, CompressionAdmissionRequest request) {
    final v = jsonObject(raw), original = canonicalUuid(v['originalAssetId']);
    if (original != request.assetId || !boolField(v['originalRetained'])) {
      throw const FormatException('Compression admission identity mismatch');
    }
    final job = v['job'] == null ? null : _job(v['job'], request);
    if ((request.policy.mode == CompressionMode.preserveOriginal) != (job == null)) {
      throw const FormatException('Unexpected compression admission');
    }
    return CompressionAdmission._(original, job);
  }
}

class CompressionJobResult {
  const CompressionJobResult._(this.job, this.result);
  final MarbJob job;
  final CompressionResult? result;
  factory CompressionJobResult.fromJson(Object? raw, CompressionAdmissionRequest request, String jobId) {
    final v = jsonObject(raw);
    final job = _job(v['job'], request, expectedId: jobId);
    final result = v['result'] == null ? null : CompressionResult.fromJson(v['result'], jobId, request.assetId);
    if ((job.state == 'succeeded') != (result != null) ||
        (result != null && (result.receipt.mode != request.policy.mode ||
          result.receipt.outputBytes > request.policy.maxOutputBytes))) {
      throw const FormatException('Compression result is not consistent with the job or requested policy');
    }
    return CompressionJobResult._(job, result);
  }
}

/// Uses only the shell's verified session-owned API. The caller retains a stable intent
/// and cancellation key across retries/restart; no bearer or alternative TLS client.
class CompressionClient {
  CompressionClient(this.context, this.user) {
    if (canonicalUuid(context.userId) != user.userId || user.disabled) {
      throw ArgumentError('Compression session identity mismatch');
    }
  }
  final MarbFeatureContext context;
  final MarbUser user;
  bool get canSubmit => context.api.supportsTransfers;

  void _scope(CompressionAdmissionRequest request) {
    if (request.householdId != user.householdId ||
        request.scopeId != (request.scope == StorageScope.privateUser ? user.userId : user.householdId)) {
      throw ArgumentError('Compression request scope mismatch');
    }
  }

  Future<CompressionAdmission> submit(CompressionAdmissionRequest request, CompressionCapabilities caps) async {
    _scope(request);
    final raw = await context.api.jsonRequest('POST', '/api/v1/compression/jobs',
      body: request.body(caps), idempotencyKey: request.idempotencyKey);
    return CompressionAdmission.fromJson(raw, request);
  }

  String _resultPath(CompressionAdmissionRequest request, String jobId, String endpoint) {
    _scope(request);
    final id = canonicalUuid(jobId);
    final query = Uri(queryParameters: {'householdId': request.householdId,
      'kind': request.scope.wire, 'scopeId': request.scopeId}).query;
    return '/api/v1/compression/jobs/$id/$endpoint?$query';
  }

  Future<CompressionJobResult> result(CompressionAdmissionRequest request, String jobId) async {
    final id = canonicalUuid(jobId);
    return CompressionJobResult.fromJson(
      await context.api.get(_resultPath(request, id, 'result')), request, id);
  }

  Future<MarbJob> cancel(CompressionAdmissionRequest request, String jobId, String idempotencyKey) async {
    _scope(request);
    final id = canonicalUuid(jobId);
    if (!RegExp(r'^[a-zA-Z0-9_.-]{8,128}$').hasMatch(idempotencyKey)) {
      throw ArgumentError('Invalid cancellation key');
    }
    final query = Uri(queryParameters: {'scopeKind': request.scope.wire, 'scopeId': request.scopeId}).query;
    final raw = await context.api.jsonRequest('POST', '/api/v1/jobs/$id/cancel?$query',
      idempotencyKey: idempotencyKey);
    return _job(raw, request, expectedId: id);
  }

  /// Only after the caller obtained a verified result. The destination consumer MUST
  /// independently hash the streamed bytes and compare outputSha256 before publishing
  /// any file locally. This function never writes to or removes a device original.
  Future<MarbDownloadReceipt> download(CompressionAdmissionRequest request, CompressionJobResult state,
      {required Future<void> Function(List<int>) onChunk}) async {
    _scope(request);
    final result = state.result;
    if (state.job.state != 'succeeded' || result == null || state.job.id != result.jobId ||
        result.originalAssetId != request.assetId || result.receipt.mode != request.policy.mode ||
        result.receipt.outputBytes > request.policy.maxOutputBytes) {
      throw ArgumentError('No verified compression result');
    }
    final receipt = result.receipt;
    final expectedTag = '"'+receipt.outputSha256+'"';
    int bytes = 0;
    final downloaded = await context.api.download(_resultPath(request, result.jobId, 'artifact'),
      maxBytes: receipt.outputBytes, ifMatch: expectedTag,
      onHeaders: (meta) {
        if (meta.status != 200 || meta.length != receipt.outputBytes || meta.etag != expectedTag ||
            meta.contentType.split(';').first.trim().toLowerCase() != 'application/octet-stream') {
          throw const FormatException('Compression download metadata mismatch');
        }
      },
      onChunk: (chunk) async {
        if (chunk.length > receipt.outputBytes - bytes) throw const FormatException('Compression download exceeds receipt');
        bytes += chunk.length;
        await onChunk(chunk);
      });
    if (bytes != receipt.outputBytes || downloaded.bytes != bytes) {
      throw const FormatException('Incomplete compression download');
    }
    return downloaded;
  }
}
