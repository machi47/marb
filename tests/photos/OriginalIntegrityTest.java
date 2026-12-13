package com.marb.photos;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.concurrent.atomic.AtomicBoolean;

public final class OriginalIntegrityTest {
    private static String hex(byte[] bytes) throws Exception {
        StringBuilder out = new StringBuilder();
        for (byte b : MessageDigest.getInstance("SHA-256").digest(bytes))
            out.append(String.format("%02x", b & 255));
        return out.toString();
    }
    private static void require(boolean value) { if (!value) throw new AssertionError(); }
    private static void rejects(byte[] bytes, long size, String hash, boolean cancel) throws Exception {
        try { OriginalIntegrity.copy(new ByteArrayInputStream(bytes), null, size, hash, new AtomicBoolean(cancel)); }
        catch (IOException expected) { return; }
        throw new AssertionError("Invalid input accepted");
    }
    public static void main(String[] args) throws Exception {
        byte[] fixture = new byte[131073];
        for (int i = 0; i < fixture.length; i++) fixture[i] = (byte) i;
        String hash = hex(fixture);
        ByteArrayOutputStream dest = new ByteArrayOutputStream();
        OriginalIntegrity.copy(new ByteArrayInputStream(fixture), dest, fixture.length, hash, new AtomicBoolean());
        require(Arrays.equals(dest.toByteArray(), fixture));
        OriginalIntegrity.copy(new ByteArrayInputStream(fixture), null, fixture.length, hash, new AtomicBoolean());
        rejects(fixture, fixture.length-1, hash, false);
        rejects(fixture, fixture.length+1, hash, false);
        byte[] corrupted = fixture.clone(); corrupted[65536] ^= 1;
        rejects(corrupted, fixture.length, hash, false);
        rejects(fixture, fixture.length, hash, true);
        rejects(fixture, fixture.length, hash.toUpperCase(), false);
        rejects(fixture, 0, hash, false);
        System.out.println("8 original-integrity cases passed");
    }
}
