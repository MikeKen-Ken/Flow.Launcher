using System.Collections.Generic;

namespace Flow.Launcher.Core.Resource
{
    internal static class AvailableLanguages
    {
        public static Language English = new Language("en", "English");
        public static Language Chinese = new Language("zh-cn", "中文");

        public static List<Language> GetAvailableLanguages()
        {
            return new List<Language>
            {
                English,
                Chinese
            };
        }

        public static string GetSystemTranslation(string languageCode)
        {
            return languageCode switch
            {
                "en" => "System",
                "zh-cn" => "系统",
                _ => "System",
            };
        }
    }
}
