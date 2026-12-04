using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Globalization;
using LidarPC.Api;

namespace LidarPC.Controls;

/// <summary>
/// 2-D map of the room the LiDAR is in, learned on the Pi (GET /api/room), with the closest
/// object in the room highlighted. Drawn with GDI+ like <see cref="LidarPlotControl"/>.
/// </summary>
/// <remarks>
/// <para><b>What is shown:</b> the floor (filled), the learned walls (anything that stayed
/// still for a few seconds), the approximate room rectangle with its size, a 1 m grid, the
/// LiDAR with its forward arrow, the objects currently in front of the walls, and the closest
/// of them with a line to the LiDAR and its distance to the wall behind it.</para>
/// <para><b>Why a second view instead of drawing the walls into the live plot:</b> the live
/// plot is centred on the robot at a fixed zoom so distances to the safety circles can be
/// read. This view instead zooms to fit the whole room, which is what makes the "where in the
/// room is it" question answerable at a glance. Orientation is the same in both (forward UP,
/// left on the LEFT), so the two can be compared side by side.</para>
/// <para><b>Designer-safe:</b> parameterless constructor, no timers or network, a placeholder
/// in design mode, and the data property hidden from serialisation.</para>
/// </remarks>
public class RoomMapControl : Control
{
    // Colours shared with tools/linux-viewer (ROOM_* constants) so both viewers look the same.
    private static readonly Color FloorColor = Color.FromArgb(30, 40, 51);
    private static readonly Color WallColor = Color.FromArgb(208, 215, 222);
    private static readonly Color BoxColor = Color.FromArgb(88, 166, 255);
    private static readonly Color ObjectColor = Color.FromArgb(255, 159, 67);
    private static readonly Color UnknownColor = Color.FromArgb(110, 118, 129);
    private static readonly Color ClosestColor = Color.FromArgb(0, 229, 255);
    private static readonly Color GridColor = Color.FromArgb(38, 43, 51);

    private const float MarginM = 0.3f;   // empty space around the room so walls are not on the edge
    private const int CaptionHeight = 44;

    private RoomMap? _room;

