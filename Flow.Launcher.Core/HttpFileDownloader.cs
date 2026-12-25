using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure.Http;
using Flow.Launcher.Infrastructure.Logger;
using Squirrel;

namespace Flow.Launcher.Core
{
    /// <summary>
    /// Squirrel's <see cref="FileDownloader"/> disposes a shared <see cref="System.Net.WebClient"/>,
    /// retries by lowercasing the URL (breaking GitHub/S3 signed paths), and does not send a User-Agent.
    /// Eligible GitHub release assets are tried via public prefix mirrors first and fall back to direct
    /// github.com with a sliding idle-stall watchdog so stalled links switch quickly without aborting
    /// active large transfers.
    /// </summary>
    internal sealed class HttpFileDownloader : IFileDownloader
    {
        private static readonly string ClassName = nameof(HttpFileDownloader);
        private static readonly TimeSpan DefaultDirectGitHubIdleTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan DefaultMirrorIdleTimeout = TimeSpan.FromSeconds(30);
        private const int StreamCopyBufferSize = 64 * 1024;

        private readonly TimeSpan _directGitHubIdleTimeout;
        private readonly TimeSpan _mirrorIdleTimeout;
        private readonly Func<string, IEnumerable<string>> _candidatesProvider;
        private readonly Func<string, bool> _canMirrorPredicate;
        private readonly CancellationToken _callerCancellationToken;
        private readonly bool _useDefaultCandidates;

        private static readonly Regex SquirrelSha1Regex = new(@"^[0-9a-fA-F]{40}$", RegexOptions.Compiled);

        public HttpFileDownloader()
            : this(CancellationToken.None)
        {
        }

        public HttpFileDownloader(CancellationToken cancellationToken)
            : this(DefaultDirectGitHubIdleTimeout, DefaultMirrorIdleTimeout, candidatesProvider: null, canMirrorPredicate: null, cancellationToken)
        {
        }

        internal HttpFileDownloader(
            TimeSpan directGitHubIdleTimeout,
            TimeSpan mirrorIdleTimeout,
            Func<string, IEnumerable<string>> candidatesProvider = null,
            Func<string, bool> canMirrorPredicate = null,
            CancellationToken cancellationToken = default)
        {
            _directGitHubIdleTimeout = directGitHubIdleTimeout;
            _mirrorIdleTimeout = mirrorIdleTimeout;
            _useDefaultCandidates = candidatesProvider == null;
            _candidatesProvider = candidatesProvider ?? GitHubReleaseMirrors.Candidates;
            _canMirrorPredicate = canMirrorPredicate ?? GitHubReleaseMirrors.CanMirror;
            _callerCancellationToken = cancellationToken;
        }

        public async Task DownloadFile(string url, string targetFile, Action<int> progress)
        {
            await DownloadWithFallbackAsync(url, async (downloadUrl, refreshTimeout, token) =>
            {
                if (File.Exists(targetFile))
                    File.Delete(targetFile);

                Action<double> report = progress == null && refreshTimeout == null
                    ? null
                    : p =>
                    {
                        refreshTimeout?.Invoke();
                        progress?.Invoke((int)Math.Clamp(Math.Round(p), 0, 100));
                    };

                await Http.DownloadAsync(downloadUrl, targetFile, report, token).ConfigureAwait(false);
            }).ConfigureAwait(false);

            progress?.Invoke(100);
        }

        public async Task<byte[]> DownloadUrl(string url)
        {
            byte[] bytes = null;

            await DownloadWithFallbackAsync(url, async (downloadUrl, refreshTimeout, token) =>
            {
                await using var stream = await Http.GetStreamAsync(downloadUrl, token).ConfigureAwait(false);
                using var memory = new MemoryStream();
                var buffer = ArrayPool<byte>.Shared.Rent(StreamCopyBufferSize);
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(0, StreamCopyBufferSize), token).ConfigureAwait(false)) > 0)
                    {
                        refreshTimeout?.Invoke();
                        await memory.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                bytes = memory.ToArray();
            }).ConfigureAwait(false);

            if (GitHubReleaseMirrors.IsReleaseManifestUrl(url))
            {
                ValidateReleasesManifest(bytes);
            }

