using System.Diagnostics;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Diagnostics;

internal static class DebugTrace
{
    [ThreadStatic]
    private static Operation _current;

    private static DebugCaptureSession? Active => WarcraftPlugin.Instance?.DebugCapture?.Active;
    internal static bool Enabled => Active != null;
    internal static Operation Current => _current;

    internal static DebugActor? Actor(CCSPlayerController? player, WarcraftClass? hero = null)
    {
        if (player?.IsValid != true)
            return null;
        try
        {
            return new(player.Slot, player.EntityHandle.Raw,
                hero?.InternalName ?? player.GetWarcraftPlayer()?.GetClass()?.InternalName);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static Scope Begin(CCSPlayerController? player = null, WarcraftClass? hero = null)
    {
        var active = Active;
        if (active == null)
            return default;
        var actor = player == null ? null : Actor(player, hero);
        var operation = _current.SessionToken == active.Token
            ? _current with { Actor = actor ?? _current.Actor }
            : new Operation(active.Token, active.NextId(), actor);
        return Push(active, operation);
    }

    internal static Scope BeginPawn(CCSPlayerPawn? pawn)
    {
        if (!Enabled)
            return default;
        return _current.Actor != null || pawn?.IsValid != true
            ? Begin()
            : Begin(pawn.Controller?.Value?.As<CCSPlayerController>());
    }

    internal static Scope Resume(Operation operation) =>
        operation.SessionToken != 0 && Active is { } session && operation.SessionToken == session.Token
            ? Push(session, operation) : default;

    private static Scope Push(DebugCaptureSession session, Operation operation)
    {
        if (!session.Accepts(operation.Actor))
            return default;
        var prior = _current;
        _current = operation;
        return new Scope(session, prior, operation);
    }

    internal readonly record struct Operation(long SessionToken, long Id, DebugActor? Actor);

    internal readonly struct Scope(DebugCaptureSession session, Operation prior, Operation operation) : IDisposable
    {
        internal Operation Operation => operation;
        internal bool Includes(DebugCategory category) =>
            session != null && (session.Options.Categories & category) != 0;

        internal void Log(DebugCategory category, string operationName, string outcome, string reason,
            DebugDetails details = default, long started = 0)
        {
            if (!Includes(category) || session != Active)
                return;
            session.Record(new DebugRecord(DateTimeOffset.UtcNow, Server.MapName, Server.TickCount,
                category, operation.Id, operationName, outcome, reason, operation.Actor?.Slot, operation.Actor?.Hero,
                started == 0 ? null : Stopwatch.GetElapsedTime(started).TotalMilliseconds, details));
        }

        public void Dispose()
        {
            if (session != null)
                _current = prior;
        }
    }
}
