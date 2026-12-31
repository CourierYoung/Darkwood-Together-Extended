using System;
using System.Collections.Generic;
using System.Text;

namespace DarkwoodMultiplayerFramework.Protocol;

/// <summary>
/// Explain unmatched and ambiguous entity bindings.
/// </summary>
public sealed class EntityBindingDiagnostics
{
    public int Entries;
    public int Candidates;
    public int EntriesWithUid;
    public int EntriesWithoutUid;
    public int CandidatesWithUid;
    public int CandidatesWithoutUid;
    public int BoundA;
    public int BoundB;
    public int BoundC;
    public readonly Dictionary<byte, int> EntriesByKind = new Dictionary<byte, int>();
    public readonly Dictionary<byte, int> CandidatesByKind = new Dictionary<byte, int>();
    public readonly Dictionary<byte, int> AmbiguousByKind = new Dictionary<byte, int>();
    public readonly Dictionary<byte, int> UnboundByKind = new Dictionary<byte, int>();
    /// <summary>Count entries sharing a kind, unique ID and type.</summary>
    public readonly Dictionary<string, int> DuplicateUidTypeGroups = new Dictionary<string, int>();
    /// <summary>Count candidates sharing a kind, name and type.</summary>
    public readonly Dictionary<string, int> DuplicateNameTypeGroups = new Dictionary<string, int>();

    public void ObserveEntries(EntityBindingEntryWire[] entries)
    {
        Entries = entries.Length;
        foreach (var entry in entries)
        {
            EntriesByKind.TryGetValue(entry.Kind, out var kindCount);
            EntriesByKind[entry.Kind] = kindCount + 1;
            if (entry.SaveableUid > 0) EntriesWithUid++; else EntriesWithoutUid++;
            if (entry.SaveableUid > 0)
            {
                var key = Key(entry.Kind, entry.SaveableUid.ToString(), entry.ComponentType);
                DuplicateUidTypeGroups.TryGetValue(key, out var count);
                DuplicateUidTypeGroups[key] = count + 1;
            }
        }
        PruneSingleGroups(DuplicateUidTypeGroups);
    }

    public void ObserveCandidates(LocalEntityCandidate[] candidates)
    {
        Candidates = candidates.Length;
        foreach (var candidate in candidates)
        {
            var kind = kindOfCandidate(candidate);
            CandidatesByKind.TryGetValue(kind, out var kindCount);
            CandidatesByKind[kind] = kindCount + 1;
            if (candidate.SaveableUid > 0) CandidatesWithUid++; else CandidatesWithoutUid++;
            if (candidate.SaveableUid <= 0)
            {
                var key = Key(kind, candidate.ObjectName, candidate.ComponentType);
                DuplicateNameTypeGroups.TryGetValue(key, out var count);
                DuplicateNameTypeGroups[key] = count + 1;
            }
        }
        PruneSingleGroups(DuplicateNameTypeGroups);
    }

    public void OnBound(byte kind, int level)
    {
        if (level == 3) BoundA++;
        else if (level == 2) BoundB++;
        else BoundC++;
    }

    public void OnAmbiguous(byte kind)
    {
        AmbiguousByKind.TryGetValue(kind, out var count);
        AmbiguousByKind[kind] = count + 1;
    }

    public void OnUnbound(byte kind)
    {
        UnboundByKind.TryGetValue(kind, out var count);
        UnboundByKind[kind] = count + 1;
    }

    public string Summary()
    {
        var builder = new StringBuilder();
        builder.Append($"entries={Entries}(uid={EntriesWithUid},nouid={EntriesWithoutUid}) candidates={Candidates}(uid={CandidatesWithUid},nouid={CandidatesWithoutUid})");
        builder.Append($" boundA={BoundA} boundB={BoundB} boundC={BoundC}");
        builder.Append(" entriesByKind=").Append(Kinds(EntriesByKind));
        builder.Append(" candidatesByKind=").Append(Kinds(CandidatesByKind));
        builder.Append(" ambiguousByKind=").Append(Kinds(AmbiguousByKind));
        builder.Append(" unboundByKind=").Append(Kinds(UnboundByKind));
        builder.Append(" dupUidTypeGroups=").Append(DuplicateUidTypeGroups.Count).Append("(top:").Append(TopGroups(DuplicateUidTypeGroups, 5)).Append(')');
        builder.Append(" dupNameTypeGroups=").Append(DuplicateNameTypeGroups.Count).Append("(top:").Append(TopGroups(DuplicateNameTypeGroups, 5)).Append(')');
        return builder.ToString();
    }

    /// <summary>The scanner supplies candidate kinds for diagnostics.</summary>
    private static byte kindOfCandidate(LocalEntityCandidate candidate) => candidate.Kind;

    private static string Key(byte kind, string value, string type) => kind + "|" + value + "|" + type;

    private static void PruneSingleGroups(Dictionary<string, int> groups)
    {
        var remove = new List<string>();
        foreach (var pair in groups) if (pair.Value <= 1) remove.Add(pair.Key);
        foreach (var key in remove) groups.Remove(key);
    }

    private static string Kinds(Dictionary<byte, int> map)
    {
        if (map.Count == 0) return "{}";
        var builder = new StringBuilder("{");
        var first = true;
        foreach (var pair in map)
        {
            if (!first) builder.Append(',');
            first = false;
            builder.Append("kind").Append(pair.Key).Append(':').Append(pair.Value);
        }
        return builder.Append('}').ToString();
    }

    private static string TopGroups(Dictionary<string, int> groups, int top)
    {
        var list = new List<KeyValuePair<string, int>>(groups);
        list.Sort((a, b) => b.Value.CompareTo(a.Value));
        var builder = new StringBuilder();
        for (var i = 0; i < list.Count && i < top; i++)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(list[i].Key).Append('x').Append(list[i].Value);
        }
        return builder.ToString();
    }
}
