using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ClaudeAutoPass
{
    sealed class Release
    {
        public string Tag;
        public string Notes;
        public string HtmlUrl;
        public string ExeUrl;
        public string ExeDigest;   // "sha256:<hex>" from GitHub, when provided
        public string SumsUrl;     // SHA256SUMS.txt fallback
    }

    /// <summary>Checks GitHub for newer win-v*-tN releases and replaces this exe in place.</summary>
    static class Updater
    {
        const string ProxyHost = "gh.19890704.xyz";
        const string ProxyOrigin = "https://" + ProxyHost;
        const string ProxyGithubPrefix = ProxyOrigin + "/github/";
        const int SlowWindowMs = 5000;
        const int SlowGraceMs = 8000;
        const int SlowMinWindowMs = 4500;
        const long MinProxySpeedBytesPerSec = 200L * 1024;
        static readonly TimeSpan DirectStallTimeout = TimeSpan.FromSeconds(10);
        static readonly TimeSpan ProxyHeadersTimeout = TimeSpan.FromSeconds(10);
        static readonly HttpClient Http = CreateClient();

        sealed class ProxySlowException : Exception
        {
            public ProxySlowException(string message) : base(message) { }
        }

        static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ClaudeAutoPass-Windows/" + AppInfo.Version);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        /// <summary>Newest Windows release, or null when none is newer than this build.</summary>
        public static async Task<Release> CheckAsync()
        {
            // Prefer our custom Cloudflare Worker proxy for direct access without VPN, then fall back to GitHub directly.
            // Within each host, try the website feed/tags first to avoid the 60 req/hr unauthenticated API rate limit.
            Release best = null;
            try { best = await CheckFromHostAsync(useProxy: true).ConfigureAwait(false); }
            catch (Exception)
            {
                best = await CheckFromHostAsync(useProxy: false).ConfigureAwait(false);
            }
            return best != null && Versioning.IsNewer(best.Tag, AppInfo.Version) ? best : null;
        }

        static async Task<Release> CheckFromHostAsync(bool useProxy)
        {
            string site = (useProxy ? ProxyGithubPrefix : "https://github.com/") + AppInfo.Repo;
            string apiBase = (useProxy ? ProxyOrigin + "/api/repos/" : "https://api.github.com/repos/") + AppInfo.Repo;
            try { return await NewestFromWebsiteAsync(site).ConfigureAwait(false); }
            catch (Exception webError) when (webError is HttpRequestException || webError is TaskCanceledException || webError is System.Xml.XmlException)
            {
                try { return await NewestFromApiAsync(apiBase, useProxy).ConfigureAwait(false); }
                catch (Exception apiError) when (apiError is HttpRequestException || apiError is TaskCanceledException)
                {
                    throw new HttpRequestException($"网页：{webError.Message}；GitHub 接口：{apiError.Message}");
                }
            }
        }

        static async Task<string> GetAsync(string url, string accept)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (accept != null)
                {
                    request.Headers.Accept.Clear();
                    request.Headers.Accept.ParseAdd(accept);
                }
                using (HttpResponseMessage response = await Http.SendAsync(request).ConfigureAwait(false))
                {
                    string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        string reason = response.ReasonPhrase;
                        if ((int)response.StatusCode == 403 && body.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0) reason = "rate limit exceeded";
                        throw new HttpRequestException($"{(int)response.StatusCode} ({reason})");
                    }
                    return body;
                }
            }
        }

        /// <summary>Newest Windows release from the GitHub API (has the exe's SHA-256), or null.</summary>
        internal static async Task<Release> NewestFromApiAsync(string apiBase = null, bool useProxy = false)
        {
            apiBase = apiBase ?? ("https://api.github.com/repos/" + AppInfo.Repo);
            // Android and Windows releases share the list, so read every page instead of trusting the first one.
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            var releases = new List<Dictionary<string, object>>();
            for (int page = 1; page <= 20; page++)
            {
                string json = await GetAsync(apiBase + "/releases?per_page=100&page=" + page, null).ConfigureAwait(false);
                List<Dictionary<string, object>> batch = serializer.Deserialize<ArrayList>(json).OfType<Dictionary<string, object>>().ToList();
                releases.AddRange(batch);
                if (batch.Count < 100) break;
            }
            Release best = null;
            int[] bestVersion = null;
            foreach (Dictionary<string, object> r in releases)
            {
                if (True(r, "draft") || True(r, "prerelease")) continue;
                string tag = Str(r, "tag_name");
                int[] version = Versioning.Parse(tag, true);
                if (version == null || (bestVersion != null && Versioning.Compare(version, bestVersion) <= 0)) continue;
                var release = new Release { Tag = tag, Notes = Str(r, "body"), HtmlUrl = Str(r, "html_url") };
                if (r.TryGetValue("assets", out object assets) && assets is ArrayList list)
                {
                    foreach (Dictionary<string, object> a in list.OfType<Dictionary<string, object>>())
                    {
                        string name = Str(a, "name");
                        if (name == AppInfo.AssetName) { release.ExeUrl = ToProxyUrl(Str(a, "browser_download_url"), useProxy); release.ExeDigest = Str(a, "digest"); }
                        else if (name == "SHA256SUMS.txt") release.SumsUrl = ToProxyUrl(Str(a, "browser_download_url"), useProxy);
                    }
                }
                if (release.ExeUrl == null) continue;
                best = release;
                bestVersion = version;
            }
            return best;
        }

        static string ToProxyUrl(string url, bool useProxy) =>
            useProxy && url != null && url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
                ? ProxyGithubPrefix + url.Substring("https://github.com/".Length)
                : url;

        /// <summary>
        /// Newest complete Windows release from the website instead of the API: the release feed (newest 10 releases, with
        /// notes), or, if none of those is a complete Windows release, the repository's tag list. A release counts only once
        /// its SHA256SUMS.txt downloads and names the exe (a tag can exist before its release has files, or without one when
        /// a build failed); that checksum then verifies the download.
        /// </summary>
        internal static async Task<Release> NewestFromWebsiteAsync(string site = null)
        {
            site = site ?? ("https://github.com/" + AppInfo.Repo);
            var notesByTag = new Dictionary<string, string>();
            string feed = await GetAsync(site + "/releases.atom", "application/atom+xml").ConfigureAwait(false);
            System.Xml.Linq.XNamespace atom = "http://www.w3.org/2005/Atom";
            foreach (System.Xml.Linq.XElement entry in System.Xml.Linq.XDocument.Parse(feed).Root.Elements(atom + "entry"))
            {
                string link = (string)entry.Element(atom + "link")?.Attribute("href") ?? "";
                int at = link.LastIndexOf("/releases/tag/", StringComparison.Ordinal);
                if (at < 0) continue;
                string tag = Uri.UnescapeDataString(link.Substring(at + "/releases/tag/".Length));
                if (Versioning.Parse(tag, true) != null) notesByTag[tag] = HtmlToText((string)entry.Element(atom + "content") ?? "");
            }
            Release best = await NewestCompleteAsync(site, notesByTag.Keys, notesByTag).ConfigureAwait(false);
            if (best != null) return best;

            // Nothing complete among the newest tags (say, several failed builds in a row): report it as a failure so
            // CheckAsync asks the API instead of saying "up to date".
            return await NewestFromTagsAsync(notesByTag, site).ConfigureAwait(false)
                ?? throw new HttpRequestException("网页上没找到带安装文件的 Windows 版本 / no complete Windows release on the website");
        }

        /// <summary>Newest complete Windows release from the repository's tag list (no notes unless given).</summary>
        internal static async Task<Release> NewestFromTagsAsync(Dictionary<string, string> notesByTag, string site = null)
        {
            site = site ?? ("https://github.com/" + AppInfo.Repo);
            // Smart-HTTP ref advertisement: lines like "<sha> refs/tags/win-v1.2.8" (older ones "win-v1.2.7-t1").
            string refs = await GetAsync(site + ".git/info/refs?service=git-upload-pack", null).ConfigureAwait(false);
            var tags = System.Text.RegularExpressions.Regex.Matches(refs, @"refs/tags/(win-v[0-9]+\.[0-9]+\.[0-9]+(?:-t[0-9]+)?)(?![0-9.^-])")
                .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value);
            return await NewestCompleteAsync(site, tags, notesByTag ?? new Dictionary<string, string>()).ConfigureAwait(false);
        }

        /// <summary>Tries the newest few tags in turn and returns the first whose checksum file names the exe.</summary>
        static async Task<Release> NewestCompleteAsync(string site, IEnumerable<string> tags, Dictionary<string, string> notesByTag)
        {
            var newestFirst = tags.Distinct().Where(t => Versioning.Parse(t, true) != null)
                .OrderByDescending(t => t, Comparer<string>.Create((x, y) => Versioning.Compare(Versioning.Parse(x, true), Versioning.Parse(y, true))))
                .Take(5);
            foreach (string tag in newestFirst)
            {
                string escaped = Uri.EscapeDataString(tag);
                var release = new Release
                {
                    Tag = tag,
                    Notes = notesByTag.TryGetValue(tag, out string notes) ? notes : null,
                    HtmlUrl = site + "/releases/tag/" + escaped,
                    ExeUrl = site + "/releases/download/" + escaped + "/" + AppInfo.AssetName,
                    SumsUrl = site + "/releases/download/" + escaped + "/SHA256SUMS.txt",
                };
                string sums;
                try { sums = await GetAsync(release.SumsUrl, null).ConfigureAwait(false); }
                catch (HttpRequestException) { continue; } // no files (yet) for this tag
                string hex = ChecksumFor(sums);
                if (hex == null) continue;
                release.ExeDigest = "sha256:" + hex;
                return release;
            }
            return null;
        }

        static string ChecksumFor(string sums) =>
            sums.Split('\n').Select(l => l.Trim().Split(new[] { ' ', '*' }, StringSplitOptions.RemoveEmptyEntries))
                .Where(p => p.Length == 2 && p[1] == AppInfo.AssetName).Select(p => p[0].ToLowerInvariant()).FirstOrDefault();

        internal static string GetForTest(string url) => GetAsync(url, null).GetAwaiter().GetResult();

        /// <summary>Plain text from the feed's HTML release notes.</summary>
        internal static string HtmlToText(string html)
        {
            string text = System.Text.RegularExpressions.Regex.Replace(html, @"<li[^>]*>", "- ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            text = System.Text.RegularExpressions.Regex.Replace(text, @"<br\s*/?>|</(p|li|h[1-6]|ul|ol|div)>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "");
            text = WebUtility.HtmlDecode(text);
            text = System.Text.RegularExpressions.Regex.Replace(text, @"[ \t]+\n", "\n");
            return System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        }

        static bool True(Dictionary<string, object> d, string key) => d.TryGetValue(key, out object v) && v is bool b && b;
        static string Str(Dictionary<string, object> d, string key) => d.TryGetValue(key, out object v) ? v as string : null;

        static void RequireRepoUrl(string url)
        {
            var uri = new Uri(url);
            bool directRepo = uri.Host == "github.com" && uri.AbsolutePath.StartsWith("/" + AppInfo.Repo + "/releases/download/", StringComparison.Ordinal);
            bool proxyRepo = uri.Host == ProxyHost && uri.AbsolutePath.StartsWith("/github/" + AppInfo.Repo + "/releases/download/", StringComparison.Ordinal);
            if (uri.Scheme != "https" || (!directRepo && !proxyRepo))
                throw new InvalidDataException("更新地址不属于项目仓库 / Update URL is outside the project repository");
        }

        static string DirectGitHubUrl(string url) =>
            url != null && url.StartsWith(ProxyGithubPrefix, StringComparison.OrdinalIgnoreCase)
                ? "https://github.com/" + url.Substring(ProxyGithubPrefix.Length)
                : null;

        /// <summary>Downloads and verifies the new exe, returning its temporary path.</summary>
        public static async Task<string> DownloadAsync(Release release, IProgress<int> progress, CancellationToken cancellationToken = default)
        {
            RequireRepoUrl(release.ExeUrl);
            string expected = release.ExeDigest != null && release.ExeDigest.StartsWith("sha256:", StringComparison.Ordinal)
                ? release.ExeDigest.Substring(7).ToLowerInvariant() : null;
            if (expected == null && release.SumsUrl != null)
            {
                RequireRepoUrl(release.SumsUrl);
                string sums;
                try { sums = await Http.GetStringAsync(release.SumsUrl).ConfigureAwait(false); }
                catch (Exception) when (!cancellationToken.IsCancellationRequested && DirectGitHubUrl(release.SumsUrl) != null)
                {
                    sums = await Http.GetStringAsync(DirectGitHubUrl(release.SumsUrl)).ConfigureAwait(false);
                }
                expected = ChecksumFor(sums);
            }
            if (expected == null) throw new InvalidDataException("缺少 SHA-256 校验值 / Missing SHA-256 checksum");

            string target = Path.Combine(Path.GetTempPath(), "claude-auto-pass-" + release.Tag + ".exe");
            await DownloadWithFallbackAsync(release.ExeUrl, target, progress, cancellationToken).ConfigureAwait(false);
            string actual;
            using (var sha = SHA256.Create())
            using (FileStream file = File.OpenRead(target))
                actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
            if (actual != expected)
            {
                File.Delete(target);
                throw new InvalidDataException("SHA-256 校验失败 / SHA-256 mismatch");
            }
            return target;
        }

        static async Task DownloadWithFallbackAsync(string url, string target, IProgress<int> progress, CancellationToken cancellationToken)
        {
            string directUrl = DirectGitHubUrl(url);
            if (File.Exists(target)) File.Delete(target);
            if (directUrl == null)
            {
                await DownloadFileAsync(url, target, progress, resume: false, monitorSpeed: false, stallTimeout: null, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                await DownloadFileAsync(url, target, progress, resume: false, monitorSpeed: true, stallTimeout: null, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ProxySlowException)
            {
                try
                {
                    await DownloadFileAsync(directUrl, target, progress, resume: true, monitorSpeed: false, stallTimeout: DirectStallTimeout, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    await DownloadFileAsync(url, target, progress, resume: true, monitorSpeed: false, stallTimeout: null, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                if (File.Exists(target)) File.Delete(target);
                await DownloadFileAsync(directUrl, target, progress, resume: false, monitorSpeed: false, stallTimeout: null, cancellationToken).ConfigureAwait(false);
            }
        }

        static async Task DownloadFileAsync(
            string url,
            string target,
            IProgress<int> progress,
            bool resume,
            bool monitorSpeed,
            TimeSpan? stallTimeout,
            CancellationToken cancellationToken)
        {
            long existing = resume && File.Exists(target) ? new FileInfo(target).Length : 0;
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (existing > 0)
                    request.Headers.Range = new RangeHeaderValue(existing, null);

                TimeSpan? headersTimeout = stallTimeout ?? (monitorSpeed ? ProxyHeadersTimeout : (TimeSpan?)null);
                HttpResponseMessage response = null;
                Stream input = null;

                using (var headersCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    if (headersTimeout.HasValue)
                        headersCts.CancelAfter(headersTimeout.Value);
                    try
                    {
                        response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && headersCts.IsCancellationRequested)
                    {
                        if (monitorSpeed)
                            throw new ProxySlowException("反代首包响应超时 / Proxy first-byte timeout");
                        throw new TimeoutException("直连 GitHub 首包响应超时 / Direct GitHub first-byte timeout");
                    }
                }

                bool retryWithoutRange = false;
                try
                {
                    if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        long? rangeLength = response.Content.Headers.ContentRange?.Length;
                        if (rangeLength.HasValue && rangeLength.Value == existing)
                        {
                            progress?.Report(100);
                            return;
                        }
                        retryWithoutRange = true;
                    }

                    if (!retryWithoutRange)
                    {
                        response.EnsureSuccessStatusCode();

                        ContentRangeHeaderValue contentRange = response.Content.Headers.ContentRange;
                        bool append = existing > 0
                            && response.StatusCode == HttpStatusCode.PartialContent
                            && (contentRange == null || !contentRange.From.HasValue || contentRange.From.Value == existing);
                        if (existing > 0 && response.StatusCode == HttpStatusCode.PartialContent && !append)
                            throw new IOException("服务端返回的 Content-Range 起始偏移不匹配 / Unexpected Content-Range offset");

                        long read = append ? existing : 0;
                        long total = append
                            ? (contentRange?.Length ?? (response.Content.Headers.ContentLength.HasValue ? existing + response.Content.Headers.ContentLength.Value : -1))
                            : (response.Content.Headers.ContentLength ?? -1);

                        input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        var sw = Stopwatch.StartNew();
                        long sessionBytes = 0;
                        int slowTriggered = 0;
                        bool stallTriggered = false;

                        using (var abortCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                        using (abortCts.Token.Register(() =>
                        {
                            try { input?.Dispose(); } catch { }
                            try { response?.Dispose(); } catch { }
                        }))
                        {
                            Timer speedTimer = null;
                            var samples = new List<(long Ms, long Bytes)> { (0, 0) };
                            bool timerStopped = false;
                            try
                            {
                                if (monitorSpeed)
                                {
                                    speedTimer = new Timer(_ =>
                                    {
                                        lock (samples)
                                        {
                                            if (timerStopped || Volatile.Read(ref slowTriggered) != 0) return;
                                            long elapsedMs = sw.ElapsedMilliseconds;
                                            long nowBytes = Interlocked.Read(ref sessionBytes);
                                            samples.Add((elapsedMs, nowBytes));
                                            while (samples.Count >= 2 && elapsedMs - samples[1].Ms >= SlowWindowMs)
                                                samples.RemoveAt(0);
                                            long dtMs = elapsedMs - samples[0].Ms;
                                            if (elapsedMs >= SlowGraceMs && dtMs >= SlowMinWindowMs)
                                            {
                                                double speed = (nowBytes - samples[0].Bytes) * 1000.0 / dtMs;
                                                if (speed < MinProxySpeedBytesPerSec)
                                                {
                                                    Interlocked.Exchange(ref slowTriggered, 1);
                                                    try { abortCts.Cancel(); } catch (ObjectDisposedException) { }
                                                }
                                            }
                                        }
                                    }, null, 1000, 1000);
                                }

                                long lastResetMs = -1000;
                                if (stallTimeout.HasValue)
                                {
                                    abortCts.CancelAfter(stallTimeout.Value);
                                    lastResetMs = 0;
                                }

                                if (total > 0 && read > 0)
                                    progress?.Report((int)Math.Min(100, read * 100 / total));

                                using (var output = new FileStream(target, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                                {
                                    var buffer = new byte[81920];
                                    int n;
                                    while (true)
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        if (Volatile.Read(ref slowTriggered) != 0)
                                            throw new ProxySlowException("反代下载持续低速 / Proxy speed below threshold");

                                        try
                                        {
                                            n = await input.ReadAsync(buffer, 0, buffer.Length, abortCts.Token).ConfigureAwait(false);
                                        }
                                        catch (Exception) when (cancellationToken.IsCancellationRequested)
                                        {
                                            throw new OperationCanceledException(cancellationToken);
                                        }
                                        catch (Exception) when (Volatile.Read(ref slowTriggered) != 0)
                                        {
                                            throw new ProxySlowException("反代下载持续低速 / Proxy speed below threshold");
                                        }
                                        catch (Exception) when (stallTimeout.HasValue && abortCts.IsCancellationRequested)
                                        {
                                            stallTriggered = true;
                                            throw new TimeoutException("下载停滞超时 / Download stalled");
                                        }

                                        if (n <= 0) break;

                                        await output.WriteAsync(buffer, 0, n).ConfigureAwait(false);
                                        read += n;
                                        Interlocked.Add(ref sessionBytes, n);

                                        if (stallTimeout.HasValue)
                                        {
                                            long nowMs = sw.ElapsedMilliseconds;
                                            if (nowMs - lastResetMs >= 500)
                                            {
                                                try { abortCts.CancelAfter(stallTimeout.Value); } catch (ObjectDisposedException) { }
                                                lastResetMs = nowMs;
                                            }
                                        }

                                        if (total > 0)
                                            progress?.Report((int)Math.Min(100, read * 100 / total));
                                    }
                                }

                                if (Volatile.Read(ref slowTriggered) != 0 && (total <= 0 || read < total))
                                    throw new ProxySlowException("反代下载持续低速 / Proxy speed below threshold");
                                if (stallTriggered && (total <= 0 || read < total))
                                    throw new TimeoutException("下载停滞超时 / Download stalled");
                                if (total > 0 && read < total)
                                    throw new IOException("下载连接提前中断 / Premature end of stream");
                            }
                            finally
                            {
                                lock (samples) { timerStopped = true; }
                                speedTimer?.Dispose();
                            }
                        }
                    }
                }
                finally
                {
                    try { input?.Dispose(); } catch { }
                    try { response?.Dispose(); } catch { }
                }

                if (retryWithoutRange)
                {
                    if (File.Exists(target)) File.Delete(target);
                    await DownloadFileAsync(url, target, progress, resume: false, monitorSpeed: monitorSpeed, stallTimeout: stallTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Swaps the running exe for the downloaded one and starts it. Windows allows renaming a running exe.</summary>
        public static void Install(string downloaded)
        {
            string current = System.Windows.Forms.Application.ExecutablePath;
            string old = current + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(current, old);
            try { File.Move(downloaded, current); }
            catch
            {
                File.Move(old, current);
                throw;
            }
            Process.Start(new ProcessStartInfo(current, "--updated") { UseShellExecute = false });
        }

        /// <summary>Removes the previous exe left behind by an update.</summary>
        public static void CleanUp()
        {
            string old = System.Windows.Forms.Application.ExecutablePath + ".old";
            for (int i = 0; i < 20 && File.Exists(old); i++)
            {
                try { File.Delete(old); }
                catch (IOException) { System.Threading.Thread.Sleep(250); }
                catch (UnauthorizedAccessException) { System.Threading.Thread.Sleep(250); }
            }
        }
    }
}
