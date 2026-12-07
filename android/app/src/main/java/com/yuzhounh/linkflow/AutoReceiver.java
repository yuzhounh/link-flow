package com.yuzhounh.linkflow;

import android.app.Activity;
import android.content.SharedPreferences;
import android.net.Uri;
import org.json.*;
import java.net.HttpURLConnection;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.Map;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

/** Persistent catch-up cursor; Android DownloadManager owns transfers, including in background. */
final class AutoReceiver {
    private final Activity activity;
    private final FileDownloads downloads;
    private final SharedPreferences prefs;
    private final AtomicBoolean running = new AtomicBoolean();
    private final AtomicBoolean requested = new AtomicBoolean();
    private volatile boolean closed;
    private volatile String pairing = "", agent = "";
    AutoReceiver(Activity activity, FileDownloads downloads) {
        this.activity = activity; this.downloads = downloads;
        prefs = activity.getSharedPreferences("receive-cursors", Activity.MODE_PRIVATE);
    }
    void refresh(String link, String userAgent) {
        if (closed || link.isEmpty()) return;
        pairing = link; agent = userAgent; requested.set(true);
        if (!running.compareAndSet(false, true)) return;
        new Thread(() -> {
            try {
                while (!closed && requested.getAndSet(false)) {
                    try { catchUp(pairing, agent); } catch (Exception ignored) { /* Next reconnect retries without advancing the cursor. */ }
                }
            } finally {
                running.set(false);
                if (!closed && requested.get()) refresh(pairing, agent);
            }
        }, "LinkFlowReceive").start();
    }
    private JSONObject get(Uri endpoint, String token) throws Exception {
        HttpURLConnection connection = (HttpURLConnection)new java.net.URL(endpoint.toString()).openConnection();
        try {
            connection.setConnectTimeout(8000); connection.setReadTimeout(10000);
            connection.setInstanceFollowRedirects(false);
            connection.setRequestProperty("X-LinkFlow-Token", token);
            if (connection.getResponseCode() != 200) throw new java.io.IOException("receive sync unavailable");
            java.io.ByteArrayOutputStream bytes = new java.io.ByteArrayOutputStream();
            try (java.io.InputStream input = connection.getInputStream()) {
                byte[] buffer = new byte[8192]; int count;
                while ((count = input.read(buffer)) != -1) {
                    if (bytes.size() + count > 2097152) throw new java.io.IOException("response limit");
                    bytes.write(buffer, 0, count);
                }
            }
            JSONObject result = new JSONObject(bytes.toString("UTF-8"));
            if (!"ok".equals(result.optString("status"))) throw new java.io.IOException("invalid response");
            return result;
        } finally { connection.disconnect(); }
    }
    private void catchUp(String link, String userAgent) throws Exception {
        Uri base = Uri.parse(link);
        String token = base.getQueryParameter("token");
        if (token == null) return;
        String key = android.util.Base64.encodeToString(java.security.MessageDigest.getInstance("SHA-256")
            .digest(link.getBytes(java.nio.charset.StandardCharsets.UTF_8)), android.util.Base64.NO_WRAP);
        Uri api = base.buildUpon().path("/api/messages").clearQuery().fragment(null).build();
        long timestamp = prefs.getLong(key, -1);
        if (timestamp < 0) {
            long cursor = get(api.buildUpon().appendQueryParameter("receive_cursor", "1").build(), token).getLong("cursor");
            if (!prefs.edit().putLong(key, cursor).commit()) throw new java.io.IOException("receive checkpoint");
            return; // Do not bulk-download pre-existing history on first enablement.
        }
        String pendingPrefix = key + ":pending:";
        var checked = new HashSet<String>();
        for (Map.Entry<String, ?> entry : prefs.getAll().entrySet()) {
            if (closed || !pairing.equals(link)) return;
            if (entry.getKey().startsWith(pendingPrefix) && entry.getValue() instanceof Long) {
                String path = entry.getKey().substring(pendingPrefix.length());
                reconcile(link, base, token, userAgent, entry.getKey(), path, (Long) entry.getValue());
                checked.add(path);
            }
        }

        // Repeat the last millisecond on the next sync, in case another upload committed with the
        // same timestamp after the query. The download ID prevents repeating a stored transfer.
        String afterId = "";
        while (!closed && pairing.equals(link)) {
            JSONArray rows = get(api.buildUpon().appendQueryParameter("receive_after", Long.toString(timestamp))
                .appendQueryParameter("after_id", afterId).build(), token).getJSONArray("messages");
            if (rows.length() == 0) return;

            var paths = new LinkedHashSet<String>();
            SharedPreferences.Editor checkpoint = prefs.edit();
            for (int i = 0; i < rows.length(); i++) {
                JSONObject row = rows.getJSONObject(i);
                String path = row.getString("file_path");
                timestamp = row.getLong("timestamp"); afterId = row.getString("id");
                if (!path.isEmpty() && checked.add(path)) {
                    paths.add(path);
                    checkpoint.putLong(pendingPrefix + path, -1);
                }
            }
            // Every file covered by the cursor is already stored in the queue before contacting
            // the system download service, even if the process exits before enqueueing a file.
            if (!checkpoint.putLong(key, timestamp).commit()) throw new java.io.IOException("receive checkpoint");
            for (String path : paths) {
                if (closed || !pairing.equals(link)) return;
                reconcile(link, base, token, userAgent, pendingPrefix + path, path, -1);
            }
            if (rows.length() < 200) return;
        }
    }

    private void reconcile(String link, Uri base, String token, String userAgent, String pendingKey,
                           String path, long pendingId) throws Exception {
        Uri file = base.buildUpon().path("/files/" + path).clearQuery().fragment(null).build();
        FutureTask<FileDownloads.AutomaticDownload> request = new FutureTask<>(() ->
            !closed && pairing.equals(link) ? downloads.receive(file, token, userAgent, pendingId) : null);
        activity.runOnUiThread(request);
        FileDownloads.AutomaticDownload result;
        try { result = request.get(15, TimeUnit.SECONDS); }
        catch (java.util.concurrent.TimeoutException timeout) { request.cancel(false); throw timeout; }
        if (result == null) return;
        if (result.finished) prefs.edit().remove(pendingKey).apply();
        else if (result.id != pendingId) prefs.edit().putLong(pendingKey, result.id).apply();
    }
    void close() { closed = true; }
}