            return bytes;
        }

        internal static void ValidateReleasesManifest(byte[] manifestBytes)
        {
            if (manifestBytes == null || manifestBytes.Length == 0)
                throw new InvalidDataException("RELEASES manifest is empty.");

            var text = Encoding.UTF8.GetString(manifestBytes);
            var validEntries = 0;

            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim().TrimStart('\uFEFF');
                if (line.Length == 0)
                    continue;

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3)
                    throw new InvalidDataException($"Invalid RELEASES manifest line: '{line}'.");

                var sha1 = parts[0];
                var assetRef = parts[1];
                var sizeText = parts[2];

                if (!SquirrelSha1Regex.IsMatch(sha1))
                    throw new InvalidDataException($"Invalid SHA1 hash in RELEASES manifest: '{sha1}'.");

                if (!long.TryParse(sizeText, out var size) || size <= 0)
                    throw new InvalidDataException($"Invalid asset size in RELEASES manifest: '{sizeText}'.");

                if (!IsSafeReleaseAssetReference(assetRef))
                    throw new InvalidDataException($"Unsafe asset reference in RELEASES manifest: '{assetRef}'.");

                validEntries++;
            }

            if (validEntries == 0)
                throw new InvalidDataException("RELEASES manifest contains no valid release entries.");
        }

        private static bool IsSafeReleaseAssetReference(string assetRef)
        {
            if (string.IsNullOrWhiteSpace(assetRef))
                return false;

            if (Uri.TryCreate(assetRef, UriKind.Absolute, out var uri))
            {
                return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                        || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                        || uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase));
            }

            if (assetRef.Contains("..", StringComparison.Ordinal)
                || assetRef.Contains('/')
                || assetRef.Contains('\\')
                || assetRef.Contains(':')
                || Path.IsPathRooted(assetRef))
            {
                return false;
            }

            return true;
        }

        private IEnumerable<string> ResolveCandidates(string url)
        {
            // Never trust third-party mirrors for Squirrel's RELEASES manifest because it supplies
            // the expected SHA1 hash and filename for every downloaded .nupkg package.
            if (_useDefaultCandidates && GitHubReleaseMirrors.IsReleaseManifestUrl(url))
            {
                Log.Info(ClassName, $"Fetching release manifest directly from origin (mirrors bypassed): {url}");
                return [url];
            }

            return _candidatesProvider(url);
        }

        private async Task DownloadWithFallbackAsync(
            string url,
            Func<string, Action, CancellationToken, Task> download)
        {
            Exception lastError = null;

            foreach (var candidate in ResolveCandidates(url))
            {
                _callerCancellationToken.ThrowIfCancellationRequested();

                if (_useDefaultCandidates
                    && Uri.TryCreate(candidate, UriKind.Absolute, out var candidateUri)
                    && candidateUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                    && !candidateUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Refusing insecure non-HTTPS GitHub URL: {candidate}");
                }

                var isMirror = !string.Equals(candidate, url, StringComparison.Ordinal);
                TimeSpan? idleTimeout = isMirror
                    ? _mirrorIdleTimeout
                    : _canMirrorPredicate(candidate)
                        ? _directGitHubIdleTimeout
                        : null;

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_callerCancellationToken);
                if (idleTimeout is { } timeout)
                {
                    cts.CancelAfter(timeout);
                }

                long lastResetTick = Environment.TickCount64;
                var refreshIntervalMs = idleTimeout is { } t
                    ? (long)Math.Clamp(t.TotalMilliseconds / 4, 20, 1000)
                    : 1000L;
                Action refreshTimeout = idleTimeout is { } activeTimeout
                    ? () =>
                    {
                        var now = Environment.TickCount64;
                        if (now - Volatile.Read(ref lastResetTick) >= refreshIntervalMs)
                        {
                            Volatile.Write(ref lastResetTick, now);
                            try
                            {
                                if (!cts.IsCancellationRequested)
                                {
                                    cts.CancelAfter(activeTimeout);
                                }
                            }
                            catch (ObjectDisposedException)
                            {
                                // Ignore race on scope exit.
                            }
                        }
                    }
                    : null;

                try
                {
                    await download(candidate, refreshTimeout, cts.Token).ConfigureAwait(false);
                    if (isMirror)
                        Log.Info(ClassName, $"Downloaded GitHub asset via mirror: {candidate}");
                    return;
                }
                catch (OperationCanceledException) when (_callerCancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e) when (IsRetryableDownloadError(e))
                {
                    if (_callerCancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(_callerCancellationToken);

                    lastError = e;
                    Log.Warn(ClassName, $"Download failed from {candidate}: {e.Message}");
                }
            }

            throw lastError ?? new HttpRequestException($"Failed to download {url}");
        }

        internal static bool IsRetryableDownloadError(Exception e) =>
            e is HttpRequestException
                or IOException
                or SocketException
                or TaskCanceledException
                or OperationCanceledException
            || e?.InnerException is IOException or SocketException or TimeoutException;
    }
}
