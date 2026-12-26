using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Core;
using NUnit.Framework;

namespace Flow.Launcher.Test
{
    [TestFixture]
    class GitHubReleaseMirrorsTest
    {
        [Test]
        public void GivenGitHubReleaseAsset_WhenCandidatesRequested_ThenIncludesDirectUrlAndMirrors()
        {
            var url = "https://github.com/MikeKen-Ken/Flow.Launcher/releases/download/v2.1.17/RELEASES";
            var candidates = GitHubReleaseMirrors.Candidates(url).ToList();

            Assert.That(candidates[0], Is.EqualTo("https://ghfast.top/" + url));
            Assert.That(candidates[^1], Is.EqualTo(url));
            Assert.That(candidates, Has.Count.EqualTo(1 + GitHubReleaseMirrors.Prefixes.Length));
        }

        [Test]
        public void GivenNonGitHubUrl_WhenCandidatesRequested_ThenReturnsOriginalOnly()
        {
            var url = "https://example.com/file.bin";
            var candidates = GitHubReleaseMirrors.Candidates(url).ToArray();

            Assert.That(candidates, Is.EqualTo(new[] { url }));
        }

        [Test]
        public void GivenGitHubTagPage_WhenCandidatesRequested_ThenDoesNotMirror()
        {
            var url = "https://github.com/MikeKen-Ken/Flow.Launcher/releases/tag/v2.1.17";
            var candidates = GitHubReleaseMirrors.Candidates(url).ToArray();

            Assert.That(candidates, Is.EqualTo(new[] { url }));
        }

        [Test]
        public void GivenGitHubLatestDownloadUrl_WhenCandidatesRequested_ThenIncludesMirrors()
        {
            var url = "https://github.com/MikeKen-Ken/Flow.Launcher/releases/latest/download/RELEASES";
            var candidates = GitHubReleaseMirrors.Candidates(url).ToList();

            Assert.That(candidates[0], Is.EqualTo("https://ghfast.top/" + url));
            Assert.That(candidates[^1], Is.EqualTo(url));
        }

        [Test]
        public void GivenSignedS3Url_WhenCandidatesRequested_ThenDoesNotMirror()
        {
            var url = "https://github-cloud.s3.amazonaws.com/releases/123/asset?X-Amz-Signature=abc";
            var candidates = GitHubReleaseMirrors.Candidates(url).ToArray();

            Assert.That(candidates, Is.EqualTo(new[] { url }));
        }

        [Test]
        public void GivenHttpGitHubUrl_WhenCanMirrorChecked_ThenReturnsFalse()
        {
            var url = "http://github.com/MikeKen-Ken/Flow.Launcher/releases/latest/download/RELEASES";
            Assert.That(GitHubReleaseMirrors.CanMirror(url), Is.False);
            Assert.That(GitHubReleaseMirrors.Candidates(url).ToArray(), Is.EqualTo(new[] { url }));
        }

        [TestCase("https://github.com/MikeKen-Ken/Flow.Launcher/releases/latest/download/RELEASES", true)]
        [TestCase("https://github.com/MikeKen-Ken/Flow.Launcher/releases/download/v2.1.17/RELEASES?ts=123", true)]
        [TestCase("https://github.com/MikeKen-Ken/Flow.Launcher/releases/download/v2.1.17/FlowLauncher-2.1.17-full.nupkg", false)]
        public void IsReleaseManifestUrl_DetectsOnlyReleasesManifest(string url, bool expected)
        {
            Assert.That(GitHubReleaseMirrors.IsReleaseManifestUrl(url), Is.EqualTo(expected));
        }

