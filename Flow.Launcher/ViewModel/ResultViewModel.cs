using System;
using System.Collections.Generic;
using System.Drawing.Text;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Flow.Launcher.History;
using Flow.Launcher.Infrastructure.Image;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Storage;

namespace Flow.Launcher.ViewModel
{
    public class ResultViewModel : BaseModel
    {
        private static readonly string ClassName = nameof(ResultViewModel);

        private static readonly PrivateFontCollection FontCollection = new();
        private static readonly Dictionary<string, string> Fonts = new();
        private static readonly Lock _fontLock = new();

        private readonly HistoryPresentation _historyPresentation;

        public ResultViewModel(Result result, Settings settings)
        {
            Settings = settings;

            if (result == null) return;

            Result = result;

            if (result is LastOpenedHistoryResult historyResult)
            {
                _historyPresentation = HistoryPresentation.From(historyResult);
            }

            if (Result.Glyph is { FontFamily: not null } glyph)
            {
                // Checks if it's a system installed font, which does not require path to be provided.
                if (glyph.FontFamily.EndsWith(".ttf") || glyph.FontFamily.EndsWith(".otf"))
                {
                    string fontFamilyPath = glyph.FontFamily;

                    if (!Path.IsPathRooted(fontFamilyPath))
                    {
                        fontFamilyPath = Path.Combine(Result.PluginDirectory, fontFamilyPath);
                    }

                    string resolvedFontFamily;
                    lock (_fontLock)
                    {
                        if (!Fonts.TryGetValue(fontFamilyPath, out resolvedFontFamily))
                        {
                            FontCollection.AddFontFile(fontFamilyPath);
                            resolvedFontFamily = $"{Path.GetDirectoryName(fontFamilyPath)}/#{FontCollection.Families[^1].Name}";
                            Fonts[fontFamilyPath] = resolvedFontFamily;
                        }
                    }

                    Glyph = glyph with
                    {
                        FontFamily = resolvedFontFamily
                    };
                }
                else
                {
                    Glyph = glyph;
                }
            }
        }

        public Settings Settings { get; }

        public Visibility ShowDefaultPreview => Result.PreviewPanel == null && Result.HostedPreview == null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ShowIcon
        {
            get
            {
                // If both glyph and image icons are not available, it will then be the default icon
                if (!ImgIconAvailable && !GlyphAvailable)
                    return Visibility.Visible;

                // Although user can choose to use glyph icons, plugins may choose to supply only image icons.
                // In this case we ignore the setting because otherwise icons will not display as intended
                if (Settings.UseGlyphIcons && !GlyphAvailable && ImgIconAvailable)
                    return Visibility.Visible;

                return !Settings.UseGlyphIcons && ImgIconAvailable ? Visibility.Visible : Visibility.Hidden;
            }
        }

        public Visibility ShowPreviewImage
        {
            get
            {
                if (PreviewImageAvailable)
                    return Visibility.Visible;
                
                // Fall back to icon
                return ShowIcon;
            }
        }

        public double IconRadius
        {
            get
            {
                if (Result.RoundedIcon)
                    return IconXY / 2;
                
                return IconXY;
            }
        }

