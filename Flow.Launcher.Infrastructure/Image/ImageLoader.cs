using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Flow.Launcher.Infrastructure.Logger;
using Flow.Launcher.Infrastructure.Storage;
using SharpVectors.Converters;
using SharpVectors.Renderers.Wpf;

namespace Flow.Launcher.Infrastructure.Image
{
    public static class ImageLoader
    {
        private static readonly string ClassName = nameof(ImageLoader);

        internal const int ListIconCacheCapacity = 150;
        internal const int PreviewImageCacheCapacity = 24;
        private static readonly TimeSpan PreloadDelay = TimeSpan.FromSeconds(2);
        private const int PreloadMaxConcurrency = 2;

        private static readonly ImageCache ImageCache = new(ListIconCacheCapacity);
        private static readonly ImageCache PreviewImageCache = new(PreviewImageCacheCapacity);
        private static Lock storageLock { get; } = new();
        private static BinaryStorage<List<(string, bool)>> _storage;
        private static readonly ConcurrentDictionary<string, string> GuidToKey = new();
        private static int _pruningGuidMap;
        private static readonly Lock _preloadLock = new();
        private static CancellationTokenSource _preloadCts;
        private static Task _preloadTask = Task.CompletedTask;
        private static IImageHashGenerator _hashGenerator = new ImageHashGenerator();
        internal static IImageHashGenerator HashGenerator
        {
            get => _hashGenerator ??= new ImageHashGenerator();
            set => _hashGenerator = value ?? new ImageHashGenerator();
        }
        private static readonly bool EnableImageHash = true;
        private static ImageSource _defaultImage;
        private static ImageSource _missingImage;
        private static ImageSource _loadingImage;
        private static ImageSource _folderImage;
        public static ImageSource DefaultImage => _defaultImage ?? ImageCache[Constant.DefaultIcon, false];
        public static ImageSource MissingImage => _missingImage ?? ImageCache[Constant.MissingImgIcon, false];
        public static ImageSource LoadingImage => _loadingImage ?? ImageCache[Constant.LoadingImgIcon, false];
        public static ImageSource FolderImage => _folderImage ?? ImageCache[Constant.FolderIcon, false];
        public const int SmallIconSize = 64;
        public const int FullIconSize = 256;
        public const int FullImageSize = 320;

        private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tiff", ".ico"];
        private static readonly string SvgExtension = ".svg";
        internal static Func<string, ThumbnailOptions, int, BitmapSource> ShellThumbnailLoader { get; set; } =
            (path, option, size) =>
                WindowsThumbnailProvider.GetThumbnail(
                    path,
                    size,
                    size,
                    option);

        private static ImageCache GetCache(bool loadFullImage) => loadFullImage ? PreviewImageCache : ImageCache;

        public static async Task InitializeAsync()
        {
            var usage = await Task.Run(() =>
            {
                _storage = new BinaryStorage<List<(string, bool)>>("Image");
                _hashGenerator ??= new ImageHashGenerator();

                var loadedUsage = LoadStorageToConcurrentDictionary();
                _storage.ClearData();

                ImageCache.Initialize(loadedUsage.Where(static x => !x.Item2));
                PreviewImageCache.Initialize(loadedUsage.Where(static x => x.Item2).Take(PreviewImageCacheCapacity));

                _defaultImage = LoadPinnedBuiltinIcon(Constant.DefaultIcon);
                _missingImage = LoadPinnedBuiltinIcon(Constant.MissingImgIcon);
                _loadingImage = LoadPinnedBuiltinIcon(Constant.LoadingImgIcon);
                _folderImage = LoadPinnedBuiltinIcon(Constant.FolderIcon);

                return loadedUsage;
            }).ConfigureAwait(false);

            CancellationTokenSource previousCts;
            Task previousTask;
            lock (_preloadLock)
            {
                var preloadCts = new CancellationTokenSource();
                previousCts = _preloadCts;
                previousTask = _preloadTask;
                _preloadCts = preloadCts;

                var preloadToken = preloadCts.Token;
                _preloadTask = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(PreloadDelay, preloadToken).ConfigureAwait(false);
                        await Stopwatch.InfoAsync(ClassName, "Preload images cost", async () =>
                        {
                            using var semaphore = new SemaphoreSlim(PreloadMaxConcurrency, PreloadMaxConcurrency);
                            var tasks = new List<Task>(usage.Count);
                            try
                            {
                                foreach (var (path, isFullImage) in usage)
                                {
                                    if (preloadToken.IsCancellationRequested)
                                    {
                                        break;
                                    }

                                    await semaphore.WaitAsync(preloadToken).ConfigureAwait(false);
                                    tasks.Add(Task.Run(async () =>
                                    {
                                        try
                                        {
                                            await LoadAsync(path, isFullImage, cacheImage: true, preloadToken).ConfigureAwait(false);
                                        }
                                        catch (OperationCanceledException)
                                        {
                                        }
                                        finally
                                        {
                                            semaphore.Release();
                                        }
                                    }, CancellationToken.None));
                                }
                            }
                            catch (OperationCanceledException)
                            {
                            }
                            finally
                            {
                                if (tasks.Count > 0)
                                {
                                    await Task.WhenAll(tasks).ConfigureAwait(false);
                                }
                            }
                        }).ConfigureAwait(false);
                        if (!preloadToken.IsCancellationRequested)
                        {
                            Log.Info(ClassName, $"Number of preload images is <{ImageCache.CacheSize()}>, Images Number: {ImageCache.CacheSize()}, Unique Items {ImageCache.UniqueImagesInCache()}");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }, CancellationToken.None);
            }

