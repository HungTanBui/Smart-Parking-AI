using System.Text.Json.Nodes;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// The user asks "how far / how long" and the model answers without calling get_directions → the travel time is made up
/// (eval 11/10/2026, r098: "about 6 minutes, 0.6 km" from get_parking_lots results alone). The server calls get_directions
/// for the lot in question instead of the model, then lets the model answer again with real figures.
/// </summary>
internal static class DirectionsGuard
{
    private static readonly string[] AsksTravel =
        ["bao xa", "bao lau", "mat bao", "bao nhieu km", "may km", "bao nhieu phut", "may phut", "duong di", "di duong nao", "xa khong"];

    private static readonly string[] AsksNavigation = ["dan duong", "chi duong", "mo ban do", "mo google map", "dan toi", "dan den"];

    private static readonly HashSet<string> RouteTools = ["get_directions", "start_navigation"];

    /// <summary>Asks "how far / how long" WITHOUT asking to navigate – start_navigation (opens the map) doesn't answer that.</summary>
    public static bool AsksTravelOnly(string? message) =>
        message is not null && TextSearch.Fold(message) is var folded
        && AsksTravel.Any(folded.Contains) && !AsksNavigation.Any(folded.Contains);

    /// <summary>Checks whether a travel question still needs route data without looking up any lots.</summary>
    /// <param name="context">The current message and user location.</param>
    /// <param name="turn">Messages of the current turn, including any route tool calls.</param>
    /// <returns>True when the user has a location, asks about travel, and no route tool has run.</returns>
    internal static bool NeedsDirections(ToolContext context, IReadOnlyList<LlmMessage> turn) =>
        context.Location is not null && context.UserMessage is { } message
        && TextSearch.Fold(message) is var folded && AsksTravel.Any(folded.Contains)
        && !turn.Any(m => m.ToolCalls.Any(c => RouteTools.Contains(c.Name)));

    /// <summary>Finds the lot needing directions when a travel question has no route data.</summary>
    /// <param name="context">The current message and user location.</param>
    /// <param name="turn">Messages of the current turn (from the user message on).</param>
    /// <param name="lots">The lots available to resolve the user's mention.</param>
    /// <returns>The get_directions call the server should run; null if not needed or the lot is unclear.</returns>
    public static LlmToolCall? MissingDirections(ToolContext context, IReadOnlyList<LlmMessage> turn, IReadOnlyList<ParkingLotInfo> lots)
    {
        if (!NeedsDirections(context, turn)) return null;

        // Lot: the user named exactly one lot; otherwise the only lot looked up in this turn.
        var named = LotNameMatcher.FindMentioned(context.UserMessage, lots);
        var seen = ToolGrounding.SeenLotIds(turn);
        int? lotId = named.Count == 1 ? named[0].Id : seen.Count == 1 ? seen.First() : null;
        return lotId is { } id
            ? new LlmToolCall($"server-directions-{id}", "get_directions", new JsonObject { ["lot_id"] = id })
            : null;
    }
}
