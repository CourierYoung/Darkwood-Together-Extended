// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace DarkwoodMultiplayerFramework.Core;

internal static class MultiplayerText
{
    // The game supplies the active language. Standalone users and diagnostics default to English.
    internal static Func<bool> UseEnglish = () => true;
    private static readonly Lazy<Dictionary<string, string>> Chinese =
        new Lazy<Dictionary<string, string>>(ReadTranslations);

    private static Dictionary<string, string> ReadTranslations()
    {
        using var stream = typeof(MultiplayerText).Assembly.GetManifestResourceStream("DarkwoodTogether.zh-CN.json");
        if (stream == null) return new Dictionary<string, string>();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd())
            ?? new Dictionary<string, string>();
    }

    internal static string Select(string text, bool english)
    {
        if (english || string.IsNullOrEmpty(text)) return text;
        return Chinese.Value.TryGetValue(text, out var translated) ? translated : text;
    }

    // Translate the template before inserting names, key bindings or progress values.
    internal static string Format(FormattableString text) =>
        string.Format(Select(text.Format, UseEnglish()), text.GetArguments());
}
