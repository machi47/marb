package dev.marb.marb_app

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.provider.OpenableColumns
import io.flutter.plugin.common.BinaryMessenger
import io.flutter.plugin.common.MethodChannel
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/** User-selected Android documents only. No filesystem-wide grant, persisted
 * URI, network credentials or arbitrary destination path crosses this bridge. */
internal class DocumentBridge(private val activity: Activity, messenger: BinaryMessenger) {
    companion object {
        private const val PICK = 7201
        private const val SAVE = 7202
        private const val MAX = 2147483648L
        private const val RESERVE = 64L * 1024 * 1024
        private const val BLOCK = 128 * 1024
    }
    private data class Stage(val id: String, val file: File, val name: String, val size: Long, val digest: String? = null)
    private data class Pending(val request: Int, val generation: Long, val result: MethodChannel.Result, val stage: Stage? = null)
    private val root = File(activity.cacheDir, "marb-document-staging")
    private val stages = ConcurrentHashMap<String, Stage>()
    private val destinations = ConcurrentHashMap<String, Uri>()
    private val worker = Executors.newSingleThreadExecutor()
    private val closed = AtomicBoolean(false)
    private val generation = AtomicLong(0)
    private var pending: Pending? = null
    private val channel = MethodChannel(messenger, "dev.marb/documents")