            if (previousCts != null)
            {
                try
                {
                    previousCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                if (previousTask != null)
                {
                    _ = previousTask.ContinueWith(
                        static (_, state) => ((CancellationTokenSource)state)?.Dispose(),
                        previousCts,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else
                {
                    previousCts.Dispose();
                }
            }
        }

        internal static async Task WaitForPreloadIdleForTestsAsync()
        {
            CancellationTokenSource cts;
            Task task;
            lock (_preloadLock)
            {
                cts = Interlocked.Exchange(ref _preloadCts, null);
                task = _preloadTask;
                _preloadTask = Task.CompletedTask;
            }

            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (task != null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            cts?.Dispose();
        }

        private static ImageSource LoadPinnedBuiltinIcon(string iconPath)
        {
            if (!File.Exists(iconPath))
            {
                return null;
            }

            ImageSource img = new BitmapImage(new Uri(iconPath));
            img.Freeze();
            ImageCache[iconPath, false] = img;
            return img;
        }

        public static void Save()
        {
            lock (storageLock)
            {
                try
                {
                    _storage.Save([.. ImageCache.EnumerateEntries().Select(x => x.Key)]);
                }
                catch (System.Exception e)
                {
                    Log.Exception(ClassName, "Failed to save image cache to file", e);
                }
            }
        }

        private static List<(string, bool)> LoadStorageToConcurrentDictionary()
        {
            lock (storageLock)
            {
                return _storage.TryLoad([]);
            }
        }

        private class ImageResult
        {
            public ImageResult(ImageSource imageSource, ImageType imageType)
            {
                ImageSource = imageSource;
                ImageType = imageType;
            }

            public ImageType ImageType { get; }
            public ImageSource ImageSource { get; }
        }

        private enum ImageType
        {
            File,
            Folder,
            Data,
            ImageFile,
            FullImageFile,
            Error,
            Cache
        }

        private static async ValueTask<ImageResult> LoadInternalAsync(
            string path,
            bool loadFullImage = false,
            bool cacheImage = true,
            CancellationToken cancellationToken = default)
        {
            ImageResult imageResult;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(path))
                {
                    return new ImageResult(MissingImage, ImageType.Error);
                }

                // extra scope for use of same variable name
                {
                    if (GetCache(loadFullImage).TryGetValue(path, loadFullImage, out var imageSource))
                    {
                        return new ImageResult(imageSource, ImageType.Cache);
                    }
                }

                if (Uri.TryCreate(path, UriKind.RelativeOrAbsolute, out var uriResult)
                    && (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps))
                {
                    var image = await LoadRemoteImageAsync(loadFullImage, uriResult, cancellationToken).ConfigureAwait(false);
                    if (cacheImage)
                    {
                        GetCache(loadFullImage)[path, loadFullImage] = image;
                    }
                    return new ImageResult(image, ImageType.ImageFile);
                }

                if (path.StartsWith("data:image", StringComparison.OrdinalIgnoreCase))
                {
                    var imageSource = new BitmapImage(new Uri(path));
                    imageSource.Freeze();
                    return new ImageResult(imageSource, ImageType.Data);
                }

                imageResult = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return GetThumbnailResult(path, loadFullImage);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (System.Exception e)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // Get thumbnail may fail for certain images on the first try, retry again has proven to work
                    imageResult = await Task.Run(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return GetThumbnailResult(path, loadFullImage);
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (System.Exception e2)
                {
                    Log.Warn(ClassName, $"Failed to get thumbnail for {path} on first try: {e.Message}");
                    Log.Warn(ClassName, $"Failed to get thumbnail for {path} on second try: {e2.Message}");

                    ImageSource image = MissingImage;
                    if (cacheImage && !string.IsNullOrEmpty(path))
                    {
                        GetCache(loadFullImage)[path, loadFullImage] = image;
                    }
                    imageResult = new ImageResult(image, ImageType.Error);
                }
            }

            return imageResult;
        }

        private static async Task<BitmapImage> LoadRemoteImageAsync(
            bool loadFullImage,
            Uri uriResult,
            CancellationToken cancellationToken = default)
        {
            // Download image from url
            await using var resp = await Http.Http.GetStreamAsync(uriResult, cancellationToken).ConfigureAwait(false);
            await using var buffer = new MemoryStream();
            await resp.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            buffer.Seek(0, SeekOrigin.Begin);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (!loadFullImage)
            {
                image.DecodePixelHeight = SmallIconSize;
                image.DecodePixelWidth = SmallIconSize;
            }

            image.StreamSource = buffer;
            image.EndInit();
            image.StreamSource = null;
            image.Freeze();
            return image;
        }

        private static ImageResult GetThumbnailResult(string path, bool loadFullImage = false)
        {
            if (Directory.Exists(path))
                return GetDirectoryThumbnailResult(path, loadFullImage);

            if (!File.Exists(path))
                return GetMissingThumbnailResult();

            var extension = Path.GetExtension(path).ToLower();

            if (ImageExtensions.Contains(extension))
                return GetImageFileThumbnailResult(path, loadFullImage);

            if (extension == SvgExtension)
                return GetSvgFileThumbnailResult(path, loadFullImage);

            return GetFileThumbnailResult(path, loadFullImage);
        }

        private static ImageResult CreateImageResult(ImageSource image, ImageType type)
        {
            if (type != ImageType.Error && !image.IsFrozen)
            {
                image.Freeze();
            }

            return new ImageResult(image, type);
        }

        private static ImageResult GetMissingThumbnailResult()
        {
            return CreateImageResult(MissingImage, ImageType.Error);
        }

        private static ImageResult GetDirectoryThumbnailResult(string path, bool loadFullImage)
        {
            var size = loadFullImage ? FullIconSize : SmallIconSize;
            try
            {
                /* Directories can also have thumbnails instead of shell icons.
                 * Generating thumbnails for a bunch of folder results while scrolling
                 * could have a big impact on performance and Flow.Launcher responsibility.
                 * - Solution: just load the icon
                 */
                var image = GetShellThumbnail(path, ThumbnailOptions.IconOnly, size);
                return CreateImageResult(image, ImageType.Folder);
            }
            catch (System.Exception ex)
            {
                Log.Warn(ClassName, $"Failed to get shell thumbnail for folder {path}: {ex.Message}\nUsing default folder image as fallback.");
                return CreateImageResult(FolderImage, ImageType.Folder);
            }
        }

        private static ImageResult GetImageFileThumbnailResult(string path, bool loadFullImage)
        {
            if (loadFullImage)
            {
                try
                {
                    var image = LoadBitmapImageScaleToFitWithin(path, FullImageSize);
                    return CreateImageResult(image, ImageType.FullImageFile);
                }
                catch (NotSupportedException ex)
                {
                    Log.Warn(ClassName, $"Failed to load image file from path {path}: {ex.Message}\nUsing missing icon instead.");
                    return GetMissingThumbnailResult();
                }
            }

            try
            {
                /* Although the documentation for GetImage on MSDN indicates that
                 * if a thumbnail is available it will return one, this has proved to not
                 * be the case in many situations while testing.
                 * - Solution: explicitly pass the ThumbnailOnly flag
                 */
                var image = GetShellThumbnail(path, ThumbnailOptions.ThumbnailOnly);
                return CreateImageResult(image, ImageType.ImageFile);
            }
            catch (System.Exception ex)
            {
                Log.Debug(ClassName, $"Failed to get shell thumbnail for image file {path}: {ex.Message}\nTrying bitmap fallback.");

                try
                {
                    var image = LoadBitmapImageScaleToFitWithin(path, SmallIconSize);
                    return CreateImageResult(image, ImageType.ImageFile);
                }
                catch (System.Exception ex2)
                {
                    Log.Warn(ClassName, $"Failed to load image file from path {path}: {ex2.Message}\nUsing missing icon instead.");
                    return GetMissingThumbnailResult();
                }
            }
        }

        private static ImageResult GetSvgFileThumbnailResult(string path, bool loadFullImage)
        {
            try
            {
                var image = LoadSvgImage(path, loadFullImage);
                return CreateImageResult(image, ImageType.FullImageFile);
            }
            catch (System.Exception ex)
            {
                Log.Warn(ClassName, $"Failed to load SVG image from path {path}: {ex.Message}\nUsing missing icon instead.");
                return GetMissingThumbnailResult();
            }
        }

        private static ImageResult GetFileThumbnailResult(string path, bool loadFullImage)
        {
            var size = loadFullImage ? FullIconSize : SmallIconSize;
            try
            {
                var image = GetShellThumbnail(path, ThumbnailOptions.None, size);
                return CreateImageResult(image, ImageType.File);
            }
            catch (System.Exception ex)
            {
                Log.Debug(ClassName, $"Failed to get shell thumbnail for {path}: {ex.Message}\nTrying ExtractAssociatedIcon fallback.");

                if (TryExtractAssociatedIcon(path, size, out var image))
                {
                    return CreateImageResult(image, ImageType.File);
                }

                Log.Warn(ClassName, $"ExtractAssociatedIcon returned no icon for path: {path}\nUsing missing icon instead.");
                return GetMissingThumbnailResult();
            }
        }

        private static BitmapSource GetShellThumbnail(string path, ThumbnailOptions option = ThumbnailOptions.ThumbnailOnly,
            int size = SmallIconSize)
        {
            return ShellThumbnailLoader(path, option, size);
        }

        private static bool TryExtractAssociatedIcon(string path, int size, out BitmapSource image)
        {
            image = null;

            try
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (icon == null)
                {
                    return false;
                }

                image = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(size, size));
                image.Freeze();
                return true;
            }
            catch
            {
                image = null;
                return false;
            }
        }

