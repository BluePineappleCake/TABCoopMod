using TABCoopMod.Core;

namespace TABCoopMod
{
    /// <summary>
    /// Minimal UI localization switch. Chinese and German game languages use their localized
    /// texts; other languages fall back to English.
    /// Override with TABCOOP_LANG=zh|de|en.
    /// </summary>
    internal static class L
    {
        private static readonly int Forced = ReadOverride();

        public static bool Zh
        {
            get
            {
                if (Forced != 0) return Forced > 0;
                return GameBridge.IsGameLanguageChinese();
            }
        }

        public static bool De
        {
            get
            {
                if (Forced != 0) return Forced == 2;
                return GameBridge.IsGameLanguageGerman();
            }
        }

        public static string T(string zh, string en, string de)
        {
            if (De) return de;
            return Zh ? zh : en;
        }

        private static int ReadOverride()
        {
            try
            {
                string v = System.Environment.GetEnvironmentVariable("TABCOOP_LANG");
                if (string.IsNullOrEmpty(v)) return 0;
                v = v.Trim().ToLowerInvariant();
                if (v.StartsWith("zh") || v == "chs" || v == "cht") return 1;
                if (v.StartsWith("de") || v == "ger") return 2;
                if (v.StartsWith("en")) return -1;
            }
            catch { }
            return 0;
        }
    }
}
