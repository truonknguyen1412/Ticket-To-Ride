using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace TicketToRide.Client.Controls;

public sealed class TrainStrip : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color LocomotiveColor { get; set; } = Color.FromArgb(176, 48, 36);

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color CarColor { get; set; } = Color.FromArgb(46, 88, 128);

    public TrainStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = 22;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (Width <= 20 || Height <= 10) return;

        using var wheelBrush = new SolidBrush(Color.FromArgb(42, 34, 28));
        using var locoBrush = new SolidBrush(LocomotiveColor);
        using var carBrush = new SolidBrush(CarColor);
        using var goldPen = new Pen(Color.FromArgb(212, 168, 72), 1.4f);

        int carW = 24, carH = Height - 7, gap = 5, x = 4;
        bool first = true;
        while (x + carW < Width - 4)
        {
            var rect = new Rectangle(x, 2, carW, carH);
            g.FillRectangle(first ? locoBrush : carBrush, rect);
            g.DrawRectangle(goldPen, rect);
            if (first) { g.FillRectangle(wheelBrush, x + carW - 7, 0, 4, 3); first = false; }
            g.FillEllipse(wheelBrush, x + 3, Height - 5, 4, 4);
            g.FillEllipse(wheelBrush, x + carW - 7, Height - 5, 4, 4);
            x += carW + gap;
        }
    }
}