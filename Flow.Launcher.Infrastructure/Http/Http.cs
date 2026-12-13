using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Infrastructure.UserSettings;
using JetBrains.Annotations;

namespace Flow.Launcher.Infrastructure.Http
{
    public static class Http
    {
        private static readonly string ClassName = nameof(Http);

        private const string UserAgent = @"Mozilla/5.0 (Trident/7.0; rv:11.0) like Gecko";

        /// <summary>
        /// Captured before any in-app proxy override. An empty <see cref="WebProxy"/>
        /// bypasses the OS proxy, which breaks GitHub/S3 downloads for users who only
        /// configure a system proxy.
        /// </summary>
        private static readonly IWebProxy SystemProxy = HttpClient.DefaultProxy;

        private static readonly SocketsHttpHandler handler = new()
        {
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };

        // Squirrel nupkgs are ~80MB+. The HttpClient default of 100s aborts GitHub/S3 downloads
        // on slow or proxied links and surfaces as a generic "Update Failed" connection error.
        private static readonly HttpClient client = new(handler)
        {
            Timeout = TimeSpan.FromMinutes(30)
        };

        static Http()
        {
            // need to be added so it would work on a win10 machine
            ServicePointManager.Expect100Continue = true;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls
                | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls12;

            client.DefaultRequestHeaders.Add("User-Agent", UserAgent);
        }

        private static HttpProxy proxy;

        public static HttpProxy Proxy
        {
            private get => proxy;
            set
            {
                if (proxy != null)
                {
                    proxy.PropertyChanged -= UpdateProxy;
                }

                proxy = value;

                if (proxy != null)
                {
                    proxy.PropertyChanged += UpdateProxy;
                }

                UpdateProxy(ProxyProperty.Enabled);
            }
        }

        public static WebProxy WebProxy { get; } = new WebProxy();

        /// <summary>
        /// Update the Address of the Proxy to modify the client Proxy
        /// </summary>
        public static void UpdateProxy(ProxyProperty property)
        {
            try
            {
                if (Proxy == null || string.IsNullOrEmpty(Proxy.Server) || (property == ProxyProperty.Enabled && !Proxy.Enabled))
                {
                    WebProxy.Address = null;
                    WebProxy.Credentials = null;
                    ApplyActiveProxy();
                    return;
                }

                (WebProxy.Address, WebProxy.Credentials) = property switch
                {
                    ProxyProperty.Enabled => Proxy.UserName switch
                    {
                        var userName when string.IsNullOrEmpty(userName) =>
                            (new Uri($"http://{Proxy.Server}:{Proxy.Port}"), null),
                        _ => (new Uri($"http://{Proxy.Server}:{Proxy.Port}"),
                            new NetworkCredential(Proxy.UserName, Proxy.Password))
                    },
                    ProxyProperty.Server => (new Uri($"http://{Proxy.Server}:{Proxy.Port}"), WebProxy.Credentials),
                    ProxyProperty.Port => (new Uri($"http://{Proxy.Server}:{Proxy.Port}"), WebProxy.Credentials),
                    ProxyProperty.UserName => (WebProxy.Address, new NetworkCredential(Proxy.UserName, Proxy.Password)),
                    ProxyProperty.Password => (WebProxy.Address, new NetworkCredential(Proxy.UserName, Proxy.Password)),
                    _ => throw new ArgumentOutOfRangeException(null)
                };

                ApplyActiveProxy();
            }
            catch (UriFormatException e)
            {
                PublicApi.Instance.ShowMsgError(Localize.pleaseTryAgain(), Localize.parseProxyFailed());
                Log.Exception(ClassName, "Unable to parse Uri", e);
            }
        }

        private static IWebProxy ActiveProxy =>
            Proxy is { Enabled: true } && !string.IsNullOrEmpty(Proxy.Server) && WebProxy.Address != null
                ? WebProxy
                : SystemProxy;

        private static void ApplyActiveProxy()
        {
            HttpClient.DefaultProxy = ActiveProxy ?? SystemProxy ?? WebRequest.GetSystemWebProxy();
        }

        private const int DownloadBufferSize = 128 * 1024;

        public static async Task DownloadAsync([NotNull] string url, [NotNull] string filePath, Action<double> reportProgress = null, CancellationToken token = default)
        {
            var fileCreated = false;
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var parentDirectory = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(parentDirectory))
                    {
                        Directory.CreateDirectory(parentDirectory);
                    }

                    var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                    var hasKnownLength = totalBytes > 0;

                    await using var contentStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    await using var fileStream = OpenDownloadFileStream(filePath, hasKnownLength ? totalBytes : 0);
                    fileCreated = true;