        [Test]
        public void ValidateReleasesManifest_AcceptsValidEntriesAndRejectsTamperedOrUnsafeLines()
        {
            const string valid = "0123456789abcdef0123456789abcdef01234567 FlowLauncher-2.1.18-full.nupkg 83886080\n";
            Assert.DoesNotThrow(() => HttpFileDownloader.ValidateReleasesManifest(Encoding.UTF8.GetBytes(valid)));

            const string validHttpsUrl = "0123456789abcdef0123456789abcdef01234567 https://github.com/MikeKen-Ken/Flow.Launcher/releases/download/v2.1.18/FlowLauncher-2.1.18-full.nupkg 1024\n";
            Assert.DoesNotThrow(() => HttpFileDownloader.ValidateReleasesManifest(Encoding.UTF8.GetBytes(validHttpsUrl)));

            Assert.Throws<InvalidDataException>(() =>
                HttpFileDownloader.ValidateReleasesManifest(Encoding.UTF8.GetBytes("<html>502 Bad Gateway</html>")));
            Assert.Throws<InvalidDataException>(() =>
                HttpFileDownloader.ValidateReleasesManifest(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef01234567 ../evil.nupkg 1024")));
            Assert.Throws<InvalidDataException>(() =>
                HttpFileDownloader.ValidateReleasesManifest(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef01234567 http://evil.example/a.nupkg 1024")));
            Assert.Throws<InvalidDataException>(() =>
                HttpFileDownloader.ValidateReleasesManifest(Encoding.UTF8.GetBytes("notasha1 FlowLauncher-2.1.18-full.nupkg 1024")));
            Assert.Throws<InvalidDataException>(() =>
                HttpFileDownloader.ValidateReleasesManifest(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef01234567 FlowLauncher-2.1.18-full.nupkg 0")));
        }

        [Test]
        public void HttpFileDownloader_WhenCallerCancels_DoesNotFallbackToNextMirror()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var candidateCalls = 0;
            var downloader = new HttpFileDownloader(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1),
                _ =>
                {
                    candidateCalls++;
                    return ["https://mirror1.invalid/a.nupkg", "https://mirror2.invalid/a.nupkg"];
                },
                _ => true,
                cts.Token);

            var targetFile = Path.Combine(Path.GetTempPath(), $"fl-cancel-test-{Guid.NewGuid():N}.nupkg");
            Assert.ThrowsAsync<OperationCanceledException>(() => downloader.DownloadFile("https://github.com/a/b/releases/download/v1/a.nupkg", targetFile, null));
            Assert.That(File.Exists(targetFile), Is.False);
        }

        [Test]
        public void HttpFileDownloader_ForReleaseManifest_UsesDirectOriginOnly()
        {
            var downloader = new HttpFileDownloader();
            var resolveMethod = typeof(HttpFileDownloader).GetMethod(
                "ResolveCandidates",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            const string manifestUrl = "https://github.com/MikeKen-Ken/Flow.Launcher/releases/latest/download/RELEASES";
            var resolved = ((System.Collections.Generic.IEnumerable<string>)resolveMethod.Invoke(downloader, [manifestUrl])!).ToArray();

            Assert.That(resolved, Is.EqualTo(new[] { manifestUrl }));
        }

        [Test]
        public async Task HttpFileDownloader_FinalCandidateIdleTimeout_ThrowsTimeoutExceptionAndIsNotUserCancelAsync()
        {
            await using var server = await StartLoopbackServerAsync(async stream =>
            {
                await DrainHeadersAsync(stream);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 4096\r\nConnection: close\r\n\r\n"));
                await Task.Delay(2000);
            });

            var downloader = new HttpFileDownloader(
                directGitHubIdleTimeout: TimeSpan.FromMilliseconds(200),
                mirrorIdleTimeout: TimeSpan.FromMilliseconds(200),
                candidatesProvider: _ => [server.Url],
                canMirrorPredicate: _ => true);

            var targetFile = Path.Combine(Path.GetTempPath(), $"fl-timeout-{Guid.NewGuid():N}.bin");
            try
            {
                var ex = Assert.ThrowsAsync<TimeoutException>(() => downloader.DownloadFile(server.Url, targetFile, null));
                Assert.Multiple(() =>
                {
                    Assert.That(Updater.IsUserCancellation(ex), Is.False);
                    Assert.That(Updater.IsUserCancellation(new TaskCanceledException(), CancellationToken.None), Is.False);
                    Assert.That(Updater.IsUserCancellation(new TaskCanceledException(), new CancellationToken(canceled: true)), Is.True);
                    Assert.That(Updater.IsNetworkError(ex), Is.True);
                });
            }
            finally
            {
                if (File.Exists(targetFile))
                    File.Delete(targetFile);
            }
        }

        [Test]
        public async Task HttpFileDownloader_DownloadUrl_RejectsOversizedContentLengthAndChunkedOverflowAsync()
        {
            await using var advertisedLarge = await StartLoopbackServerAsync(async stream =>
            {
                await DrainHeadersAsync(stream);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 1024\r\nConnection: close\r\n\r\n"));
            });

            await using var chunkedOverflow = await StartLoopbackServerAsync(async stream =>
            {
                await DrainHeadersAsync(stream);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n200\r\n"));
                await stream.WriteAsync(new byte[512]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n"));
            });

            var downloader = new HttpFileDownloader(
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(2),
                candidatesProvider: url => [url],
                canMirrorPredicate: _ => false,
                maxDownloadUrlBytes: 256);

            Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadUrl(advertisedLarge.Url));
            Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadUrl(chunkedOverflow.Url));
        }

        [Test]
        public async Task HttpFileDownloader_DownloadUrl_DetectsTruncatedContentLengthAndFallsBackAsync()
        {
            var expected = Encoding.UTF8.GetBytes("complete-payload");

            await using var truncatedMirror = await StartLoopbackServerAsync(async stream =>
            {
                await DrainHeadersAsync(stream);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {expected.Length}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(expected.AsMemory(0, 4));
            });

            await using var healthyOrigin = await StartLoopbackServerAsync(async stream =>
            {
                await DrainHeadersAsync(stream);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {expected.Length}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(expected);
            });

            var downloader = new HttpFileDownloader(
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(2),
                candidatesProvider: _ => [truncatedMirror.Url, healthyOrigin.Url],
                canMirrorPredicate: _ => true);

            var data = await downloader.DownloadUrl(healthyOrigin.Url);
            Assert.That(data, Is.EqualTo(expected));
        }

        [Test]
        public async Task HttpFileDownloader_DownloadFile_ProgressIsMonotonicAcrossMirrorFallbackAsync()
        {
            const int totalBytes = 64 * 1024;
            var payload = new byte[totalBytes];
            Random.Shared.NextBytes(payload);

            await using var failingMirror = await StartLoopbackServerAsync(async stream =>
            {
                await DrainHeadersAsync(stream);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {totalBytes}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(payload.AsMemory(0, totalBytes / 2));
                await Task.Delay(50);
            });

            await using var healthyOrigin = await StartLoopbackServerAsync(async stream =>
            {
                await DrainHeadersAsync(stream);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {totalBytes}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(payload);
            });

            var reported = new List<int>();
            var downloader = new HttpFileDownloader(
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(2),
                candidatesProvider: _ => [failingMirror.Url, healthyOrigin.Url],
                canMirrorPredicate: _ => true);

            var targetFile = Path.Combine(Path.GetTempPath(), $"fl-progress-{Guid.NewGuid():N}.bin");
            try
            {
                await downloader.DownloadFile(healthyOrigin.Url, targetFile, p =>
                {
                    lock (reported) reported.Add(p);
                });

                Assert.Multiple(() =>
                {
                    Assert.That(File.ReadAllBytes(targetFile), Is.EqualTo(payload));
                    Assert.That(reported, Is.Not.Empty);
                    Assert.That(reported[^1], Is.EqualTo(100));
                    for (var i = 1; i < reported.Count; i++)
                    {
                        Assert.That(reported[i], Is.GreaterThanOrEqualTo(reported[i - 1]),
                            $"Progress regressed from {reported[i - 1]} to {reported[i]} at index {i}");
                    }
                });
            }
            finally
            {
                if (File.Exists(targetFile))
                    File.Delete(targetFile);
            }
        }

        private static async Task DrainHeadersAsync(NetworkStream stream)
        {
            var buffer = new byte[1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer);
                if (read == 0)
                    return;
                var text = Encoding.ASCII.GetString(buffer, 0, read);
                if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                    return;
            }
        }

        private sealed class LoopbackHttpServer : IAsyncDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _acceptLoop;

            public string Url { get; }

            public LoopbackHttpServer(Func<NetworkStream, Task> handler)
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                Url = $"http://127.0.0.1:{port}/asset.bin";
                _acceptLoop = Task.Run(async () =>
                {
                    try
                    {
                        while (!_cts.IsCancellationRequested)
                        {
                            var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                            _ = Task.Run(async () =>
                            {
                                using (client)
                                await using (var stream = client.GetStream())
                                {
                                    try
                                    {
                                        await handler(stream);
                                    }
                                    catch
                                    {
                                        // Expected when watchdog/test closes connection early.
                                    }
                                }
                            });
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });
            }

            public async ValueTask DisposeAsync()
            {
                _cts.Cancel();
                _listener.Stop();
                try { await _acceptLoop; } catch { }
                _cts.Dispose();
            }
        }

        private static Task<LoopbackHttpServer> StartLoopbackServerAsync(Func<NetworkStream, Task> handler) =>
            Task.FromResult(new LoopbackHttpServer(handler));
    }
}
