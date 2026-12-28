using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.SharedModels;
using Microsoft.Win32;

namespace Flow.Launcher.Core.Resource
{
    public class Theme
    {
        #region Properties & Fields

        private readonly string ClassName = nameof(Theme);

        public bool BlurEnabled { get; private set; }

        private const string ThemeMetadataNamePrefix = "Name:";
        private const string ThemeMetadataIsDarkPrefix = "IsDark:";
        private const string ThemeMetadataHasBlurPrefix = "HasBlur:";

        private const int ShadowExtraMargin = 32;

        private readonly IPublicAPI _api;
        private readonly Settings _settings;

        public event EventHandler ThemeChanged;
        private readonly List<string> _themeDirectories = new();
        private ResourceDictionary _oldResource;
        private string _oldTheme;
        private string _cachedThemeName;
        private ResourceDictionary _cachedThemeDict;
        private Style _cachedOriginalWindowBorderStyle;
        private long _refreshSequence;
        private const string Folder = Constant.Themes;
        private const string Extension = ".xaml";
        private static string DirectoryPath => Path.Combine(Constant.ProgramDirectory, Folder);
        private static string UserDirectoryPath => Path.Combine(DataLocation.DataDirectory(), Folder);

        private static readonly Dictionary<string, string> RemovedBuiltInThemeFallbacks = new(StringComparer.OrdinalIgnoreCase)
        {
            ["BlurBlack Darker"] = Constant.DefaultTheme,
            ["BlurBlack"] = Constant.DefaultTheme,
            ["BlurWhite"] = Constant.DefaultTheme,
            ["Circle System"] = Constant.DefaultTheme,
            ["Pink"] = Constant.DefaultTheme,
            ["Cyan Dark"] = "Darker",
            ["Darker Glass"] = "Darker",
            ["Discord Dark"] = "Darker",
            ["Gray"] = "Darker",
            ["League"] = "Darker",
            ["Midnight"] = "Darker",
            ["Sublime"] = "Darker",
            ["Ubuntu"] = "Darker",
        };

        private Thickness _themeResizeBorderThickness;

        internal int ThemeDictionaryLoadCount { get; private set; }

        internal void ResetThemeDictionaryLoadCount() => ThemeDictionaryLoadCount = 0;

        #endregion

        #region Constructor

        public Theme(IPublicAPI publicAPI, Settings settings)
        {
            _api = publicAPI;
            _settings = settings;

            _themeDirectories.Add(DirectoryPath);
            _themeDirectories.Add(UserDirectoryPath);
            MakeSureThemeDirectoriesExist();

            var dicts = Application.Current.Resources.MergedDictionaries;
            _oldResource = dicts.FirstOrDefault(d =>
            {
                if (d.Source == null) return false;

                var p = d.Source.AbsolutePath;
                return p.Contains(Folder) && Path.GetExtension(p) == Extension;
            });

            if (_oldResource != null)
            {
                _oldTheme = Path.GetFileNameWithoutExtension(_oldResource.Source.AbsolutePath);
            }
            else
            {
                _api.LogError(ClassName, "Current theme resource not found. Initializing with default theme.");
                _oldTheme = Constant.DefaultTheme;
            }
        }

        #endregion

        #region Theme Resources

        private void MakeSureThemeDirectoriesExist()
        {
            foreach (var dir in _themeDirectories.Where(dir => !Directory.Exists(dir)))
            {
                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch (Exception e)
                {
                    _api.LogException(ClassName, $"Exception when create directory <{dir}>", e);
                }
            }
        }

        private void UpdateResourceDictionary(ResourceDictionary dictionaryToUpdate)
        {
            // Add new resources
            if (!Application.Current.Resources.MergedDictionaries.Contains(dictionaryToUpdate))
            {
                Application.Current.Resources.MergedDictionaries.Add(dictionaryToUpdate);
            }

            // Remove old resources
            if (_oldResource != null && _oldResource != dictionaryToUpdate &&
                Application.Current.Resources.MergedDictionaries.Contains(_oldResource))
            {
                Application.Current.Resources.MergedDictionaries.Remove(_oldResource);
            }

            _oldResource = dictionaryToUpdate;
        }

        /// <summary>
        /// Updates only the font settings and refreshes the UI.
        /// </summary>
        public void UpdateFonts()
        {
            try
            {
                // Load a ResourceDictionary for the specified theme.
                var theme = _settings.Theme;
                var dict = GetThemeResourceDictionary(theme);

                // Apply font settings and window width to the theme resource.
                ApplyFontSettings(dict);
                ApplyWindowWidthSetting(dict);
                ApplyFlattenedSelectedStateResources(dict);
                CacheActiveThemeDictionary(theme, dict);
                UpdateResourceDictionary(dict);

                // Must apply blur and drop shadow effects using the already loaded dictionary
                _ = RefreshFrameCoreAsync(theme, dict);
            }
            catch (Exception e)
            {
                _api.LogException(ClassName, "Error occurred while updating theme fonts", e);
            }
        }

