using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAICompanion
{
    /// <summary>Bounded, hash-verified download primitives shared by pet and fortune catalogs.</summary>
    internal static class SecureDownload
    {
        private static readonly Regex SafeIdPattern =
            new Regex(@"\A[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9])?\z",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex RefPattern =
            new Regex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant);

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly TimeSpan DownloadDeadline = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The catalog fetch: one 60-second end-to-end deadline, as it always had. catalog.json is bounded at
        /// 512 KB, so a deadline sized by its length would never exceed the floor, and a stall timer inside a
        /// 60-second whole would only change which words a dead connection fails with.
        /// </summary>
        internal static readonly DownloadLimits CatalogLimits =
            new DownloadLimits("Catalog", DownloadDeadline, TimeSpan.Zero, 0);

        /// <summary>
        /// Every asset the catalog lists (modules, pets, packs; RemoteCatalogClient.DownloadVerifiedAsync):
        /// a STALL timeout, no bytes for 30 seconds, plus an overall cap sized by the response's declared
        /// length at 256 KiB/s, never below the catalog's 60 seconds (feature/host-catalog,
        /// N-catalog-insight-03). The one 60-second deadline used to bound these too, so the 30,481,345-byte
        /// fortunes.zip failed on any link slower than about 4.1 Mbit/s, with the catalog's words as its reason;
        /// sized, it gets 117 seconds, about 2.1 Mbit/s. The stall timer is what ends a dead connection; the
        /// cap only stops a server that keeps a download alive by trickling, so it can be generous.
        /// </summary>
        internal static readonly DownloadLimits AssetLimits =
            new DownloadLimits("Download", DownloadDeadline, TimeSpan.FromSeconds(30), 256 * 1024);

        /// <summary>
        /// The pause before the one retry a status-less failure gets (N-catalog-insight-02): long enough for a
        /// reset connection or a DNS hiccup to clear, short against every deadline here.
        /// </summary>
        internal static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// How long one download may take. <see cref="Deadline"/> is the end-to-end deadline, and the floor of
        /// the overall cap when <see cref="BytesPerSecond"/> sizes it by length; <see cref="Stall"/>, when
        /// positive, fails a download that receives nothing for that long, headers and body alike.
        /// </summary>
        internal sealed class DownloadLimits
        {
            internal static readonly TimeSpan MaximumDeadline = TimeSpan.FromHours(1);

            /// <summary>What the refusals of the shared response handler call this request: "Catalog" or
            /// "Download" (N-host-catalog-01). The catalog fetch and every asset download run through one handler,
            /// so a module download refused for a redirect or its size used to say "Catalog redirects are not
            /// permitted." to a user who had pressed Install. Carried by the limits because they are the one thing
            /// that already tells the two kinds apart, as <see cref="DeadlineReason"/> does for the deadline.
            /// Refused alternative: generic words for both, which would also change what the catalog says.</summary>
            internal readonly string Subject;
            internal readonly TimeSpan Deadline;
            internal readonly TimeSpan Stall;
            internal readonly long BytesPerSecond;

            internal DownloadLimits(string subject, TimeSpan deadline, TimeSpan stall, long bytesPerSecond)
            {
                if (string.IsNullOrWhiteSpace(subject)) throw new ArgumentException("A subject is required.", "subject");
                if (deadline <= TimeSpan.Zero || deadline > MaximumDeadline)
                    throw new ArgumentOutOfRangeException("deadline");
                if (stall < TimeSpan.Zero || stall > MaximumDeadline)
                    throw new ArgumentOutOfRangeException("stall");
                if (bytesPerSecond < 0) throw new ArgumentOutOfRangeException("bytesPerSecond");
                Subject = subject;
                Deadline = deadline;
                Stall = stall;
                BytesPerSecond = bytesPerSecond;
            }

            internal bool ScalesWithSize { get { return BytesPerSecond > 0; } }

            /// <summary>The overall cap for a body of <paramref name="bytes"/>: its time at
            /// <see cref="BytesPerSecond"/>, never below <see cref="Deadline"/> nor above an hour.</summary>
            internal TimeSpan OverallFor(long bytes)
            {
                if (!ScalesWithSize || bytes <= 0) return Deadline;
                double seconds = bytes / (double)BytesPerSecond;
                if (seconds >= MaximumDeadline.TotalSeconds) return MaximumDeadline;
                TimeSpan sized = TimeSpan.FromSeconds(seconds);
                return sized > Deadline ? sized : Deadline;
            }

            /// <summary>The reason a download past its overall cap fails with. The catalog keeps its own
            /// words; an asset's name the time it was given, because that is what a slow link has to beat.</summary>
            internal string DeadlineReason(TimeSpan overall)
            {
                if (!ScalesWithSize) return "Catalog download exceeded its end-to-end deadline.";
                return "The download took longer than the " + Seconds(overall) + " allowed for it and was stopped.";
            }

            internal string StallReason()
            {
                return "No data arrived for " + Seconds(Stall) + ", so the download was stopped.";
            }

            private static string Seconds(TimeSpan span)
            {
                long seconds = Math.Max(1L, (long)Math.Ceiling(span.TotalSeconds));
                return seconds.ToString(CultureInfo.InvariantCulture) + (seconds == 1 ? " second" : " seconds");
            }
        }

        // TryValidatePinnedRawGitHubUrl and its 40-hex CommitPattern were here: the validator for the
        // pre-1.0 embedded, commit-pinned packs.json. Nothing in production has checked a URL against it
        // since the catalog moved to branch-pinned URLs anchored by SHA-256 (below); only two
        // SecuritySelfTest assertions still reached it, and they went with it (F296).

        /// <summary>
        /// Validate a direct raw.githubusercontent.com URL whose ref is a branch or tag (or a commit)
        /// rather than a pinned commit. Used for the runtime-fetched catalog and the assets it lists,
        /// whose integrity is anchored by a separate SHA-256 rather than by an immutable commit pin.
        /// </summary>
        public static bool TryValidateBranchRawGitHubUrl(
            string value,
            string owner,
            string repository,
            out Uri uri,
            out string error)
        {
            uri = null;
            error = null;

            Uri candidate;
            if (string.IsNullOrWhiteSpace(value) ||
                !Uri.TryCreate(value.Trim(), UriKind.Absolute, out candidate))
            {
                error = "Catalog URL is not an absolute URI.";
                return false;
            }

            if (!string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(candidate.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                !candidate.IsDefaultPort ||
                !string.IsNullOrEmpty(candidate.UserInfo) ||
                !string.IsNullOrEmpty(candidate.Query) ||
                !string.IsNullOrEmpty(candidate.Fragment))
            {
                error = "Catalog assets must use a direct HTTPS raw.githubusercontent.com URL.";
                return false;
            }

            string[] parts = candidate.AbsolutePath.Trim('/').Split('/');
            if (parts.Length < 4 ||
                !string.Equals(parts[0], owner, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(parts[1], repository, StringComparison.OrdinalIgnoreCase) ||
                !RefPattern.IsMatch(parts[2]))
            {
                error = "Catalog assets must be hosted at owner/repo/<branch>/... on raw.githubusercontent.com.";
                return false;
            }

            foreach (string segment in parts)
                if (segment.Length == 0 || segment == "." || segment == "..")
                {
                    error = "Catalog asset URL contains an invalid path segment.";
                    return false;
                }

            uri = candidate;
            return true;
        }

        public static bool IsSafeId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || !SafeIdPattern.IsMatch(value)) return false;
            string trimmed = value.Trim();
            if (trimmed == "." || trimmed == "..") return false;

            return !IsReservedDeviceName(trimmed);
        }

        internal static bool IsReservedDeviceName(string value)
        {
            string name = value.Split('.')[0].TrimEnd(' ').ToUpperInvariant()
                .Replace('¹', '1').Replace('²', '2').Replace('³', '3');
            switch (name)
            {
                case "CON":
                case "CONIN$":
                case "CONOUT$":
                case "PRN":
                case "AUX":
                case "NUL":
                case "COM1":
                case "COM2":
                case "COM3":
                case "COM4":
                case "COM5":
                case "COM6":
                case "COM7":
                case "COM8":
                case "COM9":
                case "LPT1":
                case "LPT2":
                case "LPT3":
                case "LPT4":
                case "LPT5":
                case "LPT6":
                case "LPT7":
                case "LPT8":
                case "LPT9":
                    return true;
                default:
                    return false;
            }
        }

        // ResolveContainedFile was removed 2026-09-17. It had no caller, and it was the worst kind
        // of dead code to leave: it threw "Catalog destination escapes the data directory.", so a
        // reviewer read it and concluded catalog writes were containment-checked through here.
        //
        // The containment check IS performed, just not by this. Every catalog destination goes
        // through a per-id DIRECTORY, not the flat root\<id><ext> this built, and each of the three
        // call paths does its own IsSafeId -> GetFullPath -> StartsWith(root) -> throw:
        //
        //     CompanionProvenance.SafeLibraryDirectory  (pet installs from CompanionHost and downloads from
        //                                               the pane; one helper since F337, two copies before)
        //     ModulesPaneControl.SafeModuleDir         (module installs)
        //
        // Wiring this in at those sites would have been a strictly WEAKER check anyway, since the
        // filename there is a hardcoded literal containing no id.

        /// <summary>The catalog fetch: <see cref="CatalogLimits"/>, through the production handler. <paramref name="proxySignIn"/>
        /// is true only for the host's own Check, Install and Update buttons (N-audit-1106-387, revised).</summary>
        public static Task<byte[]> DownloadBytesAsync(Uri uri, int maximumBytes, bool proxySignIn, CancellationToken ct)
        {
            return DownloadBytesAsync(uri, maximumBytes, CatalogLimits, null, proxySignIn, ct);
        }

        /// <summary>As below, sending no proxy sign-in: what every self-test transport call means.</summary>
        internal static Task<byte[]> DownloadBytesAsync(
            Uri uri,
            int maximumBytes,
            DownloadLimits limits,
            HttpMessageHandler transport,
            CancellationToken ct)
        {
            return DownloadBytesAsync(uri, maximumBytes, limits, transport, false, ct);
        }

        /// <summary>
        /// One bounded GET of <paramref name="uri"/> under <paramref name="limits"/>. <paramref name="transport"/>
        /// is null in production, which builds <see cref="CreateHandler"/>'s handler for this call; a self-test
        /// passes a fake, so the rest of the path it drives is the production one.
        /// </summary>
        /// <param name="proxySignIn">Whether a proxy's 407 is answered with the user's Windows sign-in: an explicit opt-in
        /// each call names, true only for the host's own Check, Install and Update buttons (N-audit-1106-387, revised: an
        /// ambient mark reached every module action and could outlive it). False everywhere else, a module's call included.</param>
        internal static async Task<byte[]> DownloadBytesAsync(
            Uri uri,
            int maximumBytes,
            DownloadLimits limits,
            HttpMessageHandler transport,
            bool proxySignIn,
            CancellationToken ct)
        {
            if (uri == null) throw new ArgumentNullException("uri");
            if (maximumBytes < 1) throw new ArgumentOutOfRangeException("maximumBytes");

            bool credentials = proxySignIn;
            HttpClientHandler owned = transport == null ? CreateHandler(proxySignIn) : null;
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    return await DownloadBytesAsync(
                        transport ?? owned,
                        request,
                        maximumBytes,
                        limits,
                        ct).ConfigureAwait(false);
                }
            }
            // A proxy that asked for a sign-in this download did not send (N-audit-1106-387): said as that, so the pane
            // can name the button that sends it instead of "the server answered, try again in a few minutes".
            catch (HttpRequestException failure) when (!credentials && IsProxySignInRequest(failure))
            {
                throw new ProxySignInWithheldException(failure);
            }
            finally
            {
                if (owned != null) owned.Dispose();
            }
        }

        /// <summary>
        /// The handler every production download uses. Redirects and cookies stay off. DefaultProxyCredentials
        /// answers a proxy that demands authentication (a 407) with the signed-in user's Windows credentials,
        /// which is what a corporate proxy expects; until feature/host-catalog it was answered with none, so
        /// such a proxy failed every catalog fetch (N-catalog-insight-04). The credentials go to the system
        /// proxy only: UseDefaultCredentials, which would offer them to raw.githubusercontent.com itself, stays
        /// false. No authenticating proxy was reachable when this was written, so the setting is asserted by
        /// --security-selftest and the 407 exchange itself is unverified here.
        ///
        /// Only when <paramref name="proxySignIn"/> (N-audit-1106-387, revised 2026-11-28): the host's own Check, Install and
        /// Update buttons pass it; a download the app starts on its own (the launch checks, a pane's fetch as it opens) and
        /// every module's call send none, so a proxy found by auto-detection on an untrusted network cannot collect an NTLM
        /// exchange without the user pressing one of those buttons.
        /// </summary>
        internal static HttpClientHandler CreateHandler(bool proxySignIn)
        {
            return new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                DefaultProxyCredentials = proxySignIn ? CredentialCache.DefaultCredentials : null
            };
        }

        /// <summary>
        /// A proxy asking for a sign-in: a 407 answer, or the tunnel to an https server refused with 407 (which
        /// SocketsHttpHandler reports as a proxy tunnel error naming the status). Unverified against a real
        /// authenticating proxy, as above.
        /// </summary>
        internal static bool IsProxySignInRequest(HttpRequestException failure)
        {
            if (failure == null) return false;
            if (failure.StatusCode == HttpStatusCode.ProxyAuthenticationRequired) return true;
            return failure.HttpRequestError == HttpRequestError.ProxyTunnelError &&
                   (failure.Message ?? "").IndexOf("407", StringComparison.Ordinal) >= 0;
        }

        /// <summary>The catalog's deadline shape with a test-sized deadline: what CheckSecureDownloadDeadline
        /// drives.</summary>
        internal static async Task<byte[]> DownloadBytesAsync(
            HttpMessageHandler handler,
            HttpRequestMessage request,
            int maximumBytes,
            TimeSpan deadline,
            CancellationToken ct)
        {
            return await DownloadBytesAsync(
                handler,
                request,
                maximumBytes,
                new DownloadLimits("Catalog", deadline, TimeSpan.Zero, 0),
                ct).ConfigureAwait(false);
        }

        internal static async Task<byte[]> DownloadBytesAsync(
            HttpMessageHandler handler,
            HttpRequestMessage request,
            int maximumBytes,
            DownloadLimits limits,
            CancellationToken ct)
        {
            if (handler == null) throw new ArgumentNullException("handler");
            if (request == null) throw new ArgumentNullException("request");
            if (maximumBytes < 1) throw new ArgumentOutOfRangeException("maximumBytes");
            if (limits == null) throw new ArgumentNullException("limits");

            // Until the response declares its length, the cap is the one for the largest body this call
            // accepts; a declared length can only tighten it, since a longer one is refused below.
            TimeSpan deadline = limits.OverallFor(maximumBytes);
            Stopwatch elapsed = Stopwatch.StartNew();
            HttpRequestMessage retry = null;
            using (var deadlineCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var stallCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(deadlineCancellation.Token))
            using (var client = new HttpClient(handler, false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            })
            {
                deadlineCancellation.CancelAfter(deadline);
                CancellationToken boundedToken = stallCancellation.Token;
                try
                {
                    // ONE RETRY, and only of a request that never got a response (feature/host-catalog,
                    // N-catalog-insight-02). A DNS, TLS or connection-reset failure carries no HTTP status, and
                    // one of them used to fail the fetch outright (how often is unmeasured); the panes refetch on
                    // open and the weekly checks retry later, so this only spares the user the second press.
                    // Never retried: a response with ANY status (a 404, a 429 or a 5xx is the server's answer,
                    // and the pane's words for it already say to try again in a few minutes; a 3xx is refused
                    // below, and its exception carries no status, which is why the retry wraps the send alone
                    // rather than this whole method), and anything after the response began, so no body byte
                    // is ever accepted twice.
                    // Only an idempotent GET with no content is resent, as a fresh copy: a request message
                    // cannot be sent twice. The pause and the second attempt stay inside the same deadline.
                    HttpResponseMessage received = null;
                    for (int attempt = 1; received == null; attempt++)
                    {
                        HttpRequestMessage sending = attempt == 1 ? request : (retry = CopyForRetry(request));
                        if (!sending.Headers.Contains("User-Agent"))
                            sending.Headers.Add("User-Agent", "DesktopAICompanion");
                        ArmStall(stallCancellation, limits);
                        try
                        {
                            Task<HttpResponseMessage> send = client.SendAsync(
                                sending,
                                HttpCompletionOption.ResponseHeadersRead,
                                boundedToken);
                            received = await AwaitResponseWithCancellationRaceAsync(
                                send,
                                boundedToken).ConfigureAwait(false);
                        }
                        catch (HttpRequestException failure) when (
                            attempt == 1 && !boundedToken.IsCancellationRequested && IsRetryable(failure, request))
                        {
                        }
                        if (received == null)
                            await Task.Delay(RetryDelay, boundedToken).ConfigureAwait(false);
                    }
                    using (HttpResponseMessage response = received)
                    {
                        ArmStall(stallCancellation, limits);
                        int status = (int)response.StatusCode;
                        if (status >= 300 && status <= 399)
                            throw new HttpRequestException(limits.Subject + " redirects are not permitted.");
                        response.EnsureSuccessStatusCode();

                        if (response.Content.Headers.ContentLength.HasValue &&
                            response.Content.Headers.ContentLength.Value > maximumBytes)
                            throw new InvalidDataException(
                                limits.Subject + " response exceeds its size limit.");

                        // The cap SIZED BY WHAT THE RESPONSE DECLARES, counted from the first send. Content-Length
                        // rather than the catalog's "bytes": it is the length actually being sent, including in the
                        // minutes after a publish when the edge may serve the previous file. With no declared
                        // length the cap stays the one for maximumBytes.
                        if (limits.ScalesWithSize && response.Content.Headers.ContentLength.HasValue)
                        {
                            deadline = limits.OverallFor(response.Content.Headers.ContentLength.Value);
                            TimeSpan left = deadline - elapsed.Elapsed;
                            deadlineCancellation.CancelAfter(
                                left > TimeSpan.FromMilliseconds(1) ? left : TimeSpan.FromMilliseconds(1));
                        }

                        Task<Stream> stream = response.Content.ReadAsStreamAsync();
                        using (Stream source =
                            await AwaitStreamWithCancellationRaceAsync(
                                stream,
                                boundedToken).ConfigureAwait(false))
                        using (var destination = new MemoryStream(
                            Math.Min(maximumBytes, response.Content.Headers.ContentLength.HasValue
                                ? (int)Math.Min(
                                    maximumBytes,
                                    response.Content.Headers.ContentLength.Value)
                                : 8192)))
                        {
                            byte[] buffer = new byte[8192];
                            int total = 0;
                            while (true)
                            {
                                int read = await ReadWithCancellationRaceAsync(
                                    source,
                                    buffer,
                                    0,
                                    buffer.Length,
                                    boundedToken).ConfigureAwait(false);
                                if (read == 0) break;
                                ArmStall(stallCancellation, limits);
                                total = checked(total + read);
                                if (total > maximumBytes)
                                    throw new InvalidDataException(
                                        limits.Subject + " response exceeds its size limit.");
                                destination.Write(buffer, 0, read);
                            }
                            return destination.ToArray();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // The caller's own cancel stays a cancel. Otherwise the deadline is named before the stall:
                    // the stall source is linked to the deadline's, so a deadline cancels both.
                    if (!ct.IsCancellationRequested &&
                        deadlineCancellation.IsCancellationRequested)
                        throw new TimeoutException(limits.DeadlineReason(deadline));
                    if (!ct.IsCancellationRequested &&
                        stallCancellation.IsCancellationRequested)
                        throw new TimeoutException(limits.StallReason());
                    throw;
                }
                finally
                {
                    if (retry != null) retry.Dispose();
                }
            }
        }

        /// <summary>(Re)start the stall timer: called as each attempt is sent, as its headers arrive and after
        /// every read that brought bytes. A no-op for limits without one (the catalog).</summary>
        private static void ArmStall(CancellationTokenSource stall, DownloadLimits limits)
        {
            if (limits.Stall > TimeSpan.Zero) stall.CancelAfter(limits.Stall);
        }

        /// <summary>A failure the one retry is for: no HTTP status, of a GET that carries no content.</summary>
        private static bool IsRetryable(HttpRequestException failure, HttpRequestMessage request)
        {
            return !failure.StatusCode.HasValue &&
                   request.Method == HttpMethod.Get &&
                   request.Content == null;
        }

        /// <summary>A fresh message for the retry, with the original's method, URI, version and headers.</summary>
        private static HttpRequestMessage CopyForRetry(HttpRequestMessage original)
        {
            var copy = new HttpRequestMessage(original.Method, original.RequestUri)
            {
                Version = original.Version,
                VersionPolicy = original.VersionPolicy
            };
            foreach (KeyValuePair<string, IEnumerable<string>> header in original.Headers)
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return copy;
        }

        private static async Task<HttpResponseMessage>
            AwaitResponseWithCancellationRaceAsync(
                Task<HttpResponseMessage> response,
                CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (response.IsCompleted)
                return await response.ConfigureAwait(false);

            var cancellation = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(
                delegate { cancellation.TrySetResult(true); }))
            {
                Task completed = await Task.WhenAny(
                    response,
                    cancellation.Task).ConfigureAwait(false);
                if (completed == response)
                    return await response.ConfigureAwait(false);

                DisposeLateResponseAndObserveFailure(response);
                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException(cancellationToken);
            }
        }

        private static async Task<Stream> AwaitStreamWithCancellationRaceAsync(
            Task<Stream> stream,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.IsCompleted)
                return await stream.ConfigureAwait(false);

            var cancellation = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(
                delegate { cancellation.TrySetResult(true); }))
            {
                Task completed = await Task.WhenAny(
                    stream,
                    cancellation.Task).ConfigureAwait(false);
                if (completed == stream)
                    return await stream.ConfigureAwait(false);

                DisposeLateStreamAndObserveFailure(stream);
                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException(cancellationToken);
            }
        }

        private static async Task<int> ReadWithCancellationRaceAsync(
            Stream source,
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<int> read = source.ReadAsync(
                buffer,
                offset,
                count,
                cancellationToken);
            if (read.IsCompleted)
                return await read.ConfigureAwait(false);

            var cancellation = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(
                delegate { cancellation.TrySetResult(true); }))
            {
                Task completed = await Task.WhenAny(
                    read,
                    cancellation.Task).ConfigureAwait(false);
                if (completed == read)
                    return await read.ConfigureAwait(false);

                // The enclosing response/stream using scopes dispose the transport while this
                // abandoned read is still pending. Observe a later disposal/network fault so it
                // cannot become an unobserved task exception.
                ObserveReadFailure(read);
                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException(cancellationToken);
            }
        }

        private static void DisposeLateResponseAndObserveFailure(
            Task<HttpResponseMessage> response)
        {
            if (response == null) return;
            response.ContinueWith(
                task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion)
                        task.Result.Dispose();
                    else if (task.IsFaulted)
                    {
                        var ignored = task.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void DisposeLateStreamAndObserveFailure(Task<Stream> stream)
        {
            if (stream == null) return;
            stream.ContinueWith(
                task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion)
                        task.Result.Dispose();
                    else if (task.IsFaulted)
                    {
                        var ignored = task.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void ObserveReadFailure(Task read)
        {
            if (read == null) return;
            read.ContinueWith(
                task =>
                {
                    var ignored = task.Exception;
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public static string DecodeUtf8(byte[] bytes)
        {
            return StrictUtf8.GetString(bytes ?? new byte[0]);
        }

        public static void RequireSha256(byte[] bytes, string expectedHex)
        {
            if (string.IsNullOrWhiteSpace(expectedHex) ||
                expectedHex.Length != 64 ||
                !FixedTimeEquals(Sha256Hex(bytes), expectedHex.Trim().ToLowerInvariant()))
                throw new InvalidDataException("Downloaded content failed SHA-256 verification.");
        }

        public static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? new byte[0]);
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) text.Append(value.ToString("x2"));
                return text.ToString();
            }
        }

        public static void WriteAllBytesAtomic(string destination, byte[] bytes)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(destination));
            Directory.CreateDirectory(directory);

            string temporary = Path.Combine(directory, "." + Path.GetFileName(destination) +
                "." + Guid.NewGuid().ToString("N") + ".tmp");
            string backup = temporary + ".bak";
            try
            {
                File.WriteAllBytes(temporary, bytes ?? new byte[0]);
                if (File.Exists(destination))
                {
                    File.Replace(temporary, destination, backup, true);
                    try { File.Delete(backup); } catch { }
                }
                else
                {
                    File.Move(temporary, destination);
                }
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                try { if (File.Exists(backup)) File.Delete(backup); } catch { }
            }
        }

        private static bool FixedTimeEquals(string left, string right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
