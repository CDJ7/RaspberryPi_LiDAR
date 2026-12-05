using System.Diagnostics;
using LidarPi.Config;
using Microsoft.Extensions.Options;

namespace LidarPi.Lidar;

/// <summary>Approximate room rectangle (the smallest rotated rectangle around the learned walls).</summary>
/// <param name="LengthM">Longer side in metres.</param>
/// <param name="WidthM">Shorter side in metres.</param>
/// <param name="AngleDeg">Rotation of the rectangle relative to the robot's forward axis (0-90).</param>
/// <param name="Corners">The four corners as [x, y] in metres (robot frame), in drawing order.</param>
public sealed record RoomBox(float LengthM, float WidthM, float AngleDeg, IReadOnlyList<float[]> Corners);

/// <summary>The closest thing in the room that is NOT part of the learned walls.</summary>
/// <param name="Id">ID of the matching object in the same revolution's object list (GET /api/scan).</param>
/// <param name="DistanceM">Distance from the LiDAR to the object's closest point.</param>
/// <param name="BearingDeg">Bearing of that point, 0-360 counter-clockwise from forward.</param>
/// <param name="X">Closest point, metres forward.</param>
/// <param name="Y">Closest point, metres left.</param>
/// <param name="WidthM">Approximate object width.</param>
/// <param name="WallBehindM">Gap between the object and the wall behind it, or null where no wall is learned.</param>
/// <param name="Outline">Object points as [x, y] so the GUI can highlight it.</param>
public sealed record RoomObject(int Id, float DistanceM, float BearingDeg, float X, float Y, float WidthM,
    float? WallBehindM, IReadOnlyList<float[]> Outline);

/// <summary>Response of GET /api/room: the learned room outline plus what is in it right now.</summary>
/// <param name="ScanTimestampUtc">Revolution the objects were taken from (null before the first scan).</param>
/// <param name="Learning">True during the first seconds after start or reset, before anything can count as "still".</param>
/// <param name="MappedPercent">Share of the 360 one-degree directions that have a learned wall.</param>
/// <param name="StableSeconds">How long a return must stay still before it counts as wall (for the GUI caption).</param>
/// <param name="WallSegments">Learned walls as polylines of [x, y] points in angle order; a gap starts a new polyline.</param>
/// <param name="ObjectPoints">Current points in front of the walls (things that moved in or are moving), [x, y].</param>
/// <param name="UnknownPoints">Current points in directions with no learned wall yet (only while learning), [x, y].</param>
/// <param name="Box">Approximate room rectangle, or null until enough of the room is mapped.</param>
/// <param name="Closest">Closest object in front of the walls, or null if there is none.</param>
/// <param name="ObjectCount">Number of objects in front of the walls.</param>
public sealed record RoomMap(DateTime? ScanTimestampUtc, bool Learning, double MappedPercent, double StableSeconds,
    IReadOnlyList<IReadOnlyList<float[]>> WallSegments, IReadOnlyList<float[]> ObjectPoints, IReadOnlyList<float[]> UnknownPoints,
    RoomBox? Box, RoomObject? Closest, int ObjectCount);

/// <summary>
/// Learns a 2-D map of the room around a stationary LiDAR by separating what stays still
/// (walls, furniture) from what moves (people, the object we care about), for the "room map"
/// view in the GUIs.
/// </summary>
/// <remarks>
/// <para><b>How it works:</b> the 360 degrees are split into 1-degree directions. Each
/// direction keeps a <i>candidate</i> range. A new reading close to the candidate (within
/// a few centimetres) strengthens it; a different reading replaces it and restarts its
/// clock. Once the same range has been seen for <see cref="RoomMapOptions.StableSeconds"/>
/// it becomes the learned wall for that direction. Something that walks through a direction
/// never stays long enough, so it never becomes wall; a box that is put down and left alone
/// joins the room after the same time, which is the "nothing changes for a while" rule.</para>
/// <para><b>Why polar instead of an x/y grid:</b> the sensor does not move, so every
/// direction always sees the same wall. One number per degree is exact for that case, needs
/// no tuning of a cell size, and makes "is this point in front of the wall?" a single
/// comparison. (A moving AGV would need a real SLAM algorithm; the map is reset with
/// POST /api/room/reset or automatically when the angle offset changes.)</para>
/// <para><b>Display only, never safety:</b> this runs as its own background service and only
/// <i>reads</i> the published scans. The safety loop never looks at the map, so a learned
/// wall can never hide an obstacle from the STOP logic, and a bug here can only affect the
/// picture. Exceptions are caught and logged; the next revolution simply tries again.</para>
/// </remarks>
public sealed class RoomMapper : BackgroundService
{
    private const int Bins = 360;