        public static bool CacheContainImage(string path, bool loadFullImage = false)
        {
            return GetCache(loadFullImage).ContainsKey(path, loadFullImage);
        }

        public static bool TryGetValue(string path, bool loadFullImage, out ImageSource image)
        {
            return GetCache(loadFullImage).TryGetValue(path, loadFullImage, out image);
        }

        internal static int ListIconCacheSize() => ImageCache.CacheSize();

        internal static int PreviewCacheSize() => PreviewImageCache.CacheSize();

        internal static int PruneStaleGuidEntries(
            ConcurrentDictionary<string, string> guidToKey,
            IEnumerable<string> livePaths)
        {
            var liveSet = new HashSet<string>(livePaths, StringComparer.OrdinalIgnoreCase);
            var removed = 0;
            foreach (var entry in guidToKey)
            {
                if (!liveSet.Contains(entry.Value) && guidToKey.TryRemove(entry.Key, out _))
                {
                    removed++;
                }
            }

            return removed;
        }

        public static async ValueTask<ImageSource> LoadAsync(
            string path,
            bool loadFullImage = false,
            bool cacheImage = true,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var imageResult = await LoadInternalAsync(path, loadFullImage, cacheImage, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var img = imageResult.ImageSource;
            var isBuiltinFallback = img != null && (ReferenceEquals(img, _folderImage) || ReferenceEquals(img, _missingImage));
            if (imageResult.ImageType != ImageType.Error && imageResult.ImageType != ImageType.Cache && cacheImage)
            {
                var targetCache = GetCache(loadFullImage);
                // Populate targetCache BEFORE registering GuidToKey so concurrent pruning never evicts a newly added key.
                targetCache[path, loadFullImage] = img;

                if (!isBuiltinFallback)
                {
                    // we need to get image hash
                    string hash = EnableImageHash ? HashGenerator.GetHashFromImage(img) : null;
                    if (hash != null)
                    {
                        if (GuidToKey.TryGetValue(hash, out string key))
                        {
                            // image already exists
                            img = targetCache[key, loadFullImage] ?? img;
                            targetCache[path, loadFullImage] = img;
                        }
                        else
                        {
                            if (GuidToKey.Count > 2048 && Interlocked.CompareExchange(ref _pruningGuidMap, 1, 0) == 0)
                            {
                                try
                                {
                                    PruneStaleGuidEntries(
                                        GuidToKey,
                                        ImageCache.EnumerateEntries().Select(static x => x.Key.Item1)
                                            .Concat(PreviewImageCache.EnumerateEntries().Select(static x => x.Key.Item1)));
                                }
                                finally
                                {
                                    Volatile.Write(ref _pruningGuidMap, 0);
                                }
                            }

                            // save guid key
                            GuidToKey[hash] = path;
                        }
                    }
                }
            }

            return img;
        }

        private static bool TryGetBitmapImageDimensionsFromMetadata(string path, out int width, out int height)
        {
            width = 0;
            height = 0;

            try
            {
                using var stream = File.OpenRead(path);
                var decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.DelayCreation,
                    BitmapCacheOption.None);

                var frame = decoder.Frames.FirstOrDefault();
                if (frame is null)
                    return false;

                width = frame.PixelWidth;
                height = frame.PixelHeight;
                return width > 0 && height > 0;
            }
            catch
            {
                return false;
            }
        }

