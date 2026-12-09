using System.ComponentModel;
using System.Drawing.Drawing2D;
using TicketToRide.Shared.Models;

namespace TicketToRide.Client.Controls;

/// <summary>Vẽ bản đồ: thành phố, tuyến (mỗi toa là một ô), chủ tuyến, và cho phép bấm chọn tuyến.</summary>
public class MapCanvas : Control
{
    const float MapW = 1000f, MapH = 650f, Margin = 40f;
    MapData? _map;
    GameState? _state;
    Dictionary<string, City> _cities = new();
    readonly List<(Route Route, PointF A, PointF B, float Half)> _hits = new();

    public event Action<string>? RouteClicked;
    public event Action? BackgroundClicked;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? SelectedRouteCode { get; set; }

    public MapCanvas()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(236, 230, 208);
    }

    public void SetData(MapData map, GameState state)
    {
        _map = map;
        _state = state;
        _cities = map.Cities.ToDictionary(c => c.CityCode);
        Invalidate();
    }

    public static Color ColorOf(string? code) => code?.ToUpperInvariant() switch
    {
        "RED" => Color.FromArgb(214, 62, 62),
        "BLUE" => Color.FromArgb(52, 112, 200),
        "GREEN" => Color.FromArgb(60, 160, 80),
        "YELLOW" => Color.FromArgb(240, 200, 50),
        "BLACK" => Color.FromArgb(45, 45, 50),
        "WHITE" => Color.FromArgb(250, 250, 245),
        "ORANGE" => Color.FromArgb(240, 140, 40),
        "PINK" => Color.FromArgb(235, 130, 175),
        _ => Color.FromArgb(185, 185, 185),   // tuyến xám
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        _hits.Clear();
        if (_map == null || _state == null) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float scale = Math.Min((Width - 2 * Margin) / MapW, (Height - 2 * Margin) / MapH);
        if (scale <= 0) return;
        float ox = (Width - MapW * scale) / 2f, oy = (Height - MapH * scale) / 2f;
        PointF P(City c) => new(ox + c.X * scale, oy + c.Y * scale);

        float cityR = Math.Clamp(16f * scale, 7f, 14f);
        float h = Math.Clamp(14f * scale, 6f, 14f);

        // --- tuyến ---
        foreach (var r in _state.Routes)
        {
            if (!_cities.TryGetValue(r.CityACode, out var ca) || !_cities.TryGetValue(r.CityBCode, out var cb)) continue;
            var pa = P(ca); var pb = P(cb);
            float dx = pb.X - pa.X, dy = pb.Y - pa.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1f) continue;
            float ux = dx / len, uy = dy / len, nx = -uy, ny = ux;

            bool dbl = _state.Routes.Count(x => x.CityACode == r.CityACode && x.CityBCode == r.CityBCode) > 1;
            float shift = dbl ? (r.ParallelIndex == 1 ? -1f : 1f) * h * 0.75f : 0f;

            float start = cityR + 3f, usable = len - 2f * (cityR + 3f);
            if (usable < r.RouteLength * 6f) { start = 0f; usable = len; }
            float slotLen = usable / r.RouteLength;

            var sa = new PointF(pa.X + ux * start + nx * shift, pa.Y + uy * start + ny * shift);
            var sb = new PointF(pa.X + ux * (start + usable) + nx * shift, pa.Y + uy * (start + usable) + ny * shift);
            _hits.Add((r, sa, sb, h / 2f + 3f));

            var owner = r.OwnerMatchPlayerId.HasValue
                ? _state.Players.FirstOrDefault(p => p.MatchPlayerId == r.OwnerMatchPlayerId.Value) : null;
            var fill = ColorOf(owner != null ? owner.TrainColor : r.ColorCode);
            float angle = MathF.Atan2(dy, dx) * 180f / MathF.PI;

            if (r.RouteCode == SelectedRouteCode)
            {
                using var halo = new Pen(Color.FromArgb(170, 255, 235, 80), h + 10f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(halo, sa, sb);
            }

            using var br = new SolidBrush(fill);
            using var pen = new Pen(owner != null ? Color.Black : Color.FromArgb(90, 90, 90), owner != null ? 2.2f : 1f);
            for (int i = 0; i < r.RouteLength; i++)
            {
                float t = start + slotLen * (i + 0.5f);
                float cx = pa.X + ux * t + nx * shift, cy = pa.Y + uy * t + ny * shift;
                var st = g.Save();
                g.TranslateTransform(cx, cy);
                g.RotateTransform(angle);
                var rect = new RectangleF(-slotLen / 2f + 1.5f, -h / 2f, slotLen - 3f, h);
                g.FillRectangle(br, rect);
                g.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
                g.Restore(st);
            }
        }

        // --- thành phố (vẽ sau để nằm trên tuyến) ---
        using var darkPen = new Pen(Color.FromArgb(40, 40, 40), 2f);
        using var nameFont = new Font("Segoe UI", Math.Clamp(9f * scale * 1.3f, 7.5f, 10f), FontStyle.Bold);
        using var labelBg = new SolidBrush(Color.FromArgb(235, BackColor));
        foreach (var c in _map.Cities)
        {
            var p = P(c);
            g.FillEllipse(Brushes.White, p.X - cityR, p.Y - cityR, 2 * cityR, 2 * cityR);
            g.DrawEllipse(darkPen, p.X - cityR, p.Y - cityR, 2 * cityR, 2 * cityR);
            var sz = g.MeasureString(c.Name, nameFont);
            var lr = new RectangleF(p.X - sz.Width / 2f, p.Y + cityR + 1f, sz.Width, sz.Height);
            g.FillRectangle(labelBg, lr);
            g.DrawString(c.Name, nameFont, Brushes.Black, lr.Location);
        }
    }

    static float DistToSegment(PointF p, PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float len2 = dx * dx + dy * dy;
        float t = len2 < 0.001f ? 0f : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0f, 1f);
        float cx = a.X + t * dx, cy = a.Y + t * dy;
        return MathF.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
    }

    Route? RouteAt(Point pt)
    {
        var p = new PointF(pt.X, pt.Y);
        Route? best = null;
        float bestD = float.MaxValue;
        foreach (var hit in _hits)
        {
            float d = DistToSegment(p, hit.A, hit.B);
            if (d <= hit.Half && d < bestD) { bestD = d; best = hit.Route; }
        }
        return best;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = RouteAt(e.Location) != null ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var r = RouteAt(e.Location);
        if (r != null) RouteClicked?.Invoke(r.RouteCode);
        else BackgroundClicked?.Invoke();
    }
}