    private readonly LidarService _lidar;
    private readonly ConfigStore _config;
    private readonly RoomMapOptions _options;
    private readonly ILogger<RoomMapper> _logger;

    // All per-direction state below is guarded by _lock: the background loop writes it,
    // GET /api/room reads it. Plain arrays, one entry per degree (index = bearing 0-359 CCW).
    private readonly object _lock = new();
    private readonly float[] _wall = new float[Bins];        // learned wall range, NaN = unknown
    private readonly float[] _candidate = new float[Bins];   // range currently being "watched"
    private readonly long[] _candidateSince = new long[Bins];  // Stopwatch timestamp when the candidate appeared
    private readonly int[] _candidateHits = new int[Bins];   // readings that agreed with the candidate
    private readonly float[] _front = new float[Bins];       // something CLOSER than the candidate, NaN = none
    private readonly long[] _frontSince = new long[Bins];    // when that closer thing appeared
    private readonly int[] _frontHits = new int[Bins];       // readings that agreed with it
    private readonly long[] _lastSeen = new long[Bins];      // last revolution with any return in this direction
    private long _startedAt;                                 // Stopwatch timestamp of the start / last reset
    private double _angleOffsetDeg = double.NaN;             // offset the map was learned with

    /// <summary>Creates the mapper; it starts learning as soon as the host starts it.</summary>
    public RoomMapper(LidarService lidar, ConfigStore config, IOptions<AppOptions> options, ILogger<RoomMapper> logger)
    {
        _lidar = lidar;
        _config = config;
        _options = options.Value.RoomMap;
        _logger = logger;
        ResetState();
    }

    /// <summary>Forgets the learned room and starts learning again (POST /api/room/reset, or after moving the robot).</summary>
    public void Reset()
    {
        lock (_lock) ResetState();
        _logger.LogInformation("Room map reset: learning the room again");
    }

