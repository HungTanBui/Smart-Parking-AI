using SmartParking.Assistant.Application.Abstractions.Backend;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>What the building around a lot is for; it decides which free slot Navi suggests first.</summary>
public enum LotCategory
{
    /// <summary>Plain car park: the slot drivers reach first from the gate.</summary>
    Parking,
    Office,
    Mall,
    Hotel,
    /// <summary>Airport, bus or train station.</summary>
    Transit,
    Hospital,
    /// <summary>Apartment building: visitors park near the gate, residents hold monthly-pass slots.</summary>
    Residential,
}

/// <summary>
/// A lot's map facts Navi needs to rank slots: gate per floor (index = floor number, last entry for higher floors),
/// one-way driving lanes in the direction of traffic, and the elevator to the building. Coordinates are the slots' map units.
/// </summary>
public sealed record LotProfile(LotCategory Category, (float X, float Z)[] Gates, ((float X, float Z) From, (float X, float Z) To)[] OneWayLanes,
    (float X, float Z)? Elevator)
{
    /// <summary>The building-first categories rank the elevator above the gate.</summary>
    public bool PrefersElevator => Category is not (LotCategory.Parking or LotCategory.Residential);

    /// <summary>
    /// Driving distance from the floor's gate to the slot, keeping to the one-way lanes (Khôi 16/11: never against traffic);
    /// right-angled distance when the lot has no one-way lanes. Null for a slot without a position or that no lane reaches.
    /// </summary>
    public float? DriveDistance(LotSlot slot)
    {
        if (Gates.Length == 0 || (slot.X == 0 && slot.Z == 0)) return null;
        var gate = Gates[Math.Clamp(slot.FloorNumber, 0, Gates.Length - 1)];
        if (OneWayLanes.Length == 0) return Math.Abs(slot.X - gate.X) + Math.Abs(slot.Z - gate.Z);
        var access = Project((slot.X, slot.Z), slot.RotationY, out var accessLane);
        Project(gate, null, out var gateLane);
        var drive = LaneDistance(gate, gateLane, access, accessLane);
        return drive == float.MaxValue ? null : drive + Dist(access, (slot.X, slot.Z));
    }

    /// <summary>Straight-line walk from the slot to the elevator; null when the map has no elevator or the slot no position.</summary>
    public float? WalkToElevator(LotSlot slot) =>
        Elevator is { } e && !(slot.X == 0 && slot.Z == 0) ? Dist(e, (slot.X, slot.Z)) : null;

    // The slot's access point: the closest point on the closest lane the slot box opens onto. A box turned along x (|cos| > 0.5)
    // opens onto a lane running along x, as Navi's FE route picks it; without a turn any lane counts.
    private (float X, float Z) Project((float X, float Z) p, float? rotationY, out int lane)
    {
        bool? alongX = rotationY is { } r ? MathF.Abs(MathF.Cos(r)) > 0.5f : null;
        lane = 0;
        var best = (X: 0f, Z: 0f);
        var bestD = float.MaxValue;
        for (var i = 0; i < OneWayLanes.Length; i++)
        {
            var (a, b) = OneWayLanes[i];
            if (alongX is { } x && x != (MathF.Abs(b.X - a.X) > MathF.Abs(b.Z - a.Z))) continue;
            var len2 = (b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z);
            var t = len2 == 0 ? 0 : Math.Clamp(((p.X - a.X) * (b.X - a.X) + (p.Z - a.Z) * (b.Z - a.Z)) / len2, 0, 1);
            var q = (X: a.X + t * (b.X - a.X), Z: a.Z + t * (b.Z - a.Z));
            var d = Dist(p, q);
            if (d < bestD) (bestD, best, lane) = (d, q, i);
        }
        // No lane runs the slot's way (a lot drawn with lanes one way only): any lane is better than the map origin
        return bestD == float.MaxValue && alongX is not null ? Project(p, null, out lane) : best;
    }

    // Dijkstra over lane ends, only in the direction of traffic; float.MaxValue when unreachable.
    private float LaneDistance((float X, float Z) start, int startLane, (float X, float Z) target, int targetLane)
    {
        var (s0, s1) = OneWayLanes[startLane];
        if (startLane == targetLane && Dist(s0, target) >= Dist(s0, start) - 1e-3f) return Dist(start, target);

        var nodes = OneWayLanes.SelectMany(l => new[] { l.From, l.To }).Distinct().ToList();
        var dist = nodes.ToDictionary(n => n, _ => float.MaxValue);
        dist[s1] = Dist(start, s1);
        var open = new HashSet<(float X, float Z)>(nodes);
        while (open.Count > 0)
        {
            var current = open.MinBy(n => dist[n]);
            if (dist[current] == float.MaxValue) break;
            open.Remove(current);
            foreach (var (from, to) in OneWayLanes.Where(l => Near(l.From, current)))
                dist[to] = Math.Min(dist[to], dist[current] + Dist(from, to));
        }
        var lane = OneWayLanes[targetLane].From;
        return dist.Where(kv => Near(kv.Key, lane)).Select(kv => kv.Value).DefaultIfEmpty(float.MaxValue).Min() is var d && d < float.MaxValue
            ? d + Dist(lane, target)
            : float.MaxValue;
    }

    private static bool Near((float X, float Z) a, (float X, float Z) b) => Dist(a, b) < 1e-3f;
    private static float Dist((float X, float Z) a, (float X, float Z) b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
}

public static class LotProfiles
{
    // shortcut: categories (Khôi 16/11), gates, lanes and elevators are copied from Navi's FE maps (naviRoute.ts, *ParkingSVGMap.tsx)
    // for the demo lots; move to the Parking service (a LotCategory field plus map points) when lot managers need to edit them.
    // Lot B is left out: its FE map shifts the slots, so its gate is not in the Backend's units.
    private static readonly Dictionary<string, LotProfile> Known = new(StringComparer.Ordinal)
    {
        // Rectangle loop S -> E -> N -> W (naviRoute.ts LANE_LOOP)
        ["bai-xe-nguyen-hue"] = new(LotCategory.Parking, [(-32.5f, 9.4f), (28f, 9.4f)],
            [((-32.5f, 9.4f), (32.5f, 9.4f)), ((32.5f, 9.4f), (32.5f, -10.3f)), ((32.5f, -10.3f), (-32.5f, -10.3f)), ((-32.5f, -10.3f), (-32.5f, 9.4f))],
            (-15f, -22.5f)),
        // Clockwise loop, middle aisle westward, cross aisle northward (naviRoute.ts UG_EDGES); SPACEIN Tower offices above
        ["lot-underground"] = new(LotCategory.Office, [(-24f, 11f), (5.8f, 2.8f)],
        [
            ((-35.8f, -21.8f), (35.8f, -21.8f)),
            ((35.8f, -5.4f), (5.8f, -5.4f)), ((5.8f, -5.4f), (-35.8f, -5.4f)),
            ((35.8f, 11f), (5.8f, 11f)), ((5.8f, 11f), (-35.8f, 11f)),
            ((-35.8f, 11f), (-35.8f, -5.4f)), ((-35.8f, -5.4f), (-35.8f, -21.8f)),
            ((35.8f, -21.8f), (35.8f, -5.4f)), ((35.8f, -5.4f), (35.8f, 11f)),
            ((5.8f, 11f), (5.8f, -5.4f)),
        ], (0f, -27.4f)),
        ["lot-diagonal"] = new(LotCategory.Parking, [(-48.4f, 34.5f)], [], null),
    };

    /// <summary>The lot's profile; an unknown lot ranks like an office when it has an elevator, else like a plain car park.</summary>
    public static LotProfile For(ParkingLotInfo lot) =>
        Known.TryGetValue(lot.Code, out var profile)
            ? profile
            : new LotProfile(lot.HasElevator ? LotCategory.Office : LotCategory.Parking, [], [], null);
}
