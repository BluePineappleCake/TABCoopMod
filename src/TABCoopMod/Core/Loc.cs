using TABCoopMod.Core;

namespace TABCoopMod
{
    /// <summary>
    /// Minimal UI localization switch. Chinese (CHS/CHT) game language keeps the original
    /// Chinese texts; every other game language gets English.
    /// Usage at call sites: (L.Zh ? "中文" : "English") so only one string is built.
    /// Override for testing with env var TABCOOP_LANG=zh|en.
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

        private static int ReadOverride()
        {
            try
            {
                string v = System.Environment.GetEnvironmentVariable("TABCOOP_LANG");
                if (string.IsNullOrEmpty(v)) return 0;
                v = v.Trim().ToLowerInvariant();
                if (v.StartsWith("zh") || v == "chs" || v == "cht") return 1;
                if (v.StartsWith("en")) return -1;
            }
            catch { }
            return 0;
        }
    }
}
