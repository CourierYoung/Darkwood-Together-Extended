using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DarkwoodMultiplayerFramework.Protocol;

/// <summary>
/// Only the host allocates entity IDs. Clients match local components to its descriptors.
/// </summary>
public static class EntityKindWire
{
    // Keep kind values aligned with the game adapter.
    public const byte Character = 1;
    public const byte Door = 2;
    public const byte Window = 3;
    public const byte Item = 4;
    public const byte Inventory = 5;
}

/// <summary>Host descriptor used to bind a client component.</summary>
public readonly struct EntityBindingEntryWire
{
    public EntityBindingEntryWire(ulong entityValue, byte kind, string componentType, long saveableUid, string relativePath, string objectName, float x, float y, float z)
    { EntityValue = entityValue; Kind = kind; ComponentType = componentType ?? string.Empty; SaveableUid = saveableUid; RelativePath = relativePath ?? string.Empty; ObjectName = objectName ?? string.Empty; X = x; Y = y; Z = z; }

    public ulong EntityValue { get; }
    public byte Kind { get; }
    public string ComponentType { get; }
    /// <summary>SaveableObject ID, or zero when unavailable.</summary>
    public long SaveableUid { get; }
    /// <summary>Path from the saveable root with a component ordinal.</summary>
    public string RelativePath { get; }
    public string ObjectName { get; }
    public float X { get; } public float Y { get; } public float Z { get; }

    public string Describe() => $"{ComponentType} uid={SaveableUid} name={ObjectName} path={RelativePath} at ({X:F1},{Y:F1},{Z:F1})";
}

/// <summary>Chunk assembly parameters for the binding manifest.</summary>
public readonly struct EntityBindingManifest
{
    public EntityBindingManifest(Guid transferId, long totalBytes, int chunkCount, byte[] sha256, string scene, int generation, int entityCount)
    { TransferId = transferId; TotalBytes = totalBytes; ChunkCount = chunkCount; Sha256 = sha256 ?? Array.Empty<byte>(); Scene = scene ?? string.Empty; Generation = generation; EntityCount = entityCount; }
    public Guid TransferId { get; }
    public long TotalBytes { get; }
    public int ChunkCount { get; }
    public byte[] Sha256 { get; }
    public string Scene { get; }
    /// <summary>Reset client mappings when the host rebuilds the registry and advances its generation.</summary>
    public int Generation { get; }
    public int EntityCount { get; }
}

public readonly struct EntityBindingChunk
{
    public EntityBindingChunk(Guid transferId, int index, int total, byte[] data, byte[] hash)
    { TransferId = transferId; Index = index; Total = total; Data = data ?? Array.Empty<byte>(); Hash = hash ?? Array.Empty<byte>(); }
    public Guid TransferId { get; }
    public int Index { get; }
    public int Total { get; }
    public byte[] Data { get; }
    public byte[] Hash { get; }
}

/// <summary>Local binding candidate with no assigned network ID.</summary>
public readonly struct LocalEntityCandidate
{
    public LocalEntityCandidate(string componentType, long saveableUid, string relativePath, string objectName, float x, float y, float z)
        : this(0, componentType, saveableUid, relativePath, objectName, x, y, z) { }

    /// <summary>Local diagnostic category. Never serialized.</summary>
    public LocalEntityCandidate(byte kind, string componentType, long saveableUid, string relativePath, string objectName, float x, float y, float z)
    { Kind = kind; ComponentType = componentType ?? string.Empty; SaveableUid = saveableUid; RelativePath = relativePath ?? string.Empty; ObjectName = objectName ?? string.Empty; X = x; Y = y; Z = z; }
    public byte Kind { get; }
    public string ComponentType { get; }
    public long SaveableUid { get; }
    public string RelativePath { get; }
    public string ObjectName { get; }
    public float X { get; } public float Y { get; } public float Z { get; }
}

