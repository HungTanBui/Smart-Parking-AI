using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Abstractions.Directions;

public enum TravelMode { Driving, TwoWheeler, Transit, Walking }

public sealed record RouteStep(string Instruction, string Distance, string Duration);

public sealed record RouteInfo(
    string Via,
    int DurationSeconds,
    int DistanceMeters,
    string? TypicalDurationRange,
    IReadOnlyList<string> Notes,
    IReadOnlyList<RouteStep> Steps);

public sealed record ModeDuration(string TravelMode, int DurationSeconds);

public sealed record DirectionsResult(IReadOnlyList<RouteInfo> Routes, IReadOnlyList<ModeDuration> OtherModes, bool FromCache);

public sealed class DirectionsUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface IDirectionsService
{
    bool IsConfigured { get; }
    Task<DirectionsResult> GetDirectionsAsync(GeoPoint origin, GeoPoint destination, TravelMode mode, CancellationToken ct);
}
