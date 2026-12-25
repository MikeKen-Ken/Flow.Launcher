using System;
using System.IO;
using System.Linq;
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
    }
}
