package com.marb.photos;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.os.ParcelFileDescriptor;
import android.provider.MediaStore;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.util.HashMap;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

/** Explicit user-initiated restore. Only new, app-owned pending media rows are written. */
final class PhotoRestoreStore {
    static final long MAX = 10L * 1024 * 1024 * 1024;
    private static final long FLOOR = 64L * 1024 * 1024;
    private final Context context;
    PhotoRestoreStore(Context context) { this.context = context; }
    static final class PublishUncertain extends IOException {
        PublishUncertain() { super("Gallery publication could not be confirmed"); }
    }
    private File root() throws IOException {
        File dir = new File(context.getCacheDir().getCanonicalFile(), "marb-photo-restore");
        if ((!dir.isDirectory() && !dir.mkdirs()) || !dir.getCanonicalFile().equals(dir))
            throw new IOException("Restore staging unavailable");
        return dir;
    }
    private File stage(String id) throws IOException {
        if (!UUID.fromString(id).toString().equals(id)) throw new IOException("Invalid restore identity");
        File path = new File(root(), id + ".part");
        if (!path.getCanonicalFile().equals(path)) throw new IOException("Invalid restore stage");
        return path;
    }
    synchronized String allocate(String id, long bytes) throws IOException {
        if (Build.VERSION.SDK_INT < 29 || bytes <= 0 || bytes > MAX)
            throw new IOException("Unsupported restore");
        // Staging and a new gallery copy may coexist on the same volume.
        File dir = root();
        File[] files = dir.listFiles();
        long cutoff = System.currentTimeMillis() - TimeUnit.HOURS.toMillis(24);
        if (files != null) for (File f : files) {
            if (f.getName().matches("[0-9a-f-]{36}\\.part") && f.lastModified() < cutoff &&
                    f.isFile() && f.getCanonicalFile().equals(f)) f.delete();
        }
        if (dir.getUsableSpace() - FLOOR < 2 * bytes)
            throw new IOException("Insufficient restore space");
        File file = stage(id);
        if (!file.createNewFile()) throw new IOException("Restore identity exists");
        return file.getAbsolutePath();
    }
    synchronized void release(String id) throws IOException {
        File file = stage(id);
        if (file.exists() && !file.delete()) throw new IOException("Restore stage could not be removed");
    }
    private static String safeName(String name) throws IOException {
        if (name == null || name.isEmpty() || name.length() > 255 ||
            name.equals(".") || name.equals("..") || name.indexOf('/') >= 0 ||
            name.indexOf('\\') >= 0 || name.codePoints().anyMatch(Character::isISOControl))
            throw new IOException("Invalid original filename");
        return name;
    }
    Map<String,Object> publish(String id, String name, String mime, long size, String hash,
                               long capturedMillis, AtomicBoolean cancelled) throws IOException {
        if (Build.VERSION.SDK_INT < 29 || size <= 0 || size > MAX ||
            mime == null || !mime.matches("(image|video)/[a-zA-Z0-9.+-]+") ||
            mime.equalsIgnoreCase("image/svg+xml") || hash == null || !hash.matches("[0-9a-f]{64}"))
            throw new IOException("Invalid original receipt");
        name = safeName(name);
        File file = stage(id);
        if (!file.isFile() || file.length() != size || cancelled.get())
            throw new IOException("Restore stage unavailable");
        // Verify before creating a gallery row; verify again during copy and readback.
        try (InputStream input = new FileInputStream(file)) {
            OriginalIntegrity.copy(input, null, size, hash, cancelled);
        }
        boolean video = mime.startsWith("video/");
        ContentResolver resolver = context.getContentResolver();
        Uri collection = video ? MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY) :
            MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY);
        ContentValues values = new ContentValues();
        values.put(MediaStore.MediaColumns.DISPLAY_NAME, name);
        values.put(MediaStore.MediaColumns.MIME_TYPE, mime);
        values.put(MediaStore.MediaColumns.RELATIVE_PATH,
            (video ? Environment.DIRECTORY_MOVIES : Environment.DIRECTORY_PICTURES) + "/Marb");
        values.put(MediaStore.MediaColumns.IS_PENDING, 1);
        if (capturedMillis > 0) values.put("datetaken", capturedMillis);
        if (cancelled.get()) throw new IOException("Restore cancelled");
        Uri row = resolver.insert(collection, values);
        if (row == null) throw new IOException("Gallery insert failed");
        boolean publicationAttempted = false;
        try {
            ParcelFileDescriptor descriptor = resolver.openFileDescriptor(row, "w");
            if (descriptor == null) throw new IOException("Gallery destination unavailable");
            try (ParcelFileDescriptor.AutoCloseOutputStream output = new ParcelFileDescriptor.AutoCloseOutputStream(descriptor);
                 InputStream input = new FileInputStream(file)) {
                OriginalIntegrity.copy(input, output, size, hash, cancelled);
                output.flush(); output.getFD().sync();
            }
            // The new pending row belongs to this application. If the OS provides
            // altered/redacted bytes even for this row, verification rejects it.
            try (InputStream readback = resolver.openInputStream(row)) {
                OriginalIntegrity.copy(readback, null, size, hash, cancelled);
            }
            if (cancelled.get()) throw new IOException("Restore cancelled");
            ContentValues ready = new ContentValues();
            ready.put(MediaStore.MediaColumns.IS_PENDING, 0);
            publicationAttempted = true;
            if (resolver.update(row, ready, null, null) != 1) throw new PublishUncertain();
            String display;
            try (Cursor cursor = resolver.query(row, new String[]{MediaStore.MediaColumns.DISPLAY_NAME,
                    MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.IS_PENDING}, null, null, null)) {
                if (cursor == null || !cursor.moveToFirst() || cursor.getLong(1) != size || cursor.getInt(2) != 0)
                    throw new PublishUncertain();
                display = cursor.getString(0);
                if (display == null || cursor.moveToNext()) throw new PublishUncertain();
            }
            Map<String,Object> receipt = new HashMap<>();
            receipt.put("requestId", id); receipt.put("name", display);
            receipt.put("size", size); receipt.put("sha256", hash);
            return receipt;
        } catch (Exception e) {
            // Never delete a row after an ambiguous publication; it may now be a visible user file.
            if (publicationAttempted) throw new PublishUncertain();
            if (e instanceof IOException) throw (IOException)e;
            throw new IOException("Gallery restore failed", e);
        } finally {
            if (!publicationAttempted) {
                try { resolver.delete(row, null, null); } catch (Exception ignored) {}
            }
        }
    }
}