        /// <summary>
        /// Loads and applies font settings to the theme resource.
        /// </summary>
        private void ApplyFontSettings(ResourceDictionary dict)
        {
            if (TryFindStyle(dict, "QueryBoxStyle", out _) &&
                TryFindStyle(dict, "QuerySuggestionBoxStyle", out _))
            {
                var queryFontFamily = new FontFamily(_settings.QueryBoxFont);
                var queryFontStyle = FontHelper.GetFontStyleFromInvariantStringOrNormal(_settings.QueryBoxFontStyle);
                var queryFontWeight = FontHelper.GetFontWeightFromInvariantStringOrNormal(_settings.QueryBoxFontWeight);
                var queryFontStretch = FontHelper.GetFontStretchFromInvariantStringOrNormal(_settings.QueryBoxFontStretch);

                MutateStyle(dict, "QueryBoxStyle", style =>
                    SetFontProperties(style, queryFontFamily, queryFontStyle, queryFontWeight, queryFontStretch, true));
                MutateStyle(dict, "QuerySuggestionBoxStyle", style =>
                    SetFontProperties(style, queryFontFamily, queryFontStyle, queryFontWeight, queryFontStretch, false));
            }

            if (TryFindStyle(dict, "ItemTitleStyle", out _) &&
                TryFindStyle(dict, "ItemTitleSelectedStyle", out _) &&
                TryFindStyle(dict, "ItemHotkeyStyle", out _) &&
                TryFindStyle(dict, "ItemHotkeySelectedStyle", out _))
            {
                var resultFontFamily = new FontFamily(_settings.ResultFont);
                var resultFontStyle = FontHelper.GetFontStyleFromInvariantStringOrNormal(_settings.ResultFontStyle);
                var resultFontWeight = FontHelper.GetFontWeightFromInvariantStringOrNormal(_settings.ResultFontWeight);
                var resultFontStretch = FontHelper.GetFontStretchFromInvariantStringOrNormal(_settings.ResultFontStretch);

                MutateStyle(dict, "ItemTitleStyle", style =>
                    SetFontProperties(style, resultFontFamily, resultFontStyle, resultFontWeight, resultFontStretch, false));
                MutateStyle(dict, "ItemTitleSelectedStyle", style =>
                    SetFontProperties(style, resultFontFamily, resultFontStyle, resultFontWeight, resultFontStretch, false));
                MutateStyle(dict, "ItemHotkeyStyle", style =>
                    SetFontProperties(style, resultFontFamily, resultFontStyle, resultFontWeight, resultFontStretch, false));
                MutateStyle(dict, "ItemHotkeySelectedStyle", style =>
                    SetFontProperties(style, resultFontFamily, resultFontStyle, resultFontWeight, resultFontStretch, false));
            }

            if (TryFindStyle(dict, "ItemSubTitleStyle", out _) &&
                TryFindStyle(dict, "ItemSubTitleSelectedStyle", out _))
            {
                var subFontFamily = new FontFamily(_settings.ResultSubFont);
                var subFontStyle = FontHelper.GetFontStyleFromInvariantStringOrNormal(_settings.ResultSubFontStyle);
                var subFontWeight = FontHelper.GetFontWeightFromInvariantStringOrNormal(_settings.ResultSubFontWeight);
                var subFontStretch = FontHelper.GetFontStretchFromInvariantStringOrNormal(_settings.ResultSubFontStretch);

                MutateStyle(dict, "ItemSubTitleStyle", style =>
                    SetFontProperties(style, subFontFamily, subFontStyle, subFontWeight, subFontStretch, false));
                MutateStyle(dict, "ItemSubTitleSelectedStyle", style =>
                    SetFontProperties(style, subFontFamily, subFontStyle, subFontWeight, subFontStretch, false));
            }
        }

        private static void MutateStyle(ResourceDictionary dict, string key, Action<Style> mutator)
        {
            if (dict == null || mutator == null || !TryFindStyle(dict, key, out var style))
                return;

            if (!style.IsSealed && dict.Contains(key))
            {
                mutator(style);
                return;
            }

            // Mutate the unattached clone BEFORE assigning dict[key] = clone;
            // assigning first triggers WPF DynamicResource resolution and seals the clone immediately,
            // and cloning when inherited from Base.xaml avoids mutating shared Base.xaml styles.
            var clone = new Style(style.TargetType);
            ThemeHelper.CopyStyle(style, clone);
            mutator(clone);
            dict[key] = clone;
        }

        /// <summary>
        /// Applies font properties to a Style.
        /// </summary>
        private static void SetFontProperties(Style style, FontFamily fontFamily, FontStyle fontStyle, FontWeight fontWeight, FontStretch fontStretch, bool isTextBox)
        {
            // Remove existing font-related setters  
            if (isTextBox)
            {
                //  First, find the setters to remove and store them in a list  
                var settersToRemove = style.Setters
                    .OfType<Setter>()
                    .Where(setter =>
                        setter.Property == Control.FontFamilyProperty ||
                        setter.Property == Control.FontStyleProperty ||
                        setter.Property == Control.FontWeightProperty ||
                        setter.Property == Control.FontStretchProperty)
                    .ToList();

                // Remove each found setter one by one  
                foreach (var setter in settersToRemove)
                {
                    style.Setters.Remove(setter);
                }

                // Add New font setter
                style.Setters.Add(new Setter(Control.FontFamilyProperty, fontFamily));
                style.Setters.Add(new Setter(Control.FontStyleProperty, fontStyle));
                style.Setters.Add(new Setter(Control.FontWeightProperty, fontWeight));
                style.Setters.Add(new Setter(Control.FontStretchProperty, fontStretch));

                //  Set caret brush (retain existing logic)
                var caretBrushPropertyValue = style.Setters.OfType<Setter>().Any(x => x.Property.Name == "CaretBrush");
                var foregroundPropertyValue = style.Setters.OfType<Setter>().Where(x => x.Property.Name == "Foreground")
                    .Select(x => x.Value).FirstOrDefault();
                if (!caretBrushPropertyValue && foregroundPropertyValue != null)
                    style.Setters.Add(new Setter(TextBoxBase.CaretBrushProperty, foregroundPropertyValue));
            }
            else
            {
                var settersToRemove = style.Setters
                    .OfType<Setter>()
                    .Where(setter =>
                        setter.Property == TextBlock.FontFamilyProperty ||
                        setter.Property == TextBlock.FontStyleProperty ||
                        setter.Property == TextBlock.FontWeightProperty ||
                        setter.Property == TextBlock.FontStretchProperty)
                    .ToList();

                foreach (var setter in settersToRemove)
                {
                    style.Setters.Remove(setter);
                }

                style.Setters.Add(new Setter(TextBlock.FontFamilyProperty, fontFamily));
                style.Setters.Add(new Setter(TextBlock.FontStyleProperty, fontStyle));
                style.Setters.Add(new Setter(TextBlock.FontWeightProperty, fontWeight));
                style.Setters.Add(new Setter(TextBlock.FontStretchProperty, fontStretch));
            }
        }

        private void CacheActiveThemeDictionary(string theme, ResourceDictionary dict)
        {
            _cachedThemeName = theme;
            _cachedThemeDict = dict;
            if (dict != null && dict.Contains("WindowBorderStyle") && dict["WindowBorderStyle"] is Style style)
            {
                var snapshot = new Style(typeof(Border));
                ThemeHelper.CopyStyle(style, snapshot);
                _cachedOriginalWindowBorderStyle = snapshot;
            }
            else
            {
                _cachedOriginalWindowBorderStyle = null;
            }
        }

