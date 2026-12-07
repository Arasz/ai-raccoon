using System.ComponentModel;

namespace AiRaccoon.Core.Memory;

/// <summary>
///     A write outcome. <see cref="Stored" /> defaults true for every existing positional caller;
///     a rejected write sets it false and carries <see cref="Reason" /> instead of a real hash (see ADR-0032).
/// </summary>
public sealed record MemoryEntry(
    [property: Description("Content hash of the entry.")]
    string Hash,
    [property: Description("Path of the entry.")]
    string Path,
    [property: Description("Context that contains the entry.")]
    string Context,
    [property: Description("Stored entry content.")]
    string Value,
    [property: Description("Unix timestamp when the entry was created.")]
    long CreatedAt,
    [property: Description("True when the entry was stored; false when the write was refused.")]
    bool Stored = true,
    [property: Description("Reason the write was refused, when Stored is false.")]
    string? Reason = null,
    [property: Description("Stored entry type, when classified.")]
    string? EntryKind = null);