                    var buffer = ArrayPool<byte>.Shared.Rent(DownloadBufferSize);
                    try
                    {
                        long totalRead = 0;
                        int read;
                        var lastReportTick = System.Diagnostics.Stopwatch.GetTimestamp();
                        var minProgressIntervalTicks = System.Diagnostics.Stopwatch.Frequency / 60; // ~16.6ms (max 60 Hz)
                        var heartbeatIntervalTicks = System.Diagnostics.Stopwatch.Frequency / 4; // 250ms keep-alive for chunked streams
                        double lastReportedProgress = 0;

                        reportProgress?.Invoke(0);

                        while ((read = await contentStream.ReadAsync(buffer.AsMemory(0, DownloadBufferSize), token).ConfigureAwait(false)) > 0)
                        {
                            await fileStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                            totalRead += read;

                            if (reportProgress != null)
                            {
                                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                                var elapsed = now - lastReportTick;
                                if (hasKnownLength)
                                {
                                    var progressValue = Math.Min(99.9, totalRead * 100.0 / totalBytes);
                                    if ((elapsed >= minProgressIntervalTicks && progressValue - lastReportedProgress >= 0.5)
                                        || elapsed >= heartbeatIntervalTicks)
                                    {
                                        lastReportTick = now;
                                        lastReportedProgress = progressValue;
                                        reportProgress(progressValue);
                                    }
                                }
                                else if (elapsed >= heartbeatIntervalTicks)
                                {
                                    lastReportTick = now;
                                    reportProgress(0);
                                }
                            }
                        }

                        if (hasKnownLength && totalRead != totalBytes)
                        {
                            throw new IOException($"Incomplete download from <{url}>: expected {totalBytes} bytes, received {totalRead} bytes.");
                        }

                        reportProgress?.Invoke(100);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
                else
                {
                    throw new HttpRequestException($"Error code <{response.StatusCode}> returned from <{url}>");
                }
            }
            catch (System.Exception e)
            {
                if (fileCreated)
                {
                    try
                    {
                        if (File.Exists(filePath))
                        {
                            File.Delete(filePath);
                        }
                    }
                    catch (System.Exception deleteEx)
                    {
                        Log.Warn(ClassName, $"Failed to delete incomplete download file <{filePath}>: {deleteEx.Message}");
                    }
                }

                if (e is HttpRequestException httpEx)
                {
                    Log.Warn(ClassName, $"Http request error while downloading <{url}>: {httpEx.Message}");
                }

                throw;
            }
        }

        private static FileStream OpenDownloadFileStream(string filePath, long preallocationSize)
        {
            if (preallocationSize > 0)
            {
                try
                {
                    return new FileStream(filePath, new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        BufferSize = 0,
                        Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                        PreallocationSize = preallocationSize
                    });
                }
                catch (IOException)
                {
                    // Fall back without preallocation on filesystems that do not support it.
                }
            }

            return new FileStream(filePath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
        }

        /// <summary>
        /// Asynchrously get the result as string from url.
        /// When supposing the result larger than 83kb, try using GetStreamAsync to avoid reading as string
        /// </summary>
        /// <param name="url"></param>
        /// <returns>The Http result as string. Null if cancellation requested</returns>
        public static Task<string> GetAsync([NotNull] string url, CancellationToken token = default)
        {
            Log.Debug(ClassName, $"Url <{url}>");
            return GetAsync(new Uri(url), token);
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="url"></param>
        /// <param name="token"></param>
        /// <returns>The Http result as string. Null if cancellation requested</returns>
        public static async Task<string> GetAsync([NotNull] Uri url, CancellationToken token = default)
        {
            Log.Debug(ClassName, $"Url <{url}>");
            using var response = await client.GetAsync(url, token);
            var content = await response.Content.ReadAsStringAsync(token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new HttpRequestException(
                    $"Error code <{response.StatusCode}> with content <{content}> returned from <{url}>");
            }

            return content;
        }

        /// <summary>
        /// Send a GET request to the specified Uri with an HTTP completion option and a cancellation token as an asynchronous operation.
        /// </summary>
        /// <param name="url">The Uri the request is sent to.</param>
        /// <param name="completionOption">An HTTP completion option value that indicates when the operation should be considered completed.</param>
        /// <param name="token">A cancellation token that can be used by other objects or threads to receive notice of cancellation</param>
        /// <returns></returns>
        public static Task<Stream> GetStreamAsync([NotNull] string url,
            CancellationToken token = default) => GetStreamAsync(new Uri(url), token);

        /// <summary>
        /// Send a GET request to the specified Uri with an HTTP completion option and a cancellation token as an asynchronous operation.
        /// </summary>
        /// <param name="url"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        public static async Task<Stream> GetStreamAsync([NotNull] Uri url,
            CancellationToken token = default)
        {
            Log.Debug(ClassName, $"Url <{url}>");
            return await client.GetStreamAsync(url, token);
        }

        public static async Task<HttpResponseMessage> GetResponseAsync(string url, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
            CancellationToken token = default)
            => await GetResponseAsync(new Uri(url), completionOption, token);

        public static async Task<HttpResponseMessage> GetResponseAsync([NotNull] Uri url, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
            CancellationToken token = default)
        {
            Log.Debug(ClassName, $"Url <{url}>");
            return await client.GetAsync(url, completionOption, token);
        }

        /// <summary>
        /// Asynchrously send an HTTP request.
        /// </summary>
        public static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken token = default)
        {
            return await client.SendAsync(request, completionOption, token);
        }

        public static async Task<string> GetStringAsync(string url, CancellationToken token = default)
        {
            try
            {
                Log.Debug(ClassName, $"Url <{url}>");
                return await client.GetStringAsync(url, token);
            }
            catch (System.Exception e)
            {
                return string.Empty;
            }
        }
    }
}