        private ResourceDictionary GetCachedOrLoadThemeDictionary(string theme)
        {
            if (_cachedThemeDict != null
                && string.Equals(_cachedThemeName, theme, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedThemeDict;
            }

            var dict = GetResourceDictionary(theme);
            CacheActiveThemeDictionary(theme, dict);
            return dict;
        }

        private Style CloneCachedOrCurrentWindowBorderStyle(ResourceDictionary dict)
        {
            var source = string.Equals(_cachedThemeName, _settings.Theme, StringComparison.OrdinalIgnoreCase)
                && _cachedOriginalWindowBorderStyle != null
                ? _cachedOriginalWindowBorderStyle
                : (dict.Contains("WindowBorderStyle") ? dict["WindowBorderStyle"] as Style : null);
            if (source == null)
                return null;

            var clone = new Style(typeof(Border));
            ThemeHelper.CopyStyle(source, clone);
            return clone;
        }

        private ResourceDictionary GetThemeResourceDictionary(string theme)
        {
            var uri = GetThemePath(theme);
            ThemeDictionaryLoadCount++;
            var dict = new ResourceDictionary
            {
                Source = new Uri(uri, UriKind.Absolute)
            };

            return dict;
        }

        private void ApplyWindowWidthSetting(ResourceDictionary dict)
        {
            /* Ignore Theme Window Width and use setting */
            var width = _settings.WindowSize;
            MutateStyle(dict, "WindowStyle", windowStyle =>
                ThemeHelper.ReplaceSetter(windowStyle, new Setter(FrameworkElement.WidthProperty, width)));
        }

        private bool TryFindPreloadedBuiltInThemeDictionary(string theme, string resolvedThemePath, out ResourceDictionary preloadedDict)
        {
            preloadedDict = null;
            if (string.IsNullOrEmpty(theme) || string.IsNullOrEmpty(resolvedThemePath))
                return false;

            // Only reuse App.xaml's preloaded pack dictionary when the resolved path is a built-in theme
            // (not overridden by a user custom theme in UserDirectoryPath).
            if (!string.Equals(Path.GetDirectoryName(resolvedThemePath), DirectoryPath, StringComparison.OrdinalIgnoreCase))
                return false;

            var merged = Application.Current?.Resources?.MergedDictionaries;
            if (merged == null || merged.Count == 0)
                return false;

            var suffix = $"/{Folder}/{theme}{Extension}";
            var exactRelative = $"{Folder}/{theme}{Extension}";

            for (var i = 0; i < merged.Count; i++)
            {
                var candidate = merged[i];
                var original = candidate?.Source?.OriginalString;
                if (string.IsNullOrEmpty(original))
                    continue;

                var normalized = original.Replace('\\', '/');
                if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                    normalized.Equals(exactRelative, StringComparison.OrdinalIgnoreCase))
                {
                    preloadedDict = candidate;
                    return true;
                }
            }

            return false;
        }

        private ResourceDictionary GetResourceDictionary(string theme)
        {
            var dict = GetThemeResourceDictionary(theme);
            ConfigureThemeDictionary(dict);
            return dict;
        }

        private void ConfigureThemeDictionary(ResourceDictionary dict)
        {
            ApplyFontSettings(dict);
            ApplyWindowWidthSetting(dict);
            ApplyFlattenedSelectedStateResources(dict);
        }

        public ResourceDictionary GetCurrentResourceDictionary()
        {
            return GetResourceDictionary(_settings.Theme);
        }

