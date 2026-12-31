#nullable disable
using System;
using DarkwoodMultiplayerFramework.Core;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        internal static bool English
        {
            get
            {
                var language = Language.CurrentLanguage();
                return language != LanguageCode.ZH && language != LanguageCode.TW &&
                    !language.ToString().StartsWith("ZH_", StringComparison.Ordinal);
            }
        }

        static void InstallLanguage()
        {
            MultiplayerText.UseEnglish = () => English;
            Hook(RT, "get_StateDisplay", after: nameof(LocalDisplay));
            Hook(RT, "get_TransferProgress", after: nameof(LocalDisplay));
        }

        static void LocalDisplay(ref string __result) => __result = Translate(__result);

        internal static string Translate(string text) => MultiplayerText.Select(text, English);

        internal static string Format(FormattableString text) => MultiplayerText.Format(text);

        static string MenuLabel(string id, string text)
        {
            // Room names come from players, even when they happen to match a menu label.
            if (id.Length == 5 && id.StartsWith("Room", StringComparison.Ordinal) && char.IsDigit(id[4]))
                return text;
            return Translate(text);
        }
    }
}