/// <summary>Count successful and skipped replication updates.</summary>
public sealed class ApplyStats
{
    public int Received;
    public int Applied;
    public int Missing;
    public int Stale;
    public int Ambiguous;
    public readonly List<string> MissingDetails = new List<string>();
    public readonly List<string> AmbiguousDetails = new List<string>();
    public readonly Dictionary<byte,int> MissingByKind = new Dictionary<byte,int>();

    public const int MaxRecorded = 20;
    public void RecordMissing(string detail, byte kind) { Missing++; MissingByKind.TryGetValue(kind, out var n); MissingByKind[kind] = n + 1; if (MissingDetails.Count < MaxRecorded) MissingDetails.Add(detail); }
    public void RecordAmbiguous(string detail) { Ambiguous++; if (AmbiguousDetails.Count < MaxRecorded) AmbiguousDetails.Add(detail); }
    public string Summary() => $"received={Received} applied={Applied} missing={Missing} stale={Stale} ambiguous={Ambiguous}";
}

/// <summary>Binding results.</summary>
public sealed class EntityBindingOutcome
{
    public int Total;
    public int Bound;
    public readonly List<EntityBindingPair> Pairs = new List<EntityBindingPair>();
    public readonly List<int> Missing = new List<int>();
    public readonly List<int> Ambiguous = new List<int>();
    public readonly List<string> MissingDetails = new List<string>();
    public readonly List<string> AmbiguousDetails = new List<string>();

    /// <summary>Binding diagnostics grouped by kind, ID and duplicates.</summary>
    public readonly EntityBindingDiagnostics Diagnostics = new EntityBindingDiagnostics();

    public const int MaxRecorded = 20;
    public void RecordMissing(int entryIndex, string detail) { Missing.Add(entryIndex); if (MissingDetails.Count < MaxRecorded) MissingDetails.Add(detail); }
    public void RecordAmbiguous(int entryIndex, string detail) { Ambiguous.Add(entryIndex); if (AmbiguousDetails.Count < MaxRecorded) AmbiguousDetails.Add(detail); }
}

public readonly struct EntityBindingPair
{
    public EntityBindingPair(int entryIndex, int localIndex) { EntryIndex = entryIndex; LocalIndex = localIndex; }
    public int EntryIndex { get; }
    public int LocalIndex { get; }
}

/// <summary>Block readiness when critical entities are missing or ambiguous.</summary>
public static class EntityBindingGate
{
    /// <summary>Return null to proceed, otherwise explain which bindings failed.</summary>
    public static string? Evaluate(ApplyStats stats, params byte[] criticalKinds)
    {
        foreach (var kind in criticalKinds)
            if (stats.MissingByKind.TryGetValue(kind, out var n) && n > 0)
                return $"Cannot enter the game. Object type {kind} has {n} missing bindings.";
        return null;
    }

    /// <summary>Count missing bindings of a given kind for tolerance checks.</summary>
    public static int CountMissing(ApplyStats stats, params byte[] kinds)
    {
        var total = 0;
        foreach (var kind in kinds)
            if (stats.MissingByKind.TryGetValue(kind, out var n))
                total += n;
        return total;
    }

    /// <summary>Defer sending the binding manifest until the registry stabilizes.
    /// Return null when ready, otherwise explain the delay.</summary>
    public static string? SnapshotReady(bool hostRegistryStable)
    {
        return hostRegistryStable ? null : "Waiting for the host registry to stabilize before sending the snapshot.";
    }
}

/// <summary>
/// Match host descriptors to local candidates in descending order of confidence.
/// </summary>
public sealed class EntityBindingMatcher
{
    public const float PositionTolerance = 2f; // Metres.