        public Visibility ShowGlyph
        {
            get
            {
                // Although user can choose to not use glyph icons, plugins may choose to supply only glyph icons.
                // In this case we ignore the setting because otherwise icons will not display as intended
                if (!Settings.UseGlyphIcons && !ImgIconAvailable && GlyphAvailable)
                    return Visibility.Visible;

                return Settings.UseGlyphIcons && GlyphAvailable ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public Visibility ShowBadge
        {
            get
            {
                // If results do not allow badges, or user has disabled badges in settings,
                // or badge icon is not available, then do not show badge
                if (!Result.ShowBadge || !Settings.ShowBadges || !BadgeIconAvailable)
                    return Visibility.Collapsed;

                // If user has set to show badges only for global results, and this is not a global result,
                // then do not show badge
                if (Settings.ShowBadgesGlobalOnly && !IsGlobalQuery)
                    return Visibility.Collapsed;

                return Visibility.Visible;
            }
        }

        public bool IsGlobalQuery => string.IsNullOrEmpty(Result.OriginQuery.ActionKeyword);

        private bool GlyphAvailable => Glyph is not null;

        private bool ImgIconAvailable => !string.IsNullOrEmpty(Result.IcoPathAbsolute) || Result.Icon is not null;

        private bool BadgeIconAvailable => !string.IsNullOrEmpty(Result.BadgeIcoPath) || Result.BadgeIcon is not null;

        private bool PreviewImageAvailable => !string.IsNullOrEmpty(Result.Preview.PreviewImagePath) || Result.Preview.PreviewDelegate != null;

        public string ShowTitleToolTip => string.IsNullOrEmpty(Result.TitleToolTip)
            ? Result.Title
            : Result.TitleToolTip;

        private string _resolvedSubTitleToolTip;

        public string ShowSubTitleToolTip => _resolvedSubTitleToolTip
            ?? (string.IsNullOrEmpty(Result.SubTitleToolTip)
                ? Result.SubTitle
                : Result.SubTitleToolTip);

        internal void ResolveSubTitleToolTip()
        {
            if (_resolvedSubTitleToolTip != null || Result?.SubTitleToolTipProvider == null)
                return;

            try
            {
                var resolved = Result.SubTitleToolTipProvider();
                _resolvedSubTitleToolTip = resolved ?? Result.SubTitle ?? string.Empty;
            }
            catch (Exception e)
            {
                App.API?.LogDebug(ClassName, $"Failed to resolve lazy tooltip for <{Result?.Title}>: {e.Message}");
                _resolvedSubTitleToolTip = Result?.SubTitleToolTip ?? Result?.SubTitle ?? string.Empty;
            }

            OnPropertyChanged(nameof(ShowSubTitleToolTip));
        }

        public Visibility ShowDefaultSubTitle => _historyPresentation == null
            ? Visibility.Visible
            : Visibility.Collapsed;

        public Visibility ShowHistoryPresentation => _historyPresentation == null
            ? Visibility.Collapsed
            : Visibility.Visible;

        public bool IsHistoryPresentation => _historyPresentation != null;

        public int SlotIndex { get; private set; } = -1;

        public int Ordinal => SlotIndex is >= 0 and < 10 ? (SlotIndex == 9 ? 0 : SlotIndex + 1) : 0;

        public Visibility HotkeyVisibility => SlotIndex is >= 0 and < 10 ? Visibility.Visible : Visibility.Collapsed;

        internal void SetSlotIndex(int index)
        {
            if (SlotIndex == index)
                return;

            var oldOrdinal = Ordinal;
            var oldHotkeyVisibility = HotkeyVisibility;
            SlotIndex = index;

            if (Ordinal != oldOrdinal)
                OnPropertyChanged(nameof(Ordinal));

            if (HotkeyVisibility != oldHotkeyVisibility)
                OnPropertyChanged(nameof(HotkeyVisibility));
        }

        public Visibility ShowDeleteHistoryButton => Result is LastOpenedHistoryResult { SourceHistoryItem: not null }
            ? Visibility.Visible
            : Visibility.Collapsed;

        public Visibility ShowHistoryPluginName => string.IsNullOrEmpty(_historyPresentation?.PluginName)
            ? Visibility.Collapsed
            : Visibility.Visible;

        public Visibility ShowHistoryAction => string.IsNullOrEmpty(_historyPresentation?.ActionLabel)
            ? Visibility.Collapsed
            : Visibility.Visible;

        public string HistoryPluginName => _historyPresentation?.PluginName ?? string.Empty;

        public string HistoryActionLabel => _historyPresentation?.ActionLabel ?? string.Empty;

        public HistoryActionKind HistoryActionKind => _historyPresentation?.ActionKind ?? HistoryActionKind.Unknown;

        public string HistoryCommand => _historyPresentation?.Command ?? string.Empty;

        public string HistoryExecutedTime => _historyPresentation?.ExecutedTime ?? string.Empty;

        public string HistoryExecutedTimeToolTip => _historyPresentation?.ExecutedTimeToolTip ?? string.Empty;

        private volatile bool _imageLoaded;
        private volatile bool _badgeImageLoaded;
        private volatile bool _previewImageLoaded;

        private ImageSource _image = ImageLoader.LoadingImage;
        private ImageSource _badgeImage = ImageLoader.LoadingImage;
        private ImageSource _previewImage = ImageLoader.LoadingImage;

        public ImageSource Image
        {
            get
            {
                if (!_imageLoaded)
                {
                    _imageLoaded = true;
                    _ = LoadImageAsync();
                }

                return _image;
            }
            private set => _image = value;
        }

        public ImageSource BadgeImage
        {
            get
            {
                if (!_badgeImageLoaded)
                {
                    if (ShowBadge != Visibility.Visible)
                        return _badgeImage;

                    _badgeImageLoaded = true;
                    _ = LoadBadgeImageAsync();
                }

                return _badgeImage;
            }
            private set => _badgeImage = value;
        }

        public ImageSource PreviewImage
        {
            get
            {
                if (!_previewImageLoaded)
                {
                    if (IsMarkdownPreview || ShowDefaultPreview != Visibility.Visible || ShowPreviewImage != Visibility.Visible)
                        return _previewImage;

                    _previewImageLoaded = true;
                    _ = LoadPreviewImageAsync();
                }

                return _previewImage;
            }
            private set => _previewImage = value;
        }

        /// <summary>
        /// Determines if to use the full width of the preview panel
        /// </summary>
        public bool UseBigThumbnail => Result.Preview.IsMedia;

        public GlyphInfo Glyph { get; set; }

        private async Task<ImageSource> LoadImageInternalAsync(string imagePath, Result.IconDelegate icon, bool loadFullImage)
        {
            if (string.IsNullOrEmpty(imagePath) && icon != null)
            {
                try
                {
                    return icon();
                }
                catch (Exception e)
                {
                    App.API.LogException(ClassName,
                        $"IcoPath is empty and exception when calling IconDelegate for result <{Result.Title}> of plugin <{Result.PluginDirectory}>",
                        e);
                }
            }

            return await App.API.LoadImageAsync(imagePath, loadFullImage).ConfigureAwait(false);
        }

        private async Task LoadImageAsync()
        {
            var imagePath = Result.IcoPathAbsolute;
            var iconDelegate = Result.Icon;
            if (ImageLoader.TryGetValue(imagePath, false, out var img))
            {
                _image = img;
            }
            else
            {
                // We need to modify the property not field here to trigger the OnPropertyChanged event
                Image = await LoadImageInternalAsync(imagePath, iconDelegate, false).ConfigureAwait(false);
            }
        }

        private async Task LoadBadgeImageAsync()
        {
            var badgeImagePath = Result.BadgeIcoPath;
            var badgeIconDelegate = Result.BadgeIcon;
            if (ImageLoader.TryGetValue(badgeImagePath, false, out var img))
            {
                _badgeImage = img;
            }
            else
            {
                // We need to modify the property not field here to trigger the OnPropertyChanged event
                BadgeImage = await LoadImageInternalAsync(badgeImagePath, badgeIconDelegate, false).ConfigureAwait(false);
            }
        }

        private async Task LoadPreviewImageAsync()
        {
            var imagePath = Result.Preview.PreviewImagePath ?? Result.IcoPathAbsolute;
            var iconDelegate = Result.Preview.PreviewDelegate ?? Result.Icon;
            if (ImageLoader.TryGetValue(imagePath, true, out var img))
            {
                _previewImage = img;
            }
            else
            {
                // We need to modify the property not field here to trigger the OnPropertyChanged event
                PreviewImage = await LoadImageInternalAsync(imagePath, iconDelegate, true).ConfigureAwait(false);
            }
        }

        public void LoadPreviewImage()
        {
            if (!IsMarkdownPreview && ShowDefaultPreview == Visibility.Visible && !_previewImageLoaded && ShowPreviewImage == Visibility.Visible)
            {
                _previewImageLoaded = true;
                _ = LoadPreviewImageAsync();
            }
        }

        public string PreviewDescription => Result.Preview?.Description ?? Result.SubTitle;

        public bool IsMarkdownPreview => Result.Preview?.ContentType == PreviewContentType.Markdown;

        public Result Result { get; }
        public int ResultProgress
        {
            get
            {
                if (Result.ProgressBar == null)
                    return 0;

                return Result.ProgressBar.Value;
            }
        }

        public string QuerySuggestionText { get; set; }

        public double IconXY { get; set; } = 32;

        public override bool Equals(object obj)
        {
            return obj is ResultViewModel r && Result.Equals(r.Result);
        }

        public override int GetHashCode()
        {
            return Result.GetHashCode();
        }

        public override string ToString()
        {
            return Result.ToString();
        }
    }
}
