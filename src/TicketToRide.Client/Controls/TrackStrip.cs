using System.Drawing.Drawing2D;

namespace TicketToRide.Client.Controls;

public sealed class TrackStrip : Control
{
    public TrackStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = 14;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (Width <= 4 || Height <= 4) return;

        using var tieBrush = new SolidBrush(Color.FromArgb(145, 76, 54, 38));
        using var railPen = new Pen(Color.FromArgb(190, 96, 86, 74), 2f);
        for (int x = 4; x < Width - 4; x += 14)
            g.FillRectangle(tieBrush, x, 2, 6, Height - 4);

        int top = Math.Max(3, Height / 3);
        int bot = Math.Min(Height - 3, (Height * 2) / 3);
        g.DrawLine(railPen, 2, top, Width - 2, top);
        g.DrawLine(railPen, 2, bot, Width - 2, bot);
    }
}