        private static BitmapImage LoadBitmapImageScaleToFitWithin(string path, int maxSize)
        {
            BitmapImage decodedImage = null;

            // try to get the image's dimensions from metadata before fully decoding the image
            bool metadataReadSucceeded = TryGetBitmapImageDimensionsFromMetadata(path, out var width, out var height);

            // if we couldn't read the metadata then fully load the image and get dimensions from that
            if (!metadataReadSucceeded)
            {
                decodedImage = LoadBitmapImage(path);
                width = decodedImage.PixelWidth;
                height = decodedImage.PixelHeight;
            }

            // If resizing is unnecessary, return the original image
            // (reusing the already decoded image if available).
            if (width <= maxSize && height <= maxSize)
            {
                return decodedImage ?? LoadBitmapImage(path);
            }

            bool widthIsLarger = width >= height;

            // LoadBitmapImage will maintain aspect ratio so we only need to scale by the largest dimension
            if (widthIsLarger)
            {
                return LoadBitmapImage(path, decodePixelWidth: maxSize);
            }
            else
            {
                return LoadBitmapImage(path, decodePixelHeight: maxSize);
            }
        }

        private static BitmapImage LoadBitmapImage(string path, int? decodePixelWidth = null, int? decodePixelHeight = null)
        {
            BitmapImage image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;

            if (decodePixelWidth.HasValue)
            {
                image.DecodePixelWidth = decodePixelWidth.Value;
            }

            if (decodePixelHeight.HasValue)
            {
                image.DecodePixelHeight = decodePixelHeight.Value;
            }

            image.EndInit();
            return image;
        }

