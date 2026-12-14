using System.Diagnostics.CodeAnalysis;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Canvases;

public static class CanvasKinds
{
    /// <summary>A page of a web app running on this machine, shown through Fleet's preview proxy. Only the agent sets the page.</summary>
    public const string Browser = "browser";

    /// <summary>
    /// An HTML page the agent wrote, which Fleet copied and serves itself (<c>fleet_page_show</c>). Only that tool
    /// sets the page, not the user.
    /// </summary>
    public const string Page = "page";

    /// <summary>A kind Fleet knows, or one of a mod that isn't loaded (turned off, removed): its canvases keep their state and show as "off".</summary>
    public static bool IsKnown(string kind) => CanvasKindRegistry.Default.IsKnown(kind) || ModCanvasOwner.ModOf(kind) is not null;
}

public static class CanvasLimits
{
    public const int MaxStateBytes = 256 * 1024;
    public const int MaxTitleLength = 120;
}

public enum CanvasActor
{
    Agent,
    User,
}

public static class CanvasActorExtensions
{
    /// <summary>The value stored in <see cref="CanvasRevision.Actor"/>.</summary>
    public static string ToRevisionActor(this CanvasActor actor)
        => actor == CanvasActor.Agent ? CanvasRevision.AgentActor : CanvasRevision.UserActor;
}

public enum CanvasErrorKind
{
    /// <summary>The session or canvas doesn't exist, or belongs to someone else.</summary>
    NotFound,

    /// <summary>The change is malformed or breaks a rule: an unknown op, an op the actor can't send, a bad value, a duplicate id.</summary>
    Invalid,

    /// <summary>An op names a box or edge that isn't on the canvas.</summary>
    UnknownId,

    /// <summary>An agent op touches something the user removed since the agent last read or wrote the canvas.</summary>
    Refused,

    /// <summary>The change would take the canvas over <see cref="CanvasLimits"/>.</summary>
    TooLarge,

    /// <summary>A write names a version the canvas has moved past. <see cref="CanvasError.Current"/> is the canvas as it is.</summary>
    Stale,
}

/// <summary>A rejected change. <see cref="Message"/> is short text written for the agent (or the user) to read.</summary>
public sealed record CanvasError(CanvasErrorKind Kind, string Message, Canvas? Current = null);

public sealed class CanvasResult<T>
    where T : class
{
    internal CanvasResult(T? value, CanvasError? error)
    {
        Value = value;
        Error = error;
    }

    public T? Value { get; }
    public CanvasError? Error { get; }

    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess => Error is null;
}

public static class CanvasResult
{
    public static CanvasResult<T> Ok<T>(T value)
        where T : class
        => new(value, null);

    public static CanvasResult<T> Fail<T>(CanvasError error)
        where T : class
        => new(null, error);

    public static CanvasResult<T> Fail<T>(CanvasErrorKind kind, string message)
        where T : class
        => new(null, new CanvasError(kind, message));
}