        private ThemeData GetThemeDataFromPath(string path)
        {
            using var reader = XmlReader.Create(path);
            reader.Read();

            var extensionlessName = Path.GetFileNameWithoutExtension(path);

            if (reader.NodeType is not XmlNodeType.Comment)
                return new ThemeData(extensionlessName, extensionlessName);

            var commentLines = reader.Value.Trim().Split('\n').Select(v => v.Trim());

            var name = extensionlessName;
            bool? isDark = null;
            bool? hasBlur = null;
            foreach (var line in commentLines)
            {
                if (line.StartsWith(ThemeMetadataNamePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    name = line[ThemeMetadataNamePrefix.Length..].Trim();
                }
                else if (line.StartsWith(ThemeMetadataIsDarkPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (bool.TryParse(line[ThemeMetadataIsDarkPrefix.Length..].Trim(), out var parsedIsDark))
                    {
                        isDark = parsedIsDark;
                    }
                }
                else if (line.StartsWith(ThemeMetadataHasBlurPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (bool.TryParse(line[ThemeMetadataHasBlurPrefix.Length..].Trim(), out var parsedHasBlur))
                    {
                        hasBlur = parsedHasBlur;
                    }
                }
            }

            return new ThemeData(extensionlessName, name, isDark, hasBlur);
        }

        private string GetThemePath(string themeName)
        {
            foreach (string themeDirectory in _themeDirectories)
            {
                string path = Path.Combine(themeDirectory, themeName + Extension);
                if (File.Exists(path))
                {
                    return path;
                }
            }

            return string.Empty;
        }

        #endregion

        #region Get & Change Theme

        public ThemeData GetCurrentTheme()
        {
            var themes = GetAvailableThemes();
            var matchingTheme = themes.FirstOrDefault(t => t.FileNameWithoutExtension == _settings.Theme);
            if (matchingTheme == null &&
                !string.IsNullOrEmpty(_settings.Theme) &&
                RemovedBuiltInThemeFallbacks.TryGetValue(_settings.Theme, out var fallbackTheme))
            {
                matchingTheme = themes.FirstOrDefault(t => t.FileNameWithoutExtension == fallbackTheme)
                    ?? themes.FirstOrDefault(t => t.FileNameWithoutExtension == Constant.DefaultTheme);
            }
            if (matchingTheme == null)
            {
                _api.LogWarn(ClassName, $"No matching theme found for '{_settings.Theme}'. Falling back to the first available theme.");
            }
            return matchingTheme ?? themes.FirstOrDefault();
        }

        public List<ThemeData> GetAvailableThemes()
        {
            var themes = new List<ThemeData>();
            foreach (var themeDirectory in _themeDirectories)
            {
                var filePaths = Directory
                    .GetFiles(themeDirectory)
                    .Where(filePath => filePath.EndsWith(Extension) && !filePath.EndsWith("Base.xaml"))
                    .Select(GetThemeDataFromPath);
                themes.AddRange(filePaths);
            }

            return themes.OrderBy(o => o.Name).ToList();
        }

        public bool ChangeTheme(string theme = null)
        {
            if (string.IsNullOrEmpty(theme)) theme = _settings.Theme;

            string path = GetThemePath(theme);
            if (string.IsNullOrEmpty(path) &&
                !string.IsNullOrEmpty(theme) &&
                RemovedBuiltInThemeFallbacks.TryGetValue(theme, out var fallbackTheme))
            {
                var fallbackPath = GetThemePath(fallbackTheme);
                if (string.IsNullOrEmpty(fallbackPath) && !string.Equals(fallbackTheme, Constant.DefaultTheme, StringComparison.OrdinalIgnoreCase))
                {
                    fallbackTheme = Constant.DefaultTheme;
                    fallbackPath = GetThemePath(fallbackTheme);
                }

                if (!string.IsNullOrEmpty(fallbackPath))
                {
                    _api.LogInfo(ClassName, $"Legacy built-in theme <{theme}> was removed; migrating silently to <{fallbackTheme}>.");
                    _settings.Theme = fallbackTheme;
                    return ChangeTheme(fallbackTheme);
                }
            }

            try
            {
                if (string.IsNullOrEmpty(path))
                    throw new DirectoryNotFoundException($"Theme path can't be found <{path}>");

                _settings.Theme = theme;

                // Always allow re-loading default theme, in case of failure of switching to a new theme from default theme
                if ((_oldTheme != theme || theme == Constant.DefaultTheme) && _oldResource?.Source != null)
                {
                    _oldTheme = Path.GetFileNameWithoutExtension(_oldResource.Source.AbsolutePath);
                }

                // Parse and configure the theme dictionary once, reusing App.xaml's preloaded theme on startup when available.
                ResourceDictionary dict;
                if ((_oldResource == null || _cachedThemeDict == null) &&
                    TryFindPreloadedBuiltInThemeDictionary(theme, path, out var preloadedDict))
                {
                    dict = preloadedDict;
                    ConfigureThemeDictionary(dict);
                }
                else
                {
                    dict = GetResourceDictionary(theme);
                }

                CacheActiveThemeDictionary(theme, dict);
                BlurEnabled = Win32Helper.IsBackdropSupported() && IsThemeBlurEnabled(dict);

                // Apply blur and drop shadow effect so that we do not need to call it again
                _ = RefreshFrameCoreAsync(theme, dict);

                return true;
            }
            catch (DirectoryNotFoundException)
            {
                _api.LogError(ClassName, $"Theme <{theme}> path can't be found");
                if (theme != Constant.DefaultTheme)
                {
                    _api.ShowMsgBox(Localize.theme_load_failure_path_not_exists(theme));
                    ChangeTheme(Constant.DefaultTheme);
                }
                return false;
            }
            catch (XamlParseException e)
            {
                _api.LogException(ClassName, $"Theme <{theme}> fail to parse xaml", e);
                if (theme != Constant.DefaultTheme)
                {
                    _api.ShowMsgBox(Localize.theme_load_failure_parse_error(theme));
                    ChangeTheme(Constant.DefaultTheme);
                }
                return false;
            }
            catch (Exception e)
            {
                _api.LogException(ClassName, $"Theme <{theme}> fail to load", e);
                if (theme != Constant.DefaultTheme)
                {
                    _api.ShowMsgBox(Localize.theme_load_failure_parse_error(theme));
                    ChangeTheme(Constant.DefaultTheme);
                }
                return false;
            }
        }

        #endregion

        #region Shadow Effect

        public void AddDropShadowEffectToCurrentTheme() => AddDropShadowEffectToCurrentTheme(null);

        private void AddDropShadowEffectToCurrentTheme(ResourceDictionary preloadedDict)
        {
            // Reuse cached theme dictionary and unmodified border style snapshot so repeated toggles do not re-parse XAML or drift margins.
            var dict = preloadedDict ?? GetCachedOrLoadThemeDictionary(_settings.Theme);
            var windowBorderStyle = CloneCachedOrCurrentWindowBorderStyle(dict);
            if (windowBorderStyle == null) return;

            // Get a new unsealed style based on the old one, and copy Resources and Triggers
            var newWindowBorderStyle = new Style(typeof(Border));
            ThemeHelper.CopyStyle(windowBorderStyle, newWindowBorderStyle);

            // Identify existing Margin to calculate new Margin, and copy other setters
            Setter existingMarginSetter = null;
            foreach (var setterBase in windowBorderStyle.Setters)
            {
                if (setterBase is Setter setter)
                {
                    // Skip existing Margin (we'll replace it)
                    if (setter.Property == FrameworkElement.MarginProperty)
                    {
                        existingMarginSetter = setter;
                        continue;
                    }

                    // Skip existing Effect (we'll ensure strictly one is added)
                    if (setter.Property == UIElement.EffectProperty) continue;
                }

                // Add other setters (e.g. Background, BorderThickness)
                newWindowBorderStyle.Setters.Add(setterBase);
            }

            // Calculate new Margin
            Thickness newMargin;
            if (existingMarginSetter == null)
            {
                newMargin = new Thickness(ShadowExtraMargin, 12, ShadowExtraMargin, ShadowExtraMargin);
            }
            else
            {
                var baseMargin = (Thickness)existingMarginSetter.Value;
                newMargin = new Thickness(
                    baseMargin.Left + ShadowExtraMargin,
                    baseMargin.Top + ShadowExtraMargin,
                    baseMargin.Right + ShadowExtraMargin,
                    baseMargin.Bottom + ShadowExtraMargin);
            }

            // Add new Margin Setter
            ThemeHelper.ReplaceSetter(newWindowBorderStyle, new Setter(FrameworkElement.MarginProperty, newMargin));

            // Add Drop Shadow Effect Setter
            ThemeHelper.ReplaceSetter(newWindowBorderStyle, new Setter
            {
                Property = UIElement.EffectProperty,
                Value = new DropShadowEffect
                {
                    Opacity = 0.3,
                    ShadowDepth = 12,
                    Direction = 270,
                    BlurRadius = 30
                }
            });

            SetResizeBoarderThickness(newMargin);

            Application.Current.Resources["WindowBorderStyle"] = newWindowBorderStyle;
        }

        public void RemoveDropShadowEffectFromCurrentTheme() => RemoveDropShadowEffectFromCurrentTheme(null);

        private void RemoveDropShadowEffectFromCurrentTheme(ResourceDictionary preloadedDict)
        {
            // Reuse cached theme dictionary and unmodified border style snapshot so repeated toggles do not re-parse XAML or drift margins.
            var dict = preloadedDict ?? GetCachedOrLoadThemeDictionary(_settings.Theme);
            var windowBorderStyle = CloneCachedOrCurrentWindowBorderStyle(dict);
            if (windowBorderStyle == null) return;

            // Get a new unsealed style based on the old one, and copy Resources and Triggers
            var newWindowBorderStyle = new Style(typeof(Border));
            ThemeHelper.CopyStyle(windowBorderStyle, newWindowBorderStyle);

            // Copy Setters, excluding the Effect setter and updating the Margin setter
            // Only adjust margin if there's actually a shadow effect to remove,
            // preventing it from shrinking on repeated calls.
            bool hasEffect = windowBorderStyle.Setters.OfType<Setter>()
                .Any(s => s.Property == UIElement.EffectProperty);

            foreach (var setterBase in windowBorderStyle.Setters)
            {
                if (setterBase is Setter setter)
                {
                    // Skip existing Effect (We'll remove it)
                    if (setter.Property == UIElement.EffectProperty) continue;

                    // Update Margin by subtracting the extra margin we added for the shadow
                    if (hasEffect && setter.Property == FrameworkElement.MarginProperty)
                    {
                        var currentMargin = (Thickness)setter.Value;
                        var newMargin = new Thickness(
                            currentMargin.Left - ShadowExtraMargin,
                            currentMargin.Top - ShadowExtraMargin,
                            currentMargin.Right - ShadowExtraMargin,
                            currentMargin.Bottom - ShadowExtraMargin);
                        ThemeHelper.ReplaceSetter(newWindowBorderStyle, new Setter(FrameworkElement.MarginProperty, newMargin));
                        continue;
                    }
                }

                newWindowBorderStyle.Setters.Add(setterBase);
            }

            SetResizeBoarderThickness(null);

            Application.Current.Resources["WindowBorderStyle"] = newWindowBorderStyle;
        }

        public void SetResizeBorderThickness(WindowChrome windowChrome, bool fixedWindowSize)
        {
            if (fixedWindowSize)
            {
                windowChrome.ResizeBorderThickness = new Thickness(0);
            }
            else
            {
                windowChrome.ResizeBorderThickness = _themeResizeBorderThickness;
            }
        }

        // because adding drop shadow effect will change the margin of the window,
        // we need to update the window chrome thickness to correct set the resize border
        private void SetResizeBoarderThickness(Thickness? effectMargin)
        {
            var window = Application.Current?.MainWindow;
            if (window == null) return;
            if (WindowChrome.GetWindowChrome(window) is WindowChrome windowChrome)
            {
                if (effectMargin != null && Application.Current?.Resources["MainWindowBorderStyle"] != null)
                {
                    effectMargin = null;
                }

                // Save the theme resize border thickness so that we can restore it if we change ResizeWindow setting
                if (effectMargin == null)
                {
                    _themeResizeBorderThickness = SystemParameters.WindowResizeBorderThickness;
                }
                else
                {
                    _themeResizeBorderThickness = new Thickness(
                        effectMargin.Value.Left + SystemParameters.WindowResizeBorderThickness.Left,
                        effectMargin.Value.Top + SystemParameters.WindowResizeBorderThickness.Top,
                        effectMargin.Value.Right + SystemParameters.WindowResizeBorderThickness.Right,
                        effectMargin.Value.Bottom + SystemParameters.WindowResizeBorderThickness.Bottom);
                }

                // Apply the resize border thickness to the window chrome
                SetResizeBorderThickness(windowChrome, _settings.KeepMaxResults);
            }
        }

        #endregion

        #region Blur Handling

        /// <summary>
        /// Refreshes the frame to apply the current theme settings.
        /// </summary>
        public Task RefreshFrameAsync() => RefreshFrameCoreAsync(_settings.Theme, null);

        private async Task RefreshFrameCoreAsync(string theme, ResourceDictionary preloadedDict)
        {
            var sequence = Interlocked.Increment(ref _refreshSequence);
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _refreshSequence) != sequence)
                    return;

                try
                {
                    // Get the actual backdrop type and drop shadow effect settings
                    var (backdropType, useDropShadowEffect) = GetActualValue();
                    var dict = preloadedDict ?? GetCachedOrLoadThemeDictionary(theme);

                    SetBlurForWindow(theme, backdropType, dict);
                    AutoDropShadow(useDropShadowEffect, dict);
                    SetResizeBoarderThickness(null);
                }
                catch (Exception e)
                {
                    _api.LogException(ClassName, $"Failed to refresh theme frame for <{theme}>", e);
                }
            }, DispatcherPriority.Render);
        }