    /// <summary>
    /// Background loop: picks up each new revolution (checked every 50 ms, faster than the
    /// LiDAR's 5.5-10 Hz) and feeds it to the map.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long lastSequence = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var (scan, _, sequence) = _lidar.Scans.GetWithAge();
            if (scan is null || sequence == lastSequence) continue;
            lastSequence = sequence;
            try
            {
                Update(scan, _config.Current.AngleOffsetDeg);
            }
            catch (Exception ex)   // display-only feature: log and keep going, never take the service down
            {
                _logger.LogError(ex, "Room map update failed");
            }
        }
    }

    /// <summary>Adds one revolution to the map (see class remarks for the learning rule).</summary>
    /// <param name="scan">The newest processed revolution.</param>
    /// <param name="angleOffsetDeg">Current mounting offset; a change rotates every point, so the old map is dropped.</param>
    internal void Update(ProcessedScan scan, double angleOffsetDeg)
    {
        float[] nearest = NearestPerBin(scan.Points);
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (!double.IsNaN(_angleOffsetDeg) && Math.Abs(_angleOffsetDeg - angleOffsetDeg) > 1e-6)
            {
                ResetState();
                _logger.LogInformation("Angle offset changed: room map reset");
            }
            _angleOffsetDeg = angleOffsetDeg;

            for (int bin = 0; bin < Bins; bin++)
            {
                float r = nearest[bin];
                if (float.IsNaN(r))
                {
                    // No return here for a long time (e.g. a door was opened onto empty space
                    // beyond the range): the old wall is no longer there.
                    if (!float.IsNaN(_wall[bin]) && Stopwatch.GetElapsedTime(_lastSeen[bin], now).TotalSeconds > _options.ForgetSeconds)
                        _wall[bin] = float.NaN;
                    continue;
                }
                _lastSeen[bin] = now;

                float candidate = _candidate[bin];
                if (float.IsNaN(candidate) || r > candidate + Tolerance(candidate))
                {
                    // First reading, or the candidate was something that has now gone (we see
                    // further than before): start watching the new range.
                    StartCandidate(bin, r, now);
                }
                else if (r < candidate - Tolerance(candidate))
                {
                    // Something in FRONT of the candidate: usually a person walking past. It must
                    // not restart the wall's clock, or a busy direction would never be learned.
                    // It replaces the candidate only if it stays put for the whole StableSeconds
                    // (e.g. a box that was put down there).
                    float front = _front[bin];
                    if (float.IsNaN(front) || Math.Abs(r - front) > Tolerance(front))
                    {
                        _front[bin] = r;
                        _frontSince[bin] = now;
                        _frontHits[bin] = 1;
                    }
                    else
                    {
                        _front[bin] = front + 0.2f * (r - front);
                        if (++_frontHits[bin] >= _options.MinHits && IsStable(_frontSince[bin], now))
                        {
                            float settled = _front[bin];
                            StartCandidate(bin, settled, _frontSince[bin]);
                            _candidateHits[bin] = _frontHits[bin];
                            _wall[bin] = settled;
                        }
                    }
                }
                else
                {
                    // Same range again: smooth it (averages out the ~1 cm sensor noise) and count it.
                    // Whatever was in front has left.
                    _candidate[bin] = candidate + 0.2f * (r - candidate);
                    _front[bin] = float.NaN;
                    if (++_candidateHits[bin] >= _options.MinHits && IsStable(_candidateSince[bin], now))
                        _wall[bin] = _candidate[bin];
                }
            }
        }
    }

    /// <summary>Starts watching a new range in one direction (forgets anything in front of the old one). Caller holds the lock.</summary>
    private void StartCandidate(int bin, float range, long since)
    {
        _candidate[bin] = range;
        _candidateSince[bin] = since;
        _candidateHits[bin] = 1;
        _front[bin] = float.NaN;
    }

    /// <summary>True once something first seen at <paramref name="since"/> has been there for <see cref="RoomMapOptions.StableSeconds"/>.</summary>
    private bool IsStable(long since, long now) =>
        Stopwatch.GetElapsedTime(since, now).TotalSeconds >= _options.StableSeconds;

    /// <summary>
    /// Builds the response for GET /api/room: the learned walls plus the newest revolution
    /// split into "wall" and "object" points, the room rectangle and the closest object.
    /// </summary>
    public RoomMap Build()
    {
        ProcessedScan? scan = _lidar.Scans.Get();
        float[] walls;
        bool learning;
        lock (_lock)
        {
            walls = (float[])_wall.Clone();
            learning = Stopwatch.GetElapsedTime(_startedAt).TotalSeconds < _options.StableSeconds + 2;
        }

        int known = walls.Count(w => !float.IsNaN(w));
        List<IReadOnlyList<float[]>> segments = WallSegments(walls);
        RoomBox? box = known >= Bins * _options.MinMappedPercentForBox / 100 ? FitBox(walls) : null;

        var objectPoints = new List<float[]>();
        var unknownPoints = new List<float[]>();
        RoomObject? closest = null;
        int objectCount = 0;
        if (scan is not null)
        {
            float[] nearest = NearestPerBin(scan.Points);
            for (int bin = 0; bin < Bins; bin++)
            {
                float r = nearest[bin];
                if (float.IsNaN(r)) continue;
                switch (Classify(r, walls[bin], learning))
                {
                    case PointKind.Object: objectPoints.Add(XY(bin, r)); break;
                    case PointKind.Unknown: unknownPoints.Add(XY(bin, r)); break;
                }
            }

            // Objects come closest-first from the clusterer, so the first one in front of the
            // walls is the closest. An object that touches a wall counts if its nearest point does.
            foreach (DetectedObject o in scan.Objects)
            {
                int bin = BinOf(o.BearingDeg);
                if (Classify(o.DistanceM, walls[bin], learning) != PointKind.Object) continue;
                objectCount++;
                if (closest is not null) continue;
                float rad = o.BearingDeg * MathF.PI / 180f;
                float? behind = float.IsNaN(walls[bin]) ? null : MathF.Round(walls[bin] - o.DistanceM, 3);
                closest = new RoomObject(o.Id, o.DistanceM, o.BearingDeg, MathF.Round(o.DistanceM * MathF.Cos(rad), 3),
                    MathF.Round(o.DistanceM * MathF.Sin(rad), 3), o.WidthM, behind, o.Outline);
            }
        }

        return new RoomMap(scan?.TimestampUtc, learning, Math.Round(100.0 * known / Bins, 1), _options.StableSeconds,
            segments, objectPoints, unknownPoints, box, closest, objectCount);
    }

    /// <summary>What a current reading is, compared with the learned wall in its direction.</summary>
    private enum PointKind { Wall, Object, Unknown }

    /// <summary>
    /// Classifies one reading. In front of the wall (by more than the tolerance) = object; at or
    /// beyond the wall = part of the room. In a direction with no learned wall the reading has
    /// not been still for <see cref="RoomMapOptions.StableSeconds"/>, so once learning is over
    /// it must be moving and counts as an object; while learning it is simply unknown.
    /// </summary>
    private PointKind Classify(float range, float wall, bool learning)
    {
        if (float.IsNaN(wall)) return learning ? PointKind.Unknown : PointKind.Object;
        return range < wall - Tolerance(wall) ? PointKind.Object : PointKind.Wall;
    }

    /// <summary>
    /// How far two readings may differ and still be "the same surface": a fixed part for the
    /// A1's noise plus a share of the range, because its error grows with distance.
    /// </summary>
    private float Tolerance(float range) => (float)(_options.ToleranceM + _options.ToleranceFraction * range);

    /// <summary>Clears every direction and restarts the learning clock. Caller holds the lock (or is the constructor).</summary>
    private void ResetState()
    {
        Array.Fill(_wall, float.NaN);
        Array.Fill(_candidate, float.NaN);
        Array.Clear(_candidateSince);
        Array.Clear(_candidateHits);
        Array.Fill(_front, float.NaN);
        Array.Clear(_frontSince);
        Array.Clear(_frontHits);
        Array.Clear(_lastSeen);
        _startedAt = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Closest return per 1-degree direction in one revolution (NaN where there was none).
    /// The closest, not the average, so a thin object in front of a wall is never averaged away.
    /// </summary>
    private static float[] NearestPerBin(IReadOnlyList<ScanPoint> points)
    {
        var nearest = new float[Bins];
        Array.Fill(nearest, float.NaN);
        foreach (ScanPoint p in points)
        {
            int bin = BinOf(p.AngleDeg);
            if (float.IsNaN(nearest[bin]) || p.RangeM < nearest[bin]) nearest[bin] = p.RangeM;
        }
        return nearest;
    }

    /// <summary>Direction index 0-359 for an angle in degrees (any range, counter-clockwise). Same binning as GET /api/scan.</summary>
    private static int BinOf(float angleDeg) => (((int)MathF.Floor(angleDeg)) % Bins + Bins) % Bins;

    /// <summary>Robot-frame [x, y] (rounded to mm to keep the JSON small) of a range in the middle of a direction.</summary>
    private static float[] XY(int bin, float range)
    {
        float rad = (bin + 0.5f) * MathF.PI / 180f;
        return [MathF.Round(range * MathF.Cos(rad), 3), MathF.Round(range * MathF.Sin(rad), 3)];
    }

    /// <summary>
    /// Joins neighbouring learned directions into polylines. A jump larger than
    /// <see cref="RoomMapOptions.SegmentBreakM"/> between neighbours (a doorway, the edge of a
    /// cupboard) always starts a new line. A run of directions with no learned wall also starts
    /// a new line, unless <see cref="ShouldBridge"/> decides it is just a patch of wall the laser
    /// cannot see (glass, a black surface) and the two sides are joined straight across.
    /// </summary>
    private List<IReadOnlyList<float[]>> WallSegments(float[] walls)
    {
        // Each segment remembers the direction (bin) of every point, so the size of a gap is known.
        var segments = new List<List<(int Bin, float[] P)>>();
        List<(int Bin, float[] P)>? current = null;
        for (int bin = 0; bin < Bins; bin++)
        {
            if (float.IsNaN(walls[bin])) { current = null; continue; }
            float[] p = XY(bin, walls[bin]);
            if (current is not null && Distance(current[^1].P, p) > _options.SegmentBreakM) current = null;
            if (current is null) { current = []; segments.Add(current); }
            current.Add((bin, p));
        }

        // Bridge pass: join a segment to the next one across a small gap of unknown directions.
        for (int i = 0; i + 1 < segments.Count;)
        {
            if (ShouldBridge(segments[i], segments[i + 1], segments[i + 1][0].Bin - segments[i][^1].Bin))
            {
                segments[i].AddRange(segments[i + 1]);
                segments.RemoveAt(i + 1);
            }
            else i++;
        }

        // The circle closes at 359 -> 0: join the last and first line when they meet there
        // (directly adjacent, or across a bridgeable gap).
        if (segments.Count > 1)
        {
            List<(int Bin, float[] P)> last = segments[^1], first = segments[0];
            int gap = first[0].Bin + Bins - last[^1].Bin;
            bool adjacent = gap == 1 && Distance(last[^1].P, first[0].P) <= _options.SegmentBreakM;
            if (adjacent || ShouldBridge(last, first, gap))
            {
                last.AddRange(first);
                segments.RemoveAt(0);
            }
        }
        // One line left whose own end and start meet across 0 degrees (a closed room, or a hole
        // straight ahead): close the loop by repeating its first point.
        if (segments.Count == 1 && segments[0].Count > 2)
        {
            List<(int Bin, float[] P)> only = segments[0];
            int gap = only[0].Bin + Bins - only[^1].Bin;
            bool adjacent = gap == 1 && Distance(only[^1].P, only[0].P) <= _options.SegmentBreakM;
            if (adjacent || ShouldBridge(only, only, gap)) only.Add(only[0]);
        }
        return segments.Select(seg => (IReadOnlyList<float[]>)seg.Select(x => x.P).ToList()).ToList();
    }

    /// <summary>
    /// True if the unknown directions between segment <paramref name="a"/> and the following
    /// segment <paramref name="b"/> are most likely the same surface continuing. The gap must be
    /// real but small: 2 to <see cref="RoomMapOptions.MaxBridgeDeg"/> degrees (a gap of 1 means the
    /// neighbours were split by a depth jump, which is never bridged). Then either:
    /// <list type="bullet">
    /// <item><b>the two sides almost touch</b> (no further apart than
    /// <see cref="RoomMapOptions.SegmentBreakM"/>, the same rule that joins neighbouring directions):
    /// a few missing degrees on one surface. This is the common case in a furnished room, where
    /// the pieces are often too short or too uneven for the line test; or</item>
    /// <item><b>the two walls line up</b>: both sides have at least 3 points, the start of
    /// <paramref name="b"/> lies on the extension of the end of <paramref name="a"/> and vice versa,
    /// within <see cref="RoomMapOptions.BridgeToleranceM"/>. This joins a long straight wall
    /// across a wider dark patch (a window, a TV).</item>
    /// </list>
    /// WHY the line test is checked both ways: across a corner, or past a cupboard edge, the two
    /// sides are far apart AND fail at least one direction, so a wall is never drawn cutting a corner.
    /// </summary>
    private bool ShouldBridge(List<(int Bin, float[] P)> a, List<(int Bin, float[] P)> b, int gapBins)
    {
        const int Fit = 5;   // points at each end used to find the wall's direction
        if (gapBins < 2 || gapBins > _options.MaxBridgeDeg) return false;
        if (Distance(a[^1].P, b[0].P) <= _options.SegmentBreakM) return true;
        if (a.Count < 3 || b.Count < 3) return false;
        float[] a1 = a[Math.Max(0, a.Count - Fit)].P, a2 = a[^1].P;   // end of a, pointing into the gap
        float[] b1 = b[Math.Min(b.Count - 1, Fit - 1)].P, b2 = b[0].P; // start of b, pointing into the gap
        return DistanceToLine(b2, a1, a2) <= _options.BridgeToleranceM
            && DistanceToLine(a2, b1, b2) <= _options.BridgeToleranceM;
    }

    /// <summary>Perpendicular distance from <paramref name="p"/> to the infinite line through <paramref name="l1"/> and <paramref name="l2"/>.</summary>
    private static float DistanceToLine(float[] p, float[] l1, float[] l2)
    {
        float dx = l2[0] - l1[0], dy = l2[1] - l1[1];
        float length = MathF.Sqrt(dx * dx + dy * dy);
        if (length < 0.05f) return float.MaxValue;   // too short to have a direction: do not bridge
        return MathF.Abs(dx * (p[1] - l1[1]) - dy * (p[0] - l1[0])) / length;
    }

    /// <summary>Straight-line distance between two [x, y] points.</summary>
    private static float Distance(float[] a, float[] b) => MathF.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));

    /// <summary>
    /// Smallest-area rectangle around the wall points, trying every rotation in 1-degree steps
    /// (a rectangle repeats every 90 degrees). WHY rotate: the robot is rarely parked square to
    /// the walls, and an axis-aligned box would then overstate the room. The 2nd/98th
    /// percentiles are used instead of min/max so a single stray return (an open doorway,
    /// a reflection) does not stretch the room.
    /// </summary>
    private static RoomBox FitBox(float[] walls)
    {
        var pts = new List<(float X, float Y)>();
        for (int bin = 0; bin < Bins; bin++)
        {
            if (float.IsNaN(walls[bin])) continue;
            float[] p = XY(bin, walls[bin]);
            pts.Add((p[0], p[1]));
        }

        float bestArea = float.MaxValue, bestAngle = 0, bu0 = 0, bu1 = 0, bv0 = 0, bv1 = 0;
        var u = new float[pts.Count];
        var v = new float[pts.Count];
        for (int deg = 0; deg < 90; deg++)
        {
            float rad = deg * MathF.PI / 180f, c = MathF.Cos(rad), s = MathF.Sin(rad);
            for (int i = 0; i < pts.Count; i++)
            {
                u[i] = pts[i].X * c + pts[i].Y * s;    // along the rotated "length" axis
                v[i] = -pts[i].X * s + pts[i].Y * c;   // along the rotated "width" axis
            }
            var (u0, u1) = Percentiles(u);
            var (v0, v1) = Percentiles(v);
            float area = (u1 - u0) * (v1 - v0);
            if (area < bestArea) { bestArea = area; bestAngle = deg; bu0 = u0; bu1 = u1; bv0 = v0; bv1 = v1; }
        }

        float br = bestAngle * MathF.PI / 180f, bc = MathF.Cos(br), bs = MathF.Sin(br);
        float[] Corner(float uu, float vv) => [MathF.Round(uu * bc - vv * bs, 3), MathF.Round(uu * bs + vv * bc, 3)];
        float sideU = bu1 - bu0, sideV = bv1 - bv0;
        return new RoomBox(MathF.Round(Math.Max(sideU, sideV), 2), MathF.Round(Math.Min(sideU, sideV), 2), bestAngle,
            [Corner(bu0, bv0), Corner(bu1, bv0), Corner(bu1, bv1), Corner(bu0, bv1)]);
    }

    /// <summary>2nd and 98th percentile of the values (sorts a copy).</summary>
    private static (float Low, float High) Percentiles(float[] values)
    {
        var sorted = (float[])values.Clone();
        Array.Sort(sorted);
        int lo = (int)(0.02 * (sorted.Length - 1)), hi = (int)Math.Ceiling(0.98 * (sorted.Length - 1));
        return (sorted[lo], sorted[hi]);
    }
}
