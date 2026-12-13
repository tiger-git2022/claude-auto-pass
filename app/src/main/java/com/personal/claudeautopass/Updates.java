package com.personal.claudeautopass;

import android.app.DownloadManager;
import android.content.*;
import android.net.Uri;
import android.os.Environment;
import org.json.*;
import java.io.*;
import java.net.*;
import java.util.ArrayDeque;
import java.util.Locale;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicLong;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

final class Updates {
    static final String REPO = "tiger-git2022/claude-auto-pass";
    static final String PROXY_HOST = "gh.19890704.xyz";
    static final String PROXY_ORIGIN = "https://" + PROXY_HOST;
    static final String PROXY_GITHUB_PREFIX = PROXY_ORIGIN + "/github/";
    static final String RELEASES = "https://github.com/" + REPO + "/releases";
    static final String APK_NAME = "claude-auto-pass.apk";
    private static final long SLOW_WINDOW_MS = 5_000L;
    private static final long SLOW_GRACE_MS = 8_000L;
    private static final long SLOW_MIN_WINDOW_MS = 4_500L;
    private static final long MIN_PROXY_SPEED_BPS = 200L * 1024L;
    private static final int DIRECT_TIMEOUT_MS = 10_000;
    private static final int PROXY_HEADERS_TIMEOUT_MS = 10_000;
    private static final int NORMAL_CONNECT_TIMEOUT_MS = 20_000;
    private static final int NORMAL_READ_TIMEOUT_MS = 30_000;
    private static final Pattern CONTENT_RANGE_PATTERN = Pattern.compile("^bytes\\s+(\\d+)-\\d+/(\\d+|\\*)$", Pattern.CASE_INSENSITIVE);
    private static final Pattern CONTENT_RANGE_STAR_PATTERN = Pattern.compile("^bytes\\s+\\*/(\\d+)$", Pattern.CASE_INSENSITIVE);

    private static final class ProxySlowException extends IOException {
        ProxySlowException(String message) { super(message); }
    }
    static final class Release {
        final String version, notes, url, sha256;
        final long size;
        Release(String version, String notes, String url, String sha256, long size) {
            this.version = version; this.notes = notes; this.url = url; this.sha256 = sha256; this.size = size;
        }
    }
    static Release latest() throws Exception {
        try {
            return latestFrom(PROXY_ORIGIN + "/api/repos/" + REPO + "/releases/latest", true);
        } catch (Exception ignored) {
            return latestFrom("https://api.github.com/repos/" + REPO + "/releases/latest", false);
        }
    }
    private static Release latestFrom(String apiUrl, boolean useProxy) throws Exception {
        HttpURLConnection connection = (HttpURLConnection) new URL(apiUrl).openConnection();
        connection.setConnectTimeout(15000); connection.setReadTimeout(20000);
        connection.setRequestProperty("Accept", "application/vnd.github+json");
        connection.setRequestProperty("User-Agent", "ClaudeAutoPass-Android");
        try {
            int status = connection.getResponseCode();
            if (status == 404) throw new IOException("尚未发布正式版本");
            if (status == 403 || status == 429) throw new IOException("GitHub 请求次数受限，请稍后重试");
            if (status != 200) throw new IOException("GitHub 返回 HTTP " + status);
            ByteArrayOutputStream bytes = new ByteArrayOutputStream();
            try (InputStream in = connection.getInputStream()) {
                byte[] buffer = new byte[8192]; int count;
                while ((count = in.read(buffer)) != -1) {
                    if (bytes.size() + count > 2_000_000) throw new IOException("版本信息过大");
                    bytes.write(buffer, 0, count);
                }
            }
            JSONObject release = new JSONObject(bytes.toString("UTF-8"));
            String version = release.getString("tag_name");
            versionParts(version); // Require the same numeric version format used by the build.
            JSONArray assets = release.getJSONArray("assets");
            for (int i = 0; i < assets.length(); i++) {
                JSONObject asset = assets.getJSONObject(i);
                if (!APK_NAME.equals(asset.optString("name"))) continue;
                String url = asset.getString("browser_download_url");
                URI uri = new URI(url);
                boolean directRepo = "github.com".equals(uri.getHost())
                    && uri.getPath().startsWith("/" + REPO + "/releases/download/");
                boolean proxyRepo = PROXY_HOST.equals(uri.getHost())
                    && uri.getPath().startsWith("/github/" + REPO + "/releases/download/");
                if (!"https".equals(uri.getScheme()) || uri.getUserInfo() != null || (!directRepo && !proxyRepo))
                    throw new IOException("更新地址不属于项目仓库");
                if (useProxy && directRepo) {
                    url = PROXY_GITHUB_PREFIX + url.substring("https://github.com/".length());
                }
                String digest = asset.optString("digest", "");
                if (!digest.matches("sha256:[0-9a-fA-F]{64}")) digest = "";
                return new Release(version, release.optString("body", "暂无更新说明 / No release notes."), url, digest.replace("sha256:", "").toLowerCase(Locale.ROOT), asset.optLong("size", 0));
            }
            throw new IOException("此版本尚未提供 APK，请稍后重试");
        } finally { connection.disconnect(); }
    }
    static int[] versionParts(String version) { return Versioning.parts(version); }
    static boolean newer(String remote, String local) { return Versioning.newer(remote, local); }
    /**
     * Download state shared by every MainActivity instance, so leaving and reopening the app keeps showing it.
     * The APK is fetched by the app itself instead of the system DownloadManager: on some ROMs (seen on vivo
     * OriginOS) DownloadManager leaves GitHub downloads pending at 0 bytes forever.
     */
    static final class Progress {
        volatile boolean running;
        volatile long downloaded, total;
        volatile String error;
    }
    static final Progress PROGRESS = new Progress();
    private static final java.util.concurrent.ExecutorService DOWNLOADER = java.util.concurrent.Executors.newSingleThreadExecutor();
    private static final ScheduledExecutorService SPEED_MONITOR = java.util.concurrent.Executors.newSingleThreadScheduledExecutor(r -> {
        Thread t = new Thread(r, "update-speed-monitor");
        t.setDaemon(true);
        return t;
    });