        private static RenderTargetBitmap LoadSvgImage(string path, bool loadFullImage = false)
        {
            // Set up drawing settings
            var desiredHeight = loadFullImage ? FullImageSize : SmallIconSize;
            var drawingSettings = new WpfDrawingSettings
            {
                IncludeRuntime = true,
                // Set IgnoreRootViewbox to false to respect the SVG's viewBox
                IgnoreRootViewbox = false
            };

            // Load and render the SVG
            var converter = new FileSvgReader(drawingSettings);
            var drawing = converter.Read(new Uri(path));

            // Calculate scale to achieve desired height
            var drawingBounds = drawing.Bounds;
            if (drawingBounds.Height <= 0)
            {
                throw new InvalidOperationException($"Invalid SVG dimensions: Height must be greater than zero in {path}");
            }
            var scale = desiredHeight / drawingBounds.Height;
            var scaledWidth = drawingBounds.Width * scale;
            var scaledHeight = drawingBounds.Height * scale;

            // Convert the Drawing to a Bitmap
            var drawingVisual = new DrawingVisual();
            using (DrawingContext drawingContext = drawingVisual.RenderOpen())
            {
                drawingContext.PushTransform(new ScaleTransform(scale, scale));
                // Move the artwork to the bitmap origin, its bounds can start inside the viewBox.
                drawingContext.PushTransform(new TranslateTransform(-drawingBounds.X, -drawingBounds.Y));
                drawingContext.DrawDrawing(drawing);
            }

            // Create a RenderTargetBitmap to hold the rendered image
            var bitmap = new RenderTargetBitmap(
                (int)Math.Ceiling(scaledWidth),
                (int)Math.Ceiling(scaledHeight),
                96, // DpiX
                96, // DpiY
                PixelFormats.Pbgra32);
            bitmap.Render(drawingVisual);

            return bitmap;
        }
    }
}