    init {
        // Only our generated UUID .stage files in an app-private directory.
        root.mkdirs()
        worker.execute {
            root.listFiles()?.filter { it.name.matches(Regex("[0-9a-f-]{36}\\.stage")) && it.isFile }?.forEach { it.delete() }
        }
        channel.setMethodCallHandler { call, result ->
            if (closed.get()) { result.error("closed", "Document bridge closed.", null); return@setMethodCallHandler }
            try {
                when (call.method) {
                    "pickUpload" -> launch(PICK, result, null)
                    "allocateDownload" -> {
                        val name = validName(call.argument<String>("name"))
                        val size = call.argument<Number>("size")?.toLong() ?: throw IOException()
                        if (size !in 0..MAX) throw IOException()
                        val g = generation.get()
                        work(result) {
                            check(g); checkSpace(size)
                            val stage = createStage(name, size)
                            try { check(g); stages[stage.id] = stage; response(stage) }
                            catch (e: Exception) { stage.file.delete(); throw e }
                        }
                    }
                    "chooseDestination" -> launch(SAVE, result, requireStage(call.argument<String>("id")))
                    "finishExport" -> {
                        val stage = requireStage(call.argument<String>("id"))
                        val uri = destinations.remove(stage.id) ?: throw IOException()
                        val g = generation.get()
                        work(result) {
                            check(g)
                            if (stage.file.length() != stage.size) throw IOException()
                            var copied = 0L
                            val output = activity.contentResolver.openOutputStream(uri, "wt") ?: throw IOException()
                            output.use { sink ->
                                stage.file.inputStream().use { source ->
                                    val buffer = ByteArray(BLOCK)
                                    while (true) {
                                        check(g)
                                        val n = source.read(buffer)
                                        if (n < 0) break
                                        copied += n
                                        if (copied > stage.size) throw IOException()
                                        sink.write(buffer, 0, n)
                                    }
                                }
                                sink.flush()
                            }
                            check(g)
                            if (copied != stage.size) throw IOException()
                            null
                        }
                    }
                    "discard" -> {
                        val id = call.argument<String>("id") ?: throw IOException()
                        val stage = stages.remove(id)
                        destinations.remove(id)
                        work(result) { stage?.file?.delete(); null }
                    }
                    "cancelPending" -> {
                        generation.incrementAndGet()
                        destinations.clear()
                        // Keep the picker slot until its result returns. The
                        // pending result will be rejected by its generation.
                        result.success(null)
                    }
                    else -> result.notImplemented()
                }
            } catch (_: Exception) { result.error("document_failed", "The document request could not be completed.", null) }
        }
    }
    private fun check(g: Long) {
        if (closed.get() || generation.get() != g) throw IOException("Cancelled")
    }
    private fun checkSpace(bytes: Long) {
        if (bytes < 0 || bytes > MAX || root.usableSpace < bytes + RESERVE) throw IOException("Insufficient staging space")
    }
    private fun validName(value: String?): String {
        val name = value ?: throw IOException()
        if (name.isBlank() || name.length > 255 || name == "." || name == ".." ||
            name.any { it == '/' || it == '\\' || it.code < 32 || it.code == 127 }) throw IOException()
        return name
    }
    private fun requireStage(id: String?): Stage = stages[id] ?: throw IOException()
    private fun createStage(name: String, size: Long): Stage {
        val id = UUID.randomUUID().toString()
        val file = File(root, "$id.stage")
        if (!file.createNewFile()) throw IOException()
        return Stage(id, file, name, size)
    }
    private fun response(stage: Stage): Map<String, Any?> =
        mapOf("id" to stage.id, "path" to stage.file.absolutePath, "name" to stage.name,
            "size" to stage.size, "sha256" to stage.digest)
    private fun work(result: MethodChannel.Result, action: () -> Any?) {
        worker.execute {
            try {
                val value = action()
                activity.runOnUiThread { result.success(value) }
            } catch (_: Exception) {
                activity.runOnUiThread { result.error("document_failed", "The document operation failed or was cancelled.", null) }
            }
        }
    }
    private fun launch(request: Int, result: MethodChannel.Result, stage: Stage?) {
        if (pending != null) throw IOException()
        val intent = Intent(if (request == PICK) Intent.ACTION_OPEN_DOCUMENT else Intent.ACTION_CREATE_DOCUMENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE)
            type = if (request == PICK) "*/*" else "application/octet-stream"
            addFlags(if (request == PICK) Intent.FLAG_GRANT_READ_URI_PERMISSION else Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            if (stage != null) putExtra(Intent.EXTRA_TITLE, stage.name)
        }
        pending = Pending(request, generation.get(), result, stage)
        try { activity.startActivityForResult(intent, request) }
        catch (e: Exception) { pending = null; throw e }
    }
    fun onResult(request: Int, resultCode: Int, data: Intent?): Boolean {
        if (request != PICK && request != SAVE) return false
        val p = pending ?: return true
        if (p.request != request) return true
        pending = null
        try {
            check(p.generation)
            if (resultCode != Activity.RESULT_OK) {
                p.result.success(if (request == SAVE) false else null)
                return true
            }
            val uri = data?.data ?: throw IOException()
            if (uri.scheme != "content") throw IOException()
            if (request == SAVE) {
                val stage = p.stage ?: throw IOException()
                if (stages[stage.id] != stage || stage.file.length() != stage.size) throw IOException()
                destinations[stage.id] = uri
                p.result.success(true)
            } else {
                work(p.result) { snapshot(uri, p.generation) }
            }
        } catch (_: Exception) {
            p.result.error("document_failed", "The document selection was cancelled or invalid.", null)
        }
        return true
    }
    private fun snapshot(uri: Uri, g: Long): Map<String, Any?> {
        check(g)
        var name: String? = null
        var declared: Long? = null
        activity.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) {
                val nameIndex = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val sizeIndex = cursor.getColumnIndex(OpenableColumns.SIZE)
                if (nameIndex >= 0 && !cursor.isNull(nameIndex)) name = cursor.getString(nameIndex)
                if (sizeIndex >= 0 && !cursor.isNull(sizeIndex)) declared = cursor.getLong(sizeIndex)
            }
        }
        val valid = validName(name)
        if (declared != null && declared!! !in 0..MAX) throw IOException()
        checkSpace(declared ?: 0L)
        val stage = createStage(valid, 0)
        try {
            val hash = MessageDigest.getInstance("SHA-256")
            var total = 0L
            val source = activity.contentResolver.openInputStream(uri) ?: throw IOException()
            source.use { input ->
                FileOutputStream(stage.file).use { output ->
                    val buffer = ByteArray(BLOCK)
                    while (true) {
                        check(g)
                        val n = input.read(buffer)
                        if (n < 0) break
                        if (n == 0) continue
                        total += n
                        if (total > MAX || root.usableSpace < RESERVE + n) throw IOException()
                        output.write(buffer, 0, n)
                        hash.update(buffer, 0, n)
                    }
                    output.fd.sync()
                }
            }
            check(g)
            if (declared != null && total != declared) throw IOException()
            val digest = hash.digest().joinToString("") { "%02x".format(it.toInt() and 255) }
            val verified = stage.copy(size = total, digest = digest)
            stages[verified.id] = verified
            try { check(g); return response(verified) }
            catch (e: Exception) { stages.remove(verified.id); throw e }
        } catch (e: Exception) { stage.file.delete(); throw e }
    }
    fun close() {
        if (!closed.compareAndSet(false, true)) return
        generation.incrementAndGet()
        channel.setMethodCallHandler(null)
        pending?.result?.error("closed", "Document bridge closed.", null)
        pending = null
        destinations.clear()
        // The single worker serializes cleanup after any bounded local copy.
        worker.execute {
            stages.values.forEach { it.file.delete() }
            stages.clear()
        }
        worker.shutdown()
    }
}
