using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Pxl;

sealed record FluentPalette(Color Back, Color Surface, Color Front, Color Subtle, Color Stroke, Color Hover, Color Pressed, Color Accent)
{
    public static FluentPalette Resolve(bool dark) => dark
        ? new(Color.FromArgb(32, 32, 32), Color.FromArgb(43, 43, 43), Color.FromArgb(245, 245, 245),
            Color.FromArgb(199, 199, 199), Color.FromArgb(70, 70, 70), Color.FromArgb(56, 56, 56),
            Color.FromArgb(65, 65, 65), Color.FromArgb(118, 185, 237))
        : new(Color.FromArgb(246, 246, 246), Color.White, Color.FromArgb(36, 36, 36),
            Color.FromArgb(97, 97, 97), Color.FromArgb(224, 224, 224), Color.FromArgb(241, 241, 241),
            Color.FromArgb(230, 230, 230), Color.FromArgb(0, 95, 184));
}

sealed class FluentMenuRenderer(FluentPalette palette) : ToolStripProfessionalRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        e.Graphics.Clear(palette.Surface);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var fill = new SolidBrush(palette.Surface);
        e.Graphics.FillRectangle(fill, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(palette.Stroke);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Enabled || !(e.Item.Selected || e.Item.Pressed)) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = TrayGlyph.Rounded(new RectangleF(1, 1, e.Item.Width - 2, e.Item.Height - 2), 4);
        using var brush = new SolidBrush(e.Item.Pressed ? palette.Pressed : palette.Hover);
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(palette.Stroke);
        e.Graphics.DrawLine(pen, 4, e.Item.Height / 2, e.Item.Width - 4, e.Item.Height / 2);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = palette.Subtle;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        using var pen = new Pen(palette.Accent, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        e.Graphics.DrawLines(pen, [
            new PointF(r.X + r.Width * 0.23f, r.Y + r.Height * 0.52f),
            new PointF(r.X + r.Width * 0.43f, r.Y + r.Height * 0.69f),
            new PointF(r.X + r.Width * 0.77f, r.Y + r.Height * 0.32f)
        ]);
    }
}

static class TrayGlyph
{
    public static Color StatusColor(Status status) => status switch
    {
        Status.Active => Color.FromArgb(83, 211, 153),
        Status.Away or Status.Idle => Color.FromArgb(251, 188, 76),
        Status.Gaming or Status.Watching => Color.FromArgb(192, 147, 255),
        Status.DND => Color.FromArgb(255, 106, 130),
        _ => Color.FromArgb(192, 203, 214)
    };

    public static Icon Create(Status? status = null)
    {
        using var bitmap = Draw(status);
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    public static Bitmap Draw(Status? status = null)
    {
        var picture = new Bitmap(48, 48);
        using var g = Graphics.FromImage(picture);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(1.5f, 1.5f);
        using var tile = Rounded(new RectangleF(1, 1, 30, 30), 7);
        using var blue = new SolidBrush(Color.FromArgb(0, 88, 172));
        g.FillPath(blue, tile);

        using var glyph = new GraphicsPath();
        glyph.AddLine(10.5f, 23.3f, 10.5f, 9.0f);
        glyph.AddLine(10.5f, 9.0f, 16.4f, 9.0f);
        glyph.AddBezier(16.4f, 9.0f, 23.5f, 9.0f, 23.5f, 17.5f, 16.4f, 17.5f);
        glyph.AddLine(16.4f, 17.5f, 10.5f, 17.5f);
        using var white = new Pen(Color.White, 3) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawPath(white, glyph);

        if (status is Status active)
        {
            using var dot = new SolidBrush(StatusColor(active));
            g.FillEllipse(blue, 20, 20, 12, 12);
            g.FillEllipse(dot, 22, 22, 8, 8);
        }
        return picture;
    }

    public static GraphicsPath Rounded(RectangleF rectangle, float radius)
    {
        var shape = new GraphicsPath();
        var d = radius * 2;
        shape.AddArc(rectangle.Left, rectangle.Top, d, d, 180, 90);
        shape.AddArc(rectangle.Right - d, rectangle.Top, d, d, 270, 90);
        shape.AddArc(rectangle.Right - d, rectangle.Bottom - d, d, d, 0, 90);
        shape.AddArc(rectangle.Left, rectangle.Bottom - d, d, d, 90, 90);
        shape.CloseFigure();
        return shape;
    }

    [DllImport("user32")] static extern bool DestroyIcon(IntPtr handle);
}
