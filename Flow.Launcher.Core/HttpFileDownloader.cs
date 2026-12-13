using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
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

        public HttpFileDownloader()
            : this(DefaultDirectGitHubIdleTimeout, DefaultMirrorIdleTimeout, GitHubReleaseMirrors.Candidates, GitHubReleaseMirrors.CanMirror)
        {
        }

        internal HttpFileDownloader(
            TimeSpan directGitHubIdleTimeout,
            TimeSpan mirrorIdleTimeout,
            Func<string, IEnumerable<string>> candidatesProvider = null,
            Func<string, bool> canMirrorPredicate = null)
        {
            _directGitHubIdleTimeout = directGitHubIdleTimeout;
            _mirrorIdleTimeout = mirrorIdleTimeout;
            _candidatesProvider = candidatesProvider ?? GitHubReleaseMirrors.Candidates;
            _canMirrorPredicate = canMirrorPredicate ?? GitHubReleaseMirrors.CanMirror;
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

            return bytes;
        }

        private async Task DownloadWithFallbackAsync(
            string url,
            Func<string, Action, CancellationToken, Task> download)
        {
            Exception lastError = null;

            foreach (var candidate in _candidatesProvider(url))
            {
                var isMirror = !string.Equals(candidate, url, StringComparison.Ordinal);
                TimeSpan? idleTimeout = isMirror
                    ? _mirrorIdleTimeout
                    : _canMirrorPredicate(candidate)
                        ? _directGitHubIdleTimeout
                        : null;

                using var cts = new CancellationTokenSource();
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
                catch (Exception e) when (IsRetryableDownloadError(e))
                {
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
