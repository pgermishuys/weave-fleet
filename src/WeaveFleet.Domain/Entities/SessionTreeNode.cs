namespace WeaveFleet.Domain.Entities;

/// <summary>
/// A listed session as the session tree needs it: just enough to place it under the session it came from, roll its
/// counts up, and order it. A light read of <c>sessions</c>; the rows a page shows are read in full afterwards.
/// </summary>
/// <param name="LastActivityAt">When it was created or last started a turn (ISO 8601), or null before migration 079 caught it.</param>
public sealed record SessionTreeNode(
    string Id,
    string? ProjectId,
    string Title,
    string? ForkedFromSessionId,
    string? SpawnedBySessionId,
    string? SpawnKind,
    string? LineageDetachedAt,
    double? PinOrder,
    string CreatedAt,
    string? LastActivityAt,
    string Status);
