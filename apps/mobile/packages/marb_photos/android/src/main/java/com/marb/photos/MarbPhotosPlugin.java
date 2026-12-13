package com.marb.photos;

import android.Manifest;
import android.content.ContentResolver;
import android.content.ContentUris;
import android.content.Context;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.MediaStore;
import io.flutter.embedding.engine.plugins.FlutterPlugin;
import io.flutter.plugin.common.MethodCall;
import io.flutter.plugin.common.MethodChannel;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.IOException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.UUID;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

/** Read-only source snapshots plus explicit creation of a verified new gallery copy. */
public final class MarbPhotosPlugin implements FlutterPlugin, MethodChannel.MethodCallHandler {
    private static final long MAX = 10L * 1024 * 1024 * 1024;
    private static final long FREE_FLOOR = 64L * 1024 * 1024;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ConcurrentHashMap<String, AtomicBoolean> active = new ConcurrentHashMap<>();
    private Context context;
    private MethodChannel channel;
    private ThreadPoolExecutor executor;
    private PhotoRestoreStore restore;

    @Override public void onAttachedToEngine(FlutterPluginBinding binding) {
        context = binding.getApplicationContext();
        restore = new PhotoRestoreStore(context);
        executor = new ThreadPoolExecutor(1, 1, 0L, TimeUnit.MILLISECONDS, new ArrayBlockingQueue<>(1));
        channel = new MethodChannel(binding.getBinaryMessenger(), "marb/photos/platform");
        channel.setMethodCallHandler(this);
    }
    @Override public void onDetachedFromEngine(FlutterPluginBinding binding) {
        channel.setMethodCallHandler(null);
        for (AtomicBoolean cancel : active.values()) cancel.set(true);
        executor.shutdown(); // queued work observes cancellation and cleans up
    }
    private static String requestId(MethodCall call) {
        String id = call.argument("requestId");
        if (id == null || !UUID.fromString(id).toString().equals(id)) throw new IllegalArgumentException();
        return id;
    }
    private boolean originalPermission() {
        if (Build.VERSION.SDK_INT < 29)
            return context.checkSelfPermission(Manifest.permission.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED;
        return context.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) == PackageManager.PERMISSION_GRANTED;
    }
    private File root() throws IOException {
        File dir = new File(context.getCacheDir().getCanonicalFile(), "marb-photo-original-snapshots");
        if ((!dir.isDirectory() && !dir.mkdirs()) || !dir.getCanonicalFile().equals(dir))
            throw new IOException("Snapshot directory unavailable");
        return dir;
    }
    private File snapshot(File dir,String request) throws IOException {
        File f = new File(dir, request + ".part");
        if (!f.getCanonicalFile().equals(f)) throw new IOException("Invalid snapshot path");
        return f;
    }
    private void reap(File dir) {
        File[] files = dir.listFiles();
        if (files == null) return;
        long cutoff = System.currentTimeMillis() - TimeUnit.HOURS.toMillis(24);
        for (File f : files) {
            String name = f.getName();
            if (name.matches("[0-9a-f-]{36}\\.part") && f.lastModified() < cutoff &&
                !active.containsKey(name.substring(0, 36))) {
                try {
                    if (f.getCanonicalFile().equals(f) && f.isFile()) f.delete();
                } catch (IOException ignored) {}
            }
        }
    }
    @Override public void onMethodCall(MethodCall call, MethodChannel.Result result) {
        try {
            switch (call.method) {
                case "queueDirectory":
                    result.success(new File(context.getNoBackupFilesDir(), "marb-photos").getAbsolutePath());
                    return;
                case "hasOriginalPermission":
                    result.success(originalPermission()); return;
                case "cancelRestore":
                case "cancelExport": {
                    AtomicBoolean cancel = active.get(requestId(call));
                    if (cancel != null) cancel.set(true);
                    result.success(null); return;
                }
                case "releaseExport": {
                    String id = requestId(call);
                    if (active.containsKey(id)) {result.error("photo_busy", "Original export is active.", null); return;}
                    File file = snapshot(root(), id);
                    if (file.exists() && !file.delete()) {
                        result.error("photo_cleanup", "Original snapshot could not be removed.", null); return;
                    }
                    result.success(null); return;
                }
                case "supportsRestore": result.success(Build.VERSION.SDK_INT >= 29); return;
                case "allocateRestore": {
                    Number bytes=call.argument("size");
                    if(bytes==null)throw new IllegalArgumentException();
                    result.success(restore.allocate(requestId(call),bytes.longValue()));return;
                }
                case "releaseRestore": {
                    String id=requestId(call);
                    if(active.containsKey(id)){result.error("photo_busy","Restore is active.",null);return;}
                    restore.release(id);result.success(null);return;
                }
                case "publishRestore": startRestore(call,result); return;
                case "sourceBucket": sourceBucket(call,result); return;
                case "exportOriginal": startExport(call, result); return;
                default: result.notImplemented();
            }
        } catch (Exception e) {
            result.error("photo_platform", "Invalid or unavailable photo platform operation.", null);
        }
    }
    private void startRestore(MethodCall call, MethodChannel.Result result) {
        String id=requestId(call),name=call.argument("name"),mime=call.argument("mimeType"),hash=call.argument("sha256");
        Number size=call.argument("size"),captured=call.argument("capturedMillis");
        if(size==null||captured==null)throw new IllegalArgumentException();
        AtomicBoolean cancel=new AtomicBoolean();
        if(active.putIfAbsent(id,cancel)!=null){result.error("photo_busy","Restore already active.",null);return;}
        try{
            executor.execute(()->{
                Map<String,Object> receipt=null;String error="photo_restore_failed";
                try{receipt=restore.publish(id,name,mime,size.longValue(),hash,captured.longValue(),cancel);}
                catch(PhotoRestoreStore.PublishUncertain e){error="photo_restore_uncertain";}
                catch(Exception e){if(cancel.get())error="photo_cancelled";}
                finally{active.remove(id,cancel);}
                final Map<String,Object> out=receipt;final String code=error;
                main.post(()->{if(out!=null)result.success(out);
                    else result.error(code,"Restore was not confirmed. Check the gallery before retrying.",null);});
            });
        }catch(RejectedExecutionException e){active.remove(id,cancel);result.error("photo_busy","Restore queue is full.",null);}
    }
    private Uri sourceUri(long id,String kind) {
        return ContentUris.withAppendedId("image".equals(kind) ? MediaStore.Images.Media.EXTERNAL_CONTENT_URI :
            MediaStore.Video.Media.EXTERNAL_CONTENT_URI,id);
    }
    private void sourceBucket(MethodCall call,MethodChannel.Result result) {
        String raw=call.argument("assetId"),kind=call.argument("kind");
        long id=Long.parseLong(raw);
        if(id<=0||(!"image".equals(kind)&&!"video".equals(kind))||!originalPermission())
            throw new IllegalArgumentException();
        try {
            executor.execute(()-> {
                try(Cursor cursor=context.getContentResolver().query(sourceUri(id,kind),
                    new String[]{"bucket_id"},null,null,null)) {
                    if(cursor==null||!cursor.moveToFirst())throw new SecurityException();
                    String bucket=cursor.getString(0);
                    if(bucket==null||cursor.moveToNext())throw new IOException();
                    main.post(()->result.success(bucket));
                }catch(Exception e){main.post(()->result.error("photo_permission","Selected source is unavailable.",null));}
            });
        }catch(RejectedExecutionException e){result.error("photo_busy","Original export queue is full.",null);}
    }
    private void startExport(MethodCall call, MethodChannel.Result result) {
        String request = requestId(call);
        String rawId = call.argument("assetId");
        String kind = call.argument("kind");
        Number requestedMax = call.argument("maxBytes");
        long id = Long.parseLong(rawId);
        long max = requestedMax == null ? 0 : requestedMax.longValue();
        if (id <= 0 || (!"image".equals(kind) && !"video".equals(kind)) || max <= 0 || max > MAX ||
            !originalPermission()) {
            result.error("photo_permission", "Unredacted original access is required.", null); return;
        }
        AtomicBoolean cancel = new AtomicBoolean();
        if (active.putIfAbsent(request, cancel) != null) {
            result.error("photo_busy", "Original export is already active.", null); return;
        }
        try {
            executor.execute(() -> export(request, id, kind, max, cancel, result));
        } catch (RejectedExecutionException e) {
            active.remove(request, cancel);
            result.error("photo_busy", "Original export queue is full.", null);
        }
    }
    private void export(String request, long id, String kind, long max, AtomicBoolean cancel, MethodChannel.Result result) {
        File target = null;
        boolean created = false, success = false;
        Map<String,Object> receipt = null;
        String code = "photo_source_unavailable";
        try {
            if (!originalPermission() || cancel.get()) throw new SecurityException();
            File dir = root(); reap(dir);
            Uri source = sourceUri(id,kind);
            ContentResolver resolver = context.getContentResolver();
            List<String> columns = new ArrayList<>(Arrays.asList(MediaStore.MediaColumns.DISPLAY_NAME,
                MediaStore.MediaColumns.MIME_TYPE, MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DATE_MODIFIED));
            if (Build.VERSION.SDK_INT >= 29) {
                columns.add(MediaStore.MediaColumns.RELATIVE_PATH); columns.add(MediaStore.MediaColumns.IS_PENDING);
            }
            if (Build.VERSION.SDK_INT >= 30) columns.add(MediaStore.MediaColumns.IS_TRASHED);
            String name, mime, path = null;
            long size, modified;
            try (Cursor cursor = resolver.query(source, columns.toArray(new String[0]), null, null, null)) {
                if (cursor == null || !cursor.moveToFirst()) throw new SecurityException();
                name = cursor.getString(0); mime = cursor.getString(1); size = cursor.getLong(2); modified = cursor.getLong(3);
                if (Build.VERSION.SDK_INT >= 29) {
                    path = cursor.getString(4); if (cursor.getInt(5) != 0) throw new SecurityException();
                }
                if (Build.VERSION.SDK_INT >= 30 && cursor.getInt(6) != 0) throw new SecurityException();
                if (cursor.moveToNext()) throw new IOException("Unexpected source rows");
            }
            if (name == null || name.isEmpty() || mime == null || !mime.startsWith(kind + "/") ||
                size <= 0 || size > max) throw new IOException("Invalid source metadata");
            if (dir.getUsableSpace() - FREE_FLOOR < size) {
                code = "photo_low_space"; throw new IOException("Insufficient snapshot space");
            }
            // No fallback to a redacted URI when REQUIRE_ORIGINAL fails.
            Uri original = Build.VERSION.SDK_INT >= 29 ? MediaStore.setRequireOriginal(source) : source;
            target = snapshot(dir, request);
            if (!target.createNewFile()) throw new IOException("Snapshot identity already exists");
            created = true;
            long total = 0;
            try (InputStream in = resolver.openInputStream(original);
                 FileOutputStream out = new FileOutputStream(target, false)) {
                if (in == null) throw new IOException("Original unavailable");
                byte[] buffer = new byte[64 * 1024];
                int read;
                while ((read = in.read(buffer)) != -1) {
                    if (cancel.get() || !originalPermission()) throw new SecurityException();
                    if (read == 0) continue;
                    total += read;
                    if (total > size || total > max) throw new IOException("Original length changed");
                    out.write(buffer, 0, read);
                }
                if (total != size || cancel.get() || !originalPermission()) throw new IOException("Incomplete original");
                out.getFD().sync();
            }
            try (Cursor cursor = resolver.query(source, columns.toArray(new String[0]), null, null, null)) {
                if (cursor == null || !cursor.moveToFirst() || cursor.getLong(2) != size ||
                    cursor.getLong(3) != modified || !name.equals(cursor.getString(0)) ||
                    !mime.equals(cursor.getString(1))) throw new IOException("Original changed");
                if (Build.VERSION.SDK_INT >= 29 &&
                    (!Objects.equals(path, cursor.getString(4)) || cursor.getInt(5) != 0))
                    throw new IOException("Original moved");
                if (Build.VERSION.SDK_INT >= 30 && cursor.getInt(6) != 0) throw new IOException("Original trashed");
            }
            if (cancel.get() || !originalPermission()) throw new SecurityException();
            receipt = new HashMap<>();
            receipt.put("requestId",request);receipt.put("path",target.getAbsolutePath());
            receipt.put("size",size);receipt.put("name",name);receipt.put("mimeType",mime);
            receipt.put("modifiedSeconds",modified);receipt.put("relativePath",path);
            success = true;
        } catch (SecurityException e) {
            code = cancel.get() ? "photo_cancelled" : "photo_permission";
        } catch (Exception e) {
            if (cancel.get()) code = "photo_cancelled";
        } finally {
            if (!success && created && target != null) target.delete();
            active.remove(request, cancel);
        }
        final Map<String,Object> output = receipt;
        final String error = code;
        final boolean ok = success;
        main.post(() -> {
            if (ok) result.success(output);
            else result.error(error, "Original export did not complete; source was not modified.", null);
        });
    }
}