    public EntityBindingOutcome Match(EntityBindingEntryWire[] authoritative, LocalEntityCandidate[] local)
    {
        var outcome = new EntityBindingOutcome { Total = authoritative.Length };
        outcome.Diagnostics.ObserveEntries(authoritative);
        outcome.Diagnostics.ObserveCandidates(local);
        var usedLocal = new bool[local.Length];
        var entryUsed = new bool[authoritative.Length];
        MatchPhase(authoritative, local, usedLocal, entryUsed, outcome, MatchLevel.A);
        MatchPhase(authoritative, local, usedLocal, entryUsed, outcome, MatchLevel.B);
        MatchPhase(authoritative, local, usedLocal, entryUsed, outcome, MatchLevel.C);
        for (var i = 0; i < authoritative.Length; i++)
            if (!entryUsed[i])
            {
                outcome.RecordMissing(i, authoritative[i].Describe());
                outcome.Diagnostics.OnUnbound(authoritative[i].Kind);
            }
        return outcome;
    }

    private static void MatchPhase(EntityBindingEntryWire[] entries, LocalEntityCandidate[] local, bool[] usedLocal, bool[] entryUsed, EntityBindingOutcome outcome, MatchLevel level)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            if (entryUsed[i]) continue;
            var entry = entries[i];
            var matched = -1;
            var count = 0;
            for (var j = 0; j < local.Length; j++)
            {
                if (usedLocal[j]) continue;
                if (ScoreMatch(entry, local[j]) != level) continue;
                matched = j;
                count++;
            }
            if (count == 1) { entryUsed[i] = true; usedLocal[matched] = true; outcome.Pairs.Add(new EntityBindingPair(i, matched)); outcome.Bound++; outcome.Diagnostics.OnBound(entry.Kind, (int)level); }
            else if (count > 1) { entryUsed[i] = true; outcome.RecordAmbiguous(i, entry.Describe()); outcome.Diagnostics.OnAmbiguous(entry.Kind); }
        }
    }

    private enum MatchLevel { None, C, B, A }

    private static MatchLevel ScoreMatch(EntityBindingEntryWire entry, LocalEntityCandidate candidate)
    {
        // Several components can share a SaveableObject. Match the component before accepting its owner.
        var typeMatch = string.Equals(entry.ComponentType, candidate.ComponentType, StringComparison.Ordinal);
        var uidMatch = entry.SaveableUid > 0 && entry.SaveableUid == candidate.SaveableUid && typeMatch;
        var pathMatch = entry.RelativePath.Length > 0 && string.Equals(entry.RelativePath, candidate.RelativePath, StringComparison.Ordinal);
        var nameMatch = entry.ObjectName.Length > 0 && string.Equals(entry.ObjectName, candidate.ObjectName, StringComparison.Ordinal);
        var inRange = Distance(entry, candidate) <= PositionTolerance * PositionTolerance;
        if (uidMatch && pathMatch) return MatchLevel.A;
        if (uidMatch && inRange) return MatchLevel.B;
        if (entry.SaveableUid <= 0 && typeMatch && nameMatch && inRange) return MatchLevel.C;
        return MatchLevel.None;
    }

    private static float Distance(EntityBindingEntryWire entry, LocalEntityCandidate candidate)
    {
        var dx = entry.X - candidate.X; var dy = entry.Y - candidate.Y; var dz = entry.Z - candidate.Z;
        return dx * dx + dy * dy + dz * dz;
    }
}

/// <summary>Fingerprint the set of objects in a stability scan.
/// Sort by component type and instance ID so equal counts cannot hide replacements.</summary>
public static class EntityScanFingerprint
{
    public readonly struct ScanIdentity
    {
        public ScanIdentity(string type, int instanceId) { Type = type ?? string.Empty; InstanceId = instanceId; }
        public string Type { get; }
        public int InstanceId { get; }
    }

    public static string Compute(IEnumerable<ScanIdentity> identities)
    {
        var items = new List<string>();
        foreach (var id in identities) items.Add(id.Type + ":" + id.InstanceId);
        items.Sort(StringComparer.Ordinal);
        ulong hash = 14695981039346656037UL;
        foreach (var s in items) foreach (var b in System.Text.Encoding.UTF8.GetBytes(s)) { hash ^= b; hash *= 1099511628211UL; }
        return hash.ToString("X16");
    }
}