    /** Starts downloading in the background; returns false when a download is already running. */
    static synchronized boolean download(Context context, Release release) {
        if (PROGRESS.running) return false;
        Context c = context.getApplicationContext();
        PROGRESS.running = true; PROGRESS.downloaded = 0; PROGRESS.total = release.size; PROGRESS.error = null;
        forgetSystemDownload(c);
        // Remembered until the download finishes, so a download cut off by the system killing the app is reported.
        Control.prefs(c).edit().remove("download_file").remove("download_done").putString("download_pending", release.version).apply();
        DOWNLOADER.execute(() -> {
            try {
                File folder = new File(c.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS), "updates");
                if (!folder.isDirectory() && !folder.mkdirs()) throw new IOException("无法创建下载目录");
                File[] old = folder.listFiles();
                if (old != null) for (File f : old) if (f.getName().endsWith(".part")) f.delete();
                // A unique file avoids overwriting an APK that a package installer may still be reading.
                String fileName = "update-" + System.currentTimeMillis() + ".apk";
                File part = new File(folder, fileName + ".part");
                downloadWithFallback(release.url, part, release.size);
                if (release.size > 0 && part.length() != release.size) throw new IOException("下载不完整，请重试");
                if (!part.renameTo(new File(folder, fileName))) throw new IOException("无法保存更新文件");
                Control.prefs(c).edit().putString("download_file", fileName).putString("download_version", release.version)
                    .putString("download_sha256", release.sha256).putBoolean("download_done", true).remove("download_pending").apply();
            } catch (Exception e) {
                PROGRESS.error = e.getMessage() == null ? e.getClass().getSimpleName() : e.getMessage();
                Control.prefs(c).edit().remove("download_pending").apply();
            } finally {
                PROGRESS.running = false;
            }
        });
        return true;
    }

    private static void downloadWithFallback(String url, File part, long expectedSize) throws IOException {
        String directUrl = url.startsWith(PROXY_GITHUB_PREFIX)
            ? "https://github.com/" + url.substring(PROXY_GITHUB_PREFIX.length())
            : null;
        if (part.exists()) part.delete();
        if (directUrl == null) {
            fetch(url, part, expectedSize, false, false, NORMAL_CONNECT_TIMEOUT_MS, NORMAL_READ_TIMEOUT_MS);
            return;
        }
        try {
            fetch(url, part, expectedSize, false, true, PROXY_HEADERS_TIMEOUT_MS, PROXY_HEADERS_TIMEOUT_MS);
        } catch (ProxySlowException slowError) {
            if (Thread.currentThread().isInterrupted()) throw slowError;
            try {
                fetch(directUrl, part, expectedSize, true, false, DIRECT_TIMEOUT_MS, DIRECT_TIMEOUT_MS);
                return;
            } catch (IOException directError) {
                if (Thread.currentThread().isInterrupted()) throw directError;
                fetch(url, part, expectedSize, true, false, NORMAL_CONNECT_TIMEOUT_MS, NORMAL_READ_TIMEOUT_MS);
            }
        } catch (IOException proxyError) {
            if (Thread.currentThread().isInterrupted()) throw proxyError;
            part.delete();
            PROGRESS.downloaded = 0;
            fetch(directUrl, part, expectedSize, false, false, NORMAL_CONNECT_TIMEOUT_MS, NORMAL_READ_TIMEOUT_MS);
        }
    }

    private static long[] parseContentRange(String header) {
        if (header == null || header.trim().isEmpty()) return new long[]{-1L, -1L};
        String trimmed = header.trim();
        Matcher m = CONTENT_RANGE_PATTERN.matcher(trimmed);
        if (m.matches()) {
            long from = Long.parseLong(m.group(1));
            long total = "*".equals(m.group(2)) ? -1L : Long.parseLong(m.group(2));
            return new long[]{from, total};
        }
        Matcher star = CONTENT_RANGE_STAR_PATTERN.matcher(trimmed);
        if (star.matches()) {
            return new long[]{-1L, Long.parseLong(star.group(1))};
        }
        return new long[]{-1L, -1L};
    }

    private static void fetch(
        String url,
        File target,
        long expectedSize,
        boolean resume,
        boolean monitorSpeed,
        int connectTimeoutMs,
        int readTimeoutMs
    ) throws IOException {
        long existing = (resume && target.isFile()) ? target.length() : 0L;
        HttpURLConnection connection = (HttpURLConnection) new URL(url).openConnection();
        connection.setConnectTimeout(connectTimeoutMs);
        connection.setReadTimeout(readTimeoutMs);
        connection.setInstanceFollowRedirects(true); // GitHub redirects release assets to its download host (https).
        connection.setRequestProperty("User-Agent", "ClaudeAutoPass-Android");
        if (existing > 0L) {
            connection.setRequestProperty("Range", "bytes=" + existing + "-");
        }
        ScheduledFuture<?> monitorTask = null;
        boolean retryWithoutRange = false;
        try {
            int status;
            try {
                status = connection.getResponseCode();
            } catch (SocketTimeoutException e) {
                if (monitorSpeed) throw new ProxySlowException("反代首包响应超时");
                throw e;
            }
            if (existing > 0L && status == 416) {
                long[] cr = parseContentRange(connection.getHeaderField("Content-Range"));
                if ((cr[1] > 0L && cr[1] == existing) || (expectedSize > 0L && existing == expectedSize)) {
                    PROGRESS.downloaded = existing;
                    return;
                }
                retryWithoutRange = true;
            }
            if (!retryWithoutRange) {
                if (!"https".equals(connection.getURL().getProtocol())) throw new IOException("下载地址不是 HTTPS");
                long[] cr = parseContentRange(connection.getHeaderField("Content-Range"));
                boolean append = existing > 0L && status == 206 && (cr[0] < 0L || cr[0] == existing);
                if (status != 200 && !(existing > 0L && status == 206)) {
                    throw new IOException("下载返回 HTTP " + status);
                }
                if (existing > 0L && status == 206 && !append) {
                    throw new IOException("服务端返回的 Content-Range 起始偏移不匹配");
                }
                long contentLength = connection.getContentLengthLong();
                long totalLength = append
                    ? (cr[1] > 0L ? cr[1] : (contentLength > 0L ? existing + contentLength : -1L))
                    : contentLength;
                if (totalLength > 0L) PROGRESS.total = totalLength;
                if (totalLength > 100L * 1024 * 1024) throw new IOException("更新文件过大");

                AtomicLong attemptBytes = new AtomicLong(0L);
                AtomicBoolean slowTriggered = new AtomicBoolean(false);
                long startNanos = System.nanoTime();
                if (monitorSpeed) {
                    ArrayDeque<long[]> samples = new ArrayDeque<>();
                    samples.addLast(new long[]{0L, 0L});
                    monitorTask = SPEED_MONITOR.scheduleAtFixedRate(() -> {
                        if (slowTriggered.get()) return;
                        long elapsedMs = (System.nanoTime() - startNanos) / 1_000_000L;
                        long nowBytes = attemptBytes.get();
                        samples.addLast(new long[]{elapsedMs, nowBytes});
                        while (samples.size() >= 2) {
                            long[] first = samples.pollFirst();
                            long[] second = samples.peekFirst();
                            if (second != null && elapsedMs - second[0] >= SLOW_WINDOW_MS) {
                                continue;
                            }
                            samples.addFirst(first);
                            break;
                        }
                        long[] oldest = samples.peekFirst();
                        long dtMs = oldest == null ? 0L : (elapsedMs - oldest[0]);
                        if (elapsedMs >= SLOW_GRACE_MS && dtMs >= SLOW_MIN_WINDOW_MS) {
                            double speed = (nowBytes - oldest[1]) * 1000.0 / dtMs;
                            if (speed < MIN_PROXY_SPEED_BPS) {
                                slowTriggered.set(true);
                                try { connection.disconnect(); } catch (Exception ignored) { }
                            }
                        }
                    }, 1000L, 1000L, TimeUnit.MILLISECONDS);
                }

                long done = append ? existing : 0L;
                PROGRESS.downloaded = done;
                try (InputStream in = connection.getInputStream(); OutputStream out = new FileOutputStream(target, append)) {
                    byte[] buffer = new byte[65536];
                    int count;
                    while (true) {
                        if (Thread.currentThread().isInterrupted()) throw new InterruptedIOException("下载已取消");
                        if (slowTriggered.get()) throw new ProxySlowException("反代下载持续低速");
                        count = in.read(buffer);
                        if (count == -1) break;
                        out.write(buffer, 0, count);
                        done += count;
                        attemptBytes.addAndGet(count);
                        PROGRESS.downloaded = done;
                        if (done > 100L * 1024 * 1024) throw new IOException("更新文件过大");
                    }
                } catch (SocketTimeoutException e) {
                    if (monitorSpeed) throw new ProxySlowException("反代下载停滞超时");
                    throw e;
                } catch (IOException e) {
                    if (slowTriggered.get()) throw new ProxySlowException("反代下载持续低速");
                    throw e;
                }
                if (slowTriggered.get() && (totalLength <= 0L || done < totalLength)) {
                    throw new ProxySlowException("反代下载持续低速");
                }
                if (totalLength > 0L && done < totalLength) {
                    throw new IOException("下载连接提前中断");
                }
            }
        } finally {
            if (monitorTask != null) monitorTask.cancel(false);
            connection.disconnect();
        }
        if (retryWithoutRange) {
            target.delete();
            PROGRESS.downloaded = 0;
            fetch(url, target, expectedSize, false, monitorSpeed, connectTimeoutMs, readTimeoutMs);
        }
    }

    /** Drops a download that older versions queued in the system DownloadManager (it may be stuck). */
    static void forgetSystemDownload(Context c) {
        long id = Control.prefs(c).getLong("download_id", -1);
        if (id == -1) return;
        try { c.getSystemService(DownloadManager.class).remove(id); } catch (RuntimeException ignored) { }
        Control.prefs(c).edit().remove("download_id").apply();
    }

    /** Version whose download was cut off when the app process ended, or null. */
    static String interrupted(Context c) {
        return PROGRESS.running ? null : Control.prefs(c).getString("download_pending", null);
    }

    /** True when a finished, not yet installed download exists. */
    static boolean downloaded(Context c) {
        if (!Control.prefs(c).getBoolean("download_done", false)) return false;
        try { return apk(c).isFile(); } catch (IOException e) { return false; }
    }

    static File apk(Context c) throws IOException {
        String name = Control.prefs(c).getString("download_file", "");
        if (!name.matches("update-[0-9]+\\.apk")) throw new IOException("无有效的更新文件");
        File folder = new File(c.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS), "updates").getCanonicalFile();
        File file = new File(folder, name).getCanonicalFile();
        if (!folder.equals(file.getParentFile()) || !file.isFile()) throw new IOException("找不到更新 APK");
        return file;
    }
    static void verify(Context c) throws Exception {
        File apk = apk(c);
        android.content.pm.PackageInfo archive = c.getPackageManager().getPackageArchiveInfo(apk.getAbsolutePath(), android.content.pm.PackageManager.GET_SIGNING_CERTIFICATES);
        android.content.pm.PackageInfo installed = c.getPackageManager().getPackageInfo(c.getPackageName(), android.content.pm.PackageManager.GET_SIGNING_CERTIFICATES);
        if (archive == null || !c.getPackageName().equals(archive.packageName) || archive.getLongVersionCode() <= installed.getLongVersionCode()) throw new IOException("APK 包名或版本校验失败");
        android.content.pm.Signature[] signatures = archive.signingInfo == null ? null : archive.signingInfo.getApkContentsSigners();
        android.content.pm.Signature[] current = installed.signingInfo == null ? null : installed.signingInfo.getApkContentsSigners();
        if (signatures == null || current == null || !new java.util.HashSet<>(java.util.Arrays.asList(signatures)).equals(new java.util.HashSet<>(java.util.Arrays.asList(current)))) throw new IOException("更新签名与当前版本不一致");
        String expected = Control.prefs(c).getString("download_sha256", "");
        if (!expected.isEmpty()) {
            java.security.MessageDigest digest = java.security.MessageDigest.getInstance("SHA-256");
            try (InputStream in = new FileInputStream(apk)) {
                byte[] buffer = new byte[65536]; int count;
                while ((count = in.read(buffer)) != -1) digest.update(buffer, 0, count);
            }
            StringBuilder actual = new StringBuilder();
            for (byte b : digest.digest()) actual.append(String.format(Locale.ROOT, "%02x", b & 255));
            if (!expected.equals(actual.toString())) throw new IOException("更新文件 SHA-256 校验失败，请重新下载");
        }
    }
}