    /// <summary>Creates the control with double buffering and the same dark background as the live plot.</summary>
    public RoomMapControl()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(22, 24, 28);
        ForeColor = Color.Gainsboro;
    }

    /// <summary>The room map to draw (null = not connected). Setting it repaints the control.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RoomMap? Room
    {
        get => _room;
        set
        {
            _room = value;
            Invalidate();
        }
    }

    /// <summary>Text drawn when there is no map.</summary>
    [Category("LiDAR")]
    [Description("Text shown while no room map has been received.")]
    [DefaultValue("Room map (not connected)")]
    public string PlaceholderText { get; set; } = "Room map (not connected)";

    /// <summary>Draws one frame: grid, floor, walls, room box, points, LiDAR, closest object, captions.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (DesignMode || _room is null)
        {
            string text = DesignMode ? "RoomMapControl (learned room map)" : PlaceholderText;
            TextRenderer.DrawText(g, text, Font, ClientRectangle, Color.Gray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        RoomMap room = _room;
        var view = View.Fit(room, Width, Height);
        DrawGrid(g, view);
        DrawFloorAndWalls(g, view, room);
        DrawPoints(g, view, room.UnknownPoints, UnknownColor);
        DrawPoints(g, view, room.ObjectPoints, ObjectColor);
        DrawLidar(g, view);
        DrawClosest(g, view, room.Closest);
        DrawCaptions(g, view, room);
    }

    /// <summary>
    /// Maps metres to pixels so the whole room fits the control. Robot frame (x forward,
    /// y left) is drawn with forward UP and left on the LEFT, like the live plot.
    /// </summary>
    private readonly record struct View(float X0, float X1, float Y0, float Y1, float Scale, float OffsetX, float OffsetY)
    {
        /// <summary>Screen position of a robot-frame point.</summary>
        public PointF ToScreen(float x, float y) => new(OffsetX + (Y1 - y) * Scale, OffsetY + (X1 - x) * Scale);

        /// <summary>
        /// Fits the bounds of everything in the map (walls, points, and the LiDAR itself) into
        /// the area below the caption, keeping metres square in both directions.
        /// </summary>
        public static View Fit(RoomMap room, int width, int height)
        {
            float x0 = 0, x1 = 0, y0 = 0, y1 = 0;   // the LiDAR at (0, 0) is always inside
            void Include(float[] p)
            {
                x0 = Math.Min(x0, p[0]); x1 = Math.Max(x1, p[0]);
                y0 = Math.Min(y0, p[1]); y1 = Math.Max(y1, p[1]);
            }
            foreach (IReadOnlyList<float[]> segment in room.WallSegments) foreach (float[] p in segment) Include(p);
            foreach (float[] p in room.ObjectPoints) Include(p);
            foreach (float[] p in room.UnknownPoints) Include(p);
            x0 -= MarginM; x1 += MarginM; y0 -= MarginM; y1 += MarginM;

            float areaW = Math.Max(10, width - 24), areaH = Math.Max(10, height - CaptionHeight - 30);
            float scale = Math.Min(areaW / Math.Max(y1 - y0, 1f), areaH / Math.Max(x1 - x0, 1f));
            float offsetX = 12 + (areaW - (y1 - y0) * scale) / 2;
            float offsetY = CaptionHeight + (areaH - (x1 - x0) * scale) / 2;
            return new View(x0, x1, y0, y1, scale, offsetX, offsetY);
        }
    }

    /// <summary>1 m grid lines aligned with the LiDAR, so sizes can be read by counting squares.</summary>
    private static void DrawGrid(Graphics g, View v)
    {
        using var pen = new Pen(GridColor);
        for (int x = (int)MathF.Floor(v.X0); x <= (int)MathF.Ceiling(v.X1); x++)
            g.DrawLine(pen, v.ToScreen(x, v.Y0), v.ToScreen(x, v.Y1));
        for (int y = (int)MathF.Floor(v.Y0); y <= (int)MathF.Ceiling(v.Y1); y++)
            g.DrawLine(pen, v.ToScreen(v.X0, y), v.ToScreen(v.X1, y));
    }

    /// <summary>
    /// Floor fill (all wall points in angle order form the room's outline), the wall lines
    /// on top, and the dashed room rectangle. Gaps between wall segments (doorways) are
    /// bridged only by the fill, never by a wall line.
    /// </summary>
    private static void DrawFloorAndWalls(Graphics g, View v, RoomMap room)
    {
        PointF[] outline = room.WallSegments.SelectMany(s => s).Select(p => v.ToScreen(p[0], p[1])).ToArray();
        if (outline.Length >= 3)
        {
            using var floor = new SolidBrush(FloorColor);
            g.FillPolygon(floor, outline);
        }

        using var wallPen = new Pen(WallColor, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        foreach (IReadOnlyList<float[]> segment in room.WallSegments)
        {
            if (segment.Count < 2) continue;
            g.DrawLines(wallPen, segment.Select(p => v.ToScreen(p[0], p[1])).ToArray());
        }

        if (room.Box is RoomBox box)
        {
            using var boxPen = new Pen(BoxColor, 1.5f) { DashStyle = DashStyle.Dash };
            g.DrawPolygon(boxPen, box.Corners.Select(p => v.ToScreen(p[0], p[1])).ToArray());
        }
    }

    /// <summary>Current scan points of one kind (objects in front of the walls, or still-unknown directions).</summary>
    private static void DrawPoints(Graphics g, View v, IReadOnlyList<float[]> points, Color color)
    {
        using var brush = new SolidBrush(color);
        foreach (float[] p in points)
        {
            PointF s = v.ToScreen(p[0], p[1]);
            g.FillEllipse(brush, s.X - 2.5f, s.Y - 2.5f, 5f, 5f);
        }
    }

    /// <summary>The LiDAR as a ring with an arrow pointing forward.</summary>
    private static void DrawLidar(Graphics g, View v)
    {
        PointF c = v.ToScreen(0, 0);
        using var pen = new Pen(Color.DeepSkyBlue, 2f);
        g.DrawEllipse(pen, c.X - 7, c.Y - 7, 14, 14);
        using var arrow = new Pen(Color.DeepSkyBlue, 2f) { CustomEndCap = new AdjustableArrowCap(4, 5) };
        g.DrawLine(arrow, c, v.ToScreen(0.45f, 0));
    }

    /// <summary>The closest object in the room: thick outline, ring, line from the LiDAR, distance and gap to the wall.</summary>
    private void DrawClosest(Graphics g, View v, RoomObject? closest)
    {
        if (closest is null) return;
        using var outlinePen = new Pen(ClosestColor, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (closest.Outline.Count >= 2) g.DrawLines(outlinePen, closest.Outline.Select(p => v.ToScreen(p[0], p[1])).ToArray());

        PointF lidar = v.ToScreen(0, 0), p = v.ToScreen(closest.X, closest.Y);
        using var dashed = new Pen(ClosestColor, 1.5f) { DashStyle = DashStyle.Dash };
        g.DrawLine(dashed, lidar, p);
        using var ring = new Pen(ClosestColor, 2f);
        g.DrawEllipse(ring, p.X - 9, p.Y - 9, 18, 18);

        string label = string.Format(CultureInfo.InvariantCulture, "{0:0.00} m @ {1:000}°", closest.DistanceM, Math.Round(closest.BearingDeg) % 360);
        if (closest.WallBehindM is float gap)
            label += string.Format(CultureInfo.InvariantCulture, "\n{0:0.00} m in front of the wall", gap);
        TextRenderer.DrawText(g, label, Font, new Point((int)p.X + 12, (int)p.Y - 8), Color.White);
    }

    /// <summary>Title line (learning / mapped share / room size), detail line, and a 1 m scale bar.</summary>
    private void DrawCaptions(Graphics g, View v, RoomMap room)
    {
        string title = room.Learning
            ? string.Format(CultureInfo.InvariantCulture, "ROOM MAP - learning... keep the LiDAR still ({0:0.#} s)", room.StableSeconds)
            : string.Format(CultureInfo.InvariantCulture, "ROOM MAP - {0:0}% of directions mapped", room.MappedPercent);
        if (!room.Learning && room.Box is RoomBox box)
            title += string.Format(CultureInfo.InvariantCulture, "   room ≈ {0:0.0} × {1:0.0} m", box.LengthM, box.WidthM);
        string detail = string.Format(CultureInfo.InvariantCulture, "walls = anything still for {0:0.#} s   objects in room: {1}",
            room.StableSeconds, room.ObjectCount);
        if (room.Closest is RoomObject c)
            detail += string.Format(CultureInfo.InvariantCulture, "   closest: {0:0.00} m", c.DistanceM);

        using var bold = new Font(Font, FontStyle.Bold);
        TextRenderer.DrawText(g, title, bold, new Point(8, 6), Color.White);
        TextRenderer.DrawText(g, detail, Font, new Point(8, 26), Color.Silver);

        using var pen = new Pen(Color.Silver, 2f);
        float y = Height - 12;
        g.DrawLine(pen, 12, y, 12 + v.Scale, y);
        TextRenderer.DrawText(g, "1 m", Font, new Point((int)(16 + v.Scale), (int)y - 8), Color.Silver);
    }
}
