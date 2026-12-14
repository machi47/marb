package com.marb.photos;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.concurrent.atomic.AtomicBoolean;

/** Bounded byte-for-byte copy; caller controls destination commit and cleanup. */
final class OriginalIntegrity {
    private OriginalIntegrity() {}

    static void copy(InputStream source, OutputStream destination, long size,
                     String expectedHash, AtomicBoolean cancelled) throws IOException {
        if (source == null || size <= 0 || expectedHash == null || !expectedHash.matches("[0-9a-f]{64}"))
            throw new IOException("Invalid original receipt");
        final MessageDigest digest;
        try { digest = MessageDigest.getInstance("SHA-256"); }
        catch (NoSuchAlgorithmException e) { throw new IOException("SHA-256 unavailable", e); }
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        for (;;) {
            if (cancelled.get()) throw new IOException("Original copy cancelled");
            int n = source.read(buffer);
            if (n < 0) break;
            if (n == 0) continue;
            if (n > size - total) throw new IOException("Original exceeds its declared length");
            digest.update(buffer, 0, n);
            if (destination != null) destination.write(buffer, 0, n);
            total += n;
        }
        byte[] expected = new byte[32];
        for (int i = 0; i < expected.length; i++)
            expected[i] = (byte) Integer.parseInt(expectedHash.substring(i * 2, i * 2 + 2), 16);
        if (cancelled.get() || total != size || !MessageDigest.isEqual(digest.digest(), expected))
            throw new IOException("Original verification failed");
    }
}
