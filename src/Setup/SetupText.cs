// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DarkwoodTogether.Setup
{
    internal static class SetupText
    {
        // Capture the Windows display language once so background checks use the same language as the window.
        static readonly Dictionary<string, string> Translations = ReadTranslations();

        internal static string FontName => Translations.Count == 0 ? "Segoe UI" : "Microsoft YaHei UI";

        static Dictionary<string, string> ReadTranslations()
        {
            var words = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "zh",
                StringComparison.OrdinalIgnoreCase)) return words;

            using (var stream = typeof(SetupText).Assembly.GetManifestResourceStream("Setup.zh-CN.tsv"))
            {
                if (stream == null) return words;
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        int tab = line.IndexOf('\t');
                        if (tab <= 0 || tab == line.Length - 1) continue;
                        string key = line.Substring(0, tab).Replace("\\n", "\n");
                        words[key] = line.Substring(tab + 1).Replace("\\n", "\n");
                    }
                }
            }
            return words;
        }

        internal static string T(string english)
        {
            return Translations.TryGetValue(english, out var translation) ? translation : english;
        }

        internal static string T(string english, object value)
        {
            return string.Format(CultureInfo.CurrentCulture, T(english), value);
        }
    }
}