        /// <summary>
        /// Sets the blur for a window via DWM system backdrop / frame margins
        /// </summary>
        public async Task SetBlurForWindowAsync()
        {
            var sequence = Interlocked.Increment(ref _refreshSequence);
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _refreshSequence) != sequence)
                    return;

                try
                {
                    // Also re-apply drop shadow so superseding a RefreshFrameCoreAsync never drops shadow updates.
                    var (backdropType, useDropShadowEffect) = GetActualValue();
                    var dict = GetCachedOrLoadThemeDictionary(_settings.Theme);

                    SetBlurForWindow(_settings.Theme, backdropType, dict);
                    AutoDropShadow(useDropShadowEffect, dict);
                    SetResizeBoarderThickness(null);
                }
                catch (Exception e)
                {
                    _api.LogException(ClassName, $"Failed to set blur for theme <{_settings.Theme}>", e);
                }
            }, DispatcherPriority.Render);
        }

        /// <summary>
        /// Synchronously initializes WindowChrome and DWM backdrop/opaque fallback for the given window
        /// using the already-cached theme dictionary (zero extra XAML parses).
        /// </summary>
        public void SyncWindowFrame(Window window)
        {
            if (window == null)
                return;

            var dict = _cachedThemeDict;
            if (dict == null)
            {
                if (WindowChrome.GetWindowChrome(window) is WindowChrome chrome)
                {
                    chrome.GlassFrameThickness = new Thickness(0, 0, 0, 1);
                    SetResizeBorderThickness(chrome, _settings.KeepMaxResults);
                }

                Win32Helper.DWMSetShadowEnabledForWindow(window);
                return;
            }

            var (backdropType, _) = GetActualValue();
            ApplyFrameToWindow(window, backdropType, dict, updateResourcesAndNotify: false);
        }

        /// <summary>
        /// Gets the actual backdrop type and drop shadow effect settings based on the current theme status.
        /// </summary>
        public (BackdropTypes BackdropType, bool UseDropShadowEffect) GetActualValue()
        {
            var backdropType = _settings.BackdropType;
            var useDropShadowEffect = _settings.UseDropShadowEffect;

            // When changed non-blur theme, change to backdrop to none
            if (!BlurEnabled)
            {
                backdropType = BackdropTypes.None;
            }

            // Dropshadow on and control disabled.(user can't change dropshadow with blur theme)
            if (BlurEnabled)
            {
                useDropShadowEffect = true;
            }

            return (backdropType, useDropShadowEffect);
        }

        private void SetBlurForWindow(string theme, BackdropTypes backdropType, ResourceDictionary preloadedDict = null)
        {
            var dict = preloadedDict ?? GetCachedOrLoadThemeDictionary(theme);
            if (dict == null) return;

            var mainWindow = Application.Current.MainWindow;
            if (mainWindow == null) return;

            ApplyFrameToWindow(mainWindow, backdropType, dict, updateResourcesAndNotify: true);
        }

        private void ApplyFrameToWindow(
            Window mainWindow,
            BackdropTypes backdropType,
            ResourceDictionary dict,
            bool updateResourcesAndNotify)
        {
            var windowBorderStyle = dict.Contains("WindowBorderStyle") ? dict["WindowBorderStyle"] as Style : null;
            if (windowBorderStyle == null) return;

            // Always mutate a fresh unsealed clone so repeated backdrop switches (Mica/Acrylic/None)
            // never corrupt or stall on a sealed Style in the cached dictionary.
            var originalWindowBorderStyle = CloneCachedOrCurrentWindowBorderStyle(dict) ?? new Style(typeof(Border));

            var hasBlur = IsThemeBlurEnabled(dict);
            var wantsBackdrop = BlurEnabled && hasBlur && Win32Helper.IsBackdropSupported() && backdropType != BackdropTypes.None;
            var backdropApplied = wantsBackdrop && Win32Helper.DWMSetBackdropForWindow(mainWindow, backdropType);
            var windowChrome = WindowChrome.GetWindowChrome(mainWindow);

            if (backdropApplied)
            {
                if (windowChrome != null)
                {
                    windowChrome.GlassFrameThickness = new Thickness(-1);
                }

                var backdropBrush = backdropType == BackdropTypes.Acrylic
                    ? Brushes.Transparent
                    : ThemeHelper.GetFrozenSolidColorBrush(Color.FromArgb(1, 0, 0, 0));

                var liveBorderStyle = BuildLiveMainWindowBorderStyle(originalWindowBorderStyle, backdropBrush);
                ColorizeWindowCore(backdropType, dict, originalWindowBorderStyle, mainWindow, isBackdropActive: true);
                Win32Helper.DWMSetCornerPreferenceForWindow(mainWindow, "Round");

                Application.Current.Resources["MainWindowBorderStyle"] = liveBorderStyle;

                if (updateResourcesAndNotify)
                {
                    var blurredBorderStyle = CloneCachedOrCurrentWindowBorderStyle(dict) ?? new Style(typeof(Border));
                    ThemeHelper.ReplaceSetter(blurredBorderStyle, new Setter(Border.BackgroundProperty, backdropBrush));
                    ThemeHelper.ReplaceSetter(blurredBorderStyle, new Setter(Border.CornerRadiusProperty, new CornerRadius(0)));
                    Application.Current.Resources["WindowBorderStyle"] = blurredBorderStyle;
                }

                SetResizeBoarderThickness(null);
            }
            else
            {
                Win32Helper.DWMSetBackdropForWindow(mainWindow, BackdropTypes.None);
                if (windowChrome != null)
                {
                    windowChrome.GlassFrameThickness = new Thickness(0, 0, 0, 1);
                }

                var selectedBg = ColorizeWindowCore(BackdropTypes.None, dict, originalWindowBorderStyle, mainWindow, isBackdropActive: false);
                var opaqueBrush = ThemeHelper.GetFrozenSolidColorBrush(Color.FromRgb(selectedBg.R, selectedBg.G, selectedBg.B));
                var liveBorderStyle = BuildLiveMainWindowBorderStyle(originalWindowBorderStyle, opaqueBrush);

                Application.Current.Resources["MainWindowBorderStyle"] = liveBorderStyle;

                if (updateResourcesAndNotify)
                {
                    Application.Current.Resources["WindowBorderStyle"] = originalWindowBorderStyle;
                }

                if (Win32Helper.IsWindows11())
                {
                    Win32Helper.DWMSetCornerPreferenceForWindow(mainWindow, "Round");
                }
                else
                {
                    Win32Helper.DWMSetCornerPreferenceForWindow(mainWindow, "Default");
                    Win32Helper.DWMSetShadowEnabledForWindow(mainWindow);
                }

                SetResizeBoarderThickness(null);
            }

            if (updateResourcesAndNotify)
            {
                UpdateResourceDictionary(dict);
                ThemeChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private static Style BuildLiveMainWindowBorderStyle(Style originalWindowBorderStyle, Brush background)
        {
            var liveStyle = new Style(typeof(Border));
            if (originalWindowBorderStyle != null)
            {
                ThemeHelper.CopyStyle(originalWindowBorderStyle, liveStyle);
            }

            // Live MainWindow uses native DWM drop shadow and corner rounding (or Win10 DWM frame)
            // rather than software DropShadowEffect / 32px phantom margin.
            ThemeHelper.ReplaceSetter(liveStyle, new Setter(FrameworkElement.MarginProperty, new Thickness(0)));
            ThemeHelper.ReplaceSetter(liveStyle, new Setter(UIElement.EffectProperty, null));
            ThemeHelper.ReplaceSetter(liveStyle, new Setter(Border.CornerRadiusProperty, new CornerRadius(0)));
            if (background != null)
            {
                ThemeHelper.ReplaceSetter(liveStyle, new Setter(Border.BackgroundProperty, background));
            }

            return liveStyle;
        }

        private void AutoDropShadow(bool useDropShadowEffect, ResourceDictionary preloadedDict = null)
        {
            if (BlurEnabled)
                return; // Blur themes have no drop shadow effect

            if (useDropShadowEffect)
            {
                AddDropShadowEffectToCurrentTheme(preloadedDict);
            }
            else
            {
                RemoveDropShadowEffectFromCurrentTheme(preloadedDict);
            }
        }

        // Get Background Color from WindowBorderStyle when there not color for BG.
        // for theme has not "LightBG" or "DarkBG" case.
        private static Color GetWindowBorderStyleBackground(ResourceDictionary resources, Style windowBorderStyle)
        {
            windowBorderStyle ??= resources["WindowBorderStyle"] as Style;
            if (windowBorderStyle == null)
                return Colors.Transparent;

            var backgroundSetter = windowBorderStyle.Setters
                .OfType<Setter>()
                .FirstOrDefault(s => s.Property == Border.BackgroundProperty);

            if (backgroundSetter != null)
            {
                // Background's Value is DynamicColor Case
                var backgroundValue = backgroundSetter.Value;

                if (backgroundValue is SolidColorBrush solidColorBrush)
                {
                    return solidColorBrush.Color; // Return SolidColorBrush's Color
                }
                else if (backgroundValue is DynamicResourceExtension dynamicResource)
                {
                    // When DynamicResource Extension it is, Key is resource's name.
                    var resourceKey = backgroundSetter.Value.ToString();

                    // find key in resource and return color.
                    if (resources.Contains(resourceKey))
                    {
                        var colorResource = resources[resourceKey];
                        if (colorResource is SolidColorBrush colorBrush)
                        {
                            return colorBrush.Color;
                        }
                        else if (colorResource is Color color)
                        {
                            return color;
                        }
                    }
                }
            }

            return Colors.Transparent; // Default is transparent
        }

        private void ApplyPreviewBackground(Style windowBorderStyle, Color? bgColor = null)
        {
            if (bgColor == null) return;

            // Create a new Style for the preview
            var previewStyle = new Style(typeof(Border));

            // Copy the selected theme's style before its resources are installed globally.
            if (windowBorderStyle != null)
            {
                // Copy the original style, including the base style if it exists
                ThemeHelper.CopyStyle(windowBorderStyle, previewStyle);
            }

            // Apply background color (remove transparency in color)
            var backgroundColor = Color.FromRgb(bgColor.Value.R, bgColor.Value.G, bgColor.Value.B);
            previewStyle.Setters.Add(new Setter(Border.BackgroundProperty, ThemeHelper.GetFrozenSolidColorBrush(backgroundColor)));

            // The blur theme keeps the corner round fixed (applying DWM code to modify it causes rendering issues).
            // The non-blur theme retains the previously set WindowBorderStyle.
            if (BlurEnabled)
            {
                previewStyle.Setters.Add(new Setter(Border.CornerRadiusProperty, new CornerRadius(5)));
                previewStyle.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1)));
            }

            // Set the new style to the resource
            Application.Current.Resources["PreviewWindowBorderStyle"] = previewStyle;
        }

        // Keep this exact private signature without overloads for reflection callers (e.g. ThemePreviewTest).
        private void ColorizeWindow(string theme, BackdropTypes backdropType)
        {
            var dict = GetThemeResourceDictionary(theme);
            if (dict == null) return;

            var originalWindowBorderStyle = dict["WindowBorderStyle"] as Style;
            var mainWindow = Application.Current.MainWindow;
            var isBackdropActive = IsThemeBlurEnabled(dict) && Win32Helper.IsBackdropSupported() && backdropType != BackdropTypes.None;
            ColorizeWindowCore(backdropType, dict, originalWindowBorderStyle, mainWindow, isBackdropActive);
        }

        private Color ColorizeWindowCore(
            BackdropTypes backdropType,
            ResourceDictionary dict,
            Style originalWindowBorderStyle,
            Window mainWindow,
            bool isBackdropActive)
        {
            if (dict == null) return Colors.Transparent;

            // Refresh flattened selected-state brushes/properties on every frame colorize so OS Light/Dark/Accent switches propagate immediately.
            ApplyFlattenedSelectedStateResources(dict);

            if (mainWindow == null) return Colors.Transparent;

            // SystemBG value check (Auto, Light, Dark)
            var systemBG = dict.Contains("SystemBG") ? dict["SystemBG"] as string : "Auto"; // 기본값 Auto

            // Check the user's ColorScheme setting
            var colorScheme = _settings.ColorScheme;

            // Final decision on whether to use dark mode
            var useDarkMode = false;

            // If systemBG is not "Auto", prioritize it over ColorScheme and set the mode based on systemBG value
            if (systemBG == "Dark")
            {
                useDarkMode = true;  // Dark
            }
            else if (systemBG == "Light")
            {
                useDarkMode = false; // Light
            }
            else if (systemBG == "Auto")
            {
                // If systemBG is "Auto", decide based on ColorScheme
                if (colorScheme == "Dark")
                {
                    useDarkMode = true;
                }
                else if (colorScheme == "Light")
                {
                    useDarkMode = false;
                }
                else
                {
                    // Check system dark mode setting (read AppsUseLightTheme value)
                    var themeValue = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int lightTheme ? lightTheme : 1;
                    var isSystemDark = themeValue == 0;
                    useDarkMode = isSystemDark;  // Auto (based on system setting)
                }
            }

            // Apply DWM Dark Mode
            Win32Helper.DWMSetDarkModeForWindow(mainWindow, useDarkMode);

            Color LightBG;
            Color DarkBG;

            // Retrieve LightBG value (fallback to WindowBorderStyle background color if not found)
            try
            {
                LightBG = dict.Contains("LightBG") ? (Color)dict["LightBG"] : GetWindowBorderStyleBackground(dict, originalWindowBorderStyle);
            }
            catch (Exception)
            {
                LightBG = GetWindowBorderStyleBackground(dict, originalWindowBorderStyle);
            }

            // Retrieve DarkBG value (fallback to LightBG if not found)
            try
            {
                DarkBG = dict.Contains("DarkBG") ? (Color)dict["DarkBG"] : LightBG;
            }
            catch (Exception)
            {
                DarkBG = LightBG;
            }

            // Select background color based on ColorScheme and SystemBG
            Color selectedBG = useDarkMode ? DarkBG : LightBG;
            ApplyPreviewBackground(originalWindowBorderStyle ?? dict["WindowBorderStyle"] as Style, selectedBG);

            if (!isBackdropActive || backdropType == BackdropTypes.None)
            {
                var opaqueColor = Color.FromRgb(selectedBG.R, selectedBG.G, selectedBG.B);
                mainWindow.Background = ThemeHelper.GetFrozenSolidColorBrush(opaqueColor);
            }
            else if (backdropType is BackdropTypes.Mica or BackdropTypes.MicaAlt)
            {
                mainWindow.Background = ThemeHelper.GetFrozenSolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            }
            else
            {
                mainWindow.Background = Brushes.Transparent;
            }

            return selectedBG;
        }

        private static bool IsThemeBlurEnabled(ResourceDictionary dict)
        {
            return dict.Contains("ThemeBlurEnabled") && dict["ThemeBlurEnabled"] is bool enabled && enabled;
        }

        private static void ApplyFlattenedSelectedStateResources(ResourceDictionary dict)
        {
            if (dict == null)
                return;

            if (TryFindStyle(dict, "ItemTitleSelectedStyle", out var titleSelectedStyle) &&
                TryGetStyleSetterValue(titleSelectedStyle, TextBlock.ForegroundProperty, out var titleFgRaw))
            {
                var titleFg = ResolveBrush(dict, titleFgRaw);
                if (titleFg != null)
                    dict["ItemTitleSelectedForeground"] = titleFg;
            }

            if (TryFindStyle(dict, "ItemSubTitleSelectedStyle", out var subTitleSelectedStyle))
            {
                if (TryGetStyleSetterValue(subTitleSelectedStyle, TextBlock.ForegroundProperty, out var subTitleFgRaw))
                {
                    var subTitleFg = ResolveBrush(dict, subTitleFgRaw);
                    if (subTitleFg != null)
                        dict["ItemSubTitleSelectedForeground"] = subTitleFg;
                }

                dict["ItemSubTitleSelectedOpacity"] =
                    TryGetStyleSetterValue(subTitleSelectedStyle, UIElement.OpacityProperty, out var subOpacity) &&
                    subOpacity is double subOpacityVal
                        ? subOpacityVal
                        : 1.0;
            }

            if (TryFindStyle(dict, "ItemBulletSelectedStyle", out var bulletSelectedStyle))
            {
                if (TryGetStyleSetterValue(bulletSelectedStyle, Border.BackgroundProperty, out var bulletBgRaw))
                {
                    var bulletBg = ResolveBrush(dict, bulletBgRaw);
                    if (bulletBg != null)
                        dict["ItemBulletSelectedBackground"] = bulletBg;
                }
                else
                {
                    dict["ItemBulletSelectedBackground"] = Brushes.Transparent;
                }

                dict["ItemBulletSelectedCornerRadius"] =
                    TryGetStyleSetterValue(bulletSelectedStyle, Border.CornerRadiusProperty, out var bulletRadius) &&
                    bulletRadius is CornerRadius cornerRadius
                        ? cornerRadius
                        : new CornerRadius(0);
            }

            if (TryFindStyle(dict, "ItemGlyphSelectedStyle", out var glyphSelectedStyle) &&
                TryGetStyleSetterValue(glyphSelectedStyle, TextBlock.ForegroundProperty, out var glyphFgRaw))
            {
                var glyphFg = ResolveBrush(dict, glyphFgRaw);
                if (glyphFg != null)
                    dict["ItemGlyphSelectedForeground"] = glyphFg;
            }

            if (TryFindStyle(dict, "ItemHotkeySelectedStyle", out var hotkeySelectedStyle))
            {
                if (TryGetStyleSetterValue(hotkeySelectedStyle, TextBlock.ForegroundProperty, out var hotkeyFgRaw))
                {
                    var hotkeyFg = ResolveBrush(dict, hotkeyFgRaw);
                    if (hotkeyFg != null)
                        dict["ItemHotkeySelectedForeground"] = hotkeyFg;
                }

                dict["ItemHotkeySelectedOpacity"] =
                    TryGetStyleSetterValue(hotkeySelectedStyle, UIElement.OpacityProperty, out var hotkeyOpacity) &&
                    hotkeyOpacity is double hotkeyOpacityVal
                        ? hotkeyOpacityVal
                        : 1.0;
            }

            if (TryFindStyle(dict, "ItemHotkeyBGSelectedStyle", out var hotkeyBgSelectedStyle) &&
                TryGetStyleSetterValue(hotkeyBgSelectedStyle, Border.BackgroundProperty, out var hotkeyBgRaw))
            {
                var hotkeyBg = ResolveBrush(dict, hotkeyBgRaw);
                if (hotkeyBg != null)
                    dict["ItemHotkeyBGSelectedBackground"] = hotkeyBg;
            }
        }

        private static bool TryFindStyle(ResourceDictionary dict, string key, out Style style)
        {
            if (TryFindInDictionary(dict, key, out var value) && value is Style found)
            {
                style = found;
                return true;
            }

            style = null;
            return false;
        }

        private static bool TryFindInDictionary(ResourceDictionary dict, object key, out object value)
        {
            if (dict == null || key == null)
            {
                value = null;
                return false;
            }

            if (dict.Contains(key))
            {
                value = dict[key];
                return true;
            }

            for (var i = dict.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                if (TryFindInDictionary(dict.MergedDictionaries[i], key, out value))
                    return true;
            }

            value = null;
            return false;
        }

        private static bool TryGetStyleSetterValue(Style style, DependencyProperty property, out object value)
        {
            for (var current = style; current != null; current = current.BasedOn)
            {
                for (var i = current.Setters.Count - 1; i >= 0; i--)
                {
                    if (current.Setters[i] is Setter setter && setter.Property == property)
                    {
                        value = setter.Value;
                        return true;
                    }
                }
            }

            value = null;
            return false;
        }

        private static Brush ResolveBrush(ResourceDictionary dict, object rawValue)
        {
            var current = rawValue;
            for (var depth = 0; current != null && depth < 8; depth++)
            {
                if (current is Brush brush)
                    return brush;

                if (current is Color color)
                    return ThemeHelper.GetFrozenSolidColorBrush(color);

                var resourceKey = current is DynamicResourceExtension dyn
                    ? dyn.ResourceKey
                    : TryGetResourceReferenceKey(current);

                if (resourceKey == null)
                    break;

                if (TryFindInDictionary(dict, resourceKey, out var inDict))
                {
                    current = inDict;
                    continue;
                }

                var inApp = Application.Current?.TryFindResource(resourceKey);
                if (inApp != null)
                {
                    current = inApp;
                    continue;
                }

                break;
            }

            return null;
        }

        private static object TryGetResourceReferenceKey(object value)
        {
            if (value == null)
                return null;

            var type = value.GetType();
            if (type.Name == "ResourceReferenceExpression")
            {
                return type.GetProperty("ResourceKey")?.GetValue(value);
            }

            return null;
        }

        #endregion
    }
}
