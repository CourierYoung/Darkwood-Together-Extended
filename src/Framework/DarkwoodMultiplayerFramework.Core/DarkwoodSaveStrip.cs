using System;
using System.Text.RegularExpressions;

namespace DarkwoodMultiplayerFramework.Core;

/// <summary>
/// Strip the A* graph from savs.dat before transferring a guest save.
/// </summary>
public static class DarkwoodSaveStrip
{
    // Match a JSON graph string, including escaped quotes and backslashes.
    private static readonly Regex GraphField = new Regex("(\"graph\"\\s*:\\s*)\"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.Compiled);

    /// <summary>
    /// Return null if the field is missing or ambiguous so the caller sends the original save.
    /// Replace the byte array with JSON null. An empty string can break deserialization
    /// and prevent the game from restoring characters and their bindings.
    /// </summary>
    public static string? TryStrip(string json)
    {
        var matches = GraphField.Matches(json);
        if (matches.Count != 1) return null;
        return GraphField.Replace(json, "$1null");
    }
}
